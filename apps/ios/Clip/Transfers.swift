import SwiftUI
import BackgroundTasks
import UIKit
import UniformTypeIdentifiers
import ClipCore

@MainActor
final class Transfers: ObservableObject {
    let history: History
    @Published var rows = [String:[Transfer]]()
    @Published var ready = Set<String>()
    @Published var progress = [String:Int]()
    @Published var note = [String:String]()
    @Published var message = ""
    @Published var v2 = Set<String>()
    @Published var batches = [String:[BatchStatus]]()
    @Published var proposal: BatchPlan?
    @Published var batchJobs = [String:Task<Void,Never>]()
    @Published var batchBytes = [String:[String:Int]]()
    @Published var completed = [String:Int]()
    @Published var scanning = false
    @Published var inviting = false
    @Published var shared = SharedDocuments()
    var outgoing = [String:BatchPlan]()
    private var monitors = [Task<Void,Never>]()
    var links = [String:LAN]()
    private var sources = [String:URL]()
    private var jobs = [String:Task<Void,Never>]()
    var controls = [Task<Void,Never>]()

    init(_ history: History) { self.history = history }

    private var peers = [String:LANPeerState]()

    func link(for computer: Computer) throws -> LAN {
        let state = peers[computer.id] ?? LANPeerState()
        peers[computer.id] = state
        return try LAN(computer.address, identity: history.deviceID, trusted: computer.peer, peerState: state)
    }

    var sessions = [String:LAN]()
    @Published var paused = Set<String>()
    @Published var manualResumes = [String:Int]()

    func resumeManually(_ key: String) {
        guard paused.remove(key) != nil else { return }
        manualResumes[key, default: 0] += 1
        note[key] = nil
    }

    func bytes(_ key: String) -> Int64 {
        if let count = progress[key] { return Int64(count) }
        return batchBytes[key]?.values.reduce(Int64(0)) { $0 + Int64($1) } ?? 0
    }

    func retries(_ row: BatchStatus, peer: String) -> Int {
        var previous = row.task.retryOf
        var visited = Set<String>()
        while let id = previous, visited.insert(id).inserted {
            previous = batches[peer]?.first { $0.id == id && $0.sender == row.sender }?.task.retryOf
        }
        return visited.count
    }
    var foregroundActive = true
    var suspended = false
    var suspension = 0
    let background = TransferBackground()

    func foreground(_ active: Bool, computers: [Computer]) {
        // A brief app switch can reuse a healthy idle socket, but check hello again.
        for state in peers.values { state.invalidate() }
        foregroundActive = active
        if active {
            suspended = false
            background.endGrace()
            if !sessions.isEmpty { background.start(self) }
            // A legacy v1 stream still owns its monitor connection.
            if jobs.isEmpty { restartMonitors(computers) }
        } else {
            if !sessions.isEmpty || !jobs.isEmpty {
                background.grace { [weak self] in self?.suspendStreams() }
            }
            if jobs.isEmpty { restartMonitors([]) }
        }
    }

    func networkChanged(reconnect computers: [Computer]?) {
        for state in peers.values { state.invalidate(networkChanged: true) }
        if let computers, jobs.isEmpty { restartMonitors(computers) }
    }

    func suspendStreams() {
        guard !foregroundActive else { return }
        suspended = true
        suspension += 1
        for link in sessions.values { link.interrupt() }
    }

    private func restartMonitors(_ computers: [Computer]) {
        for monitor in monitors { monitor.cancel() }
        monitors.removeAll()
        for link in links.values { link.close() }
        links.removeAll()
        ready.removeAll()
        v2.removeAll()
        for computer in computers {
            monitors.append(Task { await monitor(computer) })
        }
    }

    func configure(_ computers: [Computer]) {
        for state in peers.values { state.invalidate(networkChanged: true) }
        peers.removeAll()
        background.finish(success: false)
        sessions.removeAll()
        paused.removeAll()
        manualResumes.removeAll()
        suspended = false
        for job in batchJobs.values { job.cancel() }
        batchJobs.removeAll()
        batchBytes.removeAll()
        completed.removeAll()
        outgoing.removeAll()
        batches.removeAll()
        v2.removeAll()
        proposal = nil
        scanning = false
        inviting = false
        for job in jobs.values { job.cancel() }
        for control in controls { control.cancel() }
        jobs.removeAll()
        controls.removeAll()
        sources.removeAll()
        progress.removeAll()
        rows.removeAll()
        ready.removeAll()
        message = ""
        restartMonitors(computers)
    }

