using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text.Json;

sealed class NativeTest : IDisposable
{
    readonly NativeLoopback remote = new();
    readonly NativeDecoder? decoder;
    readonly Action<string> finish;
    readonly bool stats;
    readonly Stopwatch measured = new();
    int receipts, issued, received;
    bool typed, green, blue;
    long bytes;
    readonly ConcurrentQueue<long> stamps = new();
    long decoded;

    public NativeTest(bool stats, bool steady, Action<Action> post, Action<Exception> fail, Action<string> finish)
    {
        this.finish = finish;
        this.stats = stats;
        if (!stats)
            decoder = new NativeDecoder(color => post(() =>
            {
                if (!stamps.TryDequeue(out var stamp) || stamp <= decoded)
                    throw new InvalidDataException("Decoded frame has no new capture timestamp");
                decoded = stamp;
                if (color) blue = true;
                else green = true;
                Advance();
            }), fail);
        remote.Opened += () => post(() => Send(new { type = "session.created", session = new { id = "local" } }));
        remote.Message += text => post(() => Handle(text));
        remote.Video += data =>
        {
            try
            {
                if (!stats)
                {
                    stamps.Enqueue(ReadStamp(data));
                    decoder!.Push(data);
                    return;
                }
                int length = data.Length;
                post(() =>
                {
                    if (!typed) return;
                    if (!measured.IsRunning) measured.Start();
                    double elapsed = measured.Elapsed.TotalSeconds - (steady ? 10 : 2);
                    if (elapsed < 0) return;
                    received++;
                    bytes += length;
                    if (elapsed < (steady ? 20 : 8)) return;
                    if (received < 2) throw new IOException("No sustained H.264 delivery");
                    finish(JsonSerializer.Serialize(new { received, seconds = elapsed,
                        receiveFps = received / elapsed, payloadKbps = bytes * 0.008 / elapsed }));
                });
            }
            catch (Exception error) { fail(error); }
        };
    }

    public Task<string> AnswerAsync(string sdp) => remote.AnswerAsync(sdp);

    internal static long ReadStamp(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> header = [0, 0, 1, 6, 5, 40, 118, 139, 181, 139, 109, 101, 71, 63,
            166, 141, 83, 84, 73, 77, 69, 3];
        int offset = data.IndexOf(header);
        if (offset < 0) throw new InvalidDataException("Missing STIME v3");
        offset += header.Length;
        ulong ntp = 0;
        int zeros = 0;
        for (int count = 0; count < 8; ++count)
        {
            if (offset >= data.Length) throw new InvalidDataException("Truncated STIME");
            if (zeros == 2 && data[offset] == 3)
            {
                zeros = 0;
                if (++offset >= data.Length || data[offset] > 3) throw new InvalidDataException("Bad STIME escape");
            }
            byte part = data[offset++];
            zeros = part == 0 ? zeros + 1 : 0;
            ntp = (ntp << 8) | part;
        }
        return (long)((ntp >> 32) * 1000 + (((uint)ntp * 1000UL) >> 32));
    }

    void Send(object value) => remote.Send(JsonSerializer.Serialize(value));

    void Handle(string json)
    {
        var message = JsonSerializer.Deserialize<JsonElement>(json);
        switch (message.GetProperty("type").GetString())
        {
            case "input.text.append":
                typed = true;
                Advance();
                break;
            case "computer.command.results":
                foreach (var item in message.GetProperty("results").EnumerateArray())
                {
                    if (receipts >= issued || item.GetProperty("command_id").GetString() != receipts.ToString() ||
                        item.GetProperty("status").GetString() != "succeeded" ||
                        !double.IsFinite(item.GetProperty("timestamp").GetDouble()))
                        throw new InvalidDataException($"Unexpected receipt {receipts}: {item.GetRawText()}");
                    receipts++;
                }
                Advance();
                break;
        }
    }

    void Advance()
    {
        if (stats || !typed || receipts != issued) return;
        if (receipts == 4) { finish("PASS native H.264 decoded both targets, STIME and four ordered receipts"); return; }
        bool second = receipts == 2;
        if (!(second ? blue : green)) return;
        int left = second ? 205 : 480, top = second ? 175 : 335;
        object[] updates = [
            new { op = "ready", input_video_capture_ntp_ms = decoded, command_id = (issued++).ToString(), command = new {
                type = "computer.move", x = new { absolute = left }, y = new { absolute = top } } },
            new { op = "ready", input_video_capture_ntp_ms = decoded, command_id = (issued++).ToString(), command = new { type = "computer.click" } }
        ];
        Send(new { type = "computer.commands", batch_seq = issued / 2, updates });
    }

    public void Dispose()
    {
        remote.Dispose();
        decoder?.Dispose();
    }
}
