package com.ctvlink.tv.core

/**
 * 基于"累计写入帧数 - 缓冲帧数"的媒体时钟。
 *
 * 硬约束：丢包时必须**补足等效样点**（由调用方写入静音），绝不能跳过不写，
 * 否则 nowMs() 会小于真实值，视频被判定为"超前"而无限等待，画面冻结。
 */
class SampleMediaClock : MediaClock {
    @Volatile private var totalFrames: Long = 0
    @Volatile private var bufferedFrames: Long = 0
    @Volatile private var started: Boolean = false

    override val valid: Boolean get() = started

    override fun onWritten(frames: Int) {
        totalFrames += frames
        started = true
    }

    override fun resetTo(sampleOffset: Long) {
        totalFrames = sampleOffset
        bufferedFrames = 0
        started = true
    }

    /** 由音频输出层周期回调：当前仍滞留在播放缓冲里的帧数。 */
    fun setBufferedFrames(frames: Long) {
        bufferedFrames = if (frames < 0) 0 else frames
    }

    override fun nowMs(): Long {
        if (!started) return 0
        val played = totalFrames - bufferedFrames
        return if (played <= 0) 0 else (played * 1000L) / ProtocolConstants.AUDIO_RATE
    }

    fun reset() {
        totalFrames = 0
        bufferedFrames = 0
        started = false
    }
}
