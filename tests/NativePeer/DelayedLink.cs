using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

sealed class DelayedLink : IDisposable
{
    static readonly Regex Candidate = new(@"(a=candidate:\S+ 1 udp \d+ 127\.0\.0\.1 )(\d+)", RegexOptions.IgnoreCase);
    readonly UdpClient offerer = new(new IPEndPoint(IPAddress.Loopback, 0));
    readonly UdpClient answerer = new(new IPEndPoint(IPAddress.Loopback, 0));
    readonly CancellationTokenSource lifetime = new();
    IPEndPoint? offererPeer;
    IPEndPoint? answererPeer;

    public TimeSpan OneWay { get; set; }

    public async Task<string> AnswerAsync(string offer, Func<string, Task<string>> answer)
    {
        var routed = Reroute(offer, answerer, out offererPeer);
        var reply = Reroute(await answer(routed), offerer, out answererPeer);
        _ = Forward(offerer, answerer, () => answererPeer);
        _ = Forward(answerer, offerer, () => offererPeer);
        return reply;
    }

    static string Reroute(string sdp, UdpClient through, out IPEndPoint peer)
    {
        var match = Candidate.Match(sdp);
        if (!match.Success) throw new InvalidDataException("Missing loopback candidate.");
        peer = new(IPAddress.Loopback, int.Parse(match.Groups[2].Value));
        return Candidate.Replace(sdp, "${1}" + ((IPEndPoint)through.Client.LocalEndPoint!).Port);
    }

    async Task Forward(UdpClient from, UdpClient to, Func<IPEndPoint?> target)
    {
        try
        {
            while (true)
            {
                var packet = await from.ReceiveAsync(lifetime.Token);
                _ = Deliver(packet.Buffer, to, target()!);
            }
        }
        catch (Exception) when (lifetime.IsCancellationRequested) { }
    }

    async Task Deliver(byte[] packet, UdpClient to, IPEndPoint target)
    {
        try
        {
            await Task.Delay(OneWay, lifetime.Token);
            await to.SendAsync(packet, target, lifetime.Token);
        }
        catch (Exception) when (lifetime.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        offerer.Dispose();
        answerer.Dispose();
    }
}
