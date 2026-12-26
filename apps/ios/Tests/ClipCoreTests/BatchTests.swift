import Foundation
import Testing
@testable import ClipCore

@Test func batchOfferIncludesNullableRetryOf() throws {
    let items = [BatchItem(path: "目录", directory: true, size: nil),
                 BatchItem(path: "目录/a", directory: false, size: 1),
                 BatchItem(path: "b", directory: false, size: 2)]
    let first = try Manifest(items).summary
    let retry = try Manifest(items, retryOf: first.id).summary
    for summary in [first, retry] {
        let data = try JSONEncoder().encode(summary)
        let body = try #require(JSONSerialization.jsonObject(with: data) as? [String:Any])
        #expect(Set(body.keys) == ["id","digest","count","files","directories","knownBytes","unknownFiles","roots","retryOf"])
        if summary == first {
            #expect(body["retryOf"] is NSNull)
        } else {
            #expect(body["retryOf"] as? String == first.id)
        }
        #expect(try JSONDecoder().decode(BatchSummary.self, from: data) == summary)
    }
}

@Test func signedResumeKeys() throws {
    let file = BatchItem(path: "a", directory: false, size: 5_000_000_000)
    let summary = try Manifest([file]).summary
    let legacy = BatchKey(summary, entry: file.id)
    let encoded = try JSONEncoder().encode(legacy)
    let fields = try #require(JSONSerialization.jsonObject(with: encoded) as? [String:Any])
    #expect(fields["offset"] == nil)
    #expect(fields["manualResumes"] == nil)
    #expect(try JSONDecoder().decode(BatchKey.self, from: encoded).offset == nil)
    for offset in [0, 4_300_000_000] {
        let resume = BatchKey(summary, entry: file.id, hash: String(repeating: "a", count: 64), offset: offset, manualResumes: 2)
        let decoded = try JSONDecoder().decode(BatchKey.self, from: JSONEncoder().encode(resume))
        #expect(decoded.offset == offset)
        #expect(decoded.manualResumes == 2)
        #expect(decoded.hash == resume.hash)
        #expect(decoded.entry == file.id)
    }
}

@Test func batchVectors() throws {
    var root = URL(fileURLWithPath: #filePath)
    for _ in 0..<5 { root.deleteLastPathComponent() }
    let data = try Data(contentsOf: root.appendingPathComponent("protocol/fixtures/file-transfer.v2.json"))
    let vectors = try #require(JSONSerialization.jsonObject(with: data) as? [[String:Any]])
    for vector in vectors {
        let rows = try #require(vector["items"] as? [Any])
        func parse() throws -> Manifest {
            var items = [BatchItem]()
            for i in stride(from: 0, to: rows.count, by: 128) {
                let raw: [String:Any] = ["id":newID(), "digest":data.digest.hex,"index":i/128,
                                         "items":Array(rows[i...].prefix(128))]
                items += try BatchPage.decode(JSONSerialization.data(withJSONObject: raw)).items
            }
            return try Manifest(items)
        }
        if vector["valid"] as? Bool == true {
            let m = try parse()
            #expect(m.summary.digest == vector["digest"] as? String)
            #expect(m.pages.count == 2)
            #expect(try Manifest(summary: m.summary, pages: m.pages).items == m.items)
            #expect(throws: (any Error).self) { try Manifest(summary: m.summary, pages: [m.pages[0],m.pages[0]]) }
            #expect(throws: (any Error).self) { try Manifest(summary: m.summary, pages: [m.pages[0]]) }
        } else {
            #expect(throws: (any Error).self) { try parse() }
        }
    }
}

@Test func batchPaths() throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    let fm = FileManager.default
    try fm.createDirectory(at: root.appendingPathComponent("Test/empty"), withIntermediateDirectories: true)
    defer { try? fm.removeItem(at: root) }
    let data = Data("text".utf8)
    try data.write(to: root.appendingPathComponent("Test/source"))
    let scan = try BatchSelection.scan([root.appendingPathComponent("Test")])
    let m = try Manifest(scan.items)
    #expect(m.summary.directories == 2)
    let file = try #require(m.items.first { !$0.directory })
    #expect(m.retryItems([file.id]).map(\.path) == ["Test","Test/source"])
    var folder = try BatchFolder(root, bytes: 4)
    let dir = try folder.prepare(m.items[0])
    #expect(dir.lastPathComponent == "Test (1)")
    let target = try folder.prepare(file)
    let sink = try BatchSink(target: target, size: 4)
    try sink.append(data)
    try sink.publish(bytes: 4, digest: data.digest.hex)
    #expect(try Data(contentsOf: target) == data)
    var retry = try BatchFolder(root, bytes: 4, previous: folder.mapping)
    #expect(try retry.prepare(m.items[0]).lastPathComponent == "Test (1)")
    let second = try retry.prepare(file)
    #expect(second.lastPathComponent == "source (1)")
    let corrupt = try BatchSink(target: second, size: 4)
    try corrupt.append(data)
    #expect(throws: BatchError.self) { try corrupt.publish(bytes: 4, digest: Data().digest.hex) }
    corrupt.discard()
    #expect(try fm.contentsOfDirectory(atPath: dir.path) == ["source"])
    #if !os(Windows)
    let link = root.appendingPathComponent("link")
    try fm.createSymbolicLink(at: link, withDestinationURL: dir)
    #expect(throws: (any Error).self) { try BatchSelection.scan([link]) }
    #expect(throws: (any Error).self) { try BatchFolder(link, bytes: 0) }
    #endif
}

