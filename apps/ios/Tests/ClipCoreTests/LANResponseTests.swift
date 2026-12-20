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
