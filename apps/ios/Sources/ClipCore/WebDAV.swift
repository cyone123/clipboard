import Foundation
#if canImport(FoundationXML)
import FoundationXML
#endif

struct DavResponse: Sendable {
    let status: Int
    var bytes = Data()
    var retryAfter: String?
    var etag: String?
}

struct DavDownload: Sendable {
    let file: URL
    let total: Int
    let prefix: Data

    init(file: URL, total: Int) {
        self.file = file
        self.total = total
        let saved = (try? Data(contentsOf: file, options: .mappedIfSafe)) ?? Data()
        prefix = saved.count < total ? saved : Data()
    }

    var range: String? { prefix.isEmpty ? nil : "bytes=\(prefix.count)-\(total-1)" }

    func start(status: Int, contentRange: String?) throws -> Data {
        if status == 200 { return Data() }
        guard status == 206, range != nil, contentRange == "bytes \(prefix.count)-\(total-1)/\(total)"
        else { throw DavError.invalid }
        return prefix
    }
}

typealias DavRequest = @Sendable (String, URL, Data?, [String:String], Int, DavDownload?) async throws -> DavResponse

#if !os(Windows)
import CryptoKit

private final class NoRedirect: NSObject, URLSessionTaskDelegate, Sendable {
    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest, completionHandler: @escaping @Sendable (URLRequest?) -> Void) {
        completionHandler(nil)
    }
}

private final class DavSession: Sendable {
    let session: URLSession

    init(user: String, password: String) {
        let config = URLSessionConfiguration.ephemeral
        config.urlCache = nil
        config.httpCookieStorage = nil
        config.urlCredentialStorage = nil
        let auth = Data((user + ":" + password).utf8).base64EncodedString()
        config.httpAdditionalHeaders = ["Authorization": "Basic " + auth]
        session = URLSession(configuration: config, delegate: NoRedirect(), delegateQueue: nil)
    }

    deinit { session.invalidateAndCancel() }

    func send(_ method: String, _ url: URL, _ bytes: Data?, _ headers: [String:String], _ limit: Int, _ download: DavDownload?) async throws -> DavResponse {
        var request = URLRequest(url: url)
        request.httpMethod = method
        request.httpBody = bytes
        for (key,value) in headers { request.setValue(value, forHTTPHeaderField: key) }
        let (stream,response) = try await session.bytes(for: request)
        defer { stream.task.cancel() }
        guard let http = response as? HTTPURLResponse else { throw DavError.invalid }
        var result = DavResponse(status: http.statusCode, retryAfter: http.value(forHTTPHeaderField: "Retry-After"))
        result.etag = http.value(forHTTPHeaderField: "ETag")
        guard (200..<300).contains(http.statusCode) else { return result }
        guard response.expectedContentLength <= limit else { throw DavError.invalid }
        if method == "PROPFIND" || method == "MKCOL" {
            let task = stream.task
            result.bytes = try await withTaskCancellationHandler {
                var body = Data()
                for try await byte in stream {
                    guard body.count < limit else { throw DavError.invalid }
                    body.append(byte)
                }
                return body
            } onCancel: { task.cancel() }
            return result
        }
        if let download {
            result.bytes = try download.start(status: result.status, contentRange: http.value(forHTTPHeaderField: "Content-Range"))
        }
        let hash = url.lastPathComponent
        let verify = method == "GET" && hash.isHex(64)
        if verify { result.bytes.reserveCapacity(limit) }
        var digest = SHA256()
        var checked = 0
        do {
            for try await byte in stream {
                guard result.bytes.count < limit else { throw DavError.invalid }
                result.bytes.append(byte)
                if verify && result.bytes.count - checked >= 65536 {
                    digest.update(data: result.bytes[checked...])
                    checked = result.bytes.count
                }
            }
        } catch {
            if let download, result.bytes.count > 0, result.bytes.count < limit {
                try? result.bytes.write(to: download.file, options: .atomic)
            }
            throw error
        }
        if verify {
            digest.update(data: result.bytes[checked...])
            guard Data(digest.finalize()).hex == hash else {
                if let download { try? FileManager.default.removeItem(at: download.file) }
                throw DavError.invalid
            }
        }
        if result.status == 206 && download != nil { result = DavResponse(status: 200,bytes: result.bytes) }
        return result
    }
}
#endif

