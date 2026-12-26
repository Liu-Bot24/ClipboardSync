package dev.liuqi.clipboardsync.mobile

import android.app.PendingIntent
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.ImageDecoder
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.service.quicksettings.Tile
import android.service.quicksettings.TileService
import android.util.Base64
import android.widget.TextView
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.core.content.FileProvider
import androidx.core.content.IntentCompat
import androidx.core.service.quicksettings.PendingIntentActivityWrapper
import androidx.core.service.quicksettings.TileServiceCompat
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.lifecycleScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.ByteArrayOutputStream
import java.io.File
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

internal fun phoneIdentity(): java.security.KeyPair {
    val alias = "ClipboardSync.device.p256"
    val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
    val key = store.getKey(alias, null) as? java.security.PrivateKey
    if (key != null) return java.security.KeyPair(store.getCertificate(alias).publicKey, key)
    return java.security.KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore").run {
        initialize(KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_SIGN)
            .setAlgorithmParameterSpec(java.security.spec.ECGenParameterSpec("secp256r1"))
            .setDigests(KeyProperties.DIGEST_SHA256).build())
        generateKeyPair()
    }
}

internal class Vault(context: Context) {
    private val prefs = context.getSharedPreferences("device", Context.MODE_PRIVATE)
    private val alias = "ClipboardSync.mobile"
    private fun key(): SecretKey {
        val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (store.getKey(alias, null) as? SecretKey)?.let { return it }
        return KeyGenerator.getInstance("AES", "AndroidKeyStore").run {
            init(KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).build())
            generateKey()
        }
    }
    fun read(): Pairing? {
        val bytes = prefs.getString("profile", null)?.let { Base64.decode(it, Base64.NO_WRAP) } ?: return null
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, bytes.copyOfRange(0, 12)))
        return Pairing.load(String(cipher.doFinal(bytes, 12, bytes.size - 12), Charsets.UTF_8))
    }
    fun write(pairing: Pairing?) {
        if (pairing == null) {
            check(prefs.edit().clear().commit())
            return
        }
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, key())
        val bytes = cipher.iv + cipher.doFinal(pairing.save().toByteArray())
        check(prefs.edit().putString("profile", Base64.encodeToString(bytes, Base64.NO_WRAP)).commit())
    }
}

private fun Context.clipboard() = getSystemService(ClipboardManager::class.java)

internal suspend fun Context.readContent(shared: Intent? = null): Payload {
    val uri: Uri?
    val text: CharSequence?
    if (shared != null) {
        uri = if (shared.type?.startsWith("image/") == true)
            IntentCompat.getParcelableExtra(shared, Intent.EXTRA_STREAM, Uri::class.java) else null
        text = shared.getCharSequenceExtra(Intent.EXTRA_TEXT)
    } else {
        val clip = clipboard().primaryClip ?: throw HubFailure(0, "剪贴板为空，请先复制文字或图片")
        val item = clip.getItemAt(0)
        uri = item.uri
        text = item.text
    }
    if (uri == null || (!text.isNullOrEmpty() && uri.scheme != "content")) {
        if (text.isNullOrEmpty()) throw HubFailure(0, "没有可发送的文字或图片")
        return Payload("text/plain", text.toString())
    }
    if (uri.scheme != "content" || (shared != null && uri.authority == "$packageName.images"))
        throw HubFailure(0, "请使用系统相册分享图片")
    return withContext(Dispatchers.IO) {
        fun options() = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        val bmp = if (Build.VERSION.SDK_INT >= 28) {
            ImageDecoder.decodeBitmap(ImageDecoder.createSource(contentResolver, uri)) { decoder, info, _ ->
                if (info.size.width.toLong() * info.size.height > 25_000_000) throw HubFailure(413, "图片分辨率过高，请裁剪后发送")
                decoder.allocator = ImageDecoder.ALLOCATOR_SOFTWARE
            }
        } else {
            val bounds = options()
            contentResolver.openInputStream(uri)?.use { BitmapFactory.decodeStream(it, null, bounds) }
            require(bounds.outWidth.toLong() * bounds.outHeight in 1..25_000_000L)
            requireNotNull(contentResolver.openInputStream(uri)?.use { BitmapFactory.decodeStream(it) })
        }
        val stream = object : ByteArrayOutputStream() {
            override fun write(b: ByteArray, off: Int, len: Int) {
                if (len > 8_388_608 - count) throw HubFailure(413, "转换后的图片超过 8 MiB")
                super.write(b, off, len)
            }
            // Encode only the bytes written, without copying the entire PNG.
            fun encoded(): String = Base64.encodeToString(buf, 0, count, Base64.NO_WRAP)
        }
        try {
            check(bmp.compress(Bitmap.CompressFormat.PNG, 100, stream))
        } finally { bmp.recycle() }
        Payload("image/png", stream.encoded())
    }
}

