import AVFoundation

@MainActor
enum SetupPermissionProbe {
    static func run() async throws {
        let failure = OpenSkydiveError.message("向导权限恢复回放失败。")
        let permissions = SetupState(store: nil, step: .permissions)
        guard permissions.view(capture: false, control: false).permissions.map(\.granted) == [false, false],
              permissions.view(capture: true, control: false).actions.first?.enabled == false,
              permissions.view(capture: true, control: true).actions.first?.enabled == true else { throw failure }
        permissions.send("continue")
        guard permissions.step == .shortcut else { throw failure }

        var status = AVAuthorizationStatus.notDetermined
        var requestCount = 0
        var secondRequest: Bool?
        var nestedSetup: SetupState?
        let setup = SetupState(store: nil, step: .microphone, microphoneStatus: { status }, requestMicrophone: {
            await SessionController.requestMicrophone(status: { status }, ask: {
                requestCount += 1
                if requestCount == 1 { secondRequest = await nestedSetup?.requestMicrophone() }
                status = .denied
                return false
            })
        })
        nestedSetup = setup
        defer { nestedSetup = nil }
        guard await !setup.requestMicrophone(), secondRequest == false, setup.microphoneDenied,
              setup.view(capture: true, control: true).note != nil else { throw failure }
        setup.refreshMicrophonePermission()
        guard await !setup.requestMicrophone(), requestCount == 1 else { throw failure }
        status = .authorized
        setup.refreshMicrophonePermission()
        guard !setup.microphoneDenied, setup.view(capture: true, control: true).note == nil,
              await setup.requestMicrophone(), requestCount == 1 else { throw failure }
        setup.send("microphoneAllowed")
        guard setup.step == .complete else { throw failure }
        print("PASS synthetic setup permission denial, single microphone request and recovery")
    }
}
