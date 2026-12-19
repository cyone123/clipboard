import Foundation
import ClipCore
import CryptoKit

extension LAN {
    private func batchData(_ action: String, _ body: some Encodable) async throws -> Data {
        let bytes = try JSONEncoder().encode(body)
        guard bytes.count <= (action == "manifest-put" ? 262144 : 524288) else { throw BatchError.budget }
        let signed = try await proof("file-v2-" + action, bytes)
        guard signed.count <= 1048576 else { throw BatchError.budget }
        return try await post("file-transfer/v2/" + action, signed)
    }

    func negotiateFiles() async throws -> Bool {
        struct Capabilities: Decodable {
            let version, pageSize, maxEntries: Int
            let receive, send: Bool
        }
        do {
            let bytes = try await batchData("capabilities", [String:String]())
            let info = try JSONDecoder().decode(Capabilities.self, from: bytes)
            guard info.version == 2, info.receive, info.send, info.pageSize == 128, info.maxEntries == 10000
            else { throw BatchError.manifest }
            return true
        } catch PairDiagnostic.http(404) {
            try await capabilities()
            return false
        }
    }

    func batchList() async throws -> [BatchStatus] {
        let data = try await batchData("list", ["receive":true,"send":true])
        let rows = try JSONDecoder().decode([BatchStatus].self, from: data)
        guard let trusted, rows.count <= 256, Set(rows.map(\.id)).count == rows.count else { throw BatchError.manifest }
        for row in rows { try row.validate(local: client.deviceId, peer: trusted.deviceId) }
        return rows
    }

    @discardableResult
    func batchStatus(_ action: String, _ body: some Encodable, task: BatchSummary) async throws -> BatchStatus {
        let data = try await batchData(action, body)
        let row = try JSONDecoder().decode(BatchStatus.self, from: data)
        guard let trusted, row.task == task else { throw BatchError.manifest }
        try row.validate(local: client.deviceId, peer: trusted.deviceId)
        return row
    }

    func sendResult(_ key: BatchKey) async throws {
        let data = try await batchData(key.error == nil ? "saved" : "entry-fail", key)
        let row = try JSONDecoder().decode(BatchStatus.self, from: data)
        guard let trusted, row.id == key.id, row.task.digest == key.digest else { throw BatchError.manifest }
        try row.validate(local: client.deviceId, peer: trusted.deviceId)
    }

    func fetchManifest(_ row: BatchStatus) async throws -> Manifest {
        var pages = [BatchPage]()
        for i in 0..<row.task.pageCount {
            let data = try await batchData("manifest", BatchKey(row.task, index: i))
            pages.append(try BatchPage.decode(data))
        }
        return try Manifest(summary: row.task, pages: pages)
    }

    func details(_ row: BatchStatus, index: Int) async throws -> [BatchResult] {
        let data = try await batchData("details", BatchKey(row.task, index: index))
        let page = try JSONDecoder().decode(BatchDetails.self, from: data)
        guard page.status.task == row.task, page.status.sender == row.sender, page.status.recipient == row.recipient,
              page.results.count == min(128, row.task.count-index*128) else { throw BatchError.manifest }
        return page.results
    }

    func detail(_ row: BatchStatus, index: Int, item: BatchItem) async throws -> BatchResult {
        for _ in 0..<21 {
            let result = try await details(row, index: index/128)[index%128]
            guard result.id == item.id else { throw BatchError.manifest }
            if result.state != "transferring" { return result }
            try await Task.sleep(for: .milliseconds(100))
        }
        throw BatchError.interrupted
    }

    func batchRequest(_ row: BatchStatus, _ item: BatchItem) async throws -> URLRequest {
        let upload = row.sender == client.deviceId
        let action = upload ? "upload" : "download"
        let body = try JSONEncoder().encode(BatchKey(row.task, entry: item.id))
        let signed = try await proof("file-v2-" + action, body)
        var request = URLRequest(url: base.appending(path: "file-transfer/v2/" + action))
        request.httpMethod = upload ? "PUT" : "GET"
        request.setValue("1,2", forHTTPHeaderField: "X-Clip-File-Versions")
        request.setValue(signed.base64EncodedString(), forHTTPHeaderField: "X-Clip-Proof")
        request.timeoutInterval = 60
        return request
    }
}

// LANTransport reads the file directly. Re-read in bounded chunks to compare with the receiver's receipt.
func uploadBatchFile(_ item: BatchItem, root: URL, source: BatchSource, request: URLRequest,
                     session: LANTransport, progress: @escaping @Sendable (Int) -> Void) async throws -> (Int,String) {
    guard root.startAccessingSecurityScopedResource() else { throw BatchError.changed }
    defer { root.stopAccessingSecurityScopedResource() }
    let url = try source.openLocation(root, item: item)
    let size: Int
    if let known = item.size { size = known }
    else {
        let input = try FileHandle(forReadingFrom: url)
        defer { try? input.close() }
        guard let measured = Int(exactly: try input.seekToEnd()) else { throw BatchError.changed }
        size = measured
    }
    try await session.upload(request, file: url, length: size, progress: progress)
    let file = try FileHandle(forReadingFrom: source.openLocation(root, item: item))
    defer { try? file.close() }
    var hash = SHA256(), count = 0
    while let data = try file.read(upToCount: 65536), !data.isEmpty {
        try Task.checkCancellation()
        count += data.count
        hash.update(data: data)
    }
    return (count, hash.finalize().map { String(format: "%02x", $0) }.joined())
}
