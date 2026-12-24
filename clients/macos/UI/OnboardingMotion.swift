import SwiftUI

struct OnboardingContentTransition: Transition {
    let height: Double
    let reduceMotion: Bool
    let returning: @MainActor () -> Bool

    static func animation(_ phase: VisualMotion.Phase, returning: Bool, reduceMotion: Bool) -> Animation {
        let spring = VisualMotion.contentSpring(phase, returning: returning, reduceMotion: reduceMotion)
        return .spring(response: spring.response, dampingFraction: 1).delay(spring.delay)
    }

    func body(content: Content, phase: TransitionPhase) -> some View {
        let look = VisualMotion.content(phase.motionPhase, returning: returning(), height: height, reduceMotion: reduceMotion)
        content
            .scaleEffect(look.scale)
            .blur(radius: look.blur)
            .opacity(look.opacity)
            .offset(y: look.offset)
            .transaction { transaction in
                guard phase == .didDisappear, transaction.animation != nil else { return }
                transaction.animation = Self.animation(.leaving, returning: returning(), reduceMotion: reduceMotion)
            }
            .accessibilityHidden(phase == .didDisappear)
            .allowsHitTesting(phase != .didDisappear)
    }
}

private extension TransitionPhase {
    var motionPhase: VisualMotion.Phase {
        switch self {
        case .willAppear: .arriving
        case .identity: .shown
        case .didDisappear: .leaving
        }
    }
}

struct OnboardingEntrance: ViewModifier {
    let delay: Double?
    @State private var appeared = false
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    func body(content: Content) -> some View {
        let still = reduceMotion || delay == nil
        let shown = appeared || still
        let delay = delay ?? 0
        let timings = VisualMotion.timings
        content
            .animation(still ? nil : .easeOut(duration: timings.entrance_fade).delay(delay)) { $0.opacity(shown ? 1 : 0) }
            .animation(still ? nil : .spring(response: timings.entrance_response, dampingFraction: 1)
                .delay(delay - timings.entrance_lead)) { $0.offset(y: shown ? 0 : timings.entrance_distance) }
            .onAppear { appeared = true }
    }
}

extension AnyTransition {
    static func onboardingButtons(reduceMotion: Bool) -> AnyTransition {
        guard !reduceMotion else { return .identity }
        let timings = VisualMotion.timings
        return .asymmetric(
            insertion: .opacity.animation(.easeOut(duration: timings.button_in).delay(timings.button_in_delay)),
            removal: .opacity.animation(.easeIn(duration: timings.button_out)))
    }
}

struct OnboardingCapsuleButtonStyle: ButtonStyle {
    let prominent: Bool
    var width: CGFloat?
    @Environment(\.isEnabled) private var enabled

    func makeBody(configuration: Configuration) -> some View {
        let look = VisualMotion.capsule(prominent: prominent, enabled: enabled, pressed: configuration.isPressed)
        configuration.label
            .font(.system(size: 13))
            .foregroundStyle((look.filled ? Color.white : .primary).opacity(look.label))
            .padding(.horizontal, width == nil ? 15 : 0)
            .frame(width: width, height: 28)
            .background {
                Capsule(style: .continuous)
                    .fill((look.filled ? Color.accentColor : .primary).opacity(look.fill))
                    .shadow(color: .accentColor.opacity(look.shadow), radius: 5, y: 1)
            }
            .contentShape(Capsule(style: .continuous))
            .opacity(look.opacity)
    }
}

struct ReadyCheckmark: View {
    @State private var drawn = false
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        let timings = VisualMotion.timings
        Path { $0.addLines(VisualMotion.checkmark) }
            .trim(from: 0, to: drawn || reduceMotion ? 1 : 0)
            .stroke(style: StrokeStyle(lineWidth: timings.checkmark_stroke, lineCap: .round, lineJoin: .round))
            .frame(width: 20, height: 20)
            .accessibilityHidden(true)
            .task {
                guard !reduceMotion else { return }
                try? await Task.sleep(for: .seconds(timings.checkmark_delay))
                guard !Task.isCancelled else { return }
                withAnimation(.spring(response: timings.checkmark_response, dampingFraction: 1)) { drawn = true }
            }
    }
}
