import Foundation
import ClipCore

extension Transfers {
    private func record(_ result: BatchKey, peer: String, link: LAN) async throws {
        try await history.queueResult(peer, result)
        do {
            try await link.sendResult(result)
            try await history.sentResult(peer, result)
        } catch {
            try Task.checkCancellation()
            note[peer + result.id] = "已记录结果，等待补发"
        }
    }

    func receiveBatch(_ row: BatchStatus, peer: String, link: LAN, folder url: URL) async throws {
        guard row.sender == peer, row.state == "pending" else { throw BatchError.manifest }
        let manifest = try await link.fetchManifest(row)
        guard url.startAccessingSecurityScopedResource() else { throw BatchError.path }
        defer { url.stopAccessingSecurityScopedResource() }
        var previous: DirectoryMap?
        if let old = row.task.retryOf { previous = try await history.folderMap(peer, id: old) }
        var folder = try BatchFolder(url, bytes: row.task.knownBytes, previous: previous)
        try Task.checkCancellation()
        let accepted = try await link.batchStatus("accept", BatchKey(row.task), task: row.task)
        guard accepted.state == "accepted", accepted.sender == peer else { throw BatchError.manifest }
        try await history.saveBatch(peer, accepted)
        var targets = [String:URL]()
        let directories = manifest.items.filter(\.directory).sorted { $0.parts.count < $1.parts.count }
        for item in directories + manifest.items.filter({ !$0.directory }) {
            try Task.checkCancellation()
            let result: BatchKey
            do {
                let target = try folder.prepare(item)
                if !item.directory { targets[item.id] = target; continue }
                result = BatchKey(row.task, entry: item.id)
            } catch {
                result = BatchKey(row.task, entry: item.id, error: "无法准备目标目录或文件")
            }
            try await record(result, peer: peer, link: link)
            completed[peer + row.id, default: 0] += 1
        }
        try await history.mapFolders(peer, id: row.id, mapping: folder.mapping)
        try await transferFiles(row, peer: peer, link: link, manifest: manifest, plan: nil, targets: targets)
    }

    func transferFiles(_ row: BatchStatus, peer: String, link: LAN, manifest: Manifest,
                       plan: BatchPlan?, targets: [String:URL]) async throws {
        let indices = manifest.items.indices.filter {
            let item = manifest.items[$0]
            return !item.directory && (plan != nil || targets[item.id] != nil)
        }
        for offset in stride(from: 0, to: indices.count, by: 2) {
            try Task.checkCancellation()
            let first = indices[offset]
            async let one: Void = streamEntry(row, peer: peer, link: link, index: first, item: manifest.items[first],
                                              plan: plan, target: targets[manifest.items[first].id])
            if offset+1 < indices.count {
                let second = indices[offset+1]
                try await streamEntry(row, peer: peer, link: link, index: second, item: manifest.items[second],
                                      plan: plan, target: targets[manifest.items[second].id])
            }
            try await one
        }
    }

    // Keep the folder scope, sink and source identity alive while this task is paused.
    private func withResume<T>(_ row: BatchStatus, link: LAN, key: String, item: BatchItem, index: Int,
                               operation: (BatchResult?, Bool) async throws -> T) async throws -> T {
        guard link.supportsResume, item.size != nil else { return try await operation(nil, false) }
        var interrupted = false
        while true {
            while suspended || paused.contains(key) || (interrupted && !foregroundActive) {
                try await Task.sleep(for: .milliseconds(200))
            }
            try Task.checkCancellation()
            let generation = suspension
            do {
                var remote: BatchResult?
                if interrupted {
                    try await link.verify()
                    do {
                        remote = try await link.detail(row, index: index, item: item)
                    } catch BatchError.interrupted {
                        // The old TCP request may still own the entry until its idle timeout.
                        paused.insert(key)
                        note[key] = "电脑仍在结束上次连接，请稍后点继续传输"
                        continue
                    }
                    guard let remote, ["pending","delivered","saved"].contains(remote.state)
                    else { throw BatchError.interrupted }
                }
                return try await operation(remote, true)
            } catch {
                try Task.checkCancellation()
                let expired = suspension != generation || suspended
                let network = (error as? URLError).map { $0.code != .secureConnectionFailed } == true
                guard network || (expired && error is CancellationError) else { throw error }
                interrupted = true
                if !expired {
                    paused.insert(key)
                    note[key] = failureReason(error) + " 点继续传输可从断点恢复。"
                }
            }
        }
    }

