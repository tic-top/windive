param(
    [Parameter(Mandatory)][string]$DesktopDir,
    [Parameter(Mandatory)][ValidatePattern('^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$')][string]$Version,
    [Parameter(Mandatory)][string]$OutputDir,
    [string]$Vpk
)
$ErrorActionPreference = 'Stop'
$desktop = (Resolve-Path -LiteralPath $DesktopDir).ProviderPath
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
if (Test-Path -LiteralPath $output) { throw 'Choose a new output directory.' }
foreach ($file in 'OpenSkydive.exe','OpenSkydive.dll','coreclr.dll','Velopack.dll','SkydiveCore.dll',
    'NativeVideo.exe','windive-rtc.exe','licenses\Windive-Apache-2.0.txt',
    'licenses\NOTICE.txt','licenses\TailRemote-AGPL-3.0.txt') {
    if (!(Test-Path -LiteralPath (Join-Path $desktop $file) -PathType Leaf)) {
        throw "Missing $file. Build the self-contained Windows app with BuildNative.cmd --desktop first."
    }
}
$exe = [IO.File]::ReadAllBytes((Join-Path $desktop 'OpenSkydive.exe'))
$header = [BitConverter]::ToInt32($exe, 0x3c)
if ([BitConverter]::ToUInt16($exe, $header + 4) -ne 0x8664 -or [BitConverter]::ToUInt16($exe, $header + 92) -ne 2) {
    throw 'Expected an x64 desktop (GUI) build.'
}

$work = Join-Path (Split-Path -Parent $output) ('windive-pack-' + [guid]::NewGuid().ToString('N'))
$tools = Join-Path $work 'tools'
$releases = Join-Path $work 'releases'
$prepared = $false
try {
    if (!$Vpk) {
        & dotnet tool install vpk --version 1.2.161 --tool-path $tools
        if ($LASTEXITCODE) { throw 'Failed to install the pinned vpk tool.' }
        $Vpk = "$tools\vpk.exe"
    }
    $Vpk = (Resolve-Path -LiteralPath $Vpk).ProviderPath
    # --skip-updates: vpk otherwise checks NuGet for a newer vpk before and after packing.
    & $Vpk pack --skip-updates --packId Windive --packVersion $Version --packDir $desktop --mainExe OpenSkydive.exe `
        --icon "$PSScriptRoot\..\Brand\SkydiveAppIcon.ico" --runtime win-x64 --channel win --noPortable --delta None --outputDir $releases
    if ($LASTEXITCODE) { throw 'Velopack packaging failed.' }
    $package = "Windive-$Version-full.nupkg"
    $feed = Get-Content -LiteralPath "$releases\releases.win.json" -Raw -Encoding UTF8 | ConvertFrom-Json
    $asset = $feed.Assets[0]
    if ($feed.Assets.Count -ne 1 -or $asset.PackageId -cne 'Windive' -or $asset.Type -cne 'Full' -or
        $asset.Version -cne $Version -or $asset.FileName -cne $package -or
        $asset.Size -ne (Get-Item -LiteralPath "$releases\$package").Length -or
        $asset.SHA256 -cne (Get-FileHash -LiteralPath "$releases\$package" -Algorithm SHA256).Hash) {
        throw 'Unexpected Velopack feed or package digest.'
    }
    [void][IO.Directory]::CreateDirectory($output)
    foreach ($name in 'Windive-win-Setup.exe', $package, 'releases.win.json') {
        Move-Item -LiteralPath (Join-Path $releases $name) -Destination $output
    }
    $prepared = $true
    Write-Output "Prepared $output. Sign releases.win.json on the Mac before distributing."
} finally {
    if (!$prepared -and (Test-Path -LiteralPath $output)) { Remove-Item -LiteralPath $output -Force -Recurse }
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Force -Recurse }
}
