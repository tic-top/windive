import Foundation

enum Reasoning: String, CaseIterable, Identifiable {
    case low, medium, high, xhigh, max
    var id: String { rawValue }
}

struct VideoOptions: Equatable {
    var scale: String?
    var quality = 1.0
    var fps = 60.0
    var matchesDisplay = false

    func rate(displayMaximum: Double) -> Double { matchesDisplay ? displayMaximum : min(displayMaximum, fps) }
}

struct RealtimeCaptureOptions: Equatable {
    var includeUI = false
    var compositeCursor = false
    var video = VideoOptions()
    var needsCursorWindow: Bool { includeUI == compositeCursor }
}
