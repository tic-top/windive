using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

sealed class PromptHistory : IDisposable
{
    const int WaitMs = 100, RetryMs = 5;

    readonly string? store;
    readonly UICore.Prompts core = new();
    bool loaded, wiping;

    internal IReadOnlyList<string> Items { get; private set; } = [];
    internal IReadOnlyList<string> Recent { get; private set; } = [];
    internal bool Enabled { get; private set; }
    internal Exception? Failure { get; private set; }

    internal static string DefaultStore => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenSkydive", "launcher-history");

    static bool EnabledByDefault => UICore.Settings([]).Single(row => row.Id == "rememberPrompts").Value!.GetValue<bool>();

    internal PromptHistory(string? store = null)
    {
        this.store = store;
        if (store == null)
        {
            loaded = true;
            Enabled = EnabledByDefault;
            return;
        }
        using var turn = TakeTurn();
        if (turn != null) DeletePending();
        Reload();
    }

    internal bool Enable(bool value, string text)
    {
        using var turn = TakeTurn();
        Enabled = value;
        wiping = false;
        if (value)
        {
            loaded = false;
            Enabled = Reload();
            if (!Enabled) return false;
            wiping = false;
            Save(overwrite: true);
            return false;
        }
        loaded = true;
        var cleared = core.Clear(text);
        Show(cleared.View);
        Wipe();
        return cleared.ClearsText;
    }

    internal bool Record(string prompt)
    {
        if (loaded && !Enabled && !wiping) return true;
        using var turn = TakeTurn();
        if (wiping)
        {
            Wipe();
            return !wiping;
        }
        if (!Reload()) return false;
        if (!Enabled) return Failure == null;
        Show(core.Record(prompt));
        Save(overwrite: false);
        return Failure == null;
    }

    internal bool Clear(string text)
    {
        bool clearsText = core.Clear(text).ClearsText;
        using var turn = TakeTurn();
        Failure = null;
        bool readable = Reload();
        Show(core.Clear("").View);
        if (readable && Enabled) Save(overwrite: true);
        else if (readable) Wipe();
        return clearsText;
    }

    internal string? Recall(bool up, string text, bool firstLine, bool sending = false) =>
        core.Recall(up, text, firstLine, sending);

    public void Dispose() => core.Dispose();

    void Show(UICore.Prompts.View view)
    {
        Items = view.Items;
        Recent = view.Recent;
    }

    FileStream? TakeTurn()
    {
        FileStream? turn = null;
        Failure = store == null ? null : Retry(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(store)!);
            turn = new FileStream(store + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        });
        return turn;
    }

    bool Reload()
    {
        if (store == null) return true;
        JsonObject? saved = null;
        Failure ??= Retry(() => saved = Read());
        if (Failure != null) return false;
        Enabled = (Enabled || !loaded) && (Value<bool?>(saved?["remember"]) ?? EnabledByDefault);
        loaded = true;
        var prompts = (saved?["prompts"] as JsonArray)?.Select(Value<string>).OfType<string>().ToArray() ?? [];
        Show(core.Open(Enabled ? prompts : []));
        if (!Enabled && prompts.Length > 0) Wipe();
        return true;
    }

    void Wipe()
    {
        Save(overwrite: true);
        wiping = Failure != null;
    }

    static T? Value<T>(JsonNode? node) => node is JsonValue value && value.TryGetValue(out T? found) ? found : default;

    JsonObject? Read()
    {
        try { return JsonNode.Parse(File.ReadAllText(store!)) as JsonObject; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or JsonException) { return null; }
    }

    void Save(bool overwrite)
    {
        if (store == null) return;
        var saved = new JsonObject
        {
            ["remember"] = Enabled,
            ["prompts"] = new JsonArray(Items.Select(item => (JsonNode?)item).ToArray())
        }.ToJsonString();
        Failure = Attempt(() =>
        {
            File.WriteAllText(Pending, saved);
            File.Move(Pending, store, true);
        });
        if (Failure == null) return;
        DeletePending();
        if (overwrite) Failure = Retry(() => File.WriteAllText(store, saved));
    }

    string Pending => store + ".new";

    void DeletePending()
    {
        if (File.Exists(Pending)) Attempt(() => File.Delete(Pending));
    }

    static Exception? Retry(Action work)
    {
        for (long started = Environment.TickCount64; ;)
        {
            var failure = Attempt(work);
            if (failure == null || Environment.TickCount64 - started >= WaitMs) return failure;
            Thread.Sleep(RetryMs);
        }
    }

    static Exception? Attempt(Action work)
    {
        try { work(); return null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return error; }
    }
}
