import SwiftUI
import ClipCore

struct Computer: Codable, Identifiable {
    var id: String { peer.deviceId }
    let peer: Peer
    let address: String
}

enum SyncFailure: LocalizedError {
    case offline(String)
    var errorDescription: String? { switch self { case .offline(let detail): detail } }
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
        files.configure(active && mode == .lan ? computers : [])
        restart()
    }

    func switchTo(_ next: Mode) {
        mode = next
        files.configure(active && mode == .lan ? computers : [])
        UserDefaults.standard.set(next.rawValue, forKey: "mode")
        last = nil
        UserDefaults.standard.removeObject(forKey: "lastSync")
        restart()
    }

    func restart() {
        let old = loop
        old?.cancel()
        status = mode == .off ? "已关闭，保留本机历史" : ""
        loop = Task {
            await old?.value
            while active && mode != .off && !Task.isCancelled {
                status = "同步中…"
                do {
                    let failures = try await synchronize()
                    try Task.checkCancellation()
                    last = Date()
                    UserDefaults.standard.set(last, forKey: "lastSync")
                    status = failures == 0 ? "已同步" : "有 \(failures) 项正文待重试"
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

    private func synchronize() async throws -> Int {
        if mode == .dav {
            let account = try Account.load()
            let sync = try DavSync(account.connect(), history: history)
            return try await sync.run(repository: account.repository) { @MainActor in self.refresh += 1 }
        }
        var failures = 0
        var failed = [String]()
        for computer in computers {
            try Task.checkCancellation()
            do {
                let link = try LAN(computer.address, identity: history.deviceID, trusted: computer.peer)
                defer { link.close() }
                failures += try await link.sync(history) { self.refresh += 1 }
            } catch { failed.append(computer.peer.name) }
        }
        try Task.checkCancellation()
        if !failed.isEmpty {
            status = "连接失败：" + failed.joined(separator: "、")
            throw SyncFailure.offline(status)
        }
        return failures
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
                        VStack(alignment: .leading) {
                            Text(computer.peer.name)
                            Text(computer.address).font(.caption).foregroundStyle(.secondary)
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