public struct DavLocation: Sendable {
    let endpoint, root: URL
    let rootFolders: [URL]
    let accountKey: String
    public let targetKey: String

    public init(address: String, directory: String, user: String) throws {
        let address = address.trimmingCharacters(in: .whitespacesAndNewlines)
        let parts = directory.trimmingCharacters(in: CharacterSet(charactersIn: "/")).components(separatedBy: "/")
        guard let url = URL(string: address), url.scheme?.lowercased() == "https", let host = url.host, !host.isEmpty,
              url.user == nil, url.password == nil, url.query == nil, url.fragment == nil,
              !user.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty, !user.contains(":"),
              !url.pathComponents.contains(".."), !url.pathComponents.contains("."),
              !address.contains("\\"), !address.lowercased().contains("%2f"),
              parts.allSatisfy({ !$0.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty &&
                  $0 != "." && $0 != ".." && !$0.contains("\\") && !$0.contains("%") })
        else { throw DavError.invalid }
        endpoint = url.hasDirectoryPath ? url : url.appendingPathComponent("", isDirectory: true)
        var current = endpoint
        var folders = [URL]()
        for part in parts {
            current.appendPathComponent(part, isDirectory: true)
            folders.append(current)
        }
        root = current
        rootFolders = folders
        accountKey = Data("\(host.lowercased()):\(url.port ?? 443)\(endpoint.path)\n\(user)".utf8).digest.hex
        targetKey = Data((accountKey + "\n" + root.path).utf8).digest.hex
    }
}

