import AVFoundation
import SwiftUI

@MainActor
final class PracticePlayer: ObservableObject {
    @Published private(set) var playhead: Double?
    @Published private(set) var failed = false
    private var player: AVAudioPlayer?
    private var watch: Task<Void, Never>?
    var playing: Bool { player != nil }

    func play(from start: Double, to end: Double) {
        stop()
        guard let wav = UICore.recording?.wav, let player = try? AVAudioPlayer(data: wav) else { failed = true; return }
        player.currentTime = start
        guard player.play() else { failed = true; return }
        self.player = player
        playhead = start
        watch = Task { [weak self] in
            while !Task.isCancelled, let self, let player = self.player, player.isPlaying, player.currentTime < end {
                self.playhead = player.currentTime
                try? await Task.sleep(for: .milliseconds(32))
            }
            guard !Task.isCancelled else { return }
            self?.stop()
        }
    }

    func stop() {
        watch?.cancel()
        watch = nil
        player?.stop()
        player = nil
        playhead = nil
        failed = false
    }
}

struct OnboardingPodcast: View {
    let page: UICore.Practice.Podcast
    let perform: PracticePerform
    @StateObject private var player = PracticePlayer()
    private let gold = Color(red: 1, green: 0.77, blue: 0.19)
    private let height: CGFloat = 94
    private let handle: CGFloat = 18

    var body: some View {
        VStack(spacing: 18) {
            HStack(spacing: 8) {
                Image(systemName: "waveform").foregroundStyle(gold)
                Text(page.title).font(.system(size: 13, weight: .semibold))
                Spacer()
            }
            GeometryReader { proxy in strip(width: proxy.size.width - 2 * handle).padding(.horizontal, handle) }
                .frame(height: height + 24)
            HStack(spacing: 10) {
                Button {
                    if player.playing { player.stop() } else { player.play(from: page.start, to: page.end) }
                } label: {
                    Label(UICore.text(player.playing ? "setup.practice.podcast.stop" : "setup.practice.podcast.play"),
                          systemImage: player.playing ? "stop.fill" : "play.fill")
                }
                .buttonStyle(PracticeActionStyle(prominent: false))
                Text(player.failed ? UICore.text("setup.practice.podcast.silent") : page.warning ?? "")
                    .font(.system(size: 13)).foregroundStyle(gold)
                Spacer()
                Button(page.save.title) { change(.save) }
                    .buttonStyle(PracticeActionStyle()).disabled(!page.save.enabled)
            }
        }
        .padding(18)
        .foregroundStyle(.white)
        .background(Color(white: 0.12), in: RoundedRectangle(cornerRadius: 12, style: .continuous))
        .frame(maxHeight: .infinity)
        .onDisappear { player.stop() }
    }

    private func change(_ action: UICore.PracticeAction) {
        player.stop()
        perform(action)
    }

    private func strip(width: CGFloat) -> some View {
        let start = page.start / page.total * width, end = page.end / page.total * width
        return VStack(spacing: 8) {
            ZStack(alignment: .topLeading) {
                Canvas { context, size in
                    let bars = UICore.recording?.bars ?? []
                    for (index, bar) in bars.enumerated() {
                        let x = (Double(index) + 0.5) / Double(bars.count) * size.width
                        let tall = max(2, bar * size.height)
                        let shape = Path(roundedRect: CGRect(x: x - 1, y: (size.height - tall) / 2, width: 2, height: tall), cornerRadius: 1)
                        context.fill(shape, with: .color(.white.opacity(x >= start && x <= end ? 1 : 0.28)))
                    }
                }
                .frame(width: width, height: height)
                .accessibilityElement()
                .accessibilityLabel(page.waveform)
                Rectangle().stroke(gold, lineWidth: 2).frame(width: max(0, end - start), height: height).offset(x: start)
                    .allowsHitTesting(false)
                if let playhead = player.playhead {
                    Color.white.frame(width: 2, height: height).offset(x: playhead / page.total * width).allowsHitTesting(false)
                }
                grip(.start, label: "setup.practice.podcast.start", value: page.startValue, width: width).offset(x: start - handle)
                grip(.end, label: "setup.practice.podcast.end", value: page.endValue, width: width).offset(x: end)
            }
            .coordinateSpace(name: "waveform")
            ZStack(alignment: .topLeading) {
                Color.clear
                ForEach(page.marks, id: \.at) { mark in
                    Text(mark.label).font(.system(size: 10)).monospacedDigit().foregroundStyle(.white.opacity(0.6))
                        .frame(width: 30).offset(x: mark.at / page.total * width - 15)
                }
            }
            .frame(height: 12)
        }
        .frame(width: width)
    }

    private func grip(_ edge: UICore.PracticeAction.Edge, label: String, value: String, width: CGFloat) -> some View {
        RoundedRectangle(cornerRadius: 4).fill(gold)
            .overlay { Capsule().fill(.black.opacity(0.55)).frame(width: 3, height: 26) }
            .frame(width: handle, height: height)
            .contentShape(Rectangle())
            .gesture(DragGesture(minimumDistance: 0, coordinateSpace: .named("waveform"))
                .onChanged { change(.drag(edge: edge, x: $0.location.x, width: width)) })
            .accessibilityElement()
            .accessibilityLabel(UICore.text(label))
            .accessibilityValue(value)
            .accessibilityAdjustableAction { change(.nudge(edge: edge, later: $0 == .increment)) }
    }
}
