using System.Drawing;
using System.Text.Json;

readonly record struct PointerDisplay
{
    public Rectangle Bounds { get; }
    public Rectangle VirtualDesktop { get; }

    public PointerDisplay(Rectangle bounds, Rectangle virtualDesktop)
    {
        static bool Valid(Rectangle area) =>
            area.Width is > 0 and <= 65536 && area.Height is > 0 and <= 65536 &&
            (long)area.Left + area.Width <= int.MaxValue && (long)area.Top + area.Height <= int.MaxValue;
        if (!Valid(bounds) || !Valid(virtualDesktop) || !virtualDesktop.Contains(bounds))
            throw new ArgumentOutOfRangeException(nameof(bounds));
        Bounds = bounds;
        VirtualDesktop = virtualDesktop;
    }

    public Point Global(Point local)
    {
        if (!new Rectangle(Point.Empty, Bounds.Size).Contains(local))
            throw new InvalidDataException("Pointer outside selected display");
        return local + (Size)Bounds.Location;
    }

    public Point Normalize(Point global)
    {
        if (!VirtualDesktop.Contains(global)) throw new InvalidDataException("Pointer outside desktop");
        static int Axis(int pixel, int extent) =>
            (int)(((long)pixel * 65536 + Math.Max(32768, extent - 1)) / extent);
        return new Point(Axis(global.X - VirtualDesktop.Left, VirtualDesktop.Width),
                         Axis(global.Y - VirtualDesktop.Top, VirtualDesktop.Height));
    }
}

sealed partial class RealtimePointer : IDisposable
{
    internal interface IHost
    {
        bool DisplayCurrent { get; }
        ApplicationCore.ControlKind? PhysicalInput();
        Point Position { get; }
        bool Dragging { get; }
        /// <summary>The core hold actions whose keys are held (`CommandCore.Settle`).</summary>
        System.Text.Json.Nodes.JsonArray Held => [];
        /// <summary>Desktop points per physical pixel on this display (96 / DPI).</summary>
        double PointsPerPixel { get; }
        /// <summary>
        /// Moves the system pointer; `handover` when it is not the model's motion but the pointer
        /// changing hands: back to the user, or to the model's position for a click, scroll or drag.
        /// </summary>
        void Move(Point expected, Point target, bool handover);
        Task<KeyboardProtection.Focus> KeyboardFocus(CancellationToken token);
        nint ForegroundWindow { get; }
        bool StartOpensSearch(nint from, nint to);
        Stroke.Play[] Perform(JsonElement action);
        void Lift();
        void Release(bool keys);
        void Travel(Point from, Point target, double seconds) { }
        void Present(Point? model, Point? user, double degrees);
    }

    readonly PointerDisplay display;
    readonly IHost host;
    readonly CursorTreatment treatment;
    bool Shares => treatment == CursorTreatment.System && degrees == 0;
    Point? borrowedFrom;
    internal bool Borrowed => borrowedFrom != null;
    bool stopped, located, cleanupPending;
    long generation;
    double degrees;

    public Point ModelPosition { get; private set; }
    public Point ExpectedPosition { get; private set; }
    public bool Dragging => host.Dragging;
    public bool RequiresAbsoluteMove => !located;
    /// <summary>Cursor speed preset at session start (0 deliberate, 1 balanced, 2 fast).</summary>
    public int CursorSpeed { get; init; } = Motion.Preset(null);
    internal Func<double> TextEventMs { get; init; } = () => 0.25;
    internal Motion.Clock Clock { get; init; } = Motion.Clock.Live;
    internal Func<bool>? Permitted { get; init; }
    internal Action<ApplicationCore.ControlKind>? UserInput { get; init; }
    /// <summary>Scroll carry and wheel settings for this session's scrolls.</summary>
    internal NativeCommands.Wheel Wheel { get; init; } = new();

