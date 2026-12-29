using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

readonly record struct TailRtcFrame(byte Type, byte[] Data, long Timestamp = 0, NativeAudioSender? Audio = null, bool Bulk = false)
{
    const int ControlLimit = 1024 * 1024;
    public const int VideoLimit = 8 * 1024 * 1024;

    public static TailRtcFrame Control(object value) => new(0, JsonSerializer.SerializeToUtf8Bytes(value));

    public JsonElement ParseControl() => Type == 0 ? JsonSerializer.Deserialize<JsonElement>(Data) :
        throw new InvalidDataException("Expected RTC control frame.");

    public static async Task<TailRtcFrame> ReadAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[5];
        await FillAsync(stream, header, "header", token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
        long timestamp = 0;
        switch (header[0])
        {
            case 0 when length is > 0 and <= ControlLimit:
                break;
            case 3 when length is > 4 and <= 4 + 1275:
                length -= 4;
                await FillAsync(stream, header.AsMemory(1), "audio timestamp", token).ConfigureAwait(false);
                timestamp = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(1));
                break;
            default: throw new InvalidDataException("Invalid RTC response type or length.");
        }
        var data = GC.AllocateUninitializedArray<byte>(length);
        await FillAsync(stream, data, $"type {header[0]} body", token).ConfigureAwait(false);
        return new(header[0], data, timestamp);
    }

    static async Task FillAsync(Stream stream, Memory<byte> buffer, string part, CancellationToken token)
    {
        int read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, token).ConfigureAwait(false);
        if (read < buffer.Length) throw new EndOfStreamException($"RTC frame {part} ended after {read} of {buffer.Length} bytes.");
    }

    public Task WriteAsync(Stream stream, CancellationToken token)
    {
        int prefix = Type switch
        {
            0 when Data.Length is > 0 and <= ControlLimit => 0,
            1 when Data.Length is > 0 and <= VideoLimit && Timestamp >= 0 => 8,
            2 when Data.Length == NativeAudioSender.FrameSamples * 4 => 4,
            3 when Data.Length is > 0 and <= 1200 => 4,
            _ => throw new InvalidDataException("Invalid RTC request type or length.")
        };
        return WriteRawAsync(stream, Type, Data, token, prefix, Timestamp);
    }

    public static async Task WriteRawAsync(Stream stream, byte type, ReadOnlyMemory<byte> body, CancellationToken token,
        int prefix = 0, long timestamp = 0)
    {
        var header = new byte[5 + prefix];
        header[0] = type;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), checked(body.Length + prefix));
        if (prefix == 8) BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(5), timestamp);
        if (prefix == 4) BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(5), checked((uint)timestamp));
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(body, token).ConfigureAwait(false);
    }
}

sealed class TailRtcOutbox
{
    const int VideoLimit = 6;
    const int AudioLimit = 30 * NativeAudioSender.Rate / NativeAudioSender.FrameSamples;
    const int ControlLimit = 64;
    readonly Channel<TailRtcFrame> pending = Channel.CreateUnbounded<TailRtcFrame>();
    uint nextSample;

    readonly object gate = new();
    int videos, audios, controls, peakVideos, droppedVideos;

    public Action? FirstSample { get; set; }

