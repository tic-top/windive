using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

static class HistoryLedgerProbe
{
    const string Account = "ledger-fixture-e\u0301";
    const string Target = "https://ledger-fixture.invalid/a";
    const string OtherTarget = "https://ledger-fixture.invalid/b";
    const string Text = "mac-win fixture note 2cba92c6";
    const string Prompt = "mac-win fixture prompt 3e0ce8a7";
    const string Attachment = "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824";
    static readonly byte[] Key = Enumerable.Repeat((byte)41, 32).ToArray();
    static JsonObject Read => new() { ["type"] = "read", ["path"] = "notes.md" };

    static void ExerciseFailures(string file)
    {
        using var ledger = new HistoryLedger(file, Account, Key);
        var invalid = Change(0, "invalid-json", new JsonObject { ["type"] = "write", ["path"] = "notes.md", ["text"] = double.NaN });
        var retry = Change(0, "invalid-json", Write(Text));
        FailedUnavailable(ledger.Commit(Target, invalid));
        var wrongType = Change(0, "wrong-type", new JsonObject { ["type"] = "write", ["path"] = "notes.md", ["text"] = new JsonArray() });
        Check(Status(ledger.Commit(Target, wrongType)) == "rejected");
        JsonNode nested = new JsonArray();
        for (int depth = 0; depth < 1_000; depth++) nested = new JsonArray(nested);
        var tooDeep = Change(0, "invalid-json", new JsonObject { ["type"] = "write", ["path"] = "notes.md", ["text"] = nested });
        FailedUnavailable(ledger.Commit(Target, tooDeep));
        Check(ledger.Query(Target, Read)["revision"]?.GetValue<long>() == 0);
        Check(Status(ledger.Commit(Target, retry)) == "committed");
        ledger.Dispose();
        FailedUnavailable(ledger.Commit(Target, retry));
        Reject("unavailable", () => ledger.Query(Target, Read));
        Console.WriteLine("PASS .NET ledger invalid JSON rollback and closed ledger failures");
    }

    static void FailedUnavailable(JsonObject result) =>
        Check(Status(result) == "failed" && result["reason"]?.GetValue<string>() == "unavailable" &&
            !result.ContainsKey("revision") && !result.ContainsKey("snapshot") && !result.ContainsKey("updateId"));

    internal static void Run(string fixtures, bool failuresOnly = false)
    {
        ConfigureSQLite();
        var directory = Directory.CreateTempSubdirectory("windive-ledger-");
        try
        {
            ExerciseFailures(Path.Combine(directory.FullName, "failures.sqlite"));
            if (failuresOnly) return;
            KnownAnswer(fixtures, Path.Combine(directory.FullName, "v4.sqlite"));
            string file = Path.Combine(directory.FullName, "history.sqlite");
            Exercise(file);
            if (Assembly.GetExecutingAssembly().Location.Length != 0)
            {
                RecoverInterruptedExit(Path.Combine(directory.FullName, "interrupted.sqlite"));
                Console.WriteLine("PASS .NET SQLite v4 abrupt WAL recovery and durable receipt");
            }
            using var reopened = new HistoryLedger(file, Account, Key);
            Check(reopened.Query(Target, Read)["result"]?.GetValue<string>() == Text + " retained");
            Reject("authentication", () => { using var value = new HistoryLedger(file, "ledger-fixture-é", Key); });
            Reject("authentication", () => { using var value = new HistoryLedger(file, Account, new byte[32]); });
            Check(reopened.Query(OtherTarget, Read)["revision"]?.GetValue<long>() == 0);

            using var competitor = new HistoryLedger(file, Account, Key);
            string?[] statuses = new string?[2];
            Parallel.Invoke(
                () => statuses[0] = Status(reopened.Commit(OtherTarget, Change(0, "race-one", Write("other-1")))),
                () => statuses[1] = Status(competitor.Commit(OtherTarget, Change(0, "race-two", Write("other-2")))));
            Check(statuses.Contains("committed") && statuses.Contains("conflict"));
            Check(competitor.Query(OtherTarget, Read)["revision"]?.GetValue<long>() == 1);
            using var sql = new LedgerSQLite(file);
            sql.Execute("""
                CREATE TEMP TABLE fixture_ciphertexts AS SELECT * FROM state WHERE length(slot)=32;
                UPDATE state SET sealed=(SELECT sealed FROM fixture_ciphertexts WHERE fixture_ciphertexts.slot<>state.slot)
                WHERE length(slot)=32;
                """);
            Reject("authentication", () => reopened.Query(Target, Read));
            Check(reopened.Commit(Target, Change(2, "tampered", new JsonObject { ["type"] = "clear" }))
                ["reason"]?.GetValue<string>() == "authentication");

            string unrelated = Path.Combine(directory.FullName, "unrelated.sqlite");
            using var unrelatedDb = new LedgerSQLite(unrelated);
            unrelatedDb.Execute("CREATE TABLE unrelated(value); PRAGMA user_version=4");
            Reject("format", () => { using var value = new HistoryLedger(unrelated, Account, Key); });
            Console.WriteLine("PASS .NET SQLite v4 reopen, rollback at COMMIT, concurrent CAS, scope and key isolation, ciphertext authentication, database and WAL inspection");
        }
        finally { directory.Delete(recursive: true); }
    }

