using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal sealed class LedgerStorageException(string reason, int code = 0) : IOException(code == 0 ? reason : $"{reason} ({code})")
{
    internal string Reason { get; } = reason;
}

internal sealed record LedgerFormat(int ApplicationId, int UserVersion, string InitializeSQL, string ReadSQL,
    string WriteSQL, byte[] MarkerSlot, byte[] MarkerAAD, int KeyBytes, int NonceBytes, int TagBytes,
    byte[] EncryptionLabel, byte[] IndexLabel)
{
    static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static LedgerFormat Load() =>
        RealtimeHistory.LedgerCall(new JsonObject { ["op"] = "ledgerFormat" }).Deserialize<LedgerFormat>(JsonOptions)
        ?? throw new LedgerStorageException("format");

    internal static byte[] RowAAD(byte[] slot)
    {
        var result = RealtimeHistory.LedgerCall(new JsonObject { ["op"] = "ledgerRowAAD", ["slot"] = Convert.ToBase64String(slot) });
        return result["aad"]?.Deserialize<byte[]>() ?? throw new LedgerStorageException("format");
    }
}

internal sealed class HistoryLedger : IDisposable
{
    static readonly UTF8Encoding Utf8 = new(false, true);
    readonly string accountId;
    readonly LedgerFormat format;
    readonly LedgerSQLite db;
    readonly LedgerCipher cipher;
    readonly object gate = new();
    bool disposed;

    internal static string AccountTag(string accountId)
    {
        var result = RealtimeHistory.LedgerCall(new JsonObject { ["op"] = "ledgerScope", ["account"] = accountId, ["target"] = "ledger" });
        return result["accountTag"]?.GetValue<string>() ?? throw new LedgerStorageException("invalidRequest");
    }

    internal static HistoryLedger Open(string database, string accountId, LedgerKeyStore keys)
    {
        var key = keys.Load(AccountTag(accountId));
        try { return new HistoryLedger(database, accountId, key); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal HistoryLedger(string database, string accountId, byte[] key)
    {
        _ = AccountTag(accountId);
        this.accountId = accountId;
        format = LedgerFormat.Load();
        cipher = new LedgerCipher(key, format);
        try
        {
            db = new LedgerSQLite(database, format);
            try
            {
                db.Execute("PRAGMA trusted_schema=OFF; PRAGMA foreign_keys=ON; PRAGMA synchronous=FULL");
                db.Execute("BEGIN IMMEDIATE");
                OpenAccount();
                db.Execute("COMMIT");
                db.Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL");
            }
            catch { db.Dispose(); throw; }
        }
        catch { cipher.Dispose(); throw; }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            db.Dispose();
            cipher.Dispose();
        }
    }

    void OpenAccount()
    {
        int id = db.Integer("PRAGMA application_id");
        int version = db.Integer("PRAGMA user_version");
        byte[] account = Utf8.GetBytes(accountId);
        byte[] slot = format.MarkerSlot;
        if (id == 0 && version == 0 && db.Integer("SELECT count(*) FROM sqlite_master") == 0)
        {
            db.Execute(format.InitializeSQL);
            db.Put(cipher.Seal(account, format.MarkerAAD), slot);
            return;
        }
        if (id != format.ApplicationId || version != format.UserVersion || db.Get(slot) is not { } marker)
            throw new LedgerStorageException("format");
        if (!cipher.Open(marker, format.MarkerAAD).AsSpan().SequenceEqual(account))
            throw new LedgerStorageException("authentication");
    }

    internal JsonObject Query(string target, JsonObject query, long? taskId = null)
    {
        lock (gate)
        {
            EnsureOpen();
            byte[] slot = ScopeSlot(target);
            return Invoke("ledgerQuery", target, taskId, slot, LedgerFormat.RowAAD(slot), "query", query);
        }
    }

    internal JsonObject Commit(string target, JsonObject change, long? taskId = null)
    {
        lock (gate)
        {
            try
            {
                EnsureOpen();
                byte[] slot = ScopeSlot(target);
                byte[] aad = LedgerFormat.RowAAD(slot);
                db.Execute("BEGIN IMMEDIATE");
                try
                {
                    var result = Invoke("ledgerCommit", target, taskId, slot, aad, "change", change);
                    if (result["status"]?.GetValue<string>() == "committed")
                    {
                        string snapshot = result["snapshot"]?.GetValue<string>() ?? throw new LedgerStorageException("format");
                        db.Put(cipher.Seal(Utf8.GetBytes(snapshot), aad), slot);
                        result.Remove("snapshot");
                    }
                    db.Execute("COMMIT");
                    return result;
                }
                catch
                {
                    try { db.Execute("ROLLBACK"); }
                    catch (LedgerStorageException) { }
                    throw;
                }
            }
            catch (LedgerStorageException error) { return new JsonObject { ["status"] = "failed", ["reason"] = error.Reason }; }
            catch (Exception error) when (error is InvalidDataException or CryptographicException)
            { return new JsonObject { ["status"] = "failed", ["reason"] = "unavailable" }; }
        }
    }

    void EnsureOpen()
    {
        if (disposed) throw new LedgerStorageException("unavailable");
    }

    byte[] ScopeSlot(string target)
    {
        var result = RealtimeHistory.LedgerCall(new JsonObject { ["op"] = "ledgerScope", ["account"] = accountId, ["target"] = target });
        string token = result["scopeToken"]?.GetValue<string>() ?? throw new LedgerStorageException("invalidRequest");
        return cipher.Slot(Convert.FromBase64String(token));
    }

    JsonObject Invoke(string op, string target, long? taskId, byte[] slot, byte[] aad, string field, JsonObject input)
    {
        var request = new JsonObject { ["op"] = op, ["account"] = accountId, ["target"] = target,
            ["taskId"] = taskId, [field] = input.DeepClone() };
        if (db.Get(slot) is { } sealedBytes)
        {
            try { request["snapshot"] = Utf8.GetString(cipher.Open(sealedBytes, aad)); }
            catch (DecoderFallbackException) { throw new LedgerStorageException("format"); }
        }
        return RealtimeHistory.LedgerCall(request);
    }

    sealed class LedgerCipher : IDisposable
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
}
