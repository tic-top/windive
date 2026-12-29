import Foundation

@MainActor
enum TaskLedgerProbe {
    private static let account = "tasks-fixture"
    private static let target = "https://tasks-fixture.invalid/realtime/sd"
    private static let secret = "synthetic ledger title 7f1c"

    private static func check(_ valid: Bool, _ message: @autoclosure () -> String = "", line: Int = #line) throws {
        guard valid else { throw OpenSkydiveError.message("Task ledger probe line \(line): \(message())") }
    }

    private static func inFolder<Result>(_ work: (TaskLedger.Location) throws -> Result) throws -> Result {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("openskydive-tasks-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: folder) }
        return try work(TaskLedger.Location(directory: folder) { _ in Data(repeating: 43, count: 32) })
    }

    static func run() throws {
        let count = try replay()
        try knownAnswer()
        try storage()
        try damage()
        try acknowledgements()
        try keys()
        try timing()
        try session()
        try settings()
        try trace()
        print("PASS \(count) task store fixtures through the encrypted Swift ledger; stored format, reopen, writer lock, fencing, forgetting, damaged files, failed writes, update receipts, settings, trace and session wiring")
    }

    private static func expand(_ value: Any) -> Any {
        if let object = value as? [String: Any] {
            if let spec = object["$repeat"] as? [Any], let text = spec[0] as? String, let count = spec[1] as? Int {
                return String(repeating: text, count: count)
            }
            if let parts = object["$join"] as? [Any] { return parts.map { expand($0) as? String ?? "" }.joined() }
            return object.mapValues(expand)
        }
        return (value as? [Any])?.map(expand) ?? value
    }

    private static func covers(_ expected: Any?, _ found: Any?) -> Bool {
        if let expected = expected as? [String: Any] {
            guard let found = found as? [String: Any] else { return false }
            return expected.allSatisfy { covers($0.value, found[$0.key]) }
        }
        if let expected = expected as? [Any] {
            guard let found = found as? [Any], found.count == expected.count else { return false }
            return zip(expected, found).allSatisfy { covers($0, $1) }
        }
        return ((expected ?? NSNull()) as? NSObject)?.isEqual(found ?? NSNull()) == true
    }

    private static func replay() throws -> Int {
        let files = try FileManager.default.contentsOfDirectory(at: CoreFixtures.root.appendingPathComponent("tasks"),
                                                                includingPropertiesForKeys: nil)
            .filter { $0.pathExtension == "json" }
        var count = 0
        for file in files {
            let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any]
            for item in fixture?["cases"] as? [[String: Any]] ?? [] {
                let label = "\(file.lastPathComponent)/\(item["name"] ?? "")"
                let steps = item["steps"] as? [[String: Any]] ?? []
                guard steps.allSatisfy({ $0["commit"] as? Bool != false }) else { continue }
                try inFolder { try replay(steps, label: label, at: $0) }
                count += 1
            }
        }
        try check(count >= 50, "\(count) cases")
        return count
    }

    private static func replay(_ steps: [[String: Any]], label: String, at location: TaskLedger.Location) throws {
        var now = 1_000_000_000.0
        func open() throws -> TaskLedger {
            try TaskLedger(location: location, accountID: account, target: target, clock: { now })
        }
        var ledger: TaskLedger? = try open()
        for (index, step) in steps.enumerated() {
            now = (step["now"] as? NSNumber)?.doubleValue ?? 1_000_000_000
            guard var request = expand(step["request"] ?? [:]) as? [String: Any],
                  let op = request.removeValue(forKey: "op") as? String else { throw CoreJSON.Invalid() }
            let name = "\(label) step \(index)"
            let response: [String: Any]
            if op == "load" {
                ledger = nil
                ledger = try open()
                response = try ledger?.respond("state") ?? [:]
            } else {
                response = try ledger?.respond(op, request) ?? [:]
            }
            for key in ["ok", "error", "replies", "settled", "state"] where step[key] != nil {
                try check(covers(expand(step[key]!), response[key]), "\(name) \(key): \(response[key] ?? "nil")")
            }
            if step["error"] == nil { try check(response["error"] == nil, "\(name): \(response["error"] ?? "")") }
            if let expected = step["page"] {
                let bytes = (response["replies"] as? [[String: Any]] ?? []).reduce(into: Data()) {
                    $0 += ($1["data"] as? String).flatMap { Data(base64Encoded: $0) } ?? Data()
                }
                try check(covers(expand(expected), JSONSerialization.jsonObject(with: bytes)), "\(name) page")
            }
        }
        if steps.contains(where: { ($0["request"] as? [String: Any])?["op"] as? String == "forget" }) { return }
        let before = try ledger?.respond("state")["state"] as? [String: Any] ?? [:]
        ledger = nil
        let after = try open().respond("state")["state"] as? [String: Any] ?? [:]
        for key in ["revision", "tasks", "items", "files", "writer"] {
            try check(covers(before[key], after[key]), "\(label) reopened \(key)")
        }
    }

