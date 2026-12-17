using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

sealed partial class SessionController : IDisposable
{
    readonly ISessionHost host;
    readonly EffectExecutor effects;
    readonly ISessionTimer watch;
    internal readonly CommandRunner Runner;
    internal readonly RunSettings Settings;
    internal static bool MeasureLatency { get; set; }
    LatencyRecorder? latency;
    readonly CancellationTokenSource shutdown = new();
    readonly TaskCompletionSource verified = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Stopwatch clock = new();
    readonly bool pattern, loopback, stats, steady;
    Size frame;
    readonly DisplaySelection display;
    bool paused;
    bool composerFocused, exitOnStop;
    long pausedSince;
    readonly ApplicationCore application = new();
    internal ApplicationCore.SessionInfo? Info { get; set; }
    readonly RealtimeAnnotations annotations = new();
    /// Reopened by Start on the official endpoint once the token names its owner (`OpenHistory`).
    RealtimeHistory history;
    readonly long origin = Stopwatch.GetTimestamp();
    readonly RealtimeNack nack;
    /// The modifiers the model holds, for NACK lines sent from the video thread.
    volatile string[] heldModifiers = [];
    RealtimeHistory.Continuation? saved;
    RealtimeInspection? inspection;
    /// Index into `screens` the stream restarts on after a thumbnail click.
    int? switchTarget;
    TaskCompletionSource? switchedFrame;
    CancellationTokenSource? sourceLifetime;
    TaskCompletionSource? resumed;
    string task;
    bool voice;
    bool voicePaused => application.State.SuppressCommands;
    /// The history owner (macOS `promptAccount`): `SKYDIVE_ACCOUNT_ID`, or on the official endpoint
    /// the token's account once Start has read the login.
    string? account;
    /// `SKYDIVE_ACCOUNT_ID`. On the official endpoint the token must belong to it when it is set.
    readonly string? configuredAccount;
    readonly string scope;
    /// The checkpoint of the last window that Start resumes on the official endpoint, whose owner is
    /// known only then; elsewhere the constructor resumes it at once.
    readonly RealtimeHistory.Continuation? resuming;
    readonly Uri? endpoint;
    readonly string? signalError;
    /// The official endpoint takes the ChatGPT session of the local Codex login; another
    /// endpoint gets none (`SkydiveRealtimeSignal.usesChatGPTSession` on macOS).
    readonly bool official;
    internal static bool RequiresAccount => ApplicationCore.Endpoint(Environment.GetEnvironmentVariable("SKYDIVE_SIGNAL")).Official;
    internal static async Task CheckAccount() => _ = await ChatGPTSession.Read();
    internal static Task<string> LoginApplication() => Task.Run(() => CodexCLIExecutableLocator.Locate().Application);
    ChatGPTSession? credentials;
    NativeCommands? commands;
    NativePeer? peer;
    string? session;
    volatile bool blue;
    bool ready, taskSent, running;
    bool stopping;
    long lastFrame, videoStarted;
    int result = 1;
    /// macOS `ViewState.recentPrompts` and `resumeNext`: kept for the app run while prompts are remembered.
    static readonly List<string> recentPrompts = [];
    /// macOS `drafts.account`: the token account the recent prompts belong to (official endpoint).
    static string? promptAccount;
    internal static bool ResumeNext { get; set; }
    internal static IReadOnlyList<string> RecentPrompts => recentPrompts;
    internal bool PatternBlue { get => blue; set => blue = value; }

    internal Point? ExpectedPosition => Runner.ExpectedPosition;
    internal bool Pattern => pattern;
    internal bool Running => running;
    internal bool Stopping => stopping;
    internal bool Paused => paused;
    /// macOS `suppressCommands`: a voice session whose Stop halted the actions and the microphone.
    internal bool VoicePaused => voicePaused;
    internal bool Voice => voice;
    internal bool Live => running && !stopping;
    internal bool CanSubmit => Live && ready && taskSent;
    internal bool Checking => commands?.Checking == true;
    internal bool ExitOnStop => exitOnStop;
    internal int Result => result;
    internal string InitialTask => task;
    internal string? SignalError => signalError;
    internal string? Authority => endpoint?.Authority;
    internal string? SessionId => session;
    internal long Origin => origin;
    internal CancellationToken Cancellation => shutdown.Token;
    internal ApplicationCore.Snapshot State => application.State;
    internal RealtimeHistory.Continuation? Saved => saved;
    internal RealtimeHistory History => history;
    internal RealtimeAnnotations Annotations => annotations;
    internal RealtimeInspection? Inspection => inspection;
    internal NativeCommands? Commands => commands;
    internal Size Frame => frame;
    internal bool HasFrame => Interlocked.Read(ref lastFrame) != 0;
    internal Rectangle Bounds => display.Bounds;
    internal Rectangle DesktopBounds => display.DesktopBounds;
    internal DisplaySource[] Displays => display.Available();

