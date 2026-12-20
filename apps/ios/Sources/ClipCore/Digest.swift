import Foundation
#if os(Windows)
import WindowsSupport
#else
import CryptoKit
#endif

extension Data {
    var hex: String { map { String(format: "%02x", $0) }.joined() }
    var digest: Data {
        #if os(Windows)
        var result = [UInt8](repeating: 0, count: 32)
        let status = withUnsafeBytes {
            clip_sha256($0.bindMemory(to: UInt8.self).baseAddress, UInt32(count), &result)
        }
        precondition(status == 0)
        return Data(result)
        #else
        return Data(SHA256.hash(data: self))
        #endif
    }
}

func newID() -> String {
    UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased()
}

extension String {
    func isHex(_ length: Int) -> Bool {
        utf8.count == length && utf8.allSatisfy { (48...57).contains($0) || (97...102).contains($0) }
    }
}
