import AppKit
import SwiftUI

struct ParachuteCanopy: View {
    let seconds: Double
    let wind: Double
    let lift: Double
    let inflation: Double

    private static let cloth = [Color(red: 0.22, green: 0.45, blue: 0.95), Color(red: 0.95, green: 0.97, blue: 1)]

    var body: some View {
        Canvas { context, _ in
            let canopy = SceneMotion.canopy(seconds: seconds, wind: wind, lift: lift, inflation: inflation)
            guard canopy.visible else { return }
            var lines = Path()
            for hem in canopy.lines {
                lines.move(to: hem)
                lines.addLine(to: canopy.harness)
            }
            context.stroke(lines, with: .color(.white.opacity(0.75)), lineWidth: 0.8)
            for (index, cell) in canopy.cells.enumerated() {
                let shape = Self.shape(cell)
                context.fill(shape, with: .color(Self.cloth[index % 2]))
                let light = Double(index) / Double(canopy.cells.count - 1)
                context.fill(shape, with: .color(.black.opacity(0.18 * light)))
            }
        }
        .frame(width: SceneMotion.canopySize.width, height: SceneMotion.canopySize.height)
        .accessibilityHidden(true)
    }

    static func shape(_ cell: SceneMotion.Cell) -> Path {
        Path { path in
            path.addLines(cell.left)
            if let end = cell.right.last { path.addQuadCurve(to: end, control: cell.hem) }
            for point in cell.right.dropLast().reversed() { path.addLine(to: point) }
            path.closeSubpath()
        }
    }
}

struct OnboardingParachute: View {
    @Binding var showsReadyMessage: Bool
    @State private var started: Date?
    @State private var landed = false
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        TimelineView(.animation(paused: landed || reduceMotion)) { timeline in
            let elapsed = landed ? .infinity : started.map(timeline.date.timeIntervalSince) ?? 0
            let flight = SceneMotion.flight(at: elapsed, reduceMotion: reduceMotion)
            ParachuteScene(flight: flight)
                .onChange(of: flight.stage(tile: 62).message, initial: true) { _, message in
                    if message { showsReadyMessage = true }
                }
        }
        .onAppear { started = .now }
        .task {
            guard (try? await Task.sleep(for: .seconds(6.6))) != nil else { return }
            landed = true
        }
    }
}

struct ParachuteScene: View {
    private static let landing = SceneMotion.flight(at: 0, reduceMotion: true).stage(tile: 62).icon_x
    let flight: SceneMotion.Flight

    var body: some View {
        let stage = flight.stage(tile: 62)
        ZStack {
            OnboardingSky(progress: 1)
                .scaleEffect(x: 1, y: 1.24, anchor: UnitPoint(x: 0.5, y: stage.sky_anchor))
                .opacity(stage.sky_opacity)
            OnboardingDock(approach: flight.approach, landed: flight.landed, isSettled: stage.settled) { tile in
                Color.clear.overlay { icon(flight.stage(tile: tile)) }
            }
            .offset(y: flight.dock_offset)
        }
    }

    private func icon(_ stage: SceneMotion.Stage) -> some View {
        Image(nsImage: NSApplication.shared.applicationIconImage)
            .resizable()
            .frame(width: 106, height: 106)
            .overlay {
                if stage.canopy_opacity > 0 {
                    ParachuteCanopy(seconds: flight.seconds, wind: flight.wind, lift: stage.lift, inflation: stage.inflation)
                        .offset(y: -112)
                        .opacity(stage.canopy_opacity)
                }
            }
            .rotationEffect(.degrees(stage.icon_turn))
            .scaleEffect(stage.icon_scale)
            .offset(x: stage.icon_x - Self.landing, y: flight.icon_offset - flight.dock_offset)
            .fixedSize()
            .accessibilityHidden(true)
    }
}
