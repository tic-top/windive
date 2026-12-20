using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

static class TailRtcAudioChecks
{
    public static async Task Run()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        string helper = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "NativeSession.exe" : "NativeSession");
        var inputs = new List<SyntheticInput>();
        await using IRealtimePeer peer = new TailRtcPeer(local: true, helper, sendAudio: true, openInput: () =>
        {
            var input = new SyntheticInput();
            inputs.Add(input);
            return input;
        }, processLauncher: start =>
        {
            start.ArgumentList.Add("--tailrtc-audio-helper");
            start.Environment["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "../../.."));
            return Process.Start(start);
        });
        var failure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Failed += error => failure.TrySetResult(error);

        await peer.StartAsync(Task.FromResult, token);
        Check(!peer.MicrophoneEnabled && peer.MicrophoneLevel == 0 && inputs.Count == 0, "Negotiation started capture.");
        peer.SetMicrophoneEnabled(true);
        Check(peer.MicrophoneEnabled && peer.MicrophoneLevel == 0, "The voice meter started with a nonzero level.");
        inputs[0].Supply(8192);
        await WaitForLevel(0.25);
        inputs[0].Supply(16384);
        await WaitForLevel(0.50);
        using (var stalled = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            stalled.CancelAfter(TimeSpan.FromSeconds(1));
            await WaitForLevel(0, stalled.Token);
        }
        Check(peer.MicrophoneEnabled, "A stale level stopped capture before the device timeout.");
        inputs[0].Supply(16384);
        await WaitForLevel(0.50);
        inputs[0].Supply(0);
        await WaitForLevel(0);
        Check(peer.MicrophoneEnabled, "Silent PCM stopped capture.");

        inputs[0].Supply(8192);
        await WaitForLevel(0.25);
        peer.SetMicrophoneEnabled(false);
        Check(!peer.MicrophoneEnabled && peer.MicrophoneLevel == 0 && inputs[0].Disposals == 1,
            "Pause left capture or a stale level active.");
        peer.SetMicrophoneEnabled(true);
        Check(peer.MicrophoneEnabled && peer.MicrophoneLevel == 0 && inputs.Count == 2,
            "Resume reused a closed device or stale level.");
        inputs[1].Supply(16384);
        await WaitForLevel(0.50);
        inputs[1].Interrupt();
        Check(await failure.Task.WaitAsync(token) is IOException { Message: "Synthetic input interrupted." },
            "The device interruption did not reach the peer.");
        Check(!peer.MicrophoneEnabled && peer.MicrophoneLevel == 0 && inputs[1].Disposals == 1,
            "Device interruption left capture or a stale level active.");
        Console.WriteLine("PASS TailRtc voice meter: synthetic RMS, stalled level expiry, silence, pause, resume and input interruption");

        async Task WaitForLevel(double expected, CancellationToken? limit = null)
        {
            while (peer.MicrophoneLevel != expected) await Task.Delay(5, limit ?? token);
        }
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    sealed class SyntheticInput : INativeAudioInput
    {
        readonly ConcurrentQueue<short> amplitudes = new();
        int disposals;
        volatile bool interrupted;

        public int Disposals => Volatile.Read(ref disposals);
        public void Supply(short amplitude) => amplitudes.Enqueue(amplitude);
        public void Interrupt() => interrupted = true;

        public bool TryRead(short[] samples)
        {
            if (interrupted) throw new IOException("Synthetic input interrupted.");
            if (!amplitudes.TryDequeue(out short amplitude)) return false;
            for (int index = 0; index < samples.Length; index += 2)
            {
                samples[index] = amplitude;
                samples[index + 1] = (short)-amplitude;
            }
            return true;
        }

        public void Dispose() => Interlocked.Increment(ref disposals);
    }
}
