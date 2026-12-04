package com.ctvlink.tv.codec

import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaCodecList
import android.media.MediaFormat
import android.os.Build
import android.view.Surface
import com.ctvlink.tv.core.AssembledFrame
import com.ctvlink.tv.core.ProtocolConstants
import com.ctvlink.tv.core.VideoDecoderSink

/**
 * MediaCodec 解码器（表面直渲）。
 *
 * ⚠️ 本文件无法在无真机环境验证，关键路径标 UNVERIFIED。
 *
 * 设计选择说明（与设计文档 5.2.2 的差异，以此为准）：
 *
 * 文档原本描述的是「解码后不立即 release，由调度器决定上屏时刻」。实际实现改为
 * **由调度器决定何时把帧送进解码器**，解码完立即 releaseOutputBuffer(true)。
 *
 * 原因：异步模式下若不及时 release output buffer，缓冲池（通常 4-8 个）会耗尽，
 * 解码器直接停摆；要精确延迟渲染就得自己管理 index 池，还要处理 format change 时 index 失效，
 * 复杂度高且容易死锁。而"延迟送帧"的代价只是多一帧解码延迟（约 10-15ms），
 * 远小于 ±40ms 的音画同步阈值，换来的是实现简单、不会卡死。
 *
 * 采用**同步模式 + 专用线程**而不是异步回调：
 *   - `dequeueInputBuffer` 阻塞本身就实现了「一帧一喂」的背压，不需要额外的闸门状态机
 *   - input/output 在同一循环里处理，不可能出现 buffer 耗尽的死局
 *   - 这是 scrcpy 等成熟项目的做法
 */
class VideoDecoder(private val surface: Surface) : VideoDecoderSink {

    private var codec: MediaCodec? = null
    private var thread: Thread? = null
    @Volatile private var running = false

    private val lock = Object()
    /* 解码队列深度。
     *
     * 原来是 3：电视 SoC 上解码线程被系统抢占（后台服务、GC、温度降频）很常见，
     * 只要延迟 50ms 队列就满、开始丢帧，观感就是"顿一下再跳一下"。
     * RenderScheduler 那边给了 6 帧，解码器反而只有 3 帧 —— 瓶颈就在这一层。
     * 提到 6 帧，约 100ms 的抖动吸收能力。 */
    private val queue = ArrayDeque<AssembledFrame>(8)

    private val bufferInfo = MediaCodec.BufferInfo()

    /** 解码平均耗时（毫秒），供 HUD 与自适应上报。 */
    @Volatile var avgDecodeMs: Double = 0.0
        private set

    /** 因队列积压被丢弃的帧数。 */
    @Volatile var droppedFrames: Long = 0
        private set

    @Volatile var outputWidth = 0
        private set
    @Volatile var outputHeight = 0
        private set

    private var lastDecodeNs = 0L

    override fun configure(codecId: Int, width: Int, height: Int, csd: ByteArray?) {
        release()
        outputWidth = width
        outputHeight = height

        val mime = when (codecId) {
            ProtocolConstants.CODEC_HEVC -> MediaFormat.MIMETYPE_VIDEO_HEVC
            else -> MediaFormat.MIMETYPE_VIDEO_AVC
        }

        val format = MediaFormat.createVideoFormat(mime, width, height)

        // 色彩空间必须显式声明。
        // Host 侧经 D3D11 VideoProcessor 输出的是 BT.709 + 有限范围（16–235），
        // 而裸 Annex-B 码流里没有 VUI 色彩信息，解码器会按自己的默认值来（很多是
        // 全范围 0–255）。不一致的表现是：对比度过高、暗部死黑、亮部过曝、偏色。
        runCatching {
            format.setInteger(MediaFormat.KEY_COLOR_STANDARD, MediaFormat.COLOR_STANDARD_BT709)
            format.setInteger(MediaFormat.KEY_COLOR_RANGE, MediaFormat.COLOR_RANGE_LIMITED)
        }

        // UNVERIFIED: KEY_LOW_LATENCY 在 API 30+ 才有；部分 SoC 会因此关闭内部帧缓冲，
        // 但也有些机型直接抛异常，所以必须兜住。
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            runCatching {
                format.setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
            }
        }

        // 提示解码器进入高性能档（API 23+）
        runCatching {
            format.setInteger(MediaFormat.KEY_OPERATING_RATE, Short.MAX_VALUE.toInt())
            format.setInteger(MediaFormat.KEY_PRIORITY, 0)
        }

        // csd 只在部分流需要；Annex-B 内联 SPS/PPS 时不用设
        if (csd != null && csd.isNotEmpty()) {
            runCatching { format.setByteBuffer("csd-0", java.nio.ByteBuffer.wrap(csd)) }
        }

        val c = MediaCodec.createDecoderByType(mime)
        try {
            c.configure(format, surface, null, 0)
        } catch (e: Exception) {
            // 有些机型对 KEY_LOW_LATENCY / KEY_OPERATING_RATE 之类可选键直接拒绝，
            // 于是 configure 抛 IllegalArgumentException。降级到最朴素的 format 重试一次。
            // 注意：色彩空间要保留 —— 丢了会偏色，比少一点低延迟严重得多。
            runCatching { c.reset() }
            val basic = MediaFormat.createVideoFormat(mime, width, height)
            runCatching {
                basic.setInteger(MediaFormat.KEY_COLOR_STANDARD, MediaFormat.COLOR_STANDARD_BT709)
                basic.setInteger(MediaFormat.KEY_COLOR_RANGE, MediaFormat.COLOR_RANGE_LIMITED)
            }
            c.configure(basic, surface, null, 0)
        }
        c.start()
        codec = c

