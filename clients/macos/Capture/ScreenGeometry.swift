import Foundation

enum OpenSkydiveError: LocalizedError {
    case message(String)

    var errorDescription: String? {
        switch self {
        case .message(let text): return text
        }
    }
}

struct ScreenGeometry {
    let width: Int
    let height: Int
    let displayBounds: CGRect
}
