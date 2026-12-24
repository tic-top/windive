using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

static class RecordingCore
{
    internal sealed record Options(bool Enabled, bool Microphone, string Folder, double TrailingSeconds, bool Rotate, double RotationMinutes);
    internal sealed record Plan(string Path, double TrailingSeconds, byte[] Command);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_recording_call([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

    internal static string Reply(string request) => CaptureCore.Take(skydive_recording_call(request));

    internal static Plan? Create(Options options, string folder, JsonObject details, DateTime now, Guid id)
    {
        var request = new JsonObject
        {
            ["version"] = 1, ["op"] = "plan", ["saveVideo"] = options.Enabled, ["includeMicrophone"] = options.Microphone,
            ["folder"] = folder, ["rotate"] = options.Rotate, ["rotationMinutes"] = options.RotationMinutes,
            ["trailingSeconds"] = options.TrailingSeconds, ["id"] = id.ToString(), ["details"] = details,
            ["now"] = new JsonObject
            {
                ["year"] = now.Year, ["month"] = now.Month, ["day"] = now.Day,
                ["hour"] = now.Hour, ["minute"] = now.Minute, ["second"] = now.Second
            }
        };
        var reply = JsonNode.Parse(Reply(request.ToJsonString()))!.AsObject();
        if (reply["error"] is JsonValue error) throw new InvalidDataException($"Recording core: {error}");
        if (reply["plan"] is not JsonObject plan) return null;
        return new Plan(plan["path"]!.GetValue<string>(), plan["trailingSeconds"]!.GetValue<double>(),
            Encoding.UTF8.GetBytes(plan["command"]!.ToJsonString()));
    }
}