    internal void ShowCanvas(Guid id) => annotations.ShowCanvas(id);
    internal void CloseCanvas(Guid id) => annotations.CloseCanvas(id);
    internal void RemoveCanvas(Guid id) => annotations.RemoveCanvas(id);
    internal void ClearCanvases() => annotations.Reset();

    internal SessionController(string[] args, RealtimeHistory.Continuation? previous, bool probe,
        RunSettings settings, ISessionHost host)
    {
        this.host = host;
        Settings = settings;
        annotations.CanvasesChanged += host.RefreshComposer;
        effects = new EffectExecutor(this, host);
        Runner = new CommandRunner(this, host);
        stats = args.Length >= 2 && args[0] == "--rtc-loopback" && args.Contains("--stats") &&
            !args.Except(["--rtc-loopback", "--stats", "--steady"]).Any();
        steady = stats && args.Contains("--steady");
        loopback = stats || args.SequenceEqual(["--rtc-loopback"]);
        pattern = loopback || args.SequenceEqual(["--realtime", "--pattern"]);
        // `--realtime` alone opens the window with an empty task, like the macOS composer;
        // `--realtime --voice` starts a voice-only session.
        bool empty = args.SequenceEqual(["--realtime"]);
        voice = args.SequenceEqual(["--realtime", "--voice"]);
        if (!pattern && !empty && !voice && (args.Length != 3 || args[0] != "--realtime" || args[1] != "--execute" ||
            string.IsNullOrWhiteSpace(args[2]) || args[2].StartsWith("--")))
            throw new ArgumentException("Use --rtc-loopback [--stats [--steady]], --realtime [--pattern | --voice | --execute \"task\"]");
        if (probe) endpoint = new Uri("http://localhost/");
        else if (!loopback)
        {
            var signal = ApplicationCore.Endpoint(Environment.GetEnvironmentVariable("SKYDIVE_SIGNAL"));
            endpoint = signal.Url;
            official = signal.Official;
            signalError = endpoint == null ? UICore.Text("windows.signal") : null;
            if (pattern && signalError != null) throw new ArgumentException(signalError);
        }
        configuredAccount = pattern ? null : Environment.GetEnvironmentVariable("SKYDIVE_ACCOUNT_ID");
        account = official ? null : configuredAccount;
        scope = endpoint?.OriginalString ?? "local";
        nack = new(origin);
        resuming = official ? previous : null;
        history = OpenHistory(official ? null : previous);
        frame = stats ? new Size(1600, 1000) : new Size(640, 480);
        task = pattern ? "Click green, then click the new blue rectangle once and stop." : empty || voice ? "" : args[2];
        display = new DisplaySelection(pattern);
        watch = host.CreateTimer(15, () =>
        {
            try { CheckState(); }
            catch (Exception error) { Stop(StopCause.ControlError, false, error.Message, failure: error); }
        });
    }

    /// macOS `openHistory`: this window's history, owned by `account` for `scope`. A checkpoint
    /// resumes only for the owner it was made for. History items are kept only while prompts are
    /// remembered (Settings), like macOS.
    RealtimeHistory OpenHistory(RealtimeHistory.Continuation? previous) => previous == null
        ? new RealtimeHistory(application, account, scope, retainHistoryItems: !pattern && Settings.RememberPrompts)
        : RealtimeHistory.Resume(application, previous, account, scope);

    internal string PhysicalActivity(RealtimeNack.Activity activity)
    {
        if (!Live) return "ignored:not_running";
        // Like the macOS global monitor: input to this window is not on the shared display,
        // and while it has focus commands wait (macOS `composerFocused`).
        if (host.HasFocus) return "ignored:control_window";
        nack.Record(activity, Stopwatch.GetTimestamp());
        if (activity == RealtimeNack.Activity.Pointer) latency?.PointerInterruption();
        try { return ApplyUserInput(activity) ? "takeover" : "ignored:core"; }
        catch (Exception error)
        {
            Stop(StopCause.ControlError, false, error.Message, failure: error);
            return "failed";
        }
    }

