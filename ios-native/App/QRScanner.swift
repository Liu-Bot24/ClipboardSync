import SwiftUI
import VisionKit

struct QRScanner: UIViewControllerRepresentable {
    let finish: (String?) -> Void
    func makeCoordinator() -> Coordinator { Coordinator(finish: finish) }

    func makeUIViewController(context: Context) -> DataScannerViewController {
        let scanner = DataScannerViewController(recognizedDataTypes: [.barcode(symbologies: [.qr])],
                                                recognizesMultipleItems: false, isHighlightingEnabled: true)
        scanner.delegate = context.coordinator
        do { try scanner.startScanning() }
        catch {
            // A dismissal may race this deferred callback during presentation.
            DispatchQueue.main.async { [weak scanner, weak coordinator = context.coordinator] in
                if let scanner { coordinator?.complete(nil, on: scanner) }
            }
        }
        return scanner
    }
    func updateUIViewController(_ uiViewController: DataScannerViewController, context: Context) {}
    static func dismantleUIViewController(_ controller: DataScannerViewController, coordinator: Coordinator) {
        coordinator.finish = nil
        controller.delegate = nil
        controller.stopScanning()
    }
    final class Coordinator: NSObject, DataScannerViewControllerDelegate {
        var finish: ((String?) -> Void)?
        init(finish: @escaping (String?) -> Void) { self.finish = finish }
        func complete(_ value: String?, on scanner: DataScannerViewController) {
            guard let callback = finish else { return }
            finish = nil
            scanner.delegate = nil
            scanner.stopScanning()
            callback(value)
        }
        func dataScanner(_ dataScanner: DataScannerViewController,
                         becameUnavailableWithError error: DataScannerViewController.ScanningUnavailable) {
            complete(nil, on: dataScanner)
        }
        func dataScanner(_ dataScanner: DataScannerViewController, didAdd addedItems: [RecognizedItem],
                         allItems: [RecognizedItem]) {
            for case .barcode(let barcode) in addedItems {
                guard let value = barcode.payloadStringValue else { continue }
                complete(value, on: dataScanner)
                break
            }
        }
    }
}
