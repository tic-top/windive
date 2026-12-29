using System.Diagnostics;
using Kind = ApplicationCore.ControlKind;
using System.Text.Json;
using System.Text.Json.Nodes;

sealed partial class SessionController : IDisposable
{
    readonly ISessionHost host;
    readonly EffectExecutor effects;
    internal readonly VoiceCues VoiceCues;
    Action<ApplicationCore.VoiceSound> sound;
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
    readonly Stopwatch clock = new();
    readonly bool pattern;
    Size frame;
    readonly DisplaySelection display;
    bool editorFocused, composing, menuOpen, exitOnStop, audioReady;
    sealed record Submission(ApplicationCore.Control Control, long Resume);
    volatile Submission submission = new(default, 0);
    readonly ApplicationCore application = new();
    internal ApplicationCore.SessionInfo? Info { get; set; }
    readonly RealtimeAnnotations annotations;
    bool annotationsKept;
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
    int restoredDisplay;
    DisplayFollower? follower;
    TaskCompletionSource? switchedFrame;
    CancellationTokenSource? sourceLifetime;
    string task;
    bool voice, approving;
    /// The history owner (macOS `promptAccount`): `SKYDIVE_ACCOUNT_ID`, or on the official endpoint
    /// the token's account once Start has read the login.
    string? account;
    /// `SKYDIVE_ACCOUNT_ID`. On the official endpoint the token must belong to it when it is set.
    readonly string? configuredAccount;
    readonly string scope;
    /// The checkpoint of the last window that Start resumes on the official endpoint, whose owner is
    /// known only then; elsewhere the constructor resumes it at once.
    RealtimeHistory.Continuation? resuming;
    readonly Uri? endpoint;
    string? signalError;
    /// The official endpoint takes the ChatGPT session of the local Codex login; another
    /// endpoint gets none (`SkydiveRealtimeSignal.usesChatGPTSession` on macOS).
    readonly bool official;
    internal static bool RequiresAccount => ApplicationCore.Endpoint(Environment.GetEnvironmentVariable("SKYDIVE_SIGNAL")).Official;
    internal static async Task CheckAccount() => _ = await ChatGPTSession.Read();
    internal static Task<string> LoginApplication() => Task.Run(() => CodexCLIExecutableLocator.Locate().Application);
    ChatGPTSession? credentials;
    readonly string? signalSetting = Environment.GetEnvironmentVariable("SKYDIVE_SIGNAL");

    sealed class Link(bool replaying, CancellationToken shutdown)
    {
        internal ulong Generation;
        internal readonly bool Replaying = replaying;
        internal readonly CancellationTokenSource Lifetime = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        internal readonly TaskCompletionSource Verified = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal IRealtimePeer? Peer;
        internal NativeCommands? Commands;
        internal string? Session;
        internal bool IceDisconnected;
    }

    internal readonly record struct ConnectionCause(string Kind, string? Category, StopCause Source, string? Notice,
        Exception? Failure = null, ApplicationCore.ServerFailure? ServerFailure = null, string? Reason = null,
        bool Preparing = false, bool Success = false)
    {
        internal static ConnectionCause Transport(StopCause source, string? notice, Exception? failure = null,
            bool preparing = false) => new("transport", null, source, notice, failure, Preparing: preparing);
        internal static ConnectionCause Local(string category, StopCause source, string? notice, Exception? failure = null,
            bool preparing = false) => new("local", category, source, notice, failure, Preparing: preparing);
    }

    sealed class SendFailure(Exception inner) : IOException(inner.Message, inner);

    sealed class LocalFailure(string category, string message, Exception? inner = null) : IOException(message, inner)
    {
        internal string Category => category;
    }

    Link? link;
    int connections;
    bool ended, hasConsole;
    string? submissionId;
    ITimer? reconnectTimer;
    ConnectionCause? lostCause;
    StopCause? cancelCause;
    internal TimeProvider Time { get; init; } = TimeProvider.System;
    internal Func<double> Jitter { get; init; } = Random.Shared.NextDouble;
    internal Func<Point> CursorPosition { get; init; } = () => Desktop.CursorPosition;
    internal Func<CancellationToken, Task<ChatGPTSession>> ReadLogin { get; init; } = ChatGPTSession.Read;
    internal Func<bool, IRealtimePeer>? CreatePeer { get; init; }
    internal Func<IRealtimePeer, CancellationToken, Task>? StreamVideo { get; init; }
    Link Current => link ??= new Link(false, shutdown.Token);
    IRealtimePeer? peer { get => link?.Peer; set => Current.Peer = value; }
    NativeCommands? commands { get => link?.Commands; set => Current.Commands = value; }
    string? session { get => link?.Session; set => Current.Session = value; }
    volatile bool blue;
    bool ready, taskSent, running;
    bool stopping;
    long lastFrame, videoStarted;
    int result = 1;
    internal static PromptHistory Prompts { get; set; } = new();
    static string? promptAccount;
    internal static bool ResumeNext { get; set; }
    internal static IReadOnlyList<string> RecentPrompts => Prompts.Recent;
    internal string? RecallPrompt(bool up, string text, bool firstLine) => Prompts.Recall(up, text, firstLine, sending: Launching);
    internal bool PatternBlue { get => blue; set => blue = value; }

    internal Point? ExpectedPosition => Runner.ExpectedPosition;
    internal bool Pattern => pattern;
    internal bool Running => running;
    internal bool Stopping => stopping;
    internal ApplicationCore.Control Control => application.UpdateControl();
    internal uint PointerReturnMs => application.PointerReturnMs;
    internal bool Muted => application.State.Muted;
    internal bool Voice => voice;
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
    internal bool Launching => running && !taskSent;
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
    internal bool HasInk => annotations.DesktopMarkCount > 0;
    internal void ClearInk() => annotations.ClearAll(Live);
    internal void TuneInk(bool session) => annotations.Configure(Settings.InkSpeed, Settings.InkSmoothing, Settings.InkTools, session);
    internal RealtimeAnnotations KeepAnnotations()
    {
        annotationsKept = true;
        annotations.Detach();
        return annotations;
    }

