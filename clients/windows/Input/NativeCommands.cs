using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

/// Runs the realtime commands of one session on Windows. What to run, skip or
/// withdraw, drafts, safety checks, receipts, freshness and confirmation
/// rules come from the Rust core (`CommandCore`); this class owns what is
/// Windows-side: frame ownership, the executor, the review flow, held input
/// and the command results it sends.
public sealed class NativeCommands
{
    public sealed record Result(string Status = "succeeded", string? Code = null, object? Output = null, bool Finish = false,
        bool Routed = false);
    public Action<IReadOnlyList<CommandCore.Preview>>? PreviewChanged { get; set; }
    public Action<JsonObject?>? DraftChanged { get; set; }
    readonly Action<object> send;
    readonly Func<JsonElement, long, CancellationToken, Task<Result>> perform;
    readonly Func<Task> nextFrame;
    readonly Action done;
    readonly ApplicationCore application;
    ApplicationCore.Snapshot? execution;
    ulong controlRevision;
    internal bool Permitted => application.Permits(controlRevision);
    internal Action<ApplicationCore.Action?, double, double, double>? TimingSample { get; init; }
    internal Action? ExecutionStarted { get; init; }
    internal Action<bool, bool>? FinishTask { get; init; }

    internal NativeCommands(ApplicationCore application, Action<object> send, Func<JsonElement, Task<bool>> perform, Func<Task> nextFrame, Action done)
        : this(application, send, async (command, stamp, token) => new Result(Finish: await perform(command)), nextFrame, done) { }

    internal NativeCommands(ApplicationCore application, Action<object> send, Func<JsonElement, long, CancellationToken, Task<Result>> perform,
        Func<Task> nextFrame, Action done)
    {
        this.application = application;
        core = new CommandCore(application);
        this.send = send;
        this.perform = perform;
        this.nextFrame = nextFrame;
        this.done = done;
    }

    const long NtpEpochOffset = 2208988800000;
    const string Unsupported = "Unsupported command";
    static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(2);
    internal TimeProvider FrameClock { get; set; } = TimeProvider.System;
    static readonly Stopwatch clock = Stopwatch.StartNew();
    readonly bool timing = Environment.GetEnvironmentVariable("SKYDIVE_TIMING") == "1";

    readonly CommandCore core;
    readonly Dictionary<string, string?> held = new();
    readonly Queue<long> frames = new();
    readonly HashSet<long> frameIds = new();
    readonly Dictionary<string, (long Received, long? Age)> arrivals = new();
    long fencedAt, lastFrame, generation;
    Size frameSize;
    CommandCore.Command? active;
    (double Timestamp, object? Output)? awaitingFrame;
    CancellationTokenSource? action;
    Task queue = Task.CompletedTask;
    string? dragging;
    bool needsAbsoluteMove;
    Point? reviewedTarget;
    Size reviewedSize;
    long reviewedStamp;
    Result? activeResult;
    string published = "[]";
    string? drafted;

