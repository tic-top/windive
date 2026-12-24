sealed partial class SessionController
{
    readonly record struct MemoryOwner(string? Account, string? User);

    internal string? SessionID { get; private set; }

    async Task<MemoryOwner?> ReadMemoryOwner()
    {
        if (!official) return new(configuredAccount, null);
        try
        {
            var login = await ReadLogin(shutdown.Token);
            return login.AccountID == null ? null : new(login.AccountID, RealtimeSessionInfo.UserID(login.Bearer));
        }
        catch (Exception error) when (error is LoginFailure or OperationCanceledException) { return null; }
    }

    internal async Task<string?> ClearMemory(Func<bool> confirm)
    {
        if (running) return UICore.Text("clearMemory.busy");
        var asked = await ReadMemoryOwner();
        if (!confirm()) return null;
        if (asked == null || await ReadMemoryOwner() is not { } owner || owner != asked || running)
            return UICore.Text("clearMemory.changed");
        try
        {
            if (owner.Account != null && TaskLocation is { } location && TaskLedger.IsKept(location.Directory))
                TaskLedger.ClearShared(location, owner.Account, scope);
        }
        catch (TaskLedger.Refused error) when (error.Reason == "otherWriter") { return UICore.Text("clearMemory.changed"); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return UICore.Text("notice.tasksNotCleared");
        }
        if ((account ?? promptAccount) is not { } last || last == owner.Account)
        {
            ForgetSession();
            SessionID = null;
        }
        return null;
    }
}
