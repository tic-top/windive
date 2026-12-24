using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

sealed class UsageService
{
    internal readonly Queue<(int Status, string Body)?> Replies = new();
    internal readonly List<(string? Method, string Url, string? Account, string? Authorization, string? Brand)> Requests = [];
    internal string Token = Bearer("first");
    internal UsageMonitor Monitor = null!;

    internal static string Bearer(string signature) => "h." + Convert.ToBase64String(Encoding.UTF8.GetBytes(
        """{"https://api.openai.com/auth":{"chatgpt_account_id":"acct","chatgpt_user_id":"user"}}""")).TrimEnd('=') + "." + signature;

    internal static (int, string)? Weekly(FakeTime time, int used, int days = 3) => (200, JsonSerializer.Serialize(new
    {
        account_id = "acct", user_id = "user",
        rate_limit = new
        {
            primary_window = new
            {
                used_percent = used, limit_window_seconds = 604800,
                reset_at = time.GetUtcNow().ToUnixTimeSeconds() + days * 86400
            }
        }
    }));

    internal Task<HttpResponseMessage> Answer(HttpRequestMessage request)
    {
        string? Header(string name) => request.Headers.TryGetValues(name, out var values) ? values.Single() : null;
        Requests.Add((request.Method.Method, request.RequestUri!.AbsoluteUri, Header("ChatGPT-Account-ID"), Header("Authorization"),
            Header("OAI-App-Brand")));
        return Replies.Count > 0 && Replies.Dequeue() is { } reply
            ? Task.FromResult(new HttpResponseMessage((HttpStatusCode)reply.Status) { Content = new StringContent(reply.Body) })
            : Task.FromException<HttpResponseMessage>(new HttpRequestException("offline"));
    }
}

static class UsageChecks
{
    static void Check(bool valid, string? what = "", [CallerLineNumber] int line = 0)
    {
        if (!valid) throw new Exception($"Usage assertion failed at line {line} {what}");
    }

    internal static void PausesAtHalf()
    {
        var service = new UsageService();
        using var rig = new Rig(usage: service, prepare: time => service.Replies.Enqueue(UsageService.Weekly(time, 52)));
        Check(service.Requests.SequenceEqual([("GET", "https://chatgpt.com/backend-api/wham/usage", "acct", "Bearer " + service.Token, "chatgpt")]));
        Check(service.Monitor.Awaiting && rig.Peers[0].Starts == 0 && rig.Controller.Live);
        var paused = rig.Host.Notices[ComposerBar.Source.Usage];
        Check(paused is { Message: "Paused · 48% of weekly limit left", ActionTitle: "Continue", Dismissible: false }, paused.ToString());
        service.Monitor.Dismiss();
        rig.Advance(600_000);
        Check(service.Monitor.Awaiting && service.Requests.Count == 1 && rig.Peers[0].Starts == 0);
        service.Monitor.Perform();
        rig.Pump(() => rig.Peers[0].Starts == 1);
        Check(rig.Peers[0].Starts == 1 && !rig.Host.Notices.Any());
        rig.Connect();
        rig.Frame();
        Check(rig.State.Connection == "ready");
    }

    internal static void StopsWhilePaused()
    {
        var service = new UsageService();
        using var rig = new Rig(usage: service, prepare: time => service.Replies.Enqueue(UsageService.Weekly(time, 50)));
        Check(service.Monitor.Awaiting);
        rig.Controller.Interrupt(StopCause.StopButton);
        rig.Pump();
        Check(!rig.Controller.Running && rig.Host.Endings == 1 && rig.Peers.All(peer => peer.Starts == 0));
        Check(!service.Monitor.Awaiting && !service.Monitor.Watching && rig.Host.Notices.Values.Single().ActionTitle == null);
        rig.Advance(600_000);
        Check(service.Requests.Count == 1);
    }

