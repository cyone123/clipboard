import Foundation
#if os(Windows)
import WindowsSupport
#else
import CryptoKit
#endif

private var fm: FileManager { FileManager.default }

private func checkPath(_ url: URL) throws {
    #if os(iOS)
    // A document grant permits access to the selection but may deny stat on its container.
    func canonical(_ path: String) -> String {
        path.hasPrefix("/var/") ? "/private" + path : path
    }
    let fresh = URL(fileURLWithPath: url.path)
    guard canonical(fresh.resolvingSymlinksInPath().path) == canonical(fresh.path),
          try fresh.resourceValues(forKeys: [.isSymbolicLinkKey]).isSymbolicLink != true
    else { throw BatchError.path }
    #else
    var current = url
    while current.pathComponents.count > 1 {
        #if canImport(Darwin)
        // The system /var alias is outside the document provider's container.
        if current.path == "/var" { break }
        #endif
        let values = try current.resourceValues(forKeys: [.isSymbolicLinkKey])
        guard values.isSymbolicLink != true else { throw BatchError.path }
        current.deleteLastPathComponent()
    }
    #endif
}

public struct BatchSource: Codable, Sendable {
    public let root: Int
    let components: [String]
    let modified: Date?

    public func openLocation(_ rootURL: URL, item: BatchItem) throws -> URL {
        let url = components.reduce(rootURL) { $0.appendingPathComponent($1) }
        try checkPath(url)
        let v = try URL(fileURLWithPath: url.path).resourceValues(forKeys: [.fileSizeKey,.contentModificationDateKey,.isRegularFileKey])
        guard v.isRegularFile == true, item.size == v.fileSize, modified == v.contentModificationDate
        else { throw BatchError.changed }
        return url
    }
}

public struct BatchSelection: Codable, Sendable {
    public let items: [BatchItem]
    public let sources: [String:BatchSource]

    public static func scan(_ urls: [URL]) throws -> Self {
        var items = [BatchItem](), sources = [String:BatchSource]()
        var roots = Set<String>()
        func visit(_ url: URL, root: Int, components: [String], path: String) throws {
            try Task.checkCancellation()
            guard items.count < 10000, components.count < 32 else { throw BatchError.budget }
            let info = try url.resourceValues(forKeys: [.isSymbolicLinkKey,.isDirectoryKey,.isRegularFileKey,
                                                        .fileSizeKey,.contentModificationDateKey])
            guard info.isSymbolicLink != true, info.isDirectory == true || info.isRegularFile == true
            else { throw BatchError.path }
            let folder = info.isDirectory == true
            let item = BatchItem(path: path, directory: folder, size: folder ? nil : info.fileSize)
            try item.validate()
            items.append(item)
            if folder {
                let children = try fm.contentsOfDirectory(at: url, includingPropertiesForKeys: nil)
                guard children.count <= 10000-items.count else { throw BatchError.budget }
                for child in children.sorted(by: { $0.lastPathComponent < $1.lastPathComponent }) {
                    let name = child.lastPathComponent
                    try visit(child, root: root, components: components + [name],
                              path: path + "/" + name.precomposedStringWithCanonicalMapping)
                }
            } else {
                sources[item.id] = BatchSource(root: root, components: components, modified: info.contentModificationDate)
            }
        }
        for (index,url) in urls.enumerated() {
            try checkPath(url)
            let name = unique(url.lastPathComponent.precomposedStringWithCanonicalMapping, used: &roots)
            try visit(url, root: index, components: [], path: name)
        }
        return Self(items: items, sources: sources)
    }

    public func retry(_ failed: Set<String>, roots: [URL]) throws -> Self {
        let selected = try Manifest(items).retryItems(failed)
        var updated = [String:BatchSource]()
        let entries = try selected.map { item -> BatchItem in
            if item.directory { return item }
            guard let source = sources[item.id], roots.indices.contains(source.root) else { throw BatchError.changed }
            let url = source.components.reduce(roots[source.root]) { $0.appendingPathComponent($1) }
            try checkPath(url)
            let v = try URL(fileURLWithPath: url.path).resourceValues(forKeys: [.isRegularFileKey,.fileSizeKey,.contentModificationDateKey])
            guard v.isRegularFile == true else { throw BatchError.changed }
            updated[item.id] = BatchSource(root: source.root, components: source.components, modified: v.contentModificationDate)
            return BatchItem(path: item.path, directory: false, size: v.fileSize, id: item.id)
        }
        return Self(items: entries, sources: updated)
    }
}

private func unique(_ original: String, used: inout Set<String>) -> String {
    var name = original
    let path = original as NSString
    let ext = path.pathExtension.isEmpty ? "" : "." + path.pathExtension
    var suffix = 1
    while !used.insert(name.lowercased()).inserted {
        name = path.deletingPathExtension + " (\(suffix))" + ext
        suffix += 1
    }
    return name
}

