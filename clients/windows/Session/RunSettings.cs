using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

sealed class RunSettings(SettingsStore store)
{
    readonly Dictionary<string, JsonNode?> session = [];

    public SettingsStore Store => store;
    public IReadOnlyList<UICore.Setting> Rows => store.Rows;

    public event Action<string, string>? Changed;

    public RunSettings(IEnumerable<string> args) : this(new SettingsStore(args)) { }

    public string Reasoning => Text("reasoning") ?? "xhigh";
    public string MouseSpeed => Text("mouseSpeed") ?? "balanced";
    public string LocalCursor => Text("localCursor") ?? "skydive";
    public bool OfferInk => Flag("offerInk");
    public IReadOnlyList<string> InkTools => Names("inkTools");
    public double InkSmoothing => Number("inkSmoothing");
    public double InkSpeed => Number("inkSpeed");
    public bool MultiDisplay => Flag("multiDisplay");
    public bool IncludeUI => Flag("includeUI");
    public bool CompositeCursor => Flag("compositeCursor");
    public bool RememberPrompts => Flag("rememberPrompts");
    public bool RememberTasks => Flag("rememberTasks");

    public bool KeepSession => Flag("keepSession");
    public double TextEventMs => Number("textEventDelay");
    public double TopOffset => Number("composerTopOffset");

    public VideoOptions Video => new(Text("videoScale"), Number("videoQuality"), Number("fixedFrameRate"), Text("frameRate") == "display");

    public Func<ApplicationCore.ControlKind, double> QuietPeriods()
    {
        double pointer = Number("pointerQuietPeriod"), keyboard = Number("keyboardQuietPeriod"), click = Number("clickQuietPeriod");
        return kind => kind switch
        {
            ApplicationCore.ControlKind.Move => pointer,
            ApplicationCore.ControlKind.KeyDown or ApplicationCore.ControlKind.KeyUp or ApplicationCore.ControlKind.KeyboardPulse => keyboard,
            ApplicationCore.ControlKind.ButtonDown or ApplicationCore.ControlKind.ButtonUp or ApplicationCore.ControlKind.Scroll or
                ApplicationCore.ControlKind.ClickPulse => click,
            _ => 0
        };
    }

    public RecordingCore.Options Recording => new(Flag("saveVideo"), Flag("saveVoiceAudio"), Text("videoFolder") ?? "",
        Number("recordingTrailing"), Flag("rotateVideoFiles"), Number("recordingRotation"));

    public double MicrophoneVolume =>
        MicrophoneAudio.Volume(store.Stored["skydive.microphoneVolume"] is JsonValue stored && stored.TryGetValue(out double volume) ? volume : 1);

    public double Number(string id) => Value(id)?.GetValue<double>() ?? 0;
    public bool Flag(string id) => Value(id)?.GetValue<bool>() ?? false;
    public string? Text(string id) => Value(id)?.GetValue<string>();

    public IReadOnlyList<string> Names(string id) =>
        Value(id)?.AsArray().Select(name => name!.GetValue<string>()).ToArray() ?? [];

    public bool Choose(string id, int number, bool repeated = false)
    {
        var options = store.Row(id).Options;
        if (number < 1 || number > options.Count) return false;
        if (!repeated) Set(id, options[number - 1].Id);
        return true;
    }

    JsonNode? Value(string id) => session.TryGetValue(id, out var value) ? value : store.Row(id).Value;

    public void Set(string id, JsonNode? value)
    {
        if (JsonNode.DeepEquals(Value(id), value)) return;
        var write = store.Validate(id, value);
        if (write.Key == null) session[id] = value;
        else store.Commit(write);
        Changed?.Invoke(id, store.Row(id).Effect);
    }
}
