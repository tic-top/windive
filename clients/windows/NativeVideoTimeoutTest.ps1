param([Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$folder = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$coreRoot = Join-Path $PSScriptRoot '..\..\core'
$capture = New-Item -ItemType Directory -Path (Join-Path $folder 'Capture')
$probes = New-Item -ItemType Directory -Path (Join-Path $folder 'Probes')
Copy-Item (Join-Path $PSScriptRoot 'Probes\GpuProbe.cpp') $probes.FullName
Copy-Item (Join-Path $coreRoot 'include\SkydiveCore.h') $capture.FullName
$file = Join-Path $capture.FullName 'GpuVideo.cpp'
Copy-Item (Join-Path $PSScriptRoot 'Capture\GpuVideo.cpp') $file
$source = [IO.File]::ReadAllText($file)
$anchor = 'if (!encoder.credits) ++noCredit;'
$simulation = @'
if (!pattern) throw E_INVALIDARG;
        if (encoder.matched >= 1) {
            char value[2]{};
            if (GetEnvironmentVariableA("OSD_TEST_FAULT", value, 2) != 1) throw E_INVALIDARG;
            int fault = value[0] - '0';
            if (fault == 2) encoder.credits = 0;
            if (fault == 4) for (auto& entry : source.slots) entry.busy = true;
            if (fault == 6) { ++source.emptyPolls; Sleep(1); continue; }
            if (fault == 8) { ++source.staleFrames; Sleep(1); continue; }
        }
        if (!encoder.credits) ++noCredit;
'@
if ($source.IndexOf($anchor) -lt 0 -or $source.IndexOf($anchor) -ne $source.LastIndexOf($anchor)) {
    throw 'Expected one credit check in GpuVideo.cpp'
}
$source = $source.Replace($anchor,$simulation).Replace('wcscmp(argv[1], L"--primary")','1')
[IO.File]::WriteAllText($file,$source)
$exe = Join-Path $folder 'SyntheticTimeout.exe'
& (Join-Path $PSScriptRoot 'BuildCore.cmd') $folder
if ($LASTEXITCODE) { throw 'Rust core build failed' }
$core = Join-Path $coreRoot 'target\x86_64-pc-windows-msvc\release'
& cl.exe /nologo /std:c++20 /EHsc /O2 /fp:precise /utf-8 /DGPU_PROBE_OPTIMUS $file (Join-Path $PSScriptRoot 'Capture\GpuVendor.cpp') "/Fo$folder/" "/Fe$exe" /link (Join-Path $core 'SkydiveCore.dll.lib')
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