    internal RealtimePointer(PointerDisplay display, IHost host, CursorTreatment treatment = CursorTreatment.Skydive)
    {
        this.treatment = treatment;
        this.display = display;
        this.host = host;
        if (!host.DisplayCurrent) throw new IOException("Display changed");
        ExpectedPosition = host.Position;
        if (!display.VirtualDesktop.Contains(ExpectedPosition)) throw new IOException("Cursor outside desktop");
        located = display.Bounds.Contains(ExpectedPosition);
        if (located) ModelPosition = ExpectedPosition - (Size)display.Bounds.Location;
    }

    public JsonElement Translate(JsonElement command, Size frame)
    {
        ObjectDisposedException.ThrowIf(stopped, this);
        try { return TranslateCore(command, frame); }
        catch (InvalidDataException) { Refuse(); throw; }
    }

    JsonElement TranslateCore(JsonElement command, Size frame)
    {
        var type = command.GetProperty("type").GetString();
        static bool Absolute(JsonElement command, string key) =>
            command.TryGetProperty(key, out var axis) && axis.ValueKind == JsonValueKind.Object &&
            axis.TryGetProperty("absolute", out _);
        if (!located && type == "computer.move" && (!Absolute(command, "x") || !Absolute(command, "y")))
            throw new InvalidDataException("First move on another display requires two absolute axes");
        if (!located && type is "computer.click" or "computer.drag" or "computer.scroll" or "computer.angle")
            throw new InvalidDataException("Move to the selected display first");
        var action = type == "computer.angle"
            ? JsonSerializer.SerializeToElement(new { type = "angle", degrees = command.GetProperty("degrees") })
            : NativeCommands.Translate(command, ModelPosition, frame, display.Bounds.Size, host.Held, host.Dragging, Wheel);
        if (type is not ("computer.move" or "computer.drag" or "computer.click" or "computer.scroll" or "computer.angle"))
            return action;
        var fields = action.EnumerateObject().ToDictionary(property => property.Name, property => property.Value);
        fields["pointerGeneration"] = JsonSerializer.SerializeToElement(generation);
        return JsonSerializer.SerializeToElement(fields);
    }

    public bool IsAtTarget(Point pixel, Size frame)
    {
        if (stopped || !located || !host.DisplayCurrent || host.Position != ExpectedPosition ||
            frame.Width <= 0 || frame.Height <= 0 || !new Rectangle(Point.Empty, frame).Contains(pixel)) return false;
        return ModelPosition.X == CommandCore.ScreenPixel(pixel.X, frame.Width, display.Bounds.Width) &&
               ModelPosition.Y == CommandCore.ScreenPixel(pixel.Y, frame.Height, display.Bounds.Height);
    }

    /// <summary>
    /// Like <see cref="Apply"/>, but a move from a located pointer travels along the core's
    /// planned path: every step re-checks takeover and cancellation, moves the system pointer
    /// while dragging, and moves the model arrow otherwise. Fast, zero-distance and unlocated
    /// moves stay a single jump.
    /// </summary>
    public async Task ApplyAsync(JsonElement action, CancellationToken token, KeyboardProtection.TextWindow? text = null)
    {
        ObjectDisposedException.ThrowIf(stopped, this);
        if (action.GetProperty("type").GetString() is "hold" or "keypress" or "type")
        {
            await ApplyKeyboardAsync(action, token, text);
            return;
        }
        if (action.GetProperty("type").GetString() != "move" || !located || cleanupPending ||
            action.TryGetProperty("pointerGeneration", out var stamp) && stamp.GetInt64() != generation)
        {
            await PlayAsync(Start(action), token);
            return;
        }
        var target = new Point(action.GetProperty("x").GetInt32(), action.GetProperty("y").GetInt32());
        display.Global(target);
        var plan = Motion.Create(ModelPosition, target, host.PointsPerPixel, CursorSpeed, Dragging);
        if (plan.DurationNs == 0)
        {
            Start(action);
            return;
        }
        var revision = generation;
        try
        {
            CheckPosition();
            CheckReady();
            Borrow();
            if (!Dragging) host.Travel(display.Global(ModelPosition), display.Global(target), plan.DurationNs / 1e9);
            ulong began = Clock.Now(), elapsed = 0;
            while (true)
            {
                await Clock.Sleep(began + Motion.Wake(plan, elapsed), token);
                token.ThrowIfCancellationRequested();
                if (stopped || generation != revision) throw new OperationCanceledException("Pointer control changed");
                CheckPosition();
                CheckReady();
                elapsed = Clock.Now() - began;
                var step = Motion.Advance(ref plan, elapsed);
                var local = step.Done != 0 ? target : new Point(
                    (int)Math.Round(step.X, MidpointRounding.AwayFromZero), (int)Math.Round(step.Y, MidpointRounding.AwayFromZero));
                var global = display.Global(local);
                MoveSystem(global);
                ModelPosition = local;
                host.Present(global, borrowedFrom, degrees);
                if (step.Done != 0) break;
            }
            generation++;
        }
        catch (InvalidDataException) { Refuse(); throw; }
        catch
        {
            TakeOver();
            throw;
        }
    }

