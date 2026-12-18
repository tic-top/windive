using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

sealed class TailRtcOutbox
{
    const int VideoLimit = 6;
    const int MediaLimit = VideoLimit + 4;
    readonly Channel<(byte[] Data, NativeAudioSender? Audio)> pending = Channel.CreateBounded<(byte[], NativeAudioSender?)>(MediaLimit + 64);
    uint nextSample;

    public ChannelReader<(byte[] Data, NativeAudioSender? Audio)> Reader => pending.Reader;
    public void Close() => pending.Writer.TryComplete();

    public void Send(string json)
    {
        if (Encoding.UTF8.GetByteCount(json) > 65536) throw new ArgumentException("RTC message exceeds 64 KiB.");
        if (!pending.Writer.TryWrite((JsonSerializer.SerializeToUtf8Bytes(new { type = "data", text = json }), null)))
            throw new InvalidOperationException("RTC control queue full or closed.");
    }

    public bool TryPush(byte[] annexB, long timestampUs) => Reader.Count < VideoLimit &&
        pending.Writer.TryWrite((JsonSerializer.SerializeToUtf8Bytes(new { type = "encoded", annexB, timestampUs }), null));

    public void PushAudio(NativeAudioSender source) => source.Pump((mono, gap) =>
    {
        uint timestamp = unchecked(nextSample + gap);
        nextSample = unchecked(timestamp + NativeAudioSender.FrameSamples);
        if (Reader.Count >= MediaLimit) return;
        var samples = new byte[NativeAudioSender.FrameSamples * 4];
        for (int index = 0; index < mono.Length; index++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(index * 4), mono[index]);
            BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(index * 4 + 2), mono[index]);
        }
        pending.Writer.TryWrite((JsonSerializer.SerializeToUtf8Bytes(new { type = "pcm", samples, timestamp }), source));
    });
}

sealed class TailRtcPeer : IRealtimePeer
{
    readonly bool local, sendAudio;
    readonly string? executable;
    readonly Func<ProcessStartInfo, Process?>? processLauncher;
    readonly NativeMicrophone microphone;
    readonly CancellationTokenSource lifetime = new();
    readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TailRtcOutbox outgoing = new();
    readonly object videoLock = new();
    Task worker = Task.CompletedTask;
    long lastUs = -1;
    int started, stopped;

    public event Action<string>? Message;
    public event Action<Exception>? Failed;
    public event Action? KeyFrameRequested;
    public event Action<byte[]>? Opus;

    public TailRtcPeer(bool local, string? executable = null, bool sendAudio = false, Func<INativeAudioInput>? openInput = null,
        Func<ProcessStartInfo, Process?>? processLauncher = null)
    {
        this.local = local;
        this.executable = executable;
        this.sendAudio = sendAudio;
        this.processLauncher = processLauncher;
        microphone = new(openInput, () => ready.Task.IsCompletedSuccessfully && !lifetime.IsCancellationRequested, outgoing.PushAudio, Fail);
    }

    public async Task StartAsync(Func<string, Task<string>> signal, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(lifetime.IsCancellationRequested, this);
        if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("RTC already started.");
        token.ThrowIfCancellationRequested();
        worker = RunAsync(signal);
        try
        {
            await ready.Task.WaitAsync(token).ConfigureAwait(false);
            if (sendAudio) microphone.Ready(token);
        }
        catch { Dispose(); throw; }
    }

