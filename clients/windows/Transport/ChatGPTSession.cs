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
        bool refused = wasRefused;
        try
        {
            using var helper = await CodexHelper.Start(executable, time, token).ConfigureAwait(false);
            string phase = "start";
            string? known = null;
            JsonNode? status = null;
            while (true)
            {
                var step = SettingsCore.ReadCredentials(phase, status, known, refused, time.GetUtcNow());
                switch (step.Next)
                {
                    case "use":
                        if (step.Answered) wasRefused = false;
                        return new ChatGPTSession(step.Token!, step.Account);
                    case "read":
                        phase = "read";
                        break;
                    case "refresh":
                        (phase, known) = ("refresh", step.Account);
                        break;
                    case "restart":
                        phase = "reread";
                        await helper.Restart(token).ConfigureAwait(false);
                        break;
                    default: throw new InvalidDataException($"Unknown credential step {step.Next}");
                }
                var reply = await helper.Request("getAuthStatus",
                    new JsonObject { ["includeToken"] = true, ["refreshToken"] = phase == "refresh" }, token).ConfigureAwait(false);
                status = reply["result"];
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
