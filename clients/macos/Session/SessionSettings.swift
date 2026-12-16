import Foundation

enum Reasoning: String, CaseIterable, Identifiable {
    case low, medium, high
    var id: String { rawValue }
}

struct RealtimeCaptureOptions: Equatable {
    var includeUI = false
    var compositeCursor = false
    var needsCursorWindow: Bool { includeUI == compositeCursor }
}
