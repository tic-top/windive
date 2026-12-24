sealed class ReceiptFold(int items)
{
    readonly double longest = SceneMotion.ReceiptLongest(items);
    double? top;
    double folded = SceneMotion.ReceiptLongest(items), from = SceneMotion.ReceiptLongest(items), started = double.NegativeInfinity, seconds = 0.1;

    internal void Scroll(SceneMotion.Receipt layout, double now, bool animated)
    {
        if (layout.Height <= 0) return;
        double shown = FoldedAt(now);
        seconds = SceneMotion.ReceiptSeconds(layout.Top - (top ?? layout.Top));
        folded = SceneMotion.ReceiptFolded(layout.Remaining, longest, folded);
        (from, started) = animated && top != null ? (shown, now) : (folded, double.NegativeInfinity);
        top = layout.Top;
    }

    internal double FoldedAt(double now) => from + (folded - from) * VisualMotion.Settle(seconds, now - started);
    internal bool Moving(double now) => Math.Abs(FoldedAt(now) - folded) > 0.05;
}
