using System.Diagnostics;
using System.Threading.Channels;
using Concentus;
using SIPSorcery.Net;

LatencyChecks.Run();
await RtcFrameChecks.Run();

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
var token = deadline.Token;
OpusCodecFactory.AttemptToUseNativeLibrary = false;
await CheckVoiceStartAsync(token);
await CheckDuplexAsync(token);
await CheckInvalidAnswersAsync(token);
await CheckMicrophoneReleaseAsync(token);
for (var index = 0; index < 12; index++) await CheckPublicLoopbackAsync(token);

var receiverTransport = new NativePeerTransport();
await using var peer = new TailRtcPeer(true, NativeLoopback.Executable, openInput: () => throw new Exception("Receive-only session opened an input."));
using var loopback = new NativeLoopback(receiverTransport);
var receiver = receiverTransport.Peer;
var requests = Channel.CreateUnbounded<string>();
var replies = Channel.CreateUnbounded<string>();
var frames = Channel.CreateUnbounded<byte[]>();
var timestamps = Channel.CreateUnbounded<uint>();
var audioPackets = Channel.CreateUnbounded<byte[]>();
var keyFrameRequests = Channel.CreateUnbounded<bool>();
var failures = Channel.CreateUnbounded<Exception>();

peer.Message += message => replies.Writer.TryWrite(message);
loopback.Message += message => requests.Writer.TryWrite(message);
loopback.Video += frame => frames.Writer.TryWrite(frame);
loopback.Opened += () => loopback.Send("{\"opened\":true}");
peer.Opus += packet => audioPackets.Writer.TryWrite(packet);
peer.KeyFrameRequested += () => keyFrameRequests.Writer.TryWrite(true);
peer.Failed += error => failures.Writer.TryWrite(error);
receiver.OnVideoFrameReceived += (_, timestamp, _, _) => timestamps.Writer.TryWrite(timestamp);

var preparedText = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
peer.VoiceTiming = stage => { if (stage == "offer") preparedText.TrySetResult(); };
peer.PrepareOffer();
await preparedText.Task.WaitAsync(token);
Check(peer.CanReuse && !peer.MicrophoneEnabled, "Text offer must wait for signaling without audio input.");
try { peer.BufferMicrophone(token); throw new Exception("Text offer allowed audio buffering."); }
catch (InvalidOperationException) { }
await peer.StartAsync(async offer =>
{
    CheckSdp(offer, MediaStreamStatusEnum.RecvOnly, MediaStreamStatusEnum.SendOnly);
    var answer = await loopback.AnswerAsync(offer);
    CheckSdp(answer, MediaStreamStatusEnum.SendOnly, MediaStreamStatusEnum.RecvOnly);
    return answer;
}, token);
try { peer.SetMicrophoneEnabled(true); throw new Exception("Receive-only peer enabled capture."); }
catch (InvalidOperationException) { }
Check(!peer.MicrophoneEnabled && peer.MicrophoneLevel == 0, "Receive-only peer has an active microphone.");
var channel = receiver.DataChannels.Single();
Check(channel.id == 0 && channel.negotiated && channel.ordered, "Unexpected data channel settings.");
Check(await replies.Reader.ReadAsync(token) == "{\"opened\":true}", "Missing Opened message.");
for (var index = 0; index < 32; index++)
{
    peer.Send($$"""{"request":{{index}},"text":"回環"}""");
    loopback.Send($$"""{"reply":{{index}},"text":"回環"}""");
}
for (var index = 0; index < 32; index++)
{
    Check(await requests.Reader.ReadAsync(token) == $$"""{"request":{{index}},"text":"回環"}""", "Request reordered or corrupted.");
    Check(await replies.Reader.ReadAsync(token) == $$"""{"reply":{{index}},"text":"回環"}""", "Reply reordered or corrupted.");
}

