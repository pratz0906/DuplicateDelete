[CmdletBinding()]
param(
    [ValidateRange(1024, 65535)][int]$Port = 5080,
    [switch]$Legacy,
    [switch]$NoBrowser
)
$ErrorActionPreference = 'Stop'
if ($Legacy) {
    & (Join-Path $PSScriptRoot 'server.ps1') -Port $Port
    return
}
$appDirectory = Join-Path $PSScriptRoot 'artifacts\app'
$dll = Join-Path $appDirectory 'DuplicateFinder.dll'
if (-not (Test-Path -LiteralPath $dll)) {
    throw 'Build the replacement first with .\build.ps1. The legacy app remains available with .\start.ps1 -Legacy.'
}
$url = "http://127.0.0.1:$Port"
$probe = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, $Port)
try { $probe.Start() }
catch { throw "Port $Port is already in use. Choose another port with -Port." }
finally { $probe.Stop() }
$process = Start-Process -FilePath 'dotnet' -ArgumentList @("`"$dll`"", '--Port', "$Port") `
    -WorkingDirectory $appDirectory -NoNewWindow -PassThru
try {
    $ready = $false
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        if ($process.HasExited) { throw "Backend exited with code $($process.ExitCode). See the error above." }
        try {
            $null = Invoke-RestMethod -Uri "$url/api/session" -TimeoutSec 1
            $ready = $true
            break
        }
        catch [System.Net.WebException] { Start-Sleep -Milliseconds 250 }
        catch [System.Net.Http.HttpRequestException] { Start-Sleep -Milliseconds 250 }
        catch [System.OperationCanceledException] { Start-Sleep -Milliseconds 250 }
    }
    if (-not $ready) { throw 'Backend did not become ready in time.' }
    Write-Host "Duplicate Finder is running at $url. Press Ctrl+C to stop." -ForegroundColor Cyan
    if (-not $NoBrowser) { Start-Process $url }
    $process.WaitForExit()
    if ($process.ExitCode -ne 0) { throw "Backend exited with code $($process.ExitCode)." }
}
finally {
    if (-not $process.HasExited) { Stop-Process -Id $process.Id }
    $process.Dispose()
}
