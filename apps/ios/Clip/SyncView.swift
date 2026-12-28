import SwiftUI
import Network
import ClipCore

struct Computer: Codable, Identifiable {
    var id: String { peer.deviceId }
    let peer: Peer
    let address: String
}

enum PeerConnection: Equatable {
    case checking, verifying, online, offline(String), syncFailed

    var label: String {
        switch self {
        case .checking: "正在连接…"
        case .verifying: "正在验证配对…"
        case .online: "已连接"
        case .offline: "未连接"
        case .syncFailed: "已连接 · 同步失败"
        }
    }

    var color: Color {
        switch self {
        case .checking, .verifying: .secondary
        case .online: .green
        case .offline, .syncFailed: .orange
        }
    }
}

enum Mode: String { case off = "关闭", lan = "LAN", dav = "WebDAV" }

// Only the progress row observes frequent transfer updates.
@MainActor
final class DavActivity: ObservableObject {
    private static let key = "davInterruptedStage"
    @Published private(set) var current: DavProgress?
    @Published private(set) var interrupted = UserDefaults.standard.string(forKey: DavActivity.key)

    func update(_ value: DavProgress) {
        guard !Task.isCancelled else { return }
        current = value
        // The stage contains fixed labels and counters only.
        UserDefaults.standard.set(value.description, forKey: Self.key)
    }

    func finish() {
        current = nil
        interrupted = nil
        UserDefaults.standard.removeObject(forKey: Self.key)
    }
}

struct DavProgressRow: View {
    @ObservedObject var activity: DavActivity
    var body: some View {
        if let item = activity.current {
            VStack(alignment: .leading, spacing: 8) {
                Text(item.description).font(.subheadline.monospacedDigit())
                if item.total > 0 {
                    ProgressView(value: Double(min(item.completed,item.total)), total: Double(item.total))
                } else {
                    ProgressView().controlSize(.small)
                }
            }
        }
        if let interrupted = activity.interrupted {
            Text("上次同步中断于\(interrupted)").font(.caption).foregroundStyle(.secondary)
        }
    }
}

@MainActor
final class SyncModel: ObservableObject {
    let history: History
    let davActivity = DavActivity()
    let files: Transfers
    @Published private(set) var mode: Mode
    @Published private(set) var computers: [Computer]
    @Published var status = ""
    @Published var last: Date?
    @Published var refresh = 0
    @Published private(set) var connections = [String:PeerConnection]()
    private var loop: Task<Void,Never>?
    private var active = false
    private var configuring = false
    private var syncAfterSave = false
    private var pathMonitor: NWPathMonitor?
    private var lastPath: NWPath?

    private func observeLANPath() {
        guard mode == .lan, !computers.isEmpty else {
            pathMonitor?.cancel()
            pathMonitor = nil
            lastPath = nil
            return
        }
        guard pathMonitor == nil else { return }
        let monitor = NWPathMonitor()
        pathMonitor = monitor
        monitor.pathUpdateHandler = { [weak self, weak monitor] path in
            Task { @MainActor in
                guard let self, let monitor, self.pathMonitor === monitor else { return }
                let old = self.lastPath
                self.lastPath = path
                guard let old, path != old else { return }
                let reconnect = self.active && path.status == .satisfied
                self.files.networkChanged(reconnect: reconnect ? self.computers : nil)
                if reconnect {
                    self.connections.removeAll()
                    self.restart(manual: false)
                }
            }
        }
        monitor.start(queue: DispatchQueue(label: "Clip.LAN.path"))
    }

    func beginConfiguration() async {
        configuring = true
        if mode == .dav {
            loop?.cancel()
            await loop?.value
        }
    }

    func finishConfiguration() {
        configuring = false
        if mode == .dav { restart(manual: syncAfterSave) }
        syncAfterSave = false
    }

    init(_ history: History) {
        self.history = history
        files = Transfers(history)
        let defaults = UserDefaults.standard
        computers = (try? JSONDecoder().decode([Computer].self, from: defaults.data(forKey: "computers") ?? Data())) ?? []
        mode = Mode(rawValue: defaults.string(forKey: "mode") ?? "") ?? .off
        last = defaults.object(forKey: "lastSync") as? Date
    }

    func save(_ list: [Computer]) {
        computers = list
        UserDefaults.standard.set(try? JSONEncoder().encode(list), forKey: "computers")
        switchTo(list.isEmpty ? .off : .lan)
    }

    func remove(_ computer: Computer) {
        computers.removeAll { $0.id == computer.id }
        UserDefaults.standard.set(try? JSONEncoder().encode(computers), forKey: "computers")
        if mode == .lan { switchTo(computers.isEmpty ? .off : .lan) }
    }

