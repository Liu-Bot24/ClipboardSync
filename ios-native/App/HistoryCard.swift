import SwiftUI

struct HistoryCard<Thumbnail: View>: View {
    let row: HistoryRow
    let subtitle: String
    let downloading: Bool
    let copy: () -> Void
    let download: () -> Void
    @ViewBuilder let thumbnail: () -> Thumbnail

    private var isPicture: Bool { row.contentType.hasPrefix("image/") }

    var body: some View {
        ZStack(alignment: .trailing) {
            Button(action: copy) {
                HStack(spacing: 12) {
                    if isPicture { thumbnail() }
                    VStack(alignment: .leading, spacing: 5) {
                        Text(subtitle)
                            .font(.caption.monospacedDigit()).foregroundStyle(.secondary).lineLimit(1)
                        Text(isPicture ? "图片 · \((row.byteLength + 1023) / 1024) KiB" : row.preview ?? "")
                            .lineLimit(2).multilineTextAlignment(.leading)
                    }
                    Spacer(minLength: 0)
                    if isPicture {
                        Text("下载").font(.subheadline).hidden().accessibilityHidden(true)
                    } else {
                        Text("复制").font(.subheadline).foregroundStyle(.blue)
                    }
                }
                .padding(16)
                .frame(maxWidth: .infinity, alignment: .leading)
                .contentShape(Rectangle())
            }
            .accessibilityHint(isPicture ? "复制图片到剪贴板" : "复制文字到剪贴板")
            if isPicture {
                Button(action: download) {
                    Group {
                        if downloading { ProgressView() }
                        else { Text("下载").font(.subheadline).foregroundStyle(.blue) }
                    }
                    .padding(.horizontal, 16)
                    .frame(minWidth: 56, minHeight: 48)
                    .contentShape(Rectangle())
                }
                .accessibilityLabel(downloading ? "正在保存图片" : "下载到相册")
            }
        }
        .buttonStyle(.plain)
        .background(.white, in: RoundedRectangle(cornerRadius: 16))
    }
}
