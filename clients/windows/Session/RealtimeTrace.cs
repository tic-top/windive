using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Session trace on this machine, like macOS `RealtimeTrace`. Set `SKYDIVE_TRACE` to a directory; the
/// run writes `events.jsonl` with one record per line:
/// - `meta`: start time and the arguments' flags (never the task text, SDP or credentials)
/// - `out` / `in`: every DataChannel control event, as sent or received
/// - `note`: local input diagnostics (`what`): `wheel` (each wheel delta sent: axis, points, delta,
///   carry), `handback` (each idle return: moved or skipped and why, pointer vs expected position),
///   `input` (physical input seen: device kind and what it did to the session), `pointer_moved`
///   (the system pointer left where the agent put it)
/// `t` is seconds since the trace started. Video frames are not recorded on Windows.
/// </summary>
sealed class RealtimeTrace
{
    /// The trace of this run, opened on first use: when a realtime window registers for input
    /// (`OnHandleCreated`) or a session sends its first event. `--windows-probe` does neither, so it
    /// writes nothing.
    public static readonly RealtimeTrace? Shared = Open(Environment.GetEnvironmentVariable("SKYDIVE_TRACE"));

    readonly StreamWriter events;
    readonly long start = Stopwatch.GetTimestamp();
    readonly object gate = new();

    internal static RealtimeTrace? Open(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        try { return new RealtimeTrace(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine($"SKYDIVE_TRACE: {error.Message}");
            return null;
        }
    }

    RealtimeTrace(string directory)
    {
        Directory.CreateDirectory(directory);
        // Readable while the client runs (hand-check.mjs --summary, an editor), as on macOS.
        events = new StreamWriter(new FileStream(Path.Combine(directory, "events.jsonl"), FileMode.Create, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete)) { AutoFlush = true };
        Write(new JsonObject
        {
            ["kind"] = "meta", ["client"] = "openskydive-windows", ["trace_version"] = 1,
            ["wall_ms_at_start"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["arguments"] = new JsonArray(Environment.GetCommandLineArgs().Skip(1).Where(arg => arg.StartsWith("--"))
                .Select(arg => (JsonNode)arg).ToArray())
        });
    }

    double Now => Stopwatch.GetElapsedTime(start).TotalSeconds;

    void Write(JsonObject record)
    {
        record["t"] ??= Now;
        var line = record.ToJsonString();
        lock (gate) events.WriteLine(line);
    }

    /// One DataChannel event; `direction` is `out` (sent) or `in` (received).
    public void Control(string direction, string data)
    {
        var t = Now;
        JsonNode? parsed = null;
        try { parsed = JsonNode.Parse(data); }
        catch (JsonException) { }
        var record = new JsonObject { ["kind"] = direction, ["t"] = t, ["bytes"] = System.Text.Encoding.UTF8.GetByteCount(data) };
        if (parsed?["type"] is JsonValue kind && kind.TryGetValue<string>(out var type) && type.StartsWith("memory.", StringComparison.Ordinal))
        {
            var kept = new JsonObject { ["type"] = type };
            foreach (var key in new[] { "outcome", "revision", "reason" })
                if (parsed[key] is { } value) kept[key] = value.DeepClone();
            record["event"] = kept;
        }
        else if (parsed is JsonObject) record["event"] = parsed;
        else record["raw"] = data.Length > 4096 ? data[..4096] : data;
        Write(record);
    }

    /// A local diagnostic `what` with `fields` (an object whose properties become the record's).
    public void Note(string what, object fields)
    {
        var record = JsonSerializer.SerializeToNode(fields) as JsonObject ?? new JsonObject();
        record["kind"] = "note";
        record["what"] = what;
        Write(record);
    }
}
