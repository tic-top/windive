sealed class SubmitDecoration(Action changed, Action<string> log)
{
    internal bool Stopped { get; private set; }

    internal bool ShowsText(ComposerBar.Row row) => Stopped || row is not ComposerBar.Row.Blossom;

    internal void Draw(Action draw)
    {
        if (Stopped) return;
        try { draw(); }
        catch (Exception error) { Stop(error.Message); }
    }

    internal bool AllowsSharing(Func<bool> share)
    {
        Draw(() => RequireSharing(share));
        return true;
    }

    internal static void RequireSharing(Func<bool> share)
    {
        if (!share()) throw new IOException("Cannot exclude the submit animation from capture");
    }

    internal void Restart()
    {
        if (!Stopped) return;
        Stopped = false;
        changed();
    }

    void Stop(string reason)
    {
        Stopped = true;
        log($"Submit animation stopped: {reason}");
        changed();
    }
}
