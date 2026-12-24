import Foundation

final class CodexHelper: @unchecked Sendable {
    private let executable: URL
    private let lock = NSLock()
    private var process: Process?
    private var stopped = false
    private var input = FileHandle.nullDevice
    private var output = FileHandle.nullDevice
    private var buffer = Data()
    private var waiting: [[String: Any]] = []
    private var nextID = 0

    init(executable: URL) { self.executable = executable }

    static func run<Value: Sendable>(executable: URL? = nil,
                                     _ work: @escaping @Sendable (CodexHelper) throws -> Value) async throws -> Value {
        let located = try await Task.detached { try executable ?? CodexCLIExecutableLocator.locate().executable }.value
        let helper = CodexHelper(executable: located)
        return try await withTaskCancellationHandler {
            defer { helper.stop() }
            return try await Task.detached(priority: .userInitiated) {
                do {
                    try helper.start()
                    return try work(helper)
                } catch {
                    if helper.isStopped { throw CancellationError() }
                    throw error
                }
            }.value
        } onCancel: {
            helper.stop()
        }
    }

    private var isStopped: Bool { lock.withLock { stopped } }

    func start() throws {
        let process = Process()
        let standardInput = Pipe()
        let standardOutput = Pipe()
        process.executableURL = executable
        process.arguments = ["app-server", "--listen", "stdio://"]
        process.standardInput = standardInput
        process.standardOutput = standardOutput
        process.standardError = FileHandle.nullDevice
        try lock.withLock {
            guard !stopped else { throw CancellationError() }
            try process.run()
            self.process = process
        }
        input = standardInput.fileHandleForWriting
        _ = fcntl(input.fileDescriptor, F_SETNOSIGPIPE, 1)
        output = standardOutput.fileHandleForReading
        (buffer, waiting) = (Data(), [])
        _ = try request("initialize", ["clientInfo": ["name": "OpenSkydive", "version": "0.2.0"],
                                       "capabilities": ["experimentalApi": true]])
        try send(["method": "initialized"])
    }

    func restart() throws {
        end()
        try start()
    }

    func stop() {
        lock.withLock { stopped = true }
        end()
    }

    private func end() {
        let process = lock.withLock {
            defer { self.process = nil }
            return self.process
        }
        if process?.isRunning == true { process?.terminate() }
    }

    func request(_ method: String, _ params: [String: Any], timeout: TimeInterval = 10) throws -> [String: Any] {
        nextID += 1
        let id = nextID
        try send(["id": id, "method": method, "params": params])
        return try within(timeout) {
            while true {
                let message = try read()
                if message["id"] as? Int == id, message["method"] == nil { return message }
                waiting.append(message)
            }
        }
    }

    func notifications<Value>(timeout: TimeInterval, until found: ([String: Any]) throws -> Value?) throws -> Value {
        try within(timeout) {
            while true {
                if let value = try found(waiting.isEmpty ? read() : waiting.removeFirst()) { return value }
            }
        }
    }

    private func send(_ message: [String: Any]) throws {
        try input.write(contentsOf: JSONSerialization.data(withJSONObject: message) + Data([10]))
    }

    private func within<Value>(_ seconds: TimeInterval, _ work: () throws -> Value) throws -> Value {
        let current = lock.withLock { process }
        let timeout = DispatchWorkItem { if current?.isRunning == true { current?.terminate() } }
        DispatchQueue.global().asyncAfter(deadline: .now() + seconds, execute: timeout)
        defer { timeout.cancel() }
        return try work()
    }

    private func read() throws -> [String: Any] {
        while true {
            if let newline = buffer.firstIndex(of: 10) {
                let line = Data(buffer[..<newline])
                buffer.removeSubrange(...newline)
                if let message = try? JSONSerialization.jsonObject(with: line) as? [String: Any] { return message }
                continue
            }
            let chunk = output.availableData
            guard !chunk.isEmpty else { throw OpenSkydiveError.message(UICore.text("notice.noLoginSession")) }
            buffer.append(chunk)
        }
    }
}
