import Foundation
import ClipCore

struct BatchPlan: Sendable, Identifiable {
    let peer: String
    let manifest: Manifest
    let saved: SavedSelection
    let roots: [URL]
    var id: String { manifest.summary.id }

    static func scan(_ urls: [URL], peer: String, retry: (SavedSelection, Set<String>, String)? = nil) async throws -> Self {
        var opened = [URL]()
        defer { opened.forEach { $0.stopAccessingSecurityScopedResource() } }
        let needed = retry.map { old, failed, _ in
            Set(failed.compactMap { old.selection.sources[$0]?.root })
        }
        for (index,url) in urls.enumerated() where needed?.contains(index) ?? true {
            if try url.beginSending() { opened.append(url) }
        }
        let selection: BatchSelection
        if let (old, failed, _) = retry {
            selection = try old.selection.retry(failed, roots: urls)
        } else { selection = try BatchSelection.scan(urls) }
        let manifest = try Manifest(selection.items, retryOf: retry?.2)
        let bookmarks = try urls.enumerated().map { index, url in
            if let needed, !needed.contains(index) { return Data() }
            return try url.bookmarkData(options: .minimalBookmark, includingResourceValuesForKeys: nil, relativeTo: nil)
        }
        return Self(peer: peer, manifest: manifest, saved: SavedSelection(selection, bookmarks: bookmarks), roots: urls)
    }
}

extension Transfers {
    func prepareBatch(_ urls: [URL], peer: String) {
        guard ready.contains(peer) else { message = "连接状态未知，请等待电脑上线。"; return }
        guard v2.contains(peer) else { message = "请升级电脑端以发送多文件、文件夹或超过 1 GiB 的文件。"; return }
        scanning = true
        message = ""
        controls.append(Task {
            defer { if !Task.isCancelled { scanning = false } }
            do {
                let plan = try await BatchPlan.scan(urls, peer: peer)
                try Task.checkCancellation()
                proposal = plan
            } catch { explain(error) }
        })
    }

    func failureReason(_ error: Error) -> String {
        let reason: String
        switch error {
        case let batch as BatchError: reason = batch.localizedDescription
        case PairDiagnostic.http(let code): reason = "电脑未接受请求（HTTP \(code)）。"
        case is DecodingError: reason = "电脑响应格式不符合文件传输 v2 协议。"
        case is URLError: reason = PairDiagnostic.describe(error)
        case ClipError.storage: reason = "无法读写文件或记录，请检查授权和可用空间。"
        case ClipError.pairing: reason = "电脑身份验证失败，请检查配对。"
        case ClipError.invalidPayload: reason = "文件长度或响应格式不符合预期。"
        case let file as CocoaError:
            switch file.code {
            case .fileReadNoSuchFile, .fileNoSuchFile: reason = "源文件已移动或删除。"
            case .fileReadNoPermission, .fileWriteNoPermission: reason = "文件或目录授权已失效，请重新选择。"
            case .fileWriteOutOfSpace: reason = "保存位置空间不足。"
            default: reason = "文件读写失败（系统错误码 \((file as NSError).code)）。"
            }
        default: reason = "请检查连接、文件授权及存储空间（错误码 \((error as NSError).code)）。"
        }
        return reason
    }

    func explain(_ error: Error, step: String = "批量传输") {
        guard !Task.isCancelled else { return }
        message = "\(step)失败 · \(failureReason(error))"
    }

    func retry(_ row: BatchStatus, peer: String) {
        guard let link = links[peer], v2.contains(peer) else { return }
        scanning = true
        controls.append(Task {
            defer { if !Task.isCancelled { scanning = false } }
            do {
                let old = try await history.savedSelection(peer, id: row.id)
                var failed = Set<String>()
                for index in 0..<row.task.pageCount {
                    let results = try await link.details(row, index: index)
                    for (offset,result) in results.enumerated() {
                        let position = index*128 + offset
                        guard old.selection.items.indices.contains(position),
                              old.selection.items[position].id == result.id else { throw BatchError.manifest }
                        if result.state != "saved" { failed.insert(result.id) }
                    }
                }
                guard !failed.isEmpty else { message = "所有条目均已保存。"; return }
                let needed = Set(failed.compactMap { old.selection.sources[$0]?.root })
                let roots = try old.bookmarks.enumerated().map { index, bookmark in
                    guard needed.contains(index) else { return URL(fileURLWithPath: "/") }
                    var stale = false
                    return try URL(resolvingBookmarkData: bookmark, options: [], relativeTo: nil,
                                   bookmarkDataIsStale: &stale)
                }
                let plan = try await BatchPlan.scan(roots, peer: peer, retry: (old,failed,row.id))
                try Task.checkCancellation()
                proposal = plan
            } catch { explain(error) }
        })
    }

