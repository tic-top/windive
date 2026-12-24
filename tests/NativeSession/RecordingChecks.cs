using System.Diagnostics;
using System.Text.Json.Nodes;

sealed class RecordingChecks : IDisposable
{
    const long FreeFloorBytes = 2_000_000_000;
    readonly string folder = Path.Combine(Path.GetTempPath(), "skydive-recording-" + Guid.NewGuid());
    readonly RecordingCore.Plan plan;
    readonly List<long> sent = [];

    public RecordingChecks(IRealtimePeer peer, double trailing)
    {
        long free = new DriveInfo(Path.GetTempPath()).AvailableFreeSpace;
        Check(free >= FreeFloorBytes, $"临时目录 {Path.GetTempPath()} 所在磁盘只剩 {free / 1e9:F2} GB，低于 {FreeFloorBytes / 1e9:F0} GB 时录像会自动停");
        Directory.CreateDirectory(folder);
        plan = RecordingCore.Create(new(true, true, "", trailing, false, 5), folder, new JsonObject { ["voice"] = false }, DateTime.Now, Guid.NewGuid())!;
        peer.Record(plan.Command);
    }

    public void Sent(long ticks) => sent.Add(ticks);

    public async Task Finish(IRealtimePeer peer, Func<Task> pictures, CancellationToken token)
    {
        peer.FinishRecording(plan.TrailingSeconds);
        int before = sent.Count;
        await pictures();
        int trailing = sent.Count - before;
        double elapsed = Stopwatch.GetElapsedTime(sent[0], sent[^1]).TotalSeconds;
        var closing = Stopwatch.StartNew();
        await peer.DisposeAsync();
        Check(closing.Elapsed.TotalSeconds < 5, $"close took {closing.Elapsed}");
        for (int index = 0; index < 100 && !Closed(); index++) await Task.Delay(100, token);
        double[] times = await Times(token);
        Check(times.Zip(times.Skip(1)).All(pair => pair.First < pair.Second), "picture times " + string.Join(" ", times));
        Check(before > 0 && trailing >= 5 && times.Length == sent.Count, $"{before} pictures sent before the end, {trailing} after, {times.Length} in the file");
        double recorded = times[^1] - times[0];
        Check(Math.Abs(recorded - elapsed) < 0.3, $"pictures sent over {elapsed} s, recorded over {recorded} s");
        string streams = await Tool("ffprobe", ["-v", "error", "-count_frames", "-show_entries",
            "stream=codec_name,width,height,sample_rate,channels,nb_read_frames", "-of", "json", plan.Path], token);
        var found = JsonNode.Parse(streams)!["streams"]!.AsArray();
        var (video, audio) = (found[0]!, found[1]!);
        Check(video["codec_name"]!.GetValue<string>() == "h264" && video["width"]!.GetValue<int>() == 640 &&
            video["height"]!.GetValue<int>() == 480 && int.Parse(video["nb_read_frames"]!.GetValue<string>()) >= 8, streams);
        Check(audio["codec_name"]!.GetValue<string>() == "opus" && audio["sample_rate"]!.GetValue<string>() == "48000" &&
            audio["channels"]!.GetValue<int>() == 2 && int.Parse(audio["nb_read_frames"]!.GetValue<string>()) >= 15, streams);
        string decoded = await Tool("ffmpeg", ["-v", "error", "-xerror", "-i", plan.Path, "-fps_mode", "passthrough", "-enc_time_base", "demux", "-f", "null", "-"], token);
        Check(decoded == "", decoded);
        var lines = File.ReadLines(Path.ChangeExtension(plan.Path, "jsonl")).Select(line => JsonNode.Parse(line)!).ToArray();
        Check(lines[0]["type"]!.GetValue<string>() == "rollout_start" && lines[0]["video_file"]!.GetValue<string>() == plan.Path, "log start");
        Check(lines.Select((line, index) => line["sequence"]!.GetValue<int>() == index).All(same => same), "log order");
        Check(lines.Any(line => line["type"]!.GetValue<string>() == "client_event" && line["event"]!["text"]?.GetValue<string>() == "test") &&
            lines.Any(line => line["event"]?["type"]?.GetValue<string>() == "computer.commands"), "log events");
        Console.WriteLine($"PASS recording: {recorded:F1} s, {before} pictures before the end and {trailing} after it, closed in {closing.ElapsedMilliseconds} ms with a {plan.TrailingSeconds} s tail, H.264 and Opus in one movie, prompts and actions in the log");
    }

    async Task<double[]> Times(CancellationToken token)
    {
        string packets = await Tool("ffprobe", ["-v", "quiet", "-select_streams", "v", "-show_entries", "packet=pts_time", "-of", "csv=p=0", plan.Path], token);
        return packets.Split((char[])['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries)
            .Select(value => double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out double time) ? time : 0).ToArray();
    }

    bool Closed()
    {
        try
        {
            using var file = new FileStream(plan.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException) { return false; }
    }

    static async Task<string> Tool(string name, string[] arguments, CancellationToken token)
    {
        string tools = Path.GetDirectoryName(Environment.GetEnvironmentVariable("SKYDIVE_FFMPEG"))!;
        var start = new ProcessStartInfo(Path.Combine(tools, name)) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync(token);
        string output = await process.StandardOutput.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        return output + await error;
    }

    static void Check(bool valid, string detail)
    {
        if (!valid) throw new InvalidDataException($"Recording check failed: {detail}");
    }

    public void Dispose() => Directory.Delete(folder, true);
}
