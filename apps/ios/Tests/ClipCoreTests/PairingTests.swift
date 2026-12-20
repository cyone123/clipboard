import Foundation
import Testing
@testable import ClipCore

private struct Vector: Decodable {
    let server, client: Peer
    let session, clientNonce, serverNonce, serverCommit, clientCommit, code, body, proof, change: String
}

@Test func dotNetTranscript() throws {
    var folder = URL(fileURLWithPath: #filePath)
    for _ in 0..<3 { folder.deleteLastPathComponent() }
    let url = folder.appendingPathComponent("Fixtures/dotnet.json")
    let v = try JSONDecoder().decode(Vector.self, from: Data(contentsOf: url))
    var p = try Pairing(session: v.session, server: v.server, client: v.client,
                        pin: v.server.publicKey, nonce: v.clientNonce)
    #expect(throws: ClipError.pairing) {
        try Pairing(session: v.session, server: v.server, client: v.client, pin: v.client.publicKey)
    }
    #expect(throws: ClipError.pairing) { try p.code(serverNonce: v.serverNonce) }
    #expect(p.commitment == v.clientCommit)
    #expect(try p.reveal(after: v.serverCommit) == v.clientNonce)
    #expect(throws: ClipError.pairing) { try p.code(serverNonce: v.clientNonce) }
    #expect(try p.code(serverNonce: v.serverNonce) == v.code)
    #expect(try p.proof(action: "pair-commit", challenge: v.session, body: v.body).base64EncodedString() == v.proof)
    #expect(try Change.decode(Data(v.change.utf8)).payloadHash == Data("Swift ↔ .NET\r\n".utf8).digest.hex)
}
