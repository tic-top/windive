using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

sealed class CodexHelper(string executable, TimeProvider time) : IDisposable
{
    readonly Queue<JsonObject> waiting = new();
    Process? process;
    int nextId;

    public static async Task<CodexHelper> Start(string? executable, TimeProvider time, CancellationToken token)
    {
        var helper = new CodexHelper(executable ?? (await Task.Run(CodexCLIExecutableLocator.Locate, token).ConfigureAwait(false)).Executable, time);
        try
        {
            await helper.Restart(token).ConfigureAwait(false);
            return helper;
        }
        catch
        {
            helper.Dispose();
            throw;
        }
    }

    public async Task Restart(CancellationToken token)
    {
        Dispose();
        token.ThrowIfCancellationRequested();
        waiting.Clear();
        process = new Process { StartInfo = new ProcessStartInfo(executable)
        {
            Arguments = "app-server --listen stdio://",
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false)
        } };
        process.Start();
        process.BeginErrorReadLine();
        process.StandardInput.NewLine = "\n";
        await Request("initialize", new JsonObject
        {
            ["clientInfo"] = new JsonObject { ["name"] = "OpenSkydive", ["version"] = "0.2.0" },
            ["capabilities"] = new JsonObject { ["experimentalApi"] = true }
        }, token).ConfigureAwait(false);
        await Send(new JsonObject { ["method"] = "initialized" }).ConfigureAwait(false);
    }

    public async Task<JsonObject> Request(string method, JsonObject parameters, CancellationToken token, double timeout = 10)
    {
        int id = ++nextId;
        await Send(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters }).ConfigureAwait(false);
        return await Within(timeout, token, async limit =>
        {
            while (true)
            {
                var message = await Read(limit).ConfigureAwait(false);
                if (!message.ContainsKey("method") && message["id"] is JsonValue value && value.TryGetValue<int>(out var number) && number == id)
                    return message;
                waiting.Enqueue(message);
            }
        }).ConfigureAwait(false);
    }

    public Task WaitFor(Func<JsonObject, bool> found, CancellationToken token, double timeout) =>
        Within(timeout, token, async limit =>
        {
            while (!found(waiting.Count > 0 ? waiting.Dequeue() : await Read(limit).ConfigureAwait(false))) { }
            return true;
        });

    async Task Send(JsonObject message)
    {
        try
        {
            await process!.StandardInput.WriteLineAsync(message.ToJsonString()).ConfigureAwait(false);
            await process.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        catch (IOException error) { throw Unanswered(error); }
    }

    async Task<T> Within<T>(double seconds, CancellationToken token, Func<CancellationToken, Task<T>> work)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds), time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        try { return await work(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw Unanswered();
        }
    }

    async Task<JsonObject> Read(CancellationToken token)
    {
        while (await NextLine(token).ConfigureAwait(false) is { } line)
        {
            try
            {
                if (JsonNode.Parse(line) is JsonObject message) return message;
            }
            catch (JsonException) { }
        }
        throw Unanswered();
    }

    async Task<string?> NextLine(CancellationToken token)
    {
        try { return await process!.StandardOutput.ReadLineAsync(token).ConfigureAwait(false); }
        catch (IOException error) { throw Unanswered(error); }
    }

    static LoginFailure Unanswered(Exception? error = null) =>
        new(LoginFailure.Credentials, UICore.Text("notice.noLoginSession"), error);

    public void Dispose()
    {
        if (process == null) return;
        try { if (!process.HasExited) process.Kill(true); }
        catch (InvalidOperationException) { }
        process.Dispose();
        process = null;
    }
}
