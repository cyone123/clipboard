import Foundation
import Testing
@testable import ClipCore

private actor MockDAV {
    let conditional: Bool
    var files = [String:Data]()
    var requests = [String]()
    var directories: Set<String> = ["/dav", "/dav/clipboard", "/dav/clipboard/v2"]
    var created = [String]()
    var tag = "\"strong\""
    var throttle: Int?
    var loseMove = false
    var truncateBatch = false

    init(conditional: Bool = true) { self.conditional = conditional }
    func reset() { requests.removeAll() }
    func addDirectory(_ path: String) { directories.insert(path) }
    func removeDirectory(_ path: String) { directories.remove(path) }
    func weakTag() { tag = "W/\"weak\"" }
    func limit(_ code: Int) { throttle = code }
    func truncate() { truncateBatch = true }
    func interrupt() { loseMove = true }

    nonisolated var request: DavRequest {
        { method,url,body,headers,limit,_ in try await self.send(method,url,body,headers,limit) }
    }
    func send(_ method: String, _ url: URL, _ bytes: Data?, _ headers: [String:String], _ limit: Int) throws -> DavResponse {
        let path = url.path
        requests.append(method)
        if let throttle { return DavResponse(status: throttle,retryAfter: "120") }
        switch method {
        case "MKCOL":
            guard directories.contains(url.deletingLastPathComponent().path) else { return DavResponse(status: 400) }
            if !directories.insert(path).inserted { return DavResponse(status: 405) }
            created.append(path)
            return DavResponse(status: 201)
        case "PUT":
            guard directories.contains(url.deletingLastPathComponent().path) else { return DavResponse(status: 400) }
            if conditional, headers["If-None-Match"] == "*", files[path] != nil { return DavResponse(status: 412) }
            if path.hasSuffix("head.json") {
                #expect(headers["If-Match"] == "\"strong\"")
            }
            if path.contains("/batches/"), truncateBatch {
                truncateBatch = false
                files[path] = bytes.map { Data($0.prefix(32)) }
                return DavResponse(status: 201,etag: "\"truncated\"")
            }
            if path.contains("/batches/"), files[path] != nil {
                #expect(headers["If-Match"] == "\"truncated\"")
            }
            files[path] = bytes
        case "GET":
            guard let data = files[path] else { return DavResponse(status: 404) }
            return DavResponse(status: 200,bytes: data)
        case "DELETE": files[path] = nil
        case "MOVE":
            let to = try #require(URL(string: headers["Destination"] ?? "")?.path)
            if files[to] != nil { return DavResponse(status: headers["Overwrite"] == "F" ? 412 : 409) }
            files[to] = files.removeValue(forKey: path)
            if loseMove && to.hasSuffix("head.json") { loseMove = false; throw DavError.http(502) }
        case "PROPFIND":
            #expect(bytes == nil)
            guard directories.contains(path) || files[path] != nil else { return DavResponse(status: 404) }
            let prop = headers["Depth"] == "0" ? "<getetag>\(tag)</getetag>" : "<resourcetype><collection/></resourcetype>"
            let xml = "<multistatus xmlns=\"DAV:\"><response><href>\(path)</href><propstat><prop>\(prop)</prop></propstat></response></multistatus>"
            return DavResponse(status: 207,bytes: Data(xml.utf8))
        default: throw DavError.invalid
        }
        return DavResponse(status: 204)
    }
}

@Test func davFirstSyncRequiresParents() async throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    defer { try? FileManager.default.removeItem(at: root) }
    let history = try History(directory: root)
    let mock = MockDAV()
    let dav = try WebDAV(location: location(),history: history,request: mock.request)
    try await dav.probe()
    let sync = DavSync(dav,history: history)
    let repo = try await sync.join(create: true)
    try await history.paste(text: "first sync")
    _ = try await sync.run(repository: repo) {}
    let base = "/dav/clipboard/v2"
    let stream = base + "/streams/" + history.deviceID
    #expect(await mock.created == [base + "/metadata", base + "/streams", stream, stream + "/batches", stream + "/batches/0"])
}

private actor ListingStages {
    var stages = [String]()
    func record(_ progress: DavProgress) { stages.append(progress.stage) }
}

