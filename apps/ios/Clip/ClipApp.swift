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
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var deleting: [Item]?
    @State private var pending = [Item.ID: Item]()
    @State private var committing = Set<Item.ID>()
    @State private var deadline: Task<Void, Never>?
    @State private var preview: Item?
    @State private var selecting = false
    @State private var selected = Set<Item.ID>()
    @State private var applying = false
    @State private var copied: String?
    @State private var failure: String?
    @State private var revision = 0

    private var layoutAnimation: Animation? {
        reduceMotion ? nil : .smooth(duration: 0.24)
    }

    var body: some View {
        NavigationStack {
            List {
                ForEach(items) { item in
                    let removing = pending[item.id] != nil
                    historyRow(item)
                        .opacity(removing ? 0 : 1)
                        .scaleEffect(removing && !reduceMotion ? 0.96 : 1)
                        .allowsHitTesting(!removing)
                }
            }
            .disabled(applying)
            .onChange(of: phase) {
                if phase == .background { finishDeletion() }
            }
            .onChange(of: query) { selected.removeAll() }
            .onChange(of: favorites) { selected.removeAll() }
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
            .navigationDestination(isPresented: Binding(
                get: { preview != nil }, set: { if !$0 { preview = nil } }
            )) {
                if let preview {
                    Preview(history: history, item: preview)
                        .toolbar { copyButton(preview) }
                }
            }
            .searchable(text: $query, prompt: "搜索历史")
            .toolbar {
                ToolbarItem(placement: .topBarTrailing) {
                    Button(favorites ? "显示全部" : "仅看收藏", systemImage: favorites ? "star.fill" : "star") {
                        favorites.toggle()
                    }
                }
                ToolbarItem(placement: .topBarLeading) {
                    Button(selecting ? "取消" : "多选") {
                        withAnimation(layoutAnimation) {
                            selected.removeAll()
                            selecting.toggle()
                        }
                    }.disabled(applying)
                }
            }
            .safeAreaInset(edge: .bottom, spacing: 0) {
                VStack(spacing: 4) {
                    if !pending.isEmpty { undoBar }
                    if !selecting {
                        PasteControl { provider in
                            perform {
                                try await Clipboard.paste(provider, into: history)
                                query = ""
                                favorites = false
                            }
                        }.frame(width: 156, height: 56)
                            .transition(.opacity)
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
        .background {
            HistoryTabBar(actions: selecting ? AnyView(batchBar) : nil, reduceMotion: reduceMotion)
                .frame(width: 0, height: 0)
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
        let ids = Set(targets.map(\.id))
        withAnimation(.easeOut(duration: 0.14)) {
            for item in targets { pending[item.id] = item }
            selected.removeAll()
        } completion: {
            // Only collapse this group, and only if it hasn't already been undone.
            withAnimation(layoutAnimation) {
                items.removeAll { ids.contains($0.id) && pending[$0.id] != nil }
            }
        }
        withAnimation(layoutAnimation) { selecting = false }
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
        let checked = selected.contains(item.id)
        return HStack(spacing: 12) {
            Button {
                if !selecting { preview = item }
                else if checked { selected.remove(item.id) }
                else { selected.insert(item.id) }
            } label: {
                HStack(spacing: 12) {
                    if selecting {
                        Image(systemName: checked ? "checkmark.circle.fill" : "circle")
                            .font(.title2)
                            .foregroundStyle(checked ? Color.accentColor : Color.secondary)
                            .accessibilityHidden(true)
                            .transition(.opacity)
                    }
                    summary(item)
                        .frame(maxWidth: .infinity, alignment: .leading)
                }
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .disabled(!selecting && !item.available)
            .accessibilityAddTraits(checked ? .isSelected : [])

            if !selecting {
                if item.available {
                    copyButton(item)
                } else {
                    Button("重试") { sync.restart() }.buttonStyle(.borderless).disabled(sync.mode == .off)
                }
                Image(systemName: "chevron.forward")
                    .font(.footnote.weight(.semibold)).foregroundStyle(.tertiary)
                    .accessibilityHidden(true)
            }
        }
        .animation(reduceMotion ? nil : .smooth(duration: 0.2), value: selecting)
        .swipeActions(edge: .leading, allowsFullSwipe: true) {
            if !selecting { favoriteButton(item) }
        }
        .swipeActions(edge: .trailing, allowsFullSwipe: true) {
            if !selecting {
                // A destructive swipe animates removal itself. Let stageDeletion own the row animation.
                Button("删除", systemImage: "trash") { stageDeletion([item]) }
                    .tint(.red)
            }
        }
        .contextMenu {
            if !selecting {
                copyButton(item)
                favoriteButton(item)
                Button("删除", systemImage: "trash", role: .destructive) { stageDeletion([item]) }
            }
        }
    }

    private var batchBar: some View {
        let targets = items.filter { selected.contains($0.id) }
        let unfavorited = targets.filter { !$0.favorite }
        let removeFavorites = !targets.isEmpty && unfavorited.isEmpty
        return HStack {
            Button(removeFavorites ? "取消收藏" : "收藏", systemImage: removeFavorites ? "star.slash" : "star") {
                apply {
                    try await history.setFavorite(!removeFavorites, for: removeFavorites ? targets : unfavorited)
                }
            }.disabled(targets.isEmpty)
            Spacer()
            Text("已选 \(targets.count) 条").font(.subheadline).foregroundStyle(.secondary)
            Spacer()
            Button("删除", systemImage: "trash", role: .destructive) {
                deleting = targets
            }.disabled(targets.isEmpty)
        }
        .disabled(applying)
        .padding(.horizontal, 24)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    private func apply(_ operation: @escaping @MainActor () async throws -> Void) {
        applying = true
        perform {
            defer { applying = false }
            try await operation()
            withAnimation(layoutAnimation) {
                selected.removeAll()
                selecting = false
            }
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

    private func favoriteButton(_ item: Item) -> some View {
        Button(item.favorite ? "取消收藏" : "收藏", systemImage: item.favorite ? "star.slash" : "star") {
            perform { try await history.setFavorite(!item.favorite, for: item) }
        }.tint(.orange)
    }
}

// Keep the tab bar in the layout so changing modes never moves the bottom safe area.
private struct HistoryTabBar: UIViewControllerRepresentable {
    let actions: AnyView?
    let reduceMotion: Bool

    func makeUIViewController(context: Context) -> Controller { Controller() }

    func updateUIViewController(_ controller: Controller, context: Context) {
        controller.actions = actions
        controller.updateBar(animated: !reduceMotion)
    }

    final class Controller: UIViewController {
        var actions: AnyView?
        private var overlay: (panel: UIView, controls: UIView & UIContentView)?
        private var showingActions = false

        override func viewDidAppear(_ animated: Bool) {
            super.viewDidAppear(animated)
            updateBar(animated: false)
        }

        override func viewWillDisappear(_ animated: Bool) {
            super.viewWillDisappear(animated)
            restoreBar()
        }

        func updateBar(animated: Bool) {
            guard viewIfLoaded?.window != nil, let tabs = tabBarController else { return }
            let bar = tabs.tabBar
            if let actions {
                let configuration = UIHostingConfiguration { actions }.margins(.all, 0)
                if let overlay {
                    overlay.controls.configuration = configuration
                } else {
                    // Cover the home indicator area, but keep the controls above it.
                    let panel = UIView()
                    panel.backgroundColor = .systemBackground
                    let controls = configuration.makeContentView()
                    controls.translatesAutoresizingMaskIntoConstraints = false
                    panel.addSubview(controls)
                    panel.alpha = 0
                    panel.translatesAutoresizingMaskIntoConstraints = false
                    tabs.view.addSubview(panel)
                    NSLayoutConstraint.activate([
                        panel.leadingAnchor.constraint(equalTo: tabs.view.leadingAnchor),
                        panel.trailingAnchor.constraint(equalTo: tabs.view.trailingAnchor),
                        panel.topAnchor.constraint(equalTo: bar.topAnchor),
                        panel.bottomAnchor.constraint(equalTo: tabs.view.bottomAnchor),
                        controls.leadingAnchor.constraint(equalTo: bar.leadingAnchor),
                        controls.trailingAnchor.constraint(equalTo: bar.trailingAnchor),
                        controls.topAnchor.constraint(equalTo: panel.topAnchor),
                        controls.bottomAnchor.constraint(equalTo: bar.safeAreaLayoutGuide.bottomAnchor)
                    ])
                    overlay = (panel, controls)
                }
            }

            let active = actions != nil
            guard showingActions != active, let panel = overlay?.panel else { return }
            showingActions = active
            bar.isUserInteractionEnabled = !active
            panel.isUserInteractionEnabled = active
            UIView.animate(withDuration: animated ? 0.18 : 0, delay: 0,
                           options: [.beginFromCurrentState, .curveEaseInOut, .allowUserInteraction]) {
                bar.alpha = active ? 0 : 1
                panel.alpha = active ? 1 : 0
            } completion: { [weak self] finished in
                if finished && !active && self?.showingActions == false { self?.restoreBar() }
            }
        }

        private func restoreBar() {
            guard let overlay else { return }
            tabBarController?.tabBar.alpha = 1
            tabBarController?.tabBar.isUserInteractionEnabled = true
            overlay.panel.removeFromSuperview()
            self.overlay = nil
            showingActions = false
        }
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
