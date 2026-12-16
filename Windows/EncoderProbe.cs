using System.Diagnostics;
using System.Text.Json;

static class EncoderProbe
{
    public static Task<string> Benchmark(string encoder, Size size, CancellationToken token)
    {
        var frames = new List<byte[]>();
        using var bitmap = new Bitmap(size.Width, size.Height);
        using var graphics = Graphics.FromImage(bitmap);
        using var font = new Font(FontFamily.GenericMonospace, 16);
        for (int index = 0; index < 60; index++)
        {
            token.ThrowIfCancellationRequested();
            graphics.Clear(Color.WhiteSmoke);
            for (int row = 0; row < size.Height; row += 32)
                graphics.DrawString($"OpenSkydive   frame {index:00}   row {row / 32:00}", font, Brushes.Black, 8, row);
            graphics.FillRectangle(Brushes.Blue, index * (size.Width - 120) / 60, size.Height / 2, 120, 80);
            using var buffer = new MemoryStream();
            bitmap.Save(buffer, System.Drawing.Imaging.ImageFormat.Png);
            frames.Add(buffer.ToArray());
        }
        return Run(encoder, size, frames, token);
    }

    public static async Task<string> Run(string encoder, Size size, List<byte[]> frames, CancellationToken token)
    {
        var executable = Environment.GetEnvironmentVariable("SKYDIVE_FFMPEG");
        if (!Path.IsPathFullyQualified(executable ?? "") || !File.Exists(executable))
            throw new IOException("Set SKYDIVE_FFMPEG to the absolute path of a trusted ffmpeg.exe");
        string codec = encoder == "--amf" ? "h264_amf -usage ultralowlatency -quality speed" :
            "h264_nvenc -preset p1 -tune ull -zerolatency 1";
        var start = new ProcessStartInfo(executable,
            "-hide_banner -loglevel error -f image2pipe -framerate 60 -c:v png -i pipe:0 " +
            "-vf format=nv12,loop=loop=39:size=60:start=0 -fps_mode passthrough -frames:v 2400 " +
            $"-c:v {codec} -b:v 4M -g 120 -bf 0 -flush_packets 1 -f framecrc pipe:1")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        var clock = Stopwatch.StartNew();
        using var process = Process.Start(start) ?? throw new IOException("FFmpeg unavailable");
        using var registration = token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
        });
        var errors = process.StandardError.ReadToEndAsync(token);
        async Task Feed()
        {
            await using var input = process.StandardInput.BaseStream;
            foreach (var frame in frames) await input.WriteAsync(frame, token).ConfigureAwait(false);
        }
        var feed = Feed();
        int packets = 0;
        double firstMs = 0, warmMs = 0, endMs = 0;
        while (await process.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is string line)
        {
            if (line.StartsWith('#') || string.IsNullOrWhiteSpace(line)) continue;
            packets++;
            if (packets == 1) firstMs = clock.Elapsed.TotalMilliseconds;
            if (packets == 400) warmMs = clock.Elapsed.TotalMilliseconds;
            if (packets == 2400) endMs = clock.Elapsed.TotalMilliseconds;
        }
        await process.WaitForExitAsync(token).ConfigureAwait(false);
        string error = await errors.ConfigureAwait(false);
        if (process.ExitCode != 0 || packets != 2400)
            throw new IOException($"FFmpeg exit={process.ExitCode} packets={packets} {error}");
        await feed.ConfigureAwait(false);
        return JsonSerializer.Serialize(new { encoder, source = $"{size.Width}x{size.Height}", packets,
            firstMs, warmMs, steadyMs = endMs - warmMs, steadyFps = 2000000 / (endMs - warmMs) });
    }
}
