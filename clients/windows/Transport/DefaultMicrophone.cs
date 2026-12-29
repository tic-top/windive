using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;

interface IMicrophoneDevices
{
    string? Current();
    IDisposable? Observe(Action changed);
}

sealed class SyntheticMicrophoneDevices : IMicrophoneDevices
{
    public string? Current() => "synthetic";
    public IDisposable? Observe(Action changed) => null;
}

sealed class DefaultMicrophone(Func<INativeAudioInput> openInput, IMicrophoneDevices devices, Func<bool> connected,
    Action<NativeAudioSender> send, Action<Exception> failed) : IDisposable
{
    readonly object gate = new();
    readonly MicrophoneCore core = new();
    NativeAudioSender? stream;
    IDisposable? observer;
    System.Threading.Timer? wake;
    long? lastPacketAt;
    ulong revision;
    Exception? cause, failure;
    CancellationToken token;
    CancellationTokenRegistration cancellation;
    bool ready, enabled, disposed;

    internal TimeProvider Time { get; set; } = TimeProvider.System;
    public bool Enabled { get { lock (gate) return enabled; } }
    public double Level { get { lock (gate) return stream?.Level ?? 0; } }

    public void Ready(CancellationToken lifetime)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            token = lifetime;
            cancellation = lifetime.Register(() => SetEnabled(false));
            token.ThrowIfCancellationRequested();
            ready = true;
        }
    }

    public void SetEnabled(bool value) => Locked(() =>
    {
        if (!value)
        {
            Disable();
            return;
        }
        ObjectDisposedException.ThrowIf(disposed, this);
        token.ThrowIfCancellationRequested();
        if (!ready || !connected())
            throw new InvalidOperationException("Microphone requires a connected, bidirectional Opus session.");
        if (enabled) return;
        observer = devices.Observe(() => Notify("defaultChanged"));
        enabled = true;
        Step("enable", Device());
    });

    void Locked(Action action)
    {
        Exception? error;
        lock (gate)
        {
            action();
            (error, failure) = (failure, null);
        }
        if (error != null) failed(new MicrophoneFailure(error));
    }

    void Notify(string type) => Locked(() =>
    {
        if (enabled) Step(type, Device());
    });

    JsonObject Device() => new() { ["device"] = devices.Current() };

    void Disable()
    {
        if (!enabled) return;
        enabled = false;
        observer?.Dispose();
        observer = null;
        Step("disable");
    }

    void Step(string type, JsonObject? fields = null)
    {
        try { Apply(core.Send((ulong)Environment.TickCount64, type, fields)); }
        catch (Exception error) { Fail(error); }
    }

    void Apply(MicrophoneCore.Step step)
    {
        wake?.Dispose();
        wake = step.WakeAt is { } deadline
            ? new(_ => Notify("tick"), null, Math.Max(0, (long)deadline - Environment.TickCount64), Timeout.Infinite) : null;
        if (step.Action is not { } action) return;
        switch (action.Type)
        {
            case MicrophoneCore.ActionType.Start:
                Close();
                revision = action.Revision;
                try { stream = new(openInput, Pump, lastPacketAt, Time); }
                catch (Exception error)
                {
                    cause = error;
                    Step("startFailed", new() { ["revision"] = revision });
                    return;
                }
                cause = null;
                Step("started", new() { ["revision"] = revision });
                break;
            case MicrophoneCore.ActionType.Stop:
                Close();
                break;
            case MicrophoneCore.ActionType.Fail:
                Fail(cause ?? new IOException("The microphone stopped delivering audio."));
                break;
            default: throw new InvalidDataException("Unknown microphone action");
        }
    }

    void Fail(Exception error)
    {
        Close();
        Disable();
        failure = error;
    }

    void Close()
    {
        if (stream is not { } previous) return;
        stream = null;
        lastPacketAt = previous.LastPacketAt ?? lastPacketAt;
        previous.Dispose();
    }

    void Pump(NativeAudioSender sender) => Locked(() =>
    {
        if (stream != sender) return;
        if (token.IsCancellationRequested || !connected())
        {
            Disable();
            return;
        }
        try { send(sender); }
        catch (Exception error)
        {
            cause = error;
            Close();
            var fields = Device();
            fields["revision"] = revision;
            fields["userStopped"] = false;
            Step("stopped", fields);
        }
    });

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            cancellation.Unregister();
            Disable();
            wake?.Dispose();
            core.Dispose();
        }
    }
}

[SupportedOSPlatform("windows")]
sealed class SystemMicrophoneDevices : IMicrophoneDevices
{
    const int Capture = 1, Console = 0;

    public string? Current()
    {
        var enumerator = Create();
        try
        {
            if (enumerator.GetDefaultAudioEndpoint(Capture, Console, out var device) != 0) return null;
            try { return device.GetId(out var identifier) == 0 ? identifier : null; }
            finally { Marshal.ReleaseComObject(device); }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
    }

    public IDisposable? Observe(Action changed) => Task.Run(() => new Subscription(changed)).GetAwaiter().GetResult();

    static IMMDeviceEnumerator Create() =>
        (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new("BCDE0395-E52F-467C-8E3D-C4579291692E"), true)!)!;

    sealed class Subscription : IMMNotificationClient, IDisposable
    {
        readonly IMMDeviceEnumerator enumerator = Create();
        readonly Action changed;

        public Subscription(Action changed)
        {
            this.changed = changed;
            Marshal.ThrowExceptionForHR(enumerator.RegisterEndpointNotificationCallback(this));
        }

        public int OnDeviceStateChanged(string device, uint state) => 0;
        public int OnDeviceAdded(string device) => 0;
        public int OnDeviceRemoved(string device) => 0;
        public int OnPropertyValueChanged(string device, PropertyKey key) => 0;

        public int OnDefaultDeviceChanged(int flow, int role, string? device)
        {
            if (flow == Capture && role == Console) ThreadPool.QueueUserWorkItem(_ => changed());
            return 0;
        }

        public void Dispose() => Task.Run(() =>
        {
            enumerator.UnregisterEndpointNotificationCallback(this);
            Marshal.ReleaseComObject(enumerator);
        }).GetAwaiter().GetResult();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct PropertyKey
    {
        public Guid Format;
        public uint Identifier;
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, uint states, out nint devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string identifier, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IMMNotificationClient client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(in Guid type, uint context, nint parameters, out nint instance);
        [PreserveSig] int OpenPropertyStore(uint access, out nint properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string identifier);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMNotificationClient
    {
        [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string device, uint state);
        [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string device);
        [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string device);
        [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string? device);
        [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string device, PropertyKey key);
    }
}
