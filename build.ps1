[CmdletBinding()]
param([switch]$NoRestore)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    Push-Location (Join-Path $PSScriptRoot 'ui')
    try {
        if (-not $NoRestore) {
            & npm.cmd ci
            if ($LASTEXITCODE -ne 0) { throw 'Frontend dependency restore failed.' }
        }
        & npm.cmd run check
        if ($LASTEXITCODE -ne 0) { throw 'Frontend type check failed.' }
        & npm.cmd run build
        if ($LASTEXITCODE -ne 0) { throw 'Frontend build failed.' }
    }
    finally { Pop-Location }
    $webRoot = Join-Path $PSScriptRoot 'src\DuplicateFinder\wwwroot'
    New-Item -ItemType Directory -Path $webRoot -Force | Out-Null
    Copy-Item -Path (Join-Path $PSScriptRoot 'ui\dist\*') -Destination $webRoot -Recurse -Force
    $publishArguments = @('publish', 'src\DuplicateFinder\DuplicateFinder.csproj', '-c', 'Release', '-o', 'artifacts\app')
    if ($NoRestore) { $publishArguments += '--no-restore' }
    & dotnet @publishArguments
    if ($LASTEXITCODE -ne 0) { throw 'Backend publish failed.' }
}
finally { Pop-Location }