    async Task ApplyKeyboardAsync(JsonElement action, CancellationToken token, KeyboardProtection.TextWindow? text)
    {
        var earlier = text?.Target;
        if (cleanupPending) throw new IOException("Previous pointer release is still pending");
        var revision = generation;
        void Validate()
        {
            token.ThrowIfCancellationRequested();
            FollowUser();
            if (stopped || generation != revision) throw new OperationCanceledException("Keyboard control changed");
            CheckReady();
        }
        try
        {
            var pieces = KeyboardProtection.Pieces(action);
            var target = earlier ?? new KeyboardProtection.InputTarget();
            bool typing = action.GetProperty("type").GetString() == "type";
            for (int index = 0; index < pieces.Length; index++)
            {
                Validate();
                if (index == 0 && earlier == null || !typing) target = new(host.ForegroundWindow);
                var focus = await host.KeyboardFocus(token);
                Validate();
                KeyboardProtection.Validate(focus);
                var window = host.ForegroundWindow;
                target.Validate(window, host.StartOpensSearch);
                foreach (var part in pieces[index])
                {
                    Validate();
                    if (typing && host.ForegroundWindow != window)
                    {
                        window = host.ForegroundWindow;
                        target.Validate(window, host.StartOpensSearch);
                    }
                    await StrikeAsync(host.Perform(part), token);
                }
            }
            if (text != null) text.Target = target;
        }
        catch (InvalidDataException) { Refuse(); throw; }
        catch
        {
            TakeOver();
            throw;
        }
    }

    async Task PlayAsync(Stroke.Play[] strokes, CancellationToken token)
    {
        if (strokes.Length == 0) return;
        try { await StrikeAsync(strokes, token); }
        catch
        {
            TakeOver();
            throw;
        }
    }

    async Task StrikeAsync(Stroke.Play[] strokes, CancellationToken token)
    {
        var revision = generation;
        double delay = TextEventMs();
        foreach (var stroke in strokes)
        {
            for (int index = 0; Stroke.At(stroke.Kind, stroke.Press.Length, index, delay) is { } step; index++)
            {
                if (step.Down) stroke.Press[step.Key]();
                else host.Lift();
                if (step.WaitNs > 0) await Clock.Sleep(Clock.Now() + step.WaitNs, token);
                token.ThrowIfCancellationRequested();
                if (stopped || generation != revision) throw new OperationCanceledException("Input control changed");
            }
        }
    }

    public void Apply(JsonElement action)
    {
        if (action.GetProperty("type").GetString() is "click" or "double_click" or "keypress" or "type")
            throw new InvalidOperationException("Held input needs ApplyAsync");
        Start(action);
    }