    internal static void PollsWhileRunning()
    {
        var service = new UsageService();
        using var rig = new Rig(usage: service, prepare: time => service.Replies.Enqueue(UsageService.Weekly(time, 9)));
        Check(rig.Peers[0].Starts == 1 && !rig.Host.Notices.Any());
        rig.Connect();
        rig.Frame();
        service.Replies.Enqueue(UsageService.Weekly(rig.Time, 19));
        rig.Advance(59_000);
        Check(service.Requests.Count == 1);
        rig.Advance(1_001);
        Check(service.Requests.Count == 2);
        var notice = rig.Host.Notices.Values.Single();
        Check(notice.Message == "Weekly limit · 81% left" && notice.Detail!.StartsWith("Resets ", StringComparison.Ordinal), notice.ToString());
        service.Monitor.Dismiss();
        Check(!rig.Host.Notices.Any());
        service.Replies.Enqueue(null);
        rig.Advance(60_001);
        Check(service.Requests.Count == 3 && !rig.Host.Notices.Any());
        service.Replies.Enqueue(UsageService.Weekly(rig.Time, 20));
        rig.Advance(59_000);
        Check(service.Requests.Count == 3);
        rig.Advance(1_001);
        Check(service.Requests.Count == 4 && rig.Host.Notices.Values.Single().Message == "Weekly limit · 80% left");
        rig.Controller.Interrupt(StopCause.StopButton);
        rig.Pump();
        rig.Advance(600_000);
        Check(service.Requests.Count == 4);
    }

    internal static void RenewsOnce()
    {
        var service = new UsageService();
        service.Replies.Enqueue((401, ""));
        service.Replies.Enqueue((401, ""));
        string first = service.Token, second = UsageService.Bearer("second");
        using var rig = new Rig(usage: service, prepare: _ => service.Token = first, renewed: () => second);
        Check(service.Requests.Select(request => request.Authorization).SequenceEqual(["Bearer " + first, "Bearer " + second]));
        Check(rig.Peers[0].Starts == 1 && !rig.Host.Notices.Any());
        rig.Advance(600_000);
        Check(service.Requests.Count == 2);
    }

    internal static void StopsAfterFailedRenewal()
    {
        var service = new UsageService();
        service.Replies.Enqueue((401, ""));
        using var rig = new Rig(usage: service, renewed: () => throw new LoginFailure("credentials", "signed out"));
        Check(rig.Peers[0].Starts == 1 && service.Requests.Count == 1 && !rig.Host.Notices.Any());
        rig.Advance(600_000);
        Check(service.Requests.Count == 1, $"{service.Requests.Count} requests");
    }

    internal static void StartsWhenUnavailable()
    {
        foreach (var reply in new (int, string)?[] { null, (500, "{}"), (302, ""), (200, "not json") })
        {
            var service = new UsageService();
            service.Replies.Enqueue(reply);
            using var rig = new Rig(usage: service);
            Check(rig.Peers[0].Starts == 1 && service.Requests.Count == 1 && !rig.Host.Notices.Any());
            service.Replies.Enqueue(UsageService.Weekly(rig.Time, 10));
            rig.Advance(59_000);
            Check(service.Requests.Count == 1);
            rig.Advance(1_001);
            rig.Pump(() => rig.Host.Notices.Any());
            Check(service.Requests.Count == 2 && rig.Host.Notices.Values.Single().Message == "Weekly limit · 90% left");
        }
    }

    internal static void RenewsExpiredOffer()
    {
        var service = new UsageService();
        using var rig = new Rig(usage: service, prepare: time => service.Replies.Enqueue(UsageService.Weekly(time, 52)));
        Check(service.Monitor.Awaiting && rig.Peers.Count == 1);
        rig.Peers[0].Expired = true;
        service.Monitor.Perform();
        rig.Pump(() => rig.Peers.Last().Starts == 1);
        Check(rig.Peers.Count == 2 && rig.Peers[0] is { Disposed: true, Starts: 0 } && rig.Peers[1].Starts == 1);
        rig.Connect(rig.Peers[1]);
        rig.Frame();
        Check(rig.State.Connection == "ready");
    }

    internal static void ReconnectsWithoutPausing()
    {
        var service = new UsageService();
        using var rig = new Rig(usage: service, prepare: time => service.Replies.Enqueue(UsageService.Weekly(time, 9)));
        var peer = rig.Connect();
        rig.Frame();
        service.Replies.Enqueue(UsageService.Weekly(rig.Time, 52));
        rig.Advance(60_001);
        Check(service.Requests.Count == 2 && rig.Host.Notices.Values.Single().Message == "Weekly limit · 48% left");
        peer.Fail("peer gone");
        rig.Pump();
        rig.Advance(1000);
        rig.Pump(() => rig.Peers.Count == 2 && rig.Peers[1].Starts == 1);
        Check(rig.Peers.Count == 2 && rig.Peers[1].Starts == 1 && !service.Monitor.Awaiting && service.Requests.Count == 2);
    }