var captureStart = Stopwatch.GetTimestamp();
uint timestampStart = 0;
for (var index = 0; index < 5; index++)
{
    byte[] frame = [0, 0, 0, 1, 0x67, 0x42, 0xe0, 0x2a, 0, 0, 0, 1, 0x68, 0xdd, 0x34,
        0, 0, 0, 1, 0x65, .. Enumerable.Repeat((byte)(0x40 + index), 5000)];
    var elapsed = Stopwatch.Frequency * index / 60;
    Check(peer.TryPush(frame, captureStart + elapsed), "Fresh video rejected.");
    Check(!peer.TryPush(frame, captureStart + elapsed), "Duplicate capture advanced video watchdog.");
    Check(!peer.TryPush(frame, captureStart + elapsed - 1), "Older capture advanced video watchdog.");
    var received = await frames.Reader.ReadAsync(token);
    Check(received.SequenceEqual(frame), $"H.264 Annex B mismatch: {received.Length} / {frame.Length} bytes.");
    var timestamp = await timestamps.Reader.ReadAsync(token);
    if (index == 0) timestampStart = timestamp;
    static uint Rtp(long ticks) => unchecked((uint)((Int128)ticks * 1_000_000 / Stopwatch.Frequency * 9 / 100));
    Check(unchecked(timestamp - timestampStart) == unchecked(Rtp(captureStart + elapsed) - Rtp(captureStart)), "H.264 timestamp mismatch.");
}

byte[] opusSilence = [0xf8, 0xff, 0xfe];
receiver.SendRtpRaw(SDPMediaTypesEnum.audio, [1, 0x80, 0, 0x80], 0, 0, 101);
receiver.SendAudio(960, opusSilence);
var audio = await audioPackets.Reader.ReadAsync(token);
Check(audio.SequenceEqual(opusSilence), "Opus event did not contain exactly the Opus RTP payload.");

var feedbackSender = receiver.AudioLocalTrack.Ssrc;
var videoSsrc = receiver.VideoRemoteTrack.Ssrc;
receiver.SendRtcpFeedback(SDPMediaTypesEnum.video, new RTCPFeedback(feedbackSender, feedbackSender, PSFBFeedbackTypesEnum.PLI));
receiver.SendRtcpFeedback(SDPMediaTypesEnum.video, new RTCPFeedback(feedbackSender, videoSsrc, PSFBFeedbackTypesEnum.PLI));
await keyFrameRequests.Reader.ReadAsync(token);
receiver.SendRtcpFeedback(SDPMediaTypesEnum.video, RTCPFeedback.CreateFullIntraRequest(feedbackSender, videoSsrc, 1));
await keyFrameRequests.Reader.ReadAsync(token);
await Task.Delay(150, token);
Check(!keyFrameRequests.Reader.TryRead(out _), "Unexpected key-frame request for the audio SSRC.");
Check(!audioPackets.Reader.TryRead(out _), "Unexpected non-Opus RTP payload.");
Check(!failures.Reader.TryRead(out _), "Transport failed before interruption.");

receiver.GetRtpChannel().RtpSocket.Close();
var disconnect = await failures.Reader.ReadAsync(token);
Check(disconnect is IOException, $"Expected helper disconnect, got {disconnect}.");
try { peer.Send("{}"); throw new Exception("Send is still available after disconnect."); }
catch (InvalidOperationException) { }

await using var abandoned = new TailRtcPeer(true, NativeLoopback.Executable);
var unresolvedSignal = new TaskCompletionSource<string>();
var signalingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var startup = abandoned.StartAsync(_ => { signalingStarted.SetResult(); return unresolvedSignal.Task; }, token);
await signalingStarted.Task.WaitAsync(token);
abandoned.Dispose();
try { await startup.WaitAsync(token); throw new Exception("Disposal did not stop startup."); }
catch (ObjectDisposedException) { }

