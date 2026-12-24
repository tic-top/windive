using System.Runtime.InteropServices;

enum CursorTreatment : uint { System, Black, Cua, ClickEffects, Skydive }

static class CursorTreatments
{
    public static CursorTreatment Named(string? name)
    {
        var treatment = (CursorTreatment)skydive_cursor_treatment(name);
        return Enum.IsDefined(treatment) ? treatment : throw new InvalidDataException("Unknown cursor treatment");
    }

    public static (double X, double Y)[] Dart()
    {
        var values = new double[8];
        uint count = skydive_cursor_dart(values, (uint)values.Length);
        return [.. Enumerable.Range(0, (int)count).Select(index => (values[index * 2], values[index * 2 + 1]))];
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern uint skydive_cursor_treatment([MarshalAs(UnmanagedType.LPUTF8Str)] string? name);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern uint skydive_cursor_dart([Out] double[] values, uint capacity);
}

sealed class CursorEffects : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Mark
    {
        public double FromX, FromY, ToX, ToY, Width, Radius, Opacity, Tint;
    }

    internal static readonly (double Red, double Green, double Blue) Blue = (0.04, 0.52, 1);
    const uint Limit = 128;
    readonly Mark[] marks = new Mark[Limit];
    nint handle;

    public CursorEffects(double x, double y)
    {
        handle = skydive_cursor_effects_create(x, y);
        if (handle == 0) throw new ArgumentOutOfRangeException(nameof(x));
    }

    public bool Event(bool pressed, double x, double y, double now, bool reduced) =>
        skydive_cursor_effects_event(handle, pressed, x, y, now, reduced);

    public ArraySegment<Mark> At(double now, double scale) =>
        new(marks, 0, (int)skydive_cursor_effects_marks(handle, now, scale, marks, Limit));

    public void Dispose()
    {
        skydive_cursor_effects_destroy(handle);
        handle = 0;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern nint skydive_cursor_effects_create(double x, double y);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_cursor_effects_destroy(nint handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    static extern bool skydive_cursor_effects_event(nint handle, [MarshalAs(UnmanagedType.I1)] bool pressed, double x, double y,
        double now, [MarshalAs(UnmanagedType.I1)] bool reduced);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern uint skydive_cursor_effects_marks(nint handle, double now, double scale, [Out] Mark[] marks, uint capacity);
}
