import Foundation

public enum DavError: LocalizedError {
    case listingTimeout, invalidListing
    case badRequest(method: String, resource: String)
    case identity, invalid, http(Int), gap, version, occupied, incompatible, changed, cooling(Int, Date), frozen
    public var errorDescription: String? {
        switch self {
        case .listingTimeout: "获取设备列表超时，已停止本次同步。请检查网络后重试。"
        case .invalidListing: "服务器返回的设备列表无效或超出限制，已保留原同步进度。"
        case .identity: "仓库信息缺失或身份变化，已暂停。请核对服务器和同步目录。"
        case .invalid: "WebDAV 地址、响应或文件校验无效。"
        case .badRequest(let method, let resource): "WebDAV 请求被拒绝（HTTP 400 · \(method) · \(resource)）。"
        case .http(401): "WebDAV 身份验证失败（HTTP 401），请检查用户名和应用密码。"
        case .http(403): "WebDAV 拒绝访问（HTTP 403），请检查目录权限。"
        case .http(let status): "WebDAV 请求失败（HTTP \(status)）。"
        case .gap: "仓库有缺失或损坏的批次，已保留上次连续进度。"
        case .version: "WebDAV 协议版本不匹配，请升级其他设备或切换同步目录。"
        case .occupied: "目录非空，无法初始化。请选择空目录或已有的 Clip 仓库。"
        case .incompatible: "服务器无法保护已有文件，已暂停写入。"
        case .changed: "旧库发生变化或尚有待发布批次。请完成旧库同步后重新迁移。"
        case .cooling(let code, let until):
            "HTTP \(code) · \(code == 429 ? "请求过多" : "服务暂不可用")，请于 \(until.formatted()) 后重试。"
        case .frozen: "待发布正文丢失或损坏，已保留批次。请恢复原文后重试。"
        }
    }
}

public protocol DavTransport: Sendable {
    func get(_ path: String, limit: Int) async throws -> Data?
    func download(_ path: String, hash: String, size: Int) async throws -> Data
    func create(_ path: String, bytes: Data, version: Int) async throws
    func replaceHead(_ path: String, bytes: Data, previous: Data?) async throws
    func emptyRoot() async throws -> Bool
    func writers(progress: @Sendable (DavProgress) async -> Void) async throws -> [String]
}

private struct Library: Codable { let protocolVersion: Int; let repositoryId: String }

public struct DavProgress: Sendable, Equatable {
    public let stage: String
    public let completed: Int
    public let total: Int

    init(_ stage: String, _ completed: Int = 0, _ total: Int = 0) {
        self.stage = stage
        self.completed = completed
        self.total = total
    }

    public var description: String {
        total > 0 ? "\(stage) · \(completed)/\(total)" : stage
    }
}

public struct DavSync: Sendable {
    private let transport: any DavTransport
    private let history: History
    private let version: Int
    private let metadata = "metadata/protocol.json"
    private let progress: @Sendable (DavProgress) async -> Void

    public init(_ transport: any DavTransport, history: History, version: Int = 2,
                progress: @escaping @Sendable (DavProgress) async -> Void = { _ in }) {
        self.transport = transport
        self.history = history
        self.version = version
        self.progress = progress
    }

    private func scope(_ repo: String) -> String {
        version == 1 ? repo : "v2:\(repo):\(history.deviceID)"
    }

    private func library() async throws -> String? {
        guard let data = try await transport.get(metadata, limit: 4096) else { return nil }
        guard (try? davObject(data, ["protocolVersion","repositoryId"])) != nil,
              let info = try? JSONDecoder().decode(Library.self, from: data),
              info.repositoryId.isHex(32) else { throw DavError.identity }
        guard info.protocolVersion == version else { throw DavError.version }
        return info.repositoryId
    }