await using var canceledPeer = new TailRtcPeer(true, NativeLoopback.Executable);
using var cancellation = new CancellationTokenSource();
var cancellationFailures = 0;
canceledPeer.Failed += _ => Interlocked.Increment(ref cancellationFailures);
try
{
    await canceledPeer.StartAsync(_ => { cancellation.Cancel(); return unresolvedSignal.Task; }, cancellation.Token).WaitAsync(token);
    throw new Exception("Cancellation did not stop startup.");
}
catch (OperationCanceledException error) when (error.CancellationToken == cancellation.Token) { }
Check(cancellationFailures == 0, "Cancellation reported as failure.");

await using var broken = new TailRtcPeer(true, NativeLoopback.Executable);
var invalidFailures = 0;
broken.Failed += _ => Interlocked.Increment(ref invalidFailures);
try
{
    await broken.StartAsync(_ => Task.FromResult("not SDP"), token);
    throw new Exception("Invalid SDP was accepted.");
}
catch (EndOfStreamException) { }
Check(invalidFailures == 0, $"Invalid SDP reported twice: {invalidFailures} asynchronous failures.");
peer.Dispose();
Check(!failures.Reader.TryRead(out _), "Disconnect failure was repeated.");

Console.WriteLine("PASS: 12 successive public loopbacks, SDP/ICE, 64 ordered UTF-8 messages, 5 H.264 frames and 90 kHz timestamps, Opus, PLI/FIR, disconnect, disposal, cancellation, invalid SDP.");

static async Task CheckVoiceStartAsync(CancellationToken token)
{
    var queue = new TailRtcOutbox();
    var tone = new SyntheticInput();
    using (var sender = new NativeAudioSender(() => tone, _ => { }, null))
    {
        queue.BeginAudio();
        for (int index = 0; index < 251; index++)
        {
            tone.Supply();
            queue.PushAudio(sender);
        }
        await using var reader = queue.ReadAllAsync(token).GetAsyncEnumerator();
        var next = reader.MoveNextAsync();
        Check(!next.IsCompleted, "Buffered PCM escaped before verification.");
        queue.FinishAudio(true);
        Check(await next && reader.Current.Batch is { Length: 250 } packets &&
            packets.Select((frame, index) => frame.Timestamp == (index + 1) * 960).All(value => value),
            "Voice buffer exceeded its limit or reordered packets.");
    }
    var offered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Process? helper = null;
    await using (var idle = new TailRtcPeer(true, NativeLoopback.Executable, sendAudio: true,
        openInput: () => throw new Exception("Prepared input"), processLauncher: start => helper = Process.Start(start)))
    {
        idle.VoiceTiming = stage => { if (stage == "offer") offered.TrySetResult(); };
        idle.PrepareOffer();
        await offered.Task.WaitAsync(token);
        Check(idle.CanReuse && !idle.MicrophoneEnabled && helper is { HasExited: false }, "Invalid idle voice preparation.");
        idle.Dispose();
        Check(!idle.CanReuse, "Discarded helper still reusable.");
    }
    foreach (string outcome in new[] { "commit", "focus", "cancel", "failure" })
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var remote = new NativePeerTransport(duplexAudio: true);
        var input = new SyntheticInput();
        var packets = Channel.CreateUnbounded<uint>();
        remote.Peer.OnRtpPacketReceived += (_, media, packet) =>
        {
            if (media == SDPMediaTypesEnum.audio) packets.Writer.TryWrite(packet.Header.Timestamp);
        };
        int opens = 0;
        await using var connection = new TailRtcPeer(true, NativeLoopback.Executable, sendAudio: true,
            openInput: () => ++opens == 1 ? input : new SyntheticInput());
        connection.PrepareOffer();
        Check(opens == 0, "RTC preparation opened an input.");
        connection.BufferMicrophone(lifetime.Token);
        Check(!connection.HasBufferedAudio, "Opening the input alone must not mark it listening.");
        input.Supply();
        while (!connection.HasBufferedAudio) await Task.Delay(5, token);
        Check(connection.MicrophoneLevel > 0, "Missing microphone level after buffering.");
        if (outcome == "cancel")
        {
            lifetime.Cancel();
            Check(input.Disposals == 1 && !connection.MicrophoneEnabled, "Cancellation left buffered input active.");
            continue;
        }
        if (outcome == "failure")
        {
            try { await connection.StartAsync(_ => throw new IOException("synthetic signal failure"), lifetime.Token); }
            catch (IOException error) when (error.Message == "synthetic signal failure") { }
            Check(input.Disposals == 1 && !connection.MicrophoneEnabled, "Signaling failure left input active.");
            continue;
        }
        if (outcome == "focus")
        {
            connection.SetMicrophoneEnabled(false);
            Check(!connection.HasBufferedAudio, "Discarded input still marked listening.");
        }
        await connection.StartAsync(remote.AnswerAsync, lifetime.Token);
        await Task.Delay(80, token);
        Check(!packets.Reader.TryRead(out _), "RTC ready released unverified voice.");
        connection.SetMicrophoneEnabled(true);
        Check(!connection.HasBufferedAudio, "Voice remained buffered after verification.");
        if (outcome == "focus")
        {
            await Task.Delay(80, token);
            Check(input.Disposals == 1 && opens == 2 && !packets.Reader.TryRead(out _), "Focus leaked buffered audio.");
            continue;
        }
        var first = await packets.Reader.ReadAsync(token);
        input.Supply();
        var second = await packets.Reader.ReadAsync(token);
        Check(first == 0 && second == 960 && opens == 1, "First voice packet missing, duplicated or reordered.");
    }
    Console.WriteLine("PASS voice startup: prepare, verified release, focus discard, cancellation and failed signaling");
}

