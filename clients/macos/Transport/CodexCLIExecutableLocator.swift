import AppKit
import Security

struct CodexCLIExecutableLocator {
    let application: URL
    let executable: URL

    private static let identifiers = [
        "com.openai.codex", "com.openai.chat", "com.openai.codex.alpha", "com.openai.codex.beta",
        "com.openai.codex.dev", "com.openai.codex.nightly", "com.openai.chat.alpha", "com.openai.chat.beta",
        "com.openai.chat.nightly", "com.openai.chat.mac-debug"
    ]

    private static func signed(_ url: URL, identifier: String) -> Bool {
        let rule = """
            anchor apple generic and identifier "\(identifier)" and certificate leaf[subject.OU] = "2DC432GLL2"
            and certificate leaf[field.1.2.840.113635.100.6.1.13] exists
            """
        var code: SecStaticCode?
        var requirement: SecRequirement?
        guard SecRequirementCreateWithString(rule as CFString, [], &requirement) == errSecSuccess,
              SecStaticCodeCreateWithPath(url as CFURL, [], &code) == errSecSuccess, let code, let requirement
        else { return false }
        return SecStaticCodeCheckValidity(code, [], requirement) == errSecSuccess
    }

    static func locate() throws -> Self {
        let specified = ProcessInfo.processInfo.environment["CODEX_CLI_PATH"]
        let running = NSWorkspace.shared.runningApplications.compactMap { app in
            identifiers.contains(app.bundleIdentifier ?? "") ? app.bundleURL : nil
        }
        let registered = identifiers.flatMap { NSWorkspace.shared.urlsForApplications(withBundleIdentifier: $0) }
        let defaults = ["Codex.app", "ChatGPT.app"].map { URL(fileURLWithPath: "/Applications/" + $0) }
        var visited = Set<URL>()
        for candidate in running + registered + defaults {
            let application = candidate.resolvingSymlinksInPath()
            guard visited.insert(application).inserted, let identifier = Bundle(url: application)?.bundleIdentifier,
                  identifiers.contains(identifier) else { continue }
            let resources = application.appendingPathComponent("Contents/Resources")
            for path in ["codex-cli/CodexCLI.app/Contents/MacOS/codex", "codex-cli/bin/codex", "codex"] {
                let executable = resources.appendingPathComponent(path).resolvingSymlinksInPath()
                guard executable.path.hasPrefix(application.path + "/Contents/Resources/"),
                      specified == nil || specified == executable.path,
                      FileManager.default.isExecutableFile(atPath: executable.path),
                      signed(application, identifier: identifier), signed(executable, identifier: "codex") else { continue }
                return Self(application: application, executable: executable)
            }
        }
        throw OpenSkydiveError.message(UICore.text("notice.loginHelperMissing"))
    }
}
