using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

static class ReservationChecks
{
    static readonly JsonObject Body = new() { ["session"] = new JsonObject { ["type"] = "skydive" } };
    static ReservationCore.Offer Offer => new("http://127.0.0.1/realtime/sd", null, null, Body);

    static TailRtcPeer Open(bool reserving, ManualTime time) => new(true, NativeLoopback.Executable, sendAudio: true,
        openInput: () => throw new Exception("Reservation opened an input."))
    {
        Time = time, Reserving = reserving, OfferLifetime = reserving ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(8),
        Limits = (10, reserving ? ApplicationCore.Startup.ReservedChannelSeconds : ApplicationCore.Startup.ChannelSeconds)
    };

    internal static async Task Run(CancellationToken token)
    {
        await Connect(null, token);
        await Connect(401, token);
        await Connect(500, token);
        await Connect(0, token);
        await Released(token);
        Console.WriteLine("PASS reserved connection: kept idle, used once, refused by STUN 401 and 500, silent for 5 s, released");
    }

    static async Task Connect(int? refusal, CancellationToken token)
    {
        using var service = new NativeLoopback(new NativePeerTransport(duplexAudio: true));
        using var dead = refusal is { } code ? new DeadEnd(code) : null;
        var time = new ManualTime();
        var environment = new ConnectionReservation.Environment(() => true, () => false, () => Open(true, time), async (peer, stop) =>
        {
            var native = (TailRtcPeer)peer;
            native.PrepareOffer();
            var answer = await service.AnswerAsync(await native.Offer.WaitAsync(stop));
            if (dead != null) service.Dispose();
            return new(Offer, new(peer, "reserved", dead?.Reroute(answer) ?? answer), DateTimeOffset.UtcNow.AddMinutes(2).ToString("yyyy-MM-ddTHH:mm:ssZ"));
        }, action => action(), TimeProvider.System);
        using var reservation = new ConnectionReservation(true, environment);
        reservation.Refresh();
        while (!reservation.IsHolding) await Task.Delay(5, token);
        await Task.Delay(300, token);

        var claim = await reservation.Take(Offer, token) ?? throw new Exception("The reservation was not usable.");
        using var ordinary = new NativeLoopback(new NativePeerTransport(duplexAudio: true));
        await using var line = new PeerLine(Open(false, time));
        List<string?> sessions = [];
        var opened = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var peer = new ReservedPeer(claim, line, () => Task.CompletedTask, sessions.Add);
        peer.Message += text => opened.TrySetResult(text);
        service.Opened += () => service.Send("\"reserved\"");
        ordinary.Opened += () => ordinary.Send("\"ordinary\"");
        int posted = 0;
        var start = peer.StartAsync(offer => { posted++; return ordinary.AnswerAsync(offer); }, token);
        if (refusal == 0)
        {
            var silence = TimeSpan.FromSeconds(ApplicationCore.Startup.ReservedChannelSeconds);
            while (!time.Armed(silence) && !start.IsCompleted) await Task.Delay(5, token);
            if (start.IsCompleted || posted != 0) throw new Exception("0: fell back before the reserved line was silent.");
            time.Advance(silence);
        }
        await start;
        var greeting = await opened.Task.WaitAsync(token);
        bool fallback = refusal != null;
        if (greeting != (fallback ? "\"ordinary\"" : "\"reserved\"") || posted != (fallback ? 1 : 0))
            throw new Exception($"{refusal}: {greeting} after {posted} requests.");
        if (!sessions.SequenceEqual(fallback ? new string?[] { "reserved", null } : ["reserved"]))
            throw new Exception($"{refusal}: sessions {string.Join(", ", sessions)}.");
        if (!reservation.IsEmpty) throw new Exception("The reservation was not cleared.");
        peer.Send("\"hello\"");
    }

    static async Task Released(CancellationToken token)
    {
        Process? helper = null;
        await using var peer = new TailRtcPeer(true, NativeLoopback.Executable, sendAudio: true,
            openInput: () => throw new Exception("Reservation opened an input."), processLauncher: start =>
            {
                if (!start.ArgumentList.Contains("--reserve")) throw new Exception("Missing --reserve.");
                return helper = Process.Start(start);
            })
        { Time = new ManualTime(), Reserving = true, OfferLifetime = Timeout.InfiniteTimeSpan };
        peer.PrepareOffer();
        await peer.Offer.WaitAsync(token);
        if (peer.Expired) throw new Exception("A reserved offer expired.");
        helper!.StandardInput.Close();
        while (!peer.Expired) await Task.Delay(5, token);
    }

    sealed class DeadEnd : IDisposable
    {
        static readonly Regex Candidate = new(@"(a=candidate:\S+ \d udp \d+ )\S+ \d+", RegexOptions.IgnoreCase);
        readonly UdpClient socket = new(new IPEndPoint(IPAddress.Loopback, 0));
        readonly CancellationTokenSource lifetime = new();

        internal DeadEnd(int code) => _ = Answer(code);

        internal string Reroute(string sdp) =>
            Candidate.Replace(sdp, $"${{1}}127.0.0.1 {((IPEndPoint)socket.Client.LocalEndPoint!).Port}");

        async Task Answer(int code)
        {
            try
            {
                while (true)
                {
                    var request = await socket.ReceiveAsync(lifetime.Token);
                    if (code == 0 || request.Buffer is not [0, 1, ..]) continue;
                    byte[] reply = [1, 0x11, 0, 8, .. request.Buffer.AsSpan(4, 16), 0, 9, 0, 4, 0, 0, (byte)(code / 100), (byte)(code % 100)];
                    await socket.SendAsync(reply, request.RemoteEndPoint, lifetime.Token);
                }
            }
            catch (Exception) when (lifetime.IsCancellationRequested) { }
        }

        public void Dispose()
        {
            lifetime.Cancel();
            socket.Dispose();
        }
    }
}
