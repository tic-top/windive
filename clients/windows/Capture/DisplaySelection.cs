readonly record struct DisplaySource(string DeviceName, Rectangle Bounds, bool Primary);

sealed class DisplaySelection(bool pattern)
{
    readonly Screen[] screens = pattern ? [] : Screen.AllScreens.OrderByDescending(item => item.Primary)
        .ThenBy(item => item.DeviceName).ToArray();
    Screen display = Screen.PrimaryScreen!;
    /// Displays of the composed frame in thumbnail order (left, top, device name), empty for one display.
    Screen[] sources = [];
    public Rectangle DesktopBounds { get; private set; }
    public Rectangle Bounds { get; private set; }
    public string DeviceName => display.DeviceName;
    public double Refresh => DeviceProfile.Refresh(display.DeviceName) is > 1 and var refresh ? refresh : 60;
    public int Index => Array.IndexOf(screens, display);
    public int Followed => sources.Length > 1 ? screens.Length : 1;
    public DisplayLayout? Layout { get; private set; }
    public DisplaySource[] Available() => screens.Select(item => new DisplaySource(item.DeviceName, item.Bounds, item.Primary)).ToArray();

    public void Begin() => DesktopBounds = SystemInformation.VirtualScreen;

    public bool Current()
    {
        var current = Screen.AllScreens;
        return DesktopBounds == SystemInformation.VirtualScreen &&
            current.Any(item => item.DeviceName == display.DeviceName && item.Bounds == Bounds) &&
            sources.All(source => current.Any(item => item.DeviceName == source.DeviceName && item.Bounds == source.Bounds));
    }

    public int? Target(int tile)
    {
        if (tile < 0 || tile >= sources.Length) throw new InvalidDataException("Unknown display");
        var next = sources[tile];
        if (next.DeviceName == display.DeviceName) return null;
        int index = Array.FindIndex(screens, item => item.DeviceName == next.DeviceName && item.Bounds == next.Bounds);
        if (index < 0 || !Current()) throw new IOException("Display changed");
        return index;
    }

    public int? Pointed()
    {
        try
        {
            var position = Desktop.CursorPosition;
            int index = Array.FindIndex(screens, item => item.Bounds.Contains(position));
            return index < 0 ? null : index;
        }
        catch (IOException) { return null; }
    }

    public Size Select(int index, bool multiDisplay, string? choice)
    {
        display = screens[index];
        Bounds = display.Bounds;
        // Like macOS: thumbnails need two or more displays; sorted by left, top, then identity.
        sources = multiDisplay && screens.Length > 1
            ? screens.OrderBy(item => item.Bounds.Left).ThenBy(item => item.Bounds.Top)
                .ThenBy(item => item.DeviceName, StringComparer.Ordinal).ToArray()
            : [];
        if (!Current()) throw new IOException(UICore.Text("notice.screenChanged"));
        Layout = null;
        double scale = RealtimeInspection.DisplayScale(Bounds);
        if (sources.Length > 1)
        {
            var frame = RealtimeInspection.VideoSize(Bounds.Size, scale, DisplayCore.Strip, choice);
            Layout = new DisplayLayout(frame, sources.Select(item => item.Bounds).ToArray(),
                Array.FindIndex(sources, item => item.DeviceName == display.DeviceName));
            return frame;
        }
        return RealtimeInspection.VideoSize(Bounds.Size, scale, choice: choice);
    }
}
