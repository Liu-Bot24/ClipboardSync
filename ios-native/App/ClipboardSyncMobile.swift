import SwiftUI
import VisionKit
import PhotosUI
import CoreImage
import AVFoundation
import ClipboardSyncCore

@main
struct ClipboardSyncMobile: App {
    var body: some Scene {
        WindowGroup { ClipboardHome() }
    }
}

private let ink = Color(red: 0.078, green: 0.169, blue: 0.275)
private let mint = Color(red: 0.604, green: 0.906, blue: 0.780)
private let paper = Color(red: 0.937, green: 0.957, blue: 0.984)

private struct ClipboardHome: View {
    @Environment(\.scenePhase) private var phase
    @State private var profile: Enrollment?
    @State private var hub: MobileHub?
    @State private var devices = [Computer]()
    @State private var rows = [HistoryRow]()
    @State private var revision = 0
    @State private var runningRefresh: Task<Void, Never>?
    @State private var photo: PhotosPickerItem?
    @State private var showScanner = false
    @State private var forget = false
    @State private var message = ""
    @State private var busy = false
    @State private var online = false
    @State private var confirmClear = false
    @State private var photoDenied = false
    @State private var downloading: String?
    @State private var feedback: Feedback?

    private struct Feedback: Identifiable {
        let id = UUID()
        let text: String
    }

    var body: some View {
        ScrollView {
            LazyVStack(alignment: .leading, spacing: 14) {
                HStack {
                    Image(systemName: "arrow.left.arrow.right.square.fill")
                        .font(.largeTitle).foregroundStyle(ink)
                    Text("ClipboardSync").font(.title2.bold())
                    Spacer()
                    if profile != nil {
                        Button("断开配对") { forget = true }.font(.subheadline).disabled(busy)
                    }
                }
                if busy && downloading == nil { ProgressView().frame(maxWidth: .infinity) }
                if !message.isEmpty { Text(message).font(.callout).foregroundStyle(.secondary) }
                if let profile, let hub {
                    if profile.code.isEmpty { connected(profile, hub) }
                    else {
                        Text("请在 Hub 上确认").font(.title.bold())
                        Text(profile.code.prefix(4) + " " + profile.code.suffix(4))
                            .font(.largeTitle.monospacedDigit()).foregroundStyle(.blue)
                        Text("请核对设备名称和这 8 位数字。申请 5 分钟内有效，批准后会自动连接。")
                        Button("检查授权") { revision += 1 }
                    }
                } else { onboarding }
            }
            .padding(20).frame(maxWidth: 660)
        }
        .frame(maxWidth: .infinity).background(paper.ignoresSafeArea())
        .foregroundStyle(ink).preferredColorScheme(.light)
        .overlay(alignment: .bottom) {
            if let feedback {
                Text(feedback.text).font(.callout.weight(.medium)).foregroundStyle(.white)
                    .multilineTextAlignment(.center)
                    .padding(.horizontal, 20).padding(.vertical, 12)
                    .background(ink, in: RoundedRectangle(cornerRadius: 18))
                    .padding().allowsHitTesting(false)
                    .task(id: feedback.id) {
                        UIAccessibility.post(notification: .announcement, argument: feedback.text)
                        try? await Task.sleep(nanoseconds: 2_600_000_000)
                        if self.feedback?.id == feedback.id && !Task.isCancelled { self.feedback = nil }
                    }
            }
        }
        .overlay { if phase != .active { paper.ignoresSafeArea() } }
        .onAppear {
            do { apply(try Vault.read()) } catch { message = error.localizedDescription }
        }
        .onChange(of: phase) { _ in
            runningRefresh?.cancel()
            revision += 1
        }
        .onDisappear { runningRefresh?.cancel() }
        .task(id: revision) { await refresh() }
        .refreshable { await refresh() }
        .alert("没有添加照片的权限", isPresented: $photoDenied) {
            Button("取消", role: .cancel) {}
            Button("去设置") {
                if let url = URL(string: UIApplication.openSettingsURLString) { UIApplication.shared.open(url) }
            }
        } message: { Text("请在设置中允许 ClipboardSync 添加照片，然后重新点「下载」。") }
        .confirmationDialog("断开这台设备？", isPresented: $forget) {
            Button("移除本机配对", role: .destructive) {
                do { try Vault.save(nil); apply(nil) } catch { message = error.localizedDescription }
            }
        } message: { Text("要撤销设备授权，请在 Hub 上移除该设备。") }
        .sheet(isPresented: $showScanner) {
            NavigationStack {
                QRScanner { value in
                    guard showScanner else { return }
                    showScanner = false
                    if let value { enroll { value } }
                    else { message = "无法启动相机，请从图片识别配对码" }
                }
                .navigationTitle("扫描 Hub 配对码").navigationBarTitleDisplayMode(.inline)
                .toolbar { Button("取消") { showScanner = false } }
            }
        }
    }

