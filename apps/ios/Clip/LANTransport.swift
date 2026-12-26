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

// Sessions for a paired computer share idle sockets only. An in-flight request
// always has its own socket, cancellation handler and response parser.
final class LANPool: @unchecked Sendable {
    fileprivate struct Endpoint: Equatable {
        let host: String
        let port: UInt16
        let pin: String
    }
    private let lock = NSLock()
    private var idle: [(Endpoint, LANSocket)] = []

    fileprivate func take(_ endpoint: Endpoint, timeout: TimeInterval) -> LANSocket? {
        lock.withLock {
            while let (key, socket) = idle.popLast() {
                if key == endpoint && socket.checkout(timeout) { return socket }
                socket.cancel()
            }
            return nil
        }
    }

    fileprivate func put(_ socket: LANSocket, for endpoint: Endpoint) {
        lock.withLock {
            idle.removeAll { _, old in
                guard !old.available else { return false }
                old.cancel()
                return true
            }
            guard idle.count < 3, socket.available else { socket.cancel(); return }
            socket.park()
            idle.append((endpoint, socket))
        }
    }

    func drain() {
        lock.withLock {
            for (_, socket) in idle { socket.cancel() }
            idle.removeAll()
        }
    }

    deinit { drain() }
}

final class LANTransport: @unchecked Sendable {
    private let pin: LANPin
    private let lock = NSLock()
    private var active = [UUID: LANSocket]()
    private var closed = false

    let pool: LANPool?

    init(_ pin: LANPin, pool: LANPool? = nil) {
        self.pin = pin
        self.pool = pool
    }

    func close() {
        let sockets = lock.withLock {
            closed = true
            return Array(active.values)
        }
        for socket in sockets { socket.cancel() }
    }

    func request(_ request: URLRequest, file: URL? = nil, length: Int? = nil, offset: Int = 0,
                 progress: @Sendable (Int) -> Void = { _ in },
                 limit: Int = 4_194_304, consume: (Data) throws -> Void) async throws {
        guard let url = request.url, url.scheme == "https", let host = url.host, !host.isEmpty,
              let number = UInt16(exactly: url.port ?? 443), number > 0,
              let port = NWEndpoint.Port(rawValue: number) else { throw URLError(.badURL) }
        let name = host.hasPrefix("[") ? String(host.dropFirst().dropLast()) : host
        let method = request.httpMethod ?? "GET"
        let path = url.path(percentEncoded: true)
        let endpoint = pin.pin.map { LANPool.Endpoint(host: name, port: number, pin: $0) }
        let reusablePool = LANResponse.poolable(method: method, path: path) && endpoint != nil ? pool : nil
        let id = UUID()
        let (socket, reused) = try lock.withLock {
            guard !closed else { throw CancellationError() }
            let cached = endpoint.flatMap { reusablePool?.take($0, timeout: request.timeoutInterval) }
            let socket = cached ?? LANSocket(host: name, port: port, pin: pin, timeout: request.timeoutInterval)
            active[id] = socket
            return (socket, cached != nil)
        }
        var recycle = false
        defer {
            lock.withLock {
                active[id] = nil
                if recycle, !closed, !Task.isCancelled, let reusablePool, let endpoint {
                    reusablePool.put(socket, for: endpoint)
                } else {
                    socket.cancel()
                }
            }
        }
        try await withTaskCancellationHandler {
            try Task.checkCancellation()
            if !reused { try await socket.connect() }
            let policy = reusablePool == nil ? "close" : "keep-alive"
            var head = "\(method) \(path) HTTP/1.1\r\nHost: \(host):\(number)\r\nConnection: \(policy)\r\n"
            for field in ["Content-Type", "X-Clip-File-Versions", "X-Clip-Proof"] {
                if let value = request.value(forHTTPHeaderField: field) { head += "\(field): \(value)\r\n" }
            }
            let body = request.httpBody ?? Data()
            if method != "GET" { head += "Content-Length: \(length.map { $0 - offset } ?? body.count)\r\n" }
            var data = Data((head + "\r\n").utf8)
            data.append(body)
            try await socket.send(data)
            if let file, let length {
                let input = try FileHandle(forReadingFrom: file)
                defer { try? input.close() }
                if offset > 0 { try input.seek(toOffset: UInt64(offset)) }
                var sent = offset, last = offset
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
                try response.feed(part, eof: false, consume: consume)
                if eof && !response.complete {
                    do { try response.feed(Data(), eof: true, consume: consume) }
                    catch { throw URLError(.networkConnectionLost) }
                }
                if let status = response.status, status != expected { throw PairDiagnostic.http(status) }
                recycle = !eof && response.reusable
            }
        } onCancel: { socket.cancel() }
    }