    static func update(_ id: String, base: Int, task: Int, state: String = "active") -> [String: Any] {
        ["type": "memory.update", "event_id": "e", "update": [
            "update_id": id, "base_revision": base, "next_task_id": task + 1,
            "upsert_tasks": [["id": task, "title": secret, "request": "r", "source": "typed", "state": state,
                              "hidden": false, "created": Int(Date().timeIntervalSince1970)] as [String: Any]],
            "delete_task_ids": [], "upsert_files": [], "delete_file_ids": [], "upsert_items": [], "delete_item_ids": []
        ] as [String: Any]]
    }

    private static func open(_ location: TaskLedger.Location, account: String = account) throws -> TaskLedger {
        try TaskLedger(location: location, accountID: account, target: target)
    }

    private static func refuses(_ failure: TaskLedger.Failure, line: Int = #line, _ work: () throws -> Void) throws {
        do { try work() }
        catch let found as TaskLedger.Failure where found == failure { return }
        throw OpenSkydiveError.message("Task ledger probe line \(line): expected \(failure)")
    }

    private static func refusesAfterFailedWrite(line: Int = #line, _ work: () throws -> Void) throws -> any Error {
        do { try work() }
        catch let refusal as TaskLedger.Refusal where refusal.name == "notOpen" {
            if let cause = refusal.cause { return cause }
        }
        throw OpenSkydiveError.message("Task ledger probe line \(line): expected notOpen after the failed write")
    }

    private static func knownAnswer() throws {
        let url = CoreFixtures.root.appendingPathComponent("tasks/storage-format/known-answer.json")
        guard let fixture = try JSONSerialization.jsonObject(with: Data(contentsOf: url)) as? [String: Any],
              let account = fixture["account"] as? String, let target = fixture["target"] as? String,
              let title = fixture["title"] as? String, let attachment = fixture["attachment"] as? [String: String],
              let sql = fixture["sql"] as? String,
              let byte = (fixture["keyByte"] as? NSNumber)?.uint8Value,
              let file = (fixture["contract"] as? [String: Any])?["file"] as? String
        else { throw LedgerStorageError.format }
        try inFolder { folder in
            try FileManager.default.createDirectory(at: folder.directory, withIntermediateDirectories: true)
            try LedgerSQLite(folder.directory.appendingPathComponent(file)).execute(sql)
            let location = TaskLedger.Location(directory: folder.directory) { _ in Data(repeating: byte, count: 32) }
            let ledger = try TaskLedger(location: location, accountID: account, target: target, clock: { 1_000_000_000 })
            try check(!ledger.hasReset && ledger.tasks.count == 1 && ledger.tasks.first?["title"] as? String == title,
                      "a stored database stays readable")
            try ledger.start()
            let served = try ledger.receive(["type": "memory.attachment.request", "event_id": "e", "transfer_id": "t",
                                             "attachment_id": attachment["id"] ?? ""])
            try check(served.count == 1 && served.first?["data"] as? String == attachment["data"], "a stored attachment stays readable")
        }
    }

    private static func storage() throws {
        try inFolder { location in
            var ledger: TaskLedger? = try open(location)
            try ledger?.start()
            try refuses(.otherSession) { _ = try open(location) }
            try check(open(location, account: "tasks-other").tasks.isEmpty)
            _ = try ledger?.receive(update("one", base: 0, task: 1))
            ledger?.finishWrites()
            try check(TaskLedger.isKept(in: location.directory))
            for file in try FileManager.default.contentsOfDirectory(at: location.directory, includingPropertiesForKeys: nil) {
                let bytes = try Data(contentsOf: file)
                try check(bytes.range(of: Data(secret.utf8)) == nil && bytes.range(of: Data(account.utf8)) == nil, file.lastPathComponent)
            }
            try recoversCrash(of: location)
            ledger = nil
            ledger = try open(location)
            try check(ledger?.tasks.count == 1)
            try ledger?.start()
            let revision = try (ledger?.respond("state")["state"] as? [String: Any])?["revision"] as? Int ?? 0
            try check(revision == 2, "crash recovery revision \(revision)")
            ledger?.finishWrites()
            try TaskLedger.forget(in: location)
            try check(!TaskLedger.isKept(in: location.directory))
            _ = try ledger?.receive(update("two", base: 2, task: 2))
            ledger?.finishWrites()
            let cause = try refusesAfterFailedWrite { _ = try ledger?.receive(update("three", base: 3, task: 3)) }
            guard case LedgerStorageError.invalidRequest = cause else { throw OpenSkydiveError.message("the failed write is the cause: \(cause)") }
            ledger = nil
            try check(open(location).tasks.isEmpty)
            let otherKey = TaskLedger.Location(directory: location.directory) { _ in Data(repeating: 44, count: 32) }
            try open(otherKey).start()
        }
    }

