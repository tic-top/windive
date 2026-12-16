using System.Diagnostics;
using System.Drawing.Imaging;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

sealed class Duplication : IDisposable
{
    readonly ID3D11Device device;
    readonly ID3D11DeviceContext context;
    readonly IDXGIOutputDuplication stream;
    ID3D11Texture2D? staging;
    long previous;
    int acquired, timeouts, noPresentation, repeated, beforeAction;
    public List<double> Intervals { get; } = [];
    public List<double> Readbacks { get; } = [];

    public Duplication()
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint adapterIndex = 0; factory.EnumAdapters1(adapterIndex, out var adapter).Success; adapterIndex++)
        using (adapter)
        {
            for (uint index = 0; adapter.EnumOutputs(index, out var output).Success; index++)
            using (output)
            {
                if (output.Description.DeviceName != Screen.PrimaryScreen!.DeviceName) continue;
                if (output.Description.Rotation != ModeRotation.Identity)
                    throw new IOException("Use GDI for rotated displays");
                using var monitor = output.QueryInterface<IDXGIOutput1>();
                D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                    new[] { FeatureLevel.Level_11_0, FeatureLevel.Level_10_0 }, out device, out context).CheckError();
                try { stream = monitor.DuplicateOutput(device); }
                catch { context.Dispose(); device.Dispose(); throw; }
                return;
            }
        }
        throw new IOException("DXGI could not locate the primary monitor");
    }

    public bool Read(Bitmap target, Size source, Desktop.FastCapture? surface, long after)
    {
        var result = stream.AcquireNextFrame(100, out var frame, out var resource);
        if (result == Vortice.DXGI.ResultCode.WaitTimeout) { timeouts++; return false; }
        result.CheckError();
        acquired++;
        try
        {
            using var owned = resource;
            if (frame.LastPresentTime == 0) { noPresentation++; return false; }
            if (frame.LastPresentTime <= previous) { repeated++; return false; }
            if (frame.LastPresentTime <= after) { beforeAction++; return false; }
            if (previous > 0) Intervals.Add((frame.LastPresentTime - previous) * 1000.0 / Stopwatch.Frequency);
            previous = frame.LastPresentTime;
            var started = Stopwatch.GetTimestamp();
            using var texture = owned.QueryInterface<ID3D11Texture2D>();
            var description = texture.Description;
            if (description.Width != source.Width || description.Height != source.Height ||
                description.Format != Format.B8G8R8A8_UNorm)
                throw new IOException("Unsupported output format or rotation");
            description.Usage = ResourceUsage.Staging;
            description.BindFlags = BindFlags.None;
            description.CPUAccessFlags = CpuAccessFlags.Read;
            description.MiscFlags = ResourceOptionFlags.None;
            staging ??= device.CreateTexture2D(description);
            context.CopyResource(staging, texture);
            var mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                int pitch = checked((int)mapped.RowPitch);
                if (surface != null) surface.ReadMapped(source, mapped.DataPointer, pitch);
                else CopyRows(target, mapped.DataPointer, pitch);
            }
            finally { context.Unmap(staging, 0); }
            Readbacks.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return true;
        }
        finally { stream.ReleaseFrame(); }
    }

    static void CopyRows(Bitmap target, nint source, int pitch)
    {
        var pixels = target.LockBits(new Rectangle(Point.Empty, target.Size),
            ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            int bytes = checked(target.Width * 4);
            if (pitch < bytes || Math.Abs(pixels.Stride) < bytes) throw new IOException("Invalid row pitch");
            if (pitch == bytes && pixels.Stride == bytes)
                CopyMemory(pixels.Scan0, source, checked((nuint)(bytes * target.Height)));
            else
                for (int row = 0; row < target.Height; row++)
                    CopyMemory(pixels.Scan0 + row * pixels.Stride, source + row * pitch, (nuint)bytes);
        }
        finally { target.UnlockBits(pixels); }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")]
    static extern void CopyMemory(nint destination, nint source, nuint count);

    public void Dispose()
    {
        Console.Error.WriteLine($"dxgi acquired={acquired} timeouts={timeouts} no_present={noPresentation} repeated={repeated} before_action={beforeAction}");
        staging?.Dispose();
        stream.Dispose();
        context.Dispose();
        device.Dispose();
    }
}
