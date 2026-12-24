using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;

Environment.SetEnvironmentVariable("SKYDIVE_SIGNAL", "https://chatgpt.com/realtime/sd");
Environment.SetEnvironmentVariable("SKYDIVE_ACCOUNT_ID", null);
var tests = new (string Name, Action Run)[]
{
    ("task resumes after a drop", TaskResumes),
    ("text never sent goes out once after a reconnect", UnsentTextIsSent),
    ("unreadable and refused server events reconnect", ServerEventErrorReconnects),
    ("a successful command restores the first delay", SuccessResetsTheCount),
    ("unreadable events reconnect only with work", UnreadableEvents),
    ("a blocked safety check ends the session", SafetyBlockEnds),
    ("history survives a failed middle connection", HistoryAcrossFailedConnection),
    ("history cleared while waiting starts fresh", HistoryClearedWhileWaiting),
    ("history cleared after a reconnect starts fresh", HistoryClearedAfterReconnect),
    ("missing login helper ends without retrying", MissingLoginHelper),
    ("voice only resumes", VoiceResumes),
    ("three drops then give up", GivesUp),
    ("stop while waiting", StopWhileWaiting),
    ("double Esc while waiting", EscapeWhileWaiting),
    ("quit while waiting ends at once", QuitWhileWaiting),
    ("shortcut while waiting keeps its cause", ShortcutWhileWaiting),
    ("editing holds the reconnect", EditingHolds),
    ("an open menu refuses commands until it closes", MenuRefusesCommands),
    ("an open menu holds a new session and a reconnect", MenuSurvivesConnection),
    ("forbidden does not reconnect", ForbiddenEnds),
    ("probe voice failure ends without reconnecting", ProbeVoiceFailure),
    ("local cause then channel close ends once", LocalThenChannelClose),
    ("recoverable local cause then channel close waits once", RecoverableLocalThenChannelClose),
    ("held mouse released on drop", HeldMouseReleased),
    ("server error keeps the history for the reconnect", ServerErrorKeepsHistory),
    ("history survives a server error and then a failed attempt", HistoryAfterErrorAndFailedAttempt),
    ("HTTP rejection ends or retries", HttpRejection),
    ("a failed request keeps its text once", FailedSubmission.Run),
    ("HTTP exchange limits", () => ExchangeLimits().GetAwaiter().GetResult()),
    ("running error keeps the session", RunningErrorContinues),
    ("muted voice keeps its connection and stays muted across a reconnect", MutedVoiceReconnects),
    ("a long pause in the composer after a reconnect is not a missing first frame", LongPauseIsNotAMissingFrame),
    ("mute while the connection is down holds on the next one", MuteWhileReconnecting),
    ("drop during a confirmation reconnects", DropDuringReview),
    ("takeover while the channel breaks reconnects", () => InterruptedReceiptFails(rig =>
        rig.Controller.PhysicalActivity(new(1, 0, ApplicationCore.ControlKind.KeyDown, 30)))),
    ("typing while the channel breaks reconnects", () => InterruptedReceiptFails(rig => rig.Controller.SetComposerFocus(true))),
    ("send failure on the first frame reconnects and sends once", FirstSendFails),
    ("ink survives a drop and the next prompt says so", InkSurvives),
    ("user pointer settles after typing went on", PointerSettles),
    ("late callbacks of the old connection", LateCallbacks),
    ("brief ICE interruption recovers", IceRecovers),
    ("ICE interruption then failure reconnects", IceFailsThenReconnects),
    ("slow connection reported by the peer", SlowConnection),
    ("account changed while reconnecting", AccountChanged),
    ("stored tasks survive a drop and a new session", StoredTasksSurvive),
    ("tasks not remembered still resume the history from a session store", SessionTasksWhenNotRemembered),
    ("every compressed page of the stored tasks is sent", StreamScenarios.SendsEveryPage),
    ("clearing tasks stops the compressed pages", StreamScenarios.StopsWhenCleared),
    ("a lost connection stops the compressed pages", StreamScenarios.StopsWhenLost),
    ("a stored update is answered once it is on disk", ReceiptScenarios.Committed),
    ("a chunked update is answered after its last chunk", ReceiptScenarios.Chunked),
    ("an action waits for the receipt of a half update", ReceiptScenarios.ActionsWaitForTheReceipt),
    ("an action held behind a half update is dropped by a reconnect", ReceiptScenarios.HeldActionDoesNotCrossAReconnect),
    ("an action runs at once when nothing is held", ReceiptScenarios.ActionsRunAtOnceOtherwise),
    ("an update on the wrong revision is refused with a receipt", ReceiptScenarios.Conflict),
    ("an update that cannot be written is refused with a receipt", ReceiptScenarios.Unsaved),
    ("the first request carries a stored text, once per connection", OutboxScenarios.CarriedText),
    ("a long stored text follows the connection", OutboxScenarios.LongText),
    ("a later stored text waits its turn", OutboxScenarios.LaterTextWaits),
    ("a stopped session keeps no text to send", OutboxScenarios.StoppedText),
    ("a declined store does not repeat its text", OutboxScenarios.DeclinedStore),
    ("clearing tasks while connecting does not repeat the text", OutboxScenarios.ClearedWhileConnecting),
    ("clearing tasks before a retry still posts the text alone", OutboxScenarios.ClearedBeforeARetry),
    ("clearing tasks sends or puts back a waiting text", OutboxScenarios.ClearedWithTextWaiting),
    ("a refused text makes way", OutboxScenarios.RefusedText),
    ("a text left by a crash is not sent again", OutboxScenarios.CrashedText),
    ("a text too long for the model comes back with a notice", OutboxScenarios.TooLongText),
    ("a text refused before the first frame stays in the field", OutboxScenarios.RefusedBeforeTheFirstFrame),
    ("a text left by a failed session goes out first in the next", OutboxScenarios.FailedText),
    ("a later text left by a failed session goes out first in the next", OutboxScenarios.LaterFailedText),
    ("a text waiting in a session store comes back when the session fails", OutboxScenarios.QueuedTextComesBackFromASessionStore),
    ("a usage limit puts the unsettled text back", OutboxScenarios.LimitedText),
    ("a size refusal for an unknown text reconnects", OutboxScenarios.UnexpectedRefusal),
    ("a stopped text stays withdrawn after a failed write", OutboxScenarios.WithdrawnAfterAFailedWrite),
    ("an unsaved first text is not repeated", OutboxScenarios.UnsavedFirstText),
    ("an unsaved later text is not repeated", OutboxScenarios.UnsavedLaterText),
    ("a failed write sends the waiting text", OutboxScenarios.FailedWriteKeepsTheConnection),
    ("a text refused after its receipt makes way", OutboxScenarios.RefusedAfterItsReceipt),
    ("a failed write with nothing to withdraw keeps the tasks", OutboxScenarios.FailedWriteKeepsTheTasks),
    ("a store lost on a reconnect still sends the first text", OutboxScenarios.LostStoreSendsTheText),
    ("a rebuilt store keeps a waiting text", OutboxScenarios.RebuiltStoreKeepsTheText),
    ("task intents survive a drop", OutboxScenarios.Intents),
    ("the outbox is on unless the host turns it off", OutboxScenarios.OnByDefault),
    ("the outbox can be turned off", OutboxScenarios.CanBeTurnedOff),
    ("resetting memory keeps unfinished tasks and other accounts", MemoryScenarios.Reset),
    ("resetting memory follows the signed-in account, not the last session's", MemoryScenarios.ResetAfterSwitch),
    ("an account that changes during the confirmation stops the reset", MemoryScenarios.SwitchDuringConfirmation),
    ("the picture follows the pointer between displays", DisplayFollowsPointer),
    ("the bitrate ceiling follows the display's refresh rate", CeilingFollowsDisplay),
    ("a returned pointer keeps the model's display", ReturnedPointerKeepsDisplay),
    ("a failed display switch restores the old display", FailedSwitchKeepsSession),
    ("a microphone failure ends voice and reconnects a typed task", MicrophoneFailureByTask),
    ("a changed display layout ends the session without a reconnect", ChangedDisplayEndsSession),
    ("nothing is recorded by default", RecordingIsOff),
    ("a recording keeps the picture for the trailing time", RecordingKeepsTail),
    ("quitting ends a recording at once", QuitEndsRecording),
    ("a session the server ends keeps no trailing recording", ServerEndStopsRecording),
    ("quitting during the trailing time ends it at once", QuitDuringTailEndsRecording),
    ("ending while typing keeps the trailing recording without a picture", TypingRecordingHasNoPicture),
    ("a failed recording keeps the session", FailedRecordingKeepsSession),
    ("signed out while reconnecting", SignedOut),
    ("settings changed while waiting reach every connection", SettingsChanged),
    ("usage at half pauses the start until Continue", UsageChecks.PausesAtHalf),
    ("stop while paused for usage", UsageChecks.StopsWhilePaused),
    ("usage is polled while a session runs", UsageChecks.PollsWhileRunning),
    ("rejected usage login is read again once", UsageChecks.RenewsOnce),
    ("a failed usage login renewal stops the checks", UsageChecks.StopsAfterFailedRenewal),
    ("unavailable usage does not hold the start", UsageChecks.StartsWhenUnavailable),
    ("an offer that expired at Continue is renewed", UsageChecks.RenewsExpiredOffer),
    ("reconnecting does not pause for usage", UsageChecks.ReconnectsWithoutPausing),
    ("usage reset time across a clock change", UsageChecks.ResetsAcrossClockChange),
    ("slow connection notice", UsageChecks.SlowConnection),
    ("nothing is reserved by default", ReservationChecks.IsOff),
    ("a reserved connection is used once", ReservationChecks.IsUsedOnce),
    ("a reservation carries the chosen capture size", ReservationChecks.CarriesTheChosenSize),
    ("a refused reservation falls back once", ReservationChecks.FallsBackOnce),
    ("a reservation for another request is dropped", ReservationChecks.IgnoresAnotherRequest),
    ("a start waits for the reservation being prepared", ReservationChecks.WaitsForPreparation),
    ("an offer that expired while waiting for a reservation is renewed", ReservationChecks.RenewsTheOfferAfterWaiting),
    ("history cleared while waiting for a reservation is not sent", ReservationChecks.ClearedWhileWaiting),
    ("history cleared before a reservation falls back is not sent", ReservationChecks.ClearedBeforeTheFallback),
    ("a start with stored tasks leaves their sending state alone", ReservationChecks.LeavesTheStoreAlone),
    ("a reservation renews only while the composer is visible", ReservationChecks.RenewsWhileVisible),
    ("the reservation expiry comes from the response header", ReservationChecks.ReadsTheExpiry),
    ("a reserved peer forwards every member", ReservationChecks.ForwardsEveryMember),
    ("blocked action card", UsageChecks.BlockedAction),
    ("approval is offered only for this session", UsageChecks.ApprovalNeedsThisSession),
    ("approval continues this session and leaves no text", UsageChecks.ApprovalContinuesThisSession),
    ("other safety endings show no card", UsageChecks.IncompleteCheck),
    ("prompt history follows the store", PromptHistoryFollowsStore),
    ("prompt history waits only for the first request", PromptHistoryWaitsForTheFirstRequest),
    ("task store probe runs away from the user's store", TaskStoreProbe),
};
var shard = args is ["--shard", var part] ? part.Split('/').Select(int.Parse).ToArray() : null;
if (shard is not null && (shard.Length != 2 || shard[0] < 0 || shard[0] >= shard[1])) throw new ArgumentException($"Invalid shard {args[1]}");
var only = shard is null && args.Length > 0 ? args[0] : null;
int passed = 0;
foreach (var (index, (name, run)) in tests.Select((test, index) => (index, test)))
{
    if (only != null && !name.Contains(only, StringComparison.Ordinal)) continue;
    if (shard is not null && index % shard[1] != shard[0]) continue;
    run();
    passed++;
    Console.WriteLine($"PASS {name}");
}
Console.WriteLine($"PASS Windows reconnect {passed} scenarios");

static void Check(bool valid, string what = "", [CallerLineNumber] int line = 0)
{
    if (!valid) throw new Exception($"Reconnect assertion failed at line {line} {what}");
}