    public bool StrictFrames { get; set; }
    public long FrameGeneration => Interlocked.Read(ref generation);
    public bool Paused { get; private set; }
    public bool Stopped { get; private set; }
    public bool Checking => application.State.Checking;
    internal ApplicationCore.Snapshot CurrentExecution => execution ?? throw new InvalidOperationException("No active command");
    (string Id, KeyboardProtection.TextWindow Window)? textWindow;
    internal KeyboardProtection.TextWindow? ActiveText
    {
        get
        {
            if (active is not { Type: "computer.text" } text) return null;
            if (textWindow?.Id != text.Id) textWindow = (text.Id, new());
            return textWindow?.Window;
        }
    }
    internal string? ActiveId => active?.Id;
    public long ActionStamp => active?.Stamp ?? 0;
    public CancellationToken ActionToken => action?.Token ?? CancellationToken.None;
    public Action? ReleaseInput { get; set; }
    public Func<JsonElement, CancellationToken, Task<bool>>? ConfirmAsync { get; set; }
    public Func<Point, bool>? IsAtTarget { get; set; }
    public Func<long, Size?>? ResolveFrameSize { get; set; }
    public Action? ReviewCancelled { get; set; }
    public Action<string?, bool>? ActionFailed { get; set; }
    public string[] HeldModifiers => held.Values.OfType<string>().Distinct().ToArray();
    internal Func<long> NowNtp { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + NtpEpochOffset;
    internal Func<double> Timestamp { get; set; } = () => clock.Elapsed.TotalSeconds;

    /// Drafts projected onto a display of `display` pixels showing a frame of `frame` pixels.
    public CommandCore.Mark[] Marks(Size frame, SizeF display) => core.Marks(frame, display);

    /// The pending action's label, the compact pill's title while working (macOS `previewLabel`).
    public string? PreviewLabel => core.PreviewLabel;

    public bool RecordFrame(long captureNtpMs, Size frame, long generation)
    {
        if (Stopped || Paused || generation != FrameGeneration || frame.Width <= 0 || frame.Height <= 0 ||
            captureNtpMs <= lastFrame || captureNtpMs <= fencedAt || captureNtpMs > NowNtp()) return false;
        if (!frameSize.IsEmpty && frameSize != frame)
        {
            ResetFrames();
            return false;
        }
        frameSize = frame;
        lastFrame = captureNtpMs;
        frames.Enqueue(captureNtpMs);
        frameIds.Add(captureNtpMs);
        if (frames.Count > 1024) frameIds.Remove(frames.Dequeue());
        return true;
    }

    Size? Resolve(long stamp) => ResolveFrameSize is { } resolve ? resolve(stamp) : frameSize;

    /// Whether this client still owns the capture a command refers to.
    bool OwnsFrame(long stamp, bool needsFrame, bool requireRecordedFrame)
    {
        if (!needsFrame) return true;
        if ((StrictFrames || requireRecordedFrame) && !frameIds.Contains(stamp)) return false;
        return stamp <= 0 || ResolveFrameSize == null || Resolve(stamp) is { Width: > 0, Height: > 0 };
    }

    void Fence()
    {
        Interlocked.Increment(ref generation);
        long now = NowNtp();
        fencedAt = Math.Max(Math.Max(lastFrame, fencedAt), now);
        core.Interrupt(now);
        frames.Clear();
        frameIds.Clear();
        frameSize = default;
    }

    public void Pause()
    {
        if (Stopped || Paused) return;
        Paused = true;
        Takeover();
    }

    public void Resume()
    {
        if (Stopped || !Paused) return;
        Fence();
        Paused = false;
    }

    public void Takeover() => Drain("user_input", false);
    internal bool? Yield(ApplicationCore.Takeover activity)
    {
        if (Stopped || reviewedTarget != null) return null;
        var yielded = core.Yield(activity);
        if (core.ReviewInterrupted)
        {
            Drain("review_cancelled", true, yielded.Skipped);
            return null;
        }
        if (yielded.ReleaseKeys) ClearHeld();
        else if (dragging is { } drag)
        {
            held.Remove(drag);
            dragging = null;
        }
        needsAbsoluteMove = true;
        PublishPreviews();
        foreach (var skipped in yielded.Skipped) Skip(skipped);
        return yielded.ReleaseKeys;
    }
    internal bool Executing => execution != null;
    public void ResetFrames() => Drain("stale_context", false);
    public void InterruptQueue()
    {
        if (!Stopped) core.Interrupt(NowNtp());
    }

    /// A display switch from the running command, as macOS `changeDisplay`: the queued commands referred
    /// to the old display, so they are skipped and its frames fenced off; the running command completes
    /// normally. A confirmation already under way cannot survive the switch and ends the session.
    public void SkipPending(string code)
    {
        if (Stopped) return;
        foreach (var entry in core.Drain(code)) Receipt(entry, code);
        if (core.ReviewInterrupted)
        {
            CancelReview();
            return;
        }
        Fence();
        ClearPreviews();
    }
    public void Interrupt() => Drain("user_input", true);
    public void Fail() => Drain("unsupported", true);

    public void SetResult(object? output, string? code)
    {
        if (active == null) throw new InvalidOperationException("No active command");
        activeResult = new Result(code == null ? "succeeded" : "failed", code, output);
    }

    public void TrackInput(string id)
    {
        if (Stopped) return;
        core.Track(id);
    }

    internal Task AcceptAsync(JsonElement message, ApplicationCore.Snapshot? state = null)
    {
        if (Stopped) return queue;
        try
        {
            state ??= application.Dispatch("server", new() { ["generation"] = core.SessionGeneration,
                ["event"] = JsonNode.Parse(message.GetRawText()) });
            if (state.Effects.Contains(ApplicationCore.Effect.Safety)) Safety(state);
            else if (state.Effects.Contains(ApplicationCore.Effect.Commands))
            {
                Apply(Property(message, "updates"));
            }
            else return Task.CompletedTask;
            if (!Stopped && !Checking && !core.IsEmpty && queue.IsCompleted) queue = RunAsync();
            return Checking ? Task.CompletedTask : queue;
        }
        catch
        {
            Fail();
            throw;
        }
    }

    void Safety(ApplicationCore.Snapshot state)
    {
        if (state.SafetyNotice is { } notice) throw new InvalidDataException(notice);
        if (!Checking) return;
        core.SuspendPreviews();
        PublishPreviews();
        if (active?.Type == "computer.confirm" || reviewedTarget != null) CancelReview();
    }

    void Apply(JsonElement updates)
    {
        long received = Stopwatch.GetTimestamp(), now = NowNtp();
        bool hasFrame = !StrictFrames || frames.Count != 0;
        var captures = CommandCore.Captures(updates);
        var stale = captures.Where(capture => !OwnsFrame(capture.Stamp, capture.NeedsFrame, capture.RequireRecordedFrame))
            .Select(capture => capture.Id).ToArray();
        var change = core.Apply(updates, new CommandCore.Gate(application.UpdateControl().Submit != 0, hasFrame, stale, now,
            Reviewing: execution?.Action == ApplicationCore.Action.Review, Reviewed: reviewedTarget != null,
            InspectionID: execution?.Action == ApplicationCore.Action.Inspect ? active?.Id : null));
        foreach (var capture in captures)
            arrivals.TryAdd(capture.Id, (received, timing ? CaptureAgeMs(capture.Stamp, now - NtpEpochOffset) : null));
        PublishPreviews();
        if (change.ReviewCancellation is { } cancel)
            Receipt(cancel, CommandCore.ConfirmCancelValid(cancel) ? null : "unsupported");
        if (change.CancelReview || change.InvalidateReview)
        {
            Drain("review_cancelled", true, change.Skipped);
            return;
        }
        // Like macOS (RealtimeInput.invalidatePointer bumps the input revision), losing held
        // input or the pointer target also stops an input action in flight.
        if (active != null && (change.CancelActive || change.CancelInspection ||
            change.InvalidatePointer && execution?.Action == ApplicationCore.Action.Input))
            action?.Cancel();
        if (change.InvalidatePointer) Release();
        foreach (var skipped in change.Skipped) Skip(skipped);
    }

    async Task RunAsync()
    {
        while (!core.IsEmpty)
        {
            await Task.Yield();
            if (Stopped || Checking || core.StartNext() is not { } entry) return;
            active = entry;
            activeResult = null;
            using var source = new CancellationTokenSource();
            action = source;
            try
            {
                var state = application.Dispatch("execute", new() { ["generation"] = core.SessionGeneration,
                    ["kind"] = entry.Type, ["nowNs"] = ApplicationCore.NowNs });
                controlRevision = application.UpdateControl().Revision;
                if (state.Ignored) Skip(entry);
                else
                {
                    execution = state;
                    ExecutionStarted?.Invoke();
                    await ExecuteAsync(entry, state, source.Token);
                }
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested)
            {
                if (ReferenceEquals(active, entry))
                {
                    active = null;
                    InterruptedReceipt(entry, awaitingFrame, "user_input", false);
                }
            }
            catch
            {
                Fail();
                throw;
            }
            finally
            {
                if (execution != null) EndExecution("interrupt");
                if (ReferenceEquals(active, entry)) active = null;
                awaitingFrame = null;
                action = null;
                arrivals.Remove(entry.Id);
                core.EndActive();
                PublishDraft();
            }
        }
    }

    async Task ExecuteAsync(CommandCore.Command entry, ApplicationCore.Snapshot state, CancellationToken token)
    {
        var type = entry.Type;
        if (!OwnsFrame(entry.Stamp, state.NeedsFrame, state.RequireRecordedFrame))
        {
            Fault(entry, CommandCore.FaultReason.StaleFrame);
            return;
        }
        if (state.Action == ApplicationCore.Action.Review)
        {
            await ReviewAsync(entry, state, token);
            return;
        }
        if (state.Action == ApplicationCore.Action.CancelReview)
        {
            if (reviewedTarget != null) CancelReview();
            else Complete(entry, "review_cancelled");
            return;
        }
        if (reviewedTarget is Point target && !Permits(entry, target))
        {
            CancelReview();
            return;
        }
        if (dragging != null && type is "computer.click" or "computer.drag" || needsAbsoluteMove && entry.UsesPointerTarget)
        {
            Fault(entry, CommandCore.FaultReason.Execution, UICore.Failure("unsupported", type));
            return;
        }
        token.ThrowIfCancellationRequested();
        long started = Stopwatch.GetTimestamp();
        Result result;
        try { result = await perform(entry.Fields, entry.Stamp, token); }
        catch when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (Exception error)
        {
            Fault(entry, CommandCore.FaultReason.Execution, error switch
            {
                OperationCanceledException => null,
                InvalidDataException { Message: Unsupported } => UICore.Failure("unsupported", type),
                _ => error.Message
            });
            return;
        }
        double completedAt = Timestamp();
        long performed = Stopwatch.GetTimestamp();
        token.ThrowIfCancellationRequested();
        var outcome = activeResult ?? result;
        if (outcome.Status != "succeeded")
        {
            if (outcome.Status is not ("failed" or "skipped" or "interrupted") || string.IsNullOrEmpty(outcome.Code))
                throw new InvalidDataException("Invalid command result");
            if (outcome.Code == "stale_context") Fault(entry, CommandCore.FaultReason.StaleFrame);
            else if (outcome.Code == "too_many_canvases") Fault(entry, CommandCore.FaultReason.CanvasLimit);
            else if (reviewedTarget != null) CancelReview();
            else Complete(entry, outcome.Code, outcome.Status);
            return;
        }
        if (outcome.Code != null) throw new InvalidDataException("Unexpected success code");
        if (entry.SetsPointerTarget) needsAbsoluteMove = false;
        if (type == "computer.drag") { dragging = entry.Id; held[entry.Id] = null; }
        if (type == "computer.hold") held[entry.Id] = Modifier(entry.Fields);
        if (type == "computer.release") ClearHeld();
        if (state.ReleaseTarget) reviewedTarget = null;
        var decision = application.Dispatch("performed", new()
        {
            ["generation"] = state.Generation, ["operation"] = state.Operation, ["holding"] = held.Count != 0,
            ["routed"] = result.Routed, ["finished"] = result.Finish
        });
        if (decision.Ignored) return;
        if (decision.Execution == "awaitingFrame")
        {
            awaitingFrame = (completedAt, outcome.Output);
            if (StrictFrames) Fence();
            try { await nextFrame().WaitAsync(FrameTimeout, FrameClock, token); }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                Fault(entry, CommandCore.FaultReason.MissingFrame);
                return;
            }
            token.ThrowIfCancellationRequested();
        }
        long finished = Stopwatch.GetTimestamp();
        if (!Complete(entry, null, timestamp: completedAt, output: outcome.Output)) return;
        if (TimingSample != null && arrivals.TryGetValue(entry.Id, out var sample))
            TimingSample(state.Action, Stopwatch.GetElapsedTime(sample.Received, started).TotalMilliseconds,
                Stopwatch.GetElapsedTime(started, performed).TotalMilliseconds,
                Stopwatch.GetElapsedTime(performed, finished).TotalMilliseconds);
        if (timing && arrivals.TryGetValue(entry.Id, out var arrival)) Console.Error.WriteLine(JsonSerializer.Serialize(new {
            captureAgeMs = arrival.Age,
            queueMs = Stopwatch.GetElapsedTime(arrival.Received, started).TotalMilliseconds,
            performMs = Stopwatch.GetElapsedTime(started, performed).TotalMilliseconds,
            frameWaitMs = Stopwatch.GetElapsedTime(performed).TotalMilliseconds
        }));
        if ((FinishTask == null ? result.Finish : decision.FinishTask) && !Stopped)
        {
            if (FinishTask != null)
            {
                SkipPending("unsupported");
                FinishTask(state.Action == ApplicationCore.Action.Hangup, core.ReviewInterrupted);
                return;
            }
            Fail();
            done();
        }
    }

