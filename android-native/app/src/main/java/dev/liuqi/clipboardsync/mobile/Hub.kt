package dev.liuqi.clipboardsync.mobile

import okhttp3.HttpUrl.Companion.toHttpUrl
import okhttp3.ConnectionPool
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import org.json.JSONObject
import java.security.MessageDigest
import java.security.KeyPair
import java.security.Signature
import java.util.Base64
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.UUID
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLException
import javax.net.ssl.X509TrustManager

internal class HubFailure(val status: Int, message: String) : Exception(message)

internal class Pairing(val url: String, val pin: String, val deviceId: String = "mobile-" + UUID.randomUUID(),
                       val code: String = "", val target: String = "", val invite: String? = null) {
    fun save() = JSONObject().put("url", url).put("pin", pin).put("deviceId", deviceId)
        .put("code", code).put("target", target).toString()

    fun approved(target: String = this.target) = Pairing(url, pin, deviceId, "", target)

    companion object {
        fun scan(value: String): Pairing {
            val obj = JSONObject(value)
            require(obj.getInt("v") == 2)
            val url = obj.getString("url").toHttpUrl()
            val pin = obj.getString("pin")
            require(url.isHttps && url.username.isEmpty() && url.password.isEmpty() &&
                url.encodedPath == "/" && url.query == null && url.fragment == null &&
                pin.matches(Regex("[a-f0-9]{64}")))
            return Pairing(url.toString().trimEnd('/'), pin, invite = obj.optString("invite").ifEmpty { null })
        }
        fun load(value: String): Pairing = JSONObject(value).run {
            Pairing(getString("url"), getString("pin"), getString("deviceId"), optString("code"), optString("target"))
        }
    }
}

internal data class Desktop(val id: String, val name: String)
internal data class Row(val id: String, val source: String, val date: String, val type: String,
                        val size: Long, val preview: String)
internal class Payload(val type: String, val content: String) {
    val isText get() = type == "text/plain"
    init {
        require(type in setOf("text/plain", "image/png", "image/jpeg", "image/webp") && content.isNotEmpty())
        // UTF-8 uses at most three bytes per UTF-16 code unit (four per pair).
        // Only allocate encoded bytes if the answer is ambiguous.
        val limit = 1_048_576
        if (isText && (content.length > limit || (content.length > limit / 3 && content.toByteArray().size > limit)))
            throw HubFailure(413, "文字超过 1 MiB")
        if (!isText && content.length > 11_184_812) throw HubFailure(413, "图片超过 8 MiB")
    }
}

private val historyItemId = Regex("[A-Za-z0-9_-]{1,128}")

internal class Hub(private val settings: Pairing, private val keys: KeyPair = phoneIdentity()) {
    private fun proof(method: String, path: String, data: ByteArray): String {
        val time = System.currentTimeMillis()
        val nonce = UUID.randomUUID().toString()
        val digest = MessageDigest.getInstance("SHA-256").digest(data).joinToString("") { "%02x".format(it) }
        val message = listOf("ClipboardSync/1",settings.pin,settings.deviceId,time,nonce,method,path,digest).joinToString("\n")
        val signature = Signature.getInstance("SHA256withECDSA").run {
            initSign(keys.private)
            update(message.toByteArray())
            Base64.getEncoder().encodeToString(sign())
        }
        return "Device " + settings.deviceId + ":$time:$nonce:der:$signature"
    }
    // Trust only the exact leaf enrolled by QR. OkHttp also checks the host against SAN.
    private val trust = object : X509TrustManager {
        override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
        override fun checkClientTrusted(chain: Array<X509Certificate>, authType: String) {
            throw CertificateException()
        }
        override fun checkServerTrusted(chain: Array<X509Certificate>, authType: String) {
            val leaf = chain.firstOrNull() ?: throw CertificateException()
            leaf.checkValidity()
            val digest = MessageDigest.getInstance("SHA-256").digest(leaf.encoded)
            if (digest.joinToString("") { "%02x".format(it) } != settings.pin) throw CertificateException()
        }
    }
    private val http = OkHttpClient.Builder()
        .sslSocketFactory(SSLContext.getInstance("TLS").apply { init(null, arrayOf(trust), null) }.socketFactory, trust)
        // Retire idle sockets before the Hub's 5 s keep-alive deadline. Reads and
        // sends with a stable clientEventId can also recover from a stale socket.
        .connectionPool(ConnectionPool(4, 3, TimeUnit.SECONDS))
        .followRedirects(false).followSslRedirects(false)
        .connectTimeout(4, TimeUnit.SECONDS).callTimeout(20, TimeUnit.SECONDS).build()

