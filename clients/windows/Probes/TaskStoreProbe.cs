using System.Text;
using System.Text.Json.Nodes;

sealed partial class SessionController
{
    internal static void ProbeTaskStore(ISessionHost host, Func<string> status, Func<string, LedgerKeyStore> keyStore)
    {
        const string probeAccount = "synthetic-probe-account", title = "synthetic probe title 5e1d", request = "synthetic probe request 9a7c";
        string directory = Path.Combine(Path.GetTempPath(), "openskydive-task-probe-" + Guid.NewGuid().ToString("N"));
        var location = new TaskLedger.Location(directory, keyStore(directory).LoadOrCreate);

        static void Expect(bool valid, string step)
        {
            if (!valid) throw new InvalidDataException("Task store: " + step);
        }
        static JsonObject Update(int task) => new()
        {
            ["type"] = "memory.update", ["event_id"] = "probe", ["update"] = new JsonObject
            {
                ["update_id"] = "probe-" + task, ["base_revision"] = task - 1, ["next_task_id"] = task + 1,
                ["upsert_tasks"] = new JsonArray(new JsonObject
                {
                    ["id"] = task, ["title"] = title, ["request"] = request, ["source"] = "typed", ["state"] = "active",
                    ["hidden"] = false, ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                }),
                ["delete_task_ids"] = new JsonArray(), ["upsert_files"] = new JsonArray(), ["delete_file_ids"] = new JsonArray(),
                ["upsert_items"] = new JsonArray(), ["delete_item_ids"] = new JsonArray()
            }
        };
        void NoPlainText(string step)
        {
            foreach (var file in Directory.GetFiles(directory))
            {
                var bytes = File.ReadAllBytes(file);
                foreach (var text in new[] { title, request, probeAccount })
                    foreach (var encoding in new[] { Encoding.UTF8, Encoding.Unicode })
                        Expect(bytes.AsSpan().IndexOf(encoding.GetBytes(text)) < 0, $"{step}, plain text in {Path.GetFileName(file)}");
            }
        }

        string refusal;
        try
        {
            using var controller = new SessionController(["--realtime"], null, true, new RunSettings([]), host) { TaskLocation = location };
            controller.account = probeAccount;
            TaskLedger Open() => new(location, probeAccount, controller.scope);

            using (var created = Open())
            {
                created.Start();
                created.Receive(Update(1));
                created.Receive(Update(2));
                created.End();
            }
            string key = Directory.GetFiles(directory, "*.dpapi").Single();
            NoPlainText("closed");
            using (var reopened = Open())
            {
                Expect(!reopened.HasReset && reopened.Revision == 2 && reopened.Tasks.Count == 2 &&
                    reopened.Tasks.All(task => task!["title"]!.GetValue<string>() == title), "reopened tasks");
            }

            var stored = File.ReadAllBytes(key);
            int Refusal(byte[] damaged)
            {
                File.WriteAllBytes(key, damaged);
                try { keyStore(directory).Load(Path.GetFileNameWithoutExtension(key)); }
                catch (LedgerStorageException error)
                {
                    Expect(error.Reason == "keyDamaged", $"a damaged key reads as {error.Reason}, code 0x{error.Code:x8}");
                    return error.Code;
                }
                throw new InvalidDataException("Task store: a damaged key was accepted");
            }
            refusal = $"a zeroed key returns 0x{Refusal(new byte[stored.Length]):x8}";
            controller.Settings.Set("rememberTasks", true);
            controller.OpenLedger();
            controller.ShowTasksNotice();
            Expect(controller.ledger is { HasReset: false, Tasks.Count: 0 }, "a broken key rebuilds the store");
            Expect(status() == UICore.Text("notice.tasksReset"), "the rebuild notice, got: " + status());
            Expect(!File.ReadAllBytes(key).AsSpan().SequenceEqual(new byte[stored.Length]), "the broken key is replaced");
            controller.ledger!.Receive(Update(1));
            controller.ledger.End();
            using (var reopened = Open()) Expect(!reopened.HasReset && reopened.Tasks.Count == 1, "the rebuilt store keeps tasks");
            NoPlainText("rebuilt");

            controller.ForgetTasks();
            Expect(status() == UICore.Text("notice.tasksReset"), "clearing, got: " + status());
            Expect(!TaskLedger.IsKept(directory), "the kept marker is gone");
            var left = Directory.GetFiles(directory).Select(Path.GetFileName).Where(name => !name!.EndsWith(".lock", StringComparison.Ordinal));
            Expect(!left.Any(), "left after clearing: " + string.Join(", ", left));
            using (var reopened = Open()) Expect(!reopened.HasReset && reopened.Tasks.Count == 0, "the cleared store starts empty");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        Expect(!Directory.Exists(directory), "the probe directory is left behind");
        Console.WriteLine($"PASS task store: encrypted write, reopen, broken key rebuild with its notice, and clearing in a temporary directory; {refusal}");
    }
}
