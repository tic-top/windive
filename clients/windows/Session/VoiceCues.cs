sealed class VoiceCues(Action<ApplicationCore.VoiceSound> sound, Action<Exception> failed, TimeProvider? clock = null)
{
    readonly TimeProvider time = clock ?? TimeProvider.System;
    IRealtimePeer? microphone;
    long microphoneStartsAt;
    CancellationTokenSource? opening;

    TimeSpan Remaining => time.GetElapsedTime(time.GetTimestamp(), microphoneStartsAt);

    internal void Play(ApplicationCore.VoiceCue? cue)
    {
        if (cue == null) return;
        switch (cue.Sound)
        {
            case ApplicationCore.VoiceSound.Start:
                microphoneStartsAt = time.GetTimestamp() + (long)Math.Ceiling(cue.MicrophoneDelay * time.TimestampFrequency);
                break;
            case ApplicationCore.VoiceSound.End:
                try { SetMicrophone(false, microphone); }
                catch (Exception error) { failed(error); }
                break;
            default: throw new InvalidDataException($"Unknown voice sound {cue.Sound}");
        }
        sound(cue.Sound);
    }

    internal void SetMicrophone(bool enabled, IRealtimePeer? peer)
    {
        opening?.Cancel();
        opening = null;
        microphone = peer;
        if (enabled && peer != null && Remaining > TimeSpan.Zero) _ = OpenAsync(peer, (opening = new()).Token);
        else peer?.SetMicrophoneEnabled(enabled);
    }

    async Task OpenAsync(IRealtimePeer peer, CancellationToken token)
    {
        try
        {
            for (var wait = Remaining; wait > TimeSpan.Zero; wait = Remaining) await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds)), time, token);
            token.ThrowIfCancellationRequested();
            peer.SetMicrophoneEnabled(true);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { failed(error); }
    }
}
