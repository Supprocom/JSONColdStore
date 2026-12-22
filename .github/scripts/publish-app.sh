#!/usr/bin/env bash
# Packs the library with a version no cache or feed can hold, builds JSONColdStore.Tests/PublishedApp/Program.cs
# against that package and publishes it as one self-contained executable.
# usage: publish-app.sh <rid> <name> [invariant]
set -euo pipefail

rid=$1
name=$2
invariant=${3:-}

# A path for the dotnet CLI: with forward slashes and a drive letter on Windows, unchanged elsewhere.
native() { if command -v cygpath > /dev/null; then cygpath -m "$1"; else printf '%s' "$1"; fi; }

repo=$(cd "$(dirname "$0")/../.." && pwd)
temp=${RUNNER_TEMP:-${TMPDIR:-/tmp}}
if command -v cygpath > /dev/null; then temp=$(cygpath -u "$temp"); fi
work="$temp/app-$name"
app="$work/app"
published="$temp/published/$name"
rm -rf "$work" "$published"
mkdir -p "$app/packages" "$published"

library="$repo/JSONColdStore/JSONColdStore.csproj"
base=$(dotnet msbuild "$(native "$library")" -getProperty:Version | tr -d ' \r\n')
[ -n "$base" ] || { echo 'The library version could not be read.'; exit 1; }
version="$base-ci.$(date -u +%Y%m%d%H%M%S)"

echo "Packing $version"
dotnet pack "$(native "$library")" -c Release -o "$(native "$app/packages")" "-p:Version=$version"
[ -f "$app/packages/Supprocom.JSONColdStore.$version.nupkg" ] || { echo 'The package was not produced.'; exit 1; }

cp "$repo/JSONColdStore.Tests/PublishedApp/Program.cs" "$app/"
cat > "$app/app.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <AssemblyName>NotesApp</AssemblyName>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Supprocom.JSONColdStore" Version="$version" />
  </ItemGroup>
</Project>
XML
cat > "$app/nuget.config" <<'XML'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="packages" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local">
      <package pattern="Supprocom.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
XML

# The page's command, run in the app's folder; the package folder comes from the environment.
args=(-c Release -r "$rid" --self-contained -p:PublishSingleFile=true)
if [ -n "$invariant" ]; then args+=(-p:InvariantGlobalization=true); fi
(cd "$app" && NUGET_PACKAGES="$(native "$work/restored")" dotnet publish "${args[@]}")

exe="NotesApp"
case "$rid" in win-*) exe="$exe.exe" ;; esac
built="$app/bin/Release/net10.0/$rid/publish/$exe"
[ -f "$built" ] || { echo "$built was not produced."; exit 1; }
cp "$built" "$published/"
exe="$published/$exe"
[ -d "$work/restored/supprocom.jsoncoldstore/$version" ] || { echo "The app did not restore $version from the local folder."; exit 1; }
echo "Published $exe ($(wc -c < "$exe") bytes) from Supprocom.JSONColdStore $version"