    func offerBatch(_ plan: BatchPlan) {
        let peer = plan.peer, task = plan.manifest.summary
        guard let link = links[peer], v2.contains(peer) else { message = "等待电脑重新连接。"; return }
        let key = peer + plan.id
        inviting = true
        controls.append(Task {
            defer { if !Task.isCancelled { inviting = false } }
            var step = "取消上次传输"
            do {
                if let previous = task.retryOf, let old = batches[peer]?.first(where: { $0.id == previous }),
                   old.state == "interrupted" {
                    try await link.batchStatus("cancel", BatchKey(old.task), task: old.task)
                }
                step = "发送批量邀请"
                let stage = try await link.batchStatus("offer", task, task: task)
                guard stage.sender == history.deviceID else { throw BatchError.manifest }
                step = "保存本地传输记录"
                try await history.saveBatch(peer, stage, sources: plan.saved)
                for (index, page) in plan.manifest.pages.enumerated() {
                    step = "上传清单第 \(index + 1)/\(task.pageCount) 页"
                    try await link.batchStatus("manifest-put", page, task: task)
                }
                try Task.checkCancellation()
                outgoing[key] = plan
                step = "提交文件清单"
                let row = try await link.batchStatus("commit", BatchKey(task), task: task)
                try Task.checkCancellation()
                shared.remove(plan.roots)
                step = "更新本地传输记录"
                try await history.saveBatch(peer, row)
            } catch {
                outgoing[key] = nil
                explain(error, step: step)
                _ = try? await link.batchStatus("cancel", BatchKey(task), task: task)
            }
        })
    }

    func pollBatches(_ peer: String, _ link: LAN) async {
        do {
            let saved = try await history.savedBatches(peer)
            try Task.checkCancellation()
            if batches[peer] == nil { batches[peer] = saved }
            while !Task.isCancelled {
                let rows = try await link.batchList()
                try Task.checkCancellation()
                var previous = Dictionary(uniqueKeysWithValues: (batches[peer] ?? []).map { ($0.id,$0) })
                var current = [BatchStatus]()
                for var row in rows.reversed() {
                    try Task.checkCancellation()
                    let key = peer + row.id
                    let old = previous.removeValue(forKey: row.id)
                    guard old == nil || old?.task == row.task else { throw BatchError.manifest }
                    if row.terminal {
                        outgoing[key] = nil
                        if ["cancelled","rejected","expired","failed","interrupted"].contains(row.state) { batchJobs[key]?.cancel() }
                    } else if row.sender == history.deviceID && row.state == "accepted",
                              let plan = outgoing.removeValue(forKey: key), batchJobs[key] == nil {
                        startBatch(row, peer: peer, plan: plan, folder: nil)
                    } else if batchJobs[key] == nil && outgoing[key] == nil &&
                                (row.state == "accepted" || row.sender == history.deviceID) {
                        row.state = "interrupted"
                    }
                    if old != row { try await history.saveBatch(peer, row) }
                    current.append(row)
                }
                try Task.checkCancellation()
                let lost = previous.values.filter { $0.state == "interrupted" }
                let updated = current + lost
                if batches[peer] != updated { batches[peer] = updated }
                for key in try await history.resultsToSend(peer) where batchJobs[peer + key.id] == nil {
                    try Task.checkCancellation()
                    if let row = rows.first(where: { $0.id == key.id }), row.terminal,
                       row.state != "interrupted" || key.error != nil {
                        try await history.sentResult(peer, key)
                        note[peer + key.id] = nil
                        continue
                    }
                    do {
                        try await link.sendResult(key)
                        try await history.sentResult(peer, key)
                        note[peer + key.id] = nil
                    } catch { note[peer + key.id] = "正在等待补发回执" }
                }
                try await Task.sleep(for: .seconds(1))
            }
        } catch {
            if !Task.isCancelled {
                explain(error)
                // Wake the v1 long poll and re-negotiate on a fresh pinned connection.
                link.close()
            }
        }
    }

    func decideBatch(_ action: String, row: BatchStatus, peer: String) {
        let key = peer + row.id
        guard let link = links[peer] ?? sessions[key] else { return }
        batchJobs[key]?.cancel()
        outgoing[key] = nil
        controls.append(Task {
            do { try await link.batchStatus(action, BatchKey(row.task), task: row.task) }
            catch { explain(error) }
        })
    }

    func startBatch(_ row: BatchStatus, peer: String, plan: BatchPlan?, folder: URL?) {
        let key = peer + row.id
        guard batchJobs[key] == nil, let monitor = links[peer] else { return }
        // Polling can restart independently without tearing down a data stream.
        let link: LAN
        do {
            link = try LAN(monitor.base.absoluteString, identity: history.deviceID, trusted: monitor.trusted,
                           peerState: monitor.peerState)
            link.supportsResume = monitor.supportsResume
        } catch { explain(error); return }
        sessions[key] = link
        if foregroundActive { background.start(self) }
        completed[key] = plan == nil ? 0 : row.task.directories
        batchBytes[key] = [:]
        note[key] = nil
        batchJobs[key] = Task {
            var success = false
            defer {
                if sessions[key] === link {
                    sessions[key] = nil
                    paused.remove(key)
                    batchJobs[key] = nil
                    if sessions.isEmpty { background.finish(success: success) }
                }
            }
            do {
                if let folder {
                    try await receiveBatch(row, peer: peer, link: link, folder: folder)
                } else if let plan {
                    guard plan.manifest.summary == row.task else { throw BatchError.manifest }
                    try await transferFiles(row, peer: peer, link: link, manifest: plan.manifest, plan: plan, targets: [:])
                }
                try Task.checkCancellation()
                if try await history.resultsToSend(peer).contains(where: { $0.id == row.id }) {
                    note[key] = "等待补发回执"
                } else {
                    try await link.batchStatus("finish", BatchKey(row.task), task: row.task)
                    success = true
                }
            } catch {
                if !Task.isCancelled { note[key] = failureReason(error) }
            }
        }
    }
}
