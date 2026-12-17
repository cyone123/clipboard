import SwiftUI
import CryptoKit
import Security
import UniformTypeIdentifiers
import ClipCore

final class PinDelegate: NSObject, URLSessionTaskDelegate, @unchecked Sendable {
    private let lock = NSLock()
    private var key: String?
    private var rejected = false
    var pin: String? { lock.withLock { key } }
    var rejectedKey: Bool { lock.withLock { rejected } }

    init(expected: String?) { key = expected }

    func urlSession(_ session: URLSession, didReceive challenge: URLAuthenticationChallenge,
                    completionHandler: @escaping @Sendable (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        guard challenge.protectionSpace.authenticationMethod == NSURLAuthenticationMethodServerTrust,
              let trust = challenge.protectionSpace.serverTrust,
              let chain = SecTrustCopyCertificateChain(trust) as? [SecCertificate],
              let leaf = chain.first, let publicKey = SecCertificateCopyKey(leaf),
              let raw = SecKeyCopyExternalRepresentation(publicKey, nil) as Data?,
              let candidate = try? P256.Signing.PublicKey(x963Representation: raw)
        else { completionHandler(.cancelAuthenticationChallenge, nil); return }
        let presented = candidate.derRepresentation.base64EncodedString()
        let allowed = lock.withLock {
            if key == nil { key = presented }
            rejected = key != presented
            return !rejected
        }
        if allowed { completionHandler(.useCredential, URLCredential(trust: trust)) }
        else { completionHandler(.cancelAuthenticationChallenge, nil) }
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest, completionHandler: @escaping @Sendable (URLRequest?) -> Void) {
        completionHandler(nil)
    }
}

@MainActor
final class LAN {
    struct Start: Decodable { let sessionId: String; let server: Peer }
    struct Commit: Decodable { let commitment: String }
    struct Reveal: Decodable { let nonce: String }
    struct Status: Decodable { let complete: Bool }
    struct Exchange: Decodable { let cursors: [String: Int] }

    let base: URL
    let key: P256.Signing.PrivateKey
    let client: Peer
    let candidate: PinDelegate
    let trusted: Peer?
    private(set) var session: URLSession
    private var pair: Pairing?
    private(set) var code = ""

    init(_ address: String, identity: String? = nil, trusted: Peer? = nil) throws {
        self.trusted = trusted
        candidate = PinDelegate(expected: trusted?.publicKey)
        if let identity {
            let account = "lan-" + identity
            if let data = try Vault.read(account) {
                key = try P256.Signing.PrivateKey(rawRepresentation: data)
            } else {
                guard trusted == nil else { throw ClipError.pairing }
                key = P256.Signing.PrivateKey()
                try Vault.save(account, key.rawRepresentation)
            }
        } else { key = P256.Signing.PrivateKey() }
        client = Peer(publicKey: key.publicKey.derRepresentation, id: identity)
        guard let url = URL(string: address), url.scheme == "https", url.host != nil,
              url.user == nil, url.password == nil, url.query == nil, url.fragment == nil,
              url.path.isEmpty || url.path == "/" else { throw ClipError.pairing }
        base = url
        session = Self.connect(candidate)
    }

    private static func connect(_ delegate: PinDelegate) -> URLSession {
        let config = URLSessionConfiguration.ephemeral
        config.urlCache = nil
        config.httpCookieStorage = nil
        config.urlCredentialStorage = nil
        config.timeoutIntervalForRequest = 35
        config.tlsMinimumSupportedProtocolVersion = .TLSv12
        return URLSession(configuration: config, delegate: delegate, delegateQueue: nil)
    }

    func close() { session.invalidateAndCancel() }

    private func call<T: Decodable>(_ action: String, _ body: some Encodable) async throws -> T {
        try JSONDecoder().decode(T.self, from: await post("v1/" + action, JSONEncoder().encode(body)))
    }

