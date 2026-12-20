import SwiftUI
import ClipCore

struct Computer: Codable, Identifiable {
    var id: String { peer.deviceId }
    let peer: Peer
    let address: String
}

enum PeerConnection: Equatable {
    case checking, online, offline(String), syncFailed

    var label: String {
        switch self {
        case .checking: "正在连接…"
        case .online: "已连接"
        case .offline: "未连接"
        case .syncFailed: "已连接 · 同步失败"
        }
    }

    var color: Color {
        switch self {
        case .checking: .secondary
        case .online: .green
        case .offline, .syncFailed: .orange
        }
    }
}

enum Mode: String { case off = "关闭", lan = "LAN", dav = "WebDAV" }

@MainActor
final class SyncModel: ObservableObject {
    let history: History
    let files: Transfers
    @Published private(set) var mode: Mode
    @Published private(set) var computers: [Computer]
    @Published var status = ""
    @Published var last: Date?
    @Published var refresh = 0
    @Published private(set) var connections = [String:PeerConnection]()
    private var loop: Task<Void,Never>?
    private var active = false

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
        switchTo(mode == .lan && computers.isEmpty ? .off : mode)
    }

    func foreground(_ enabled: Bool) {
        guard active != enabled else { return }
        active = enabled
        connections.removeAll()
        files.configure(active && mode == .lan ? computers : [])
        restart()
    }

    func switchTo(_ next: Mode) {
        mode = next
        connections.removeAll()
        files.configure(active && mode == .lan ? computers : [])
        UserDefaults.standard.set(next.rawValue, forKey: "mode")
        last = nil
        UserDefaults.standard.removeObject(forKey: "lastSync")
        restart()
    }

    func restart() {
        let old = loop
        old?.cancel()
        if mode == .off { status = "已关闭，保留本机历史" }
        if mode == .lan && connections.isEmpty { status = "正在连接已配对的电脑…" }
        loop = Task {
            await old?.value
            while active && mode != .off && !Task.isCancelled {
                if mode == .lan {
                    await synchronizeLAN()
                    try? await Task.sleep(for: .seconds(5))
                    continue
                }
                status = "同步中…"
                do {
                    let account = try Account.load()
                    let sync = try DavSync(account.connect(), history: history)
                    let failures = try await sync.run(repository: account.repository) { @MainActor in self.refresh += 1 }
                    try Task.checkCancellation()
                    synced(failures)
                } catch DavError.identity {
                    if Task.isCancelled { return }
                    switchTo(.off)
                    status = DavError.identity.localizedDescription
                    return
                } catch {
                    if Task.isCancelled { return }
                    status = (error as? LocalizedError)?.errorDescription ?? "同步失败，请检查网络、配对或服务器设置"
                }
                try? await Task.sleep(for: .seconds(5))
            }
        }
    }

    private func synced(_ failures: Int) {
        last = Date()
        UserDefaults.standard.set(last, forKey: "lastSync")
        status = failures == 0 ? "已同步" : "有 \(failures) 项正文待重试"
    }

    private func synchronizeLAN() async {
        var failures = 0
        for computer in computers {
            if Task.isCancelled { return }
            let id = computer.id
            var authenticated = false
            do {
                let link = try LAN(computer.address, identity: history.deviceID, trusted: computer.peer)
                defer { link.close() }
                failures += try await link.sync(history, connected: {
                    authenticated = true
                    if connections[id] != .online {
                        connections[id] = .online
                        status = "已连接，正在同步…"
                    }
                }) { self.refresh += 1 }
            } catch {
                if Task.isCancelled { return }
                switch error {
                case PairDiagnostic.http(403), ClipError.pairing:
                    connections[id] = .offline("身份验证失败，请检查电脑端配对。")
                case let network as URLError:
                    let hint = PairDiagnostic.describe(network).components(separatedBy: "\n")[0]
                    connections[id] = .offline(hint)
                default:
                    connections[id] = authenticated ? .syncFailed : .offline("请检查电脑端 LAN 设置和配对。")
                }
            }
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
    @State private var confirmLAN = false

    var body: some View {
        NavigationStack {
            Form {
                Section("同步 · " + model.mode.rawValue) {
                    Text(model.status)
                    if let last = model.last { Text("上次同步 \(last.formatted())").font(.caption) }
                    if model.mode != .off {
                        Button("立即同步") { model.restart() }
                        Button("关闭同步") { model.switchTo(.off) }
                    }
                }
                Section { NavigationLink("WebDAV 仓库") { DavView(model: model) } }
                Section("LAN · 已配对的电脑") {
                    ForEach(model.computers) { computer in
                        VStack(alignment: .leading, spacing: 5) {
                            let connection = model.connections[computer.id] ?? .checking
                            HStack {
                                Text(computer.peer.name)
                                Spacer()
                                if model.mode == .lan {
                                    Label(connection.label, systemImage: "circle.fill")
                                        .font(.caption).foregroundStyle(connection.color)
                                } else {
                                    Text("LAN 已关闭").font(.caption).foregroundStyle(.secondary)
                                }
                            }
                            Text(computer.address).font(.caption).foregroundStyle(.secondary)
                            if case .offline(let reason) = connection {
                                Text(reason).font(.caption).foregroundStyle(.secondary)
                            }
                        }
                        .swipeActions {
                            Button("撤销", role: .destructive) {
                                model.remove(computer)
                            }
                        }
                    }
                    if model.mode != .lan && !model.computers.isEmpty {
                        Button("启用 LAN") { confirmLAN = true }
                    }
                    NavigationLink("发现或手动配对") { PairView(model: model) }
                }
            }
            .navigationTitle("设置")
            .alert("启用 LAN 并双向同步现有历史？", isPresented: $confirmLAN) {
                Button("取消", role: .cancel) {}
                Button("启用") { model.switchTo(.lan) }
            }
        }
    }
}

struct PairView: View {
    @ObservedObject var model: SyncModel
    @StateObject private var discovery = Discovery()
    @State private var address = "https://"
    @State private var job: Task<Void,Never>?
    @State private var session: LAN?
    @State private var message = ""
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        Form {
            Section("请先在 Windows 开启配对") {
                ForEach(discovery.addresses.keys.sorted(), id: \.self) { name in
                    Button(name) { address = discovery.addresses[name] ?? "" }
                }
                TextField("https://地址:47381", text: $address).keyboardType(.URL)
                    .autocorrectionDisabled().textInputAutocapitalization(.never)
                Text("找不到电脑时，请检查 Wi-Fi 和系统设置 → 隐私与安全性 → 本地网络 → Clip。").font(.footnote)
            }.disabled(job != nil || session != nil)
            Section {
                if let session {
                    Text(session.code).font(.largeTitle.monospacedDigit())
                    Text("请核对电脑上的六位码。确认后将切换到 LAN，与已配对电脑双向同步现有历史。")
                    Button("一致，确认并同步") { run(session) }.disabled(job != nil)
                } else {
                    Button("获取核对码") { run(nil) }.disabled(job != nil || model.computers.count >= 16)
                }
                if job != nil || session != nil { Button("取消", role: .cancel) { stop() } }
                if !message.isEmpty {
                    Text(message).font(.callout).textSelection(.enabled)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
        }
        .navigationTitle("配对电脑")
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
    @ObservedObject var model: SyncModel
    @ObservedObject var transfers: Transfers
    private var pendingCount: Int {
        let local = model.history.deviceID
        let single = transfers.rows.values.flatMap { $0 }.filter { $0.state == "pending" && $0.recipient == local }
        let batches = transfers.batches.values.flatMap { $0 }.filter { $0.state == "pending" && $0.recipient == local }
        return single.count + batches.count
    }
    var body: some View {
        TabView {
            HistoryView(history: model.history, sync: model).tabItem { Label("历史", systemImage: "clipboard") }
            TransferView(model: model, files: model.files)
                .tabItem { Label("传输", systemImage: "arrow.left.arrow.right") }
                .badge(pendingCount)
            SyncView(model: model).tabItem { Label("设置", systemImage: "gearshape") }
        }

    }
}