    static string? Modifier(JsonElement command) => Text(Property(command, "key"))?.ToLowerInvariant() switch
    {
        "ctrl" or "control" => "ctrl", "win" or "meta" => "cmd", "alt" => "option", "shift" => "shift",
        _ => null
    };

    void ClearHeld()
    {
        held.Clear();
        dragging = null;
    }

    /// Held keys, drags and the pointer target are no longer valid.
    void Release()
    {
        ClearHeld();
        needsAbsoluteMove = true;
        ReleaseInput?.Invoke();
    }

    void Fault(CommandCore.Command entry, CommandCore.FaultReason reason, string? message = null)
    {
        if (Stopped) return;
        var completed = awaitingFrame;
        if (!EndExecution("complete")) return;
        var fault = core.Fail(entry, reason, reviewedTarget != null, NowNtp());
        if (ReferenceEquals(active, entry)) active = null;
        Stopped = fault.EndsSession;
        if (fault.NeedsNewFrame) Fence();
        if (Stopped)
        {
            reviewedTarget = null;
            core.ClearReceipts();
        }
        try { if (fault.ReleaseInput) Release(); }
        finally
        {
            PublishPreviews();
            Receipt(entry, fault.Code, fault.Status, completed?.Timestamp, completed?.Output);
            foreach (var skipped in fault.Skipped) Receipt(skipped.Command, skipped.Code, skipped.Status);
        }
        if (Stopped) ReviewCancelled?.Invoke();
        else if (fault.NeedsNewFrame || fault.Notice != null) ActionFailed?.Invoke(fault.Notice ?? message, fault.NeedsNewFrame);
    }

