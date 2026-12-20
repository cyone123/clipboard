#if DEBUG
import SwiftUI
import UniformTypeIdentifiers
import ClipCore

struct ProbeView: View {
    @State private var address = "https://"
    @State private var message = "仅连接隔离的 Windows 测试端，不发送本机历史。"
    @State private var probe: LAN?
    @State private var job: Task<Void, Never>?
    @State private var filePicker = false

    var body: some View {
        Form {
            Section("LAN 配对") {
                TextField("https://地址:端口/", text: $address)
                    .textInputAutocapitalization(.never).autocorrectionDisabled().keyboardType(.URL)
                    .disabled(job != nil || probe != nil)
                if let probe {
                    Text(probe.code).font(.largeTitle.monospacedDigit())
                    Button("两端一致，确认配对") { run(confirm: true) }.disabled(job != nil)
                } else {
                    Button("开始配对") { run(confirm: false) }.disabled(job != nil)
                }
                if probe != nil || job != nil { Button("取消", role: .cancel) { stop() } }
                Text(message)
            }
            Section("文件权限") {
                Button("选择目录并测试临时写入与改名") { filePicker = true }
                    .disabled(job != nil || probe != nil)
            }
        }
        .navigationTitle("互操作测试")
        .onDisappear { stop() }
        .fileImporter(isPresented: $filePicker, allowedContentTypes: [.folder]) { result in
            do {
                let folder = try result.get()
                guard folder.startAccessingSecurityScopedResource() else { throw ClipError.storage }
                defer { folder.stopAccessingSecurityScopedResource() }
                let name = UUID().uuidString
                let temp = folder.appending(path: name + ".tmp")
                let final = folder.appending(path: name + ".txt")
                let files = FileManager.default
                try Data("Clip".utf8).write(to: temp, options: .withoutOverwriting)
                defer { try? files.removeItem(at: temp) }
                try files.moveItem(at: temp, to: final)
                try files.removeItem(at: final)
                message = "临时写入、改名和清理成功。"
            } catch { message = "目录测试失败，请检查访问权限。" }
        }
    }

    private func stop() {
        job?.cancel()
        job = nil
        probe?.close()
        probe = nil
        message = "已取消。"
    }

    private func run(confirm: Bool) {
        message = confirm ? "等待 Windows 确认并验证签名…" : "正在连接…"
        job = Task {
            defer { if !Task.isCancelled { job = nil } }
            do {
                if confirm, let active = probe {
                    try await active.probe()
                    stop()
                    message = "配对成功，错误公钥已拒绝，固定公钥重连和签名请求通过。"
                } else {
                    let active = try LAN(address)
                    defer { if probe == nil { active.close() } }
                    try await active.start()
                    try Task.checkCancellation()
                    probe = active
                    message = "请核对电脑显示的六位码。"
                }
            } catch {
                if !Task.isCancelled { stop(); message = "测试失败，请检查地址、局域网权限和配对窗口。" }
            }
        }
    }
}
#endif
