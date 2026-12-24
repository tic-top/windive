using System.Text;
using System.Text.Json.Nodes;

static class RecordingChecks
{
    public static void Run(string root)
    {
        var cases = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "recording/plan.json")))!.AsArray();
        foreach (var item in cases)
        {
            var reply = JsonNode.Parse(RecordingCore.Reply(item!["request"]!.ToJsonString()));
            Check(JsonNode.DeepEquals(reply, item["response"]), item["name"]!.GetValue<string>());
        }
        var options = new RecordingCore.Options(true, false, "", 90, true, 5);
        var now = new DateTime(2026, 7, 4, 9, 5, 7);
        var id = Guid.Parse("0a1b2c3d-0000-4000-8000-000000000000");
        var plan = RecordingCore.Create(options, "/m", new JsonObject { ["voice"] = true }, now, id)!;
        var command = JsonNode.Parse(Encoding.UTF8.GetString(plan.Command))!;
        Check(plan.Path == "/m/Skydive-2026-07-04_09-05-07-0A1B2C3D.mp4" && plan.TrailingSeconds == 60, plan.Path);
        Check(command["path"]!.GetValue<string>() == plan.Path && command["rotationSeconds"]!.GetValue<double>() == 300 &&
            !command["microphone"]!.GetValue<bool>() && command["opening"]!["voice"]!.GetValue<bool>(), "record command");
        Check(RecordingCore.Create(options with { Enabled = false }, "/m", [], now, id) == null, "recording off");
        Console.WriteLine($"PASS {cases.Count} shared recording plans");
    }

    static void Check(bool valid, string name)
    {
        if (!valid) throw new InvalidDataException($"Recording: {name}");
    }
}
