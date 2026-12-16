using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

static class GraphicsCapture
{
    [DllImport("user32.dll")]
    static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("kernel32.dll")]
    static extern bool QueryPerformanceCounter(out long counter);

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IGraphicsCaptureItemInterop
    {
        nint CreateForWindow(nint window, in Guid iid);
        nint CreateForMonitor(nint monitor, in Guid iid);
    }

    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDirect3DDxgiInterfaceAccess
    {
        nint GetInterface(in Guid iid);
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgi, out nint device);

    static GraphicsCaptureItem CaptureTarget(nint monitor, nint window)
    {
        var factory = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        var iid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        var pointer = window == 0 ? factory.CreateForMonitor(monitor, iid) : factory.CreateForWindow(window, iid);
        try { return GraphicsCaptureItem.FromAbi(pointer); }
        finally { Marshal.Release(pointer); }
    }

    static IDirect3DDevice Wrap(ID3D11Device device)
    {
        using var dxgi = device.QueryInterface<IDXGIDevice>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var pointer));
        try { return MarshalInterface<IDirect3DDevice>.FromAbi(pointer); }
        finally { Marshal.Release(pointer); }
    }

    public static int Run(string[] args)
    {
        if (!args.Contains("--capture-only") || args.Except(["--wgc", "--capture-only", "--fast", "--gpu", "--compare", "--card", "--window", "--pool1", "--poll", "--large"]).Any()
            || args.Contains("--large") && !args.Contains("--card")
            || args.Contains("--card") && args.Contains("--window") || args.Contains("--gpu") && args.Contains("--compare")
            || !args.Contains("--fast") && (args.Contains("--gpu") || args.Contains("--compare")))
        {
            Console.Error.WriteLine("Use --wgc --capture-only [--card [--large] | --window] [--fast [--gpu | --compare]] [--pool1] [--poll]");
            return 2;
        }
        if (args.Contains("--window") || args.Contains("--card"))
            return CaptureCard.Run(args.Contains("--window") || args.Contains("--large"), (handle, card) => Start(args, handle, card));
        return Start(args, 0);
    }

    static int Start(string[] args, nint window, CaptureCard? card = null)
    {
        try
        {
            if (!GraphicsCaptureSession.IsSupported()) throw new NotSupportedException("WGC unavailable");
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint adapterIndex = 0; factory.EnumAdapters1(adapterIndex, out var adapter).Success; adapterIndex++)
            using (adapter)
            {
                for (uint index = 0; adapter.EnumOutputs(index, out var output).Success; index++)
                using (output)
                {
                    if (output.Description.DeviceName != Screen.PrimaryScreen!.DeviceName) continue;
                    var monitor = output.Description.Monitor;
                    bool matches = window == 0 || MonitorFromWindow(window, 0) == monitor;
                    Console.Error.WriteLine($"display={output.Description.DeviceName} adapter={adapterIndex} output={index} screens={Screen.AllScreens.Length} target_match={matches}");
                    if (!matches) throw new IOException("Card outside primary display");
                    var item = CaptureTarget(monitor, args.Contains("--window") ? window : 0);
                    D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                        new[] { FeatureLevel.Level_11_0, FeatureLevel.Level_10_0 }, out var device,
                        out ID3D11DeviceContext context).CheckError();
                    using (device)
                    using (context)
                    using (var wrapped = Wrap(device))
                        return Measure(item, wrapped, device, context, args, card);
                }
            }
            throw new IOException("WGC primary display unavailable");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"WGC {error.GetType().Name} 0x{error.HResult:X8}: {error.Message}");
            return 1;
        }
    }

    static int Measure(GraphicsCaptureItem item, IDirect3DDevice wrapped, ID3D11Device device,
        ID3D11DeviceContext context, string[] args, CaptureCard? card)
    {
        bool jpeg = args.Contains("--fast"), gpu = args.Contains("--gpu"), compare = args.Contains("--compare");
        var dimensions = item.Size;
        var source = new Size(dimensions.Width, dimensions.Height);
        double scale = Math.Min(1, 1600.0 / Math.Max(source.Width, source.Height));
        var size = new Size(Math.Max(1, (int)Math.Round(source.Width * scale)),
            Math.Max(1, (int)Math.Round(source.Height * scale)));
        using var surface = jpeg ? new Desktop.FastCapture(size) : null;
        using var buffer = new MemoryStream();
        using var quality = new EncoderParameters(1);
        quality.Param[0] = new EncoderParameter(Encoder.Quality, 90L);
        var codec = ImageCodecInfo.GetImageEncoders().Single(entry => entry.FormatID == ImageFormat.Jpeg.Guid);
        int capacity = args.Contains("--pool1") ? 1 : 3;
        bool poll = args.Contains("--poll");
        using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(wrapped,
            DirectXPixelFormat.B8G8R8A8UIntNormalized, capacity, dimensions);
        using var session = pool.CreateCaptureSession(item);
        using var arrived = new AutoResetEvent(false);
        int closed = 0, callbacks = 0, discarded = 0, repeated = 0;
        void Wake()
        {
            try { arrived.Set(); }
            catch (ObjectDisposedException) { }
        }
        void OnFrame(Direct3D11CaptureFramePool sender, object args) { Interlocked.Increment(ref callbacks); Wake(); }
        void OnClosed(GraphicsCaptureItem sender, object args) { Interlocked.Exchange(ref closed, 1); Wake(); }
        pool.FrameArrived += OnFrame;
        item.Closed += OnClosed;
        using var scaler = gpu || compare ? new VideoScale(device, context, source, size) : null;
        ID3D11Texture2D? staging = null, scaledStaging = null;
        var intervals = new List<double>();
        var latencies = new List<double>();
        var readbacks = new List<double>();
        var encodes = new List<double>();
        var totals = new List<double>();
        var gpuReadbacks = new List<double>();
        var gpuEncodes = new List<double>();
        var gpuTotals = new List<double>();
        int? lastMarker = null;
        int changes = 0;
        int acquired = 0, returned = 0, timeouts = 0, recovered = 0, negative = 0, lastNumber = 0;
        long priorReceipt = 0;
        var receiptIntervals = new List<double>();
        var paintAges = new List<double>();
        var paintTotals = new List<double>();
        var nativeAges = new List<double>();
        void Encode(ID3D11Texture2D texture, bool scaled, double age, long receipt)
        {
            var begin = Stopwatch.GetTimestamp();
            var pixels = scaled ? scaler!.Resize(context, texture) : texture;
            var description = pixels.Description;
            description.Usage = ResourceUsage.Staging;
            description.BindFlags = BindFlags.None;
            description.CPUAccessFlags = CpuAccessFlags.Read;
            description.MiscFlags = ResourceOptionFlags.None;
            ref var target = ref (scaled ? ref scaledStaging : ref staging);
            target ??= device.CreateTexture2D(description);
            context.CopyResource(target, pixels);
            var mapped = context.Map(target, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try { surface!.ReadMapped(scaled ? size : source, mapped.DataPointer, checked((int)mapped.RowPitch)); }
            finally { context.Unmap(target, 0); }
            var copied = Stopwatch.GetTimestamp();
            buffer.SetLength(0);
            surface!.Image.Save(buffer, codec, quality);
            var completed = Stopwatch.GetTimestamp();
            (scaled ? gpuReadbacks : readbacks).Add(Stopwatch.GetElapsedTime(begin, copied).TotalMilliseconds);
            (scaled ? gpuEncodes : encodes).Add(Stopwatch.GetElapsedTime(copied, completed).TotalMilliseconds);
            (scaled ? gpuTotals : totals).Add(age + Stopwatch.GetElapsedTime(begin, completed).TotalMilliseconds);
            if (receipt != 0 && card != null)
            {
                bool window = args.Contains("--window");
                int number = card.Decode(surface.Image, source, window, latencies.Count == 1, "wgc");
                if (number == 0) return;
                var origin = window ? Point.Empty : card.Origin;
                int marker = surface.Image.GetPixel((origin.X + 48) * size.Width / source.Width,
                    (origin.Y + 48) * size.Height / source.Height).R;
                if (lastMarker.HasValue && lastMarker != marker) changes++;
                lastMarker = marker;
                long painted = card.PaintedAt(number);
                if (number <= lastNumber || painted == 0 || painted > receipt) return;
                lastNumber = number;
                paintAges.Add(Stopwatch.GetElapsedTime(painted, receipt).TotalMilliseconds);
                paintTotals.Add(Stopwatch.GetElapsedTime(painted, completed).TotalMilliseconds);
            }
        }
        TimeSpan? first = null, previous = null;
        var started = Stopwatch.StartNew();
        try
        {
            session.StartCapture();
            while (started.Elapsed.TotalSeconds < 6 && latencies.Count < 100)
            {
                if (Desktop.Stopped || Volatile.Read(ref closed) != 0) throw new OperationCanceledException();
                bool notified = arrived.WaitOne(poll ? 10 : 50);
                if (!notified) { timeouts++; if (!poll) continue; }
                Direct3D11CaptureFrame? newest = null;
                try
                {
                    for (int index = 0; index < capacity; index++)
                    {
                        var candidate = pool.TryGetNextFrame();
                        if (candidate == null) break;
                        acquired++;
                        if (newest != null) { newest.Dispose(); returned++; discarded++; }
                        newest = candidate;
                    }
                    if (newest == null) continue;
                    var received = Stopwatch.GetTimestamp();
                    if (!notified) recovered++;
                    if (!QueryPerformanceCounter(out long native)) throw new IOException("QPC unavailable");
                    var time = newest.SystemRelativeTime;
                    if (previous.HasValue && time <= previous.Value) { repeated++; continue; }
                    if (newest.ContentSize.Width != source.Width || newest.ContentSize.Height != source.Height)
                        throw new IOException("Monitor dimensions changed");
                    if (previous.HasValue) intervals.Add((time - previous.Value).TotalMilliseconds);
                    else Console.Error.WriteLine($"startup_ms={started.Elapsed.TotalMilliseconds:F2}");
                    first ??= time;
                    previous = time;
                    double age = received * 1000.0 / Stopwatch.Frequency - time.TotalMilliseconds;
                    latencies.Add(age);
                    if (age < 0) negative++;
                    nativeAges.Add(native * 1000.0 / Stopwatch.Frequency - time.TotalMilliseconds);
                    if (priorReceipt != 0) receiptIntervals.Add(Stopwatch.GetElapsedTime(priorReceipt, received).TotalMilliseconds);
                    priorReceipt = received;
                    if (surface == null) continue;
                    using var frameSurface = newest.Surface;
                    var access = frameSurface.As<IDirect3DDxgiInterfaceAccess>();
                    var iid = new Guid("6F15AAF2-D208-4E89-9AB4-489535D34F9C");
                    using var texture = new ID3D11Texture2D(access.GetInterface(iid));
                    var description = texture.Description;
                    if (description.Width != source.Width || description.Height != source.Height ||
                        description.Format != Format.B8G8R8A8_UNorm) throw new IOException("Unexpected WGC texture");
                    if (compare)
                    {
                        for (int pair = 0; pair < 100 && !Desktop.Stopped; pair++)
                        {
                            Encode(texture, pair % 2 == 0, 0, 0);
                            Encode(texture, pair % 2 != 0, 0, 0);
                        }
                        break;
                    }
                    Encode(texture, gpu, age + Stopwatch.GetElapsedTime(received).TotalMilliseconds, received);
                }
                finally { if (newest != null) { newest.Dispose(); returned++; } }
                if (latencies.Count == 1 && args.Contains("--card") && jpeg) card!.CheckGdi(true);
            }
        }
        finally
        {
            item.Closed -= OnClosed;
            pool.FrameArrived -= OnFrame;
            staging?.Dispose();
            scaledStaging?.Dispose();
        }
        Console.Error.WriteLine($"WGC source={source.Width}x{source.Height} jpeg={jpeg} callbacks={callbacks} n={latencies.Count} discarded={discarded} repeated={repeated}");
        Console.Error.WriteLine($"pool={capacity} acquired={acquired} returned={returned} timeouts={timeouts} recovered={recovered} qpc_hz={Stopwatch.Frequency} negative={negative} verified={paintAges.Count}");
        if (jpeg) Console.Error.WriteLine($"output={size.Width}x{size.Height}");
        if (lastMarker.HasValue) Console.Error.WriteLine($"marker_changes={changes}");
        if (intervals.Count >= 10) Console.Error.WriteLine($"fps={intervals.Count / (previous!.Value - first!.Value).TotalSeconds:F2}");
        foreach (var (name, values) in new[] { ("interval", intervals), ("arrival", latencies),
            ("native_age", nativeAges), ("receipt_interval", receiptIntervals),
            ("paint_to_receipt", paintAges), ("paint_to_jpeg", paintTotals),
            ("full_map_scale", readbacks), ("jpeg", encodes), (compare ? "full_replay_total" : "frame_to_jpeg", totals),
            ("gpu_scale_map", gpuReadbacks), ("gpu_jpeg", gpuEncodes),
            (compare ? "gpu_replay_total" : "gpu_frame_to_jpeg", gpuTotals) })
        {
            if (values.Count == 0) continue;
            values.Sort();
            Console.Error.WriteLine($"{name} n={values.Count} p50={values[(values.Count-1)/2]:F2} p95={values[(int)Math.Ceiling(values.Count*.95)-1]:F2} ms");
        }
        if (compare) return totals.Count == 100 && gpuTotals.Count == 100 ? 0 : 1;
        return acquired == returned && intervals.Count >= 10 && (!jpeg || card == null || paintAges.Count >= 11) ? 0 : 1;
    }
}
