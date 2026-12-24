using System.Diagnostics;
using System.Runtime.InteropServices;

sealed class PointerPassthrough : IDisposable
{
    const int ExtendedStyle = -20, Layered = 0x80000, Transparent = 0x20;
    const uint LayeredAlpha = 2;
    readonly System.Windows.Forms.Timer ending = new() { Interval = 50 };
    readonly List<Form> passing = [];
    long used;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    static extern int GetWindowLong(nint window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    static extern int SetWindowLong(nint window, int index, int value);

    [DllImport("user32.dll")]
    static extern bool SetLayeredWindowAttributes(nint window, uint key, byte alpha, uint flags);

    internal PointerPassthrough(Func<bool> pressed) => ending.Tick += (_, _) => End(pressed(), Stopwatch.GetTimestamp());

    internal bool Active => passing.Count > 0;

    internal void Begin(IEnumerable<Form?> windows, long now)
    {
        foreach (var window in windows)
        {
            if (window is not { IsDisposed: false, IsHandleCreated: true }) continue;
            Pass(window, true);
            if (!passing.Contains(window)) passing.Add(window);
        }
        used = now;
        ending.Start();
    }

    internal bool End(bool held, long now)
    {
        if (held) used = now;
        if (!ApplicationCore.ClearanceEnded(held, Stopwatch.GetElapsedTime(used, now).TotalMilliseconds)) return false;
        Restore();
        return true;
    }

    internal void Restore()
    {
        ending.Stop();
        foreach (var window in passing)
            if (window is { IsDisposed: false, IsHandleCreated: true }) Pass(window, false);
        passing.Clear();
    }

    static void Pass(Form window, bool on)
    {
        int style = GetWindowLong(window.Handle, ExtendedStyle);
        int next = on ? style | Layered | Transparent : style & ~Transparent;
        if (next == style) return;
        SetWindowLong(window.Handle, ExtendedStyle, next);
        if ((style & Layered) == 0) SetLayeredWindowAttributes(window.Handle, 0, 255, LayeredAlpha);
    }

    public void Dispose() => ending.Dispose();
}