static void SessionTasksWhenNotRemembered()
{
    Rig.UseSystemSqlite();
    var location = new TaskLedger.Location(Path.Combine(Path.GetTempPath(), "openskydive-tasks-" + Guid.NewGuid().ToString("N")),
        _ => Enumerable.Repeat((byte)43, 32).ToArray());
    using var rig = new Rig(tasks: location, remember: false);
    var ledger = rig.Controller.Ledger;
    string? directory = ledger?.TemporaryDirectory;
    Check(directory != null && Directory.Exists(directory), "tasks not remembered still use a session store");
    var offered = rig.Controller.HistoryFields;
    string? history = offered["history"]?["id"]?.GetValue<string>();
    Check(offered["history"]?["resume"]?.GetValue<bool>() == false && offered["state_snapshot"] != null, offered.ToJsonString());
    rig.Controller.Bind("s1");
    rig.Peers[0].Started.TrySetResult();
    rig.Pump();
    rig.Peers[0].Receive(JsonSerializer.Serialize(new { type = "session.created",
        session = new { id = "s1", state_revision = 0, window_index = 0, history = offered["history"] } }));
    rig.Pump();
    rig.Frame();
    rig.Peers[0].Receive(JsonSerializer.Serialize(new { type = "memory.update", event_id = "e", update = new {
        update_id = "u1", base_revision = 0, next_task_id = 2,
        upsert_tasks = new[] { new { id = 1, title = "Task 1", request = "r", source = "typed", state = "active",
            hidden = false, created = DateTimeOffset.UtcNow.ToUnixTimeSeconds() } },
        delete_task_ids = Array.Empty<int>(), upsert_files = Array.Empty<int>(), delete_file_ids = Array.Empty<int>(),
        upsert_items = Array.Empty<int>(), delete_item_ids = Array.Empty<int>() } }));
    rig.Pump();
    rig.Peers[0].Fail("channel closed");
    rig.Pump();
    rig.Advance(1000);
    Check(rig.Peers.Count == 2, rig.State.Connection);
    var resumed = rig.Controller.HistoryFields;
    Check(resumed["history"]?["resume"]?.GetValue<bool>() == true && resumed["history"]?["id"]?.GetValue<string>() == history &&
        resumed["state_snapshot"]?["revision"]?.GetValue<int>() == 1 && rig.Controller.Ledger == ledger, resumed.ToJsonString());
    Check(!Directory.Exists(location.Directory), "nothing goes to the remembered store");
    rig.Controller.Interrupt(StopCause.StopButton);
    rig.Pump(() => rig.Host.Endings == 1);
    Check(!Directory.Exists(directory), "the session store is removed at the end");
    Check(rig.Host.Statuses.All(item => !item.Error || item.Text == ""), string.Join(",", rig.Host.Statuses.Select(item => item.Text)));
}

static void StoredTasksSurvive()
{
    Rig.UseSystemSqlite();
    var location = new TaskLedger.Location(Path.Combine(Path.GetTempPath(), "openskydive-tasks-" + Guid.NewGuid().ToString("N")),
        _ => Enumerable.Repeat((byte)43, 32).ToArray());
    static void Created(Rig rig, FakePeer peer, string id, bool resume, int revision, string? history = null, int? echo = null, bool fields = true)
    {
        var offered = rig.Controller.HistoryFields;
        Check(!fields || offered["state_snapshot"]?["revision"]?.GetValue<int>() == revision &&
            offered["history"]?["resume"]?.GetValue<bool>() == resume &&
            (history == null || offered["history"]?["id"]?.GetValue<string>() == history), offered.ToJsonString());
        rig.Controller.Bind(id);
        peer.Started.TrySetResult();
        rig.Pump();
        peer.Receive(JsonSerializer.Serialize(new { type = "session.created",
            session = new { id, state_revision = echo ?? revision, window_index = 0, history = offered["history"] } }));
        rig.Pump();
    }
    static int Told(Rig rig, string notice) => rig.Host.Statuses.Count(item => item.Error && item.Text == UICore.Text(notice));
    static void Lose(Rig rig, int delay)
    {
        int peers = rig.Peers.Count;
        rig.Peers[^1].Fail("channel closed");
        rig.Pump();
        rig.Advance(delay);
        Check(rig.Peers.Count == peers + 1, rig.State.Connection);
    }
    void Damage(string sql)
    {
        using var db = new LedgerSQLite(Directory.GetFiles(location.Directory, "*.sqlite").Single());
        db.Execute(sql);
    }
    static string Titles(Rig rig) => string.Join(",", rig.Controller.History.TaskSummaries.Select(task => task.Title));
    static string UpdateEvent(int revision, int task, string state = "active") =>
        JsonSerializer.Serialize(new { type = "memory.update", event_id = "e", update = new {
            update_id = "u" + task, base_revision = revision, next_task_id = task + 1,
            upsert_tasks = new[] { new { id = task, title = "Task " + task, request = "r", source = "typed", state,
                hidden = false, created = DateTimeOffset.UtcNow.ToUnixTimeSeconds() } },
            delete_task_ids = Array.Empty<int>(), upsert_files = Array.Empty<int>(), delete_file_ids = Array.Empty<int>(),
            upsert_items = Array.Empty<int>(), delete_item_ids = Array.Empty<int>() } });
    static void Update(Rig rig, FakePeer peer, int revision, int task, string state = "active")
    {
        peer.Receive(UpdateEvent(revision, task, state));
        rig.Pump();
    }
    try
    {
        string? history;
        using (var rig = new Rig(tasks: location))
        {
            history = rig.Controller.HistoryFields["history"]?["id"]?.GetValue<string>();
            Created(rig, rig.Peers[0], "s1", false, 0);
            rig.Frame();
            Update(rig, rig.Peers[0], 0, 1);
            Check(Titles(rig) == "Task 1", Titles(rig));
            rig.Peers[0].Fail("channel closed");
            rig.Pump();
            rig.Advance(1000);
            Check(rig.Peers.Count == 2);
            Created(rig, rig.Peers[1], "s2", true, 1, history);
            Update(rig, rig.Peers[1], 1, 2);
            Check(rig.Controller.History.TaskSummaries.Count == 2, Titles(rig));
        }
        using (var rig = new Rig(tasks: location))
        {
            Created(rig, rig.Peers[0], "s3", true, 2, history);
            Check(rig.Controller.History.TaskSummaries.Count == 2, Titles(rig));
            rig.Controller.ForgetTasks();
        }
        using (var rig = new Rig(tasks: location))
        {
            Created(rig, rig.Peers[0], "s4", false, 0);
            foreach (int task in Enumerable.Range(1, 12)) Update(rig, rig.Peers[0], task - 1, task, "done");
        }
        FallbackOrder(location).GetAwaiter().GetResult();
        using (var rig = new Rig(tasks: location))
        {
            var peer = rig.Peers[0];
            var stored = rig.Controller.HistoryFields;
            int revision = stored["state_snapshot"]!["revision"]!.GetValue<int>();
            Created(rig, peer, "s5", stored["history"]!["resume"]!.GetValue<bool>(), revision);
            rig.Frame();
            rig.Controller.ForgetTasks();
            Check(Titles(rig) == "", Titles(rig));
            Update(rig, peer, revision, 21);
            Check(Titles(rig) == "Task 21", Titles(rig));
            peer.Fail("channel closed");
            rig.Pump();
            rig.Advance(1000);
            Check(rig.Peers.Count == 2 && rig.Controller.HistoryFields.Count == 0, "a cleared store is not sent again");
            Check(!TaskLedger.IsKept(location.Directory), "nothing is kept");
        }
        using (var rig = new Rig(tasks: location))
        {
            Created(rig, rig.Peers[0], "s6", false, 0);
            Update(rig, rig.Peers[0], 0, 1);
            rig.Controller.EnablePrompts(false, "");
            Check(TaskLedger.IsKept(location.Directory), "an account change keeps the store");
            rig.Controller.ClearPrompts("");
            Check(!TaskLedger.IsKept(location.Directory) && Titles(rig) == "", "the menu clears the store");
        }
        using (var rig = new Rig(tasks: location))
        {
            Created(rig, rig.Peers[0], "s7", false, 0, echo: 41);
            Check(rig.Controller.Live && rig.Host.Status == UICore.Text("notice.tasksNotStored"), rig.Host.Status);
            Update(rig, rig.Peers[0], 41, 5);
            Check(Titles(rig) == "Task 5", Titles(rig));
            rig.Frame();
            Lose(rig, 1000);
            Created(rig, rig.Peers[1], "s7b", true, 42, fields: false);
            Check(rig.Controller.Live && Told(rig, "notice.tasksNotStored") == 1, "a declined store is reported once");
        }
        using (var rig = new Rig(tasks: location))
        {
            Check(rig.Controller.HistoryFields["state_snapshot"]!["revision"]!.GetValue<int>() == 0, "nothing was stored");
            rig.Controller.ForgetTasks();
            Created(rig, rig.Peers[0], "s8", false, 0, fields: false);
            Update(rig, rig.Peers[0], 0, 6);
            Check(rig.Controller.Live && Titles(rig) == "Task 6", "forgotten while connecting");
        }
        using (var rig = new Rig(tasks: location with { Key = _ => throw new LedgerStorageException("keyUnavailable", 5) }))
        {
            Check(rig.Controller.HistoryFields.Count == 0, "nothing is offered without the key");
            Created(rig, rig.Peers[0], "s9", false, 0, fields: false);
            Check(rig.Controller.Live && rig.Host.Status == UICore.Text("notice.tasksUnavailable"), rig.Host.Status);
        }
        TaskLedger.Forget(location.Directory);
        using (var rig = new Rig(tasks: location))
        {
            Created(rig, rig.Peers[0], "b1", false, 0);
            rig.Frame();
            Damage("DROP TABLE rows");
            Update(rig, rig.Peers[0], 0, 1);
            Lose(rig, 1000);
            Created(rig, rig.Peers[1], "b2", false, 0, fields: false);
            Update(rig, rig.Peers[1], 0, 1);
            Update(rig, rig.Peers[1], 1, 2);
            Check(Titles(rig) == "Task 2,Task 1" || Titles(rig) == "Task 1,Task 2", Titles(rig));
            Check(Told(rig, "notice.tasksUnavailable") == 1, "a store lost on a reconnect is reported once");
        }
        TaskLedger.Forget(location.Directory);
        using (var rig = new Rig(tasks: location))
        {
            Created(rig, rig.Peers[0], "r1", false, 0);
            rig.Frame();
            Update(rig, rig.Peers[0], 0, 1);
            Lose(rig, 1000);
            Created(rig, rig.Peers[1], "r2", true, 1);
            Damage("UPDATE rows SET sealed = zeroblob(64)");
            Update(rig, rig.Peers[1], 1, 2);
            Lose(rig, 2000);
            Check(Told(rig, "notice.tasksReset") == 0, "the notice waits for the connection");
            Lose(rig, 4000);
            Created(rig, rig.Peers[3], "r3", false, 0);
            Check(Told(rig, "notice.tasksReset") == 1 && Titles(rig) == "", "a store rebuilt on a reconnect is reported once");
            Update(rig, rig.Peers[3], 0, 1);
            Check(Titles(rig) == "Task 1" && Told(rig, "notice.tasksReset") == 1 && Told(rig, "notice.tasksUnavailable") == 0, Titles(rig));
        }
        TaskLedger.Forget(location.Directory);
        using (var rig = new Rig(tasks: location))
        {
            Created(rig, rig.Peers[0], "w1", false, 0);
            rig.Frame();
            rig.Controller.History.FinishWrites();
            string file = Directory.GetFiles(location.Directory, "*.sqlite").Single();
            using var reader = new LedgerSQLite(file);
            using var holder = new LedgerSQLite(file);
            int Rows() => reader.Integer("SELECT count(*) FROM rows");
            int before = Rows();
            holder.Execute("BEGIN IMMEDIATE");
            var release = Task.Delay(300).ContinueWith(_ => holder.Execute("ROLLBACK"));
            int onDisk = -1;
            rig.Peers[0].Sending = () =>
            {
                if (rig.Peers[0].Sent[^1].Contains("memory.updated", StringComparison.Ordinal)) onDisk = Rows();
            };
            rig.Peers[0].Receive(UpdateEvent(0, 1));
            rig.Peers[0].Receive("""{"type":"computer.commands","batch_seq":1,"updates":[{"op":"ready","command_id":"after-save","command":{"type":"computer.click"}}]}""");
            rig.Pump(() => true);
            Check(Titles(rig) == "Task 1" && onDisk > before, $"the receipt goes out only after the task update is on disk: {before} rows, {onDisk} at the receipt");
            Check(Rows() > before, "a command runs only after the task update is on disk");
            release.Wait();
        }
        TaskLedger.Forget(location.Directory);
        using (var rig = new Rig(tasks: location))
        {
            const string started = """{"type":"error","error":{"code":"history_already_started","message":"Started"}}""";
            Check(rig.Controller.HistoryFields.Count > 0, "a format is offered");
            rig.Controller.Bind("a1");
            rig.Peers[0].Started.TrySetResult();
            rig.Pump();
            rig.Peers[0].Receive(started);
            rig.Peers[0].Receive("""{"type":"session.closed","reason":"server_shutdown"}""");
            rig.Pump();
            Check(rig.Peers.Count == 2 && rig.Peers[0].Disposed && rig.Controller.Live, "a refusal on the open channel is tried again");
            Created(rig, rig.Peers[1], "a2", false, 0);
            Update(rig, rig.Peers[1], 0, 1);
            Check(Titles(rig) == "Task 1", Titles(rig));
        }
        TaskLedger.Forget(location.Directory);
        using (var rig = new Rig(tasks: location))
        {
            const string started = """{"type":"error","error":{"code":"history_already_started","message":"Started"}}""";
            Check(rig.Controller.HistoryFields.Count > 0, "a format is offered");
            foreach (int turn in new[] { 0, 1 })
            {
                rig.Controller.Bind("b" + turn);
                rig.Peers[turn].Started.TrySetResult();
                rig.Pump();
                rig.Peers[turn].Receive(started);
                rig.Pump();
            }
            Check(rig.Peers.Count == 2 && !rig.Controller.Live, "a second refusal ends the start");
        }
        TaskLedger.Forget(location.Directory);
        static void Refuse(Rig rig, string message)
        {
            rig.Controller.Bind("refused" + rig.Peers.Count);
            rig.Peers[^1].Started.TrySetResult();
            rig.Pump();
            rig.Peers[^1].Receive(JsonSerializer.Serialize(new { type = "error", error = new { code = "invalid_session", message } }));
            rig.Pump();
        }
        static System.Text.Json.Nodes.JsonObject Offered(Rig rig)
        {
            System.Text.Json.Nodes.JsonObject? sent = null;
            rig.Controller.Exchange(resume => { sent = resume; return Task.FromResult(("s", "")); }).GetAwaiter().GetResult();
            return sent!;
        }
        const string noHistory = "Unsupported field in session.history.";
        using (var rig = new Rig(tasks: location))
        {
            Created(rig, rig.Peers[0], "d1", false, 0);
            rig.Frame();
            Update(rig, rig.Peers[0], 0, 1);
            Lose(rig, 1000);
            Check(rig.Controller.HistoryFields.Count > 0, "a format is offered");
            Refuse(rig, noHistory);
            Check(rig.Peers.Count == 3, "the refused format is replaced");
            rig.Controller.ForgetTasks();
            var offered = Offered(rig);
            Check(!offered.ContainsKey("state_snapshot") && !offered.ContainsKey("history"), "cleared tasks are not sent by the retry");
        }
        TaskLedger.Forget(location.Directory);
        using (var rig = new Rig(tasks: location))
        {
            Created(rig, rig.Peers[0], "f1", false, 0);
            rig.Frame();
            Update(rig, rig.Peers[0], 0, 1);
            Lose(rig, 1000);
            var posts = new List<System.Text.Json.Nodes.JsonObject>();
            var exchange = rig.Controller.Exchange(resume =>
            {
                posts.Add(resume);
                rig.Controller.ForgetTasks();
                var body = JsonSerializer.Serialize(new { error = new { code = "invalid_session", message = noHistory } });
                throw new SkydiveRealtimeSignal.Rejected(ApplicationCore.Answer(400, true, body));
            });
            Check(exchange.IsFaulted && posts.Count == 1 && posts[0]["history"] != null,
                "tasks cleared while the request was out are not sent again after its refusal");
        }
        TaskLedger.Forget(location.Directory);
        using (var rig = new Rig(tasks: location))
        {
            Created(rig, rig.Peers[0], "e1", false, 0);
            rig.Frame();
            Update(rig, rig.Peers[0], 0, 1);
            Lose(rig, 1000);
            Check(rig.Controller.HistoryFields.Count > 0, "a format is offered");
            Refuse(rig, noHistory);
            Lose(rig, 2000);
            Check(Offered(rig)["history"]?["last_item_sequence"] != null, "a new connection starts from the first format again");
        }
        TaskLedger.Forget(location.Directory);
        using (var rig = new Rig(tasks: location))
        {
            void Files(int revision, object[] tasks, object[] files)
            {
                rig.Peers[0].Receive(JsonSerializer.Serialize(new { type = "memory.update", event_id = "e", update = new {
                    update_id = "g" + revision, base_revision = revision, next_task_id = 13, upsert_tasks = tasks,
                    delete_task_ids = Array.Empty<int>(), upsert_files = files, delete_file_ids = Array.Empty<int>(),
                    upsert_items = Array.Empty<int>(), delete_item_ids = Array.Empty<int>() } }));
                rig.Pump();
            }
            Created(rig, rig.Peers[0], "g1", false, 0);
            rig.Frame();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 100;
            Files(0, Enumerable.Range(1, 12).Select(id => (object)new { id, title = "Task " + id, request = "r", source = "typed",
                state = "done", hidden = false, created = now + id }).ToArray(), []);
            var stored = rig.Controller.Ledger!.Offer()["state_snapshot"]!;
            int left = 7 * 1024 * 1024 + 1 - stored["deferred_tasks"]!["wire_bytes"]!.GetValue<int>() - 12 -
                stored["tasks"]!.AsArray().Sum(task => task!.ToJsonString().Length);
            object File(int id, int length) => new { id = "file" + (1000 + id), ciphertext = new string('x', length), revision = 1,
                                                    owner_task_id = 1, referenced_task_ids = Array.Empty<int>() };
            int around = JsonSerializer.Serialize(File(0, 0)).Length + 1;
            int files = 0;
            while (left > 0)
            {
                int length = left > 100_000 ? 50_000 : left > 50_000 ? left / 2 : left - around;
                files++;
                Files(files, [], [File(files, length)]);
                left -= length + around;
            }
            Lose(rig, 1000);
            Check(rig.Controller.HistoryFields["state_snapshot"]?["revision"]?.GetValue<int>() == files + 1, "every file is stored");
            Refuse(rig, noHistory);
            Check(rig.Peers.Count == 3 && rig.Controller.Live, "the refused format is replaced");
            Refuse(rig, "other");
            Check(rig.Peers.Count == 3 && rig.State.Connection == "waiting", $"a snapshot too large to offer leaves the refusal to the usual reconnect: {rig.Peers.Count} {rig.State.Connection}");
        }
        TaskLedger.Forget(location.Directory);
        const string stop = "CREATE TRIGGER stop BEFORE INSERT ON rows BEGIN SELECT RAISE(ABORT, 'stop'); END";
        foreach (bool repaired in new[] { true, false })
        {
            using var rig = new Rig(tasks: location);
            int from = repaired ? 0 : 2;
            void Break()
            {
                Damage(stop);
                Update(rig, rig.Peers[^1], from + 1, 2);
                Thread.Sleep(200);
                foreach (int later in new[] { 2, 3, 4 }) Update(rig, rig.Peers[^1], from + later, later + 1);
            }
            Created(rig, rig.Peers[0], "f1", !repaired, from);
            rig.Frame();
            Update(rig, rig.Peers[0], from, 1);
            Break();
            Check(Told(rig, "notice.tasksUnavailable") == 1, $"told once for several updates, got {Told(rig, "notice.tasksUnavailable")}");
            Damage(repaired ? "DROP TRIGGER stop" : "DROP TABLE rows");
            Lose(rig, 1000);
            Created(rig, rig.Peers[1], "f2", repaired, repaired ? 1 : 0, fields: repaired);
            if (repaired)
            {
                Check(Told(rig, "notice.tasksUnavailable") == 1, "a recovered store says nothing");
                from = 0;
                Break();
                Check(Told(rig, "notice.tasksUnavailable") == 2, "the next failure is told again, once");
                Damage("DROP TRIGGER stop");
                Lose(rig, 2000);
                Created(rig, rig.Peers[2], "f3", true, 1);
                Update(rig, rig.Peers[2], 1, 2);
            }
            else
            {
                foreach (int later in new[] { 0, 1, 2 }) Update(rig, rig.Peers[1], later, later + 1);
                Check(Told(rig, "notice.tasksUnavailable") == 1, "a failed restart does not repeat it");
            }
        }
        TaskLedger.Forget(location.Directory);
        using (var rig = new Rig(tasks: location))
        {
            Created(rig, rig.Peers[0], "n1", false, 0);
            Update(rig, rig.Peers[0], 0, 1);
        }
        Damage("UPDATE rows SET sealed = zeroblob(64)");
        using (var rig = new Rig(tasks: location))
        {
            foreach (int delay in new[] { 1000, 2000, 4000 }) Lose(rig, delay);
            rig.Peers[^1].Fail("still gone");
            rig.Pump();
            Check(!rig.Controller.Running && !rig.Host.Statuses.Any(item => item.Text.Contains(UICore.Text("notice.tasksReset"))),
                "a rebuild is not told by a session that never connects");
        }
        foreach (var (account, count) in new[] { ("acct-2", 0), ("acct-1", 1), ("acct-1", 0) })
        {
            using var rig = new Rig(tasks: location, account: account);
            bool resumes = account == "acct-1" && count == 0;
            Created(rig, rig.Peers[0], "n-" + account, resumes, 0);
            Check(Told(rig, "notice.tasksReset") == count, $"{account} is told {Told(rig, "notice.tasksReset")} times");
        }
        foreach (bool signedOut in new[] { false, true })
        {
            int Stores() => Directory.GetFiles(location.Directory, "*.sqlite").Length;
            TaskLedger Of(string account) => new(location, account, "https://chatgpt.com/realtime/sd");
            foreach (var file in Directory.GetFiles(location.Directory)) File.Delete(file);
            using (var rig = new Rig(tasks: location))
            {
                Created(rig, rig.Peers[0], "a1", false, 0);
                Update(rig, rig.Peers[0], 0, 1);
                rig.Peers[0].Fail("channel closed");
                rig.Pump();
                rig.Account = "acct-2";
                if (signedOut) rig.ReadLogin = _ => Task.FromException<ChatGPTSession>(
                    new LoginFailure(LoginFailure.Authorization, "signed out", new SettingsCore.Failure("signedOut", "signed out")));
                rig.Advance(1000);
                Check(!rig.Controller.Running && !rig.Peers[^1].Started.Task.IsCompleted && Stores() == 1, "the other account is not connected");
            }
            using (var kept = Of("acct-1")) Check(kept.Tasks.Count == 1, "the first account keeps its tasks");
            using (var other = Of("acct-2")) Check(other.Tasks.Count == 0, "the other account has none of them");
        }
        TaskLedger Kept() => new(location, "acct-1", "https://chatgpt.com/realtime/sd");
        InFolder(_ =>
        {
            using var rig = new Rig(tasks: location, settings: Recorded(60));
            Created(rig, rig.Peers[0], "a2", true, 1);
            rig.Controller.StopPressed();
            rig.Pump();
            Check(rig.Peers[0].Tails.SequenceEqual([60.0]) && rig.Host.Endings == 0, "tail");
            using (var next = Kept()) Check(next.Tasks.Count == 1, "the trailing recording holds the tasks");
            rig.Controller.ForgetTasks();
            using (var next = Kept()) Check(next.Tasks.Count == 0, "tasks survived clearing during the trailing recording");
            rig.Controller.RequestExit(StopCause.Quit);
            rig.Pump(() => rig.Host.Endings == 1);
        });
        var settings = new RunSettings([]);
        new TaskLedger(location, "acct-1", "https://chatgpt.com/realtime/sd").Dispose();
        using (new SessionController(["--realtime"], null, true, settings, new FakeHost(new Loop())) { TaskLocation = location })
            Check(settings.RememberTasks, "a kept store shows as on after a restart");
    }
    finally { Directory.Delete(location.Directory, true); }
}

