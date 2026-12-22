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
                case Effect.History:
                    foreach (var response in session.History.Receive(message))
                        session.PeerSend(RealtimeHistory.EncodeReply(response, Guid.NewGuid()));
                    break;
                case Effect.Failure:
                    session.Stop(StopCause.ServerFailure, false, state.ServerFailure?.Notice ?? UICore.Text("notice.sessionError"),
                        serverFailure: state.ServerFailure);
                    break;
                case Effect.Ready:
                    session.Ready();
                    break;
                case Effect.Commands:
                    if (session.Inspection != null)
                        foreach (var update in message.GetProperty("updates").EnumerateArray()) session.Inspection.ReceiveUpdate(update);
                    pending = session.Commands!.AcceptAsync(message, state);
                    break;
                case Effect.Safety:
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
                    if (session.History.LastIssue != null && !session.Pattern) host.SetStatus(UICore.Text("notice.historyUnavailable"), isError: true);
                    break;
                case Effect.Takeover:
                    session.TakeoverInput();
                    break;
                case Effect.Closed:
                    session.MarkClosed();
                    var reason = message.TryGetProperty("reason", out var why) ? why.GetString() : null;
                    session.Stop(StopCause.SessionClosed, reason == "client_closed", UICore.Closed(reason), true, reason);
                    break;
                case Effect.Pause:
                    session.PauseVoice();
                    host.RefreshSharing();
                    break;
                case Effect.Resume:
                    session.ResumeVoiceInput();
                    host.RefreshSharing();
                    break;
                case Effect.Disconnect:
                    session.Stop(finished ? StopCause.TaskFinished : StopCause.StopButton, finished, null, !finished);
                    break;
                default: throw new InvalidDataException($"Unknown application effect: {effect}");
            }
        }
        return pending;
    }
}
