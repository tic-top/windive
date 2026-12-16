# Hands-on check of hover, wheel distance and the model arrow on the real desktop (clients/windows/README.md,
# "手动检查"). Run it yourself at the machine: it moves the real pointer and shares the real screen.
#   powershell -ExecutionPolicy Bypass -File tests\replay\hand-check.ps1 [-Exe clients\windows\bin\native-x64\OpenSkydive.exe]
#   powershell -ExecutionPolicy Bypass -File tests\replay\hand-check.ps1 -DryRun   # print the commands, check the verdict on recorded runs
# Needs Node.js 20+ on PATH and Microsoft Edge. Writes traces\hand-check-win (+ .html video player); the client's
# own diagnostics (SKYDIVE_TRACE: wheel deltas, handback decisions, physical input by device) go to
# traces\hand-check-win\client and stay on this machine.
param(
    [string]$Exe = "clients\windows\bin\native-x64\OpenSkydive.exe",
    [string]$Out = "traces\hand-check-win",
    [int]$Port = 8790,
    [switch]$DryRun
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
Push-Location $root
try {
    if ($DryRun) {
        node tests\replay\gateway.mjs --script tests\replay\hand-check.mjs --dry-run
        if ($LASTEXITCODE -ne 0) { throw "gateway dry run failed" }
        node tests\replay\hand-check.mjs --self-test
        if ($LASTEXITCODE -ne 0) { throw "hand-check judge self-test failed" }
        return
    }
    $Exe = (Resolve-Path $Exe).Path
    $edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") |
        Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $edge) { throw "Microsoft Edge not found" }
    if (-not (Test-Path "tests\replay\node_modules\werift")) { npm ci --prefix tests\replay --silent }
    $Out = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Out)
    New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
    Remove-Item -Recurse -Force -LiteralPath $Out -ErrorAction SilentlyContinue
    $gateway = Start-Process node -ArgumentList "tests\replay\gateway.mjs", "--script", "tests\replay\hand-check.mjs", "--out", "`"$Out`"", "--port", $Port, "--once" `
        -NoNewWindow -PassThru -RedirectStandardOutput "$Out.gateway.log"
    Start-Sleep -Seconds 1
    # Own profile, so the flags apply even when Edge is already open.
    $edgeArgs = @("--user-data-dir=`"$env:TEMP\openskydive-hand-check`"", "--no-first-run", "--no-default-browser-check")
    Start-Process $edge -ArgumentList ($edgeArgs + @("--start-fullscreen", "--new-window", "http://127.0.0.1:$Port/"))
    Start-Sleep -Seconds 3
    Write-Host "OpenSkydive: on first run finish the setup (Continue, Continue without voice, Open Skydive)."
    Write-Host "Then drag the OpenSkydive window into the dashed box in the middle of the page (a window over a target takes its hover),"
    Write-Host "pick the display with Edge, keep 'Share all displays' off (Settings..., off by default), click Send and let go of the mouse."
    Write-Host "Keep your hands off the touchpad until the takeover step: at T3 scroll with two fingers on the touchpad (or move a mouse)."
    Write-Host "If the OpenSkydive window is behind Edge, press Alt+Tab or Ctrl+Alt+Space."
    $env:SKYDIVE_SIGNAL = "http://127.0.0.1:$Port/realtime/sd"
    $env:SKYDIVE_TRACE = "$Out\client"
    $client = Start-Process $Exe -ArgumentList "--realtime", "--execute", "`"hand check`"" -PassThru
    # The gateway ends after one session; closing the window only hides it to the notification area.
    $gateway.WaitForExit()
    if (-not $client.HasExited) { Stop-Process $client.Id }
    Get-Content "$Out.gateway.log"
    node tests\replay\hand-check.mjs --summary $Out
    node tests\replay\compare.mjs --out "$Out.html" "Windows=$Out"
    Start-Process $edge -ArgumentList ($edgeArgs + @("--new-window", "`"$Out.html`""))
    Write-Host "trace: $Out"
} finally {
    Remove-Item Env:SKYDIVE_SIGNAL -ErrorAction SilentlyContinue
    Remove-Item Env:SKYDIVE_TRACE -ErrorAction SilentlyContinue
    Pop-Location
}
