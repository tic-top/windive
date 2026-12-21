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
public static class UICore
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
    public static (bool Stop, double? Previous) Escape(double at, double? previous)
    {
        var reply = Call(new JsonObject { ["op"] = "escape", ["at"] = at, ["previous"] = previous })["ok"]!;
        return (reply["stop"]!.GetValue<bool>(), reply["previous"]?.GetValue<double>());
    }

    // Settings

    public sealed record Option(string Id, string Title);

    public sealed record Setting(string Id, string Kind, string Title, string? Help, JsonNode? Value,
        IReadOnlyList<Option> Options, string Effect);

    public static IReadOnlyList<Setting> Settings(IEnumerable<string> args)
    {
        var reply = Call(new JsonObject
        {
            ["op"] = "settings", ["platform"] = "windows",
            ["args"] = new JsonArray(args.Select(arg => (JsonNode?)arg).ToArray())
        });
        return reply["ok"]!.AsArray().Select(row => new Setting(row!["id"]!.GetValue<string>(), row["kind"]!.GetValue<string>(),
            row["title"]!.GetValue<string>(), row["help"]?.GetValue<string>(), row["value"]?.DeepClone(),
            (row["options"]?.AsArray() ?? []).Select(option => new Option(option!["id"]!.GetValue<string>(),
                option["title"]!.GetValue<string>())).ToArray(),
            row["effect"]!.GetValue<string>())).ToArray();
    }

    // Composer

    /// What the hover × does: never ends a session.
    public enum Dismiss { Collapse, Hide }

    /// `Dismiss` is null while the voice coach shows beside the setup.
    public sealed record ComposerView(string Caption, IReadOnlyList<string> Trailing, JsonObject Labels,
        (string Title, string Detail)? VoiceTip, Dismiss? Dismiss, string CompactLabel, bool CompactLeading,
        bool CompactWide, bool CompactStop, bool CompactResume)
    {
        public string Label(string name) => Labels[name]?.GetValue<string>() ?? name;
    }

    public static ComposerView Composer(bool voiceCoach, bool voiceStarting, bool voiceOn, bool working,
        bool suppressCommands, bool hasInput, string? activityLabel, string? previewLabel = null, bool voiceBuffered = false)
    {
        var view = Call(new JsonObject
        {
            ["voiceBuffered"] = voiceBuffered,
            ["op"] = "composer", ["voiceCoach"] = voiceCoach, ["voiceStarting"] = voiceStarting, ["voiceOn"] = voiceOn,
            ["working"] = working, ["suppressCommands"] = suppressCommands, ["hasInput"] = hasInput,
            ["activityLabel"] = activityLabel, ["previewLabel"] = previewLabel
        })["ok"]!;
        var tip = view["voiceTip"];
        return new ComposerView(view["caption"]!.GetValue<string>(),
            view["trailing"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray(),
            view["labels"]!.AsObject(),
            tip == null ? null : (tip["title"]!.GetValue<string>(), tip["detail"]!.GetValue<string>()),
            view["dismiss"]?.GetValue<string>() switch
            {
                null => null,
                "collapse" => Dismiss.Collapse,
                "hide" => Dismiss.Hide,
                var other => throw new InvalidDataException($"Unknown composer dismiss {other}")
            },
            view["compact"]!["label"]!.GetValue<string>(), view["compact"]!["leading"]!.GetValue<bool>(),
            view["compact"]!["wide"]!.GetValue<bool>(), view["compact"]!["stop"]!.GetValue<bool>(),
            view["compact"]!["resumeVoice"]!.GetValue<bool>());
    }

    // Composer menu

    /// A saved checkpoint (`RealtimeHistory.Continuation`) and a task (`RealtimeHistory.TaskSummary`).
    public sealed record Saved(bool CanResumeRemotely, bool HasTaskNotes, int HistoryItemCount, string? ExitKind = null);
    public sealed record TaskEntry(string Title, string State);

    public sealed record MenuInput(bool Connected, bool RememberPrompts, bool ResumeNext,
        Saved? Saved, (long Input, long Output)? Totals,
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
        if (input.Totals is { } totals) request["totals"] = new JsonObject { ["input"] = totals.Input, ["output"] = totals.Output };
        var reply = Call(request)["ok"]!;
        return (reply["canResume"]!.GetValue<bool>(), reply["items"]!.AsArray());
    }

    // Setup

    /// The setup of one app run (one core handle).
    public sealed class Setup : IDisposable
    {
        public sealed record Action(string Id, string Title, bool Enabled);

        /// `Keys` is the open shortcut the shortcut step shows.
        public sealed record View(string Step, string Heading, string? Detail, string? Note, bool Back,
            IReadOnlyList<Action> Actions, bool VoiceCoach, string? Keys);

        sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public Handle() : base(true) => SetHandle(skydive_ui_new());
            protected override bool ReleaseHandle()
            {
                skydive_ui_free(handle);
                return true;
            }
        }

        readonly Handle handle = new();

        public void Dispose() => handle.Dispose();

        JsonObject Send(JsonObject request) => Invoke(handle.DangerousGetHandle(), request.ToJsonString());

        public View Open(string platform, string? step, bool requiresAccount = true) =>
            Decode(Send(new JsonObject { ["op"] = "open", ["platform"] = platform, ["step"] = step,
                ["requiresAccount"] = requiresAccount }));

        public View Facts(bool capture, bool control, bool checkingAccount, bool microphoneDenied) =>
            Decode(Send(new JsonObject
            {
                ["op"] = "facts", ["capture"] = capture, ["control"] = control,
                ["checkingAccount"] = checkingAccount, ["microphoneDenied"] = microphoneDenied
            }));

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
                    action["title"]!.GetValue<string>(), action["enabled"]!.GetValue<bool>())).ToArray(),
                view["voiceCoach"]!.GetValue<bool>(), view["keys"]?.GetValue<string>());
        }
    }
}
