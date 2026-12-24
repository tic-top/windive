using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

static class TailRtcAudioChecks
{
    public static async Task Run()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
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
        var ice = new ConcurrentQueue<bool>();
        peer.IceChanged += ice.Enqueue;
        var rates = new ConcurrentQueue<long>();
        peer.BitrateEstimated += rates.Enqueue;

        await peer.StartAsync(Task.FromResult, token);
        while (ice.Count < 2) await Task.Delay(5, token);
        Check(ice.SequenceEqual([false, true]) && !failure.Task.IsCompleted, "ICE events did not reach the peer in order.");
        Check(rates.SequenceEqual([2_000_000L]), "The bitrate estimate did not reach the peer.");
        Check(!peer.MicrophoneEnabled && peer.MicrophoneLevel == 0 && inputs.Count == 0, "Negotiation started capture.");
        peer.SetMicrophoneEnabled(true);
        Check(peer.MicrophoneEnabled && peer.MicrophoneLevel == 0, "The voice meter started with a nonzero level.");
        inputs[0].Speak();
        await WaitForLevel(speaking: true);
        await WaitForLevel(speaking: false);
        Check(peer.MicrophoneEnabled, "A fading level stopped capture before the device timeout.");
        inputs[0].Speak();
        await WaitForLevel(speaking: true);
        inputs[0].Supply(0, 100);
        await WaitForLevel(speaking: false);
        Check(peer.MicrophoneEnabled, "Silent PCM stopped capture.");

        inputs[0].Speak();
        await WaitForLevel(speaking: true);
        peer.SetMicrophoneEnabled(false);
        Check(!peer.MicrophoneEnabled && peer.MicrophoneLevel == 0 && inputs[0].Disposals == 1,
            "Pause left capture or a stale level active.");
        peer.SetMicrophoneEnabled(true);
        Check(peer.MicrophoneEnabled && peer.MicrophoneLevel == 0 && inputs.Count == 2,
            "Resume reused a closed device or stale level.");
        inputs[1].Speak();
        await WaitForLevel(speaking: true);
        inputs[1].Interrupt();
        Check(await failure.Task.WaitAsync(token) is MicrophoneFailure { Message: "Synthetic input interrupted." },
            "The device interruption did not reach the peer.");
        Check(!peer.MicrophoneEnabled && peer.MicrophoneLevel == 0 && inputs[1].Disposals == 1,
            "Device interruption left capture or a stale level active.");
        Console.WriteLine("PASS TailRtc voice meter: --ice-events order, synthetic voice, fading after a stall, silence, pause, resume and input interruption");

        async Task WaitForLevel(bool speaking)
        {
            while (speaking ? peer.MicrophoneLevel < 0.2 : peer.MicrophoneLevel != 0) await Task.Delay(5, token);
        }
    }

    public static async Task RunMicrophone()
    {
        var devices = new FakeDevices { Device = "built-in" };
        var inputs = new List<SyntheticInput>();
        var failures = new ConcurrentQueue<Exception>();
        int refusals = 0;
        using var microphone = new DefaultMicrophone(() =>
        {
            if (refusals-- > 0) throw new IOException("Synthetic input refused.");
            var input = new SyntheticInput();
            inputs.Add(input);
            return input;
        }, devices, () => true, sender => sender.Pump((_, _) => { }), failures.Enqueue);
        microphone.Ready(default);
        microphone.SetEnabled(true);
        devices.Change("built-in");
        Check(inputs.Count == 1, "The same default device rebuilt the stream.");
        devices.Change("usb");
        Check(inputs.Count == 2 && inputs[0].Disposals == 1, "A new default device did not rebuild the stream.");
        devices.Change(null);
        Check(inputs[1].Disposals == 1 && microphone.Enabled && microphone.Level == 0, "A missing device ended the microphone.");
        refusals = 1;
        devices.Change("built-in");
        Check(inputs.Count == 2, "A refused start opened a stream.");
        await Until(() => inputs.Count == 3);
        inputs[2].Interrupt();
        await Until(() => inputs[2].Disposals == 1);
        devices.Device = "usb";
        await Until(() => inputs.Count == 4);
        Check(failures.IsEmpty && microphone.Enabled, "A recovered device reported a failure.");
        microphone.SetEnabled(false);
        Check(inputs[3].Disposals == 1 && devices.Observers == 0, "Disabling kept the device or its listener.");
        refusals = 2;
        microphone.SetEnabled(true);
        await Until(() => !failures.IsEmpty);
        Check(failures.Count == 1 && !microphone.Enabled && devices.Observers == 0, "Two refused starts did not fail once.");
        Console.WriteLine("PASS default microphone change, missing device, retry, lost stream and release");

        static async Task Until(Func<bool> condition)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!condition()) await Task.Delay(5, limit.Token);
        }
    }

    sealed class FakeDevices : IMicrophoneDevices
    {
        sealed class Subscription(FakeDevices owner) : IDisposable
        {
            public void Dispose() => owner.changed = null;
        }

        Action? changed;
        internal string? Device;
        internal int Observers => changed == null ? 0 : 1;
        public string? Current() => Volatile.Read(ref Device);
        public IDisposable? Observe(Action action)
        {
            changed = action;
            return new Subscription(this);
        }

        internal void Change(string? device)
        {
            Volatile.Write(ref Device, device);
            changed?.Invoke();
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
        public void Speak() => Supply(3000, 25);
        public void Supply(short amplitude, int frames)
        {
            for (int frame = 0; frame < frames; frame++) amplitudes.Enqueue(amplitude);
        }
        public void Interrupt() => interrupted = true;

        public bool TryRead(short[] samples)
        {
            if (interrupted) throw new IOException("Synthetic input interrupted.");
            if (!amplitudes.TryDequeue(out short amplitude)) return false;
            SyntheticVoice.Fill(samples, amplitude);
            return true;
        }

        public void Dispose() => Interlocked.Increment(ref disposals);
    }
}
