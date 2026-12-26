import Foundation

// One HTTP/1.1 response per exclusive lease. No pipelining or redirects.
public struct LANResponse {
    private enum State { case headers, fixed(Int), chunkSize, chunk(Int), delimiter, end, closedBody, done }
    private var state = State.headers
    private var buffer = Data()
    private var remaining: Int
    public private(set) var status: Int?
    public var complete: Bool { if case .done = state { return true }; return false }

    private var persistent = false
    public var reusable: Bool { complete && persistent && buffer.isEmpty }

    public static func poolable(method: String, path: String) -> Bool {
        method == "POST" && path != "/file-transfer/v1/list"
    }

    public init(limit: Int) { remaining = limit }

    public mutating func feed(_ bytes: Data, eof: Bool, consume: (Data) throws -> Void) throws {
        buffer.append(bytes)
        parse: while !buffer.isEmpty {
            switch state {
            case .headers:
                guard let head = try read(until: "\r\n\r\n", limit: 32768) else { break parse }
                try headers(head)
            case .chunkSize:
                guard let line = try read(until: "\r\n", limit: 128) else { break parse }
                guard line.utf8.allSatisfy({ (48...57).contains($0) || (65...70).contains($0) || (97...102).contains($0) }),
                      let size = Int(line, radix: 16), size <= remaining else { throw ClipError.invalidPayload }
                state = size == 0 ? .end : .chunk(size)
            case .delimiter, .end:
                guard buffer.count >= 2 else { break parse }
                guard buffer.starts(with: [13,10]) else { throw ClipError.invalidPayload }
                buffer.removeFirst(2)
                if case .end = state { state = .done } else { state = .chunkSize }
            case .fixed(let size), .chunk(let size):
                let count = min(size, buffer.count)
                try consume(buffer.prefix(count))
                buffer.removeFirst(count)
                remaining -= count
                if case .fixed = state { state = count == size ? .done : .fixed(size - count) }
                else { state = count == size ? .delimiter : .chunk(size - count) }
            case .closedBody:
                guard buffer.count <= remaining else { throw ClipError.invalidPayload }
                try consume(buffer)
                remaining -= buffer.count
                buffer = Data()
            case .done:
                throw ClipError.invalidPayload
            }
        }
        if eof {
            persistent = false
            if case .closedBody = state { state = .done }
            guard complete else { throw ClipError.invalidPayload }
        }
    }

    private mutating func read(until delimiter: String, limit: Int) throws -> String? {
        guard let range = buffer.range(of: Data(delimiter.utf8)) else {
            guard buffer.count <= limit else { throw ClipError.invalidPayload }
            return nil
        }
        let part = buffer[..<range.lowerBound]
        guard part.count <= limit, let text = String(data: part, encoding: .utf8) else { throw ClipError.invalidPayload }
        buffer.removeSubrange(..<range.upperBound)
        return text
    }

    private mutating func headers(_ head: String) throws {
        let lines = head.components(separatedBy: "\r\n")
        let fields = lines[0].split(separator: " ")
        guard fields.count >= 2, fields[0] == "HTTP/1.1", let code = Int(fields[1]),
              (200...599).contains(code) else { throw ClipError.invalidPayload }
        status = code
        // Preserve HTTP errors (including the v2 capability 404) without consuming their bodies.
        if code != 200 && code != 204 {
            buffer = Data()
            state = .done
            return
        }
        var length: Int?
        var chunked = false
        var close = false
        for line in lines.dropFirst() {
            guard let colon = line.firstIndex(of: ":") else { throw ClipError.invalidPayload }
            let value = line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
            switch line[..<colon].lowercased() {
            case "connection":
                if value.lowercased().split(separator: ",").contains(where: {
                    $0.trimmingCharacters(in: .whitespaces) == "close"
                }) { close = true }
            case "content-length":
                guard length == nil, !chunked, let n = Int(value), n >= 0, n <= remaining
                else { throw ClipError.invalidPayload }
                length = n
            case "transfer-encoding":
                guard !chunked, length == nil, value.lowercased() == "chunked" else { throw ClipError.invalidPayload }
                chunked = true
            default: break
            }
        }
        if code == 204 {
            guard !chunked, length == nil || length == 0 else { throw ClipError.invalidPayload }
            state = .done
            return
        }
        persistent = !close && (length != nil || chunked)
        if let length { state = length == 0 ? .done : .fixed(length) }
        else { state = chunked ? .chunkSize : .closedBody }
    }
}
