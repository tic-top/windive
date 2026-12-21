using System.Diagnostics;
using Kind = ApplicationCore.ControlKind;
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
    readonly SessionDiagnostics diagnostics;
    static readonly HttpClient diagnosticsClient = new() { Timeout = TimeSpan.FromSeconds(20) };
    bool diagnosticsReady, diagnosticsSending;
    readonly List<string> sessionPrompts = [];
    readonly CancellationTokenSource shutdown = new();
    readonly TaskCompletionSource verified = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Stopwatch clock = new();
    readonly bool pattern;
    Size frame;
    readonly DisplaySelection display;
    bool editorFocused, exitOnStop, audioReady;
    sealed record Submission(ApplicationCore.Control Control, long Resume);
    volatile Submission submission = new(default, 0);
    readonly ApplicationCore application = new();
    internal ApplicationCore.SessionInfo? Info { get; set; }
    readonly RealtimeAnnotations annotations = new();
    /// Reopened by Start on the official endpoint once the token names its owner (`OpenHistory`).
    RealtimeHistory history;
    readonly long origin = Stopwatch.GetTimestamp();
    readonly RealtimeNack nack;
    volatile bool buttonsDown;
    /// The modifiers the model holds, for NACK lines sent from the video thread.
    volatile string[] heldModifiers = [];
    RealtimeHistory.Continuation? saved;
    string lastExitKind = "appQuit";
    RealtimeInspection? inspection;
    /// Index into `screens` the stream restarts on after a thumbnail click.
    int? switchTarget;
    TaskCompletionSource? switchedFrame;
    CancellationTokenSource? sourceLifetime;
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
    IRealtimePeer? peer;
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
    internal ApplicationCore.Control Control => application.UpdateControl();
    internal uint PointerReturnMs => application.PointerReturnMs;
    /// macOS `suppressCommands`: a voice session whose Stop halted the actions and the microphone.
    internal bool VoicePaused => voicePaused;
    internal bool Voice => voice;
    bool showedBufferedAudio;
    internal bool VoiceBuffered => peer is TailRtcPeer { HasBufferedAudio: true };
    internal bool Live => running && !stopping;
    internal (bool Enabled, double Level) Microphone
    {
        get
        {
            if (!Live || !audioReady || submission.Control.Microphone == 0 || peer is not { } current) return default;
            double level = current.MicrophoneLevel;
            return current.MicrophoneEnabled ? (true, level) : default;
        }
    }
    internal bool CanSubmit => Live && ready && taskSent;
    internal bool Checking => commands?.Checking == true;
    internal bool ExitOnStop => exitOnStop;
    internal int Result => result;
    internal event Action<bool>? TaskEnded;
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
        pattern = args.SequenceEqual(["--realtime", "--pattern"]);
        // `--realtime` alone opens the window with an empty task, like the macOS composer;
        // `--realtime --voice` starts a voice-only session.
        bool empty = args.SequenceEqual(["--realtime"]);
        voice = args.SequenceEqual(["--realtime", "--voice"]);
        if (!pattern && !empty && !voice && (args.Length != 3 || args[0] != "--realtime" || args[1] != "--execute" ||
            string.IsNullOrWhiteSpace(args[2]) || args[2].StartsWith("--")))
            throw new ArgumentException("Use --realtime [--pattern | --voice | --execute \"task\"]");
        if (probe) endpoint = new Uri("http://localhost/");
        else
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
        diagnostics = new(origin);
        resuming = official ? previous : null;
        history = OpenHistory(official ? null : previous);
        frame = new Size(640, 480);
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

    internal string PhysicalActivity(ApplicationCore.ControlEvent input)
    {
        if (!Live || application.State.Connection is not ("connecting" or "ready")) return "ignored:not_running";
        try
        {
            var stamp = Stopwatch.GetTimestamp();
            var control = application.UpdateControl(input with { NowNtp = RealtimeInspection.CaptureTime(stamp).Milliseconds });
            buttonsDown = control.ButtonsDown != 0;
            if (control.Record != 0)
            {
                var activity = control.Record switch
                {
                    1 => RealtimeNack.Activity.Pointer,
                    2 => RealtimeNack.Activity.Keyboard,
                    3 => RealtimeNack.Activity.Click,
                    _ => throw new InvalidDataException("Unknown NACK activity")
                };
                nack.Record(activity, stamp, TimeSpan.FromMilliseconds(input.QuietMs));
                if (activity == RealtimeNack.Activity.Pointer)
                {
                    latency?.PointerInterruption();
                    diagnostics.Record("pointerInterruption");
                }
            }
            if (control.Takeover == 0) return "ignored:core";
            TakeoverInput();
            return "takeover";
        }
        catch (Exception error)
        {
            Stop(StopCause.ControlError, false, error.Message, failure: error);
            return "failed";
        }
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

    void TraceVideoGate()
    {
        latency?.Gate(voicePaused, submission.Control.Focused != 0);
        diagnostics.Record("gate", new { voicePaused, composerFocused = submission.Control.Focused != 0 });
    }

    internal void CheckState()
    {
        if (commands != null) heldModifiers = commands.HeldModifiers;
        var buffered = VoiceBuffered;
        if (showedBufferedAudio != buffered)
        {
            showedBufferedAudio = buffered;
            host.RefreshComposer();
        }
        if (pattern && Desktop.Stopped) Stop(StopCause.Cancelled, false, null, true);
        else if (!pattern && !DisplayCurrent()) Stop(StopCause.DisplayChanged, false, UICore.Text("notice.screenChanged"), true);
        else if (!pattern && ((host.HasFocus && Runner.ExpectedPosition == null) || commands is not { Paused: false, Stopped: false }))
            Runner.ResetPointerTracking();
        else if (!pattern)
        {
            var position = Desktop.CursorPosition;
            if (Runner.PointerMoved(position, Runner.ExpectedPosition) && !host.OwnsPointer(position))
                PhysicalActivity(new(0, 0, Kind.Move, 0));
        }
        // Like macOS, an interactive session has no time limit; the synthetic tests keep theirs.
        else if (pattern && clock.Elapsed.TotalSeconds > 55)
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
        lastExitKind = SessionDiagnostics.ExitKind(source.ToString(), reason);
        stopping = true;
        submission = new(default, 0);
        latency ??= LatencyRecorder.ForVideoFailure(failure, pattern, origin);
        var stopData = LatencyRecorder.StopData(source, success, interrupted, voice, reason, failure, serverFailure);
        latency?.Stopping(stopData);
        diagnostics.Record("stop", stopData);
        string? abnormal = diagnostics.Outcome(notice);
        diagnosticsReady = abnormal != null;
        watch.Stop();
        result = success ? 0 : 1;
        Console.Error.WriteLine(serverFailure == null ? notice ?? (success ? "Completed" : "Stopped")
            : $"ServerFailure: {serverFailure.LogCode} ({serverFailure.LogType})");
        host.SetStatus(abnormal ?? notice ?? "", isError: !success, reconnectVoice: serverFailure?.ReconnectVoice == true,
            copy: failure != null || serverFailure != null, diagnostics: diagnosticsReady);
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
        if (ready)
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
        sessionPrompts.Add(text);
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

    internal void Preserve(string? exitKind)
    {
        if (exitKind != null) lastExitKind = exitKind;
        if (Settings.RememberPrompts) saved = history.MakeContinuation(exitKind) ?? saved;
    }

    internal void Ready()
    {
        ready = true;
        UpdateGate(Control);
        verified.TrySetResult();
        UpdateTasks();
        StartTask();
    }

    internal void MarkClosed() => ready = false;

    internal void PauseVoice()
    {
        UpdateGate(Control);
        Runner.ReleaseInput();
    }

    internal void ResumeVoiceInput()
    {
        UpdateGate(Control);
        host.Collapse();
    }

    void FinishTask(bool hangup, bool interrupted)
    {
        var state = application.Dispatch("finish", new() { ["hangup"] = hangup, ["interrupted"] = interrupted });
        Runner.ReleaseInput();
        annotations.CompleteTask();
        _ = effects.Apply(state, finished: true);
        TaskEnded?.Invoke(!interrupted);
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
        application.UpdateControl(new(0, 0, Kind.Switching, 0));
        try
        {
            sourceLifetime?.Cancel();
            await firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        }
        finally
        {
            switchedFrame = null;
            if (!stopping) application.UpdateControl(new(0, 0, Kind.Switched, 0));
        }
    }

    bool AcceptDisplayFrame(RealtimeInspection capture, long generation, long stamp, long milliseconds, Size resolution)
    {
        if (capture != inspection || switchTarget != null || stopping ||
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

    TailRtcPeer? preparedVoice;
    long preparedAt;

    internal async Task PrepareVoiceAsync()
    {
        if (pattern || running || stopping || endpoint == null || preparedVoice != null) return;
        var candidate = new TailRtcPeer(endpoint.IsLoopback, sendAudio: true);
        preparedAt = Stopwatch.GetTimestamp();
        preparedVoice = candidate;
        candidate.PrepareOffer(MeasureLatency);
        await Task.Delay(TimeSpan.FromSeconds(8));
        if (preparedVoice == candidate) DiscardVoice();
    }

    internal void DiscardVoice()
    {
        preparedVoice?.Dispose();
        preparedVoice = null;
    }

    TailRtcPeer TakeConnection()
    {
        if (!pattern && voice && preparedVoice is { CanReuse: true } candidate &&
            Stopwatch.GetElapsedTime(preparedAt) < TimeSpan.FromSeconds(8))
        {
            preparedVoice = null;
            return candidate;
        }
        DiscardVoice();
        return new TailRtcPeer(endpoint?.IsLoopback == true, sendAudio: !pattern && voice);
    }

    internal void Begin(bool voiceSession, string prompt)
    {
        showedBufferedAudio = false;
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
    internal void Resume()
    {
        if (Live) _ = effects.Apply(application.Dispatch("resume"));
    }

    internal void SetComposerFocus(bool focused)
    {
        if (editorFocused == focused) return;
        editorFocused = focused;
        if (!Live || pattern || application.State.Connection is not ("connecting" or "ready")) return;
        try
        {
            var control = application.UpdateControl(new(0, 0, focused ? Kind.Focus : Kind.Blur, 0));
            bool microphoneChanged = submission.Control.Microphone != control.Microphone;
            UpdateGate(control);
            if (microphoneChanged && audioReady && CanSubmit) host.RefreshSharing();
            if (control.Takeover != 0)
            {
                Runner.ResetDisplay();
                annotations.Clear();
            }
        }
        catch (Exception error) { Stop(StopCause.ControlError, false, error.Message, failure: error); }
    }

    void UpdateGate(ApplicationCore.Control control)
    {
        if (commands is not { Stopped: false } || stopping) return;
        var previous = submission;
        long resume = previous.Control.Submit == 0 && control.Submit != 0 ? Stopwatch.GetTimestamp() : previous.Resume;
        submission = new(control, resume);
        inspection?.SetPaused(control.Submit == 0);
        if (control.Submit == 0) commands.Pause();
        else commands.Resume();
        if ((audioReady || control.Microphone == 0) && previous.Control.Microphone != control.Microphone)
            peer?.SetMicrophoneEnabled(control.Microphone != 0);
        TraceVideoGate();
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

    /// macOS shows tasks in the menu and a notice when the history could not be read.
    internal void UpdateTasks()
    {
        if (history.LastIssue != null && !pattern) host.SetStatus(UICore.Text("notice.tasksUnavailable"), isError: true);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern nint GetConsoleWindow();

    internal async void Start()
    {
        long startedAt = Stopwatch.GetTimestamp();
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
            await using var connection = TakeConnection();
            var login = official ? ChatGPTSession.Read(shutdown.Token) : null;
            if (login != null)
                _ = login.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            if (!pattern)
            {
                WindowCapturePolicy.IncludeOwnWindows = Settings.IncludeUI;
                host.Collapse();
            }
            List<(string Stage, double Elapsed)> earlyTimings = [];
            if (!pattern && voice)
            {
                if (MeasureLatency)
                    connection.VoiceTiming = stage =>
                    {
                        double elapsed = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                        Post(() =>
                        {
                            if (latency != null) latency.VoiceStartup(stage, elapsed);
                            else earlyTimings.Add((stage, elapsed));
                        });
                    };
                if (connection.Prepared) connection.VoiceTiming?.Invoke("reuse");
                else connection.PrepareOffer(MeasureLatency);
            }
            if (login != null)
            {
                if (!voice) connection.PrepareOffer(MeasureLatency);
                credentials = await login;
                shutdown.Token.ThrowIfCancellationRequested();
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
            double loginMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            var generation = application.Dispatch("start", new() { ["voice"] = voice }).Generation;
            lastExitKind = "appQuit";
            diagnostics.Record("start", new { synthetic = pattern, voice });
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
            if (MeasureLatency)
            {
                latency = new LatencyRecorder(connection, pattern, host, diagnostics);
                foreach (var timing in earlyTimings) latency.VoiceStartup(timing.Stage, timing.Elapsed);
                if (!pattern && voice) latency.VoiceStartup("login", loginMs);
                TraceVideoGate();
            }
            connection.KeyFrameRequested += NativeVideo.RequestKeyFrame;
            connection.Opus += audio.Push;
            peer = connection;
            void Fail(Exception error) => Post(() => Stop(StopCause.PeerFailure, false, error.Message, failure: error));
            session = null;
            commands = new NativeCommands(application, Send, Runner.Perform, NextFrame, () =>
            {
                Post(() => Stop(StopCause.ProbeComplete, true, null));
            })
            {
                TimingSample = (action, queueMs, executeMs, frameWaitMs) =>
                {
                    diagnostics.Performed(action, queueMs, executeMs, frameWaitMs);
                    latency?.Performed(action, queueMs, executeMs, frameWaitMs);
                },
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
            UpdateGate(application.UpdateControl(new(0, 0, editorFocused ? Kind.Focus : Kind.Blur, 0)));
            host.RefreshComposer();
            connection.Failed += Fail;
            connection.Message += json =>
            {
                long received = Stopwatch.GetTimestamp();
                RealtimeTrace.Shared?.Control("in", json);
                Post(() => _ = HandleMessage(json, generation, received));
            };
            var token = shutdown.Token;
            if (!pattern && voice && Control.Microphone != 0) connection.BufferMicrophone(token);
            await connection.StartAsync(Signal, token).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            await verified.Task.WaitAsync(TimeSpan.FromSeconds(12), token);
            token.ThrowIfCancellationRequested();
            if (voice && !pattern)
            {
                latency?.VoiceStartup("verified", Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
                audioReady = true;
                connection.SetMicrophoneEnabled(Control.Microphone != 0);
            }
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
            audioReady = running = false;
            peer = null;
            if (!pattern && !exitOnStop)
            {
                // macOS `preserveSession`: a checkpoint is kept only while prompts are remembered.
                if (Settings.RememberPrompts) saved = history.MakeContinuation(lastExitKind) ?? saved;
                history.Close();
                annotations.CompleteTask();
                annotations.Disconnect();
            }
            host.Ended(pattern || exitOnStop);
        }
    }

    async Task Stream(IRealtimePeer connection, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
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
            capture?.SetPaused(submission.Control.Submit == 0);
            var resolution = frame;
            var cancellation = source.Token;
            // `view` is the SVIEW payload the helper composed with the frame; one display sends none (as macOS).
            bool Push(byte[] data, long stamp, byte[]? view)
            {
                var fence = submission;
                if (cancellation.IsCancellationRequested || !fence.Control.Frame(stamp, fence.Resume)) return false;
                long generation = commands!.FrameGeneration;
                var time = RealtimeInspection.CaptureTime(stamp);
                long submitted = (long)Stopwatch.GetElapsedTime(origin).TotalMicroseconds;
                long displayed = (long)Stopwatch.GetElapsedTime(origin, stamp).TotalMicroseconds;
                var timed = SessionCore.WithTiming(data, time.FixedPoint, submitted, displayed, view);
                if (cancellation.IsCancellationRequested || !ReferenceEquals(submission, fence)) return false;
                // NACK lines for input the service has not seen go out before the frame that shows it.
                RealtimeNack.Observation? observation;
                try { observation = ready ? nack.BeforeFrame(stamp, heldModifiers, line => connection.Send(Tagged(line))) : null; }
                catch (InvalidOperationException) { return false; } // channel closed; the lines repeat before the next frame
                if (!ReferenceEquals(submission, fence) || !connection.TryPush(timed, stamp)) return false;
                latency?.Metrics.Pushed(Stopwatch.GetElapsedTime(stamp).TotalMilliseconds);
                if (observation != null) nack.DidSubmit(observation, buttonsDown: buttonsDown);
                bool first = pattern && Interlocked.Exchange(ref lastFrame, stamp) == 0;
                if (first || !pattern) Post(() =>
                {
                    if (cancellation.IsCancellationRequested || capture != inspection) return;
                    if (capture != null)
                    {
                        if (!AcceptDisplayFrame(capture, generation, stamp, time.Milliseconds, resolution)) return;
                    }
                    else
                    {
                        if (first) commands.StrictFrames = false;
                        if (commands.StrictFrames && !commands.RecordFrame(time.Milliseconds, resolution, generation)) return;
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
                if (switchTarget == null) return;
            }
            catch (OperationCanceledException) when (switchTarget != null && !token.IsCancellationRequested) { }
            finally
            {
                capture?.Stop();
                sourceLifetime = null;
                inspection = null;
            }
        }
    }

    internal bool CanSendDiagnostics => diagnosticsReady && !diagnosticsSending;
    internal Uri DiagnosticsEndpoint { get; set; } = SessionDiagnostics.Endpoint;

    internal async void SendDiagnostics()
    {
        if (!CanSendDiagnostics) return;
        diagnosticsSending = true;
        host.SetStatus(UICore.Text("diagnostics.sending"), isError: true);
        SessionDiagnostics.Result result;
        try
        {
            string?[] prompts = [task, .. recentPrompts, .. sessionPrompts];
            var body = await Task.Run(() => diagnostics.Report(DeviceProfile.Collect(), DeviceProfile.App(),
                [.. DeviceProfile.PrivateTerms(account), .. prompts], DateTimeOffset.UtcNow));
            result = await SessionDiagnostics.Upload(diagnosticsClient, DiagnosticsEndpoint, body, CancellationToken.None);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Diagnostics unavailable: {error.Message}");
            result = new(null, UICore.Text("diagnostics.failed.network"), true);
        }
        diagnosticsSending = false;
        diagnosticsReady = result.Retry;
        host.SetStatus(result.Notice, isError: true, diagnostics: diagnosticsReady);
    }

    public void Dispose()
    {
        DiscardVoice();
        latency?.Dispose();
        diagnostics.Dispose();
        watch.Dispose();
        Runner.Dispose();
        annotations.Dispose();
        history.Close();
        nack.Dispose();
        application.Dispose();
        shutdown.Dispose();
    }
}
