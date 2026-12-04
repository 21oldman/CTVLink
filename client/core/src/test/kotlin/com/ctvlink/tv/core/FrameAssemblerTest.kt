package com.ctvlink.tv.core

import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertNotNull
import kotlin.test.assertTrue

/**
 * 帧重组器测试。这是电视端最关键也最容易出错的逻辑：
 * 拼错了就是花屏，丢帧策略错了就是卡顿，容量控制错了就是内存暴涨。
 */
class FrameAssemblerTest {

    private fun videoHeader(
        frameId: Long,
        fragIdx: Int,
        fragCnt: Int,
        key: Boolean = false,
        ts: Long = 1000,
    ) = MediaHeader.video(
        sessionId = 1,
        seq = fragIdx.toLong(),
        frameId = frameId,
        fragIdx = fragIdx,
        fragCnt = fragCnt,
        codec = ProtocolConstants.CODEC_HEVC,
        keyFrame = key,
        tsMs = ts,
    )

    private fun collector(): Pair<FrameAssembler, MutableList<AssembledFrame>> {
        val out = mutableListOf<AssembledFrame>()
        val asm = FrameAssembler(object : FrameSink {
            override fun onFrame(frame: AssembledFrame) {
                out.add(frame)
            }
        })
        return asm to out
    }

    @Test
    fun reassemblesInOrder() {
        val (asm, out) = collector()
        val frags = listOf(byteArrayOf(1, 2, 3), byteArrayOf(4, 5), byteArrayOf(6))

        frags.forEachIndexed { i, f ->
            asm.onPacket(videoHeader(1, i, 3, key = true), f, 0, f.size, 0)
        }

        assertEquals(1, out.size)
        assertTrue(out[0].data.contentEquals(byteArrayOf(1, 2, 3, 4, 5, 6)))
        assertTrue(out[0].isKey)
        assertEquals(1L, out[0].frameId)
    }

    @Test
    fun handlesOutOfOrderFragments() {
        val (asm, out) = collector()
        val frags = listOf(byteArrayOf(10), byteArrayOf(20), byteArrayOf(30))

        // 乱序：2, 0, 1
        listOf(2, 0, 1).forEach { i ->
            asm.onPacket(videoHeader(7, i, 3), frags[i], 0, frags[i].size, 0)
        }

        assertEquals(1, out.size)
        assertTrue(out[0].data.contentEquals(byteArrayOf(10, 20, 30)))
    }

    @Test
    fun ignoresDuplicateFragments() {
        val (asm, out) = collector()
        val f = byteArrayOf(9, 9)

        asm.onPacket(videoHeader(2, 0, 2), f, 0, f.size, 0)
        asm.onPacket(videoHeader(2, 0, 2), f, 0, f.size, 0)   // 重复
        asm.onPacket(videoHeader(2, 1, 2), f, 0, f.size, 0)

        assertEquals(1, out.size)
        assertEquals(4, out[0].data.size)   // 2 + 2，没被重复计数
    }

    @Test
    fun reportsMissingFragments() {
        val (asm, _) = collector()
        asm.onPacket(videoHeader(3, 0, 4), byteArrayOf(1), 0, 1, 0)
        asm.onPacket(videoHeader(3, 2, 4), byteArrayOf(1), 0, 1, 0)

        val missing = asm.missingFragments()
        assertEquals(1, missing.size)
        assertEquals(3L, missing[0].first)
        assertEquals(listOf(1, 3), missing[0].second)
    }

    @Test
    fun dropsIncompleteFrameAfterTimeout() {
        val (asm, out) = collector()
        asm.onPacket(videoHeader(4, 0, 3), byteArrayOf(1), 0, 1, nowMs = 0)

        // 未超时：不丢弃，也不输出
        assertTrue(asm.tick(nowMs = 50).isEmpty())
        assertEquals(0, out.size)

        // 超时（默认 120ms）：丢弃，且**不**输出半帧
        val dropped = asm.tick(nowMs = 200)
        assertEquals(listOf(4L), dropped)
        assertEquals(0, out.size)
        assertEquals(1, asm.framesDropped)
    }

    @Test
    fun enforcesFrameCapacity() {
        val (asm, out) = collector()
        // maxFrames 默认 8，塞 12 个不完整帧
        repeat(12) { i ->
            asm.onPacket(videoHeader(100L + i, 0, 2), byteArrayOf(1), 0, 1, 0)
        }
        // 只保留最近 8 个，最早的被挤出
        assertTrue(asm.missingFragments().size <= 8)
        assertEquals(0, out.size)
    }

    @Test
    fun emptyFrameListWhenNothingPending() {
        val (asm, _) = collector()
        assertTrue(asm.tick(1000).isEmpty())
        assertTrue(asm.missingFragments().isEmpty())
    }
}
