import AppKit
import SwiftUI
import UniformTypeIdentifiers

enum PermissionIcon {
    case screenRecording, deviceControl

    static var deviceControlType: UTType? {
        let page = if #available(macOS 27.3, *) { "privacy-autonomous-control" } else { "privacy-accessibility" }
        return UTType("com.apple.settings.PrivacySecurity.extension.\(page)")
    }

    private static var grows: Bool { if #available(macOS 27, *) { true } else { false } }
    static var widest: CGFloat { grows ? 48 : 59 }

    var side: CGFloat {
        switch self {
        case .screenRecording: Self.grows ? 41 : 44
        case .deviceControl: Self.widest
        }
    }

    var image: Image {
        switch self {
        case .screenRecording: return Image(systemName: "rectangle.dashed.badge.record")
        case .deviceControl:
            guard let type = Self.deviceControlType else { return Image(systemName: "hand.tap") }
            let icon = NSWorkspace.shared.icon(for: type)
            icon.size = CGSize(width: 48, height: 48)
            return Image(nsImage: icon)
        }
    }
}
