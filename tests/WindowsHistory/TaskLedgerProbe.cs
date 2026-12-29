using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

static class TaskLedgerProbe
{
    const string Account = "tasks-fixture";
    const string Target = "https://tasks-fixture.invalid/realtime/sd";
    const string Secret = "synthetic ledger title 7f1c";

    sealed class StepClock : TimeProvider
    {
        internal double Seconds = 1_000_000_000;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks((long)(Seconds * TimeSpan.TicksPerSecond));
    }

    static void Check(bool valid, string message = "", [CallerLineNumber] int line = 0)
    {
        if (!valid) throw new Exception($"Task ledger assertion failed at line {line}: {message}");
    }

    static TaskLedger.Location Folder(byte key = 43) =>
        new(Path.Combine(Path.GetTempPath(), "openskydive-tasks-" + Guid.NewGuid().ToString("N")), _ => Enumerable.Repeat(key, 32).ToArray());

    static TaskLedger Open(TaskLedger.Location location, StepClock clock, string account = Account) => new(location, account, Target, clock);

    internal static void Run(string fixtures)
    {
        if (!OperatingSystem.IsWindows())
            AssemblyLoadContext.GetLoadContext(typeof(TaskLedgerProbe).Assembly)!.ResolvingUnmanagedDll += (_, name) => name == "winsqlite3.dll"
                ? NativeLibrary.Load(OperatingSystem.IsMacOS() ? "/usr/lib/libsqlite3.dylib" : "libsqlite3.so.0")
                : IntPtr.Zero;
        int count = Replay(fixtures);
        KnownAnswer(Path.Combine(fixtures, "storage-format", "known-answer.json"));
        Storage();
        Damage();
        Keys();
        Timing();
        Console.WriteLine($"PASS {count} task store fixtures through the encrypted .NET ledger; stored format, reopen, writer lock, fencing, forgetting, damaged files, failed writes and lost keys");
    }

    static JsonNode? Expand(JsonNode? value)
    {
        if (value is JsonObject map)
        {
            if (map["$repeat"] is JsonArray spec)
                return string.Concat(Enumerable.Repeat(spec[0]!.GetValue<string>(), spec[1]!.GetValue<int>()));
            if (map["$join"] is JsonArray parts) return string.Concat(parts.Select(part => Expand(part)!.GetValue<string>()));
            return new JsonObject(map.Select(pair => KeyValuePair.Create(pair.Key, Expand(pair.Value))));
        }
        return value is JsonArray list ? new JsonArray(list.Select(Expand).ToArray()) : value?.DeepClone();
    }

    static bool Covers(JsonNode? expected, JsonNode? found) => (expected, found) switch
    {
        (JsonObject a, JsonObject b) => a.All(pair => Covers(pair.Value, b[pair.Key])),
        (JsonArray a, JsonArray b) => a.Count == b.Count && a.Zip(b).All(pair => Covers(pair.First, pair.Second)),
        _ => JsonNode.DeepEquals(expected, found) || expected is JsonValue x && found is JsonValue y &&
            double.TryParse(x.ToJsonString(), out var first) && double.TryParse(y.ToJsonString(), out var second) && first == second
    };

    static int Replay(string fixtures)
    {
        int count = 0;
        foreach (var file in Directory.GetFiles(fixtures, "*.json"))
        {
            foreach (var item in JsonNode.Parse(File.ReadAllText(file))!["cases"]!.AsArray())
            {
                var steps = item!["steps"]!.AsArray();
                if (steps.Any(step => step!["commit"]?.GetValue<bool>() == false)) continue;
                var location = Folder();
                try { Replay(steps, $"{Path.GetFileName(file)}/{item["name"]}", location); }
                finally { Directory.Delete(location.Directory, true); }
                count++;
            }
        }
        Check(count >= 50, $"{count} cases");
        return count;
    }