    func foreground(_ enabled: Bool) {
        guard active != enabled else { return }
        active = enabled
        observeLANPath()
        connections.removeAll()
        if mode == .lan { files.foreground(enabled, computers: computers) }
        restart(manual: false)
    }

    func switchTo(_ next: Mode) {
        mode = next
        observeLANPath()
        connections.removeAll()
        files.configure(active && mode == .lan ? computers : [])
        UserDefaults.standard.set(next.rawValue, forKey: "mode")
        last = nil
        UserDefaults.standard.removeObject(forKey: "lastSync")
        restart()
    }

    func restart(manual: Bool = true) {
        if configuring && mode == .dav {
            syncAfterSave = syncAfterSave || manual
            return
        }
        let old = loop
        old?.cancel()
        if mode == .off { status = "已关闭，保留本机历史" }
        if mode == .lan && connections.isEmpty { status = "正在连接已配对的电脑…" }
        loop = Task {
            await old?.value
            var reconnectDelay = 250
            while active && mode != .off && !Task.isCancelled {
                if mode == .lan {
                    await synchronizeLAN()
                    let offline = !computers.isEmpty && computers.allSatisfy { computer in
                        if case .offline = connections[computer.id] { return true }
                        return false
                    }
                    try? await Task.sleep(for: .milliseconds(offline ? reconnectDelay : 5000))
                    reconnectDelay = offline ? min(5000, reconnectDelay * 2) : 250
                    continue
                }
                guard let account = try? DavAccount.load(), !account.repository.isEmpty else {
                    status = "请重新配置 WebDAV"
                    return
                }
                if !manual && !account.automatic {
                    if status.isEmpty || status == "同步中…" { status = "手动同步" }
                    return
                }
                status = "同步中…"
                var delay: TimeInterval = 300
                var sync: DavSync?
                do {
                    let client = try DavSync(account.connect(history), history: history, version: account.version) {
                        [davActivity] value in await davActivity.update(value)
                    }
                    sync = client
                    let failures = try await runDav(client, repository: account.repository)
                    try Task.checkCancellation()
                    synced(failures)
                    if failures > 0 {
                        status += "，可于 \(Date().addingTimeInterval(300).formatted()) 后重试"
                    }
                } catch {
                    if Task.isCancelled { return }
                    var reason = (error as? DavError)?.localizedDescription ??
                        (error as? ClipError)?.localizedDescription ?? "同步失败，请检查网络及服务器配置"
                    status = reason
                    if let sync, let pending = try? await sync.pending(account.repository) {
                        reason += " · 待处理 \(pending) 项"
                    }
                    if Task.isCancelled { return }
                    status = reason
                    switch error {
                    case DavError.identity, DavError.version, DavError.incompatible, DavError.gap,
                         DavError.frozen, DavError.invalidListing: return
                    case DavError.cooling(_,let until): delay = max(1,until.timeIntervalSinceNow)
                    default: break
                    }
                }
                guard account.automatic else { return }
                try? await Task.sleep(for: .seconds(delay))
            }
        }
    }

    private func runDav(_ client: DavSync, repository: String) async throws -> Int {
        defer { davActivity.finish() }
        do {
            return try await client.run(repository: repository) {
                await self.refreshHistory()
            }
        } catch {
            // Partial work can have committed before a later request failed.
            refreshHistory()
            throw error
        }
    }

    private func refreshHistory() { refresh += 1 }

    private func synced(_ failures: Int) {
        last = Date()
        UserDefaults.standard.set(last, forKey: "lastSync")
        status = failures == 0 ? "已同步" : "有 \(failures) 项正文待重试"
    }

    private func syncComputer(_ computer: Computer) async -> Int {
        let id = computer.id
        var authenticated = false
        do {
            let link = try files.link(for: computer)
            defer { link.close() }
            return try await link.sync(history, verifying: {
                guard connections[id] != .online else { return }
                connections[id] = .verifying
                if !connections.values.contains(.online) {
                    status = "已连到电脑，正在验证配对…"
                }
            }, connected: {
                authenticated = true
                if connections[id] != .online {
                    connections[id] = .online
                    status = "已连接，正在同步…"
                }
            }) { self.refresh += 1 }
        } catch {
            if Task.isCancelled { return 0 }
            switch error {
            case PairDiagnostic.http(403), ClipError.pairing:
                connections[id] = .offline("身份验证失败，请检查电脑端配对。")
            case let network as URLError:
                let hint = PairDiagnostic.describe(network).components(separatedBy: "\n")[0]
                connections[id] = .offline(hint)
            default:
                connections[id] = authenticated ? .syncFailed : .offline("请检查电脑端 LAN 设置和配对。")
            }
            return 0
        }
    }

