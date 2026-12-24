using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

internal sealed class LedgerKeyStore(string directory, Func<byte[], string, bool, byte[]>? transform = null)
{
    readonly Func<byte[], string, bool, byte[]> transform = transform ?? Protect;
    const string Suffix = ".dpapi";
    const int UiForbidden = 1, InvalidData = 13, BadData = unchecked((int)0x80090005);

    internal byte[] LoadOrCreate(string accountTag)
    {
        try { return Load(accountTag); }
        catch (LedgerStorageException error)
        {
            var path = KeyPath(accountTag);
            if (error.Reason == "keyDamaged") File.Delete(path);
            else if (File.Exists(path)) throw;
            return Create(accountTag);
        }
    }

    internal byte[] Load(string accountTag)
    {
        var path = KeyPath(accountTag);
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length is < 1 or > 4096) throw new LedgerStorageException("keyDamaged");
            var stored = new byte[file.Length];
            file.ReadExactly(stored);
            var key = transform(stored, accountTag, false);
            if (key.Length == 32) return key;
            CryptographicOperations.ZeroMemory(key);
            throw new LedgerStorageException("keyDamaged");
        }
        catch (IOException error) when (error is not LedgerStorageException) { throw new LedgerStorageException("keyUnavailable"); }
        catch (UnauthorizedAccessException) { throw new LedgerStorageException("keyUnavailable"); }
    }

    internal byte[] Create(string accountTag)
    {
        var path = KeyPath(accountTag);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            var stored = transform(key, accountTag, true);
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(stored);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path);
            return key;
        }
        catch (IOException) when (File.Exists(path))
        {
            CryptographicOperations.ZeroMemory(key);
            return Load(accountTag);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
        finally { File.Delete(temporary); }
    }

    internal static void Forget(string directory)
    {
        foreach (var file in Directory.GetFiles(directory).Where(name => name.EndsWith(Suffix, StringComparison.Ordinal))) File.Delete(file);
    }

    string KeyPath(string accountTag)
    {
        if (accountTag.Length != 64 || accountTag.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new LedgerStorageException("invalidRequest");
        return Path.Combine(Path.GetFullPath(directory), accountTag + Suffix);
    }

    static byte[] Protect(byte[] bytes, string accountTag, bool protect)
    {
        var entropy = Encoding.UTF8.GetBytes("openskydive-ledger-v4/account/" + accountTag);
        var inputPin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        var entropyPin = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        var input = new DataBlob(bytes.Length, inputPin.AddrOfPinnedObject());
        var context = new DataBlob(entropy.Length, entropyPin.AddrOfPinnedObject());
        DataBlob output = default;
        try
        {
            bool ok = protect ? CryptProtectData(ref input, IntPtr.Zero, ref context, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, ref context, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
            if (!ok)
            {
                int code = Marshal.GetLastPInvokeError();
                throw new LedgerStorageException(!protect && IsDamage(code) ? "keyDamaged" : "keyUnavailable", code);
            }
            if (output.Length is < 1 or > 4096 || output.Pointer == IntPtr.Zero) throw new LedgerStorageException("keyUnavailable");
            var data = new byte[output.Length];
            Marshal.Copy(output.Pointer, data, 0, data.Length);
            return data;
        }
        finally
        {
            if (output.Pointer != IntPtr.Zero)
            {
                if (!protect && output.Length is > 0 and <= 4096)
                    Marshal.Copy(new byte[output.Length], 0, output.Pointer, output.Length);
                LocalFree(output.Pointer);
            }
            entropyPin.Free();
            inputPin.Free();
        }
    }

    internal static bool IsDamage(int code) => code is InvalidData or BadData;

    [StructLayout(LayoutKind.Sequential)]
    struct DataBlob(int length, IntPtr pointer)
    {
        internal int Length = length;
        internal IntPtr Pointer = pointer;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CryptProtectData(ref DataBlob input, IntPtr description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern IntPtr LocalFree(IntPtr memory);
}
