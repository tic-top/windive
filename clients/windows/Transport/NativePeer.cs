using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

interface IRealtimePeer : IDisposable, IAsyncDisposable
{
    ValueTask IAsyncDisposable.DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    event Action<string>? Message;
    event Action<Exception>? Failed;
    event Action? KeyFrameRequested;
    event Action<byte[]>? Opus;
    bool MicrophoneEnabled { get; }
    double MicrophoneLevel { get; }
    Task StartAsync(Func<string, Task<string>> signal, CancellationToken token);
    void Send(string json);
    bool TryPush(byte[] annexB, long captureTicks);
    void SetMicrophoneEnabled(bool enabled);
}

#if !WINDIVE_UNIFIED
public sealed class NativePeer : IRealtimePeer
{
    readonly NativePeerTransport transport;
    readonly NativeMicrophone microphone;
    readonly object videoLock = new();
    long? firstCapture;
    long lastCapture;
    uint firstTimestamp;
    uint lastTimestamp;

    internal RTCPeerConnection Connection => transport.Peer;
    public event Action<string>? Message;
    public event Action<Exception>? Failed;
    public event Action? KeyFrameRequested;
    public event Action<byte[]>? Opus;

    public NativePeer() : this(loopback: false) { }

    public NativePeer(bool loopback) : this(loopback, sendAudio: false) { }

    public NativePeer(bool loopback, bool sendAudio) : this(new NativePeerTransport(offerer: true,
        loopback ? IPAddress.Loopback : null, sendAudio)) { }

    internal NativePeer(NativePeerTransport transport, Func<INativeAudioInput>? openInput = null)
    {
        this.transport = transport;
        microphone = new(openInput, () => transport.Connected, sender => sender.Pump(transport.Peer), transport.ReportFailure);
        transport.Message += json => Message?.Invoke(json);
        transport.Failed += error =>
        {
            SetMicrophoneEnabled(false);
            Failed?.Invoke(error);
        };
        transport.Peer.OnAudioFrameReceived += frame =>
        {
            if (transport.IsStopped || frame.AudioFormat.Codec != AudioCodecsEnum.OPUS) return;
            try { Opus?.Invoke(frame.EncodedAudio); }
            catch (Exception error) { transport.ReportFailure(error); }
        };
        transport.Peer.OnReceiveReport += (_, _, report) =>
        {
            if (transport.IsStopped || transport.Peer.VideoLocalTrack is not { } video) return;
            if (!report.FeedbackMessages.Any(feedback => feedback.Header.PacketType == RTCPReportTypesEnum.PSFB &&
                (feedback.Header.PayloadFeedbackMessageType switch
                {
                    PSFBFeedbackTypesEnum.PLI => feedback.MediaSSRC == video.Ssrc,
                    PSFBFeedbackTypesEnum.FIR => feedback.FeedbackSSRCs?.Contains(video.Ssrc) == true,
                    _ => false
                }))) return;
            try { KeyFrameRequested?.Invoke(); }
            catch (Exception error) { transport.ReportFailure(error); }
        };
    }

    public async Task StartAsync(Func<string, Task<string>> signal, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(signal);
        transport.Begin();
        try
        {
            token.ThrowIfCancellationRequested();
            await transport.CreateChannelAsync().ConfigureAwait(false);
            var offer = await transport.LocalSdpAsync(RTCSdpType.offer, token).ConfigureAwait(false);
            var answer = await transport.UntilStoppedAsync(signal(offer), token).ConfigureAwait(false);
            transport.ApplyRemote(RTCSdpType.answer, answer);
            await transport.UntilStoppedAsync(transport.Ready.WaitAsync(TimeSpan.FromSeconds(30)), token)
                .ConfigureAwait(false);
            if (transport.DuplexAudio) microphone.Ready(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Dispose();
            throw;
        }
        catch (Exception error)
        {
            try { transport.ReportFailure(error); }
            finally { Dispose(); }
            throw;
        }
    }

    public void Send(string json) => transport.Send(json);

    public bool MicrophoneEnabled => microphone.Enabled;
    public double MicrophoneLevel => microphone.Level;
    public void SetMicrophoneEnabled(bool enabled) => microphone.SetEnabled(enabled);

    public void Push(byte[] annexB, long captureTicks) => TryPush(annexB, captureTicks);

    public bool TryPush(byte[] annexB, long captureTicks)
    {
        ArgumentNullException.ThrowIfNull(annexB);
        if (annexB.Length == 0) return false;

        lock (videoLock)
        {
            if (!transport.Connected) return false;
            if (firstCapture == null)
            {
                firstCapture = captureTicks;
                firstTimestamp = transport.Peer.VideoLocalTrack.Timestamp;
            }
            else if (captureTicks <= lastCapture) return false;

            var elapsed = ((Int128)captureTicks - firstCapture.Value) * 90_000 / Stopwatch.Frequency;
            var timestamp = unchecked(firstTimestamp + (uint)elapsed);
            if (captureTicks != firstCapture.Value && timestamp == lastTimestamp) return false;

            lastCapture = captureTicks;
            lastTimestamp = timestamp;
            transport.Peer.SendVideoAt(timestamp, annexB);
            return true;
        }
    }

    public void Dispose()
    {
        microphone.Dispose();
        transport.Dispose();
    }
}
#endif

public sealed class NativeLoopback : IDisposable
{
    readonly NativePeerTransport transport;

