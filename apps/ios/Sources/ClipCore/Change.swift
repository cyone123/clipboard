import Foundation

public enum ClipError: LocalizedError {
    case invalidEvent, conflict, invalidPayload, unsupportedImage, storage, unavailable, pairing

    public var errorDescription: String? {
        switch self {
        case .invalidEvent: "历史事件格式无效。"
        case .conflict: "事件编号与已保存的记录冲突。"
        case .invalidPayload: "内容为空、超出限制或校验失败。文本上限 1 MiB，图片上限 25 MiB。"
        case .unsupportedImage: "无法读取图片或图片超过 4000 万像素。"
        case .storage: "无法读写本地历史，请检查可用空间。"
        case .unavailable: "正文尚不可用。"
        case .pairing: "配对验证失败，请检查地址、核对码和配对窗口。"
        }
    }
}

public struct Change: Codable, Equatable, Sendable {
    public enum Kind: String, Codable, Sendable { case upsert, touch, favorite, delete }
    public let protocolVersion: Int
    public let opId, originDeviceId: String
    public let seq, logicalCounter: Int
    public let kind: Kind
    public let contentId: String
    public let lifecycles: [String]
    public let copiedAt: Int
    public let favorite: Bool
    public let payloadHash: String?
    public let byteSize: Int
    public let mime: String?
    public let width, height: Int
    public let representation: String?

    static let maxInteger = 9_007_199_254_740_991
    static let textLimit = 1_048_576
    static let imageLimit = 25 * 1_048_576
    static let imageTypes = ["image/png", "image/jpeg", "image/webp"]

    func validate() throws {
        guard protocolVersion == 1, opId.isHex(32), originDeviceId.isHex(32),
              (1...Self.maxInteger).contains(seq), (1...Self.maxInteger).contains(logicalCounter),
              (0...Self.maxInteger).contains(copiedAt), (1...256).contains(lifecycles.count),
              lifecycles.allSatisfy({ $0.isHex(32) }), Set(lifecycles).count == lifecycles.count,
              contentId.hasPrefix("text:") || contentId.hasPrefix("image:"),
              let hash = contentId.split(separator: ":", maxSplits: 1).last.map(String.init),
              hash.isHex(64) else { throw ClipError.invalidEvent }

        if kind != .upsert {
            guard payloadHash == nil, byteSize == 0, mime == nil, width == 0, height == 0,
                  representation == nil else { throw ClipError.invalidEvent }
            return
        }
        guard lifecycles.count == 1, payloadHash == hash, byteSize > 0 else { throw ClipError.invalidEvent }
        if contentId.hasPrefix("text:") {
            guard mime == "text/plain", byteSize <= Self.textLimit, width == 0, height == 0
            else { throw ClipError.invalidEvent }
        } else {
            guard Self.imageTypes.contains(mime ?? ""), byteSize <= 100 * 1_048_576,
                  width > 0, height > 0, width <= 40_000_000 / height,
                  representation == "original" || representation == "normalized"
            else { throw ClipError.invalidEvent }
        }
    }

    // Change is a flat object with one string array. Foundation alone collapses
    // duplicate keys and accepts floating-point notation for integral values.
    public static func decode(_ data: Data) throws -> Self {
        var quoted = false, escaped = false, keys = 0, depth = 0
        for byte in data {
            if escaped { escaped = false; continue }
            if quoted && byte == 92 { escaped = true; continue }
            if byte == 34 { quoted.toggle(); continue }
            if quoted { continue }
            switch byte {
            case 58: keys += 1
            case 123, 91:
                depth += 1
                guard depth <= 2 else { throw ClipError.invalidEvent }
            case 125, 93: depth -= 1
            case 46, 69: throw ClipError.invalidEvent
            default: break
            }
        }
        guard keys == 16, let object = try JSONSerialization.jsonObject(with: data) as? [String: Any],
              object.count == 16, object["payloadHash"] != nil, object["mime"] != nil,
              object["representation"] != nil else { throw ClipError.invalidEvent }
        for field in ["protocolVersion", "seq", "logicalCounter", "copiedAt", "byteSize", "width", "height"] {
            guard let n = object[field] as? NSNumber, !["d", "f"].contains(String(cString: n.objCType))
            else { throw ClipError.invalidEvent }
        }
        let result = try JSONDecoder().decode(Self.self, from: data)
        try result.validate()
        return result
    }

    // All nullable fields are required on the wire, including for deletes.
    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(protocolVersion, forKey: .protocolVersion)
        try c.encode(opId, forKey: .opId)
        try c.encode(originDeviceId, forKey: .originDeviceId)
        try c.encode(seq, forKey: .seq)
        try c.encode(logicalCounter, forKey: .logicalCounter)
        try c.encode(kind, forKey: .kind)
        try c.encode(contentId, forKey: .contentId)
        try c.encode(lifecycles, forKey: .lifecycles)
        try c.encode(copiedAt, forKey: .copiedAt)
        try c.encode(favorite, forKey: .favorite)
        try c.encode(payloadHash, forKey: .payloadHash)
        try c.encode(byteSize, forKey: .byteSize)
        try c.encode(mime, forKey: .mime)
        try c.encode(width, forKey: .width)
        try c.encode(height, forKey: .height)
        try c.encode(representation, forKey: .representation)
    }
}
