sealed class PromptMeasure
{
    internal readonly record struct Size(bool FitsOneLine, double Height);

    const int Sample = 256;
    const TextFormatFlags Flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
    (string Text, Font Font, int Dpi, InputGeometry.Limits Limits)? asked;
    Size known = new(true, 0);

    internal Size Of(string text, Font font, int dpi, InputGeometry.Limits limits)
    {
        if (text.Length == 0) return new(true, 0);
        if (asked == (text, font, dpi, limits)) return known;
        asked = (text, font, dpi, limits);
        double scale = dpi / 96.0;
        return known = Fits(text, font, limits.CollapsedText * scale) ? new(true, 0) : new(false, Height(text, font, scale, limits));
    }

    static bool Fits(string text, Font font, double width)
    {
        if (text.Contains('\n') || text.Contains('\r')) return false;
        bool Narrow(string part) =>
            TextRenderer.MeasureText(part, font, new System.Drawing.Size(int.MaxValue, int.MaxValue), Flags | TextFormatFlags.SingleLine).Width <= width;
        return (text.Length <= Sample || Narrow(text[..Sample])) && Narrow(text);
    }

    static double Height(string text, Font font, double scale, InputGeometry.Limits limits)
    {
        double width = InputGeometry.LayoutOf(limits.ExpandedWidth, 0, 0, 1).TextWidth * scale;
        string shown = text.EndsWith('\n') ? text + "|" : text;
        int height = TextRenderer.MeasureText(shown, font, new System.Drawing.Size((int)width, int.MaxValue),
            Flags | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl).Height;
        return Math.Min(height / scale, limits.TextHeight);
    }
}
