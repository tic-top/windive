using System.Buffers.Binary;

static class RtcFrameChecks
{
    public static async Task Run()
    {
        using var stream = new FragmentedStream();
        await TailRtcFrame.Control(new { type = "data", text = "回环\n" }).WriteAsync(stream, default);
        byte[] audio = [0, 10, 13, 255];
        await new TailRtcFrame(3, audio, uint.MaxValue).WriteAsync(stream, default);
        stream.Position = 0;
        var data = (await TailRtcFrame.ReadAsync(stream, default)).ParseControl();
        var received = await TailRtcFrame.ReadAsync(stream, default);
        if (!data.GetProperty("text").ValueEquals("回环\n") || received.Type != 3 || received.Timestamp != uint.MaxValue ||
            !received.Data.SequenceEqual(audio) || stream.Position != stream.Length) throw new Exception("RTC frame lost sync");

        foreach (byte[] malformed in new byte[][] { [0], [0, 0, 0, 0, 0], [0, 1, 0, 16, 0], [0, 255, 255, 255, 255],
            [0, 2, 0, 0, 0, 123], [1, 1, 0, 0, 0, 255], [3, 4, 0, 0, 0], [3, 0, 5, 0, 0], [3, 5, 0, 0, 0, 0, 0, 0, 0] })
        {
            using var invalid = new MemoryStream(malformed);
            try { await TailRtcFrame.ReadAsync(invalid, default); throw new Exception("Invalid RTC frame accepted."); }
            catch (InvalidDataException) { }
            catch (EndOfStreamException) { }
        }

        byte[] annexB = [0, 0, 0, 1, 0x65, 13, 10, 255, 0];
        var queue = new TailRtcOutbox();
        TailRtcFrame frame;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await using (var reader = queue.ReadAllAsync(deadline.Token).GetAsyncEnumerator())
        {
            if (!queue.TryPush(annexB, 123456789012345) || !await reader.MoveNextAsync() || !ReferenceEquals(reader.Current.Data, annexB))
                throw new Exception("Video enqueue copied or dropped the H.264 buffer");
            frame = reader.Current;
        }
        for (int i = 0; i < 10; ++i) queue.Send("control");
        for (int i = 0; i < 6; ++i)
            if (!queue.TryPush(annexB, i)) throw new Exception("Control backlog consumed video slots");
        if (queue.TryPush(annexB, 6)) throw new Exception("Unbounded video queue");
        if (queue.PeakVideos != 6 || queue.DroppedVideos < 1) throw new Exception("Video admission did not record peak or drop");
        await using (var reader = queue.ReadAllAsync(deadline.Token).GetAsyncEnumerator())
        {
            for (int i = 0; i < 16; ++i)
            {
                if (!await reader.MoveNextAsync()) throw new Exception("Early queue closure");
                var item = reader.Current;
                if (i < 10 ? item.Type != 0 : item.Type != 1 || item.Timestamp != i - 10)
                    throw new Exception("Control and video order changed");
                if (i == 10 && queue.TryPush(annexB, 6)) throw new Exception("In-flight video slot released early");
            }
        }
        if (!queue.TryPush(annexB, 7)) throw new Exception("Video queue did not recover");
        queue.ResetAdmission();
        if (queue.DroppedVideos != 0) throw new Exception("Video admission counts did not reset");
        for (int i = 0; i < 64; ++i) queue.Send("receipt");
        try { queue.Send("overflow"); throw new Exception("Unbounded control queue"); }
        catch (InvalidOperationException) { }
        if (!queue.TryPush(annexB, 8)) throw new Exception("Control backlog displaced video");
        stream.SetLength(0);
        await frame.WriteAsync(stream, default);
        var bytes = stream.ToArray();
        if (bytes.Length != 13 + annexB.Length || bytes[0] != 1 || BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(1)) != 8 + annexB.Length ||
            BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(5)) != frame.Timestamp || !bytes.AsSpan(13).SequenceEqual(annexB))
            throw new Exception("H.264 packet should contain only header, capture timestamp and raw bytes");

        await CheckMicrophoneBacklog();

        await using var missing = new TailRtcPeer(true, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()));
        try { await missing.StartAsync(_ => throw new Exception("Unexpected legacy connection"), default); throw new Exception("Missing RTC helper accepted"); }
        catch (IOException error) when (error.Message.Contains("windive-rtc")) { }
        Console.WriteLine("PASS binary RTC IPC: fragmented, adjacent, truncated and oversized frames, unchanged H.264 ownership, no fallback");
    }

    static async Task CheckMicrophoneBacklog()
    {
        const int packetsInThirtySeconds = 1500;
        int overflows = 0;
        var queue = new TailRtcOutbox { AudioOverflowed = () => overflows++, MicrophoneVolume = 0.5 };
        using var source = new NativeAudioSender(() => new LoudInput(), _ => { }, null);
        for (int i = 0; i < packetsInThirtySeconds; ++i) queue.PushAudio(source);
        if (overflows != 0) throw new Exception("Thirty seconds of microphone audio did not fit");
        for (int i = 0; i < 100; ++i) queue.PushAudio(source);
        if (overflows != 1) throw new Exception($"Microphone overflow was reported {overflows} times");
        queue.Close();
        int kept = 0;
        await foreach (var frame in queue.ReadAllAsync(default))
        {
            if (frame.Type != 2 || frame.Timestamp != kept * NativeAudioSender.FrameSamples ||
                BinaryPrimitives.ReadInt16LittleEndian(frame.Data) != 500) throw new Exception("Microphone backlog changed order or volume");
            kept++;
        }
        if (kept != packetsInThirtySeconds) throw new Exception($"Kept {kept} microphone packets");
        Console.WriteLine("PASS microphone backlog keeps 30 seconds, reports the overflow once and applies the volume");
    }

    sealed class LoudInput : INativeAudioInput
    {
        public bool TryRead(short[] samples)
        {
            Array.Fill(samples, (short)1000);
            return true;
        }

        public void Dispose() { }
    }

    sealed class FragmentedStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], token);
    }
}
