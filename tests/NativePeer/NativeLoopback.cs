using System.Net;
using System.Text;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

sealed class NativeLoopback : IDisposable
{
    internal static string Executable => Path.GetFullPath(Path.Combine(".build", "tailrtc", "target", "release",
        OperatingSystem.IsWindows() ? "windive-rtc.exe" : "windive-rtc"));

    readonly NativePeerTransport transport;

    public event Action<string>? Message;
    public event Action<byte[]>? Video;
    public event Action? Opened;

    public NativeLoopback() : this(new NativePeerTransport()) { }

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

    public Task<string> AnswerAsync(string sdp) => transport.AnswerAsync(sdp);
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
    int disposed;

    public RTCPeerConnection Peer { get; }
    public Task Ready => ready.Task;
    public bool IsStopped => stopped.Task.IsCompleted;
    public event Action<string>? Message;
    public event Action<byte[]>? Bytes;
    public event Action? Opened;

    public NativePeerTransport(bool duplexAudio = false)
    {
        Peer = new(new RTCConfiguration
        {
            bundlePolicy = RTCBundlePolicy.max_bundle, X_UseRtpFeedbackProfile = true, X_BindAddress = IPAddress.Loopback
        });
        Peer.onicegatheringstatechange += state =>
        {
            if (state == RTCIceGatheringState.complete) gathered.TrySetResult();
        };
        if (Peer.iceGatheringState == RTCIceGatheringState.complete) gathered.TrySetResult();
        Peer.onconnectionstatechange += state =>
        {
            if (state is RTCPeerConnectionState.disconnected or RTCPeerConnectionState.failed or RTCPeerConnectionState.closed)
                ReportFailure(new IOException($"WebRTC connection {state}."));
        };
        Peer.sctp.OnStateChanged += state =>
        {
            if (state == RTCSctpTransportState.Closed) ReportFailure(new IOException("WebRTC SCTP transport closed."));
        };
        Peer.addTrack(new MediaStreamTrack(SDPMediaTypesEnum.audio, false,
            [new(SDPMediaTypesEnum.audio, 111, "opus/48000/2", "minptime=10;useinbandfec=1")],
            duplexAudio ? MediaStreamStatusEnum.SendRecv : MediaStreamStatusEnum.SendOnly));
        Peer.addTrack(new MediaStreamTrack(SDPMediaTypesEnum.video, false,
            [new(SDPMediaTypesEnum.video, 102, "H264/90000", VideoParameters)], MediaStreamStatusEnum.RecvOnly));
    }

    public async Task<string> AnswerAsync(string sdp)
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
            if (!IsStopped && protocol == DataChannelPayloadProtocols.WebRTC_Binary) Bytes?.Invoke(bytes);
            if (IsStopped || protocol is not (DataChannelPayloadProtocols.WebRTC_String or DataChannelPayloadProtocols.WebRTC_String_Empty)) return;
            try { Message?.Invoke(protocol == DataChannelPayloadProtocols.WebRTC_String_Empty ? "" : Encoding.UTF8.GetString(bytes)); }
            catch (Exception error) { ReportFailure(error); }
        };
        data.onerror += error => ReportFailure(new IOException($"WebRTC data channel error: {error}"));
        data.onclose += () => ReportFailure(new IOException("WebRTC data channel closed."));
        var result = Peer.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = sdp });
        if (result != SetDescriptionResultEnum.OK) throw new InvalidDataException($"WebRTC rejected the offer: {result}.");
        await gathered.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        var description = Peer.createAnswer();
        if (!description.sdp.Contains("\r\na=candidate:", StringComparison.Ordinal)) throw new IOException("Missing ICE candidate.");
        await Peer.setLocalDescription(description).ConfigureAwait(false);
        return description.sdp;
    }

    public void Send(string json)
    {
        var data = channel;
        if (IsStopped || data?.readyState != RTCDataChannelState.open)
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

    public void ReportFailure(Exception error) => stopped.TrySetResult(error);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stopped.TrySetResult(new ObjectDisposedException(nameof(NativePeerTransport)));
        Peer.Dispose();
    }
}
