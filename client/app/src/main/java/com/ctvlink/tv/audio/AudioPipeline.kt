package com.ctvlink.tv.audio

import com.ctvlink.tv.core.MediaHeader
import com.ctvlink.tv.core.PlcFiller
import com.ctvlink.tv.core.ProtocolConstants
import com.ctvlink.tv.core.SampleMediaClock

/**
 * 音频管线：序号检测 → 丢包补静音 → 写入 AudioTrack。
 *
 * 这是设计文档 5.3.3 的落地。三条铁律，每条都有代价惨重的违反方式：
 *
 * 1. 丢包必须补足等效样点，且补的量要严格对应缺失时长。
 *    少补 → 媒体时钟偏小 → 视频被判"超前"→ 画面冻结（不是卡顿，是永远不动）。
 *
 * 2. 绝不跳过写入。即使连续丢 10 个包也要把 50ms 静音写进去。
 *
 * 3. 补的静音要淡入淡出。直接插零会在接缝产生阶跃，听感是"咔哒"一声，
 *    比断音更刺耳。1ms 过渡就够。
 */
class AudioPipeline(
    private val sink: AudioTrackSink,
    private val clock: SampleMediaClock,
) {
    private var expectedOffset: Long = -1
    private var lastL: Short = 0
    private var lastR: Short = 0

    @Volatile var plcPackets = 0
        private set
    @Volatile var gapEvents = 0
        private set
    @Volatile var lastGapMs = 0
        private set
    @Volatile var audioLost = false
        private set

    /** 首包是否已到（用于决定视频是否可以开始调度）。 */
    @Volatile var started = false
        private set

    private val samplesPerPacket = ProtocolConstants.AUDIO_SAMPLES_PER_PACKET
    private val framesPerMs = ProtocolConstants.AUDIO_FRAMES_PER_MS

    fun onPacket(h: MediaHeader, buf: ByteArray, off: Int, len: Int) {
        val offset = h.frameId  // 音频包里 frameId 复用为 sample_offset

        if (!started) {
            // 首个音频包：用它初始化媒体时间轴。
            // 这一步是音画同步的锚点 —— Host 侧 sample_offset 与 ts_ms 同源，
            // 所以从这里开始，clock 与视频 pts 就在同一刻度上了。
            expectedOffset = offset
            clock.resetTo(offset)
            started = true
        }

        // 无符号差值比较，自动处理 uint32 回绕（48kHz 下 24.8 小时一圈）
        val deltaFrames = diff(offset, expectedOffset)

        if (deltaFrames > 0 && deltaFrames < samplesPerPacket * 200) {
            // 丢了一个或多个包：补静音
            val missingPackets = (deltaFrames / samplesPerPacket).toInt()
            if (missingPackets > 0) {
                val gapMs = missingPackets * ProtocolConstants.AUDIO_PACKET_MS
                gapEvents++
                lastGapMs = gapMs
                plcPackets += missingPackets

                if (gapMs > 200) {
                    // 断流太久（网络中断/切信道）：不补足，否则会写进去几秒静音，
                    // 时间轴也会被拉长。正确做法是垫一小段过渡，然后重建时间轴。
                    audioLost = true
                    val bytes = 40 * framesPerMs * 4
                    val filler = PlcFiller.fill(bytes, lastL, lastR, fadeIn = true)
                    sink.write(filler, 0, filler.size)
                    clock.resetTo(offset)
                } else {
                    val bytes = gapMs * framesPerMs * 4
                    val filler = PlcFiller.fill(bytes, lastL, lastR, fadeIn = true)
                    sink.write(filler, 0, filler.size)
                }
            }
        } else if (deltaFrames > 0) {
            // 跳变过大：视为重新同步（网络中断后恢复），重建时间轴
            clock.resetTo(offset)
            expectedOffset = offset
            audioLost = false
        } else if (deltaFrames < 0) {
            // 迟到的重复包，直接丢
            return
        }

        if (len >= 4) {
            val o = off + len - 4
            lastL = MediaHeader.getU16(buf, o).toShort()
            lastR = MediaHeader.getU16(buf, o + 2).toShort()
        }

        sink.write(buf, off, len)
        expectedOffset = offset + samplesPerPacket
        audioLost = false
    }

    fun reset() {
        expectedOffset = -1
        started = false
        audioLost = false
    }

    /** 供 StatsReporter 上报。 */
    fun bufferedMs(): Int = sink.bufferedMs()

    private fun diff(a: Long, b: Long): Long {
        // 无符号 32 位差值
        return (a - b) and 0xFFFFFFFFL
    }
}