    private func synchronizeLAN() async {
        let failures = await withTaskGroup(of: Int.self) { group in
            for computer in computers {
                group.addTask { await self.syncComputer(computer) }
            }
            var total = 0
            for await count in group { total += count }
            return total
        }
        if Task.isCancelled { return }
        let count = connections.values.filter { $0 == .online }.count
        if count == computers.count {
            synced(failures)
        } else if count == 0 {
            status = connections.values.contains(.syncFailed) ? "同步失败，将自动重试" : "未连接，将自动重试"
        } else {
            status = "\(count)/\(computers.count) 台电脑已同步，其余将自动重试"
        }
    }
}

@MainActor
final class Discovery: NSObject, ObservableObject, @preconcurrency NetServiceBrowserDelegate, @preconcurrency NetServiceDelegate {
    private let browser = NetServiceBrowser()
    private var services = [NetService]()
    @Published var addresses = [String:String]()

    func start() {
        browser.delegate = self
        browser.searchForServices(ofType: "_clip-sync._tcp.", inDomain: "local.")
    }

    func stop() {
        browser.stop()
        services.forEach { $0.stop() }
        services.removeAll()
        addresses.removeAll()
    }

    func netServiceBrowser(_ browser: NetServiceBrowser, didFind service: NetService, moreComing: Bool) {
        guard services.count < 64 else { return }
        services.append(service)
        service.delegate = self
        service.resolve(withTimeout: 6)
    }

    func netServiceBrowser(_ browser: NetServiceBrowser, didRemove service: NetService, moreComing: Bool) {
        addresses[service.name] = nil
        services.removeAll { $0 == service }
    }

    func netServiceDidResolveAddress(_ sender: NetService) {
        guard let host = sender.hostName, sender.port > 0 else { return }
        addresses[sender.name] = "https://\(host.trimmingCharacters(in: CharacterSet(charactersIn: "."))):\(sender.port)"
    }
}

struct SyncView: View {
    @ObservedObject var model: SyncModel
    @State private var confirmStop = false

    var body: some View {
        NavigationStack {
            Form {
                if model.mode != .off { syncStatus }

                Section {
                    NavigationLink {
                        if model.computers.isEmpty {
                            PairView(model: model)
                        } else {
                            ComputerSettings(model: model)
                        }
                    } label: {
                        method("局域网", icon: "desktopcomputer", color: .blue, mode: .lan,
                               detail: computerSummary)
                    }
                    NavigationLink {
                        DavView(model: model)
                    } label: {
                        method("WebDAV", icon: "cloud.fill", color: .teal, mode: .dav,
                               detail: "通过服务器同步剪贴板历史")
                    }
                } header: {
                    Text(model.mode == .off ? "同步已关闭" : "同步方式")
                } footer: {
                    Text(model.mode == .off
                         ? "历史保存在本机。选择一种方式完成设置后，才会开始同步。"
                         : "一次只能启用一种同步方式。查看设置不会切换方式。")
                }

                if model.mode != .off {
                    Section {
                        Button("关闭同步") { confirmStop = true }
                    } footer: {
                        Text("关闭后保留本机历史、电脑配对和 WebDAV 配置。")
                    }
                }
            }
            .navigationTitle("设置")
            .alert("关闭同步？", isPresented: $confirmStop) {
                Button("取消", role: .cancel) {}
                Button("关闭同步", role: .destructive) { model.switchTo(.off) }
            } message: {
                Text(model.mode == .lan
                     ? "同时停止文件传输。未完成的文件需要重新发送。"
                     : "本机和服务器上的历史都会保留。")
            }
        }
    }

    private var computerSummary: String {
        if model.computers.isEmpty { return "配对 Windows 电脑，同步历史并传输文件" }
        if model.mode == .lan {
            let connected = model.connections.values.filter { $0 == .online || $0 == .syncFailed }.count
            return "已连接 \(connected)/\(model.computers.count) 台电脑 · 管理配对"
        }
        return "已配对 \(model.computers.count) 台电脑 · 启用后可传输文件"
    }

    private var syncStatus: some View {
        Section("当前同步") {
            VStack(alignment: .leading, spacing: 6) {
                Text(model.mode == .lan ? "局域网" : "WebDAV").font(.headline)
                Text(model.status).font(.subheadline).textSelection(.enabled)
                if let last = model.last {
                    Text("上次同步 \(last.formatted(date: .abbreviated, time: .shortened))")
                        .font(.caption).foregroundStyle(.secondary)
                }
            }.padding(.vertical, 4)
            if model.mode == .dav { DavProgressRow(activity: model.davActivity) }
            Button("立即同步", systemImage: "arrow.triangle.2.circlepath") { model.restart() }
        }
    }

