using System.Text.Json;
using System.Text.Json.Nodes;

static class CaptureChecks
{
    public static void Run(string root)
    {
        var microphone = new HashSet<MicrophoneCore.ActionType>();
        int calls = Replay(Path.Combine(root, "microphone"), () =>
        {
            var core = new MicrophoneCore();
            return (core, core.Call, reply =>
            {
                if (MicrophoneCore.Decode(reply).Action is not { } action) return;
                Check(action.Type switch
                {
                    MicrophoneCore.ActionType.Start => action is { Revision: > 0, Device.Length: > 0 },
                    MicrophoneCore.ActionType.Stop or MicrophoneCore.ActionType.Fail => true,
                    _ => throw new InvalidDataException("Unknown microphone action")
                }, "microphone action");
                microphone.Add(action.Type);
            });
        });
        Check(microphone.SetEquals(Enum.GetValues<MicrophoneCore.ActionType>()), "microphone action coverage");
        var follow = new HashSet<DisplayFollowCore.ActionType>();
        calls += Replay(Path.Combine(root, "display_follow"), () =>
        {
            var core = new DisplayFollowCore();
            return (core, core.Call, reply =>
            {
                var step = DisplayFollowCore.Decode(reply);
                if (step.Action is not { } action) return;
                Check(action.Type switch
                {
                    DisplayFollowCore.ActionType.Switch => action.Generation > 0 && action.Display == step.Target,
                    DisplayFollowCore.ActionType.Cancel => action.Generation > 0,
                    DisplayFollowCore.ActionType.Notice => step.Target == step.Shown,
                    _ => throw new InvalidDataException("Unknown display action")
                }, "display action");
                follow.Add(action.Type);
            });
        });
        Check(follow.SetEquals(Enum.GetValues<DisplayFollowCore.ActionType>()), "display action coverage");
        foreach (var row in JsonNode.Parse(File.ReadAllText(Path.Combine(root, "encoder", "rates.json")))!.AsArray())
        {
            var rate = CaptureCore.Rate(row!["ceiling"]!.GetValue<long>(), row["estimate"]!.GetValue<long>());
            var actual = rate is not { } value ? null : JsonSerializer.SerializeToNode(new
            {
                average = value.Average, burstBytes = value.BurstBytes, burstSeconds = value.BurstSeconds,
                windowBytes = value.WindowBytes, windowSeconds = value.WindowSeconds,
                keyFrameFrames = value.KeyFrameFrames, keyFrameSeconds = value.KeyFrameSeconds, maxQP = value.MaxQP
            });
            Check(Same(actual, row["rate"]), row.ToJsonString());
            calls++;
        }
        var audio = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "microphone_audio", "cases.json")))!;
        foreach (var row in audio["admits"]!.AsArray())
        {
            Check(MicrophoneAudio.Admits(row!["waiting"]!.GetValue<uint>(), row["frames"]!.GetValue<uint>()) ==
                row["admitted"]!.GetValue<bool>(), row.ToJsonString());
            calls++;
        }
        foreach (var row in audio["amplify"]!.AsArray())
        {
            double requested = row!["volume"]?.GetValue<double>() ?? double.NaN;
            short[] samples = row["samples"].Deserialize<short[]>()!;
            Check(MicrophoneAudio.Volume(requested) == row["applied"]!.GetValue<double>(), row.ToJsonString());
            MicrophoneAudio.Amplify(samples, requested);
            Check(samples.SequenceEqual(row["expected"].Deserialize<short[]>()!), row.ToJsonString());
            calls++;
        }
        foreach (Action unknown in new Action[]
        {
            () => MicrophoneCore.Decode("""{"version":1,"phase":"off","action":{"type":"mute"}}"""),
            () => DisplayFollowCore.Decode("""{"version":1,"phase":"idle","action":{"type":"zoom"}}"""),
            () => MicrophoneCore.Decode("""{"version":2,"phase":"off"}""")
        })
        {
            try { unknown(); }
            catch (InvalidDataException) { continue; }
            throw new InvalidDataException("An unknown capture reply was accepted");
        }
        Console.WriteLine($"PASS {calls} capture fixture calls");
    }

    static int Replay(string directory, Func<(IDisposable Core, Func<string, string> Call, Action<string> Decode)> create)
    {
        int calls = 0;
        foreach (var file in Directory.GetFiles(directory, "*.json").Order(StringComparer.Ordinal))
        {
            var (core, call, decode) = create();
            using var _ = core;
            foreach (var step in JsonNode.Parse(File.ReadAllText(file))!.AsArray())
            {
                string reply = call(step!["request"]!.ToJsonString());
                Check(Same(JsonNode.Parse(reply), step["response"]), $"{Path.GetFileName(file)} step {calls}: {reply}");
                if (!step["response"]!.AsObject().ContainsKey("error")) decode(reply);
                calls++;
            }
        }
        return calls;
    }

    static bool Same(JsonNode? left, JsonNode? right) => (left, right) switch
    {
        (null, null) => true,
        (JsonObject a, JsonObject b) => a.Count == b.Count && a.All(pair => b.ContainsKey(pair.Key) && Same(pair.Value, b[pair.Key])),
        (JsonArray a, JsonArray b) => a.Count == b.Count && a.Zip(b).All(pair => Same(pair.First, pair.Second)),
        (JsonValue a, JsonValue b) => a.GetValueKind() == b.GetValueKind() && (a.GetValueKind() == JsonValueKind.Number
            ? double.Parse(a.ToJsonString()) == double.Parse(b.ToJsonString()) : a.ToJsonString() == b.ToJsonString()),
        _ => false
    };

    static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }
}