    static void Replay(JsonArray steps, string label, TaskLedger.Location location)
    {
        var clock = new StepClock();
        var ledger = Open(location, clock);
        try
        {
            foreach (var (step, index) in steps.Select((step, index) => (step!, index)))
            {
                clock.Seconds = step["now"]?.GetValue<double>() ?? 1_000_000_000;
                var request = Expand(step["request"])!.AsObject();
                string op = request["op"]!.GetValue<string>(), name = $"{label} step {index}";
                JsonObject response;
                if (op == "load")
                {
                    ledger.Dispose();
                    ledger = Open(location, clock);
                    response = ledger.Respond("state");
                }
                else response = ledger.Respond(op, request);
                foreach (var key in new[] { "ok", "error", "replies", "state" })
                    if (step.AsObject().TryGetPropertyValue(key, out var expected))
                        Check(Covers(Expand(expected), response[key]), $"{name} {key}: {response[key]?.ToJsonString()}");
                if (step["error"] == null) Check(response["error"] == null, $"{name}: {response["error"]}");
                if (step.AsObject().TryGetPropertyValue("settled", out var settled))
                    Check(Covers(Expand(settled), response["settled"]), $"{name} settled: {response["settled"]?.ToJsonString()}");
                if (step["page"] is { } page)
                {
                    var bytes = response["replies"]!.AsArray().SelectMany(reply => Convert.FromBase64String(reply!["data"]!.GetValue<string>())).ToArray();
                    Check(Covers(Expand(page), JsonNode.Parse(bytes)), $"{name} page");
                }
            }
            if (steps.Any(step => step!["request"]!["op"]!.GetValue<string>() == "forget")) return;
            var before = ledger.Respond("state")["state"]!;
            ledger.Dispose();
            ledger = Open(location, clock);
            var after = ledger.Respond("state")["state"]!;
            foreach (var key in new[] { "revision", "tasks", "items", "files", "writer" })
                Check(Covers(before[key], after[key]), $"{label} reopened {key}");
        }
        finally { ledger.Dispose(); }
    }

    internal static JsonObject Update(string id, int revision, int task) => new()
    {
        ["type"] = "memory.update", ["event_id"] = "e", ["update"] = new JsonObject
        {
            ["update_id"] = id, ["base_revision"] = revision, ["next_task_id"] = task + 1,
            ["upsert_tasks"] = new JsonArray(new JsonObject
            {
                ["id"] = task, ["title"] = Secret, ["request"] = "r", ["source"] = "typed", ["state"] = "active",
                ["hidden"] = false, ["created"] = 999_999_000
            }),
            ["delete_task_ids"] = new JsonArray(), ["upsert_files"] = new JsonArray(), ["delete_file_ids"] = new JsonArray(),
            ["upsert_items"] = new JsonArray(), ["delete_item_ids"] = new JsonArray()
        }
    };

    static void Receipt(IReadOnlyList<object> replies, string update, string outcome, int revision, string? reason = null, [CallerLineNumber] int line = 0)
    {
        var reply = JsonSerializer.SerializeToNode(replies.First())!.AsObject();
        Check(reply["type"]?.GetValue<string>() == "memory.updated" && reply["update_id"]?.GetValue<string>() == update &&
            reply["outcome"]?.GetValue<string>() == outcome && reply["revision"]?.GetValue<int>() == revision &&
            reply["reason"]?.GetValue<string>() == reason && Guid.TryParse(reply["event_id"]?.GetValue<string>(), out _),
            $"{line}: {reply.ToJsonString()}");
    }

    static TaskLedger.Refused Refuses(string reason, Action work, [CallerLineNumber] int line = 0)
    {
        try { work(); }
        catch (TaskLedger.Refused error) when (error.Reason == reason) { return error; }
        throw new Exception($"Expected {reason} at line {line}");
    }

    static void KnownAnswer(string path)
    {
        var fixture = JsonNode.Parse(File.ReadAllText(path))!;
        var location = Folder(fixture["keyByte"]!.GetValue<byte>());
        Directory.CreateDirectory(location.Directory);
        try
        {
            Execute(Path.Combine(location.Directory, fixture["contract"]!["file"]!.GetValue<string>()), fixture["sql"]!.GetValue<string>());
            using var ledger = new TaskLedger(location, fixture["account"]!.GetValue<string>(), fixture["target"]!.GetValue<string>(), new StepClock());
            Check(!ledger.HasReset && ledger.Tasks.Single()!["title"]!.GetValue<string>() == fixture["title"]!.GetValue<string>(), "a stored database stays readable");
            ledger.Start();
            var served = JsonSerializer.SerializeToNode(ledger.Receive(new JsonObject
            {
                ["type"] = "memory.attachment.request", ["event_id"] = "e", ["transfer_id"] = "t", ["attachment_id"] = fixture["attachment"]!["id"]!.GetValue<string>()
            }))!.AsArray();
            Check(served.Single()!["data"]?.GetValue<string>() == fixture["attachment"]!["data"]!.GetValue<string>(), "a stored attachment stays readable");
        }
        finally { Directory.Delete(location.Directory, true); }
    }

