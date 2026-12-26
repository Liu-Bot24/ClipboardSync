import ClipboardSyncCore
import ImageIO
import Photos
import UniformTypeIdentifiers

/// Both actions use the full history item. Photos and the pasteboard accept
/// concrete PNG/JPEG data, without passing a file URL or the card thumbnail.
struct HistoryImage: Sendable {
    let data: Data
    let type: UTType

    static func load(_ event: ClipboardEvent) async throws -> HistoryImage {
        guard event.isImage, let bytes = event.payloadData,
              let source = CGImageSourceCreateWithData(bytes as CFData, nil),
              let actual = CGImageSourceGetType(source) as String?,
              CGImageSourceGetStatus(source) == .statusComplete,
              let props = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let w = props[kCGImagePropertyPixelWidth] as? Int,
              let h = props[kCGImagePropertyPixelHeight] as? Int,
              w > 0, h > 0, w <= 25_000_000 / h else {
            throw MobileFailure("图片无法读取，请刷新后重试")
        }
        if actual == UTType.png.identifier { return HistoryImage(data: bytes, type: .png) }
        if actual == UTType.jpeg.identifier { return HistoryImage(data: bytes, type: .jpeg) }

        // WebP isn't universally supported by paste targets or the photo library.
        let options: [CFString: Any] = [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceThumbnailMaxPixelSize: max(w, h)
        ]
        let output = NSMutableData()
        guard actual == UTType.webP.identifier,
              let image = CGImageSourceCreateThumbnailAtIndex(source, 0, options as CFDictionary),
              let writer = CGImageDestinationCreateWithData(output, UTType.png.identifier as CFString, 1, nil) else {
            throw MobileFailure("无法转换此图片")
        }
        CGImageDestinationAddImage(writer, image, nil)
        guard CGImageDestinationFinalize(writer) else { throw MobileFailure("图片转换失败") }
        return HistoryImage(data: output as Data, type: .png)
    }

    enum PermissionError: Error { case denied, restricted }

    func saveToPhotos() async throws {
        let status = await PHPhotoLibrary.requestAuthorization(for: .addOnly)
        switch status {
        case .authorized, .limited: break
        case .denied: throw PermissionError.denied
        default: throw PermissionError.restricted
        }
        try Task.checkCancellation()
        try await PHPhotoLibrary.shared().performChanges {
            let options = PHAssetResourceCreationOptions()
            options.uniformTypeIdentifier = type.identifier
            PHAssetCreationRequest.forAsset().addResource(with: .photo, data: data, options: options)
        }
    }
}
