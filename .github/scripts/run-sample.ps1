# Starts one published executable, copied alone into a new empty folder, three times in that folder.
param(
    [Parameter(Mandatory)][string]$Exe
)

$ErrorActionPreference = 'Stop'

$temp = if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [IO.Path]::GetTempPath() }
$folder = Join-Path $temp ('run-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $folder | Out-Null
Copy-Item $Exe $folder
$name = Split-Path $Exe -Leaf
$contents = @(Get-ChildItem $folder -Force)
if ($contents.Count -ne 1 -or $contents[0].Name -ne $name) { throw "The folder holds more than $name." }

Push-Location $folder
try {
    foreach ($count in 1..3) {
        $output = (& (Join-Path $folder $name) 2>&1 | Out-String)
        $code = $LASTEXITCODE
        Write-Host "run $count, exit code $code"
        Write-Host $output
        if ($code -ne 0) { throw "Run $count exited with $code." }
        if ($output -notmatch "(?m)^$count work note\(s\)\s*$") { throw "Run $count did not print '$count work note(s)'." }
    }
}
finally {
    Pop-Location
}