    bool ApplyUserInput(RealtimeNack.Activity activity)
    {
        var state = application.Dispatch("input", new JsonObject { ["activity"] = RealtimeNack.Name(activity) });
        effects.Apply(state).GetAwaiter().GetResult();
        return state.Effects.Contains(ApplicationCore.Effect.Takeover);
    }

    internal void TakeoverInput()
    {
        commands?.Takeover();
        Runner.ReleaseInput();
        Runner.ResetDisplay();
        inspection?.Interrupt();
        annotations.Clear();
        host.RefreshSharing();
    }

    void TraceVideoGate() => latency?.Gate(paused, voicePaused, composerFocused);

    internal void CheckState()
    {
        if (commands != null) heldModifiers = commands.HeldModifiers;
        // `--pattern` and the loopback tests stop on Esc; the window stops on Esc twice (HandleEscape).
        if (pattern && Desktop.Stopped) Stop(StopCause.Cancelled, false, null, true);
        else if (!pattern && !DisplayCurrent()) Stop(StopCause.DisplayChanged, false, UICore.Text("notice.screenChanged"), true);
        else if (!pattern && ((host.HasFocus && Runner.ExpectedPosition == null) || commands is not { Paused: false, Stopped: false }))
            Runner.ResetPointerTracking();
        else if (!pattern && Runner.PointerMoved(Desktop.CursorPosition, Runner.ExpectedPosition))
        {
            latency?.PointerInterruption();
            nack.Record(RealtimeNack.Activity.Pointer, Stopwatch.GetTimestamp());
            ApplyUserInput(RealtimeNack.Activity.Pointer);
        }
        // Like macOS, an interactive session has no time limit; the synthetic tests keep theirs.
        else if (pattern && clock.Elapsed.TotalSeconds > (steady ? 80 : 55))
            Stop(StopCause.ProbeTimeout, false, UICore.Text("windows.timedOut"));
        if (commands?.Paused == true || stopping || switchedFrame != null || switchTarget != null) return;
        long stamp = Interlocked.Read(ref lastFrame);
        if (videoStarted != 0 && stamp == 0 && Stopwatch.GetElapsedTime(videoStarted).TotalSeconds >= 32)
            Stop(StopCause.NoFirstFrame, false, UICore.Text("windows.noFirstFrame"));
        if (stamp != 0 && (inspection != null ? !inspection.IsHealthy : Stopwatch.GetElapsedTime(stamp).TotalSeconds >= 2))
            Stop(StopCause.VideoStalled, false, UICore.Text("windows.videoStalled"));
    }

    /// Ends the session; `notice` is what the window shows afterwards (macOS `finish`), null for
    /// an ordinary end or a stop by the user, which macOS ends without a notice.
    internal void Stop(StopCause source, bool success, string? notice, bool interrupted = false,
        string? reason = null, Exception? failure = null, ApplicationCore.ServerFailure? serverFailure = null)
    {
        if (stopping) return;
        stopping = true;
        latency?.Stopping(source, success, interrupted, voice, reason, failure, serverFailure);
        watch.Stop();
        result = success ? 0 : 1;
        Console.Error.WriteLine(serverFailure == null ? notice ?? (success ? "Completed" : "Stopped")
            : $"ServerFailure: {serverFailure.LogCode} ({serverFailure.LogType})");
        host.SetStatus(notice ?? "", isError: !success, reconnectVoice: serverFailure?.ReconnectVoice == true,
            copy: failure != null || serverFailure != null);
        try { peer?.SetMicrophoneEnabled(false); }
        catch (Exception error) { Console.Error.WriteLine(error.Message); }
        try { Runner.ReleaseInput(); }
        catch (Exception error) { result = 1; Console.Error.WriteLine(error.Message); }
        try
        {
            if (interrupted) commands?.Interrupt();
            else if (!success) commands?.Fail();
        }
        catch (Exception error) { Console.Error.WriteLine(error.Message); }
        if (ready && !loopback)
        {
            try { Send(ApplicationCore.CloseMessage()); }
            catch (Exception error) { Console.Error.WriteLine(error.Message); }
        }
        try { application.Dispatch("disconnect"); }
        finally { shutdown.Cancel(); }
    }