static async Task CheckDuplexAsync(CancellationToken token)
{
    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
    var remote = new NativePeerTransport(duplexAudio: true);
    var inputs = new List<SyntheticInput>();
    bool deny = false;
    await using var peer = new TailRtcPeer(true, NativeLoopback.Executable, sendAudio: true, openInput: () =>
    {
        if (deny) throw new IOException("Input unavailable");
        var input = new SyntheticInput();
        inputs.Add(input);
        return input;
    });
    using var loopback = new NativeLoopback(remote);
    var outgoing = Channel.CreateUnbounded<(uint Timestamp, byte[] Payload)>();
    var incoming = Channel.CreateUnbounded<byte[]>();
    remote.Peer.OnRtpPacketReceived += (_, media, packet) =>
    {
        if (media == SDPMediaTypesEnum.audio)
            outgoing.Writer.TryWrite((packet.Header.Timestamp, packet.Payload.ToArray()));
    };
    peer.Opus += packet => incoming.Writer.TryWrite(packet);
    try { peer.SetMicrophoneEnabled(true); throw new Exception("Capture before signaling."); }
    catch (InvalidOperationException) { }
    await peer.StartAsync(async offer =>
    {
        CheckSdp(offer, MediaStreamStatusEnum.SendRecv, MediaStreamStatusEnum.SendOnly);
        var answer = await loopback.AnswerAsync(offer);
        CheckSdp(answer, MediaStreamStatusEnum.SendRecv, MediaStreamStatusEnum.RecvOnly);
        return answer;
    }, lifetime.Token);
    Check(!peer.MicrophoneEnabled && inputs.Count == 0, "Negotiation started the microphone.");
    deny = true;
    try { peer.SetMicrophoneEnabled(true); throw new Exception("Device error suppressed."); }
    catch (IOException error) when (error.Message == "Input unavailable") { }
    Check(!peer.MicrophoneEnabled && peer.MicrophoneLevel == 0, "Failed open left capture active.");
    deny = false;
    peer.SetMicrophoneEnabled(true);
    peer.SetMicrophoneEnabled(true);
    Check(peer.MicrophoneEnabled && inputs.Count == 1, "Duplicate enable opened multiple devices.");
    using var decoder = OpusCodecFactory.CreateDecoder(48000, 2);
    var decoded = new short[1920];
    uint previous = 0;
    for (int index = 0; index < 3; index++)
    {
        inputs[0].Supply();
        var (timestamp, payload) = await outgoing.Reader.ReadAsync(token);
        Check(index == 0 || unchecked(timestamp - previous) == 960, "Expected 20 ms Opus timestamp increments.");
        previous = timestamp;
        Check(decoder.Decode(payload, decoded, 960, false) == 960 && decoded.Any(sample => sample > 500),
            "Synthetic microphone did not produce decodable audio.");
    }
    Check(peer.MicrophoneLevel is > 0 and <= 1, "Missing microphone level.");
    byte[] silence = [0xf8, 0xff, 0xfe];
    remote.Peer.SendAudio(960, silence);
    Check((await incoming.Reader.ReadAsync(token)).SequenceEqual(silence), "Duplex playback failed.");
    peer.SetMicrophoneEnabled(false);
    peer.SetMicrophoneEnabled(false);
    Check(inputs[0].Disposals == 1 && !peer.MicrophoneEnabled && peer.MicrophoneLevel == 0, "Pause did not release capture.");
    inputs[0].Supply();
    remote.Peer.SendAudio(960, silence);
    Check((await incoming.Reader.ReadAsync(token)).SequenceEqual(silence), "Pause muted remote audio.");
    peer.SetMicrophoneEnabled(true);
    await Task.Delay(80, token);
    Check(inputs.Count == 2 && !outgoing.Reader.TryRead(out _), "Resume sent stale audio.");
    inputs[1].Supply();
    var resumed = await outgoing.Reader.ReadAsync(token);
    Check(unchecked(resumed.Timestamp - previous) >= 3 * 960, "Resume lost the audio timestamp gap.");
    lifetime.Cancel();
    Check(inputs[1].Disposals == 1 && !peer.MicrophoneEnabled, "Session cancellation did not release capture.");
    try { peer.SetMicrophoneEnabled(true); throw new Exception("Canceled session reopened input."); }
    catch (OperationCanceledException) { }
    peer.Dispose();
    Check(inputs.Count == 2 && inputs[1].Disposals == 1, "Duplicate device cleanup.");
    Console.WriteLine("PASS: synthetic duplex Opus, explicit enable, device failure, RMS, 48 kHz timestamps, pause, resume and cancellation.");
}

