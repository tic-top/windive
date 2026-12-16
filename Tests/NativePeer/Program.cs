using System.Diagnostics;
using System.Net;
using System.Threading.Channels;
using Concentus;
using SIPSorcery.Net;

LatencyChecks.Run();

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
var token = deadline.Token;
OpusCodecFactory.AttemptToUseNativeLibrary = false;
await CheckDuplexAsync(token);
await CheckMicrophoneReleaseAsync(token);
for (var index = 0; index < 12; index++) await CheckPublicLoopbackAsync(token);

var bindAddress = IPAddress.Loopback;
var senderTransport = new NativePeerTransport(offerer: true, bindAddress);
var receiverTransport = new NativePeerTransport(offerer: false, bindAddress);
using var peer = new NativePeer(senderTransport, () => throw new Exception("Receive-only session opened an input."));
using var loopback = new NativeLoopback(receiverTransport);
var sender = senderTransport.Peer;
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
foreach (var connection in new[] { sender, receiver })
{
    var channel = connection.DataChannels.Single();
    Check(channel.id == 0 && channel.negotiated && channel.ordered, "Unexpected data channel settings.");
}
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
    Check(unchecked(timestamp - timestampStart) == elapsed * 90_000 / Stopwatch.Frequency, "H.264 timestamp mismatch.");
}

byte[] opusSilence = [0xf8, 0xff, 0xfe];
var dtmfPayloadType = receiver.AudioLocalTrack.Capabilities.Single(format => format.Name() == "telephone-event").ID;
receiver.SendRtpRaw(SDPMediaTypesEnum.audio, [1, 0x80, 0, 0x80], 0, 0, dtmfPayloadType);
receiver.SendAudio(960, opusSilence);
var audio = await audioPackets.Reader.ReadAsync(token);
Check(audio.SequenceEqual(opusSilence), "Opus event did not contain exactly the Opus RTP payload.");

var feedbackSender = receiver.AudioLocalTrack.Ssrc;
var videoSsrc = receiver.VideoRemoteTrack.Ssrc;
var audioSsrc = sender.AudioLocalTrack.Ssrc;
receiver.SendRtcpFeedback(SDPMediaTypesEnum.video, new RTCPFeedback(feedbackSender, audioSsrc, PSFBFeedbackTypesEnum.PLI));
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
Check(disconnect is IOException && disconnect.Message.Contains("disconnected"), $"Expected ICE disconnect, got {disconnect}.");
try { peer.Send("{}"); throw new Exception("Send is still available after disconnect."); }
catch (InvalidOperationException) { }

using var abandoned = new NativePeer(new NativePeerTransport(offerer: true, bindAddress));
var unresolvedSignal = new TaskCompletionSource<string>();
var signalingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var startup = abandoned.StartAsync(_ => { signalingStarted.SetResult(); return unresolvedSignal.Task; }, token);
await signalingStarted.Task.WaitAsync(token);
abandoned.Dispose();
try { await startup.WaitAsync(token); throw new Exception("Disposal did not stop startup."); }
catch (ObjectDisposedException) { }

using var canceledPeer = new NativePeer(new NativePeerTransport(offerer: true, bindAddress));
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

using var broken = new NativePeer(new NativePeerTransport(offerer: true, bindAddress));
var invalidFailures = 0;
broken.Failed += _ => Interlocked.Increment(ref invalidFailures);
try
{
    await broken.StartAsync(_ => Task.FromResult("not SDP"), token);
    throw new Exception("Invalid SDP was accepted.");
}
catch (InvalidDataException) { }
Check(invalidFailures == 1, $"Invalid SDP reported {invalidFailures} failures.");
peer.Dispose();
Check(!failures.Reader.TryRead(out _), "Disconnect failure was repeated.");

Console.WriteLine("PASS: 12 successive public loopbacks, SDP/ICE, 64 ordered UTF-8 messages, 5 H.264 frames and 90 kHz timestamps, Opus, PLI/FIR, disconnect, disposal, cancellation, invalid SDP.");

static async Task CheckDuplexAsync(CancellationToken token)
{
    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
    var local = new NativePeerTransport(true, IPAddress.Loopback, duplexAudio: true);
    var remote = new NativePeerTransport(false, IPAddress.Loopback, duplexAudio: true);
    var inputs = new List<SyntheticInput>();
    bool deny = false;
    using var peer = new NativePeer(local, () =>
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
        foreach (var invalid in new[] { answer.Replace("a=sendrecv", "a=sendonly"), answer.Replace("opus/48000/2", "PCMU/8000") })
        {
            try { local.ApplyRemote(RTCSdpType.answer, invalid); throw new Exception("Non-duplex audio accepted."); }
            catch (InvalidDataException) { }
        }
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
        var local = new NativePeerTransport(true, IPAddress.Loopback, duplexAudio: true);
        var remote = new NativePeerTransport(false, IPAddress.Loopback, duplexAudio: true);
        var input = new SyntheticInput();
        using var peer = new NativePeer(local, () => input);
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
            if (reason == "disconnect") local.ReportFailure(new IOException(reason));
            else input.Fail();
            var error = await failed.Task.WaitAsync(token);
            Check(error is IOException && error.Message == reason, $"Unexpected microphone failure: {error}.");
        }
        Check(!peer.MicrophoneEnabled && peer.MicrophoneLevel == 0 && input.Disposals == 1, $"Capture survived {reason}.");
        peer.Dispose();
        try { peer.SetMicrophoneEnabled(true); throw new Exception("Disposed session reopened input."); }
        catch (ObjectDisposedException) { }
        Check(input.Disposals == 1, "Input disposed twice.");
    }
    Console.WriteLine("PASS: microphone released on disposal, simulated transport failure and device read failure.");
}

static async Task CheckPublicLoopbackAsync(CancellationToken token)
{
    using var peer = new NativePeer(loopback: true);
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
    peer.Push(annexB, Stopwatch.GetTimestamp());
    Check((await frame.Task.WaitAsync(token)).SequenceEqual(annexB), "Public loopback lost or corrupted H.264 fragments.");
}

static void Check(bool passed, string message)
{
    if (!passed) throw new Exception(message);
}

static void CheckSdp(string sdp, MediaStreamStatusEnum audioDirection, MediaStreamStatusEnum videoDirection)
{
    var description = SDP.ParseSDPDescription(sdp);
    Check(sdp.Contains("a=end-of-candidates") && sdp.Contains("a=candidate:") && sdp.Contains("a=group:BUNDLE"), "Missing ICE/BUNDLE.");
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