static async Task FallbackOrder(TaskLedger.Location location)
{
    using var rig = new Rig(tasks: location);
    string[] refusals = ["Unsupported field in session.state_snapshot.", "Unsupported field in session.history."];
    var offers = new List<System.Text.Json.Nodes.JsonObject>();
    var answer = await rig.Controller.Exchange(resume =>
    {
        offers.Add(resume);
        if (offers.Count > refusals.Length) return Task.FromResult(("accepted", "v=0"));
        var body = JsonSerializer.Serialize(new { error = new { code = "invalid_session", message = refusals[offers.Count - 1] } });
        throw new SkydiveRealtimeSignal.Rejected(ApplicationCore.Answer(400, true, body));
    });
    Check(answer.SessionId == "accepted" && offers.Count == 3 &&
        offers.Select(offer => offer["history"]!["last_item_sequence"] != null).SequenceEqual([true, true, false]) &&
        offers.Select(offer => offer["state_snapshot"]!["deferred_tasks"] != null).SequenceEqual([true, false, false]),
        string.Join("\n", offers.Select(offer => offer.ToJsonString())));
}

static void TaskResumes()
{
    using var rig = new Rig();
    var first = rig.Connect();
    rig.Frame();
    var text = first.Messages("input.text.append").Single();
    string submission = text.GetProperty("submission_id").GetString()!;
    Check(text.GetProperty("event_id").GetString() == submission);
    rig.Accept(first, text);
    Check(rig.State.Task == "working");
    var oldCommands = rig.Controller.Commands!;
    first.Fail("peer gone");
    rig.Pump();
    Check(rig.State.Connection == "waiting" && rig.State.Reconnect!.Attempts == 1, rig.State.Connection);
    Check(rig.Host.Status == "Reconnecting in 1 s…", rig.Host.Status);
    Check(first.Disposed && oldCommands.Stopped && rig.Controller.Commands == null);
    Check(rig.State.Working && rig.Controller.Live);
    rig.Advance(999);
    Check(rig.Peers.Count == 1);
    rig.Advance(1);
    Check(rig.Peers.Count == 2 && rig.State.Generation == 2 && rig.State.Reconnect!.Replaying);
    Check(rig.Host.Status == "Reconnecting…", rig.Host.Status);
    var second = rig.Connect(rig.Peers[1], "s2");
    rig.Frame();
    Check(!second.Messages("input.text.append").Any(), "text resent");
    Check(rig.State.Reconnect!.Replay!.SubmissionId == submission);
    Check(rig.Host.Prompt == "");
    Check(rig.State.Working && rig.Controller.Commands != oldCommands);
    Check(rig.Host.Endings == 0);
}





