import Foundation

struct DavPayload: Codable, Sendable {
    enum Kind: String, Codable { case inline, blob, missing, none }
    let kind: Kind
    var text: String?
}

struct DavRecord: Codable, Sendable {
    let event: Change
    var payloadAvailable: Bool?
    var payload: DavPayload?

    func validate(version: Int, raw: [String:Any]) throws {
        guard raw.count == 2, let original = raw["event"], try Wire.event(original) == event
        else { throw ClipError.invalidEvent }
        if version == 1 {
            guard let payloadAvailable, !payloadAvailable || event.kind == .upsert else { throw ClipError.invalidEvent }
            return
        }
        guard let payload, let fields = raw["payload"] as? [String:Any],
              fields.count == (payload.kind == .inline ? 2 : 1),
              (event.kind == .upsert) == (payload.kind != .none) else { throw ClipError.invalidEvent }
        if payload.kind == .inline {
            guard event.mime == "text/plain", let text = payload.text,
                  text.utf8.count == event.byteSize, Data(text.utf8).digest.hex == event.payloadHash
            else { throw ClipError.invalidPayload }
        }
    }
}

struct DavBatch: Codable, Sendable {
    let protocolVersion: Int
    let repositoryId, writerId: String
    let seq: Int
    var records: [DavRecord]

    static func decode(_ data: Data, repo: String, writer: String, seq: Int, version: Int = 1) throws -> Self {
        guard data.count <= 262144 else { throw ClipError.invalidEvent }
        let obj = try davObject(data, ["protocolVersion","repositoryId","writerId","seq","records"])
        guard let records = obj["records"] as? [[String:Any]], (1...64).contains(records.count)
        else { throw ClipError.invalidEvent }
        let batch = try JSONDecoder().decode(Self.self, from: data)
        guard batch.protocolVersion == version, repo.isHex(32), writer.isHex(32), batch.repositoryId == repo,
              batch.writerId == writer, batch.seq == seq, (1...Change.maxInteger).contains(seq)
        else { throw ClipError.invalidEvent }
        for (record, raw) in zip(batch.records, records) { try record.validate(version: version, raw: raw) }
        return batch
    }

    static func path(_ writer: String, _ seq: Int) -> String {
        "streams/\(writer)/batches/\((seq-1)/256)/\(seq).json"
    }
}

func davObject(_ data: Data, _ fields: Set<String>) throws -> [String:Any] {
    guard !data.starts(with: [0xef,0xbb,0xbf]), !data.contains(0), String(data: data, encoding: .utf8) != nil
    else { throw ClipError.invalidEvent }
    return try Wire.object(data, fields: fields)
}

struct DavHead: Codable {
    let protocolVersion: Int
    let repositoryId, writerId: String
    let seq: Int
}

extension History {
    func value(_ repo: String, _ key: String) throws -> String? {
        try db.rows("SELECT value FROM dav WHERE repo=? AND key=?", [repo,key]).first?.first
    }

    func position(_ repo: String, _ key: String) throws -> Int {
        guard let result = Int(try value(repo,key) ?? "0") else { throw ClipError.storage }
        return result
    }

    func set(_ repo: String, _ key: String, _ value: String) throws {
        try db.run("INSERT OR REPLACE INTO dav VALUES(?,?,?)", [repo,key,value])
    }

    func clear(_ repo: String, _ key: String) throws {
        try db.run("DELETE FROM dav WHERE repo=? AND key=?", [repo,key])
    }

    func knownWriters(_ scope: String) throws -> Set<String> {
        Set(try db.rows("SELECT key FROM dav WHERE repo=? AND key LIKE 'read:%'", [scope]).map { String($0[0].dropFirst(5)) })
    }

    // Stage inline bytes with the cursor. A crash before file installation is replayable.
    func merge(_ batch: DavBatch, scope: String) throws {
        let key = "read:" + batch.writerId
        try db.transaction {
            guard try position(scope, key) == batch.seq - 1 else { throw ClipError.conflict }
            for record in batch.records {
                try apply(record.event, local: false)
                if let hash = record.event.payloadHash, let text = record.payload?.text {
                    try set(scope, "inline:" + hash, Data(text.utf8).base64EncodedString())
                }
            }
            _ = try cursors()
            try set(scope, key, String(batch.seq))
        }
        try drainInline(scope)
        for record in batch.records where record.event.kind == .delete { try purge(record.event.contentId) }
    }