    private static func recoversCrash(of location: TaskLedger.Location) throws {
        try inFolder { crashed in
            try FileManager.default.copyItem(at: location.directory, to: crashed.directory)
            let logs = try FileManager.default.contentsOfDirectory(at: crashed.directory, includingPropertiesForKeys: nil)
                .filter { $0.lastPathComponent.hasSuffix(".sqlite-wal") }
            try check(logs.contains { (try? Data(contentsOf: $0))?.isEmpty == false }, "the crashed copy keeps its log")
            let recovered = try open(crashed)
            try check(!recovered.hasReset && recovered.tasks.count == 1, "a crash keeps committed tasks")
        }
    }

    private static func session() throws {
        try inFolder { location in
            let controller = SessionController(overlays: SessionOverlays(simulated: true),
                                               input: RealtimeInput(record: { _ in }), taskLocation: location)
            controller.view.rememberTasks = true
            controller.bindAccount(account)
            defer { controller.disconnect() }
            @MainActor func stored() throws -> [[String: Any]] {
                try TaskLedger(location: location, accountID: account, target: controller.target).tasks
            }
            @MainActor func connect(_ id: String, revision offered: Int? = nil) throws -> [String: Any] {
                controller.ledger = try controller.openLedger()
                guard let ledger = controller.ledger else { throw OpenSkydiveError.message("Task ledger did not open") }
                let fields = try ledger.offer()
                _ = try SkydiveRealtimeSignal.Offer(transport: .init(sdp: "v=0")).body(resume: fields)
                try controller.openHistory(sessionID: id, selected: nil)
                try controller.history.store(in: ledger)
                try controller.dispatch("start", ["voice": false])
                let revision = offered ?? (fields["state_snapshot"] as? [String: Any])?["revision"] ?? NSNull()
                try controller.handle(["type": "session.created", "session": [
                    "id": id, "window_index": 0, "state_revision": revision, "history": fields["history"] ?? NSNull()
                ] as [String: Any]], expectedSessionID: id)
                return fields
            }
            let first = try connect("one")
            try check((first["history"] as? [String: Any])?["resume"] as? Bool == false)
            try controller.handle(update("one", base: 0, task: 1), expectedSessionID: "one")
            try check(controller.view.tasks.map(\.title) == [secret])
            controller.disconnect()
            try check(controller.ledger == nil && controller.view.tasks.isEmpty && controller.view.savedSession == nil)
            try check(controller.view.previousTasks.map(\.title) == [secret])
            let second = try connect("two")
            try check((second["history"] as? [String: Any])?["resume"] as? Bool == true)
            try check(covers(["number": 1, "id": (first["history"] as? [String: Any])?["id"] ?? ""], second["history"]))
            try check(controller.view.tasks.map(\.title) == [secret])
            try controller.handle(update("two", base: 5, task: 2), expectedSessionID: "two")
            try check(controller.view.tasks.count == 1 && controller.view.notice == UICore.text("notice.tasksUnavailable"))
            controller.view.rememberTasks = false
            try check(controller.ledger == nil && controller.view.tasks.isEmpty && controller.view.previousTasks.isEmpty)
            try controller.handle(update("three", base: 1, task: 3), expectedSessionID: "two")
            try check(controller.view.tasks.map(\.id) == [3], "a forgotten store leaves the session running")
            controller.disconnect()
            try check(controller.view.previousTasks.isEmpty && stored().isEmpty)

            controller.view.rememberTasks = true
            _ = try connect("three")
            try controller.handle(update("one", base: 0, task: 1), expectedSessionID: "three")
            controller.bindAccount("another-account")
            controller.disconnect()
            try check(stored().count == 1, "changing the account keeps its store")
            controller.bindAccount(account)
            controller.view.rememberPrompts = true
            controller.view.rememberPrompts = false
            try check(stored().count == 1, "prompts have their own setting")
            _ = try connect("four")
            controller.clearPrompts()
            try check(controller.view.tasks.isEmpty)
            controller.disconnect()
            try check(controller.view.previousTasks.isEmpty && stored().isEmpty, "the menu clears the store")

            _ = try connect("five", revision: 41)
            try check(controller.view.notice == UICore.text("notice.tasksNotStored"))
            try controller.handle(update("later", base: 41, task: 1), expectedSessionID: "five")
            try check(controller.view.tasks.map(\.title) == [secret], "a session that ignores the store still shows tasks")
            controller.disconnect()
            try check(stored().isEmpty, "nothing is stored for it")
        }
    }

