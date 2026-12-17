import Foundation

public struct Invite: Codable, Sendable, Equatable {
    public static let limit = 1 << 30
    public let id, name: String
    public let size: Int?

    public init(name: String, size: Int?) throws {
        id = newID()
        self.name = name
        self.size = size
        try validate()
    }

    public func validate() throws {
        guard id.isHex(32), (1...255).contains(name.utf16.count), ![".",".."].contains(name),
              !name.contains("/"), !name.contains("\\"), !name.trimmingCharacters(in: .whitespaces).isEmpty,
              name.rangeOfCharacter(from: .controlCharacters) == nil,
              (0...Self.limit).contains(size ?? 0) else { throw ClipError.invalidPayload }
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(id, forKey: .id)
        try c.encode(name, forKey: .name)
        try c.encode(size, forKey: .size)
    }
}

// Owned by one transfer. The sink lives in the chosen directory so publication needs no copy.
public final class IncomingFile {
    private let file: Invite
    private let temp: URL
    private let handle: FileHandle
    private var published = false
    public private(set) var count = 0

    public init(_ file: Invite, in folder: URL) throws {
        try file.validate()
        self.file = file
        let probe = folder.appendingPathComponent(".clip-" + newID())
        let temp = folder.appendingPathComponent(".clip-" + newID() + ".tmp")
        self.temp = temp
        try Data().write(to: probe, options: .withoutOverwriting)
        defer { try? FileManager.default.removeItem(at: probe) }
        try FileManager.default.moveItem(at: probe, to: temp)
        do { handle = try FileHandle(forWritingTo: temp) }
        catch { try? FileManager.default.removeItem(at: temp); throw error }
    }

    public func discard() {
        try? handle.close()
        if !published { try? FileManager.default.removeItem(at: temp) }
    }
    deinit { discard() }

    public func append(_ chunk: Data) throws {
        guard chunk.count <= (file.size ?? Invite.limit) - count else { throw ClipError.invalidPayload }
        try handle.write(contentsOf: chunk)
        count += chunk.count
    }

    public func publish() throws -> String {
        guard file.size == nil || file.size == count else { throw ClipError.invalidPayload }
        try handle.synchronize()
        try handle.close()
        let original = temp.deletingLastPathComponent().appendingPathComponent(file.name)
        let suffix = original.pathExtension.isEmpty ? "" : "." + original.pathExtension
        var target = original
        var index = 1
        while FileManager.default.fileExists(atPath: target.path) {
            let name = original.deletingPathExtension().lastPathComponent + " (\(index))" + suffix
            target = temp.deletingLastPathComponent().appendingPathComponent(name)
            index += 1
        }
        try FileManager.default.moveItem(at: temp, to: target)
        published = true
        return target.lastPathComponent
    }
}

extension History {
    public func pendingReceipts(_ peer: String) throws -> [String] {
        try db.rows("SELECT id FROM receipts WHERE peer=?", [peer]).map { $0[0] }
    }

    public func recordReceipt(_ peer: String, _ id: String) throws {
        try db.run("INSERT OR IGNORE INTO receipts VALUES(?,?)", [peer,id])
    }

    public func confirmReceipt(_ peer: String, _ id: String) throws {
        try db.run("DELETE FROM receipts WHERE peer=? AND id=?", [peer,id])
    }
}
