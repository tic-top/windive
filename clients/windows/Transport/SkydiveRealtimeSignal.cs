using System.Net.Http.Json;
using System.Text.Json.Nodes;

static class SkydiveRealtimeSignal
{
    internal sealed class Rejected(ApplicationCore.AnswerReply answer) : IOException(answer.Failure!.Notice)
    {
        internal ApplicationCore.AnswerReply Answer => answer;
    }

    internal static async Task<(string SessionId, string Sdp)> Exchange(Uri endpoint, bool official,
        ChatGPTSession? credentials, JsonObject request, CancellationToken cancellation,
        TimeSpan? timeLimit = null)
    {
        var answer = await Post(endpoint, official, credentials, request, cancellation, timeLimit);
        return (answer.SessionId, answer.Sdp);
    }

    internal static async Task<(string SessionId, string Sdp, string? Expires)> Post(Uri endpoint, bool official,
        ChatGPTSession? credentials, JsonObject request, CancellationToken cancellation,
        TimeSpan? timeLimit = null)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            { Timeout = Timeout.InfiniteTimeSpan };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(timeLimit ?? TimeSpan.FromSeconds(ApplicationCore.Startup.ExchangeSeconds));
        var token = limit.Token;
        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(request) };
        message.Headers.TryAddWithoutValidation("User-Agent", official
            ? "Skydive/1.0 (macOS) SkydiveEvents/1"
            : "Skydive/1.0 (Windows) SkydiveEvents/1");
        if (official)
        {
            var login = credentials ?? throw new InvalidOperationException(UICore.Text("notice.noLoginSession"));
            message.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", login.Bearer);
            if (login.AccountID != null) message.Headers.TryAddWithoutValidation("ChatGPT-Account-ID", login.AccountID);
        }
        ApplicationCore.AnswerReply answer;
        string? expires = null;
        try
        {
            using var reply = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
            if (reply.Headers.TryGetValues("OpenAI-Cache-Expires-At", out var values)) expires = values.First();
            answer = ApplicationCore.Answer((int)reply.StatusCode, official, await Body(reply.Content, token));
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            answer = ApplicationCore.Answer(null, official, null);
        }
        if (answer.ChannelAuth && credentials != null) ChatGPTSession.Refused();
        if (answer.Failure != null) throw new Rejected(answer);
        return (answer.SessionId!, answer.Sdp!, expires);
    }

    static async Task<string?> Body(HttpContent content, CancellationToken token)
    {
        var body = new byte[ApplicationCore.Startup.AnswerBytes + 1];
        await using var stream = await content.ReadAsStreamAsync(token);
        int length = await stream.ReadAtLeastAsync(body, body.Length, throwOnEndOfStream: false, token);
        if (length == body.Length) return null;
        try { return new System.Text.UTF8Encoding(false, true).GetString(body, 0, length); }
        catch (System.Text.DecoderFallbackException) { return null; }
    }
}
