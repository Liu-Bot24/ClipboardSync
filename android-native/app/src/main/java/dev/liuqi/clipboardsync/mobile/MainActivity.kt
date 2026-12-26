package dev.liuqi.clipboardsync.mobile

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.BitmapFactory
import android.os.Build
import android.os.Bundle
import android.util.Base64
import android.view.WindowManager
import android.widget.Toast
import androidx.activity.ComponentActivity
import androidx.activity.result.contract.ActivityResultContracts
import com.google.zxing.BinaryBitmap
import com.google.zxing.RGBLuminanceSource
import com.google.zxing.common.HybridBinarizer
import com.google.zxing.qrcode.QRCodeReader
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.material3.pulltorefresh.PullToRefreshDefaults
import androidx.compose.material3.pulltorefresh.pullToRefresh
import androidx.compose.material3.pulltorefresh.rememberPullToRefreshState
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import com.journeyapps.barcodescanner.ScanContract
import com.journeyapps.barcodescanner.ScanOptions
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter

private val Ink = Color(0xff142b46)
private val Blue = Color(0xff2254cc)
private val Paper = Color(0xffeff4fb)
private val Mint = Color(0xff9ae7c7)
private val Steel = Color(0xff546578)

class MainActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.addFlags(WindowManager.LayoutParams.FLAG_SECURE)
        setContent {
            MaterialTheme(colorScheme = lightColorScheme(primary = Blue, surface = Color.White, onSurface = Ink)) {
                Screen()
            }
        }
    }

    @OptIn(ExperimentalMaterial3Api::class)
    @Composable
    private fun Screen() {
        val vault = remember { Vault(this) }
        var credentials by remember { mutableStateOf(runCatching { vault.read() }.getOrNull()) }
        var devices by remember { mutableStateOf(emptyList<Desktop>()) }
        var entries by remember { mutableStateOf(emptyList<Row>()) }
        var message by remember { mutableStateOf("") }
        var refreshError by remember { mutableStateOf("") }
        var busy by remember { mutableStateOf(false) }
        var downloading by remember { mutableStateOf<String?>(null) }
        var pulling by remember { mutableStateOf(false) }
        val pullState = rememberPullToRefreshState()
        var online by remember { mutableStateOf(false) }
        var editing by remember { mutableStateOf(false) }
        var disconnect by remember { mutableStateOf(false) }
        var refresh by remember { mutableIntStateOf(0) }
        var foreground by remember { mutableStateOf(lifecycle.currentState.isAtLeast(Lifecycle.State.RESUMED)) }
        DisposableEffect(lifecycle) {
            val observer = LifecycleEventObserver { _, event ->
                if (event == Lifecycle.Event.ON_RESUME) foreground = true
                if (event == Lifecycle.Event.ON_PAUSE) foreground = false
            }
            lifecycle.addObserver(observer)
            onDispose { lifecycle.removeObserver(observer) }
        }
        val scope = rememberCoroutineScope()
        val profile = credentials
        val hub = remember(profile) { profile?.let { Hub(it) } }
        val localHistory = remember(profile?.url, profile?.deviceId) {
            profile?.let { LocalHistory(this, it) }
        }
        var clearThrough by remember(localHistory) { mutableStateOf<HistoryBoundary?>(null) }
        var pendingDownload by rememberSaveable(profile?.url, profile?.deviceId) { mutableStateOf<String?>(null) }
        val shared = intent.takeIf { it.action == Intent.ACTION_SEND }
        val target = profile?.target.orEmpty()
        fun name(id: String): String = when {
            id.isEmpty() -> "全部电脑"
            id == profile?.deviceId -> "本机"
            else -> devices.find { it.id == id }?.name ?: id.take(15)
        }
        fun save(p: Pairing?) {
            vault.write(p)
            credentials = p
            message = ""
            refreshError = ""
            editing = false
            if (p == null) { devices = emptyList(); entries = emptyList(); online = false }
        }
        fun perform(action: suspend () -> Unit) {
            if (busy) return
            busy = true
            message = ""
            scope.launch {
                try { action() }
                catch (e: CancellationException) { throw e }
                catch (e: Exception) {
                    if (e is java.io.IOException || (e is HubFailure && e.status == 401)) online = false
                    if (e is HubFailure && e.status == 401) { entries = emptyList(); devices = emptyList() }
                    message = e.explain()
                    if (downloading != null) Toast.makeText(this@MainActivity, message, Toast.LENGTH_LONG).show()
                }
                finally { downloading = null; busy = false }
            }
        }
        fun enroll(value: String) = perform {
            val request = runCatching { Pairing.scan(value) }.getOrElse { throw HubFailure(0, "请扫描 Hub 显示的配对码") }
            val p = withContext(Dispatchers.IO) { Hub(request).pair(android.os.Build.MODEL.take(48)) }
            save(p)

        }
        val photo = rememberLauncherForActivityResult(ActivityResultContracts.GetContent()) { uri ->
            if (uri != null) scope.launch {
                try {
                    val value = withContext(Dispatchers.IO) {
                        val opts = BitmapFactory.Options().apply { inJustDecodeBounds = true }
                        contentResolver.openInputStream(uri)?.use { BitmapFactory.decodeStream(it,null,opts) }
                        require(opts.outWidth > 0 && opts.outHeight > 0)
                        opts.inJustDecodeBounds = false
                        while (maxOf(opts.outWidth,opts.outHeight) / opts.inSampleSize.coerceAtLeast(1) > 2048)
                            opts.inSampleSize = opts.inSampleSize.coerceAtLeast(1) * 2
                        val bmp = requireNotNull(contentResolver.openInputStream(uri)?.use { BitmapFactory.decodeStream(it,null,opts) })
                        val pixels = IntArray(bmp.width * bmp.height)
                        bmp.getPixels(pixels,0,bmp.width,0,0,bmp.width,bmp.height)
                        val source = RGBLuminanceSource(bmp.width,bmp.height,pixels)
                        bmp.recycle()
                        QRCodeReader().decode(BinaryBitmap(HybridBinarizer(source))).text
                    }
                    enroll(value)
                } catch (_: Exception) { message = "未识别出配对码，请选择清晰的二维码图片" }
            }
        }
        val scanner = rememberLauncherForActivityResult(ScanContract()) { result ->
            result.contents?.let { enroll(it) }
        }
        LaunchedEffect(hub, refresh, foreground) {
            if (hub == null || profile == null || localHistory == null || !foreground) {
                pulling = false
                return@LaunchedEffect
            }
            do {
                try {
                    devices = withContext(Dispatchers.IO) { hub.devices() }
                    online = true
                    if (profile.code.isNotEmpty()) { save(profile.approved()); break }
                    // ACTION_SEND shows a confirmation and device picker, never the history list.
                    if (shared == null) {
                        val rows = withContext(Dispatchers.IO) { hub.history() }
                        entries = localHistory.visible(rows)
                    }
                    refreshError = ""
                    break
                } catch (e: CancellationException) { throw e }
                catch (e: Exception) {
                    online = false
                    if (e is HubFailure && e.status == 403 && profile.code.isNotEmpty()) delay(2200)
                    else {
                        if (e is HubFailure && e.status == 401) { entries = emptyList(); devices = emptyList() }
                        refreshError = e.explain()
                        break
                    }
                }
            } while (true)
            pulling = false
        }

        fun take(id: String? = null) = perform {
            try {
                val payload = withContext(Dispatchers.IO) { requireNotNull(hub).receive(id) }
                online = true
                put(payload)
                Toast.makeText(this@MainActivity, "已复制到本机", Toast.LENGTH_SHORT).show()
            } finally {
                // Even an empty target may have a different shared history.
                if (id == null) refresh++
            }
        }
        fun download(id: String) = perform {
            downloading = id
            withContext(Dispatchers.IO) {
                val image = HistoryImage(requireNotNull(hub).receive(id))
                try { image.saveToAlbum(this@MainActivity) }
                catch (_: SecurityException) { throw HubFailure(0, "没有保存图片的权限，请检查应用设置") }
                catch (_: java.io.IOException) { throw HubFailure(0, "保存失败，请检查手机存储空间") }
            }
            Toast.makeText(this@MainActivity, "已保存到相册", Toast.LENGTH_SHORT).show()
        }
        val storagePermission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
            val id = pendingDownload
            pendingDownload = null
            if (granted && id != null && hub != null) download(id)
            else if (!granted) message = "未获得存储权限，图片未保存。仍可点卡片复制图片。"
        }
        fun savePicture(id: String) {
            if (busy || pendingDownload != null) return
            if (Build.VERSION.SDK_INT < 29 &&
                checkSelfPermission(Manifest.permission.WRITE_EXTERNAL_STORAGE) != PackageManager.PERMISSION_GRANTED) {
                pendingDownload = id
                storagePermission.launch(Manifest.permission.WRITE_EXTERNAL_STORAGE)
            } else download(id)
        }
        fun send() = perform {
            val payload = readContent(shared)
            val status = withContext(Dispatchers.IO) { requireNotNull(hub).send(payload) }
            Toast.makeText(this@MainActivity, status, Toast.LENGTH_LONG).show()
            if (shared != null) finish() else refresh++
        }
        val canPull = shared == null && profile?.code == ""
        Box(Modifier.fillMaxSize().background(Paper).safeDrawingPadding().imePadding()
            .pullToRefresh(isRefreshing = pulling, state = pullState, enabled = canPull && !busy,
                onRefresh = { message = ""; pulling = true; refresh++ }),
            contentAlignment = Alignment.TopCenter) {
            LazyColumn(Modifier.widthIn(max = 660.dp).fillMaxSize(), contentPadding = PaddingValues(20.dp),
                verticalArrangement = Arrangement.spacedBy(12.dp)) {
                item {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Image(painterResource(R.drawable.app_icon), null, Modifier.size(36.dp).clip(RoundedCornerShape(10.dp)))
                        Spacer(Modifier.width(10.dp))
                        Text("ClipboardSync", color=Ink, fontSize=22.sp, fontWeight=FontWeight.Bold, modifier=Modifier.weight(1f))
                        if (profile != null) TextButton(onClick = { disconnect = true }, enabled = !busy) { Text("断开配对") }
                    }
                }
                if (busy && downloading == null) item { LinearProgressIndicator(Modifier.fillMaxWidth()) }
                if (message.isNotEmpty() || refreshError.isNotEmpty()) item {
                    Text(message.ifEmpty { refreshError }, color=MaterialTheme.colorScheme.error)
                    if (profile != null && !online) TextButton(onClick = { message = ""; refresh++ }) { Text("重新连接") }
                }
                if (profile == null) {
                    item {
                        Spacer(Modifier.height(42.dp))
                        Text("连接你的电脑", color=Ink, fontSize=30.sp, fontWeight=FontWeight.Bold)
                        Text("在已配对电脑上打开「配对设备」，点「添加手机」，然后扫描二维码。", color=Steel, modifier=Modifier.padding(vertical=14.dp))
                        Button(onClick = {
                            scanner.launch(ScanOptions().setDesiredBarcodeFormats(ScanOptions.QR_CODE)
                                .setCaptureActivity(PairingScannerActivity::class.java)
                                .setBeepEnabled(false).setOrientationLocked(false).setPrompt("扫描电脑上的配对码"))
                        }, enabled=!busy, modifier=Modifier.fillMaxWidth().height(56.dp)) { Text("扫码配对") }
                        TextButton(onClick={ photo.launch("image/*") }, enabled=!busy) { Text("从图片识别配对码") }
                    }
                } else if (profile.code.isNotEmpty()) {
                    item {
                        Text("请在 Hub 上确认", color=Ink, fontSize=28.sp, fontWeight=FontWeight.Bold)
                        Text(profile.code.chunked(4).joinToString(" "), fontFamily=FontFamily.Monospace, color=Blue, fontSize=34.sp)
                        Text("请核对设备名称和这 8 位数字。申请 5 分钟内有效，批准后会自动连接。", color=Steel)
                    }
                } else if (hub != null) {
                    item {
                        Text(if (online) "已连接 · " + profile.url.removePrefix("https://") else "未连接 · " + profile.url.removePrefix("https://"),
                            color=Steel, fontSize=13.sp)
                        Box {
                            TextButton(onClick={editing=true},enabled=!busy) {Text("收发对象   " + name(target) + "  ▾")}
                            DropdownMenu(expanded=editing,onDismissRequest={editing=false}) {
                                DropdownMenuItem(text={Text("全部电脑")},onClick={save(profile.approved())})
                                devices.forEach { d -> DropdownMenuItem(
                                    text={Text(d.name)}, onClick={save(profile.approved(d.id))}) }
                            }
                        }
                        if (shared != null) {
                            Text(if (shared.type?.startsWith("image/")==true) "分享一张图片" else
                                shared.getCharSequenceExtra(Intent.EXTRA_TEXT)?.take(240)?.toString().orEmpty(),
                                color=Ink,maxLines=5,overflow=TextOverflow.Ellipsis,modifier=Modifier.padding(bottom=14.dp))
                        }
                        Row(horizontalArrangement=Arrangement.spacedBy(10.dp)) {
                            Action(Modifier.weight(1f),true,if (shared != null) "确认发送" else "发到电脑",!busy) {send()}
                            if (shared == null) Action(Modifier.weight(1f),false,stringResource(R.string.receive),!busy) { take() }
                        }
                        if (shared != null) TextButton(onClick={finish()}) {Text("取消")}
                        else Text("取回最新会复制所选电脑最近同步的内容。下拉可只刷新列表。", color=Steel,
                            fontSize=13.sp, lineHeight=19.sp, modifier=Modifier.padding(top=12.dp))
                    }
                    if (shared == null) {
                        item {
                            Row(verticalAlignment=Alignment.CenterVertically) {
                                Text("最近记录",color=Ink,fontWeight=FontWeight.Bold,fontSize=19.sp,modifier=Modifier.weight(1f))
                                TextButton(onClick = {
                                    entries.firstOrNull()?.let { clearThrough = HistoryBoundary(it.id, it.date) }
                                }, enabled = !busy && entries.isNotEmpty()) { Text("清空本机记录") }
                            }
                        }
                        if (entries.isEmpty()) item { Text("暂无记录。在电脑上复制文字或图片后，下拉刷新。", color=Steel) }
                        items(entries,key={it.id}) { entry ->
                            HistoryEntry(entry, name(entry.source), hub, !busy, downloading == entry.id,
                                copy = { take(entry.id) }, download = { savePicture(entry.id) })
                        }
                    }
                }
            }
            if (canPull) PullToRefreshDefaults.Indicator(state = pullState, isRefreshing = pulling,
                modifier = Modifier.align(Alignment.TopCenter))
        }
        val boundary = clearThrough
        if (boundary != null && localHistory != null) AlertDialog(
            onDismissRequest = { clearThrough = null },
            title = { Text("清空这台手机的最近记录？") },
            text = { Text("电脑和 NAS 上的历史会保留。当前剪贴板不变，新记录仍会显示。") },
            confirmButton = { TextButton(onClick = {
                clearThrough = null
                perform {
                    withContext(Dispatchers.IO) { localHistory.clearThrough(boundary) }
                    entries = localHistory.visible(entries)
                    Toast.makeText(this@MainActivity, "已清空本机记录", Toast.LENGTH_SHORT).show()
                }
            }) { Text("清空本机记录", color = MaterialTheme.colorScheme.error) } },
            dismissButton = { TextButton(onClick = { clearThrough = null }) { Text("取消") } })
        if (disconnect) AlertDialog(
            onDismissRequest={disconnect=false},title={Text("断开这台手机？")},
            text={Text("这会删除手机上的配对信息。要撤销设备授权，请在 Hub 上移除该设备。")},
            confirmButton={TextButton(onClick={disconnect=false;save(null)}){Text("断开")}},
            dismissButton={TextButton(onClick={disconnect=false}){Text("取消")}})
    }
}

