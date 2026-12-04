package com.ctvlink.tv.core

import java.io.File
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertNotNull
import kotlin.test.assertTrue

/**
 * 跨语言契约测试：读取 shared/vectors 下由 C# 侧格式定义的报文，
 * 验证 Kotlin 侧解析出的字段与期望完全一致。
 *
 * 这是"两端不会在联调时发现字段对不上"的唯一保障 —— JSON 的键名、类型、
 * 嵌套结构任何一处偏差，都会在这里失败，而不是等到插上电视才发现。
 */
class ControlCodecTest {

    private fun vectorDir(): File {
        // 测试工作目录是 client/core
        val candidates = listOf(
            File("../../shared/vectors"),
            File("../shared/vectors"),
            File("shared/vectors"),
        )
        return candidates.firstOrNull { it.isDirectory }
            ?: error("找不到 shared/vectors，工作目录=${File(".").absolutePath}")
    }

    private fun loadVector(name: String): Pair<String, Map<String, Any>> {
        val f = File(vectorDir(), name)
        assertTrue(f.exists(), "缺少向量文件 $name")
        val root = Json.parseToJsonElement(f.readText(Charsets.UTF_8)).jsonObject
        val payload = root["payload_json"]!!.jsonPrimitive.content
        val expectObj = root["expect"]!!.jsonObject
        val expect = expectObj.mapValues { (_, v) ->
            val p = v.jsonPrimitive
            when {
                p.isString -> p.content
                p.content.contains('.') -> p.content.toDouble()
                else -> p.content.toLong()
            }
        }
        return payload to expect
    }

    private fun lookup(payload: String, path: String): Any? {
        var cur: kotlinx.serialization.json.JsonElement =
            Json.parseToJsonElement(payload).jsonObject
        for (part in path.split(".")) {
            cur = (cur as? kotlinx.serialization.json.JsonObject)?.get(part) ?: return null
        }
        val p = cur.jsonPrimitive
        return when {
            p.isString -> p.content
            p.content.contains('.') -> p.content.toDouble()
            else -> p.content.toLong()
        }
    }

    @Test
    fun parsesStreamStartVector() {
        val (payload, expect) = loadVector("msg_stream_start.json")
        val msg = ControlCodec.decode(payload)
        assertNotNull(msg, "stream_start 解析失败")
        assertTrue(msg is StreamStartMessage)

        assertEquals(305419896L, msg.sessionId)
        assertEquals(3840, msg.width)
        assertEquals(2160, msg.height)
        assertEquals(30, msg.fps)
        assertEquals("hevc", msg.codec)
        assertEquals(18000, msg.bitrateKbps)
        assertEquals(30, msg.gop)
        assertEquals(47821, msg.udpPort)

        val audio = msg.audio
        assertNotNull(audio, "audio 参数丢失")
        assertEquals("pcm", audio.codec)
        assertEquals(48000, audio.rate)
        assertEquals(2, audio.ch)
        assertEquals(16, audio.bits)
        assertEquals(5, audio.packetMs)
        assertEquals(66, audio.padMs)

        // 逐条对照向量里声明的期望值，防止上面手写断言与向量脱节
        for ((k, v) in expect) {
            val actual = lookup(payload, k)
            assertEquals(v, actual, "字段 $k 与向量不一致")
        }
    }

    @Test
    fun parsesStatsVector() {
        val (payload, _) = loadVector("msg_stats.json")
        val msg = ControlCodec.decode(payload)
        assertNotNull(msg)
        assertTrue(msg is StatsMessage)

        assertEquals(29.9, msg.video.recvFps, 0.001)
        assertEquals(1, msg.video.decQueue)
        assertEquals(11.3, msg.video.decMs, 0.001)
        assertEquals(41, msg.audio.bufMs)
        assertEquals(12, msg.audio.plcPkts)
        assertEquals(3, msg.rttMs)
        assertEquals(8, msg.avDriftMs)
    }

    @Test
    fun ignoresUnknownFields() {
        val json = """{"t":"ping","t0":123,"future_field":"whatever"}"""
        val msg = ControlCodec.decode(json)
        assertNotNull(msg)
        assertTrue(msg is PingMessage)
        assertEquals(123L, msg.t0)
    }

    @Test
    fun returnsNullForUnknownType() {
        assertEquals(null, ControlCodec.decode("""{"t":"not_a_real_type"}"""))
    }

    @Test
    fun returnsNullForMalformedJson() {
        assertEquals(null, ControlCodec.decode("{not json"))
    }

    @Test
    fun encodeProducesLengthPrefixedFrame() {
        val frame = ControlCodec.encode(PingMessage(t0 = 42))
        assertTrue(frame.size > 4)
        // 前 4 字节是小端长度，等于剩余字节数
        val len = MediaHeader.getU32(frame, 0)
        assertEquals((frame.size - 4).toLong(), len)
    }
}