    private fun call(path: String, data: JSONObject? = null): JSONObject {
        val endpoint = (settings.url + "/v1/mobile/" + path).toHttpUrl()
        val request = Request.Builder().url(endpoint)
        val bytes = data?.toString()?.toByteArray() ?: ByteArray(0)
        if (data != null) request.post(bytes.toRequestBody("application/json".toMediaType()))
        val route = endpoint.encodedPath + (endpoint.encodedQuery?.let { "?$it" } ?: "")
        request.header("Authorization", proof(if (data == null) "GET" else "POST",route,bytes))
        val client = if (path == "pair") http.newBuilder().retryOnConnectionFailure(false).build() else http
        return client.newCall(request.build()).execute().use { response ->
            if (!response.isSuccessful) throw HubFailure(response.code, when (response.code) {
                401 -> "授权已失效，请重新配对"
                403 -> "等待电脑批准"
                404 -> "没有可取回的内容，或这条历史已过期"
                410 -> "配对码已失效，请在电脑上重新生成"
                413 -> "内容过大，请选择较小的图片或文字"
                422 -> "图片格式不受支持"
                429 -> "请求过于频繁，请稍后再试"
                else -> "请求失败（" + response.code + "）"
            })
            val body = requireNotNull(response.body)
            require(body.contentLength() in 1..12_582_912)
            JSONObject(body.string())
        }
    }

    fun pair(name: String): Pairing {
        val point = keys.public.encoded.takeLast(65).toByteArray()
        require(point.size == 65 && point[0].toInt() == 4)
        val body = JSONObject().put("deviceName", name).put("deviceId",settings.deviceId)
            .put("publicKey",Base64.getEncoder().encodeToString(point))
        settings.invite?.let { body.put("invite",it) }
        val reply = call("pair", body)
        require(reply.getString("deviceId") == settings.deviceId)
        return Pairing(settings.url, settings.pin, settings.deviceId, reply.optString("code"))
    }

    fun devices(): List<Desktop> = call("devices").getJSONArray("devices").let { array ->
        List(array.length()) { i -> array.getJSONObject(i).run {
            Desktop(getString("deviceId"), optString("deviceName", getString("deviceId")))
        }}
    }

    fun history(): List<Row> = call("history").getJSONArray("events").let { array ->
        List(array.length()) { i -> array.getJSONObject(i).run {
            Row(getString("id"), getString("sourceDeviceId"), getString("createdAt"),
                getString("contentType"), optLong("byteLength"), optString("preview"))
        }}
    }

    fun send(payload: Payload, operation: String = UUID.randomUUID().toString()): String {
        val event = JSONObject().put("clientEventId", operation).put("contentType", payload.type)
            .put("content", payload.content).put("encoding", if (payload.isText) "utf8" else "base64")
        if (settings.target.isNotEmpty()) event.put("targetDeviceIds", org.json.JSONArray().put(settings.target))
        val result = call("send", event)
        return when {
            result.optString("status") == "duplicate" -> "内容已发送"
            result.optInt("forwarded") == 0 -> "已存入历史，当前没有可接收的电脑"
            else -> "已发送至 " + result.getInt("forwarded") + " 台电脑"
        }
    }

    private fun item(id: String): String {
        require(id.matches(historyItemId))
        return "items/$id"
    }

    fun receive(id: String? = null): Payload {
        val path = when {
            id != null -> item(id)
            settings.target.isEmpty() -> "latest"
            else -> "latest?sourceDeviceId=" + java.net.URLEncoder.encode(settings.target, "UTF-8")
        }
        val reply = call(path)
        if (id != null && reply.optString("id") != id) throw HubFailure(0, "记录已变化，请下拉刷新")
        return Payload(reply.getString("contentType"), reply.getString("content"))
    }

    fun thumbnail(id: String): String = call(item(id) + "/thumbnail").getString("content")
}

internal fun Exception.explain() = when (this) {
    is HubFailure -> message ?: "请求未完成"
    is SSLException -> "无法验证 Hub 证书，请核对配对码"
    is java.io.IOException -> "无法连接 Hub，请检查局域网和服务地址"
    is SecurityException -> "没有读取权限，请改用系统分享"
    else -> "无法处理此内容，请换一条再试"
}
