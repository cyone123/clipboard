import Foundation
import ClipCore

extension URL {
    // Only a security-scoped grant needs a matching stop call.
    func beginSending() throws -> Bool {
        if startAccessingSecurityScopedResource() { return true }
        guard SharedDocuments.isInboxCopy(self, documents: .documentsDirectory,
                                          temporary: FileManager.default.temporaryDirectory)
        else { throw BatchError.changed }
        return false
    }
}

struct Transfer: Decodable, Identifiable, Sendable {
    let file: Invite
    let sender, recipient, state: String
    let bytes: Int
    var id: String { file.id }
    var terminal: Bool { ["rejected","expired","cancelled","failed","saved"].contains(state) }
}

struct Snapshot: Decodable {
    let revision: String
    let transfers: [Transfer]
}

extension LAN {
    private func control<T: Decodable>(_ action: String, _ value: some Encodable) async throws -> T {
        let signed = try await proof("file-v1-" + action, JSONEncoder().encode(value))
        let data = try await post("file-transfer/v1/" + action, signed)
        return try JSONDecoder().decode(T.self, from: data)
    }

    func capabilities() async throws {
        struct Capabilities: Decodable { let version, limit: Int }
        let info: Capabilities = try await control("capabilities", [String:String]())
        guard info.version == 1, info.limit == Invite.limit else { throw ClipError.unavailable }
    }

    func list(_ revision: String?) async throws -> Snapshot {
        let result: Snapshot = try await control("list", ["revision":revision])
        for row in result.transfers {
            try row.file.validate()
            guard (row.sender == trusted?.deviceId && row.recipient == client.deviceId)
                || (row.recipient == trusted?.deviceId && row.sender == client.deviceId)
            else { throw ClipError.pairing }
        }
        return result
    }

    func offer(_ file: Invite) async throws -> Transfer {
        let result: Transfer = try await control("offer", file)
        guard result.file == file, result.sender == client.deviceId, result.recipient == trusted?.deviceId
        else { throw ClipError.pairing }
        return result
    }

    @discardableResult
    func decide(_ action: String, _ id: String) async throws -> Transfer {
        let result: Transfer = try await control(action, id)
        guard result.id == id else { throw ClipError.pairing }
        return result
    }

    func binary(_ action: String, _ file: Invite) async throws -> URLRequest {
        let signed = try await proof("file-v1-" + action, JSONEncoder().encode(file))
        var request = URLRequest(url: base.appending(path: "file-transfer/v1/" + action))
        request.setValue("1,2", forHTTPHeaderField: "X-Clip-File-Versions")
        request.setValue(signed.base64EncodedString(), forHTTPHeaderField: "X-Clip-Proof")
        request.httpMethod = action == "download" ? "GET" : "PUT"
        request.timeoutInterval = 60
        return request
    }
}

// A single receive loop owns the sink until the caller resumes.
final class FileStream: @unchecked Sendable {
    let sink: IncomingFile?
    let batch: BatchSink?
    private let progress: @Sendable (Int) -> Void

    init(sink: IncomingFile? = nil, batch: BatchSink? = nil, progress: @escaping @Sendable (Int) -> Void) {
        self.sink = sink
        self.batch = batch
        self.progress = progress
    }

    func receive(_ session: LANTransport, _ request: URLRequest) async throws {
        var lastReport = 0
        try await session.request(request, limit: batch?.limit ?? Invite.limit) { part in
            try sink?.append(part)
            try batch?.append(part)
            let count = sink?.count ?? batch?.count ?? 0
            if count - lastReport >= 262144 { lastReport = count; progress(count) }
        }
    }
}

func sendFile(_ url: URL, file: Invite, session: LANTransport, request: URLRequest,
              progress: @escaping @Sendable (Int) -> Void) async throws {
    let scoped = try url.beginSending()
    defer { if scoped { url.stopAccessingSecurityScopedResource() } }
    let source = try FileHandle(forReadingFrom: url)
    defer { try? source.close() }
    // Freeze a bounded snapshot so a changing provider cannot exceed the offered size.
    let snapshot = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
    try Data().write(to: snapshot, options: .withoutOverwriting)
    defer { try? FileManager.default.removeItem(at: snapshot) }
    let output = try FileHandle(forWritingTo: snapshot)
    defer { try? output.close() }
    var total = 0
    while let part = try source.read(upToCount: 65536), !part.isEmpty {
        try Task.checkCancellation()
        total += part.count
        guard total <= (file.size ?? Invite.limit) else { throw ClipError.invalidPayload }
        try output.write(contentsOf: part)
    }
    try output.close()
    guard file.size == nil || file.size == total else { throw ClipError.invalidPayload }
    try await session.upload(request, file: snapshot, length: total, progress: progress)
}
