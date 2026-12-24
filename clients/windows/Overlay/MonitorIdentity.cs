using System.Runtime.InteropServices;

static class MonitorIdentity
{
    const uint InterfaceName = 1, Active = 1;

    internal static string Of(string output)
    {
        for (uint index = 0; ; index++)
        {
            var monitor = new Monitor { Size = Marshal.SizeOf<Monitor>() };
            if (!EnumDisplayDevices(output, index, ref monitor, InterfaceName)) return output;
            if ((monitor.State & Active) != 0 && monitor.Id.Length > 0) return monitor.Id;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Monitor
    {
        internal int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Description;
        internal uint State;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Key;
    }

    [DllImport("user32.dll", EntryPoint = "EnumDisplayDevicesW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool EnumDisplayDevices(string output, uint index, ref Monitor monitor, uint flags);
}
