using System.Runtime.CompilerServices;
using System.Text.Json;

static class GlassRegionChecks
{
    static string Folder([CallerFilePath] string file = "") => Path.GetDirectoryName(file)!;

    internal static int Run(Action<bool, string> check)
    {
        var file = Environment.GetEnvironmentVariable("SKYDIVE_CORE_FIXTURES") is { } root
            ? Path.Combine(root, "glass_regions", "glass_regions.json")
            : Path.GetFullPath(Path.Combine(Folder(), "../../core/tests/fixtures/glass_regions/glass_regions.json"));
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        var fixture = document.RootElement;
        int rows = 0;
        foreach (var group in fixture.GetProperty("hits").EnumerateArray())
        {
            GlassRegions.Region[] regions = [.. group.GetProperty("regions").EnumerateArray().Select(Region)];
            foreach (var point in group.GetProperty("points").EnumerateArray())
            {
                var hit = GlassRegions.HitAt(regions, point[0].GetDouble(), point[1].GetDouble(), showsClose: true);
                int expected = point[2].GetInt32();
                check(hit == new GlassRegions.Hit(expected, expected >= 0 && regions[expected].Drags, point[3].GetBoolean()),
                    $"glass {group.GetProperty("name")} {point} gives {hit}");
                rows++;
            }
        }
        var hover = fixture.GetProperty("hover");
        var header = Region(hover.GetProperty("header"));
        foreach (var row in hover.GetProperty("points").EnumerateArray())
        {
            double x = row.GetProperty("x").GetDouble(), y = row.GetProperty("y").GetDouble();
            check(GlassRegions.Hovers(header, x, y, shown: false) == row.GetProperty("appears").GetBoolean()
                && GlassRegions.Hovers(header, x, y, shown: true) == row.GetProperty("stays").GetBoolean(), $"glass hover {row}");
            rows++;
        }
        foreach (var row in fixture.GetProperty("press").EnumerateArray())
        {
            var press = GlassRegions.PressAt(row.GetProperty("dx").GetDouble(), row.GetProperty("dy").GetDouble(), row.GetProperty("compact").GetBoolean());
            check(press == new GlassRegions.Press(row.GetProperty("pressed").GetBoolean(), row.GetProperty("drags").GetBoolean()), $"panel press {row} gives {press}");
            rows++;
        }
        return rows;
    }

    static GlassRegions.Region Region(JsonElement row)
    {
        double[] frame = [.. row.GetProperty("frame").EnumerateArray().Select(value => value.GetDouble())];
        GlassRegions.Point[]? contour = null;
        double width = 0, height = 0;
        if (row.TryGetProperty("contour", out var points))
        {
            contour = [.. points.EnumerateArray().Select(point => new GlassRegions.Point(point[0].GetDouble(), point[1].GetDouble()))];
            (width, height) = (row.GetProperty("size")[0].GetDouble(), row.GetProperty("size")[1].GetDouble());
        }
        return new(frame[0], frame[1], frame[2], frame[3], row.GetProperty("radius").GetDouble(), row.GetProperty("drags").GetBoolean(),
            contour, width, height);
    }
}