    void Drain(string code, bool terminal, CommandCore.Command[]? dropped = null)
    {
        if (Stopped) return;
        var current = active;
        var completed = awaitingFrame;
        if (execution != null) EndExecution("interrupt");
        active = null;
        CommandCore.Command[] rest = [.. dropped ?? [], .. core.Drain(code)];
        bool review = reviewedTarget != null || current?.Type == "computer.confirm" ||
            rest.Any(entry => entry.Type == "computer.confirm") || code == "review_cancelled" || core.ReviewInterrupted;
        Stopped = terminal || review;
        if (review) code = "review_cancelled";
        Fence();
        reviewedTarget = null;
        if (Stopped || Paused) core.ClearReceipts();
        try { action?.Cancel(); }
        finally { Release(); }
        PublishPreviews();
        if (current != null) InterruptedReceipt(current, completed, code, review);
        foreach (var entry in rest)
        {
            if (code == "user_input") Skip(entry);
            else Receipt(entry, code, entry.Type == "computer.confirm" ? "interrupted" : "skipped");
        }
        if (review) ReviewCancelled?.Invoke();
    }

    void InterruptedReceipt(CommandCore.Command entry, (double Timestamp, object? Output)? completed, string code, bool review)
    {
        if (completed is { } result) Receipt(entry, null, timestamp: result.Timestamp, output: result.Output);
        else Receipt(entry, code, review || code == "user_input" ? "interrupted" : "skipped");
    }