    func post(_ request: URLRequest) async throws -> Data {
        var data = Data()
        try await self.request(request) { data.append($0) }
        return data
    }

    func upload(_ request: URLRequest, file: URL, length: Int, offset: Int = 0, progress: @Sendable (Int) -> Void) async throws {
        try await self.request(request, file: file, length: length, offset: offset, progress: progress, limit: 0) { _ in }
    }
}

private final class LANSocket: @unchecked Sendable {
    private let connection: NWConnection
    private let queue = DispatchQueue(label: "Clip.LAN.socket")
    private let timer: DispatchSourceTimer
    private var timeout: TimeInterval
    private let lock = NSLock()
    private var timedOut = false
    private var deadline = DispatchTime.distantFuture
    private var stopped = false
    private var parked = false
    private var firstRead: AsyncThrowingStream<(Data, Bool), Error>?

    var available: Bool {
        guard case .ready = connection.state else { return false }
        return lock.withLock { !stopped && deadline > .now() }
    }

    func checkout(_ interval: TimeInterval) -> Bool {
        guard case .ready = connection.state else { return false }
        return lock.withLock {
            guard parked, !stopped, deadline > .now() else { return false }
            parked = false
            timeout = interval
            deadline = .now() + interval
            timer.schedule(deadline: deadline)
            return true
        }
    }

    // Observe a peer FIN even while idle. Once checked out, this same outstanding
    // receive owns the first bytes of the next response. Never issue two reads.
    func park() {
        arm(15)
        let (stream, continuation) = AsyncThrowingStream<(Data, Bool), Error>.makeStream()
        firstRead = stream
        lock.withLock { parked = true }
        connection.receive(minimumIncompleteLength: 1, maximumLength: 65536) { [weak self] data, _, eof, error in
            guard let self else { continuation.finish(); return }
            let unsolicited = self.lock.withLock {
                if self.parked { self.stopped = true }
                return self.parked
            }
            if unsolicited {
                self.cancel()
                continuation.finish()
            } else if let error {
                continuation.finish(throwing: self.failure(error))
            } else {
                continuation.yield((data ?? Data(), eof))
                continuation.finish()
            }
        }
    }

    private func arm(_ seconds: TimeInterval) {
        lock.withLock {
            guard !stopped else { return }
            deadline = .now() + seconds
            timer.schedule(deadline: deadline)
        }
    }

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
            // A queued expiration may belong to the previous lease.
            let expired = self.lock.withLock {
                guard !self.stopped, self.deadline <= .now() else { return false }
                self.timedOut = true
                self.stopped = true
                return true
            }
            if expired { self.connection.cancel() }
        }
        timer.activate()
    }

    func cancel() {
        lock.withLock { stopped = true }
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
        arm(timeout)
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
        arm(timeout)
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
            connection.send(content: data, completion: .contentProcessed { error in
                if let error { continuation.resume(throwing: self.failure(error)) }
                else { continuation.resume() }
            })
        }
    }

    func receive() async throws -> (Data, Bool) {
        arm(timeout)
        if let stream = firstRead {
            firstRead = nil
            for try await packet in stream { return packet }
            throw URLError(.networkConnectionLost)
        }
        return try await withCheckedThrowingContinuation { continuation in
            connection.receive(minimumIncompleteLength: 1, maximumLength: 65536) { data, _, eof, error in
                if let error { continuation.resume(throwing: self.failure(error)) }
                else { continuation.resume(returning: (data ?? Data(), eof)) }
            }
        }
    }
}
