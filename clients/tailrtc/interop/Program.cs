using System.Diagnostics;
using System.Net;
using System.Text.Json;

if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: dotnet run --project clients/tailrtc/interop -- <path-to-windive-rtc>");
    return 2;
}

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
var token = deadline.Token;
using var process = Process.Start(new ProcessStartInfo(Path.GetFullPath(args[0]))
{
    UseShellExecute = false,
    RedirectStandardInput = true,
    RedirectStandardOutput = true
}) ?? throw new IOException("Could not start windive-rtc");

async Task Send(object command)
{
    await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(command).AsMemory(), token);
    await process.StandardInput.FlushAsync(token);
}

async Task<JsonElement> Receive()
{
    var line = await process.StandardOutput.ReadLineAsync(token) ?? throw new EndOfStreamException("windive-rtc exited early");
    return JsonSerializer.Deserialize<JsonElement>(line);
}

try
{
    using var transport = new NativePeerTransport(offerer: false, IPAddress.Loopback, duplexAudio: true);
    using var remote = new NativeLoopback(transport);
    var message = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var audio = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    var encoded = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    var video = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    remote.Message += text => message.TrySetResult(text);
    remote.Video += frame => video.TrySetResult(frame);
    transport.Peer.OnAudioFrameReceived += frame =>
    {
        if (!audio.TrySetResult(frame.EncodedAudio)) encoded.TrySetResult(frame.EncodedAudio);
    };

    var offer = await Receive();
    if (offer.GetProperty("type").GetString() != "offer") throw new InvalidDataException("Expected an SDP offer");
    var answer = await remote.AnswerAsync(offer.GetProperty("sdp").GetString()!).WaitAsync(token);
    await Send(new { type = "answer", sdp = answer, sessionId = "loopback" });
    var ready = await Receive();
    if (ready.GetProperty("type").GetString() != "ready") throw new InvalidDataException("Expected DataChannel 0 ready");
    await transport.UntilStoppedAsync(transport.Ready, token);

    const string outgoing = "{\"type\":\"input.text.append\",\"text\":\"互通\"}";
    const string incoming = "{\"type\":\"session.created\",\"session\":{\"id\":\"loopback\"}}";
    byte[] blueFrame = Convert.FromBase64String("AAAAAWdCwAraewEQAAADABAAAAeA8SJqAAAAAWjOD8gAAAFliIQ6EYoAAjFxwABDyjgACAXg");
    int[] coordinates = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
    byte[] silence = [0xf8, 0xff, 0xfe];
    await Send(new { type = "data", text = outgoing });
    await Send(new { type = "audio", opus = silence, timestamp = 960 });
    for (int index = 0; index < 8 && !video.Task.IsCompleted; index++)
    {
        await Send(new { type = "video", annexB = blueFrame, timestamp = 90000 + 1800 * index,
            capture = index + 1, submittedUs = 2 + 20000 * index, displayUs = 3 + 20000 * index,
            view = coordinates });
        await Task.Delay(20, token);
    }
    if (await transport.UntilStoppedAsync(message.Task, token) != outgoing) throw new InvalidDataException("Outbound DataChannel changed");
    if (!(await transport.UntilStoppedAsync(audio.Task, token)).SequenceEqual(silence)) throw new InvalidDataException("Outbound Opus changed");
    var samples = new byte[3840];
    for (int index = 0; index < 960; index++)
    {
        short sample = (short)(12000 * Math.Sin(index * 2 * Math.PI * 440 / 48000));
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(index * 4), sample);
    }
    await Send(new { type = "pcm", samples, timestamp = 1920 });
    var packet = await transport.UntilStoppedAsync(encoded.Task, token);
    using var decoder = Concentus.OpusCodecFactory.CreateDecoder(48000, 2);
    var decoded = new short[1920];
    if (decoder.Decode(packet, decoded, 960, false) != 960 || decoded.All(sample => sample == 0))
        throw new InvalidDataException("TailOpus did not deliver the synthetic tone");
    var frame = await transport.UntilStoppedAsync(video.Task, token);
    int timing = frame.AsSpan().IndexOf("STIME\u0003"u8);
    byte[] expectedView = [.. "SVIEW\u0001"u8, .. coordinates.Select(value => (byte)value)];
    int view = frame.AsSpan().IndexOf(expectedView);
    int idr = blueFrame.AsSpan().IndexOf((ReadOnlySpan<byte>)[0, 0, 1, 0x65]);
    int picture = frame.AsSpan().IndexOf(blueFrame.AsSpan(idr));
    if (timing < 0 || view <= timing || picture <= view) throw new InvalidDataException("Expected STIME, SVIEW, then the original H.264 picture");

    remote.Send(incoming);
    transport.Peer.AudioStream.SendAudioAt(1920, 960, new ArraySegment<byte>(silence));
    bool receivedText = false, receivedAudio = false;
    while (!receivedText || !receivedAudio)
    {
        var reply = await Receive();
        switch (reply.GetProperty("type").GetString())
        {
            case "data":
                if (reply.GetProperty("text").GetString() != incoming) throw new InvalidDataException("Inbound DataChannel changed");
                if (reply.GetProperty("state").GetProperty("connection").GetString() != "ready")
                    throw new InvalidDataException("Rust core did not validate session.created");
                receivedText = true;
                break;
            case "audio":
                if (reply.GetProperty("timestamp").GetUInt32() != 1920 || !reply.GetProperty("opus").GetBytesFromBase64().SequenceEqual(silence))
                    throw new InvalidDataException("Inbound Opus or RTP timestamp changed");
                receivedAudio = true;
                break;
        }
    }
    await Send(new { type = "close" });
    await process.WaitForExitAsync(token);
    if (process.ExitCode != 0) throw new IOException($"windive-rtc exited {process.ExitCode}");
    Console.WriteLine("PASS windive-rtc ↔ SIPSorcery loopback: DataChannel 0, session.created, bidirectional Opus, TailOpus tone, H.264 STIME/SVIEW");
    return 0;
}
finally
{
    if (!process.HasExited)
    {
        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync();
    }
}
