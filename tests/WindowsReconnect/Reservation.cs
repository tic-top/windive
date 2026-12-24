using System.Text.Json.Nodes;

static class ReservationChecks
{
    static void Check(bool value, string? detail = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Reservation check failed at line {line}: {detail}");
    }

    sealed class Service
    {
        internal readonly List<FakePeer> Peers = [];
        internal readonly List<JsonObject> Bodies = [];
        internal TaskCompletionSource? Gate;
        internal int Seconds = 60;
        internal string Bearer = "token";
        internal string? Account = "acct-1";

        internal Action<SessionController, FakeHost> Idle => (controller, host) =>
        {
            host.ComposerVisible = true;
            _ = controller.PrepareVoiceAsync();
        };

        internal async Task<ConnectionReservation.Prepared> Prepare(SessionController controller, FakeTime time, IRealtimePeer peer)
        {
            Peers.Add((FakePeer)peer);
            var body = controller.OfferRequest("v=0", new(), reserving: true);
            Bodies.Add(body);
            if (Gate != null) await Gate.Task;
            var expires = time.GetUtcNow().AddSeconds(Seconds).ToString("yyyy-MM-ddTHH:mm:ssZ");
            return new(new(controller.Target, Bearer, Account, body), new(peer, $"reserved-{Peers.Count}", "v=0 answer"), expires);
        }
    }

    internal static void IsOff()
    {
        var service = new Service();
        using var rig = new Rig(idle: service.Idle);
        Check(!ApplicationCore.Startup.Reservation && ApplicationCore.Startup.ReservedChannelSeconds == 5);
        Check(service.Peers.Count == 0);
        rig.Working();
        Check(rig.Peers.Count == 1);
    }

    internal static void IsUsedOnce()
    {
        var service = new Service();
        using var rig = new Rig(idle: service.Idle, reservation: service.Prepare);
        Check(service.Peers.Count == 1 && service.Bodies[0]["transport"]!["instant_connect"]!.GetValue<bool>());
        var reserved = service.Peers[0];
        var ordinary = rig.Peers.Single(peer => peer != reserved);
        Check(reserved.Starts == 1 && ordinary.Starts == 0);
        rig.Connect(reserved, "reserved-1");
        rig.Frame();
        Check(ordinary.Disposed && !reserved.Disposed && rig.State.Connection == "ready", rig.State.Connection);
        Check(reserved.Messages("input.text.append").Count() == 1);
        reserved.Fail("peer gone");
        rig.Pump();
        rig.Advance(1000);
        Check(service.Peers.Count == 1 && rig.Peers.Count == 3 && rig.Peers[2].Starts == 1, "a reconnect uses an ordinary offer");
    }

    internal static void CarriesTheChosenSize()
    {
        var service = new Service();
        using var rig = new Rig(idle: (controller, host) =>
        {
            controller.Settings.Set("videoScale", "edge:512");
            service.Idle(controller, host);
        }, reservation: service.Prepare);
        string context = service.Bodies[0]["session"]!["context"]!.GetValue<string>();
        Check(context.Contains("512") && context.Contains("384"), context);
        Check(service.Peers[0] is { Disposed: false, Starts: 1 });
    }

    internal static void FallsBackOnce()
    {
        var service = new Service();
        using var rig = new Rig(idle: service.Idle, reservation: service.Prepare);
        var reserved = service.Peers[0];
        var ordinary = rig.Peers.Single(peer => peer != reserved);
        ordinary.Expired = true;
        reserved.Started.TrySetException(new IOException("Reserved connection refused: STUN 401."));
        rig.Pump();
        Check(reserved.Disposed && ordinary is { Disposed: true, Starts: 0 } && rig.Peers.Count == 3 && rig.Peers[2].Starts == 1);
        reserved.Receive("""{"type":"error","error":{"type":"server_error","code":"internal_error"}}""");
        reserved.Fail("late");
        rig.Pump();
        Check(rig.State.Connection == "connecting", rig.State.Connection);
        rig.Connect(rig.Peers[2], "s1");
        rig.Frame();
        Check(rig.State.Connection == "ready" && rig.Peers[2].Messages("input.text.append").Count() == 1, rig.State.Connection);
    }

