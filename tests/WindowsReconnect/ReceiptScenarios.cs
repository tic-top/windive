using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

static class ReceiptScenarios
{
    static void Check(bool valid, string what = "", [CallerLineNumber] int line = 0)
    {
        if (!valid) throw new Exception($"Receipt assertion failed at line {line} {what}");
    }

    static readonly long Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    static JsonObject Body(int revision, int task) => new()
    {
        ["update_id"] = "u" + task, ["base_revision"] = revision, ["next_task_id"] = task + 1,
        ["upsert_tasks"] = new JsonArray(new JsonObject
        {
            ["id"] = task, ["title"] = "Task " + task, ["request"] = "r", ["source"] = "typed", ["state"] = "active",
            ["hidden"] = false, ["created"] = Created
        }),
        ["delete_task_ids"] = new JsonArray(), ["upsert_files"] = new JsonArray(), ["delete_file_ids"] = new JsonArray(),
        ["upsert_items"] = new JsonArray(), ["delete_item_ids"] = new JsonArray()
    };

    static string Update(int revision, int task) =>
        new JsonObject { ["type"] = "memory.update", ["event_id"] = "e", ["update"] = Body(revision, task) }.ToJsonString();

    static string[] Chunks(int revision, int task, int count)
    {
        var bytes = Encoding.UTF8.GetBytes(Body(revision, task).ToJsonString());
        int size = (bytes.Length + count - 1) / count;
        return [.. Enumerable.Range(0, count).Select(index => new JsonObject
        {
            ["type"] = "memory.update", ["event_id"] = "e", ["chunk"] = new JsonObject
            {
                ["update_id"] = "u" + task, ["index"] = index, ["count"] = count,
                ["data"] = Convert.ToBase64String(bytes.Skip(index * size).Take(size).ToArray())
            }
        }.ToJsonString())];
    }

    static void Deliver(Rig rig, string json)
    {
        rig.Peers[^1].Receive(json);
        rig.Pump();
    }

    static void Run(Action<Rig, FakePeer, string> work) => OutboxScenarios.With(location =>
    {
        using var rig = new Rig(tasks: location);
        FakePointer.Cursor = new Point(100, 100);
        rig.Controller.UseHeldInput(Desktop.HeldInput.Recording(_ => { }));
        string id = OutboxScenarios.Connect(rig, "s1")!["submission_id"]!.GetValue<string>();
        rig.Frame();
        var peer = rig.Peers[^1];
        OutboxScenarios.Accept(rig, id);
        rig.Controller.History.FinishWrites();
        work(rig, peer, Directory.GetFiles(location.Directory, "*.sqlite").Single());
    });

    static JsonElement[] Receipts(FakePeer peer) => [.. peer.Messages("memory.updated")];

    static void Expect(JsonElement receipt, string update, string outcome, int revision, string? reason = null, [CallerLineNumber] int line = 0)
    {
        Check(receipt.GetProperty("update_id").GetString() == update && receipt.GetProperty("outcome").GetString() == outcome &&
              receipt.GetProperty("revision").GetInt32() == revision &&
              (receipt.TryGetProperty("reason", out var found) ? found.GetString() : null) == reason &&
              Guid.TryParse(receipt.GetProperty("event_id").GetString(), out _), receipt.GetRawText(), line);
    }

    static string Move(long frame, int x = 300, int y = 200, string id = "move") => JsonSerializer.Serialize(new
    {
        type = "computer.commands", batch_seq = 1,
        updates = new[] { new { op = "ready", command_id = id, input_video_capture_ntp_ms = frame,
            command = new { type = "computer.move", x = new { absolute = x }, y = new { absolute = y } } } }
    });

    static int Position(FakePeer peer, string type) => peer.Sent.FindIndex(text => text.Contains($"\"type\":\"{type}\"", StringComparison.Ordinal));

    internal static void Committed() => Run((rig, peer, file) =>
    {
        using var reader = new LedgerSQLite(file);
        int before = reader.Integer("SELECT count(*) FROM rows"), onDisk = -1;
        peer.Sending = () =>
        {
            if (peer.Sent[^1].Contains("memory.updated", StringComparison.Ordinal)) onDisk = reader.Integer("SELECT count(*) FROM rows");
        };
        Deliver(rig, Update(0, 1));
        var receipts = Receipts(peer);
        Check(receipts.Length == 1, string.Join("\n", peer.Sent));
        Expect(receipts[0], "u1", "committed", 1);
        Check(onDisk > before, $"the receipt follows the write: {before} rows, {onDisk} when it went out");
        Deliver(rig, Update(1, 2));
        Check(Receipts(peer).Length == 2, "every update is answered");
        Expect(Receipts(peer)[1], "u2", "committed", 2);
        Deliver(rig, Update(1, 2));
        Check(Receipts(peer).Length == 3, "a repeated update is answered again");
        Expect(Receipts(peer)[2], "u2", "committed", 2);
    });