    private func apply(_ capabilities: FileCapabilities, to link: LAN, peer: String) {
        link.supportsResume = capabilities.resume
        if capabilities.batch { v2.insert(peer) } else { v2.remove(peer) }
        ready.insert(peer)
    }

    private func monitor(_ computer: Computer) async {
        let peer = computer.id
        var delay = 250
        while !Task.isCancelled {
            do {
                let link = try self.link(for: computer)
                links[peer] = link
                defer {
                    if links[peer] === link {
                        ready.remove(peer)
                        v2.remove(peer)
                        for key in jobs.keys.filter({ $0.hasPrefix(peer) }) {
                            jobs.removeValue(forKey: key)?.cancel()
                            progress[key] = nil
                            sources[key] = nil
                        }
                        links[peer] = nil
                    }
                    link.close()
                }
                async let refresh = link.negotiateFiles()
                try await link.verify()
                try Task.checkCancellation()
                if let cached = link.peerState?.capabilities {
                    apply(cached, to: link, peer: peer)
                }
                let capabilities = try await refresh
                try Task.checkCancellation()
                link.peerState?.capabilities = capabilities
                apply(capabilities, to: link, peer: peer)
                delay = 250
                let polling: Task<Void,Never>? = capabilities.batch ? Task { await self.pollBatches(peer, link) } : nil
                defer { polling?.cancel() }
                var revision: String?
                while !Task.isCancelled {
                    let result = try await link.list(revision)
                    try Task.checkCancellation()
                    revision = result.revision
                    rows[peer] = result.transfers.reversed()
                    for row in result.transfers {
                        let key = peer + row.id
                        if row.terminal {
                            sources[key] = nil
                            if row.state != "saved" { jobs[key]?.cancel() }
                        } else if row.sender == history.deviceID && row.state == "accepted",
                                  let source = sources[key], jobs[key] == nil {
                            run(row, peer: peer, source: source, folder: nil)
                        }
                    }
                    for id in try await history.pendingReceipts(peer) {
                        try Task.checkCancellation()
                        if jobs[peer+id] == nil { await receipt(link, peer, id) }
                    }
                }
            } catch {
                if Task.isCancelled { return }
                peers[peer]?.invalidate()
                if case PairDiagnostic.http(403) = error { peers[peer]?.capabilities = nil }
                try? await Task.sleep(for: .milliseconds(delay))
                delay = min(delay * 2, 5000)
            }
        }
    }

    private func receipt(_ link: LAN, _ peer: String, _ id: String) async {
        do {
            let row = try await link.decide("saved", id)
            guard row.state == "saved" else { throw ClipError.unavailable }
            try await history.confirmReceipt(peer, id)
            note[peer+id] = "已保存并确认"
        } catch { note[peer+id] = "已保存，等待补发回执" }
    }

    func send(_ urls: [URL], peer: String) {
        guard let url = urls.first, !inviting, !scanning else { return }
        guard urls.count == 1 else { prepareBatch(urls, peer: peer); return }
        guard let link = links[peer], ready.contains(peer) else { message = "等待电脑重新连接。"; return }
        message = ""
        inviting = true
        controls.append(Task {
            defer { if !Task.isCancelled { inviting = false } }
            do {
                try Task.checkCancellation()
                let scoped = try url.beginSending()
                defer { if scoped { url.stopAccessingSecurityScopedResource() } }
                let values = try url.resourceValues(forKeys: [.fileSizeKey,.isRegularFileKey,.isDirectoryKey,.isSymbolicLinkKey])
                if link.supportsResume || values.isDirectory == true || (values.fileSize ?? 0) > Invite.limit {
                    prepareBatch([url], peer: peer)
                    return
                }
                guard values.isRegularFile == true, values.isSymbolicLink != true else { throw ClipError.invalidPayload }
                let file = try Invite(name: url.lastPathComponent, size: values.fileSize)
                sources[peer+file.id] = url
                do {
                    _ = try await link.offer(file)
                    try Task.checkCancellation()
                    shared.remove(urls)
                }
                catch { sources[peer+file.id] = nil; throw error }
            } catch { explain(error, step: "发送文件邀请") }
        })
    }

