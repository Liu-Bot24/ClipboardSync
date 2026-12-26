package dev.liuqi.clipboardsync.mobile

import android.os.Bundle
import com.journeyapps.barcodescanner.CaptureActivity
import com.journeyapps.barcodescanner.DecoratedBarcodeView

class PairingScannerActivity : CaptureActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        // CaptureActivity replaces the camera settings while reading the intent.
        // Set continuous focus afterwards, before onResume opens the camera.
        // ZXing falls back to ordinary autofocus on devices without continuous AF.
        val scanner = findViewById<DecoratedBarcodeView>(com.google.zxing.client.android.R.id.zxing_barcode_scanner)
        scanner.cameraSettings.isContinuousFocusEnabled = true
    }
}
