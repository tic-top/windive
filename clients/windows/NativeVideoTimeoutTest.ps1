param([Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$folder = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$coreRoot = Join-Path $PSScriptRoot '..\..\core'
$capture = New-Item -ItemType Directory -Path (Join-Path $folder 'Capture')
$probes = New-Item -ItemType Directory -Path (Join-Path $folder 'Probes')
Copy-Item (Join-Path $PSScriptRoot 'Probes\GpuProbe.cpp') $probes.FullName
Copy-Item (Join-Path $PSScriptRoot 'Probes\WindowCard.h') $probes.FullName
Copy-Item (Join-Path $PSScriptRoot 'Capture\TailEncoder.h') $capture.FullName
Copy-Item (Join-Path $PSScriptRoot 'Capture\CaptureClock.h') $capture.FullName
Copy-Item (Join-Path $PSScriptRoot 'Capture\CaptureFeed.h') $capture.FullName
Copy-Item (Join-Path $coreRoot 'include\SkydiveCore.h') $capture.FullName
$tail = Join-Path $PSScriptRoot 'third_party\tailremote'
New-Item -ItemType Directory -Path (Join-Path $folder 'third_party') | Out-Null
Copy-Item $tail (Join-Path $folder 'third_party') -Recurse
$file = Join-Path $capture.FullName 'GpuVideo.cpp'
Copy-Item (Join-Path $PSScriptRoot 'Capture\GpuVideo.cpp') $file
$loop = Join-Path $capture.FullName 'VideoLoop.h'
Copy-Item (Join-Path $PSScriptRoot 'Capture\VideoLoop.h') $loop
$source = [IO.File]::ReadAllText($loop)
$anchor = 'if (encoder.credits) blockedSince = -1;'
$simulation = @'
if (!pattern) throw E_INVALIDARG;
        int fault = 0;
        if (encoder.matched >= 1) {
            char value[2]{};
            if (GetEnvironmentVariableA("OSD_TEST_FAULT", value, 2) != 1) throw E_INVALIDARG;
            fault = value[0] - '0';
            if (fault == 2) encoder.credits = 0;
            if (fault == 4) for (auto& entry : source.slots) entry.busy = true;
        }
        if (encoder.credits) blockedSince = -1;
'@
$poll = 'if (!encoder.credits) ++noCredit;'
$pollSimulation = @'
        if (fault == 6) { ++source.emptyPolls; Sleep(1); continue; }
        if (fault == 8) { ++source.staleFrames; Sleep(1); continue; }
        if (!encoder.credits) ++noCredit;
'@
foreach ($site in $anchor,$poll) {
    if ($source.IndexOf($site) -lt 0 -or $source.IndexOf($site) -ne $source.LastIndexOf($site)) {
        throw "Expected one $site in VideoLoop.h"
    }
}
[IO.File]::WriteAllText($loop,$source.Replace($anchor,$simulation).Replace($poll,$pollSimulation))
[IO.File]::WriteAllText($file,[IO.File]::ReadAllText($file).Replace('wcscmp(argv[1], L"--primary")','1'))
$exe = Join-Path $folder 'SyntheticTimeout.exe'
& (Join-Path $PSScriptRoot 'BuildCore.cmd') $folder
if ($LASTEXITCODE) { throw 'Rust core build failed' }
$core = Join-Path $coreRoot 'target\x86_64-pc-windows-msvc\release'
$flags = '/nologo','/c','/std:c++20','/EHsc','/O2','/fp:precise','/utf-8',"/Fo$folder/"
& cl.exe @flags /DNOMINMAX /DTAILREMOTE_UNTAGGED_COLOR (Join-Path $tail 'Encoder.cpp')
if ($LASTEXITCODE) { throw 'TailRemote encoder build failed' }
& cl.exe @flags /DNOMINMAX (Join-Path $tail 'EncoderSelection.cpp')
if ($LASTEXITCODE) { throw 'TailRemote selection build failed' }
& cl.exe /nologo /std:c++20 /EHsc /O2 /fp:precise /utf-8 $file (Join-Path $folder 'Encoder.obj') (Join-Path $folder 'EncoderSelection.obj') "/Fo$folder/" "/Fe$exe" /link wtsapi32.lib (Join-Path $core 'SkydiveCore.dll.lib')
if ($LASTEXITCODE) { throw 'SyntheticTimeout build failed' }
foreach ($fault in @{ 2='noCredit'; 4='noSlot'; 6='emptyPolls'; 8='staleFrames' }.GetEnumerator()) {
    $info = [Diagnostics.ProcessStartInfo]::new($exe, '--pattern 640 480')
    $info.EnvironmentVariables['OSD_TEST_FAULT'] = [string]$fault.Key
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($info)
    try {
        $drain = $process.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
        $errors = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(20000)) { $process.Kill(); throw 'Timeout probe hung' }
        $drain.GetAwaiter().GetResult()
        $message = $errors.GetAwaiter().GetResult()
        Write-Output "$($fault.Value) exit=$($process.ExitCode) $message"
        if ($process.ExitCode -ne 1 -or $message -notmatch 'Video timeout 2s:' -or
            $message -notmatch "$($fault.Value)=[1-9]" -or $message -notmatch 'matched=[1-9]' -or
            $message -notmatch 'failed=800705b4') { throw "Unexpected $($fault.Value) result" }
    } finally {
        $process.Dispose()
    }
}