    bool EndExecution(string op, string? status = null)
    {
        if (execution is not { } state) return false;
        execution = null;
        return !application.Dispatch(op, new()
        {
            ["generation"] = state.Generation, ["operation"] = state.Operation, ["status"] = status
        }).Ignored;
    }

    bool Complete(CommandCore.Command entry, string? code, string status = "skipped", double? timestamp = null,
        object? output = null)
    {
        if (!EndExecution("complete", code == null && !entry.Partial ? "succeeded" : status)) return false;
        if (ReferenceEquals(active, entry)) active = null;
        Receipt(entry, code, status, timestamp, output);
        return true;
    }

    void Receipt(CommandCore.Command entry, string? code, string status = "skipped", double? timestamp = null,
        object? output = null)
    {
        if (entry.Partial)
        {
            if (code == null) return;
            foreach (var skipped in core.InterruptTyping(entry.Id, status, code)) Receipt(skipped, code, status);
            return;
        }
        send(ApplicationCore.Result(entry.Id, code == null ? "succeeded" : status, code,
            code == null ? timestamp ?? Timestamp() : null, output, HeldModifiers));
    }

    void Skip(CommandCore.Command entry) => Receipt(entry, entry.SkipCode ?? "stale_context", entry.SkipStatus ?? "skipped");

