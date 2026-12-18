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

    private func streamEntry(_ row: BatchStatus, peer: String, link: LAN, index: Int, item: BatchItem,
                             plan: BatchPlan?, target: URL?) async throws {
        let key = peer + row.id
        let progress: @Sendable (Int) -> Void = { [weak self] bytes in
            Task { @MainActor in
                if self?.batchJobs[key] != nil { self?.batchBytes[key]?[item.id] = bytes }
            }
        }
        let result: BatchKey?
        do {
            try Task.checkCancellation()
            let request = try await link.batchRequest(row, item)
            if let plan {
                guard let source = plan.saved.selection.sources[item.id], plan.roots.indices.contains(source.root)
                else { throw BatchError.changed }
                let (count, hash) = try await uploadBatchFile(item, root: plan.roots[source.root], source: source,
                    request: request, session: link.session, progress: progress)
                let remote = try await link.detail(row, index: index, item: item)
                guard remote.state == "saved", remote.bytes == count, remote.hash == hash else { throw BatchError.integrity }
                batchBytes[key]?[item.id] = count
                result = nil
            } else {
                guard let target else { throw BatchError.path }
                let sink = try BatchSink(target: target, size: item.size)
                defer { sink.discard() }
                try await FileStream(batch: sink, progress: progress).receive(link.session, request)
                let remote = try await link.detail(row, index: index, item: item)
                guard remote.state == "delivered", let digest = remote.hash else { throw BatchError.integrity }
                try sink.publish(bytes: remote.bytes, digest: digest)
                batchBytes[key]?[item.id] = remote.bytes
                result = BatchKey(row.task, entry: item.id, bytes: remote.bytes, hash: digest)
            }
        } catch {
            try Task.checkCancellation()
            note[key] = (error as? BatchError)?.localizedDescription ?? "部分条目无法读取、传输或保存"
            result = BatchKey(row.task, entry: item.id, error: "文件变化、校验失败或目标不可写")
        }
        if let result { try await record(result, peer: peer, link: link) }
        completed[key, default: 0] += 1
    }
}
