sealed class TasksNotice
{
    TaskLedger? ledger;
    string? pending;
    bool toldFailure;

    bool quiet;

    internal void Started(TaskLedger opened) => (ledger, pending, toldFailure, quiet) = (opened, null, false, opened.IsTemporary);

    internal void Failed(TaskLedger? opened = null)
    {
        ledger = opened ?? ledger;
        if (toldFailure) return;
        toldFailure = true;
        pending = "notice.tasksUnavailable";
    }

    internal void Declined() => pending = "notice.tasksNotStored";

    internal IReadOnlyList<string> Take()
    {
        if (quiet)
        {
            pending = null;
            return [];
        }
        List<string> keys = pending == null ? [] : [pending];
        pending = null;
        if (ledger is { HasReset: true })
        {
            keys.Insert(0, "notice.tasksReset");
            ledger.ResetShown();
        }
        return keys;
    }
}
