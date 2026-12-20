import SwiftUI
import UniformTypeIdentifiers
import ClipCore

@MainActor
struct PasteControl: UIViewRepresentable {
    let receive: (NSItemProvider) -> Void

    final class Target: UIView {
        var receive: ((NSItemProvider) -> Void)?

        override func paste(itemProviders: [NSItemProvider]) {
            if let first = itemProviders.first { receive?(first) }
        }
    }

    func makeUIView(context: Context) -> Target {
        let target = Target()
        target.pasteConfiguration = UIPasteConfiguration(acceptableTypeIdentifiers: [
            UTType.image.identifier, UTType.plainText.identifier
        ])
        let button = UIPasteControl(configuration: UIPasteControl.Configuration())
        button.target = target
        button.translatesAutoresizingMaskIntoConstraints = false
        target.addSubview(button)
        NSLayoutConstraint.activate([
            button.centerXAnchor.constraint(equalTo: target.centerXAnchor),
            button.centerYAnchor.constraint(equalTo: target.centerYAnchor)
        ])
        return target
    }

    func updateUIView(_ view: Target, context: Context) { view.receive = receive }
}

@MainActor
enum Clipboard {
    static func paste(_ provider: NSItemProvider, into history: History) async throws {
        if let type = provider.registeredTypeIdentifiers.first(where: { UTType($0)?.conforms(to: .image) == true }) {
            let bytes: Data = try await withCheckedThrowingContinuation { continuation in
                provider.loadDataRepresentation(forTypeIdentifier: type) { data, error in
                    if let data { continuation.resume(returning: data) }
                    else { continuation.resume(throwing: error ?? ClipError.unsupportedImage) }
                }
            }
            let picture = try await Task.detached { try Picture.importing(bytes) }.value
            try await history.paste(picture: picture)
        } else {
            let text: String = try await withCheckedThrowingContinuation { continuation in
                provider.loadObject(ofClass: NSString.self) { value, error in
                    if let text = value as? String { continuation.resume(returning: text) }
                    else { continuation.resume(throwing: error ?? ClipError.invalidPayload) }
                }
            }
            try await history.paste(text: text)
        }
    }

    static func copy(_ item: Item, from history: History) async throws {
        let bytes = try await history.body(for: item)
        if item.isText {
            guard let text = String(data: bytes, encoding: .utf8) else { throw ClipError.invalidPayload }
            UIPasteboard.general.string = text
        } else {
            guard let mime = item.asset.mime, let type = UTType(mimeType: mime) else { throw ClipError.unsupportedImage }
            UIPasteboard.general.setData(bytes, forPasteboardType: type.identifier)
        }
    }
}
