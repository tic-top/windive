import Foundation

struct ChatGPTSession {
    let bearer: String
    let accountID: String?

    private struct Reply: Decodable {
        struct Status: Decodable {
            let authMethod: String?
            let authToken: String?
        }
        let id: Int?
        let result: Status?
    }

    static func read() async throws -> ChatGPTSession {
        try await Task.detached(priority: .userInitiated) { try readFromCodex() }.value
    }

    private static func readFromCodex() throws -> ChatGPTSession {
        let bundledHelper = "/Applications/ChatGPT.app/Contents/Resources/codex-cli/CodexCLI.app/Contents/MacOS/codex"
        guard FileManager.default.isExecutableFile(atPath: bundledHelper) else {
            throw OpenSkydiveError.message(UICore.text("notice.loginHelperMissing"))
        }
        let process = Process()
        let input = Pipe()
        let output = Pipe()
        process.executableURL = URL(fileURLWithPath: bundledHelper)
        process.arguments = ["app-server", "--listen", "stdio://"]
        process.standardInput = input
        process.standardOutput = output
        process.standardError = FileHandle.nullDevice
        try process.run()
        let timeout = DispatchWorkItem { if process.isRunning { process.terminate() } }
        DispatchQueue.global().asyncAfter(deadline: .now() + 10, execute: timeout)
        defer {
            timeout.cancel()
            try? input.fileHandleForWriting.close()
            if process.isRunning { process.terminate() }
        }

        func send(_ message: [String: Any]) throws {
            let data = try JSONSerialization.data(withJSONObject: message) + Data([10])
            try input.fileHandleForWriting.write(contentsOf: data)
        }
        try send(["id": 1, "method": "initialize", "params": [
            "clientInfo": ["name": "OpenSkydive", "version": "0.2.0"],
            "capabilities": ["experimentalApi": true]
        ]])
        let decoder = JSONDecoder()
        var buffer = Data()
        while true {
            let chunk = output.fileHandleForReading.availableData
            guard !chunk.isEmpty else { break }
            buffer.append(chunk)
            while let newline = buffer.firstIndex(of: 10) {
                let line = Data(buffer[..<newline])
                buffer.removeFirst(line.count + 1)
                guard let reply = try? decoder.decode(Reply.self, from: line) else { continue }
                if reply.id == 1 {
                    try send(["method": "initialized"])
                    try send(["id": 2, "method": "getAuthStatus", "params": ["includeToken": true, "refreshToken": false]])
                }
                if reply.id == 2 {
                    guard reply.result?.authMethod == "chatgpt", let token = reply.result?.authToken, !token.isEmpty else {
                        throw OpenSkydiveError.message(UICore.text("notice.signedOut"))
                    }
                    return ChatGPTSession(bearer: token, accountID: try? RealtimeSessionInfo.accountID(token: token))
                }
            }
        }
        throw OpenSkydiveError.message(UICore.text("notice.noLoginSession"))
    }
}