    private func method(_ title: String, icon: String, color: Color, mode: Mode, detail: String) -> some View {
        HStack(spacing: 12) {
            Image(systemName: icon)
                .foregroundStyle(.white)
                .frame(width: 32, height: 32)
                .background(color, in: RoundedRectangle(cornerRadius: 8))
                .accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 3) {
                Text(title)
                Text(detail).font(.caption).foregroundStyle(.secondary)
            }
            Spacer(minLength: 0)
            if model.mode == mode {
                Image(systemName: "checkmark").foregroundStyle(.tint).accessibilityLabel("使用中")
            }
        }.padding(.vertical, 4)
    }
}

private struct ComputerSettings: View {
    @ObservedObject var model: SyncModel
    @State private var confirmLAN = false
    @State private var removing: Computer?
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        Form {
            if model.mode != .lan && !model.computers.isEmpty {
                Section {
                    Button("启用局域网同步") { confirmLAN = true }
                } footer: {
                    Text("使用已配对的电脑同步历史并传输文件，无需重新配对。")
                }
            }
            Section {
                ForEach(model.computers) { computer in
                    computerRow(computer)
                        .swipeActions(allowsFullSwipe: false) {
                            Button("解除配对", systemImage: "trash") { removing = computer }.tint(.red)
                        }
                }
                NavigationLink {
                    PairView(model: model)
                } label: {
                    Label("配对新电脑", systemImage: "plus.circle").foregroundStyle(.tint)
                }
            } header: {
                Text("已配对的电脑")
            } footer: {
                Text("电脑地址变更时可重新配对。左滑电脑可解除配对。")
            }
        }
        .navigationTitle("局域网")
        .navigationBarTitleDisplayMode(.inline)
        .alert("启用局域网同步？", isPresented: $confirmLAN) {
            Button("取消", role: .cancel) {}
            Button("启用并同步") {
                model.switchTo(.lan)
                dismiss()
            }
        } message: {
            Text(model.mode == .dav
                 ? "将停止 WebDAV 同步，保留仓库配置，并与所有已配对电脑双向同步现有历史。"
                 : "将与所有已配对电脑双向同步现有历史，包括收藏和删除记录。")
        }
        .alert("解除与“\(removing?.peer.name ?? "")”的配对？",
               isPresented: Binding(get: { removing != nil }, set: { if !$0 { removing = nil } }),
               presenting: removing) { computer in
            Button("取消", role: .cancel) {}
            Button("解除配对", role: .destructive) {
                model.remove(computer)
                if model.computers.isEmpty { dismiss() }
            }
        } message: { _ in
            Text(model.mode == .lan && model.computers.count == 1
                 ? "这是最后一台电脑。解除后会关闭局域网同步，保留本机历史。"
                 : "本机会停止信任这台电脑，再次连接需要重新配对。")
        }
    }

    private func computerRow(_ computer: Computer) -> some View {
        let connection = model.connections[computer.id] ?? .checking
        return VStack(alignment: .leading, spacing: 5) {
            Text(computer.peer.name).font(.headline)
            Text(computer.address).font(.caption).foregroundStyle(.secondary).textSelection(.enabled)
            if model.mode == .lan {
                Label(connection.label, systemImage: "circle.fill")
                    .font(.caption).foregroundStyle(connection.color)
                if case .offline(let reason) = connection {
                    Text(reason).font(.caption).foregroundStyle(.secondary)
                }
            }
        }.padding(.vertical, 3)
    }
}

