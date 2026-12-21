#if canImport(ImageIO)
import Foundation
import ImageIO
import UniformTypeIdentifiers

extension Picture {
    // Synced originals are already encoded. Do not normalize or render a full-size
    // replacement while verifying the journal or installing an incoming blob.
    static func matches(_ bytes: Data, asset: Change, checkDecoding: Bool) -> Bool {
        autoreleasepool {
            let options = [kCGImageSourceShouldCache: false] as CFDictionary
            guard let source = CGImageSourceCreateWithData(bytes as CFData, options),
                  CGImageSourceGetStatus(source) == .statusComplete,
                  let type = CGImageSourceGetType(source) as String?,
                  UTType(type)?.preferredMIMEType == asset.mime,
                  let info = CGImageSourceCopyPropertiesAtIndex(source, 0, options) as? [CFString: Any],
                  info[kCGImagePropertyPixelWidth] as? Int == asset.width,
                  info[kCGImagePropertyPixelHeight] as? Int == asset.height else { return false }
            return !checkDecoding || thumbnail(bytes, pixels: 128) != nil
        }
    }

    public static func importing(_ bytes: Data) throws -> Picture {
        guard (1...Change.imageLimit).contains(bytes.count) else { throw ClipError.invalidPayload }
        guard let source = CGImageSourceCreateWithData(bytes as CFData, nil),
              CGImageSourceGetStatus(source) == .statusComplete,
              let type = CGImageSourceGetType(source) as String?,
              let properties = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let width = properties[kCGImagePropertyPixelWidth] as? Int,
              let height = properties[kCGImagePropertyPixelHeight] as? Int,
              width > 0, height > 0, width <= 40_000_000 / height
        else { throw ClipError.unsupportedImage }
        if let mime = UTType(type)?.preferredMIMEType, Change.imageTypes.contains(mime) {
            guard thumbnail(bytes, pixels: 128) != nil else { throw ClipError.unsupportedImage }
            return Picture(data: bytes, mime: mime, width: width, height: height, normalized: false)
        }
        let png = NSMutableData()
        guard let image = thumbnail(bytes, pixels: max(width, height)),
              let target = CGImageDestinationCreateWithData(png, UTType.png.identifier as CFString, 1, nil)
        else { throw ClipError.unsupportedImage }
        CGImageDestinationAddImage(target, image, nil)
        guard CGImageDestinationFinalize(target) else { throw ClipError.unsupportedImage }
        return Picture(data: png as Data, mime: "image/png", width: image.width, height: image.height, normalized: true)
    }

    public static func thumbnail(_ bytes: Data, pixels: Int) -> CGImage? {
        guard let source = CGImageSourceCreateWithData(bytes as CFData, nil) else { return nil }
        let options: [CFString: Any] = [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceThumbnailMaxPixelSize: pixels,
            kCGImageSourceShouldCacheImmediately: true
        ]
        return CGImageSourceCreateThumbnailAtIndex(source, 0, options as CFDictionary)
    }
}
#endif