    static func receipt(_ reply: [String: Any]?, _ id: String, _ outcome: String, revision: Int, reason: String? = nil) -> Bool {
        guard let reply else { return false }
        var expected: [String: Any] = ["type": "memory.updated", "update_id": id, "outcome": outcome, "revision": revision]
        if let reason { expected["reason"] = reason }
        return covers(expected, reply) && (reply["event_id"] as? String)?.isEmpty == false && reply["reason"] as? String == reason
    }

    static func chunks(_ event: [String: Any], count: Int) throws -> [[String: Any]] {
        let data = try JSONSerialization.data(withJSONObject: event["update"] ?? [:])
        let size = (data.count + count - 1) / count
        let id = (event["update"] as? [String: Any])?["update_id"] ?? ""
        return (0..<count).map { index in
            ["type": "memory.update", "event_id": "e", "chunk": [
                "update_id": id, "index": index, "count": count,
                "data": data.dropFirst(index * size).prefix(size).base64EncodedString()] as [String: Any]]
        }
    }

    private static func acknowledgements() throws {
        try inFolder { location in
            let ledger = try open(location)
            try ledger.start()
            let first = try ledger.receive(update("one", base: 0, task: 1))
            try check(first.count == 1 && receipt(first.first, "one", "committed", revision: 1), "a stored update is acknowledged: \(first)")
            let repeated = try ledger.receive(update("one", base: 0, task: 1))
            try check(repeated.count == 1 && receipt(repeated.first, "one", "committed", revision: 1), "a repeated update is acknowledged again: \(repeated)")
            let pieces = try chunks(update("two", base: 1, task: 2), count: 3)
            for piece in pieces.dropLast() {
                try check(try ledger.receive(piece).isEmpty && ledger.holding, "a chunk waits for the rest")
            }
            let last = try ledger.receive(pieces[2])
            try check(!ledger.holding, "the last chunk ends the wait")
            try check(last.count == 1 && receipt(last.first, "two", "committed", revision: 2), "a chunked update is acknowledged once: \(last)")
            try execute(location, "CREATE TRIGGER stop BEFORE INSERT ON rows BEGIN SELECT RAISE(ABORT, 'stop'); END")
            let failed = try ledger.receive(update("three", base: 2, task: 3))
            try check(failed.count == 1 && receipt(failed.first, "three", "rejected", revision: 2, reason: "storage_failure"),
                      "a failed write is refused with the revision before it: \(failed)")
            try check(ledger.isBlocked, "a failed write closes the store")
        }
        try inFolder { location in
            let ledger = try open(location)
            try ledger.start()
            _ = try ledger.receive(update("one", base: 0, task: 1))
            _ = try ledger.receive(update("two", base: 1, task: 2))
            do {
                _ = try ledger.receive(update("late", base: 9, task: 9))
                throw OpenSkydiveError.message("Task ledger probe: a conflicting update was accepted")
            } catch let refusal as TaskLedger.Refusal {
                try check(refusal.name == "invalidRevision" && refusal.replies.count == 1
                          && receipt(refusal.replies.first, "late", "rejected", revision: 2, reason: "revision_conflict"),
                          "a conflicting update is refused with the stored revision: \(refusal.replies)")
            }
            try check(ledger.isBlocked, "a conflicting update closes the store")
        }
    }

    private static func execute(_ location: TaskLedger.Location, _ sql: String) throws {
        try LedgerSQLite(store(location)).execute(sql)
    }

    private static func store(_ location: TaskLedger.Location) throws -> URL {
        let files = try FileManager.default.contentsOfDirectory(at: location.directory, includingPropertiesForKeys: nil)
        guard let file = files.first(where: { $0.lastPathComponent.hasSuffix(".sqlite") }) else { throw CoreJSON.Invalid() }
        return file
    }

