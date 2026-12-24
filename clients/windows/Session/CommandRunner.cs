using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommandAction = ApplicationCore.Action;

sealed class CommandRunner : IDisposable
{
    readonly SessionController session;
    readonly ISessionHost host;
    readonly Desktop.HeldInput held = new();
    // macOS `returnWhenIdle`: the system pointer goes back to the user this long after the last pointer action.
    ISessionTimer? idleReturn;
    // macOS `releaseTimeout`: input still held `CommandCore.HeldTimeout` (5 s) after the last command is
    // released and the queued commands are skipped (`interruptInput`); the session goes on.
    readonly ISessionTimer holdRelease;
    RealtimePointer? cursor;
    readonly DisplayPointer displayPointer = new();
    Point pointer;
    /// When the last pointer action ended (the idle return counts from it), for the trace.
    long lastPointerAction;
    Point? approvedPixel, approvedPosition;
    internal bool Reviewing { get; private set; }
    internal bool Occupied => Reviewing || held.Active;
    internal bool PointerBorrowed => cursor?.Borrowed == true;
    internal Point? ExpectedPosition => cursor?.ExpectedPosition;

    internal CommandRunner(SessionController session, ISessionHost host)
    {
        this.session = session;
        this.host = host;
        holdRelease = host.CreateTimer((int)CommandCore.HeldTimeout.TotalMilliseconds, ReleaseHeld);
    }

    void ReleaseHeld()
    {
        holdRelease.Stop();
        if (!session.Running || session.Stopping || !held.Active) return;
        session.Commands?.Takeover();
        ReleaseInput();
    }

    void ReturnPointer()
    {
        idleReturn?.Stop();
        if (cursor?.ReturnWhenIdle() is not { } decision) return;
        static int[]? At(Point? point) => point is { } p ? [p.X, p.Y] : null;
        RealtimeTrace.Shared?.Note("handback", new
        {
            outcome = decision.Moved ? "moved" : "skipped", reason = decision.Reason,
            sinceActionMs = Math.Round(Stopwatch.GetElapsedTime(lastPointerAction).TotalMilliseconds, 1),
            user = At(decision.User), position = At(decision.Position), expected = At(decision.Expected)
        });
    }

    RealtimePointer Pointer => cursor ??= new RealtimePointer(session.Bounds, session.DesktopBounds, held, !session.Settings.CompositeCursor,
        CursorTreatments.Named(session.Settings.LocalCursor))
    {
        CursorSpeed = Motion.Preset(session.Settings.MouseSpeed),
        TextEventMs = () => session.Settings.TextEventMs,
        Permitted = () => session.Live && session.Commands?.Permitted == true,
        UserInput = kind => session.PhysicalActivity(new(0, 0, kind, 0)),
        Wheel = new() { Traced = RealtimeTrace.Shared is { } trace ? record => trace.Note("wheel", record) : null }
    };

    // A precision touchpad may move the system cursor without a mouse device handle.
    // Compare OS positions even between model pointer lifetimes. While the model owns
    // the pointer its expected position includes its own moves and idle handback.
    Point? lastSystemPointer;
    internal void ResetPointerTracking() => lastSystemPointer = null;

    internal bool PointerMoved(Point current, Point? modelExpected)
    {
        var expected = modelExpected ?? lastSystemPointer;
        lastSystemPointer = current;
        if (expected is not Point previous || previous == current) return false;
        RealtimeTrace.Shared?.Note("pointer_moved", new
        {
            position = new[] { current.X, current.Y }, expected = new[] { previous.X, previous.Y }
        });
        return true;
    }

    internal void FollowPointer() => cursor?.FollowPosition();

    internal void ReleaseInput()
    {
        idleReturn?.Stop();
        var previous = cursor;
        cursor = null;
        lastSystemPointer = null;
        approvedPixel = approvedPosition = null;
        try { previous?.TakeOver(); }
        finally { held.Dispose(); }
    }

    internal void YieldInput(bool releaseKeys)
    {
        if (releaseKeys || !held.Active && session.Commands is not { Executing: true }) ReleaseInput();
        else
        {
            idleReturn?.Stop();
            cursor?.Yield(releaseKeys: false);
        }
    }

    internal void ResetDisplay() => displayPointer.Reset();

    internal bool IsAtTarget(Point target) => cursor is { RequiresAbsoluteMove: false } &&
        target == approvedPixel && cursor.ModelPosition == approvedPosition;

