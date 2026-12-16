using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// The ChatGPT session the official endpoint is called with: what the Codex
/// login helper on this machine reports (`codex app-server`, `getAuthStatus`).
/// The token stays in this process and goes to the official endpoint only.
/// Sources/OpenSkydive/ChatGPTSession.swift is the same wrapper in Swift; the
/// account ID comes from the shared core (`account` op).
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
        var helper = Helper() ?? throw new InvalidOperationException(UICore.Text("windows.loginHelperMissing"));
        bool batch = helper.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
            helper.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        using var process = new Process { StartInfo = new ProcessStartInfo(batch ? "cmd.exe" : helper)
        {
            Arguments = batch ? $"/c \"\"{helper}\" app-server --listen stdio://\"" : "app-server --listen stdio://",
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
                    var result = reply["result"];
                    var bearer = result?["authToken"]?.GetValue<string>();
                    if (result?["authMethod"]?.GetValue<string>() != "chatgpt" || string.IsNullOrEmpty(bearer))
                        throw new InvalidOperationException(UICore.Text("windows.signedOut"));
                    return new ChatGPTSession(bearer, RealtimeSessionInfo.AccountID(bearer));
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

    /// The Codex login helper, first match wins (macOS has one fixed path inside
    /// `/Applications/ChatGPT.app`; Windows has no single one):
    /// 1. `SKYDIVE_CODEX`, when set: that file and nothing else;
    /// 2. the Codex app's install locations under `%LOCALAPPDATA%`: `Programs\OpenAI\Codex\bin`
    ///    (the per-user installer) and `OpenAI\Codex\bin` (where the desktop app unpacks
    ///    its bundled helper);
    /// 3. `codex.exe` or `codex.cmd` (npm) on PATH;
    /// 4. the `codex.exe` app execution alias in `%LOCALAPPDATA%\Microsoft\WindowsApps`.
    static string? Helper()
    {
        if (Environment.GetEnvironmentVariable("SKYDIVE_CODEX") is { Length: > 0 } named)
            return File.Exists(named) ? named : null;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new List<string>();
        if (local.Length > 0)
        {
            candidates.Add(Path.Combine(local, "Programs", "OpenAI", "Codex", "bin", "codex.exe"));
            candidates.Add(Path.Combine(local, "OpenAI", "Codex", "bin", "codex.exe"));
        }
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (directory.Trim().Trim('"') is not { Length: > 0 } clean || !Path.IsPathFullyQualified(clean)) continue;
            candidates.Add(Path.Combine(clean, "codex.exe"));
            candidates.Add(Path.Combine(clean, "codex.cmd"));
        }
        if (local.Length > 0) candidates.Add(Path.Combine(local, "Microsoft", "WindowsApps", "codex.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }
}
