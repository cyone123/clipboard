import Foundation
import Testing
@testable import ClipCore

private actor Server: DavTransport {
    var files = [String:Data]()
    var interrupt: Bool
    init(interrupt: Bool = true) { self.interrupt = interrupt }
    func get(_ path: String, limit: Int) throws -> Data? { files[path] }
    func download(_ path: String, hash: String, size: Int) throws -> Data {
        guard let data = files[path] else { throw ClipError.unavailable }
        return data
    }
    func remove(_ path: String) { files[path] = nil }
    func writers(progress: @Sendable (DavProgress) async -> Void) -> [String] {
        files.keys.filter { $0.hasSuffix("/head.json") }.map { String($0.split(separator: "/")[1]) }
    }
    func emptyRoot() -> Bool { files.isEmpty }
    func create(_ path: String, bytes: Data, version: Int) throws { try publish(path,bytes: bytes,replace: false) }
    func replaceHead(_ path: String, bytes: Data, previous: Data?) throws { try publish(path,bytes: bytes,replace: true) }
    func publish(_ path: String, bytes: Data, replace: Bool) throws {
        if !replace, let existing = files[path], existing != bytes { throw ClipError.conflict }
        files[path] = bytes
        if interrupt && replace { interrupt = false; throw DavError.http(503) }
    }
}

private actor ProgressLog {
    var updates = [DavProgress]()
    var refreshes = 0
    func record(_ item: DavProgress) { updates.append(item) }
    func refresh() { refreshes += 1 }
}

@Test func davPagedProgress() async throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    defer { try? FileManager.default.removeItem(at: root) }
    let a = try History(directory: root)
    let b = try History(directory: root.appendingPathComponent("receiver"))
    let server = Server(interrupt: false)
    let sender = DavSync(server,history: a)
    let log = ProgressLog()
    let receiver = DavSync(server,history: b) { await log.record($0) }
    let repo = try await sender.join(create: true)
    for index in 1...130 { try await a.paste(text: "private \(index)") }
    _ = try await sender.run(repository: repo) {}
    _ = try await receiver.run(repository: repo) { await log.refresh() }
    let updates = await log.updates
    #expect(updates.first?.stage == "核对仓库")
    #expect(updates.filter { $0.stage.hasSuffix("下载批次") }.map(\.completed) == [0,1,2])
    #expect(updates.filter { $0.stage.hasPrefix("提交批次") }.map(\.completed) == [0,64,128])
    #expect(updates.filter { $0.stage == "核对正文" }.map(\.completed) == [0,64,128,130])
    #expect(updates.last?.total == 130)
    #expect(updates.allSatisfy { !$0.description.contains("private") && !$0.description.contains(a.deviceID) })
    #expect(await log.refreshes == 1)
    #expect(try await receiver.pending(repo) == 0)
    #expect(try await b.items().count == 130)
}

private extension History {
    func injectInvalidCursor() throws {
        try db.run("INSERT INTO cursors VALUES(?,?)", [newID(),"invalid"])
    }
}

@Test func davInvalidCursorIsRecoverable() async throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    defer { try? FileManager.default.removeItem(at: root) }
    let history = try History(directory: root)
    try await history.injectInvalidCursor()
    await #expect(throws: ClipError.storage) { try await history.cursors() }
}

#if canImport(ImageIO)
@Test func davImageOriginalRoundTrip() async throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    defer { try? FileManager.default.removeItem(at: root) }
    let a = try History(directory: root)
    let b = try History(directory: root.appendingPathComponent("receiver"))
    let png = try #require(Data(base64Encoded: "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="))
    try await a.paste(picture: Picture.importing(png))
    let server = Server(interrupt: false)
    let sender = DavSync(server,history: a)
    let repo = try await sender.join(create: true)
    _ = try await sender.run(repository: repo) {}
    let log = ProgressLog()
    let receiver = DavSync(server,history: b) { await log.record($0) }
    #expect(try await receiver.run(repository: repo) {} == 0)
    let event = try #require(try await b.events().first)
    #expect(try await b.read(event) == png)
    #expect(await log.updates.contains { $0.stage == "下载正文" })
}
#endif