    static void KnownAnswer(string fixtures, string file)
    {
        var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(fixtures, "ledger-format", "known-answer.json")))!;
        using var sql = new LedgerSQLite(file);
        sql.Execute(fixture["legacySchema"]!.GetValue<string>());
        foreach (var row in new[] { fixture["marker"]!, fixture["row"]! })
            sql.Put(row["sealed"]!.Deserialize<byte[]>()!, row["slot"]!.Deserialize<byte[]>()!);

        byte[] slot = fixture["row"]!["slot"]!.Deserialize<byte[]>()!;
        byte[] aad = fixture["row"]!["aad"]!.Deserialize<byte[]>()!;
        Check(LedgerFormat.RowAAD(slot).AsSpan().SequenceEqual(aad));
        string target = fixture["target"]!.GetValue<string>();
        using var ledger = new HistoryLedger(file, fixture["account"]!.GetValue<string>(), fixture["key"]!.Deserialize<byte[]>()!);
        var stored = ledger.Query(target, Read);
        Check(stored["result"]?.GetValue<string>() == fixture["note"]!.GetValue<string>() && stored["revision"]?.GetValue<long>() == 1);
        var receipt = ledger.Commit(target, Change(1, "format-next", Write(Text)));
        Check(Status(receipt) == "committed" && !receipt.ContainsKey("snapshot"));

        int nonceBytes = fixture["format"]!["nonceBytes"]!.GetValue<int>();
        int tagBytes = fixture["format"]!["tagBytes"]!.GetValue<int>();
        byte[] sealedBytes = sql.Get(slot) ?? throw new Exception("Missing known-answer ledger row");
        byte[] plaintext = new byte[sealedBytes.Length - nonceBytes - tagBytes];
        using var aes = new AesGcm(fixture["encryptionKey"]!.Deserialize<byte[]>()!, tagBytes);
        aes.Decrypt(sealedBytes.AsSpan(0, nonceBytes), sealedBytes.AsSpan(nonceBytes, plaintext.Length),
            sealedBytes.AsSpan(sealedBytes.Length - tagBytes), plaintext, aad);
        var snapshot = JsonNode.Parse(plaintext);
        Check(snapshot?["files"]?["notes.md"]?.GetValue<string>() == Text && snapshot?["revision"]?.GetValue<long>() == 2);
        Console.WriteLine("PASS .NET SQLite v4 known-answer rows and v4 wire-compatible writes");
    }

    static void ConfigureSQLite()
    {
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            var context = AssemblyLoadContext.GetLoadContext(typeof(HistoryLedgerProbe).Assembly)!;
            var sqlite = new Lazy<IntPtr>(() => NativeLibrary.Load(OperatingSystem.IsMacOS() ? "/usr/lib/libsqlite3.dylib" : "libsqlite3.so.0"));
            context.ResolvingUnmanagedDll += (_, name) => name == "winsqlite3.dll" ? sqlite.Value : IntPtr.Zero;
        }
    }

    internal static void WriteAndExit(string file)
    {
        ConfigureSQLite();
        using var ledger = new HistoryLedger(file, Account, Key);
        Check(Status(ledger.Commit(Target, Change(0, "interrupted", Write(Text)))) == "committed");
        Environment.Exit(73);
    }

    static void RecoverInterruptedExit(string file)
    {
        var executable = Environment.ProcessPath ?? throw new Exception("Missing test executable");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--ledger-crash-fixture");
        start.ArgumentList.Add(file);
        using var process = Process.Start(start) ?? throw new Exception("Failed to start ledger fixture writer");
        if (!process.WaitForExit(15_000))
        {
            process.Kill();
            throw new Exception("Ledger fixture writer timed out");
        }
        Check(process.ExitCode == 73 && new FileInfo(file + "-wal").Length > 0);
        using var reopened = new HistoryLedger(file, Account, Key);
        Check(reopened.Query(Target, Read)["result"]?.GetValue<string>() == Text);
        var receipt = reopened.Commit(Target, Change(0, "interrupted", Write(Text)));
        Check(Status(receipt) == "duplicate" && receipt["revision"]?.GetValue<long>() == 1 && !receipt.ContainsKey("snapshot"));
    }

    static void Exercise(string file)
    {
        using var ledger = new HistoryLedger(file, Account, Key);
        using var staleWriter = new HistoryLedger(file, Account, Key);
        using var sql = new LedgerSQLite(file);
        Check(sql.Integer("PRAGMA user_version") == 4);
        Check(sql.Integer("SELECT count(*) FROM state") == 1);
        var history = new RealtimeHistory(Account, Target);
        history.BindSession("ledger-first");
        history.Receive(JsonSerializer.SerializeToElement(new { type = "session.created", session = new { id = "ledger-first" } }));
        history.RecordSelectedText(Prompt);
        var first = Change(0, "fixture-first", Write(Text),
            new JsonObject { ["type"] = "putAttachment", ["id"] = Attachment, ["data"] = "aGVsbG8=" },
            RealtimeHistory.LedgerMutation(history.MakeContinuation()!));
        var receipt = ledger.Commit(Target, first);
        Check(Status(receipt) == "committed" && !receipt.ContainsKey("snapshot"));
        Check(Status(staleWriter.Commit(Target, first)) == "duplicate");
        Check(Status(staleWriter.Commit(Target, Change(0, "stale", new JsonObject { ["type"] = "clear" }))) == "conflict");
        Check(RealtimeHistory.LedgerContinuation(staleWriter.Query(Target, new JsonObject { ["type"] = "search", ["query"] = Text })) == null);
        var saved = RealtimeHistory.LedgerContinuation(staleWriter.Query(Target, new JsonObject { ["type"] = "snapshot" }));
        Check(saved != null);
        var resumed = RealtimeHistory.Resume(saved!, Account, Target);
        resumed.BindSession("ledger-next");
        resumed.Receive(JsonSerializer.SerializeToElement(new { type = "session.created", session = new { id = "ledger-next" } }));
        Check(resumed.RecentPrompts.SequenceEqual([Prompt]));

        sql.Execute("""
            CREATE TABLE fixture_parents(id INTEGER PRIMARY KEY);
            CREATE TABLE fixture_children(id INTEGER REFERENCES fixture_parents(id) DEFERRABLE INITIALLY DEFERRED);
            CREATE TRIGGER fixture_failure AFTER INSERT ON state WHEN length(new.slot)=32
            BEGIN INSERT INTO fixture_children VALUES(1); END;
            """);
        var second = Change(1, "fixture-second", new JsonObject { ["type"] = "append", ["path"] = "notes.md", ["text"] = " retained" },
            new JsonObject { ["type"] = "deleteAttachment", ["id"] = Attachment });
        var failed = ledger.Commit(Target, second);
        Check(Status(failed) == "failed" && failed["reason"]?.GetValue<string>() == "sqlite" && !failed.ContainsKey("revision"));
        Check(staleWriter.Query(Target, Read)["result"]?.GetValue<string>() == Text);
        var attachmentQuery = new JsonObject { ["type"] = "attachment", ["id"] = Attachment };
        Check(staleWriter.Query(Target, attachmentQuery)["result"]?.GetValue<string>() == "aGVsbG8=");
        Check(sql.Integer("SELECT count(*) FROM fixture_children") == 0);
        sql.Execute("DROP TRIGGER fixture_failure; DROP TABLE fixture_children; DROP TABLE fixture_parents");
        Check(ledger.Commit(Target, second)["revision"]?.GetValue<long>() == 2);
        Check(staleWriter.Query(Target, attachmentQuery)["result"] == null);
        sql.Execute("PRAGMA wal_checkpoint(FULL)");
        foreach (string path in new[] { file, file + "-wal" })
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            Check(bytes.Length != 0);
            foreach (string secret in new[] { Account, Target, Text, Prompt, "notes.md", Attachment, "fixture-first", "aGVsbG8=" })
                Check(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)) < 0);
        }
    }

    static JsonObject Write(string text) => new() { ["type"] = "write", ["path"] = "notes.md", ["text"] = text };

    static JsonObject Change(long revision, string id, params JsonObject[] mutations) => new()
    {
        ["expectedRevision"] = revision, ["updateId"] = id, ["mutations"] = new JsonArray(mutations),
    };

    static string? Status(JsonObject response) => response["status"]?.GetValue<string>();

    static void Check(bool valid, [CallerLineNumber] int line = 0)
    {
        if (!valid) throw new Exception($"Ledger storage assertion failed at line {line}");
    }

    static void Reject(string reason, Action operation)
    {
        try { operation(); }
        catch (LedgerStorageException error) when (error.Reason == reason) { return; }
        throw new Exception($"Expected ledger storage error {reason}");
    }
}
