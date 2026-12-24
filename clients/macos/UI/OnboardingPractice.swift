import AppKit
import SwiftUI

typealias PracticePerform = (UICore.PracticeAction) -> Void

enum PracticeInk {
    static let text = Color(white: 0.14)
    static let faint = Color(white: 0.45)
    static let line = Color(white: 0.86)
    static let paper = Color.white
}

struct OnboardingPractice: View {
    let page: UICore.Practice.Page
    let perform: PracticePerform

    var body: some View {
        Group {
            switch page {
            case .expense(let page): OnboardingExpenseForm(page: page, perform: perform)
            case .calendar(let page): OnboardingCalendar(page: page, perform: perform)
            case .podcast(let page): OnboardingPodcast(page: page, perform: perform)
            case .ledger(let page): OnboardingDuplicates(page: page, perform: perform)
            }
        }
        .foregroundStyle(PracticeInk.text)
        .environment(\.colorScheme, .light)
        .padding(.horizontal, 28)
        .padding(.top, 32)
        .padding(.bottom, 14)
    }
}

struct PracticeCard: ViewModifier {
    func body(content: Content) -> some View {
        content
            .background(PracticeInk.paper)
            .clipShape(RoundedRectangle(cornerRadius: 12, style: .continuous))
            .shadow(color: .black.opacity(0.18), radius: 14, y: 6)
    }
}

struct CompactPracticeButtonStyle: ButtonStyle {
    @Environment(\.isEnabled) private var enabled

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .font(.system(size: 13, weight: .medium))
            .foregroundStyle(Color(white: 0.12))
            .padding(.horizontal, 12)
            .frame(height: 26)
            .background(Color(white: 0.92), in: RoundedRectangle(cornerRadius: 6, style: .continuous))
            .opacity(enabled ? configuration.isPressed ? 0.7 : 1 : 0.55)
    }
}

struct PracticeActionStyle: ButtonStyle {
    var prominent = true
    var cornerRadius: CGFloat = 8
    @Environment(\.isEnabled) private var enabled

    func makeBody(configuration: Configuration) -> some View {
        let filled = prominent && enabled
        configuration.label
            .font(.system(size: 14, weight: .semibold))
            .foregroundStyle(filled ? .white : Color(white: enabled ? 0.14 : 0.42))
            .padding(.horizontal, 14)
            .frame(height: 34)
            .background(filled ? Color(red: 0.06, green: 0.45, blue: 0.32) : Color(white: 0.92),
                        in: RoundedRectangle(cornerRadius: cornerRadius, style: .continuous))
            .opacity(configuration.isPressed ? 0.7 : 1)
    }
}

struct PracticeSuggestion: View {
    let heading: String
    let practice: UICore.Practice
    let send: (String) -> Void

    var body: some View {
        Group {
            if practice.suggested {
                Button { send(practice.phrase) } label: { SuggestionText(heading: heading) }
                    .buttonStyle(.plain)
                    .accessibilityHint(practice.hint)
                    .onHover { ($0 ? NSCursor.pointingHand : .arrow).set() }
            } else {
                Text(heading)
            }
        }
        .overlay(alignment: .trailing) {
            if practice.achieved {
                ReadyCheckmark()
                    .offset(x: 28)
                    .accessibilityElement()
                    .accessibilityLabel(practice.achievedLabel)
            }
        }
        .lineLimit(1)
        .minimumScaleFactor(0.5)
        .padding(.horizontal, 12)
    }
}

struct SuggestionText: View {
    let heading: String
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        Text(heading).overlay(alignment: .bottom) {
            TimelineView(.animation(paused: reduceMotion)) { time in
                SuggestionUnderline()
                    .stroke(.secondary, style: StrokeStyle(lineWidth: 2, lineCap: .round, dash: [0.1, 6],
                                                           dashPhase: reduceMotion ? 0 : -time.date.timeIntervalSinceReferenceDate * 6))
                    .frame(height: 2)
                    .offset(y: 3)
            }
        }
    }
}

struct SuggestionUnderline: Shape {
    func path(in rect: CGRect) -> Path {
        Path { path in
            path.move(to: CGPoint(x: rect.minX, y: rect.midY))
            path.addLine(to: CGPoint(x: rect.maxX, y: rect.midY))
        }
    }
}

struct PracticeScroll<Content: View>: View {
    let height: Double
    @Binding var at: Double
    @ViewBuilder let content: Content
    static var gutter: CGFloat { 12 }

    var body: some View {
        GeometryReader { proxy in
            content
                .frame(width: max(0, proxy.size.width - Self.gutter), height: height, alignment: .top)
                .offset(y: -at)
                .frame(width: proxy.size.width, height: proxy.size.height, alignment: .topLeading)
                .clipped()
                .contentShape(Rectangle())
                .background(ScrollbarInput { delta, precise in
                    move(.wheel(delta: delta, precise: precise), container: proxy.size.height)
                })
                .overlay(alignment: .topTrailing) {
                    OnboardingScrollbar(container: proxy.size.height, content: height, at: at) { move($0, container: proxy.size.height) }
                }
        }
    }

    @discardableResult
    private func move(_ move: UICore.Scrollbar.Move, container: Double) -> Double? {
        guard container > 0, let bar = UICore.scroll(container: container, content: height, inset: OnboardingScrollbar.inset, at: at, move) else { return nil }
        at = bar.at
        return bar.grab
    }
}

struct OnboardingScrollbar: View {
    static let inset = 4.0
    let container: Double
    let content: Double
    let at: Double
    let move: (UICore.Scrollbar.Move) -> Double?
    @State private var grab: Double?

    var body: some View {
        if container > 0, let bar = UICore.scroll(container: container, content: content, inset: Self.inset, at: at), bar.visible {
            ZStack(alignment: .top) {
                Color.clear
                Capsule().fill(.black.opacity(0.28)).frame(width: 6, height: bar.thumb).offset(y: bar.offset)
            }
            .frame(width: 12, height: container - 2 * Self.inset)
            .contentShape(Rectangle())
            .gesture(DragGesture(minimumDistance: 0)
                .onChanged { drag in
                    if let grab { _ = move(.drag(y: drag.location.y, grab: grab)) } else { grab = move(.press(y: drag.location.y)) }
                }
                .onEnded { _ in grab = nil })
            .padding(.vertical, Self.inset)
            .accessibilityElement()
            .accessibilityLabel(UICore.text("setup.practice.scrollbar"))
            .accessibilityValue("\(Int(bar.percent))%")
            .accessibilityAdjustableAction { direction in
                _ = move(.wheel(delta: direction == .increment ? -3 : 3, precise: false))
            }
        }
    }
}

struct ScrollbarInput: NSViewRepresentable {
    let scroll: (Double, Bool) -> Void

    final class Control: NSView {
        var scroll: ((Double, Bool) -> Void)?
        private var monitor: Any?

        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            if let monitor { NSEvent.removeMonitor(monitor) }
            monitor = nil
            guard window != nil else { return }
            monitor = NSEvent.addLocalMonitorForEvents(matching: .scrollWheel) { [weak self] event in
                guard let self, event.window === window, bounds.contains(convert(event.locationInWindow, from: nil)) else { return event }
                scroll?(event.scrollingDeltaY, event.hasPreciseScrollingDeltas)
                return nil
            }
        }
    }

    func makeNSView(context: Context) -> Control { Control() }
    func updateNSView(_ view: Control, context: Context) { view.scroll = scroll }
}