@Test func davResume() async throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    defer { try? FileManager.default.removeItem(at: root) }
    let a = try History(directory: root)
    let b = try History(directory: root.appendingPathComponent("b"))
    let server = Server()
    let first = DavSync(server, history: a)
    let second = DavSync(server, history: b)
    let repo = try await first.join(create: true)
    for n in 0...64 { try await a.paste(text: "dav \(n)") }
    do {
        _ = try await first.run(repository: repo) {}
        Issue.record("missing interruption")
    } catch DavError.http(503) {}
    let key = "v2:\(repo):\(a.deviceID)"
    let pending = try #require(try await a.value(key, "pending"))
    let path = DavBatch.path(a.deviceID, 1)
    #expect(try await server.get(path, limit: 262144) == Data(pending.utf8))
    #expect(try await a.position(key, "published") == 0)
    let resumed = try History(directory: root)
    _ = try await DavSync(server, history: resumed).run(repository: repo) {}
    #expect(try await resumed.position(key, "published") == 2)
    await server.remove(path)
    do {
        _ = try await second.run(repository: repo) {}
        Issue.record("skipped gap")
    } catch DavError.gap {}
    #expect(try await b.position("v2:\(repo):\(b.deviceID)", "read:" + a.deviceID) == 0)
    try await server.publish(path, bytes: Data(pending.utf8), replace: false)
    _ = try await second.run(repository: repo) {}
    #expect(try await b.items().count == 65)
    #expect(try await b.missing().isEmpty)
    let item = try #require(try await b.items().first)
    try await b.delete(item)
    _ = try await second.run(repository: repo) {}
    _ = try await first.run(repository: repo) {}
    #expect(try await a.items().count == 64)
    await server.remove("metadata/protocol.json")
    await #expect(throws: DavError.self) { try await second.join(create: true) }
    do {
        _ = try await first.run(repository: repo) {}
        Issue.record("wrong repository")
    } catch DavError.identity {}
}

