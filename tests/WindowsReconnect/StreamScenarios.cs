using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

static class StreamScenarios
{
    const int Files = 8;

    static void Check(bool valid, string what = "", [CallerLineNumber] int line = 0)
    {
        if (!valid) throw new Exception($"Stream assertion failed at line {line} {what}");
    }

    static void Update(Rig rig, int revision, JsonArray tasks, JsonArray files)
    {
        rig.Peers[^1].Receive(new JsonObject
        {
            ["type"] = "memory.update", ["event_id"] = "e", ["update"] = new JsonObject
            {
                ["update_id"] = "u" + revision, ["base_revision"] = revision, ["next_task_id"] = 13,
                ["upsert_tasks"] = tasks, ["delete_task_ids"] = new JsonArray(), ["upsert_files"] = files,
                ["delete_file_ids"] = new JsonArray(), ["upsert_items"] = new JsonArray(), ["delete_item_ids"] = new JsonArray()
            }
        }.ToJsonString());
        rig.Pump();
    }

    static void Stored(Action<Rig, JsonObject> work) => OutboxScenarios.With(location =>
    {
        using var rig = new Rig(tasks: location);
        OutboxScenarios.Connect(rig, "s1");
        rig.Frame();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 100;
        Update(rig, 0, new JsonArray(Enumerable.Range(1, 12).Select(id => (JsonNode)new JsonObject
        {
            ["id"] = id, ["title"] = "Task " + id, ["request"] = "r", ["source"] = "typed", ["state"] = "done",
            ["hidden"] = false, ["created"] = now + id
        }).ToArray()), []);
        foreach (int file in Enumerable.Range(1, Files))
            Update(rig, file, [], new JsonArray(new JsonObject
            {
                ["id"] = "file" + file, ["ciphertext"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(33_750)),
                ["revision"] = 1, ["owner_task_id"] = 1, ["referenced_task_ids"] = new JsonArray()
            }));
        Lose(rig, 1000);
        OutboxScenarios.Connect(rig, "s2");
        work(rig, new JsonObject
        {
            ["type"] = "memory.history.request", ["event_id"] = "e", ["origin_revision"] = Files + 1, ["page_index"] = 0,
            ["stream"] = "gzip-binary-v1"
        });
    }, outbox: null);

    static void Lose(Rig rig, int delay)
    {
        rig.Peers[^1].Fail("channel closed");
        rig.Pump();
        rig.Advance(delay);
    }

    static byte[][] Chunks(FakePeer peer) =>
        peer.Messages("memory.history.stream").Select(item => item.GetProperty("binary").GetBytesFromBase64()).ToArray();

    internal static void SendsEveryPage() => Stored((rig, request) =>
    {
        var peer = rig.Peers[^1];
        int atOnce = 0;
        peer.Sending = () => rig.Loop.Enqueue(() => atOnce = atOnce == 0 ? Chunks(peer).Length : atOnce);
        peer.Receive(request.ToJsonString());
        rig.Pump();
        var chunks = Chunks(peer);
        Check(atOnce > 0 && atOnce < chunks.Length, $"{atOnce} of {chunks.Length} chunks in the first slice");
        var ids = new List<string>();
        int size = 0;
        foreach (var page in chunks.GroupBy(chunk => BinaryPrimitives.ReadUInt64BigEndian(chunk.AsSpan(8))).Select((page, index) => (page, index)))
        {
            Check(page.page.Key == (ulong)page.index, "pages arrive in order");
            uint count = (uint)page.page.Count(), next = 0;
            using var compressed = new MemoryStream();
            foreach (var chunk in page.page)
            {
                Check(BinaryPrimitives.ReadUInt64BigEndian(chunk) == Files + 1 && chunk.Length is > 24 and <= 32_792 &&
                      BinaryPrimitives.ReadUInt32BigEndian(chunk.AsSpan(16)) == next++ &&
                      BinaryPrimitives.ReadUInt32BigEndian(chunk.AsSpan(20)) == count, $"page {page.index} chunk {next}");
                compressed.Write(chunk.AsSpan(24));
            }
            compressed.Position = 0;
            using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
            using var body = new MemoryStream();
            gzip.CopyTo(body);
            size += (int)body.Length;
            ids.AddRange(JsonNode.Parse(body.ToArray())!.AsArray().Select(record => record!["id"]!.ToString()));
        }
        var expected = new[] { "2", "1" }.Concat(Enumerable.Range(1, Files).Select(file => "file" + file));
        Check(size > 262_144 && ids.Order().SequenceEqual(expected.Order()), $"{size} bytes: {string.Join(",", ids)}");
    });

    internal static void StopsWhenCleared() => Stored((rig, request) =>
    {
        var peer = rig.Peers[^1];
        int atOnce = 0;
        peer.Sending = () =>
        {
            peer.Sending = null;
            rig.Loop.Enqueue(() =>
            {
                atOnce = Chunks(peer).Length;
                rig.Controller.ForgetTasks();
            });
        };
        peer.Receive(request.ToJsonString());
        rig.Pump();
        int sent = Chunks(peer).Length;
        Check(atOnce > 0 && sent == atOnce, $"{atOnce} chunks before the clearing, {sent} in all");
    });

    internal static void StopsWhenLost() => Stored((rig, request) =>
    {
        var peer = rig.Peers[^1];
        int atOnce = 0;
        peer.Sending = () =>
        {
            peer.Sending = null;
            rig.Loop.Enqueue(() =>
            {
                peer.Fail("channel closed");
                rig.Loop.Enqueue(() => atOnce = Chunks(peer).Length);
            });
        };
        peer.Receive(request.ToJsonString());
        rig.Pump();
        Check(rig.Controller.Ledger!.NextPages().Replies.Count > 0, "a lost connection takes no more pages from the store");
        rig.Advance(1000);
        int sent = rig.Peers.Sum(each => Chunks(each).Length);
        Check(atOnce > 0 && sent == atOnce, $"{atOnce} chunks before the loss, {sent} in all");
    });
}