public actor WebDAV: DavTransport {
    private let location: DavLocation
    private let history: History
    private let request: DavRequest
    private let listingTimeout: Duration
    private var root: URL { location.root }
    private var cache: String { "target:" + location.targetKey }
    private var account: String { "account:" + location.accountKey }

    init(location: DavLocation, history: History, listingTimeout: Duration = .seconds(20), request: @escaping DavRequest) {
        self.location = location
        self.history = history
        self.request = request
        self.listingTimeout = listingTimeout
    }

    #if !os(Windows)
    public init(address: String, directory: String, user: String, password: String, history: History) throws {
        guard !password.isEmpty else { throw DavError.invalid }
        let location = try DavLocation(address: address, directory: directory, user: user)
        let client = DavSession(user: user, password: password)
        self.init(location: location, history: history, request: { try await client.send($0,$1,$2,$3,$4,$5) })
    }
    #endif

    private func resolve(_ path: String) throws -> URL {
        guard !path.hasPrefix("/"), !path.contains("%"), !path.contains("\\"), !path.contains(":"),
              !path.split(separator: "/").contains(where: { $0 == ".." || $0 == "." }) else { throw DavError.invalid }
        var url = root
        let parts = path.split(separator: "/")
        for (index,part) in parts.enumerated() {
            url.appendPathComponent(String(part), isDirectory: index < parts.count - 1 || path.hasSuffix("/"))
        }
        return url
    }

    static func deadline(_ header: String?, now: Date) -> Date {
        if let header {
            if let seconds = Int(header), seconds >= 0 { return now.addingTimeInterval(TimeInterval(seconds)) }
            let format = DateFormatter()
            format.locale = Locale(identifier: "en_US_POSIX")
            format.timeZone = TimeZone(secondsFromGMT: 0)
            format.dateFormat = "EEE, dd MMM yyyy HH:mm:ss zzz"
            if let date = format.date(from: header), date > now { return date }
        }
        return now.addingTimeInterval(300)
    }

    @discardableResult
    private func send(_ method: String, _ url: URL, bytes: Data? = nil,
                      headers: [String:String] = [:], limit: Int = 262144, download: DavDownload? = nil) async throws -> Data {
        try await execute(method,url,bytes: bytes,headers: headers,limit: limit,download: download).bytes
    }

    private func execute(_ method: String, _ url: URL, bytes: Data?, headers: [String:String],
                         limit: Int = 262144, download: DavDownload? = nil) async throws -> DavResponse {
        try Task.checkCancellation()
        if let stored = try await history.value(account,"cooldown") {
            let parts = stored.split(separator: ":")
            if parts.count == 2, let code = Int(parts[0]), let time = Double(parts[1]),
               time.isFinite, time > Date().timeIntervalSince1970 {
                throw DavError.cooling(code,Date(timeIntervalSince1970: time))
            }
        }
        var headers = headers
        headers["Cache-Control"] = "no-cache"
        let response = try await request(method,url,bytes,headers,limit,download)
        let status = response.status
        if status == 400 {
            throw DavError.badRequest(method: method, resource: resourceName(url))
        }
        if status == 429 || status == 503 {
            let until = Self.deadline(response.retryAfter, now: Date())
            try await history.set(account,"cooldown","\(status):\(until.timeIntervalSince1970)")
            throw DavError.cooling(status,until)
        }
        guard (200..<300).contains(status), status != 206, status != 207 || method == "PROPFIND"
        else { throw DavError.http(status) }
        guard response.bytes.count <= limit else { throw DavError.invalid }
        return response
    }

    public func get(_ path: String, limit: Int) async throws -> Data? {
        do { return try await send("GET", resolve(path), limit: limit) }
        catch DavError.http(404) { return nil }
    }

    public func download(_ path: String, hash: String, size: Int) async throws -> Data {
        guard hash.isHex(64), size <= Change.imageLimit else { throw DavError.invalid }
        let file = history.bodies.appendingPathComponent(hash + ".dav-part")
        let state = DavDownload(file: file,total: size)
        var headers = ["Accept-Encoding":"identity"]
        headers["Range"] = state.range
        do {
            let data = try await send("GET",resolve(path),headers: headers,limit: size,download: state)
            try? FileManager.default.removeItem(at: file)
            return data
        } catch DavError.http(416) {
            try? FileManager.default.removeItem(at: file)
            throw DavError.invalid
        }
    }

    // Only fixed labels go into diagnostics. Never expose the configured URL or object IDs.
    private func resourceName(_ url: URL) -> String {
        let path = url.pathComponents.dropFirst(root.pathComponents.count)
        switch path.first {
        case "metadata": return "仓库元数据"
        case "blobs": return "外置正文"
        case "streams":
            if path.count == 1 { return "设备列表" }
            if path.count == 2 { return "设备目录" }
            return path.contains("batches") ? "同步批次" : "同步进度"
        default: return "仓库根目录"
        }
    }

    private func mkdir(_ directory: URL) async throws {
        do { try await send("MKCOL", directory) }
        catch DavError.http(405) { try await send("PROPFIND", directory, headers: ["Depth":"0"]) }
    }

    private func directoryExists(_ directory: URL) async throws -> Bool {
        do {
            try await send("PROPFIND", directory, headers: ["Depth":"0"])
            return true
        } catch DavError.http(404) { return false }
    }

    private func directoryKey(_ directory: URL) -> String {
        "dir:" + Data(directory.path.utf8).digest.hex
    }

    private func initializeRoot() async throws {
        var missing = [URL]()
        for directory in location.rootFolders.reversed() {
            if try await directoryExists(directory) { break }
            missing.append(directory)
        }
        for folder in missing.reversed() { try await mkdir(folder) }
    }

    private func checkMissingParent(_ folder: URL, after error: DavError) async throws {
        switch error {
        case .http(404), .http(409): break
        case .badRequest:
            if try await directoryExists(folder) { throw error }
        default: throw error
        }
    }

    private func ensure(_ directory: URL, force: Bool = false) async throws {
        if !force, try await history.value(cache,directoryKey(directory)) != nil { return }
        let base = root.pathComponents
        let parts = directory.pathComponents
        guard parts.starts(with: base) else { throw DavError.invalid }
        // Walk a finite list of components, without recursively trimming directory URLs.
        var folders = [root]
        var folder = root
        for part in parts.dropFirst(base.count) {
            folder.appendPathComponent(part,isDirectory: true)
            folders.append(folder)
        }
        var rebuild = force
        for (index, url) in folders.enumerated() {
            try Task.checkCancellation()
            let key = directoryKey(url)
            if !rebuild, try await history.value(cache,key) != nil { continue }
            if index == 0 {
                try await initializeRoot()
            } else {
                do { try await mkdir(url) }
                catch let error as DavError where !rebuild {
                    try await checkMissingParent(folders[index-1],after: error)
                    rebuild = true
                    try await initializeRoot()
                    for ancestor in folders[1...index] { try await mkdir(ancestor) }
                }
            }
            try await history.set(cache,key,"1")
        }
    }

    @discardableResult
    private func put(_ target: URL, _ data: Data, conditional: Bool) async throws -> DavResponse {
        let folder = target.deletingLastPathComponent()
        try await ensure(folder)
        let headers = conditional ? ["If-None-Match":"*"] : [:]
        do { return try await execute("PUT",target,bytes: data,headers: headers) }
        catch let error as DavError {
            try await checkMissingParent(folder,after: error)
            try await ensure(folder,force: true)
            return try await execute("PUT",target,bytes: data,headers: headers)
        }
    }

    private func move(_ from: URL, _ to: URL, replace: Bool) async throws {
        try await send("MOVE",from,headers: ["Destination":to.absoluteString, "Overwrite":replace ? "T" : "F"])
    }

    public func probe() async throws {
        try await history.clear(cache,"conditional")
        let a = try resolve("clip-probe-" + newID())
        let b = try resolve("clip-probe-" + newID())
        let first = Data("first".utf8), second = Data("second".utf8)
        var conditional = false
        do {
            do {
                try await put(a,first,conditional: true)
                do { try await put(a,second,conditional: true) }
                catch DavError.http(412) { conditional = true }
            } catch DavError.badRequest(method: "PUT", resource: _) {
                // Some servers reject If-None-Match. Verify the MOVE fallback below.
            } catch DavError.http(let code) where [405,409,501].contains(code) {}
            if !conditional { try await put(a,first,conditional: false) }
            guard try await send("GET",a) == first else { throw DavError.incompatible }
            try await move(a,b,replace: false)
            try await put(a,second,conditional: false)
            do {
                try await move(a,b,replace: false)
                throw DavError.incompatible
            } catch DavError.http(let code) where [409,412].contains(code) {}
            guard try await send("GET",b) == first else { throw DavError.incompatible }
            try await send("DELETE",a)
            try await send("DELETE",b)
            try await history.set(cache,"conditional",conditional ? "1" : "0")
        } catch {
            _ = try? await send("DELETE",a)
            _ = try? await send("DELETE",b)
            throw error
        }
    }

    private func conditionalCreate() async throws -> Bool {
        if try await history.value(cache,"conditional") == nil { try await probe() }
        return try await history.value(cache,"conditional") == "1"
    }

    public func create(_ path: String, bytes: Data, version: Int) async throws {
        let target = try resolve(path)
        if version == 2, try await conditionalCreate() {
            let created: DavResponse?
            do { created = try await put(target,bytes,conditional: true) }
            catch DavError.http(412) { created = nil }
            guard let actual = try await get(path,limit: bytes.count) else { throw DavError.invalid }
            if actual != bytes {
                // Repair only a truncated batch created by this PUT, never a pre-existing object.
                guard created?.status == 201, let tag = created?.etag,
                      tag.hasPrefix("\""), tag.hasSuffix("\""), strongTag(tag) != nil,
                      path.hasPrefix("streams/"), actual.count < bytes.count, bytes.starts(with: actual)
                else { throw DavError.invalid }
                let batch = try JSONDecoder().decode(DavBatch.self,from: bytes)
                guard batch.seq > 0, path == DavBatch.path(history.deviceID,batch.seq), batch.writerId == history.deviceID,
                      try await history.value("v2:\(batch.repositoryId):\(batch.writerId)", "digest") == bytes.digest.hex
                else { throw DavError.gap }
                if let raw = try await get("streams/\(batch.writerId)/head.json", limit: 4096) {
                    _ = try davObject(raw,["protocolVersion","repositoryId","writerId","seq"])
                    let head = try JSONDecoder().decode(DavHead.self,from: raw)
                    guard head.protocolVersion == 2, head.repositoryId == batch.repositoryId,
                          head.writerId == batch.writerId, head.seq == batch.seq-1 else { throw DavError.gap }
                } else if batch.seq != 1 { throw DavError.gap }
                try await send("PUT",target,bytes: bytes,headers: ["If-Match":tag])
                guard try await get(path,limit: bytes.count) == bytes else { throw DavError.gap }
            }
        } else {
            try await staged(path,bytes: bytes,replace: false,previous: nil)
            if version == 1 {
                guard try await get(path,limit: bytes.count) == bytes else { throw DavError.invalid }
            }
        }
    }

    public func replaceHead(_ path: String, bytes: Data, previous: Data?) async throws {
        try await staged(path,bytes: bytes,replace: true,previous: previous)
    }

    private func staged(_ path: String, bytes: Data, replace: Bool, previous: Data?) async throws {
        let target = try resolve(path)
        let temp = try resolve(path + "." + newID() + ".tmp")
        do {
            try await put(temp,bytes,conditional: false)
            guard try await send("GET",temp,limit: bytes.count) == bytes else { throw DavError.invalid }
            do {
                try await move(temp,target,replace: replace)
                return
            } catch DavError.http(let code) where !replace && [409,412].contains(code) {
                guard try await get(path,limit: bytes.count) == bytes else { throw DavError.invalid }
            } catch DavError.http(409) where replace {
                let xml = try await send("PROPFIND",target,headers: ["Depth":"0"])
                let tag = try WriterList().etag(xml,target: target)
                let current = try await get(path,limit: 4096)
                if current != bytes {
                    guard let previous, current == previous, let tag else { throw DavError.gap }
                    try await send("PUT",target,bytes: bytes,headers: ["If-Match":tag])
                    guard try await get(path,limit: 4096) == bytes else { throw DavError.gap }
                }
            }
        } catch {
            _ = try? await send("DELETE",temp)
            throw error
        }
        _ = try? await send("DELETE",temp)
    }

    public func emptyRoot() async throws -> Bool {
        try await ensure(root)
        let xml = try await send("PROPFIND", root, headers: ["Depth":"1"], limit: 1048576)
        return try WriterList().empty(xml,folder: root)
    }

    // Bound the complete network operation, including a stalled response body.
    private func listingRequest(_ method: String, _ folder: URL) async throws -> Data {
        let timeout = listingTimeout
        do {
            return try await withThrowingTaskGroup(of: Data.self) { group in
                group.addTask {
                    if method == "MKCOL" {
                        try await self.mkdir(folder)
                        return Data()
                    }
                    return try await self.send("PROPFIND",folder,headers: ["Depth":"1"],limit: 1048576)
                }
                group.addTask {
                    try await Task.sleep(for: timeout)
                    throw DavError.listingTimeout
                }
                defer { group.cancelAll() }
                guard let response = try await group.next() else { throw CancellationError() }
                return response
            }
        } catch URLError.timedOut { throw DavError.listingTimeout }
    }

    public func writers(progress: @Sendable (DavProgress) async -> Void) async throws -> [String] {
        let folder = root.appendingPathComponent("streams",isDirectory: true)
        let xml: Data
        await progress(DavProgress("请求设备列表 · PROPFIND"))
        do {
            xml = try await listingRequest("PROPFIND",folder)
        } catch DavError.http(404) {
            await progress(DavProgress("创建设备目录 · MKCOL"))
            _ = try await listingRequest("MKCOL",folder)
            await progress(DavProgress("重新请求设备列表 · PROPFIND"))
            xml = try await listingRequest("PROPFIND",folder)
        }
        try Task.checkCancellation()
        await progress(DavProgress("解析设备列表 · \(xml.count) 字节"))
        let ids: [String]
        do { ids = try WriterList().parse(xml,folder: folder) }
        catch { throw DavError.invalidListing }
        try await history.set(cache,directoryKey(root),"1")
        try await history.set(cache,directoryKey(folder),"1")
        return ids
    }
}

