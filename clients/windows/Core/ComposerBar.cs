using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

public sealed partial class ComposerBar : IDisposable
{
    public enum Form { Expanded, Collapsed, Orb }
    public enum Event { Synchronize, OutsidePress, OrbPress, Collapse, ShowVoice, LeaveInput }
    public enum Source { Usage, Latency, Denial, Check, Voice, Work }
    public enum Issue { Accessibility, ScreenRecording, MicrophoneSettings, SafetyBlocked, SlowConnection }
    public enum Action
    {
        Retry, SwitchModelAndRetry, SignIn, AccessibilitySettings, ScreenSettings, CheckScreenRecording,
        AllowMicrophone, MicrophoneSettings, EngineSettings, Edit, Source
    }

    public sealed record Notice
    {
        public Issue? Issue { get; init; }
        public string? Message { get; init; }
        public string? Detail { get; init; }
        public string? ActionTitle { get; init; }
        public Uri? Link { get; init; }
        public string? Approval { get; init; }
        public bool? Dismissible { get; init; }
    }

    public sealed record ShownNotice(Source Source, string Title, string Icon, Action? Action, string? ActionTitle,
        bool Dismissible, string? Detail, Uri? Link, string? Approval, int Lines);

    public abstract record Row(string Title)
    {
        public sealed record Blossom(string Title) : Row(Title);
        public sealed record Task(string Title, bool Shimmers) : Row(Title);
        public sealed record Voice(string Title) : Row(Title);
        public sealed record Notice(ShownNotice Shown) : Row(Shown.Title);
    }

    public sealed record Facts
    {
        public string Text { get; init; } = "";
        public bool FitsOneLine { get; init; } = true;
        public double TextHeight { get; init; }
        public bool VoiceOn { get; init; }
        public bool VoiceStarting { get; init; }
        public bool Muted { get; init; }
        public string? Session { get; init; }
        public bool Working { get; init; }
        public string? Task { get; init; }
        public bool Interrupted { get; init; }
        public bool Replacing { get; init; }
        public bool ServerClosed { get; init; }
        public bool CheckingSafety { get; init; }
        public bool MenuOpen { get; init; }
    }

    public sealed record Presentation(Form Form, Row? Top, Row? Below, Row? Bottom, string MicrophoneValue,
        string? Placeholder, double? Deadline, string? MicrophoneProblem = null, double TextHeight = 0, bool Composing = false)
    {
        public IEnumerable<Row> Rows => new[] { Top, Below, Bottom }.OfType<Row>();
    }

    sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Handle() : base(true) => SetHandle(UICore.NewHandle());
        protected override bool ReleaseHandle()
        {
            UICore.FreeHandle(handle);
            return true;
        }
    }

    readonly Handle handle = new();

    public void Dispose() => handle.Dispose();

    static string Name<T>(T value) where T : struct, Enum => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    static T Parse<T>(string? name) where T : struct, Enum =>
        Enum.GetValues<T>().Cast<T?>().FirstOrDefault(value => Name(value!.Value) == name)
            ?? throw new InvalidDataException($"Unknown {typeof(T).Name} {name}");

    JsonNode? Call(JsonObject request)
    {
        var reply = UICore.Invoke(handle.DangerousGetHandle(), request.ToJsonString());
        return reply.TryGetPropertyValue("ok", out var ok) ? ok : throw new InvalidDataException($"Composer bar: {reply}");
    }

    public (Presentation Shown, Source[] Closed) Update(Event change, Facts facts, double at)
    {
        var reply = Call(new JsonObject
        {
            ["op"] = "bar", ["event"] = Name(change), ["at"] = at,
            ["facts"] = new JsonObject
            {
                ["text"] = facts.Text, ["fitsOneLine"] = facts.FitsOneLine, ["textHeight"] = facts.TextHeight, ["voiceOn"] = facts.VoiceOn,
                ["voiceStarting"] = facts.VoiceStarting, ["muted"] = facts.Muted, ["session"] = facts.Session,
                ["working"] = facts.Working, ["task"] = facts.Task, ["interrupted"] = facts.Interrupted,
                ["replacing"] = facts.Replacing, ["serverClosed"] = facts.ServerClosed, ["checkingSafety"] = facts.CheckingSafety,
                ["menuOpen"] = facts.MenuOpen
            }
        })!;
        var rows = reply["rows"]!;
        var shown = new Presentation(Parse<Form>(reply["form"]!.GetValue<string>()), Decode(rows["top"]), Decode(rows["below"]),
            Decode(rows["bottom"]), reply["microphone"]!.GetValue<string>(),
            reply["placeholder"]?.GetValue<string>(), reply["deadline"]?.GetValue<double>(),
            reply["microphoneProblem"]?.GetValue<string>(), reply["textHeight"]!.GetValue<double>(), reply["composing"]!.GetValue<bool>());
        return (shown, reply["closed"]!.AsArray().Select(source => Parse<Source>(source!.GetValue<string>())).ToArray());
    }

    public void Show(Notice? notice, Source from)
    {
        var request = new JsonObject { ["op"] = "notice", ["source"] = Name(from) };
        if (notice != null)
        {
            if (notice.Issue is { } issue) request["issue"] = Name(issue);
            request["message"] = notice.Message;
            request["detail"] = notice.Detail;
            request["actionTitle"] = notice.ActionTitle;
            request["link"] = notice.Link?.OriginalString;
            request["approval"] = notice.Approval;
            if (notice.Dismissible is { } dismissible) request["dismissible"] = dismissible;
        }
        Call(request);
    }

    public bool Dismiss(Source source) =>
        Call(new JsonObject { ["op"] = "dismissNotice", ["source"] = Name(source) })!.GetValue<bool>();

    internal SubmitMotion.Animation? NextAnimation =>
        Call(new JsonObject { ["op"] = "nextAnimation" })?.GetValue<string>() is { } name ? Parse<SubmitMotion.Animation>(name) : null;

    internal void Submitted(SubmitMotion.Animation? animation, double at) => Call(new JsonObject
    {
        ["op"] = "submitted", ["animation"] = animation is { } moving ? Name(moving) : null, ["at"] = at
    });

    internal static Row? Decode(JsonNode? row)
    {
        if (row == null) return null;
        string title = row["title"]!.GetValue<string>(), kind = row["kind"]!.GetValue<string>();
        return kind switch
        {
            "blossom" => new Row.Blossom(title),
            "task" => new Row.Task(title, row["shimmers"]!.GetValue<bool>()),
            "voice" => new Row.Voice(title),
            "notice" => new Row.Notice(new(Parse<Source>(row["source"]!.GetValue<string>()), title, row["icon"]!.GetValue<string>(),
                row["action"]?.GetValue<string>() is { } action ? Parse<Action>(action) : null,
                row["actionTitle"]?.GetValue<string>(), row["dismissible"]!.GetValue<bool>(), row["detail"]?.GetValue<string>(),
                Uri.TryCreate(row["link"]?.GetValue<string>(), UriKind.Absolute, out var link) ? link : null, row["approval"]?.GetValue<string>(),
                row["lines"]!.GetValue<int>())),
            _ => throw new InvalidDataException($"Unknown composer row {kind}")
        };
    }
}
