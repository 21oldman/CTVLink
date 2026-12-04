package com.ctvlink.tv.core

import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertNotNull
import kotlin.test.assertNull
import kotlin.test.assertTrue

/**
 * 包头 golden vector 测试。
 * hex 取自 shared/vectors/header_video_key.json 与 header_audio.json，
 * 必须与 C# 端 CTVLink.Protocol 的读写结果完全一致。
 */
class MediaHeaderTest {

    private fun hexToBytes(hex: String): ByteArray {
        require(hex.length % 2 == 0)
        return ByteArray(hex.length / 2) { i ->
            hex.substring(i * 2, i * 2 + 2).toInt(16).toByte()
        }
    }

    private fun bytesToHex(b: ByteArray): String =
        b.joinToString("") { "%02x".format(it.toInt() and 0xFF) }

    @Test
    fun parseVideoKeyframeVector() {
        val hex = "a1c7010178563412e8030000120400000000bb000102000088130000"
        val h = MediaHeader.parse(hexToBytes(hex))
        assertNotNull(h)
        assertEquals(ProtocolConstants.TYPE_VIDEO, h.type)
        assertEquals(305419896L, h.sessionId)
        assertEquals(1000L, h.seq)
        assertEquals(1042L, h.frameId)
        assertEquals(0, h.fragIdx)
        assertEquals(187, h.fragCnt)
        assertTrue(h.isKeyFrame)
        assertEquals(ProtocolConstants.CODEC_HEVC, h.codec)
        assertEquals(5000L, h.tsMs)
    }

    @Test
    fun parseAudioVector() {
        val hex = "a1c701027856341288130000201c0000000001000000000096000000"
        val h = MediaHeader.parse(hexToBytes(hex))
        assertNotNull(h)
        assertEquals(ProtocolConstants.TYPE_AUDIO, h.type)
        assertEquals(5000L, h.seq)
        assertEquals(7200L, h.frameId)  // sample_offset
        assertEquals(1, h.fragCnt)
        assertEquals(0, h.codec)
        assertEquals(150L, h.tsMs)
    }

    @Test
    fun roundTripMatchesVector() {
        val hex = "a1c7010178563412e8030000120400000000bb000102000088130000"
        val h = MediaHeader.parse(hexToBytes(hex))!!
        assertEquals(hex, bytesToHex(h.toByteArray()))
    }

    @Test
    fun rejectsWrongMagic() {
        val bad = hexToBytes("b2c7010178563412e8030000120400000000bb000102000088130000")
        assertNull(MediaHeader.parse(bad))
    }

    @Test
    fun rejectsWrongVersion() {
        val bad = hexToBytes("a1c7020178563412e8030000120400000000bb000102000088130000")
        assertNull(MediaHeader.parse(bad))
    }

    @Test
    fun rejectsShortBuffer() {
        assertNull(MediaHeader.parse(ByteArray(27)))
    }

    @Test
    fun headerSizeIs28() {
        assertEquals(28, MediaHeader.SIZE)
        assertEquals(28, MediaHeader.video(1, 2, 3, 0, 1, 2, true, 4).toByteArray().size)
    }
}