    Process StartHelper()
    {
        var start = new ProcessStartInfo(executable ?? Path.Combine(AppContext.BaseDirectory, "windive-rtc.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false, true)
        };
        if (!sendAudio) start.ArgumentList.Add("--recv-audio-only");
        start.Environment.Clear();
        if (Environment.GetEnvironmentVariable("SystemRoot") is { } root) start.Environment["SystemRoot"] = root;
        if (!local)
        {
            start.ArgumentList.Add("--bind");
            start.ArgumentList.Add("auto");
        }
        if (!File.Exists(start.FileName)) throw new IOException("缺少 windive-rtc.exe，请将统一 RTC 组件放在应用目录。");
        return (processLauncher == null ? Process.Start(start) : processLauncher(start)) ?? throw new IOException("Cannot start windive-rtc.");
    }

    async Task RunAsync(Func<string, Task<string>> signal)
    {
        try
        {
            using var process = StartHelper();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            using var interrupt = timeout.Token.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
            });
            try
            {
                process.BeginErrorReadLine();
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var offer = await ReadAsync(process, timeout.Token).ConfigureAwait(false);
                if (offer.GetProperty("type").GetString() != "offer" || offer.GetProperty("sdp").GetString() is not string description ||
                    !description.StartsWith("v=0", StringComparison.Ordinal)) throw new IOException("Expected RTC offer.");
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var sdp = await signal(description).WaitAsync(timeout.Token).ConfigureAwait(false);
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { type = "answer", sdp })).ConfigureAwait(false);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var response = await ReadAsync(process, timeout.Token).ConfigureAwait(false);
                if (response.GetProperty("type").GetString() != "ready") throw new IOException("Expected RTC ready.");
                timeout.CancelAfter(Timeout.Infinite);
                ready.TrySetResult();
                var reader = ReceiveAsync(process, timeout.Token);
                var writer = WriteAsync(process, timeout.Token);
                var completed = await Task.WhenAny(reader, writer).ConfigureAwait(false);
                timeout.Cancel();
                await Task.WhenAll(reader, writer).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                await completed.ConfigureAwait(false);
            }
            finally
            {
                timeout.Cancel();
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            if (Volatile.Read(ref stopped) != 0) return;
            if (error is OperationCanceledException) error = new TimeoutException("windive-rtc timed out.");
            if (!ready.TrySetException(error)) Fail(error);
        }
    }

    static async Task<JsonElement> ReadAsync(Process process, CancellationToken token)
    {
        var line = await process.StandardOutput.ReadLineAsync(token).ConfigureAwait(false);
        if (line == null) throw new EndOfStreamException("windive-rtc ended unexpectedly.");
        return JsonSerializer.Deserialize<JsonElement>(line);
    }

    async Task ReceiveAsync(Process process, CancellationToken token)
    {
        while (true)
        {
            var reply = await ReadAsync(process, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref stopped) != 0) continue;
            switch (reply.GetProperty("type").GetString())
            {
                case "data": Message?.Invoke(reply.GetProperty("text").GetString()!); break;
                case "audio": Opus?.Invoke(reply.GetProperty("opus").GetBytesFromBase64()); break;
                case "keyframe": KeyFrameRequested?.Invoke(); break;
                default: throw new InvalidDataException("Unknown RTC event.");
            }
        }
    }

    async Task WriteAsync(Process process, CancellationToken token)
    {
        var stream = process.StandardInput.BaseStream;
        byte[] newline = [(byte)'\n'];
        await foreach (var (data, audio) in outgoing.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            if (audio?.Stopped == true) continue;
            await stream.WriteAsync(data, token).AsTask().WaitAsync(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
            await stream.WriteAsync(newline, token).AsTask().WaitAsync(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
        }
        process.StandardInput.Close();
        await process.WaitForExitAsync(token).ConfigureAwait(false);
    }

    public void Send(string json)
    {
        if (!ready.Task.IsCompletedSuccessfully || Volatile.Read(ref stopped) != 0)
            throw new InvalidOperationException("RTC is not ready.");
        outgoing.Send(json);
    }

    public bool TryPush(byte[] annexB, long captureTicks)
    {
        if (annexB.Length == 0 || !ready.Task.IsCompletedSuccessfully || Volatile.Read(ref stopped) != 0) return false;
        if (annexB.Length > 8 * 1024 * 1024) throw new InvalidDataException("RTC frame exceeds 8 MiB.");
        lock (videoLock)
        {
            var timestampUs = (long)((Int128)captureTicks * 1_000_000 / Stopwatch.Frequency);
            if (timestampUs <= lastUs || lastUs >= 0 && (Int128)timestampUs * 9 / 100 == (Int128)lastUs * 9 / 100) return false;
            if (outgoing.TryPush(annexB, timestampUs))
            {
                lastUs = timestampUs;
                return true;
            }
        }
        KeyFrameRequested?.Invoke();
        return false;
    }

    public bool MicrophoneEnabled => microphone.Enabled;
    public double MicrophoneLevel => microphone.Level;
    public void SetMicrophoneEnabled(bool enabled) => microphone.SetEnabled(enabled);

    public void Dispose() => Stop(null);
    public ValueTask DisposeAsync()
    {
        Dispose();
        return new ValueTask(worker);
    }
    void Fail(Exception error) => Stop(error);

    void Stop(Exception? error)
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return;
        microphone.Dispose();
        if (error == null && ready.Task.IsCompletedSuccessfully) lifetime.CancelAfter(TimeSpan.FromSeconds(1));
        else lifetime.Cancel();
        outgoing.Close();
        ready.TrySetException(new ObjectDisposedException(nameof(TailRtcPeer)));
        if (error != null) Failed?.Invoke(error);
    }
}
