using System.Diagnostics;
using System.Text.Json.Nodes;

static class ChatGPTSignIn
{
    public static Task Run(CancellationToken token) => Run(null, page =>
    {
        using var browser = Process.Start(new ProcessStartInfo(page) { UseShellExecute = true });
        return true;
    }, TimeProvider.System, token);

    internal static async Task Run(string? executable, Func<string, bool> open, TimeProvider time, CancellationToken token, double timeout = 600)
    {
        using var helper = await CodexHelper.Start(executable, time, token).ConfigureAwait(false);
        var reply = await helper.Request("account/login/start", new JsonObject { ["type"] = "chatgpt" }, token, 30).ConfigureAwait(false);
        var (id, page) = SettingsCore.LoginStarted(reply["result"]);
        if (!open(page)) throw new InvalidOperationException(UICore.Text("account.pageFailed"));
        await helper.WaitFor(message => SettingsCore.LoginFinished(id, message), token, timeout).ConfigureAwait(false);
    }
}
