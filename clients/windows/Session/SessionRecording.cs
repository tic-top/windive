using System.Text.Json.Nodes;

static class SessionRecording
{
    internal static string DefaultFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Skydive");

    internal static string Folder(RecordingCore.Options options) => options.Folder.Length == 0 ? DefaultFolder : options.Folder;

    internal static double? Start(RecordingCore.Options options, JsonObject details, IRealtimePeer peer)
    {
        string folder = Folder(options);
        if (RecordingCore.Create(options, folder, details, DateTime.Now, Guid.NewGuid()) is not { } plan) return null;
        Directory.CreateDirectory(folder);
        peer.Record(plan.Command);
        return plan.TrailingSeconds;
    }
}