    func drainInline(_ scope: String) throws {
        for row in try db.rows("SELECT key,value FROM dav WHERE repo=? AND key LIKE 'inline:%'", [scope]) {
            let hash = String(row[0].dropFirst(7))
            if try !lives("text:" + hash).isEmpty {
                guard let bytes = Data(base64Encoded: row[1]), bytes.digest.hex == hash else { throw ClipError.storage }
                try bytes.write(to: bodies.appendingPathComponent(hash), options: .atomic)
            }
            try clear(scope, row[0])
        }
    }

    func original(_ event: Change) -> Data? {
        guard event.byteSize <= Change.imageLimit, let bytes = try? read(event) else { return nil }
        if event.mime == "text/plain" {
            guard String(data: bytes, encoding: .utf8) != nil else { return nil }
        } else {
            #if canImport(ImageIO)
            guard let image = try? Picture.importing(bytes), !image.normalized, image.mime == event.mime,
                  image.width == event.width, image.height == event.height else { return nil }
            #else
            return nil
            #endif
        }
        return bytes
    }

    private func record(_ event: Change, version: Int) -> DavRecord {
        if version == 1 { return DavRecord(event: event, payloadAvailable: event.payloadHash.map(hasBody) ?? false) }
        var payload = DavPayload(kind: .none)
        if event.kind == .upsert {
            if let bytes = original(event) {
                payload = event.mime == "text/plain" && bytes.count <= 262144
                    ? DavPayload(kind: .inline, text: String(decoding: bytes, as: UTF8.self))
                    : DavPayload(kind: .blob)
            } else { payload = DavPayload(kind: .missing) }
        }
        return DavRecord(event: event, payload: payload)
    }

    func freeze(_ scope: String, repo: String, version: Int, published: Int) throws -> Data? {
        if let pending = try value(scope, "pending") {
            let bytes = Data(pending.utf8)
            if version == 2, try value(scope, "digest") != bytes.digest.hex { throw ClipError.storage }
            return bytes
        }
        let offset = try position(scope, "position")
        let entries = try db.rows("SELECT rowid,json FROM events WHERE rowid>? ORDER BY rowid LIMIT 64", [String(offset)])
        guard !entries.isEmpty else { return nil }
        guard published < Change.maxInteger else { throw ClipError.conflict }
        var batch = DavBatch(protocolVersion: version, repositoryId: repo, writerId: deviceID,
                             seq: published + 1, records: [])
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.sortedKeys, .withoutEscapingSlashes]
        var size = try encoder.encode(batch).count
        var end = ""
        for row in entries {
            let event = try Change.decode(Data(row[1].utf8))
            var next = record(event, version: version)
            var length = try encoder.encode(next).count + (batch.records.isEmpty ? 0 : 1)
            if size + length > 262144 && batch.records.isEmpty && next.payload?.kind == .inline {
                next.payload = DavPayload(kind: .blob)
                length = try encoder.encode(next).count
            }
            if size + length > 262144 { break }
            size += length
            batch.records.append(next)
            end = row[0]
        }
        let bytes = try encoder.encode(batch)
        guard !end.isEmpty, bytes.count == size else { throw ClipError.invalidEvent }
        let head = DavHead(protocolVersion: version, repositoryId: repo, writerId: deviceID, seq: batch.seq)
        try db.transaction {
            try set(scope, "pending", String(decoding: bytes, as: UTF8.self))
            try set(scope, "digest", bytes.digest.hex)
            try set(scope, "head", String(decoding: encoder.encode(head), as: UTF8.self))
            try set(scope, "end", end)
            for record in batch.records where record.payload?.kind == .blob {
                if let hash = record.event.payloadHash { try set(scope, "pin:" + hash, record.event.contentId) }
            }
        }
        return bytes
    }

    func commitHead(_ scope: String, batch: DavBatch) throws {
        try db.transaction {
            guard let end = try value(scope, "end"), try position(scope, "published") == batch.seq - 1
            else { throw ClipError.conflict }
            try set(scope, "position", end)
            try set(scope, "published", String(batch.seq))
            for record in batch.records {
                guard let hash = record.event.payloadHash else { continue }
                if record.payload?.kind == .missing { try set(scope, "missing:" + hash, "1") }
                try clear(scope, "pin:" + hash)
            }
            try db.run("DELETE FROM dav WHERE repo=? AND key IN ('end','pending','digest','head')", [scope])
        }
        for record in batch.records where record.payload?.kind == .blob { try purge(record.event.contentId) }
    }
}
