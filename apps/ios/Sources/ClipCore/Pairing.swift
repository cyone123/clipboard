import Foundation

public struct Peer: Codable, Sendable {
    public let protocolVersion: Int
    public let deviceId, name, publicKey: String
    public let listenPort: Int

    public init(publicKey: Data, id: String? = nil) {
        protocolVersion = 1
        deviceId = id ?? newID()
        name = "Clip iPhone"
        self.publicKey = publicKey.base64EncodedString()
        listenPort = 0
    }
}

public struct Pairing: Sendable {
    public let session: String
    public let server: Peer
    public let client: Peer
    private let context: String
    private let nonce: String
    private var serverCommit: String?
    private let deadline = ContinuousClock.now + .seconds(120)

    public init(session: String, server: Peer, client: Peer, pin: String) throws {
        let bytes = Data((0..<32).map { _ in UInt8.random(in: 0...255) })
        try self.init(session: session, server: server, client: client, pin: pin, nonce: bytes.hex)
    }

    init(session: String, server: Peer, client: Peer, pin: String, nonce: String) throws {
        guard session.isHex(32), server.protocolVersion == 1, server.deviceId.isHex(32),
              server.deviceId != client.deviceId, server.publicKey == pin,
              Data(base64Encoded: pin) != nil, nonce.isHex(64) else { throw ClipError.pairing }
        self.server = server
        self.client = client
        self.session = session
        self.nonce = nonce
        context = Self.fields(["clip-pair-v1", session, server.deviceId, pin,
                               client.deviceId, client.publicKey]).base64EncodedString()
    }

    private static func fields(_ values: [String]) -> Data {
        Data(values.joined(separator: "\n").utf8)
    }

    private func commit(_ value: String) -> String {
        Self.fields(["clip-commit-v1", context, value]).digest.hex
    }

    public var commitment: String { commit(nonce) }

    public mutating func reveal(after commitment: String) throws -> String {
        guard ContinuousClock.now < deadline, serverCommit == nil, commitment.isHex(64)
        else { throw ClipError.pairing }
        serverCommit = commitment
        return nonce
    }

    public func code(serverNonce: String) throws -> String {
        guard ContinuousClock.now < deadline, serverNonce.isHex(64), commit(serverNonce) == serverCommit
        else { throw ClipError.pairing }
        let hash = Self.fields(["clip-sas-v1", context, serverNonce, nonce]).digest
        let number = hash.prefix(4).reduce(UInt32(0)) { ($0 << 8) | UInt32($1) }
        return String(format: "%06u", number % 1_000_000)
    }

    public func proof(action: String, challenge: String, body: String) throws -> Data {
        guard !action.contains(where: \.isNewline),
              action.hasPrefix("pair-") ? challenge == session && ContinuousClock.now < deadline : challenge.isHex(64)
        else { throw ClipError.pairing }
        return Self.fields(["clip-request-v1", server.deviceId, action, challenge, Data(body.utf8).digest.hex])
    }
}
