import Foundation

public enum BatchError: LocalizedError {
    case manifest, path, budget, changed, space, integrity, interrupted
    public var errorDescription: String? {
        switch self {
        case .manifest: "清单或任务身份校验失败。"
        case .path: "名称、路径或文件类型不受支持，请检查符号链接和目录权限。"
        case .budget: "清单超出协议限制，请减少选择数量或目录层级。"
        case .changed: "来源已变化或授权失效，请重新选择或确认重试。"
        case .space: "可用空间不足，请改选保存目录。"
        case .integrity: "文件长度或 SHA-256 不匹配，未保存。"
        case .interrupted: "传输中断，请重新确认失败项。"
        }
    }
}

public struct BatchItem: Codable, Sendable, Identifiable, Equatable {
    public let id, kind, path: String
    public let size: Int?
    public var directory: Bool { kind == "directory" }
    public var parts: [String] { path.components(separatedBy: "/") }
    public var parent: String { parts.dropLast().joined(separator: "/") }

    public init(path: String, directory: Bool, size: Int?, id: String? = nil) {
        self.id = id ?? newID()
        self.path = path
        self.kind = directory ? "directory" : "file"
        self.size = size
    }

    private enum Key: String, CodingKey, CaseIterable { case id, kind, path, size }
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: Key.self)
        id = try c.decode(String.self, forKey: .id)
        kind = try c.decode(String.self, forKey: .kind)
        path = try c.decode(String.self, forKey: .path)
        size = try c.decode(Int?.self, forKey: .size)
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: Key.self)
        try c.encode(id, forKey: .id)
        try c.encode(kind, forKey: .kind)
        try c.encode(path, forKey: .path)
        try c.encode(size, forKey: .size)
    }

    func validate() throws {
        guard id.isHex(32), kind == "file" || directory, !directory || size == nil, (size ?? 0) >= 0,
              path.utf16.count <= 4096, path.utf8.elementsEqual(path.precomposedStringWithCanonicalMapping.utf8),
              parts.count <= 32, parts.allSatisfy({ part in
                  (1...255).contains(part.utf16.count) && part != "." && part != ".."
                  && !part.unicodeScalars.contains { $0.properties.generalCategory == .control || $0 == "\\" || $0 == ":" }
              }) else { throw BatchError.path }
    }
}

public struct BatchSummary: Codable, Sendable, Equatable, Identifiable {
    public let id, digest: String
    public let count, files, directories, knownBytes, unknownFiles: Int
    public let roots: [String]
    public let retryOf: String?
    public var pageCount: Int { (count + 127) / 128 }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(id, forKey: .id)
        try c.encode(digest, forKey: .digest)
        try c.encode(count, forKey: .count)
        try c.encode(files, forKey: .files)
        try c.encode(directories, forKey: .directories)
        try c.encode(knownBytes, forKey: .knownBytes)
        try c.encode(unknownFiles, forKey: .unknownFiles)
        try c.encode(roots, forKey: .roots)
        // The receiver compares all nine fields, including null on a first offer.
        try c.encode(retryOf, forKey: .retryOf)
    }

    public func validate() throws {
        guard id.isHex(32), digest.isHex(64), retryOf?.isHex(32) ?? true, retryOf != id,
              (1...10000).contains(count), (0...count).contains(files), directories == count-files,
              knownBytes >= 0, (0...files).contains(unknownFiles), (1...16).contains(roots.count)
        else { throw BatchError.manifest }
        for root in roots {
            guard !root.contains("/") else { throw BatchError.path }
            try BatchItem(path: root, directory: true, size: nil, id: id).validate()
        }
    }
}

public struct BatchPage: Codable, Sendable {
    let id, digest: String
    let index: Int
    let items: [BatchItem]

    public static func decode(_ data: Data) throws -> Self {
        guard data.count <= 262144 else { throw BatchError.budget }
        let object = try Wire.object(data, fields: ["id","digest","index","items"])
        guard let rows = object["items"] as? [[String:Any]], (1...128).contains(rows.count),
              rows.allSatisfy({ Set($0.keys) == ["id","kind","path","size"] }) else { throw BatchError.manifest }
        return try JSONDecoder().decode(Self.self, from: data)
    }
}

public struct Manifest: Sendable {
    public let summary: BatchSummary
    public let items: [BatchItem]
    public let pages: [BatchPage]

    public init(_ items: [BatchItem], retryOf: String? = nil, id: String? = nil) throws {
        guard (1...10000).contains(items.count) else { throw BatchError.budget }
        var ids = Set<String>(), paths = [String:Bool]()
        var total = 0, canonical = Data()
        for item in items {
            try item.validate()
            guard ids.insert(item.id).inserted, paths.updateValue(item.directory, forKey: item.path) == nil,
                  (item.size ?? 0) <= Int.max-total else { throw BatchError.manifest }
            total += item.size ?? 0
            let path = Data(item.path.utf8).base64EncodedString()
            let line = "\(item.id)\t\(item.kind)\t\(path)\t\(item.size.map(String.init) ?? "?")\n"
            canonical.append(contentsOf: line.utf8)
            guard canonical.count <= 8 * 1048576 else { throw BatchError.budget }
        }
        for item in items where !item.parent.isEmpty {
            guard paths[item.parent] == true else { throw BatchError.path }
        }
        let files = items.filter { !$0.directory }
        let summary = BatchSummary(id: id ?? newID(), digest: canonical.digest.hex, count: items.count,
            files: files.count, directories: items.count-files.count, knownBytes: total,
            unknownFiles: files.filter { $0.size == nil }.count,
            roots: items.lazy.filter { !$0.path.contains("/") }.prefix(16).map(\.path), retryOf: retryOf)
        try summary.validate()
        self.items = items
        self.summary = summary
        pages = try (0..<summary.pageCount).map { index in
            let page = BatchPage(id: summary.id, digest: summary.digest, index: index,
                                 items: Array(items.dropFirst(index*128).prefix(128)))
            guard try JSONEncoder().encode(page).count <= 262144 else { throw BatchError.budget }
            return page
        }
    }

    public init(summary: BatchSummary, pages: [BatchPage]) throws {
        try summary.validate()
        guard pages.count == summary.pageCount else { throw BatchError.manifest }
        for (i, page) in pages.enumerated() {
            guard page.index == i, page.id == summary.id, page.digest == summary.digest,
                  page.items.count == min(128, summary.count - i*128) else { throw BatchError.manifest }
        }
        try self.init(pages.flatMap(\.items), retryOf: summary.retryOf, id: summary.id)
        guard self.summary == summary else { throw BatchError.manifest }
    }

    public func retryItems(_ failed: Set<String>) -> [BatchItem] {
        var needed = Set<String>()
        for item in items where failed.contains(item.id) {
            var parts = item.parts
            while !parts.isEmpty {
                needed.insert(parts.joined(separator: "/"))
                parts.removeLast()
            }
        }
        return items.filter { needed.contains($0.path) }
    }
}