    func decide(_ action: String, _ row: Transfer, peer: String) {
        guard let link = links[peer] else { return }
        let key = peer + row.id
        jobs[key]?.cancel()
        sources[key] = nil
        controls.append(Task {
            do { try await link.decide(action, row.id) }
            catch { if !Task.isCancelled { message = "操作失败，请检查连接并刷新传输状态。" } }
        })
    }

    func run(_ row: Transfer, peer: String, source: URL?, folder: URL?) {
        let key = peer + row.id
        guard let link = links[peer], jobs[key] == nil else { return }
        progress[key] = 0
        let report: @Sendable (Int) -> Void = { [weak self] value in
            Task { @MainActor in
                if self?.jobs[key] != nil { self?.progress[key] = value }
            }
        }
        jobs[key] = Task {
            defer {
                if links[peer] === link {
                    jobs[key] = nil
                    progress[key] = nil
                    sources[key] = nil
                }
            }
            var accepted = false
            do {
                if let source {
                    accepted = true
                    let request = try await link.binary("upload", row.file)
                    try await sendFile(source, file: row.file, session: link.session, request: request, progress: report)
                } else if let folder {
                    guard folder.startAccessingSecurityScopedResource() else { throw ClipError.storage }
                    defer { folder.stopAccessingSecurityScopedResource() }
                    let sink = try IncomingFile(row.file, in: folder)
                    defer { sink.discard() }
                    let result = try await link.decide("accept", row.id)
                    accepted = true
                    guard result.state == "accepted", result.file == row.file else { throw ClipError.conflict }
                    let request = try await link.binary("download", row.file)
                    try await FileStream(sink: sink, progress: report).receive(link.session, request)
                    try Task.checkCancellation()
                    let name = try sink.publish()
                    note[key] = "已保存为 " + name
                    do { try await history.recordReceipt(peer, row.id) }
                    catch { message = "已保存，但无法记录回执，请检查空间。" }
                    await receipt(link, peer, row.id)
                }
            } catch {
                guard !Task.isCancelled else { return }
                if accepted {
                    note[key] = failureReason(error) + " 请重新发送邀请。"
                    _ = try? await link.decide("fail", row.id)
                } else { message = "准备接收失败 · " + failureReason(error) }
            }
        }
    }
}

private struct TransferSpeed: View {
    let files: Transfers
    let key: String
    @State private var speed: Int64 = 0

    var body: some View {
        Text(ByteCountFormatter.string(fromByteCount: speed, countStyle: .file) + "/s")
            .font(.caption.monospacedDigit())
            .task(id: key) {
                var previous = files.bytes(key)
                var time = ProcessInfo.processInfo.systemUptime
                while !Task.isCancelled {
                    do { try await Task.sleep(for: .seconds(1)) } catch { return }
                    let now = ProcessInfo.processInfo.systemUptime
                    let bytes = files.bytes(key)
                    speed = Int64(Double(max(0, bytes - previous)) / max(0.1, now - time))
                    previous = bytes
                    time = now
                }
            }
    }
}

struct TransferView: View {
    @ObservedObject var model: SyncModel
    @ObservedObject var files: Transfers
    let openSettings: () -> Void
    @State private var peer = ""
    @State private var incoming: Transfer?
    @State private var incomingBatch: BatchStatus?
    @State private var folders = false
    @State private var picking = false
    private var sending: Bool { incoming == nil && incomingBatch == nil }

