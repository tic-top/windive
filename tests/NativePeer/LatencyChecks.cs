using System.Diagnostics;
using System.Text.Json;

static class LatencyChecks
{
    public static void Run()
    {
        static long At(int ms) => Stopwatch.Frequency * ms / 1000;
        static void Check(bool condition)
        {
            if (!condition) throw new InvalidOperationException("Bad Windows latency measurement");
        }

        foreach (var reason in new[] { "client_closed", "expired", "protocol_error", "server_closed" })
            Check(WindowsLatency.CloseReason(reason) == reason);
        Check(WindowsLatency.CloseReason("private-input") == "unknown" && WindowsLatency.CloseReason(null) == null);
        var video = new WindowsLatency();
        video.ReceiveStats("{}", At(0));
        video.ReceiveStats("{", At(5));
        video.ReceiveStats("""{"bytes":50,"packets":3}""", At(10));
        Check(video.Snapshot(At(11), 4, 2) is { ReportStatus: "waiting", RtpBytes: 50, RtpPackets: 3, RttMs: null, LossPercent: null,
            PeakVideoQueue: 4, SessionDropped: 2 });
        video.ReceiveStats("""{"packets":20,"bytes":500,"sequence":23,"rttMs":7,"jitterMs":2,"lost":0}""", At(30));
        Check(video.Snapshot(At(40)) is { RttMs: 7, JitterMs: 2, LostPackets: 0, LossPercent: null });
        video.ReceiveStats("""{"packets":21,"bytes":510,"sequence":24,"rttMs":6,"lossPercent":0}""", At(50));
        video.ReceiveStats("""{"packets":22,"bytes":520,"sequence":24,"rttMs":6}""", At(9000));
        video.Written(4, 2);
        video.Written(6, 4);
        video.Rejected();
        Check(video.Snapshot(At(9100)) is { ReportStatus: "current", RttMs: 6, LossPercent: 0, WrittenFrames: 2, RejectedFrames: 1,
            CaptureToWriterMs: 5, PipeWriteMs: 3 });
        Check(video.Snapshot(At(10051)) is { RttMs: null, ReportStatus: "stale", LossPercent: null, WrittenFrames: 0, RejectedFrames: 0 });
        var logged = new List<string>();
        var meter = new WindowsLatency { Log = (name, data) => logged.Add(name + JsonSerializer.Serialize(data)) };
        Check(meter.Snapshot(At(300)) is { RttMs: null, JitterMs: null, LossPercent: null, LostPackets: null });
        meter.Encoded(4);
        meter.Encoded(6);
        meter.Pushed(9);
        meter.Keyframe();
        Check(meter.Snapshot(At(11000)) is { EncodeMs: 5, EncodedFrames: 2, CaptureToSendMs: 9, KeyframeRequests: 1 });
        Check(meter.Snapshot(At(11001)) is { EncodeMs: null, SentFrames: 0, CaptureToSendMs: null });

        const long now = 4000000000500;
        meter.Submitted("private-id", At(10));
        meter.Incoming(JsonSerializer.SerializeToElement(new { type = "input.accepted", client_event_id = "other" }), At(30), now);
        Check(meter.Snapshot(At(31)).InputAckMs == null);
        meter.Incoming(JsonSerializer.SerializeToElement(new { type = "input.accepted", client_event_id = "private-id" }), At(65), now);
        void Command(int at, long stamp) => meter.Incoming(JsonSerializer.SerializeToElement(new {
            type = "computer.commands", updates = new[] { new { op = "ready", input_video_capture_ntp_ms = stamp,
                command = new { text = "private-input" } } }
        }), At(at), now);
        Command(510, now - 480);
        meter.Performed(3, 15, 17);
        Check(meter.Snapshot(At(520)) is { InputAckMs: 55, NextActionMs: 500, FrameAgeMs: 480, SinceReadyMs: 10,
            QueueMs: 3, ExecuteMs: 15, FrameWaitMs: 17 });
        Command(540, now - 480);
        Check(meter.Snapshot(At(541)) is { SameCaptureBatches: 2, SinceReadyMs: 1 });
        Command(570, now - 479);
        Check(meter.Snapshot(At(571)) is { SameCaptureBatches: 1 });
        Command(600, now + 1);
        Check(meter.Snapshot(At(601)) is { FrameAgeMs: null, SameCaptureBatches: null, NextActionMs: 500, SinceReadyMs: 1 });
        Command(620, now - 479);
        Check(meter.Snapshot(At(621)) is { SameCaptureBatches: 1 });
        Check(!logged.Any(line => line.Contains((now - 479).ToString())));
        meter.Submitted("next", At(650));
        Check(meter.Snapshot(At(651)) is { InputAckMs: null, NextActionMs: null, WaitingMs: 1 });
        Check(!logged.Any(line => line.Contains("private")));
        Console.WriteLine("PASS Windows frame timing, correlation and metadata-only logs");
    }
}
