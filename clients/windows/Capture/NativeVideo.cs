using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;

internal static partial class NativeVideo
{
    internal static readonly long DisplayTimeLeadLimit = Stopwatch.Frequency * 2;

    internal static bool BeyondDisplayTime(long stamp, long now) => stamp - now > DisplayTimeLeadLimit;

    internal sealed record Failure(string Site, string? Hresult, int? ExitCode, int Width, int Height,
        int Frames, bool Single, bool CompositeCursor, int Displays, Dictionary<string, long> Values)
    {
        internal static Failure? From(Exception? error)
        {
            for (; error != null; error = error.InnerException)
                if (error.Data[typeof(Failure)] is Failure failure) return failure;
            return null;
        }

        internal static Failure Read(string detail, int? exitCode, Size size, int frames, Source? source)
        {
            var values = new Dictionary<string, long>();
            string? site = null, code = null;
            using var reader = new StringReader(detail);
            while (reader.ReadLine() is { } line)
            {
                if (line == "adapter=WARP") values["warp"] = 1;
                if (line.StartsWith("encoder=h264_mf_software ", StringComparison.Ordinal)) values["softwareEncoder"] = 1;
                if (line.StartsWith("encoder=h264_mf ", StringComparison.Ordinal)) values["softwareEncoder"] = 0;
                if (line.StartsWith("failed=", StringComparison.Ordinal) || line.StartsWith("WinRT=", StringComparison.Ordinal))
                {
                    var token = line[(line.IndexOf('=') + 1)..].Split(' ', 2)[0];
                    if (token.Length == 8 && token.All(char.IsAsciiHexDigit))
                    {
                        code = token.ToUpperInvariant();
                        if (line.StartsWith("WinRT=", StringComparison.Ordinal)) site ??= "winrt";
                    }
                    continue;
                }
                if (!line.StartsWith("videoSite=", StringComparison.Ordinal) && !line.StartsWith("videoContext=1 ", StringComparison.Ordinal)) continue;
                var fields = line.Split(' ');
                if (fields[0] != "videoContext=1")
                {
                    var name = fields[0]["videoSite=".Length..];
                    if (name is not ("monitorVerify" or "monitorSelect" or "monitorInfo" or "clockInput" or "clockCounter" or
                        "clockLead" or "pipeWrite" or "thumbnailMonitor" or "displayLayout" or "thumbnailSize" or "thumbnailMissing" or
                        "thumbnailFrame" or "sourceSize" or "frameSize" or "textureSize" or "videoHr" or "sourceHr" or "captureClosed" or
                        "captureRefresh" or "captureTimeout" or "encoderTimeout" or "encoderSelect" or "encoderSubmit" or "encoderPoll" or
                        "snapshotTimeout" or "clockFrequency" or "timerCreate" or "timerSet" or "cursorSize" or "cursorLoad" or
                        "cursorInfo" or "cursorBitmap" or "sourceWindow" or "mediaStartup")) continue;
                    site = name;
                }
                foreach (var field in fields)
                {
                    if (field.Split('=', 2) is not [var key, var text] || key is not ("line" or "leadUs" or "limitUs" or
                        "frequency" or "expectedWidth" or "expectedHeight" or "actualWidth" or "actualHeight" or "format" or
                        "expectedFormat" or "emptyPolls" or "staleFrames" or "noCredit" or "noSlot" or "credits" or "submitted" or
                        "matched" or "skipped" or "unmatched" or "refreshFailures" or "sourceWidth" or "sourceHeight" or "refreshHz" or
                        "vendorId" or "deviceId")) continue;
                    if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)) values[key] = number;
                }
            }
            return new(site ?? (exitCode == null ? "pipeTimeout" : "helperExit"), code, exitCode, size.Width, size.Height,
                frames, source?.Single == true, source?.CompositeCursor == true, source?.Layout?.Displays.Count ?? 1, values);
        }
    }

    static int requests;
    public static void RequestKeyFrame() => Interlocked.Increment(ref requests);

    static long estimate;
    public static void SetEstimate(long bitrate) => Interlocked.Exchange(ref estimate, bitrate);

    static readonly Lazy<bool> softwareEncoderOnly = new(() => OperatingSystem.IsWindows() && HardwareEncoders() == 0);
    internal static bool SoftwareEncoderOnly => softwareEncoderOnly.Value;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    readonly record struct EncoderType(Guid Major, Guid Subtype);

    [System.Runtime.InteropServices.DllImport("mfplat.dll")]
    static extern int MFStartup(uint version, uint flags);

    [System.Runtime.InteropServices.DllImport("mfplat.dll")]
    static extern int MFShutdown();

    [System.Runtime.InteropServices.DllImport("mfplat.dll")]
    static extern int MFTEnumEx(Guid category, uint flags, IntPtr input, in EncoderType output, out IntPtr activates, out uint count);

    static long HardwareEncoders()
    {
        if (!System.Runtime.InteropServices.NativeLibrary.TryLoad("mfplat.dll", out var library)) return -1;
        System.Runtime.InteropServices.NativeLibrary.Free(library);
        const uint version = 0x00020070, lite = 1, hardware = 0x4, sortAndFilter = 0x40;
        var videoEncoder = new Guid("f79eac7d-e545-4387-bdee-d647d7bde42a");
        var output = new EncoderType(new Guid("73646976-0000-0010-8000-00aa00389b71"), new Guid("34363248-0000-0010-8000-00aa00389b71"));
        if (MFStartup(version, lite) < 0) return -1;
        try
        {
            if (MFTEnumEx(videoEncoder, hardware | sortAndFilter, IntPtr.Zero, output, out var activates, out uint count) < 0) return -1;
            for (int index = 0; index < count; index++)
                System.Runtime.InteropServices.Marshal.Release(System.Runtime.InteropServices.Marshal.ReadIntPtr(activates, index * IntPtr.Size));
            System.Runtime.InteropServices.Marshal.FreeCoTaskMem(activates);
            return count;
        }
        finally { MFShutdown(); }
    }

    static volatile bool agentPointer;
    /// <summary>
    /// While the agent drives the system pointer, macOS hides it, so its video
    /// shows only the model arrow. Here the system cursor stays on screen, so the helper leaves
    /// the captured cursor out of the video instead ('H'/'S'); a composited arrow is unchanged.
    /// </summary>
    public static bool AgentPointer { get => agentPointer; set => agentPointer = value; }

    internal static TimeProvider Time { get; set; } = TimeProvider.System;

    /// One encoded picture from the helper: Annex B, QPC capture time, IDR, and with thumbnails the
    /// 10-byte SVIEW payload the helper built for the pointer position it composed.
    internal delegate void Frame(byte[] data, long stamp, bool idr, byte[]? view);

    public static Task RunAsync(Size size, bool pattern, Func<bool> blue,
        Action<byte[], long> frame, CancellationToken token, Action<double>? encoded = null) =>
        RunSourceAsync(size, pattern, blue, (data, stamp, _, _) => frame(data, stamp), token, encoded: encoded);

    /// `Layout` composes the other displays as thumbnails (same layout as the C# side, both from core).
    /// `CompositeCursor` draws one arrow at the system pointer instead of capturing the system cursor.
    internal readonly record struct Source(Rectangle Bounds, string? DeviceName, bool Single = false,
        DisplayLayout? Layout = null, bool CompositeCursor = false, IReadOnlyList<string>? Tuning = null)
    {
        public void Tune(ProcessStartInfo start)
        {
            foreach (string argument in Tuning ?? []) start.ArgumentList.Add(argument);
        }

        public bool Card => Bounds.Width * 3L == Bounds.Height * 4L;

        public void Configure(ProcessStartInfo start, bool pattern, bool blue)
        {
            if (pattern && (DeviceName != null || Layout != null)) throw new ArgumentException("Pattern cannot select a display");
            if (!pattern) start.ArgumentList[0] = "--monitor";
            static string Text(long value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (int value in new[] { Bounds.Left, Bounds.Top, Bounds.Width, Bounds.Height })
                start.ArgumentList.Add(Text(value));
            start.ArgumentList.Add(DeviceName ?? "");
            start.ArgumentList.Add(Single ? "single" : "stream");
            start.ArgumentList.Add(blue ? "B" : "G");
            if (pattern) return;
            start.ArgumentList.Add(CompositeCursor ? "composite" : "system");
            if (Layout is not { } layout) return;
            if (layout.ActiveBounds != Bounds) throw new ArgumentException("Layout does not match the display");
            start.ArgumentList.Add(Text(layout.Strip));
            start.ArgumentList.Add(Text(layout.ActiveIndex));
            foreach (var display in layout.Displays)
                foreach (int value in new[] { display.Left, display.Top, display.Width, display.Height })
                    start.ArgumentList.Add(Text(value));
        }
    }

    static async Task RunSourceAsync(Size size, bool pattern, Func<bool> blue,
        Frame frame, CancellationToken token, Source? source = null,
        Func<bool>? refresh = null, Action? idle = null, Action<double>? encoded = null)
    {
        if (size.Width is <= 0 or > 8192 || size.Height is <= 0 or > 8192 ||
            ((size.Width | size.Height) & 1) != 0) throw new ArgumentOutOfRangeException(nameof(size));
        var helper = Path.Combine(AppContext.BaseDirectory, "NativeVideo.exe");
        if (!File.Exists(helper)) throw new IOException("缺少视频组件，请重新安装 OpenSkydive。");
        await StartAsync(helper, size, pattern, blue, frame, token, source, refresh, idle, encoded).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the one helper process. It takes the GPU that drives the display and measures the H.264
    /// encoders itself (hardware on that GPU, other GPUs, then Microsoft's software encoder), so a
    /// failure is not retried here; one before the first frame names what usually causes it.
    /// </summary>
    internal static async Task StartAsync(string path, Size size, bool pattern, Func<bool> blue,
        Frame frame, CancellationToken token, Source? source,
        Func<bool>? refresh, Action? idle, Action<double>? encoded = null)
    {
        bool started = false;
        try
        {
            await ReadAsync(path, size, pattern, blue, (data, stamp, idr, view) =>
            {
                started = true;
                frame(data, stamp, idr, view);
            }, token, source, refresh, idle, encoded).ConfigureAwait(false);
        }
        catch (Exception error) when (!started)
        {
            token.ThrowIfCancellationRequested();
            throw new IOException("无法启动屏幕视频。请检查 Windows 屏幕捕获权限和媒体功能（Windows N 版需要媒体功能包）。", error);
        }
    }

    internal static async Task ReadAsync(string path, Size size, bool pattern, Func<bool> blue,
        Frame frame, CancellationToken token, Source? source,
        Func<bool>? refresh, Action? idle, Action<double>? encoded = null)
    {
        var start = new ProcessStartInfo(path)
        {
            ArgumentList = { pattern ? "--pattern" : "--primary", size.Width.ToString(), size.Height.ToString() },
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        bool card = pattern && (source?.Card ?? size == new Size(640, 480));
        bool color = source != null && card && blue();
        source?.Configure(start, pattern, color);
        source?.Tune(start);
        if (encoded != null) start.Environment["SKYDIVE_PIPE_TIMING"] = "1";
        else start.Environment.Remove("SKYDIVE_PIPE_TIMING");
        var duration = new byte[sizeof(double)];
        string helper = $"{Path.GetFileName(path)} ({size.Width}x{size.Height})";
        using var process = Process.Start(start) ?? throw new IOException(helper);
        var errors = process.StandardError.ReadToEndAsync();
        var input = process.StandardInput.BaseStream;
        var output = process.StandardOutput.BaseStream;
        // With thumbnails each header also carries the frame's SVIEW payload.
        var header = new byte[source?.Layout != null ? 22 : 12];
        var annex = new ParameterSets();
        long previous = 0;
        int seen = Volatile.Read(ref requests);
        long rate = 0;
        bool hidden = false;
        int frames = 0;
        bool exchangingFrame = false;
        using var clock = new CancellationTokenSource(Timeout.InfiniteTimeSpan, Time);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, clock.Token);
        using var interrupt = timeout.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
        });
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                clock.CancelAfter(previous == 0 ? 10000 : 3000);
                int current = Volatile.Read(ref requests);
                bool next = card && blue();
                bool fresh = refresh?.Invoke() == true;
                bool agent = !pattern && agentPointer;
                long estimated = source?.Single == true ? 0 : Interlocked.Read(ref estimate);
                exchangingFrame = true;
                if (estimated != rate)
                {
                    var command = new byte[1 + sizeof(uint)];
                    command[0] = (byte)'Q';
                    BinaryPrimitives.WriteUInt32LittleEndian(command.AsSpan(1), (uint)Math.Clamp(estimated, 0, uint.MaxValue));
                    input.Write(command);
                    input.Flush();
                    rate = estimated;
                }
                if (next != color || current != seen || fresh || agent != hidden)
                {
                    if (agent != hidden) input.WriteByte((byte)(agent ? 'H' : 'S'));
                    hidden = agent;
                    if (next != color) input.WriteByte((byte)(next ? 'B' : 'G'));
                    if (fresh || current != seen) input.WriteByte((byte)(fresh ? 'R' : 'K'));
                    input.Flush();
                    color = next;
                    seen = current;
                }
                await output.ReadExactlyAsync(header, timeout.Token).ConfigureAwait(false);
                exchangingFrame = false;
                int length = BinaryPrimitives.ReadInt32LittleEndian(header);
                long stamp = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(4));
                if (source?.Single != true && previous > 0 && length == 0 && stamp == 0)
                {
                    idle?.Invoke();
                    continue;
                }
                if (length < 0 && encoded != null)
                {
                    length &= int.MaxValue;
                    exchangingFrame = true;
                    await output.ReadExactlyAsync(duration, timeout.Token).ConfigureAwait(false);
                    exchangingFrame = false;
                    double ms = BinaryPrimitives.ReadDoubleLittleEndian(duration);
                    if (double.IsFinite(ms) && ms >= 0) encoded(ms);
                }
                if (length is <= 0 or > 33554432 || stamp <= previous || BeyondDisplayTime(stamp, Stopwatch.GetTimestamp()))
                    throw new InvalidDataException("Invalid H264 length or capture time");
                byte[] data = GC.AllocateUninitializedArray<byte>(length);
                exchangingFrame = true;
                await output.ReadExactlyAsync(data, timeout.Token).ConfigureAwait(false);
                exchangingFrame = false;
                clock.CancelAfter(Timeout.Infinite);
                var packet = annex.Normalize(data, out bool idr);
                token.ThrowIfCancellationRequested();
                byte[]? view = header.Length == 22 && header[12] != 0 ? header[12..22] : null;
                frame(packet, stamp, idr, view);
                frames++;
                if (source?.Single == true) return;
                previous = stamp;
            }
        }
        catch (Exception error) when (timeout.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            var failure = new TimeoutException($"{helper} stopped producing H264 frames", error);
            failure.Data[typeof(Failure)] = Failure.Read("", null, size, frames, source);
            throw failure;
        }
        catch (IOException error) when (exchangingFrame)
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var detail = (await errors.ConfigureAwait(false)).Trim();
            var failure = new IOException($"{helper} ended (exit {process.ExitCode}): {detail}", error);
            failure.Data[typeof(Failure)] = Failure.Read(detail, process.ExitCode, size, frames, source);
            throw failure;
        }
        finally
        {
            interrupt.Dispose();
            input.Close();
            if (!process.WaitForExit(500)) process.Kill();
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
    }

    internal sealed class ParameterSets
    {
        byte[]? sps, pps;
        bool initialized;

        public byte[] Normalize(byte[] data) => Normalize(data, out _);

        public byte[] Normalize(byte[] data, out bool idr)
        {
            idr = false;
            bool slice = false, hasSps = false, hasPps = false;
            int start = 0, delimiterEnd = 0, spsEnd = 0;
            while (start < data.Length)
            {
                int payload = start;
                while (payload < data.Length && data[payload] == 0) payload++;
                if (payload - start < 2 || payload + 1 >= data.Length || data[payload++] != 1)
                    throw new InvalidDataException("Expected Annex B");
                int offset = data.AsSpan(payload).IndexOf([ (byte)0, (byte)0, (byte)1 ]);
                int end = offset < 0 ? data.Length : payload + offset;
                if (offset >= 0 && end > payload && data[end-1] == 0) end--;
                switch (data[payload] & 31)
                {
                    case 9 when start == 0: delimiterEnd = end; break;
                    case 7: sps = data[start..end]; hasSps = true; spsEnd = end; break;
                    case 8: pps = data[start..end]; hasPps = true; break;
                    case 5: idr = true; break;
                    case 1: slice = true; break;
                }
                start = end;
            }
            if ((!initialized || !slice) && !idr) throw new InvalidDataException("Missing H264 picture or initial IDR");
            if (!idr) return data;
            if (sps == null || pps == null) throw new InvalidDataException("IDR missing SPS/PPS");
            initialized = true;
            if (hasSps && hasPps) return data;
            int insert = hasSps ? spsEnd : delimiterEnd;
            ReadOnlySpan<byte> missingSps = hasSps ? [] : sps;
            ReadOnlySpan<byte> missingPps = hasPps ? [] : pps;
            return [..data.AsSpan(0, insert), ..missingSps, ..missingPps, ..data.AsSpan(insert)];
        }
    }
}
