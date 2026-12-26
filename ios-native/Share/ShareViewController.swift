import SwiftUI
import UIKit

final class ShareViewController: UIViewController {
    override func viewDidLoad() {
        super.viewDidLoad()
        guard let context = extensionContext else { return }
        let providers = context.inputItems.compactMap { $0 as? NSExtensionItem }.flatMap { $0.attachments ?? [] }
        let child = UIHostingController(rootView: SharePanel(providers: providers) {
            context.completeRequest(returningItems: nil)
        })
        addChild(child)
        child.view.frame = view.bounds
        child.view.autoresizingMask = [.flexibleWidth, .flexibleHeight]
        view.addSubview(child.view)
        child.didMove(toParent: self)
    }
}

private struct SharePanel: View {
    let providers: [NSItemProvider]
    let finish: () -> Void
    @State private var busy = false
    @State private var sent = false
    @State private var message = ""

    var body: some View {
        VStack(spacing: 20) {
            Image(systemName: sent ? "checkmark.circle.fill" : "arrow.up.to.line")
                .font(.largeTitle).foregroundStyle(Color.blue)
            Text("ClipboardSync").font(.title.bold())
            if !message.isEmpty { Text(message).multilineTextAlignment(.center) }
            if !sent {
                Button("发到电脑") {
                    guard !busy, !sent else { return }
                    busy = true
                    message = ""
                    Task {
                        defer { busy = false }
                        do {
                            let hub = MobileHub(try Vault.authorized())
                            let snapshot = try await Media.read(providers)
                            message = try await hub.send(snapshot)
                            sent = true
                        } catch { message = error.localizedDescription }
                    }
                }
                .buttonStyle(.borderedProminent).disabled(busy)
            }
            if busy { ProgressView() }
            Button(sent ? "完成" : "取消") {
                guard !busy else { return }
                busy = true
                finish()
            }.disabled(busy)
        }
        .padding(28)
    }
}