    private func streamEntry(_ row: BatchStatus, peer: String, link: LAN, index: Int, item: BatchItem,
                             plan: BatchPlan?, target: URL?) async throws {
        let key = peer + row.id
        let progress: @Sendable (Int) -> Void = { [weak self] bytes in
            Task { @MainActor in
                guard let self, self.sessions[key] === link else { return }
                self.batchBytes[key]?[item.id] = bytes
                self.background.report(self)
            }
        }
        let result: BatchKey?
        do {
            try Task.checkCancellation()
            if let plan {
                guard let source = plan.saved.selection.sources[item.id], plan.roots.indices.contains(source.root)
                else { throw BatchError.changed }
                let root = plan.roots[source.root]
                if note[key] == nil { note[key] = "正在校验源文件" }
                let (count, hash) = try await batchDigest(item, root: root, source: source)
                if note[key] == "正在校验源文件" { note[key] = nil }
                try await withResume(row, link: link, key: key, item: item, index: index) { remote, resume in
                    if remote?.state != "saved" {
                        let offset = remote?.bytes ?? 0
                        guard (0...count).contains(offset) else { throw BatchError.integrity }
                        let request = try await link.batchRequest(row, item, offset: resume ? offset : nil,
                                                                  hash: resume ? hash : nil, manualResumes: manualResumes[key] ?? 0)
                        let scoped = try root.beginSending()
                        defer { if scoped { root.stopAccessingSecurityScopedResource() } }
                        let url = try source.openLocation(root, item: item)
                        try await link.session.upload(request, file: url, length: count, offset: offset, progress: progress)
                    }
                    let receipt = try await link.detail(row, index: index, item: item)
                    guard receipt.state == "saved", receipt.bytes == count, receipt.hash == hash
                    else { throw BatchError.integrity }
                }
                batchBytes[key]?[item.id] = count
                result = nil
            } else {
                guard let target else { throw BatchError.path }
                let sink = try BatchSink(target: target, size: item.size)
                defer { sink.discard() }
                let receipt = try await withResume(row, link: link, key: key, item: item, index: index) { _, resume in
                    let request = try await link.batchRequest(row, item, offset: resume ? sink.count : nil,
                                                              manualResumes: manualResumes[key] ?? 0)
                    try await FileStream(batch: sink, progress: progress).receive(link.session, request)
                    return try await link.detail(row, index: index, item: item)
                }
                guard receipt.state == "delivered", let digest = receipt.hash else { throw BatchError.integrity }
                try sink.publish(bytes: receipt.bytes, digest: digest)
                batchBytes[key]?[item.id] = receipt.bytes
                result = BatchKey(row.task, entry: item.id, bytes: receipt.bytes, hash: digest)
            }
        } catch {
            try Task.checkCancellation()
            note[key] = "\(item.path) · \(failureReason(error))"
            let code: String
            switch error {
            case BatchError.changed: code = "source-changed"
            case BatchError.integrity: code = "integrity"
            case BatchError.space: code = "storage-full"
            case BatchError.path, is CocoaError, ClipError.storage: code = "file-access"
            case is URLError: code = "connection"
            default: code = "transfer"
            }
            result = BatchKey(row.task, entry: item.id, error: code)
        }
        if let result { try await record(result, peer: peer, link: link) }
        completed[key, default: 0] += 1
    }
}
