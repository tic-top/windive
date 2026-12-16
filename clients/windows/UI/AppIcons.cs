static class AppIcons
{
    static readonly string AssemblyPath = typeof(AppIcons).Assembly.Location;
    public static Icon Window { get; } = Icon.ExtractIcon(AssemblyPath, 0, smallIcon: false) ?? SystemIcons.Application;
    public static Icon Tray { get; } = Icon.ExtractIcon(AssemblyPath, 0, smallIcon: true) ?? Window;
}
