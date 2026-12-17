import Foundation

struct DavRecord: Codable, Sendable {
    let event: Change
    let payloadAvailable: Bool
}

struct DavBatch: Codable, Sendable {
    let protocolVersion: Int
    let repositoryId, writerId: String
    let seq: Int
    var records: [DavRecord]

    static func decode(_ data: Data, repo: String, writer: String, seq: Int) throws -> Self {
        guard data.count <= 262144 else { throw ClipError.invalidEvent }
        let obj = try Wire.object(data, fields: ["protocolVersion","repositoryId","writerId","seq","records"])
        guard let records = obj["records"] as? [[String:Any]], (1...64).contains(records.count)
        else { throw ClipError.invalidEvent }
        for record in records {
            guard record.count == 2, let event = record["event"] else { throw ClipError.invalidEvent }
            _ = try Wire.event(event)
        }
        let batch = try JSONDecoder().decode(Self.self, from: data)
        guard batch.protocolVersion == 1, repo.isHex(32), writer.isHex(32), batch.repositoryId == repo,
              batch.writerId == writer, batch.seq == seq, (1...Change.maxInteger).contains(seq)
        else { throw ClipError.invalidEvent }
        return batch
    }

    static func path(_ writer: String, _ seq: Int) -> String {
        "streams/\(writer)/batches/\((seq-1)/256)/\(seq).json"
    }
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

    func merge(_ batch: DavBatch) throws {
        let key = "read:" + batch.writerId
        try db.transaction {
            guard try position(batch.repositoryId, key) == batch.seq - 1 else { throw ClipError.conflict }
            for record in batch.records { try apply(record.event, local: false) }
            _ = try cursors()
            try set(batch.repositoryId, key, String(batch.seq))
        }
        for record in batch.records where record.event.kind == .delete { try purge(record.event.contentId) }
    }

    // Persist exactly the bytes that will become immutable, including availability at freeze time.
    func freeze(_ repo: String, published: Int) throws -> Data? {
        if let pending = try value(repo, "pending") { return Data(pending.utf8) }
        let offset = try position(repo, "position")
        let entries = try db.rows("SELECT rowid,json FROM events WHERE rowid>? ORDER BY rowid LIMIT 64", [String(offset)])
        guard !entries.isEmpty else { return nil }
        guard published < Change.maxInteger else { throw ClipError.conflict }
        var batch = DavBatch(protocolVersion: 1, repositoryId: repo, writerId: deviceID,
                             seq: published + 1, records: [])
        let encoder = JSONEncoder()
        var size = try encoder.encode(batch).count
        var end = ""
        for row in entries {
            let event = try JSONDecoder().decode(Change.self, from: Data(row[1].utf8))
            let available = event.payloadHash.map { hasBody($0) } ?? false
            let record = DavRecord(event: event, payloadAvailable: available)
            size += try encoder.encode(record).count + 1
            if size > 262144 { break }
            batch.records.append(record)
            end = row[0]
        }
        guard !end.isEmpty else { throw ClipError.invalidEvent }
        let bytes = try encoder.encode(batch)
        try db.transaction {
            try set(repo, "pending", String(decoding: bytes, as: UTF8.self))
            try set(repo, "end", end)
        }
        return bytes
    }

    func commitHead(_ repo: String, seq: Int) throws {
        try db.transaction {
            guard let end = try value(repo, "end"), try position(repo, "published") == seq - 1
            else { throw ClipError.conflict }
            try set(repo, "position", end)
            try set(repo, "published", String(seq))
            try db.run("DELETE FROM dav WHERE repo=? AND key IN ('end','pending')", [repo])
        }
    }
}