    public func join(create: Bool, expected: String? = nil, migrationID: String? = nil) async throws -> String {
        await progress(DavProgress("核对仓库"))
        guard [1,2].contains(version) else { throw DavError.version }
        if let id = try await library() {
            guard expected == nil || expected == id else { throw DavError.identity }
            guard migrationID == nil || migrationID == id else { throw DavError.occupied }
            return id
        }
        guard create, expected == nil, version == 2 else { throw DavError.identity }
        let info = Library(protocolVersion: 2, repositoryId: migrationID ?? newID())
        if try await transport.emptyRoot() {
            do { try await transport.create(metadata, bytes: JSONEncoder().encode(info), version: version) }
            catch DavError.invalid {
                // A concurrent initializer may have won the conditional create.
                guard let winner = try await library(), migrationID == nil || winner == migrationID
                else { throw DavError.identity }
                return winner
            }
            return info.repositoryId
        }
        guard let id = try await library(), migrationID == nil || migrationID == id else { throw DavError.occupied }
        return id
    }

    private func head(_ repo: String, _ writer: String) async throws -> (seq: Int, bytes: Data?) {
        guard let bytes = try await transport.get("streams/\(writer)/head.json", limit: 4096) else { return (0,nil) }
        _ = try davObject(bytes, ["protocolVersion","repositoryId","writerId","seq"])
        let h = try JSONDecoder().decode(DavHead.self, from: bytes)
        guard h.protocolVersion == version, h.repositoryId == repo, h.writerId == writer,
              (0...Change.maxInteger).contains(h.seq) else { throw DavError.gap }
        return (h.seq,bytes)
    }

    private func pull(_ repo: String, refresh: @Sendable () async -> Void) async throws -> Bool {
        let key = scope(repo)
        await progress(DavProgress("恢复本地正文"))
        try await history.drainInline(key)
        let writers = try await transport.writers(progress: progress)
        await progress(DavProgress("核对设备列表 · \(writers.count) 台"))
        guard writers.count <= 256, writers.count < 256 || writers.contains(history.deviceID) else { throw DavError.invalid }
        var broken = try await !history.knownWriters(key).isSubset(of: writers)
        let peers = writers.filter { $0 != history.deviceID }
        for (index,id) in peers.enumerated() {
            guard id.isHex(32) else { throw DavError.invalid }
            do {
                let device = "设备 \(index+1)/\(peers.count)"
                await progress(DavProgress("\(device) · 核对进度"))
                let end = try await head(repo, id).seq
                var read = try await history.position(key, "read:" + id)
                guard read <= end else { throw DavError.gap }
                let start = read
                while read < end {
                    try Task.checkCancellation()
                    await progress(DavProgress("\(device) · 下载批次",read-start,end-start))
                    let path = DavBatch.path(id, read+1)
                    guard let bytes = try await transport.get(path, limit: 262144) else { throw DavError.gap }
                    await progress(DavProgress("\(device) · 合并批次",read-start,end-start))
                    let batch = try DavBatch.decode(bytes, repo: repo, writer: id, seq: read+1, version: version)
                    try await history.merge(batch, scope: key)
                    read += 1
                }
                if read > start { await refresh() }
            } catch let error as DavError {
                guard case .gap = error else { throw error }
                broken = true
            } catch { try Task.checkCancellation(); broken = true }
        }
        return broken
    }

    private func blob(_ hash: String) -> String { "blobs/\(hash.prefix(2))/\(hash)" }

    private func upload(_ event: Change, key: String, retry: Bool, original: Data? = nil) async throws {
        guard let hash = event.payloadHash, try await history.value(key,"ack:" + hash) == nil else { return }
        let path = blob(hash)
        if retry, let existing = try await transport.get(path, limit: event.byteSize) {
            guard existing.count == event.byteSize, existing.digest.hex == hash else { throw DavError.invalid }
        } else {
            let bytes: Data
            if let original { bytes = original }
            else if let local = await history.original(event) { bytes = local }
            else { throw DavError.frozen }
            try await transport.create(path, bytes: bytes, version: version)
        }
        try await history.set(key,"ack:" + hash,"1")
    }