    bool Permits(CommandCore.Command entry, Point target)
    {
        if (!frameIds.Contains(reviewedStamp) || Resolve(reviewedStamp) != reviewedSize ||
            Resolve(entry.Stamp) != reviewedSize || entry.Stamp <= reviewedStamp) return false;
        return CommandCore.ReviewPermits(entry, target, IsAtTarget?.Invoke(target) == true);
    }

    void CancelReview() => Drain("review_cancelled", true);

    async Task ReviewAsync(CommandCore.Command entry, ApplicationCore.Snapshot state, CancellationToken token)
    {
        ClearPreviews();
        if (core.TakeReviewCancellation() is { } cancel)
        {
            Receipt(cancel, CommandCore.ConfirmCancelValid(cancel) ? null : "unsupported");
            CancelReview();
            return;
        }
        if (core.HasStop || ConfirmAsync is not { } confirm || Resolve(entry.Stamp) is not Size size ||
            CommandCore.ConfirmRequest(entry, size, held.Count > 0) is not { } request)
        {
            CancelReview();
            return;
        }
        double milliseconds = request["ms"]!.GetValue<double>();
        double deadline = clock.Elapsed.TotalSeconds + milliseconds / 1000;
        bool approved;
        try
        {
            approved = await confirm(entry.Fields, token).WaitAsync(TimeSpan.FromMilliseconds(milliseconds), token);
        }
        catch (Exception) { approved = false; }
        if (token.IsCancellationRequested) return;
        var outcome = CommandCore.ReviewDecide(null, approved ? "approved" : "denied", deadline, clock.Elapsed.TotalSeconds);
        if (outcome != "approved" || !OwnsFrame(entry.Stamp, state.NeedsFrame, state.RequireRecordedFrame) ||
            Resolve(entry.Stamp) != size || Checking || !Permitted)
        {
            CancelReview();
            return;
        }
        var at = request["at"]!.AsArray();
        reviewedStamp = entry.Stamp;
        reviewedSize = size;
        reviewedTarget = new Point(at[0]!.GetValue<int>(), at[1]!.GetValue<int>());
        var stale = core.Approved(NowNtp());
        Complete(entry, null);
        foreach (var skipped in stale.Skipped) Receipt(skipped.Command, skipped.Code, skipped.Status);
        if (stale.EndsSession)
        {
            CancelReview();
            return;
        }
        ActionFailed?.Invoke(null, true);
    }

    void ClearPreviews()
    {
        core.ClearPreviews();
        PublishPreviews();
    }

    void PublishPreviews()
    {
        PublishDraft();
        var snapshot = core.Previews;
        var text = JsonSerializer.Serialize(snapshot);
        if (text == published) return;
        published = text;
        PreviewChanged?.Invoke(snapshot);
    }