internal suspend fun ComponentActivity.put(payload: Payload) {
    val clip = if (payload.isText) ClipData.newPlainText("ClipboardSync", payload.content) else withContext(Dispatchers.IO) {
        val directory = File(cacheDir, "clipboard").apply { mkdirs() }
        directory.listFiles()?.filter { it.lastModified() < System.currentTimeMillis() - 3_600_000 }?.forEach { it.delete() }
        val image = HistoryImage(payload)
        val file = File.createTempFile("clip-", "." + image.extension, directory).apply { writeBytes(image.bytes) }
        ClipData.newUri(contentResolver, "ClipboardSync", FileProvider.getUriForFile(this@put, "$packageName.images", file))
    }
    if (!lifecycle.currentState.isAtLeast(Lifecycle.State.RESUMED) || !hasWindowFocus())
        throw HubFailure(0, "已离开应用，未覆盖剪贴板")
    clipboard().setPrimaryClip(clip)
}

abstract class ClipboardTile(private val sending: Boolean) : TileService() {
    override fun onStartListening() {
        super.onStartListening()
        qsTile?.apply {
            label = getString(if (sending) R.string.send else R.string.receive)
            state = Tile.STATE_INACTIVE
            updateTile()
        }
    }
    override fun onClick() {
        super.onClick()
        unlockAndRun {
            val intent = Intent(this, QuickActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                .putExtra("send", sending)
            val pending = PendingIntentActivityWrapper(this, if (sending) 1 else 2, intent,
                PendingIntent.FLAG_UPDATE_CURRENT, false)
            TileServiceCompat.startActivityAndCollapse(this, pending)
        }
    }
}
class SendTile : ClipboardTile(true)
class ReceiveTile : ClipboardTile(false)

class QuickActivity : ComponentActivity() {
    private var started = false
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        if (savedInstanceState != null) { finish(); return }
        setContentView(TextView(this).apply {
            setPadding(56, 48, 56, 48)
            text = if (intent.getBooleanExtra("send", false)) "正在发到电脑…" else "正在取回最新内容…"
        })
    }
    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        runWhenReady(hasFocus)
    }
    override fun onPostResume() {
        super.onPostResume()
        runWhenReady(hasWindowFocus())
    }
    private fun runWhenReady(hasFocus: Boolean) {
        if (!hasFocus || started || isFinishing || !lifecycle.currentState.isAtLeast(Lifecycle.State.RESUMED)) return
        started = true
        lifecycleScope.launch {
            try {
                val pairing = Vault(this@QuickActivity).read()
                if (pairing == null || pairing.code.isNotEmpty()) {
                    startActivity(Intent(this@QuickActivity, MainActivity::class.java))
                    return@launch
                }
                val hub = Hub(pairing)
                val result = if (intent.getBooleanExtra("send", false)) {
                    val payload = readContent()
                    withContext(Dispatchers.IO) { hub.send(payload) }
                } else {
                    put(withContext(Dispatchers.IO) { hub.receive() })
                    "已复制到本机"
                }
                Toast.makeText(applicationContext, result, Toast.LENGTH_SHORT).show()
            } catch (ex: Exception) {
                Toast.makeText(applicationContext, ex.explain(), Toast.LENGTH_LONG).show()
            } finally { finish() }
        }
    }
}
