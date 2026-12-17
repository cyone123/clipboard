#if !os(Windows)
import Foundation

private final class NoRedirect: NSObject, URLSessionTaskDelegate, Sendable {
    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest, completionHandler: @escaping @Sendable (URLRequest?) -> Void) {
        completionHandler(nil)
    }
}

public actor WebDAV: DavTransport {
    private let root: URL
    private let session: URLSession
    private var directories = Set<URL>()

    public init(address: String, user: String, password: String) throws {
        guard let url = URL(string: address), url.scheme == "https", url.host != nil,
              url.user == nil, url.password == nil, url.query == nil, url.fragment == nil,
              !user.contains(":"), !url.pathComponents.contains("..") else { throw DavError.invalid }
        root = url.hasDirectoryPath ? url : url.appendingPathComponent("", isDirectory: true)
        let config = URLSessionConfiguration.ephemeral
        config.urlCache = nil
        config.httpCookieStorage = nil
        config.urlCredentialStorage = nil
        let auth = Data((user + ":" + password).utf8).base64EncodedString()
        config.httpAdditionalHeaders = ["Authorization": "Basic " + auth]
        session = URLSession(configuration: config, delegate: NoRedirect(), delegateQueue: nil)
    }

    deinit { session.invalidateAndCancel() }

    private func resolve(_ path: String) throws -> URL {
        guard !path.hasPrefix("/"), !path.contains("%"), !path.contains("\\"), !path.contains(":"),
              !path.split(separator: "/").contains(where: { $0 == ".." || $0 == "." }) else { throw DavError.invalid }
        return root.appending(path: path)
    }

    @discardableResult
    private func send(_ method: String, _ url: URL, bytes: Data? = nil,
                      headers: [String:String] = [:], limit: Int = 262144) async throws -> Data {
        try Task.checkCancellation()
        var request = URLRequest(url: url)
        request.httpMethod = method
        request.httpBody = bytes
        for (key,value) in headers { request.setValue(value, forHTTPHeaderField: key) }
        let (stream,response) = try await session.bytes(for: request)
        defer { stream.task.cancel() }
        guard let http = response as? HTTPURLResponse else { throw DavError.invalid }
        guard (200..<300).contains(http.statusCode) else { throw DavError.http(http.statusCode) }
        guard response.expectedContentLength <= limit else { throw DavError.invalid }
        var result = Data()
        for try await byte in stream {
            guard result.count < limit else { throw DavError.invalid }
            result.append(byte)
        }
        return result
    }

    public func get(_ path: String, limit: Int) async throws -> Data? {
        do { return try await send("GET", resolve(path), limit: limit) }
        catch DavError.http(404) { return nil }
    }

    private func ensure(_ directory: URL) async throws {
        if directories.contains(directory) { return }
        do { try await send("MKCOL", directory) }
        catch DavError.http(405) { try await send("PROPFIND", directory, headers: ["Depth":"0"]) }
        catch DavError.http(409) {
            let parent = directory.deletingLastPathComponent()
            guard parent != directory else { throw DavError.invalid }
            try await ensure(parent)
            try await send("MKCOL", directory)
        }
        directories.insert(directory)
    }

    public func publish(_ path: String, bytes: Data, replace: Bool) async throws {
        if !replace, let data = try await get(path, limit: bytes.count) {
            guard data == bytes else { throw DavError.invalid }
            return
        }
        let target = try resolve(path)
        try await ensure(target.deletingLastPathComponent())
        let tmp = path + "." + newID() + ".tmp"
        let temp = try resolve(tmp)
        do {
            try await send("PUT", temp, bytes: bytes)
            guard try await get(tmp, limit: bytes.count) == bytes else { throw DavError.invalid }
            do {
                try await send("MOVE", temp, headers: ["Destination":target.absoluteString, "Overwrite":replace ? "T" : "F"])
            } catch DavError.http(let code) where !replace && [409,412].contains(code) {
                _ = try? await send("DELETE", temp)
            }
            guard try await get(path, limit: bytes.count) == bytes else { throw DavError.invalid }
        } catch {
            _ = try? await send("DELETE", temp)
            throw error
        }
    }

    public func probe() async throws {
        let path = ".probe/" + newID()
        try await publish(path, bytes: Data("Clip WebDAV".utf8), replace: false)
        try await send("DELETE", resolve(path))
    }

    public func writers() async throws -> [String] {
        let folder = try resolve("streams/")
        try await ensure(folder)
        let xml = try await send("PROPFIND", folder, headers: ["Depth":"1"], limit: 1048576)
        return try WriterList().parse(xml, folder: folder)
    }
}

final class WriterList: NSObject, XMLParserDelegate {
    private var hrefs = [String]()
    private var href = ""
    private var inHref = false
    private var collection = false
    private var valid = false
    private var responses = 0

    func parse(_ data: Data, folder: URL) throws -> [String] {
        guard let xml = String(data: data, encoding: .utf8), !xml.contains("<!DOCTYPE"), !xml.contains("\0")
        else { throw DavError.invalid }
        let parser = XMLParser(data: data)
        parser.shouldProcessNamespaces = true
        parser.shouldResolveExternalEntities = false
        parser.externalEntityResolvingPolicy = .never
        parser.delegate = self
        guard parser.parse(), valid, responses == hrefs.count, !hrefs.isEmpty else { throw DavError.invalid }
        var ids = Set<String>()
        for value in hrefs {
            guard let url = URL(string: value, relativeTo: folder)?.absoluteURL,
                  url.scheme == folder.scheme, url.host == folder.host, url.port == folder.port,
                  url.user == nil, url.password == nil, url.query == nil, url.fragment == nil,
                  !value.contains(".."), !value.lowercased().contains("%2f") else { throw DavError.invalid }
            if url.pathComponents == folder.pathComponents { continue }
            let id = url.lastPathComponent
            guard url.deletingLastPathComponent().pathComponents == folder.pathComponents, id.isHex(32)
            else { throw DavError.invalid }
            ids.insert(id)
        }
        guard ids.count <= 256 else { throw DavError.invalid }
        return ids.sorted()
    }

    func parser(_ parser: XMLParser, didStartElement elementName: String, namespaceURI: String?,
                qualifiedName qName: String?, attributes attributeDict: [String:String]) {
        guard namespaceURI == "DAV:" else { return }
        switch elementName {
        case "multistatus": valid = true
        case "response": responses += 1; href = ""; collection = false
        case "href": inHref = true
        case "collection": collection = true
        default: break
        }
    }

    func parser(_ parser: XMLParser, foundCharacters string: String) {
        if inHref { href += string }
    }

    func parser(_ parser: XMLParser, didEndElement elementName: String, namespaceURI: String?,
                qualifiedName qName: String?) {
        if elementName == "href" { inHref = false }
        if elementName == "response" && collection && !href.isEmpty { hrefs.append(href) }
    }
}
#endif
