import Foundation

// Check the raw envelope before Foundation can collapse duplicate keys or round numbers.
enum Wire {
    static func check(_ bytes: Data) throws {
        var keys = [Set<String>]()
        var start: Data.Index?
        var escaped = false
        var last: Range<Data.Index>?
        var number = false
        for i in bytes.indices {
            let b = bytes[i]
            if let first = start {
                if escaped { escaped = false }
                else if b == 92 { escaped = true }
                else if b == 34 { last = first..<(i+1); start = nil }
                continue
            }
            if number && (b == 46 || b == 69 || b == 101) { throw ClipError.invalidEvent }
            number = (48...57).contains(b)
            switch b {
            case 34: start = i
            case 91, 123:
                guard keys.count < 16 else { throw ClipError.invalidEvent }
                keys.append([])
            case 93, 125:
                guard keys.popLast() != nil else { throw ClipError.invalidEvent }
            case 58:
                guard let last, !keys.isEmpty else { throw ClipError.invalidEvent }
                let key = try JSONDecoder().decode(String.self, from: bytes[last])
                guard keys[keys.count-1].insert(key).inserted else { throw ClipError.invalidEvent }
            default: break
            }
        }
    }

    static func object(_ data: Data, fields: Set<String>) throws -> [String: Any] {
        try check(data)
        guard let obj = try JSONSerialization.jsonObject(with: data) as? [String: Any],
              Set(obj.keys) == fields else { throw ClipError.invalidEvent }
        return obj
    }

    static func event(_ value: Any) throws -> Change {
        guard value is [String: Any] else { throw ClipError.invalidEvent }
        return try Change.decode(JSONSerialization.data(withJSONObject: value))
    }
}

extension History {
    public func cursors() throws -> [String:Int] {
        let rows = try db.rows("SELECT origin,seq FROM cursors")
        guard rows.count <= 256 else { throw ClipError.invalidEvent }
        var result = [String:Int]()
        for row in rows {
            guard row[0].isHex(32), let seq = Int(row[1]), (0...Change.maxInteger).contains(seq)
            else { throw ClipError.storage }
            result[row[0]] = seq
        }
        return result
    }

    public func page(after remote: [String:Int]) throws -> [Change] {
        var page = [Change]()
        var bytes = 2
        for (origin, end) in try cursors().sorted(by: { $0.key < $1.key }) {
            let offset = remote[origin] ?? 0
            guard offset < end else { continue }
            for row in try db.rows("SELECT json FROM events WHERE origin=? AND seq>? AND seq<=? ORDER BY seq LIMIT 64",
                                   [origin, String(offset), String(end)]) {
                bytes += row[0].utf8.count + 1
                if bytes > 262144 { return page }
                page.append(try JSONDecoder().decode(Change.self, from: Data(row[0].utf8)))
                if page.count == 64 { return page }
            }
        }
        return page
    }

    func activeAssets() throws -> [Change] {
        try db.rows("""
            SELECT events.json FROM lives JOIN events ON events.op=lives.asset
            WHERE removed=0 GROUP BY content ORDER BY max(copied) DESC
            """).map { try JSONDecoder().decode(Change.self, from: Data($0[0].utf8)) }
    }

    func hasBody(_ hash: String) -> Bool {
        FileManager.default.fileExists(atPath: bodies.appendingPathComponent(hash).path)
    }

    public func missing() throws -> [Change] {
        try activeAssets().filter { !hasBody($0.payloadHash!) }
    }

    public func read(_ asset: Change) throws -> Data? {
        guard let hash = asset.payloadHash, hash.isHex(64), hasBody(hash) else { return nil }
        let file = bodies.appendingPathComponent(hash)
        guard try file.resourceValues(forKeys: [.fileSizeKey]).fileSize == asset.byteSize else { throw ClipError.invalidPayload }
        let data = try Data(contentsOf: file, options: .mappedIfSafe)
        guard data.count == asset.byteSize, data.digest.hex == hash else { throw ClipError.invalidPayload }
        return data
    }

    public func install(_ data: Data, for asset: Change, peer: String? = nil) throws {
        try asset.validate()
        guard let hash = asset.payloadHash, data.count <= Change.imageLimit,
              data.count == asset.byteSize, data.digest.hex == hash else { throw ClipError.invalidPayload }
        if asset.mime == "text/plain" {
            guard String(data: data, encoding: .utf8) != nil else { throw ClipError.invalidPayload }
        } else {
            #if canImport(ImageIO)
            guard Picture.matches(data, asset: asset, checkDecoding: true) else { throw ClipError.invalidPayload }
            #else
            throw ClipError.unsupportedImage
            #endif
        }
        guard try !lives(asset.contentId).isEmpty else { return }
        try data.write(to: bodies.appendingPathComponent(hash), options: .atomic)
        if let peer { try queueAck(peer, hash) }
    }

    func queueAck(_ peer: String, _ hash: String) throws {
        try db.run("INSERT OR IGNORE INTO pendingAck VALUES(?,?)", [peer, hash])
    }

    public func acknowledgements(_ peer: String) throws -> [String] {
        try db.rows("SELECT hash FROM pendingAck WHERE peer=? LIMIT 64", [peer]).map { $0[0] }
    }

    public func acknowledged(_ peer: String, _ hash: String) throws {
        try db.run("DELETE FROM pendingAck WHERE peer=? AND hash=?", [peer, hash])
    }
}

public struct ExchangePage: Sendable {
    public let cursors: [String:Int]
    public let changes, missing: [Change]

    public init(_ bytes: Data) throws {
        let obj = try Wire.object(bytes, fields: ["cursors", "changes", "missing"])
        guard let changes = obj["changes"] as? [Any], changes.count <= 64,
              let missing = obj["missing"] as? [Any], missing.count <= 64,
              let positions = obj["cursors"] as? [String:Any] else { throw ClipError.invalidEvent }
        cursors = try JSONDecoder().decode([String:Int].self, from: JSONSerialization.data(withJSONObject: positions))
        guard cursors.count <= 256, cursors.allSatisfy({ $0.key.isHex(32) && (0...Change.maxInteger).contains($0.value) })
        else { throw ClipError.invalidEvent }
        self.changes = try changes.map(Wire.event)
        self.missing = try missing.map(Wire.event)
        guard self.missing.allSatisfy({ $0.kind == .upsert }) else { throw ClipError.invalidEvent }
    }
}
