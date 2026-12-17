using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing;

internal static partial class NativeVideo
{
    static int requests;
    public static void RequestKeyFrame() => Interlocked.Increment(ref requests);

    static volatile bool agentPointer;
    /// <summary>
    /// While the agent drives the system pointer, macOS hides it, so its video
    /// shows only the model arrow. Here the system cursor stays on screen, so the helper leaves
    /// the captured cursor out of the video instead ('H'/'S'); a composited arrow is unchanged.
    /// </summary>
    public static bool AgentPointer { get => agentPointer; set => agentPointer = value; }

    /// One encoded picture from the helper: Annex B, QPC capture time, IDR, and with thumbnails the
    /// 10-byte SVIEW payload the helper built for the pointer position it composed.
    internal delegate void Frame(byte[] data, long stamp, bool idr, byte[]? view);

    public static Task RunAsync(Size size, bool pattern, Func<bool> blue,
        Action<byte[], long> frame, CancellationToken token, Action<double>? encoded = null) =>
        RunSourceAsync(size, pattern, blue, (data, stamp, _, _) => frame(data, stamp), token, encoded: encoded);

    /// `Layout` composes the other displays as thumbnails (same layout as the C# side, both from core).
    /// `CompositeCursor` draws one arrow at the system pointer instead of capturing the system cursor.
    internal readonly record struct Source(Rectangle Bounds, string? DeviceName, bool Single = false,
        DisplayLayout? Layout = null, bool CompositeCursor = false)
    {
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
        string Helper(string file) => Path.Combine(AppContext.BaseDirectory, file);
        var nvidia = Helper("NativeVideoNVIDIA.exe");
        var standard = Helper("NativeVideoAMD.exe");
        var softwareOnly = Environment.GetEnvironmentVariable("SKYDIVE_VIDEO_ENCODER") == "software";
        await StartEncoder(nvidia, standard, softwareOnly, token, (path, software, started) =>
            ReadAsync(path, size, pattern, blue, (data, stamp, idr, view) =>
            {
                started();
                frame(data, stamp, idr, view);
            }, token, source, refresh, idle, encoded, software)).ConfigureAwait(false);
    }

    sealed class EncoderOutputFailure(string message, Exception cause) : IOException(message, cause);

    internal static async Task StartEncoder(string nvidia, string standard, bool softwareOnly, CancellationToken token,
        Func<string, bool, Action, Task> run)
    {
        var failures = new List<Exception>();
        var fallback = File.Exists(standard) ? standard : nvidia;
        if (!File.Exists(fallback)) throw new IOException("缺少视频组件，请重新安装 OpenSkydive。");
        foreach (var (path, software) in new[] { (nvidia, false), (standard, false), (fallback, true) })
        {
            token.ThrowIfCancellationRequested();
            if ((!software && softwareOnly) || !File.Exists(path)) continue;
            bool started = false;
            try
            {
                await run(path, software, () => started = true).ConfigureAwait(false);
                return;
            }
            catch (EncoderOutputFailure failure) when (started)
            {
                token.ThrowIfCancellationRequested();
                try { await run(fallback, true, () => { }).ConfigureAwait(false); }
                catch (IOException retry) when (!token.IsCancellationRequested)
                {
                    throw new IOException($"{failure.Message}\nSoftware recovery failed: {retry.Message}", retry);
                }
                return;
            }
            catch (Exception error) when (!started)
            {
                token.ThrowIfCancellationRequested();
                failures.Add(error);
            }
        }
        throw new IOException("无法启动屏幕视频。请检查 Windows 屏幕捕获权限和媒体功能（Windows N 版需要媒体功能包）。",
            new AggregateException("H.264 startup failed", failures));
    }

    internal static async Task ReadAsync(string path, Size size, bool pattern, Func<bool> blue,
        Frame frame, CancellationToken token, Source? source,
        Func<bool>? refresh, Action? idle, Action<double>? encoded = null, bool software = false)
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
        if (software) start.Environment["SKYDIVE_VIDEO_ENCODER"] = "software";
        else start.Environment.Remove("SKYDIVE_VIDEO_ENCODER");
        if (encoded != null) start.Environment["SKYDIVE_PIPE_TIMING"] = "1";
        else start.Environment.Remove("SKYDIVE_PIPE_TIMING");
        var duration = new byte[sizeof(double)];
        string helper = $"{Path.GetFileName(path)} ({(software ? "software" : "hardware")}, {size.Width}x{size.Height})";
        using var process = Process.Start(start) ?? throw new IOException(helper);
        var errors = process.StandardError.ReadToEndAsync();
        var input = process.StandardInput.BaseStream;
        var output = process.StandardOutput.BaseStream;
        // With thumbnails each header also carries the frame's SVIEW payload.
        var header = new byte[source?.Layout != null ? 22 : 12];
        var annex = new ParameterSets();
        long previous = 0;
        int seen = Volatile.Read(ref requests);
        bool hidden = false;
        bool exchangingHeader = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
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
                timeout.CancelAfter(previous == 0 ? 10000 : 3000);
                int current = Volatile.Read(ref requests);
                bool next = card && blue();
                bool fresh = refresh?.Invoke() == true;
                bool agent = !pattern && agentPointer;
                exchangingHeader = true;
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
                exchangingHeader = false;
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
                    await output.ReadExactlyAsync(duration, timeout.Token).ConfigureAwait(false);
                    double ms = BinaryPrimitives.ReadDoubleLittleEndian(duration);
                    if (double.IsFinite(ms) && ms >= 0) encoded(ms);
                }
                if (length is <= 0 or > 33554432 || stamp <= previous || stamp > Stopwatch.GetTimestamp())
                    throw new InvalidDataException("Invalid H264 length or capture time");
                byte[] data = GC.AllocateUninitializedArray<byte>(length);
                await output.ReadExactlyAsync(data, timeout.Token).ConfigureAwait(false);
                timeout.CancelAfter(Timeout.Infinite);
                var packet = annex.Normalize(data, out bool idr);
                token.ThrowIfCancellationRequested();
                byte[]? view = header.Length == 22 && header[12] != 0 ? header[12..22] : null;
                frame(packet, stamp, idr, view);
                if (source?.Single == true) return;
                previous = stamp;
            }
        }
        catch (Exception error) when (timeout.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            throw new TimeoutException($"{helper} stopped producing H264 frames", error);
        }
        catch (IOException error) when (exchangingHeader)
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var detail = (await errors.ConfigureAwait(false)).Trim();
            string message = $"{helper} ended (exit {process.ExitCode}): {detail}";
            if (process.ExitCode == 3 && detail.Contains("H264 output: ", StringComparison.Ordinal))
                throw new EncoderOutputFailure(message, error);
            throw new IOException(message, error);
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
            int start = 0;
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
                    case 7: sps = data[start..end]; hasSps = true; break;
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
            return hasSps && hasPps ? data : [..sps, ..pps, ..data];
        }
    }
}