    var body: some View {
        NavigationStack {
            List {
                if !files.shared.urls.isEmpty { sharedSection }
                if model.mode != .lan && files.shared.urls.isEmpty {
                    Section {
                        Button("前往设置", systemImage: "gearshape", action: openSettings)
                    } footer: {
                        Text("文件传输需要局域网同步。请在设置中选择“局域网”，配对电脑或启用已有配对。")
                    }
                } else if model.mode == .lan {
                    Text("后台传输时间由系统决定。与支持续传的电脑传输时，请勿强退 Clip 或重启电脑。").font(.footnote)
                    if files.scanning { ProgressView("正在检查文件…") }
                    if files.inviting { ProgressView("正在发送邀请…") }
                    if !files.message.isEmpty { Text(files.message).foregroundStyle(.orange) }
                    ForEach(model.computers) { computer in
                        Section(computer.peer.name) {
                            if files.ready.contains(computer.id) {
                                if files.links[computer.id]?.supportsResume == true {
                                    Text("支持断点续传 · 断点最多保留 24 小时").font(.caption).foregroundStyle(.secondary)
                                } else {
                                    Text("电脑未启用续传，请保持 Clip 在前台。").font(.caption)
                                }
                                Button("选择文件", systemImage: "doc.on.doc") {
                                    choose(computer.id, folders: false)
                                }.disabled(files.scanning || files.inviting)
                                Button("选择文件夹", systemImage: "folder") {
                                    choose(computer.id, folders: true)
                                }.disabled(files.scanning || files.inviting)
                                if !files.v2.contains(computer.id) {
                                    Text("电脑仅支持单文件，请升级后使用批量传输。").font(.caption)
                                }
                            } else {
                                switch model.connections[computer.id] ?? .checking {
                                case .checking, .verifying: Text("正在连接…").foregroundStyle(.secondary)
                                case .offline: Text("未连接，将自动重试").foregroundStyle(.orange)
                                case .online, .syncFailed:
                                    Text("电脑已连接，文件传输暂不可用").foregroundStyle(.secondary)
                                }
                            }
                            ForEach(files.batches[computer.id] ?? []) { row in
                                batchEntry(row, computer.id)
                            }
                            ForEach(files.rows[computer.id] ?? []) { row in
                                entry(row, computer.id)
                            }
                        }
                    }
                }
            }
            .navigationTitle("传输")
            .fileImporter(isPresented: $picking, allowedContentTypes: folders || !sending ? [.folder] : [.data],
                          allowsMultipleSelection: sending) { result in
                guard let urls = try? result.get(), let first = urls.first else { return }
                if let incoming { files.run(incoming, peer: peer, source: nil, folder: first) }
                else if let incomingBatch { files.startBatch(incomingBatch, peer: peer, plan: nil, folder: first) }
                else { files.send(urls, peer: peer) }
            }
            .alert("确认发送", isPresented: Binding(get: { files.proposal != nil }, set: {
                if !$0 { files.proposal = nil }
            }), presenting: files.proposal) { plan in
                Button("取消", role: .cancel) {}
                Button("发送") { files.offerBatch(plan) }
            } message: { plan in
                let summary = plan.manifest.summary
                let hint = summary.retryOf == nil ? "" : "仅重试未成功的条目和必要父目录，内容以当前文件为准。\n"
                Text(hint + describe(summary) + "\n" + summary.roots.joined(separator: "、"))
            }
        }
    }

    private var sharedSection: some View {
        Section("待发送 · \(files.shared.urls.count) 项") {
            ForEach(files.shared.urls, id: \.self) { url in
                Label(url.lastPathComponent, systemImage: url.hasDirectoryPath ? "folder" : "doc")
                    .swipeActions {
                        Button("移除", role: .destructive) { files.shared.remove([url]) }
                    }
            }
            if model.mode != .lan || model.computers.isEmpty {
                Button("前往设置，配置局域网", action: openSettings)
            } else {
                ForEach(model.computers) { computer in
                    let online = files.ready.contains(computer.id)
                    Button {
                        files.send(files.shared.urls, peer: computer.id)
                    } label: {
                        HStack {
                            Label("发送到 \(computer.peer.name)", systemImage: "paperplane")
                            Spacer()
                            if !online {
                                Text((model.connections[computer.id] ?? .checking) == .checking ? "连接中…" : "暂不可用")
                                    .font(.caption)
                            }
                        }
                    }
                    .disabled(!online)
                }
            }
            Button("取消分享", role: .cancel) { files.shared = SharedDocuments() }
        }
        .disabled(files.scanning || files.inviting)
    }

