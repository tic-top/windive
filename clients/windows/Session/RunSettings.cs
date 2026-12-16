using System.Text.Json.Nodes;

/// The settings of one app run with their launch defaults, from the core
/// (core/src/ui/settings.rs). macOS keeps the same values on `ViewState`; like macOS nothing is
/// saved between runs.
sealed class RunSettings
{
    public IReadOnlyList<UICore.Setting> Rows { get; }
    readonly Dictionary<string, JsonNode?> values;

    /// `id` and the change's effect (`nextSession`, `restartSession`, `clearWhenOff`).
    public event Action<string, string>? Changed;

    public RunSettings(IEnumerable<string> args)
    {
        Rows = UICore.Settings(args);
        values = Rows.ToDictionary(row => row.Id, row => row.Value?.DeepClone());
    }

    public string Reasoning => Text("reasoning") ?? "medium";
    public bool FrameTelemetry => Flag("frameTelemetry");
    public bool OfferInk => Flag("offerInk");
    public bool MultiDisplay => Flag("multiDisplay");
    public bool IncludeUI => Flag("includeUI");
    public bool CompositeCursor => Flag("compositeCursor");
    public bool RememberPrompts => Flag("rememberPrompts");

    public bool Flag(string id) => values.GetValueOrDefault(id)?.GetValue<bool>() ?? false;
    public string? Text(string id) => values.GetValueOrDefault(id)?.GetValue<string>();

    public void Set(string id, JsonNode value)
    {
        var row = Rows.Single(item => item.Id == id);
        if (JsonNode.DeepEquals(values[id], value)) return;
        values[id] = value;
        Changed?.Invoke(id, row.Effect);
    }
}