@Test func davListingCreatesOnlyWhenMissing() async throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    defer { try? FileManager.default.removeItem(at: root) }
    let mock = MockDAV()
    let history = try History(directory: root)
    let dav = try WebDAV(location: location(),history: history,request: mock.request)
    let stages = ListingStages()
    _ = try await dav.writers { await stages.record($0) }
    #expect(await mock.requests == ["PROPFIND","MKCOL","PROPFIND"])
    #expect(await stages.stages.last?.hasPrefix("解析设备列表") == true)
    await mock.reset()
    _ = try await dav.writers { _ in }
    #expect(await mock.requests == ["PROPFIND"])
    await mock.reset()
    await mock.limit(403)
    await #expect(throws: DavError.self) { try await dav.writers { _ in } }
    #expect(await mock.requests == ["PROPFIND"])
}

@Test func davStalledListingTimesOut() async throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    defer { try? FileManager.default.removeItem(at: root) }
    let history = try History(directory: root)
    let dav = try WebDAV(location: location(),history: history,listingTimeout: .milliseconds(50)) {
        method,url,body,headers,_,_ in
        #expect(method == "PROPFIND")
        #expect(url.absoluteString == "https://example.org/dav/clipboard/v2/streams/")
        #expect(body == nil && headers["Depth"] == "1")
        try await Task.sleep(for: .seconds(5))
        return DavResponse(status: 207)
    }
    let start = ContinuousClock.now
    do {
        _ = try await dav.writers { _ in }
        Issue.record("stalled listing accepted")
    } catch DavError.listingTimeout {}
    #expect(start.duration(to: .now) < .seconds(2))
}

@Test func davListingIgnoresLockPropertiesAndBoundsXML() throws {
    let base = URL(string:"https://example.org/dav/clipboard/v2/streams/")!
    let id = newID()
    let entry = """
    <D:response><D:href>\(base.absoluteString)\(id)/</D:href><D:propstat><D:prop>
    <D:resourcetype><D:collection/></D:resourcetype>
    <D:lockdiscovery><D:activelock><D:owner><D:href>ignored</D:href></D:owner></D:activelock></D:lockdiscovery>
    </D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>
    """
    func parse(_ content: String) throws -> [String] {
        let xml = "<D:multistatus xmlns:D=\"DAV:\">\(content)</D:multistatus>"
        return try WriterList().parse(Data(xml.utf8),folder: base)
    }
    #expect(try parse(entry) == [id])
    #expect(throws: DavError.self) { try parse(entry.replacingOccurrences(of: "200 OK",with: "404 Not Found")) }
    #expect(throws: DavError.self) { try parse(String(repeating: entry,count: 258)) }
    #expect(throws: DavError.self) { try parse(String(repeating: "<a>",count: 40) + entry + String(repeating: "</a>",count: 40)) }
}

@Test func davNestedRootAndStaleDirectory() async throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    defer { try? FileManager.default.removeItem(at: root) }
    let history = try History(directory: root)
    let mock = MockDAV()
    let dav = try WebDAV(location: location("nested/v2"),history: history,request: mock.request)
    try await dav.probe()
    #expect(await mock.created == ["/dav/nested","/dav/nested/v2"])
    let folder = "/dav/nested/v2/blobs/ab"
    try await dav.create("blobs/ab/one",bytes: Data([1]),version: 2)
    await mock.removeDirectory(folder)
    try await dav.create("blobs/ab/two",bytes: Data([2]),version: 2)
    #expect(await mock.created.suffix(3) == ["/dav/nested/v2/blobs",folder,folder])
}

@Test func davBadRequestDiagnostic() async throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    defer { try? FileManager.default.removeItem(at: root) }
    let history = try History(directory: root)
    let mock = MockDAV()
    await mock.limit(400)
    let dav = try WebDAV(location: location(),history: history,request: mock.request)
    do {
        _ = try await dav.get("streams/\(history.deviceID)/head.json",limit: 4096)
        Issue.record("expected HTTP 400")
    } catch let error as DavError {
        #expect(error.errorDescription == "WebDAV 请求被拒绝（HTTP 400 · GET · 同步进度）。")
    }
}

private func location(_ dir: String = "clipboard/v2/") throws -> DavLocation {
    try DavLocation(address: "https://example.org/dav",directory: dir,user: "test")
}

@Test func davRootValidation() throws {
    #expect(try location("/中文/子 目录/").root.path == "/dav/中文/子 目录")
    for path in ["../outside","a//b","folder\\other","%2e%2e","/","./test"] {
        #expect(throws: DavError.self) { try location(path) }
    }
}

