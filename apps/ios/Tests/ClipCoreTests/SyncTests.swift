import Foundation
import Testing
@testable import ClipCore

@Test func relayGapAndBody() async throws {
    let root = FileManager.default.temporaryDirectory.appendingPathComponent(newID())
    defer { try? FileManager.default.removeItem(at: root) }
    let a = try History(directory: root.appendingPathComponent("a"))
    let b = try History(directory: root)
    try await a.paste(text: "Hello")
    try await a.paste(text: "World")
    let page = try await a.page(after: [:])
    try await b.receive([page[1]])
    #expect(try await b.page(after: [:]).isEmpty)
    try await b.receive(page)
    #expect(try await b.cursors()[a.deviceID] == 2)
    #expect(try await b.page(after: [:]) == page)
    #expect(try await b.missing().count == 2)
    do {
        try await b.install(Data("wrong".utf8), for: page[0])
        Issue.record("bad hash")
    } catch ClipError.invalidPayload {}
    try await b.install(Data("Hello".utf8), for: page[0], peer: a.deviceID)
    let reopened = try History(directory: root)
    #expect(try await reopened.missing() == [page[1]])
    #expect(try await reopened.acknowledgements(a.deviceID) == [page[0].payloadHash!])
    #expect(try await reopened.page(after: [a.deviceID: 2]).isEmpty)
    let item = try #require(try await a.items(search: "World").first)
    try await a.delete(item)
    try await b.receive(a.page(after: b.cursors()))
    #expect(try await b.missing().isEmpty)
}

@Test func envelope() throws {
    let valid = #"{"cursors":{},"changes":[],"missing":[]}"#
    #expect(try ExchangePage(Data(valid.utf8)).changes.isEmpty)
    for extra in [#""changes":[],"#, #""unknown":true,"#] {
        #expect(throws: (any Error).self) {
            try ExchangePage(Data(("{"+extra+valid.dropFirst()).utf8))
        }
    }
}
