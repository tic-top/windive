using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

internal sealed class TaskStorage : IDisposable
{
    internal sealed record Table(byte[] AadPrefix, string List, string Read, string Write, string Delete);
    internal sealed record Contract(LedgerFormat Format, Table Rows, Table Blobs, string File, string KeyTag, byte[] Owner);

    internal sealed record Rule(string Suffix, string[] Sidecars, string KeptMarker, string ResetMarker, string KeyLock, string Sql)
    {
        internal bool IsKept(string directory) => File.Exists(Path.Combine(directory, KeptMarker));

        internal void Remove(string file)
        {
            foreach (var path in Sidecars.Select(sidecar => file + sidecar).Append(file)) File.Delete(path);
        }

        internal FileStream? LockKeys(string directory)
        {
            for (long deadline = Environment.TickCount64 + 1000; ; Thread.Sleep(10))
            {
                try { return Claim(Path.Combine(directory, KeyLock)); }
                catch (IOException error) when (IsShared(error))
                {
                    if (Environment.TickCount64 >= deadline) return null;
                }
            }
        }

        bool ReleaseLocks(string directory) => Directory.GetFiles(directory)
            .Where(name => name.EndsWith(Suffix + ".lock", StringComparison.Ordinal))
            .All(name => Discard(name[..^".lock".Length]));