    static void Storage()
    {
        var location = Folder();
        var crashed = Folder();
        var clock = new StepClock();
        Directory.CreateDirectory(crashed.Directory);
        try
        {
            var ledger = Open(location, clock);
            ledger.Start();
            Refuses("otherWriter", () => Open(location, clock).Dispose());
            using (var other = Open(location, clock, "tasks-other")) Check(other.Tasks.Count == 0);
            Receipt(ledger.Receive(Update("one", 0, 1)), "one", "committed", 1);
            ledger.FinishWrites();
            Check(TaskLedger.IsKept(location.Directory));
            foreach (var file in Directory.GetFiles(location.Directory).Where(name => !name.EndsWith(".lock", StringComparison.Ordinal)))
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
                Check(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Secret)) < 0 && bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Account)) < 0, file);
                File.WriteAllBytes(Path.Combine(crashed.Directory, Path.GetFileName(file)), bytes);
            }
            Check(Directory.GetFiles(crashed.Directory, "*.sqlite-wal").Any(log => new FileInfo(log).Length > 0), "the crashed copy keeps its log");
            using (var recovered = Open(crashed, clock)) Check(!recovered.HasReset && recovered.Tasks.Count == 1, "a crash keeps committed tasks");
            ledger.Dispose();
            ledger = Open(location, clock);
            Check(ledger.Tasks.Count == 1);
            ledger.Start();
            Check(ledger.Respond("state")["state"]!["revision"]!.GetValue<int>() == 2);
            ledger.FinishWrites();
            TaskLedger.Forget(location.Directory);
            Check(!TaskLedger.IsKept(location.Directory));
            ledger.Receive(Update("two", 2, 2));
            ledger.FinishWrites();
            var cleared = Refuses("notOpen", () => ledger.Receive(Update("three", 3, 3)));
            Check(cleared.InnerException is LedgerStorageException { Reason: "invalidRequest" }, $"the failed write is the cause: {cleared.InnerException}");
            ledger.Start();
            Check(ledger.Tasks.Count == 0);
            ledger.Receive(Update("three", 0, 1));
            ledger.End();
            using (var reopened = Open(location, clock)) Check(reopened.Tasks.Count == 1);
            using (var otherKey = Open(location with { Key = _ => Enumerable.Repeat((byte)44, 32).ToArray() }, clock))
                Check(otherKey.Tasks.Count == 0);
            ledger.Dispose();
        }
        finally
        {
            Directory.Delete(location.Directory, true);
            Directory.Delete(crashed.Directory, true);
        }
    }

    static string Store(TaskLedger.Location location) => Directory.GetFiles(location.Directory, "*.sqlite").Single();

    static void Execute(string file, string sql)
    {
        using var db = new LedgerSQLite(file);
        db.Execute(sql);
    }

    static int Revision(TaskLedger ledger) => ledger.Respond("state")["state"]!["revision"]!.GetValue<int>();

    static void Damage()
    {
        var location = Folder();
        var clock = new StepClock();
        try
        {
            var ledger = Open(location, clock);
            ledger.Start();
            Receipt(ledger.Receive(Update("one", 0, 1)), "one", "committed", 1);
            Check(!ledger.Holding, "nothing is held once the receipt is out");
            ledger.FinishWrites();
            Receipt(ledger.Receive(Update("one", 0, 1)), "one", "committed", 1);
            string file = Store(location);
            Execute(file, "CREATE TRIGGER stop BEFORE INSERT ON rows BEGIN SELECT RAISE(ABORT, 'stop'); END");
            Receipt(ledger.Receive(Update("two", 1, 2)), "two", "rejected", 1, "storage_failure");
            ledger.FinishWrites();
            var stopped = Refuses("notOpen", () => ledger.Receive(Update("three", 2, 3)));
            Check(stopped.InnerException is LedgerStorageException { Reason: "sqlite" }, $"the failed write is the cause: {stopped.InnerException}");
            Execute(file, "DROP TRIGGER stop");
            ledger.Start();
            Check(Revision(ledger) == 1 && ledger.Tasks.Single()!["state"]!.GetValue<string>() == "active", "a failed write is not a crash");
            var conflict = Refuses("invalidRevision", () => ledger.Receive(Update("late", 0, 5)));
            Receipt(conflict.Replies, "late", "rejected", 1, "revision_conflict");
            ledger.Start();
            Receipt(ledger.Receive(Update("two", 1, 2)), "two", "committed", 2);
            ledger.Dispose();
            ledger = Open(location, clock);
            Check(ledger.Tasks.Count == 2);
            ledger.Dispose();

            Execute(file, "UPDATE rows SET sealed = zeroblob(64) WHERE slot = (SELECT slot FROM rows LIMIT 1)");
            ledger = Open(location, clock);
            Check(ledger.HasReset && ledger.Tasks.Count == 0, "a damaged row empties the store");
            ledger.Dispose();
            ledger = Open(location, clock);
            Check(ledger.HasReset, "a rebuild is remembered until it was shown");
            var notice = new TasksNotice();
            notice.Failed(ledger);
            notice.Failed();
            Check(notice.Take().SequenceEqual(["notice.tasksReset", "notice.tasksUnavailable"]) && notice.Take().Count == 0 && !ledger.HasReset,
                "a rebuilt store that then fails tells both, once");
            ledger.Start();
            ledger.Receive(Update("one", 0, 1));
            ledger.Dispose();
            using (var reopened = Open(location, clock)) Check(!reopened.HasReset && reopened.Tasks.Count == 1);
            File.WriteAllText(file, string.Concat(Enumerable.Repeat("damaged ", 1024)));
            ledger = Open(location, clock);
            Check(ledger.HasReset, "a damaged file is reported");
            ledger.ResetShown();
            ledger.Start();
            ledger.Receive(Update("one", 0, 1));
            Check(ledger.Tasks.Count == 1, "a damaged file is replaced");
            ledger.Dispose();
            using (var other = Open(location with { Key = _ => Enumerable.Repeat((byte)44, 32).ToArray() }, clock))
                Check(other.HasReset && other.Tasks.Count == 0, "a lost key empties the store and is reported");

            string damaged = Path.Combine(location.Directory, "000.sqlite"), stuck = Path.Combine(location.Directory, "001.sqlite");
            foreach (var name in new[] { damaged, damaged + "-wal", damaged + "-shm" }) File.WriteAllText(name, new string('x', 4096));
            TaskLedger.Forget(location.Directory);
            Check(!Directory.GetFiles(location.Directory, "000.sqlite*").Any(), "a file that cannot be cleared is deleted");
            File.WriteAllText(damaged, new string('x', 4096));
            Directory.CreateDirectory(damaged + "-wal/inside");
            Refuses(() => TaskLedger.Forget(location.Directory), "a log that stays is reported");
            Check(File.Exists(damaged), "the file stays until its logs are gone");
            Directory.Delete(damaged + "-wal", true);
            TaskLedger.Forget(location.Directory);
            Check(!Directory.GetFiles(location.Directory, "000.sqlite*").Any(), "the next clearing finds the leftover");
            using (var cleared = Open(location, clock)) Check(cleared.Tasks.Count == 0, "the other store is cleared");
            using (var filled = Open(location, clock))
            {
                filled.Start();
                filled.Receive(Update("one", 0, 1));
            }
            Directory.CreateDirectory(Path.Combine(stuck, "inside"));
            Refuses(() => TaskLedger.Forget(location.Directory), "a file that stays is reported");
            using (var cleared = Open(location, clock)) Check(cleared.Tasks.Count == 0, "the store after the stuck file is cleared");

            if (OperatingSystem.IsWindows()) return;
            File.Delete(file + ".lock");
            File.CreateSymbolicLink(file + ".lock", file + ".lock");
            try { Open(location, clock).Dispose(); }
            catch (IOException error) when (error is not TaskLedger.Refused) { return; }
            throw new Exception("An unreadable lock file must not read as another session");
        }
        finally { Directory.Delete(location.Directory, true); }
    }

    static void Refuses(Action work, string reason)
    {
        try { work(); }
        catch (IOException) { return; }
        throw new Exception(reason);
    }

    static void Keys()
    {
        string directory = Folder().Directory, tag = new('a', 64), path = Path.Combine(directory, tag + ".dpapi");
        static byte[] Protect(byte[] bytes, string _, bool protect) => protect ? [1, .. bytes]
            : bytes[0] == 1 ? bytes[1..] : throw new LedgerStorageException("keyDamaged");
        var keys = new LedgerKeyStore(directory, Protect);
        try
        {
            var first = keys.LoadOrCreate(tag);
            Check(first.Length == 32 && keys.LoadOrCreate(tag).AsSpan().SequenceEqual(first));
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                try
                {
                    keys.LoadOrCreate(tag);
                    throw new Exception("A key file in use must not be replaced");
                }
                catch (LedgerStorageException error) { Check(error.Reason == "keyUnavailable", error.Reason); }
            }
            Check(keys.LoadOrCreate(tag).AsSpan().SequenceEqual(first), "a key file in use is kept");
            File.WriteAllBytes(path, [2, 3]);
            var second = keys.LoadOrCreate(tag);
            Check(!second.AsSpan().SequenceEqual(first) && keys.LoadOrCreate(tag).AsSpan().SequenceEqual(second), "an unreadable key is replaced");
            Check(LedgerKeyStore.IsDamage(13) && LedgerKeyStore.IsDamage(unchecked((int)0x80090005)), "damage codes");
            foreach (int code in new[] { 0, 5, 1168, unchecked((int)0x8009000b), unchecked((int)0x8009002d) })
                Check(!LedgerKeyStore.IsDamage(code), $"0x{code:x8} is a passing failure");

            var clock = new StepClock();
            using (var ledger = Open(new(directory, keys.LoadOrCreate), clock))
            {
                ledger.Start();
                ledger.Receive(Update("one", 0, 1));
            }
            string key = Directory.GetFiles(directory, "*.dpapi").Single(file => file != path);
            var stored = File.ReadAllBytes(key);
            var failing = new LedgerKeyStore(directory, (_, _, _) => throw new LedgerStorageException("keyUnavailable", unchecked((int)0x8009000b)));
            try
            {
                Open(new(directory, failing.LoadOrCreate), clock).Dispose();
                throw new Exception("A store opened without its key");
            }
            catch (LedgerStorageException error) { Check(error.Reason == "keyUnavailable", error.Reason); }
            Check(File.ReadAllBytes(key).AsSpan().SequenceEqual(stored), "the key survives a passing failure");
            using (var ledger = Open(new(directory, keys.LoadOrCreate), clock))
                Check(!ledger.HasReset && ledger.Tasks.Count == 1, "the store survives a passing failure");

            int Left(string kind) => Directory.GetFiles(directory, "*" + kind).Length;
            using (var ledger = Open(new(directory, keys.LoadOrCreate), clock))
            {
                TaskLedger.Forget(directory);
                Check(Left(".sqlite") == 1 && File.ReadAllBytes(key).AsSpan().SequenceEqual(stored), "a store in use keeps its key");
            }
            string stuck = Path.Combine(directory, "001.sqlite");
            Directory.CreateDirectory(Path.Combine(stuck, "inside"));
            Refuses(() => TaskLedger.Forget(directory), "a store that stays is reported");
            Check(File.Exists(key), "a store that stays keeps the keys");
            Directory.Delete(stuck, true);
            foreach (var store in Directory.GetFiles(directory, "*.sqlite")) File.Delete(store);
            using (new FileStream(stuck + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                TaskLedger.Forget(directory);
            Check(File.Exists(key), "a store being rebuilt by another process keeps its key");
            TaskLedger.Forget(directory);
            Check(Left(".sqlite") == 0 && Left(".dpapi") == 0, "clearing removes a key that cannot be read");
            using (var ledger = Open(new(directory, tag =>
            {
                var key = keys.LoadOrCreate(tag);
                TaskLedger.Forget(directory);
                return key;
            }), clock))
            {
                Check(!ledger.HasReset && ledger.Tasks.Count == 0, "saving works again with a new key");
                ledger.Start();
                ledger.Receive(Update("one", 0, 1));
            }
            using (var ledger = Open(new(directory, keys.LoadOrCreate), clock))
                Check(!ledger.HasReset && ledger.Tasks.Count == 1, "clearing cannot take the key of a store being opened");
        }
        finally { Directory.Delete(directory, true); }
    }

    static void Timing()
    {
        var location = Folder();
        try
        {
            using var ledger = Open(location, new StepClock());
            ledger.Start();
            var caller = new List<double>();
            var disk = new List<double>();
            for (int index = 0; index < 100; index++)
            {
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                ledger.Receive(Update("u" + index, index, index + 1));
                caller.Add(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                start = System.Diagnostics.Stopwatch.GetTimestamp();
                ledger.FinishWrites();
                disk.Add(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            var ending = System.Diagnostics.Stopwatch.GetTimestamp();
            ledger.End();
            double ended = System.Diagnostics.Stopwatch.GetElapsedTime(ending).TotalMilliseconds;
            var opening = System.Diagnostics.Stopwatch.GetTimestamp();
            using (var reopened = Open(location, new StepClock())) reopened.Start();
            double opened = System.Diagnostics.Stopwatch.GetElapsedTime(opening).TotalMilliseconds;
            caller.Sort();
            disk.Sort();
            Console.WriteLine($"METRIC task store of 100 tasks: caller p50 {caller[50]:F2} max {caller[99]:F2} ms, commit p50 {disk[50]:F2} max {disk[99]:F2} ms, open {opened:F1} ms, end {ended:F1} ms");
        }
        finally { Directory.Delete(location.Directory, true); }
    }
}
