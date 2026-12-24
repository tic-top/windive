public static class NoticeGlyph
{
    public abstract record Shape
    {
        public sealed record Line(float X, float Y, float ToX, float ToY) : Shape;
        public sealed record Ellipse(float X, float Y, float Width, float Height) : Shape;
        public sealed record Arc(float X, float Y, float Width, float Height, float Start, float Sweep) : Shape;
        public sealed record Box(float X, float Y, float Width, float Height) : Shape;
        public sealed record Dot(float X, float Y) : Shape;
    }

    public const float Side = 24;

    static readonly Shape Slash = new Shape.Line(4, 4, 20, 20);
    static readonly Shape[] Shield =
    [
        new Shape.Line(12, 3, 19, 6), new Shape.Line(19, 6, 19, 12), new Shape.Line(19, 12, 12, 21),
        new Shape.Line(12, 21, 5, 12), new Shape.Line(5, 12, 5, 6), new Shape.Line(5, 6, 12, 3)
    ];
    static readonly Shape[] Waves =
    [
        new Shape.Arc(2, 5, 20, 20, 225, 90), new Shape.Arc(6, 10, 12, 12, 225, 90), new Shape.Dot(12, 19)
    ];
    static readonly Shape[] Mark = [new Shape.Line(12, 7, 12, 13), new Shape.Dot(12, 17)];

    static readonly Dictionary<string, Shape[]> Shapes = new()
    {
        ["cloud"] =
        [
            new Shape.Arc(3, 10, 8, 8, 90, 180), new Shape.Arc(6, 5, 11, 11, 190, 150), new Shape.Arc(13, 10, 8, 8, 270, 180),
            new Shape.Line(7, 18, 17, 18)
        ],
        ["person.crop.circle"] =
        [
            new Shape.Ellipse(3, 3, 18, 18), new Shape.Ellipse(9, 7, 6, 6), new Shape.Arc(6, 15, 12, 10, 200, 140)
        ],
        ["globe"] =
        [
            new Shape.Ellipse(3, 3, 18, 18), new Shape.Ellipse(8, 3, 8, 18), new Shape.Line(3, 12, 21, 12)
        ],
        ["lock"] = [new Shape.Box(5, 11, 14, 9), new Shape.Arc(8, 4, 8, 14, 180, 180)],
        ["accessibility"] =
        [
            new Shape.Ellipse(3, 3, 18, 18), new Shape.Dot(12, 7), new Shape.Line(7, 10, 17, 10), new Shape.Line(12, 10, 12, 14),
            new Shape.Line(12, 14, 9, 18), new Shape.Line(12, 14, 15, 18)
        ],
        ["rectangle.dashed.badge.record"] =
        [
            new Shape.Line(3, 5, 7, 5), new Shape.Line(10, 5, 14, 5), new Shape.Line(17, 5, 21, 5), new Shape.Line(3, 5, 3, 9),
            new Shape.Line(3, 12, 3, 17), new Shape.Line(3, 17, 7, 17), new Shape.Line(21, 5, 21, 9), new Shape.Ellipse(13, 12, 8, 8),
            new Shape.Dot(17, 16)
        ],
        ["mic.slash"] =
        [
            new Shape.Ellipse(9, 3, 6, 11), new Shape.Arc(6, 7, 12, 11, 0, 180), new Shape.Line(12, 18, 12, 21), Slash
        ],
        ["keyboard"] =
        [
            new Shape.Box(2, 6, 20, 12), new Shape.Dot(6, 10), new Shape.Dot(10, 10), new Shape.Dot(14, 10), new Shape.Dot(18, 10),
            new Shape.Line(8, 14, 16, 14)
        ],
        ["display"] = [new Shape.Box(3, 4, 18, 12), new Shape.Line(12, 16, 12, 20), new Shape.Line(8, 20, 16, 20)],
        ["wifi.exclamationmark"] = [.. Waves[..2], new Shape.Line(12, 13, 12, 17), new Shape.Dot(12, 20)],
        ["wifi.slash"] = [.. Waves, Slash],
        ["bubble.left"] =
        [
            new Shape.Box(3, 4, 18, 12), new Shape.Line(7, 16, 7, 20), new Shape.Line(7, 20, 11, 16)
        ],
        ["exclamationmark.circle"] = [new Shape.Ellipse(3, 3, 18, 18), .. Mark],
        ["externaldrive"] = [new Shape.Box(3, 8, 18, 9), new Shape.Line(6, 12.5f, 12, 12.5f), new Shape.Dot(17, 12.5f)],
        ["text.alignleft"] =
        [
            new Shape.Line(4, 6, 20, 6), new Shape.Line(4, 10, 15, 10), new Shape.Line(4, 14, 20, 14), new Shape.Line(4, 18, 13, 18)
        ],
        ["clock.arrow.circlepath"] =
        [
            new Shape.Arc(4, 4, 16, 16, 200, 310), new Shape.Line(4, 6, 4, 10), new Shape.Line(4, 10, 8, 10),
            new Shape.Line(12, 8, 12, 12), new Shape.Line(12, 12, 15, 14)
        ],
        ["shield"] = Shield,
        ["shield.slash"] = [.. Shield, Slash],
        ["server.rack"] =
        [
            new Shape.Box(4, 4, 16, 7), new Shape.Box(4, 13, 16, 7), new Shape.Dot(8, 7.5f), new Shape.Dot(8, 16.5f)
        ],
        ["gearshape"] =
        [
            new Shape.Ellipse(6, 6, 12, 12), new Shape.Ellipse(10, 10, 4, 4), new Shape.Line(12, 3, 12, 6), new Shape.Line(12, 18, 12, 21),
            new Shape.Line(3, 12, 6, 12), new Shape.Line(18, 12, 21, 12), new Shape.Line(5.6f, 5.6f, 7.8f, 7.8f),
            new Shape.Line(16.2f, 16.2f, 18.4f, 18.4f), new Shape.Line(5.6f, 18.4f, 7.8f, 16.2f), new Shape.Line(16.2f, 7.8f, 18.4f, 5.6f)
        ],
        ["key"] =
        [
            new Shape.Ellipse(3, 8, 8, 8), new Shape.Line(11, 12, 21, 12), new Shape.Line(17, 12, 17, 16), new Shape.Line(21, 12, 21, 15)
        ]
    };

    public static IReadOnlyList<Shape> Of(string icon) =>
        Shapes.TryGetValue(icon, out var shapes) ? shapes : throw new InvalidDataException($"Unknown notice icon {icon}");
}
