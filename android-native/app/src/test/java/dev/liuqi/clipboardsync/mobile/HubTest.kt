package dev.liuqi.clipboardsync.mobile

import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.tls.HandshakeCertificates
import okhttp3.tls.HeldCertificate
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import java.security.MessageDigest
import java.util.UUID
import javax.net.ssl.SSLException

class HubTest {
    @Test fun textLimitsMatchEncodedBytesIncludingNonBmpAndMalformedInput() {
        val limit = 1_048_576
        for (atom in listOf("a", "é", "字", "🧩", "\uD800", "测🚲\n")) {
            val boundary = limit / atom.toByteArray().size
            for (count in listOf(limit / 3, limit / 3 + 1, boundary, boundary + 1)) {
                val text = atom.repeat(count)
                if (text.toByteArray().size <= limit) {
                    assertSame(text, Payload("text/plain", text).content)
                } else {
                    assertEquals(413, assertThrows(HubFailure::class.java) { Payload("text/plain", text) }.status)
                }
            }
        }
        assertThrows(IllegalArgumentException::class.java) { Payload("text/plain", "") }
    }

    @Test fun acceptsOnlyVersionedHttpsOrigins() {
        val input = JSONObject().put("v",2).put("pin","b".repeat(64))
        for (url in listOf("http://host:8788", "https://user@host:8788", "https://host/a", "https://host/#fragment")) {
            assertThrows(IllegalArgumentException::class.java) { Pairing.scan(input.put("url", url).toString()) }
        }
        val p = Pairing.scan(input.put("url", "https://host:8788").toString())
        assertEquals(p.url, Pairing.load(p.save()).url)
        assertThrows(HubFailure::class.java) { Payload("text/plain","字".repeat(500_000)) }
    }

    @Test fun pinnedHttpsDoesNotFollowRedirectsAndPreservesSelection() {
        val cert = HeldCertificate.Builder().addSubjectAlternativeName("127.0.0.1").build()
        val tls = HandshakeCertificates.Builder().heldCertificate(cert).build()
        val pin = MessageDigest.getInstance("SHA-256").digest(cert.certificate.encoded).joinToString("") { "%02x".format(it) }
        MockWebServer().use { server ->
            server.useHttps(tls.sslSocketFactory(), false)
            server.start(java.net.InetAddress.getByName("127.0.0.1"), 0)
            val origin = "https://127.0.0.1:" + server.port
            val id = "mobile-" + UUID.randomUUID()
            val keys = java.security.KeyPairGenerator.getInstance("EC").apply {
                initialize(java.security.spec.ECGenParameterSpec("secp256r1"))
            }.generateKeyPair()
            val client = Hub(Pairing(origin, pin, id, target = "main-pc"),keys)
            assertThrows(SSLException::class.java) { Hub(Pairing(origin, "0".repeat(64)),keys).devices() }
            assertEquals(0, server.requestCount)
            server.enqueue(MockResponse().setBody("""{"forwarded":1,"status":"stored"}"""))
            client.send(Payload("text/plain", "你好"),"local-copy")
            val sent = server.takeRequest()
            assertEquals("/v1/mobile/send", sent.path)
            assertTrue(sent.getHeader("Authorization")!!.startsWith("Device $id:"))
            assertEquals("main-pc", JSONObject(sent.body.readUtf8()).getJSONArray("targetDeviceIds").getString(0))
            server.enqueue(MockResponse().setBody("""{"contentType":"text/plain","content":"test"}"""))
            assertEquals("test", client.receive().content)
            assertEquals("/v1/mobile/latest?sourceDeviceId=main-pc",server.takeRequest().path)
            server.enqueue(MockResponse().setBody("""{"id":"pic","contentType":"image/png","content":"aW1hZ2U="}"""))
            assertEquals("aW1hZ2U=", client.receive("pic").content)
            assertEquals("/v1/mobile/items/pic", server.takeRequest().path)
            for (item in listOf("..", "../pic", "", "x".repeat(129), "a?b", "abc\n")) {
                assertThrows(IllegalArgumentException::class.java) { client.receive(item) }
                assertThrows(IllegalArgumentException::class.java) { client.thumbnail(item) }
            }
            server.enqueue(MockResponse().setBody("""{"id":"different","contentType":"text/plain","content":"stale"}"""))
            assertThrows(HubFailure::class.java) { client.receive("pic") }
            assertEquals("/v1/mobile/items/pic", server.takeRequest().path)
            server.enqueue(MockResponse().setResponseCode(302).addHeader("Location","https://example.org/"))
            assertEquals(302,assertThrows(HubFailure::class.java) {client.history()}.status)
            server.enqueue(MockResponse().setResponseCode(401))
            assertEquals(401,assertThrows(HubFailure::class.java) {client.receive()}.status)
        }
    }
}
