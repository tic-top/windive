import AppKit
import AVFoundation
import CoreMedia

@MainActor
enum ProbeLauncher {
    static func launchIfRequested() -> Bool {
        if CommandLine.arguments.dropFirst().elementsEqual(["--login-helper-probe"]) {
            do {
                let helper = try CodexCLIExecutableLocator.locate()
                print("PASS \(helper.application.lastPathComponent) / \(helper.executable.lastPathComponent)")
                exit(EXIT_SUCCESS)
            } catch {
                print(error.localizedDescription)
                exit(EXIT_FAILURE)
            }
        }
        if CommandLine.arguments.contains("--exclusion-probe") {
            Task {
                do {
                    try await MacExclusionProbe().run()
                    exit(EXIT_SUCCESS)
                } catch {
                    print("Exclusion probe failed: \(error.localizedDescription)")
                    exit(EXIT_FAILURE)
                }
            }
            return true
        }
        if CommandLine.arguments.contains("--tailrtc-audio-probe") {
            Task {
                do {
                    try await MacSpeechProbe.checkTailRtc(video: CommandLine.arguments.contains("--test-pattern"))
                    exit(EXIT_SUCCESS)
                } catch {
                    print("Windive RTC voice probe failed: \(error.localizedDescription)")
                    exit(EXIT_FAILURE)
                }
            }
            return true
        }
        if CommandLine.arguments.contains("--voice-probe") {
            do {
                try SyntheticAudioDevice.probe()
                let speech = try MacSpeechProbe()
                try TailRtcInput.probe(speech.device)
                print("PASS synthetic PCM, resampling, mute and resume")
                exit(EXIT_SUCCESS)
            } catch {
                print("Voice probe failed: \(error.localizedDescription)")
                exit(EXIT_FAILURE)
            }
        }
        let replay = CommandLine.arguments.contains("--session-replay")
        if replay || CommandLine.arguments.contains("--window-probe") {
            Task {
                do {
                    try await MacWindowProbe().run(replay: replay)
                    exit(EXIT_SUCCESS)
                } catch {
                    print("Window probe failed: \(error)")
                    exit(EXIT_FAILURE)
                }
            }
            return true
        }
        if let flag = CommandLine.arguments.firstIndex(of: "--reservation-probe"), CommandLine.arguments.indices.contains(flag + 1) {
            Task { @MainActor in
                do {
                    try await ReservationConnectionProbe.run(CommandLine.arguments[flag + 1])
                    exit(EXIT_SUCCESS)
                } catch {
                    print("Reservation probe failed: \(error)")
                    exit(EXIT_FAILURE)
                }
            }
            return true
        }
        if CommandLine.arguments.contains("--reconnect-probe") {
            Task { @MainActor in
                do {
                    try await ReconnectProbe.run()
                    exit(EXIT_SUCCESS)
                } catch {
                    print("Reconnect probe failed: \(error)")
                    exit(EXIT_FAILURE)
                }
            }
            return true
        }
        if CommandLine.arguments.contains("--history-probe") {
            do {
                try RealtimeHistory.probe()
                try SessionProbe.probeLifecycle()
                exit(EXIT_SUCCESS)
            } catch {
                print("History probe failed: \(error)")
                exit(EXIT_FAILURE)
            }
        }
        if CommandLine.arguments.contains("--inspection-probe") {
            do {
                print("PASS \(try RealtimeInspection.probeFixtures()) inspection fixture calls")
                exit(EXIT_SUCCESS)
            } catch {
                print("Inspection probe failed: \(error)")
                exit(EXIT_FAILURE)
            }
        }
        if CommandLine.arguments.contains("--equivalence-probe") {
            Task {
                do {
                    try await EquivalenceProbe.main(CommandLine.arguments)
                    exit(EXIT_SUCCESS)
                } catch {
                    print("Equivalence probe failed: \(error)")
                    exit(EXIT_FAILURE)
                }
            }
            return true
        }
        if CommandLine.arguments.contains("--commands-probe") {
            do {
                try CommandCore.probe()
                exit(EXIT_SUCCESS)
            } catch {
                print("Commands probe failed: \(error)")
                exit(EXIT_FAILURE)
            }
        }
        if CommandLine.arguments.contains("--settings-probe") {
            Task {
                do {
                    try await SettingsProbe.run()
                    exit(EXIT_SUCCESS)
                } catch {
                    print("Settings probe failed: \(error.localizedDescription)")
                    exit(EXIT_FAILURE)
                }
            }
            return true
        }
        if let flag = CommandLine.arguments.firstIndex(of: "--ui-snapshots") {
            let arguments = CommandLine.arguments
            guard flag + 1 < arguments.count else {
                print("Usage: OpenSkydive --ui-snapshots <dir>")
                exit(EXIT_FAILURE)
            }
            do {
                try UISnapshots.run(into: URL(fileURLWithPath: arguments[flag + 1]))
                exit(EXIT_SUCCESS)
            } catch {
                print("UI snapshots failed: \(error)")
                exit(EXIT_FAILURE)
            }
        }
        if CommandLine.arguments.contains("--keyboard-probe") {
            Task { @MainActor in
                do {
                    try await VirtualKeyboardProbe.run()
                    exit(EXIT_SUCCESS)
                } catch {
                    print("Keyboard probe failed: \(error.localizedDescription)")
                    exit(EXIT_FAILURE)
                }
            }
            return true
        }
        if CommandLine.arguments.contains("--permissions-probe") {
            Task {
                do {
                    try await SetupPermissionProbe.run()
                    exit(EXIT_SUCCESS)
                } catch {
                    print("Permissions probe failed: \(error)")
                    exit(EXIT_FAILURE)
                }
            }
            return true
        }
        if let flag = CommandLine.arguments.firstIndex(of: "--mac-probe") {
            let part = CommandLine.arguments.dropFirst(flag + 1).first
            Task {
                do {
                    try await MacProbe.run(part)
                    exit(EXIT_SUCCESS)
                } catch {
                    print("Mac probe failed: \(error)")
                    exit(EXIT_FAILURE)
                }
            }
            return true
        }
        if CommandLine.arguments.contains("--action-probe") {
            Task {
                do {
                    try await RealtimeProbe.checkActions()
                    exit(0)
                } catch {
                    print(error.localizedDescription)
                    exit(1)
                }
            }
            return true
        }
        if CommandLine.arguments.contains("--input-protection-probe") {
            Task {
                do {
                    try await RealtimeInputProbe.checkKeyboardProtection()
                    exit(EXIT_SUCCESS)
                } catch {
                    print(error.localizedDescription)
                    exit(EXIT_FAILURE)
                }
            }
            return true
        }
        if CommandLine.arguments.contains("--ink-benchmark") {
            do {
                try RealtimeAnnotations.benchmark()
                exit(EXIT_SUCCESS)
            } catch {
                print("Ink benchmark failed: \(error.localizedDescription)")
                exit(EXIT_FAILURE)
            }
        }
        if CommandLine.arguments.contains("--encoder-probe") {
            do {
                try RealtimeProbe.checkEncoder()
                exit(0)
            } catch {
                print(error.localizedDescription)
                exit(1)
            }
        }
        if CommandLine.arguments.contains("--capture-only") {
            Task {
                do {
                    let marker = MacExclusionProbe.panel(small: true)
                    defer { marker.close() }
                    try await CaptureBenchmark.benchmark()
                    exit(0)
                } catch {
                    print(error.localizedDescription)
                    exit(1)
                }
            }
            return true
        }
        if CommandLine.arguments.contains("--capture-probe") {
            Task {
                let marker = MacExclusionProbe.panel(small: true)
                defer { marker.close() }
                let pointer = RealtimePointer()
                defer { pointer.reset() }
                let video = VideoOptions(matchesDisplay: UserDefaults.standard.bool(forKey: "skydive.displayFrameRate"))
                let options = RealtimeCaptureOptions(compositeCursor: CommandLine.arguments.contains("--composite-cursor"),
                                                     video: video)
                let capture = RealtimeScreenCapture(peer: SkydiveRealtimePeer(), options: options)
                do {
                    try await capture.start(cursorID: options.needsCursorWindow ? try pointer.prepareWindow() : nil)
                    _ = try await capture.waitForFrame()
                    let before = capture.admittedFrames
                    let application = try SessionProbe.voiceControl()
                    capture.updateSubmission(application.updateControl(.focus))
                    try await Task.sleep(for: .milliseconds(250))
                    guard capture.admittedFrames == before else { throw OpenSkydiveError.message("暂停期间仍有帧通过。") }
                    capture.updateSubmission(application.updateControl(.blur))
                    guard capture.inputGeometry == nil else { throw OpenSkydiveError.message("恢复时仍可使用暂停前的画面。") }
                    _ = try await capture.waitForFrame(after: CMClockGetTime(CMClockGetHostTimeClock()))
                    try await Task.sleep(for: .seconds(4))
                    guard capture.inputGeometry != nil, capture.admittedFrames > before else {
                        throw OpenSkydiveError.message("恢复后未采集到新画面。")
                    }
                    await capture.stop()
                    let intervals = capture.frameIntervalsMS.sorted()
                    print("frames=\(capture.frameSequence)")
                    print("admitted=\(capture.admittedFrames) paused=0 resumed=\(capture.admittedFrames > before)")
                    guard !intervals.isEmpty else { exit(EXIT_FAILURE) }
                    print("pts_p50_ms=\(intervals[(intervals.count - 1) / 2]) pts_p95_ms=\(intervals[Int(ceil(Double(intervals.count) * 0.95)) - 1])")
                    exit(EXIT_SUCCESS)
                } catch {
                    await capture.stop()
                    print(error.localizedDescription)
                    exit(EXIT_FAILURE)
                }
            }
            return true
        }
        if CommandLine.arguments.contains("--check-permissions") {
            Task {
                if CommandLine.arguments.contains("--request-microphone") {
                    _ = await SessionController.requestMicrophone()
                }
                print("capture=\(Desktop.canCapture) control=\(Desktop.canControl) microphone=\(SessionController.microphoneStatus == .authorized)")
                exit(EXIT_SUCCESS)
            }
            return true
        }
        if CommandLine.arguments.contains("--realtime-probe") && CommandLine.arguments.contains("--reconnect-pattern") {
            Task {
                do {
                    guard CommandLine.arguments.contains("--test-pattern") else {
                        throw OpenSkydiveError.message("请使用 --test-pattern，每次只选择一种测试。")
                    }
                    try await LiveReconnectProbe.run()
                    exit(EXIT_SUCCESS)
                } catch {
                    FileHandle.standardError.write(Data("\(error.localizedDescription)\n".utf8))
                    exit(EXIT_FAILURE)
                }
            }
            return true
        }
        if CommandLine.arguments.contains("--realtime-probe") {
            Task {
                let peer = SkydiveRealtimePeer()
                do {
                    let inputProbe = CommandLine.arguments.contains("--test-pattern")
                    let modes = CommandLine.arguments.filter { $0.hasSuffix("-pattern") && $0 != "--test-pattern" }
                    guard modes.isEmpty || (modes.count == 1 && inputProbe) else {
                        throw OpenSkydiveError.message("请使用 --test-pattern，每次只选择一种测试。")
                    }
                    let speech = modes.first == "--voice-pattern" || modes.first == "--voice-window-pattern" || modes.first == "--voice-session-pattern"
                        ? try MacSpeechProbe() : nil
                    if inputProbe && speech == nil { try peer.prepareOffer(sendAudio: false) }
                    let credentials = CommandLine.arguments.contains("--anonymous") || !SkydiveRealtimeSignal.current.usesChatGPTSession
                        ? nil : try await ChatGPTSession.read()
                    let connectionStart = ContinuousClock.now
                    let ink = !CommandLine.arguments.contains("--without-ink")
                    guard ink || ["--canvas-pattern", "--canvas-list-pattern", "--label-pattern", "--inspect-pattern"].contains(modes.first ?? "") else {
                        throw OpenSkydiveError.message("--without-ink 仅用于画布、标签或高清检查测试。")
                    }
                    try await peer.connect(credentials: credentials, sendVideo: inputProbe, syntheticDevice: speech?.device, ink: ink, guidance: [:]) {
                        print($0)
                        fflush(stdout)
                    }
                    print("metric connect \(RealtimeTrace.milliseconds(connectionStart.duration(to: .now)))")
                    if inputProbe {
                        if modes.first == "--session-pattern" || modes.first == "--voice-session-pattern" {
                            try await MacWindowProbe().run(peer: peer, speech: speech, session: true)
                            exit(EXIT_SUCCESS)
                        } else if modes.first == "--window-pattern" || modes.first == "--voice-window-pattern" {
                            try await MacWindowProbe().run(peer: peer, speech: speech)
                        } else if modes.first == "--display-pattern" || modes.first == "--portrait-pattern" {
                            try await MacDisplayProbe.run(peer, portrait: modes.first == "--portrait-pattern")
                        } else {
                            try await RealtimeProbe.run(peer, speech: speech)
                        }
                    }
                    if inputProbe { await peer.closeAndWait() }
                    else { peer.close() }
                    exit(EXIT_SUCCESS)
                } catch {
                    peer.close()
                    FileHandle.standardError.write(Data("\(error.localizedDescription)\n".utf8))
                    exit(EXIT_FAILURE)
                }
            }
            return true
        }
        return false
    }
}
