sealed class MicrophoneFailure(Exception cause) : IOException(cause.Message, cause);

interface IRealtimePeer : IDisposable, IAsyncDisposable
{
    event Action<string>? Message;
    event Action<Exception>? Failed;
    event Action? KeyFrameRequested;
    event Action<byte[]>? Opus;
    event Action<bool>? IceChanged;
    event Action<bool>? SlowConnectionChanged { add { } remove { } }
    event Action<long>? BitrateEstimated { add { } remove { } }
    bool Expired { get; }
    bool MicrophoneEnabled { get; }
    double MicrophoneLevel { get; }
    double MicrophoneVolume { set { } }
    Task StartAsync(Func<string, Task<string>> signal, CancellationToken token);
    void Send(string json);
    void SendHistory(string json) => Send(json);
    bool TryPush(byte[] annexB, long captureTicks);
    void SetMicrophoneEnabled(bool enabled);
    void SeekBitrate(long maximum) { }
    event Action<string?>? RecordingFailed { add { } remove { } }
    void Record(byte[] command) { }
    void FinishRecording(double seconds) { }
}

sealed class PeerLine(IRealtimePeer peer) : IAsyncDisposable
{
    internal IRealtimePeer Peer { get; private set; } = peer;

    internal async Task Replace(Func<IRealtimePeer> next)
    {
        await Peer.DisposeAsync();
        Peer = next();
    }

    public ValueTask DisposeAsync() => Peer.DisposeAsync();
}
