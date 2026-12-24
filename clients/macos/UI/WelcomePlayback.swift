import SwiftUI

struct WelcomePlayback: View, Animatable {
    let url: URL
    let muted: Bool
    var animatableData: Double

    var playing: Bool { animatableData > 0 }

    var body: some View {
        WelcomeMovie(url: url, muted: muted, playing: playing).opacity(animatableData)
    }

    static func animation(shown: Bool, reduceMotion: Bool) -> Animation? {
        guard !reduceMotion else { return nil }
        let seconds = SceneMotion.movieSeconds
        return shown ? .easeOut(duration: seconds).delay(seconds) : .easeIn(duration: seconds)
    }
}

struct WelcomeBackdrop: View {
    let url: URL
    let shown: Bool
    let muted: Bool
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        WelcomePlayback(url: url, muted: muted, animatableData: shown ? 1 : 0)
            .allowsHitTesting(false)
            .accessibilityHidden(true)
            .animation(WelcomePlayback.animation(shown: shown, reduceMotion: reduceMotion), value: shown)
    }
}