    internal void Interrupt(StopCause cause) => Stop(cause, false, null, true);

    internal void RequestExit(StopCause cause)
    {
        exitOnStop = true;
        Interrupt(cause);
    }

    void Post(Action action)
    {
        if (shutdown.IsCancellationRequested) return;
        try
        {
            host.Post(() =>
            {
                if (stopping) return;
                try { action(); }
                catch (Exception error) { Stop(StopCause.ControlError, false, error.Message, failure: error); }
            });
        }
        catch (InvalidOperationException) when (shutdown.IsCancellationRequested) { }
    }

    async Task<string> Signal(string offer)
    {
        // The official endpoint gets the macOS offer and User-Agent (user decision 2026-12-16,
        // core/SESSION-DIVERGENCES.md); any other gateway gets the Windows ones.
        var platform = official ? "macos" : "windows";
        var request = pattern ? RealtimeSessionInfo.Offer(offer, pattern, history.SessionFields(), platform: platform)
            : RealtimeSessionInfo.Offer(offer, pattern, history.SessionFields(), Settings.Reasoning, Settings.OfferInk, Settings.FrameTelemetry, platform: platform);
        var answer = await SkydiveRealtimeSignal.Exchange(endpoint!, official, credentials, request, shutdown.Token);
        session = answer.SessionId;
        return answer.Sdp;
    }

    internal void Send(object value) => PeerSend(Tagged(JsonSerializer.SerializeToNode(value)!.AsObject()));

    /// Every control event out goes through here, so the trace (SKYDIVE_TRACE) sees it.
    internal void PeerSend(string json)
    {
        RealtimeTrace.Shared?.Control("out", json);
        peer!.Send(json);
    }

    static string Tagged(JsonObject message)
    {
        message["event_id"] = Guid.NewGuid().ToString();
        return message.ToJsonString();
    }

    void StartTask()
    {
        if (!ready || taskSent || stopping || commands!.Paused || Interlocked.Read(ref lastFrame) == 0) return;
        taskSent = true;
        if (voice)
        {
            // macOS `observe(peer, voice: true)`: the session listens; there is no typed task.
            peer!.SetMicrophoneEnabled(!voicePaused && !paused);
            host.RefreshSharing();
            return;
        }
        SendPrompt(task);
        if (!pattern) host.PromptSent(task); // macOS empties the field once the task is sent
    }

    /// macOS `sendPrompt`: the typed text into the running session.
    void SendPrompt(string text)
    {
        var message = ApplicationCore.Text(text);
        var json = Tagged(message);
        latency?.Metrics.Submitted(message["event_id"]!.GetValue<string>(), Stopwatch.GetTimestamp());
        PeerSend(json);
        _ = effects.Apply(application.Dispatch("submit", new() { ["id"] = message["event_id"]!.GetValue<string>() }));
        if (!pattern)
        {
            history.RecordSelectedText(text);
            // The last ten prompts, while prompts are remembered for an account.
            if (Settings.RememberPrompts && account != null)
            {
                recentPrompts.Remove(text);
                recentPrompts.Insert(0, text);
                if (recentPrompts.Count > 10) recentPrompts.RemoveAt(10);
            }
        }
        host.RefreshSharing();
    }

    async Task HandleMessage(string json, ulong generation, long received)
    {
        try
        {
            if (System.Text.Encoding.UTF8.GetByteCount(json) > 2_097_152) throw new InvalidDataException("Event too large");
            var message = JsonSerializer.Deserialize<JsonElement>(json);
            var state = application.Dispatch("server", new()
            {
                ["generation"] = generation, ["expectedSessionId"] = session, ["event"] = JsonNode.Parse(json)
            });
            if (!state.Ignored && latency != null)
                latency.Metrics.Incoming(message, received, RealtimeInspection.CaptureTime(received).Milliseconds);
            await effects.Apply(state, message);
        }
        catch (Exception error)
        {
            if (stopping || generation != application.Generation) return;
            try { commands?.Fail(); }
            finally { Stop(StopCause.ServerEventError, false, error.Message, failure: error); }
        }
    }

    internal void Preserve()
    {
        if (Settings.RememberPrompts) saved = history.MakeContinuation();
    }

