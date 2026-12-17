using System.Globalization;
using System.Text.Json;

internal static class LatencyLogs
{
    const string Timestamp = "yyyyMMdd-HHmmss-fff";
    static readonly object cleanup = new();

    internal static string NewName() => $"{DateTime.UtcNow.ToString(Timestamp, CultureInfo.InvariantCulture)}-{Guid.NewGuid():N}.jsonl";

    static bool Matches(string name) => name.Length == 58 && name[19] == '-' && name.EndsWith(".jsonl", StringComparison.Ordinal) &&
        DateTime.TryParseExact(name.AsSpan(0, 19), Timestamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out _) &&
        Guid.TryParseExact(name.AsSpan(20, 32), "N", out _);

    static bool HasHeader(Stream stream)
    {
        Span<byte> buffer = stackalloc byte[256];
        int count = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        int end = buffer[..count].IndexOf((byte)'\n');
        if (end < 0) return false;
        var header = JsonSerializer.Deserialize<JsonElement>(buffer[..end]);
        return header.ValueKind == JsonValueKind.Object && header.TryGetProperty("kind", out var kind) && kind.ValueEquals("start") &&
            header.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out var number) && number == 2 &&
            data.TryGetProperty("synthetic", out var synthetic) && synthetic.ValueKind is JsonValueKind.True or JsonValueKind.False;
    }

    static bool Inspect(FileInfo file, bool delete)
    {
        try
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            using var stream = file.Open(FileMode.Open, FileAccess.Read, delete ? FileShare.Delete : FileShare.None);
            if (!HasHeader(stream) || file.Length != stream.Length || file.LastWriteTimeUtc != File.GetLastWriteTimeUtc(stream.SafeFileHandle)) return false;
            if (delete) file.Delete();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static void Prune(string root, DateTimeOffset now)
    {
        try
        {
            var directory = new DirectoryInfo(root);
            if (!directory.Exists || directory.LinkTarget != null || directory.Parent?.LinkTarget != null) return;
            var files = directory.EnumerateFiles("*.jsonl").Where(file => Matches(file.Name) && Inspect(file, false))
                .OrderBy(file => file.Name, StringComparer.Ordinal).ToArray();
            if (files.Length == 0) return;
            var logs = files.Select(file => new { modifiedMs = new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeMilliseconds(), bytes = file.Length });
            var request = JsonSerializer.Serialize(new { op = "pruneLatencyLogs", nowMs = now.ToUnixTimeMilliseconds(), logs });
            var response = RealtimeSessionInfo.Invoke(IntPtr.Zero, request);
            if (response["ok"]?.Deserialize<int[]>() is not { } indices) return;
            foreach (int index in indices) Inspect(files[index], true);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Latency cleanup unavailable: {error.Message}");
        }
    }

    internal static void Schedule(string root) => _ = Task.Run(() =>
    {
        lock (cleanup) Prune(root, DateTimeOffset.UtcNow);
    });
}
