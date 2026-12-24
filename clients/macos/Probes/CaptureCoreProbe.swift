import CoreGraphics
import Foundation
import ScreenCaptureKit
import SkydiveCore
import VideoToolbox

@MainActor
enum CaptureCoreProbe {
    private static func failure(_ line: Int = #line) -> OpenSkydiveError {
        .message("采集恢复探针失败（CaptureCoreProbe.swift 第 \(line) 行）。")
    }

    private static func steps(_ name: String) throws -> [(name: String, cases: [[String: Any]])] {
        try FileManager.default.contentsOfDirectory(at: CoreFixtures.root.appendingPathComponent(name), includingPropertiesForKeys: nil)
            .filter { $0.pathExtension == "json" }.sorted { $0.lastPathComponent < $1.lastPathComponent }.map { file in
                guard let cases = try JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [[String: Any]] else {
                    throw CoreJSON.Invalid()
                }
                return (file.lastPathComponent, cases)
            }
    }

    private static func replay(_ name: String, _ create: () throws -> (UInt64, [String: Any]) throws -> Data,
                               _ decode: (Data) throws -> String?) throws -> (calls: Int, actions: Set<String>) {
        var calls = 0
        var actions = Set<String>()
        for file in try steps(name) {
            let send = try create()
            for (index, step) in file.cases.enumerated() {
                guard let request = step["request"] as? [String: Any], let event = request["event"] as? [String: Any],
                      let expected = step["response"] as? [String: Any] else { throw CoreJSON.Invalid() }
                guard request["version"] as? Int == 1, let now = request["now"] as? UInt64 else { continue }
                let reply = try send(now, event)
                guard let actual = try JSONSerialization.jsonObject(with: reply) as? NSDictionary, actual.isEqual(to: expected) else {
                    throw OpenSkydiveError.message("\(name)/\(file.name) step \(index)")
                }
                if expected["error"] == nil, let action = try decode(reply) { actions.insert(action) }
                calls += 1
            }
        }
        return (calls, actions)
    }

    private static func recording() throws {
        let cases = try steps("recording").flatMap(\.cases)
        for step in cases {
            guard let request = step["request"] as? [String: Any], let expected = step["response"] as? [String: Any] else { throw CoreJSON.Invalid() }
            guard (try RecordingCore.reply(request) as NSDictionary).isEqual(to: expected) else {
                throw OpenSkydiveError.message("recording: \(step["name"] ?? "")")
            }
        }
        let settings = SettingsStore(arguments: [])
        let options = settings.recording
        guard !options.enabled, options.microphone, !options.rotate, options.trailingSeconds == 0.5, options.rotationMinutes == 5,
              try RecordingCore.plan(options, folder: "/m", details: [:]) == nil else { throw failure() }
        try settings.change(.saveVideo, to: true)
        try settings.change(.recordingTrailing, to: 90)
        guard let plan = try RecordingCore.plan(settings.recording, folder: "/m", details: ["voice": true]), plan.trailingSeconds == 60,
              let command = try JSONSerialization.jsonObject(with: plan.command) as? [String: Any],
              command["type"] as? String == "record", command["path"] as? String == plan.path,
              plan.path.range(of: "^/m/Skydive-[0-9]{4}-[0-9]{2}-[0-9]{2}_[0-9]{2}-[0-9]{2}-[0-9]{2}-[0-9A-F]{8}[.]mp4$",
                                    options: .regularExpression) != nil else { throw failure() }
        print("PASS \(cases.count) shared recording plans, off by default")
    }

    static func run() async throws {
        try recording()
        let microphone = try replay("microphone", { try MicrophoneCore().reply }) {
            switch try MicrophoneCore.decode($0).action {
            case nil: nil
            case .start: "start"
            case .stop: "stop"
            case .fail: "fail"
            }
        }
        guard microphone.actions == ["start", "stop", "fail"] else { throw failure() }
        let follow = try replay("display_follow", { try DisplayFollowCore().reply }) {
            switch try DisplayFollowCore.decode($0).action {
            case nil: nil
            case .switch: "switch"
            case .cancel: "cancel"
            case .notice: "notice"
            }
        }
        guard follow.actions == ["switch", "cancel", "notice"] else { throw failure() }
        print("PASS \(microphone.calls) microphone and \(follow.calls) display follow fixture calls")
        let configuration = RealtimeScreenCapture(peer: nil).configuration()
        guard configuration.pixelFormat == kCVPixelFormatType_420YpCbCr8BiPlanarFullRange,
              configuration.colorMatrix as String == kCVImageBufferYCbCrMatrix_ITU_R_601_4 as String,
              configuration.colorSpaceName as String == CGColorSpace.sRGB as String else { throw failure() }
        print("PASS screen capture asks for full range 4:2:0 with the 601 matrix")
        let thumbnail = RealtimeScreenCapture.thumbnailConfiguration(CGSize(width: 240.6, height: 135), showsCursor: true)
        guard thumbnail.width == 240, thumbnail.height == 135, thumbnail.showsCursor, !thumbnail.capturesAudio else { throw failure() }
        print("PASS thumbnail screenshots take the tile size and the pointer, no audio")
        try checkEncoderRates()
        try checkMicrophoneAudio()
        try TailRtcInput.probeVolume()
        try await TailRtcPeer.probeMicrophoneBacklog()
        try await checkMicrophone()
        try await checkFollower()
    }

