package com.ctvlink.tv.core

/**
 * 丢包隐藏：用静音填补缺失的音频，接缝处做线性淡入淡出。
 *
 * 直接把静音插进波形会在接缝产生阶跃，听感是"咔哒"一声，比断音更刺耳。
 * 1ms（48 帧）的线性过渡足以消除阶跃且不改变音色。
 */
object PlcFiller {
    private const val FADE_FRAMES = ProtocolConstants.AUDIO_FRAMES_PER_MS  // 48 帧 = 1ms

    /**
     * 生成一段用于填补空洞的 PCM（s16le 立体声）。
     *
     * @param byteCount 需要补的字节数（必须是 4 的倍数）
     * @param lastSampleL 上一个正常音频块的最后一个左声道样点
     * @param lastSampleR 上一个正常音频块的最后一个右声道样点
     * @param fadeIn 是否在尾部做淡入（后接正常数据时 true）
     */
    fun fill(byteCount: Int, lastSampleL: Short, lastSampleR: Short, fadeIn: Boolean): ByteArray {
        val out = ByteArray(byteCount)
        val frames = byteCount / 4
        if (frames <= 0) return out

        val fadeOutFrames = minOf(FADE_FRAMES, frames)
        val fadeInFrames = if (fadeIn) minOf(FADE_FRAMES, frames - fadeOutFrames) else 0

        for (i in 0 until frames) {
            // 淡出：从上一个样点衰减到 0，避免阶跃
            val gainOut = if (i < fadeOutFrames) 1.0 - i.toDouble() / fadeOutFrames else 0.0
            // 淡入：尾部从 0 慢慢起来
            val gainIn = if (fadeInFrames > 0 && i >= frames - fadeInFrames) {
                (i - (frames - fadeInFrames)).toDouble() / fadeInFrames
            } else 0.0
            val gain = if (i < fadeOutFrames) gainOut else gainIn

            val l = (lastSampleL * gain).toInt()
            val r = (lastSampleR * gain).toInt()
            MediaHeader.putU16(out, i * 4, l and 0xFFFF)
            MediaHeader.putU16(out, i * 4 + 2, r and 0xFFFF)
        }
        return out
    }

    /** 读出一段 s16le 立体声数据的最后两个样点（左、右）。 */
    fun lastSamples(pcm: ByteArray, len: Int): Pair<Short, Short> {
        if (len < 4) return 0.toShort() to 0.toShort()
        val o = len - 4
        val l = MediaHeader.getU16(pcm, o).toShort()
        val r = MediaHeader.getU16(pcm, o + 2).toShort()
        return l to r
    }
}
