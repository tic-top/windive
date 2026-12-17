using System.Text.Json.Nodes;

sealed partial class SessionController
{
    internal bool ProbeEditorFocused => editorFocused;

    internal void SetupProbeCommandSession() => commands = new NativeCommands(application,
        _ => throw new InvalidOperationException("Unexpected send"),
        _ => throw new InvalidOperationException("Unexpected input"), () => Task.CompletedTask, () => { })
        { StrictFrames = true, ReleaseInput = Runner.ReleaseInput };

    internal void SetupProbeDisplay() => PrepareDisplay();

    internal void ResetProbeDisplay()
    {
        SetupProbeCommandSession();
        commands!.ResetFrames();
        PrepareDisplay();
        if (commands.RecordFrame(1, frame, 0)) throw new InvalidDataException("Old frame accepted");
        frame = new Size(640, 480);
    }

    internal void SetupProbeTask(bool connected = false)
    {
        running = true;
        ready = taskSent = connected;
        application.Dispatch("start", new() { ["voice"] = false });
    }

    internal void SetupProbeVoice()
    {
        application.Dispatch("disconnect");
        voice = true;
        taskSent = false;
        application.Dispatch("start", new() { ["voice"] = true });
    }

    internal void SetupProbeListening()
    {
        taskSent = true;
        application.Dispatch("server", new()
        {
            ["expectedSessionId"] = "synthetic",
            ["event"] = JsonNode.Parse("""{"type":"session.created","session":{"id":"synthetic"}}""")
        });
    }

    internal void ProbeVoiceFailure()
    {
        running = true;
        SetupProbeVoice();
        history.Started(application.Generation);
        history.BindSession("synthetic");
        SetupProbeListening();
        HandleMessage("""{"type":"error","error":{"code":"service_unavailable","message":"Try later"}}""",
            application.Generation, System.Diagnostics.Stopwatch.GetTimestamp()).GetAwaiter().GetResult();
        if (!stopping || !shutdown.IsCancellationRequested || application.State.Connection != "idle")
            throw new InvalidDataException("Server failure did not close the old voice connection");
        running = false;
        host.Ended(false);
    }

    internal void SubmitProbeTask() => application.Dispatch("submit");

    /// A session the user started whose core `start` has not been dispatched yet (login read, history opened).
    internal void SetupProbeConnecting(bool voiceSession)
    {
        running = true;
        voice = voiceSession;
    }

    /// A voice session working on a spoken task, with a command queue for its Stop to pause.
    internal void SetupProbeVoiceWorking()
    {
        running = true;
        SetupProbeVoice();
        SetupProbeListening();
        SubmitProbeTask();
        commands = new NativeCommands(application, _ => throw new InvalidOperationException("Unexpected send"),
            _ => throw new InvalidOperationException("Unexpected input"), () => Task.CompletedTask, () => { })
            { StrictFrames = true, ReleaseInput = Runner.ReleaseInput };
    }

    internal void EndProbeSession()
    {
        application.Dispatch("disconnect");
        commands = null;
        inspection = null;
        voice = running = ready = taskSent = false;
    }

    internal static void SetupProbePrompts(params string[] prompts)
    {
        recentPrompts.Clear();
        recentPrompts.AddRange(prompts);
    }

    internal RealtimeInspection SetupProbeDisplaySwitch(Func<long> clock, Action<string> skipped, Action submitted)
    {
        commands = new NativeCommands(application, _ => throw new InvalidOperationException("Unexpected send"),
            _ => throw new InvalidOperationException("Unexpected input"), () => Task.CompletedTask, () => { })
            { StrictFrames = true, NowNtp = () => 100 };
        var old = new RealtimeInspection(frame, Bounds, null, clock);
        old.Stop();
        var capture = inspection = new RealtimeInspection(frame, Bounds, null, clock) { FrameSkipped = skipped };
        capture.Start((_, _, _) => { submitted(); return true; }, _ => throw new InvalidOperationException("Unexpected capture"), default);
        long time = clock();
        switchedFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
        application.UpdateControl(new(0, 0, ApplicationCore.ControlKind.Switching, 0));
        if (Control.Allowed != 0 || Control.Submit == 0) throw new InvalidDataException("Switch permissions");
        var generation = commands.FrameGeneration;
        if (AcceptDisplayFrame(old, generation, time, 99, frame) ||
            AcceptDisplayFrame(capture, generation + 1, time, 99, frame) || switchedFrame.Task.IsCompleted)
            throw new InvalidDataException("Late display frame accepted");
        if (!AcceptDisplayFrame(capture, generation, time, 100, frame) || !switchedFrame.Task.IsCompletedSuccessfully)
            throw new InvalidDataException("New display frame ignored");
        switchedFrame = null;
        application.UpdateControl(new(0, 0, ApplicationCore.ControlKind.Switched, 0));
        if (Control.Allowed == 0) throw new InvalidDataException("Switch never completed");
        return capture;
    }
}