    internal static void IgnoresAnotherRequest()
    {
        foreach (var change in new Action<Service, SessionController>[]
        {
            (service, _) => service.Bearer = "renewed",
            (service, _) => service.Account = "acct-2",
            (_, controller) => controller.Settings.Set("reasoning", "low"),
            (_, controller) => controller.Settings.Set("videoScale", "edge:512")
        })
        {
            var service = new Service();
            using var rig = new Rig(idle: (controller, host) =>
            {
                string reasoning = controller.Settings.Reasoning, scale = controller.Settings.Text("videoScale")!;
                change(service, controller);
                service.Idle(controller, host);
                controller.Settings.Set("reasoning", reasoning);
                controller.Settings.Set("videoScale", scale);
            }, reservation: service.Prepare);
            Check(service.Peers[0] is { Disposed: true, Starts: 0 } && rig.Peers.Single(peer => peer != service.Peers[0]).Starts == 1);
        }
    }

    internal static void WaitsForPreparation()
    {
        var service = new Service { Gate = new() };
        using var rig = new Rig(idle: service.Idle, reservation: service.Prepare);
        Check(rig.Peers.All(peer => peer.Starts == 0));
        service.Gate.SetResult();
        rig.Pump();
        Check(service.Peers[0].Starts == 1);

        var cancelled = new Service { Gate = new() };
        using var stopped = new Rig(idle: cancelled.Idle, reservation: cancelled.Prepare);
        stopped.Controller.Interrupt(StopCause.StopButton);
        stopped.Pump();
        Check(!stopped.Controller.Running && stopped.Host.Endings == 1, "stopping does not wait for the reservation");
    }

    internal static void RenewsTheOfferAfterWaiting()
    {
        var service = new Service { Gate = new() };
        using var rig = new Rig(idle: service.Idle, reservation: service.Prepare);
        var ordinary = rig.Peers.Single(peer => peer != service.Peers[0]);
        ordinary.Expired = true;
        service.Gate.SetException(new IOException("The reservation was not answered."));
        rig.Pump();
        Check(ordinary is { Disposed: true, Starts: 0 } && rig.Peers.Count == 3 && rig.Peers[2].Starts == 1,
            $"{rig.Peers.Count} peers, {ordinary.Starts} starts");
    }

    static RealtimeHistory.Continuation Earlier()
    {
        using var rig = new Rig();
        rig.Working();
        return rig.Controller.History.MakeContinuation(null)!;
    }

    static readonly string[] Old = ["history", "state_checkpoint", "state_snapshot"];

    static JsonNode? Posted(Rig rig)
    {
        JsonNode? session = null;
        try
        {
            rig.Controller.Exchange(resume =>
            {
                session = rig.Controller.OfferRequest("v=0", resume)["session"];
                return Task.FromResult(("s", ""));
            }).GetAwaiter().GetResult();
        }
        catch (InvalidDataException) { Check(session == null); }
        return session;
    }

    internal static void ClearedWhileWaiting()
    {
        foreach (bool clears in new[] { false, true })
        {
            var service = new Service { Gate = new() };
            using var rig = new Rig(previous: Earlier(), idle: service.Idle, reservation: service.Prepare);
            Check(rig.Controller.HistoryFields["history"] != null && rig.Peers.All(peer => peer.Starts == 0), "waiting with an earlier session");
            if (clears) rig.Controller.ClearHistory();
            service.Gate.SetException(new IOException("The reservation was not answered."));
            rig.Pump();
            var session = Posted(rig);
            Check(clears ? Old.All(name => session?[name] == null) : session!["history"] != null, session?.ToJsonString());
        }
    }

