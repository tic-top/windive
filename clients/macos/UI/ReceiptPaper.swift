import SwiftUI

struct ReceiptFold {
    let longest: Double
    private(set) var folded: Double
    private(set) var top: Double?

    init(items: Int) {
        longest = SceneMotion.receiptLongest(items: items)
        folded = longest
    }

    mutating func scroll(_ layout: SceneMotion.Receipt, reduceMotion: Bool) {
        guard layout.height > 0 else { return }
        let seconds = SceneMotion.receiptSeconds(moved: layout.top - (top ?? layout.top))
        let next = SceneMotion.receiptFolded(remaining: layout.remaining, longest: longest, before: folded)
        withAnimation(reduceMotion || top == nil ? nil : .interpolatingSpring(mass: 1, stiffness: pow(2 * .pi / seconds, 2), damping: 4 * .pi / seconds)) {
            folded = next
        }
        top = layout.top
    }
}

struct ReceiptPaper: View, Animatable {
    let length: Double
    var folded: Double
    var remaining: Double

    var animatableData: AnimatablePair<Double, Double> {
        get { AnimatablePair(folded, remaining) }
        set { (folded, remaining) = (newValue.first, newValue.second) }
    }

    static let sheet = Color(red: 1, green: 0.995, blue: 0.97)

    var body: some View {
        Canvas { context, size in
            let offset = size.height - (length - remaining)
            context.addFilter(.shadow(color: .black.opacity(0.2), radius: 4))
            for pleat in SceneMotion.pleats(length: length, folded: folded, remaining: remaining).dropFirst() where pleat.height > 0 {
                let area = CGRect(x: 0, y: pleat.top + offset, width: size.width, height: pleat.height + 0.5)
                context.fill(Path(area), with: .color(Self.sheet))
                context.fill(Path(area), with: .linearGradient(
                    Gradient(colors: [.black.opacity(max(0, pleat.shade)), .black.opacity(max(0, pleat.shade / 2))]),
                    startPoint: CGPoint(x: 0, y: area.minY), endPoint: CGPoint(x: 0, y: area.maxY)))
                context.stroke(Path { $0.move(to: area.origin); $0.addLine(to: CGPoint(x: area.maxX, y: area.minY)) },
                               with: .color(.black.opacity(0.7 * abs(pleat.shade))), lineWidth: 0.5)
            }
        }
        .allowsHitTesting(false)
        .accessibilityHidden(true)
    }
}
