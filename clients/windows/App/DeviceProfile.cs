using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using Vortice.DXGI;

static class DeviceProfile
{
    static readonly Guid DeviceInterface = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    static extern nint CreateDCW(string driver, string device, nint output, nint mode);

    [DllImport("gdi32.dll")]
    static extern int GetDeviceCaps(nint dc, int index);

    [DllImport("gdi32.dll")]
    static extern bool DeleteDC(nint dc);

    internal static JsonObject Collect()
    {
        var version = Environment.OSVersion.Version;
        var current = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "UBR", null);
        var model = Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null);
        return new JsonObject
        {
            ["platform"] = "windows",
            ["os"] = new JsonObject
            {
                ["version"] = $"{version.Major}.{version.Minor}.{version.Build}",
                ["build"] = current is int revision ? $"{version.Build}.{revision}" : $"{version.Build}"
            },
            ["cpu"] = new JsonObject
            {
                ["arch"] = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
                ["cores"] = Environment.ProcessorCount,
                ["model"] = (model as string)?.Trim()
            },
            ["memoryBytes"] = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            ["gpus"] = Gpus(),
            ["displays"] = Displays()
        };
    }

    static JsonArray Gpus()
    {
        var gpus = new JsonArray();
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint index = 0; factory.EnumAdapters1(index, out var adapter).Success; index++)
            using (adapter)
            {
                var description = adapter.Description1;
                if ((description.Flags & AdapterFlags.Software) != 0) continue;
                string? driver = null;
                if (adapter.CheckInterfaceSupport(DeviceInterface, out long umd).Success)
                    driver = $"{(umd >> 48) & 0xFFFF}.{(umd >> 32) & 0xFFFF}.{(umd >> 16) & 0xFFFF}.{umd & 0xFFFF}";
                gpus.Add(new JsonObject { ["name"] = description.Description, ["driver"] = driver });
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"GPU list unavailable: {error.Message}");
        }
        return gpus;
    }

    internal static int Refresh(string display)
    {
        nint dc = CreateDCW("DISPLAY", display, 0, 0);
        if (dc == 0) return 0;
        int refresh = GetDeviceCaps(dc, 116);
        DeleteDC(dc);
        return refresh;
    }

    static JsonArray Displays()
    {
        var displays = new JsonArray();
        foreach (var screen in Screen.AllScreens.OrderByDescending(screen => screen.Primary))
        {
            int refresh = Refresh(screen.DeviceName);
            displays.Add(new JsonObject
            {
                ["width"] = screen.Bounds.Width, ["height"] = screen.Bounds.Height,
                ["refreshHz"] = refresh > 1 ? refresh : null, ["primary"] = screen.Primary
            });
        }
        return displays;
    }

    internal static JsonObject App()
    {
        var updates = new WindowsUpdates(new SignedWindowsFeed());
        return new JsonObject
        {
            ["version"] = AppUpdater.VersionLabel(updates),
            ["install"] = !updates.IsInstalled ? "development" : updates.IsPortable ? "portable" : "installed"
        };
    }

    internal static string?[] PrivateTerms(string? account) =>
    [
        Environment.UserName, Environment.UserDomainName, Environment.MachineName,
        Path.GetFileName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), account
    ];
}
