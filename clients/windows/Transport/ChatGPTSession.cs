using System.Text.Json.Nodes;

sealed class ChatGPTSession
{
    public string Bearer { get; }
    public string? AccountID { get; }

    static volatile bool wasRefused;

    internal static void Refused() => wasRefused = true;

    ChatGPTSession(string bearer, string? accountID)
    {
        Bearer = bearer;
        AccountID = accountID;
    }

    public static Task<ChatGPTSession> Read(CancellationToken token = default) => Read(null, TimeProvider.System, token);

    internal static async Task<ChatGPTSession> Read(string? executable, TimeProvider time, CancellationToken token)
    {
        bool refreshing = wasRefused;
        try
        {
            using var helper = await CodexHelper.Start(executable, time, token).ConfigureAwait(false);
            string phase = refreshing ? "refresh" : "read";
            string? known = null;
            while (true)
            {
                var reply = await helper.Request("getAuthStatus",
                    new JsonObject { ["includeToken"] = true, ["refreshToken"] = phase == "refresh" }, token).ConfigureAwait(false);
                var step = SettingsCore.ReadCredentials(phase, reply["result"], known, time.GetUtcNow());
                switch (step.Next)
                {
                    case "use":
                        if (refreshing) wasRefused = false;
                        return new ChatGPTSession(step.Token!, step.Account);
                    case "refresh":
                        (phase, known) = ("refresh", step.Account);
                        break;
                    case "restart":
                        phase = "reread";
                        await helper.Restart(token).ConfigureAwait(false);
                        break;
                    default: throw new InvalidDataException($"Unknown credential step {step.Next}");
                }
            }
        }
        catch (SettingsCore.Failure error)
        {
            throw new LoginFailure(error.Code == "invalidResponse" ? LoginFailure.Credentials : LoginFailure.Authorization, error.Message, error);
        }
        catch (Exception error) when (error is not LoginFailure and not OperationCanceledException)
        {
            throw new LoginFailure(LoginFailure.Authorization, error.Message, error);
        }
    }
}
