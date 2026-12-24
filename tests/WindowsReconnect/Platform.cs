using System.Text.Json.Nodes;

readonly record struct DisplaySource(string DeviceName, Rectangle Bounds, bool Primary);

sealed class DisplaySelection(bool pattern)
{
    internal static int Count = 1;
    internal static int? Pointer;
    internal static int Shown;
    internal static bool Changed;
    internal static double RefreshRate = 60;
    public Rectangle DesktopBounds { get; } = new(0, 0, 640, 480);
    public Rectangle Bounds { get; private set; }
    public int Index => Shown;
    public int Followed => Count;
    public string? DeviceName => pattern ? null : "synthetic";
    public DisplayLayout? Layout => null;
    public double Refresh => RefreshRate;
    public DisplaySource[] Available() => [];
    public void Begin() { }
    public bool Current() => !Changed;
    public int? Target(int tile) => tile;
    public int? Pointed() => Pointer;
    public Size Select(int index, bool multiDisplay, string? choice)
    {
        Shown = index;
        Bounds = DesktopBounds;
        return Bounds.Size;
    }
}

sealed record CodexCLIExecutableLocator(string Application, string Executable)
{
    public static CodexCLIExecutableLocator Locate() => throw new InvalidOperationException(UICore.Text("notice.loginHelperMissing"));
}

static class DeviceProfile
{
    internal static JsonObject Collect() => [];
    internal static JsonObject App() => [];
    internal static string?[] PrivateTerms(string? account) => [account];
}

sealed partial class RealtimePointer
{
    public RealtimePointer(Rectangle bounds, Rectangle virtualDesktop, Desktop.HeldInput held, bool showModel = true,
        CursorTreatment treatment = CursorTreatment.Skydive)
        : this(new PointerDisplay(bounds, virtualDesktop), new FakePointer(held), treatment) { }
}

sealed class FakePointer(Desktop.HeldInput held) : RealtimePointer.IHost
{
    internal static Point Cursor;
    public bool DisplayCurrent => true;
    public ApplicationCore.ControlKind? PhysicalInput() => null;
    public Point Position => Cursor;
    public bool Dragging => held.Dragging;
    public JsonArray Held => held.Held;
    public double PointsPerPixel => 1;

    public void Move(Point expected, Point target, bool handover)
    {
        if (Cursor != expected) throw new OperationCanceledException("Pointer moved");
        Cursor = target;
    }

    public Task<KeyboardProtection.Focus> KeyboardFocus(CancellationToken token) =>
        Task.FromResult(KeyboardProtection.Focus.Ordinary);
    public nint ForegroundWindow => 1;
    public bool StartOpensSearch(nint from, nint to) => false;
    public Stroke.Play[] Perform(System.Text.Json.JsonElement action) => held.Strokes(action);
    public void Lift() => held.Lift();

    public void Release(bool keys)
    {
        if (keys) held.Dispose();
        else held.ReleaseMouse();
    }

    public void Present(Point? model, Point? user, double degrees) { }
}

internal static partial class NativeVideo
{
    internal static Func<Func<byte[], long, byte[]?, bool>, CancellationToken, Task>? Feed;
    public static Task RunAsync(RealtimeInspection inspection, bool pattern, Func<bool> blue,
        Func<byte[], long, byte[]?, bool> tryPush, CancellationToken token, Action<double>? encoded = null)
    {
        if (Feed == null) throw new PlatformNotSupportedException();
        inspection.Start((_, _, _) => true, _ => throw new InvalidOperationException("Unexpected capture"), token);
        return Feed(tryPush, token);
    }
}

static class NativeSound
{
    internal static void Play(ApplicationCore.VoiceSound sound) => throw new PlatformNotSupportedException();
}
