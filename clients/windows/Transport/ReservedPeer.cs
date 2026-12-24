sealed record ReservedConnection(IRealtimePeer Peer, string SessionId, string Sdp);

sealed record ReservedClaim(ReservedConnection Connection, Action<bool> Finish);

sealed class ReservedPeer : IRealtimePeer
{
    readonly ReservedClaim claim;
    readonly PeerLine line;
    readonly Func<Task> renew;
    readonly Action<string?> identify;
    IRealtimePeer active;
    bool opened, finished;

    public event Action<string>? Message;
    public event Action<Exception>? Failed;
    public event Action? KeyFrameRequested;
    public event Action<byte[]>? Opus;
    public event Action<bool>? IceChanged;
    public event Action<bool>? SlowConnectionChanged;
    public event Action<long>? BitrateEstimated;
    public event Action<string?>? RecordingFailed;

    internal ReservedPeer(ReservedClaim claim, PeerLine line, Func<Task> renew, Action<string?> identify)
    {
        this.claim = claim;
        this.line = line;
        this.renew = renew;
        this.identify = identify;
        active = claim.Connection.Peer;
        Follow(active);
    }

    void Follow(IRealtimePeer peer)
    {
        active = peer;
        peer.Message += text => { if (active == peer) Message?.Invoke(text); };
        peer.Failed += error => { if (active == peer) Failed?.Invoke(error); };
        peer.KeyFrameRequested += () => { if (active == peer) KeyFrameRequested?.Invoke(); };
        peer.Opus += packet => { if (active == peer) Opus?.Invoke(packet); };
        peer.IceChanged += connected => { if (active == peer) IceChanged?.Invoke(connected); };
        peer.SlowConnectionChanged += slow => { if (active == peer) SlowConnectionChanged?.Invoke(slow); };
        peer.BitrateEstimated += bitrate => { if (active == peer) BitrateEstimated?.Invoke(bitrate); };
        peer.RecordingFailed += reason => { if (active == peer) RecordingFailed?.Invoke(reason); };
    }

    void Finish()
    {
        if (finished) return;
        finished = true;
        claim.Finish(opened);
    }

    public async Task StartAsync(Func<string, Task<string>> signal, CancellationToken token)
    {
        identify(claim.Connection.SessionId);
        try
        {
            await claim.Connection.Peer.StartAsync(_ => Task.FromResult(claim.Connection.Sdp), token);
            opened = true;
            line.Peer.Dispose();
            return;
        }
        catch (Exception) when (!token.IsCancellationRequested) { identify(null); }
        finally { Finish(); }
        await renew();
        Follow(line.Peer);
        await line.Peer.StartAsync(signal, token);
    }

    public bool Expired => active.Expired;
    public bool MicrophoneEnabled => active.MicrophoneEnabled;
    public double MicrophoneLevel => active.MicrophoneLevel;
    public double MicrophoneVolume { set => active.MicrophoneVolume = value; }
    public void Send(string json) => active.Send(json);
    public void SendHistory(string json) => active.SendHistory(json);
    public bool TryPush(byte[] annexB, long captureTicks) => active.TryPush(annexB, captureTicks);
    public void SetMicrophoneEnabled(bool enabled) => active.SetMicrophoneEnabled(enabled);
    public void SeekBitrate(long maximum) => active.SeekBitrate(maximum);
    public void Record(byte[] command) => active.Record(command);
    public void FinishRecording(double seconds) => active.FinishRecording(seconds);

    public void Dispose()
    {
        Finish();
        if (opened) claim.Connection.Peer.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        if (opened) await claim.Connection.Peer.DisposeAsync();
    }
}
