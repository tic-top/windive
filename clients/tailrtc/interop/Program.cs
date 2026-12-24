using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;

if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: dotnet run --project clients/tailrtc/interop -- <path-to-windive-rtc>");
    return 2;
}

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
var token = deadline.Token;
using var process = Process.Start(new ProcessStartInfo(Path.GetFullPath(args[0]))
{
    UseShellExecute = false,
    RedirectStandardInput = true,
    RedirectStandardOutput = true
}) ?? throw new IOException("Could not start windive-rtc");

var output = process.StandardInput.BaseStream;
var input = process.StandardOutput.BaseStream;

Task Send(object command) => TailRtcFrame.Control(command).WriteAsync(output, token);

async Task<JsonElement> ReceiveControl()
{
    var frame = await TailRtcFrame.ReadAsync(input, token);
    return frame.ParseControl();
}

try
{
    using var transport = new NativePeerTransport(duplexAudio: true);
    using var remote = new NativeLoopback(transport);
    var message = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var audio = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    var encoded = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    var video = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    remote.Message += text => message.TrySetResult(text);
    remote.Video += frame => video.TrySetResult(frame);
    transport.Peer.OnAudioFrameReceived += frame =>
    {
        if (!audio.TrySetResult(frame.EncodedAudio)) encoded.TrySetResult(frame.EncodedAudio);
    };

    var offer = await ReceiveControl();
    if (offer.GetProperty("type").GetString() != "offer") throw new InvalidDataException("Expected an SDP offer");
    var description = offer.GetProperty("sdp").GetString()!;
    var candidates = description.Split('\n').Where(line => line.StartsWith("a=candidate:", StringComparison.Ordinal)).ToArray();
    if (candidates.Length != 1 || !candidates[0].Contains(" 127.0.0.1 ") || !candidates[0].Contains(" typ host"))
        throw new InvalidDataException("Expected a single loopback host candidate");
    var answer = await remote.AnswerAsync(description).WaitAsync(token);
    await Send(new { type = "answer", sdp = answer, sessionId = "loopback" });
    var ready = await ReceiveControl();
    if (ready.GetProperty("type").GetString() != "ready") throw new InvalidDataException("Expected DataChannel 0 ready");
    await transport.UntilStoppedAsync(transport.Ready, token);

    const string outgoing = "{\"type\":\"input.text.append\",\"text\":\"互通\"}";
    const string incoming = "{\"type\":\"session.created\",\"session\":{\"id\":\"loopback\"}}";
    byte[] blueFrame = Convert.FromHexString("000000016742c00ada7b0110000003001000000780f1226a0000000168ce0fc80000016588843a118a00023171c00043ca38000805e0");
    byte[] coordinates = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
    byte[] silence = [0xf8, 0xff, 0xfe];
    await Send(new { type = "data", text = outgoing });
    await new TailRtcFrame(3, silence, 960).WriteAsync(output, token);
    byte[] videoBody = [.. new byte[28], (byte)coordinates.Length, .. coordinates, .. blueFrame];
    for (int index = 0; index < 8 && !video.Task.IsCompleted; index++)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(videoBody, (uint)(90000 + 1800 * index));
        BinaryPrimitives.WriteUInt64LittleEndian(videoBody.AsSpan(4), (ulong)(index + 1));
        BinaryPrimitives.WriteInt64LittleEndian(videoBody.AsSpan(12), 2 + 20000 * index);
        BinaryPrimitives.WriteInt64LittleEndian(videoBody.AsSpan(20), 3 + 20000 * index);
        await TailRtcFrame.WriteRawAsync(output, 5, videoBody, token);
        await Task.Delay(20, token);
    }
    if (await transport.UntilStoppedAsync(message.Task, token) != outgoing) throw new InvalidDataException("Outbound DataChannel changed");
    if (!(await transport.UntilStoppedAsync(audio.Task, token)).SequenceEqual(silence)) throw new InvalidDataException("Outbound Opus changed");
    var samples = new byte[3840];
    for (int index = 0; index < 960; index++)
    {
        short sample = (short)(12000 * Math.Sin(index * 2 * Math.PI * 440 / 48000));
        BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(index * 4), sample);
    }
    await new TailRtcFrame(2, samples, 1920).WriteAsync(output, token);
    var packet = await transport.UntilStoppedAsync(encoded.Task, token);
    using var decoder = Concentus.OpusCodecFactory.CreateDecoder(48000, 2);
    var decoded = new short[1920];
    if (decoder.Decode(packet, decoded, 960, false) != 960 || decoded.All(sample => sample == 0))
        throw new InvalidDataException("TailOpus did not deliver the synthetic tone");
    var frame = await transport.UntilStoppedAsync(video.Task, token);
    int timing = frame.AsSpan().IndexOf("STIME\u0003"u8);
    byte[] expectedView = [.. "SVIEW\u0001"u8, .. coordinates];
    int view = frame.AsSpan().IndexOf(expectedView);
    int idr = blueFrame.AsSpan().IndexOf((ReadOnlySpan<byte>)[0, 0, 1, 0x65]);
    int picture = frame.AsSpan().IndexOf(blueFrame.AsSpan(idr));
    if (timing < 0 || view <= timing || picture <= view) throw new InvalidDataException("Expected STIME, SVIEW, then the original H.264 picture");

    remote.Send(incoming);
    transport.Peer.AudioStream.SendAudioAt(1920, 960, new ArraySegment<byte>(silence));
    bool receivedText = false, receivedAudio = false;
    while (!receivedText || !receivedAudio)
    {
        var response = await TailRtcFrame.ReadAsync(input, token);
        if (response.Type == 3)
        {
            if (response.Timestamp != 1920 || !response.Data.SequenceEqual(silence))
                throw new InvalidDataException("Inbound Opus or RTP timestamp changed");
            receivedAudio = true;
            continue;
        }
        var reply = response.ParseControl();
        if (reply.GetProperty("type").GetString() != "data") continue;
        if (reply.GetProperty("text").GetString() != incoming) throw new InvalidDataException("Inbound DataChannel changed");
        if (reply.GetProperty("state").GetProperty("connection").GetString() != "ready")
            throw new InvalidDataException("Rust core did not validate session.created");
        receivedText = true;
    }
    await Send(new { type = "close" });
    await process.WaitForExitAsync(token);
    if (process.ExitCode != 0) throw new IOException($"windive-rtc exited {process.ExitCode}");
    Console.WriteLine("PASS windive-rtc ↔ SIPSorcery loopback: DataChannel 0, session.created, bidirectional Opus, TailOpus tone, H.264 STIME/SVIEW");
    await CheckWindowsPeer(Path.GetFullPath(args[0]), frame, token);
    await CheckWindowsAudio(Path.GetFullPath(args[0]), token);
    await HistoryCheck.Run(Path.GetFullPath(args[0]), token);
    return 0;
}
finally
{
    if (!process.HasExited)
    {
        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync();
    }
}

