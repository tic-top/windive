import AppKit

@MainActor
enum SettingsProbe {
    static func run() async throws {
        print("PASS \(try SettingsCore.probeFixtures()) settings fixture calls")
        try persistence()
        try DeveloperProbe.run()
        try registration()
        try await helper()
    }

    private static func check(_ passed: Bool, _ message: String) throws {
        guard passed else { throw OpenSkydiveError.message(message) }
    }

    private static func persistence() throws {
        let suite = "OpenSkydive.settings-probe.\(UUID().uuidString)"
        guard let defaults = UserDefaults(suiteName: suite) else { throw OpenSkydiveError.message("No probe defaults") }
        defer { defaults.removePersistentDomain(forName: suite) }
        defaults.set("old", forKey: "skydive.modelName")
        defaults.set("low", forKey: "skydive.reasoning")
        let first = SettingsStore(arguments: [])
        first.open(defaults, existing: true)
        try check(first.string(.open) == "⌃Space" && first.string(.reasoning) == "xhigh" && defaults.object(forKey: "skydive.modelName") == nil,
                  "First launch keeps the old shortcut and drops retired keys")
        for (existing, reasoning, open) in [(false, "xhigh", "⌥Space"), (true, "medium", "⌃Space")] {
            let name = "\(suite).\(existing)"
            guard let installed = UserDefaults(suiteName: name) else { throw OpenSkydiveError.message("No probe defaults") }
            defer { installed.removePersistentDomain(forName: name) }
            let store = SettingsStore(arguments: [])
            store.open(installed, existing: existing)
            try check(store.string(.reasoning) == reasoning && store.string(.open) == open, "Install \(existing) starts with \(reasoning)")
            try store.change(.reasoning, to: "max")
            store.open(installed, existing: existing)
            try check(store.string(.reasoning) == "max", "A later launch reset the reasoning level")
        }
        try first.change(.customInstructions, to: "Answer in Chinese")
        try first.change(.saveFolder, to: "/Volumes/Work")
        try first.change(.mouseSpeed, to: "fast")
        try first.change(.reasoning, to: "low")
        try first.change(.offerInk, to: false)
        try first.change(.inkSpeed, to: 0.5)
        try first.change(.inkSmoothing, to: 0.25)
        try first.change(.inkTools, to: ["pen", "text1"])
        try check(!first.recording.enabled && first.recording.microphone && first.recording.trailingSeconds == 0.5 &&
                  !first.recording.rotate && first.recording.rotationMinutes == 5, "Recording defaults")
        try first.change(.saveVideo, to: true)
        try first.change(.saveVoiceAudio, to: false)
        try first.change(.videoFolder, to: "/Volumes/Work")
        try first.change(.recordingTrailing, to: 90)
        try first.change(.rotateVideoFiles, to: true)
        try first.change(.recordingRotation, to: 12)
        try first.change(.open, to: ["keyCode": 1, "modifiers": 0x1e0000, "key": "S"])
        try first.change(.stop, to: nil)
        let second = SettingsStore(arguments: [])
        second.open(defaults, existing: true)
        try check(second.string(.customInstructions) == "Answer in Chinese" && second.string(.saveFolder) == "/Volumes/Work" &&
                  second.string(.mouseSpeed) == "fast" && second.string(.reasoning) == "low" && !second.flag(.offerInk) &&
                  second.number(.inkSpeed) == 0.5 && second.number(.inkSmoothing) == 0.25 && second.names(.inkTools) == ["pen", "text1"] &&
                  second.string(.open) == "⌃⌥⇧⌘S" && second.string(.stop) == "None", "Settings did not survive a restart")
        try check(second.recording == RecordingCore.Options(enabled: true, microphone: false, folder: "/Volumes/Work", trailingSeconds: 60,
                                                            rotate: true, rotationMinutes: 12) &&
                  defaults.double(forKey: "skydive.recordingTrailingSeconds") == 60, "Recording options did not survive a restart")
        let encoded = defaults.data(forKey: "skydive.launcherShortcut").flatMap { try? JSONSerialization.jsonObject(with: $0) }
        try check((encoded as? [String: Any])?["keyCode"] as? Int == 1 && defaults.string(forKey: "skydive.systemPrompt") == "Answer in Chinese",
                  "Official key names and shortcut encoding")
        try check(second.choose(.reasoning, number: 5) && second.string(.reasoning) == "max" &&
                  second.choose(.reasoning, number: 1, repeated: true) && second.string(.reasoning) == "max" &&
                  !second.choose(.reasoning, number: 6) && !second.choose(.reasoning, number: 0) &&
                  second.choose(.reasoning, number: 1) && second.string(.reasoning) == "low", "Command digits choose the reasoning level")
        do {
            try second.change(.mouseSpeed, to: "warp")
            throw OpenSkydiveError.message("Invalid mouse speed was stored")
        } catch let failure as SettingsCore.Failure {
            try check(failure.code == "rejected" && second.string(.mouseSpeed) == "fast", "Rejected value changed a setting")
        }
        let body = try SkydiveRealtimeSignal.Offer(transport: .init(sdp: "v=0")).body(guidance: second.guidance)
        let session = (try JSONSerialization.jsonObject(with: body) as? [String: Any])?["session"] as? [String: Any]
        try check(session?["context"] as? String ==
                  "\nDefault save folder: \"/Volumes/Work\"\n\nUser's custom instructions:\nAnswer in Chinese",
                  "The offer carries the stored instructions and save folder")
        try second.change(.saveFolder, to: nil)
        try check(second.string(.saveFolder).hasSuffix("/Documents/Skydive") && defaults.object(forKey: "skydive.saveFolder") == nil,
                  "Default save folder")
        print("PASS settings survive a restart under the official keys")
    }