    private static func damage() throws {
        try inFolder { location in
            var ledger: TaskLedger? = try open(location)
            try ledger?.start()
            _ = try ledger?.receive(update("one", base: 0, task: 1))
            ledger?.finishWrites()
            try execute(location, "CREATE TRIGGER stop BEFORE INSERT ON rows BEGIN SELECT RAISE(ABORT, 'stop'); END")
            _ = try ledger?.receive(update("two", base: 1, task: 2))
            ledger?.finishWrites()
            let cause = try refusesAfterFailedWrite { _ = try ledger?.receive(update("three", base: 2, task: 3)) }
            guard case LedgerStorageError.sqlite = cause else { throw OpenSkydiveError.message("the failed write is the cause: \(cause)") }
            try execute(location, "DROP TRIGGER stop")
            try ledger?.start()
            try check(ledger?.revision == 1 && ledger?.tasks.first?["state"] as? String == "active", "a failed write is not a crash")
            _ = try ledger?.receive(update("two", base: 1, task: 2))
            ledger = nil
            ledger = try open(location)
            try check(ledger?.tasks.count == 2)
            ledger = nil

            try execute(location, "UPDATE rows SET sealed = zeroblob(64) WHERE slot = (SELECT slot FROM rows LIMIT 1)")
            ledger = try open(location)
            try check(ledger?.hasReset == true && ledger?.tasks.isEmpty == true, "a damaged row empties the store")
            ledger = nil
            ledger = try open(location)
            try check(ledger?.hasReset == true, "a rebuild is remembered until it was shown")
            var notice = TasksNotice()
            notice.failed(ledger)
            notice.failed()
            try check(notice.take() == ["notice.tasksReset", "notice.tasksUnavailable"] && notice.take().isEmpty && ledger?.hasReset == false,
                      "a rebuilt store that then fails tells both, once")
            notice = TasksNotice()
            try ledger?.start()
            _ = try ledger?.receive(update("one", base: 0, task: 1))
            ledger = nil
            ledger = try open(location)
            try check(ledger?.hasReset == false && ledger?.tasks.count == 1)
            ledger = nil
            try Data(repeating: 120, count: 8192).write(to: store(location))
            ledger = try open(location)
            try ledger?.start()
            _ = try ledger?.receive(update("one", base: 0, task: 1))
            try check(ledger?.hasReset == true && ledger?.tasks.count == 1, "a damaged file is replaced and reported")
            ledger?.resetShown()
            ledger = nil
            ledger = try open(TaskLedger.Location(directory: location.directory) { _ in Data(repeating: 44, count: 32) })
            try check(ledger?.hasReset == true && ledger?.tasks.isEmpty == true, "a lost key empties the store and is reported")
            ledger = nil

            let damaged = location.directory.appendingPathComponent("000.sqlite")
            for name in ["", "-wal", "-shm"] { try Data(repeating: 120, count: 4096).write(to: URL(fileURLWithPath: damaged.path + name)) }
            try TaskLedger.forget(in: location)
            for name in ["", "-wal", "-shm"] { try check(!FileManager.default.fileExists(atPath: damaged.path + name), "damaged\(name)") }
            @MainActor func refusesForget() -> Bool {
                do { try TaskLedger.forget(in: location) } catch { return true }
                return false
            }
            try Data(repeating: 120, count: 4096).write(to: damaged)
            let log = URL(fileURLWithPath: damaged.path + "-wal")
            try FileManager.default.createDirectory(at: log.appendingPathComponent("inside"), withIntermediateDirectories: true)
            try check(refusesForget(), "a log that stays is reported")
            try check(FileManager.default.fileExists(atPath: damaged.path), "the file stays until its logs are gone")
            try FileManager.default.removeItem(at: log)
            try check(!refusesForget() && !FileManager.default.fileExists(atPath: damaged.path), "the next clearing finds the leftover")
            ledger = try open(location)
            try check(ledger?.tasks.isEmpty == true)
            try ledger?.start()
            _ = try ledger?.receive(update("one", base: 0, task: 1))
            ledger = nil
            let stuck = location.directory.appendingPathComponent("001.sqlite/inside")
            try FileManager.default.createDirectory(at: stuck, withIntermediateDirectories: true)
            try check(refusesForget(), "a file that stays is reported")
            try check(open(location).tasks.isEmpty, "the other store is cleared")
        }
    }

    private final class Keys {
        var items = ["other": Data([1])]
        var unreadable = false
        var whileReading: (() -> Void)?

        func location(_ directory: URL) -> TaskLedger.Location {
            .init(directory: directory, key: { [self] tag in
                if unreadable { throw LedgerStorageError.keyUnavailable }
                let key = items[tag] ?? Data((0..<32).map { _ in UInt8.random(in: 0...255) })
                items[tag] = key
                whileReading?()
                return key
            }, forgetKey: { [self] tag in
                items[tag] = nil
                unreadable = false
            })
        }
    }

