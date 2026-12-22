using System.Diagnostics;

sealed class VoiceCues(Action<ApplicationCore.VoiceSound> sound, Action<Exception> failed)
{
    IRealtimePeer? microphone;
    long microphoneStartsAt;
    CancellationTokenSource? opening;

    double Remaining => (microphoneStartsAt - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;

    internal void Play(ApplicationCore.VoiceCue? cue)
    {
        if (cue == null) return;
        switch (cue.Sound)
        {
            case ApplicationCore.VoiceSound.Start:
                microphoneStartsAt = Stopwatch.GetTimestamp() + (long)Math.Ceiling(cue.MicrophoneDelay * Stopwatch.Frequency);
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
        if (enabled && peer != null && Remaining > 0) _ = OpenAsync(peer, (opening = new()).Token);
        else peer?.SetMicrophoneEnabled(enabled);
    }

    async Task OpenAsync(IRealtimePeer peer, CancellationToken token)
    {
        try
        {
            while (Remaining is > 0 and var wait) await Task.Delay((int)Math.Ceiling(wait), token);
            token.ThrowIfCancellationRequested();
            peer.SetMicrophoneEnabled(true);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { failed(error); }
    }
}