    private static func registration() throws {
        var held: [UInt32: String] = [:]
        var refused: Set<String> = ["⌥Space"]
        let store = SettingsStore(arguments: [])
        let shortcuts = ShortcutRegistration(store: store, others: { ["claude": "Ctrl+Alt+Space"] }, register: { token, shortcut in
            guard !refused.contains(shortcut.label) else { return -9878 }
            held[token] = shortcut.label
            return 0
        }, unregister: { held[$0] = nil })
        shortcuts.start()
        try check(Array(held.values) == ["⌃Space"] && store.string(.open) == "⌃Space" && shortcuts.problems.isEmpty, "Fallback shortcut")
        shortcuts.change(.open, to: try SettingsCore.shortcut(keyCode: 49, modifiers: 0x80000, key: "Space"))
        try check(shortcuts.problems[.open] == "⌥Space is already in use. Choose another shortcut." && Array(held.values) == ["⌃Space"] &&
                  store.string(.open) == "⌃Space", "A refused shortcut replaced the working one")
        shortcuts.change(.open, to: try SettingsCore.shortcut(keyCode: 49, modifiers: 0xC0000, key: "Space"))
        try check(shortcuts.problems[.open] == "⌃⌥Space is used by Claude. Choose another shortcut." && held.count == 1, "Shortcut conflict")
        shortcuts.sessionActive = true
        try check(Set(held.values) == ["⌃Space", "⇧⌘."], "Stop shortcut during a session")
        shortcuts.record(.open)
        try check(held.isEmpty && shortcuts.registered.isEmpty, "Shortcuts fire while recording")
        shortcuts.finishRecording(try SettingsCore.shortcut(keyCode: 2, modifiers: 0x180000, key: "D"))
        try check(Set(held.values) == ["⌥⌘D", "⇧⌘."] && shortcuts.label(.open) == "⌥⌘D" && shortcuts.problems.isEmpty, "Recorded shortcut")
        try check(Set(shortcuts.registered.map(\.label)) == ["⌥⌘D", "⇧⌘."], "Registered shortcuts")
        let opened = held.first { $0.value == "⌥⌘D" }?.key ?? 0
        try check(shortcuts.setting(for: opened) == .open, "Pressed shortcut")
        shortcuts.sessionActive = false
        try check(Array(held.values) == ["⌥⌘D"], "Stop shortcut stayed registered after the session")
        shortcuts.change(.open, to: nil)
        try check(held.isEmpty && store.string(.open) == "None", "Cleared shortcut")
        refused = ["⌥Space", "⌃Space", "⌘Space", "⌃⌥Space"]
        let blocked = ShortcutRegistration(store: SettingsStore(arguments: []), others: { ["claude": "Ctrl+Alt+Space"] },
                                           register: { refused.contains($1.label) ? -9878 : 0 }, unregister: { _ in })
        blocked.start()
        try check(blocked.label(.open) == nil && blocked.problems[.open] == "⌥Space is already in use. Choose another shortcut.",
                  "No notice when every shortcut is taken")
        let conflicts: [String: Any] = ["raycast": "Option-49", "system": [4096, 256, 6144].map { ["enabled": true, "keyCode": 49, "modifiers": $0] }]
        for (others, label, problem) in [(["raycast": "Option-49"], "⌃Space", nil),
                                         (conflicts, nil, "⌥Space is used by Raycast. Choose another shortcut.")] as [([String: Any], String?, String?)] {
            let store = SettingsStore(arguments: [])
            let started = ShortcutRegistration(store: store, others: { others }, register: { _, _ in 0 }, unregister: { _ in })
            started.start()
            try check(started.label(.open) == label && started.problems[.open] == problem && store.string(.open) == label ?? "⌥Space",
                      "Start with a conflicting default: \(started.label(.open) ?? "none")")
        }
        shortcuts.change(.open, to: try SettingsCore.shortcut(keyCode: 2, modifiers: 0x180000, key: "D"))
        let state = ViewState()
        let window = PreferencesWindow(SettingsForm(state: state, settings: store, shortcuts: shortcuts,
                                                 account: SkydiveAccount(read: {}, signIn: {}), requiresAccount: false))
        try check(window.contentView?.frame.size == NSSize(width: 540, height: 720), "Settings window size \(window.frame)")
        shortcuts.record(.open)
        try check(held.isEmpty, "Shortcuts fire while recording")
        window.resignKey()
        try check(shortcuts.recording == nil && Array(held.values) == ["⌥⌘D"], "Recording survived the settings window losing focus")
        let setup = SetupState(store: nil, step: .shortcut)
        setup.shortcut = blocked.label(.open)
        let unavailable = setup.view(capture: true, control: .full)
        try check(unavailable.keys == nil && unavailable.heading == UICore.text("setup.shortcut.unavailable"), "Setup advertised a missing shortcut")
        print("PASS shortcuts fall back, refuse conflicts, and stop is held only during a session")
    }

