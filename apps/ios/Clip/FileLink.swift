import Foundation
import ClipCore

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

// One serial URLSession delegate queue owns the sink until didCompleteWithError resumes the caller.
final class FileStream: NSObject, URLSessionDataDelegate, @unchecked Sendable {
    let sink: IncomingFile?
    let batch: BatchSink?
    private let progress: @Sendable (Int) -> Void
    private var completion: CheckedContinuation<Void,Error>?
    private var failure: Error?
    private var lastReport = 0

    init(sink: IncomingFile? = nil, batch: BatchSink? = nil, progress: @escaping @Sendable (Int) -> Void) {
        self.sink = sink
        self.batch = batch
        self.progress = progress
    }

    func receive(_ session: URLSession, _ request: URLRequest) async throws {
        let task = session.dataTask(with: request)
        task.delegate = self
        try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { continuation in
                completion = continuation
                task.resume()
            }
        } onCancel: { task.cancel() }
    }

    // File progress requires its own task delegate. Keep the session's TLS pin for binary requests.
    func urlSession(_ session: URLSession, task: URLSessionTask, didReceive challenge: URLAuthenticationChallenge,
                    completionHandler: @escaping @Sendable (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        guard let verifier = session.delegate as? PinDelegate else {
            completionHandler(.cancelAuthenticationChallenge, nil)
            return
        }
        verifier.urlSession(session, task: task, didReceive: challenge, completionHandler: completionHandler)
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest, completionHandler: @escaping @Sendable (URLRequest?) -> Void) {
        completionHandler(nil)
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive response: URLResponse,
                    completionHandler: @escaping @Sendable (URLSession.ResponseDisposition) -> Void) {
        let expected = sink == nil && batch == nil ? 204 : 200
        let ok = (response as? HTTPURLResponse)?.statusCode == expected && response.expectedContentLength <= (batch?.limit ?? Invite.limit)
        if !ok { failure = ClipError.invalidPayload }
        completionHandler(ok ? .allow : .cancel)
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        guard failure == nil else { return }
        do {
            for offset in stride(from: 0, to: data.count, by: 65536) {
                let part = data.dropFirst(offset).prefix(65536)
                try sink?.append(part)
                try batch?.append(part)
            }
            report(sink?.count ?? batch?.count ?? 0)
        } catch { failure = error; dataTask.cancel() }
    }

    private func report(_ count: Int) {
        if count - lastReport >= 262144 { lastReport = count; progress(count) }
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didSendBodyData bytesSent: Int64,
                    totalBytesSent: Int64, totalBytesExpectedToSend: Int64) {
        report(Int(totalBytesSent))
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        if let problem = failure ?? error { completion?.resume(throwing: problem) }
        else { completion?.resume() }
        completion = nil
    }
}

func sendFile(_ url: URL, file: Invite, session: URLSession, request: URLRequest,
              progress: @escaping @Sendable (Int) -> Void) async throws {
    guard url.startAccessingSecurityScopedResource() else { throw ClipError.storage }
    defer { url.stopAccessingSecurityScopedResource() }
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
    let (_, response) = try await session.upload(for: request, fromFile: snapshot, delegate: FileStream(progress: progress))
    guard (response as? HTTPURLResponse)?.statusCode == 204 else { throw ClipError.unavailable }
}
