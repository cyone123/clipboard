import Foundation
import Network
import Security
import CryptoKit
import ClipCore

// Shared only by connections for one peer. Pairing starts without a pin and still
// requires the signed exchange and user confirmation before saving this identity.
final class LANPin: @unchecked Sendable {
    private let lock = NSLock()
    private var key: String?
    private var rejected = false
    private var result = "尚未收到服务器证书"
    var tlsResult: String { lock.withLock { result } }
    var pin: String? { lock.withLock { key } }
    var rejectedKey: Bool { lock.withLock { rejected } }

    init(expected: String?) { key = expected }

    func verify(_ trust: SecTrust) -> Bool {
        guard let chain = SecTrustCopyCertificateChain(trust) as? [SecCertificate],
              let leaf = chain.first, let publicKey = SecCertificateCopyKey(leaf),
              let raw = SecKeyCopyExternalRepresentation(publicKey, nil) as Data?,
              let candidate = try? P256.Signing.PublicKey(x963Representation: raw) else {
            lock.withLock { result = "无法读取 P-256 证书公钥" }
            return false
        }
        let presented = candidate.derRepresentation.base64EncodedString()
        return lock.withLock {
            if key == nil { key = presented }
            rejected = key != presented
            result = rejected ? "证书公钥与固定值不符" : "已接受并固定证书公钥"
            return !rejected
        }
    }
}

// Each request owns a connection. Cancellation of a file must not cancel polling
// or the other concurrent transfer for the same computer.
final class LANTransport: @unchecked Sendable {
    private let pin: LANPin
    private let lock = NSLock()
    private var active = [UUID: LANSocket]()
    private var closed = false

    init(_ pin: LANPin) { self.pin = pin }

    func close() {
        let sockets = lock.withLock {
            closed = true
            return Array(active.values)
        }
        for socket in sockets { socket.cancel() }
    }

    func request(_ request: URLRequest, file: URL? = nil, length: Int? = nil,
                 progress: @Sendable (Int) -> Void = { _ in },
                 limit: Int = 4_194_304, consume: (Data) throws -> Void) async throws {
        guard let url = request.url, url.scheme == "https", let host = url.host, !host.isEmpty,
              let number = UInt16(exactly: url.port ?? 443), number > 0,
              let port = NWEndpoint.Port(rawValue: number) else { throw URLError(.badURL) }
        let name = host.hasPrefix("[") ? String(host.dropFirst().dropLast()) : host
        let socket = LANSocket(host: name, port: port, pin: pin, timeout: request.timeoutInterval)
        let id = UUID()
        try lock.withLock {
            guard !closed else { throw CancellationError() }
            active[id] = socket
        }
        defer {
            socket.cancel()
            lock.withLock { active[id] = nil }
        }
        try await withTaskCancellationHandler {
            try Task.checkCancellation()
            try await socket.connect()
            let method = request.httpMethod ?? "GET"
            var head = "\(method) \(url.path(percentEncoded: true)) HTTP/1.1\r\nHost: \(host):\(number)\r\nConnection: close\r\n"
            for field in ["Content-Type", "X-Clip-File-Versions", "X-Clip-Proof"] {
                if let value = request.value(forHTTPHeaderField: field) { head += "\(field): \(value)\r\n" }
            }
            let body = request.httpBody ?? Data()
            if method != "GET" { head += "Content-Length: \(length ?? body.count)\r\n" }
            var data = Data((head + "\r\n").utf8)
            data.append(body)
            try await socket.send(data)
            if let file, let length {
                let input = try FileHandle(forReadingFrom: file)
                defer { try? input.close() }
                var sent = 0, last = 0
                while sent < length {
                    try Task.checkCancellation()
                    guard let part = try input.read(upToCount: min(65536, length - sent)), !part.isEmpty
                    else { throw ClipError.invalidPayload }
                    try await socket.send(part)
                    sent += part.count
                    if sent - last >= 262144 { progress(sent); last = sent }
                }
            }
            var response = LANResponse(limit: limit)
            let expected = method == "PUT" ? 204 : 200
            while !response.complete {
                try Task.checkCancellation()
                let (part, eof) = try await socket.receive()
                try response.feed(part, eof: eof, consume: consume)
                if let status = response.status, status != expected { throw PairDiagnostic.http(status) }
            }
        } onCancel: { socket.cancel() }
    }

