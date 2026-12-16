using System.Diagnostics;
using System.Runtime.InteropServices;
using Concentus;
using Concentus.Structs;

sealed class NativeAudio : IDisposable
{
    const int SampleRate = 48000, Channels = 2, BlockBytes = Channels * sizeof(short);
    const int MaxPacketSamples = SampleRate * 120 / 1000;
    const int MaxQueuedSamples = MaxPacketSamples;
    static readonly uint HeaderSize = (uint)Marshal.SizeOf<WaveHeader>();
    readonly object gate = new();
#pragma warning disable CS0618
    readonly OpusDecoder decoder = new(SampleRate, Channels);
#pragma warning restore CS0618
    readonly short[] pcm = new short[MaxPacketSamples * Channels];
    readonly WaveBuffer?[] buffers = new WaveBuffer[6];
    nint device;
    long retryOpenAt;
    bool disposed;

    public void Push(byte[] opus)
    {
        ArgumentNullException.ThrowIfNull(opus);
        if (opus.Length is 0 or > ushort.MaxValue) return;
        lock (gate)
        {
            if (disposed) return;
            int samples;
            try { samples = decoder.Decode(opus, pcm, MaxPacketSamples, false); }
            catch (OpusException) { return; }
            if (samples <= 0 || !EnsureDevice()) return;

            int queued = 0, free = -1;
            for (int index = 0; index < buffers.Length; index++)
            {
                var existing = buffers[index];
                if (existing != null && !existing.Unprepare(device)) queued += existing.Samples;
                else if (free < 0) free = index;
            }
            if (free < 0 || queued + samples > MaxQueuedSamples) return;

            var buffer = buffers[free] ??= new WaveBuffer();
            uint result = buffer.Write(device, pcm, samples);
            if (result != 0) Debug.WriteLine($"waveOut playback failed: {result}");
        }
    }

    bool EnsureDevice()
    {
        if (device != 0) return true;
        if (Environment.TickCount64 < retryOpenAt) return false;
        var format = new WaveFormat
        {
            FormatTag = 1, ChannelCount = Channels, SamplesPerSecond = SampleRate,
            BytesPerSecond = SampleRate * BlockBytes, BlockAlignment = BlockBytes, BitsPerSample = 16
        };
        uint result = waveOutOpen(out var handle, uint.MaxValue, ref format, 0, 0, 0);
        if (result == 0)
        {
            device = handle;
            return true;
        }
        retryOpenAt = Environment.TickCount64 + 1000;
        Debug.WriteLine($"waveOutOpen failed: {result}");
        return false;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (!disposed)
            {
                disposed = true;
                decoder.Dispose();
            }
            if (device == 0) return;
            uint reset = waveOutReset(device);
            bool released = true;
            for (int index = 0; index < buffers.Length; index++)
            {
                var buffer = buffers[index];
                if (buffer == null) continue;
                if (!buffer.Unprepare(device)) released = false;
                else
                {
                    Marshal.FreeHGlobal(buffer.Header);
                    buffers[index] = null;
                }
            }
            if (!released)
            {
                Debug.WriteLine($"waveOut still owns audio buffers after reset: {reset}");
                return;
            }
            uint close = waveOutClose(device);
            if (close == 0) device = 0;
            else Debug.WriteLine($"waveOutClose failed: {close}");
        }
    }

    sealed class WaveBuffer
    {
        public readonly nint Header = Marshal.AllocHGlobal((int)HeaderSize + MaxPacketSamples * BlockBytes);
        public int Samples { get; private set; }

        public bool Unprepare(nint device)
        {
            if (Samples == 0) return true;
            if (waveOutUnprepareHeader(device, Header, HeaderSize) != 0) return false;
            Samples = 0;
            return true;
        }

        public uint Write(nint device, short[] pcm, int samples)
        {
            var data = Header + (int)HeaderSize;
            Marshal.Copy(pcm, 0, data, samples * Channels);
            var header = new WaveHeader { Data = data, BufferLength = (uint)(samples * BlockBytes) };
            Marshal.StructureToPtr(header, Header, false);
            uint result = waveOutPrepareHeader(device, Header, HeaderSize);
            if (result != 0) return result;
            Samples = samples;
            result = waveOutWrite(device, Header, HeaderSize);
            if (result != 0) Unprepare(device);
            return result;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    internal struct WaveFormat
    {
        public ushort FormatTag, ChannelCount;
        public uint SamplesPerSecond, BytesPerSecond;
        public ushort BlockAlignment, BitsPerSample, ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WaveHeader
    {
        public nint Data;
        public uint BufferLength, BytesRecorded;
        public nuint User;
        public uint Flags, Loops;
        public nint Next;
        public nuint Reserved;
    }

    [DllImport("winmm.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint waveOutOpen(out nint device, uint deviceId, ref WaveFormat format, nuint callback, nuint instance, uint flags);

    [DllImport("winmm.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint waveOutPrepareHeader(nint device, nint header, uint size);

    [DllImport("winmm.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint waveOutUnprepareHeader(nint device, nint header, uint size);

    [DllImport("winmm.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint waveOutWrite(nint device, nint header, uint size);

    [DllImport("winmm.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint waveOutReset(nint device);

    [DllImport("winmm.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint waveOutClose(nint device);
}