static void UnsentTextIsSent()
{
    using var rig = new Rig();
    rig.Peers[0].Started.TrySetException(new IOException("offline"));
    rig.Pump();
    Check(rig.Controller.Waiting && !rig.Peers[0].Messages("input.text.append").Any());
    string submission = rig.State.Reconnect!.Replay!.SubmissionId!;
    rig.Advance(1000);
    var second = rig.Connect(rig.Peers[1], "s2");
    rig.Frame();
    var sent = second.Messages("input.text.append").Single();
    Check(sent.GetProperty("text").GetString() == Rig.Task && sent.GetProperty("submission_id").GetString() == submission, sent.ToString());
    Check(rig.Host.Prompt == "");
    rig.Accept(second, sent);
    second.Fail("peer gone");
    rig.Pump();
    rig.Advance(2000);
    var third = rig.Connect(rig.Peers[2], "s3");
    rig.Frame();
    Check(!third.Messages("input.text.append").Any(), "text resent");
}

static void ServerErrorKeepsHistory()
{
    foreach (var (message, ends) in new[]
    {
        ("""{"type":"error","error":{"type":"server_error","code":"internal_error","message":"x"}}""", false),
        ("""{"type":"session.closed","reason":"protocol_error"}""", true)
    })
    {
        using var rig = new Rig();
        var peer = rig.Working();
        peer.Receive(message);
        rig.Pump();
        Check(rig.Controller.Waiting == ends && rig.State.Connection == (ends ? "waiting" : "ready"), $"{message} {rig.State.Connection}");
        if (!ends)
        {
            peer.Fail("channel closed");
            rig.Pump();
            Check(rig.Controller.Waiting, rig.State.Connection);
        }
        rig.Advance(1000);
        var fields = rig.Controller.HistoryFields;
        Check(fields["history"]?["resume"]?.GetValue<bool>() == true && fields["state_checkpoint"] != null, fields.ToJsonString());
        rig.Connect(rig.Peers[1], "s2");
        rig.Frame();
        Check(rig.Controller.Running && rig.State.Connection == "ready" && rig.Host.Endings == 0, rig.State.Connection);
    }

    using var cleared = new Rig();
    cleared.Working().Receive("""{"type":"error","error":{"type":"server_error","code":"internal_error"}}""");
    cleared.Pump();
    cleared.Controller.ClearHistory();
    cleared.Advance(1000);
    Check(cleared.Controller.HistoryFields.Count == 0, cleared.Controller.HistoryFields.ToJsonString());
}

static void HistoryAfterErrorAndFailedAttempt()
{
    foreach (var failure in new Exception[]
    {
        new IOException("offline"),
        Refusal(500, "internal_error")
    })
    {
        using var rig = new Rig();
        rig.Working().Receive("""{"type":"error","error":{"type":"server_error","code":"internal_error"}}""");
        rig.Pump();
        rig.Advance(1000);
        var expected = rig.Controller.HistoryFields.ToJsonString();
        Check(expected.Contains("\"resume\":true", StringComparison.Ordinal), expected);
        rig.Peers[1].Started.TrySetException(failure);
        rig.Pump();
        Check(rig.Controller.Waiting && rig.State.Reconnect!.Attempts == 2, rig.State.Connection);
        rig.Advance(2000);
        Check(rig.Peers.Count == 3 && rig.Controller.HistoryFields.ToJsonString() == expected, rig.Controller.HistoryFields.ToJsonString());
    }
}

static SkydiveRealtimeSignal.Rejected Refusal(int? status, string? code) => new(ApplicationCore.Answer(status, true,
    code == null ? null : JsonSerializer.Serialize(new { error = new { code, message = "refused" } })));

static void RunningErrorContinues()
{
    using var rig = new Rig();
    var peer = rig.Working();
    peer.Receive("""{"type":"error","error":{"type":"server_error","code":"internal_error","message":"x"}}""");
    rig.Pump();
    Check(rig.Controller.Running && rig.State.Connection == "ready" && rig.Host.Endings == 0, rig.State.Connection);
    peer.Receive("""{"type":"memory.attachment.request","transfer_id":"t","attachment_id":"a"}""");
    rig.Pump();
    Check(peer.Messages("memory.attachment.unavailable").Count() == 1);
    Check(rig.Controller.History.MakeContinuation(null) != null);
    Check(rig.Peers.Count == 1);
}

static void HttpRejection()
{
    using var refused = new Rig();
    refused.Peers[0].Started.TrySetException(Refusal(403, "forbidden"));
    refused.Pump();
    Check(!refused.Controller.Running && refused.Host.Endings == 1 && refused.Host.Prompt == Rig.Task, refused.State.Connection);
    Check(refused.Host.Statuses.Any(status => status.Error), refused.Host.Status);

    using var unverified = new Rig();
    unverified.Peers[0].Started.TrySetException(Refusal(401, null));
    unverified.Pump();
    Check(!unverified.Controller.Running && unverified.Host.Prompt == Rig.Task && unverified.Peers.Count == 1, unverified.State.Connection);
    Check(unverified.Host.Status.EndsWith("Couldn’t verify the connection", StringComparison.Ordinal), unverified.Host.Status);

    using var late = new Rig();
    late.Peers[0].Started.TrySetException(Refusal(null, null));
    late.Pump();
    Check(late.Controller.Waiting && late.State.Reconnect!.Attempts == 1, late.State.Connection);

    using var rig = new Rig();
    rig.Working().Fail("peer gone");
    rig.Pump();
    rig.Advance(1000);
    var expected = rig.Controller.HistoryFields.ToJsonString();
    rig.Peers[1].Started.TrySetException(Refusal(500, "internal_error"));
    rig.Pump();
    Check(rig.Controller.Waiting && rig.State.Reconnect!.Attempts == 2, rig.State.Connection);
    rig.Advance(2000);
    Check(rig.Peers.Count == 3 && rig.Controller.HistoryFields.ToJsonString() == expected, rig.Controller.HistoryFields.ToJsonString());
    rig.Connect(rig.Peers[2], "s3");
    rig.Frame();
    Check(rig.State.Connection == "ready" && rig.Host.Endings == 0, rig.State.Connection);
}

static async Task ExchangeLimits()
{
    using var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    silent.Start();
    Task<(string SessionId, string Sdp)> Exchange(double seconds, CancellationToken token) => SkydiveRealtimeSignal.Exchange(
        new($"http://{silent.LocalEndpoint}/realtime/sd"), false, null, new System.Text.Json.Nodes.JsonObject(), token, TimeSpan.FromSeconds(seconds));
    async Task<ApplicationCore.ServerFailure?> Rejection(double seconds)
    {
        try { await Exchange(seconds, default); }
        catch (SkydiveRealtimeSignal.Rejected error) { return error.Answer.Failure; }
        return null;
    }

    Check(await Rejection(0.2) is { LogCode: "timeout" } late && late.Notice == UICore.Text("notice.connectionFailed"));
    using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
    bool cancelled = false;
    try { await Exchange(20, stop.Token); }
    catch (OperationCanceledException) { cancelled = true; }
    Check(cancelled);

    using var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    server.Start();
    var answer = Task.Run(async () =>
    {
        using var client = await server.AcceptTcpClientAsync();
        var stream = client.GetStream();
        _ = await stream.ReadAsync(new byte[4096]);
        byte[] body = [.. "{\"session\":{\"id\":\"o"u8, 0xff, .. "\"},\"transport\":{\"type\":\"webrtc\",\"sdp\":\"v=0\"}}"u8];
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
        await stream.WriteAsync(body);
    });
    ApplicationCore.ServerFailure? malformed = null;
    try { await SkydiveRealtimeSignal.Exchange(new($"http://{server.LocalEndpoint}/realtime/sd"), false, null, new System.Text.Json.Nodes.JsonObject(), default); }
    catch (SkydiveRealtimeSignal.Rejected error) { malformed = error.Answer.Failure; }
    await answer;
    Check(malformed is { LogCode: "invalid_answer" });
    await RedirectIsRefused();
}

static async Task RedirectIsRefused()
{
    using var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    server.Start();
    using var stop = new CancellationTokenSource();
    int connections = 0;
    var redirecting = Task.Run(async () =>
    {
        while (!stop.IsCancellationRequested)
        {
            using var client = await server.AcceptTcpClientAsync(stop.Token);
            connections++;
            var stream = client.GetStream();
            _ = await stream.ReadAsync(new byte[4096]);
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 307 Temporary Redirect\r\n" +
                $"Location: http://{server.LocalEndpoint}/moved\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
        }
    });
    ApplicationCore.ServerFailure? refused = null;
    try { await SkydiveRealtimeSignal.Exchange(new($"http://{server.LocalEndpoint}/realtime/sd"), false, null, new System.Text.Json.Nodes.JsonObject(), default); }
    catch (SkydiveRealtimeSignal.Rejected error) { refused = error.Answer.Failure; }
    stop.Cancel();
    try { await redirecting; }
    catch (OperationCanceledException) { }
    Check(refused is { LogCode: "http_307" } && connections == 1, $"redirect {refused?.LogCode} after {connections} connections");
    Console.WriteLine("PASS a redirected session request is refused and never sent to the new address");
}

static void MutedVoiceReconnects()
{
    using var rig = new Rig(voice: true);
    var first = rig.Connect();
    rig.Frame();
    Check(rig.Host.Left.SequenceEqual([ComposerBar.Event.ShowVoice]));
    rig.Controller.ToggleMute();
    rig.Pump();
    Check(rig.Controller.Muted && rig.State.Connection == "ready" && rig.Host.Endings == 0, rig.State.Connection);
    first.Fail("peer gone");
    rig.Pump();
    rig.Advance(1000);
    rig.Connect(rig.Peers[1], "s2");
    Check(rig.Controller.Muted);
    rig.Controller.ToggleMute();
    rig.Pump();
    Check(!rig.Controller.Muted && rig.State.Connection == "ready" && rig.Peers.Count == 2, rig.State.Connection);
}

static void LongPauseIsNotAMissingFrame()
{
    using var rig = new Rig(voice: true);
    var first = rig.Connect();
    rig.Frame();
    first.Fail("peer gone");
    rig.Pump();
    rig.Advance(1000);
    rig.Connect(rig.Peers[1], "s2");
    rig.Controller.SetComposerFocus(true);
    rig.Controller.AgeVideo(TimeSpan.FromSeconds(40));
    rig.Controller.CheckState();
    Check(rig.State.Connection == "ready", rig.State.Connection);
    rig.Controller.SetComposerFocus(false);
    rig.Controller.CheckState();
    rig.Pump();
    Check(rig.State.Connection == "ready" && rig.Peers.Count == 2, rig.State.Connection);
    rig.Controller.AgeVideo(TimeSpan.FromSeconds(40));
    rig.Controller.CheckState();
    Check(rig.Controller.Waiting, rig.State.Connection);
}

static void MuteWhileReconnecting()
{
    using var rig = new Rig(voice: true);
    var first = rig.Connect();
    rig.Frame();
    first.Fail("peer gone");
    rig.Pump();
    Check(rig.Controller.Waiting && !rig.Controller.Muted, rig.State.Connection);
    rig.Controller.ToggleMute();
    rig.Pump();
    Check(rig.Controller.Waiting && rig.Controller.Muted, rig.State.Connection);
    rig.Advance(1000);
    var second = rig.Connect(rig.Peers[1], "s2");
    rig.Frame();
    Check(rig.Controller.Muted && !second.MicrophoneEnabled && !second.Microphones.Contains(true),
        string.Join(",", second.Microphones));
}

