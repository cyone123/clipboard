import Testing
import Foundation
@testable import ClipCore

@Test func sha256() {
    #expect(Data("A".utf8).digest.hex == "559aead08264d5795d3909718cdd05abd49572e84fe55590eef31a88a08fdffd")
}
