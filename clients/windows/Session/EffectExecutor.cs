using System.Text.Json;
using Effect = ApplicationCore.Effect;

sealed class EffectExecutor(SessionController session, ISessionHost host)
{
    internal Task Apply(ApplicationCore.Snapshot state, JsonElement message = default, bool finished = false)
    {
        if (state.Ignored) return Task.CompletedTask;
        session.VoiceCues.Play(state.VoiceCue);
        Task pending = Task.CompletedTask;
        foreach (var effect in state.Effects)
        {
            switch (effect)
            {
                case Effect.Bind:
                    session.History.BindSession(session.SessionId);
                    break;
                case Effect.Preserve:
                    session.Preserve(state.ExitKind);
                    break;
                case Effect.Observe:
                    session.Info = state.Info;
                    if (state.Reply != null) session.Send(state.Reply);
                    break;
                case Effect.Refused:
                    if (state.Refusal is { } returned) session.ReturnRefused(returned, message);
                    session.RefuseStored(message);
                    break;
                case Effect.History:
                    foreach (var response in session.History.Receive(message))
                        session.SendHistory(response);
                    break;
                case Effect.Failure:
                    session.MarkClosed();
                    session.ConnectionLost(new SessionController.ConnectionCause("transport", null, StopCause.ServerFailure,
                        state.ServerFailure?.Notice ?? UICore.Text("notice.sessionError"), ServerFailure: state.ServerFailure));
                    break;
                case Effect.Ready:
                    session.Ready();
                    break;
                case Effect.Commands:
                    pending = session.Hold(() =>
                    {
                        session.History.FinishWrites();
                        if (session.Inspection != null)
                            foreach (var update in message.GetProperty("updates").EnumerateArray()) session.Inspection.ReceiveUpdate(update);
                        return session.Commands!.AcceptAsync(message, state);
                    });
                    break;
                case Effect.Safety:
                    if (state.SafetyNotice is { } refusal)
                    {
                        session.Deny(message);
                        session.Stop(StopCause.ServerEventError, false, refusal);
                        break;
                    }
                    pending = session.Commands!.AcceptAsync(message, state);
                    host.RefreshSharing();
                    break;
                case Effect.Inspect:
                    session.Inspection?.Receive(message);
                    break;
                case Effect.Label:
                    host.RefreshSharing();
                    break;
                case Effect.Receipt:
                    host.RefreshSharing();
                    break;
                case Effect.Tasks:
                    session.UpdateTasks();
                    break;
                case Effect.HistoryRequest:
                    if (session.History.StoreFailed) session.TasksFailed();
                    else if (session.History.LastIssue != null && !session.Pattern) host.SetStatus(UICore.Text("notice.historyUnavailable"), isError: true);
                    else if (session.History.LastIssue == null) session.SendPages();
                    break;
                case Effect.Takeover:
                    session.TakeoverInput();
                    break;
                case Effect.Closed:
                    session.MarkClosed();
                    var reason = message.TryGetProperty("reason", out var why) ? why.GetString() : null;
                    session.ConnectionLost(new SessionController.ConnectionCause("transport", null, StopCause.SessionClosed,
                        UICore.Closed(reason), Reason: reason, Success: reason == "client_closed"));
                    break;
                case Effect.Microphone:
                    session.UpdateMicrophone();
                    host.RefreshSharing();
                    break;
                case Effect.Disconnect:
                    session.Stop(finished ? StopCause.TaskFinished : session.TakeStopCause(), finished,
                        finished ? null : state.Reconnect?.Notice, !finished);
                    break;
                case Effect.Wait:
                    session.ScheduleReconnect();
                    break;
                case Effect.Reconnect:
                    session.Reconnect(state);
                    break;
                case Effect.Lost:
                    session.ConnectionEnded(state);
                    break;
                default: throw new InvalidDataException($"Unknown application effect: {effect}");
            }
        }
        return pending;
    }
}
