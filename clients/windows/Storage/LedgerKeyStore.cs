using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

internal sealed class LedgerKeyStore(string directory)
{
    const int UiForbidden = 1;

    internal byte[] Load(string accountTag)
    {
        var path = KeyPath(accountTag);
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length is < 1 or > 4096) throw new LedgerStorageException("keyUnavailable");
            var stored = new byte[file.Length];
            file.ReadExactly(stored);
            var key = Transform(stored, accountTag, protect: false);
            if (key.Length == 32) return key;
            CryptographicOperations.ZeroMemory(key);
            throw new LedgerStorageException("keyUnavailable");
        }
        catch (IOException) { throw new LedgerStorageException("keyUnavailable"); }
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
            var stored = Transform(key, accountTag, protect: true);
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

    string KeyPath(string accountTag)
    {
        if (accountTag.Length != 64 || accountTag.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new LedgerStorageException("invalidRequest");
        return Path.Combine(Path.GetFullPath(directory), accountTag + ".dpapi");
    }

    static byte[] Transform(byte[] bytes, string accountTag, bool protect)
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
            if (!ok || output.Length is < 1 or > 4096 || output.Pointer == IntPtr.Zero)
                throw new LedgerStorageException("keyUnavailable");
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

    [StructLayout(LayoutKind.Sequential)]
    struct DataBlob(int length, IntPtr pointer)
    {
        internal int Length = length;
        internal IntPtr Pointer = pointer;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("crypt32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CryptProtectData(ref DataBlob input, IntPtr description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("crypt32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern IntPtr LocalFree(IntPtr memory);
}
