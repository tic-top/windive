using System.Diagnostics;
using System.Runtime.InteropServices;
using WaveFormat = NativeAudio.WaveFormat;
using WaveHeader = NativeAudio.WaveHeader;

interface INativeAudioInput : IDisposable
{
    bool TryRead(short[] samples);
}

sealed class NativeAudioSender : IDisposable
{
    internal const int Rate = 48000, FrameSamples = Rate / 50;
    readonly INativeAudioInput input;
    readonly System.Threading.Timer timer;
    readonly short[] samples = new short[FrameSamples];
    readonly SpeechMeter meter = new();
    readonly long? previousPacketAt;
    readonly TimeProvider time;
    readonly long openedAt;
    volatile bool stopped;
    public bool Stopped => stopped;
    public long? LastPacketAt { get; private set; }
    public double Level => meter.Level(Now);
    double Now => time.GetTimestamp() / (double)time.TimestampFrequency;
    long Milliseconds => (long)((Int128)time.GetTimestamp() * 1000 / time.TimestampFrequency);

    public NativeAudioSender(Func<INativeAudioInput> openInput, Action<NativeAudioSender> pump, long? previousPacketAt, TimeProvider? time = null)
    {
        this.previousPacketAt = previousPacketAt;
        this.time = time ?? TimeProvider.System;
        timer = new(_ => pump(this), null, Timeout.Infinite, Timeout.Infinite);
        try
        {
            input = openInput();
            openedAt = Milliseconds;
            timer.Change(0, Timeout.Infinite);
        }
        catch
        {
            timer.Dispose();
            input?.Dispose();
            meter.Dispose();
            throw;
        }
    }

    public void Pump(Action<short[], uint> send)
    {
        if (input.TryRead(samples))
        {
            double heard = Now;
            meter.Feed(samples, heard - (double)FrameSamples / Rate, heard);
            long now = Milliseconds;
            long gap = LastPacketAt == null && previousPacketAt is long previous
                ? Math.Max(0, (now - previous) * (Rate / 1000) - FrameSamples) : 0;
            send(samples, unchecked((uint)gap));
            LastPacketAt = now;
            timer.Change(0, Timeout.Infinite);
        }
        else
        {
            long elapsed = Milliseconds - (LastPacketAt ?? openedAt);
            if (elapsed > 3000) throw new IOException("The microphone stopped delivering audio.");
            timer.Change(5, Timeout.Infinite);
        }
    }

    public void Dispose()
    {
        stopped = true;
        timer.Dispose();
        input.Dispose();
        meter.Dispose();
        Array.Clear(samples);
    }
}

sealed class NativeAudioInput : INativeAudioInput
{
    const int FrameBytes = NativeAudioSender.FrameSamples * sizeof(short);
    const uint Done = 1;
    static readonly uint HeaderSize = (uint)Marshal.SizeOf<WaveHeader>();
    readonly nint[] buffers = new nint[4];
    nint device;
    int next;

    public NativeAudioInput()
    {
        var format = new WaveFormat
        {
            FormatTag = 1, ChannelCount = 1, SamplesPerSecond = NativeAudioSender.Rate,
            BytesPerSecond = NativeAudioSender.Rate * sizeof(short), BlockAlignment = sizeof(short), BitsPerSample = 16
        };
        Check(waveInOpen(out var handle, uint.MaxValue, ref format, 0, 0, 0), "open");
        device = handle;
        try
        {
            for (int index = 0; index < buffers.Length; index++)
            {
                var address = Marshal.AllocHGlobal((int)HeaderSize + FrameBytes);
                var header = new WaveHeader { Data = address + (int)HeaderSize, BufferLength = FrameBytes };
                Marshal.StructureToPtr(header, address, false);
                uint result = waveInPrepareHeader(device, address, HeaderSize);
                if (result != 0) Marshal.FreeHGlobal(address);
                Check(result, "prepare");
                buffers[index] = address;
                Check(waveInAddBuffer(device, address, HeaderSize), "queue");
            }
            Check(waveInStart(device), "start");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public bool TryRead(short[] samples)
    {
        var address = buffers[next];
        var header = Marshal.PtrToStructure<WaveHeader>(address);
        if ((header.Flags & Done) == 0) return false;
        if (header.BytesRecorded != FrameBytes) throw new IOException("Incomplete microphone frame.");
        Marshal.Copy(header.Data, samples, 0, NativeAudioSender.FrameSamples);
        Check(waveInAddBuffer(device, address, HeaderSize), "requeue");
        next = (next + 1) % buffers.Length;
        return true;
    }

    static void Check(uint result, string operation)
    {
        if (result != 0)
            throw new IOException($"Cannot {operation} microphone (WinMM {result}). Check the default input device and microphone permissions.");
    }

    public void Dispose()
    {
        if (device == 0) return;
        uint reset = waveInReset(device);
        if (reset != 0)
        {
            waveInStop(device);
            reset = waveInReset(device);
        }
        for (int index = 0; index < buffers.Length; index++)
        {
            var address = buffers[index];
            if (address == 0) continue;
            if (waveInUnprepareHeader(device, address, HeaderSize) != 0)
            {
                Debug.WriteLine($"waveIn still owns microphone buffer after reset: {reset}");
                continue;
            }
            Marshal.FreeHGlobal(address);
            buffers[index] = 0;
        }
        if (buffers.Any(address => address != 0)) return;
        uint close = waveInClose(device);
        if (close == 0) device = 0;
        else Debug.WriteLine($"waveInClose failed: {close}");
    }

    [DllImport("winmm.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint waveInOpen(out nint device, uint id, ref WaveFormat format, nuint callback, nuint instance, uint flags);

    [DllImport("winmm.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint waveInPrepareHeader(nint device, nint header, uint size);

    [DllImport("winmm.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint waveInAddBuffer(nint device, nint header, uint size);

    [DllImport("winmm.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint waveInStart(nint device);

    [DllImport("winmm.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint waveInStop(nint device);

    [DllImport("winmm.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint waveInReset(nint device);

    [DllImport("winmm.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint waveInUnprepareHeader(nint device, nint header, uint size);

    [DllImport("winmm.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint waveInClose(nint device);
}
