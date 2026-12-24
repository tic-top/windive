sealed class TasksNotice
{
    TaskLedger? ledger;
    string? pending;
    bool toldFailure;

    internal void Started(TaskLedger opened) => (ledger, pending, toldFailure) = (opened, null, false);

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