    private static func helper() async throws {
        func token(_ expires: Int?, _ account: String = "acct-1") -> String {
            let claims = #"{\#(expires.map { "\"exp\":\($0)," } ?? "")"https://api.openai.com/auth":{"chatgpt_account_id":"\#(account)"}}"#
            let encoded = Data(claims.utf8).base64EncodedString()
                .replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
            return "h.\(encoded).s"
        }
        func status(_ token: String?) -> String {
            #"{"id":ID,"result":{"authMethod":"chatgpt","authToken":\#(token.map { "\"\($0)\"" } ?? "null")}}"#
        }
        let ready = #"{"id":ID,"result":{}}"#
        let now: @Sendable () -> Date = { Date(timeIntervalSince1970: 1000) }
        func scenario<Value>(_ replies: [String], script body: String? = nil, _ work: (URL) async throws -> Value) async throws -> (Result<Value, Error>, [String]) {
            let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
            try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
            defer { try? FileManager.default.removeItem(at: directory) }
            let executable = directory.appendingPathComponent("helper")
            let script = try body.map { Data("#!/bin/sh\n\($0)".utf8) } ??
                Data(contentsOf: CoreFixtures.root.appendingPathComponent("settings/codex-helper.sh"))
            try script.write(to: executable)
            try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: executable.path)
            try Data((replies.joined(separator: "\n") + "\n").utf8).write(to: executable.appendingPathExtension("replies"))
            let result: Result<Value, Error>
            do { result = .success(try await work(executable)) } catch { result = .failure(error) }
            let log = (try? String(contentsOf: executable.appendingPathExtension("log"), encoding: .utf8)) ?? ""
            return (result, log.replacingOccurrences(of: "\\/", with: "/").split(separator: "\n").map(String.init))
        }
        func read(_ replies: [String]) async throws -> (Result<ChatGPTSession, Error>, [String]) {
            try await scenario(replies) { try await ChatGPTSession.read(executable: $0, now: now) }
        }
        func refreshes(_ log: [String]) -> [Bool] {
            log.filter { $0.contains("getAuthStatus") }.map { $0.contains(#""refreshToken":true"#) }
        }

        let fresh = try await read([ready, status(token(1061))])
        try check((try fresh.0.get()).accountID == "acct-1" && refreshes(fresh.1) == [false], "A valid token was refreshed")
        await ChatGPTSession.refused()
        let unavailable = try await read([ready, #"{"id":ID,"error":{"code":-1}}"#])
        let renewed = try await read([ready, status(token(5000))])
        let later = try await read([ready, status(token(5000))])
        try check([unavailable, renewed, later].map { refreshes($0.1) } == [[true], [true], [false]],
                  "A refused login was read again without a refresh")
        let meanwhile = try await scenario([ready, status(token(5000))]) { executable in
            try await ChatGPTSession.read(executable: executable, now: {
                DispatchQueue.main.sync { MainActor.assumeIsolated { ChatGPTSession.refused() } }
                return now()
            })
        }
        let afterwards = try await read([ready, status(token(5000))])
        try check(refreshes(meanwhile.1) == [false] && refreshes(afterwards.1) == [true],
                  "A login refused during a plain read was not refreshed")
        let near = try await read([ready, status(token(1060)), status(token(5000))])
        try check((try near.0.get()).bearer == token(5000) && refreshes(near.1) == [false, true], "An expiring token was not refreshed")
        let restarted = try await read([ready, status(token(1000)), status(nil), ready, status(token(5000))])
        try check((try restarted.0.get()).bearer == token(5000) && refreshes(restarted.1) == [false, true, false], "Helper restart")
        for refreshed in [token(1000), token(nil), "opaque"] {
            let used = try await read([ready, status(token(1000)), status(refreshed)])
            try check((try used.0.get()).bearer == refreshed && refreshes(used.1) == [false, true], "A refreshed token was refused")
        }
        for (replies, code) in [([ready, status(token(1000)), status(nil), ready, status(token(1000))], "signedOut"),
                                ([ready, status(token(1000)), status(token(5000, "acct-2"))], "accountChanged"),
                                ([ready, #"{"id":ID,"result":{"authMethod":"apikey","authToken":"k"}}"#], "apiKey"),
                                ([ready, #"{"id":ID,"error":{"code":-1}}"#], "invalidResponse")] {
            let failed = try await read(replies)
            guard case let .failure(error) = failed.0, (error as? SettingsCore.Failure)?.code == code else {
                throw OpenSkydiveError.message("Expected \(code), got \(failed.0)")
            }
        }

        let closed = "read -r line\nexec <&-\nprintf '{\"id\":1,\"result\":{}}\\n'\nsleep 1\n"
        let gone = try await scenario([], script: closed) { try await ChatGPTSession.read(executable: $0, now: now) }
        guard case .failure = gone.0 else { throw OpenSkydiveError.message("A helper that closed its input was accepted") }

        let page = "https://auth.openai.com/oauth/authorize"
        let started = #"{"id":ID,"result":{"type":"chatgpt","loginId":"login-1","authUrl":"\#(page)"}}"#
        func completed(_ fields: String) -> String { #"{"method":"account/login/completed","params":{"loginId":"login-1",\#(fields)}}"# }
        func signIn(_ replies: [String], timeout: TimeInterval = 10) async throws -> (Result<Void, Error>, [String]) {
            try await scenario(replies) { try await ChatGPTSignIn.run(executable: $0, timeout: timeout) { $0.absoluteString == page } }
        }
        let signed = try await signIn([ready, started + #"|{"method":"account/updated","params":{}}|"# + completed(#""success":true"#)])
        try signed.0.get()
        try check(signed.1.count == 2 && signed.1[1].contains(#""method":"account/login/start""#), "Sign-in request")
        let early = try await signIn([ready, completed(#""success":true"#) + "|" + started])
        try early.0.get()
        let refused = try await signIn([ready, started + "|" + completed(#""success":false,"error":"Denied""#)])
        guard case let .failure(error) = refused.0, error.localizedDescription == "Denied" else {
            throw OpenSkydiveError.message("Sign-in failure text \(refused.0)")
        }
        let foreign = try await signIn([ready, #"{"id":ID,"result":{"loginId":"login-1","authUrl":"https://example.com/"}}"#])
        guard case let .failure(error) = foreign.0, error.localizedDescription == "Could not open the sign-in page." else {
            throw OpenSkydiveError.message("Foreign sign-in page \(foreign.0)")
        }
        let stalled = try await signIn([ready, started], timeout: 0.5)
        guard case .failure = stalled.0 else { throw OpenSkydiveError.message("Sign-in did not time out") }
        let cancelled = try await scenario([ready, started]) { executable in
            let task = Task { try await ChatGPTSignIn.run(executable: executable) { _ in true } }
            try await Task.sleep(for: .milliseconds(400))
            task.cancel()
            try await task.value
        }
        guard case let .failure(error) = cancelled.0, error is CancellationError else {
            throw OpenSkydiveError.message("Sign-in did not cancel: \(cancelled.0)")
        }
        try await account()
        print("PASS login helper: refresh near expiry, one restart, sign-in, refusal, timeout and cancel")
    }

    private static func account() async throws {
        actor Script {
            var signedIn = false
            func signIn() { signedIn = true }
            func read() throws { if !signedIn { throw SettingsCore.Failure(code: "signedOut", message: "") } }
        }
        let script = Script()
        let account = SkydiveAccount(read: { try await script.read() }, signIn: { await script.signIn() })
        func settle(_ label: String) async throws {
            for _ in 0..<200 where account.view.label != label || account.signingIn { try await Task.sleep(for: .milliseconds(10)) }
            try check(account.view.label == label && !account.signingIn, "Account state \(account.view.label), expected \(label)")
        }
        try check(account.view.label == "Checking", "Account starts as checking")
        account.check()
        try await settle("Not signed in")
        try check(account.view.action == .signIn, "Signed-out action")
        account.perform(.signIn)
        try await settle("Connected to ChatGPT")
        let pending = Script()
        let checked = SkydiveAccount(read: { try await pending.read() }, signIn: {
            try await Task.sleep(for: .milliseconds(200))
            await pending.signIn()
        })
        checked.perform(.signIn)
        checked.check()
        try check(checked.signingIn, "Checking the account ended the sign-in")
        for _ in 0..<200 where checked.signingIn || checked.view.label != "Connected to ChatGPT" { try await Task.sleep(for: .milliseconds(10)) }
        try check(!checked.signingIn && checked.view.label == "Connected to ChatGPT", "Checking the account cancelled the sign-in")
        let waiting = SkydiveAccount(read: { throw CocoaError(.fileNoSuchFile) }, signIn: { try await Task.sleep(for: .seconds(60)) })
        waiting.perform(.signIn)
        try check(waiting.signingIn, "Sign-in shows progress")
        waiting.cancel()
        for _ in 0..<200 where waiting.view.action != .retry { try await Task.sleep(for: .milliseconds(10)) }
        try check(!waiting.signingIn && waiting.view.label == "Account status unavailable", "Cancelled sign-in")
    }
}