    private func push(_ repo: String) async throws {
        let key = scope(repo), writer = history.deviceID
        await progress(DavProgress("核对本机发布进度"))
        var published = try await history.position(key, "published")
        var remote = try await head(repo, writer)
        var retry = try await history.value(key, "pending") != nil
        guard remote.seq == published || (retry && remote.seq == published + 1) else { throw DavError.gap }
        var sent = 0
        let total = try await history.unpublishedCount(key)
        while true {
            try Task.checkCancellation()
            await progress(DavProgress("整理待发布事件",sent,max(sent,total)))
            guard let bytes = try await history.freeze(key, repo: repo, version: version, published: published) else { break }
            let seq = published + 1
            let batch = try DavBatch.decode(bytes, repo: repo, writer: writer, seq: seq, version: version)
            let path = DavBatch.path(writer, seq)
            let count = max(total,sent + batch.records.count)
            if retry { await progress(DavProgress("恢复批次 \(seq)",sent,count)) }
            if retry, let existing = try await transport.get(path, limit: 262144) {
                guard existing == bytes else { throw DavError.gap }
            } else {
                guard remote.seq == published else { throw DavError.gap }
                let blobs = batch.records.filter { $0.payload?.kind == .blob }
                for (index,record) in blobs.enumerated() {
                    await progress(DavProgress("批次 \(seq) · 上传正文",index,blobs.count))
                    try await upload(record.event, key: key, retry: retry)
                }
                await progress(DavProgress("上传批次 \(seq) · 已发布事件",sent,count))
                try await transport.create(path, bytes: bytes, version: version)
            }
            if remote.seq != seq {
                await progress(DavProgress("提交批次 \(seq) · 已发布事件",sent,count))
                let next: Data
                if let stored = try await history.value(key, "head") {
                    next = Data(stored.utf8)
                } else {
                    guard version == 1 else { throw ClipError.storage }
                    next = try JSONEncoder().encode(DavHead(protocolVersion: 1, repositoryId: repo, writerId: writer, seq: seq))
                }
                let target = "streams/\(writer)/head.json"
                try await transport.replaceHead(target, bytes: next, previous: remote.bytes)
                if version == 1 {
                    guard try await transport.get(target, limit: 4096) == next else { throw DavError.gap }
                }
                remote = (seq,next)
            }
            try await history.commitHead(key, batch: batch)
            sent += batch.records.count
            published = seq
            retry = false
        }
    }

    private func repair(_ repo: String, readOnly: Bool = false, refresh: @Sendable () async -> Void) async throws -> Int {
        let key = scope(repo)
        await progress(DavProgress("统计正文"))
        let total = try await history.activeAssetCount()
        var failed = 0, checked = 0
        var cursor = ""
        while true {
            try Task.checkCancellation()
            await progress(DavProgress("核对正文",checked,max(total,checked)))
            let page = try await history.davAssets(after: cursor)
            guard let last = page.last else { break }
            cursor = last.contentId
            var changed = false
            for asset in page {
                defer { checked += 1 }
                try Task.checkCancellation()
                guard let hash = asset.payloadHash else { continue }
                let retry = "retry:" + hash
                do {
                    let present = await history.hasBody(hash)
                    if present && version == 2, try await history.value(key,"missing:" + hash) == nil { continue }
                    if present && version == 1 && !readOnly, try await history.value(key,"ack:" + hash) != nil { continue }
                    if present, let bytes = await history.original(asset) {
                        if readOnly { continue }
                        await progress(DavProgress("补传正文",checked,total))
                        try await upload(asset, key: key, retry: try await history.value(key,retry) != nil, original: bytes)
                    } else {
                        if !readOnly, try await history.position(key,retry) > Int(Date().timeIntervalSince1970) {
                            failed += 1
                            continue
                        }
                        guard asset.byteSize <= Change.imageLimit else { throw ClipError.unavailable }
                        await progress(DavProgress("下载正文",checked,total))
                        let data = try await transport.download(blob(hash),hash: hash,size: asset.byteSize)
                        try await history.install(data, for: asset)
                        try await history.set(key, "ack:" + hash, "1")
                        changed = true
                    }
                    try await history.clear(key, "missing:" + hash)
                    try await history.clear(key,retry)
                } catch {
                    try Task.checkCancellation()
                    if case DavError.cooling = error { throw error }
                    try await history.set(key,retry,String(Int(Date().timeIntervalSince1970) + 300))
                    failed += 1
                }
            }
            if changed { await refresh() }
        }
        return failed
    }