    private static func keys() throws {
        try inFolder { folder in
            let keys = Keys()
            let location = keys.location(folder.directory)
            @MainActor func save() throws {
                let ledger = try open(location)
                try ledger.start()
                _ = try ledger.receive(update("one", base: 0, task: 1))
                ledger.end()
            }
            keys.whileReading = { try? TaskLedger.forget(in: location) }
            try save()
            keys.whileReading = nil
            var ledger: TaskLedger? = try open(location)
            try check(ledger?.hasReset == false && ledger?.tasks.count == 1, "clearing cannot take the key of a store being opened")
            let stored = keys.items
            try check(stored.count == 2)
            try TaskLedger.forget(in: location)
            try check(keys.items == stored && FileManager.default.fileExists(atPath: store(location).path), "a store in use keeps its key")
            ledger = nil
            let stuck = location.directory.appendingPathComponent("001.sqlite")
            try FileManager.default.createDirectory(at: stuck.appendingPathComponent("inside"), withIntermediateDirectories: true)
            var reported = false
            do { try TaskLedger.forget(in: location) } catch { reported = true }
            try check(reported && keys.items == stored, "a store that stays keeps the keys")
            try FileManager.default.removeItem(at: stuck)
            try? FileManager.default.removeItem(at: store(location))
            var rebuilding = try LockFile(stuck.path + ".lock")
            try check(rebuilding != nil)
            try TaskLedger.forget(in: location)
            try check(keys.items == stored, "a store being rebuilt by another process keeps its key")
            rebuilding = nil

            keys.unreadable = true
            do {
                _ = try open(location)
                throw CoreJSON.Invalid()
            } catch LedgerStorageError.keyUnavailable {}
            try check(keys.items == stored, "a passing failure keeps the key")
            let elsewhere = folder.directory.appendingPathComponent("elsewhere")
            let real = Keys()
            _ = try open(real.location(elsewhere))
            let untouched = real.items
            try TaskLedger.forget(in: location)
            try check(keys.items == ["other": Data([1])], "clearing removes only the key of this app's account")
            try check(real.items == untouched && untouched.count == 2, "clearing one directory leaves the same account's key elsewhere")
            try FileManager.default.removeItem(at: elsewhere)
            try TaskLedger.forget(in: .init(directory: location.directory) { _ in Data() })
            var asked = [NSDictionary]()
            try LedgerKeyStore().delete(accountTag: "tag") { asked.append($0 as NSDictionary); return errSecItemNotFound }
            try check(asked == [[kSecClass: kSecClassGenericPassword, kSecAttrService: "local.openskydive.desktop.history-ledger.v4",
                                 kSecAttrAccount: "tag", kSecAttrSynchronizable: false] as NSDictionary], "deletes one exact item: \(asked)")
            let left = try FileManager.default.contentsOfDirectory(atPath: location.directory.path)
            try check(left == ["keys.lock"], "left after clearing: \(left)")
            try save()
            try check(open(location).tasks.count == 1, "saving works again with a new key")
        }
    }

    private static func timing() throws {
        try inFolder { location in
            func milliseconds(_ work: () throws -> Void) rethrows -> Double {
                try RealtimeTrace.milliseconds(ContinuousClock().measure { try work() })
            }
            var ledger: TaskLedger? = try open(location)
            try ledger?.start()
            var caller = [Double](), disk = [Double]()
            for index in 0..<100 {
                caller.append(try milliseconds { _ = try ledger?.receive(update("u\(index)", base: index, task: index + 1)) })
                disk.append(milliseconds { ledger?.finishWrites() })
            }
            let ended = milliseconds { ledger?.end() }
            let opened = try milliseconds {
                ledger = try open(location)
                try ledger?.start()
            }
            caller.sort()
            disk.sort()
            print(String(format: "METRIC task store of 100 tasks: caller p50 %.2f max %.2f ms, commit p50 %.2f max %.2f ms, open %.1f ms, end %.1f ms",
                         caller[50], caller[99], disk[50], disk[99], opened, ended))
        }
    }

    private static func settings() throws {
        try inFolder { location in
            let suite = "openskydive-tasks-\(UUID().uuidString)"
            guard let defaults = UserDefaults(suiteName: suite) else { throw CoreJSON.Invalid() }
            defer { defaults.removePersistentDomain(forName: suite) }
            @MainActor func controller() -> SessionController {
                let controller = SessionController(overlays: SessionOverlays(simulated: true), input: RealtimeInput(record: { _ in }),
                                                   taskLocation: location)
                controller.view.openSettings(defaults, existing: true)
                return controller
            }
            try check(!controller().view.rememberTasks)
            try open(location).start()
            try check(controller().view.rememberTasks, "a kept store shows as on after a restart")
            controller().clearPrompts()
            try check(!TaskLedger.isKept(in: location.directory) && controller().view.rememberTasks,
                      "clearing the store leaves the setting on")
            controller().view.rememberTasks = false
            try check(!controller().view.rememberTasks, "turning it off lasts")
            controller().view.rememberTasks = true
            try check(controller().view.rememberTasks && !TaskLedger.isKept(in: location.directory), "turning it on without a session lasts")
        }
    }