    internal void Ready()
    {
        ready = true;
        verified.TrySetResult();
        UpdateTasks();
        StartTask();
    }

    internal void MarkClosed() => ready = false;

    internal void PauseVoice()
    {
        TraceVideoGate();
        inspection?.SetPaused(true);
        commands?.Pause();
        peer?.SetMicrophoneEnabled(false);
        Runner.ReleaseInput();
    }

    internal void ResumeVoiceInput()
    {
        UpdateGate();
        if (!paused)
        {
            peer?.SetMicrophoneEnabled(true);
            host.Collapse();
        }
    }

    void FinishTask(bool hangup, bool interrupted)
    {
        var state = application.Dispatch("finish", new() { ["hangup"] = hangup, ["interrupted"] = interrupted });
        Runner.ReleaseInput();
        annotations.CompleteTask();
        _ = effects.Apply(state, finished: true);
        host.RefreshComposer();
    }

    async Task NextFrame()
    {
        long boundary = Stopwatch.GetTimestamp();
        var token = commands!.ActionToken;
        inspection?.RequestFreshFrame();
        while (Interlocked.Read(ref lastFrame) <= boundary)
        {
            if (Stopwatch.GetElapsedTime(boundary).TotalSeconds >= 2) throw new TimeoutException("No frame after action");
            await Task.Delay(5, token);
        }
    }

    /// Restarts capture on the clicked thumbnail's display and, like macOS `switchDisplay`, returns only
    /// after the first frame of that display went out. Queued commands referred to the old display.
    internal async Task SwitchDisplay(int tile, CancellationToken token)
    {
        if (display.Target(tile) is not int index) return;
        commands!.SkipPending("stale_context");
        if (commands.Stopped) throw new OperationCanceledException("Screen changed before confirmation");
        Runner.ReleaseInput();
        Runner.ResetDisplay();
        annotations.Clear();
        var firstFrame = switchedFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
        switchTarget = index;
        try
        {
            sourceLifetime?.Cancel();
            await firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        }
        finally { switchedFrame = null; }
    }

    bool AcceptDisplayFrame(RealtimeInspection capture, long generation, long stamp, long milliseconds, Size resolution)
    {
        if (capture != inspection || switchTarget != null || stopping || paused || voicePaused ||
            !commands!.RecordFrame(milliseconds, resolution, generation)) return false;
        Interlocked.Exchange(ref lastFrame, stamp);
        switchedFrame?.TrySetResult();
        return true;
    }

    internal bool Submit(string text)
    {
        if (!CanSubmit) return false;
        try
        {
            commands!.Takeover();
            if (commands.Stopped) return false;
            SendPrompt(text);
        }
        catch (Exception error)
        {
            Stop(StopCause.ControlError, false, error.Message, failure: error);
            return false;
        }
        return true;
    }

    internal void Begin(bool voiceSession, string prompt)
    {
        voice = voiceSession;
        task = voice ? "" : prompt;
        PrepareDisplay();
        Start();
    }

    /// macOS `stop`: while talking, Stop pauses the commands and the microphone; otherwise it ends. Either
    /// way the composer opens again (macOS `expand`), so the pill's Stop leaves it expanded.
    internal void StopPressed()
    {
        if (!Live) return;
        if (commands == null) Stop(StopCause.StopButton, false, null, true);
        else _ = effects.Apply(application.Dispatch("stop"));
        host.Expand();
    }

    /// macOS `resumeVoice`.
    internal void ResumeVoice()
    {
        if (Live) _ = effects.Apply(application.Dispatch("resume"));
    }

    /// The one Resume of the Windows composer: whichever pause holds the session, the sharing pause
    /// (Pause button or the user's own input) first, then a voice Stop. A sharing pause that cannot end
    /// yet (keys still held) keeps the voice paused too, so one click never resumes half of it.
    internal void Resume()
    {
        if (paused)
        {
            TogglePause();
            if (paused) return;
        }
        if (voicePaused) ResumeVoice();
    }

    internal void SetComposerFocus(bool focused)
    {
        if (composerFocused == focused) return;
        composerFocused = focused;
        UpdateGate();
    }