    Stroke.Play[] Start(JsonElement action)
    {
        ObjectDisposedException.ThrowIf(stopped, this);
        if (action.TryGetProperty("pointerGeneration", out var stamp) && stamp.GetInt64() != generation)
            throw new OperationCanceledException("Pointer action predates takeover");
        if (cleanupPending)
        {
            if (action.GetProperty("type").GetString() == "release") { TakeOver(); return []; }
            throw new IOException("Previous pointer release is still pending");
        }
        try
        {
            var type = action.GetProperty("type").GetString();
            if (type == "finish") { Dispose(); return []; }
            if (type == "release")
            {
                // The pointer goes back after the idle period (ReturnWhenIdle), as on macOS.
                host.Release(keys: true);
                if (located)
                {
                    CheckPosition();
                    host.Present(display.Global(ModelPosition), borrowedFrom, degrees);
                }
                return [];
            }
            CheckPosition();
            CheckReady();
            if (type == "move")
            {
                var local = new Point(action.GetProperty("x").GetInt32(), action.GetProperty("y").GetInt32());
                var global = display.Global(local);
                Borrow();
                MoveSystem(global);
                ModelPosition = local;
                located = true;
                generation++;
                host.Present(global, borrowedFrom, degrees);
                return [];
            }
            if (type is "wait" or "sleep") return [];
            if (!located) throw new InvalidDataException("Move to the selected display first");
            var target = display.Global(ModelPosition);
            if (type == "angle")
            {
                var angle = action.GetProperty("degrees").GetDouble();
                if (!double.IsFinite(angle) || Math.Abs(angle) > 360) throw new InvalidDataException("Invalid cursor angle");
                degrees = angle;
                if (Shares) borrowedFrom = null;
                else if (treatment == CursorTreatment.System) Borrow();
                host.Present(target, borrowedFrom, degrees);
                return [];
            }
            if (type is not ("click" or "double_click" or "drag" or "scroll") || Dragging)
                throw new InvalidDataException("Invalid pointer action or drag already in progress");
            if (type != "scroll")
                Desktop.Button(action.TryGetProperty("button", out var button) ? button.GetString() : "left");
            if (type != "drag" && (action.GetProperty("x").GetInt32() != ModelPosition.X ||
                                   action.GetProperty("y").GetInt32() != ModelPosition.Y))
                throw new InvalidDataException("Stale pointer target");
            var revision = generation;
            Borrow();
            host.Present(target, borrowedFrom, degrees);
            if (generation != revision) throw new OperationCanceledException("Pointer control changed");
            CheckReady();
            MoveSystem(target, handover: true);
            CheckPosition();
            CheckReady();
            return host.Perform(action);
        }
        catch (InvalidDataException) { Refuse(); throw; }
        catch
        {
            TakeOver();
            throw;
        }
    }

    /// A refused command (invalid for the current state, not a change of control): like
    /// macOS `RealtimeInput.reset()`, held input is released and the pointer returned, but
    /// the model pointer stays where it was, so a relative move still continues from it.
    void Refuse()
    {
        if (stopped) return;
        var (wasLocated, model, angle) = (located, ModelPosition, degrees);
        TakeOver();
        if (!wasLocated || cleanupPending || !host.DisplayCurrent) return;
        located = true;
        ModelPosition = model;
        degrees = angle;
        host.Present(display.Global(model), borrowedFrom, degrees);
    }

    void CheckReady()
    {
        if (Permitted?.Invoke() == false) throw new OperationCanceledException("Control changed");
        if (host.PhysicalInput() is not { } kind) return;
        UserInput?.Invoke(kind);
        throw new OperationCanceledException("User is controlling the desktop");
    }

    void CheckPosition()
    {
        if (!host.DisplayCurrent) throw new IOException("Display changed");
        if (host.Position == ExpectedPosition) return;
        UserInput?.Invoke(ApplicationCore.ControlKind.Move);
        throw new OperationCanceledException("User moved the pointer");
    }

    void FollowUser()
    {
        if (!host.DisplayCurrent) throw new IOException("Display changed");
        if (host.Position == ExpectedPosition) return;
        UserInput?.Invoke(ApplicationCore.ControlKind.Move);
        FollowPosition();
    }