// Nutstore can return an unquoted opaque tag. Preserve the provider's exact token.
private func strongTag(_ value: String) -> String? {
    guard !value.isEmpty, !value.hasPrefix("W/"), !value.contains("*"), !value.contains(","),
          value.utf8.allSatisfy({ (33...126).contains($0) }) else { return nil }
    if value.contains("\"") {
        guard value.count > 2, value.first == "\"", value.last == "\"",
              !value.dropFirst().dropLast().contains("\"") else { return nil }
    }
    return value
}

final class WriterList: NSObject, XMLParserDelegate {
    private var entries = [(href: String, collection: Bool)]()
    private var href = "", tag = "", field = ""
    private var collection = false, valid = false
    private var responses = 0
    private var elements = [String]()
    private var propertyCollection = false
    private var status = "", propertyTag = ""

    private func decode(_ data: Data) throws {
        guard data.count <= 1048576, let xml = String(data: data, encoding: .utf8),
              !xml.contains("<!DOCTYPE"), !xml.contains("\0")
        else { throw DavError.invalid }
        let parser = XMLParser(data: data)
        parser.shouldProcessNamespaces = true
        parser.shouldResolveExternalEntities = false
        parser.externalEntityResolvingPolicy = .never
        parser.delegate = self
        guard parser.parse(), valid, elements.isEmpty, responses == entries.count, !entries.isEmpty else { throw DavError.invalid }
    }

