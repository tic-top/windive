import Darwin
import Foundation

struct RestartTaskFile {
    private static let prefix = "OpenSkydive-restart-"
    let directory: URL

    static var userDirectory: URL {
        var path = [CChar](repeating: 0, count: Int(PATH_MAX))
        guard confstr(_CS_DARWIN_USER_TEMP_DIR, &path, path.count) > 0 else { return FileManager.default.temporaryDirectory }
        return URL(fileURLWithPath: String(cString: path), isDirectory: true)
    }

    func write(_ task: String) -> String? {
        let name = Self.prefix + UUID().uuidString
        let descriptor = open(path(name), O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC, 0o600)
        guard descriptor >= 0 else { return nil }
        let file = FileHandle(fileDescriptor: descriptor, closeOnDealloc: true)
        do {
            try file.write(contentsOf: Data(task.utf8))
            try file.close()
            return name
        } catch {
            remove(name)
            return nil
        }
    }

    func takeAndClear(_ name: String?) -> String {
        let task = name.flatMap(read) ?? ""
        let names = (try? FileManager.default.contentsOfDirectory(atPath: directory.path)) ?? []
        names.filter(isTaskFile).forEach(remove)
        return task
    }

    func remove(_ name: String) { unlink(path(name)) }

    private func read(_ name: String) -> String? {
        guard isTaskFile(name) else { return nil }
        let descriptor = open(path(name), O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC)
        guard descriptor >= 0 else { return nil }
        let file = FileHandle(fileDescriptor: descriptor, closeOnDealloc: true)
        var status = stat()
        guard fstat(descriptor, &status) == 0, status.st_mode & S_IFMT == S_IFREG,
              status.st_uid == getuid(), status.st_mode & 0o077 == 0,
              let data = try? file.readToEnd() else { return nil }
        return String(data: data, encoding: .utf8)
    }

    private func isTaskFile(_ name: String) -> Bool {
        name.hasPrefix(Self.prefix) && UUID(uuidString: String(name.dropFirst(Self.prefix.count))) != nil
    }

    private func path(_ name: String) -> String { directory.appendingPathComponent(name).path }
}
