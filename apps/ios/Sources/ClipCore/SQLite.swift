import Foundation
#if os(Windows)
import WindowsSupport
#else
import SQLite3
#endif

final class SQLite {
    private var handle: OpaquePointer?

    init(_ file: URL) throws {
        guard sqlite3_open(file.path, &handle) == SQLITE_OK else { throw ClipError.storage }
        let version = try rows("PRAGMA user_version")[0][0]
        guard ["0", "1", "2", "3", "4", "5"].contains(version) else { throw ClipError.storage }
        if version == "0" {
            try transaction {
                try run("CREATE TABLE device(id TEXT PRIMARY KEY, counter INTEGER NOT NULL)")
                try run("INSERT INTO device VALUES(?,0)", [newID()])
                try run("""
                    CREATE TABLE events(op TEXT PRIMARY KEY, origin TEXT, seq INTEGER, json TEXT NOT NULL,
                                        UNIQUE(origin,seq))
                    """)
                try run("""
                    CREATE TABLE lives(content TEXT, life TEXT, asset TEXT, removed INTEGER DEFAULT 0,
                        copied INTEGER DEFAULT 0, favorite INTEGER DEFAULT 0, clock INTEGER DEFAULT 0,
                        origin TEXT DEFAULT '', PRIMARY KEY(content, life))
                    """)
                try run("PRAGMA user_version=1")
            }
        }
        if version == "0" || version == "1" {
            try transaction {
                try run("CREATE TABLE cursors(origin TEXT PRIMARY KEY, seq INTEGER NOT NULL)")
                try run("CREATE TABLE pendingAck(peer TEXT, hash TEXT, PRIMARY KEY(peer,hash))")
                try run("""
                    INSERT INTO cursors
                    SELECT origin, sum(CASE WHEN seq=position THEN 1 ELSE 0 END)
                    FROM (SELECT origin,seq,row_number() OVER(PARTITION BY origin ORDER BY seq) AS position FROM events)
                    GROUP BY origin
                    """)
                try run("PRAGMA user_version=2")
            }
        }
        if ["0","1","2"].contains(version) {
            try transaction {
                try run("CREATE TABLE dav(repo TEXT, key TEXT, value TEXT NOT NULL, PRIMARY KEY(repo,key))")
                try run("PRAGMA user_version=3")
            }
        }
        if ["0","1","2","3"].contains(version) {
            try transaction {
                try run("CREATE TABLE receipts(peer TEXT, id TEXT, PRIMARY KEY(peer,id))")
                try run("PRAGMA user_version=4")
            }
        }
        if version != "5" {
            try transaction {
                try run("""
                    CREATE TABLE batches(peer TEXT, id TEXT, status TEXT, sources TEXT, folders TEXT,
                                          PRIMARY KEY(peer,id))
                    """)
                try run("""
                    CREATE TABLE batchReceipts(peer TEXT, id TEXT, entry TEXT, body TEXT, PRIMARY KEY(peer,id,entry))
                    """)
                try run("PRAGMA user_version=5")
            }
        }
    }

    deinit { sqlite3_close(handle) }

    func transaction<T>(_ body: () throws -> T) throws -> T {
        try run("BEGIN IMMEDIATE")
        do {
            let result = try body()
            try run("COMMIT")
            return result
        } catch {
            try? run("ROLLBACK")
            throw error
        }
    }

    func run(_ sql: String, _ values: [String?] = []) throws {
        _ = try rows(sql, values)
    }

    func rows(_ sql: String, _ values: [String?] = []) throws -> [[String]] {
        var statement: OpaquePointer?
        guard sqlite3_prepare_v2(handle, sql, -1, &statement, nil) == SQLITE_OK else { throw ClipError.storage }
        defer { sqlite3_finalize(statement) }
        for (index, value) in values.enumerated() {
            let transient = unsafeBitCast(-1, to: sqlite3_destructor_type.self)
            guard sqlite3_bind_text(statement, Int32(index + 1), value, -1, transient) == SQLITE_OK
            else { throw ClipError.storage }
        }
        var result = [[String]]()
        while true {
            switch sqlite3_step(statement) {
            case SQLITE_DONE: return result
            case SQLITE_ROW:
                result.append((0..<sqlite3_column_count(statement)).map {
                    String(cString: sqlite3_column_text(statement, $0))
                })
            default: throw ClipError.storage
            }
        }
    }
}
