#if DEBUG
import SwiftUI
import CryptoKit
import Security
import UniformTypeIdentifiers
import ClipCore

// Isolated, short-lived test session. Never sends production history or stores trust.
private final class PinDelegate: NSObject, URLSessionTaskDelegate, @unchecked Sendable {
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
private final class Probe {
    struct Start: Decodable { let sessionId: String; let server: Peer }
    struct Commit: Decodable { let commitment: String }
    struct Reveal: Decodable { let nonce: String }
    struct Status: Decodable { let complete: Bool }
    struct Exchange: Decodable { let cursors: [String: Int] }

    let base: URL
    let key = P256.Signing.PrivateKey()
    let candidate = PinDelegate(expected: nil)
    private var session: URLSession
    private var pair: Pairing?
    private(set) var code = ""

    init(_ address: String) throws {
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
        config.timeoutIntervalForRequest = 10
        return URLSession(configuration: config, delegate: delegate, delegateQueue: nil)
    }

    func close() { session.invalidateAndCancel() }

    private func call<T: Decodable>(_ action: String, _ body: some Encodable) async throws -> T {
        try Task.checkCancellation()
        var request = URLRequest(url: base.appending(path: "v1").appending(path: action))
        request.httpMethod = "POST"
        request.httpBody = try JSONEncoder().encode(body)
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        let (bytes, response) = try await session.bytes(for: request)
        guard (response as? HTTPURLResponse)?.statusCode == 200 else { throw ClipError.pairing }
        var result = Data()
        for try await byte in bytes {
            guard result.count < 65_536 else { throw ClipError.pairing }
            result.append(byte)
        }
        return try JSONDecoder().decode(T.self, from: result)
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
        let client = Peer(publicKey: key.publicKey.derRepresentation)
        let start: Start = try await call("pair-start", client)
        guard let pin = candidate.pin else { throw ClipError.pairing }
        var p = try Pairing(session: start.sessionId, server: start.server, client: client, pin: pin)
        let commit: Commit = try await step("pair-commit", p, p.commitment)
        let nonce = try p.reveal(after: commit.commitment)
        let reveal: Reveal = try await step("pair-reveal", p, nonce)
        code = try p.code(serverNonce: reveal.nonce)
        pair = p
    }

    func confirm() async throws {
        guard let pair else { throw ClipError.pairing }
        var status: Status = try await step("pair-confirm", pair, code)
        while !status.complete {
            try await Task.sleep(for: .seconds(1))
            status = try await step("pair-status", pair, "")
        }
        close()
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

struct ProbeView: View {
    @State private var address = "https://"
    @State private var message = "仅连接隔离的 Windows 测试端，不发送本机历史。"
    @State private var probe: Probe?
    @State private var job: Task<Void, Never>?
    @State private var filePicker = false

    var body: some View {
        Form {
            Section("LAN 配对") {
                TextField("https://地址:端口/", text: $address)
                    .textInputAutocapitalization(.never).autocorrectionDisabled().keyboardType(.URL)
                    .disabled(job != nil || probe != nil)
                if let probe {
                    Text(probe.code).font(.largeTitle.monospacedDigit())
                    Button("两端一致，确认配对") { run(confirm: true) }.disabled(job != nil)
                } else {
                    Button("开始配对") { run(confirm: false) }.disabled(job != nil)
                }
                if probe != nil || job != nil { Button("取消", role: .cancel) { stop() } }
                Text(message)
            }
            Section("文件权限") {
                Button("选择目录并测试临时写入与改名") { filePicker = true }
                    .disabled(job != nil || probe != nil)
            }
        }
        .navigationTitle("互操作测试")
        .onDisappear { stop() }
        .fileImporter(isPresented: $filePicker, allowedContentTypes: [.folder]) { result in
            do {
                let folder = try result.get()
                guard folder.startAccessingSecurityScopedResource() else { throw ClipError.storage }
                defer { folder.stopAccessingSecurityScopedResource() }
                let name = UUID().uuidString
                let temp = folder.appending(path: name + ".tmp")
                let final = folder.appending(path: name + ".txt")
                let files = FileManager.default
                try Data("Clip".utf8).write(to: temp, options: .withoutOverwriting)
                defer { try? files.removeItem(at: temp) }
                try files.moveItem(at: temp, to: final)
                try files.removeItem(at: final)
                message = "临时写入、改名和清理成功。"
            } catch { message = "目录测试失败，请检查访问权限。" }
        }
    }

    private func stop() {
        job?.cancel()
        job = nil
        probe?.close()
        probe = nil
        message = "已取消。"
    }

    private func run(confirm: Bool) {
        message = confirm ? "等待 Windows 确认并验证签名…" : "正在连接…"
        job = Task {
            defer { if !Task.isCancelled { job = nil } }
            do {
                if confirm, let active = probe {
                    try await active.confirm()
                    stop()
                    message = "配对成功，错误公钥已拒绝，固定公钥重连和签名请求通过。"
                } else {
                    let active = try Probe(address)
                    defer { if probe == nil { active.close() } }
                    try await active.start()
                    try Task.checkCancellation()
                    probe = active
                    message = "请核对电脑显示的六位码。"
                }
            } catch {
                if !Task.isCancelled { stop(); message = "测试失败，请检查地址、局域网权限和配对窗口。" }
            }
        }
    }
}
#endif