    @ViewBuilder private var onboarding: some View {
        Text("连接你的电脑").font(.largeTitle.bold()).padding(.top, 32)
        Text("在已配对电脑上打开「配对设备」，点「添加手机」，然后扫描二维码。").foregroundStyle(.secondary)
        Button {
            guard !busy, !showScanner, profile == nil else { return }
            busy = true
            message = ""
            Task { @MainActor in
                defer { busy = false }
                if DataScannerViewController.isSupported,
                   await AVCaptureDevice.requestAccess(for: .video), DataScannerViewController.isAvailable {
                    if profile == nil { showScanner = true }
                } else {
                    message = "相机不可用，请从图片识别配对码"
                }
            }
        } label: {
            Label("扫码配对", systemImage: "qrcode.viewfinder").bold().frame(maxWidth: .infinity).padding(8)
        }.buttonStyle(.borderedProminent).disabled(busy)
        PhotosPicker("从图片识别配对码",selection:$photo,matching:.images)
            .disabled(busy)
            .onChange(of:photo) { item in
                guard let item else { return }
                photo = nil
                enroll {
                    guard let data = try? await item.loadTransferable(type: Data.self) else { return nil }
                    return await Self.pairingCode(in: data)
                }
            }
    }

    @ViewBuilder private func connected(_ profile: Enrollment, _ hub: MobileHub) -> some View {
        Text((online ? "已连接 · " : "未连接 · ") + profile.url.replacingOccurrences(of: "https://", with: ""))
            .font(.footnote).foregroundStyle(.secondary)
        Menu {
            Button("全部电脑") { select("") }
            ForEach(devices) { computer in Button(computer.deviceName) { select(computer.id) } }
        } label: {
            Label("收发对象   " + name(profile.target), systemImage: "chevron.up.chevron.down").font(.subheadline.bold())
        }.disabled(busy)
        HStack(spacing: 10) {
            action("发到电脑", icon: "arrow.up.to.line", sending: true) {
                perform { try await ClipboardActions.send(hub) }
            }
            action("取回最新", icon: "arrow.down.to.line", sending: false) {
                perform(refreshOnFailure: true) { try await ClipboardActions.receive(hub) }
            }
        }
        Text("取回最新会复制所选电脑最近同步的内容。下拉可只刷新列表。")
            .font(.footnote).foregroundStyle(.secondary)
        HStack {
            Text("最近记录").font(.title3.bold())
            Spacer()
            Button("清空", role: .destructive) { confirmClear = true }
                .frame(minHeight: 44).disabled(rows.isEmpty || busy)
                .confirmationDialog("清空这台设备的最近记录？", isPresented: $confirmClear, titleVisibility: .visible) {
                    Button("清空本机记录", role: .destructive) {
                        guard let first = rows.first else { return }
                        profile.localHistory.clear(through: first.id, createdAt: first.createdAt)
                        rows.removeAll()
                        feedback = Feedback(text: "已清空本机记录")
                    }
                    Button("取消", role: .cancel) {}
                } message: { Text("电脑和 NAS 上的历史会保留。当前剪贴板不变，新记录仍会显示。") }
        }.padding(.top, 10)
        if rows.isEmpty { Text("暂无记录。在电脑上复制文字或图片后，下拉刷新。").foregroundStyle(.secondary) }
        ForEach(rows) { row in
            HistoryCard(row: row, subtitle: name(row.sourceDeviceId) + " · " + date(row.createdAt),
                        downloading: downloading == row.id,
                        copy: { perform { try await ClipboardActions.receive(hub, id: row.id) } },
                        download: { download(hub, row: row) }) {
                Thumbnail(hub: hub, id: row.id)
            }
            .disabled(busy)
        }
    }