    internal void Preview(IReadOnlyList<CommandCore.Preview> items)
    {
        if (session.Pattern) return;
        host.Preview(items.Count == 0 || session.Stopping || session.Commands?.Paused == true ? null :
            session.Commands?.Marks(session.Frame, session.Bounds.Size) ?? []);
    }

    internal void Sketch(JsonObject? draft)
    {
        if (session.Pattern) return;
        bool idle = session.Stopping || session.Commands?.Paused == true;
        if (!session.HasFrame && draft != null)
            draft = new() { ["id"] = draft["id"]?.DeepClone(), ["fields"] = null };
        session.Annotations.Sketch(idle ? null : draft, session.Frame, session.Bounds.Size);
    }

    internal async Task<bool> Review(JsonElement command, CancellationToken token)
    {
        if (session.Pattern || Reviewing || held.Active || !session.Commands!.Permitted || !session.DisplayCurrent() ||
            !session.Inspection!.TryGetFrameSize(session.Commands!.ActionStamp, out var size)) return false;
        ReleaseInput();
        session.Annotations.Pause();
        var pair = command.GetProperty("at");
        var pixel = new Point((int)pair[0].GetDouble(), (int)pair[1].GetDouble());
        var move = JsonSerializer.SerializeToElement(new { type = "computer.move",
            x = new { absolute = pixel.X }, y = new { absolute = pixel.Y } });
        var action = NativeCommands.Translate(move, Point.Empty, size, session.Bounds.Size);
        var local = new Point(action.GetProperty("x").GetInt32(), action.GetProperty("y").GetInt32());
        bool Active() => session.Live && session.Commands.Permitted && !session.Commands.Checking && session.DisplayCurrent();
        bool CanApprove() => Active() &&
            session.Inspection!.TryGetFrameSize(session.Commands.ActionStamp, out var current) && size == current;
        void Approve()
        {
            Pointer.Apply(action);
            approvedPixel = pixel;
            approvedPosition = local;
        }
        Reviewing = true;
        try
        {
            return await host.ConfirmAsync(local, command.GetProperty("action").GetString(), command.GetProperty("ms").GetDouble(),
                Active, CanApprove, Approve, token);
        }
        finally { Reviewing = false; }
    }

    internal async Task<NativeCommands.Result> Perform(JsonElement command, long stamp, CancellationToken token)
    {
        holdRelease.Stop();
        try { return await PerformCommand(command, stamp, token); }
        finally { if (!session.Pattern && held.Active && session.Running && !session.Stopping) holdRelease.Start(); }
    }

