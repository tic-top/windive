import SkydiveCore

final class SpeechMeter {
    private let handle = skydive_speech_meter_new()

    deinit { skydive_speech_meter_free(handle) }

    @discardableResult
    func feed(_ samples: UnsafeBufferPointer<Int16>, start: Double, now: Double) -> Bool {
        skydive_speech_meter_feed(handle, samples.baseAddress, samples.count, start, now)
    }

    func level(_ now: Double) -> Double { skydive_speech_meter_level(handle, now) }
}