    private func action(_ label: String, icon: String, sending: Bool, callback: @escaping () -> Void) -> some View {
        Button(action: callback) {
            VStack(alignment: .leading, spacing: 20) {
                Image(systemName: icon).font(.title).foregroundStyle(sending ? mint : ink)
                Text(label).font(.headline).foregroundStyle(sending ? .white : ink)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(18).background(sending ? ink : mint, in: RoundedRectangle(cornerRadius: 20))
        }.buttonStyle(.plain).disabled(busy)
    }

    private func name(_ id: String) -> String {
        if id.isEmpty { return "全部电脑" }
        if id == profile?.deviceId { return "本机" }
        return devices.first { $0.id == id }?.deviceName ?? String(id.prefix(15))
    }

    @MainActor private static let historyDateParser: ISO8601DateFormatter = {
        let parser = ISO8601DateFormatter()
        parser.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return parser
    }()

    @MainActor private func date(_ value: String) -> String {
        Self.historyDateParser.date(from: value)?.formatted(date: .abbreviated, time: .shortened) ?? ""
    }

    private func apply(_ next: Enrollment?) {
        profile = next
        hub = next.map { MobileHub($0) }
        if next == nil { clearConnection() }
        message = ""
        revision += 1
    }

    private func clearConnection() {
        // A response already in flight must not restore rows after a 401.
        runningRefresh?.cancel()
        online = false
        rows = []
        devices = []
    }

    private func select(_ target: String) {
        guard var next = profile else { return }
        next.target = target
        do { try Vault.save(next); apply(next) } catch { message = error.localizedDescription }
    }

    private func perform(refreshOnFailure: Bool = false, _ operation: @escaping @MainActor () async throws -> String) {
        guard !busy else { return }
        busy = true
        message = ""
        Task { @MainActor in
            defer { busy = false }
            do {
                let result = try await operation()
                if !result.isEmpty { feedback = Feedback(text: result) }
                revision += 1
            } catch {
                if error is URLError { online = false }
                if case EnrollmentFailure.expired = error { clearConnection() }
                feedback = Feedback(text: error.localizedDescription)
                if refreshOnFailure { revision += 1 }
            }
        }
    }

    private func download(_ api: MobileHub, row: HistoryRow) {
        guard !busy, row.contentType.hasPrefix("image/") else { return }
        busy = true
        downloading = row.id
        feedback = nil
        Task { @MainActor in
            defer { downloading = nil; busy = false }
            do {
                let event = try await api.receive(row.id)
                guard event.id == row.id, hub === api else { throw MobileFailure("记录已变化，请重新下载") }
                let image = try await HistoryImage.load(event)
                try await image.saveToPhotos()
                feedback = Feedback(text: "已保存到相册")
            } catch HistoryImage.PermissionError.denied {
                photoDenied = true
            } catch HistoryImage.PermissionError.restricted {
                feedback = Feedback(text: "此设备限制了添加照片")
            } catch {
                if error is URLError { online = false }
                if case EnrollmentFailure.expired = error { clearConnection() }
                feedback = Feedback(text: "下载失败 · " + error.localizedDescription)
            }
        }
    }

    private nonisolated static func pairingCode(in data: Data) async -> String? {
        guard let image = CIImage(data: data),
              let detector = CIDetector(ofType: CIDetectorTypeQRCode, context: nil,
                                        options: [CIDetectorAccuracy: CIDetectorAccuracyHigh]),
              let code = detector.features(in: image).first as? CIQRCodeFeature else { return nil }
        return code.messageString
    }

    private func enroll(_ readCode: @escaping @MainActor () async -> String?) {
        guard profile == nil, !showScanner else { return }
        // Reserve the action before loading an iCloud image or reading its QR code.
        perform {
            guard let value = await readCode() else { message = "未识别出配对码"; return "" }
            guard profile == nil else { return "" }
            let api = MobileHub(try Enrollment.scan(value))
            let next = try await api.pair(name: UIDevice.current.model)
            guard profile == nil else { return "" }
            try Vault.save(next)
            apply(next)
            return ""
        }
    }

    private func refresh() async {
        guard !Task.isCancelled, phase == .active, let api = hub, let profile else { return }
        // SwiftUI can cancel the pull gesture while its history request is still valid.
        // The screen owns one refresh, including the wait for pairing approval.
        runningRefresh?.cancel()
        let startRevision = revision
        let job = Task { @MainActor in
            await load(api, profile: profile, startRevision: startRevision)
        }
        runningRefresh = job
        await job.value
        if runningRefresh == job { runningRefresh = nil }
    }

    private func load(_ api: MobileHub, profile initial: Enrollment, startRevision: Int) async {
        var current = initial
        func isCurrent() -> Bool {
            !Task.isCancelled && startRevision == revision && hub === api
        }
        if !online { message = "" }
        while isCurrent() {
            do {
                let peers = try await api.devices()
                guard isCurrent() else { return }
                if !current.code.isEmpty {
                    current.code = ""
                    try Vault.save(current)
                    profile = current
                }
                devices = peers
                let history = try await api.history()
                guard isCurrent() else { return }
                rows = current.localHistory.visible(history, newestFirst: true, id: \.id, createdAt: \.createdAt)
                online = true
                return
            } catch {
                guard isCurrent() else { return }
                online = false
                if !current.code.isEmpty, case EnrollmentFailure.pending = error {
                    try? await Task.sleep(nanoseconds: 2_000_000_000)
                } else {
                    if case EnrollmentFailure.expired = error { clearConnection() }
                    message = error.localizedDescription
                    return
                }
            }
        }
    }
}

private extension Enrollment {
    var localHistory: LocalHistory { LocalHistory(hubURL: url, deviceID: deviceId) }
}

private struct Thumbnail: View {
    let hub: MobileHub
    let id: String
    @State private var image: UIImage?
    var body: some View {
        ZStack {
            if let image { Image(uiImage: image).resizable().scaledToFill() }
            else { Image(systemName: "photo") }
        }
        .frame(width: 54, height: 54).background(paper).clipShape(RoundedRectangle(cornerRadius: 9))
        .task(id: id) {
            if let data = try? await hub.thumbnail(id) { image = UIImage(data: data) }
        }
    }
}
