using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;

/// <summary>
/// Pointer motion through the shared core (core/src/motion.rs): one computer.move becomes
/// an event every 8 ms along an eased path, the last one exactly on the target. Same planner
/// and schedule as the macOS client; see core/MOTION-DIVERGENCES.md.
/// </summary>
internal static class Motion
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Plan
    {
        public double StartX, StartY, TargetX, TargetY;
        public ulong DurationNs;
        public double SentX, SentY;
        public byte Easing;
        public byte Done;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Step
    {
        public double X, Y;
        public long DeltaX, DeltaY;
        public byte Done;
    }

    public const ulong StepNs = 8_000_000;
    public const ulong ExactSleepNs = 2_500_000;

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int skydive_motion_preset([MarshalAs(UnmanagedType.LPUTF8Str)] string? name);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int skydive_motion_plan(double startX, double startY, double targetX, double targetY,
        double pointsPerUnit, int preset, [MarshalAs(UnmanagedType.U1)] bool hasSpeed, double speed,
        [MarshalAs(UnmanagedType.U1)] bool holding, [MarshalAs(UnmanagedType.U1)] bool local, out Plan motion);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void skydive_motion_step(ref Plan motion, ulong elapsedNs, out Step step);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    internal static extern ulong skydive_motion_wake(in Plan motion, ulong elapsedNs);

    // The curves alone, for the shared fixtures (core/tests/fixtures/motion).
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    internal static extern ulong skydive_motion_duration_ns(double distance, double rate,
        [MarshalAs(UnmanagedType.U1)] bool ordinary, [MarshalAs(UnmanagedType.U1)] bool local);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    internal static extern double skydive_motion_ease(double progress, int easing);

    /// <summary>0 deliberate, 1 balanced (default), 2 fast; unknown names fall back to balanced.</summary>
    public static int Preset(string? name)
    {
        int preset = skydive_motion_preset(name);
        return preset < 0 ? 1 : preset;
    }

    /// <summary>Preset at session start: SKYDIVE_CURSOR_SPEED (deliberate, balanced, fast).</summary>
    public static int Configured => Preset(Environment.GetEnvironmentVariable("SKYDIVE_CURSOR_SPEED"));

    /// <summary>Plans a move in pixels; pointsPerPixel turns the distance into desktop points.</summary>
    public static Plan Create(Point start, Point target, double pointsPerPixel, int preset, bool holding)
    {
        int result = skydive_motion_plan(start.X, start.Y, target.X, target.Y, pointsPerPixel, preset,
            false, 0, holding, true, out var motion);
        if (result != 0) throw new InvalidDataException("Invalid pointer motion");
        return motion;
    }

    public static ulong Wake(in Plan motion, ulong elapsedNs) => skydive_motion_wake(motion, elapsedNs);

    public static Step Advance(ref Plan motion, ulong elapsedNs)
    {
        skydive_motion_step(ref motion, elapsedNs, out var step);
        return step;
    }

    /// <summary>Monotonic nanoseconds and a sleep until a deadline on that clock.</summary>
    internal sealed record Clock(Func<ulong> Now, Func<ulong, CancellationToken, Task> Sleep)
    {
        public static Clock Live { get; } = new(LiveNow, LiveSleep);

        /// <summary>Jumps to each deadline at once, plus jitter(deadline) nanoseconds.</summary>
        public static Clock Virtual(Func<ulong, ulong>? jitter = null)
        {
            ulong now = 1_000_000_000;
            return new(() => now, (deadline, token) =>
            {
                token.ThrowIfCancellationRequested();
                now = Math.Max(now, deadline + (jitter?.Invoke(deadline) ?? 0));
                return Task.CompletedTask;
            });
        }

        static ulong LiveNow() => (ulong)(Stopwatch.GetTimestamp() * (1_000_000_000.0 / Stopwatch.Frequency));

        static async Task LiveSleep(ulong deadline, CancellationToken token)
        {
            ulong now = LiveNow();
            if (deadline <= now) return;
            // Off the UI thread; the continuation returns to it.
            await Task.Run(() => Wait(deadline - now), token);
        }

        static void Wait(ulong nanoseconds)
        {
#if WINDOWS
            // A high-resolution waitable timer keeps the 8 ms step (Task.Delay rounds to ~15.6 ms).
            nint timer = CreateWaitableTimerExW(0, null, 2, 0x1F0003);
            if (timer != 0)
            {
                try
                {
                    long due = -(long)Math.Max(1, nanoseconds / 100);
                    if (SetWaitableTimer(timer, ref due, 0, 0, 0, false) && WaitForSingleObject(timer, 0xFFFFFFFF) == 0)
                        return;
                }
                finally { CloseHandle(timer); }
            }
#endif
            Thread.Sleep(TimeSpan.FromTicks((long)Math.Ceiling(nanoseconds / 100.0)));
        }
    }

#if WINDOWS
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern nint CreateWaitableTimerExW(nint attributes, string? name, uint flags, uint access);

    [DllImport("kernel32.dll")]
    static extern bool SetWaitableTimer(nint timer, ref long due, int period, nint routine, nint argument, bool resume);

    [DllImport("kernel32.dll")]
    static extern uint WaitForSingleObject(nint handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(nint handle);
#endif
}
