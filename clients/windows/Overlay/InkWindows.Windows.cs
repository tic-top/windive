using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;

sealed class DesktopInkWindows : IInkWindowSource
{
    const int ExtendedStyle = -20, TopmostStyle = 0x8, ClickThrough = 0x20, LayeredStyle = 0x80000;
    const int FrameBounds = 9, Cloaked = 14;
    const uint AlphaFlag = 2;

    delegate bool WindowVisitor(nint window, nint context);

    [StructLayout(LayoutKind.Sequential)]
    struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    static extern bool EnumWindows(WindowVisitor visit, nint context);
    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")]
    static extern bool IsIconic(nint window);
    [DllImport("user32.dll")]
    static extern bool GetWindowRect(nint window, out NativeRect rect);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")]
    static extern bool GetLayeredWindowAttributes(nint window, out uint key, out byte alpha, out uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassNameW(nint window, StringBuilder name, int capacity);
    [DllImport("dwmapi.dll")]
    static extern int DwmGetWindowAttribute(nint window, int attribute, out NativeRect value, int size);
    [DllImport("dwmapi.dll")]
    static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);

    readonly WindowVisitor visitor;
    readonly StringBuilder name = new(64);
    readonly uint own = (uint)Environment.ProcessId;
    List<InkWindow>? found;

    public DesktopInkWindows() => visitor = Visit;

    internal HashSet<nint>? Only { get; set; }

    public void Read(List<InkWindow> windows)
    {
        found = windows;
        EnumWindows(visitor, 0);
        found = null;
    }

    public bool Hit(int window, double x, double y) => true;

    bool Visit(nint window, nint context)
    {
        if (!IsWindowVisible(window) || IsIconic(window) || Only?.Contains(window) == false) return true;
        long style = GetWindowLongPtr(window, ExtendedStyle);
        bool topmost = (style & TopmostStyle) != 0;
        if ((style & ClickThrough) != 0) return true;
        if (topmost && GetWindowThreadProcessId(window, out uint process) != 0 && process == own) return true;
        if ((style & LayeredStyle) != 0 && GetLayeredWindowAttributes(window, out _, out byte alpha, out uint flags) &&
            (flags & AlphaFlag) != 0 && alpha == 0) return true;
        if (DwmGetWindowAttribute(window, Cloaked, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
        name.Clear();
        GetClassNameW(window, name, name.Capacity);
        if (name.Equals("Progman") || name.Equals("WorkerW")) return true;
        if (DwmGetWindowAttribute(window, FrameBounds, out NativeRect rect, Marshal.SizeOf<NativeRect>()) != 0 &&
            !GetWindowRect(window, out rect)) return true;
        if (rect.Right <= rect.Left || rect.Bottom <= rect.Top) return true;
        found!.Add(new InkWindow((ulong)window, RectangleF.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom), !topmost,
            !name.Equals("#32768")));
        return true;
    }
}
