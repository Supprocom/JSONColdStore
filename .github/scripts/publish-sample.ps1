# Packs the library with a version no cache or feed can hold, builds samples/notes/Program.cs against that
# package and publishes it as one self-contained executable.
param(
    [Parameter(Mandatory)][string]$Rid,
    [Parameter(Mandatory)][string]$Name,
    [switch]$Invariant
)

$ErrorActionPreference = 'Stop'

function Invoke-Dotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args -join ' ') exited with $LASTEXITCODE" }
}

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..' '..')).Path
$temp = if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [IO.Path]::GetTempPath() }
$work = Join-Path $temp "sample-$Name"
$packages = Join-Path $work 'packages'
$restored = Join-Path $work 'restored'
$app = Join-Path $work 'app'
$published = Join-Path $temp 'published' $Name
foreach ($folder in $work, $published) {
    if (Test-Path $folder) { Remove-Item $folder -Recurse -Force }
}
New-Item -ItemType Directory $packages, $app, $published | Out-Null

$library = Join-Path $repo 'JSONColdStore' 'JSONColdStore.csproj'
$baseVersion = (& dotnet msbuild $library -getProperty:Version).Trim()
if ($LASTEXITCODE -ne 0 -or -not $baseVersion) { throw 'The library version could not be read.' }
$version = "$baseVersion-ci." + [DateTime]::UtcNow.ToString('yyyyMMddHHmmss')
$cached = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.nuget' 'packages' 'supprocom.jsoncoldstore' $version
if (Test-Path $cached) { throw "Version $version is already in the global packages folder." }

Write-Host "Packing $version"
Invoke-Dotnet pack $library -c Release -o $packages "-p:Version=$version"
$package = Join-Path $packages "Supprocom.JSONColdStore.$version.nupkg"
if (-not (Test-Path $package)) { throw "$package was not produced." }

Copy-Item (Join-Path $repo 'samples' 'notes' 'Program.cs') $app
Set-Content (Join-Path $app 'notes.csproj') @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <AssemblyName>NotesSample</AssemblyName>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Supprocom.JSONColdStore" Version="$version" />
  </ItemGroup>
</Project>
"@
Set-Content (Join-Path $app 'nuget.config') @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$packages" />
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
"@

$publish = @('publish', (Join-Path $app 'notes.csproj'), '-c', 'Release', '-r', $Rid, '--self-contained',
    '-p:PublishSingleFile=true', '-o', $published, '--packages', $restored)
if ($Invariant) { $publish += '-p:InvariantGlobalization=true' }
Invoke-Dotnet @publish

$exe = Join-Path $published ($Rid.StartsWith('win') ? 'NotesSample.exe' : 'NotesSample')
if (-not (Test-Path $exe)) { throw "$exe was not produced." }
$restoredPackage = Join-Path $restored 'supprocom.jsoncoldstore' $version
if (-not (Test-Path $restoredPackage)) { throw "The app did not restore $version from the local folder." }
Write-Host "Published $exe ($((Get-Item $exe).Length) bytes) from Supprocom.JSONColdStore $version"