    async Task<NativeCommands.Result> PerformCommand(JsonElement command, long stamp, CancellationToken token)
    {
        session.Cancellation.ThrowIfCancellationRequested();
        session.CheckState();
        session.Cancellation.ThrowIfCancellationRequested();
        token.ThrowIfCancellationRequested();
        var kind = command.GetProperty("type").GetString();
        var execution = session.Commands!.CurrentExecution;
        if (!session.Pattern) switch (execution.Action)
        {
            case CommandAction.Stop or CommandAction.Hangup: return new(Finish: true);
            case CommandAction.Release when cursor == null: held.Dispose(); return new();
            case CommandAction.Task:
                bool idle = session.History.ApplyTask(command);
                session.UpdateTasks();
                return new(Finish: idle);
            case CommandAction.Release or CommandAction.Inspect or CommandAction.Input: break;
            default: throw new InvalidDataException($"Unexpected command action {execution.Action}");
        }
        if (!session.HasFrame) return new("skipped", "stale_context");
        Size size = session.Frame;
        if (!session.Pattern && execution.Action != CommandAction.Release)
        {
            if (session.Inspection == null || !session.Inspection.TryGetFrameSize(stamp, out size)) return new("skipped", "stale_context");
            if (execution.Action == CommandAction.Inspect)
            {
                if (held.Active || command.EnumerateObject().Count() != 1)
                    throw new InvalidDataException(UICore.Failure("unsupported", kind));
                var detail = await session.Inspection.InspectAsync(stamp, token);
                return new(detail.Status, detail.Code);
            }
            // Like macOS: route the command remapped to ordinary video pixels (an inspect-frame thumbnail
            // point lands on the same ordinary-frame tile), so the strip uses one layout.
            if (session.Inspection.Layout is { } video &&
                await RouteDisplay(size == session.Frame ? command : session.Inspection.Remap(command, stamp), video, token) is { } routed)
                return routed with { Routed = true };
            if (session.Annotations.TryPerform(command, size, session.Bounds.Size, out var output, out var code, session.Commands.ActiveId))
                return new(code == null ? "succeeded" : "failed", code, output);
        }
        if (kind is "computer.sleep" or "computer.wait")
        {
            double delay = NativeCommands.DelayMs(command, Stopwatch.GetElapsedTime(session.Origin).TotalSeconds);
            await Task.Delay((int)Math.Ceiling(delay), token);
            return new();
        }
        if (!session.Pattern && kind == "computer.click" && cursor is { RequiresAbsoluteMove: false } aimed)
        {
            bool plain = !command.TryGetProperty("button", out var button) || button.ValueKind == JsonValueKind.Null ||
                button.ValueKind == JsonValueKind.String && button.GetString() == "left";
            double? age = stamp > 0 ? (RealtimeInspection.CaptureTime(Stopwatch.GetTimestamp()).Milliseconds - stamp) / 1000.0 : null;
            if (session.Annotations.Dismiss(aimed.ModelPosition, plain, age)) return new();
        }
        // Like macOS: annotations use the detail geometry, input the command remapped to ordinary video pixels.
        var action = session.Pattern ? NativeCommands.Translate(command, pointer, session.Frame, session.Frame)
                             : Pointer.Translate(size == session.Frame ? command : session.Inspection!.Remap(command, stamp), session.Frame);
        string? type = action.GetProperty("type").GetString();
        if (session.Pattern)
        {
            if (type == "move") pointer = new Point(action.GetProperty("x").GetInt32(), action.GetProperty("y").GetInt32());
            else if (type == "click")
            {
                var target = session.PatternBlue ? new Rectangle(145, 130, 125, 90) : new Rectangle(410, 295, 140, 85);
                if (!target.Contains(pointer)) throw new InvalidDataException("Missed target");
                if (session.PatternBlue) return new(Finish: true);
                session.PatternBlue = true;
                NativeVideo.RequestKeyFrame();
            }
            else throw new InvalidDataException("Unexpected pattern command");
        }
        else
        {
            var target = type == "move" ? new Point(action.GetProperty("x").GetInt32(), action.GetProperty("y").GetInt32())
                                        : Pointer.ModelPosition;
            host.ProtectControls(type, target, held.Dragging);
            // Like macOS: a pointer action keeps the system pointer; it goes back IdleReturn after the
            // last one (move, click, drag, scroll, release), not while a button is held.
            bool pointerAction = execution.ReturnPointer || execution.Action == CommandAction.Release;
            if (pointerAction) idleReturn?.Stop();
            await Pointer.ApplyAsync(action, token, session.Commands!.ActiveText);
            if (pointerAction && !held.Dragging && session.Live && session.PointerReturnMs > 0)
            {
                lastPointerAction = Stopwatch.GetTimestamp();
                idleReturn ??= host.CreateTimer((int)session.PointerReturnMs, ReturnPointer);
                idleReturn.Start();
            }
        }
        return new();
    }

    /// Composed frames: a move onto a thumbnail previews that display, a left click then switches to it
    /// (core `skydive_display_route`, the same rules as macOS `DisplayPointer`). Null means the command
    /// acts on the active display as usual.
    async Task<NativeCommands.Result?> RouteDisplay(JsonElement command, DisplayLayout video, CancellationToken token)
    {
        (DisplayPointer.Destination destination, int tile) route;
        try
        {
            Point? origin = displayPointer.Previewing ? displayPointer.PreviewPoint
                : cursor is { RequiresAbsoluteMove: false } model
                    ? CommandCore.FramePixel(model.ModelPosition, video.Active, session.Bounds.Size) : null;
            var intent = CommandCore.DisplayIntent(command, origin);
            route = displayPointer.Route(video, intent.Command, intent.X, intent.Y, intent.Absolute, held.Active);
        }
        catch (InvalidDataException)
        {
            displayPointer.Reset();
            throw;
        }
        switch (route.destination)
        {
            case DisplayPointer.Destination.Input:
                return null;
            case DisplayPointer.Destination.Preview:
                ReleaseInput();
                return new();
            case DisplayPointer.Destination.Select:
                await session.SwitchDisplay(route.tile, token);
                return new();
            default:
                displayPointer.Reset();
                throw new InvalidDataException(UICore.Failure("unsupported", command.GetProperty("type").GetString()));
        }
    }

    public void Dispose()
    {
        idleReturn?.Dispose();
        holdRelease.Dispose();
    }
}