@Test(arguments: [1,2]) func davFixtures(version: Int) throws {
    var root = URL(fileURLWithPath: #filePath)
    for _ in 0..<5 { root.deleteLastPathComponent() }
    let data = try Data(contentsOf: root.appendingPathComponent("protocol/fixtures/webdav.v\(version).json"))
    let fixtures = try #require(JSONSerialization.jsonObject(with: data) as? [[String:Any]])
    for fixture in fixtures {
        let bytes = try JSONSerialization.data(withJSONObject: fixture["batch"]!)
        let batch = try? DavBatch.decode(bytes, repo: String(repeating: "a", count: 32),
                                        writer: String(repeating: "b", count: 32), seq: 1, version: version)
        #expect((batch != nil) == (fixture["valid"] as? Bool))
    }
    #expect(DavBatch.path("a", 257) == "streams/a/batches/1/257.json")
}

@Test func davDirectory() throws {
    let parent = URL(string: "https://example.org/clip/streams/")!
    let id = newID()
    func list(_ path: String) throws -> [String] {
        let xml = """
        <multistatus xmlns="DAV:"><response><href>\(path)</href>
        <propstat><prop><resourcetype><collection/></resourcetype></prop></propstat></response></multistatus>
        """
        return try WriterList().parse(Data(xml.utf8), folder: parent)
    }
    #expect(try list("/clip/streams/" + id + "/") == [id])
    #expect(throws: (any Error).self) { try list("https://elsewhere.org/clip/streams/" + id) }
    #expect(throws: (any Error).self) { try list("/clip/other/" + id) }
}

@Test func davPackedBodies() async throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    defer { try? FileManager.default.removeItem(at: root) }
    let a = try History(directory: root)
    let b = try History(directory: root.appendingPathComponent("b"))
    let server = Server(interrupt: false)
    let first = DavSync(server,history: a)
    let second = DavSync(server,history: b)
    let repo = try await first.join(create: true)
    let text = "中文🌍\r\n\"\\e\u{301}\u{0}"
    let large = String(repeating: "\"", count: 140000)
    try await a.paste(text: text)
    try await a.paste(text: large)
    try await a.paste(text: "damaged")
    let event = try #require(try await a.events().last)
    let file = await a.bodies.appendingPathComponent(Data("damaged".utf8).digest.hex)
    try Data("preview".utf8).write(to: file)
    try await a.paste(text: "after")
    _ = try await first.run(repository: repo) {}
    let files = await server.files
    let path = DavBatch.path(a.deviceID,1)
    let one = try DavBatch.decode(#require(files[path]),repo: repo,writer: a.deviceID,seq: 1,version: 2)
    #expect(one.records.count == 1)
    #expect(one.records.first?.payload?.text?.utf8.elementsEqual(text.utf8) == true)
    let two = try DavBatch.decode(#require(files[DavBatch.path(a.deviceID,2)]),repo: repo,writer: a.deviceID,seq: 2,version: 2)
    #expect(two.records.compactMap { $0.payload?.kind } == [.blob,.missing,.inline])
    #expect(files.keys.filter { $0.hasPrefix("blobs/") }.count == 1)
    #expect(try await second.run(repository: repo) {} == 1)
    #expect(try await b.read(event) == nil)
    try Data("damaged".utf8).write(to: file)
    _ = try await first.run(repository: repo) {}
    #expect(await server.files[path] == files[path])
    try await b.clear("v2:\(repo):\(b.deviceID)", "retry:" + file.lastPathComponent)
    _ = try await second.run(repository: repo) {}
    #expect(try await b.read(event) == Data("damaged".utf8))
    #expect(try await b.missing().isEmpty)
    let bytes = try #require(files[path])
    for bad in [Data([0xef,0xbb,0xbf]) + bytes,
                Data("{\"seq\":1,".utf8) + bytes.dropFirst(),
                Data(String(decoding: bytes,as: UTF8.self).replacingOccurrences(of: "中文",with: "文字").utf8)] {
        #expect(throws: (any Error).self) { try DavBatch.decode(bad,repo: repo,writer: a.deviceID,seq: 1,version: 2) }
    }
}

@Test func davMigration() async throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    defer { try? FileManager.default.removeItem(at: root) }
    let a = try History(directory: root)
    let b = try History(directory: root.appendingPathComponent("b"))
    let server = Server(interrupt: false)
    let repo = newID()
    try await server.create("metadata/protocol.json",bytes: Data("{\"protocolVersion\":1,\"repositoryId\":\"\(repo)\"}".utf8),version: 1)
    let first = DavSync(server,history: a,version: 1)
    let source = DavSync(server,history: b,version: 1)
    let destination = Server()
    let target = DavSync(destination,history: b)
    await #expect(throws: DavError.self) { try await DavSync(server,history: b).join(create: true) }
    try await a.paste(text: "deleted")
    try await a.delete(#require(try await a.items().first))
    try await a.paste(text: "favorite")
    try await a.setFavorite(true,for: #require(try await a.items().first))
    _ = try await first.run(repository: repo) {}
    #expect(try await source.prepareMigration(repo) {} == 0)
    try await a.paste(text: "late")
    _ = try await first.run(repository: repo) {}
    await #expect(throws: DavError.self) { try await source.migrate(repo,to: target,targetKey: "test") {} }
    #expect(await destination.files.isEmpty)
    #expect(try await source.prepareMigration(repo) {} == 0)
    let before = await server.files
    await #expect(throws: DavError.self) { try await source.migrate(repo,to: target,targetKey: "test") {} }
    let id = try await source.migrate(repo,to: target,targetKey: "test") {}
    #expect(id != repo)
    #expect(await server.files == before)
    let c = try History(directory: root.appendingPathComponent("c"))
    _ = try await DavSync(destination,history: c).run(repository: id) {}
    #expect(try await c.events() == a.events())
    #expect(try await c.items().count == 2)
    #expect(try await c.items(favoritesOnly: true).count == 1)
    #expect(try await c.missing().isEmpty)
}

@Test func davConflictingBatchRollsBack() async throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    defer { try? FileManager.default.removeItem(at: root) }
    let a = try History(directory: root)
    let b = try History(directory: root.appendingPathComponent("b"))
    try await a.paste(text: "first")
    try await a.paste(text: "second")
    let events = try await a.events()
    let repo = newID()
    let key = "v2:\(repo):\(b.deviceID)"
    var records = [DavRecord(event: events[0],payload: DavPayload(kind: .inline,text: "first")),
                   DavRecord(event: events[1],payload: DavPayload(kind: .inline,text: "second"))]
    let json = String(decoding: try JSONEncoder().encode(events[1]),as: UTF8.self)
    let conflict = try Change.decode(Data(json.replacingOccurrences(of: events[1].opId,with: events[0].opId).utf8))
    records[1] = DavRecord(event: conflict,payload: records[1].payload)
    let batch = DavBatch(protocolVersion: 2,repositoryId: repo,writerId: a.deviceID,seq: 1,records: records)
    await #expect(throws: ClipError.self) { try await b.merge(batch,scope: key) }
    #expect(try await b.events().isEmpty)
    #expect(try await b.position(key,"read:" + a.deviceID) == 0)
    #expect(try await b.value(key,"inline:" + Data("first".utf8).digest.hex) == nil)
    #expect(try await b.read(events[0]) == nil)
}