public struct DirectoryMap: Codable, Sendable {
    let root: String
    var directories: [String:Stamp] = [:]
    struct Stamp: Codable, Sendable { let name, identity: String }
}

private func identity(_ url: URL) throws -> String {
    let attributes = try fm.attributesOfItem(atPath: url.path)
    guard attributes[.type] as? FileAttributeType == .typeDirectory,
          let volume = attributes[.systemNumber], let inode = attributes[.systemFileNumber]
    else { throw BatchError.path }
    return "\(volume):\(inode)"
}

public struct BatchFolder: Sendable {
    private let root: URL
    private let previous: DirectoryMap?
    private var reserved = [String:Set<String>]()
    private var destinations = [String:URL]()
    public private(set) var mapping: DirectoryMap

    public init(_ root: URL, bytes: Int, previous: DirectoryMap? = nil) throws {
        try checkPath(root)
        self.root = root
        let stamp = try identity(root)
        mapping = DirectoryMap(root: stamp)
        self.previous = previous?.root == stamp ? previous : nil
        if let available = try fm.attributesOfFileSystem(forPath: root.path)[.systemFreeSize] as? NSNumber,
           available.int64Value < bytes { throw BatchError.space }
        let first = root.appendingPathComponent(".clip-" + newID())
        let second = root.appendingPathComponent(".clip-" + newID())
        try Data().write(to: first, options: .withoutOverwriting)
        defer { try? fm.removeItem(at: first) }
        try fm.moveItem(at: first, to: second)
        try fm.removeItem(at: second)
    }

    public mutating func prepare(_ item: BatchItem) throws -> URL {
        try item.validate()
        guard let parent = item.parent.isEmpty ? root : destinations[item.parent] else { throw BatchError.path }
        try checkPath(parent)
        let expected = item.parent.isEmpty ? mapping.root : mapping.directories[item.parent]?.identity
        guard try identity(parent) == expected else { throw BatchError.path }
        if reserved[item.parent] == nil {
            let names = try fm.contentsOfDirectory(atPath: parent.path)
            reserved[item.parent] = Set(names.map { $0.lowercased() })
        }
        if item.directory, let old = previous?.directories[item.path] {
            let url = parent.appendingPathComponent(old.name)
            if (try? identity(url)) == old.identity {
                try checkPath(url)
                destinations[item.path] = url
                mapping.directories[item.path] = old
                return url
            }
        }
        let name = unique(item.parts.last!, used: &reserved[item.parent, default: []])
        let url = parent.appendingPathComponent(name, isDirectory: item.directory)
        if item.directory {
            try fm.createDirectory(at: url, withIntermediateDirectories: false)
            try checkPath(url)
            mapping.directories[item.path] = .init(name: name, identity: try identity(url))
            destinations[item.path] = url
        }
        return url
    }
}

public final class BatchSink {
    private let target, temp: URL
    private let parentID: String
    private let handle: FileHandle
    public let limit: Int
    public private(set) var count = 0
    private let size: Int?
    #if os(Windows)
    private let hash = clip_hash_start()
    #else
    private var hash = SHA256()
    #endif

    public init(target: URL, size: Int?) throws {
        let folder = target.deletingLastPathComponent()
        try checkPath(folder)
        parentID = try identity(folder)
        self.target = target
        self.size = size
        limit = size ?? Int.max
        let url = folder.appendingPathComponent(".clip-" + newID() + ".tmp")
        temp = url
        try Data().write(to: url, options: .withoutOverwriting)
        do { handle = try FileHandle(forWritingTo: url) }
        catch { try? fm.removeItem(at: url); throw error }
    }

    public func discard() {
        try? handle.close()
        try? fm.removeItem(at: temp)
    }

    deinit {
        discard()
        #if os(Windows)
        if let hash { clip_hash_free(hash) }
        #endif
    }

    public func append(_ data: Data) throws {
        guard data.count <= limit-count else { throw BatchError.integrity }
        #if os(Windows)
        guard let hash, data.withUnsafeBytes({ clip_hash_add(hash, $0.bindMemory(to: UInt8.self).baseAddress, UInt32(data.count)) }) == 0
        else { throw BatchError.integrity }
        #else
        hash.update(data: data)
        #endif
        try handle.write(contentsOf: data)
        count += data.count
    }

    public func publish(bytes: Int, digest: String) throws {
        try Task.checkCancellation()
        #if os(Windows)
        var output = [UInt8](repeating: 0, count: 32)
        guard let hash, clip_hash_finish(hash, &output) == 0 else { throw BatchError.integrity }
        let actual = Data(output).hex
        #else
        let actual = Data(hash.finalize()).hex
        #endif
        guard count == bytes, size == nil || size == bytes, digest == actual else { throw BatchError.integrity }
        try handle.synchronize()
        try handle.close()
        let folder = target.deletingLastPathComponent()
        try checkPath(temp)
        guard try identity(folder) == parentID else { throw BatchError.path }
        try Task.checkCancellation()
        try fm.moveItem(at: temp, to: target)
    }
}