    private static func trace() throws {
        try inFolder { location in
            let trace = try RealtimeTrace(directory: location.directory)
            let body: [String: Any] = ["session": ["state_snapshot": ["tasks": [secret]], "history": secret, "state_checkpoint": secret, "input": secret, "voice": "kept"]]
            guard let endpoint = URL(string: "https://trace.invalid") else { throw CoreJSON.Invalid() }
            try trace.offer(JSONSerialization.data(withJSONObject: body), endpoint: endpoint)
            try trace.control("in", JSONSerialization.data(withJSONObject: update("one", base: 0, task: 1)))
            try trace.control("out", JSONSerialization.data(withJSONObject: ["type": "memory.updated", "event_id": "e", "update_id": "one",
                                                                           "outcome": "committed", "revision": 7]))
            trace.flush()
            let text = try String(contentsOf: location.directory.appendingPathComponent("events.jsonl"), encoding: .utf8)
            try check(!text.contains(secret) && text.contains("kept") && text.contains("memory.update"), text)
            try check(text.contains("\"outcome\":\"committed\"") && text.contains("\"revision\":7"), "a receipt keeps its outcome and revision: \(text)")
        }
    }

    static func checkReset() async throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("openskydive-tasks-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: folder) }
        let location = TaskLedger.Location(directory: folder) { _ in Data(repeating: 43, count: 32) }
        let other = "another-account"
        var login: ChatGPTSession? = ChatGPTSession(bearer: "", accountID: account)
        var link = SessionLink.live
        link.login = { _ in
            guard let login else { throw ChatGPTSession.Failure(category: "authorization", errorDescription: "signed out") }
            return login
        }
        let controller = SessionController(overlays: SessionOverlays(simulated: true), signaling: .official,
                                           input: RealtimeInput(record: { _ in }), link: link, taskLocation: location)
        func ledger(_ owner: String) throws -> TaskLedger {
            try TaskLedger(location: location, accountID: owner, target: controller.target)
        }
        func fill(_ owner: String) throws {
            let ledger = try ledger(owner)
            try ledger.start()
            for (task, state) in [(1, "done"), (2, "active"), (3, "done")] {
                _ = try ledger.receive(update("u\(task)", base: task - 1, task: task, state: state))
            }
            ledger.end()
        }
        func kept(_ owner: String) throws -> [Int] { try ledger(owner).tasks.compactMap { $0["id"] as? Int }.sorted() }
        func snapshot(_ owner: String) throws -> String {
            let ledger = try ledger(owner)
            let tasks = try JSONSerialization.data(withJSONObject: ledger.tasks, options: .sortedKeys)
            return "\(ledger.revision) \(String(decoding: tasks, as: UTF8.self))"
        }
        func token(_ user: String) throws -> String {
            let claims = try JSONSerialization.data(withJSONObject: ["https://api.openai.com/auth": ["chatgpt_user_id": user]])
            let segment = claims.base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_")
            return "h.\(segment).s"
        }
        try fill(account)
        try fill(other)
        let first = try snapshot(account), second = try snapshot(other)
        controller.bindAccount(account)
        controller.view.updateStatus(working: true, voiceOn: false, voiceStarting: false, muted: false)
        let busy = await controller.clearMemory { true }
        try check(busy == UICore.text("clearMemory.busy") && snapshot(account) == first, "a running session keeps its memory")
        controller.view.updateStatus(working: false, voiceOn: false, voiceStarting: false, muted: false)
        let cancelled = await controller.clearMemory { false }
        try check(cancelled == nil && snapshot(account) == first, "cancelling keeps the memory")
        var held: TaskLedger? = try ledger(account)
        let refused = await controller.clearMemory { true }
        withExtendedLifetime(held) {}
        held = nil
        try check(refused == UICore.text("notice.otherSession") && snapshot(account) == first,
                  "another app's session is named: \(refused ?? "")")

        func refuses(_ what: String, _ change: @escaping () -> Void) async throws {
            let failure = await controller.clearMemory { change(); return true }
            try check(failure == UICore.text("clearMemory.changed"), "\(what): \(failure ?? "")")
            try check(snapshot(account) == first && snapshot(other) == second, "\(what) deleted tasks")
        }
        try await refuses("another account") { login = ChatGPTSession(bearer: "", accountID: other) }
        let users = try ["user-1", "user-2"].map { ChatGPTSession(bearer: try token($0), accountID: account) }
        login = users[0]
        try await refuses("another user") { login = users[1] }
        try await refuses("signed out") { login = nil }
        try await refuses("signed in only afterwards") { login = users[0] }

        controller.view.sessionID = "one"
        login = ChatGPTSession(bearer: "", accountID: other)
        let switched = await controller.clearMemory { true }
        try check(switched == nil && snapshot(account) == first && kept(other) == [2],
                  "the signed-in account goes, not the last session's: \(switched ?? "")")
        try check(controller.view.sessionID == "one", "the other account's session stays")
        login = ChatGPTSession(bearer: "", accountID: account)
        let failure = await controller.clearMemory { true }
        try check(failure == nil && kept(account) == [2] && kept(other) == [2], "only finished tasks go: \(failure ?? "")")
        try check(controller.view.sessionID == nil, "the reset forgets the account's session")
        print("PASS resetting memory follows the signed-in account and keeps unfinished tasks and other accounts")
    }

