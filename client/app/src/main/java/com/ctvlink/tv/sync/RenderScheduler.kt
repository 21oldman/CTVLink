package com.ctvlink.tv.sync

import android.os.Handler
import android.os.Looper
import android.view.Choreographer
import com.ctvlink.tv.core.AssembledFrame
import com.ctvlink.tv.core.MediaClock
import com.ctvlink.tv.core.VideoDecoderSink
import java.util.PriorityQueue

/**
 * 视频呈现调度器：决定**何时把帧送进解码器**。
 *
 * 音画同步的全部逻辑就浓缩在这里 —— 见设计文档 5.3.4。
 *
 * 核心等式：
 *     音频此刻正在播的媒体时间 = clock.nowMs()
 *     视频帧的采集时刻        = frame.ptsMs
 *     两者同一时间基（Host 侧音视频共用 t0），所以
 *     "采集于 X 的画面" 应当在 "扬声器播到 X 时" 出现。
 *
 * 全程不需要知道网络延迟，也不需要两台设备对时钟 —— 这是本设计最关键的简化。
 *
 * ⚠️ 需要主线程（Choreographer 依赖 Looper）。无真机环境未验证。
 */
class RenderScheduler(
    private val clock: MediaClock,
    private val decoder: VideoDecoderSink,
    /** 用户音画偏移补偿（正值 = 视频更晚出），来自 HUD 里的滑块。 */
    private val userOffsetMs: () -> Int = { 0 },
) {

    /** 半个 VSync 的容差：不设的话每帧平均多等 8ms。 */
    /* 16ms ≈ 一个 VSync。
     * 原来 8ms 过于严格：本地时钟只要落后十来毫秒，每帧都会判「还没到点」而继续等，
     * 队列越堆越深（qDepth 涨到 6）却一帧都不送 —— 现象就是画面卡住、recv 掉到 1fps。 */
    private val toleranceMs = 16L

    /** 落后超过此值的帧直接丢弃（追不上了，留着只会越拖越久）。
     *
     * 曾试过放宽到 250ms 以减少"丢一帧"造成的跳跃感，
     * 但实测出现画面完全卡死（RX pkts 停止增长、clock 不动），
     * 已回退。若要再试，必须先确保收包线程不会被解码器阻塞。 */
    private val maxLateMs = 150L

    /* 重锚节流：每隔一小段时间校正一次时钟基准。 */
    private var lastReanchorMs = 0L
    private var reanchors = 0L

    private val queue = PriorityQueue<AssembledFrame>(16, compareBy { it.ptsMs })
    private val lock = Any()
    /* 必须 volatile：onFrame（收包线程）和 ensureScheduled（主线程）都读写它。
     * 没有 volatile 时收包线程可能读到主线程的陈旧值，导致漏 post ——
     * 帧到了但不触发 Choreographer 回调，观感就是偶发的"顿一下"。 */
    @Volatile private var scheduled = false
    private var running = false

    /**
     * Choreographer 只能在有 Looper 的线程（主线程）上取用和投递回调。
     * 而 onFrame 来自 UDP 收包线程、start 可能来自开流工作线程，
     * 所以这里统一把调度动作转投到主线程，调用方不需要关心自己在哪个线程。
     */
    private val mainHandler = Handler(Looper.getMainLooper())

    @Volatile var droppedLate: Long = 0
        private set
    @Volatile var renderedFrames: Long = 0
        private set

    /**
     * 时间轴归一化基准。
     *
     * Host 的帧 ts 是"它自己开流起点"之后的毫秒数（可能是 30000+），
     * 而这里 clock.nowMs() 从首个音频包算起（从 0 开始）。
     * 两者不同源，直接比较会让每一帧都被判成"还没到时间"，画面永远不动。
     *
     * 以「队列首帧的 pts」与「当时的音频时钟」为共同锚点对齐，
     * 相对关系（音画速率差）完全保留，只是坐标平移。
     */
    private var basePts: Long = -1
    private var baseClock: Long = -1

    /** 最近一次调度时的音画偏差（正 = 视频落后音频）。 */
    @Volatile var lastDriftMs: Long = 0
        private set

    val queueDepth: Int get() = synchronized(lock) { queue.size }

    private val frameCallback = Choreographer.FrameCallback {
        scheduled = false
        tick()
    }

    fun start() {
        running = true
        ensureScheduled()
    }

    fun stop() {
        running = false
        synchronized(lock) { queue.clear() }
    }

    fun onFrame(frame: AssembledFrame) {
        synchronized(lock) {
            /* 队列上限 10 帧（约 165ms）。
             * 原来 6 帧偏紧：解码器队列已经提到 6，这里再卡 6 就等于没有缓冲余量，
             * 网络一个小抖动就丢帧。上限提高后，丢帧只发生在真正追不上的时候。 */
            if (queue.size >= 10) {
                val victim = queue.firstOrNull { !it.isKey }
                if (victim != null) {
                    queue.remove(victim)
                    droppedLate++
                }
            }
            queue.add(frame)
        }
        ensureScheduled()
    }

    /** 清空并重新同步（收到关键帧或解码器重建后调用）。 */
    fun resync() {
        synchronized(lock) { queue.clear() }
        basePts = -1
        baseClock = -1
    }

    private fun tick() {
        if (!running) return

        /* 以「本地单调时钟」为基准，而不是音频时钟。
         *
         * 之前用音频时钟做主轴：电视的 AudioTrack 缓冲（40+pad ms）加上 HDMI 输出的
         * DSP 延迟，会让音频时钟落后真实时间两三百毫秒，而视频为了对齐音频只能跟着等，
         * 实测端到端 367ms —— 用户感受就是「明显延迟」。
         *
         * 改成视频按自身到达节奏播（首帧锚定本地时钟），音频独立播放，
         * 两者的固定偏差交给「音画偏移」滑块校准。延迟从 367ms 降到几十毫秒量级。
         *
         * 代价：音画同步从「自动跟随」变成「固定偏移 + 手动校准」，
         * 对投屏这种场景（看操作反馈优先）是更合理的取舍。
         */
        if (basePts < 0) {
            val head = synchronized(lock) { queue.peek() } ?: return
            basePts = head.ptsMs
            baseClock = android.os.SystemClock.uptimeMillis()
        }

        /* 时钟漂移校正（关键）。
         *
         * 锚点只在首帧建立一次：now = 本地流逝 + basePts。
         * 但电视的 uptimeMillis 与电脑的 steady_clock **速率并不完全一致**
         * （两个晶振，几十 ppm 的差异，几分钟就能累计到上百毫秒）。
         * 漂移超过 maxLateMs 后，每一帧都会被判「严重过期」直接丢弃 ——
         * 现象正是「投屏跑几分钟后画面卡住、recv 掉到 1fps」。
         *
         * 这里每 2 秒用队首帧重新对齐一次锚点：把「队首帧的 pts」与「本地时钟」
         * 重新绑定，漂移就不会累积。重锚不改变播放节奏，只是把基准拉回真实。
         */
        val upNow = android.os.SystemClock.uptimeMillis()
        if (upNow - lastReanchorMs >= 2000) {
            lastReanchorMs = upNow
            val head = synchronized(lock) { queue.peek() }
            if (head != null) {
                val predicted = upNow - baseClock + basePts
                if (kotlin.math.abs(head.ptsMs - predicted) > 20) {
                    basePts = head.ptsMs
                    baseClock = upNow
                    reanchors++
                }
            }
        }

        val now = android.os.SystemClock.uptimeMillis() - baseClock + basePts - userOffsetMs()

        while (true) {
            val head = synchronized(lock) { queue.peek() } ?: break
            val delta = head.ptsMs - now
            lastDriftMs = -delta

            if (delta > toleranceMs) {
                /* 帧「早到」很多（>100ms）说明不是正常调度，而是时钟基准偏了：
                 * 继续等只会让队列堆死。直接重锚并把这一帧放行。 */
                if (delta > 100) {
                    basePts = head.ptsMs
                    baseClock = android.os.SystemClock.uptimeMillis()
                    reanchors++
                } else {
                    break  // 正常等待下一个 VSync
                }
            }

            synchronized(lock) { queue.poll() }

            if (delta < -maxLateMs) {
                // 严重过期：丢弃。宁可跳一帧，也不要让滞后持续累积
                droppedLate++
                continue
            }

            decoder.submit(head)
            renderedFrames++
        }

        if (queueDepth > 0) ensureScheduled()
    }

    private fun ensureScheduled() {
        if (!running || scheduled) return
        if (Looper.myLooper() != Looper.getMainLooper()) {
            mainHandler.post { ensureScheduled() }
            return
        }
        scheduled = true
        Choreographer.getInstance().postFrameCallback(frameCallback)
    }
}