    public async IAsyncEnumerable<TailRtcFrame> ReadAllAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token = default)
    {
        await foreach (var frame in pending.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            try { yield return frame; }
            finally
            {
                lock (gate)
                {
                    if (frame is { Type: 0, Bulk: false }) controls--;
                    if (frame.Type == 1) videos--;
                    if (frame.Type == 2) audios--;
                }
            }
        }
    }
    public void Close() => pending.Writer.TryComplete();

    public void Send(string json)
    {
        if (Encoding.UTF8.GetByteCount(json) > 65536) throw new ArgumentException("RTC message exceeds 64 KiB.");
        Send(TailRtcFrame.Control(new { type = "data", text = json }));
    }

    public void SendHistory(string json)
    {
        if (Encoding.UTF8.GetByteCount(json) > 65536) throw new ArgumentException("RTC message exceeds 64 KiB.");
        if (!pending.Writer.TryWrite(TailRtcFrame.Control(new { type = "history", text = json }) with { Bulk = true }))
            throw new InvalidOperationException("RTC control queue closed.");
    }

    public void SeekBitrate(long maximum) => Send(TailRtcFrame.Control(new { type = "videoRate", maximum }));

    public void Record(byte[] command) => Send(new TailRtcFrame(0, command));

    public void FinishRecording(double seconds) => Send(TailRtcFrame.Control(new { type = "finish", seconds }));

    void Send(TailRtcFrame frame)
    {
        lock (gate)
        {
            if (controls >= ControlLimit || !pending.Writer.TryWrite(frame))
                throw new InvalidOperationException("RTC control queue full or closed.");
            controls++;
        }
    }

    public int PeakVideos { get { lock (gate) return peakVideos; } }
    public int DroppedVideos { get { lock (gate) return droppedVideos; } }
    public void ResetAdmission()
    {
        lock (gate)
        {
            peakVideos = videos;
            droppedVideos = 0;
        }
    }

    public bool TryPush(byte[] annexB, long timestampUs)
    {
        lock (gate)
        {
            if (videos >= VideoLimit || !pending.Writer.TryWrite(new(1, annexB, timestampUs)))
            {
                droppedVideos++;
                return false;
            }
            videos++;
            if (videos > peakVideos) peakVideos = videos;
            return true;
        }
    }

    bool audioOverflowed;
    double microphoneVolume = 1;
    internal Action? AudioOverflowed { get; set; }
    internal double MicrophoneVolume { set => Volatile.Write(ref microphoneVolume, value); }

    public void PushAudio(NativeAudioSender source) => source.Pump((mono, gap) =>
    {
        FirstSample?.Invoke();
        FirstSample = null;
        uint timestamp = unchecked(nextSample + gap);
        nextSample = unchecked(timestamp + NativeAudioSender.FrameSamples);
        MicrophoneAudio.Amplify(mono, Volatile.Read(ref microphoneVolume));
        var samples = new byte[NativeAudioSender.FrameSamples * 4];
        for (int index = 0; index < mono.Length; index++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(index * 4), mono[index]);
            BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(index * 4 + 2), mono[index]);
        }
        lock (gate)
        {
            if (MicrophoneAudio.Admits((uint)audios * NativeAudioSender.FrameSamples, NativeAudioSender.FrameSamples))
            {
                if (pending.Writer.TryWrite(new(2, samples, timestamp, source))) audios++;
                return;
            }
            if (audioOverflowed) return;
            audioOverflowed = true;
        }
        AudioOverflowed?.Invoke();
    });
}

sealed class TailRtcPeer : IRealtimePeer
{
    readonly bool local, sendAudio;
    readonly string? executable;
    readonly Func<ProcessStartInfo, Process?>? processLauncher;
    readonly DefaultMicrophone microphone;
    readonly CancellationTokenSource lifetime = new();
    readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TailRtcOutbox outgoing = new();
    readonly object videoLock = new();
    readonly TaskCompletionSource<Func<string, Task<string>>> signaling = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource<string> offered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    const int HelperErrorLines = 4, HelperErrorChars = 300;
    readonly Queue<string> helperErrors = new();
    Task worker = Task.CompletedTask;
    bool prepared, collectVideoStats;
    volatile bool helperExited;
    long lastUs = -1, preparedAt;
    int started, stopped;

    internal event Action<string, long>? VideoStats;
    internal event Action<double, double>? VideoWritten;
    internal event Action? VideoRejected;
    public event Action<string>? Message;
    public event Action<Exception>? Failed;
    public event Action? KeyFrameRequested;
    public event Action<long>? BitrateEstimated;
    public event Action<byte[]>? Opus;
    public event Action<bool>? IceChanged;
    public event Action<bool>? SlowConnectionChanged;
    volatile bool recorded;
    public event Action<string?>? RecordingFailed;

