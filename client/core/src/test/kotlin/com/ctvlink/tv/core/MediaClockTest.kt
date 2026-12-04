package com.ctvlink.tv.core

import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertTrue

class MediaClockTest {

    @Test
    fun startsInvalidUntilFirstWrite() {
        val c = SampleMediaClock()
        assertTrue(!c.valid)
        assertEquals(0, c.nowMs())
    }

    @Test
    fun advancesWithWrittenFrames() {
        val c = SampleMediaClock()
        c.resetTo(0)
        c.onWritten(48000)      // 1 秒
        assertEquals(1000, c.nowMs())
    }

    @Test
    fun subtractsBufferedFrames() {
        val c = SampleMediaClock()
        c.resetTo(0)
        c.onWritten(48000)      // 写了 1 秒
        c.setBufferedFrames(2400) // 缓冲里还有 50ms 没播
        assertEquals(950, c.nowMs())
    }

    @Test
    fun neverGoesNegative() {
        val c = SampleMediaClock()
        c.resetTo(0)
        c.onWritten(100)
        c.setBufferedFrames(99_999)
        assertEquals(0, c.nowMs())
    }

    @Test
    fun resetToMidStreamOffsetsTimeline() {
        val c = SampleMediaClock()
        // 中途加入：首包 sample_offset = 48000（第 1 秒处）
        c.resetTo(48000)
        assertEquals(1000, c.nowMs())
        c.onWritten(480)
        assertEquals(1010, c.nowMs())
    }

    @Test
    fun clockIsMonotonicUnderNormalWrites() {
        val c = SampleMediaClock()
        c.resetTo(0)
        var last = 0L
        repeat(100) {
            c.onWritten(240)   // 每个音频包 5ms
            val now = c.nowMs()
            assertTrue(now >= last, "clock went backwards: $now < $last")
            last = now
        }
    }
}

class PlcFillerTest {

    @Test
    fun fillProducesRequestedLength() {
        val b = PlcFiller.fill(byteCount = 480, lastSampleL = 1000, lastSampleR = -1000, fadeIn = true)
        assertEquals(480, b.size)
    }

    @Test
    fun fillIsFrameAligned() {
        // 5ms @48k 立体声 16bit = 240 帧 × 4 字节 = 960
        val b = PlcFiller.fill(960, 500, 500, fadeIn = true)
        assertEquals(960, b.size)
        assertEquals(0, 960 % 4)
    }

    @Test
    fun fillStartsNearLastSampleAndDecays() {
        val b = PlcFiller.fill(960, lastSampleL = 20000, lastSampleR = 20000, fadeIn = true)
        val first = MediaHeader.getU16(b, 0).toShort()
        // 第一个样点应接近传入的末样点（避免阶跃），并随后衰减
        assertTrue(first > 15000, "first sample too far from last: $first")

        // 1000 字节处（约 1/4 处）应明显小于起点
        val later = MediaHeader.getU16(b, 500).toShort()
        assertTrue(later < first, "waveform not decaying: $later >= $first")
    }

    @Test
    fun negativeSamplesSurviveMasking() {
        // 负样点写成 u16 后应能正确取回
        val b = PlcFiller.fill(960, lastSampleL = -12345, lastSampleR = 0, fadeIn = false)
        val l = MediaHeader.getU16(b, 0).toShort()
        assertEquals(-12345, l.toInt())
    }
}