static async Task CheckMicrophoneReleaseAsync(CancellationToken token)
{
    foreach (var reason in new[] { "dispose", "disconnect", "read failure" })
    {
        var remote = new NativePeerTransport(duplexAudio: true);
        var input = new SyntheticInput();
        Process? helper = null;
        await using var peer = new TailRtcPeer(true, NativeLoopback.Executable, sendAudio: true, openInput: () => input,
            processLauncher: start => helper = Process.Start(start));
        using var loopback = new NativeLoopback(remote);
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Failed += error => failed.TrySetResult(error);
        await peer.StartAsync(loopback.AnswerAsync, token);
        peer.SetMicrophoneEnabled(true);
        if (reason == "dispose")
        {
            peer.Dispose();
            Check(!failed.Task.IsCompleted, "Normal disposal reported a failure.");
        }
        else
        {
            if (reason == "disconnect") helper!.Kill();
            else input.Fail();
            var error = await failed.Task.WaitAsync(token);
            Check(error is IOException && (reason == "disconnect" || error.Message == reason), $"Unexpected microphone failure: {error}.");
        }
        Check(!peer.MicrophoneEnabled && peer.MicrophoneLevel == 0 && input.Disposals == 1, $"Capture survived {reason}.");
        peer.Dispose();
        try { peer.SetMicrophoneEnabled(true); throw new Exception("Disposed session reopened input."); }
        catch (ObjectDisposedException) { }
        Check(input.Disposals == 1, "Input disposed twice.");
    }
    Console.WriteLine("PASS: microphone released on disposal, simulated transport failure and device read failure.");
}

