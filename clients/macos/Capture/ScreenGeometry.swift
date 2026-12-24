import Foundation

enum OpenSkydiveError: LocalizedError {
    case message(String)
    case displayChanged

    var errorDescription: String? {
        switch self {
        case .message(let text): return text
        case .displayChanged: return UICore.text("notice.screenChanged")
        }
    }
}

struct ScreenGeometry {
    let width: Int
    let height: Int
    let displayBounds: CGRect
}
