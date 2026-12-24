import SwiftUI

struct ReadyMessage: ViewModifier {
    let shown: Bool
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    func body(content: Content) -> some View {
        let visible = shown || reduceMotion, message = SceneMotion.message
        content
            .opacity(visible ? 1 : 0)
            .offset(y: visible ? 0 : message.rise)
            .accessibilityHidden(!visible)
            .animation(reduceMotion ? nil : .spring(response: message.response, dampingFraction: 1), value: visible)
    }
}

struct OnboardingWords<Page: Hashable, Content: View>: View {
    let page: Page
    let returning: @MainActor () -> Bool
    @ViewBuilder let content: Content
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        let height = SceneMotion.height(of: .words)
        ZStack {
            content
                .frame(maxWidth: .infinity)
                .frame(height: height)
                .transition(OnboardingContentTransition(height: height, reduceMotion: reduceMotion, returning: returning))
                .id(page)
        }
        .animation(OnboardingContentTransition.animation(.arriving, returning: returning(), reduceMotion: reduceMotion), value: page)
        .frame(height: height)
        .mask(LinearGradient(stops: [.init(color: .black, location: SceneMotion.wordsFade), .init(color: .clear, location: 1)],
                             startPoint: .top, endPoint: .bottom))
    }
}
