interface IRealtimePeer : IDisposable, IAsyncDisposable
{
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
