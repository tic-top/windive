using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

static class MemoryScenarios
{
    static void Check(bool valid, string what = "", [CallerLineNumber] int line = 0)
    {
        if (!valid) throw new Exception($"Memory assertion failed at line {line} {what}");
    }

    static JsonObject Update(int task, string state) => new()
    {
        ["type"] = "memory.update", ["event_id"] = "e", ["update"] = new JsonObject
        {
            ["update_id"] = "u" + task, ["base_revision"] = task - 1, ["next_task_id"] = task + 1,
            ["upsert_tasks"] = new JsonArray(new JsonObject
            {
                ["id"] = task, ["title"] = "Task", ["request"] = "r", ["source"] = "typed", ["state"] = state,
                ["hidden"] = false, ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            }),
            ["delete_task_ids"] = new JsonArray(), ["upsert_files"] = new JsonArray(), ["delete_file_ids"] = new JsonArray(),
            ["upsert_items"] = new JsonArray(), ["delete_item_ids"] = new JsonArray()
        }
    };

    sealed class Stores(TaskLedger.Location location)
    {
        readonly string target = ApplicationCore.Endpoint(Environment.GetEnvironmentVariable("SKYDIVE_SIGNAL")).Url!.OriginalString;

        TaskLedger Open(string account) => new(location, account, target);

        internal TaskLedger Hold(string account) => Open(account);

        internal void Fill(params string[] accounts)
        {
            foreach (string account in accounts)
            {
                using (var ledger = Open(account))
                {
                    ledger.Start();
                    ledger.Receive(Update(1, "done"));
                    ledger.Receive(Update(2, "active"));
                    ledger.Receive(Update(3, "done"));
                    ledger.End();
                }
                Holds(account, [1, 2, 3]);
            }
        }

        internal string Snapshot(string account)
        {
            using var ledger = Open(account);
            return $"{ledger.Revision} {ledger.Tasks.ToJsonString()}";
        }

        internal void Holds(string account, int[] expected)
        {
            using var ledger = Open(account);
            int[] kept = [.. ledger.Tasks.Select(task => task!["id"]!.GetValue<int>()).Order()];
            Check(kept.SequenceEqual(expected), $"{account} keeps {string.Join(",", kept)}");
        }
    }

    static string? Clear(Rig rig, Func<bool> confirm)
    {
        var cleared = rig.Controller.ClearMemory(confirm);
        rig.Pump(() => cleared.IsCompleted);
        return cleared.Result;
    }

    static void Stop(Rig rig)
    {
        rig.Controller.StopPressed();
        rig.Pump(() => !rig.Controller.Running);
    }

    internal static void Reset() => OutboxScenarios.With(location =>
    {
        var stores = new Stores(location);
        stores.Fill("acct-1", "acct-2");
        string untouched = stores.Snapshot("acct-2");
        using var rig = new Rig(tasks: location);
        Check(Clear(rig, () => throw new InvalidOperationException()) == UICore.Text("clearMemory.busy") && rig.Controller.Running,
            "a running session keeps its memory");
        Stop(rig);
        Check(Clear(rig, () => false) == null, "cancelling is no problem");
        stores.Holds("acct-1", [1, 2, 3]);
        using (stores.Hold("acct-1"))
        {
            string? held = Clear(rig, () => true);
            Check(held == UICore.Text("notice.otherSession"), $"another app's session is named: {held}");
        }
        stores.Holds("acct-1", [1, 2, 3]);
        string? failure = Clear(rig, () => true);
        Check(failure == null, failure ?? "");
        stores.Holds("acct-1", [2]);
        Check(stores.Snapshot("acct-2") == untouched, "another account changed");
    }, null);

    internal static void ResetAfterSwitch() => OutboxScenarios.With(location =>
    {
        var stores = new Stores(location);
        stores.Fill("acct-1", "acct-2");
        using var rig = new Rig(tasks: location);
        rig.Connect();
        Stop(rig);
        string untouched = stores.Snapshot("acct-1");
        rig.Account = "acct-2";
        string? failure = Clear(rig, () => true);
        Check(failure == null, failure ?? "");
        Check(stores.Snapshot("acct-1") == untouched, "the last session's account changed");
        stores.Holds("acct-2", [2]);
        Check(rig.Controller.SessionID == "s1", "the other account's session stays");
        rig.Account = "acct-1";
        failure = Clear(rig, () => true);
        Check(failure == null && rig.Controller.SessionID == null, failure ?? "the reset forgets the account's session");
        stores.Holds("acct-1", [2]);
    }, null);

    internal static void SwitchDuringConfirmation() => OutboxScenarios.With(location =>
    {
        var stores = new Stores(location);
        stores.Fill("acct-1", "acct-2");
        using var rig = new Rig(tasks: location);
        rig.Connect();
        Stop(rig);
        string first = stores.Snapshot("acct-1"), second = stores.Snapshot("acct-2");
        void Refuses(Action change, string what)
        {
            string? failure = Clear(rig, () =>
            {
                change();
                return true;
            });
            Check(failure == UICore.Text("clearMemory.changed"), $"{what}: {failure}");
            Check(stores.Snapshot("acct-1") == first && stores.Snapshot("acct-2") == second, $"{what} deleted tasks");
        }
        Refuses(() => rig.Account = "acct-2", "another account");
        rig.ReadLogin = _ => Task.FromResult(Rig.Login("acct-1", Token("user-1")));
        Refuses(() => rig.ReadLogin = _ => Task.FromResult(Rig.Login("acct-1", Token("user-2"))), "another user");
        Refuses(() => rig.ReadLogin = _ => Task.FromException<ChatGPTSession>(
            new LoginFailure(LoginFailure.Authorization, "signed out", new SettingsCore.Failure("signedOut", "signed out"))), "signed out");
        Refuses(() => rig.ReadLogin = null, "signed in only afterwards");
    }, null);

    static string Token(string user) => "h." + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
        new JsonObject { ["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_user_id"] = user } }.ToJsonString()))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".s";
}
