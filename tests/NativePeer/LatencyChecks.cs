using System.Diagnostics;
using System.Text.Json;
using SIPSorcery.Net;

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
        var logged = new List<string>();
        var meter = new WindowsLatency { Log = (name, data) => logged.Add(name + JsonSerializer.Serialize(data)) };
        var report = new ReceptionReportSample(17, 16, 2, 280, 900, 0x12345678, 16384);
        meter.SenderReport(0xabcd12345678ffff, At(0));
        meter.ReceiverReport(18, report, At(300));
        Check(meter.Snapshot(At(300)).RttMs == null);
        meter.ReceiverReport(17, report, At(300));
        var s = meter.Snapshot(At(300));
        Check(s is { RttMs: 50, JitterMs: 10, LostPackets: 2, LossPercent: 6.25 });
        Check(meter.Snapshot(At(10301)) is { RttMs: null, JitterMs: null, LossPercent: null });
        report.LastSenderReportTimestamp = 0;
        meter.ReceiverReport(17, report, At(11000));
        Check(meter.Snapshot(At(11000)) is { RttMs: null, JitterMs: 10 });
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
        Console.WriteLine("PASS Windows RTCP, frame timing, correlation and metadata-only logs");
    }
}
