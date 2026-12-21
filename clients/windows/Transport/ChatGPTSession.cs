using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// The ChatGPT session the official endpoint is called with: what the Codex
/// login helper on this machine reports (`codex app-server`, `getAuthStatus`).
/// The token stays in this process and goes to the official endpoint only.
/// clients/macos/Transport/ChatGPTSession.swift is the same wrapper in Swift; the
/// account ID comes from the shared core (`login` op).
sealed class ChatGPTSession
{
    public string Bearer { get; }
    public string? AccountID { get; }

    ChatGPTSession(string bearer, string? accountID)
    {
        Bearer = bearer;
        AccountID = accountID;
    }

    /// Never reads a credential file: the helper is the only source, as on macOS.
    public static async Task<ChatGPTSession> Read(CancellationToken token = default)
    {
        var helper = await Task.Run(CodexCLIExecutableLocator.Locate, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = new ProcessStartInfo(helper.Executable)
        {
            Arguments = "app-server --listen stdio://",
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false)
        } };
        process.Start();
        // Drained and dropped, so the helper never blocks writing to it.
        process.BeginErrorReadLine();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            async Task Send(string message)
            {
                await process.StandardInput.WriteLineAsync(message);
                await process.StandardInput.FlushAsync();
            }
            process.StandardInput.NewLine = "\n";
            await Send("""{"id":1,"method":"initialize","params":{"clientInfo":{"name":"OpenSkydive","version":"0.2.0"},"capabilities":{"experimentalApi":true}}}""");
            while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                JsonObject? reply;
                try { reply = JsonNode.Parse(line) as JsonObject; }
                catch (JsonException) { continue; }
                if (reply == null || reply["id"] is not JsonValue id || !id.TryGetValue<int>(out var number)) continue;
                if (number == 1)
                {
                    await Send("""{"method":"initialized"}""");
                    await Send("""{"id":2,"method":"getAuthStatus","params":{"includeToken":true,"refreshToken":false}}""");
                }
                else if (number == 2)
                {
                    if (reply["result"] is not JsonObject result) break;
                    var bearer = result["authToken"]?.GetValue<string>();
                    var account = RealtimeSessionInfo.Login(result["authMethod"]?.GetValue<string>(), bearer);
                    if (bearer == null) break;
                    return new ChatGPTSession(bearer, account);
                }
            }
            throw new InvalidOperationException(UICore.Text("notice.noLoginSession"));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException(UICore.Text("notice.noLoginSession"));
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(true); }
            catch (InvalidOperationException) { }
        }
    }
}