    private static func checkMicrophoneAudio() throws {
        let path = CoreFixtures.root.appendingPathComponent("microphone_audio/cases.json")
        guard let file = try JSONSerialization.jsonObject(with: Data(contentsOf: path)) as? [String: [[String: Any]]],
              let admits = file["admits"], let amplify = file["amplify"], !admits.isEmpty, !amplify.isEmpty else { throw failure() }
        for item in admits {
            guard let waiting = item["waiting"] as? UInt32, let frames = item["frames"] as? UInt32,
                  MicrophoneAudio.admits(waiting: waiting, frames: frames) == item["admitted"] as? Bool else { throw failure() }
        }
        for item in amplify {
            let requested = item["volume"] as? Double ?? .nan
            guard var samples = item["samples"] as? [Int16], let expected = item["expected"] as? [Int16],
                  MicrophoneAudio.volume(requested) == item["applied"] as? Double else { throw failure() }
            MicrophoneAudio.amplify(&samples, volume: requested)
            guard samples == expected else { throw failure() }
        }
        print("PASS \(admits.count + amplify.count) microphone audio fixture cases")
    }

    private static func checkEncoderRates() throws {
        for file in try steps("encoder") {
            for item in file.cases {
                guard let ceiling = item["ceiling"] as? Int64, let estimate = item["estimate"] as? Int64 else { throw failure() }
                var rate = SkydiveEncoderRate()
                let valid = skydive_encoder_rate(ceiling, estimate, &rate)
                guard let expected = item["rate"] as? [String: Any] else {
                    guard !valid else { throw failure() }
                    continue
                }
                let actual: NSDictionary = [
                    "average": rate.average, "burstBytes": rate.burst_bytes, "burstSeconds": rate.burst_seconds,
                    "windowBytes": rate.window_bytes, "windowSeconds": rate.window_seconds, "keyFrameFrames": rate.key_frame_frames,
                    "keyFrameSeconds": rate.key_frame_seconds, "maxQP": rate.max_qp
                ]
                guard valid, actual.isEqual(to: expected) else { throw failure() }
            }
        }
        let encoder = ExternalScreenEncoder()
        guard encoder.prepare(width: 1280, height: 720, fps: 60), encoder.setEstimate(2_500_000),
              let rate = ExternalScreenEncoder.rate(width: 1280, height: 720, fps: 60, estimate: 2_500_000) else { throw failure() }
        let expected: [(CFString, NSObject)] = [
            (kVTCompressionPropertyKey_AverageBitRate, NSNumber(value: rate.average)),
            (kVTCompressionPropertyKey_MaxKeyFrameInterval, NSNumber(value: rate.key_frame_frames)),
            (kVTCompressionPropertyKey_MaxKeyFrameIntervalDuration, NSNumber(value: rate.key_frame_seconds)),
            (kVTCompressionPropertyKey_MaxAllowedFrameQP, NSNumber(value: rate.max_qp))
        ]
        for (key, value) in expected {
            let actual = encoder.setting(key) as? NSObject
            guard actual == value else {
                throw OpenSkydiveError.message("编码器 \(key) 是 \(String(describing: actual))，应为 \(value)")
            }
        }
        print("PASS encoder average, burst and window limits")
    }

    private final class FakeStream: MicrophoneStream {
        let level = 0.5
        let after: UInt64
        let interrupted: @MainActor (DefaultMicrophone.Interruption) -> Void
        private(set) var stopped = false
        var clock: UInt64

        init(after: UInt64, interrupted: @escaping @MainActor (DefaultMicrophone.Interruption) -> Void) {
            self.after = after
            self.interrupted = interrupted
            clock = after
        }

        func stop() -> UInt64 {
            stopped = true
            return clock
        }
    }

