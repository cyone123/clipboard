import Foundation
import Testing
@testable import ClipCore

@Test func transferRules() throws {
    let dir = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    defer { try? FileManager.default.removeItem(at: dir) }
    for bad in ["..", "../x", "a\\b", "a/b", "a\r", "", String(repeating: "x", count: 256)] {
        #expect(throws: (any Error).self) { try Invite(name: bad, size: nil) }
    }
    #expect(throws: (any Error).self) { try Invite(name: "x", size: Invite.limit + 1) }
    let first = try IncomingFile(Invite(name: "test.txt", size: 0), in: dir)
    #expect(try first.publish() == "test.txt")
    let next = try IncomingFile(Invite(name: "test.txt", size: nil), in: dir)
    try next.append(Data("Hello".utf8))
    #expect(try next.publish() == "test (1).txt")
    #expect(try Data(contentsOf: dir.appendingPathComponent("test.txt")).isEmpty)
    #expect(try Data(contentsOf: dir.appendingPathComponent("test (1).txt")) == Data("Hello".utf8))
    let fail = try IncomingFile(Invite(name: "bad", size: 2), in: dir)
    #expect(throws: (any Error).self) { try fail.append(Data([1,2,3])) }
    #expect(throws: (any Error).self) { try fail.publish() }
    fail.discard()
    #expect(try FileManager.default.contentsOfDirectory(atPath: dir.path).count == 2)
}

@Test func durableReceipt() async throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    defer { try? FileManager.default.removeItem(at: root) }
    let store = try History(directory: root)
    let peer = newID(), id = newID()
    try await store.recordReceipt(peer, id)
    try await store.recordReceipt(peer, id)
    let reopened = try History(directory: root)
    #expect(try await reopened.pendingReceipts(peer) == [id])
    #expect(try await reopened.pendingReceipts(newID()).isEmpty)
    try await reopened.confirmReceipt(peer, id)
    #expect(try await store.pendingReceipts(peer).isEmpty)
}
