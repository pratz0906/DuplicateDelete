# start.ps1 — Launcher for File Manager & Duplicate Finder
# Starts the HTTP server and opens the browser

$Port = 8080
$Url = "http://localhost:$Port"

Write-Host ""
Write-Host "  =================================================" -ForegroundColor Cyan
Write-Host "   File Manager & Duplicate Finder" -ForegroundColor Cyan
Write-Host "  =================================================" -ForegroundColor Cyan
Write-Host ""
Write-Host "  Starting server on $Url ..." -ForegroundColor Yellow
Write-Host "  The browser will open automatically." -ForegroundColor Yellow
Write-Host "  Press Ctrl+C in this window to stop the server." -ForegroundColor Yellow
Write-Host ""

# Open browser after a short delay
$browserJob = Start-Job -ScriptBlock {
    param($url)
    Start-Sleep -Seconds 2
    Start-Process $url
} -ArgumentList $Url

# Start the server (blocking)
try {
    & (Join-Path $PSScriptRoot "server.ps1") -Port $Port
}
finally {
    $browserJob | Stop-Job -ErrorAction SilentlyContinue
    $browserJob | Remove-Job -Force -ErrorAction SilentlyContinue
}
