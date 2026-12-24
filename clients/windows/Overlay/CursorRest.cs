sealed class CursorRest
{
    const int WatchInterval = 50;

    readonly System.Windows.Forms.Timer timer = new() { Interval = WatchInterval };
    Func<Point>? cursor;
    Func<bool>? idle;
    Action? dock;
    Point user;
    double pointsPerPixel = 1;
    double due;

    internal CursorRest() => timer.Tick += (_, _) => Watch();

    internal void Acted(double pointsPerPixel, Func<Point> cursor, Func<bool> idle, Action dock)
    {
        (this.pointsPerPixel, this.cursor, this.idle, this.dock) = (pointsPerPixel, cursor, idle, dock);
        double seconds = CursorMotion.RestSeconds(CursorHarbor.Shared.Rest());
        due = seconds > 0 ? MotionClock.Now + seconds : double.PositiveInfinity;
        user = System.Windows.Forms.Cursor.Position;
        timer.Enabled = CursorHarbor.Shared.Open && !MotionClock.Probing;
    }

    internal void Stop() => timer.Enabled = false;

    void Watch()
    {
        var before = user;
        user = System.Windows.Forms.Cursor.Position;
        if (cursor == null || idle?.Invoke() != true) return;
        (double, double) Pair(Point point) => (point.X * pointsPerPixel, point.Y * pointsPerPixel);
        bool approached = user != before && CursorMotion.Yields(CursorHarbor.Shared.Rest(), Pair(cursor()), Pair(before), Pair(user));
        if (!approached && MotionClock.Now < due) return;
        Stop();
        dock?.Invoke();
    }
}