    internal static void ResetsAcrossClockChange()
    {
        var service = new UsageService();
        using var rig = new Rig(usage: service, prepare: time =>
        {
            time.Zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
            service.Replies.Enqueue(null);
            service.Replies.Enqueue(UsageService.Weekly(time, 10, 100));
        });
        Check(service.Requests.Count == 1 && !rig.Host.Notices.Any());
        rig.Advance(60_001);
        rig.Pump(() => rig.Host.Notices.Any());
        var notice = rig.Host.Notices.Values.Single();
        Check(notice.Detail == "Resets Mar 31 at 8:00 PM", notice.ToString());
    }

    internal static void SlowConnection()
    {
        using var rig = new Rig();
        var peer = rig.Connect();
        rig.Frame();
        Check(!rig.Host.Notices.Any());
        rig.Controller.ShowSlowConnection(true);
        Check(rig.Host.Notices.Single() is { Key: ComposerBar.Source.Latency, Value.Issue: ComposerBar.Issue.SlowConnection });
        rig.Controller.ShowSlowConnection(false);
        Check(!rig.Host.Notices.Any());
        rig.Controller.ShowSlowConnection(true);
        Check(rig.Host.Notices.Count == 1);
        peer.Fail("peer gone");
        rig.Pump();
        rig.Advance(1000);
        Check(rig.Peers.Count == 2 && !rig.Host.Notices.Any());
    }

    static void FinishCheck(Rig rig, string outcome, string? explanation)
    {
        Refuse(rig, rig.Working(), outcome, explanation);
    }

    static void Refuse(Rig rig, FakePeer peer, string outcome, string? explanation)
    {
        peer.Receive("""{"type":"computer.safety.started","check_id":"one"}""");
        rig.Pump();
        Check(rig.State.Checking && !rig.Host.Notices.Any());
        peer.Receive(JsonSerializer.Serialize(new { type = "computer.safety.finished", check_id = "one", outcome, explanation }));
        rig.Pump(() => rig.Host.Endings > 0);
        Check(!rig.Controller.Running && rig.Host.Endings == 1, $"running {rig.Controller.Running} endings {rig.Host.Endings}");
    }

    internal static void BlockedAction()
    {
        const string Explanation = "Action: Delete the report\nReason: It cannot be undone";
        var before = SessionController.Prompts;
        try
        {
            SessionController.Prompts = new();
            SessionController.Prompts.Enable(false, "");
            using (var forgetful = new Rig())
            {
                FinishCheck(forgetful, "blocked", Explanation);
                var (source, shown) = forgetful.Host.Notices.Single();
                Check(source == ComposerBar.Source.Denial && shown is { ActionTitle: null, Approval: null }, $"{source} {shown}");
            }
            SessionController.Prompts = new();
            using var rig = new Rig();
            FinishCheck(rig, "blocked", Explanation);
            var card = rig.Host.Notices[ComposerBar.Source.Denial];
            Check(card is { Issue: ComposerBar.Issue.SafetyBlocked, Dismissible: true, ActionTitle: "Approve",
                Approval: "I approve “Delete the report”." } &&
                card.Message == "Action blocked by auto-review\nDelete the report\nIt cannot be undone", card.ToString());
            Check(rig.Controller.Saved?.CanResumeRemotely == true && rig.Host.Notices.Count == 1 && rig.Peers.Count == 1);
            rig.Controller.ClearPrompts("");
            Check(rig.Host.Notices.Count == 0);
        }
        finally { SessionController.Prompts = before; }
    }

    static void Remembering(Action check)
    {
        var before = SessionController.Prompts;
        try
        {
            SessionController.Prompts = new();
            check();
        }
        finally { SessionController.Prompts = before; }
    }

    const string Blocked = "Action: Delete the report\nReason: It cannot be undone";
    const string Approval = "I approve “Delete the report”.";