    private func checked(_ value: String, base: URL) throws -> URL {
        guard let decoded = value.removingPercentEncoding, !decoded.contains("\\"),
              !decoded.split(separator: "/").contains(".."), !value.lowercased().contains("%2f"),
              let url = URL(string: value, relativeTo: base)?.absoluteURL,
              url.scheme == base.scheme, url.host == base.host, url.port == base.port,
              url.user == nil, url.password == nil, url.query == nil, url.fragment == nil else { throw DavError.invalid }
        return url
    }

    func empty(_ data: Data, folder: URL) throws -> Bool {
        try decode(data)
        guard entries.count == 1, entries[0].collection else { return false }
        return try checked(entries[0].href,base: folder).pathComponents == folder.pathComponents
    }

    func etag(_ data: Data, target: URL) throws -> String? {
        try decode(data)
        guard entries.count == 1, try checked(entries[0].href,base: target).pathComponents == target.pathComponents
        else { throw DavError.invalid }
        let value = tag.trimmingCharacters(in: .whitespacesAndNewlines)
        return strongTag(value)
    }

    func parse(_ data: Data, folder: URL) throws -> [String] {
        try decode(data)
        var ids = Set<String>()
        for entry in entries {
            let url = try checked(entry.href,base: folder)
            if url.pathComponents == folder.pathComponents { continue }
            let id = url.lastPathComponent
            guard entry.collection, id.isHex(32), url.pathComponents == folder.pathComponents + [id]
            else { throw DavError.invalid }
            ids.insert(id)
        }
        guard ids.count <= 256 else { throw DavError.invalid }
        return ids.sorted()
    }