    private static func checkMicrophone() async throws {
        var device: String? = "built-in"
        var notify: (@MainActor () -> Void)?
        var streams: [FakeStream] = []
        var refusals = 0
        var failures = 0
        let devices = MicrophoneDevices(current: { device }, observe: { changed in
            notify = changed
            return { notify = nil }
        })
        let microphone = try DefaultMicrophone(devices: devices) { stamp, interrupted in
            if refusals > 0 {
                refusals -= 1
                throw CocoaError(.fileNoSuchFile)
            }
            let stream = FakeStream(after: stamp, interrupted: interrupted)
            streams.append(stream)
            return stream
        } failed: { failures += 1 }
        microphone.setEnabled(true)
        guard streams.count == 1, microphone.phase == "running", microphone.level == 0.5, notify != nil else { throw failure() }
        streams[0].clock = 9600
        notify?()
        guard streams.count == 1 else { throw failure() }
        device = "usb"
        notify?()
        guard streams.count == 2, streams[0].stopped, streams[1].after == 9600, microphone.phase == "running" else { throw failure() }
        device = nil
        notify?()
        guard streams[1].stopped, microphone.phase == "waiting", microphone.level == 0 else { throw failure() }
        refusals = 1
        device = "built-in"
        notify?()
        guard microphone.phase == "retrying", streams.count == 2 else { throw failure() }
        try await Task.sleep(for: .milliseconds(700))
        guard microphone.phase == "running", streams.count == 3, failures == 0 else { throw failure() }
        streams[2].interrupted(.reconfigured)
        guard streams.count == 4, streams[2].stopped, microphone.phase == "running" else { throw failure() }
        streams[2].interrupted(.stopped)
        guard microphone.phase == "running" else { throw failure() }
        streams[3].interrupted(.stopped)
        guard microphone.phase == "lost" else { throw failure() }
        device = "usb"
        try await Task.sleep(for: .milliseconds(500))
        guard microphone.phase == "running", streams.count == 5, streams[3].stopped, failures == 0 else { throw failure() }
        microphone.setEnabled(false)
        guard streams[4].stopped, notify == nil, microphone.phase == "off" else { throw failure() }
        refusals = 2
        microphone.setEnabled(true)
        try await Task.sleep(for: .milliseconds(700))
        guard failures == 1, microphone.phase == "failed" else { throw failure() }
        microphone.setEnabled(false)
        print("PASS default microphone change, missing device, retry, lost stream and release")
    }

    private static func checkFollower() async throws {
        var pointer: CGDirectDisplayID? = 1
        var permitted = true
        var shown: CGDirectDisplayID = 1
        var calls: [CGDirectDisplayID] = []
        var refusals = 0
        var notices = 0
        var borrowed = false
        let follower = try DisplayFollower(pointer: { pointer }, borrowed: { borrowed }, permitted: { permitted }, perform: { display in
            calls.append(display)
            if refusals > 0 {
                refusals -= 1
                throw CocoaError(.fileNoSuchFile)
            }
            shown = display
        }, failed: { notices += 1 })
        func wait(_ condition: () -> Bool, _ line: Int = #line) async throws {
            let deadline = ContinuousClock.now + .seconds(5)
            while !condition() {
                guard .now < deadline else { throw failure(line) }
                try await Task.sleep(for: .milliseconds(10))
            }
        }
        try follower.begin(displays: [1, 2, 3], shown: 1)
        defer { follower.end() }
        permitted = false
        pointer = 2
        try await Task.sleep(for: .milliseconds(200))
        guard calls.isEmpty else { throw failure() }
        permitted = true
        try await wait { shown == 2 && follower.state?.phase == "idle" }
        try await follower.select(3)
        guard shown == 3, calls == [2, 3] else { throw failure() }
        try await Task.sleep(for: .milliseconds(200))
        guard shown == 3 else { throw failure() }
        refusals = 3
        pointer = 1
        try await wait { notices == 1 }
        guard shown == 3, calls == [2, 3, 1, 1, 1], follower.state?.phase == "idle" else { throw failure() }
        refusals = 3
        do {
            try await follower.select(2)
            throw CoreJSON.Invalid()
        } catch is OpenSkydiveError {}
        guard shown == 3, notices == 2 else { throw failure() }
        try await follower.select(2)
        guard shown == 2 else { throw failure() }
        let settled = calls.count
        borrowed = true
        pointer = 2
        try await Task.sleep(for: .milliseconds(200))
        pointer = 1
        borrowed = false
        try await Task.sleep(for: .milliseconds(200))
        guard shown == 2, calls.count == settled else { throw failure() }
        pointer = 2
        try await Task.sleep(for: .milliseconds(200))
        pointer = 1
        try await wait { shown == 1 }
        let displays: [(id: CGDirectDisplayID, bounds: CGRect)] = [
            (1, CGRect(x: 0, y: 0, width: 100, height: 100)), (2, CGRect(x: 100, y: 0, width: 100, height: 100))]
        guard DisplaySource.pointed(CGPoint(x: 150, y: 50), in: displays) == 2,
              DisplaySource.pointed(CGPoint(x: 250, y: 50), in: displays) == nil,
              DisplaySource.pointed(CGPoint(x: 50, y: 50), in: [displays[0]]) == nil else { throw failure() }
        print("PASS the large picture stays on the model's display when its borrowed pointer goes back")
        print("PASS display follow, peek, blocked follow, retry and failure keep the session")
    }
}
