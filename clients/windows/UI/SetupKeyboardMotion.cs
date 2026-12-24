sealed class SetupKeyboardMotion
{
    internal const ushort CapsLock = 57;
    const double Settled = 1.5;

    internal static readonly IReadOnlyDictionary<ushort, string> Labels = new Dictionary<ushort, string>
    {
        [48] = "Tab", [12] = "Q", [13] = "W", [14] = "E", [15] = "R", [17] = "T", [16] = "Y", [32] = "U", [34] = "I", [31] = "O",
        [35] = "P", [33] = "[", [30] = "]", [42] = "\\", [57] = "Caps", [0] = "A", [1] = "S", [2] = "D", [3] = "F", [5] = "G",
        [4] = "H", [38] = "J", [40] = "K", [37] = "L", [41] = ";", [39] = "'", [36] = "Enter", [56] = "Shift", [6] = "Z",
        [7] = "X", [8] = "C", [9] = "V", [11] = "B", [45] = "N", [46] = "M", [43] = ",", [47] = ".", [44] = "/", [60] = "Shift",
        [63] = "Fn", [59] = "Ctrl", [58] = "Win", [55] = "Alt", [49] = "Space", [54] = "Alt", [61] = "Ctrl",
        [123] = "\u2190", [126] = "\u2191", [125] = "\u2193", [124] = "\u2192"
    };

    sealed record Change(VisualMotion.KeyLook From, VisualMotion.KeyLook To, double Started);

    readonly Dictionary<ushort, Change> changes = VisualMotion.Keys.ToDictionary(key => key.Code, _ => Dark);
    readonly HashSet<ushort> pressed = [];
    HashSet<ushort> shortcut = [];

    static Change Dark
    {
        get
        {
            var dark = VisualMotion.LookOfKey(false, false);
            return new(dark, dark, double.NegativeInfinity);
        }
    }

    internal static HashSet<ushort> CodesOf(string keys) => keys.Split('+', ' ')
        .SelectMany(name => Labels.Where(label => label.Value == name).Select(label => label.Key).Take(1)).ToHashSet();

    internal void Show(string keys) => shortcut = CodesOf(keys);

    internal bool Belongs(ushort code) => shortcut.Contains(code);

    internal void Press(ushort code, bool down)
    {
        if (down) pressed.Add(code);
        else pressed.Remove(code);
    }

    internal void ReleaseAll() => pressed.Clear();

    internal bool Advance(double now, bool animated)
    {
        bool hint = VisualMotion.HintShown(now, !animated), changed = false;
        foreach (var key in VisualMotion.Keys)
        {
            var target = VisualMotion.LookOfKey(hint && shortcut.Contains(key.Code), pressed.Contains(key.Code));
            if (target == changes[key.Code].To) continue;
            changes[key.Code] = new(LookAt(key.Code, now), target, animated ? now : double.NegativeInfinity);
            changed = true;
        }
        return changed;
    }

    internal VisualMotion.KeyLook LookAt(ushort code, double now)
    {
        var (from, to, started) = changes[code];
        double progress = VisualMotion.KeyMoved(to.Response, now - started);
        double Mix(double start, double end) => start + (end - start) * progress;
        return new(Mix(from.Fill, to.Fill), Mix(from.Outline, to.Outline), Mix(from.Spread, to.Spread), to.Response);
    }

    internal bool Moving(double now) => changes.Values.Any(change => now - change.Started < Settled);
}