    static void ExpectNoApproval(Rig rig)
    {
        var card = rig.Host.Notices[ComposerBar.Source.Denial];
        Check(card is { ActionTitle: null, Approval: null }, card.ToString());
        Check(rig.Controller.TakeApprovedSession() == null);
    }

    internal static void ApprovalNeedsThisSession() => Remembering(() =>
    {
        Rig.UseSystemSqlite();
        var folder = Directory.CreateTempSubdirectory("openskydive-approval-");
        try
        {
            using var stored = new Rig(tasks: new TaskLedger.Location(folder.FullName, _ => Enumerable.Repeat((byte)43, 32).ToArray()));
            var offered = stored.Controller.HistoryFields;
            var ready = stored.Peers[0];
            stored.Controller.Bind("s1");
            ready.Started.TrySetResult();
            stored.Pump();
            ready.Receive(JsonSerializer.Serialize(new { type = "session.created", session = new
                { id = "s1", state_revision = offered["state_snapshot"]!["revision"], window_index = 0, history = offered["history"] } }));
            stored.Pump();
            stored.Frame();
            OutboxScenarios.Accept(stored, offered["input"]![0]!["submission_id"]!.GetValue<string>());
            Refuse(stored, ready, "blocked", Blocked);
            ExpectNoApproval(stored);
        }
        finally { folder.Delete(true); }
        using var unfinished = new Rig();
        var peer = unfinished.Working();
        peer.Receive("""{"type":"memory.update","event_id":"e","chunk":{"update_id":"u","index":0,"count":2,"data":"e30="}}""");
        unfinished.Pump();
        Refuse(unfinished, peer, "blocked", Blocked);
        Check(unfinished.Controller.Saved is { CanResumeRemotely: false });
        ExpectNoApproval(unfinished);
    });

    internal static void ApprovalContinuesThisSession() => Remembering(() =>
    {
        RealtimeHistory.Continuation Block()
        {
            using var rig = new Rig();
            FinishCheck(rig, "blocked", Blocked);
            var session = rig.Controller.TakeApprovedSession();
            Check(session is { CanResumeRemotely: true } && session == rig.Controller.Saved && rig.Controller.TakeApprovedSession() == null);
            return session!;
        }
        void Clean(Rig rig, string prompt)
        {
            Check(!rig.Host.Restored.Contains(Approval) && rig.Host.Prompt == prompt, rig.Host.Prompt);
            Check(!SessionController.RecentPrompts.Contains(Approval), string.Join("|", SessionController.RecentPrompts));
        }
        using (var approving = new Rig(previous: Block(), approval: Approval))
        {
            Check(approving.Controller.HistoryFields["history"]?["resume"]?.GetValue<bool>() == true);
            var peer = approving.Connect();
            approving.Frame();
            var sent = peer.Messages("input.text.append").Single();
            string id = sent.GetProperty("submission_id").GetString()!;
            Check(sent.GetProperty("text").GetString() == Approval && id.StartsWith("guardian-", StringComparison.Ordinal) &&
                Guid.TryParseExact(id["guardian-".Length..], "D", out _) && sent.GetProperty("event_id").GetString() == id, sent.ToString());
            approving.Accept(peer, sent);
            Clean(approving, "Half a thought");
            peer.Receive("""{"type":"error","error":{"code":"model_busy","type":"service_unavailable_error","message":"Busy"}}""");
            peer.Fail("peer gone");
            approving.Pump();
            for (int wait = 0; wait < 5; wait++) approving.Advance(10_000);
            approving.Controller.Interrupt(StopCause.StopButton);
            approving.Pump();
            Clean(approving, "Half a thought");
            Check(!approving.Controller.Saved!.Texts.Contains(Approval));
        }
        using (var switched = new Rig(previous: Block(), approval: Approval, account: "acct-2"))
        {
            switched.Pump(() => switched.Host.Endings > 0);
            Check(!switched.Controller.Running && switched.Peers.All(peer => peer.Starts == 0), switched.Host.Status);
            Clean(switched, "Half a thought");
        }
    });

    internal static void IncompleteCheck()
    {
        foreach (var outcome in new[] { "cancelled", "unavailable" })
        {
            using var rig = new Rig();
            FinishCheck(rig, outcome, "Action: Delete the report");
            Check(!rig.Host.Notices.Any());
        }
    }
}