static async Task CheckWindowsPeer(string executable, byte[] frame, CancellationToken token)
{
    var backlog = new TailRtcOutbox();
    for (int index = 0; index < 6; ++index)
        if (!backlog.TryPush(frame, index * 20000)) throw new InvalidDataException("RTC queue rejected a fresh frame");
    if (backlog.TryPush(frame, 120000)) throw new InvalidDataException("RTC queue did not bound video backlog");
    backlog.Send("receipt");
    await using (var reader = backlog.ReadAllAsync(token).GetAsyncEnumerator())
    {
        for (int index = 0; index < 6; ++index)
        {
            if (!await reader.MoveNextAsync()) throw new InvalidDataException("RTC queue closed early");
            var queued = reader.Current;
            if (queued.Type != 1 || queued.Timestamp != index * 20000 || !queued.Data.SequenceEqual(frame))
                throw new InvalidDataException("RTC queue reordered messages");
        }
        if (!await reader.MoveNextAsync() || reader.Current.ParseControl().GetProperty("text").GetString() != "receipt" ||
            !backlog.TryPush(frame, 140000)) throw new InvalidDataException("Backpressure lost a receipt or blocked recovery");
    }
    backlog.Close();

    using var peer = new TailRtcPeer(true, executable, openInput: () => throw new IOException("Receive-only audio opened an input"));
    using var transport = new NativePeerTransport();
    using var receiver = new NativeLoopback(transport);
    var sent = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var picture = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    var sound = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    var keyframe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var failure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
    receiver.Message += text => sent.TrySetResult(text);
    receiver.Opened += () => receiver.Send("回环");
    receiver.Video += data => picture.TrySetResult(data);
    peer.Message += text => received.TrySetResult(text);
    peer.Opus += data => sound.TrySetResult(data);
    peer.KeyFrameRequested += () => keyframe.TrySetResult();
    peer.Failed += error => failure.TrySetResult(error);
    await peer.StartAsync(receiver.AnswerAsync, token);
    await transport.UntilStoppedAsync(transport.Ready, token);
    try { peer.SetMicrophoneEnabled(true); throw new InvalidDataException("Receive-only audio enabled capture"); }
    catch (InvalidOperationException) { }
    peer.Send("统一 RTC");
    byte[] silence = [0xf8, 0xff, 0xfe];
    transport.Peer.SendAudio(960, silence);
    long stamp = Stopwatch.GetTimestamp();
    for (int index = 0; index < 8 && !picture.Task.IsCompleted; index++)
    {
        if (!peer.TryPush(frame, stamp) || peer.TryPush(frame, stamp) || peer.TryPush(frame, stamp - 1))
            throw new InvalidDataException("Windows peer accepted a duplicate timestamp or rejected a fresh frame");
        stamp += Stopwatch.Frequency / 50;
        await Task.Delay(20, token);
    }
    transport.Peer.SendRtcpFeedback(SIPSorcery.Net.SDPMediaTypesEnum.video,
        new SIPSorcery.Net.RTCPFeedback(transport.Peer.AudioLocalTrack.Ssrc, transport.Peer.VideoRemoteTrack.Ssrc,
            SIPSorcery.Net.PSFBFeedbackTypesEnum.PLI));
    var exchange = Task.WhenAll(sent.Task, received.Task, picture.Task, sound.Task, keyframe.Task);
    if (await Task.WhenAny(exchange, failure.Task).WaitAsync(token) == failure.Task) throw await failure.Task;
    if (await sent.Task != "统一 RTC" || await received.Task != "回环" ||
        !(await picture.Task).SequenceEqual(frame) || !(await sound.Task).SequenceEqual(silence))
        throw new InvalidDataException("Windows RTC adapter altered a message, H.264 frame or Opus packet");
    if (!peer.TryPush([1, 2, 3], stamp)) throw new InvalidDataException("Could not inject a malformed Annex B frame");
    if (await failure.Task.WaitAsync(token) is not IOException) throw new InvalidDataException("Unexpected RTC shutdown failure");
    peer.Dispose();
    if (peer.TryPush(frame, stamp)) throw new InvalidDataException("Disposed RTC peer accepted a frame");

    using var canceled = new TailRtcPeer(true, executable);
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
    var stalled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    try
    {
        await canceled.StartAsync(_ => { stop.Cancel(); return stalled.Task; }, stop.Token);
        throw new InvalidDataException("RTC startup ignored cancellation");
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested && !token.IsCancellationRequested) { }
    Console.WriteLine("PASS Windows TailRtcPeer: UTF-8, unchanged H.264, stale frame rejection, Opus, PLI, helper exit, cancellation");
}