    internal static void Chunked() => Run((rig, peer, _) =>
    {
        var chunks = Chunks(0, 1, 3);
        Deliver(rig, chunks[0]);
        Deliver(rig, chunks[1]);
        Check(Receipts(peer).Length == 0 && rig.Controller.Ledger!.Holding, "a half update is not answered");
        Deliver(rig, chunks[2]);
        Check(Receipts(peer).Length == 1 && !rig.Controller.Ledger!.Holding, string.Join("\n", peer.Sent));
        Expect(Receipts(peer)[0], "u1", "committed", 1);
    });

    internal static void ActionsWaitForTheReceipt() => Run((rig, peer, _) =>
    {
        var chunks = Chunks(0, 1, 3);
        Deliver(rig, chunks[0]);
        Deliver(rig, chunks[1]);
        Deliver(rig, Move(rig.Controller.ShowFrame()));
        rig.Loop.Pump(() => false, 50);
        Check(Position(peer, "computer.command.results") < 0 && FakePointer.Cursor == new Point(100, 100), "an action waits while the update is incomplete");
        Deliver(rig, chunks[2]);
        rig.Pump(() => Position(peer, "computer.command.results") >= 0);
        int updated = Position(peer, "memory.updated"), results = Position(peer, "computer.command.results");
        Check(updated >= 0 && results > updated && FakePointer.Cursor == new Point(300, 200), string.Join("\n", peer.Sent));
    });

    internal static void HeldActionDoesNotCrossAReconnect() => Run((rig, first, _) =>
    {
        var chunks = Chunks(0, 1, 3);
        Deliver(rig, chunks[0]);
        Deliver(rig, chunks[1]);
        Deliver(rig, Move(rig.Controller.ShowFrame(), 300, 200, "old"));
        rig.Loop.Pump(() => false, 50);
        Check(rig.Controller.Ledger!.Holding && Position(first, "computer.command.results") < 0 &&
              FakePointer.Cursor == new Point(100, 100), "the action waits behind the half update");
        first.Fail("channel closed");
        rig.Pump();
        rig.Advance(1000);
        OutboxScenarios.Connect(rig, "s2");
        rig.Frame();
        var second = rig.Peers[^1];
        Check(second != first && rig.Peers.Count == 2, "the session reconnected");
        foreach (var chunk in chunks) Deliver(rig, chunk);
        rig.Loop.Pump(() => false, 100);
        Check(!rig.Controller.Ledger!.Holding, "the new connection's update is complete");
        Check(FakePointer.Cursor == new Point(100, 100) && Position(first, "computer.command.results") < 0 &&
              Position(second, "computer.command.results") < 0, "the old connection's action is dropped, not run");
        Deliver(rig, Move(rig.Controller.ShowFrame(), 150, 160, "new"));
        rig.Pump(() => Position(second, "computer.command.results") >= 0);
        Check(FakePointer.Cursor == new Point(150, 160) && Position(first, "computer.command.results") < 0, string.Join("\n", second.Sent));
    });

    internal static void ActionsRunAtOnceOtherwise() => Run((rig, peer, _) =>
    {
        Deliver(rig, Update(0, 1));
        Deliver(rig, Move(rig.Controller.ShowFrame()));
        rig.Pump(() => Position(peer, "computer.command.results") >= 0);
        Check(Position(peer, "memory.updated") is >= 0 and var updated && Position(peer, "computer.command.results") > updated &&
              FakePointer.Cursor == new Point(300, 200), string.Join("\n", peer.Sent));
    });

    internal static void Conflict() => Run((rig, peer, _) =>
    {
        Deliver(rig, Update(0, 1));
        Deliver(rig, Update(5, 2));
        var receipts = Receipts(peer);
        Check(receipts.Length == 2, string.Join("\n", peer.Sent));
        Expect(receipts[0], "u1", "committed", 1);
        Expect(receipts[1], "u2", "rejected", 1, "revision_conflict");
    });

    internal static void Unsaved() => Run((rig, peer, file) =>
    {
        using (var db = new LedgerSQLite(file))
            db.Execute("CREATE TRIGGER stop BEFORE INSERT ON rows BEGIN SELECT RAISE(ABORT, 'stop'); END");
        Deliver(rig, Update(0, 1));
        var receipts = Receipts(peer);
        Check(receipts.Length == 1, string.Join("\n", peer.Sent));
        Expect(receipts[0], "u1", "rejected", 0, "storage_failure");
    });
}
