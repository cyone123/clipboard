import Foundation

public struct DavAccount: Codable, Sendable {
    public var address = "https://"
    public var user = ""
    public var password = ""
    public var directory = "clipboard/v2/"
    public var repository = ""
    public var version = 2
    public var automatic = false

    private struct Legacy: Decodable {
        let address, user, password, repository: String
    }

    public init() {}

    public static func decode(_ data: Data) throws -> Self {
        let decoder = JSONDecoder()
        if let account = try? decoder.decode(Self.self, from: data) { return account }
        let old = try decoder.decode(Legacy.self, from: data)
        guard var endpoint = URL(string: old.address), !endpoint.lastPathComponent.isEmpty,
              endpoint.lastPathComponent != "/" else { throw DavError.invalid }
        var directory = endpoint.lastPathComponent
        endpoint.deleteLastPathComponent()
        if directory == "v1", endpoint.lastPathComponent == "clipboard" {
            directory = "clipboard/v1"
            endpoint.deleteLastPathComponent()
        }
        var account = Self()
        account.address = endpoint.absoluteString
        account.user = old.user
        account.password = old.password
        account.directory = directory + "/"
        account.repository = old.repository
        account.version = 1
        account.automatic = true
        return account
    }

    public func target() throws -> String {
        try DavLocation(address: address, directory: directory, user: user).targetKey
    }

    #if !os(Windows)
    public func connect(_ history: History) throws -> WebDAV {
        try WebDAV(address: address, directory: directory, user: user, password: password, history: history)
    }
    #endif
}
