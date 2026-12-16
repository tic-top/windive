# Replays a recorded official session to the Windows client and saves what the client did.
#   powershell -ExecutionPolicy Bypass -File tests\replay\run-windows.ps1 -Exe .\dist\win-x64\OpenSkydive.exe
# Needs Node.js 20+ on PATH. Copy traces\replay-win-* back to the Mac and run tests/replay/compare.mjs.
param(
    [Parameter(Mandatory = $true)][string]$Exe,
    [string]$Trace = "tests\replay\fixtures\official-pattern-1",
    [string]$Out = "traces\replay-win-1",
    [int]$Port = 8790
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
Push-Location $root
try {
    if (-not (Test-Path "tests\replay\node_modules\werift")) { npm ci --prefix tests\replay --silent }
    $Out = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Out)
    New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
    $gateway = Start-Process node -ArgumentList "tests\replay\gateway.mjs", "--trace", "`"$Trace`"", "--out", "`"$Out`"", "--port", $Port, "--once" `
        -NoNewWindow -PassThru -RedirectStandardOutput "$Out.gateway.log"
    Start-Sleep -Seconds 1
    $env:SKYDIVE_SIGNAL = "http://127.0.0.1:$Port/realtime/sd"
    & $Exe --realtime --pattern
    Write-Host "client exit code $LASTEXITCODE"
    if (-not $gateway.WaitForExit(15000)) { Stop-Process $gateway.Id }
    Get-Content "$Out.gateway.log"
    Write-Host "trace: $Out"
} finally {
    Remove-Item Env:SKYDIVE_SIGNAL -ErrorAction SilentlyContinue
    Pop-Location
}