        bool Discard(string file)
        {
            try
            {
                using var turn = Claim(file + ".lock", FileOptions.DeleteOnClose);
                Remove(file);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        }

        internal void Forget(string directory)
        {
            if (!Directory.Exists(directory)) return;
            Exception? failure = null;
            FileStream? held = null;
            Attempt(() => held = LockKeys(directory));
            using var keys = held;
            bool gone = keys != null;
            Attempt(() => File.Delete(Path.Combine(directory, KeptMarker)));
            foreach (var file in Directory.GetFileSystemEntries(directory).Where(name => name.EndsWith(Suffix, StringComparison.Ordinal)))
            {
                try
                {
                    using var db = new LedgerSQLite(file);
                    db.Execute(Sql);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Attempt(() => Remove(file)); }
                Attempt(() => File.Delete(file + ResetMarker));
                gone &= failure == null && Discard(file);
            }
            if (failure == null && gone) Attempt(() =>
            {
                if (ReleaseLocks(directory)) LedgerKeyStore.Forget(directory);
            });
            if (failure != null) throw new IOException(failure.Message, failure);

            void Attempt(Action work)
            {
                try { work(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failure = error; }
            }
        }
    }

    const int Corrupt = 11, NotDatabase = 26;
    readonly object gate = new();
    readonly Contract contract;
    readonly Rule rule;
    readonly LedgerCipher cipher;
    readonly string file;
    LedgerSQLite? db;
    FileStream? turn;
    Task writes = Task.CompletedTask;
    volatile bool failed;
    Exception? cause;
    bool disposed;

    internal bool HasFailed => failed;
    internal Exception? Cause => failed ? cause : null;
    internal bool HasReset => File.Exists(ResetMark);
    string ResetMark => file + rule.ResetMarker;

    internal TaskStorage(Contract contract, Rule rule, TaskLedger.Location location)
    {
        (this.contract, this.rule) = (contract, rule);
        Directory.CreateDirectory(location.Directory);
        using var keys = rule.LockKeys(location.Directory) ?? throw new LedgerStorageException("keyUnavailable");
        var key = location.Key(contract.KeyTag);
        try { cipher = new(key, contract.Format); }
        finally { CryptographicOperations.ZeroMemory(key); }
        file = Path.Combine(location.Directory, contract.File);
        try
        {
            try { turn = Claim(file + ".lock"); }
            catch (IOException error) when (IsShared(error)) { throw new TaskLedger.Refused("otherWriter"); }
            try { db = Open(); }
            catch (LedgerStorageException error) when (IsDamaged(error)) { Reset(); }
            File.WriteAllBytes(Path.Combine(location.Directory, rule.KeptMarker), []);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    static FileStream Claim(string path, FileOptions options = FileOptions.None) =>
        new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, options);

    static bool IsShared(IOException error) => OperatingSystem.IsWindows()
        ? (error.HResult & 0xffff) is 32 or 33
        : error.HResult is 11 or 35;

    internal static bool IsDamaged(LedgerStorageException error) =>
        error.Reason == "sqlite" && (error.Code & 0xff) is (Corrupt or NotDatabase);

    internal void ResetShown()
    {
        try { File.Delete(ResetMark); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal void Reset()
    {
        FinishWrites();
        db?.Dispose();
        db = null;
        File.WriteAllBytes(ResetMark, []);
        try { rule.Remove(file); }
        catch
        {
            ResetShown();
            throw;
        }
        db = Open();
    }

    internal JsonObject Rows()
    {
        FinishWrites();
        cause = null;
        failed = false;
        var rows = new JsonObject();
        foreach (var (slot, sealedBytes) in db?.List(contract.Rows.List) ?? [])
        {
            var (name, value) = Decode(sealedBytes, slot);
            if (!cipher.Slot(Encoding.UTF8.GetBytes(name)).AsSpan().SequenceEqual(slot)) throw new LedgerStorageException("format");
            rows[name] = value;
        }
        return rows;
    }

    internal void Save(JsonObject change)
    {
        lock (gate) writes = writes.ContinueWith(_ =>
        {
            if (db is not { } opened || failed) return;
            try { Persist(change, opened); }
            catch (Exception error)
            {
                cause = error;
                failed = true;
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    internal void FinishWrites()
    {
        Task pending;
        lock (gate) pending = writes;
        pending.Wait();
    }

    internal byte[]? Blob(string id)
    {
        FinishWrites();
        byte[] slot = BlobSlot(id);
        return db?.Get(slot, contract.Blobs.Read) is { } sealedBytes
            ? cipher.Open(sealedBytes, [.. contract.Blobs.AadPrefix, .. slot]) : null;
    }

    internal void Forget()
    {
        failed = true;
        FinishWrites();
        db?.Dispose();
        db = null;
    }

    internal void Close()
    {
        FinishWrites();
        db?.Dispose();
        db = null;
        turn?.Dispose();
        turn = null;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Close();
        cipher.Dispose();
    }

    LedgerSQLite Open()
    {
        var opened = new LedgerSQLite(file);
        try
        {
            opened.Execute("PRAGMA trusted_schema=OFF; PRAGMA secure_delete=ON; PRAGMA synchronous=FULL");
            Transaction(opened, () =>
            {
                try { opened.OpenAccount(contract.Owner, cipher, contract.Format); }
                catch (LedgerStorageException error) when (error.Reason == "authentication")
                {
                    File.WriteAllBytes(ResetMark, []);
                    opened.Execute("DELETE FROM rows; DELETE FROM blobs");
                    opened.Put(cipher.Seal(contract.Owner, contract.Format.MarkerAAD), contract.Format.MarkerSlot,
                        contract.Format.WriteSQL);
                }
            });
            opened.Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL");
            return opened;
        }
        catch
        {
            opened.Dispose();
            throw;
        }
    }

    void Persist(JsonObject change, LedgerSQLite opened) => Transaction(opened, () =>
    {
        if (Row(opened, change["head"]!.GetValue<string>()) != change["expect"]?.GetValue<string>())
            throw new LedgerStorageException("invalidRequest");
        foreach (var (name, value) in change["put"]!.AsObject())
        {
            byte[] slot = cipher.Slot(Encoding.UTF8.GetBytes(name));
            var plain = Encoding.UTF8.GetBytes(new JsonArray(name, value!.GetValue<string>()).ToJsonString());
            opened.Put(cipher.Seal(plain, [.. contract.Rows.AadPrefix, .. slot]), slot, contract.Rows.Write);
        }
        foreach (var name in change["delete"]!.AsArray())
            opened.Delete(cipher.Slot(Encoding.UTF8.GetBytes(name!.GetValue<string>())), contract.Rows.Delete);
        foreach (var (id, encoded) in change["blobs"]!.AsObject())
        {
            byte[] slot = BlobSlot(id);
            opened.Put(cipher.Seal(Convert.FromBase64String(encoded!.GetValue<string>()), [.. contract.Blobs.AadPrefix, .. slot]),
                slot, contract.Blobs.Write);
        }
        foreach (var id in change["deleteBlobs"]!.AsArray())
            opened.Delete(BlobSlot(id!.GetValue<string>()), contract.Blobs.Delete);
    });

    string? Row(LedgerSQLite opened, string name)
    {
        byte[] slot = cipher.Slot(Encoding.UTF8.GetBytes(name));
        return opened.Get(slot, contract.Rows.Read) is { } sealedBytes ? Decode(sealedBytes, slot).Value : null;
    }

    (string Name, string Value) Decode(byte[] sealedBytes, byte[] slot)
    {
        try
        {
            var row = JsonNode.Parse(cipher.Open(sealedBytes, [.. contract.Rows.AadPrefix, .. slot]))!.AsArray();
            return (row[0]!.GetValue<string>(), row[1]!.GetValue<string>());
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            throw new LedgerStorageException("format");
        }
    }

    byte[] BlobSlot(string id) => cipher.Slot(Encoding.UTF8.GetBytes("blob/" + id));

    static void Transaction(LedgerSQLite opened, Action work)
    {
        opened.Execute("BEGIN IMMEDIATE");
        try
        {
            work();
            opened.Execute("COMMIT");
        }
        catch
        {
            try { opened.Execute("ROLLBACK"); }
            catch (LedgerStorageException) { }
            throw;
        }
    }
}
