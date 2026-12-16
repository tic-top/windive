#if WINDOWS
using System.Runtime.InteropServices;
using System.Windows.Forms;
#endif

static class WindowCapturePolicy
{
    const uint ExcludeFromCapture = 0x11;

    /// Settings "Include OpenSkydive windows in realtime video" (macOS `includeUI`), read when a
    /// session starts: the control window, previews, confirmation and canvases are then captured.
    /// The pointer overlays keep their own rule (`RealtimePointer.Windows.cs`), as macOS keeps
    /// the cursor window rule apart.
    public static bool IncludeOwnWindows { get; set; }

    internal static bool ApplyToOwnedWindow(uint process, Func<uint, bool> apply, Func<uint?> read) =>
        process == Environment.ProcessId && apply(ExcludeFromCapture) && read() == ExcludeFromCapture;

#if WINDOWS
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(nint window, out uint process);

    [DllImport("user32.dll")]
    static extern bool SetWindowDisplayAffinity(nint window, uint affinity);

    [DllImport("user32.dll")]
    static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);

    public static bool Exclude(Form form)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) || form is null || form.IsDisposed ||
            form.Disposing || !form.TopLevel || !form.IsHandleCreated || form.InvokeRequired) return false;
        var window = form.Handle;
        return GetWindowThreadProcessId(window, out var process) != 0 &&
            ApplyToOwnedWindow(process, value => SetWindowDisplayAffinity(window, value),
                () => GetWindowDisplayAffinity(window, out var applied) ? applied : null);
    }

    /// `Exclude`, or with `IncludeOwnWindows` the default affinity, so the window is in the video.
    public static bool Share(Form form)
    {
        if (!IncludeOwnWindows) return Exclude(form);
        if (form is null || form.IsDisposed || form.Disposing || !form.IsHandleCreated || form.InvokeRequired) return false;
        var window = form.Handle;
        return SetWindowDisplayAffinity(window, 0) && GetWindowDisplayAffinity(window, out var applied) && applied == 0;
    }
#endif
}