struct PairView: View {
    @ObservedObject var model: SyncModel
    @StateObject private var discovery = Discovery()
    @State private var address = "https://"
    @FocusState private var editingAddress: Bool
    @State private var job: Task<Void,Never>?
    @State private var session: LAN?
    @State private var message = ""
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        Form {
            if let session {
                Section {
                    VStack(spacing: 10) {
                        Text(session.code).font(.largeTitle.monospacedDigit()).bold()
                        Text(address).font(.caption).foregroundStyle(.secondary)
                    }.frame(maxWidth: .infinity).padding(.vertical, 6)
                    Button("两端一致，确认并同步") { run(session) }.disabled(job != nil)
                } header: {
                    Text("请核对电脑上的六位码")
                } footer: {
                    Text(model.mode == .dav
                         ? "确认后会停止 WebDAV 同步，切换到局域网，与已配对电脑双向同步现有历史。"
                         : "确认后会与已配对电脑双向同步现有历史。核对码不一致时请取消。")
                }
            } else if model.computers.count >= 16 {
                Text("已达到 16 台电脑的配对上限，请先解除一台电脑的配对。")
            } else {
                Section {
                    if discovery.addresses.isEmpty {
                        Label("正在查找附近的电脑…", systemImage: "wifi").foregroundStyle(.secondary)
                    }
                    ForEach(discovery.addresses.keys.sorted(), id: \.self) { name in
                        Button(name, systemImage: "desktopcomputer") {
                            guard let endpoint = discovery.addresses[name] else { return }
                            address = endpoint
                            run(nil)
                        }
                    }
                } header: {
                    Text("附近的电脑")
                } footer: {
                    Text("在 Windows 端开启配对，点选电脑获取核对码。若未发现电脑，请检查 Wi-Fi 和 Clip 的本地网络权限。")
                }.disabled(job != nil)
                Section("手动连接") {
                    TextField("https://地址:47381", text: $address).keyboardType(.URL)
                        .focused($editingAddress)
                        .autocorrectionDisabled().textInputAutocapitalization(.never)
                    Button("获取核对码") { run(nil) }.disabled(address.isEmpty || address == "https://")
                }.disabled(job != nil)
            }
            if !message.isEmpty || session != nil {
                Section {
                    if !message.isEmpty {
                        HStack {
                            if job != nil { ProgressView().controlSize(.small) }
                            Text(message).font(.callout).textSelection(.enabled)
                                .fixedSize(horizontal: false, vertical: true)
                        }
                    }
                    if job != nil || session != nil { Button("取消配对", role: .cancel) { stop() } }
                }
            }
        }
        .navigationTitle("配对电脑")
        .navigationBarTitleDisplayMode(.inline)
        .onAppear { discovery.start() }
        .onDisappear { discovery.stop(); stop() }
    }

    private func stop() {
        job?.cancel()
        job = nil
        session?.close()
        session = nil
        message = ""
    }

    private func run(_ candidate: LAN?) {
        editingAddress = false
        message = candidate == nil ? "连接中…" : "等待电脑确认…"
        job = Task {
            var diagnosticLink = candidate
            defer { if !Task.isCancelled { job = nil } }
            do {
                if let candidate {
                    let peer = try await candidate.confirm()
                    try Task.checkCancellation()
                    model.save(model.computers.filter { $0.id != peer.deviceId } + [Computer(peer: peer, address: address)])
                    dismiss()
                } else {
                    let link = try LAN(address, identity: model.history.deviceID)
                    diagnosticLink = link
                    defer { if session == nil { link.close() } }
                    try await link.start()
                    try Task.checkCancellation()
                    session = link
                    message = ""
                }
            } catch {
                if !Task.isCancelled {
                    stop()
                    message = LAN.failure(error, link: diagnosticLink)
                }
            }
        }
    }
}

struct Dashboard: View {
    @StateObject private var model: SyncModel
    @Environment(\.scenePhase) private var phase

    init(history: History) { _model = StateObject(wrappedValue: SyncModel(history)) }

    var body: some View {
        Tabs(model: model, transfers: model.files)
            .onChange(of: phase, initial: true) { _, value in
                if value != .inactive { model.foreground(value == .active) }
            }
    }
}

private struct Tabs: View {
    private enum Tab { case history, transfer, settings }
    @State private var tab: Tab = .history
    @ObservedObject var model: SyncModel
    @ObservedObject var transfers: Transfers
    private var pendingCount: Int {
        let local = model.history.deviceID
        let single = transfers.rows.values.flatMap { $0 }.filter { $0.state == "pending" && $0.recipient == local }
        let batches = transfers.batches.values.flatMap { $0 }.filter { $0.state == "pending" && $0.recipient == local }
        return single.count + batches.count
    }
    var body: some View {
        TabView(selection: $tab) {
            HistoryView(history: model.history, sync: model).tabItem { Label("历史", systemImage: "clipboard") }
                .tag(Tab.history)
            TransferView(model: model, files: model.files, openSettings: { tab = .settings })
                .tabItem { Label("传输", systemImage: "arrow.left.arrow.right") }
                .badge(pendingCount)
                .tag(Tab.transfer)
            SyncView(model: model).tabItem { Label("设置", systemImage: "gearshape") }
                .tag(Tab.settings)
        }
        .onOpenURL { url in
            guard url.isFileURL else { return }
            transfers.shared.add(url)
            tab = .transfer
        }

    }
}