static void DropDuringReview()
{
    using var rig = new Rig();
    var first = rig.Working();
    typeof(NativeCommands).GetField("reviewedTarget", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(rig.Controller.Commands, (Point?)new Point(1, 1));
    first.Fail("peer gone");
    rig.Pump();
    Check(rig.Controller.Waiting && rig.Host.Endings == 0, rig.State.Connection);
}

static void InterruptedReceiptFails(Action<Rig> interrupt)
{
    using var rig = new Rig();
    var first = rig.Working();
    first.Receive("""{"type":"computer.safety.started","check_id":"check"}""");
    rig.Pump();
    long frame = rig.Controller.ShowFrame();
    first.Receive(JsonSerializer.Serialize(new
    {
        type = "computer.commands", batch_seq = 1,
        updates = new[] { new { op = "ready", command_id = "held", input_video_capture_ntp_ms = frame, command = new { type = "computer.text", text = "x" } } }
    }));
    rig.Pump();
    Check(!first.Sent.Any(text => text.Contains("held", StringComparison.Ordinal)), string.Join("\n", first.Sent));
    first.Broken = true;
    interrupt(rig);
    rig.Pump();
    Check(rig.Controller.Waiting && rig.State.Reconnect!.Attempts == 1 && rig.Host.Endings == 0, rig.State.Connection);
}

static void FirstSendFails()
{
    using var rig = new Rig();
    var first = rig.Connect();
    first.Disposed = true;
    rig.Loop.Enqueue(rig.Controller.DeliverFrame);
    first.Fail("channel closed");
    rig.Pump();
    Check(rig.Controller.Waiting && rig.State.Reconnect!.Attempts == 1 && rig.Host.Prompt == "", rig.State.Connection);
    rig.Advance(1000);
    var second = rig.Connect(rig.Peers[1], "s2");
    rig.Frame();
    Check(second.Messages("input.text.append").Count() == 1 && rig.Host.Prompt == "");
}

static void InkSurvives()
{
    using var rig = new Rig();
    var first = rig.Working();
    var annotations = rig.Controller.Annotations;
    Check(annotations.TryPerform(JsonSerializer.SerializeToElement(new
    {
        type = "computer.ink", tool = "pen", gesture = "stroke", points = new[] { "10,20", "110,20" }
    }), new Size(640, 480), new Size(640, 480), out _, out _));
    annotations.Play();
    Thread.Sleep(50);
    annotations.Play();
    Check(rig.Controller.HasInk);
    first.Fail("peer gone");
    rig.Pump();
    Check(rig.Controller.Waiting && rig.Controller.HasInk, "ink cleared");
    var paused = annotations.Feedback().Single();
    rig.Advance(1000);
    var second = rig.Connect(rig.Peers[1], "s2");
    rig.Frame();
    Check(rig.Controller.Submit("Next"));
    var sent = second.Messages("input.text.append").Single();
    Check(sent.GetProperty("text").GetString() == paused + "\n\nNext", sent.ToString());
    Check(sent.GetProperty("event_id").GetString() == sent.GetProperty("submission_id").GetString());
    Check(annotations.Feedback().Length == 0 && rig.Controller.HasInk);
}

static void UnreadableEvents()
{
    foreach (string text in new[] { new string(' ', 65_537), "{", "{}" })
    {
        using var working = new Rig();
        working.Working().Receive(text);
        working.Pump(() => working.Controller.Waiting);
        Check(working.Controller.Waiting && working.Host.Endings == 0, working.State.Connection);
        working.Advance(1000);
        Check(working.Peers.Count == 2);

        using var idle = new Rig(voice: true);
        var peer = idle.Connect();
        idle.Controller.SetComposerFocus(true);
        peer.Receive(text);
        idle.Pump(() => !idle.Controller.Running);
        idle.Advance(30_000);
        Check(!idle.Controller.Running && idle.Host.Endings == 1 && idle.Peers.Count == 1, idle.State.Connection);
        Check(idle.Host.Status.EndsWith("Connection lost", StringComparison.Ordinal), idle.Host.Status);
    }
}

static void SafetyBlockEnds()
{
    foreach (string command in new[] { "none", "waiting for a frame", "running" })
    foreach (var (outcome, stopped) in new[] { ("blocked", "操作未通过安全检查，任务已停止。"), ("unavailable", "安全检查未完成，任务已停止。") })
    {
        using var rig = new Rig();
        var peer = rig.Working();
        if (command == "waiting for a frame") peer.Receive(Rig.Batch);
        if (command == "running")
        {
            long stamp = rig.Controller.ShowFrame();
            peer.Receive($$$"""{"type":"computer.commands","batch_seq":1,"updates":[{"op":"ready","command_id":"long","input_video_capture_ntp_ms":{{{stamp}}},"command":{"type":"computer.sleep","ms":3000}}]}""");
        }
        rig.Pump();
        Check(rig.Controller.Commands!.Executing == (command == "running"), command);
        peer.Receive("""{"type":"computer.safety.started","check_id":"one"}""");
        rig.Pump();
        peer.Receive($$"""{"type":"computer.safety.finished","check_id":"one","outcome":"{{outcome}}","explanation":"Reason: Sends the draft to Zoe Quill"}""");
        rig.Pump(() => !rig.Controller.Running);
        Check(!rig.Controller.Running && rig.Host.Endings == 1 && rig.Peers.Count == 1, $"{command} {rig.State.Connection}");
        Check(rig.Host.Status.Contains("Zoe Quill", StringComparison.Ordinal) && rig.Host.Statuses[^1].Error, rig.Host.Status);
        string? error = JsonDocument.Parse(rig.Controller.Report).RootElement.GetProperty("error").GetString();
        Check(error == stopped, error ?? "null");
    }
}

static void ServerEventErrorReconnects()
{
    using var rig = new Rig();
    var first = rig.Working();
    first.Receive("{" + new string(' ', 2_100_000) + "}");
    rig.Pump();
    Check(rig.Controller.Waiting && rig.State.Reconnect!.Attempts == 1 && rig.Host.Endings == 0, rig.State.Connection);
    rig.Advance(1000);
    Check(rig.Peers.Count == 2);

    using var control = new Rig();
    var peer = control.Working();
    peer.Receive(JsonSerializer.Serialize(new { type = "session.created", session = new { id = "s1" } }));
    control.Pump(() => control.Controller.Waiting);
    Check(control.Controller.Waiting && control.State.Reconnect!.Attempts == 1 && control.Host.Endings == 0, control.State.Connection);

    using var applied = new Rig();
    var mismatched = applied.Peers[0];
    applied.Controller.Bind("s1");
    mismatched.Started.TrySetResult();
    applied.Pump();
    mismatched.Receive(JsonSerializer.Serialize(new
    {
        type = "session.created",
        session = new
        {
            id = "s1", state_revision = 7, window_index = 0,
            history = new { id = "01234567-89ab-4def-8123-456789abcdef", number = 4, resume = true,
                            retention_days = 14, remaining_items = 0, last_item_sequence = 6 }
        }
    }));
    applied.Pump();
    Check(applied.Controller.Waiting && applied.Host.Endings == 0, applied.State.Connection);
}

static void HistoryAcrossFailedConnection()
{
    using var rig = new Rig();
    var first = rig.Working();
    first.Fail("peer gone");
    rig.Pump();
    rig.Advance(1000);
    var expected = rig.Controller.HistoryFields.ToJsonString();
    Check(expected.Contains("\"resume\":true", StringComparison.Ordinal), expected);
    rig.Peers[1].Started.TrySetException(new IOException("still gone"));
    rig.Pump();
    Check(rig.Controller.Waiting && rig.State.Reconnect!.Attempts == 2, rig.State.Connection);
    rig.Advance(2000);
    Check(rig.Peers.Count == 3);
    Check(rig.Controller.HistoryFields.ToJsonString() == expected, rig.Controller.HistoryFields.ToJsonString());
    rig.Connect(rig.Peers[2], "s3");
    rig.Frame();
    Check(rig.Controller.Running && rig.State.Working && rig.Host.Endings == 0);
}

static void HistoryClearedWhileWaiting()
{
    using var rig = new Rig();
    var first = rig.Working();
    first.Fail("peer gone");
    rig.Pump();
    Check(rig.Controller.Waiting);
    rig.Controller.ClearHistory();
    rig.Advance(1000);
    Check(rig.Peers.Count == 2 && rig.Controller.HistoryFields.Count == 0, rig.Controller.HistoryFields.ToJsonString());
    rig.Connect(rig.Peers[1], "s2");
    rig.Frame();
    Check(rig.Controller.Running && rig.Host.Endings == 0);
}

static void HistoryClearedAfterReconnect()
{
    using var rig = new Rig();
    var first = rig.Working();
    first.Fail("peer gone");
    rig.Pump();
    rig.Advance(1000);
    var second = rig.Connect(rig.Peers[1], "s2");
    rig.Frame();
    rig.Controller.ClearHistory();
    second.Fail("peer gone again");
    rig.Pump();
    Check(rig.Controller.Waiting, rig.State.Connection);
    rig.Advance(2000);
    Check(rig.Peers.Count == 3 && rig.Controller.HistoryFields.Count == 0, rig.Controller.HistoryFields.ToJsonString());
    rig.Connect(rig.Peers[2], "s3");
    rig.Frame();
    Check(rig.Controller.Running && rig.Host.Endings == 0);
}

static void MissingLoginHelper()
{
    try
    {
        ChatGPTSession.Read().GetAwaiter().GetResult();
        Check(false, "no throw");
    }
    catch (LoginFailure failure)
    {
        Check(failure.Category == LoginFailure.Authorization && failure.Message == UICore.Text("notice.loginHelperMissing"), failure.Message);
    }
    using var rig = new Rig();
    var first = rig.Working();
    first.Fail("peer gone");
    rig.Pump();
    rig.ReadLogin = ChatGPTSession.Read;
    rig.Advance(1000);
    Check(!rig.Controller.Running && rig.Host.Endings == 1, rig.State.Connection);
    Check(rig.Host.Statuses.Count(item => item.Error) == 1 && rig.State.Reconnect?.Attempts <= 1, rig.Host.Status);
    rig.Advance(60_000);
    Check(rig.Peers.Count <= 2 && rig.Host.Endings == 1);
}




static void VoiceResumes()
{
    using var rig = new Rig(voice: true);
    var first = rig.Connect();
    rig.Pump(() => first.MicrophoneEnabled);
    Check(first.MicrophoneEnabled && rig.Sounds.SequenceEqual([ApplicationCore.VoiceSound.Start]));
    first.Fail("peer gone");
    rig.Pump();
    Check(rig.State.Connection == "waiting" && rig.State.VoiceOn && !first.MicrophoneEnabled);
    Check(rig.Host.Status == "Reconnecting in 1 s…", rig.Host.Status);
    rig.Advance(1000);
    var second = rig.Connect(rig.Peers[1], "s2");
    rig.Pump(() => second.MicrophoneEnabled);
    Check(second.MicrophoneEnabled && rig.State.VoiceOn);
    Check(rig.Sounds.SequenceEqual([ApplicationCore.VoiceSound.Start]), string.Join(",", rig.Sounds));
}

static void GivesUp()
{
    using var rig = new Rig();
    var first = rig.Working();
    int[] delays = [1000, 2000, 4000];
    first.Fail("peer gone");
    rig.Pump();
    for (int attempt = 0; attempt < 3; attempt++)
    {
        Check(rig.State.Connection == "waiting" && rig.State.Reconnect!.Attempts == attempt + 1);
        rig.Advance(delays[attempt] - 1);
        Check(rig.Peers.Count == attempt + 1);
        rig.Advance(1);
        Check(rig.Peers.Count == attempt + 2);
        rig.Peers[^1].Fail("still gone");
        rig.Pump();
    }
    Check(!rig.Controller.Running && rig.Host.Endings == 1);
    Check(rig.Host.Statuses[^1].Error && rig.Host.Status.EndsWith("Connection lost", StringComparison.Ordinal), rig.Host.Status);
    Check(rig.Host.Statuses.Count(item => item.Error) == 1);
    Check(rig.Host.Restored.SequenceEqual([Rig.Task]) && rig.Host.Prompt == Rig.Task, rig.Host.Prompt);
    rig.Advance(60_000);
    Check(rig.Peers.Count == 4);
}

static void StopWhileWaiting()
{
    using var rig = new Rig();
    var first = rig.Working();
    first.Fail("peer gone");
    rig.Pump();
    Check(rig.Controller.Waiting);
    rig.Controller.StopPressed();
    rig.Pump();
    Check(!rig.Controller.Running && rig.Host.Endings == 1 && rig.State.Connection == "idle");
    rig.Advance(30_000);
    Check(rig.Peers.Count == 1);
}


static void QuitWhileWaiting()
{
    using var rig = new Rig();
    var first = rig.Working();
    first.Fail("peer gone");
    rig.Pump();
    Check(rig.Controller.Waiting && rig.Time.Pending == 1);
    rig.Controller.RequestExit(StopCause.Quit);
    Check(!rig.Controller.Running && rig.Host.Endings == 1 && rig.Host.Exited, "exit");
    Check(rig.Time.Pending == 0, "timer");
    Check(rig.Peers.All(peer => peer.Disposed), "peer");
    Check(rig.Controller.Report.Contains("\"Quit\"") && !rig.Controller.Report.Contains("\"StopButton\""), rig.Controller.Report);
    rig.Advance(30_000);
    Check(rig.Peers.Count == 1 && rig.Host.Endings == 1);
}

static void ShortcutWhileWaiting()
{
    using var rig = new Rig();
    var first = rig.Working();
    first.Fail("peer gone");
    rig.Pump();
    Check(rig.Controller.Waiting);
    rig.Controller.Interrupt(StopCause.StopShortcut);
    rig.Pump();
    Check(!rig.Controller.Running && rig.Host.Endings == 1 && !rig.Host.Exited);
    Check(rig.Controller.Report.Contains("\"StopShortcut\"") && !rig.Controller.Report.Contains("\"StopButton\""), rig.Controller.Report);
}

static void EscapeWhileWaiting()
{
    using var rig = new Rig(voice: true);
    var first = rig.Connect();
    first.Fail("peer gone");
    rig.Pump();
    Check(rig.Controller.Waiting);
    var once = UICore.Escape(rig.Controller.Live, false, 10.0, null, rig.Controller.HasInk, false);
    Check(!once.Stop);
    var twice = UICore.Escape(rig.Controller.Live, false, 10.5, once.Previous, rig.Controller.HasInk, false);
    Check(twice.Stop);
    rig.Controller.Interrupt(StopCause.StopShortcut);
    rig.Pump();
    Check(!rig.Controller.Running && rig.Host.Endings == 1);
    Check(rig.Sounds.SequenceEqual([ApplicationCore.VoiceSound.Start, ApplicationCore.VoiceSound.End]), string.Join(",", rig.Sounds));
    rig.Advance(30_000);
    Check(rig.Peers.Count == 1);
}

static void EditingHolds()
{
    using var rig = new Rig();
    var first = rig.Working();
    first.Fail("peer gone");
    rig.Pump();
    rig.Controller.SetComposerFocus(true);
    rig.Advance(1000);
    Check(rig.Peers.Count == 1 && rig.Controller.Waiting && rig.State.Reconnect!.Launcher);
    Check(rig.Host.Status == "Reconnect waiting for the launcher", rig.Host.Status);
    rig.Advance(5000);
    Check(rig.Peers.Count == 1);
    rig.Controller.SetComposerFocus(false);
    rig.Advance(100);
    Check(rig.Peers.Count == 2 && rig.State.Connection == "connecting");
}

static void MenuSurvivesConnection()
{
    using var rig = new Rig();
    var first = rig.Working();
    rig.Controller.MenuChanged(true);
    first.Fail("peer gone");
    rig.Pump();
    Check(rig.Controller.Waiting, rig.State.Connection);
    rig.Advance(1000);
    rig.Connect(rig.Peers[1], "s2");
    Check(rig.Controller.Control is { Submit: 0, Allowed: 0 });
    rig.Controller.MenuChanged(false);
    Check(rig.Controller.Control is { Submit: 1, Allowed: 1 });
    using var opened = new Rig(menu: true);
    opened.Connect();
    Check(opened.Controller.Control is { Submit: 0, Allowed: 0 });
    opened.Controller.MenuChanged(false);
    Check(opened.Controller.Control is { Submit: 1, Allowed: 1 });
}

static void MenuRefusesCommands()
{
    using var rig = new Rig();
    FakePointer.Cursor = new Point(100, 100);
    rig.Controller.UseHeldInput(Desktop.HeldInput.Recording(_ => { }));
    var peer = rig.Working();
    int batch = 0;
    string Move(int x, long frame)
    {
        string id = "move" + ++batch;
        peer.Receive(JsonSerializer.Serialize(new
        {
            type = "computer.commands", batch_seq = batch,
            updates = new[] { new { op = "ready", command_id = id, input_video_capture_ntp_ms = frame,
                command = new { type = "computer.move", x = new { absolute = x }, y = new { absolute = 200 } } } }
        }));
        JsonElement Receipt() => peer.Messages("computer.command.results").SelectMany(message => message.GetProperty("results").EnumerateArray())
            .FirstOrDefault(item => item.GetProperty("command_id").GetString() == id);
        rig.Pump(() => Receipt().ValueKind == JsonValueKind.Object);
        return Receipt().GetProperty("status").GetString() + (Receipt().TryGetProperty("code", out var code) ? " " + code : "");
    }
    long before = rig.Controller.ShowFrame();
    rig.Controller.MenuChanged(true);
    Check(rig.Controller.Control is { Submit: 0, Allowed: 0, Focused: 0 });
    string refused = Move(300, before);
    Check(refused == "skipped stale_context" && FakePointer.Cursor == new Point(100, 100), refused);
    rig.Controller.MenuChanged(false);
    string moved = Move(300, rig.Controller.ShowFrame());
    Check(moved == "succeeded" && FakePointer.Cursor == new Point(300, 200), moved);
}

static void ForbiddenEnds()
{
    using var rig = new Rig();
    var first = rig.Connect();
    rig.Frame();
    first.Receive("""{"type":"error","error":{"type":"invalid_request_error","code":"forbidden","message":"Not allowed"}}""");
    rig.Pump();
    Check(!rig.Controller.Running && rig.Host.Endings == 1);
    int statuses = rig.Host.Statuses.Count;
    first.Fail("channel closed");
    rig.Pump();
    rig.Advance(30_000);
    Check(rig.Peers.Count == 1 && rig.Host.Statuses.Count == statuses && rig.Host.Endings == 1);
}

static void ProbeVoiceFailure()
{
    var loop = new Loop();
    SynchronizationContext.SetSynchronizationContext(loop);
    var host = new FakeHost(loop);
    var controller = new SessionController(["--realtime"], null, true, new RunSettings([]), host);
    controller.ProbeVoiceFailure();
    loop.Pump();
    Check(host.Status.EndsWith("This account doesn’t have Skydive access", StringComparison.Ordinal) && !controller.Running, host.Status);
    SynchronizationContext.SetSynchronizationContext(null);
}

static void LocalThenChannelClose()
{
    using var rig = new Rig(stream: (_, _) => Task.FromException(new UnauthorizedAccessException("Capture denied")));
    var first = rig.Connect();
    rig.Pump(() => !rig.Controller.Running);
    Check(!rig.Controller.Running && rig.Host.Endings == 1);
    var errors = rig.Host.Statuses.Where(item => item.Error).ToArray();
    Check(errors.Length == 1 && errors[0].Text.EndsWith("Capture denied", StringComparison.Ordinal), string.Join(" | ", errors));
    first.Fail("channel closed");
    rig.Pump();
    rig.Advance(30_000);
    Check(rig.Peers.Count == 1 && rig.Host.Statuses.Count(item => item.Error) == 1 && rig.Host.Endings == 1);
}

static void RecoverableLocalThenChannelClose()
{
    int streams = 0;
    using var rig = new Rig(stream: (_, token) => ++streams == 1
        ? Task.FromException(new IOException("Capture device lost")) : Task.Delay(Timeout.Infinite, token));
    var first = rig.Connect();
    rig.Pump(() => rig.Controller.Waiting);
    Check(rig.Controller.Waiting && rig.State.Reconnect!.Attempts == 1);
    first.Fail("channel closed");
    rig.Pump();
    Check(rig.Controller.Waiting && rig.State.Reconnect!.Attempts == 1);
    rig.Advance(1000);
    Check(rig.Peers.Count == 2 && rig.Host.Endings == 0);
}

static void HeldMouseReleased()
{
    using var rig = new Rig();
    var sent = new List<Desktop.Sent>();
    var held = Desktop.HeldInput.Recording(sent.Add);
    rig.Controller.UseHeldInput(held);
    var first = rig.Working();
    held.Apply(JsonSerializer.SerializeToElement(new { type = "drag", button = "left" }));
    Check(held.Active && sent.Count == 1);
    first.Fail("peer gone");
    rig.Pump();
    Check(!held.Active && sent.Count == 2 && !sent[1].Keyboard && sent[1].Flags == 4, string.Join(",", sent));
    Check(rig.Controller.Waiting);
}

static void SuccessResetsTheCount()
{
    using var rig = new Rig();
    FakePointer.Cursor = new Point(100, 100);
    rig.Controller.UseHeldInput(Desktop.HeldInput.Recording(_ => { }));
    var peer = rig.Working();
    foreach (var (type, expected, attempts) in new[] { ("computer.unknown", "failed", 1), ("computer.unknown", "failed", 2), ("computer.move", "succeeded", 1) })
    {
        peer.Receive(JsonSerializer.Serialize(new
        {
            type = "computer.commands", batch_seq = 1,
            updates = new[] { new { op = "ready", command_id = "one", input_video_capture_ntp_ms = rig.Controller.ShowFrame(),
                command = new { type, x = new { absolute = 300 }, y = new { absolute = 200 } } } }
        }));
        string? Status() => peer.Messages("computer.command.results").SelectMany(message => message.GetProperty("results").EnumerateArray())
            .Select(item => item.GetProperty("status").GetString()).FirstOrDefault();
        rig.Pump(() => Status() != null);
        Check(Status() == expected, $"{type} {Status()}");
        peer.Fail("peer gone");
        rig.Pump(() => rig.Controller.Waiting);
        Check(rig.State.Reconnect!.Attempts == attempts, $"{type} attempt {rig.State.Reconnect!.Attempts}");
        rig.Advance(attempts * 1000);
        peer = rig.Connect(rig.Peers[^1], $"s{rig.Peers.Count}");
    }
}

static void PointerSettles()
{
    using var rig = new Rig();
    var sent = new List<Desktop.Sent>();
    FakePointer.Cursor = new Point(100, 100);
    rig.Controller.UseHeldInput(Desktop.HeldInput.Recording(record =>
    {
        sent.Add(record);
        if (sent.Count == 3) FakePointer.Cursor = new Point(200, 200);
        if (sent.Count == 12) FakePointer.Cursor = new Point(240, 240);
    }));
    var peer = rig.Working();
    rig.Controller.Commands!.FrameClock = rig.Time;
    rig.Loop.AfterWork = rig.Controller.ShowRequestedFrame;
    int batch = 0;
    void Send(long stamp, params (string Id, object Command)[] commands) => peer.Receive(JsonSerializer.Serialize(new
    {
        type = "computer.commands", batch_seq = ++batch,
        updates = commands.Select(item => new { op = "ready", command_id = item.Id, input_video_capture_ntp_ms = stamp, command = item.Command })
    }));
    string Outcome(string id)
    {
        for (int turn = 0; turn < 100; turn++)
        {
            rig.Pump();
            var receipt = peer.Messages("computer.command.results").SelectMany(message => message.GetProperty("results").EnumerateArray())
                .FirstOrDefault(item => item.GetProperty("command_id").GetString() == id);
            if (receipt.ValueKind == JsonValueKind.Object)
                return receipt.GetProperty("status").GetString() + (receipt.TryGetProperty("code", out var code) ? " " + code : "");
        }
        return "missing";
    }
    int Moves() => rig.Controller.Report.Split("pointerInterruption").Length - 1;

    Send(rig.Controller.ShowFrame(), ("typed", new { type = "computer.text", text = "sample" }));
    Check(Outcome("typed") == "succeeded" && sent.Count == 12, Outcome("typed"));
    int during = Moves();
    Check(during > 0);
    rig.Controller.CheckState();
    int settled = Moves();
    Check(settled == during + 1, $"{during} {settled}");
    long fresh = rig.Controller.ShowFrame();
    for (int turn = 0; turn < 5; turn++)
    {
        Thread.Sleep(2);
        rig.Controller.CheckState();
    }
    Send(fresh, ("moved", new { type = "computer.move", x = new { absolute = 300 }, y = new { absolute = 200 } }),
        ("clicked", new { type = "computer.click" }));
    string moved = Outcome("moved"), clicked = Outcome("clicked");
    Check(moved == "succeeded" && clicked == "succeeded", $"moved {moved}, clicked {clicked}, moves {settled} {Moves()}");
    Check(Moves() == settled && sent.Skip(12).Select(item => item.Flags).SequenceEqual([2u, 4u]), $"{settled} {Moves()}");
    Check(rig.Controller.Running && FakePointer.Cursor == new Point(300, 200), FakePointer.Cursor.ToString());
}

static void LateCallbacks()
{
    using var rig = new Rig();
    var first = rig.Working();
    first.Fail("peer gone");
    rig.Pump();
    first.Receive(Rig.Batch);
    first.Fail("peer gone again");
    first.Receive("""{"type":"session.closed","reason":"server_closed"}""");
    rig.Pump();
    Check(rig.Controller.Waiting && rig.State.Reconnect!.Attempts == 1 && rig.State.Generation == 1);
    rig.Advance(1000);
    var second = rig.Connect(rig.Peers[1], "s2");
    int sent = second.Sent.Count;
    first.Receive(Rig.Batch);
    first.Receive("""{"type":"error","error":{"code":"forbidden","message":"old"}}""");
    first.Fail("old peer failed late");
    rig.Pump();
    Check(rig.State.Connection == "ready" && rig.State.Generation == 2 && rig.State.Execution == "idle");
    Check(second.Sent.Count == sent && rig.Controller.Running && rig.Host.Endings == 0);
    Check(!second.Sent.Any(text => text.Contains("old-command", StringComparison.Ordinal)));
}

static void IceRecovers()
{
    using var rig = new Rig();
    var first = rig.Working();
    first.Ice(false);
    rig.Pump();
    Check(rig.Host.Status == "Reconnecting…" && rig.Controller.IceDisconnected, rig.Host.Status);
    Check(rig.Controller.Running && rig.State.Connection == "ready" && rig.State.Reconnect?.Attempts is null or 0, rig.State.Connection);
    rig.Advance(4000);
    Check(rig.Peers.Count == 1 && rig.Host.Status == "Reconnecting…");
    first.Ice(true);
    rig.Pump();
    Check(rig.Host.Status == Rig.Sharing && !rig.Controller.IceDisconnected, rig.Host.Status);
    rig.Advance(30_000);
    Check(rig.Peers.Count == 1 && rig.Controller.Running && rig.Host.Endings == 0 && rig.State.Working);
}

static void SlowConnection()
{
    using var rig = new Rig();
    var first = rig.Working();
    bool Noticed() => rig.Host.Notices.Any(notice =>
        notice is { Key: ComposerBar.Source.Latency, Value.Issue: ComposerBar.Issue.SlowConnection });
    first.Slow(true);
    Check(!Noticed());
    rig.Pump();
    Check(Noticed() && rig.Controller.Running && !rig.Controller.Waiting && rig.Host.Status == Rig.Sharing, rig.Host.Status);
    first.Slow(false);
    rig.Pump();
    Check(!Noticed());
    first.Slow(true);
    first.Fail("peer disconnected");
    rig.Pump();
    Check(rig.Controller.Waiting && !Noticed());
    rig.Advance(1000);
    Check(rig.Peers.Count == 2);
    first.Slow(true);
    rig.Pump();
    Check(!Noticed());
    var second = rig.Connect(rig.Peers[1], "s2");
    second.Slow(true);
    rig.Pump();
    Check(Noticed());
}

static void IceFailsThenReconnects()
{
    using var rig = new Rig();
    var first = rig.Working();
    first.Ice(false);
    rig.Pump();
    Check(rig.Host.Status == "Reconnecting…");
    rig.Advance(15_000);
    first.Fail("peer disconnected");
    rig.Pump();
    Check(rig.Controller.Waiting && rig.State.Reconnect!.Attempts == 1, rig.State.Connection);
    Check(rig.Host.Status == "Reconnecting in 1 s…", rig.Host.Status);
    rig.Advance(1000);
    var second = rig.Connect(rig.Peers[1], "s2");
    rig.Frame();
    Check(rig.State.Connection == "ready" && !rig.Controller.IceDisconnected && rig.Controller.ReconnectStatus == null);
    int statuses = rig.Host.Statuses.Count;
    first.Ice(false);
    first.Ice(true);
    rig.Pump();
    Check(rig.Host.Statuses.Count == statuses && rig.Controller.ReconnectStatus == null, rig.Host.Status);
    second.Ice(false);
    rig.Pump();
    Check(rig.Host.Status == "Reconnecting…" && rig.Controller.Running && rig.Peers.Count == 2);
}

static void AccountChanged()
{
    using var rig = new Rig();
    var first = rig.Working();
    first.Fail("peer gone");
    rig.Pump();
    rig.Account = "acct-2";
    rig.Advance(1000);
    Check(!rig.Controller.Running && rig.Host.Endings == 1);
    Check(rig.Peers.Count == 2 && rig.Peers[1].Disposed && !rig.Peers[1].Started.Task.IsCompleted);
    Check(rig.Host.Prompt == "" && rig.Host.Restored.Count == 0, rig.Host.Prompt);
    Check(rig.Host.Statuses.Last(item => item.Error).Text.EndsWith("Couldn’t connect to Skydive", StringComparison.Ordinal), rig.Host.Status);
}

static void TaskStoreProbe()
{
    if (!OperatingSystem.IsWindows())
        System.Runtime.Loader.AssemblyLoadContext.Default.ResolvingUnmanagedDll += (_, name) => name == "winsqlite3.dll"
            ? System.Runtime.InteropServices.NativeLibrary.Load("/usr/lib/libsqlite3.dylib") : 0;
    static byte[] Transform(byte[] bytes, string _, bool protect) => protect ? [1, .. bytes]
        : bytes[0] == 1 ? bytes[1..] : throw new LedgerStorageException("keyDamaged");
    var host = new FakeHost(new Loop());
    SessionController.ProbeTaskStore(host, () => host.Status,
        directory => new LedgerKeyStore(directory, OperatingSystem.IsWindows() ? null : Transform));
}

static void DisplayFollowsPointer()
{
    using var displays = new Displays(2);
    using var rig = new Rig(real: true);
    rig.Connect();
    displays.Poll(rig, () => displays.Pushed.Count > 0);
    Check(displays.Runs.SequenceEqual([0]) && rig.Controller.HasFrame, string.Join(",", displays.Runs));
    DisplaySelection.Pointer = 1;
    displays.Poll(rig, () => displays.Pushed.Contains(1) && !displays.Switching(rig));
    Check(displays.Runs.SequenceEqual([0, 1]) && DisplaySelection.Shown == 1, string.Join(",", displays.Runs));
    Check(rig.Controller.Running && rig.Host.Endings == 0 && rig.Peers.Count == 1);
}

static void CeilingFollowsDisplay()
{
    DisplaySelection.RefreshRate = 144;
    try
    {
        foreach (var (rate, expected) in new[] { ("fixed", 1_228_800L), ("display", 2_949_120L) })
        {
            var settings = new RunSettings([]);
            settings.Set("frameRate", rate);
            using var displays = new Displays(1);
            using var rig = new Rig(real: true, settings: settings);
            rig.Connect();
            displays.Poll(rig, () => displays.Pushed.Count > 0);
            Check(rig.Peers[0].Maximum == expected, $"{rate} {rig.Peers[0].Maximum}");
        }
    }
    finally { DisplaySelection.RefreshRate = 60; }
}

static void ReturnedPointerKeepsDisplay()
{
    using var displays = new Displays(2);
    using var rig = new Rig(real: true);
    var user = FakePointer.Cursor = new Point(100, 100);
    rig.Controller.UseHeldInput(Desktop.HeldInput.Recording(_ => { }));
    var peer = rig.Connect();
    displays.Poll(rig, () => displays.Pushed.Count > 0);
    rig.Accept(peer, peer.Messages("input.text.append").Single());
    var selecting = rig.Controller.SwitchDisplay(1, default);
    displays.Poll(rig, () => selecting.IsCompleted && !displays.Switching(rig));
    Check(selecting.IsCompletedSuccessfully && DisplaySelection.Shown == 1, string.Join(",", displays.Runs));
    peer.Receive(JsonSerializer.Serialize(new
    {
        type = "computer.commands", batch_seq = 1,
        updates = new[] { new { op = "ready", command_id = "moved", input_video_capture_ntp_ms = rig.Controller.ShowFrame(),
            command = new { type = "computer.move", x = new { absolute = 300 }, y = new { absolute = 200 } } } }
    }));
    rig.Pump(() => peer.Messages("computer.command.results").Any());
    Check(FakePointer.Cursor == new Point(300, 200), peer.Messages("computer.command.results").First().GetRawText());
    DisplaySelection.Pointer = 1;
    displays.Poll(rig, () => false, 200);
    rig.Host.Ticks[350]();
    Check(FakePointer.Cursor == user, FakePointer.Cursor.ToString());
    DisplaySelection.Pointer = 0;
    displays.Poll(rig, () => false, 200);
    Check(DisplaySelection.Shown == 1 && displays.Runs.SequenceEqual([0, 1]), string.Join(",", displays.Runs));
    DisplaySelection.Pointer = 1;
    displays.Poll(rig, () => false, 100);
    DisplaySelection.Pointer = 0;
    displays.Poll(rig, () => DisplaySelection.Shown == 0);
    Check(DisplaySelection.Shown == 0 && rig.Controller.Running, string.Join(",", displays.Runs));
}

static void MicrophoneFailureByTask()
{
    var failure = new MicrophoneFailure(new IOException("no microphone"));
    using (var voice = new Rig(voice: true))
    {
        voice.Connect().Fail(failure);
        voice.Pump(() => !voice.Controller.Running);
        voice.Advance(30_000);
        Check(!voice.Controller.Running && voice.Peers.Count == 1 && voice.Host.Endings == 1, voice.State.Connection);
    }
    using var typed = new Rig();
    typed.Working().Fail(failure);
    typed.Pump(() => typed.Controller.Waiting);
    Check(typed.Controller.Waiting, typed.State.Connection);
}

static void FailedSwitchKeepsSession()
{
    using var displays = new Displays(2);
    using var rig = new Rig(real: true);
    rig.Connect();
    displays.Poll(rig, () => displays.Pushed.Count > 0);
    displays.Broken = 1;
    DisplaySelection.Pointer = 1;
    string notice = UICore.Text("notice.displaySwitchFailed");
    displays.Poll(rig, () => rig.Host.Status == notice && DisplaySelection.Shown == 0 && displays.Active);
    Check(displays.Runs.SequenceEqual([0, 1, 0, 1, 0, 1, 0]), string.Join(",", displays.Runs));
    Check(rig.Host.Status == notice && rig.Controller.Running && rig.Peers.Count == 1, rig.Host.Status);
    displays.Broken = null;
    DisplaySelection.Pointer = 0;
    displays.Poll(rig, () => false, 200);
    DisplaySelection.Pointer = 1;
    displays.Poll(rig, () => DisplaySelection.Shown == 1 && displays.Pushed[^1] == 1);
    Check(DisplaySelection.Shown == 1 && rig.Controller.Running && rig.Host.Endings == 0);
}

static void ChangedDisplayEndsSession()
{
    using var displays = new Displays(1);
    using var rig = new Rig(real: true);
    rig.Connect();
    displays.Poll(rig, () => displays.Pushed.Count > 0);
    rig.Controller.CheckState();
    Check(rig.Controller.Running && rig.Host.Endings == 0);
    DisplaySelection.Changed = true;
    rig.Controller.CheckState();
    rig.Pump(() => !rig.Controller.Running);
    rig.Pump();
    Check(!rig.Controller.Running && !rig.Controller.Waiting && rig.Host.Endings == 1, rig.State.Connection);
    Check(rig.Host.Status == UICore.Text("notice.screenChanged") && rig.Peers[0].Disposed, rig.Host.Status);
    rig.Advance(5000);
    Check(rig.Peers.Count == 1 && !rig.Controller.Running);
}

static void RecordingIsOff()
{
    using var rig = new Rig();
    var peer = rig.Connect();
    rig.Controller.StopPressed();
    rig.Pump(() => rig.Host.Endings == 1);
    Check(peer.Records.Count == 0 && peer.Tails.Count == 0 && rig.Host.Endings == 1);
}

static RunSettings Recorded(double trailing)
{
    var settings = new RunSettings([]);
    settings.Set("saveVideo", true);
    settings.Set("recordingTrailing", trailing);
    return settings;
}

static void InFolder(Action<string> run)
{
    string folder = Path.Combine(Path.GetTempPath(), "skydive-recording-" + Guid.NewGuid());
    SessionRecording.DefaultFolder = folder;
    try { run(folder); }
    finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
}

static void RecordingKeepsTail() => InFolder(folder =>
{
    using var displays = new Displays(1);
    using var rig = new Rig(real: true, settings: Recorded(0.6));
    var peer = rig.Connect();
    displays.Poll(rig, () => displays.Pushed.Count > 0);
    Check(Directory.Exists(folder) && peer.Records.Count == 1, "record");
    var opening = peer.Records[0]["opening"]!;
    Check(peer.Records[0]["path"]!.GetValue<string>().StartsWith(folder, StringComparison.Ordinal) &&
        Locked(rig, true) && opening["user_prompt"]!.GetValue<string>() == Rig.Task && peer.Records[0]["microphone"]!.GetValue<bool>(), "command");
    rig.Controller.StopPressed();
    int before = Volatile.Read(ref peer.Pushes);
    var watch = System.Diagnostics.Stopwatch.StartNew();
    Check(peer.Tails.SequenceEqual([0.6]) && rig.Host.Endings == 0 && !peer.Disposed && Locked(rig, true), "tail");
    displays.Poll(rig, () => rig.Host.Endings == 1);
    Check(watch.Elapsed.TotalSeconds >= 0.5 && Volatile.Read(ref peer.Pushes) > before && peer.Disposed && !rig.Controller.Running,
        $"{watch.Elapsed} {before} {peer.Pushes}");
    Check(Locked(rig, false), "unlocked");
});

static bool Locked(Rig rig, bool expected)
{
    var settings = rig.Controller.Settings;
    bool refused = false;
    try { settings.Set("recordingRotation", settings.Number("recordingRotation") + 1); }
    catch (SettingsCore.Failure failure) { refused = failure.Code == "locked"; }
    return refused == expected && settings.Rows.Count(row => row.Locked != null) == (expected ? 6 : 0);
}

static FakePeer Recording(Rig rig)
{
    var peer = rig.Connect();
    rig.Pump(() => peer.Records.Count == 1);
    return peer;
}

static void QuitEndsRecording() => InFolder(folder =>
{
    foreach (var cause in new[] { StopCause.Quit, StopCause.WindowClose })
    {
        using var rig = new Rig(settings: Recorded(60));
        var peer = Recording(rig);
        rig.Controller.RequestExit(cause);
        rig.Pump(() => rig.Host.Endings == 1);
        Check(peer.Records.Count == 1 && peer.Tails.Count == 0 && rig.Host.Exited && peer.Disposed,
            $"{cause}: {peer.Records.Count} records, {peer.Tails.Count} tails, exited {rig.Host.Exited}, disposed {peer.Disposed}");
    }
});

static void QuitDuringTailEndsRecording() => InFolder(folder =>
{
    using var rig = new Rig(settings: Recorded(60));
    var peer = Recording(rig);
    rig.Controller.StopPressed();
    rig.Pump();
    Check(peer.Tails.SequenceEqual([60.0]) && rig.Host.Endings == 0 && !peer.Disposed, "tail");
    var watch = System.Diagnostics.Stopwatch.StartNew();
    rig.Controller.RequestExit(StopCause.WindowClose);
    rig.Pump(() => rig.Host.Endings == 1);
    Check(watch.Elapsed.TotalSeconds < 10 && rig.Host.Exited && peer.Disposed, watch.Elapsed.ToString());
});

static void ServerEndStopsRecording() => InFolder(folder =>
{
    foreach (string message in new[] { """{"type":"error","error":{"code":"forbidden","message":"Denied"}}""",
        """{"type":"session.closed","reason":"client_closed"}""" })
    {
        using var rig = new Rig(settings: Recorded(60));
        var peer = Recording(rig);
        peer.Receive(message);
        rig.Pump(() => rig.Host.Endings == 1);
        Check(peer.Records.Count == 1 && peer.Tails.Count == 0 && rig.Host.Endings == 1 && peer.Disposed && Locked(rig, false), message);
    }
});

static void TypingRecordingHasNoPicture() => InFolder(folder =>
{
    using var displays = new Displays(1);
    using var rig = new Rig(real: true, settings: Recorded(0.4));
    var peer = rig.Connect();
    displays.Poll(rig, () => displays.Pushed.Count > 0);
    rig.Controller.SetComposerFocus(true);
    rig.Controller.StopPressed();
    int before = Volatile.Read(ref peer.Pushes);
    displays.Poll(rig, () => rig.Host.Endings == 1);
    Check(peer.Tails.SequenceEqual([0.4]) && Volatile.Read(ref peer.Pushes) == before, $"{before} {peer.Pushes}");
});

static void FailedRecordingKeepsSession() => InFolder(folder =>
{
    using var rig = new Rig(settings: Recorded(5));
    var peer = Recording(rig);
    peer.FailRecording();
    rig.Pump();
    Check(rig.Host.Status == UICore.Text("notice.recordingFailed") && rig.Controller.Running, rig.Host.Status);
    peer.FailRecording("space");
    rig.Pump();
    Check(rig.Host.Status == UICore.Text("notice.recordingSpace") && rig.Controller.Running, rig.Host.Status);
    rig.Controller.StopPressed();
    rig.Pump(() => rig.Host.Endings == 1);
    Check(peer.Tails.Count == 0 && rig.Host.Endings == 1);
});

static void SignedOut()
{
    using var rig = new Rig();
    var first = rig.Working();
    first.Fail("peer gone");
    rig.Pump();
    rig.ReadLogin = _ => Task.FromException<ChatGPTSession>(
        new LoginFailure(LoginFailure.Authorization, "signed out", new SettingsCore.Failure("signedOut", "signed out")));
    rig.Advance(1000);
    Check(!rig.Controller.Running && rig.Host.Endings == 1, rig.State.Connection);
    rig.Advance(60_000);
    Check(rig.Peers.Count == 2 && rig.Peers[1].Disposed && !rig.Peers[1].Started.Task.IsCompleted && rig.Host.Endings == 1);
}

static void SettingsChanged()
{
    using var rig = new Rig();
    rig.Controller.Settings.Set("customInstructions", "first");
    string Offer() => rig.Controller.OfferRequest("v=0").ToJsonString();
    Check(Offer().Contains("first") && Offer().Contains("xhigh"), Offer());
    var first = rig.Working();
    first.Fail("peer gone");
    rig.Pump();
    Check(rig.Controller.Waiting && rig.Controller.Live && Locked(rig, true), rig.State.Connection);
    rig.Controller.Settings.Set("customInstructions", "second");
    rig.Controller.Settings.Set("saveFolder", @"D:\SkydiveWork");
    rig.Controller.Settings.Set("reasoning", "low");
    rig.Advance(1000);
    Check(rig.Peers.Count == 2 && Offer().Contains("second") && Offer().Contains("SkydiveWork") && !Offer().Contains("first") &&
        Offer().Contains("low") && !Offer().Contains("xhigh"), Offer());
    rig.Connect(rig.Peers[1], "s2");
    rig.Frame();
    Check(rig.Controller.Running, rig.State.Connection);
}

static void PromptHistoryWaitsForTheFirstRequest()
{
    var before = SessionController.Prompts;
    using var prompts = new PromptHistory();
    try
    {
        SessionController.Prompts = prompts;
        prompts.Record("newest");
        using var rig = new Rig();
        string? Up() => rig.Controller.RecallPrompt(up: true, "draft", firstLine: true);
        Check(Up() == null, "a connecting first request lets the history through");
        rig.Peers[0].Started.TrySetException(new IOException("offline"));
        rig.Pump();
        Check(rig.Controller.Waiting && Up() == null, "an unsent first request lets the history through while it waits");
        rig.Advance(1000);
        var peer = rig.Connect(rig.Peers[1], "s2");
        Check(Up() == null, "a first request waiting for its frame lets the history through");
        rig.Frame();
        rig.Accept(peer, peer.Messages("input.text.append").Single());
        Check(Up() == Rig.Task, $"a sent request blocks the history: {Up()}");
        peer.Fail("peer gone");
        rig.Pump();
        Check(rig.Controller.Waiting && Up() == Rig.Task, $"a lost connection blocks the history: {Up()}");
        rig.Advance(2000);
        Check(rig.Peers.Count == 3 && !rig.Controller.CanSubmit && Up() == Rig.Task, $"a reconnection blocks the history: {Up()}");
        rig.Controller.StopPressed();
        rig.Pump();
        Check(!rig.Controller.Running && Up() == Rig.Task, $"an ended session blocks the history: {Up()}");
    }
    finally { SessionController.Prompts = before; }
}

static void PromptHistoryFollowsStore()
{
    var folder = Directory.CreateTempSubdirectory("prompt-history-").FullName;
    var store = Path.Combine(folder, "launcher-history");
    var before = SessionController.Prompts;
    try
    {
        using (var other = new PromptHistory(store))
        using (var prompts = new PromptHistory(store))
        using (var rig = new Rig())
        {
            SessionController.Prompts = prompts;
            other.Enable(false, "");
            rig.Working();
            Check(!rig.Controller.Settings.RememberPrompts && !File.ReadAllText(store).Contains(Rig.Task), File.ReadAllText(store));
            Check(!rig.Host.Statuses.Any(item => item.Error), rig.Host.Status);
        }
        var saved = """{"remember":true,"prompts":["kept"]}""";
        File.WriteAllText(store, saved);
        using (var busy = new FileStream(store, FileMode.Open, FileAccess.Read, FileShare.None))
        using (var prompts = new PromptHistory(store))
        using (var rig = new Rig())
        {
            SessionController.Prompts = prompts;
            rig.Working();
            Check(!rig.Controller.Settings.RememberPrompts && rig.Host.Statuses.Any(item => item.Error), rig.Host.Status);
            busy.Dispose();
            Check(File.ReadAllText(store) == saved, File.ReadAllText(store));
            rig.Controller.ClearHistory();
            Check(rig.Controller.Settings.RememberPrompts, "The switch did not return with the store");
        }
    }
    finally
    {
        SessionController.Prompts = before;
        Directory.Delete(folder, true);
    }
}

sealed class Displays : IDisposable
{
    static readonly byte[] Picture = [0, 0, 0, 1, 0x67, 1, 0, 0, 0, 1, 0x68, 1, 0, 0, 0, 1, 0x65, 0x88];
    internal readonly List<int> Runs = [], Pushed = [];
    internal int? Broken;
    internal volatile bool Active;

    internal Displays(int count)
    {
        (DisplaySelection.Count, DisplaySelection.Pointer, DisplaySelection.Shown) = (count, 0, 0);
        NativeVideo.Feed = Run;
    }

    async Task Run(Func<byte[], long, byte[]?, bool> push, CancellationToken token)
    {
        int shown = DisplaySelection.Shown;
        Runs.Add(shown);
        if (shown == Broken) throw new IOException("Synthetic display refused");
        Active = true;
        try
        {
            while (true)
            {
                if (push(Picture, System.Diagnostics.Stopwatch.GetTimestamp(), null)) lock (Pushed) Pushed.Add(shown);
                await Task.Delay(100, token);
            }
        }
        finally { Active = false; }
    }

    internal bool Switching(Rig rig) => rig.Controller.Control.Switching != 0;

    internal void Poll(Rig rig, Func<bool> done, int milliseconds = 8000)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!done() && watch.ElapsedMilliseconds < milliseconds)
        {
            if (rig.Host.Ticks.TryGetValue(60, out var tick)) tick();
            rig.Pump();
        }
    }

    public void Dispose()
    {
        (DisplaySelection.Count, DisplaySelection.Pointer, DisplaySelection.Shown, DisplaySelection.Changed) = (1, null, 0, false);
        NativeVideo.Feed = null;
    }
}

