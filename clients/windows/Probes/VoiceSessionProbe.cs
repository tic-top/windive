using System.Diagnostics;

sealed partial class SessionController
{
    enum VoiceEvent { Start, End, Open, Close }

    sealed class RecordingPeer(Action<VoiceEvent> record) : IRealtimePeer
    {
        public event Action<string>? Message { add { } remove { } }
        public event Action<Exception>? Failed { add { } remove { } }
        public event Action? KeyFrameRequested { add { } remove { } }
        public event Action<byte[]>? Opus { add { } remove { } }
        public event Action<bool>? IceChanged { add { } remove { } }
        public bool Expired => false;
        public bool MicrophoneEnabled { get; private set; }
        public double MicrophoneLevel => 0;
        public Task StartAsync(Func<string, Task<string>> signal, CancellationToken token) => Task.CompletedTask;
        public void Send(string json) { }
        public bool TryPush(byte[] annexB, long captureTicks) => false;
        public void SetMicrophoneEnabled(bool enabled)
        {
            if (enabled == MicrophoneEnabled) return;
            MicrophoneEnabled = enabled;
            record(enabled ? VoiceEvent.Open : VoiceEvent.Close);
        }
        public void Dispose() { }
        public ValueTask DisposeAsync() => default;
    }

    internal sealed class QuietHost : ISessionHost
    {
        sealed class QuietTimer : ISessionTimer
        {
            public void Start() { }
            public void Stop() { }
            public void Dispose() { }
        }

        public ISessionTimer CreateTimer(int interval, Action tick) => new QuietTimer();
        public ILatencyDisplay OpenLatencyDisplay() => throw new InvalidOperationException("Unexpected latency display");
        public void Post(Action action) => action();
        public bool HasFocus => false;
        public bool ComposerVisible => false;
        public bool OwnsPointer(Point position) => false;
        public bool InputMonitored => true;
        public bool ApplySharingPolicy() => true;
        public int SelectedDisplay => 0;
        public void DisplaySelected(int index) { }
        public string Status { get; private set; } = "";
        public void SetStatus(string text, bool isError, bool copy, bool diagnostics, bool keepsFailed) => Status = text;
        public void RefreshComposer() { }
        public void RefreshSharing() { }
        public void MicrophoneGateChanged() { }
        public void RestorePrompt(string text) { }
        public void Leave(ComposerBar.Event change) { }
        public void Expand(bool focus) { }
        public void Fail(ComposerBar.Failure failure) { }
        public void ReturnPrompt(string text) { }
        public void Ended(bool exit) { }
        public void ShowNotice(ComposerBar.Notice? notice, ComposerBar.Source source) { }
        public void ProtectControls(string? type, Point point, bool dragging) { }
        public void RestoreControls() { }
        public void Preview(IReadOnlyList<CommandCore.Mark>? marks) { }
        public Task<bool> ConfirmAsync(Point local, string? action, double duration, Func<bool> active,
            Func<bool> canApprove, Action approve, CancellationToken token) => Task.FromResult(false);
    }

    internal static void ProbeVoiceCues(RunSettings settings, Action<Func<bool>> until)
    {
        var events = new List<VoiceEvent>();
        var clock = new ManualClock();
        void Expect(string step, params VoiceEvent[] expected)
        {
            if (!events.SequenceEqual(expected))
                throw new InvalidDataException($"Voice cues, {step}: {string.Join(", ", events)}");
        }
        void ExpectOpening(string step)
        {
            Expect(step, VoiceEvent.Start);
            clock.Advance(TimeSpan.FromMilliseconds(249));
            if (clock.Waiting != 1) throw new InvalidDataException($"Voice cues, {step}: the microphone stopped waiting 249 ms after the cue");
            Expect($"{step}, 249 ms after the cue", VoiceEvent.Start);
            clock.Advance(TimeSpan.FromMilliseconds(2));
            until(() => events.Count >= 2);
            Expect($"{step}, 251 ms after the cue", VoiceEvent.Start, VoiceEvent.Open);
        }
        void Elapse(string step, int milliseconds)
        {
            if (clock.Waiting != 0) throw new InvalidDataException($"Voice cues, {step}: the microphone still waits to open");
            clock.Advance(TimeSpan.FromMilliseconds(milliseconds));
        }
        SessionController Begin()
        {
            events.Clear();
            var controller = new SessionController(["--realtime"], null, true, settings, new QuietHost(), voiceClock: clock);
            controller.sound = played => events.Add(played == ApplicationCore.VoiceSound.Start ? VoiceEvent.Start : VoiceEvent.End);
            controller.running = true;
            controller.SetupProbeVoice();
            controller.peer = new RecordingPeer(events.Add);
            controller.SetupProbeCommandSession();
            controller.UpdateGate(controller.application.UpdateControl(new(0, 0, ApplicationCore.ControlKind.Blur, 0)));
            return controller;
        }
        void Connect(SessionController controller)
        {
            controller.session = "cues";
            controller.HandleMessage("""{"type":"session.created","session":{"id":"cues"}}""", controller.application.Generation,
                Stopwatch.GetTimestamp()).GetAwaiter().GetResult();
            controller.OpenMicrophone();
        }

        using (var controller = Begin())
        {
            Expect("before the connection");
            Connect(controller);
            ExpectOpening("connected");
            events.Clear();
            controller.ToggleMute();
            Expect("muted", VoiceEvent.Close, VoiceEvent.End);
            events.Clear();
            controller.ToggleMute();
            ExpectOpening("unmuted");
            events.Clear();
            controller.Interrupt(StopCause.VoiceDisconnect);
            Expect("voice turned off", VoiceEvent.Close, VoiceEvent.End);
        }
        using (var controller = Begin())
        {
            Connect(controller);
            controller.SetComposerFocus(true);
            Elapse("typing during the delay", 500);
            Expect("typing during the delay", VoiceEvent.Start);
            controller.SetComposerFocus(false);
            Expect("typing ended after the delay", VoiceEvent.Start, VoiceEvent.Open);
            controller.Stop(StopCause.PeerFailure, false, null);
            Expect("connection lost", VoiceEvent.Start, VoiceEvent.Open, VoiceEvent.Close);
        }
        using (var controller = Begin())
        {
            Connect(controller);
            controller.Interrupt(StopCause.VoiceDisconnect);
            Elapse("voice turned off during the delay", 500);
            Expect("voice turned off during the delay", VoiceEvent.Start, VoiceEvent.End);
        }
        using (var controller = Begin())
        {
            controller.Interrupt(StopCause.VoiceDisconnect);
            Expect("cancelled while connecting");
        }
        using (var controller = Begin())
        {
            controller.StopPressed();
            Expect("stopped while connecting", VoiceEvent.End);
        }
        using (var controller = Begin())
        {
            controller.Stop(StopCause.SessionError, false, null);
            Expect("failed to connect");
        }
        Console.WriteLine("PASS voice cues: the microphone opens 250 ms after the start cue and closes before the end cue");
        Console.WriteLine("PASS voice cues: silent on cancel, failure and connection loss");
    }
}
