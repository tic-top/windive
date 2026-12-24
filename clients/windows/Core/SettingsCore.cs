using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

static class SettingsCore
{
    internal sealed class Failure(string code, string message) : InvalidOperationException(message)
    {
        public string Code => code;
    }

    internal sealed record Shortcut(ushort KeyCode, ulong Modifiers, string Key, string Label, uint NativeModifiers)
    {
        public JsonObject Stored() => new() { ["keyCode"] = KeyCode, ["modifiers"] = Modifiers, ["key"] = Key };
        public bool SameKeys(Shortcut other) => KeyCode == other.KeyCode && Modifiers == other.Modifiers;

        internal static Shortcut? Decode(JsonNode? value) => value == null ? null :
            new(value["keyCode"]!.GetValue<ushort>(), value["modifiers"]!.GetValue<ulong>(), value["key"]!.GetValue<string>(),
                value["label"]!.GetValue<string>(), value["nativeModifiers"]!.GetValue<uint>());
    }

    internal sealed record Write(string? Key, JsonNode? Value, bool Remove);

    internal sealed record Credentials(string Next, string? Token, string? Account, bool Answered);

    internal sealed record Account(string State, string Label, string? Action, string? ActionTitle);

    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr skydive_settings_call(byte[] request);

    [DllImport("SkydiveCore", CallingConvention = CallingConvention.Cdecl)]
    static extern void skydive_string_free(IntPtr text);

    internal static JsonObject Invoke(string request)
    {
        var reply = skydive_settings_call(Encoding.UTF8.GetBytes(request + "\0"));
        try { return JsonNode.Parse(Marshal.PtrToStringUTF8(reply)!)!.AsObject(); }
        finally { skydive_string_free(reply); }
    }

    static JsonNode? Call(string op, JsonObject fields)
    {
        fields["op"] = op;
        var reply = Invoke(fields.ToJsonString());
        if (reply["error"]?.GetValue<string>() is { } code)
            throw new Failure(code, reply["message"]?.GetValue<string>() ?? code);
        return reply["ok"];
    }

    static JsonObject Request(JsonObject stored, JsonObject? others = null)
    {
        var request = others?.DeepClone().AsObject() ?? new JsonObject();
        request["platform"] = "windows";
        request["stored"] = stored.DeepClone();
        return request;
    }

    public static (JsonObject Set, IReadOnlyList<string> Remove) Load(JsonObject stored, bool existing, int? previousOpen)
    {
        var request = Request(stored);
        request["existing"] = existing;
        request["previousOpen"] = previousOpen;
        var reply = Call("load", request)!;
        return (reply["set"]!.AsObject(), reply["remove"]!.AsArray().Select(key => key!.GetValue<string>()).ToArray());
    }

    public static Write Change(string id, JsonNode? value, JsonObject stored, JsonObject? others = null)
    {
        var request = Request(stored, others);
        request["id"] = id;
        request["value"] = value?.DeepClone();
        var reply = Call("change", request)!;
        return new(reply["key"]?.GetValue<string>(), reply["value"]?.DeepClone(), reply["remove"]?.GetValue<bool>() == true);
    }

    public static Shortcut Describe(ushort keyCode, ulong modifiers, string key) =>
        Shortcut.Decode(Call("shortcut", new JsonObject
        {
            ["platform"] = "windows",
            ["shortcut"] = new JsonObject { ["keyCode"] = keyCode, ["modifiers"] = modifiers, ["key"] = key }
        }))!;

    public static (IReadOnlyList<Shortcut> Open, string? Problem, Shortcut? Stop) ShortcutStart(JsonObject stored, JsonObject? others = null)
    {
        var reply = Call("shortcutStart", Request(stored, others))!;
        return (reply["open"]!.AsArray().Select(item => Shortcut.Decode(item)!).ToArray(), reply["problem"]?.GetValue<string>(),
            Shortcut.Decode(reply["stop"]));
    }

    public static string ShortcutFailure(string label, int status) =>
        Call("shortcutFailure", new JsonObject { ["platform"] = "windows", ["label"] = label, ["status"] = status })!.GetValue<string>();

    public static Credentials ReadCredentials(string phase, JsonNode? status, string? account, bool refused, DateTimeOffset now)
    {
        var reply = Call("credentials", new JsonObject
        {
            ["phase"] = phase, ["status"] = status?.DeepClone(), ["account"] = account, ["refused"] = refused,
            ["now"] = now.ToUnixTimeMilliseconds() / 1000.0
        })!;
        return new(reply["next"]!.GetValue<string>(), reply["token"]?.GetValue<string>(), reply["account"]?.GetValue<string>(),
            reply["answered"]?.GetValue<bool>() ?? false);
    }

    public static Account AccountState(string? outcome)
    {
        var reply = Call("accountState", new JsonObject { ["outcome"] = outcome })!;
        return new(reply["state"]!.GetValue<string>(), reply["label"]!.GetValue<string>(), reply["action"]?.GetValue<string>(),
            reply["actionTitle"]?.GetValue<string>());
    }

    public static (string Id, string Page) LoginStarted(JsonNode? result)
    {
        var reply = Call("loginStarted", new JsonObject { ["result"] = result?.DeepClone() })!;
        return (reply["loginId"]!.GetValue<string>(), reply["authUrl"]!.GetValue<string>());
    }

    public static bool LoginFinished(string id, JsonObject message) =>
        Call("loginEvent", new JsonObject { ["loginId"] = id, ["message"] = message.DeepClone() })!["done"]!.GetValue<bool>();
}