    public TailRtcPeer(bool local, string? executable = null, bool sendAudio = false, Func<INativeAudioInput>? openInput = null,
        Func<ProcessStartInfo, Process?>? processLauncher = null, IMicrophoneDevices? devices = null)
    {
        this.local = local;
        this.executable = executable;
        this.sendAudio = sendAudio;
        this.processLauncher = processLauncher;
        outgoing.AudioOverflowed = () => Task.Run(() => Fail(new IOException("30 秒的麦克风音频没有发出，请重新连接。")));
        devices ??= openInput == null && OperatingSystem.IsWindows() ? new SystemMicrophoneDevices() : new SyntheticMicrophoneDevices();
        microphone = new(openInput ?? (() => new NativeAudioInput()), devices, () => ready.Task.IsCompletedSuccessfully && !lifetime.IsCancellationRequested, outgoing.PushAudio, Fail);
    }

    public Action<string>? VoiceTiming { get; set; }
    public (double Candidates, double Channel) Limits { get; init; } = (10, 30);
    internal int PeakVideoQueue => outgoing.PeakVideos;
    internal int DroppedVideos => outgoing.DroppedVideos;
    internal void ResetAdmission() => outgoing.ResetAdmission();
    public bool Reserving { get; init; }
    internal Task<string> Offer => offered.Task;
    public bool Prepared => prepared;
    public TimeSpan OfferLifetime { get; init; } = TimeSpan.FromSeconds(8);
    internal TimeProvider Time { get => microphone.Time; init => microphone.Time = value; }
    public bool Expired => prepared && !CanReuse;
    public bool CanReuse => prepared && (OfferLifetime == Timeout.InfiniteTimeSpan || Time.GetElapsedTime(preparedAt) < OfferLifetime) && !helperExited && !worker.IsCompleted && !ready.Task.IsCompleted && Volatile.Read(ref stopped) == 0;