    /// Losing editor focus never releases a manual takeover or a voice stop.
    void UpdateGate()
    {
        if (pattern || commands is not { Stopped: false } || Runner.Reviewing || stopping) return;
        bool blocked = paused || voicePaused || composerFocused;
        inspection?.SetPaused(blocked);
        if (blocked) commands.Pause();
        else commands.Resume();
        TraceVideoGate();
    }

    /// A prompt sent while sharing was paused resumes once the keys and buttons are up.
    internal async Task ResumeWhenReleased()
    {
        for (int tries = 0; tries < 40 && paused && Live; tries++)
        {
            if (!AnyInputHeld())
            {
                ResumeControl();
                return;
            }
            await Task.Delay(50);
        }
    }

    /// macOS `SessionController.clearPrompts`.
    internal void ClearPrompts()
    {
        saved?.Clear();
        saved = null;
        resuming?.Clear(); // a resume that Start has not opened yet fails (macOS `notice.resumeInvalid`)
        history.Clear();
        recentPrompts.Clear();
        ResumeNext = false;
    }

    internal bool DisplayCurrent() => display.Current();

    void PrepareDisplay()
    {
        display.Begin();
        SelectDisplay(host.SelectedDisplay);
    }

    void SelectDisplay(int index)
    {
        frame = display.Select(index, Settings.MultiDisplay);
        host.DisplaySelected(index);
        annotations.DisplayOrigin = Bounds.Location;
    }

    internal void TogglePause()
    {
        try
        {
            if (!paused) PauseControl();
            else if (Stopwatch.GetElapsedTime(pausedSince).TotalMilliseconds >= 350) ResumeControl();
        }
        catch (Exception error) { Stop(StopCause.ControlError, false, error.Message, failure: error); }
    }

    void PauseControl()
    {
        if (pattern || stopping || paused || commands == null) return;
        Volatile.Write(ref paused, true);
        TraceVideoGate();
        pausedSince = Stopwatch.GetTimestamp();
        host.PausePending();
        switchTarget = null;
        sourceLifetime?.Cancel();
        Runner.ResetDisplay();
        inspection?.SetPaused(true);
        peer?.SetMicrophoneEnabled(false);
        commands.Pause();
        annotations.Clear();
        // Video stops while paused, so the pending NACK lines go out now rather
        // than before the next frame; the first frame after resuming closes them.
        if (ready) nack.BeforeFrame(pausedSince, commands.HeldModifiers, line => PeerSend(Tagged(line)));
        host.SharingPaused();
    }

    void ResumeControl()
    {
        if (!paused || !running || stopping || resumed == null || commands is not { Stopped: false } || !DisplayCurrent()) return;
        if (AnyInputHeld())
        {
            host.SetStatus(UICore.Text("windows.releaseInput"));
            return;
        }
        SelectDisplay(host.SelectedDisplay);
        host.Collapse();
        Interlocked.Exchange(ref lastFrame, 0);
        videoStarted = Stopwatch.GetTimestamp();
        Volatile.Write(ref paused, false);
        UpdateGate();
        resumed.TrySetResult();
        host.SharingResumed();
    }

    [DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int key);

    internal static bool AnyInputHeld() => Enumerable.Range(1, 254).Any(key => GetAsyncKeyState(key) < 0);

