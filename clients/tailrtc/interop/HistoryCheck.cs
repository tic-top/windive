using System.Text.Json;

static class HistoryCheck
{
    const int Pages = 90;

    internal static async Task Run(string executable, CancellationToken token)
    {
        using var peer = new TailRtcPeer(true, executable);
        using var transport = new NativePeerTransport();
        using var remote = new NativeLoopback(transport);
        var texts = new List<string>();
        var binaries = new List<byte[]>();
        int textsBeforePrompt = -1;
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Count()
        {
            if (texts.Count == Pages && binaries.Count == Pages && textsBeforePrompt >= 0) received.TrySetResult();
        }
        remote.Message += text =>
        {
            if (text == "prompt") textsBeforePrompt = texts.Count;
            else texts.Add(text);
            Count();
        };
        transport.Bytes += bytes =>
        {
            binaries.Add(bytes);
            Count();
        };
        var failure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Failed += error => failure.TrySetResult(error);
        await peer.StartAsync(remote.AnswerAsync, token);
        await transport.UntilStoppedAsync(transport.Ready, token);
        var chunk = new byte[32 * 1024 + 24];
        var filler = new string('x', 43_700);
        for (int index = 0; index < Pages; index++)
        {
            peer.SendHistory(JsonSerializer.Serialize(new { type = "memory.history.page", page_index = index, data = filler }));
            chunk[0] = (byte)index;
            peer.SendHistory(JsonSerializer.Serialize(new { type = "memory.history.stream", binary = Convert.ToBase64String(chunk) }));
        }
        peer.Send("prompt");
        if (await Task.WhenAny(received.Task, failure.Task).WaitAsync(token) == failure.Task) throw await failure.Task;
        for (int index = 0; index < Pages; index++)
        {
            using var page = JsonDocument.Parse(texts[index]);
            if (page.RootElement.GetProperty("page_index").GetInt32() != index || binaries[index].Length != chunk.Length ||
                binaries[index][0] != index) throw new InvalidDataException("History pages were lost or reordered");
        }
        if (textsBeforePrompt >= Pages) throw new InvalidDataException("A prompt waited behind the whole history upload");
        Console.WriteLine($"PASS history upload: {Pages} text and {Pages} binary chunks in order, prompt sent after {textsBeforePrompt} pages");
    }
}
