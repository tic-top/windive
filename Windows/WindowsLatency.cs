using System.Diagnostics;
using System.Text.Json;
using SIPSorcery.Net;

// Diagnostic labels only. The shared core decides whether to stop or stay connected.
internal enum StopCause
{
    SessionClosed, ServerFailure, ServerEventError, TaskFinished, StopButton,
    VoiceDisconnect, StopShortcut, TrayStop, WindowClose, Quit, SettingsChange,
    DisplayChanged, ReviewCancelled, VideoClosed, VideoStalled, NoFirstFrame,
    PeerFailure, SessionError, ControlError, Cancelled, ProbeTimeout, ProbeComplete
}

// One Windows WebRTC connection. RTCP callbacks and the GPU pipe run off the UI thread.
// Only numbers leave this class. Never retain messages, frame data, or account information.
internal sealed class WindowsLatency
{
    // Only the four close reasons the service defines; anything else is `unknown`.
    // Never persist arbitrary service text, exception messages or IDs.
    internal static string? CloseReason(string? value) => value switch
    {
        "client_closed" or "expired" or "protocol_error" or "server_closed" or null => value,
        _ => "unknown"
    };

    internal sealed record Sample(double? RttMs, double? JitterMs, double? LossPercent, int? LostPackets,
        int KeyframeRequests, double? EncodeMs, int EncodedFrames, double? CaptureToSendMs, int SentFrames,
        double? InputAckMs, double? NextActionMs, double? WaitingMs, double? FrameAgeMs, double? SinceReadyMs, int? SameCaptureBatches, double? QueueMs,
        double? ExecuteMs, double? FrameWaitMs);

    readonly object gate = new();
    readonly Queue<(uint Stamp, long Time)> sent = new();
    long? reportTime;
    double? rtt, jitter, loss;
    int lost, requests, encodes, frames;
    double encodeSum, sendSum;
    // Prompt and action events are consumed on the UI thread. Correlate only the most
    // recent submission: commands have no prompt ID and can belong to an earlier task.
    string? prompt;
    long submitted;
    long? lastReady, lastCapture;
    int? sameCaptureBatches;
    double? ack, nextAction, age, queue, execute, wait;

    internal void Attach(RTCPeerConnection peer)
    {
        peer.OnSendReport += (_, packet) =>
        {
            if (packet.SenderReport is { } sr && sr.SSRC == peer.VideoLocalTrack?.Ssrc)
                SenderReport(sr.NtpTimestamp, Stopwatch.GetTimestamp());
        };
        peer.OnReceiveReport += (_, _, packet) =>
        {
            if (peer.VideoLocalTrack is not { } video) return;
            var now = Stopwatch.GetTimestamp();
            foreach (var sample in packet.ReceiverReport?.ReceptionReports ?? [])
                ReceiverReport(video.Ssrc, sample, now);
            foreach (var sample in packet.SenderReport?.ReceptionReports ?? [])
                ReceiverReport(video.Ssrc, sample, now);
        };
    }

    internal void SenderReport(ulong ntp, long now)
    {
        lock (gate)
        {
            sent.Enqueue(((uint)(ntp >> 16), now));
            if (sent.Count > 32) sent.Dequeue();
        }
    }

    internal void ReceiverReport(uint video, ReceptionReportSample sample, long now)
    {
        if (sample.SSRC != video) return;
        lock (gate)
        {
            reportTime = now;
            jitter = sample.Jitter / 90.0; // H.264 RTP clock: 90 kHz
            loss = sample.FractionLost * (100.0 / 256);
            lost = sample.PacketsLost;
            rtt = null;
            // Match LSR to a locally timed video SR. DLSR uses 1/65536 second units.
            if (sample.LastSenderReportTimestamp == 0) return;
            foreach (var sr in sent)
            {
                if (sr.Stamp != sample.LastSenderReportTimestamp) continue;
                double ms = Stopwatch.GetElapsedTime(sr.Time, now).TotalMilliseconds
                    - sample.DelaySinceLastSenderReport * (1000.0 / 65536);
                if (ms >= 0) rtt = ms;
            }
        }
    }

    internal void Keyframe() { lock (gate) requests++; }
    internal void Encoded(double ms) { lock (gate) { encodeSum += ms; encodes++; } }
    internal void Pushed(double ms) { lock (gate) { sendSum += ms; frames++; } }

    internal Action<string, object>? Log { get; init; }

    internal void Submitted(string id, long now)
    {
        prompt = id;
        submitted = now;
        ack = nextAction = null;
        Log?.Invoke("submitted", new { });
    }

    internal void Incoming(JsonElement message, long received, long ntpMs)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("type", out var kind)
            || kind.ValueKind != JsonValueKind.String) return;
        bool pending = prompt != null && received >= submitted;
        if (kind.ValueEquals("input.accepted") && pending &&
            message.TryGetProperty("client_event_id", out var id) && id.ValueKind == JsonValueKind.String && id.ValueEquals(prompt))
        {
            ack ??= Stopwatch.GetElapsedTime(submitted, received).TotalMilliseconds;
            Log?.Invoke("accepted", new { inputAckMs = ack });
        }
        if (!kind.ValueEquals("computer.commands") || !message.TryGetProperty("updates", out var updates)
            || updates.ValueKind != JsonValueKind.Array) return;
        foreach (var update in updates.EnumerateArray())
        {
            if (update.ValueKind != JsonValueKind.Object || !update.TryGetProperty("op", out var op)
                || op.ValueKind != JsonValueKind.String || !op.ValueEquals("ready")) continue;
            lastReady = received;
            if (pending) nextAction ??= Stopwatch.GetElapsedTime(submitted, received).TotalMilliseconds;
            // Count consecutive batches whose first ready update cites the same capture time.
            // The capture timestamp stays in memory. It is not a network delay.
            long? capture = update.TryGetProperty("input_video_capture_ntp_ms", out var value)
                && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var stamp)
                && stamp >= 2208988800000L && stamp <= ntpMs ? stamp : null;
            age = ntpMs - capture;
            sameCaptureBatches = capture == null ? null : capture == lastCapture ? sameCaptureBatches + 1 : 1;
            lastCapture = capture;
            Log?.Invoke("ready", new { frameAgeMs = age, nextActionMs = nextAction, sameCaptureBatches });
            break;
        }
    }

    internal void Performed(double queued, double performed, double waited) =>
        (queue, execute, wait) = (queued, performed, waited);

    internal Sample Snapshot(long now)
    {
        lock (gate)
        {
            bool fresh = reportTime.HasValue && Stopwatch.GetElapsedTime(reportTime.Value, now).TotalSeconds <= 10;
            var sample = new Sample(fresh ? rtt : null, fresh ? jitter : null, fresh ? loss : null,
                fresh ? lost : null, requests, encodes == 0 ? null : encodeSum / encodes, encodes,
                frames == 0 ? null : sendSum / frames, frames, ack, nextAction,
                prompt != null && nextAction == null ? Stopwatch.GetElapsedTime(submitted, now).TotalMilliseconds : null,
                age, lastReady is long stamp ? Stopwatch.GetElapsedTime(stamp, now).TotalMilliseconds : null,
                sameCaptureBatches, queue, execute, wait);
            encodes = frames = 0;
            encodeSum = sendSum = 0;
            return sample;
        }
    }
}