    static func checkFallback() async throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("openskydive-tasks-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: folder) }
        let ledger = try TaskLedger(location: .init(directory: folder) { _ in Data(repeating: 43, count: 32) },
                                    accountID: account, target: target)
        try ledger.start()
        for task in 1...12 { _ = try ledger.receive(update("done\(task)", base: task - 1, task: task, state: "done")) }
        let refusals = ["Unsupported field in session.state_snapshot.", "Unsupported field in session.history."]
        var offers = [[String: Any]]()
        func post(_ resume: [String: Any]) throws -> SkydiveRealtimeSignal.Exchanged {
            offers.append(resume)
            guard offers.count > refusals.count else {
                let body = try JSONSerialization.data(withJSONObject: ["error": ["code": "invalid_session", "message": refusals[offers.count - 1]]])
                guard case .rejected(let failure, let event, let channelAuth) = try ApplicationCore.answer(status: 400, official: true, body: body)
                else { throw CoreJSON.Invalid() }
                throw SkydiveRealtimeSignal.Rejection(failure: failure, event: event as? [String: Any], channelAuth: channelAuth)
            }
            return ("accepted", "v=0")
        }
        let answer = try await SkydiveRealtimeSignal.official.exchange(
            resume: ledger.offer(), resumeAfter: { try ledger.offer(after: $0, $1) }, post)
        let sequences = offers.map { ($0["history"] as? [String: Any])?["last_item_sequence"] != nil }
        try check(answer.sessionID == "accepted" && offers.count == 3 && sequences == [false, false, false], "\(offers)")
        let deferred = offers.map { ($0["state_snapshot"] as? [String: Any])?["deferred_tasks"] != nil }
        try check(deferred == [true, false, false], "\(offers)")
        do {
            _ = try await SkydiveRealtimeSignal.official.exchange(resume: [:], resumeAfter: { _, _ in nil }) { _ in
                throw SkydiveRealtimeSignal.Rejection(failure: .init(notice: "", logCode: nil, logType: nil),
                                                      event: ["error": ["code": "forbidden"]], channelAuth: false)
            }
            throw CoreJSON.Invalid()
        } catch is SkydiveRealtimeSignal.Rejection {}
        try await checkFallbackAfterTheChannelOpened(ledger)
        ledger.end()
    }

    private static func checkFallbackAfterTheChannelOpened(_ ledger: TaskLedger) async throws {
        let started = ["type": "error", "error": ["code": "history_already_started", "message": "Started"]] as [String: Any]
        let peer = SkydiveRealtimePeer(signaling: .official)
        var offers = [[String: Any]]()
        func attempt(refusedTimes: Int) -> @MainActor ([String: Any]) async throws -> Void {
            { resume in
                offers.append(resume)
                guard offers.count <= refusedTimes else { return }
                try peer.receive(JSONSerialization.data(withJSONObject: started), from: nil)
                for _ in 0..<100 where peer.startupEvent == nil { try await Task.sleep(for: .milliseconds(5)) }
                throw OpenSkydiveError.message("Started")
            }
        }
        let first = try ledger.offer()
        try await peer.restoring(first, after: { try ledger.offer(after: $0, $1) }, attempt(refusedTimes: 1))
        try check(offers.count == 2 && offers[1]["state_snapshot"] != nil, "\(offers.count)")
        offers = []
        try ledger.start()
        do {
            try await peer.restoring(ledger.offer(), after: { try ledger.offer(after: $0, $1) }, attempt(refusedTimes: 5))
            throw CoreJSON.Invalid()
        } catch OpenSkydiveError.message(let reason) {
            try check(reason == "Started" && offers.count == 2, "\(offers.count)")
        }
        peer.close()
    }
}