    internal SessionController(string[] args, RealtimeHistory.Continuation? previous, bool probe,
        RunSettings settings, ISessionHost host, RealtimeAnnotations? kept = null, TimeProvider? voiceClock = null)
    {
        this.host = host;
        annotations = kept ?? new RealtimeAnnotations();
        if (previous == null) annotations.TakeFeedback();
        kept?.Attach();
        Settings = settings;
        TuneInk(false);
        annotations.CanvasesChanged += host.RefreshComposer;
        effects = new EffectExecutor(this, host);
        ListenToUsage();
        sound = probe ? _ => { } : NativeSound.Play;
        VoiceCues = new VoiceCues(played => sound(played),
            error => Post(() => Stop(StopCause.ControlError, false, error.Message, failure: error)), voiceClock);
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
            catch (Exception error) { ControlFailed(error); }
        });
    }

    /// macOS `openHistory`: this window's history, owned by `account` for `scope`. A checkpoint
    /// resumes only for the owner it was made for. History items are kept only while prompts are
    /// remembered (Settings), like macOS.
    RealtimeHistory OpenHistory(RealtimeHistory.Continuation? previous) => previous == null
        ? new RealtimeHistory(application, account, scope, retainHistoryItems: !pattern && Settings.RememberPrompts)
        : RealtimeHistory.Resume(application, previous, account, scope);

    Func<ApplicationCore.ControlKind, double> quietPeriod = _ => 0;
    VideoOptions video = VideoOptions.Default;

    internal string PhysicalActivity(ApplicationCore.ControlEvent input)
    {
        input = input with { QuietMs = quietPeriod(input.Kind) };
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
            switch (control.Takeover)
            {
                case ApplicationCore.Takeover.None:
                    return "ignored:core";
                case ApplicationCore.Takeover.Pointer or ApplicationCore.Takeover.Keyboard or ApplicationCore.Takeover.Click:
                    YieldInput(control.Takeover);
                    return "yield";
                case ApplicationCore.Takeover.Everything:
                    TakeoverInput();
                    return "takeover";
                default:
                    throw new InvalidDataException("Unknown takeover");
            }
        }
        catch (Exception error)
        {
            ControlFailed(error);
            return "failed";
        }
    }

    void YieldInput(ApplicationCore.Takeover activity)
    {
        if (commands?.Yield(activity) is not { } releaseKeys)
        {
            TakeoverInput();
            return;
        }
        Runner.YieldInput(releaseKeys);
        host.RestoreControls();
        Runner.ResetDisplay();
        host.RefreshSharing();
    }

    internal void TakeoverInput()
    {
        commands?.Takeover();
        Runner.ReleaseInput();
        host.RestoreControls();
        Runner.ResetDisplay();
        inspection?.Interrupt();
        annotations.Pause();
        host.RefreshSharing();
    }

    void TraceVideoGate()
    {
        latency?.Gate(submission.Control.Focused != 0);
        diagnostics.Record("gate", new { composerFocused = submission.Control.Focused != 0 });
    }

    internal void CheckState()
    {
        if (commands != null) heldModifiers = commands.HeldModifiers;
        if (pattern && Desktop.Stopped) Stop(StopCause.Cancelled, false, null, true);
        else if (!pattern && !DisplayCurrent()) Stop(StopCause.DisplayChanged, false, UICore.Text("notice.screenChanged"), true);
        else if (!pattern && ((host.HasFocus && Runner.ExpectedPosition == null) || commands is not { Paused: false, Stopped: false }))
            Runner.ResetPointerTracking();
        else if (!pattern)
        {
            var position = CursorPosition();
            if (Runner.PointerMoved(position, Runner.ExpectedPosition) && !host.OwnsPointer(position))
            {
                PhysicalActivity(new(0, 0, Kind.Move, 0));
                Runner.FollowPointer();
            }
        }
        // Like macOS, an interactive session has no time limit; the synthetic tests keep theirs.
        else if (pattern && clock.Elapsed.TotalSeconds > 55)
            Stop(StopCause.ProbeTimeout, false, UICore.Text("windows.timedOut"));
        if (link == null || commands?.Paused == true || stopping || switchedFrame != null || switchTarget != null) return;
        long stamp = Interlocked.Read(ref lastFrame);
        if (videoStarted != 0 && stamp == 0 && Stopwatch.GetElapsedTime(videoStarted).TotalSeconds >= 32)
            ConnectionLost(ConnectionCause.Local("noFirstFrame", StopCause.NoFirstFrame, UICore.Text("windows.noFirstFrame")));
        else if (stamp != 0 && (inspection != null ? !inspection.IsHealthy : Stopwatch.GetElapsedTime(stamp).TotalSeconds >= 2))
            ConnectionLost(ConnectionCause.Local("videoStalled", StopCause.VideoStalled, UICore.Text("windows.videoStalled")));
    }

    /// Ends the session; `notice` is what the window shows afterwards (macOS `finish`), null for
    /// an ordinary end or a stop by the user, which macOS ends without a notice.
    internal void Stop(StopCause source, bool success, string? notice, bool interrupted = false,
        string? reason = null, Exception? failure = null, ApplicationCore.ServerFailure? serverFailure = null,
        ComposerBar.Failure.Origin? failed = null, string? returned = null)
    {
        if (stopping) return;
        lastExitKind = SessionDiagnostics.ExitKind(source.ToString(), reason);
        stopping = true;
        EndFollowing();
        recordsPicture = submission.Control.Submit != 0;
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
        host.SetStatus(abnormal ?? notice ?? "", isError: !success,
            copy: failure != null || serverFailure != null, diagnostics: diagnosticsReady, keepsFailed: !exitOnStop);
        if (!exitOnStop)
            host.Fail(new() { Cause = failed, Message = success ? null : notice, Title = success ? null : abnormal, Text = Unsent(returned), Voice = voice });
        try { VoiceCues.SetMicrophone(false, peer); }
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
        try { VoiceCues.Play(application.Dispatch("disconnect", new() { ["source"] = source.ToString() }).VoiceCue); }
        finally
        {
            reconnectTimer?.Dispose();
            reconnectTimer = null;
            EndNotices();
            if (!KeepRecording(source)) shutdown.Cancel();
            FinishSession();
        }
    }

    double? recordingTail;
    volatile bool finishing;
    volatile bool recordsPicture;

    void Record(IRealtimePeer connection)
    {
        recordingTail = null;
        if (pattern) return;
        connection.RecordingFailed += reason => Post(() => RecordingFailed(reason));
        var details = DeviceProfile.App();
        (details["voice"], details["multi_display"]) = (voice, Settings.MultiDisplay);
        if (!voice) details["user_prompt"] = task;
        try { recordingTail = SessionRecording.Start(Settings.Recording, details, connection); }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            RecordingFailed(null);
        }
    }

    void RecordingFailed(string? reason)
    {
        recordingTail = null;
        if (!stopping) host.SetStatus(UICore.Text(reason == "space" ? "notice.recordingSpace" : "notice.recordingFailed"), isError: true);
    }

    bool KeepRecording(StopCause source)
    {
        if (source is StopCause.Quit or StopCause.WindowClose || !ready || recordingTail is not > 0 || peer is not { } connection) return false;
        double seconds = recordingTail.Value;
        try { connection.FinishRecording(seconds); }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return false;
        }
        finishing = true;
        ledger?.End();
        shutdown.CancelAfter(TimeSpan.FromSeconds(seconds));
        return true;
    }

    internal void Interrupt(StopCause cause)
    {
        if (Waiting) CancelReconnect(cause);
        else Stop(cause, false, null, true);
    }

    internal bool Waiting => Live && application.State.Connection == "waiting";
    internal bool Reconnecting => Live && link is { Replaying: true } && !ready;
    internal bool IceDisconnected => Live && link is { IceDisconnected: true };

    internal string? ReconnectStatus =>
        Waiting ? application.State.Reconnect?.Note ?? UICore.Text("reconnect.title") :
        Reconnecting || IceDisconnected ? UICore.Text("reconnect.title") : null;

    ulong NowNs => (ulong)(Time.GetTimestamp() * (1e9 / Time.TimestampFrequency));

    internal void ConnectionLost(ConnectionCause cause)
    {
        if (stopping) return;
        if (pattern)
        {
            Stop(cause.Source, cause.Success, cause.Notice, true, cause.Reason, cause.Failure, cause.ServerFailure);
            return;
        }
        var request = new JsonObject
        {
            ["cause"] = cause.Category == null ? new JsonObject { ["kind"] = cause.Kind }
                : new JsonObject { ["kind"] = cause.Kind, ["category"] = cause.Category },
            ["nowNs"] = NowNs, ["jitter"] = Math.Clamp(Jitter(), 0, 1), ["editing"] = editorFocused,
            ["preparing"] = cause.Preparing
        };
        diagnostics.Record("lost", new { kind = cause.Kind, category = cause.Category, source = cause.Source.ToString() });
        ApplicationCore.Snapshot state;
        try { state = application.Dispatch("lost", request); }
        catch (Exception error)
        {
            Stop(StopCause.ControlError, false, error.Message, failure: error);
            return;
        }
        if (state.Ignored) return;
        lostCause = cause;
        _ = effects.Apply(state);
    }

    internal void ScheduleReconnect()
    {
        var state = application.State;
        var previous = link;
        link = null;
        ShowSlowConnection(false);
        EndFollowing();
        ready = false;
        audioReady = false;
        submission = new(default, 0);
        try { VoiceCues.SetMicrophone(false, previous?.Peer); }
        catch (Exception error) { Console.Error.WriteLine(error.Message); }
        try { previous?.Commands?.Interrupt(); }
        catch (Exception error) { Console.Error.WriteLine(error.Message); }
        try { Runner.ReleaseInput(); }
        catch (Exception error) { Console.Error.WriteLine(error.Message); }
        inspection?.Interrupt();
        annotations.Pause();
        previous?.Lifetime.Cancel();
        if (lostCause is { } cause)
            Console.Error.WriteLine($"Connection lost ({cause.Kind} {cause.Category ?? cause.Source.ToString()}): {cause.Notice}");
        ShowReconnect(state);
        host.RefreshComposer();
    }

    void ShowReconnect(ApplicationCore.Snapshot state)
    {
        reconnectTimer?.Dispose();
        reconnectTimer = null;
        if (state.Connection != "waiting" || state.Reconnect is not { NextTickNs: { } next } reconnect) return;
        Console.Error.WriteLine($"Reconnecting in {reconnect.Countdown} s (attempt {reconnect.Attempts}). Escape cancels.");
        host.RefreshSharing();
        var due = TimeSpan.FromTicks((long)(Math.Max(0, (double)next - NowNs) / 100));
        reconnectTimer = Time.CreateTimer(_ => Post(Tick), null, due, Timeout.InfiniteTimeSpan);
    }

    void Tick()
    {
        if (!Waiting) return;
        var state = application.Dispatch("tick", new() { ["nowNs"] = NowNs, ["editing"] = editorFocused });
        if (state.Ignored) return;
        if (state.Effects.Length == 0) ShowReconnect(state);
        else _ = effects.Apply(state);
    }

    internal void Reconnect(ApplicationCore.Snapshot state)
    {
        reconnectTimer?.Dispose();
        reconnectTimer = null;
        lostCause = null;
        restoring = null;
        ready = false;
        audioReady = false;
        Interlocked.Exchange(ref lastFrame, 0);
        videoStarted = 0;
        switchTarget = null;
        switchedFrame = null;
        history = history.Reconnect(state.Generation);
        ReleaseLedger();
        diagnostics.Record("reconnect", new { attempt = state.Reconnect?.Attempts });
        _ = Connect(new Link(true, shutdown.Token));
        host.RefreshSharing();
    }

    internal void CancelReconnect(StopCause cause = StopCause.StopButton)
    {
        if (!Waiting) return;
        Console.Error.WriteLine("Reconnect cancelled");
        cancelCause = cause;
        _ = effects.Apply(application.Dispatch("stop"));
    }

    internal StopCause TakeStopCause()
    {
        var cause = cancelCause ?? StopCause.StopButton;
        cancelCause = null;
        return cause;
    }

    internal void ConnectionEnded(ApplicationCore.Snapshot state)
    {
        var cause = lostCause ?? ConnectionCause.Transport(StopCause.PeerFailure, null);
        lostCause = null;
        var reconnect = state.Reconnect;
        string? notice = reconnect?.Notice ?? cause.Notice;
        if (state.Ending?.KeepsPending == true && ledger is { IsTemporary: false }) ledger.KeepsPending = true;
        if (state.Ending?.KeepsPending == true && ledger is { IsTemporary: true } temporary) RestoreQueued(temporary);
        keptForNextSession = KeepsForNextSession(submissionId);
        string? returned = reconnect is { Outcome: "handback", Replay: { Text: { } text, FromVoice: false, Placeholder: false } replay } &&
            !KeepsForNextSession(replay.SubmissionId) ? text : null;
        diagnostics.Record("ended", new { outcome = reconnect?.Outcome, exhausted = reconnect?.Exhausted });
        Stop(cause.Source, cause.Success, notice, true, cause.Reason, cause.Failure, cause.ServerFailure,
            OriginOf(cause, reconnect?.Notice), returned);
        if (state.Ending?.ReturnedText is { } refused) host.ReturnPrompt(refused);
    }

    internal void RequestExit(StopCause cause)
    {
        exitOnStop = true;
        if (finishing) shutdown.Cancel();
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
                catch (Exception error) { ControlFailed(error); }
            });
        }
        catch (InvalidOperationException) when (shutdown.IsCancellationRequested) { }
    }

    async Task<string> Signal(Link current, string offer)
    {
        var answer = await Exchange(resume =>
            SkydiveRealtimeSignal.Exchange(endpoint!, official, credentials, OfferRequest(offer, resume), current.Lifetime.Token));
        SessionID = current.Session = answer.SessionId;
        return answer.Sdp;
    }

    internal JsonObject OfferRequest(string offer, JsonObject? resume = null, bool reserving = false)
    {
        // The official endpoint gets the macOS offer and User-Agent (user decision 2026-12-16); any other gateway gets the Windows ones.
        var platform = official ? "macos" : "windows";
        resume ??= history.SessionFields();
        if (reserving && !running && !stopping) ChooseDisplay();
        return pattern ? RealtimeSessionInfo.Offer(offer, pattern, resume, platform: platform)
            : RealtimeSessionInfo.Offer(offer, pattern, resume, Settings.Reasoning, Settings.OfferInk,
                platform: platform, screen: OfferScreen(),
                customInstructions: Settings.Text("customInstructions"), saveFolder: Settings.Text("saveFolder"),
                tools: Settings.InkTools, reserving: reserving);
    }

    JsonObject OfferScreen()
    {
        static JsonArray Pair(double width, double height) => new(width, height);
        static JsonObject Sizes(Rectangle area)
        {
            var scale = RealtimeInspection.DisplayScale(area);
            return new()
            {
                ["points"] = Pair(area.Width / scale, area.Height / scale),
                ["native"] = Pair(area.Width, area.Height)
            };
        }
        var screen = Sizes(Bounds);
        screen["scale"] = video.Scale;
        screen["displays"] = new JsonArray((display.Layout?.Displays ?? []).Select(item =>
        {
            var one = Sizes(item);
            one["bounds"] = new JsonArray(item.Left, item.Top, item.Right, item.Bottom);
            return (JsonNode)one;
        }).ToArray());
        return screen;
    }

    internal void Send(object value) => PeerSend(Tagged(JsonSerializer.SerializeToNode(value)!.AsObject()));

    void SendOn(Link current, object value)
    {
        if (link == current) Send(value);
    }

    /// Every control event out goes through here, so the trace (SKYDIVE_TRACE) sees it.
    internal void PeerSend(string json, bool history = false)
    {
        RealtimeTrace.Shared?.Control("out", json);
        try { if (history) peer!.SendHistory(json); else peer!.Send(json); }
        catch (Exception error) { throw new SendFailure(error); }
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
        if (voice || StartRefused)
        {
            // macOS `observe(peer, voice: true)`: the session listens; there is no typed task.
            host.RefreshSharing();
            return;
        }
        try { SendPrompt(task, submissionId); }
        catch (SendFailure error)
        {
            taskSent = false;
            ConnectionLost(ConnectionCause.Transport(StopCause.PeerFailure, error.Message, error));
            return;
        }
    }

    /// macOS `sendPrompt`: the typed text into the running session.
    void SendPrompt(string text, string? id = null)
    {
        id ??= NewSubmissionId();
        bool approves = id.StartsWith(ApplicationCore.Startup.ApprovalId, StringComparison.Ordinal);
        if (!IsStored(id)) SendNow(text, id, approves);
        sessionPrompts.Add(text);
        bool recorded = true, stored = true;
        if (!pattern && !approves)
        {
            try { history.RecordSelectedText(text); }
            catch (Exception) { recorded = false; }
            stored = Prompts.Record(text);
            FollowPrompts();
        }
        host.RefreshSharing();
        if (!recorded) host.SetStatus(UICore.Text("notice.promptsFull"), isError: true);
        else if (!stored) host.SetStatus(Prompts.Failure!.Message, isError: true, copy: true);
    }

    void SendNow(string text, string id, bool approves)
    {
        var message = ApplicationCore.Text(text, id, approves ? [] : annotations.Feedback());
        message["event_id"] = id;
        latency?.Metrics.Submitted(id, Stopwatch.GetTimestamp());
        bool informed = message["text"]!.GetValue<string>() != text;
        if (!SendStored(message, text, id)) PeerSend(message.ToJsonString());
        if (informed) annotations.TakeFeedback();
        _ = effects.Apply(application.Dispatch("submit", new()
        {
            ["id"] = id, ["text"] = text, ["submissionId"] = id, ["fromVoice"] = false
        }));
    }

    async Task HandleMessage(string json, ulong generation, long received)
    {
        JsonElement message;
        JsonNode? node;
        try
        {
            ApplicationCore.ParseEvent(json, out message, out node);
        }
        catch (Exception error)
        {
            EventFailed(generation, error);
            return;
        }
        if (RestoresAgain(node)) return;
        ApplicationCore.Snapshot state;
        try
        {
            state = application.Dispatch("server", new()
            {
                ["generation"] = generation, ["expectedSessionId"] = session, ["event"] = node,
                ["outbox"] = ledger?.Outbox != null, ["storedText"] = StoredText(message)
            });
        }
        catch (Exception error)
        {
            EventFailed(generation, error);
            return;
        }
        try
        {
            if (!state.Ignored && latency != null)
                latency.Metrics.Incoming(message, received, RealtimeInspection.CaptureTime(received).Milliseconds);
            if (state.ServerFailure is { } failure && !state.Effects.Contains(ApplicationCore.Effect.Failure))
                diagnostics.Record("serverError", new { serverCode = failure.LogCode, serverType = failure.LogType });
            var applied = effects.Apply(state, message);
            ReleaseHeld();
            await applied;
            ReleaseBlocked();
        }
        catch (Exception error)
        {
            EventFailed(generation, error, state.SafetyNotice);
        }
    }

    void EventFailed(ulong generation, Exception error, string? blocked = null)
    {
        if (stopping || link == null || generation != application.Generation) return;
        if (blocked != null) Stop(StopCause.ServerEventError, false, blocked, failure: error);
        else ConnectionLost(ConnectionCause.Transport(StopCause.ServerEventError, error.Message, error));
    }

    internal void Preserve(string? exitKind)
    {
        if (exitKind != null) lastExitKind = exitKind;
        history.KeepForReconnect();
        if (Settings.RememberPrompts) saved = history.MakeContinuation(exitKind) ?? saved;
    }

    internal void Ready()
    {
        ready = true;
        UpdateGate(Control);
        link?.Verified.TrySetResult();
        UpdateTasks();
        ShowTasksNotice();
        TrackStored();
        StartTask();
    }

    internal void MarkClosed() => ready = false;

    void OpenMicrophone()
    {
        audioReady = true;
        VoiceCues.SetMicrophone(Control.Microphone != 0, peer);
    }

    internal void UpdateMicrophone() => UpdateGate(Control);

    void FinishTask(bool hangup, bool interrupted)
    {
        var state = application.Dispatch("finish", new() { ["hangup"] = hangup, ["interrupted"] = interrupted });
        Runner.ReleaseInput();
        annotations.CompleteTask();
        _ = effects.Apply(state, finished: true);
        TaskEnded?.Invoke(!interrupted);
        host.RefreshComposer();
    }

    void ReportFailure(string? notice, bool needsNewFrame)
    {
        if (pattern) Stop(StopCause.ServerEventError, false, notice);
        else
        {
            if (needsNewFrame) inspection?.RequestFreshFrame();
            if (notice != null) host.SetStatus(notice, isError: true);
        }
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

    internal Task SwitchDisplay(int tile, CancellationToken token) =>
        display.Target(tile) is int index && follower != null ? follower.SelectAsync(index, token) : Task.CompletedTask;

    void FollowDisplays()
    {
        follower = new(host.CreateTimer, () => Runner.PointerBorrowed ? null : display.Pointed(),
            () => Live && DisplayCurrent() && Control.Submit != 0 && commands is { Paused: false, Stopped: false, ActionStamp: 0 } && !Runner.Occupied, ChangeDisplay,
            () => host.SetStatus(UICore.Text("notice.displaySwitchFailed"), isError: true));
        follower.Begin(display.Followed, display.Followed > 1 ? display.Index : 0);
    }

    void EndFollowing()
    {
        follower?.Dispose();
        follower = null;
    }

    async Task ChangeDisplay(int index, CancellationToken token)
    {
        commands!.SkipPending("stale_context");
        if (commands.Stopped) throw new OperationCanceledException("Screen changed before confirmation");
        Runner.ReleaseInput();
        Runner.ResetDisplay();
        var firstFrame = switchedFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
        switchTarget = index;
        application.UpdateControl(new(0, 0, Kind.Switching, 0));
        try
        {
            sourceLifetime?.Cancel();
            await firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        }
        catch (TimeoutException) when (!firstFrame.Task.IsCompleted)
        {
            switchTarget = restoredDisplay;
            sourceLifetime?.Cancel();
            throw;
        }
        finally
        {
            switchedFrame = null;
            if (!stopping) application.UpdateControl(new(0, 0, Kind.Switched, 0));
        }
    }

    bool RestoreDisplay(Exception error)
    {
        if (switchedFrame is not { Task.IsCompleted: false } pending || switchTarget != null) return false;
        switchTarget = restoredDisplay;
        pending.TrySetException(error);
        return true;
    }

    bool AcceptDisplayFrame(RealtimeInspection capture, long generation, long stamp, long milliseconds, Size resolution)
    {
        if (capture != inspection || switchTarget != null || stopping ||
            !commands!.RecordFrame(milliseconds, resolution, generation)) return false;
        Interlocked.Exchange(ref lastFrame, stamp);
        restoredDisplay = display.Index;
        switchedFrame?.TrySetResult();
        if (follower == null) FollowDisplays();
        return true;
    }

    internal bool Submit(string text)
    {
        if (!CanSubmit || !Fits(text)) return false;
        try
        {
            SendPrompt(text);
            commands!.InterruptQueue();
        }
        catch (Exception error)
        {
            ReportUnsent(text, error.Message);
            return false;
        }
        return true;
    }

    TailRtcPeer? preparedVoice;

    internal async Task PrepareVoiceAsync()
    {
        RefreshReservation();
        if (pattern || running || stopping || endpoint == null || preparedVoice != null) return;
        var candidate = OpenPeer(sendAudio: true);
        preparedVoice = candidate;
        candidate.PrepareOffer(MeasureLatency);
        await Task.Delay(TimeSpan.FromSeconds(ApplicationCore.Startup.PreparedSeconds));
        if (preparedVoice == candidate) DiscardVoice();
    }

    internal void DiscardVoice()
    {
        preparedVoice?.Dispose();
        preparedVoice = null;
    }

    TailRtcPeer OpenPeer(bool sendAudio) => new(endpoint?.IsLoopback == true, sendAudio: sendAudio)
    {
        OfferLifetime = TimeSpan.FromSeconds(ApplicationCore.Startup.PreparedSeconds),
        Limits = (ApplicationCore.Startup.CandidateSeconds, ApplicationCore.Startup.ChannelSeconds)
    };

    IRealtimePeer TakeConnection(bool replaying)
    {
        if (CreatePeer != null) return CreatePeer(!pattern && voice);
        if (!replaying && !pattern && voice && preparedVoice is { CanReuse: true } candidate)
        {
            preparedVoice = null;
            return candidate;
        }
        DiscardVoice();
        return OpenPeer(!pattern && voice);
    }

    internal void Begin(bool voiceSession, string prompt, bool approval = false)
    {
        approving = approval;
        voice = voiceSession;
        task = voice ? "" : prompt;
        PrepareDisplay();
        Start();
    }

    internal void StopPressed()
    {
        if (!Live) return;
        bool editing = editorFocused;
        if (Waiting) CancelReconnect();
        else if (commands == null) Stop(StopCause.StopButton, false, null, true);
        else _ = effects.Apply(application.Dispatch("stop"));
        if (editing) host.Expand();
    }

    internal void ToggleMute()
    {
        if (Live) _ = effects.Apply(application.Dispatch("mute"));
    }

    internal void SetComposerFocus(bool focused)
    {
        if (editorFocused == focused) return;
        editorFocused = focused;
        WaitForUser(HeldByUser);
    }

    internal void SetComposing(bool active)
    {
        composing = active;
        WaitForUser(HeldByUser);
    }

    Kind HeldByUser => editorFocused || composing ? Kind.Focus : Kind.Blur;

    internal void MenuChanged(bool open)
    {
        menuOpen = open;
        WaitForUser(open ? Kind.MenuOpened : Kind.MenuClosed);
    }

    void WaitForUser(Kind kind)
    {
        if (!Live || pattern || application.State.Connection is not ("connecting" or "ready")) return;
        try
        {
            var control = application.UpdateControl(new(0, 0, kind, 0));
            bool microphoneChanged = submission.Control.Microphone != control.Microphone;
            UpdateGate(control);
            if (microphoneChanged && audioReady && CanSubmit) host.MicrophoneGateChanged();
            if (control.Takeover != ApplicationCore.Takeover.None)
            {
                Runner.ResetDisplay();
                annotations.Pause();
            }
        }
        catch (Exception error) { ControlFailed(error); }
    }

    void ControlFailed(Exception error)
    {
        if (error is SendFailure) ConnectionLost(ConnectionCause.Transport(StopCause.PeerFailure, error.Message, error));
        else Stop(StopCause.ControlError, false, error.Message, failure: error);
    }

    void UpdateGate(ApplicationCore.Control control)
    {
        if (commands is not { Stopped: false } || stopping) return;
        var previous = submission;
        long resume = previous.Control.Submit == 0 && control.Submit != 0 ? Stopwatch.GetTimestamp() : previous.Resume;
        submission = new(control, resume);
        if (resume != previous.Resume && videoStarted != 0 && !HasFrame) videoStarted = resume;
        inspection?.SetPaused(control.Submit == 0);
        if (control.Submit == 0) commands.Pause();
        else commands.Resume();
        if ((audioReady || control.Microphone == 0) && previous.Control.Microphone != control.Microphone)
            VoiceCues.SetMicrophone(control.Microphone != 0, peer);
        TraceVideoGate();
    }

    internal bool EnablePrompts(bool value, string text)
    {
        bool clearsText = value != Prompts.Enabled && Prompts.Enable(value, text);
        FollowPrompts();
        if (!value) ForgetSession();
        return clearsText;
    }

    /// macOS `SessionController.clearPrompts`.
    internal bool ClearPrompts(string text)
    {
        bool clearsText = Prompts.Clear(text);
        FollowPrompts();
        ForgetSession();
        ForgetTasks();
        return clearsText;
    }

    void FollowPrompts() => Settings.Set("rememberPrompts", Prompts.Enabled);

    void ForgetSession()
    {
        saved?.Clear();
        saved = null;
        resuming?.Clear(); // a resume that Start has not opened yet fails (macOS `notice.resumeInvalid`)
        history.Clear();
        ResumeNext = false;
        ClearDenial();
    }

    internal bool DisplayCurrent() => display.Current();

    void PrepareDisplay() => ShowDisplay(ChooseDisplay());

    int ChooseDisplay()
    {
        video = Settings.Video;
        display.Begin();
        int index = Settings.MultiDisplay ? display.Pointed() ?? host.SelectedDisplay : host.SelectedDisplay;
        frame = display.Select(index, Settings.MultiDisplay, video.Scale);
        return index;
    }

    void SelectDisplay(int index)
    {
        frame = display.Select(index, Settings.MultiDisplay, video.Scale);
        ShowDisplay(index);
    }

    void ShowDisplay(int index)
    {
        host.DisplaySelected(index);
        annotations.ShowInk(Bounds);
    }

    /// macOS shows tasks in the menu and a notice when the history could not be read.
    internal void UpdateTasks()
    {
        if (history.LastIssue != null && !pattern) TasksFailed();
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern nint GetConsoleWindow();

    static bool HasConsole()
    {
        try { return GetConsoleWindow() != 0; }
        catch (DllNotFoundException) { return false; }
    }

    void CancelFromConsole(object? sender, ConsoleCancelEventArgs cancel)
    {
        cancel.Cancel = true;
        Post(() => Stop(StopCause.Cancelled, false, null, true));
    }

    internal void Start()
    {
        running = Settings.Store.RecordingBusy = true;
        if (!pattern) quietPeriod = Settings.QuietPeriods();
        hasConsole = HasConsole();
        if (hasConsole) Console.CancelKeyPress += CancelFromConsole;
        _ = Connect(new Link(false, shutdown.Token));
    }

    JsonObject StartFields()
    {
        var fields = new JsonObject
        {
            ["voice"] = voice, ["official"] = official, ["reconnectReasons"] = new JsonArray(), ["resendText"] = false
        };
        if (!voice && !string.IsNullOrEmpty(task))
        {
            submissionId = (approving ? ApplicationCore.Startup.ApprovalId : "") + NewSubmissionId();
            fields["text"] = task;
            fields["submissionId"] = submissionId;
            fields["fromVoice"] = false;
        }
        return fields;
    }

    static string NewSubmissionId() => Guid.NewGuid().ToString();

    async Task<ChatGPTSession> ReadCredentials(Task<ChatGPTSession> login)
    {
        try { return await login; }
        catch (LoginFailure error)
        {
            throw new LocalFailure(error.Category, error.Message, error);
        }
    }

    async Task Connect(Link current)
    {
        long startedAt = Stopwatch.GetTimestamp();
        connections++;
        link = current;
        var token = current.Lifetime.Token;
        bool preparing = true;
        try
        {
            if (signalError != null) throw new IOException(signalError);
            await using var line = new PeerLine(TakeConnection(current.Replaying));
            var native = line.Peer as TailRtcPeer;
            var login = official ? ReadLogin(token) : null;
            if (login != null)
                _ = login.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            if (!pattern && !current.Replaying)
            {
                WindowCapturePolicy.IncludeOwnWindows = Settings.IncludeUI;
                annotations.RefreshSharing();
                host.Leave(voice ? ComposerBar.Event.ShowVoice : ComposerBar.Event.Synchronize);
            }
            List<(string Stage, double Elapsed)> earlyTimings = [];
            if (!pattern && voice && native != null)
            {
                if (MeasureLatency)
                    native.VoiceTiming = stage =>
                    {
                        double elapsed = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                        Post(() =>
                        {
                            if (latency != null) latency.VoiceStartup(stage, elapsed);
                            else earlyTimings.Add((stage, elapsed));
                        });
                    };
                if (native.Prepared) native.VoiceTiming?.Invoke("reuse");
                else native.PrepareOffer(MeasureLatency);
            }
            if (login != null)
            {
                if (!voice) native?.PrepareOffer(MeasureLatency);
                credentials = await ReadCredentials(login);
                token.ThrowIfCancellationRequested();
                if (current.Replaying && credentials.AccountID != account)
                    throw new LocalFailure("authorization", UICore.Text("notice.draftInvalid"));
                // History and checkpoints set aside for SKYDIVE_ACCOUNT_ID never go to another account.
                if (configuredAccount != null && credentials.AccountID != configuredAccount)
                    throw new IOException(UICore.Text("notice.draftInvalid"));
                if (!current.Replaying && (credentials.AccountID == null || credentials.AccountID != promptAccount))
                {
                    ResumeNext = false;
                    annotations.Reset();
                }
                promptAccount = account = credentials.AccountID;
                // macOS opens its history after reading the login, owned by the token's account.
                if (!current.Replaying) try { history = OpenHistory(resuming); }
                catch (InvalidDataException) { throw new IOException(UICore.Text("notice.resumeInvalid")); }
                if (!current.Replaying) await usage.Admit(credentials, token);
            }
            async Task RenewOffer()
            {
                if (!line.Peer.Expired) return;
                var timing = native?.VoiceTiming;
                await line.Replace(() => TakeConnection(current.Replaying));
                native = line.Peer as TailRtcPeer;
                if (native != null)
                {
                    native.VoiceTiming = timing;
                    native.PrepareOffer(MeasureLatency);
                }
            }
            await RenewOffer();
            if (current.Replaying && Environment.GetEnvironmentVariable("SKYDIVE_SIGNAL") != signalSetting)
                throw new LocalFailure("authorization", UICore.Text("windows.signal"));
            if (!current.Replaying) OpenLedger();
            preparing = false;
            double loginMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            ulong generation;
            if (current.Replaying) generation = application.Generation;
            else
            {
                generation = application.Dispatch("start", StartFields()).Generation;
                history.Started(generation);
            }
            if (!taskSent && !voice && !StartRefused) StoreStarting(task, submissionId);
            current.Generation = generation;
            lastExitKind = "appQuit";
            diagnostics.Record(current.Replaying ? "reconnect" : "start", new { synthetic = pattern, voice });
            if (!pattern)
            {
                if (!host.ApplySharingPolicy()) throw new LocalFailure("localDisplay", "Cannot exclude the control window from capture");
                if (!DisplayCurrent()) throw new LocalFailure("localDisplay", "Display changed before sharing");
                annotations.ShowInk(Bounds);
                if (!host.InputMonitored) throw new LocalFailure("commandSetup", "Cannot monitor user interruption");
            }
            host.SetStatus(pattern ? "Synthetic video only · Esc to stop"
                : ReconnectStatus ?? UICore.Text("windows.connecting"));
            host.RefreshComposer();
            clock.Start();
            watch.Start();
            await using var reserved = await TakeReservation(current.Replaying, token) is { } claim
                ? new ReservedPeer(claim, line, RenewOffer, id => current.Session = id) : null;
            token.ThrowIfCancellationRequested();
            if (reserved == null && reservation != null) await RenewOffer();
            var connection = (IRealtimePeer?)reserved ?? line.Peer;
            using var audio = new NativeAudio();
            if (MeasureLatency && native != null)
            {
                latency?.Dispose();
                latency = new LatencyRecorder(native, pattern, host, diagnostics);
                foreach (var timing in earlyTimings) latency.VoiceStartup(timing.Stage, timing.Elapsed);
                if (!pattern && voice) latency.VoiceStartup("login", loginMs);
                TraceVideoGate();
            }
            connection.KeyFrameRequested += NativeVideo.RequestKeyFrame;
            NativeVideo.SetEstimate(0);
            connection.BitrateEstimated += NativeVideo.SetEstimate;
            connection.Opus += audio.Push;
            current.Peer = connection;
            void Fail(Exception error) => Post(() =>
            {
                if (link == current) ConnectionLost(error is MicrophoneFailure
                    ? ConnectionCause.Local("microphoneStart", StopCause.SessionError, error.Message, error)
                    : ConnectionCause.Transport(StopCause.PeerFailure, error.Message, error));
            });
            current.Commands = new NativeCommands(application, value => SendOn(current, value), Runner.Perform, NextFrame, () =>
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
                ActionFailed = (notice, needsNewFrame) =>
                {
                    if (link == current) ReportFailure(notice, needsNewFrame);
                },
                ReviewCancelled = () => Post(() =>
                {
                    if (link == current) Stop(StopCause.ReviewCancelled, false, UICore.Text("notice.confirmationInvalid"), true);
                }),
                ConfirmAsync = Runner.Review,
                IsAtTarget = Runner.IsAtTarget,
                ResolveFrameSize = stamp => inspection != null && inspection.TryGetFrameSize(stamp, out var size)
                    ? size : pattern ? frame : null,
                PreviewChanged = Runner.Preview,
                DraftChanged = Runner.Sketch
            };
            if (menuOpen) application.UpdateControl(new(0, 0, Kind.MenuOpened, 0));
            UpdateGate(application.UpdateControl(new(0, 0, HeldByUser, 0)));
            host.RefreshComposer();
            connection.Failed += Fail;
            connection.IceChanged += connected => Post(() =>
            {
                if (link != current || current.IceDisconnected == !connected) return;
                current.IceDisconnected = !connected;
                diagnostics.Record("ice", new { connected });
                Console.Error.WriteLine(connected ? "ICE connected" : "ICE disconnected");
                host.RefreshSharing();
            });
            connection.SlowConnectionChanged += slow => Post(() =>
            {
                if (link == current) ShowSlowConnection(slow);
            });
            connection.Message += json =>
            {
                long received = Stopwatch.GetTimestamp();
                RealtimeTrace.Shared?.Control("in", json);
                Post(() => { if (link == current) _ = HandleMessage(json, generation, received); });
            };
            await connection.StartAsync(offer => Signal(current, offer), token).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            await current.Verified.Task.WaitAsync(TimeSpan.FromSeconds(ApplicationCore.Startup.CreatedSeconds), Time, token);
            token.ThrowIfCancellationRequested();
            connection.MicrophoneVolume = Settings.MicrophoneVolume;
            if (voice && !pattern)
            {
                latency?.VoiceStartup("verified", Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
                OpenMicrophone();
            }
            Record(connection);
            videoStarted = Stopwatch.GetTimestamp();
            try
            {
                await (StreamVideo ?? Stream)(connection, token);
                if (link == current && !stopping)
                    ConnectionLost(ConnectionCause.Local("videoClosed", StopCause.VideoClosed, UICore.Text("windows.videoClosed")));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (error is not LocalFailure)
            {
                throw new LocalFailure(error is UnauthorizedAccessException ? "capturePermission" : "capture", error.Message, error);
            }
            if (ready && stopping) await Task.Delay(120);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { Lose(current, error, preparing); }
        finally
        {
            if (link == current || link == null)
            {
                latency?.Dispose();
                latency = null;
            }
            current.Peer = null;
            connections--;
            if (stopping) FinishSession();
        }
    }

    void Lose(Link current, Exception error, bool preparing)
    {
        if (stopping || link != current) return;
        if (preparing && !current.Replaying)
        {
            Stop(StopCause.SessionError, false, error.Message, failure: error, failed: OriginOf(PreparingCause(error), null));
            return;
        }
        if (error is SkydiveRealtimeSignal.Rejected { Answer.Event: { } refusal } && current.Generation == application.Generation)
        {
            try
            {
                var state = application.Dispatch("server", new() { ["generation"] = current.Generation, ["event"] = refusal });
                _ = effects.Apply(state, JsonSerializer.SerializeToElement(refusal));
            }
            catch (Exception failure)
            {
                ConnectionLost(ConnectionCause.Transport(StopCause.SessionError, failure.Message, failure));
            }
            return;
        }
        ConnectionLost(error switch
        {
            SkydiveRealtimeSignal.Rejected { Answer: var answer } => (answer.ChannelAuth
                ? ConnectionCause.Local("channelAuth", StopCause.SessionError, error.Message, error)
                : ConnectionCause.Transport(StopCause.SessionError, error.Message, error)) with { ServerFailure = answer.Failure },
            LocalFailure local => ConnectionCause.Local(local.Category, StopCause.SessionError, error.Message, error, preparing),
            _ => ConnectionCause.Transport(StopCause.SessionError, error.Message, error, preparing)
        });
    }

    void FinishSession()
    {
        if (ended || connections > 0) return;
        ended = true;
        reconnectTimer?.Dispose();
        reconnectTimer = null;
        link = null;
        if (hasConsole) Console.CancelKeyPress -= CancelFromConsole;
        audioReady = running = Settings.Store.RecordingBusy = false;
        if (!pattern && !exitOnStop)
        {
            endedSession = Settings.RememberPrompts ? history.MakeContinuation(lastExitKind) : null;
            saved = endedSession ?? saved;
            history.Close();
            annotations.Pause();
            annotations.CompleteTask();
            annotations.Disconnect();
        }
        ShowDenial();
        host.Ended(pattern || exitOnStop);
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
                : new RealtimeInspection(frame, Bounds, display.DeviceName, display.Layout, Settings.CompositeCursor, video)
                {
                    FrameSkipped = latency == null ? null : latency.FrameSkipped
                };
            capture?.SetPaused(submission.Control.Submit == 0);
            var resolution = frame;
            connection.SeekBitrate(CaptureCore.Ceiling(frame.Width, frame.Height, video, display.Refresh));
            var cancellation = source.Token;
            // `view` is the SVIEW payload the helper composed with the frame; one display sends none (as macOS).
            bool Push(byte[] data, long stamp, byte[]? view)
            {
                if (finishing) return recordsPicture && !cancellation.IsCancellationRequested && connection.TryPush(data, stamp);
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
            catch (Exception error) when (!token.IsCancellationRequested && RestoreDisplay(error)) { }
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
            string?[] prompts = [task, .. RecentPrompts, .. sessionPrompts];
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
        reservation?.Dispose();
        latency?.Dispose();
        diagnostics.Dispose();
        watch.Dispose();
        Runner.Dispose();
        if (!annotationsKept) annotations.Dispose();
        history.Close();
        ledger?.Dispose();
        nack.Dispose();
        application.Dispose();
        shutdown.Dispose();
    }
}