    func post(_ request: URLRequest) async throws -> Data {
        var data = Data()
        try await self.request(request) { data.append($0) }
        return data
    }

    func upload(_ request: URLRequest, file: URL, length: Int, progress: @Sendable (Int) -> Void) async throws {
        try await self.request(request, file: file, length: length, progress: progress, limit: 0) { _ in }
    }
}

private final class LANSocket: @unchecked Sendable {
    private let connection: NWConnection
    private let queue = DispatchQueue(label: "Clip.LAN.socket")
    private let timer: DispatchSourceTimer
    private let timeout: TimeInterval
    private let lock = NSLock()
    private var timedOut = false

    init(host: String, port: NWEndpoint.Port, pin: LANPin, timeout: TimeInterval) {
        self.timeout = timeout
        timer = DispatchSource.makeTimerSource(queue: queue)
        let tls = NWProtocolTLS.Options()
        let options = tls.securityProtocolOptions
        sec_protocol_options_set_min_tls_protocol_version(options, .TLSv12)
        sec_protocol_options_set_tls_resumption_enabled(options, false)
        sec_protocol_options_add_tls_application_protocol(options, "http/1.1")
        sec_protocol_options_set_verify_block(options, { _, trust, complete in
            complete(pin.verify(sec_trust_copy_ref(trust).takeRetainedValue()))
        }, queue)
        connection = NWConnection(host: NWEndpoint.Host(host), port: port,
                                  using: NWParameters(tls: tls, tcp: NWProtocolTCP.Options()))
        timer.setEventHandler { [weak self] in
            guard let self else { return }
            self.lock.withLock { self.timedOut = true }
            self.connection.cancel()
        }
        timer.activate()
    }

    func cancel() {
        timer.cancel()
        connection.cancel()
    }

    private func failure(_ error: NWError?) -> URLError {
        if lock.withLock({ timedOut }) { return URLError(.timedOut) }
        switch error {
        case .tls: return URLError(.secureConnectionFailed)
        case .dns: return URLError(.cannotFindHost)
        case .posix: return URLError(.cannotConnectToHost)
        default: return URLError(.cancelled)
        }
    }

    func connect() async throws {
        timer.schedule(deadline: .now() + timeout)
        let (events, ready) = AsyncThrowingStream<Void, Error>.makeStream()
        connection.stateUpdateHandler = { [weak self] state in
            guard let self else { return }
            switch state {
            case .ready: ready.yield(()); ready.finish()
            case .failed(let error): ready.finish(throwing: self.failure(error))
            case .cancelled: ready.finish(throwing: self.failure(nil))
            default: break
            }
        }
        connection.start(queue: queue)
        for try await _ in events { return }
        throw CancellationError()
    }

    func send(_ data: Data) async throws {
        timer.schedule(deadline: .now() + timeout)
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
            connection.send(content: data, completion: .contentProcessed { error in
                if let error { continuation.resume(throwing: self.failure(error)) }
                else { continuation.resume() }
            })
        }
    }

    func receive() async throws -> (Data, Bool) {
        timer.schedule(deadline: .now() + timeout)
        return try await withCheckedThrowingContinuation { continuation in
            connection.receive(minimumIncompleteLength: 1, maximumLength: 65536) { data, _, eof, error in
                if let error { continuation.resume(throwing: self.failure(error)) }
                else { continuation.resume(returning: (data ?? Data(), eof)) }
            }
        }
    }
}
