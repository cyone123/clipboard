import SwiftUI
import ClipCore

@main
struct ClipApp: App {
    private let history: History?

    init() {
        TransferBackground.register()
        let folder = URL.applicationSupportDirectory.appending(path: "Clip", directoryHint: .isDirectory)
        history = try? History(directory: folder)
    }

    var body: some Scene {
        WindowGroup {
            if let history {
                Dashboard(history: history)
            } else {
                ContentUnavailableView("无法打开历史", systemImage: "externaldrive.badge.exclamationmark",
                                       description: Text("请检查设备剩余空间后重新打开 Clip。"))
            }
        }
    }
}

struct HistoryView: View {
    let history: History
    @ObservedObject var sync: SyncModel
    @State private var items = [Item]()
    @State private var query = ""
    @State private var favorites = false
    @Environment(\.scenePhase) private var phase
    @State private var deleting: [Item]?
    @State private var pending = [Item.ID: Item]()
    @State private var committing = Set<Item.ID>()
    @State private var deadline: Task<Void, Never>?
    @State private var openRow: Item.ID?
    @State private var selecting = false
    @State private var selected = Set<Item.ID>()
    @State private var applying = false
    @State private var copied: String?
    @State private var failure: String?
    @State private var revision = 0

    var body: some View {
        NavigationStack {
            List {
                ForEach(items) { item in
                    if selecting {
                        selectionRow(item)
                    } else {
                        historyRow(item)
                    }
                }
            }
            .disabled(applying)
            .onChange(of: phase) {
                if phase == .background { finishDeletion() }
            }
            .onChange(of: selecting) { openRow = nil }
            .onScrollPhaseChange { _, phase in
                if phase == .interacting { openRow = nil }
            }
            .onChange(of: query) { selected.removeAll(); openRow = nil }
            .onChange(of: favorites) { selected.removeAll(); openRow = nil }
            .overlay {
                if items.isEmpty {
                    if query.isEmpty {
                        ContentUnavailableView(favorites ? "暂无收藏" : "还没有历史",
                            systemImage: favorites ? "star" : "clipboard",
                            description: Text(favorites ? "右滑历史记录即可收藏。" : "从其他 App 复制文本或图片，再点下方的“粘贴”。"))
                    } else { ContentUnavailableView.search(text: query) }
                }
            }
            .navigationTitle(favorites ? "收藏" : "历史")
            .searchable(text: $query, prompt: "搜索历史")
            .toolbar {
                ToolbarItem(placement: .topBarTrailing) {
                    Button(favorites ? "显示全部" : "仅看收藏", systemImage: favorites ? "star.fill" : "star") {
                        favorites.toggle()
                    }
                }
                ToolbarItem(placement: .topBarLeading) {
                    Button(selecting ? "取消" : "多选") {
                        selected.removeAll()
                        selecting.toggle()
                    }.disabled(applying)
                }
            }
            .safeAreaInset(edge: .bottom) {
                VStack(spacing: 4) {
                    if !pending.isEmpty { undoBar }
                    if selecting {
                        batchBar
                    } else {
                        PasteControl { provider in
                            perform {
                                try await Clipboard.paste(provider, into: history)
                                query = ""
                                favorites = false
                            }
                        }.frame(width: 156, height: 56)
                    }
                }
            }
            .task(id: Filter(query: query, favorites: favorites, revision: revision + sync.refresh)) {
                do {
                    if !query.isEmpty { try await Task.sleep(for: .milliseconds(180)) }
                    let results = try await history.items(search: query, favoritesOnly: favorites)
                    if !Task.isCancelled {
                        items = results.filter { pending[$0.id] == nil && !committing.contains($0.id) }
                        selected.formIntersection(items.map(\.id))
                    }
                } catch is CancellationError {} catch { failure = error.localizedDescription }
            }
            .alert("删除这 \(deleting?.count ?? 0) 条历史？",
                   isPresented: Binding(get: { deleting != nil }, set: { if !$0 { deleting = nil } }),
                   presenting: deleting) { targets in
                Button("取消", role: .cancel) {}
                Button("删除", role: .destructive) {
                    stageDeletion(targets)
                }
            }
        }
        .alert("操作未完成", isPresented: Binding(get: { failure != nil }, set: { if !$0 { failure = nil } })) {
            Button("好") {}
        } message: { Text(failure ?? "") }
    }