    func parser(_ parser: XMLParser, didStartElement elementName: String, namespaceURI: String?,
                qualifiedName qName: String?, attributes attributeDict: [String:String]) {
        guard elements.count < 32, field.isEmpty else { parser.abortParsing(); return }
        elements.append(namespaceURI == "DAV:" ? elementName : "")
        switch elements {
        case ["multistatus"]: valid = true
        case ["multistatus","response"]:
            responses += 1
            guard responses <= 257 else { parser.abortParsing(); return }
            href = ""
            collection = false
        // Nested hrefs in lock/owner properties are not resource paths.
        case ["multistatus","response","href"]:
            guard href.isEmpty else { parser.abortParsing(); return }
            field = "href"
        case ["multistatus","response","propstat"]:
            status = ""
            propertyCollection = false
            propertyTag = ""
        case ["multistatus","response","propstat","status"]: field = "status"
        case ["multistatus","response","propstat","prop","getetag"]: field = "getetag"
        case ["multistatus","response","propstat","prop","resourcetype","collection"]: propertyCollection = true
        default: break
        }
    }

    func parser(_ parser: XMLParser, foundCharacters string: String) {
        switch field {
        case "href": href += string
        case "getetag": propertyTag += string
        case "status": status += string
        default: return
        }
        if href.utf8.count > 8192 || propertyTag.utf8.count > 4096 || status.utf8.count > 1024 {
            parser.abortParsing()
        }
    }

    func parser(_ parser: XMLParser, didEndElement elementName: String, namespaceURI: String?,
                qualifiedName qName: String?) {
        defer { _ = elements.popLast() }
        if elementName == field { field = "" }
        switch elements {
        case ["multistatus","response","propstat"]:
            let code = status.split(whereSeparator: { $0.isWhitespace }).dropFirst().first
            if status.isEmpty || code == "200" {
                collection = collection || propertyCollection
                if !propertyTag.isEmpty { tag = propertyTag }
            }
        case ["multistatus","response"]:
            let path = href.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !path.isEmpty else { parser.abortParsing(); return }
            entries.append((path,collection))
        default: break
        }
    }
}
