using System.Numerics;
using System.Text.Json;

static class GlassReplay
{
    internal static int Run(string directory)
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "glass.json")));
        var life = new BlossomLife();
        int count = 0;
        foreach (var row in fixture.RootElement.GetProperty("rows").EnumerateArray())
        {
            string name = row.GetProperty("call").GetString()!, place = $"row {count++} {name}";
            double[] found = Call(name, Bits(row.GetProperty("in")), life), expected = Bits(row.GetProperty("out"));
            Check(found.Length == expected.Length, $"{place}: {found.Length} values, not {expected.Length}");
            for (int index = 0; index < found.Length; index++)
                Check(Same(found[index], expected[index]), $"{place} value {index}: {found[index]:R} is not {expected[index]:R}");
        }
        Check(count > 280, $"only {count} rows");
        CheckRest();
        return count;
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException($"Glass motion: {message}");
    }

    static double[] Bits(JsonElement values) =>
        [.. values.EnumerateArray().Select(value => BitConverter.UInt64BitsToDouble(Convert.ToUInt64(value.GetString()![2..], 16)))];

    static bool Same(double found, double expected)
    {
        if (OperatingSystem.IsMacOS()) return BitConverter.DoubleToInt64Bits(found) == BitConverter.DoubleToInt64Bits(expected);
        double scale = Math.Max(Math.Abs(expected), 64);
        return Math.Abs(found - expected) <= 64 * (Math.BitIncrement(scale) - scale);
    }

    static double[] Call(string name, double[] v, BlossomLife life)
    {
        GlassMotion.Size Size(int at) => new(v[at], v[at + 1], v[at + 2]);
        GlassMotion.Frame Frame() => new(v[0], v[1], v[2], new(v[3], v[4], v[5]), new(v[6], v[7], v[8]));
        switch (name)
        {
            case "halo":
                var halo = GlassMotion.HaloAt(v[0]);
                return [halo.Width, halo.Opacity, halo.Settled ? 1 : 0];
            case "header":
                var header = GlassMotion.HeaderAt(v[0], v[1], v[2], v[3], v[4] != 0);
                return [header.Width, header.Height, header.Radius, header.Petals, header.FaceOpacity, header.FaceBlur,
                    header.ContentOpacity, header.ContentBlur];
            case "contour":
                var points = new BlossomWall().Contour(v[0], v[1], v[2], v[3], v[4]);
                return [points.Length, .. points.Where((_, index) => index % 7 == 0).SelectMany(point => new[] { point.X, point.Y })];
            case "departing": return List(GlassMotion.Departing(GlassMotion.Resting(Size(0))));
            case "replacement": return List(GlassMotion.Replacement(Frame(), Size(9), v[12]));
            case "progress":
                var timing = GlassMotion.ReplacementTiming(Frame(), Size(9));
                return [timing.Duration, timing.Response, timing.Bounce, GlassMotion.Progress(timing, v[12])];
            case "materialized": return [GlassMotion.Materialized(v[0], v[1])];
            case "landed": return [GlassMotion.Landed(v[0])];
            case "landing":
                var landing = GlassMotion.LandingAt(v[0], v[1]);
                return [landing.Width, landing.Petals, landing.Title];
            case "widened": return [GlassMotion.Widened(v[0])];
            case "shadow":
                var shadow = GlassMotion.ShadowOf(v[0]);
                return [shadow.Opacity, shadow.Blur, shadow.Drop, GlassMotion.ShadowReach(shadow),
                    GlassMotion.ShadowStrength(shadow, v[1], v[2], v[3], v[4])];
            case "blossom": return List(life.Tick(new(v[0], v[1], v[2], v[3] != 0, v[4] != 0)));
            default: throw new InvalidDataException($"Unknown glass row {name}");
        }
    }

    static double[] List(GlassMotion.Frame frame) =>
        [frame.Width, frame.Height, frame.Radius, frame.Outgoing.Opacity, frame.Outgoing.Scale, frame.Outgoing.Blur,
            frame.Incoming.Opacity, frame.Incoming.Scale, frame.Incoming.Blur];

    static double[] List(BlossomLife.Look look)
    {
        static double[] Four(Vector4 value) => [value.X, value.Y, value.Z, value.W];
        return [.. Four(look.Material.Face), .. Four(look.Material.Rim), .. Four(look.Material.Glint), .. Four(look.Material.Rates),
            .. Four(look.Pulse), .. Four(look.Swirl), look.Scale, look.Level, look.Frame,
            .. look.Glows.SelectMany(glow => new[] { glow.X, glow.Y, glow.Radius, glow.Opacity })];
    }

    static void CheckRest()
    {
        var orb = new OrbAnimation();
        (float, System.Numerics.Vector4, System.Numerics.Vector4) Still(double now)
        {
            var look = orb.Live(now, 0, false, animated: false);
            return (look.Scale, look.Pulse, look.Swirl);
        }
        int Frames(double from, double seconds, double level, bool working)
        {
            int frames = 0;
            for (double now = from; now < from + seconds; frames++) now += OrbAnimation.Interval(orb.Live(now, level, working, animated: true), settled: true) / 1000.0;
            return frames;
        }
        Check(Frames(0, 2, 0, false) == 40, "an idle orb does not breathe at 20 frames a second");
        Check(Frames(2, 2, 0.5, false) is > 125 and < 140, "a voice does not draw every frame");
        Check(Frames(4, 2, 0, false) is > 52 and < 62, "the light does not fade at 60 frames a second and return to 20");
        Check(Frames(6, 2, 0, true) is > 68 and < 80, "work does not breathe at 30 frames a second");
        Check(Still(8) == Still(9), "reduced motion moves the orb");

        var halo = new HaloAnimation();
        halo.Change(focused: true, now: 0, animated: false);
        Check(halo.At(0) is { Settled: true, Width: 2 }, "the first focus travels");
        halo.Change(focused: false, now: 1, animated: true);
        Check(halo.At(1) == null, "a halo stays without focus");
        halo.Change(focused: true, now: 2, animated: true);
        Check(halo.At(2) is { Settled: false, Width: 27, Opacity: 0 } && halo.Moving(2.2) && !halo.Moving(2.25), "a returning focus does not travel for 0.25 s");

        var platter = new PlatterAnimation();
        var bar = new GlassMotion.Size(88, 27, 13.5);
        platter.Show("Working", bar, 0, animated: true);
        Check(!platter.Moving(0) && platter.At(0).Outgoing == null, "the first title moves");
        platter.Show("Opening the calendar", bar with { Width = 160 }, 1, animated: true);
        var middle = platter.At(1.1);
        Check(middle is { Outgoing: "Working", Frame: { Width: > 88 and < 160, Outgoing.Opacity: > 0 and < 1 } } && platter.Moving(1.1),
            $"a new title does not replace the old one: {middle}");
        Check(!platter.Moving(2) && platter.At(2) is { Outgoing: null, Frame.Width: 160 }, "the platter does not rest");
        platter.Show("Working", bar, 3, animated: false);
        Check(!platter.Moving(3) && platter.At(3).Frame.Width == 88, "reduced motion moves the platter");
    }
}