    func post(_ path: String, _ data: Data) async throws -> Data {
        try Task.checkCancellation()
        var request = URLRequest(url: base.appending(path: path))
        request.httpMethod = "POST"
        request.httpBody = data
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        let (bytes, response) = try await session.bytes(for: request)
        guard (response as? HTTPURLResponse)?.statusCode == 200 else { throw ClipError.pairing }
        var result = Data()
        for try await byte in bytes {
            guard result.count < 4_194_304 else { throw ClipError.pairing }
            result.append(byte)
        }
        return result
    }

    private func signed<T: Decodable>(_ action: String, _ p: Pairing, _ body: String, _ nonce: String) async throws -> T {
        let proof = try p.proof(action: action, challenge: nonce, body: body)
        let signature = try key.signature(for: proof).derRepresentation.base64EncodedString()
        return try await call(action, ["deviceId": p.client.deviceId, "nonce": nonce, "body": body, "signature": signature])
    }

    private func step<T: Decodable>(_ action: String, _ p: Pairing, _ value: String) async throws -> T {
        let body = try JSONEncoder().encode(["sessionId": p.session, "value": value])
        return try await signed(action, p, String(decoding: body, as: UTF8.self), p.session)
    }

    func start() async throws {
        guard trusted == nil else { throw ClipError.pairing }
        let start: Start = try await call("pair-start", client)
        guard let pin = candidate.pin else { throw ClipError.pairing }
        var p = try Pairing(session: start.sessionId, server: start.server, client: client, pin: pin)
        let commit: Commit = try await step("pair-commit", p, p.commitment)
        let nonce = try p.reveal(after: commit.commitment)
        let reveal: Reveal = try await step("pair-reveal", p, nonce)
        code = try p.code(serverNonce: reveal.nonce)
        pair = p
    }

    @discardableResult func confirm() async throws -> Peer {
        guard let pair else { throw ClipError.pairing }
        var status: Status = try await step("pair-confirm", pair, code)
        while !status.complete {
            try await Task.sleep(for: .seconds(1))
            status = try await step("pair-status", pair, "")
        }
        close()
        return pair.server
    }

    func probe() async throws {
        let _ = try await confirm()
        guard let pair else { throw ClipError.pairing }
        // A failed connection alone is insufficient. The delegate must see and reject the actual key.
        let wrong = PinDelegate(expected: pair.client.publicKey)
        session = Self.connect(wrong)
        do {
            let _: String = try await call("challenge", pair.client.deviceId)
            throw ClipError.pairing
        } catch {
            guard wrong.rejectedKey else { throw ClipError.pairing }
        }
        close()
        session = Self.connect(PinDelegate(expected: pair.server.publicKey))
        let nonce: String = try await call("challenge", pair.client.deviceId)
        let _: Exchange = try await signed("exchange", pair, #"{"cursors":{},"changes":[],"wait":false}"#, nonce)
    }
}


enum Vault {
    static func query(_ id: String) -> [String:Any] {
        [kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: "Clip.Sync",
         kSecAttrAccount as String: id]
    }

    static func read(_ id: String) throws -> Data? {
        var q = query(id)
        q[kSecReturnData as String] = true
        var result: CFTypeRef?
        let status = SecItemCopyMatching(q as CFDictionary, &result)
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess, let data = result as? Data else { throw ClipError.storage }
        return data
    }

    static func save(_ id: String, _ data: Data) throws {
        let attributes = [kSecValueData as String: data as Any,
                          kSecAttrAccessible as String: kSecAttrAccessibleWhenUnlockedThisDeviceOnly as Any]
        let q = query(id)
        var status = SecItemUpdate(q as CFDictionary, attributes as CFDictionary)
        if status == errSecItemNotFound {
            status = SecItemAdd(q.merging(attributes) { _, new in new } as CFDictionary, nil)
        }
        guard status == errSecSuccess else { throw ClipError.storage }
    }
}

extension LAN {
    func verify() async throws {
        let hello: Peer = try await call("hello", [String:String]())
        guard hello.protocolVersion == 1, hello.deviceId == trusted?.deviceId,
              hello.publicKey == trusted?.publicKey else { throw ClipError.pairing }
    }

