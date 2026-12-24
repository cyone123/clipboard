import Foundation

/// Keep the original URLs (including their provider grants) until an offer succeeds.
public struct SharedDocuments: Sendable {
    public private(set) var urls: [URL] = []

    public init() {}

    public mutating func add(_ url: URL) {
        guard url.isFileURL else { return }
        if let index = urls.firstIndex(of: url) {
            urls[index] = url
        } else {
            urls.append(url)
        }
    }

    public mutating func remove(_ sent: [URL]) {
        let finished = Set(sent)
        urls.removeAll { finished.contains($0) }
    }

    // A sender may hand iOS a copy instead of granting access to the original.
    public static func isInboxCopy(_ url: URL, documents: URL, temporary: URL) -> Bool {
        guard url.isFileURL else { return false }
        let path = url.standardizedFileURL.resolvingSymlinksInPath()
        let parent = path.deletingLastPathComponent()
        let inbox = documents.appendingPathComponent("Inbox").resolvingSymlinksInPath()
        if parent.path == inbox.path { return true }
        return parent.lastPathComponent.hasSuffix("-Inbox")
            && parent.deletingLastPathComponent().path == temporary.resolvingSymlinksInPath().path
    }
}