static async Task CheckWindowsAudio(string executable, CancellationToken token)
{
    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
    using var transport = new NativePeerTransport(duplexAudio: true);
    using var receiver = new NativeLoopback(transport);
    var inputs = new List<SyntheticInput>();
    using var peer = new TailRtcPeer(true, executable, sendAudio: true, openInput: () =>
    {
        var source = new SyntheticInput();
        inputs.Add(source);
        return source;
    });
    var incoming = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    var packets = Channel.CreateUnbounded<(uint Stamp, byte[] Data)>();
    transport.Peer.OnRtpPacketReceived += (_, media, packet) =>
    {
        if (media == SIPSorcery.Net.SDPMediaTypesEnum.audio)
            packets.Writer.TryWrite((packet.Header.Timestamp, packet.Payload.ToArray()));
    };
    peer.Opus += data => incoming.TrySetResult(data);
    peer.Failed += error => packets.Writer.TryComplete(error);
    try { peer.SetMicrophoneEnabled(true); throw new InvalidDataException("Capture enabled before signaling"); }
    catch (InvalidOperationException) { }
    await peer.StartAsync(receiver.AnswerAsync, lifetime.Token);
    await transport.UntilStoppedAsync(transport.Ready, token);
    if (inputs.Count != 0) throw new InvalidDataException("Signaling enabled the microphone");
    peer.SetMicrophoneEnabled(true);
    peer.SetMicrophoneEnabled(true);
    if (inputs.Count != 1) throw new InvalidDataException("Duplicate microphone open");
    using var decoder = Concentus.OpusCodecFactory.CreateDecoder(48000, 2);
    var pcm = new short[1920];
    uint last = 0;
    for (int index = 0; index < 3; index++)
    {
        inputs[0].Supply();
        var (stamp, packet) = await packets.Reader.ReadAsync(token);
        if (index != 0 && unchecked(stamp - last) != 960) throw new InvalidDataException("Expected 20 ms of audio");
        last = stamp;
        if (decoder.Decode(packet, pcm, 960, false) != 960 || pcm.All(sample => sample == 0))
            throw new InvalidDataException("Expected synthetic TailOpus tone");
    }
    peer.SetMicrophoneEnabled(false);
    peer.SetMicrophoneEnabled(false);
    if (inputs[0].Disposals != 1) throw new InvalidDataException("Pause did not release the microphone");
    inputs[0].Supply();
    byte[] silence = [0xf8, 0xff, 0xfe];
    transport.Peer.SendAudio(960, silence);
    if (!(await incoming.Task.WaitAsync(token)).SequenceEqual(silence)) throw new InvalidDataException("Pause muted remote audio");
    await Task.Delay(100, token);
    peer.SetMicrophoneEnabled(true);
    if (inputs.Count != 2 || packets.Reader.TryRead(out _)) throw new InvalidDataException("Resumed with stale audio");
    inputs[1].Supply();
    var resumed = await packets.Reader.ReadAsync(token);
    if (unchecked(resumed.Stamp - last) < 3 * 960) throw new InvalidDataException("Pause lost the audio timestamp gap");
    const string closing = "{\"type\":\"session.close\",\"event_id\":\"closing\"}";
    var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    receiver.Message += text => { if (text == closing) closed.TrySetResult(); };
    peer.Send(closing);
    lifetime.Cancel();
    try { peer.SetMicrophoneEnabled(true); throw new InvalidDataException("Canceled capture reopened"); }
    catch (OperationCanceledException) { }
    await peer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), token);
    await closed.Task.WaitAsync(TimeSpan.FromSeconds(2), token);
    if (inputs.Count != 2 || inputs[1].Disposals != 1) throw new InvalidDataException("Missing microphone cleanup");
    Console.WriteLine("PASS Windows TailOpus microphone: synthetic duplex, 48 kHz timestamps, pause/resume, playback, release, session.close");
}

sealed class SyntheticInput : INativeAudioInput
{
    int available;
    public int Disposals { get; private set; }
    public void Supply() => Interlocked.Exchange(ref available, 1);

    public bool TryRead(short[] samples)
    {
        ObjectDisposedException.ThrowIf(Disposals != 0, this);
        if (Interlocked.Exchange(ref available, 0) == 0) return false;
        for (int index = 0; index < samples.Length; index++)
            samples[index] = (short)(12000 * Math.Sin(2 * Math.PI * 440 * index / 48000));
        return true;
    }

    public void Dispose() => Disposals++;
}
