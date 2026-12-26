import AppKit
import ClipboardSyncCore
import SwiftUI

struct PairingView: View {
    @ObservedObject var model: AppModel
    @Environment(\.dismiss) private var dismiss
    @State private var image: NSImage?
    @State private var status = ""
    @State private var deadline = Date.distantPast
    @State private var requests = [[String:String]]()
    @State private var devices = [[String:String]]()
    @State private var candidate: DesktopPair?
    @State private var removing: [String:String]?
    @State private var busy = false
    @State private var active = true

    private func t(_ zh: String, _ en: String) -> String { model.settings.language == "en" ? en : zh }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack {
                Text(t("配对设备","Pair devices")).font(.title2.bold())
                Spacer()
                Button(t("完成","Done")) { dismiss() }.keyboardShortcut(.cancelAction)
            }
            if let pair = model.pair {
                HStack {
                    Button(t("添加手机","Add phone")) { invite(pair) }.buttonStyle(.borderedProminent).disabled(busy)
                    Button(t("导出电脑配对文件","Export pairing file")) { export(pair) }
                }
                if let image {
                    Image(nsImage:image).interpolation(.none).resizable().frame(width:215,height:215)
                        .frame(maxWidth:.infinity)
                    Text(t("用手机端扫码，单次有效，2 分钟后失效。请勿转发。","Scan in the app. One use, expires in 2 minutes. Keep private."))
                        .font(.callout).foregroundStyle(.secondary)
                }
                ScrollView {
                    VStack(alignment:.leading,spacing:10) {
                        ForEach(requests, id:\.self) { row in
                            HStack {
                                Text((row["deviceName"] ?? "") + "  " + (row["code"] ?? "")).monospacedDigit()
                                Spacer()
                                Button(t("拒绝","Deny")) { decide(pair,row,false) }
                                Button(t("允许","Allow")) { decide(pair,row,true) }
                            }
                        }
                        if !requests.isEmpty { Text(t("只允许核对一致的设备。","Check both displays before allowing.")).font(.caption) }
                        Divider()
                        ForEach(devices,id:\.self) { row in
                            HStack {
                                Text(row["deviceName"] ?? "Device").lineLimit(1)
                                Text(String((row["deviceId"] ?? "").suffix(6))).font(.caption.monospaced()).foregroundStyle(.secondary)
                                Spacer()
                                if row["deviceId"] == pair.id { Text(t("本机","This device")) }
                                else { Button(t("撤销","Revoke")) { removing = row } }
                            }
                        }
                    }.padding(.horizontal,2)
                }.frame(minHeight:110,maxHeight:185)
            } else {
                Text(t("在已配对的电脑上导出配对文件，在这里打开，再到原电脑点允许。","Export a pairing file from a trusted computer. Open it here and approve this computer there."))
                    .fixedSize(horizontal:false, vertical:true)
            }
            if !status.isEmpty { Text(status).font(.callout).textSelection(.enabled) }
            Button(t("打开电脑配对文件…","Open pairing file…")) { join() }.disabled(busy)
        }
        .padding(22).frame(width:460)
        .confirmationDialog(t("撤销该设备的访问权限？","Revoke this device?"),isPresented:Binding(
            get: { removing != nil }, set: { if !$0 { removing = nil } })) {
            if let row = removing, let pair = model.pair {
                Button(t("撤销","Revoke"),role:.destructive) {
                    run { _ = try await pair.call("/v1/pair/revoke",body:["deviceId":row["deviceId"] ?? ""]) }
                }
            }
        }
        .task {
            while !Task.isCancelled {
                if Date() >= deadline { image = nil }
                if let pair = model.pair, let reply = try? await pair.call("/v1/pair/list") {
                    func rows(_ key:String) -> [[String:String]] {
                        (reply[key] as? [[String:Any]] ?? []).map { $0.compactMapValues { $0 as? String } }
                    }
                    requests = rows("pending")
                    let next = rows("devices")
                    if image != nil && next.count > devices.count { image = nil; status = t("设备已配对","Device paired") }
                    devices = next
                }
                if let joining = candidate, let response = try? await joining.call("/health"), response["status"] as? String == "ok" {
                    guard !Task.isCancelled else { return }
                    do { try model.join(joining); candidate = nil; status = t("已配对","Paired") }
                    catch { status = error.localizedDescription }
                }
                try? await Task.sleep(nanoseconds:2_000_000_000)
            }
        }
        .onDisappear {
            active = false
            if let pair = model.pair, image != nil { Task { _ = try? await pair.call("/v1/pair/cancel",body:[:]) } }
        }
    }

    private func run(_ action: @escaping @MainActor () async throws -> Void) {
        busy = true
        status = ""
        Task { @MainActor in
            defer { busy = false }
            do { try await action() } catch { status = error.localizedDescription }
        }
    }

    private func invite(_ pair: DesktopPair) {
        run {
            let reply = try await pair.call("/v1/pair/invite",body:[:])
            guard active else { _ = try? await pair.call("/v1/pair/cancel",body:[:]); return }
            guard let value = reply["qr"] as? String, let bytes = Data(base64Encoded:value), let qr = NSImage(data:bytes) else {
                throw PairingError.invalid
            }
            deadline = Date().addingTimeInterval(120)
            image = qr
        }
    }

    private func decide(_ pair: DesktopPair,_ row: [String:String],_ allow: Bool) {
        run { _ = try await pair.call("/v1/pair/decide",body:["action":allow ? "allow":"deny","requestId":row["requestId"] ?? ""]) }
    }

    private func export(_ pair: DesktopPair) {
        let panel = NSSavePanel()
        panel.nameFieldStringValue = "ClipboardSync.clipboardsync"
        if panel.runModal() == .OK, let url = panel.url {
            do { try JSONEncoder().encode(pair.binding).write(to:url,options:.atomic) }
            catch { status = error.localizedDescription }
        }
    }

    private func join() {
        let panel = NSOpenPanel()
        panel.allowsMultipleSelection = false
        guard panel.runModal() == .OK, let url = panel.url else { return }
        run {
            guard (try url.resourceValues(forKeys:[.fileSizeKey]).fileSize ?? 0) <= 4096 else { throw PairingError.invalid }
            let joining = try model.candidate(Data(contentsOf:url))
            let result = try await joining.call("/v1/pair/request",body:joining.profile)
            guard active else { return }
            candidate = joining
            if let code = result["code"] as? String {
                status = t("请在原电脑核对并允许 · ","Approve on the other computer · ") + code
            }
        }
    }
}
