using System.Runtime.InteropServices;
using Microsoft.Win32;

static class NativeSound
{
    const uint Async = 0x1, NoDefault = 0x2, Memory = 0x4, SystemVolume = 0x200000;
    static readonly byte[] start = Load("Windive.VoiceStart"), end = Load("Windive.VoiceEnd");

    internal static bool Silenced => Registry.GetValue(@"HKEY_CURRENT_USER\AppEvents\Schemes", "", null) is ".None";
    internal static bool HasOutput => waveOutGetNumDevs() > 0;

    internal static void Play(ApplicationCore.VoiceSound sound)
    {
        if (!Silenced) _ = Start(sound);
    }

    internal static bool Start(ApplicationCore.VoiceSound sound) => sound switch
    {
        ApplicationCore.VoiceSound.Start => Start(start),
        ApplicationCore.VoiceSound.End => Start(end),
        _ => throw new InvalidDataException($"Unknown voice sound {sound}")
    };

    static bool Start(byte[] pinned) =>
        PlaySound(Marshal.UnsafeAddrOfPinnedArrayElement(pinned, 0), 0, Async | NoDefault | Memory | SystemVolume);

    static byte[] Load(string name)
    {
        using var stream = typeof(NativeSound).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException($"Missing sound {name}");
        var pinned = GC.AllocateUninitializedArray<byte>((int)stream.Length, pinned: true);
        stream.ReadExactly(pinned);
        return pinned;
    }

    [DllImport("winmm.dll", ExactSpelling = true, EntryPoint = "PlaySoundW"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool PlaySound(nint sound, nint module, uint flags);

    [DllImport("winmm.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint waveOutGetNumDevs();
}