sealed class Rig : IDisposable
{
    internal const string Task = "Open the notes";
    internal const string Batch = """{"type":"computer.commands","batch_seq":1,"updates":[{"op":"ready","command_id":"old-command","input_video_capture_ntp_ms":1,"command":{"type":"computer.wait"}}]}""";
    readonly SynchronizationContext? previous = SynchronizationContext.Current;
    internal readonly Loop Loop = new();
    internal readonly FakeTime Time = new();
    internal readonly FakeHost Host;
    internal readonly List<FakePeer> Peers = [];
    internal readonly List<ApplicationCore.VoiceSound> Sounds = [];
    internal readonly SessionController Controller;
    internal string Account;
    internal const string Sharing = "Sharing";
    internal Func<CancellationToken, Task<ChatGPTSession>>? ReadLogin;
    internal ApplicationCore.Snapshot State => Controller.State;

    internal Rig(bool voice = false, Func<IRealtimePeer, CancellationToken, Task>? stream = null, UsageService? usage = null,
        Action<FakeTime>? prepare = null, Func<string>? renewed = null, bool real = false,
        TaskLedger.Location? tasks = null, RealtimeHistory.Continuation? previous = null, string? approval = null, string account = "acct-1", string task = Task,
        RunSettings? settings = null, bool menu = false, Action<SessionController, FakeHost>? idle = null,
        Func<SessionController, FakeTime, IRealtimePeer, Task<ConnectionReservation.Prepared>>? reservation = null, bool begin = true,
        bool remember = true)
    {
        Account = account;
        prepare?.Invoke(Time);
        usage ??= new UsageService { Token = "token" };
        usage.Monitor = new UsageMonitor
        {
            Time = Time, Request = (request, _) => usage.Answer(request),
            ReadCredentials = _ => System.Threading.Tasks.Task.FromResult(Login("acct", renewed?.Invoke() ?? usage.Token))
        };
        settings ??= new RunSettings([]);
        if (tasks != null) settings.Set("rememberTasks", remember);
        SynchronizationContext.SetSynchronizationContext(Loop);
        Host = new FakeHost(Loop);
        Host.Sharing = () => Controller!.Stopping ? null : Controller.ReconnectStatus ?? Sharing;
        Controller = new SessionController(["--realtime"], previous, false, settings, Host)
        {
            TaskLocation = tasks,
            Time = Time,
            Jitter = () => 0,
            ReadLogin = token => ReadLogin?.Invoke(token) ?? System.Threading.Tasks.Task.FromResult(Login(Account, usage.Token)),
            Usage = usage.Monitor,
            CursorPosition = () => FakePointer.Cursor,
            CreatePeer = _ =>
            {
                var peer = new FakePeer(Peers.Count);
                Peers.Add(peer);
                return peer;
            },
            ReservationEnabled = reservation != null,
            PrepareReservation = reservation == null ? null : (controller, peer) => reservation(controller, Time, peer),
            StreamVideo = real ? null : stream ?? ((_, token) => System.Threading.Tasks.Task.Delay(Timeout.Infinite, token))
        };
        Controller.UseSound(Sounds.Add);
        idle?.Invoke(Controller, Host);
        Pump();
        if (!begin) return;
        if (approval != null) Host.Prompt = "Half a thought";
        else if (!voice) Host.Prompt = Host.Bar.Sent(task, task);
        if (menu) Controller.MenuChanged(true);
        Controller.Begin(voice, voice ? "" : approval ?? task, approval != null);
        Pump();
    }

