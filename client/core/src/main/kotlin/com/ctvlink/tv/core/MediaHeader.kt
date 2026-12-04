package com.ctvlink.tv.core

/**
 * 媒体包 28 字节包头。偏移与 shared/protocol.md 2.1 节严格一致。
 *
 * u32 字段一律用 Long 承载（Kotlin Int 有符号，做大小比较时会出错），
 * 读写时按 0xFFFFFFFF 掩码处理。
 */
class MediaHeader(
    val type: Int,
    val sessionId: Long,
    val seq: Long,
    val frameId: Long,
    val fragIdx: Int,
    val fragCnt: Int,
    val flags: Int,
    val codec: Int,
    val tsMs: Long,
) {
    val isKeyFrame: Boolean get() = (flags and ProtocolConstants.FLAG_KEYFRAME) != 0
    val isFecRepair: Boolean get() = (flags and ProtocolConstants.FLAG_FEC_REPAIR) != 0
    val isLastFrag: Boolean get() = (flags and ProtocolConstants.FLAG_FEC_BLOCK_END) != 0

    fun writeTo(dst: ByteArray, off: Int = 0) {
        putU16(dst, off, ProtocolConstants.MAGIC)
        dst[off + 2] = ProtocolConstants.VERSION.toByte()
        dst[off + 3] = type.toByte()
        putU32(dst, off + 4, sessionId)
        putU32(dst, off + 8, seq)
        putU32(dst, off + 12, frameId)
        putU16(dst, off + 16, fragIdx)
        putU16(dst, off + 18, fragCnt)
        dst[off + 20] = flags.toByte()
        dst[off + 21] = codec.toByte()
        putU16(dst, off + 22, 0)
        putU32(dst, off + 24, tsMs)
    }

    fun toByteArray(): ByteArray {
        val b = ByteArray(SIZE)
        writeTo(b)
        return b
    }

    override fun toString(): String =
        "MediaHeader(type=$type sid=$sessionId seq=$seq fid=$frameId frag=$fragIdx/$fragCnt " +
            "key=$isKeyFrame codec=$codec ts=$tsMs)"

    companion object {
        const val SIZE = ProtocolConstants.HEADER_SIZE

        fun parse(buf: ByteArray, off: Int = 0): MediaHeader? {
            if (buf.size - off < SIZE) return null
            if (getU16(buf, off) != ProtocolConstants.MAGIC) return null
            if ((buf[off + 2].toInt() and 0xFF) != ProtocolConstants.VERSION) return null

            return MediaHeader(
                type = buf[off + 3].toInt() and 0xFF,
                sessionId = getU32(buf, off + 4),
                seq = getU32(buf, off + 8),
                frameId = getU32(buf, off + 12),
                fragIdx = getU16(buf, off + 16),
                fragCnt = getU16(buf, off + 18),
                flags = buf[off + 20].toInt() and 0xFF,
                codec = buf[off + 21].toInt() and 0xFF,
                tsMs = getU32(buf, off + 24),
            )
        }

        fun video(
            sessionId: Long, seq: Long, frameId: Long, fragIdx: Int, fragCnt: Int,
            codec: Int, keyFrame: Boolean, tsMs: Long,
        ) = MediaHeader(
            type = ProtocolConstants.TYPE_VIDEO, sessionId = sessionId, seq = seq,
            frameId = frameId, fragIdx = fragIdx, fragCnt = fragCnt,
            flags = if (keyFrame) ProtocolConstants.FLAG_KEYFRAME else 0,
            codec = codec, tsMs = tsMs,
        )

        fun audio(sessionId: Long, seq: Long, sampleOffset: Long, tsMs: Long) = MediaHeader(
            type = ProtocolConstants.TYPE_AUDIO, sessionId = sessionId, seq = seq,
            frameId = sampleOffset, fragIdx = 0, fragCnt = 1,
            flags = 0, codec = 0, tsMs = tsMs,
        )

        fun getU16(b: ByteArray, o: Int): Int =
            (b[o].toInt() and 0xFF) or ((b[o + 1].toInt() and 0xFF) shl 8)

        fun getU32(b: ByteArray, o: Int): Long =
            (getU16(b, o).toLong()) or (getU16(b, o + 2).toLong() shl 16)

        fun putU16(b: ByteArray, o: Int, v: Int) {
            b[o] = (v and 0xFF).toByte()
            b[o + 1] = ((v ushr 8) and 0xFF).toByte()
        }

        fun putU32(b: ByteArray, o: Int, v: Long) {
            b[o] = (v and 0xFF).toByte()
            b[o + 1] = ((v ushr 8) and 0xFF).toByte()
            b[o + 2] = ((v ushr 16) and 0xFF).toByte()
            b[o + 3] = ((v ushr 24) and 0xFF).toByte()
        }
    }
}
