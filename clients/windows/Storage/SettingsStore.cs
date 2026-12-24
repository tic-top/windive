using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

sealed class SettingsStore
{
    readonly string? file;
    readonly string[] arguments;
    readonly JsonObject stored;

    public IReadOnlyList<UICore.Setting> Rows { get; private set; }
    public UICore.DeveloperPage Developer { get; private set; }
    public Exception? Failure { get; private set; }
    internal JsonObject Stored => stored;
    internal event Action? LockChanged;

    (int Width, int Height)? screen;
    internal (int Width, int Height)? Screen
    {
        set
        {
            screen = value;
            Developer = UICore.DeveloperPage.Read(stored, screen, recordingBusy);
        }
    }

    bool recordingBusy;
    internal bool RecordingBusy
    {
        get => recordingBusy;
        set
        {
            if (recordingBusy == value) return;
            recordingBusy = value;
            Rows = ReadRows();
            Developer = UICore.DeveloperPage.Read(stored, screen, recordingBusy);
            LockChanged?.Invoke();
        }
    }

    internal static string DefaultFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenSkydive", "preferences.json");

    public SettingsStore(IEnumerable<string> arguments, string? file = null, bool existing = false, int? previousOpen = null)
    {
        this.file = file;
        this.arguments = arguments.ToArray();
        stored = Read();
        if (file != null)
        {
            var (set, remove) = SettingsCore.Load(stored, existing, previousOpen);
            foreach (var key in remove) stored.Remove(key);
            foreach (var (key, value) in set) stored[key] = value?.DeepClone();
            if (Failure == null && (set.Count > 0 || remove.Count > 0)) Save();
        }
        Rows = ReadRows();
        Developer = UICore.DeveloperPage.Read(stored, screen, recordingBusy);
    }

    public UICore.Setting Row(string id) => Rows.Concat(Developer.Rows).First(row => row.Id == id);

    public SettingsCore.Write Validate(string id, JsonNode? value, JsonObject? others = null)
    {
        var request = others?.DeepClone().AsObject() ?? new();
        request["recordingBusy"] = recordingBusy;
        return SettingsCore.Change(id, value, stored, request);
    }

    public void Change(string id, JsonNode? value) => Commit(Validate(id, value));

    public void Commit(SettingsCore.Write write)
    {
        if (write.Key == null) return;
        if (write.Remove) stored.Remove(write.Key);
        else stored[write.Key] = write.Value?.DeepClone();
        Save();
        Rows = ReadRows();
        Developer = UICore.DeveloperPage.Read(stored, screen, recordingBusy);
    }

    IReadOnlyList<UICore.Setting> ReadRows() => UICore.Settings(arguments, stored,
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), recordingBusy);

    JsonObject Read()
    {
        if (file == null || !File.Exists(file)) return new();
        try { return JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? new(); }
        catch (JsonException) { return new(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Failure = error;
            return new();
        }
    }

    void Save()
    {
        if (file == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            string pending = file + ".new";
            File.WriteAllText(pending, stored.ToJsonString());
            File.Move(pending, file, overwrite: true);
            Failure = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Failure = error; }
    }
}
