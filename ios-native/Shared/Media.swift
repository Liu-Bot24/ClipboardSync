import UIKit
import ImageIO
import UniformTypeIdentifiers
import ClipboardSyncCore

/// The pasteboard stays on the main actor. Serialize expensive bitmap work
/// separately, so a simultaneous shortcut doesn't double the working set.
actor ClipboardImageEncoder {
    static let shared = ClipboardImageEncoder()

    func encode(_ image: UIImage) throws -> ClipboardSnapshot? {
        try Task.checkCancellation()
        return try autoreleasepool {
            // Re-encode pixels, never upload source metadata. Leave rotated,
            // animated and nonstandard representations on ImageIO's transform path.
            if image.imageOrientation == .up, image.images == nil, let pixels = image.cgImage,
               pixels.bitsPerComponent == 8, pixels.colorSpace?.name == CGColorSpace.sRGB {
                guard pixels.width > 0, pixels.height > 0, pixels.width <= 25_000_000 / pixels.height else {
                    throw MobileFailure("请选用 2500 万像素以内的图片")
                }
                if let png = UIImage(cgImage: pixels).pngData() {
                    // The previous normalization can make a borderline image fit.
                    if png.count <= 8_388_608 { return .png(png) }
                    return try Media.png(png)
                }
            }
            guard let data = image.pngData() else { return nil }
            return try Media.png(data)
        }
    }
}

enum Media {
    static func png(_ data: Data) throws -> ClipboardSnapshot {
        guard let source = CGImageSourceCreateWithData(data as CFData, nil),
              let props = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let w = props[kCGImagePropertyPixelWidth] as? Int, let h = props[kCGImagePropertyPixelHeight] as? Int,
              h > 0, w > 0, w <= 25_000_000 / h else { throw MobileFailure("请选用 2500 万像素以内的图片") }
        let options: [CFString: Any] = [
            kCGImageSourceCreateThumbnailFromImageAlways: true, kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceThumbnailMaxPixelSize: max(w, h)
        ]
        guard let image = CGImageSourceCreateThumbnailAtIndex(source, 0, options as CFDictionary),
              let png = UIImage(cgImage: image).pngData() else { throw MobileFailure("无法读取图片") }
        guard png.count <= 8_388_608 else { throw MobileFailure("转换后超过 8 MiB，请裁剪后重试") }
        return .png(png)
    }

    static func read(_ providers: [NSItemProvider]) async throws -> ClipboardSnapshot {
        for type in [UTType.image, .url, .plainText] {
            guard let provider = providers.first(where: { $0.hasItemConformingToTypeIdentifier(type.identifier) }) else { continue }
            let data: Data = try await withCheckedThrowingContinuation { continuation in
                provider.loadDataRepresentation(forTypeIdentifier: type.identifier) { data, _ in
                    if let data { continuation.resume(returning: data) }
                    else { continuation.resume(throwing: MobileFailure("内容不可用，请尝试直接分享")) }
                }
            }
            if type == .image { return try png(data) }
            if type == .url, let url = URL(dataRepresentation: data, relativeTo: nil), !url.isFileURL {
                return .text(url.absoluteString)
            }
            if type == .plainText, let text = String(data: data, encoding: .utf8), !text.isEmpty {
                return .text(text)
            }
        }
        throw MobileFailure("请选择文字、网页或图片")
    }
}