    public void PrepareOffer(bool videoStats = false)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref stopped) != 0, this);
        if (prepared || started != 0) throw new InvalidOperationException("Invalid RTC preparation.");
        prepared = true;
        preparedAt = Time.GetTimestamp();
        collectVideoStats = videoStats;
        if (sendAudio) outgoing.FirstSample = () => VoiceTiming?.Invoke("sample");
        worker = Task.Run(RunAsync);
    }

    public async Task StartAsync(Func<string, Task<string>> signal, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(lifetime.IsCancellationRequested, this);
        if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("RTC already started.");
        token.ThrowIfCancellationRequested();
        signaling.SetResult(signal);
        if (!prepared) worker = RunAsync();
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
            StandardInputEncoding = new UTF8Encoding(false)
        };
        start.ArgumentList.Add("--ice-events");
        start.ArgumentList.Add("--rate-events");
        if (!sendAudio) start.ArgumentList.Add("--recv-audio-only");
        if (Reserving) start.ArgumentList.Add("--reserve");
        start.Environment.Clear();
        if (collectVideoStats || VideoStats != null) start.Environment["WINDIVE_VIDEO_STATS"] = "1";
        if (Environment.GetEnvironmentVariable("SystemRoot") is { } root) start.Environment["SystemRoot"] = root;
        if (!local)
        {
            start.ArgumentList.Add("--bind");
            start.ArgumentList.Add("auto");
        }
        if (!File.Exists(start.FileName)) throw new IOException("缺少 windive-rtc.exe，请将统一 RTC 组件放在应用目录。");
        return (processLauncher == null ? Process.Start(start) : processLauncher(start)) ?? throw new IOException("Cannot start windive-rtc.");
    }

    async Task RunAsync()
    {
        string phase = "helper start";
        try
        {
            lifetime.Token.ThrowIfCancellationRequested();
            using var process = StartHelper();
            process.Exited += (_, _) => helperExited = true;
            process.EnableRaisingEvents = true;
            using var clock = new CancellationTokenSource(Timeout.InfiniteTimeSpan, Time);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, clock.Token);
            using var interrupt = timeout.Token.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
            });
            try
            {
                process.ErrorDataReceived += (_, line) =>
                {
                    const string prefix = "video-stats-v1 ";
                    if (line.Data is not { Length: > 0 } text) return;
                    if (text.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        if (text.Length <= 512) VideoStats?.Invoke(text[prefix.Length..], Stopwatch.GetTimestamp());
                        return;
                    }
                    lock (helperErrors)
                    {
                        helperErrors.Enqueue(text.Length > HelperErrorChars ? text[..HelperErrorChars] : text);
                        if (helperErrors.Count > HelperErrorLines) helperErrors.Dequeue();
                    }
                };
                process.BeginErrorReadLine();
                clock.CancelAfter(TimeSpan.FromSeconds(Limits.Candidates));
                phase = "offer";
                var stream = process.StandardOutput.BaseStream;
                var offer = (await ReadHelperAsync(process, stream, phase, timeout.Token).ConfigureAwait(false)).ParseControl();
                if (offer.GetProperty("type").GetString() != "offer" || offer.GetProperty("sdp").GetString() is not string description ||
                    !description.StartsWith("v=0", StringComparison.Ordinal)) throw new IOException("Expected RTC offer.");
                phase = "signaling";
                clock.CancelAfter(Reserving ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(30));
                offered.TrySetResult(description);
                VoiceTiming?.Invoke("offer");
                var signal = await signaling.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                phase = "answer";
                clock.CancelAfter(TimeSpan.FromSeconds(30));
                timeout.Token.ThrowIfCancellationRequested();
                var sdp = await signal(description).WaitAsync(timeout.Token).ConfigureAwait(false);
                VoiceTiming?.Invoke("answer");
                await TailRtcFrame.Control(new { type = "answer", sdp }).WriteAsync(process.StandardInput.BaseStream, timeout.Token).ConfigureAwait(false);
                phase = "ready reply";
                clock.CancelAfter(TimeSpan.FromSeconds(Limits.Channel));
                var response = (await ReadHelperAsync(process, stream, phase, timeout.Token).ConfigureAwait(false)).ParseControl();
                if (response.GetProperty("type").GetString() == "refused")
                    throw new IOException($"Reserved connection refused: STUN {response.GetProperty("code").GetInt32()}.");
                if (response.GetProperty("type").GetString() != "ready") throw new IOException("Expected RTC ready.");
                clock.CancelAfter(Timeout.Infinite);
                VoiceTiming?.Invoke("channel");
                ready.TrySetResult();
                var reader = ReceiveAsync(process, stream, timeout.Token);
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
            if (Volatile.Read(ref stopped) != 0)
            {
                offered.TrySetCanceled();
                return;
            }
            if (error is OperationCanceledException)
                error = new TimeoutException($"windive-rtc timed out while waiting for the {phase}.{HelperErrors()}", error);
            offered.TrySetException(error);
            if (!ready.TrySetException(error)) Fail(error);
        }
    }

    async Task<TailRtcFrame> ReadHelperAsync(Process process, Stream stream, string phase, CancellationToken token)
    {
        try { return await TailRtcFrame.ReadAsync(stream, token).ConfigureAwait(false); }
        catch (EndOfStreamException error)
        {
            token.ThrowIfCancellationRequested();
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            string status = process.ExitCode is >= 0 and <= 255 ? $"exit {process.ExitCode}" : $"exit 0x{process.ExitCode:X8}";
            throw new IOException($"windive-rtc closed its output ({status}) while waiting for the {phase}: {error.Message}{HelperErrors()}", error);
        }
    }

    string HelperErrors()
    {
        lock (helperErrors) return helperErrors.Count > 0 ? $" stderr: {string.Join(" | ", helperErrors)}" : " stderr: none";
    }

    async Task ReceiveAsync(Process process, Stream stream, CancellationToken token)
    {
        while (true)
        {
            var frame = await ReadHelperAsync(process, stream, "events", token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref stopped) != 0) continue;
            if (frame.Type == 3)
            {
                Opus?.Invoke(frame.Data);
                continue;
            }
            var reply = frame.ParseControl();
            switch (reply.GetProperty("type").GetString())
            {
                case "data": Message?.Invoke(reply.GetProperty("text").GetString()!); break;
                case "keyframe": KeyFrameRequested?.Invoke(); break;
                case "rate": BitrateEstimated?.Invoke(reply.GetProperty("bitrate").GetInt64()); break;
                case "recordingFailed":
                    RecordingFailed?.Invoke(reply.TryGetProperty("reason", out var reason) ? reason.GetString() : null);
                    break;
                case "ice":
                    IceChanged?.Invoke(reply.GetProperty("state").GetString() switch
                    {
                        "connected" => true,
                        "disconnected" => false,
                        _ => throw new InvalidDataException("Unknown ICE state.")
                    });
                    break;
                case "network": SlowConnectionChanged?.Invoke(reply.GetProperty("slow").GetBoolean()); break;
                default: throw new InvalidDataException("Unknown RTC event.");
            }
        }
    }

    async Task WriteAsync(Process process, CancellationToken token)
    {
        var stream = process.StandardInput.BaseStream;
        bool first = true;
        async Task Write(TailRtcFrame frame)
        {
            await frame.WriteAsync(stream, token).WaitAsync(TimeSpan.FromSeconds(3), Time, token).ConfigureAwait(false);
            if (first && frame.Audio != null)
            {
                first = false;
                VoiceTiming?.Invoke("submitted");
            }
        }
        await foreach (var frame in outgoing.ReadAllAsync(token).ConfigureAwait(false))
        {
            if (frame.Audio?.Stopped == true) continue;
            long start = frame.Type == 1 && VideoWritten != null ? Stopwatch.GetTimestamp() : 0;
            await Write(frame).ConfigureAwait(false);
            if (start != 0)
            {
                long captured = (long)((Int128)frame.Timestamp * Stopwatch.Frequency / 1_000_000);
                VideoWritten?.Invoke(Stopwatch.GetElapsedTime(captured, start).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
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

    public void SendHistory(string json)
    {
        if (!ready.Task.IsCompletedSuccessfully || Volatile.Read(ref stopped) != 0)
            throw new InvalidOperationException("RTC is not ready.");
        outgoing.SendHistory(json);
    }

    public void SeekBitrate(long maximum)
    {
        if (ready.Task.IsCompletedSuccessfully && Volatile.Read(ref stopped) == 0) outgoing.SeekBitrate(maximum);
    }

    public void Record(byte[] command)
    {
        if (ready.Task.IsCompletedSuccessfully && Volatile.Read(ref stopped) == 0)
        {
            recorded = true;
            outgoing.Record(command);
        }
    }

    public void FinishRecording(double seconds)
    {
        if (ready.Task.IsCompletedSuccessfully && Volatile.Read(ref stopped) == 0) outgoing.FinishRecording(seconds);
    }

    public bool TryPush(byte[] annexB, long captureTicks)
    {
        if (annexB.Length == 0 || !ready.Task.IsCompletedSuccessfully || Volatile.Read(ref stopped) != 0) return false;
        if (annexB.Length > TailRtcFrame.VideoLimit) throw new InvalidDataException("RTC frame exceeds 8 MiB.");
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
        VideoRejected?.Invoke();
        KeyFrameRequested?.Invoke();
        return false;
    }

    public bool MicrophoneEnabled => microphone.Enabled;
    public double MicrophoneLevel => microphone.Level;
    public double MicrophoneVolume { set => outgoing.MicrophoneVolume = value; }
    public void SetMicrophoneEnabled(bool enabled)
    {
        if (enabled && !ready.Task.IsCompletedSuccessfully) throw new InvalidOperationException("RTC is not ready.");
        microphone.SetEnabled(enabled);
    }

    public void Dispose() => Stop(null);
    public ValueTask DisposeAsync()
    {
        Dispose();
        return new ValueTask(recorded ? Task.WhenAny(worker, Task.Delay(TimeSpan.FromSeconds(1))) : worker);
    }
    void Fail(Exception error) => Stop(error);

    void Stop(Exception? error)
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return;
        microphone.Dispose();
        if (error == null && ready.Task.IsCompletedSuccessfully) lifetime.CancelAfter(TimeSpan.FromSeconds(recorded ? 12 : 1));
        else lifetime.Cancel();
        outgoing.Close();
        if (started == 0) ready.TrySetCanceled();
        else ready.TrySetException(new ObjectDisposedException(nameof(TailRtcPeer)));
        if (error != null) Failed?.Invoke(error);
    }
}