    internal void FollowPosition()
    {
        if (!stopped && host.Position != ExpectedPosition) Yield(releaseKeys: false);
    }

    void MoveSystem(Point target, bool handover = false)
    {
        if (target == ExpectedPosition) return;
        try { host.Move(ExpectedPosition, target, handover); }
        catch (OperationCanceledException)
        {
            CheckPosition();
            throw;
        }
        ExpectedPosition = target;
    }

    /// <summary>
    /// Like macOS, the agent drives the system pointer itself, so moves hover: from its first
    /// pointer action the system pointer is the agent's, the user's position is kept and shown
    /// as the user arrow, until <see cref="ReturnWhenIdle"/> or a takeover.
    /// </summary>
    void Borrow()
    {
        if (!Shares) borrowedFrom ??= ExpectedPosition;
    }

    /// <summary>What <see cref="ReturnWhenIdle"/> decided, for the client trace (`moved` or `skipped`
    /// with a reason); `Position` is the system pointer then, `Expected` where the agent left it.</summary>
    internal readonly record struct Handback(bool Moved, string? Reason, Point? User, Point? Position, Point Expected);

    public Handback ReturnWhenIdle()
    {
        Handback Skip(string reason, Point? user = null, Point? position = null) =>
            new(false, reason, user, position, ExpectedPosition);
        if (stopped) return Skip("stopped");
        if (cleanupPending) return Skip("cleanup_pending");
        if (Dragging) return Skip("dragging");
        if (borrowedFrom is not Point user) return Skip("not_borrowed");
        borrowedFrom = null;
        var expected = ExpectedPosition;
        Point? position = null;
        Handback decision;
        try
        {
            bool same = host.DisplayCurrent && display.VirtualDesktop.Contains(user);
            if (same) position = host.Position;
            switch (ApplicationCore.Handback(true, same, position is Point current && display.Bounds.Contains(current)))
            {
                case 0:
                    ExpectedPosition = position!.Value;
                    MoveSystem(user, handover: true);
                    decision = new(true, null, user, position, expected);
                    break;
                case 1: decision = Skip("not_borrowed"); break;
                case 2: decision = Skip("display_changed", user); break;
                case 3: decision = Skip("outside_display", user, position); break;
                default: throw new InvalidDataException("Unknown handback action");
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or InvalidDataException)
        {
            decision = new(false, "move_failed: " + error.Message, user, position, expected);
        }
        if (located && host.DisplayCurrent) host.Present(display.Global(ModelPosition), null, degrees);
        return decision;
    }

    void ReturnPointer()
    {
        if (borrowedFrom is not Point user) return;
        borrowedFrom = null;
        if (Dragging) throw new IOException("Cannot return pointer during drag");
        if (ApplicationCore.Handback(true, display.VirtualDesktop.Contains(user), display.Bounds.Contains(ExpectedPosition)) != 0) return;
        if (user == ExpectedPosition) return;
        try
        {
            host.Move(ExpectedPosition, user, handover: true);
            ExpectedPosition = user;
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or InvalidDataException) { }
    }

    public void TakeOver()
    {
        if (stopped) return;
        generation++;
        LetGo(releaseKeys: true);
    }

    public void Yield(bool releaseKeys)
    {
        if (!stopped) LetGo(releaseKeys);
    }

    void LetGo(bool releaseKeys)
    {
        cleanupPending = true;
        located = false;
        ModelPosition = Point.Empty;
        degrees = 0;
        try
        {
            host.Release(releaseKeys);
            cleanupPending = false;
            if (!host.DisplayCurrent)
            {
                borrowedFrom = null;
                return;
            }
            ExpectedPosition = host.Position;
            ReturnPointer();
        }
        finally { host.Present(null, null, degrees); }
    }

    public void Dispose()
    {
        TakeOver();
        stopped = true;
    }
}
