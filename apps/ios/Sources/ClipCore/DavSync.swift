import Foundation

public enum DavError: LocalizedError {
    case identity, invalid, http(Int), gap
    public var errorDescription: String? {
        switch self {
        case .identity: "仓库信息缺失或身份变化，已暂停。请核对地址并重新加入。"
        case .invalid: "WebDAV 地址、响应或文件校验无效。"
        case .http(let status): "WebDAV 请求失败（HTTP \(status)），请检查凭据和目录权限。"
        case .gap: "仓库有缺失或损坏的批次，已保留上次连续进度。"
        }
    }
}

public protocol DavTransport: Sendable {
    func get(_ path: String, limit: Int) async throws -> Data?
    func publish(_ path: String, bytes: Data, replace: Bool) async throws
    func writers() async throws -> [String]
}

private struct Library: Codable { let protocolVersion: Int; let repositoryId: String }
private struct Head: Codable { let protocolVersion: Int; let repositoryId, writerId: String; let seq: Int }

public struct DavSync: Sendable {
    private let transport: any DavTransport
    private let history: History
    private let metadata = "metadata/protocol.json"
    public init(_ transport: any DavTransport, history: History) {
        self.transport = transport
        self.history = history
    }

    public func join(create: Bool) async throws -> String {
        var data = try await transport.get(metadata, limit: 4096)
        if data == nil && create {
            let info = Library(protocolVersion: 1, repositoryId: newID())
            try await transport.publish(metadata, bytes: JSONEncoder().encode(info), replace: false)
            data = try await transport.get(metadata, limit: 4096)
        }
        guard let data, (try? Wire.object(data, fields: ["protocolVersion","repositoryId"])) != nil,
              let info = try? JSONDecoder().decode(Library.self, from: data),
              info.protocolVersion == 1, info.repositoryId.isHex(32) else { throw DavError.identity }
        return info.repositoryId
    }

    private func head(_ repo: String, _ writer: String) async throws -> Int {
        guard let bytes = try await transport.get("streams/\(writer)/head.json", limit: 4096) else { return 0 }
        _ = try Wire.object(bytes, fields: ["protocolVersion","repositoryId","writerId","seq"])
        let h = try JSONDecoder().decode(Head.self, from: bytes)
        guard h.protocolVersion == 1, h.repositoryId == repo, h.writerId == writer,
              (0...Change.maxInteger).contains(h.seq) else { throw DavError.gap }
        return h.seq
    }

    public func run(repository repo: String, refresh: @Sendable () async -> Void) async throws -> Int {
        guard try await join(create: false) == repo else { throw DavError.identity }
        let writer = history.deviceID
        let writers = try await transport.writers()
        guard writers.count <= 256, writers.count < 256 || writers.contains(writer) else { throw DavError.invalid }
        var broken = false
        for id in writers where id != writer {
            guard id.isHex(32) else { throw DavError.invalid }
            do {
                let end = try await head(repo, id)
                var read = try await history.position(repo, "read:" + id)
                guard read <= end else { throw DavError.gap }
                while read < end {
                    try Task.checkCancellation()
                    let path = DavBatch.path(id, read+1)
                    guard let bytes = try await transport.get(path, limit: 262144) else { throw DavError.gap }
                    let batch = try DavBatch.decode(bytes, repo: repo, writer: id, seq: read+1)
                    try await history.merge(batch)
                    read += 1
                    await refresh()
                }
            } catch { try Task.checkCancellation(); broken = true }
        }

        var published = try await history.position(repo, "published")
        var remote = try await head(repo, writer)
        if remote != published {
            guard remote == published + 1, try await history.value(repo, "pending") != nil else { throw DavError.gap }
        }
        while let bytes = try await history.freeze(repo, published: published) {
            try Task.checkCancellation()
            let seq = published + 1
            _ = try DavBatch.decode(bytes, repo: repo, writer: writer, seq: seq)
            try await transport.publish(DavBatch.path(writer, seq), bytes: bytes, replace: false)
            if remote != seq {
                let next = Head(protocolVersion: 1, repositoryId: repo, writerId: writer, seq: seq)
                try await transport.publish("streams/\(writer)/head.json", bytes: JSONEncoder().encode(next), replace: true)
            }
            remote = try await head(repo, writer)
            guard remote == seq else { throw DavError.gap }
            try await history.commitHead(repo, seq: seq)
            published = seq
        }

        var failed = 0
        for asset in try await history.activeAssets() {
            try Task.checkCancellation()
            guard let hash = asset.payloadHash else { continue }
            let path = "blobs/\(hash.prefix(2))/\(hash)"
            do {
                if await history.hasBody(hash) {
                    if try await history.value(repo, "ack:" + hash) != nil { continue }
                    guard let bytes = try await history.read(asset) else { continue }
                    try await transport.publish(path, bytes: bytes, replace: false)
                } else {
                    guard asset.byteSize <= Change.imageLimit,
                          let data = try await transport.get(path, limit: asset.byteSize) else { throw ClipError.unavailable }
                    try await history.install(data, for: asset)
                    await refresh()
                }
                try await history.set(repo, "ack:" + hash, "1")
            } catch { try Task.checkCancellation(); failed += 1 }
        }
        if broken { throw DavError.gap }
        return failed
    }
}