    private func choose(_ id: String, folders: Bool) {
        peer = id
        incoming = nil
        incomingBatch = nil
        self.folders = folders
        picking = true
    }

    private func describe(_ task: BatchSummary) -> String {
        let unknown = task.unknownFiles == 0 ? "" : "，另有 \(task.unknownFiles) 个文件大小未知"
        return "\(task.files) 个文件、\(task.directories) 个目录 · " + format(task.knownBytes) + unknown
    }

    private func batchEntry(_ row: BatchStatus, _ id: String) -> some View {
        let key = id + row.id
        let active = files.batchJobs[key] != nil
        let states = ["pending":"等待接受","accepted":"传输中","saved":"已保存","partial":"部分成功",
                      "cancelled":"已取消","failed":"失败","rejected":"已拒绝","expired":"已过期","interrupted":"已中断"]
        return VStack(alignment: .leading, spacing: 8) {
            Label(row.task.roots.joined(separator: "、"), systemImage: row.sender == id ? "arrow.down.circle" : "arrow.up.circle")
                .lineLimit(3)
            Text(describe(row.task)).font(.caption)
            Text(files.paused.contains(key) ? "传输已暂停" : states[row.state] ?? row.state).foregroundStyle(.secondary)
            let retries = files.retries(row, peer: id)
            let resumes = files.manualResumes[key] ?? 0
            if retries > 0 || resumes > 0 {
                Text("重试 \(retries) 次 · 手动继续 \(resumes) 次").font(.caption)
            }
            if files.paused.contains(key) {
                Button("继续传输") { files.resumeManually(key) }.disabled(!files.ready.contains(id))
            }
            if active {
                let bytes = files.bytes(key)
                if row.task.unknownFiles > 0 || row.task.knownBytes == 0 {
                    ProgressView(value: Double(files.completed[key] ?? 0), total: Double(row.task.count))
                } else { ProgressView(value: Double(bytes), total: Double(row.task.knownBytes)) }
                HStack {
                    Text("\(files.completed[key] ?? 0) 项已处理 · " + ByteCountFormatter.string(fromByteCount: bytes, countStyle: .file))
                        .font(.caption.monospacedDigit())
                    Spacer()
                    if !files.paused.contains(key) { TransferSpeed(files: files, key: key) }
                }
            }
            if let note = files.note[key] { Text(note).font(.caption) }
            if files.v2.contains(id) || active {
                if row.state == "pending" && row.sender == id && !active {
                    HStack {
                        Button("拒绝", role: .destructive) { files.decideBatch("reject", row: row, peer: id) }
                        Spacer()
                        Button("选择目录并接收") { peer = id; incoming = nil; incomingBatch = row; picking = true }
                    }
                } else if !row.terminal {
                    Button("取消传输", role: .destructive) { files.decideBatch("cancel", row: row, peer: id) }
                } else if row.sender != id && ["partial","failed","interrupted","cancelled"].contains(row.state) && !active {
                    Button("重试未成功的条目") { files.retry(row, peer: id) }.disabled(files.scanning)
                }
            }
        }.buttonStyle(.borderless)
    }

    private func entry(_ row: Transfer, _ id: String) -> some View {
        let key = id + row.id
        let states = ["pending":"等待接受","accepted":"已接受","transferring":"传输中","delivered":"等待回执",
                      "saved":"已保存","cancelled":"已取消","failed":"失败","rejected":"已拒绝","expired":"已过期"]
        return VStack(alignment: .leading, spacing: 8) {
            Label(row.file.name, systemImage: row.sender == id ? "arrow.down.circle" : "arrow.up.circle")
            Text((row.file.size.map { format($0) } ?? "大小未知") + " · " + (states[row.state] ?? row.state))
                .font(.caption).foregroundStyle(.secondary)
            if let note = files.note[key] { Text(note).font(.caption) }
            if let count = files.progress[key] {
                if let size = row.file.size, size > 0 { ProgressView(value: Double(count), total: Double(size)) }
                HStack {
                    Text(format(count)).font(.caption.monospacedDigit())
                    Spacer()
                    TransferSpeed(files: files, key: key)
                }
            }
            if !row.terminal && files.ready.contains(id) {
                if row.state == "pending" && row.sender == id && files.progress[key] == nil {
                    HStack {
                        Button("拒绝", role: .destructive) { files.decide("reject", row, peer: id) }
                        Spacer()
                        Button("选择目录并接收") { peer = id; incomingBatch = nil; incoming = row; picking = true }
                    }
                } else if row.state != "delivered" {
                    Button("取消传输", role: .destructive) { files.decide("cancel", row, peer: id) }
                }
            }
        }.buttonStyle(.borderless)
    }

