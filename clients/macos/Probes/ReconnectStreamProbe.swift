import Foundation

@MainActor
extension ReconnectProbe {
    private static let fileCount = 8

    private static func noise(_ length: Int) -> String {
        Data((0..<length * 3 / 4).map { _ in UInt8.random(in: 0...255) }).base64EncodedString()
    }

    private func change(_ revision: Int, tasks: [[String: Any]] = [], files: [[String: Any]] = []) throws {
        try replays[replays.count - 1].emit(["type": "memory.update", "event_id": "e", "update": [
            "update_id": "u\(revision)", "base_revision": revision, "next_task_id": 13, "upsert_tasks": tasks,
            "delete_task_ids": [], "upsert_files": files, "delete_file_ids": [], "upsert_items": [], "delete_item_ids": []
        ] as [String: Any]])
    }

    private static func streaming(_ work: (ReconnectProbe, MacSessionReplay) async throws -> Void) async throws {
        try await inFolder { location in
            let probe = saving(location)
            try await probe.startVoice()
            let now = Int(Date().timeIntervalSince1970) - 100
            try probe.change(0, tasks: (1...12).map {
                ["id": $0, "title": "Task \($0)", "request": "r", "source": "typed", "state": "done", "hidden": false, "created": now + $0]
            })
            for file in 1...fileCount {
                try probe.change(file, files: [["id": "file\(file)", "ciphertext": noise(45_000), "revision": 1,
                                                "owner_task_id": 1, "referenced_task_ids": []]])
            }
            try probe.loseTransport()
            try await probe.reconnect(2)
            let replay = probe.replays[1]
            try replay.emit(["type": "memory.history.request", "event_id": "e", "origin_revision": fileCount + 1,
                             "page_index": 0, "stream": "gzip-binary-v1"])
            try check(!chunks(replay).isEmpty, "第一段应立即发出")
            try await work(probe, replay)
            probe.session.disconnect()
        }
    }

    private static func chunks(_ replay: MacSessionReplay) -> [Data] {
        replay.sent.filter { $0["type"] as? String == "memory.history.stream" }
            .compactMap { ($0["binary"] as? String).flatMap { Data(base64Encoded: $0) } }
    }

    private static func turns(_ count: Int = 40) async {
        for _ in 0..<count {
            await withCheckedContinuation { turn in DispatchQueue.main.async { turn.resume() } }
        }
    }

    private static func number(_ data: Data, _ range: Range<Int>) -> Int {
        data.dropFirst(range.lowerBound).prefix(range.count).reduce(0) { $0 << 8 | Int($1) }
    }

    static func everyCompressedPageIsSent() async throws {
        try await streaming { _, replay in
            let atOnce = chunks(replay).count
            await turns()
            let sent = chunks(replay)
            try check(atOnce < sent.count, "应分段发送：\(atOnce)/\(sent.count)")
            var ids = [String]()
            var size = 0
            var index = 0
            var page = 0
            while index < sent.count {
                let count = number(sent[index], 20..<24)
                try check(count > 0 && index + count <= sent.count, "第 \(page) 页缺块")
                var compressed = Data()
                for (block, chunk) in sent[index..<index + count].enumerated() {
                    try check(number(chunk, 0..<8) == fileCount + 1 && number(chunk, 8..<16) == page
                              && number(chunk, 16..<20) == block && number(chunk, 20..<24) == count
                              && (25...32_792).contains(chunk.count), "第 \(page) 页第 \(block) 块")
                    compressed.append(chunk.dropFirst(24))
                }
                let body = try (compressed.dropFirst(10).dropLast(8) as NSData).decompressed(using: .zlib) as Data
                size += body.count
                ids += (try JSONSerialization.jsonObject(with: body) as? [[String: Any]] ?? []).map { "\($0["id"] ?? "")" }
                index += count
                page += 1
            }
            let expected = ["1", "2"] + (1...fileCount).map { "file\($0)" }
            try check(size > 262_144 && ids.sorted() == expected.sorted(), "\(size)：\(ids)")
        }
        print("PASS every compressed page of the stored tasks is sent in slices")
    }

    static func clearingStopsTheCompressedPages() async throws {
        try await streaming { probe, replay in
            let sent = chunks(replay).count
            probe.session.forgetTasks()
            await turns()
            try check(chunks(replay).count == sent, "清除后不再发送：\(sent)，\(chunks(replay).count)")
        }
        print("PASS clearing tasks stops the compressed pages")
    }

    static func losingTheConnectionStopsTheCompressedPages() async throws {
        try await streaming { probe, replay in
            let sent = chunks(replay).count
            try probe.loseTransport()
            await turns()
            try await probe.reconnect(3)
            await turns()
            try check(chunks(replay).count == sent && chunks(probe.replays[2]).isEmpty, "断线后不再发送：\(sent)，\(chunks(replay).count)")
        }
        print("PASS a lost connection stops the compressed pages")
    }
}