    private var undoBar: some View {
        HStack {
            Label("已删除 \(pending.count) 条记录", systemImage: "trash")
            Spacer()
            Button("撤销") {
                deadline?.cancel()
                deadline = nil
                pending.removeAll()
                revision += 1
            }.fontWeight(.semibold).frame(minHeight: 44)
        }
        .padding(.horizontal)
        .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 16))
        .padding(.horizontal)
    }

    private func stageDeletion(_ targets: [Item]) {
        deadline?.cancel()
        for item in targets { pending[item.id] = item }
        withAnimation {
            items.removeAll { pending[$0.id] != nil }
            selected.removeAll()
            selecting = false
            openRow = nil
        }
        deadline = Task { @MainActor in
            do {
                try await Task.sleep(for: .seconds(5))
                try Task.checkCancellation()
            } catch { return }
            finishDeletion()
        }
    }

    private func finishDeletion() {
        guard !pending.isEmpty else { return }
        deadline?.cancel()
        deadline = nil
        let targets = Array(pending.values)
        let ids = Set(pending.keys)
        committing.formUnion(ids)
        pending.removeAll()
        perform {
            defer { committing.subtract(ids) }
            try await history.delete(targets)
        }
    }

    private func summary(_ item: Item) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            if !item.available {
                Label("正文待下载", systemImage: "icloud.and.arrow.down")
            } else if let text = item.preview {
                Text(text).lineLimit(3)
            } else {
                PictureView(history: history, item: item, pixels: 360)
                    .frame(height: 86)
            }
            HStack {
                if item.favorite { Image(systemName: "star.fill").foregroundStyle(.orange) }
                Text(item.copiedAt, format: .dateTime.month().day().hour().minute())
                if !item.isText { Text("\(item.asset.width) × \(item.asset.height)") }
            }.font(.caption).foregroundStyle(.secondary)
        }.padding(.vertical, 5)
    }

    private func historyRow(_ item: Item) -> some View {
        HStack(spacing: 12) {
            NavigationLink {
                Preview(history: history, item: item)
                    .toolbar { copyButton(item) }
            } label: {
                summary(item)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .contentShape(Rectangle())
            }.buttonStyle(.plain).disabled(!item.available)
            if item.available { copyButton(item) }
            else {
                Button("重试") { sync.restart() }.buttonStyle(.borderless).disabled(sync.mode == .off)
            }
        }
        .modifier(HistorySwipe(item: item, openRow: $openRow,
                               favorite: { toggleFavorite(item) },
                               delete: { stageDeletion([item]) }))
        .contextMenu {
            copyButton(item)
            favoriteButton(item)
            Button("删除", systemImage: "trash", role: .destructive) { stageDeletion([item]) }
        }
    }

    private func selectionRow(_ item: Item) -> some View {
        let checked = selected.contains(item.id)
        return Button {
            if checked { selected.remove(item.id) }
            else { selected.insert(item.id) }
        } label: {
            HStack(spacing: 12) {
                Image(systemName: checked ? "checkmark.circle.fill" : "circle")
                    .font(.title2)
                    .foregroundStyle(checked ? Color.accentColor : Color.secondary)
                summary(item)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(checked ? .isSelected : [])
    }

    private var batchBar: some View {
        let targets = items.filter { selected.contains($0.id) }
        let unfavorited = targets.filter { !$0.favorite }
        return HStack {
            Button("收藏", systemImage: "star") {
                apply { try await history.setFavorite(true, for: unfavorited) }
            }.disabled(unfavorited.isEmpty)
            Spacer()
            Text("已选 \(targets.count) 条").font(.subheadline).foregroundStyle(.secondary)
            Spacer()
            Button("删除", systemImage: "trash", role: .destructive) {
                deleting = targets
            }.disabled(targets.isEmpty)
        }
        .disabled(applying)
        .padding(.horizontal, 24)
        .frame(minHeight: 56)
        .background(.bar)
    }

    private func apply(_ operation: @escaping @MainActor () async throws -> Void) {
        applying = true
        perform {
            defer { applying = false }
            try await operation()
            selected.removeAll()
            selecting = false
        }
    }

    private struct Filter: Equatable { let query: String; let favorites: Bool; let revision: Int }

    private func perform(_ operation: @escaping @MainActor () async throws -> Void) {
        Task {
            defer { revision += 1 }
            do { try await operation() }
            catch { failure = error.localizedDescription }
        }
    }

    private func copyButton(_ item: Item) -> some View {
        Button("复制", systemImage: copied == item.id ? "checkmark" : "doc.on.doc") {
            Task {
                do {
                    try await Clipboard.copy(item, from: history)
                    copied = item.id
                    try await Task.sleep(for: .seconds(1))
                    if copied == item.id { copied = nil }
                } catch { failure = error.localizedDescription }
            }
        }.buttonStyle(.borderless).labelStyle(.iconOnly).disabled(!item.available)
    }

    private func toggleFavorite(_ item: Item) {
        openRow = nil
        perform { try await history.setFavorite(!item.favorite, for: item) }
    }

    private func favoriteButton(_ item: Item) -> some View {
        Button(item.favorite ? "取消收藏" : "收藏", systemImage: item.favorite ? "star.slash" : "star") {
            toggleFavorite(item)
        }.tint(.orange)
    }
}

private struct HistorySwipe: ViewModifier {
    let item: Item
    @Binding var openRow: Item.ID?
    let favorite: () -> Void
    let delete: () -> Void

    private let buttonWidth: CGFloat = 76
    private let trigger: CGFloat = 132
    @State private var resting: CGFloat = 0
    @GestureState private var drag = Drag()

    private struct Drag {
        var horizontal: Bool?
        var distance: CGFloat = 0
    }

    private var start: CGFloat { openRow == item.id ? resting : 0 }
    private var offset: CGFloat { start + drag.distance }
    private var favoriteTitle: String { item.favorite ? "取消收藏" : "收藏" }

    func body(content: Content) -> some View {
        content
            .frame(maxWidth: .infinity, minHeight: 44, alignment: .leading)
            .contentShape(Rectangle())
            .overlay {
                if start != 0 {
                    Color.clear.contentShape(Rectangle()).onTapGesture { close() }
                }
            }
            .offset(x: offset)
            .background(alignment: offset > 0 ? .leading : .trailing) {
                if offset != 0 {
                    let leading = offset > 0
                    Button {
                        close()
                        if leading { favorite() } else { delete() }
                    } label: {
                        Image(systemName: leading ? (item.favorite ? "star.slash.fill" : "star.fill") : "trash.fill")
                            .foregroundStyle(.white)
                            .scaleEffect(abs(offset) >= trigger ? 1.3 : 1)
                            .frame(width: abs(offset))
                            .frame(maxHeight: .infinity)
                            .background(leading ? Color.orange : Color.red, in: RoundedRectangle(cornerRadius: 10))
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel(leading ? favoriteTitle : "删除")
                }
            }
            .clipped()
            .simultaneousGesture(swipe)
            .sensoryFeedback(.impact, trigger: abs(offset) >= trigger) { _, armed in armed }
            .accessibilityAction(named: Text(favoriteTitle)) { favorite() }
            .accessibilityAction(named: Text("删除")) { delete() }
    }

    private var swipe: some Gesture {
        DragGesture(minimumDistance: 16, coordinateSpace: .global)
            .updating($drag) { value, state, _ in
                let delta = value.translation
                if state.horizontal == nil {
                    state.horizontal = abs(delta.width) > abs(delta.height) * 1.5
                }
                if state.horizontal == true { state.distance = delta.width }
            }
            .onEnded { value in
                let delta = value.translation
                guard drag.horizontal != false, abs(delta.width) > abs(delta.height) else { return }
                let distance = start + delta.width
                if abs(distance) >= trigger {
                    close()
                    if distance > 0 { favorite() } else { delete() }
                } else if abs(distance) >= 32 {
                    withAnimation(.snappy) {
                        resting = distance > 0 ? buttonWidth : -buttonWidth
                        openRow = item.id
                    }
                } else {
                    close()
                }
            }
    }

    private func close() {
        withAnimation(.snappy) { openRow = nil }
    }
}

private struct PictureView: View {
    let history: History
    let item: Item
    let pixels: Int
    @State private var image: CGImage?
    @State private var failed = false

    var body: some View {
        Group {
            if let image { Image(decorative: image, scale: 1).resizable().scaledToFit() }
            else if failed { Label("无法读取图片", systemImage: "photo.badge.exclamationmark") }
            else { ProgressView() }
        }.task(id: item.id) {
            let size = pixels
            if let bytes = try? await history.body(for: item) {
                let result = await Task.detached { Picture.thumbnail(bytes, pixels: size) }.value
                if !Task.isCancelled { image = result }
            }
            failed = image == nil
        }
    }
}

private struct Preview: View {
    let history: History
    let item: Item
    @State private var text = ""

    var body: some View {
        Group {
            if item.isText {
                ScrollView {
                    Text(text).textSelection(.enabled).frame(maxWidth: .infinity, alignment: .leading)
                        .padding().task {
                            if let bytes = try? await history.body(for: item) { text = String(decoding: bytes, as: UTF8.self) }
                            else { text = "无法读取正文" }
                        }
                }
            } else {
                PictureView(history: history, item: item, pixels: 2048)
                    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .center)
            }
        }.navigationTitle(item.isText ? "文本" : "图片").navigationBarTitleDisplayMode(.inline)
    }
}
