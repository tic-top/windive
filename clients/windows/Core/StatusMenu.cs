using System.Text.Json.Nodes;

static partial class UICore
{
    public sealed record DeveloperPage(bool Visible, string Title, IReadOnlyList<Setting> Rows)
    {
        public static DeveloperPage Read(JsonObject? stored = null, (int Width, int Height)? native = null, bool recordingBusy = false)
        {
            var page = Call(new JsonObject
            {
                ["op"] = "developer", ["platform"] = "windows", ["stored"] = stored?.DeepClone(),
                ["native"] = native is { } size ? new JsonArray(size.Width, size.Height) : null, ["recordingBusy"] = recordingBusy
            })["ok"]!;
            return new(page["visible"]!.GetValue<bool>(), page["title"]!.GetValue<string>(), Decode(page["rows"]!));
        }
    }

    public sealed record SessionIDRow(string Title, string ID, string Label, bool Copied, double RevertsAfter)
    {
        public static SessionIDRow? Read(string? id, bool copied) =>
            Call(new JsonObject { ["op"] = "sessionId", ["id"] = id, ["copied"] = copied })["ok"] is not JsonObject row ? null
                : new(row["title"]!.GetValue<string>(), row["id"]!.GetValue<string>(), row["label"]!.GetValue<string>(),
                    row["copied"]!.GetValue<bool>(), row["revertsAfter"]!.GetValue<double>());
    }

    public enum ComposerAction { ContinueSetup, Show, Hide, StopAndHide }

    public readonly record struct StatusItem(string Title, bool Enabled);

    public sealed record StatusMenu(ComposerAction Action, StatusItem Composer, StatusItem Stop, StatusItem Settings, StatusItem About,
        StatusItem Quit)
    {
        public static StatusMenu Read(bool setupComplete, bool visible, bool active, bool keepSession, bool quitting = false)
        {
            var menu = Call(new JsonObject
            {
                ["op"] = "statusMenu", ["setupComplete"] = setupComplete, ["visible"] = visible, ["active"] = active,
                ["keepSession"] = keepSession, ["quitting"] = quitting
            })["ok"]!;
            StatusItem Item(string name) => new(menu[name]!["title"]!.GetValue<string>(), menu[name]!["enabled"]!.GetValue<bool>());
            var action = menu["composer"]!["action"]!.GetValue<string>() switch
            {
                "continueSetup" => ComposerAction.ContinueSetup,
                "show" => ComposerAction.Show,
                "hide" => ComposerAction.Hide,
                "stopAndHide" => ComposerAction.StopAndHide,
                var name => throw new System.IO.InvalidDataException($"Unknown composer menu action {name}")
            };
            return new(action, Item("composer"), Item("stop"), Item("settings"), Item("about"), Item("quit"));
        }
    }

    public static (string Version, string Build) About(string? version, string? build)
    {
        var about = Call(new JsonObject { ["op"] = "about", ["version"] = version, ["build"] = build })["ok"]!;
        return (about["version"]!.GetValue<string>(), about["build"]!.GetValue<string>());
    }
}
