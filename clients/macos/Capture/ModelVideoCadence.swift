import SkydiveCore

struct ModelVideoCadence {
    private var state: SkydiveVideoCadence

    var interval: Double { state.interval }
    var earlyAllowance: Double { state.early_allowance }
    var nextTime: Double? { state.has_next_time ? state.next_time : nil }

    init(fps: Double, displayFPS: Double) {
        state = skydive_video_cadence_init(fps, displayFPS)
    }

    mutating func delay(at time: Double, allowEarly: Bool) -> Double {
        skydive_video_cadence_delay(&state, time, allowEarly)
    }

    mutating func reset() { skydive_video_cadence_reset(&state) }
}
