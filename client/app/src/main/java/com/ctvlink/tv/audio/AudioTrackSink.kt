package com.ctvlink.tv.audio

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioTrack
import com.ctvlink.tv.core.AudioSink
import com.ctvlink.tv.core.MediaClock
import com.ctvlink.tv.core.SampleMediaClock

/**
 * AudioTrack 输出 + 媒体时钟推进。
 *
 * ⚠️ 无法在无真机环境验证（UNVERIFIED）。缓冲水位行为强依赖机型 HAL。
 *
 * 三条硬约束（违反任何一条都会导致音画不同步或断音）：
 *
 * 1. **丢包必须补足等效样点**。时间轴由"累计写入帧数"驱动，少写一段，
 *    MediaClock.nowMs() 就偏小，视频会被判定为超前而无限等待，画面冻结。
 *
 * 2. **绝不跳过写入**。即使没有数据也要写静音，保持时间轴连续。
 *
 * 3. **缓冲水位必须守住**。太浅会 underrun（周期性断音），太深会累积延迟
 *    （音画不同步且越拉越大）。目标 40ms。
 */
class AudioTrackSink(
    private val clock: SampleMediaClock,
) : AudioSink {

    private var track: AudioTrack? = null
    private var sampleRate = 48000
    private var channels = 2
    private var bytesPerFrame = 4

    @Volatile private var running = false
    @Volatile var underrunCount = 0
        private set
    @Volatile var plcPackets = 0
        private set
    @Volatile var writtenFrames = 0L
        private set

    private val lock = Object()
    private val writeLock = Any()

    /** 目标缓冲水位（毫秒）。由 Host 下发的 pad_ms 决定，见设计文档 6.1。 */
    private var targetBufferMs = 40

    override fun start(sampleRate: Int, channels: Int, bitsPerSample: Int, padMs: Int): Boolean {
        stop()
        this.sampleRate = sampleRate
        this.channels = channels
        this.bytesPerFrame = channels * (bitsPerSample / 8)
        this.targetBufferMs = (40 + padMs).coerceIn(20, 400)

        val channelMask = if (channels == 2) AudioFormat.CHANNEL_OUT_STEREO else AudioFormat.CHANNEL_OUT_MONO

        val minBuf = AudioTrack.getMinBufferSize(sampleRate, channelMask, AudioFormat.ENCODING_PCM_16BIT)
        if (minBuf <= 0) {
            // 该采样率/声道组合不被本机支持：交给 Host 降级，不在这里瞎猜
            return false
        }

        // 40ms 基础缓冲：2 × minBuf 通常正好落在 30-45ms 区间
        val bufBytes = maxOf(minBuf * 2, msToBytes(targetBufferMs))

        val t = try {
            AudioTrack.Builder()
                .setAudioAttributes(
                    AudioAttributes.Builder()
                        .setUsage(AudioAttributes.USAGE_MEDIA)
                        .setContentType(AudioAttributes.CONTENT_TYPE_MOVIE)
                        .build()
                )
                .setAudioFormat(
                    AudioFormat.Builder()
                        .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                        .setSampleRate(sampleRate)
                        .setChannelMask(channelMask)
                        .build()
                )
                .setBufferSizeInBytes(bufBytes)
                .setTransferMode(AudioTrack.MODE_STREAM)
                .build()
        } catch (e: Exception) {
            return false
        }

        if (t.state != AudioTrack.STATE_INITIALIZED) {
            t.release()
            return false
        }

        t.play()
        track = t
        running = true
        writtenFrames = 0
        clock.reset()

        startWatermarkWatcher()
        return true
    }

    private fun msToBytes(ms: Int): Int = (ms * sampleRate / 1000) * bytesPerFrame

    /** 写入 PCM。调用方已保证 byteCount 是整帧对齐的。 */
    override fun write(pcm: ByteArray, off: Int, len: Int) {
        if (len <= 0) return
        // 水位巡查线程也会写静音，必须串行化：AudioTrack.write 并发调用行为未定义
        synchronized(writeLock) {
            val t = track ?: return
            if (!running) return

            var written = 0
            while (written < len) {
                val n = try {
                    t.write(pcm, off + written, len - written, AudioTrack.WRITE_BLOCKING)
                } catch (e: IllegalStateException) {
                    return
                }
                if (n <= 0) break
                written += n
            }

            val frames = written / bytesPerFrame
            if (frames > 0) {
                writtenFrames += frames
                clock.onWritten(frames)
            }
        }
    }

    /** 补静音：丢包时用。必须真正推进时间轴，所以也走 clock.onWritten。 */
    fun writeSilence(ms: Int) {
        val bytes = msToBytes(ms)
        if (bytes <= 0) return
        write(ByteArray(bytes), 0, bytes)
    }

    /** 已写入但尚未播出的时长。由播放头位置反推。 */
    override fun bufferedMs(): Int {
        val t = track ?: return 0
        val head = runCatching { t.playbackHeadPosition }.getOrDefault(0)
        val bufferedFrames = writtenFrames - head
        if (bufferedFrames <= 0) return 0
        return (bufferedFrames * 1000 / sampleRate).toInt()
    }

    /**
     * 水位巡查（每秒 4 次）：
     *  - 水位过深 → 说明收得比播得快，长期会累积延迟，丢一小段
     *  - 水位过浅 → 接近 underrun，主动垫静音
     *  - 时钟同步：把缓冲帧数喂给 MediaClock，它是 nowMs() 的唯一输入
     */
    private fun startWatermarkWatcher() {
        Thread({
            while (running) {
                try {
                    Thread.sleep(250)
                } catch (e: InterruptedException) {
                    break
                }
                val t = track ?: break
                val head = runCatching { t.playbackHeadPosition }.getOrDefault(0)
                val bufferedFrames = writtenFrames - head

                // 关键：把"留在缓冲里的帧"告诉时钟，才能算出扬声器当前播到哪
                clock.setBufferedFrames(if (bufferedFrames > 0) bufferedFrames else 0)

                val bufferedMs = if (bufferedFrames > 0) (bufferedFrames * 1000 / sampleRate).toInt() else 0
                when {
                    bufferedMs > targetBufferMs + 30 -> {
                        // 太深：跳过一小段（相当于丢弃音频，会造成一次轻微跳变，
                        // 但比持续累积 200ms 延迟好得多）
                        writtenFrames += (10L * sampleRate / 1000)
                        clock.onWritten(10 * sampleRate / 1000)
                    }
                    bufferedMs in 1 until targetBufferMs / 2 -> {
                        writeSilence(5)
                    }
                }

                // underrun 统计：playbackHead 停滞而仍在播
                if (running && bufferedFrames <= 0) underrunCount++
            }
        }, "ctv-audio-wm").apply { isDaemon = true; start() }
    }

    override fun stop() {
        running = false
        val t = track
        track = null
        if (t != null) {
            runCatching { t.pause() }
            runCatching { t.flush() }
            runCatching { t.stop() }
            runCatching { t.release() }
        }
        synchronized(lock) { /* 唤醒可能在等待的写线程 */ }
    }
}
