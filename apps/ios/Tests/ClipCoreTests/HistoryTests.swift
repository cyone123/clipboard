import Foundation
import Testing
@testable import ClipCore

private func directory() -> URL {
    FileManager.default.temporaryDirectory.appendingPathComponent(newID(), isDirectory: true)
}

@Test func sharedVectors() throws {
    var root = URL(fileURLWithPath: #filePath)
    for _ in 0..<5 { root.deleteLastPathComponent() }
    let bytes = try Data(contentsOf: root.appendingPathComponent("protocol/fixtures/changes.v1.json"))
    let fixtures = try #require(JSONSerialization.jsonObject(with: bytes) as? [[String: Any]])
    #expect(fixtures.count >= 15)
    for fixture in fixtures {
        let raw = try JSONSerialization.data(withJSONObject: fixture["change"]!)
        let result = try? Change.decode(raw)
        #expect((result != nil) == (fixture["valid"] as? Bool), "\(fixture["name"]!)")
        if let result {
            #expect(try Change.decode(JSONEncoder().encode(result)) == result)
            for prefix in [#""kind":"upsert","#, #""extra":true,"#] {
                let duplicate = Data(("{"+prefix).utf8) + raw.dropFirst()
                #expect(throws: (any Error).self) { try Change.decode(duplicate) }
            }
        }
    }
}

@Test func batchHistoryActions() async throws {
    let root = directory()
    defer { try? FileManager.default.removeItem(at: root) }
    let store = try History(directory: root)
    for text in ["batch one", "batch two", "other"] { try await store.paste(text: text) }
    let selected = try await store.items(search: "batch")
    #expect(selected.count == 2)
    try await store.setFavorite(true, for: selected)
    #expect(try await store.items(favoritesOnly: true).count == 2)
    let other = try #require(try await store.items(search: "other").first)
    try await store.setFavorite(true, for: other)
    try await store.setFavorite(false, for: selected)
    let favorites = try await store.items(favoritesOnly: true)
    #expect(favorites.map(\.id) == [other.id])
    #expect(try await store.items().count == 3)
    try await store.delete(selected)
    let reopened = try History(directory: root)
    #expect(try await reopened.items().map { $0.preview } == ["other"])
}

@Test func delayedDeletePreservesNewCopies() async throws {
    let root = directory()
    defer { try? FileManager.default.removeItem(at: root) }
    let store = try History(directory: root)
    for text in ["recopied", "recreated", "removed"] { try await store.paste(text: text) }
    let pending = try await store.items()
    let recreated = try #require(pending.first { $0.preview == "recreated" })
    try await store.delete(recreated)
    try await store.paste(text: "recreated")
    try await Task.sleep(for: .milliseconds(10))
    try await store.paste(text: "recopied")
    try await store.delete(pending)
    let remaining = try await store.items()
    #expect(Set(remaining.compactMap { $0.preview }) == ["recopied", "recreated"])
}

@Test func offlineHistory() async throws {
    let root = directory()
    defer { try? FileManager.default.removeItem(at: root) }
    let original = "A\u{0} e\u{301} 中文\r\n"
    var device = ""
    do {
        let store = try History(directory: root)
        device = store.deviceID
        try await store.paste(text: original)
        let first = try #require(try await store.items().first)
        try await store.setFavorite(true, for: first)
        try await store.paste(text: original)
        try await store.paste(text: original.precomposedStringWithCanonicalMapping)
        #expect(try await store.items().count == 2)
        #expect(try await store.items(search: "中文").count == 2)
        #expect(try await store.items(search: "missing").isEmpty)
    }
    let reopened = try History(directory: root)
    #expect(reopened.deviceID == device)
    let item = try #require(try await reopened.items(favoritesOnly: true).first)
    #expect(try await reopened.body(for: item) == Data(original.utf8))
    try await reopened.delete(item)
    #expect(try await reopened.items(favoritesOnly: true).isEmpty)
    try await reopened.paste(text: original)
    let events = try await reopened.events()
    #expect(events.map(\.kind) == [.upsert, .favorite, .touch, .upsert, .delete, .upsert])
    #expect(events[0].lifecycles != events[5].lifecycles)
    #expect(events.map(\.seq) == Array(1...6))
}

@Test func imageAndLimits() async throws {
    let root = directory()
    defer { try? FileManager.default.removeItem(at: root) }
    let data = Data(base64Encoded: "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=")!
    let store = try History(directory: root)
    try await store.paste(picture: Picture(data: data, mime: "image/png", width: 1, height: 1, normalized: false))
    let other = try History(directory: root)
    let item = try #require(try await other.items().first)
    #expect(try await other.body(for: item) == data)
    #expect(item.asset.representation == "original")
    await #expect(throws: ClipError.invalidPayload) { try await store.paste(text: "") }
    await #expect(throws: ClipError.invalidPayload) { try await store.paste(text: String(repeating: "中", count: 350000)) }
    await #expect(throws: ClipError.invalidEvent) {
        try await store.paste(picture: Picture(data: Data([0]), mime: "image/png", width: 10000, height: 4001, normalized: false))
    }
    #expect(try await store.events().count == 1)
}

