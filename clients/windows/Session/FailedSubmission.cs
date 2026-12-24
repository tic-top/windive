sealed partial class SessionController
{
    static ComposerBar.Failure.Origin? OriginOf(ConnectionCause cause, string? reconnectNotice) => cause switch
    {
        { ServerFailure: { } server } => server.LogCode is { } code ? new ComposerBar.Failure.Origin.Server(code, server.LogType) : null,
        { Reason: not null } when reconnectNotice == null => null,
        { Category: { } category } when reconnectNotice == null => new ComposerBar.Failure.Origin.Local(category),
        _ => new ComposerBar.Failure.Origin.Transport(reconnectNotice == UICore.Text("notice.connectionLost"))
    };

    static ConnectionCause PreparingCause(Exception error) => error is LocalFailure local
        ? ConnectionCause.Local(local.Category, StopCause.SessionError, error.Message, error)
        : ConnectionCause.Transport(StopCause.SessionError, error.Message, error);

    string? Unsent(string? returned) => pattern || approving ? null
        : !taskSent && !StartRefused && !keptForNextSession && !string.IsNullOrWhiteSpace(task) ? task : returned;

    void ReportUnsent(string text, string message, bool tooLong = false)
    {
        host.SetStatus(message, isError: true, keepsFailed: true);
        host.Fail(new()
        {
            Cause = new ComposerBar.Failure.Origin.Local(tooLong ? "textTooLong" : "taskNotStarted"), Message = message, Text = text
        });
    }

    internal bool Fits(string text)
    {
        if (ComposerBar.Fits(text)) return true;
        ReportUnsent(text, UICore.Text("notice.textTooLong"), tooLong: true);
        return false;
    }
}