    func proof(_ action: String, _ data: Data) async throws -> Data {
        guard let trusted else { throw ClipError.pairing }
        let nonce: String = try await call("challenge", client.deviceId)
        guard nonce.utf8.count == 64, nonce.allSatisfy(\.isHexDigit) else { throw ClipError.pairing }
        let digest = SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
        let message = ["clip-request-v1", trusted.deviceId, action, nonce, digest].joined(separator: "\n")
        let signature = try key.signature(for: Data(message.utf8)).derRepresentation.base64EncodedString()
        return try JSONEncoder().encode(["deviceId": client.deviceId, "nonce": nonce,
                                         "body": String(decoding: data, as: UTF8.self), "signature": signature])
    }

    private func send(_ action: String, _ value: some Encodable) async throws -> Data {
        let signed = try await proof(action, JSONEncoder().encode(value))
        return try await post("v1/" + action, signed)
    }

    private struct Request: Encodable {
        let cursors: [String:Int]
        let changes: [Change]
        let wait = false
    }
    private struct Upload: Encodable { let hash: String; let offset, total: Int; let data: Data? }
    private struct Progress: Decodable { let offset: Int; let complete: Bool; let error: String? }
    private struct RangeRequest: Encodable { let hash: String; let offset, count: Int }
    private struct Payload: Decodable { let data: Data? }

    private func upload(_ asset: Change, _ history: History) async throws {
        guard let hash = asset.payloadHash, let data = try await history.read(asset) else { return }
        var progress = try JSONDecoder().decode(Progress.self, from: await send("upload-offset",
            Upload(hash: hash, offset: 0, total: data.count, data: nil)))
        while !progress.complete {
            let start = progress.offset
            guard progress.error == nil, data.indices.contains(start) else { throw ClipError.invalidPayload }
            let part = data[start...].prefix(262144)
            progress = try JSONDecoder().decode(Progress.self, from: await send("upload",
                Upload(hash: hash, offset: start, total: data.count, data: part)))
            guard progress.offset > start else { throw ClipError.invalidPayload }
        }
    }

    private func download(_ asset: Change, _ history: History) async throws {
        guard let hash = asset.payloadHash, asset.byteSize <= 25 * 1048576 else { throw ClipError.invalidPayload }
        var body = Data()
        while body.count < asset.byteSize {
            let range = RangeRequest(hash: hash, offset: body.count, count: min(262144, asset.byteSize - body.count))
            let payload = try JSONDecoder().decode(Payload.self, from: await send("payload", range))
            guard let bytes = payload.data, bytes.count == range.count else { throw ClipError.unavailable }
            body.append(bytes)
        }
        try await history.install(body, for: asset, peer: trusted?.deviceId)
    }

    func sync(_ history: History, refresh: () -> Void) async throws -> Int {
        try await verify()
        guard let id = trusted?.deviceId else { throw ClipError.pairing }
        var outgoing = [Change]()
        var uploads = [String:Change]()
        var previousRemote: [String:Int]?
        repeat {
            let request = Request(cursors: try await history.cursors(), changes: outgoing)
            let page = try ExchangePage(await send("exchange", request))
            try await history.receive(page.changes, peer: id)
            if !page.changes.isEmpty { refresh() }
            for asset in page.missing { uploads[asset.contentId] = asset }
            let advanced = try await history.cursors() != request.cursors
            let stalled = !outgoing.isEmpty && previousRemote == page.cursors
            previousRemote = page.cursors
            outgoing = try await history.page(after: page.cursors)
            // A relay can itself have an origin gap. Keep the durable events and retry next round.
            if !advanced && (outgoing.isEmpty || stalled) { break }
        } while true
        var failures = 0
        for asset in uploads.values {
            do { try await upload(asset, history) }
            catch { try Task.checkCancellation(); failures += 1 }
        }
        for asset in try await history.missing() {
            do { try await download(asset, history); refresh() }
            catch { try Task.checkCancellation(); failures += 1 }
        }
        for hash in try await history.acknowledgements(id) {
            _ = try await send("payload-ack", hash)
            try await history.acknowledged(id, hash)
        }
        return failures
    }
}