@Test func batchLimits() throws {
    let a = BatchItem(path: "a", directory: false, size: Int.max)
    let b = BatchItem(path: "b", directory: false, size: 1)
    #expect(throws: BatchError.self) { try Manifest([a,b]) }
    #expect(throws: BatchError.self) { try Manifest([BatchItem(path: "e\u{301}", directory: false, size: 0)]) }
    #expect(throws: BatchError.self) { try Manifest(Array(repeating: a, count: 10001)) }
    let huge = (0..<128).map { n in BatchItem(path: String(repeating: "文", count: 240) + "\(n)", directory: false, size: 0) }
    #expect(try Manifest(huge).summary.files == 128)
}

@Test func journalRecovery() async throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    defer { try? FileManager.default.removeItem(at: root) }
    let store = try History(directory: root)
    let peer = newID()
    let item = BatchItem(path: "file", directory: false, size: 0)
    let task = try Manifest([item]).summary
    let row = BatchStatus(task: task, sender: peer, recipient: store.deviceID, state: "accepted")
    try await store.saveBatch(peer, row)
    let receipt = BatchKey(task, entry: item.id, hash: Data().digest.hex)
    try await store.queueResult(peer, receipt)
    try await store.queueResult(peer, receipt)
    let reopened = try History(directory: root)
    #expect(try await reopened.savedBatches(peer).first?.state == "interrupted")
    #expect(try await reopened.resultsToSend(peer).count == 1)
    #expect(try await reopened.resultsToSend(newID()).isEmpty)
    try await reopened.sentResult(peer, receipt)
    #expect(try await store.resultsToSend(peer).isEmpty)
}

@Test(.enabled(if: ProcessInfo.processInfo.environment["CLIP_LARGE_TEST"] == "1"))
func largeBatchStream() throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
    defer { try? FileManager.default.removeItem(at: root) }
    let target = root.appendingPathComponent("large.bin")
    let size = (1 << 30) + 1
    let sink = try BatchSink(target: target, size: size)
    let buffer = Data(repeating: 0, count: 65536)
    for _ in 0..<16384 { try sink.append(buffer) }
    try sink.append(Data([0]))
    try sink.publish(bytes: size, digest: "6d9bfe50425f2dfe4e2ac07efee1f0bc9d567348ad4aed62704ffe6f5884e9a8")
    #expect(try target.resourceValues(forKeys: [.fileSizeKey]).fileSize == size)
}

@Test func changedSourceRetry() throws {
    let fm = FileManager.default
    let root = fm.temporaryDirectory.appendingPathComponent(newID())
    try fm.createDirectory(at: root, withIntermediateDirectories: true)
    defer { try? fm.removeItem(at: root) }
    let a = root.appendingPathComponent("a")
    let b = root.appendingPathComponent("b")
    try Data([1]).write(to: a)
    try Data([2]).write(to: b)
    let scan = try BatchSelection.scan([a,b])
    let entry = scan.items[0]
    let source = try #require(scan.sources[entry.id])
    try Data([1,2,3]).write(to: a)
    try fm.removeItem(at: b)
    #expect(throws: (any Error).self) { try source.openLocation(a, item: entry) }
    let retry = try scan.retry([entry.id], roots: [a,b])
    #expect(retry.items.count == 1)
    #expect(retry.items[0].size == 3)
    #expect(retry.items[0].id == entry.id)
}

@Test func caseCollisionAndLateConflict() throws {
    let fm = FileManager.default
    let root = fm.temporaryDirectory.appendingPathComponent(newID())
    try fm.createDirectory(at: root, withIntermediateDirectories: true)
    defer { try? fm.removeItem(at: root) }
    var folder = try BatchFolder(root, bytes: 0)
    _ = try folder.prepare(BatchItem(path: "A", directory: false, size: 0))
    let url = try folder.prepare(BatchItem(path: "a", directory: false, size: 0))
    #expect(url.lastPathComponent == "a (1)")
    let sink = try BatchSink(target: url, size: 0)
    try Data([1]).write(to: url)
    #expect(throws: (any Error).self) { try sink.publish(bytes: 0, digest: Data().digest.hex) }
    sink.discard()
    #expect(try Data(contentsOf: url) == Data([1]))
}

@Test func manifestPageBudget() throws {
    var path = ""
    var entries = [BatchItem]()
    for _ in 0..<5 {
        if !path.isEmpty { path += "/" }
        path += String(repeating: "中", count: 200)
        entries.append(BatchItem(path: path, directory: true, size: nil))
    }
    for n in 0..<120 { entries.append(BatchItem(path: path + "/\(n)", directory: false, size: 1)) }
    #expect(throws: BatchError.self) { try Manifest(entries) }
}