    /// macOS shows tasks in the menu and a notice when the history could not be read.
    internal void UpdateTasks()
    {
        if (history.LastIssue != null && !pattern) host.SetStatus(UICore.Text("notice.tasksUnavailable"), isError: true);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern nint GetConsoleWindow();

    internal async void Start()
    {
        running = true;
        void Cancel(object? sender, ConsoleCancelEventArgs cancel)
        {
            cancel.Cancel = true;
            Post(() => Stop(StopCause.Cancelled, false, null, true));
        }
        bool hasConsole = GetConsoleWindow() != 0;
        if (hasConsole) Console.CancelKeyPress += Cancel;
        try
        {
            if (signalError != null) throw new IOException(signalError);
            if (!pattern)
            {
                WindowCapturePolicy.IncludeOwnWindows = Settings.IncludeUI;
                host.Collapse();
            }
            if (official)
            {
                credentials = await ChatGPTSession.Read(shutdown.Token);
                // History and checkpoints set aside for SKYDIVE_ACCOUNT_ID never go to another account.
                if (configuredAccount != null && credentials.AccountID != configuredAccount)
                    throw new IOException(UICore.Text("notice.draftInvalid"));
                // macOS `drafts.updateAccount`: prompts of another (or no) account are not offered again.
                if (credentials.AccountID == null || credentials.AccountID != promptAccount)
                {
                    recentPrompts.Clear();
                    ResumeNext = false;
                }
                promptAccount = account = credentials.AccountID;
                // macOS opens its history after reading the login, owned by the token's account.
                try { history = OpenHistory(resuming); }
                catch (InvalidDataException) { throw new IOException(UICore.Text("notice.resumeInvalid")); }
            }
            var generation = application.Dispatch("start", new() { ["voice"] = voice }).Generation;
            history.Started(generation);
            if (!pattern)
            {
                if (!host.ApplySharingPolicy()) throw new IOException("Cannot exclude the control window from capture");
                if (!DisplayCurrent()) throw new IOException("Display changed before sharing");
                annotations.DisplayOrigin = Bounds.Location;
                if (!host.InputMonitored) throw new IOException("Cannot monitor user interruption");
            }
            host.SetStatus(pattern ? "Synthetic video only · Esc to stop" : UICore.Text("windows.connecting"));
            host.RefreshComposer();
            clock.Start();
            watch.Start();
            using var audio = new NativeAudio();
            using var connection = new NativePeer(loopback, !pattern && voice);
            if (MeasureLatency)
            {
                latency = new LatencyRecorder(connection, pattern, host);
                TraceVideoGate();
            }
            connection.KeyFrameRequested += NativeVideo.RequestKeyFrame;
            connection.Opus += audio.Push;
            peer = connection;
            void Fail(Exception error) => Post(() => Stop(StopCause.PeerFailure, false, error.Message, failure: error));
            using var test = loopback ? new NativeTest(stats, steady, Post, Fail, message => Stop(StopCause.ProbeComplete, true, message)) : null;
            session = loopback ? "local" : null;
            commands = new NativeCommands(application, Send, Runner.Perform, NextFrame, () =>
            {
                if (!loopback) Post(() => Stop(StopCause.ProbeComplete, true, null));
            })
            {
                TimingSample = latency == null ? null : latency.Performed,
                ExecutionStarted = host.RefreshComposer,
                FinishTask = pattern ? null : FinishTask,
                StrictFrames = true,
                NowNtp = () => RealtimeInspection.CaptureTime(Stopwatch.GetTimestamp()).Milliseconds,
                Timestamp = () => Stopwatch.GetElapsedTime(origin).TotalSeconds,
                ReleaseInput = Runner.ReleaseInput,
                ReviewCancelled = () => Post(() => Stop(StopCause.ReviewCancelled, false, UICore.Text("notice.confirmationInvalid"), true)),
                ConfirmAsync = Runner.Review,
                IsAtTarget = Runner.IsAtTarget,
                ResolveFrameSize = stamp => inspection != null && inspection.TryGetFrameSize(stamp, out var size)
                    ? size : pattern ? frame : null,
                PreviewChanged = Runner.Preview
            };
            if (composerFocused) UpdateGate();
            host.RefreshComposer();
            connection.Failed += Fail;
            connection.Message += json =>
            {
                long received = Stopwatch.GetTimestamp();
                RealtimeTrace.Shared?.Control("in", json);
                Post(() => _ = HandleMessage(json, generation, received));
            };
            var token = shutdown.Token;
            await connection.StartAsync(test == null ? Signal : test.AnswerAsync, token).WaitAsync(token);
            await verified.Task.WaitAsync(TimeSpan.FromSeconds(12), token);
            token.ThrowIfCancellationRequested();
            videoStarted = Stopwatch.GetTimestamp();
            try
            {
                await Stream(connection, token);
                if (!stopping) Stop(StopCause.VideoClosed, false, UICore.Text("windows.videoClosed"));
            }
            catch (OperationCanceledException) when (stopping) { }
            if (ready) await Task.Delay(120);
        }
        catch (Exception error) { Stop(StopCause.SessionError, false, error.Message, failure: error); }
        finally
        {
            latency?.Dispose();
            latency = null;
            if (hasConsole) Console.CancelKeyPress -= Cancel;
            running = false;
            peer = null;
            if (!pattern && !exitOnStop)
            {
                // macOS `preserveSession`: a checkpoint is kept only while prompts are remembered.
                if (Settings.RememberPrompts) saved ??= history.MakeContinuation();
                history.Close();
                annotations.CompleteTask();
                annotations.Disconnect();
            }
            host.Ended(pattern || exitOnStop);
        }
    }

    async Task Stream(NativePeer connection, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (paused)
            {
                resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                host.PauseAvailable();
                await resumed.Task.WaitAsync(token);
                resumed = null;
            }
            token.ThrowIfCancellationRequested();
            using var source = CancellationTokenSource.CreateLinkedTokenSource(token);
            sourceLifetime = source;
            if (switchTarget is int next)
            {
                switchTarget = null;
                Interlocked.Exchange(ref lastFrame, 0);
                videoStarted = Stopwatch.GetTimestamp();
                SelectDisplay(next);
                host.RefreshSharing();
            }
            var capture = inspection = pattern ? null
                : new RealtimeInspection(frame, Bounds, display.DeviceName, display.Layout, Settings.CompositeCursor)
                {
                    FrameSkipped = latency == null ? null : latency.FrameSkipped
                };
            capture?.SetPaused(voicePaused || composerFocused);
            var resolution = frame;
            var cancellation = source.Token;
            bool resumeMicrophone = !pattern && voice && taskSent && !voicePaused;
            if (!pattern) host.PauseAvailable();
            // `view` is the SVIEW payload the helper composed with the frame; one display sends none (as macOS).
            bool Push(byte[] data, long stamp, byte[]? view)
            {
                if (cancellation.IsCancellationRequested || Volatile.Read(ref paused) || voicePaused) return false;
                long generation = commands!.FrameGeneration;
                var time = RealtimeInspection.CaptureTime(stamp);
                long submitted = (long)Stopwatch.GetElapsedTime(origin).TotalMicroseconds;
                long displayed = (long)Stopwatch.GetElapsedTime(origin, stamp).TotalMicroseconds;
                var timed = SessionCore.WithTiming(data, time.FixedPoint, submitted, displayed, view);
                if (cancellation.IsCancellationRequested) return false;
                // NACK lines for input the service has not seen go out before the frame that shows it.
                RealtimeNack.Observation? observation;
                try { observation = ready ? nack.BeforeFrame(stamp, heldModifiers, line => connection.Send(Tagged(line))) : null; }
                catch (InvalidOperationException) { return false; } // channel closed; the lines repeat before the next frame
                if (!connection.TryPush(timed, stamp)) return false;
                latency?.Metrics.Pushed(Stopwatch.GetElapsedTime(stamp).TotalMilliseconds);
                if (observation != null) nack.DidSubmit(observation, buttonsDown: Desktop.MousePressed);
                bool first = pattern && Interlocked.Exchange(ref lastFrame, stamp) == 0;
                if (first || !pattern || loopback && !stats) Post(() =>
                {
                    if (cancellation.IsCancellationRequested || capture != inspection) return;
                    if (capture != null)
                    {
                        if (!AcceptDisplayFrame(capture, generation, stamp, time.Milliseconds, resolution)) return;
                    }
                    else
                    {
                        if (first && !loopback) commands.StrictFrames = false;
                        if (commands.StrictFrames && !commands.RecordFrame(time.Milliseconds, resolution, generation)) return;
                    }
                    if (resumeMicrophone && !voicePaused && !paused)
                    {
                        resumeMicrophone = false;
                        connection.SetMicrophoneEnabled(true);
                    }
                    if (first || !taskSent) StartTask();
                });
                return true;
            }
            try
            {
                Action<double>? encoded = latency == null ? null : latency.Metrics.Encoded;
                await Task.Run(() => capture != null
                    ? NativeVideo.RunAsync(capture, false, () => false, Push, cancellation, encoded)
                    : NativeVideo.RunAsync(resolution, true, () => blue, (data, stamp) => Push(data, stamp, null), cancellation, encoded),
                    cancellation);
                if (!paused && switchTarget == null) return;
            }
            catch (OperationCanceledException) when ((paused || switchTarget != null) && !token.IsCancellationRequested) { }
            finally
            {
                capture?.Stop();
                sourceLifetime = null;
                inspection = null;
            }
        }
    }

    public void Dispose()
    {
        latency?.Dispose();
        watch.Dispose();
        Runner.Dispose();
        annotations.Dispose();
        history.Close();
        nack.Dispose();
        application.Dispose();
        shutdown.Dispose();
    }
}
