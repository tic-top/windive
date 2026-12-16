using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

static class SkydiveRealtimeSignal
{
    /// macOS `SkydiveRealtimeSignal.exchange`: no redirects or cookies, 25 s, and the ChatGPT
    /// session only when the core called the endpoint official (`ApplicationCore.Endpoint`).
    internal static async Task<(string SessionId, string Sdp)> Exchange(Uri endpoint, bool official,
        ChatGPTSession? credentials, JsonObject request, CancellationToken token)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            { Timeout = TimeSpan.FromSeconds(25) };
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
        using var reply = await client.SendAsync(message, token);
        var body = await reply.Content.ReadAsStringAsync(token);
        JsonObject? json = null;
        try { json = JsonNode.Parse(body) as JsonObject; }
        catch (JsonException) { }
        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        if (!reply.IsSuccessStatusCode)
        {
            // What the service said, as macOS shows it; never the request or its headers.
            var error = json?["error"] as JsonObject;
            var code = Text(error?["code"]) ?? "unknown_error";
            var detail = Text(error?["message"]) ?? UICore.Text("notice.signalFailed");
            var shown = new System.Globalization.StringInfo(detail);
            if (shown.LengthInTextElements > 400) detail = shown.SubstringByTextElements(0, 400);
            throw new IOException($"/realtime/sd HTTP {(int)reply.StatusCode} · {code} · {detail}");
        }
        var id = Text((json?["session"] as JsonObject)?["id"]);
        var transport = json?["transport"] as JsonObject;
        var sdp = Text(transport?["sdp"]);
        if (string.IsNullOrEmpty(id) || Text(transport?["type"]) != "webrtc" || sdp?.StartsWith("v=0", StringComparison.Ordinal) != true)
            throw new InvalidDataException(UICore.Text("notice.invalidAnswer"));
        return (id, sdp);
    }
}
