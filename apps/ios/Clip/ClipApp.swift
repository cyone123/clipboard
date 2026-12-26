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
    @State private var deleting: Item?
    @State private var copied: String?
    @State private var failure: String?
    @State private var revision = 0

    var body: some View {
        NavigationStack {
            List {
                ForEach(items) { item in
                    HStack(spacing: 12) {
                        NavigationLink {
                            Preview(history: history, item: item)
                                .toolbar { copyButton(item) }
                        } label: {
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
                        }.disabled(!item.available)
                        if item.available { copyButton(item) }
                        else {
                            Button("重试") { sync.restart() }.buttonStyle(.borderless).disabled(sync.mode == .off)
                        }
                    }
                    .swipeActions(edge: .leading) { favoriteButton(item) }
                    .swipeActions(allowsFullSwipe: false) {
                        // A destructive swipe removes the row before the alert is answered.
                        Button("删除", systemImage: "trash") { deleting = item }.tint(.red)
                    }
                    .contextMenu {
                        copyButton(item)
                        favoriteButton(item)
                        Button("删除", systemImage: "trash", role: .destructive) { deleting = item }
                    }
                }
            }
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
                #if DEBUG
                ToolbarItem(placement: .topBarLeading) {
                    NavigationLink { ProbeView() } label: { Label("互操作测试", systemImage: "stethoscope") }
                }
                #endif
            }
            .safeAreaInset(edge: .bottom) {
                PasteControl { provider in
                    perform {
                        try await Clipboard.paste(provider, into: history)
                        query = ""
                        favorites = false
                    }
                }.frame(width: 156, height: 56)
            }
            .task(id: Filter(query: query, favorites: favorites, revision: revision + sync.refresh)) {
                do {
                    if !query.isEmpty { try await Task.sleep(for: .milliseconds(180)) }
                    let results = try await history.items(search: query, favoritesOnly: favorites)
                    if !Task.isCancelled { items = results }
                } catch is CancellationError {} catch { failure = error.localizedDescription }
            }
            .alert("删除这条历史？", isPresented: Binding(get: { deleting != nil }, set: { if !$0 { deleting = nil } }),
                   presenting: deleting) { item in
                Button("取消", role: .cancel) {}
                Button("删除", role: .destructive) {
                    perform {
                        try await history.delete(item)
                        withAnimation { items.removeAll { $0.id == item.id } }
                    }
                }
            }
        }
        .alert("操作未完成", isPresented: Binding(get: { failure != nil }, set: { if !$0 { failure = nil } })) {
            Button("好") {}
        } message: { Text(failure ?? "") }
    }

    private struct Filter: Equatable { let query: String; let favorites: Bool; let revision: Int }

    private func perform(_ operation: @escaping @MainActor () async throws -> Void) {
        Task {
            do { try await operation(); revision += 1 }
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
