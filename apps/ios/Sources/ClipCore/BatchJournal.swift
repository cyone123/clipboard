import Foundation

public struct BatchStatus: Codable, Identifiable, Equatable, Sendable {
    public let task: BatchSummary
    public let sender, recipient: String
    public var state: String
    public var id: String { task.id }
    public var terminal: Bool { !["staging","pending","accepted"].contains(state) }

    public func validate(local: String, peer: String) throws {
        try task.validate()
        guard (sender == local && recipient == peer) || (sender == peer && recipient == local),
              ["staging","pending","accepted","saved","partial","failed","cancelled","rejected","expired","interrupted"].contains(state)
        else { throw BatchError.manifest }
    }
}

public struct BatchKey: Codable, Sendable {
    public let id, digest: String
    public let entry: String?
    public let index, bytes: Int
    public let offset: Int?
    public let manualResumes: Int?
    public let hash, error: String?
    public init(_ task: BatchSummary, entry: String? = nil, index: Int = 0,
                bytes: Int = 0, hash: String? = nil, error: String? = nil, offset: Int? = nil, manualResumes: Int? = nil) {
        self.manualResumes = manualResumes
        self.offset = offset
        id = task.id
        digest = task.digest
        self.entry = entry
        self.index = index
        self.bytes = bytes
        self.hash = hash
        self.error = error
    }
}

public struct BatchResult: Decodable, Sendable {
    public let id, state: String
    public let bytes: Int
    public let hash: String?
}

public struct BatchDetails: Decodable, Sendable {
    public let status: BatchStatus
    public let results: [BatchResult]
}

public struct SavedSelection: Codable, Sendable {
    public let selection: BatchSelection
    public let bookmarks: [Data]
    public init(_ selection: BatchSelection, bookmarks: [Data]) {
        self.selection = selection
        self.bookmarks = bookmarks
    }
}

extension History {
    private func json(_ value: some Encodable) throws -> String {
        String(decoding: try JSONEncoder().encode(value), as: UTF8.self)
    }

    public func saveBatch(_ peer: String, _ row: BatchStatus, sources: SavedSelection? = nil) throws {
        try row.validate(local: deviceID, peer: peer)
        try db.transaction {
            try db.run("""
                INSERT INTO batches(peer,id,status) VALUES(?,?,?)
                ON CONFLICT(peer,id) DO UPDATE SET status=excluded.status
                """, [peer,row.id,try json(row)])
            if ["saved","expired","rejected"].contains(row.state) {
                try db.run("UPDATE batches SET sources=NULL WHERE peer=? AND id=?", [peer,row.id])
            } else if let sources {
                try db.run("UPDATE batches SET sources=? WHERE peer=? AND id=?", [try json(sources),peer,row.id])
            }
        }
    }

    public func savedBatches(_ peer: String) throws -> [BatchStatus] {
        try db.rows("SELECT status FROM batches WHERE peer=? ORDER BY rowid DESC LIMIT 256", [peer]).map {
            var row = try JSONDecoder().decode(BatchStatus.self, from: Data($0[0].utf8))
            if row.state == "accepted" || row.state == "staging" || (row.state == "pending" && row.sender == deviceID) {
                row.state = "interrupted"
            }
            return row
        }
    }

    public func savedSelection(_ peer: String, id: String) throws -> SavedSelection {
        guard let row = try db.rows("SELECT sources FROM batches WHERE peer=? AND id=? AND sources IS NOT NULL",
                                    [peer,id]).first else { throw BatchError.changed }
        return try JSONDecoder().decode(SavedSelection.self, from: Data(row[0].utf8))
    }

    public func mapFolders(_ peer: String, id: String, mapping: DirectoryMap) throws {
        try db.run("UPDATE batches SET folders=? WHERE peer=? AND id=?", [try json(mapping),peer,id])
    }

    public func folderMap(_ peer: String, id: String) throws -> DirectoryMap? {
        guard let row = try db.rows("SELECT folders FROM batches WHERE peer=? AND id=? AND folders IS NOT NULL",
                                    [peer,id]).first else { return nil }
        return try JSONDecoder().decode(DirectoryMap.self, from: Data(row[0].utf8))
    }

    public func queueResult(_ peer: String, _ key: BatchKey) throws {
        guard let entry = key.entry else { throw BatchError.manifest }
        try db.run("INSERT OR IGNORE INTO batchReceipts VALUES(?,?,?,?)", [peer,key.id,entry,try json(key)])
    }

    public func resultsToSend(_ peer: String) throws -> [BatchKey] {
        try db.rows("SELECT body FROM batchReceipts WHERE peer=? ORDER BY rowid", [peer]).map {
            try JSONDecoder().decode(BatchKey.self, from: Data($0[0].utf8))
        }
    }

    public func sentResult(_ peer: String, _ key: BatchKey) throws {
        try db.run("DELETE FROM batchReceipts WHERE peer=? AND id=? AND entry=?", [peer,key.id,key.entry])
    }
}