    void PublishDraft()
    {
        var draft = core.Draft;
        var text = draft?.ToJsonString();
        if (text == drafted) return;
        drafted = text;
        DraftChanged?.Invoke(draft);
    }

    /// Wheel carry for one input session: the core's points become wheel delta with the user's
    /// lines per notch (`CommandCore.WheelDelta`), and the fraction of a delta each scroll leaves
    /// is added to the next one on the same axis. `settings` is fixed in dry runs.
    public sealed class Wheel(Func<(uint Lines, uint Columns)>? settings = null)
    {
        readonly Func<(uint Lines, uint Columns)> settings = settings ?? Settings;
        double right, up;

        /// One record per axis scrolled (`axis` x or y, `points`, `lines` per notch, wheel `delta`,
        /// `carry` before and after), for the client trace.
        public Action<object>? Traced { get; init; }

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
        static extern bool SystemParametersInfo(uint action, uint parameter, out uint value, uint update);

        /// The user's wheel lines per notch (`SPI_GETWHEELSCROLLLINES`) and columns per notch
        /// (`SPI_GETWHEELSCROLLCHARS`); the Windows default 3 elsewhere.
        public static (uint Lines, uint Columns) Settings()
        {
            if (!OperatingSystem.IsWindows()) return (3, 3);
            return (SystemParametersInfo(0x68, 0, out uint lines, 0) ? lines : 3,
                    SystemParametersInfo(0x6C, 0, out uint columns, 0) ? columns : 3);
        }

        /// Wheel delta (positive right, positive up) for a scroll of `dx`, `dy` points.
        public (long Right, long Up) Deltas(long dx, long dy)
        {
            var (lines, columns) = settings();
            var horizontal = CommandCore.WheelDelta(dx, columns, right);
            var vertical = CommandCore.WheelDelta(dy, lines, up);
            if (dx != 0) Traced?.Invoke(new { axis = "x", points = dx, lines = columns, delta = horizontal.Delta, carryBefore = right, carry = horizontal.Carry });
            if (dy != 0) Traced?.Invoke(new { axis = "y", points = dy, lines, delta = vertical.Delta, carryBefore = up, carry = vertical.Carry });
            (right, up) = (horizontal.Carry, vertical.Carry);
            return (horizontal.Delta, vertical.Delta);
        }
    }

    /// The Windows action format (`move`, `click`, `scroll scroll_x scroll_y`, `drag`, `hold keys`,
    /// `keypress chords`, `type`, `sleep ms`, `release`, `finish`) for `Pointer.Apply`, from the core's
    /// neutral action with frame pixels mapped onto a screen of `screen` pixels, after the core's
    /// held-input rules for the hold actions in `held` and a held mouse button (`dragging`).
    public static JsonElement Translate(JsonElement command, Point cursor, Size frame, Size screen,
                                        JsonArray? held = null, bool dragging = false, Wheel? wheel = null)
    {
        var parsed = CommandCore.Parse(JsonSerializer.SerializeToElement(new { op = "ready", command_id = "translate", command }))
            ?? throw new InvalidDataException(Unsupported);
        if (frame.Width < 1 || frame.Height < 1 || screen.Width < 1 || screen.Height < 1)
            throw new InvalidDataException("Invalid screen");
        bool inside = cursor.X >= 0 && cursor.X < screen.Width && cursor.Y >= 0 && cursor.Y < screen.Height;
        // The pixel's centre, not its corner: flooring the corner lost a pixel per relative move
        // when the scale is not whole (equivalence fixtures, seed 1).
        Point? origin = inside ? CommandCore.FramePixel(cursor, frame, screen) : null;
        JsonObject neutral;
        try
        {
            neutral = CommandCore.Settle(CommandCore.Action(parsed, origin, clock.Elapsed.TotalSeconds), held ?? [], dragging,
                                         parsed.Type == "computer.hotkey");
        }
        catch (InvalidDataException) { throw new InvalidDataException(Unsupported); }
        return JsonSerializer.SerializeToElement(Windows(neutral, cursor, origin, frame, screen, wheel));
    }