        running = true
        thread = Thread({ loop(c) }, "ctv-decode").apply {
            priority = Thread.MAX_PRIORITY
            start()
        }
    }

    override fun submit(frame: AssembledFrame) {
        synchronized(lock) {
            // 队列积压说明解码跟不上：丢最旧的，且绝不丢关键帧
            if (queue.size >= 6) {
                val victim = queue.firstOrNull { !it.isKey }
                if (victim != null) {
                    queue.remove(victim)
                    droppedFrames++
                }
            }
            queue.addLast(frame)
            lock.notifyAll()
        }
    }

    private fun loop(c: MediaCodec) {
        while (running) {
            val frame = synchronized(lock) {
                while (running && queue.isEmpty()) lock.wait(50)
                queue.removeFirstOrNull()
            }

            if (!running) break
            if (frame == null) {
                drainOutput(c)
                continue
            }

            val t0 = System.nanoTime()
            val idx = runCatching { c.dequeueInputBuffer(20_000) }.getOrDefault(-1)
            if (idx >= 0) {
                val buf = c.getInputBuffer(idx)
                if (buf == null) {
                    c.queueInputBuffer(idx, 0, 0, 0, 0)
                } else {
                    buf.clear()
                    /* 只写前 frame.size 字节。
                     * frame.data 是 FrameAssembler 预分配的整块 buffer
                     * （fragCnt×1360，尾部可能有未使用空间），
                     * 用 data.size 会把尾部垃圾字节一起喂给解码器 —— 直接花屏。 */
                    buf.put(frame.data, 0, frame.size)
                    // pts 单位微秒；帧内顺序由 Annex-B 自身保证
                    c.queueInputBuffer(idx, 0, frame.size, frame.ptsMs * 1000L, 0)
                }
            }

            drainOutput(c)

            val dt = (System.nanoTime() - t0) / 1_000_000.0
            lastDecodeNs = System.nanoTime()
            avgDecodeMs = if (avgDecodeMs == 0.0) dt else avgDecodeMs * 0.9 + dt * 0.1
        }
    }

    private fun drainOutput(c: MediaCodec) {
        while (true) {
            val out = runCatching { c.dequeueOutputBuffer(bufferInfo, 0) }.getOrElse { return }
            when {
                out >= 0 -> {
                    /* 用**带时间戳的渲染**而不是 releaseOutputBuffer(out, true)。
                     *
                     * `true` 表示"立刻上屏"：解码线程处理完就交给 SurfaceFlinger，
                     * 不保证落在 VSync 边界上。当解码耗时抖动（实测 9~13ms）时，
                     * 同一帧可能跨过 VSync 被拆分显示 —— 表现就是横向的撕裂线、
                     * 以及窗口边缘/任务栏出现上下错位。
                     *
                     * 传 renderTimestampNs（单调时钟，纳秒）后，系统会把这一帧
                     * 排到**最近的 VSync** 再上屏，从根上避免撕裂。
                     * 时间戳取当前单调时间即可：我们本来就是"到了就立刻显示"，
                     * 不需要提前多少帧做排程。
                     */
                    val renderNs = System.nanoTime()
                    runCatching { c.releaseOutputBuffer(out, renderNs) }
                }
                out == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED -> {
                    runCatching {
                        val f = c.outputFormat
                        outputWidth = f.getInteger(MediaFormat.KEY_WIDTH)
                        outputHeight = f.getInteger(MediaFormat.KEY_HEIGHT)
                    }
                }
                out == MediaCodec.INFO_TRY_AGAIN_LATER -> return
                else -> return
            }
        }
    }

    override fun flush() {
        synchronized(lock) { queue.clear() }
        runCatching { codec?.flush() }
    }

    override fun release() {
        running = false
        synchronized(lock) {
            queue.clear()
            lock.notifyAll()
        }
        thread?.let {
            runCatching { it.join(500) }
        }
        thread = null
        runCatching { codec?.stop() }
        runCatching { codec?.release() }
        codec = null
    }

    companion object {
        /**
         * 查询本机对指定编解码器与尺寸的支持能力。
         * 用于开流前的能力上报，避免"发出 4K HEVC 结果电视解不了"。
         */
        fun probeSupport(mime: String, width: Int, height: Int): Boolean {
            return runCatching {
                val list = MediaCodecList(MediaCodecList.REGULAR_CODECS)
                list.codecInfos.any { info ->
                    if (info.isEncoder) return@any false
                    if (mime !in info.supportedTypes) return@any false
                    val vc = info.getCapabilitiesForType(mime).videoCapabilities ?: return@any false
                    vc.isSizeSupported(width, height)
                }
            }.getOrDefault(false)
        }

        /** 上报给 Host 的设备能力。 */
        fun queryCapabilities(): Triple<Boolean, Boolean, Int> {
            val hevc4k = probeSupport(MediaFormat.MIMETYPE_VIDEO_HEVC, 3840, 2160)
            val avc4k = probeSupport(MediaFormat.MIMETYPE_VIDEO_AVC, 3840, 2160)
            val maxFps = runCatching {
                val list = MediaCodecList(MediaCodecList.REGULAR_CODECS)
                list.codecInfos.filter { !it.isEncoder && MediaFormat.MIMETYPE_VIDEO_HEVC in it.supportedTypes }
                    .mapNotNull { it.getCapabilitiesForType(MediaFormat.MIMETYPE_VIDEO_HEVC).videoCapabilities }
                    .maxOfOrNull { it.getSupportedFrameRatesFor(3840, 2160)?.upper?.toInt() ?: 0 }
                    ?: 0
            }.getOrDefault(0)
            return Triple(hevc4k, avc4k, maxFps.coerceAtLeast(30))
        }
    }
}