    private func format(_ bytes: Int) -> String {
        ByteCountFormatter.string(fromByteCount: Int64(bytes), countStyle: .file)
    }
}

// One system activity covers the current group of user-initiated transfers.
@MainActor
final class TransferBackground {
    private static let identifier = (Bundle.main.bundleIdentifier ?? "com.clipboard.clip.ios") + ".transfer.active"
    private static weak var current: TransferBackground?
    private static var registered = false
    private weak var owner: Transfers?
    private var graceID: UIBackgroundTaskIdentifier = .invalid
    private var task: BGTask?
    private var requested = false

    static func register() {
        if #available(iOS 26.0, *) {
            registered = BGTaskScheduler.shared.register(forTaskWithIdentifier: identifier, using: .main) { task in
                MainActor.assumeIsolated {
                    guard let manager = current, let owner = manager.owner,
                          manager.requested, let continued = task as? BGContinuedProcessingTask else {
                        task.setTaskCompleted(success: false)
                        return
                    }
                    manager.task = continued
                    manager.endGrace()
                    manager.report(owner)
                    continued.expirationHandler = { [weak manager] in
                        Task { @MainActor in
                            manager?.owner?.suspendStreams()
                            manager?.finish(success: false)
                        }
                    }
                }
            }
        }
    }

    func start(_ owner: Transfers) {
        self.owner = owner
        if #available(iOS 26.0, *), Self.registered, !requested {
            Self.current = self
            let request = BGContinuedProcessingTaskRequest(identifier: Self.identifier,
                title: "Clip 文件传输", subtitle: "正在与电脑传输文件")
            request.strategy = .fail
            do {
                try BGTaskScheduler.shared.submit(request)
                requested = true
            } catch {
                // Fall back to a finite UIKit background assertion.
                requested = false
            }
        }
    }

    func report(_ owner: Transfers) {
        guard #available(iOS 26.0, *), let continued = task as? BGContinuedProcessingTask else { return }
        var bytes: Int64 = 0
        var total: Int64 = 0
        for key in owner.sessions.keys {
            bytes += owner.batchBytes[key]?.values.reduce(Int64(0)) { $0 + Int64($1) } ?? 0
        }
        for (peer, rows) in owner.batches {
            for row in rows where owner.sessions[peer + row.id] != nil {
                total += Int64(row.task.knownBytes)
            }
        }
        continued.progress.totalUnitCount = max(total, bytes + 1)
        continued.progress.completedUnitCount = bytes
    }

    func grace(_ expire: @escaping @MainActor () -> Void) {
        guard task == nil, graceID == .invalid else { return }
        graceID = UIApplication.shared.beginBackgroundTask(withName: "Clip LAN") { [weak self] in
            Task { @MainActor in
                expire()
                self?.endGrace()
            }
        }
        if graceID == .invalid { expire() }
    }

    func endGrace() {
        if graceID != .invalid {
            UIApplication.shared.endBackgroundTask(graceID)
            graceID = .invalid
        }
    }

    func finish(success: Bool) {
        endGrace()
        if requested && task == nil {
            BGTaskScheduler.shared.cancel(taskRequestWithIdentifier: Self.identifier)
        }
        if #available(iOS 26.0, *), success, let continued = task as? BGContinuedProcessingTask {
            continued.progress.completedUnitCount = continued.progress.totalUnitCount
        }
        task?.setTaskCompleted(success: success)
        task = nil
        requested = false
        owner = nil
    }
}