    public func run(repository repo: String, refresh: @Sendable () async -> Void) async throws -> Int {
        _ = try await join(create: false, expected: repo)
        let broken = try await pull(repo, refresh: refresh)
        try await push(repo)
        let failed = try await repair(repo, refresh: refresh)
        if broken { throw DavError.gap }
        return failed
    }

    public func pending(_ repo: String) async throws -> Int {
        try await history.pendingDav(scope(repo))
    }
}

extension History {
    func unpublishedCount(_ scope: String) throws -> Int {
        let offset = try position(scope,"position")
        let rows = try db.rows("SELECT count(*) FROM events WHERE rowid>?", [String(offset)])
        guard let value = rows.first?.first, let count = Int(value) else { throw ClipError.storage }
        return count
    }

    func activeAssetCount() throws -> Int {
        let rows = try db.rows("SELECT count(DISTINCT content) FROM lives WHERE removed=0 AND asset IS NOT NULL")
        guard let value = rows.first?.first, let count = Int(value) else { throw ClipError.storage }
        return count
    }

    // Page by content identity so deletes during a transfer do not shift an OFFSET.
    func davAssets(after cursor: String) throws -> [Change] {
        let rows = try db.rows("""
            SELECT events.json FROM lives JOIN events ON events.op=lives.asset
            WHERE lives.content>? AND removed=0
            GROUP BY lives.content ORDER BY lives.content LIMIT 64
            """, [cursor])
        let decoder = JSONDecoder()
        return try rows.map { try decoder.decode(Change.self, from: Data($0[0].utf8)) }
    }

    func pendingDav(_ scope: String) throws -> Int {
        var count = try unpublishedCount(scope)
        var cursor = ""
        while true {
            try Task.checkCancellation()
            let page = try davAssets(after: cursor)
            guard let last = page.last else { return count }
            cursor = last.contentId
            for event in page {
                guard let hash = event.payloadHash else { continue }
                if !hasBody(hash) { count += 1 }
                else if try value(scope,"missing:" + hash) != nil { count += 1 }
            }
        }
    }
}

extension DavSync {
    private func snapshot(_ repo: String) async throws -> [String:Int] {
        _ = try await join(create: false, expected: repo)
        var result = [String:Int]()
        for id in try await transport.writers(progress: progress) {
            guard id.isHex(32) else { throw DavError.invalid }
            let seq = try await head(repo,id).seq
            let local = try await history.position(scope(repo), id == history.deviceID ? "published" : "read:" + id)
            guard local == seq else { throw DavError.changed }
            result[id] = seq
        }
        guard try await history.knownWriters(scope(repo)).isSubset(of: result.keys),
              try await history.position(scope(repo),"published") == result[history.deviceID, default: 0]
        else { throw DavError.changed }
        return result
    }

    public func prepareMigration(_ repo: String, refresh: @Sendable () async -> Void) async throws -> Int {
        guard version == 1, try await history.value(repo,"pending") == nil else { throw DavError.changed }
        _ = try await join(create: false, expected: repo)
        guard try await !pull(repo,refresh: refresh) else { throw DavError.gap }
        let missing = try await repair(repo, readOnly: true, refresh: refresh)
        let heads = try await snapshot(repo)
        try await history.set(repo,"snapshot",String(decoding: JSONEncoder().encode(heads), as: UTF8.self))
        return missing
    }

    public func migrate(_ repo: String, to target: DavSync, targetKey: String,
                        refresh: @Sendable () async -> Void) async throws -> String {
        guard version == 1, target.version == 2, let saved = try await history.value(repo,"snapshot")
        else { throw DavError.changed }
        let heads = try JSONDecoder().decode([String:Int].self, from: Data(saved.utf8))
        guard try await snapshot(repo) == heads else { throw DavError.changed }
        let key = "migration:" + targetKey
        let id = try await history.value(repo,key) ?? newID()
        try await history.set(repo,key,id)
        _ = try await target.join(create: true, migrationID: id)
        _ = try await target.run(repository: id, refresh: refresh)
        guard try await snapshot(repo) == heads else { throw DavError.changed }
        return id
    }
}
