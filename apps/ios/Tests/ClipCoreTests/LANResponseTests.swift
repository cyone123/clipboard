import Foundation
import Testing
@testable import ClipCore

@Test func lanFragmentedResponses() throws {
    for body in ["Content-Length: 5\r\n\r\nhello",
                 "Transfer-Encoding: chunked\r\n\r\n2\r\nhe\r\n3\r\nllo\r\n0\r\n\r\n",
                 "Connection: close\r\n\r\nhello"] {
        let wire = Data(("HTTP/1.1 200 OK\r\n" + body).utf8)
        for size in 1...wire.count {
            var response = LANResponse(limit: 5)
            var output = Data()
            for offset in stride(from: 0, to: wire.count, by: size) {
                try response.feed(wire.dropFirst(offset).prefix(size), eof: offset + size >= wire.count) {
                    output.append($0)
                }
            }
            #expect(response.complete && response.status == 200)
            #expect(output == Data("hello".utf8))
        }
    }
}

@Test func lanRejectsInvalidBodies() {
    for body in ["Content-Length: 6\r\n\r\n", "Content-Length: 5\r\n\r\nhell",
                 "Content-Length: 1\r\n\r\nab", "Content-Length: 0\r\nContent-Length: 1\r\n\r\n",
                 "Transfer-Encoding: chunked\r\nContent-Length: 0\r\n\r\n",
                 "Transfer-Encoding: chunked\r\n\r\n6\r\n",
                 "Transfer-Encoding: chunked\r\n\r\n1\r\nx\r\n",
                 "Transfer-Encoding: chunked\r\n\r\n1\r\nx!!0\r\n\r\n",
                 "Connection: close\r\n\r\nlonger", String(repeating: "X", count: 32769)] {
        #expect(throws: ClipError.self) {
            var response = LANResponse(limit: 5)
            try response.feed(Data(("HTTP/1.1 200 OK\r\n" + body).utf8), eof: true) { _ in }
        }
    }
}

@Test func lanStatusAndEmptyBody() throws {
    for code in [200, 204, 302, 403, 404] {
        var response = LANResponse(limit: 0)
        try response.feed(Data("HTTP/1.1 \(code) Status\r\nContent-Length: 0\r\n\r\n".utf8), eof: false) { _ in
            Issue.record("Unexpected response body")
        }
        #expect(response.complete && response.status == code)
    }
}

@Test func lanPersistenceRequiresUnambiguousBoundary() throws {
    for (text, reusable) in [
        ("200 OK\r\nContent-Length: 2\r\n\r\nok", true),
        ("200 OK\r\nConnection: keep-alive\r\nTransfer-Encoding: chunked\r\n\r\n2\r\nok\r\n0\r\n\r\n", true),
        ("200 OK\r\nConnection: upgrade, ClOsE\r\nContent-Length: 0\r\n\r\n", false),
        ("200 OK\r\nConnection: close\r\nConnection: keep-alive\r\nContent-Length: 0\r\n\r\n", false),
        ("404 Error\r\nContent-Length: 2\r\n\r\nxx", false),
        ("204 No Content\r\n\r\n", false)
    ] {
        var response = LANResponse(limit: 32)
        let wire = Data(("HTTP/1.1 " + text).utf8)
        try response.feed(wire.dropLast(), eof: false) { _ in }
        #expect(!response.reusable)
        if !response.complete { try response.feed(wire.suffix(1), eof: false) { _ in } }
        #expect(response.complete)
        #expect(response.reusable == reusable)
        try response.feed(Data(), eof: true) { _ in }
        #expect(!response.reusable)
    }
    var closed = LANResponse(limit: 32)
    try closed.feed(Data("HTTP/1.1 200 OK\r\n\r\nbody".utf8), eof: true) { _ in }
    #expect(closed.complete && !closed.reusable)
}

@Test func lanDedicatedStreams() {
    #expect(LANResponse.poolable(method: "POST", path: "/v1/challenge"))
    #expect(LANResponse.poolable(method: "POST", path: "/file-transfer/v2/list"))
    #expect(!LANResponse.poolable(method: "POST", path: "/file-transfer/v1/list"))
    #expect(!LANResponse.poolable(method: "GET", path: "/file-transfer/v2/download"))
    #expect(!LANResponse.poolable(method: "PUT", path: "/file-transfer/v2/upload"))
}

@Test @MainActor func lanSharesOnlySuccessfulHello() async throws {
    let state = LANVerification()
    var calls = 0
    let check: @MainActor () async throws -> Void = {
        calls += 1
        await Task.yield()
    }
    async let first: Void = state.verify(check)
    async let second: Void = state.verify(check)
    _ = try await (first, second)
    try await state.verify(check)
    #expect(calls == 1)
    state.invalidate()
    do {
        try await state.verify { throw ClipError.pairing }
        Issue.record("failed hello should not validate")
    } catch ClipError.pairing {}
    try await state.verify(check)
    #expect(calls == 2)
    state.invalidate()
    do {
        try await state.verify { state.invalidate() }
        Issue.record("a stale hello must not validate a new network")
    } catch is CancellationError {}
    try await state.verify(check)
    #expect(calls == 3)
}
