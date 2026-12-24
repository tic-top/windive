using System.Security.Cryptography;

internal sealed class LedgerStorageException(string reason, int code = 0) : IOException(code == 0 ? reason : $"{reason} ({code})")
{
    internal string Reason { get; } = reason;
    internal int Code { get; } = code;
}

internal sealed record LedgerFormat(int ApplicationId, int UserVersion, string InitializeSQL, string ReadSQL,
    string WriteSQL, byte[] MarkerSlot, byte[] MarkerAAD, int KeyBytes, int NonceBytes, int TagBytes,
    byte[] EncryptionLabel, byte[] IndexLabel);

internal sealed class LedgerCipher : IDisposable
{
    readonly int nonceSize, tagSize;
    readonly byte[] encryption;
    readonly byte[] index;

    internal LedgerCipher(byte[] key, LedgerFormat format)
    {
        if (key.Length != format.KeyBytes) throw new LedgerStorageException("keyUnavailable");
        nonceSize = format.NonceBytes;
        tagSize = format.TagBytes;
        encryption = HMACSHA256.HashData(key, format.EncryptionLabel);
        index = HMACSHA256.HashData(key, format.IndexLabel);
    }

    internal byte[] Slot(byte[] scope) => HMACSHA256.HashData(index, scope);

    internal byte[] Seal(byte[] data, byte[] aad)
    {
        var result = new byte[nonceSize + data.Length + tagSize];
        var nonce = result.AsSpan(0, nonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(encryption, tagSize);
        aes.Encrypt(nonce, data, result.AsSpan(nonceSize, data.Length), result.AsSpan(nonceSize + data.Length), aad);
        return result;
    }

    internal byte[] Open(byte[] data, byte[] aad)
    {
        if (data.Length < nonceSize + tagSize) throw new LedgerStorageException("authentication");
        var result = new byte[data.Length - nonceSize - tagSize];
        using var aes = new AesGcm(encryption, tagSize);
        try { aes.Decrypt(data.AsSpan(0, nonceSize), data.AsSpan(nonceSize, result.Length), data.AsSpan(data.Length - tagSize), result, aad); }
        catch (CryptographicException) { throw new LedgerStorageException("authentication"); }
        return result;
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(encryption);
        CryptographicOperations.ZeroMemory(index);
    }
}