    /// Whether `Translate` handles the core action kind `kind` (`CommandCore.ActionKinds`).
    internal static bool Handles(string kind)
    {
        var sample = JsonNode.Parse("""{"x":0,"y":0,"button":"left","dx":0,"dy":1,"key":{"chords":[["a"]]},"text":"a","seconds":0}""")!
            .AsObject();
        sample["kind"] = kind;
        try { Windows(sample, new Point(0, 0), new Point(0, 0), new Size(1, 1), new Size(1, 1)); return true; }
        catch (InvalidDataException) { return false; }
    }

    /// The one switch over the core's closed action set; an unknown kind throws.
    /// `scroll_x`/`scroll_y` are wheel delta (positive right, positive down) from `wheel`; without
    /// one, nothing is carried between scrolls.
    internal static object Windows(JsonObject neutral, Point cursor, Point? origin, Size frame, Size screen, Wheel? wheel = null)
    {
        int Screen(long pixel, int from, int position, int pixels, int extent)
        {
            if (origin != null && pixel == from) return position;
            return CommandCore.ScreenPixel(pixel, pixels, extent);
        }
        static string[][] Chords(JsonNode? key) =>
            key?["chords"]?.AsArray().Select(chord => chord!.AsArray().Select(name => name!.GetValue<string>()).ToArray()).ToArray()
            ?? throw new InvalidDataException(Unsupported);
        object Scroll()
        {
            var (right, up) = (wheel ?? new Wheel()).Deltas(neutral["dx"]!.GetValue<long>(), neutral["dy"]!.GetValue<long>());
            return new { type = "scroll", x = cursor.X, y = cursor.Y, scroll_x = right, scroll_y = -up };
        }
        object Key(JsonNode? key) => key?["character"]?.GetValue<string>() is { } character
            ? new { type = "type", text = character, press = true }
            : new { type = "keypress", chords = Chords(key) };
        return neutral["kind"]!.GetValue<string>() switch
        {
            "move" => new
            {
                type = "move",
                x = Screen(neutral["x"]!.GetValue<long>(), origin?.X ?? -1, cursor.X, frame.Width, screen.Width),
                y = Screen(neutral["y"]!.GetValue<long>(), origin?.Y ?? -1, cursor.Y, frame.Height, screen.Height)
            },
            "click" => new { type = "click", x = cursor.X, y = cursor.Y, button = neutral["button"]!.GetValue<string>() },
            "drag" => new { type = "drag", button = neutral["button"]!.GetValue<string>() },
            "scroll" => Scroll(),
            "key" => Key(neutral["key"]),
            "text" => new { type = "type", text = neutral["text"]!.GetValue<string>() },
            // `core`: the hold action, which the host passes back to Settle while it holds the keys.
            "hold" => Chords(neutral["key"]) is [var chord] ? new { type = "hold", keys = chord, core = neutral }
                : throw new InvalidDataException(Unsupported),
            "release" => new { type = "release" },
            "wait" => new { type = "sleep", ms = neutral["seconds"]!.GetValue<double>() * 1000 },
            "finish" => new { type = "finish" },
            var kind => throw new InvalidDataException($"Unknown action kind {kind}")
        };
    }

    /// Milliseconds a `computer.sleep` or `computer.wait` asks for; `now` is the inspection clock in seconds.
    internal static double DelayMs(JsonElement command, double now)
    {
        var parsed = CommandCore.Parse(JsonSerializer.SerializeToElement(new { op = "ready", command_id = "delay", command }))
            ?? throw new InvalidDataException("Invalid delay");
        try
        {
            return CommandCore.Value(new() { ["op"] = "delay", ["command"] = parsed.Json, ["now"] = now })!.GetValue<double>() * 1000;
        }
        catch (InvalidDataException) { throw new InvalidDataException("Invalid delay"); }
    }

    internal static long? CaptureAgeMs(long stamp, long receivedUnixMs)
    {
        if (stamp < NtpEpochOffset) return null;
        var capturedUnixMs = stamp - NtpEpochOffset;
        return receivedUnixMs < capturedUnixMs ? null : receivedUnixMs - capturedUnixMs;
    }

    static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
