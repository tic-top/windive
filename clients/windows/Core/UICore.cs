using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

/// The user-facing flow and copy from the Rust core (core/src/ui): the string
/// catalog, the setup steps, the composer's controls and menu, the settings and the notices.
/// Same type and method names as clients/macos/Core/UICore.swift; windows and controls stay
/// native (WinForms).
public static partial class UICore
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_ui_new();

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_ui_free(IntPtr handle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_ui_call(IntPtr handle, byte[] request);

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_string_free(IntPtr text);

    /// One JSON request through the C ABI (`handle` zero for stateless ops).
    internal static JsonObject Invoke(IntPtr handle, string request)
    {
        IntPtr raw = skydive_ui_call(handle, Encoding.UTF8.GetBytes(request + "\0"));
        if (raw == IntPtr.Zero) throw new InvalidDataException("UI core: no reply");
        try { return JsonNode.Parse(Marshal.PtrToStringUTF8(raw)!)!.AsObject(); }
        finally { skydive_string_free(raw); }
    }

    internal static JsonObject Call(JsonObject request) => Invoke(IntPtr.Zero, request.ToJsonString());

    /// Fresh handles for the fixture replay in tests/WindowsUI.
    internal static IntPtr NewHandle() => skydive_ui_new();
    internal static void FreeHandle(IntPtr handle) => skydive_ui_free(handle);

    static readonly Lazy<Dictionary<string, string>> catalog = new(() =>
        Call(new JsonObject { ["op"] = "catalog" })["ok"]!.AsObject()
            .ToDictionary(item => item.Key, item => item.Value!.GetValue<string>()));

    /// The catalog text for `id`, `{name}` filled from `args` by the core. An unknown id shows
    /// as itself (`cargo test` checks every id named here).
    public static string Text(string id, JsonObject? args = null)
    {
        if (args == null) return catalog.Value.GetValueOrDefault(id, id);
        return Call(new JsonObject { ["op"] = "text", ["id"] = id, ["args"] = args })["ok"]?.GetValue<string>() ?? id;
    }

    /// The notice for a commands-core failure name (`unsupported` names the command type).
    public static string Failure(string name, string? type = null)
    {
        var request = new JsonObject { ["op"] = "failure", ["name"] = name };
        if (type != null) request["type"] = type;
        return Call(request)["ok"]?.GetValue<string>() ?? name;
    }

    /// The notice for a `session.closed` reason; null for an ordinary close.
    public static string? Closed(string? reason) =>
        Call(new JsonObject { ["op"] = "closed", ["reason"] = reason })["ok"]?.GetValue<string>();

    /// One physical Esc press at `at` seconds: whether it stops Skydive (the second within a second),
    /// and the press to pass as `previous` next time (core `escape`).
    public static (bool Stop, double? Previous) Escape(bool active, bool composing, double at, double? previous, bool drawings, bool typing)
    {
        var reply = Call(new JsonObject
        {
            ["op"] = "escape", ["active"] = active, ["composing"] = composing, ["drawings"] = drawings, ["typing"] = typing,
            ["at"] = at, ["previous"] = previous
        })["ok"]!;
        return (reply["stop"]!.GetValue<bool>(), reply["previous"]?.GetValue<double>());
    }

    // Settings

    public sealed record Option(string Id, string Title);

    public sealed record Setting(string Id, string Kind, string? Section, string Title, string? Help, JsonNode? Value,
        IReadOnlyList<Option> Options, string Effect, double Minimum, double Maximum, string? Locked, bool Hidden);

    public static IReadOnlyList<Setting> Settings(IEnumerable<string> args, JsonObject? stored = null, string documents = "",
        bool recordingBusy = false)
    {
        var reply = Call(new JsonObject
        {
            ["op"] = "settings", ["platform"] = "windows",
            ["args"] = new JsonArray(args.Select(arg => (JsonNode?)arg).ToArray()),
            ["stored"] = stored?.DeepClone(), ["documents"] = documents, ["recordingBusy"] = recordingBusy
        });
        return Decode(reply["ok"]!);
    }

    static IReadOnlyList<Setting> Decode(JsonNode rows) =>
        rows.AsArray().Select(row => new Setting(row!["id"]!.GetValue<string>(), row["kind"]!.GetValue<string>(),
            row["section"]?.GetValue<string>(), row["title"]!.GetValue<string>(), row["help"]?.GetValue<string>(), row["value"]?.DeepClone(),
            (row["options"]?.AsArray() ?? []).Select(option => new Option(option!["id"]!.GetValue<string>(),
                option["title"]!.GetValue<string>())).ToArray(),
            row["effect"]!.GetValue<string>(), row["minimum"]?.GetValue<double>() ?? 0,
            row["maximum"]?.GetValue<double>() ?? 0, row["locked"]?.GetValue<string>(),
            row["hidden"]?.GetValue<bool>() ?? false)).ToArray();

    // Composer

    public sealed record ComposerView(string Caption, IReadOnlyList<string> Trailing, JsonObject Labels,
        (string Title, string Detail)? VoiceTip, bool Dismiss, bool CompactLeading,
        bool CompactActive, bool CompactWide, bool CompactStop, string StopTip, bool StopReconnecting, ComposerLayout Layout)
    {
        public string Label(string name) => Labels[name]?.GetValue<string>() ?? name;
    }

    public sealed record ComposerSlot(string Control, System.Drawing.RectangleF Frame);

    public sealed record ComposerLayout(double CapsuleTop, double CapsuleShift, System.Drawing.SizeF? CapsuleSize,
        double EditorLeading, double EditorTrailing, double EditorHeight, double? AnchorTrailing, double TrailingWidth,
        IReadOnlyList<ComposerSlot> Trailing, System.Drawing.RectangleF? Dismiss, System.Drawing.RectangleF? VoiceTip,
        double VoiceTipRadius, double RowGap, System.Drawing.RectangleF Orb, System.Drawing.RectangleF Pill,
        double LabelLeading, double LabelTrailing, IReadOnlyList<ComposerSlot> CompactSlots)
    {
        public static ComposerLayout From(JsonNode json)
        {
            static double Number(JsonNode? value) => value?.GetValue<double>() ?? 0;
            static System.Drawing.RectangleF? Rect(JsonNode? value) => value is null ? null
                : new((float)Number(value["x"]), (float)Number(value["y"]), (float)Number(value["width"]), (float)Number(value["height"]));
            static ComposerSlot[] Slots(JsonNode? value) => (value?.AsArray() ?? []).Select(slot =>
                new ComposerSlot(slot!["id"]!.GetValue<string>(), Rect(slot)!.Value)).ToArray();
            var capsule = json["capsule"]!;
            var size = capsule["size"];
            var editor = json["editor"];
            var trailing = json["trailing"]!;
            var compact = json["compact"]!;
            var tip = json["voiceTip"];
            return new ComposerLayout(Number(capsule["top"]), Number(capsule["x"]),
                size is null ? null : new System.Drawing.SizeF((float)Number(size["width"]), (float)Number(size["height"])),
                Number(editor?["leading"]), Number(editor?["trailing"]), Number(editor?["height"]),
                trailing["anchor"] is { } anchor ? Number(anchor["trailing"]) : null, Number(trailing["width"]),
                Slots(trailing["slots"]), Rect(json["dismiss"]), Rect(tip), Number(tip?["radius"]), Number(json["rowGap"]),
                Rect(compact["orb"])!.Value, Rect(compact["pill"])!.Value, Number(compact["label"]!["leading"]),
                Number(compact["label"]!["trailing"]), Slots(compact["slots"]));
        }
    }

    public static ComposerView Composer(bool voiceCoach, bool voiceStarting, bool voiceOn, bool working,
        bool muted, bool hasInput, string? activityLabel, string? previewLabel = null, bool reconnecting = false,
        string? stopShortcut = null)
    {
        var view = Call(new JsonObject
        {
            ["op"] = "composer", ["voiceCoach"] = voiceCoach, ["voiceStarting"] = voiceStarting, ["voiceOn"] = voiceOn,
            ["working"] = working, ["muted"] = muted, ["hasInput"] = hasInput,
            ["activityLabel"] = activityLabel, ["previewLabel"] = previewLabel,
            ["reconnecting"] = reconnecting, ["stopShortcut"] = stopShortcut
        })["ok"]!;
        var tip = view["voiceTip"];
        return new ComposerView(view["caption"]!.GetValue<string>(),
            view["trailing"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray(),
            view["labels"]!.AsObject(),
            tip == null ? null : (tip["title"]!.GetValue<string>(), tip["detail"]!.GetValue<string>()),
            view["dismiss"]!.GetValue<bool>(),
            view["compact"]!["leading"]!.GetValue<bool>(),
            view["compact"]!["active"]!.GetValue<bool>(),
            view["compact"]!["wide"]!.GetValue<bool>(), view["compact"]!["stop"]!.GetValue<bool>(),
            view["stop"]!["tip"]!.GetValue<string>(), view["stop"]!["reconnecting"]!.GetValue<bool>(),
            ComposerLayout.From(view["layout"]!));
    }

    // Composer menu

    /// A saved checkpoint (`RealtimeHistory.Continuation`) and a task (`RealtimeHistory.TaskSummary`).
    public sealed record Saved(bool CanResumeRemotely, bool HasTaskNotes, int HistoryItemCount, string? ExitKind = null);
    public sealed record TaskEntry(string Title, string State);

    public sealed record MenuInput(bool Connected, bool RememberPrompts, bool RememberTasks, bool ResumeNext,
        Saved? Saved,
        IReadOnlyList<(string Title, bool Open, bool Retained)> Canvases,
        IReadOnlyList<TaskEntry> PreviousTasks, IReadOnlyList<TaskEntry> Tasks,
        IReadOnlyList<string> RecentPrompts);

    /// `{canResume, items}`; items are the core's JSON entries (`kind` toggle, text, canvases, list,
    /// prompts, button), in menu order.
    public static (bool CanResume, JsonArray Items) Menu(MenuInput input)
    {
        static JsonArray Tasks(IEnumerable<TaskEntry> list) =>
            new(list.Select(task => (JsonNode?)new JsonObject { ["title"] = task.Title, ["state"] = task.State }).ToArray());
        var request = new JsonObject
        {
            ["op"] = "menu", ["connected"] = input.Connected, ["rememberPrompts"] = input.RememberPrompts,
            ["rememberTasks"] = input.RememberTasks,
            ["resumeNext"] = input.ResumeNext,
            ["canvases"] = new JsonArray(input.Canvases.Select(canvas => (JsonNode?)new JsonObject
                { ["title"] = canvas.Title, ["open"] = canvas.Open, ["retained"] = canvas.Retained }).ToArray()),
            ["previousTasks"] = Tasks(input.PreviousTasks), ["tasks"] = Tasks(input.Tasks),
            ["recentPrompts"] = new JsonArray(input.RecentPrompts.Select(prompt => (JsonNode?)prompt).ToArray())
        };
        if (input.Saved is { } saved)
        {
            var fields = new JsonObject
            {
                ["canResumeRemotely"] = saved.CanResumeRemotely, ["hasTaskNotes"] = saved.HasTaskNotes,
                ["historyItemCount"] = saved.HistoryItemCount
            };
            if (saved.ExitKind != null) fields["exitKind"] = saved.ExitKind;
            request["saved"] = fields;
        }
        var reply = Call(request)["ok"]!;
        return (reply["canResume"]!.GetValue<bool>(), reply["items"]!.AsArray());
    }

    sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Handle() : base(true) => SetHandle(skydive_ui_new());
        protected override bool ReleaseHandle()
        {
            skydive_ui_free(handle);
            return true;
        }
    }

    public sealed class Prompts : IDisposable
    {
        public sealed record View(IReadOnlyList<string> Items, IReadOnlyList<string> Recent);

        readonly Handle handle = new();

        public void Dispose() => handle.Dispose();

        JsonObject Send(JsonObject request) => Invoke(handle.DangerousGetHandle(), request.ToJsonString());

        public View Open(IEnumerable<string> items) => Decode(Send(new JsonObject
        {
            ["op"] = "promptsOpen", ["items"] = new JsonArray(items.Select(item => (JsonNode?)item).ToArray())
        }));

        public View Record(string text) => Decode(Send(new JsonObject { ["op"] = "promptsRecord", ["text"] = text }));

        public (View View, bool ClearsText) Clear(string text)
        {
            var reply = Send(new JsonObject { ["op"] = "promptsClear", ["text"] = text });
            return (Decode(reply), reply["ok"]!["clearsText"]!.GetValue<bool>());
        }

        public string? Recall(bool up, string text, bool firstLine, bool sending) => Send(new JsonObject
        {
            ["op"] = "promptsRecall", ["up"] = up, ["text"] = text, ["firstLine"] = firstLine, ["sending"] = sending
        })["ok"]?.GetValue<string>();

        static View Decode(JsonObject reply)
        {
            var view = reply["ok"] ?? throw new InvalidDataException("UI core: prompts");
            string[] Texts(string name) => view[name]!.AsArray().Select(item => item!.GetValue<string>()).ToArray();
            return new View(Texts("items"), Texts("recent"));
        }
    }

    // Setup

    /// The setup of one app run (one core handle).
    public sealed class Setup : IDisposable
    {
        public sealed record Action(string Id, string Title, bool Enabled, bool Prominent, double? Width);

        /// `Keys` is the open shortcut the shortcut step shows.
        public sealed record View(string Step, string Heading, string? Detail, string? Note, bool Back,
            IReadOnlyList<Action> Actions, bool VoiceCoach, string? Keys, double? Sky, bool Returning, string Saved, bool Composer,
            Practice? Practice, string? DetailLabel = null, string? Disclosure = null, bool Stopping = false, bool EscapeCloses = true);

        readonly Handle handle = new();

        public void Dispose() => handle.Dispose();

        JsonObject Send(JsonObject request) => Invoke(handle.DangerousGetHandle(), request.ToJsonString());

        public View Open(string platform, string? step, bool requiresAccount = true, JsonNode? practice = null) =>
            Decode(Send(new JsonObject { ["op"] = "open", ["platform"] = platform, ["step"] = step,
                ["requiresAccount"] = requiresAccount, ["practice"] = practice?.DeepClone() }));

        public View Facts(bool capture, bool control, bool checkingAccount, bool microphoneDenied, string? shortcut,
            bool running = false, bool composerHidden = false, string? accountNotice = null, string? stopShortcut = null) =>
            Decode(Send(new JsonObject
            {
                ["op"] = "facts", ["capture"] = capture, ["control"] = control,
                ["checkingAccount"] = checkingAccount, ["microphoneDenied"] = microphoneDenied,
                ["shortcut"] = shortcut, ["stopShortcut"] = stopShortcut, ["running"] = running, ["composerHidden"] = composerHidden,
                ["accountNotice"] = accountNotice
            }));

        public View Practise(PracticeAction action)
        {
            var request = action.Request;
            request["op"] = "practice";
            return Decode(Send(request));
        }

        /// Applies a setup event; returns the new view when the step changed.
        public View? Event(string name)
        {
            var reply = Send(new JsonObject { ["op"] = "event", ["name"] = name });
            return reply["changed"]?.GetValue<bool>() == true ? Decode(reply) : null;
        }

        public View Current() => Decode(Send(new JsonObject { ["op"] = "view" }));

        static View Decode(JsonObject reply)
        {
            var view = reply["ok"] ?? throw new InvalidDataException($"UI core: {reply}");
            return new View(view["step"]!.GetValue<string>(), view["heading"]!.GetValue<string>(),
                view["detail"]?.GetValue<string>(), view["note"]?.GetValue<string>(), view["back"]!.GetValue<bool>(),
                view["actions"]!.AsArray().Select(action => new Action(action!["id"]!.GetValue<string>(),
                    action["title"]!.GetValue<string>(), action["enabled"]!.GetValue<bool>(),
                    action["prominent"]!.GetValue<bool>(), action["width"]?.GetValue<double>())).ToArray(),
                view["voiceCoach"]!.GetValue<bool>(), view["keys"]?.GetValue<string>(), view["sky"]?.GetValue<double>(),
                view["returning"]!.GetValue<bool>(), view["saved"]!.GetValue<string>(), view["composer"]!.GetValue<bool>(),
                Practice.Decode(view["practice"]), view["detailLabel"]?.GetValue<string>(), view["disclosure"]?.GetValue<string>(),
                view["stopping"]!.GetValue<bool>(), view["escapeCloses"]!.GetValue<bool>());
        }
    }
}
