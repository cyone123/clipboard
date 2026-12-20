import SwiftUI
import ClipCore

struct Account: Codable, Sendable {
    var address = "https://"
    var user = ""
    var password = ""
    var repository = ""

    static func load() throws -> Self {
        guard let data = try Vault.read("dav") else { return Self() }
        return try JSONDecoder().decode(Self.self, from: data)
    }

    func connect() throws -> WebDAV {
        try WebDAV(address: address, user: user, password: password)
    }
}

struct DavView: View {
    @ObservedObject var model: SyncModel
    @Environment(\.dismiss) private var dismiss
    @State private var account = Account()
    @State private var job: Task<Void,Never>?
    @State private var message = ""
    @State private var confirm = false
    @State private var create = false

    var body: some View {
        Form {
            Section {
                TextField("https://服务器/clipboard/v1/", text: $account.address)
                    .keyboardType(.URL).textInputAutocapitalization(.never).autocorrectionDisabled()
                TextField("用户名", text: $account.user).textInputAutocapitalization(.never).autocorrectionDisabled()
                SecureField("应用密码", text: $account.password)
            } header: { Text("WebDAV 仓库完整地址") } footer: {
                Text("仅支持 HTTPS。仓库没有端到端加密，持有访问凭据的人可以读取同步内容。")
            }
            Section {
                Button("测试连接与读写权限") { start(test: true) }
                Button("加入已有仓库") { create = false; confirm = true }
                Button("初始化新仓库") { create = true; confirm = true }
                if !message.isEmpty { Text(message) }
            }
            if !account.repository.isEmpty {
                Section("已保存的仓库 ID") { Text(account.repository).font(.caption.monospaced()) }
            }
        }
        .navigationTitle("WebDAV")
        .disabled(job != nil)
        .onAppear { do { account = try Account.load() } catch { message = "读取钥匙串失败" } }
        .onDisappear { job?.cancel() }
        .alert("切换到 WebDAV 并双向同步现有历史？", isPresented: $confirm) {
            Button("取消", role: .cancel) {}
            Button("确认") { start(test: false) }
        } message: { Text(create ? "请选择空目录。已有仓库将直接加入。" : "将以此地址的仓库身份为准。") }
    }

    private func start(test: Bool) {
        message = "连接中…"
        job = Task {
            defer { job = nil }
            do {
                let transport = try account.connect()
                if test {
                    try await transport.probe()
                    message = "临时文件上传、回读、移动及删除成功"
                    return
                }
                let sync = DavSync(transport, history: model.history)
                let id = try await sync.join(create: create)
                try Task.checkCancellation()
                account.repository = id
                try Vault.save("dav", JSONEncoder().encode(account))
                model.switchTo(.dav)
                dismiss()
            } catch { message = (error as? DavError)?.localizedDescription ?? "连接失败，请检查地址和应用密码" }
        }
    }
}
