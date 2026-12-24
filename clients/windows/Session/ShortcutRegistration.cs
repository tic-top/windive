using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

sealed class ShortcutRegistration(SettingsStore store, Func<JsonObject> others, Func<int, SettingsCore.Shortcut, int> register,
    Action<int> unregister)
{
    readonly Dictionary<string, (SettingsCore.Shortcut Shortcut, int Token)> held = [];
    readonly Dictionary<string, string> problems = [];
    int nextToken = 1;
    bool sessionActive;

    public event Action? Changed;

    public string? Recording { get; private set; }
    public SettingsCore.Shortcut? Stop { get; private set; }

    public bool SessionActive
    {
        get => sessionActive;
        set
        {
            if (sessionActive == value) return;
            sessionActive = value;
            UpdateStop();
            Changed?.Invoke();
        }
    }

    public string? Problem(string id) => problems.GetValueOrDefault(id);
    public SettingsCore.Shortcut? Held(string id) => held.TryGetValue(id, out var entry) ? entry.Shortcut : null;
    public string? SettingFor(int token) => held.FirstOrDefault(entry => entry.Value.Token == token).Key;

    public void Start()
    {
        var choices = SettingsCore.ShortcutStart(store.Stored, others());
        Stop = choices.Stop;
        Report("open", choices.Problem);
        for (int index = 0; index < choices.Open.Count; ++index)
        {
            var problem = Hold(choices.Open[index], "open");
            if (problem == null)
            {
                problems.Remove("open");
                if (index > 0 || choices.Problem != null) store.Change("open", choices.Open[index].Stored());
                break;
            }
            problems.TryAdd("open", problem);
        }
        UpdateStop();
        Changed?.Invoke();
    }

    public void End()
    {
        Recording = null;
        foreach (var (_, token) in held.Values) unregister(token);
        held.Clear();
    }

    public void Change(string id, SettingsCore.Shortcut? shortcut)
    {
        try
        {
            var write = store.Validate(id, shortcut?.Stored(), others());
            string? problem = null;
            if (shortcut != null && (id == "open" || sessionActive)) problem = Replace(shortcut, id);
            else Release(id);
            if (problem == null)
            {
                if (id == "stop") Stop = shortcut;
                store.Commit(write);
            }
            Report(id, problem);
        }
        catch (SettingsCore.Failure failure) { Report(id, failure.Message); }
        Changed?.Invoke();
    }

    public void Record(string id)
    {
        CancelRecording();
        Recording = id;
        foreach (var (_, token) in held.Values) unregister(token);
        Changed?.Invoke();
    }

    public void FinishRecording(SettingsCore.Shortcut? shortcut)
    {
        if (Recording is not { } id) return;
        CancelRecording();
        if (shortcut != null) Change(id, shortcut);
    }

    public void CancelRecording()
    {
        if (Recording == null) return;
        Recording = null;
        var paused = held.ToArray();
        held.Clear();
        foreach (var (id, entry) in paused) Report(id, Hold(entry.Shortcut, id));
        UpdateStop();
        Changed?.Invoke();
    }

    string? Replace(SettingsCore.Shortcut shortcut, string id)
    {
        bool replacing = held.TryGetValue(id, out var old);
        if (replacing && old.Shortcut.SameKeys(shortcut)) return null;
        if (Hold(shortcut, id) is { } problem) return problem;
        if (replacing) unregister(old.Token);
        return null;
    }

    string? Hold(SettingsCore.Shortcut shortcut, string id)
    {
        int token = nextToken++;
        int status = register(token, shortcut);
        if (status != 0) return SettingsCore.ShortcutFailure(shortcut.Label, status);
        held[id] = (shortcut, token);
        return null;
    }

    void Release(string id)
    {
        if (held.Remove(id, out var old)) unregister(old.Token);
    }

    void Report(string id, string? problem)
    {
        if (problem == null) problems.Remove(id);
        else problems[id] = problem;
    }

    void UpdateStop()
    {
        if (Recording != null) return;
        if (!sessionActive || Stop == null) Release("stop");
        else if (!held.ContainsKey("stop")) Report("stop", Hold(Stop, "stop"));
    }
}