    public event Action<string>? Message;
    public event Action<byte[]>? Video;
    public event Action? Opened;

    public NativeLoopback() : this(new NativePeerTransport(offerer: false, IPAddress.Loopback)) { }

    internal NativeLoopback(NativePeerTransport transport)
    {
        this.transport = transport;
        transport.Peer.VideoStream.AddBuffer(TimeSpan.FromMilliseconds(50));
        transport.Message += json => Message?.Invoke(json);
        transport.Opened += () => Opened?.Invoke();
        transport.Peer.OnVideoFrameReceived += (_, _, frame, format) =>
        {
            if (transport.IsStopped || format.Codec != VideoCodecsEnum.H264) return;
            try { Video?.Invoke(frame); }
            catch (Exception error) { transport.ReportFailure(error); }
        };
    }

    public async Task<string> AnswerAsync(string sdp)
    {
        transport.Begin();
        try
        {
            await transport.CreateChannelAsync().ConfigureAwait(false);
            transport.ApplyRemote(RTCSdpType.offer, sdp);
            return await transport.LocalSdpAsync(RTCSdpType.answer, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Send(string json) => transport.Send(json);

    public void Dispose() => transport.Dispose();
}

sealed class NativePeerTransport : IDisposable
{
    const string VideoParameters = "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e02a";
    readonly TaskCompletionSource gathered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource<Exception> stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    volatile RTCDataChannel? channel;
    int started;
    int disposed;

    public RTCPeerConnection Peer { get; }
    public bool DuplexAudio { get; }
    public Task Ready => ready.Task;
    public bool IsStopped => stopped.Task.IsCompleted;
    public bool Connected => !IsStopped && Peer.connectionState == RTCPeerConnectionState.connected;
    public event Action<string>? Message;
    public event Action? Opened;
    public event Action<Exception>? Failed;

    public NativePeerTransport(bool offerer, IPAddress? bindAddress = null, bool duplexAudio = false)
    {
        DuplexAudio = duplexAudio;
        Peer = new(new RTCConfiguration
        {
            bundlePolicy = RTCBundlePolicy.max_bundle, X_UseRtpFeedbackProfile = true, X_BindAddress = bindAddress
        });
        Peer.onicegatheringstatechange += state =>
        {
            if (state == RTCIceGatheringState.complete) gathered.TrySetResult();
        };
        if (Peer.iceGatheringState == RTCIceGatheringState.complete) gathered.TrySetResult();

        Peer.onconnectionstatechange += state =>
        {
            if (state is RTCPeerConnectionState.disconnected or RTCPeerConnectionState.failed or RTCPeerConnectionState.closed)
            {
                var reason = Peer.DtlsTransportInfo.Reason;
                ReportFailure(new IOException(string.IsNullOrEmpty(reason)
                    ? $"WebRTC connection {state}." : $"WebRTC connection {state}: {reason}"));
            }
        };
        Peer.sctp.OnStateChanged += state =>
        {
            if (state == RTCSctpTransportState.Closed) ReportFailure(new IOException("WebRTC SCTP transport closed."));
        };

        Peer.addTrack(new MediaStreamTrack(SDPMediaTypesEnum.audio, false,
            [new(SDPMediaTypesEnum.audio, 111, "opus/48000/2", "minptime=10;useinbandfec=1")],
            duplexAudio ? MediaStreamStatusEnum.SendRecv :
                offerer ? MediaStreamStatusEnum.RecvOnly : MediaStreamStatusEnum.SendOnly));
        Peer.addTrack(new MediaStreamTrack(SDPMediaTypesEnum.video, false,
            [new(SDPMediaTypesEnum.video, 102, "H264/90000", VideoParameters)],
            offerer ? MediaStreamStatusEnum.SendOnly : MediaStreamStatusEnum.RecvOnly));
    }

    public void Begin()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("A WebRTC transport can only be started once.");
    }

    public async Task CreateChannelAsync()
    {
        var data = await Peer.createDataChannel("", new RTCDataChannelInit
        {
            id = 0, negotiated = true, ordered = true
        }).ConfigureAwait(false);
        channel = data;
        data.onopen += () =>
        {
            if (IsStopped) return;
            ready.TrySetResult();
            try { Opened?.Invoke(); }
            catch (Exception error) { ReportFailure(error); }
        };
        data.onmessage += (_, protocol, bytes) =>
        {
            if (IsStopped || protocol is not (DataChannelPayloadProtocols.WebRTC_String or DataChannelPayloadProtocols.WebRTC_String_Empty)) return;
            try { Message?.Invoke(protocol == DataChannelPayloadProtocols.WebRTC_String_Empty ? "" : Encoding.UTF8.GetString(bytes)); }
            catch (Exception error) { ReportFailure(error); }
        };
        data.onerror += error => ReportFailure(new IOException($"WebRTC data channel error: {error}"));
        data.onclose += () => ReportFailure(new IOException("WebRTC data channel closed."));
    }

    public async Task<string> LocalSdpAsync(RTCSdpType type, CancellationToken token)
    {
        await UntilStoppedAsync(gathered.Task.WaitAsync(TimeSpan.FromSeconds(10)), token).ConfigureAwait(false);
        var description = type == RTCSdpType.offer ? Peer.createOffer() : Peer.createAnswer();
        if (!description.sdp.Contains("\r\na=candidate:", StringComparison.Ordinal))
            throw new IOException("ICE did not find a local candidate.");
        await Peer.setLocalDescription(description).ConfigureAwait(false);
        return description.sdp;
    }

    public void ApplyRemote(RTCSdpType type, string sdp)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sdp);
        var description = SDP.ParseSDPDescription(sdp);
        if (DuplexAudio)
        {
            var audio = description.Media.FirstOrDefault(media => media.Media == SDPMediaTypesEnum.audio);
            if (audio == null || audio.Port == 0 ||
                (audio.MediaStreamStatus ?? description.SessionMediaStreamStatus ?? MediaStreamStatusEnum.SendRecv) != MediaStreamStatusEnum.SendRecv ||
                !audio.MediaFormats.Values.Any(format => string.Equals(format.Rtpmap, "opus/48000/2", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"WebRTC {type} requires bidirectional Opus audio.");
        }
        var video = description.Media.FirstOrDefault(media => media.Media == SDPMediaTypesEnum.video && media.Port != 0);
        var direction = video?.MediaStreamStatus ?? description.SessionMediaStreamStatus ?? MediaStreamStatusEnum.SendRecv;
        var required = type == RTCSdpType.answer ? MediaStreamStatusEnum.RecvOnly : MediaStreamStatusEnum.SendOnly;
        if (video == null || (direction != required && direction != MediaStreamStatusEnum.SendRecv) ||
            !video.MediaFormats.Values.Any(format => format.IsH264 && format.Fmtp?.Split(';').Any(parameter =>
                parameter.Trim().Equals("packetization-mode=1", StringComparison.OrdinalIgnoreCase)) == true))
            throw new InvalidDataException($"WebRTC {type} requires active H.264 video (packetization-mode=1).");
        if (!description.Media.Any(media => media.Media == SDPMediaTypesEnum.application && media.Port != 0 && media.SctpPort != 0))
            throw new InvalidDataException($"WebRTC {type} requires an SCTP data channel.");

        var result = Peer.setRemoteDescription(new RTCSessionDescriptionInit { type = type, sdp = sdp });
        if (result != SetDescriptionResultEnum.OK)
            throw new InvalidDataException($"WebRTC rejected the {type}: {result}.");
    }

    public void Send(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        var data = channel;
        if (!Connected || data?.readyState != RTCDataChannelState.open)
            throw new InvalidOperationException("The WebRTC data channel is not open.");
        data.send(json);
    }

    public async Task UntilStoppedAsync(Task operation, CancellationToken token)
    {
        await Task.WhenAny(operation, stopped.Task).WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (IsStopped) throw await stopped.Task.ConfigureAwait(false);
        await operation.ConfigureAwait(false);
    }

    public async Task<T> UntilStoppedAsync<T>(Task<T> operation, CancellationToken token)
    {
        await UntilStoppedAsync((Task)operation, token).ConfigureAwait(false);
        return await operation.ConfigureAwait(false);
    }

    public void ReportFailure(Exception error)
    {
        if (Volatile.Read(ref disposed) != 0 || !stopped.TrySetResult(error)) return;
        try { Failed?.Invoke(error); }
        catch (Exception observerError) { Trace.TraceError(observerError.ToString()); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stopped.TrySetResult(new ObjectDisposedException(nameof(NativePeerTransport)));
        Peer.Dispose();
    }
}