static async Task CheckInvalidAnswersAsync(CancellationToken token)
{
    foreach (var change in new[] { ("a=sendrecv", "a=sendonly"), ("opus/48000/2", "PCMU/8000") })
    {
        using var remote = new NativeLoopback(new NativePeerTransport(duplexAudio: true));
        await using var peer = new TailRtcPeer(true, NativeLoopback.Executable, sendAudio: true);
        try
        {
            await peer.StartAsync(async offer =>
            {
                var answer = await remote.AnswerAsync(offer);
                Check(answer.Contains(change.Item1), "Missing audio field in SDP answer.");
                return answer.Replace(change.Item1, change.Item2);
            }, token);
            throw new Exception($"Invalid duplex audio accepted: {change.Item2}");
        }
        catch (EndOfStreamException) { }
    }
}

static async Task CheckPublicLoopbackAsync(CancellationToken token)
{
    await using var peer = new TailRtcPeer(true, NativeLoopback.Executable);
    using var loopback = new NativeLoopback();
    var request = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var frame = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    loopback.Message += message => request.TrySetResult(message);
    loopback.Opened += () => loopback.Send("{\"opened\":true}");
    loopback.Video += data => frame.TrySetResult(data);
    peer.Message += message => reply.TrySetResult(message);
    await peer.StartAsync(loopback.AnswerAsync, token);
    Check(await reply.Task.WaitAsync(token) == "{\"opened\":true}", "Missing public loopback Opened message.");
    peer.Send("{}");
    Check(await request.Task.WaitAsync(token) == "{}", "Missing public loopback request.");
    byte[] annexB = [0, 0, 0, 1, 0x65, .. Enumerable.Repeat((byte)0xab, 4096)];
    Check(peer.TryPush(annexB, Stopwatch.GetTimestamp()), "Initial frame rejected.");
    Check((await frame.Task.WaitAsync(token)).SequenceEqual(annexB), "Public loopback lost or corrupted H.264 fragments.");
}

static void Check(bool passed, string message)
{
    if (!passed) throw new Exception(message);
}

static void CheckSdp(string sdp, MediaStreamStatusEnum audioDirection, MediaStreamStatusEnum videoDirection)
{
    var description = SDP.ParseSDPDescription(sdp);
    Check(sdp.Contains("a=candidate:") && sdp.Contains("a=group:BUNDLE"), "Missing ICE/BUNDLE.");
    var audio = description.Media.Single(media => media.Media == SDPMediaTypesEnum.audio);
    var video = description.Media.Single(media => media.Media == SDPMediaTypesEnum.video);
    var application = description.Media.Single(media => media.Media == SDPMediaTypesEnum.application);
    Check(audio.Port != 0 && audio.MediaStreamStatus == audioDirection &&
        audio.MediaFormats.Values.Any(format => format.Rtpmap.Equals("opus/48000/2", StringComparison.OrdinalIgnoreCase)), "Unexpected Opus SDP.");
    Check(video.Port != 0 && video.MediaStreamStatus == videoDirection &&
        video.MediaFormats.Values.Any(format => format.IsH264 && format.Fmtp.Contains("packetization-mode=1")), "Unexpected H.264 SDP.");
    Check(sdp.Contains("a=rtcp-fb:102 nack pli") && sdp.Contains("a=rtcp-fb:102 ccm fir"), "Missing H.264 PLI/FIR feedback negotiation.");
    Check(application.Port != 0 && application.SctpPort == 5000, "Unexpected SCTP SDP.");
}

sealed class SyntheticInput : INativeAudioInput
{
    int available;
    public int Disposals { get; private set; }
    public void Supply() => Interlocked.Exchange(ref available, 1);
    public void Fail() => Interlocked.Exchange(ref available, -1);

    public bool TryRead(short[] samples)
    {
        if (Disposals != 0) throw new ObjectDisposedException(nameof(SyntheticInput));
        int state = Interlocked.Exchange(ref available, 0);
        if (state == 0) return false;
        if (state < 0) throw new IOException("read failure");
        for (int index = 0; index < samples.Length; index++)
            samples[index] = (short)(8000 * Math.Sin(2 * Math.PI * 440 * index / 48000));
        return true;
    }

    public void Dispose() => Disposals++;
}