@Composable
private fun Action(modifier: Modifier, send: Boolean, label: String, enabled: Boolean, onClick: () -> Unit) {
    val foreground = if (send) Color.White else Ink
    Column(modifier.clip(RoundedCornerShape(20.dp)).background(if (send) Ink else Mint)
        .clickable(enabled=enabled,onClick=onClick).padding(18.dp)) {
        Icon(painterResource(if (send) R.drawable.send else R.drawable.receive),null,
            tint=if(send) Mint else Ink, modifier=Modifier.size(32.dp))
        Spacer(Modifier.height(22.dp))
        Text(label,fontWeight=FontWeight.Bold,fontSize=18.sp,color=foreground)
    }
}

@Composable
private fun HistoryEntry(entry: Row, device: String, hub: Hub, enabled: Boolean, downloading: Boolean,
                         copy: () -> Unit, download: () -> Unit) {
    val time = remember(entry.date) { runCatching {
        DateTimeFormatter.ofPattern("MM/dd HH:mm").withZone(ZoneId.systemDefault()).format(Instant.parse(entry.date))
    }.getOrDefault("") }
    val picture = entry.type.startsWith("image/")
    Row(Modifier.fillMaxWidth().clip(RoundedCornerShape(16.dp)).background(Color.White)
        .clickable(enabled = enabled, onClickLabel = if (picture) "复制图片" else "复制文字", onClick = copy)
        .padding(start = 16.dp, end = if (picture) 0.dp else 16.dp, top = 16.dp, bottom = 16.dp),
        verticalAlignment=Alignment.CenterVertically) {
        if (picture) {
            val thumbnail by produceState<android.graphics.Bitmap?>(null,entry.id,hub) {
                value = withContext(Dispatchers.IO) { runCatching {
                    val bytes=Base64.decode(hub.thumbnail(entry.id), Base64.DEFAULT)
                    BitmapFactory.decodeByteArray(bytes,0,bytes.size)
                }.getOrNull() }
            }
            Box(Modifier.size(54.dp).clip(RoundedCornerShape(8.dp)).background(Paper)) {
                thumbnail?.let {Image(it.asImageBitmap(),"图片缩略图",Modifier.fillMaxSize(),contentScale=ContentScale.Crop)}
            }
            Spacer(Modifier.width(12.dp))
        }
        Column(Modifier.weight(1f)) {
            Text("$device · $time",fontSize=12.sp,color=Steel,maxLines=1,overflow=TextOverflow.Ellipsis)
            Text(if(picture) "图片 · " + ((entry.size + 1023) / 1024) + " KiB" else entry.preview,
                maxLines=2,overflow=TextOverflow.Ellipsis,color=Ink,fontSize=16.sp)
        }
        if (picture) {
            TextButton(onClick = download, enabled = enabled, modifier = Modifier.sizeIn(minWidth = 64.dp, minHeight = 48.dp)) {
                if (downloading) CircularProgressIndicator(modifier = Modifier.size(18.dp), strokeWidth = 2.dp)
                else Text("下载", color = Blue, fontSize = 14.sp)
            }
        } else {
            Text("复制",color=Blue,fontSize=14.sp,modifier=Modifier.padding(start=10.dp))
        }
    }
}