    static bool sqlite;

    internal static void UseSystemSqlite()
    {
        if (sqlite || OperatingSystem.IsWindows()) return;
        sqlite = true;
        System.Runtime.Loader.AssemblyLoadContext.Default.ResolvingUnmanagedDll += (_, name) => name == "winsqlite3.dll"
            ? System.Runtime.InteropServices.NativeLibrary.Load(OperatingSystem.IsMacOS() ? "/usr/lib/libsqlite3.dylib" : "libsqlite3.so.0")
            : IntPtr.Zero;
    }

    internal static ChatGPTSession Login(string account, string token) => (ChatGPTSession)Activator.CreateInstance(typeof(ChatGPTSession),
        BindingFlags.Instance | BindingFlags.NonPublic, null, [token, account], null)!;

    internal void Pump(Func<bool>? until = null) => Loop.Pump(until);
    internal void Advance(int milliseconds) => Time.Advance(TimeSpan.FromMilliseconds(milliseconds), Loop);

    internal FakePeer Connect(FakePeer? peer = null, string session = "s1")
    {
        peer ??= Peers[0];
        bool resume = Controller.HistoryFields["history"]?["resume"]?.GetValue<bool>() == true;
        Controller.Bind(session);
        peer.Started.TrySetResult();
        Pump();
        peer.Receive(JsonSerializer.Serialize(new
        {
            type = "session.created",
            session = new
            {
                id = session, state_revision = 7, window_index = 0,
                history = new { id = "01234567-89ab-4def-8123-456789abcdef", number = 4, resume,
                                retention_days = 14, remaining_items = 0, last_item_sequence = 6 }
            }
        }));
        Pump();
        return peer;
    }

    internal void Frame()
    {
        Controller.DeliverFrame();
        Pump();
    }

    internal FakePeer Working()
    {
        var peer = Connect();
        Frame();
        Accept(peer, peer.Messages("input.text.append").Single());
        return peer;
    }

    internal void Accept(FakePeer peer, JsonElement text)
    {
        peer.Receive($$"""{"type":"input.accepted","delivery":"inference_transport","client_event_id":"{{text.GetProperty("event_id").GetString()}}","submission_id":"{{text.GetProperty("submission_id").GetString()}}"}""");
        Pump();
    }

    public void Dispose()
    {
        if (Controller.Running) Controller.Interrupt(StopCause.Quit);
        Pump();
        Controller.Dispose();
        SynchronizationContext.SetSynchronizationContext(previous);
    }
}