@Test func mergeAndReplay() async throws {
    let root = directory()
    defer { try? FileManager.default.removeItem(at: root) }
    let a = try History(directory: root.appendingPathComponent("a"))
    let b = try History(directory: root.appendingPathComponent("b"))
    let c = try History(directory: root.appendingPathComponent("c"))
    try await a.paste(text: "A")
    try await b.paste(text: "A")
    let item = try #require(try await a.items().first)
    try await a.setFavorite(true, for: item)
    try await b.setFavorite(false, for: item)
    let left = try await a.events(), right = try await b.events()
    try await c.receive(left + right + left)
    let merged = try #require(try await c.items().first)
    #expect(!merged.available)
    #expect(merged.favorite == (a.deviceID > b.deviceID))
    #expect(try await c.events().count == 4)
    try await a.delete(item)
    let deleted = try #require(try await a.events().last)
    try await c.receive([deleted] + left)
    #expect(try await c.items().first?.asset == right[0])
    try await c.delete(merged)
    try await c.receive(right)
    #expect(try await c.items().isEmpty)
    let d = try History(directory: root.appendingPathComponent("d"))
    try await d.receive([deleted] + left.reversed())
    #expect(try await d.items().isEmpty)
    let raw = String(decoding: try JSONEncoder().encode(left[0]), as: UTF8.self)
    let collision = try Change.decode(Data(raw.replacingOccurrences(of: left[0].opId, with: newID()).utf8))
    await #expect(throws: ClipError.conflict) { try await d.receive(right + [collision]) }
    #expect(try await d.events().count == 3)
}

@Test func splitLargeDeletes() async throws {
    let root = directory()
    defer { try? FileManager.default.removeItem(at: root) }
    let store = try History(directory: root)
    try await store.paste(text: "A")
    let seed = try #require(try await store.events().first)
    let origin = newID()
    let concurrent = (1...256).map { i in
        Change(protocolVersion: 1, opId: newID(), originDeviceId: origin, seq: i, logicalCounter: i,
               kind: .upsert, contentId: seed.contentId, lifecycles: [newID()], copiedAt: i,
               favorite: false, payloadHash: seed.payloadHash, byteSize: 1, mime: "text/plain",
               width: 0, height: 0, representation: nil)
    }
    try await store.receive(concurrent)
    let item = try #require(try await store.items().first)
    try await store.delete(item)
    let deletes = try await store.events().suffix(2)
    #expect(deletes.allSatisfy { $0.kind == .delete })
    #expect(deletes.map { $0.lifecycles.count } == [256, 1])
    #expect(deletes.last?.logicalCounter == 258)
    try await store.receive(concurrent)
    #expect(try await store.items().isEmpty)
}

@Test func fullTextSearchAndCorruption() async throws {
    let root = directory()
    defer { try? FileManager.default.removeItem(at: root) }
    let store = try History(directory: root)
    let text = String(repeating: "a", count: Change.textLimit - 4) + "TAIL"
    try await store.paste(text: text)
    let item = try #require(try await store.items(search: "tail").first)
    #expect(item.preview?.count == 180)
    let hash = try #require(item.asset.payloadHash)
    let file = root.appendingPathComponent("Bodies").appendingPathComponent(hash)
    try Data(repeating: 65, count: Change.textLimit).write(to: file)
    await #expect(throws: ClipError.invalidPayload) { try await store.body(for: item) }
}

#if canImport(ImageIO)
@Test func nativeImageImport() throws {
    let png = Data(base64Encoded: "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=")!
    let picture = try Picture.importing(png)
    #expect(picture.data == png)
    #expect(picture.mime == "image/png")
    #expect(picture.width == 1 && picture.height == 1)
    #expect(throws: ClipError.unsupportedImage) { try Picture.importing(Data([0])) }
}
#endif
