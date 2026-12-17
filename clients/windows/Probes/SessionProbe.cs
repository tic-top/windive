using System.Text.Json.Nodes;

sealed partial class SessionController
{
    internal bool ProbeEditorFocused => composerFocused;

    internal void SetupProbeDisplay() => PrepareDisplay();

    internal CancellationTokenSource SetupProbeTakeover()
    {
        commands = new NativeCommands(application, _ => throw new InvalidOperationException("Unexpected send"),
            _ => throw new InvalidOperationException("Unexpected input"), () => Task.CompletedTask, () => { })
            { StrictFrames = true, ReleaseInput = Runner.ReleaseInput };
        inspection = new RealtimeInspection(frame, Bounds, display.DeviceName);
        sourceLifetime = new CancellationTokenSource();
        PauseControl();
        return sourceLifetime;
    }

    internal void ResetProbeDisplay()
    {
        inspection!.Stop();
        PrepareDisplay();
        commands!.Resume();
        if (commands.RecordFrame(1, frame, 0)) throw new InvalidDataException("Old frame accepted");
        paused = false;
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

    internal void EndProbeSession()
    {
        application.Dispatch("disconnect");
        voice = running = ready = taskSent = false;
    }

    internal void SetupProbePause(bool takeover, bool updateGate = false)
    {
        paused = takeover;
        if (updateGate) UpdateGate();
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
        var old = inspection!;
        var capture = inspection = new RealtimeInspection(frame, Bounds, null, clock) { FrameSkipped = skipped };
        capture.Start((_, _, _) => { submitted(); return true; }, _ => throw new InvalidOperationException("Unexpected capture"), default);
        long time = clock();
        switchedFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var generation = commands.FrameGeneration;
        if (AcceptDisplayFrame(old, generation, time, 99, frame) ||
            AcceptDisplayFrame(capture, generation + 1, time, 99, frame) || switchedFrame.Task.IsCompleted)
            throw new InvalidDataException("Late display frame accepted");
        if (!AcceptDisplayFrame(capture, generation, time, 100, frame) || !switchedFrame.Task.IsCompletedSuccessfully)
            throw new InvalidDataException("New display frame ignored");
        switchedFrame = null;
        return capture;
    }
}