    internal static void ClearedBeforeTheFallback()
    {
        foreach (bool clears in new[] { false, true })
        {
            var peers = new List<FakePeer>();
            var earlier = Earlier();
            using var rig = new Rig(previous: earlier, reservation: (controller, time, peer) =>
            {
                peers.Add((FakePeer)peer);
                var fields = RealtimeHistory.Resume(earlier, "acct-1", controller.Target).SessionFields();
                return Task.FromResult(new ConnectionReservation.Prepared(
                    new(controller.Target, "token", "acct-1", controller.OfferRequest("v=0", fields, reserving: true)), new(peer, "reserved", "v=0 answer"),
                    time.GetUtcNow().AddSeconds(60).ToString("yyyy-MM-ddTHH:mm:ssZ")));
            }, idle: (_, host) => host.ComposerVisible = true, begin: false);
            rig.Controller.RefreshReservation();
            rig.Pump();
            rig.Controller.Begin(false, Rig.Task, false);
            rig.Pump();
            Check(peers.Count == 1 && peers[0].Starts == 1, "the reservation is tried first");
            if (clears) rig.Controller.ClearHistory();
            peers[0].Started.TrySetException(new IOException("Reserved connection refused: STUN 401."));
            rig.Pump();
            var session = Posted(rig);
            Check(clears ? Old.All(name => session?[name] == null) : session!["history"] != null, session?.ToJsonString());
        }
    }

    internal static void LeavesTheStoreAlone() => OutboxScenarios.With(location =>
    {
        var service = new Service { Gate = new() };
        using var rig = new Rig(tasks: location, idle: (controller, host) =>
        {
            controller.Settings.Set("rememberTasks", false);
            service.Idle(controller, host);
            controller.Settings.Set("rememberTasks", true);
        }, reservation: service.Prepare);
        Check(service.Peers.Count == 1 && service.Peers[0].Disposed, "the reservation is dropped");
        var peer = rig.Peers.Single(peer => peer != service.Peers[0]);
        Check(rig.Controller.Ledger != null && peer.Starts == 1, "a start with stored tasks does not wait");
        rig.Controller.ForgetTasks();
        rig.Connect(peer, "s1");
        rig.Frame();
        Check(peer.Messages("input.text.append").Single().GetProperty("text").GetString() == Rig.Task, "the text still goes out");
    });

    internal static void RenewsWhileVisible()
    {
        var service = new Service();
        using (var rig = new Rig(idle: service.Idle, reservation: service.Prepare, begin: false))
        {
            rig.Advance(49_000);
            Check(service.Peers.Count == 1);
            rig.Advance(2_000);
            Check(service.Peers.Count == 2 && service.Peers[0].Disposed && !service.Peers[1].Disposed);
            rig.Host.ComposerVisible = false;
            rig.Advance(60_000);
            Check(service.Peers.Count == 2, "a hidden composer renews nothing");
        }
        Check(service.Peers[1].Disposed);
    }

    internal static void ReadsTheExpiry()
    {
        foreach (string? expires in new[] { "2026-12-23T08:01:00Z", null })
        {
            using var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            server.Start();
            var served = Task.Run(async () =>
            {
                using var client = await server.AcceptTcpClientAsync();
                var stream = client.GetStream();
                _ = await stream.ReadAsync(new byte[4096]);
                const string body = "{\"session\":{\"id\":\"one\"},\"transport\":{\"type\":\"webrtc\",\"sdp\":\"v=0\"}}";
                string header = expires == null ? "" : $"OpenAI-Cache-Expires-At: {expires}\r\n";
                await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 201 Created\r\n{header}Content-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
            });
            var answer = Task.Run(() => SkydiveRealtimeSignal.Post(new($"http://{server.LocalEndpoint}/realtime/sd"), false, null,
                new JsonObject(), default)).GetAwaiter().GetResult();
            served.GetAwaiter().GetResult();
            Check(answer == ("one", "v=0", expires), answer.ToString());
        }
    }

    internal static void ForwardsEveryMember()
    {
        var map = typeof(ReservedPeer).GetInterfaceMap(typeof(IRealtimePeer));
        var missing = map.InterfaceMethods.Where((_, index) => map.TargetMethods[index].DeclaringType != typeof(ReservedPeer));
        Check(!missing.Any(), string.Join(", ", missing.Select(method => method.Name)));
    }
}
