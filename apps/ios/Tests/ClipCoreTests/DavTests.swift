import Foundation
import Testing
@testable import ClipCore

private actor Server: DavTransport {
    var files = [String:Data]()
    var interrupt = true
    func get(_ path: String, limit: Int) throws -> Data? { files[path] }
    func remove(_ path: String) { files[path] = nil }
    func writers() -> [String] {
        files.keys.filter { $0.hasSuffix("/head.json") }.map { String($0.split(separator: "/")[1]) }
    }
    func publish(_ path: String, bytes: Data, replace: Bool) throws {
        if !replace, let existing = files[path], existing != bytes { throw ClipError.conflict }
        files[path] = bytes
        if interrupt && replace { interrupt = false; throw DavError.http(503) }
    }
}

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
    let pending = try #require(try await a.value(repo, "pending"))
    let path = DavBatch.path(a.deviceID, 1)
    #expect(try await server.get(path, limit: 262144) == Data(pending.utf8))
    #expect(try await a.position(repo, "published") == 0)
    let resumed = try History(directory: root)
    _ = try await DavSync(server, history: resumed).run(repository: repo) {}
    #expect(try await resumed.position(repo, "published") == 2)
    await server.remove(path)
    do {
        _ = try await second.run(repository: repo) {}
        Issue.record("skipped gap")
    } catch DavError.gap {}
    #expect(try await b.position(repo, "read:" + a.deviceID) == 0)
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
    let next = try await second.join(create: true)
    #expect(try await a.position(next, "published") == 0)
    do {
        _ = try await first.run(repository: repo) {}
        Issue.record("wrong repository")
    } catch DavError.identity {}
}

@Test func davFixtures() throws {
    var root = URL(fileURLWithPath: #filePath)
    for _ in 0..<5 { root.deleteLastPathComponent() }
    let data = try Data(contentsOf: root.appendingPathComponent("protocol/fixtures/webdav.v1.json"))
    let fixtures = try #require(JSONSerialization.jsonObject(with: data) as? [[String:Any]])
    for fixture in fixtures {
        let bytes = try JSONSerialization.data(withJSONObject: fixture["batch"]!)
        let batch = try? DavBatch.decode(bytes, repo: String(repeating: "a", count: 32),
                                        writer: String(repeating: "b", count: 32), seq: 1)
        #expect((batch != nil) == (fixture["valid"] as? Bool))
    }
    #expect(DavBatch.path("a", 257) == "streams/a/batches/1/257.json")
}


#if !os(Windows)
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
#endif
