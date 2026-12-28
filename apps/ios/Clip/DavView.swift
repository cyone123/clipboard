import SwiftUI
import ClipCore

extension DavAccount {
    static func load() throws -> Self {
        guard let data = try Vault.read("dav") else { return Self() }
        return try decode(data)
    }
}

struct DavView: View {
    @ObservedObject var model: SyncModel
    @Environment(\.scenePhase) private var phase
    @Environment(\.dismiss) private var dismiss
    private enum Field: Hashable { case address, user, password, directory }
    @FocusState private var editingAccount: Field?
    @State private var account = DavAccount()
    @State private var saved = DavAccount()
    @State private var job: Task<Void,Never>?
    @State private var message = ""
    @State private var confirm = false
    @State private var migration = false
    @State private var missing: Int?

    var body: some View {
        Form {
            Section {
                LabeledContent("服务器地址") {
                    TextField("https://host/dav/", text: $account.address).keyboardType(.URL)
                        .focused($editingAccount, equals: .address)
                }
                LabeledContent("用户名") {
                    TextField("账号或邮箱", text: $account.user).textContentType(.username)
                        .focused($editingAccount, equals: .user)
                }
                LabeledContent("密码") {
                    SecureField("应用密码", text: $account.password).textContentType(.password)
                        .focused($editingAccount, equals: .password)
                }
                LabeledContent("同步目录") {
                    TextField("clipboard/v2/", text: $account.directory)
                        .focused($editingAccount, equals: .directory)
                }
            } header: {
                Text(migration ? "新仓库" : "服务器与账号")
            } footer: {
                Text("仅支持 HTTPS。同步目录相对于服务器地址。仓库没有端到端加密，持有凭据的人可以读取内容。")
            }
            .multilineTextAlignment(.trailing)
            .textInputAutocapitalization(.never)
            .autocorrectionDisabled()

            Section {
                Toggle("自动同步", isOn: $account.automatic)
            } footer: {
                Text(account.automatic
                     ? "Clip 在前台时，每 5 分钟同步一次。"
                     : "保存时同步一次。之后可在设置首页点“立即同步”。")
            }

            Section {
                Button("测试连接与读写权限", systemImage: "network") { start(.test) }
                if !message.isEmpty {
                    HStack {
                        if job != nil { ProgressView().controlSize(.small) }
                        Text(message).font(.callout).textSelection(.enabled)
                    }
                }
                if job != nil { DavProgressRow(activity: model.davActivity) }
                Button(migration ? "检查旧库并准备迁移" : "保存并同步") {
                    editingAccount = nil
                    confirm = true
                }.fontWeight(.semibold)
            } footer: {
                if model.mode == .lan && !migration {
                    Text("测试不会切换同步方式。保存后将停止局域网同步和文件传输。")
                }
            }

            if !saved.repository.isEmpty {
                repositoryDetails
            }
        }
        .navigationTitle(migration ? "迁移到 WebDAV v2" : "WebDAV")
        .navigationBarTitleDisplayMode(.inline)
        .disabled(job != nil)
        .onAppear {
            do { saved = try DavAccount.load(); account = saved }
            catch { message = "读取钥匙串失败" }
        }
        .onChange(of: editingAccount) { if editingAccount != nil { message = "" } }
        .onChange(of: phase) { _, next in if next == .background { job?.cancel() } }
        .onDisappear { job?.cancel() }
        .alert(migration ? "其他设备都已完成上传并暂停 v1 写入？" : "保存并同步现有历史？", isPresented: $confirm) {
            Button("取消", role: .cancel) {}
            Button("确认") { start(migration ? .prepare : .save) }
        } message: {
            if migration {
                Text("将暂停当前同步，拉取旧库各设备的记录并核对进度。")
            } else {
                Text((model.mode == .lan ? "将停止局域网同步和文件传输，未完成的文件需要重新发送。" : "")
                     + "已有仓库会直接加入，空目录会自动初始化。双向合并包括收藏和删除记录。")
            }
        }
        .alert("旧库检查完成", isPresented: Binding(get: { missing != nil }, set: { if !$0 { missing = nil } })) {
            Button("取消", role: .cancel) {}
            Button("继续迁移") { start(.migrate) }
        } message: {
            Text("尚有 \(missing ?? 0) 项正文不可用。继续将保留原事件并标记缺失。请在各设备核对新库后再恢复写入。")
        }
    }

    private var repositoryDetails: some View {
        Section("已保存的仓库") {
            DisclosureGroup("仓库信息 · v\(saved.version)") {
                Text(saved.repository).font(.caption.monospaced()).textSelection(.enabled)
            }
            if saved.version == 1 {
                Button(migration ? "取消迁移" : "迁移到独立的 v2 目录") {
                    migration.toggle()
                    account = saved
                    if migration {
                        account.directory = "clipboard/v2/"
                        account.automatic = false
                    }
                    message = ""
                }
                Text(migration
                     ? "上方填写新库配置。请先让其他设备完成最后一次 v1 上传并暂停写入。检查时会停止当前同步，旧库保留。"
                     : "当前配置仍使用 v1。更换目录将按 v2 配置。要完整拉取旧库再切换，请使用迁移。")
                    .font(.footnote).foregroundStyle(.secondary)
            }
        }
    }

    private enum Action { case test, save, prepare, migrate }

    private func start(_ action: Action) {
        guard job == nil else { return }
        editingAccount = nil
        message = action == .prepare ? "正在核对旧库…" : "连接中…"
        job = Task {
            defer {
                job = nil
                if migration { model.refresh += 1 }
                model.davActivity.finish()
                model.finishConfiguration()
            }
            await model.beginConfiguration()
            do {
                try Task.checkCancellation()
                let key = try account.target()
                let transport = try account.connect(model.history)
                if action == .test {
                    try await transport.probe()
                    message = "读写、回读、移动及删除测试通过"
                    return
                }
                let same = !saved.repository.isEmpty && key == (try? saved.target())
                let version = same ? saved.version : 2
                let activity = model.davActivity
                let sync = DavSync(transport, history: model.history, version: version) { value in
                    await activity.update(value)
                }
                let id: String
                if action == .save {
                    id = try await sync.join(create: !same, expected: same ? saved.repository : nil)
                } else {
                    guard !same else { throw DavError.occupied }
                    model.switchTo(.off)
                    let source = try DavSync(saved.connect(model.history), history: model.history, version: 1) { value in
                        await activity.update(value)
                    }
                    if action == .prepare {
                        missing = try await source.prepareMigration(saved.repository) {}
                        message = "检查完成，当前同步已暂停"
                        return
                    }
                    id = try await source.migrate(saved.repository, to: sync, targetKey: key) {}
                }
                try Task.checkCancellation()
                account.repository = id
                account.version = version
                try Vault.save("dav", JSONEncoder().encode(account))
                model.switchTo(.dav)
                dismiss()
            } catch { message = (error as? DavError)?.localizedDescription ?? "连接失败，请检查地址、应用密码和目录权限" }
        }
    }
}
