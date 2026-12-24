using System.Text.Json;

static partial class KeyboardProtection
{
    internal enum Focus { Unavailable, Ordinary, Password }

    internal static void Validate(Focus focus)
    {
        var name = focus switch
        {
            Focus.Ordinary => "ordinary", Focus.Password => "password", Focus.Unavailable => "unavailable",
            _ => throw new InvalidDataException("Unknown keyboard focus")
        };
        if (!CommandCore.KeyboardPermitted(name))
            throw new OperationCanceledException(focus == Focus.Password
                ? "A password field has the keyboard focus" : "Cannot confirm the keyboard focus");
    }

    internal enum Window { Same, Changed, Unknown }

    internal sealed class TextWindow
    {
        internal InputTarget? Target { get; set; }
    }

    internal struct InputTarget(nint origin)
    {
        bool started;

        internal void Validate(nint current, Func<nint, nint, bool> startOpensSearch)
        {
            bool first = !started;
            started = true;
            if (first && origin == 0 ||
                origin != 0 && current != 0 && origin != current && startOpensSearch(origin, current))
            {
                origin = current;
                return;
            }
            var window = origin == 0 || current == 0 ? Window.Unknown : origin == current ? Window.Same : Window.Changed;
            var name = window switch
            {
                Window.Same => "same", Window.Changed => "changed", Window.Unknown => "unknown",
                _ => throw new InvalidDataException("Unknown input window")
            };
            if (!CommandCore.TextContinues(name))
                throw new OperationCanceledException("The window changed before the keys were sent");
        }
    }

    internal static bool IsClassicEdit(string name)
    {
        const string WindowsForms = "WindowsForms10.";
        if (name.StartsWith(WindowsForms, StringComparison.OrdinalIgnoreCase)) name = name[WindowsForms.Length..].Split('.')[0];
        return name.Equals("Edit", StringComparison.OrdinalIgnoreCase) || name.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool StartOpensSearch(string? from, string? to, string windows)
    {
        bool Runs(string? path, string program) => path != null &&
            path.StartsWith(windows + @"\SystemApps\", StringComparison.OrdinalIgnoreCase) &&
            path.EndsWith(@"\" + program, StringComparison.OrdinalIgnoreCase);
        return Runs(from, "StartMenuExperienceHost.exe") && Runs(to, "SearchHost.exe");
    }

    static readonly TimeSpan BrowserSettling = TimeSpan.FromMilliseconds(500);
    static readonly int[] ContainerTypes = [50025, 50026, 50030, 50032, 50033];

    internal static Focus? Settle(Focus focus, int controlType, bool browser, TimeSpan elapsed)
    {
        if (focus == Focus.Password) return focus;
        if (focus == Focus.Unavailable) return null;
        bool concrete = controlType != 0 && !ContainerTypes.Contains(controlType);
        return !browser || concrete || elapsed >= BrowserSettling ? focus : null;
    }

    internal static JsonElement[][] Pieces(JsonElement action)
    {
        if (action.GetProperty("type").GetString() == "type" && !action.TryGetProperty("press", out _))
            return [.. CommandCore.TextPieces(action.GetProperty("text").GetString()!)
                .Select(piece => piece.Select(text => JsonSerializer.SerializeToElement(new { type = "type", text })).ToArray())];
        return action.TryGetProperty("chords", out var chords)
            ? [.. chords.EnumerateArray().Select(chord =>
                new[] { JsonSerializer.SerializeToElement(new { type = "keypress", chords = new[] { chord } }) })]
            : [[action]];
    }
}
