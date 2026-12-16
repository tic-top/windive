using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;

sealed class NativeDecoder : IDisposable
{
    const int Width = 640, Height = 480;
    static readonly byte[] AviHeader = MakeAviHeader();
    static readonly byte[] PpmHeader = Encoding.ASCII.GetBytes($"P6\n{Width} {Height}\n255\n");
    readonly Channel<byte[]> frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
    {
        SingleReader = true
    });
    readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public NativeDecoder(Action<bool> color, Action<Exception> failed)
    {
        ArgumentNullException.ThrowIfNull(color);
        ArgumentNullException.ThrowIfNull(failed);
        _ = Task.Run(() => Run(color, failed));
    }

    public void Push(byte[] annexB)
    {
        ArgumentNullException.ThrowIfNull(annexB);
        ObjectDisposedException.ThrowIf(stopped.Task.IsCompleted, this);
        var nal = 0;
        while (nal < annexB.Length && annexB[nal] == 0) nal++;
        if (nal < 2 || nal >= annexB.Length - 1 || annexB[nal] != 1)
            throw new ArgumentException("Expected one complete H.264 Annex B access unit", nameof(annexB));
        if (!frames.Writer.TryWrite((byte[])annexB.Clone()))
        {
            ObjectDisposedException.ThrowIf(stopped.Task.IsCompleted, this);
            throw new InvalidOperationException("FFmpeg decoder input queue is full");
        }
    }

    public void Dispose()
    {
        stopped.TrySetResult();
        frames.Writer.TryComplete();
    }

    async Task Run(Action<bool> color, Action<Exception> failed)
    {
        try
        {
            if (stopped.Task.IsCompleted) return;
            var start = new ProcessStartInfo(FindFfmpeg())
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false)
            };
            string[] arguments = ["-nostdin", "-hide_banner", "-loglevel", "error", "-xerror",
                "-probesize", "32", "-analyzeduration", "1", "-fpsprobesize", "0",
                "-flags", "+low_delay", "-threads", "1", "-fflags", "+noparse+nofillin",
                "-f", "avi", "-i", "pipe:0", "-map", "0:v:0", "-noautoscale",
                "-threads", "1", "-fps_mode", "passthrough", "-c:v", "ppm",
                "-pix_fmt", "rgb24", "-flush_packets", "1", "-f", "image2pipe", "pipe:1"];
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new IOException("FFmpeg unavailable");
            using var input = process.StandardInput;
            using var output = process.StandardOutput;
            using var errorOutput = process.StandardError;
            var errors = errorOutput.ReadToEndAsync();
            var writing = WriteFrames(input.BaseStream);
            var reading = ReadFrames(output.BaseStream, color);
            Exception? failure = null;
            try
            {
                var finished = await Task.WhenAny(stopped.Task, writing, reading).ConfigureAwait(false);
                if (finished != stopped.Task)
                {
                    await finished.ConfigureAwait(false);
                    failure = new IOException("FFmpeg decoder stopped unexpectedly");
                }
            }
            catch (Exception error) { failure = error; }
            finally
            {
                frames.Writer.TryComplete();
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync().ConfigureAwait(false);
                try { await Task.WhenAll(reading, writing).ConfigureAwait(false); }
                catch (Exception) when (failure != null || stopped.Task.IsCompleted) { }
            }
            var diagnostic = (await errors.ConfigureAwait(false)).Trim();
            if (failure != null)
                throw diagnostic.Length == 0 ? failure : new IOException($"FFmpeg: {diagnostic}", failure);
        }
        catch (Exception error)
        {
            if (stopped.TrySetResult()) failed(error);
        }
        finally
        {
            frames.Writer.TryComplete();
            while (frames.Reader.TryRead(out _)) { }
        }
    }

    static string FindFfmpeg()
    {
        var executable = Environment.GetEnvironmentVariable("SKYDIVE_FFMPEG");
        if (executable != null)
        {
            if (Path.IsPathFullyQualified(executable) && File.Exists(executable)) return executable;
            throw new IOException("Set SKYDIVE_FFMPEG to the absolute path of a trusted FFmpeg executable");
        }
        var name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathFullyQualified(directory)) continue;
            var candidate = Path.Combine(directory, name);
            if (File.Exists(candidate)) return candidate;
        }
        throw new IOException("FFmpeg not found on PATH; set SKYDIVE_FFMPEG to a trusted absolute path");
    }

    static byte[] MakeAviHeader()
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        void Tag(string value) => writer.Write(Encoding.ASCII.GetBytes(value));
        void Fields(params int[] values)
        {
            foreach (var value in values) writer.Write(value);
        }

        Tag("RIFF"); Fields(0x7ffffff0); Tag("AVI ");
        Tag("LIST"); Fields(192); Tag("hdrl");
        Tag("avih"); Fields(56, 16667, 0, 0, 0, 0, 0, 1, 0, Width, Height, 0, 0, 0, 0);
        Tag("LIST"); Fields(116); Tag("strl");
        Tag("strh"); Fields(56); Tag("vids"); Tag("H264");
        Fields(0, 0, 0, 1, 60, 0, 0, 0, -1, 0, 0, (Height << 16) | Width);
        Tag("strf"); Fields(40, 40, Width, Height, (24 << 16) | 1); Tag("H264");
        Fields(0, 0, 0, 0, 0);
        Tag("LIST"); Fields(0x7ffff000); Tag("movi");
        return buffer.ToArray();
    }

    async Task WriteFrames(Stream input)
    {
        await input.WriteAsync(AviHeader).ConfigureAwait(false);
        var chunk = "00dc\0\0\0\0"u8.ToArray();
        var padding = new byte[1];
        await foreach (var frame in frames.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (stopped.Task.IsCompleted) break;
            BinaryPrimitives.WriteInt32LittleEndian(chunk.AsSpan(4), frame.Length);
            await input.WriteAsync(chunk).ConfigureAwait(false);
            await input.WriteAsync(frame).ConfigureAwait(false);
            if ((frame.Length & 1) != 0) await input.WriteAsync(padding).ConfigureAwait(false);
            await input.FlushAsync().ConfigureAwait(false);
        }
    }

    async Task ReadFrames(Stream output, Action<bool> color)
    {
        var header = new byte[PpmHeader.Length];
        var pixels = new byte[Width * Height * 3];
        while (!stopped.Task.IsCompleted)
        {
            await output.ReadExactlyAsync(header).ConfigureAwait(false);
            if (!header.AsSpan().SequenceEqual(PpmHeader))
                throw new InvalidDataException($"Expected a {Width}x{Height} RGB frame from FFmpeg");
            await output.ReadExactlyAsync(pixels).ConfigureAwait(false);
            bool green = Matches(pixels, 410, 295, 140, 85, false);
            bool blue = Matches(pixels, 145, 130, 125, 90, true);
            if (green != blue && !stopped.Task.IsCompleted) color(blue);
        }
    }

    static bool Matches(byte[] pixels, int left, int top, int width, int height, bool blue)
    {
        int matches = 0, samples = 0;
        for (int row = top + 5; row < top + height - 5; row += 5)
        for (int column = left + 5; column < left + width - 5; column += 5)
        {
            int offset = (row * Width + column) * 3;
            int green = pixels[offset + 1], blueValue = pixels[offset + 2];
            int target = blue ? blueValue : green;
            int other = blue ? green : blueValue;
            if (target >= 90 && target >= pixels[offset] + 50 && target >= other + 50) matches++;
            samples++;
        }
        return matches * 10 >= samples * 9;
    }
}
