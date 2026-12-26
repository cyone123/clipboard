import Foundation

public struct Item: Sendable, Identifiable {
    public var id: String { asset.contentId }
    public var isText: Bool { asset.mime == "text/plain" }
    public let asset: Change
    public let favorite: Bool
    public let copiedAt: Date
    public let preview: String?
    public let available: Bool
    fileprivate let lifecycles: [String]
}

public struct Picture: Sendable {
    let data: Data
    let mime: String
    let width, height: Int
    let normalized: Bool
}

public actor History {
    let db: SQLite
    let bodies: URL
    public nonisolated let deviceID: String

    public init(directory: URL) throws {
        bodies = directory.appendingPathComponent("Bodies", isDirectory: true)
        try FileManager.default.createDirectory(at: bodies, withIntermediateDirectories: true)
        let database = try SQLite(directory.appendingPathComponent("history.sqlite"))
        deviceID = try database.rows("SELECT id FROM device")[0][0]
        db = database
    }

    public func items(search: String = "", favoritesOnly: Bool = false) throws -> [Item] {
        // Only surviving elements participate in either aggregate.
        let rows = try db.rows("""
            WITH active AS (
              SELECT asset, favorite, content, max(copied) OVER (PARTITION BY content) AS latest,
                     group_concat(life) OVER (PARTITION BY content) AS lifecycles,
                     row_number() OVER (PARTITION BY content ORDER BY clock DESC, origin DESC, life) AS rank
              FROM lives WHERE removed=0 AND asset IS NOT NULL
            )
            SELECT events.json, favorite, latest, lifecycles FROM active JOIN events ON events.op=active.asset
            WHERE rank=1 AND favorite>=CAST(? AS INTEGER) ORDER BY latest DESC, content
            """, [favoritesOnly ? "1" : "0"])
        return try rows.compactMap { row in
            try Task.checkCancellation()
            let asset = try JSONDecoder().decode(Change.self, from: Data(row[0].utf8))
            guard let hash = asset.payloadHash, hash.isHex(64), let at = Double(row[2])
            else { throw ClipError.storage }
            let file = bodies.appendingPathComponent(hash)
            let text = asset.mime == "text/plain" ? readText(file, previewOnly: search.isEmpty) : nil
            let label = text ?? (asset.mime == "text/plain" ? "文本" : "图片 " + (asset.mime ?? ""))
            guard search.isEmpty || label.localizedCaseInsensitiveContains(search) else { return nil }
            return Item(asset: asset, favorite: row[1] == "1", copiedAt: Date(timeIntervalSince1970: at / 1000),
                        preview: text.map { String($0.prefix(180)) },
                        available: asset.mime == "text/plain" ? text != nil : FileManager.default.fileExists(atPath: file.path),
                        lifecycles: row[3].split(separator: ",").map(String.init))
        }
    }

    private func readText(_ file: URL, previewOnly: Bool) -> String? {
        if !previewOnly { return try? String(contentsOf: file, encoding: .utf8) }
        guard let handle = try? FileHandle(forReadingFrom: file) else { return nil }
        defer { try? handle.close() }
        guard let prefix = try? handle.read(upToCount: 1024) else { return nil }
        return String(decoding: prefix, as: UTF8.self)
    }

    public func body(for item: Item) throws -> Data {
        guard let hash = item.asset.payloadHash, try !lives(item.id).isEmpty,
              let bytes = try? Data(contentsOf: bodies.appendingPathComponent(hash))
        else { throw ClipError.unavailable }
        guard bytes.count == item.asset.byteSize, bytes.digest.hex == hash else { throw ClipError.invalidPayload }
        return bytes
    }

    public func paste(text: String) throws {
        let bytes = Data(text.utf8)
        guard (1...Change.textLimit).contains(bytes.count) else { throw ClipError.invalidPayload }
        try capture(bytes, picture: nil)
    }

    public func paste(picture: Picture) throws {
        guard (1...Change.imageLimit).contains(picture.data.count) else { throw ClipError.invalidPayload }
        try capture(picture.data, picture: picture)
    }

    private func capture(_ bytes: Data, picture: Picture?) throws {
        let hash = bytes.digest.hex
        let content = (picture == nil ? "text:" : "image:") + hash
        let at = Int(Date().timeIntervalSince1970 * 1000)
        let file = bodies.appendingPathComponent(hash)
        let existed = FileManager.default.fileExists(atPath: file.path)
        do {
            try db.transaction {
                let current = try lives(content)
                if current.isEmpty {
                    try append(.upsert, content, [newID()], at: at, hash: hash, size: bytes.count, picture: picture)
                } else {
                    try update(.touch, content, current, at: at)
                }
                try bytes.write(to: file, options: .atomic)
            }
        } catch {
            if !existed { try? FileManager.default.removeItem(at: file) }
            throw error
        }
    }

    public func setFavorite(_ value: Bool, for item: Item) throws {
        try setFavorite(value, for: [item])
    }

    public func setFavorite(_ value: Bool, for items: [Item]) throws {
        try db.transaction {
            for item in items {
                try update(.favorite, item.id, lives(item.id), favorite: value)
            }
        }
    }

    public func delete(_ item: Item) throws {
        try delete([item])
    }

    public func delete(_ items: [Item]) throws {
        try db.transaction {
            for item in items {
                // A new copy or a new lifecycle can arrive while the undo button is visible.
                let cutoff = String(Int64((item.copiedAt.timeIntervalSince1970 * 1000).rounded()))
                let rows = try db.rows("""
                    SELECT life FROM lives WHERE content=? AND removed=0 AND asset IS NOT NULL
                    AND copied<=CAST(? AS INTEGER) ORDER BY life
                    """, [item.id, cutoff])
                let original = Set(item.lifecycles)
                try update(.delete, item.id, rows.map { $0[0] }.filter(original.contains))
            }
        }
        for item in items { try purge(item.id) }
    }

    func purge(_ content: String) throws {
        guard try lives(content).isEmpty else { return }
        let hash = String(content.suffix(64))
        let other = (content.hasPrefix("text:") ? "image:" : "text:") + hash
        guard try lives(other).isEmpty, try db.rows("SELECT 1 FROM dav WHERE key=? LIMIT 1", ["pin:" + hash]).isEmpty else { return }
        try? FileManager.default.removeItem(at: bodies.appendingPathComponent(hash + ".dav-part"))
        let url = bodies.appendingPathComponent(hash)
        if FileManager.default.fileExists(atPath: url.path) { try FileManager.default.removeItem(at: url) }
    }

    func lives(_ content: String) throws -> [String] {
        try db.rows("SELECT life FROM lives WHERE content=? AND removed=0 AND asset IS NOT NULL ORDER BY life",
                    [content]).map { $0[0] }
    }

    private func update(_ kind: Change.Kind, _ content: String, _ ids: [String],
                        at: Int = 0, favorite: Bool = false) throws {
        for start in stride(from: 0, to: ids.count, by: 256) {
            try append(kind, content, Array(ids[start...].prefix(256)), at: at, favorite: favorite)
        }
    }

    private func append(_ kind: Change.Kind, _ content: String, _ ids: [String], at: Int,
                        favorite: Bool = false, hash: String? = nil, size: Int = 0, picture: Picture? = nil) throws {
        let counters = try db.rows("""
            SELECT counter,(SELECT coalesce(max(seq),0) FROM events WHERE origin=device.id) FROM device
            """)[0]
        guard let clock = Int(counters[0]), let seq = Int(counters[1]) else { throw ClipError.storage }
        let change = Change(protocolVersion: 1, opId: newID(), originDeviceId: deviceID, seq: seq + 1,
                            logicalCounter: clock + 1, kind: kind, contentId: content, lifecycles: ids,
                            copiedAt: at, favorite: favorite, payloadHash: hash, byteSize: size,
                            mime: kind == .upsert ? picture?.mime ?? "text/plain" : nil,
                            width: picture?.width ?? 0, height: picture?.height ?? 0,
                            representation: picture.map { $0.normalized ? "normalized" : "original" })
        try apply(change, local: true)
    }

    public func receive(_ events: [Change], peer: String? = nil) throws {
        try db.transaction {
            for event in events {
                try apply(event, local: false)
                if let peer, let hash = event.payloadHash, hasBody(hash) { try queueAck(peer, hash) }
            }
            _ = try cursors()
        }
        for content in Set(events.filter { $0.kind == .delete }.map(\.contentId)) { try purge(content) }
    }

    func apply(_ e: Change, local: Bool) throws {
        try e.validate()
        let matches = try db.rows("SELECT json FROM events WHERE op=? OR (origin=? AND seq=?)",
                                  [e.opId, e.originDeviceId, String(e.seq)])
        if !matches.isEmpty {
            guard matches.count == 1, try JSONDecoder().decode(Change.self, from: Data(matches[0][0].utf8)) == e
            else { throw ClipError.conflict }
            return
        }
        guard local || e.originDeviceId != deviceID else { throw ClipError.conflict }
        let json = String(decoding: try JSONEncoder().encode(e), as: UTF8.self)
        try db.run("INSERT INTO events VALUES(?,?,?,?)", [e.opId, e.originDeviceId, String(e.seq), json])
        try db.run("INSERT OR IGNORE INTO cursors VALUES(?,0)", [e.originDeviceId])
        let current = try db.rows("SELECT seq FROM cursors WHERE origin=?", [e.originDeviceId])[0][0]
        if Int(current) == e.seq - 1 {
            try db.run("""
                UPDATE cursors SET seq=(SELECT min(e.seq) FROM events e WHERE e.origin=?1 AND e.seq>=?2
                    AND NOT EXISTS(SELECT 1 FROM events n WHERE n.origin=e.origin AND n.seq=e.seq+1))
                WHERE origin=?1
                """, [e.originDeviceId, String(e.seq)])
        }
        try db.run("UPDATE device SET counter=max(counter,CAST(? AS INTEGER))", [String(e.logicalCounter)])
        for life in e.lifecycles {
            try db.run("INSERT OR IGNORE INTO lives(content,life) VALUES(?,?)", [e.contentId, life])
            try db.run("""
                UPDATE lives SET copied=max(copied,CAST(? AS INTEGER)),removed=max(removed,CAST(? AS INTEGER)),
                    asset=coalesce(asset,?) WHERE content=? AND life=?
                """, [String(e.copiedAt), e.kind == .delete ? "1" : "0", e.kind == .upsert ? e.opId : nil,
                      e.contentId, life])
            if e.kind == .upsert || e.kind == .favorite {
                try db.run("""
                    UPDATE lives SET favorite=?1,clock=?2,origin=?3 WHERE content=?4 AND life=?5
                    AND (clock<?2 OR (clock=?2 AND origin<?3))
                    """, [e.favorite ? "1" : "0", String(e.logicalCounter), e.originDeviceId, e.contentId, life])
            }
        }
    }

    func events() throws -> [Change] {
        try db.rows("SELECT json FROM events ORDER BY rowid").map { try Change.decode(Data($0[0].utf8)) }
    }
}