@Test(arguments: [true,false], [true,false]) func davBudget(conditional: Bool, interrupt: Bool) async throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    defer { try? FileManager.default.removeItem(at: root) }
    let history = try History(directory: root)
    let mock = MockDAV(conditional: conditional)
    let location = try location()
    let dav = WebDAV(location: location,history: history,request: mock.request)
    let sync = DavSync(dav,history: history)
    let repo = try await sync.join(create: true)
    #expect(try await sync.join(create: true) == repo)
    await mock.addDirectory("/dav/clipboard/v2/streams")
    for n in 1...64 { try await history.paste(text: "test \(n)") }
    await mock.reset()
    if interrupt {
        await mock.interrupt()
        await #expect(throws: DavError.self) { try await sync.run(repository: repo) {} }
    } else {
        _ = try await sync.run(repository: repo) {}
    }
    let calls = await mock.requests.filter { $0 != "MKCOL" }
    #expect(Array(calls.prefix(3)) == ["GET","PROPFIND","GET"])
    #expect(Array(calls.dropFirst(3).dropLast(interrupt ? 1 : 0)) == (conditional ? ["PUT","GET","PUT","GET","MOVE"] : ["PUT","GET","MOVE","PUT","GET","MOVE"]))
    #expect(await mock.files.keys.allSatisfy { !$0.contains("/blobs/") && !$0.hasSuffix(".tmp") })
    await mock.reset()
    let resumed = DavSync(WebDAV(location: location,history: history,request: mock.request),history: history)
    _ = try await resumed.run(repository: repo) {}
    #expect(await mock.requests == (interrupt ? ["GET","PROPFIND","GET","GET"] : ["GET","PROPFIND","GET"]))
    try await history.paste(text: "second batch")
    _ = try await resumed.run(repository: repo) {}
    let head = "/dav/clipboard/v2/streams/\(history.deviceID)/head.json"
    let saved = try #require(await mock.files[head])
    #expect(try JSONDecoder().decode(DavHead.self,from: saved).seq == 2)
    await mock.weakTag()
    try await history.paste(text: "third batch")
    await #expect(throws: DavError.self) { try await resumed.run(repository: repo) {} }
    #expect(await mock.files[head] == saved)
    #expect(try await resumed.pending(repo) == 1)
}

@Test(arguments: [429,503]) func davAccountCooldown(code: Int) async throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    defer { try? FileManager.default.removeItem(at: root) }
    let history = try History(directory: root)
    let mock = MockDAV()
    await mock.limit(code)
    for path in ["a","b"] {
        let dav = try WebDAV(location: location(path), history: history, request: mock.request)
        do {
            _ = try await dav.get("test",limit: 100)
            Issue.record("throttled request accepted")
        } catch DavError.cooling(let status,let until) {
            #expect(status == code)
            #expect(until.timeIntervalSinceNow > 110)
        }
    }
    #expect(await mock.requests == ["GET"])
}

@Test func davRange() throws {
    let file = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    defer { try? FileManager.default.removeItem(at: file) }
    let prefix = Data("abc".utf8)
    try prefix.write(to: file)
    let state = DavDownload(file: file,total: 10)
    #expect(state.range == "bytes=3-9")
    #expect(try state.start(status: 206, contentRange: "bytes 3-9/10") == prefix)
    #expect(try state.start(status: 200, contentRange: nil).isEmpty)
    #expect(throws: DavError.self) { try state.start(status: 206,contentRange: "bytes 2-9/10") }
}

@Test func davLegacyAccount() throws {
    let id = newID()
    let data = try JSONEncoder().encode(["address":"https://example.org/dav/clipboard/v1/",
                                         "user":"test","password":"secret","repository":id])
    let saved = try DavAccount.decode(data)
    #expect(saved.version == 1)
    #expect(saved.repository == id)
    #expect(saved.directory == "clipboard/v1/")
    #expect(try saved.target() == location("clipboard/v1/").targetKey)
    #expect(try DavAccount.decode(JSONEncoder().encode(saved)).version == 1)
    #expect(DavAccount().directory == "clipboard/v2/")
    #expect(!DavAccount().automatic)
}

@Test func davTruncatedNewBatch() async throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    defer { try? FileManager.default.removeItem(at: root) }
    let history = try History(directory: root)
    let mock = MockDAV()
    let dav = try WebDAV(location: location(),history: history,request: mock.request)
    let sync = DavSync(dav,history: history)
    let repo = try await sync.join(create: true)
    try await history.paste(text: "partial PUT")
    await mock.truncate()
    _ = try await sync.run(repository: repo) {}
    let bytes = try #require(await mock.files["/dav/clipboard/v2/" + DavBatch.path(history.deviceID,1)])
    let batch = try DavBatch.decode(bytes,repo: repo,writer: history.deviceID,seq: 1,version: 2)
    #expect(batch.records.first?.payload?.text == "partial PUT")
}
