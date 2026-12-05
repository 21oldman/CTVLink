package com.ctvlink.tv.session

import android.content.Context
import android.os.Handler
import android.os.Looper
import android.view.Surface
import com.ctvlink.tv.audio.AudioPipeline
import com.ctvlink.tv.audio.AudioTrackSink
import com.ctvlink.tv.codec.VideoDecoder
import com.ctvlink.tv.core.AudioModeReqMessage
import com.ctvlink.tv.core.AudioStats
import com.ctvlink.tv.core.FrameAssembler
import com.ctvlink.tv.core.KeyframeReqMessage
import com.ctvlink.tv.core.NackMessage
import com.ctvlink.tv.core.PairErrMessage
import com.ctvlink.tv.core.ProtocolConstants
import com.ctvlink.tv.core.SampleMediaClock
import com.ctvlink.tv.core.StreamReadyMessage
import com.ctvlink.tv.core.StreamStartMessage
import com.ctvlink.tv.core.StreamStopMessage
import com.ctvlink.tv.core.StatsMessage
import com.ctvlink.tv.core.VideoStats
import com.ctvlink.tv.net.Capabilities
import com.ctvlink.tv.net.ControlServer
import com.ctvlink.tv.net.DiscoveryResponder
import com.ctvlink.tv.net.UdpReceiver
import com.ctvlink.tv.sync.RenderScheduler

/**
 * 电视端会话主控：把控制通道、UDP 接收、重组、解码、音频、调度串成一条完整链路。
 *
 * 生命周期：App 启动 → start（监听发现 + 控制）→ 配对 → 跳播放页 attachSurface →
 * 开流 → 播放 → 返回键 stopStreaming → 回到配对页。
 *
 * 线程模型：控制通道在自己的线程回调；UDP 在自己的线程收包；
 * 帧重组在 UDP 线程同步完成；解码在 ctv-decode 线程；渲染调度在主线程（Choreographer）。
 */
class SessionController(private val appContext: Context) : ControlServer.Listener {

    private val clock = SampleMediaClock()
    private val audioSink = AudioTrackSink(clock)
    private val audioPipeline = AudioPipeline(audioSink, clock)

    private var assembler = FrameAssembler(
        object : com.ctvlink.tv.core.FrameSink {
            override fun onFrame(frame: com.ctvlink.tv.core.AssembledFrame) {
                scheduler?.onFrame(frame)
            }
        },
        /* 补齐窗口 200ms、最多 12 帧在途。
         *
         * 原来 120ms：NACK 最快 30ms 一轮发出，Host 收到要 ~8ms（RTT 16 的一半），
         * 重传再 8ms 回来 —— 理论 46ms 够用。但实际有排队：Host 侧 HandleNack
         * 走 Task.Run 进线程池、电视端 tick 也是 30ms 粒度，
         * 再加上一帧几十个分片里往往缺的不止一个，一轮补不齐要等下一轮。
         * 120ms 下经常是"最后一轮 NACK 还在路上，帧已经被判超时丢掉了"。
         *
         * 200ms 相当于 12 帧，配合 maxFrames=12 才不会因为槽位不足而误丢。
         * 代价是极端情况下延迟上限从 120ms 升到 200ms，但只在真的丢片时才触发，
         * 正常链路（lost=0）完全不受影响。 */
        maxFrames = 12,
        timeoutMs = 200,
    )

    private var decoder: VideoDecoder? = null
    private var scheduler: RenderScheduler? = null
    private var udp: UdpReceiver? = null
    private var surface: Surface? = null

    var control: ControlServer? = null
        private set
    private var discovery: DiscoveryResponder? = null

    private val main = Handler(Looper.getMainLooper())

    /**
     * 已信任设备表：hostId → token。
     *
     * 必须持久化：放在内存里的话，App 一重启所有 token 就失效，
     * 用户每次投屏都要重新输 6 位配对码 —— 体验上不可接受。
     * 这里用普通 SharedPreferences；要加密可换 EncryptedSharedPreferences（需额外依赖）。
     */
    private val trustPrefs = appContext.getSharedPreferences("ctvlink_trust", Context.MODE_PRIVATE)
    private val trusted = mutableMapOf<String, String>()

    init {
        // 简单键值格式（hostId=token 每行一条），避免额外引入序列化依赖。
        runCatching {
            trustPrefs.getString("trusted", null)?.lineSequence()?.forEach { line ->
                val i = line.indexOf('=')
                if (i > 0 && i < line.length - 1) {
                    trusted[line.substring(0, i)] = line.substring(i + 1)
                }
            }
        }
    }

    /** 持久化信任表。 */
    private fun persistTrusted() {
        runCatching {
            val text = trusted.entries.joinToString("\n") { entry -> entry.key + "=" + entry.value }
            trustPrefs.edit().putString("trusted", text).apply()
        }
    }

    override fun onPaired(hostId: String, token: String) {
        if (hostId.isBlank() || token.isBlank()) return
        trusted[hostId] = token
        persistTrusted()
        android.util.Log.i("CTVLink", "已记住设备 $hostId（共 ${trusted.size} 台）")
    }

    /** 配对失败计数与锁定，防止暴力破解。 */
    private var failCount = 0
    private var lockUntil = 0L

    @Volatile var streaming = false
        private set
    @Volatile var userAudioOffsetMs = 0

    /** 最近一秒的实际渲染帧率，供投屏页 HUD 显示。 */
    @Volatile var displayFps: Double = 0.0
        private set

    private var statsTick: Runnable? = null
    private var nackTick: Runnable? = null
    private var nackSeq = 0
    private var lastNackAtMs = 0L
    private var missingSinceMs = 0L
    private var lastStatsAt = 0L
    private var lastRendered = 0L

    // ---------------------------------------------------------------- 服务

    fun startServices() {
        if (control == null) {
            control = ControlServer(ProtocolConstants.PORT_CONTROL, this).also { it.start() }
        }
        if (discovery == null) {
            discovery = DiscoveryResponder(
                controlPort = ProtocolConstants.PORT_CONTROL,
                pinProvider = { (control?.currentPin ?: "") to (control?.currentNonce ?: "") },
                busyProvider = { control?.takeIf { it.isBusy }?.connectedHostName },
            ).also { it.start() }
        }
    }

    fun stopServices() {
        stopStreaming("app_stop")
        runCatching { discovery?.stop() }
        discovery = null
        runCatching { control?.stop() }
        control = null
    }

    fun rotatePin() = control?.rotatePin()

    // ---------------------------------------------------------------- 配对

    override fun onPairRequest(
        hostId: String,
        hostName: String,
        pinSha256: String,
        nonce: String,
    ): ControlServer.PairDecision {
        val now = System.currentTimeMillis()
        if (now < lockUntil) {
            return ControlServer.PairDecision.Err("locked", (lockUntil - now).toInt())
        }
        if (streaming) {
            return ControlServer.PairDecision.Busy(control?.connectedHostName ?: "", now)
        }

        val ok = control?.verifyPin(pinSha256, nonce) == true
        return if (ok) {
            failCount = 0
            ControlServer.PairDecision.Ok
        } else {
            failCount++
            if (failCount >= 5) {
                // 指数退避：60s 起，上限 600s
                val penalty = minOf(60_000L * (1L shl (failCount - 5).coerceAtMost(3)), 600_000L)
                lockUntil = now + penalty
                ControlServer.PairDecision.Err("locked", penalty.toInt())
            } else {
                ControlServer.PairDecision.Err("pin")
            }
        }
    }

    override fun onHello(hostId: String, hostName: String, token: String): Boolean {
        return trusted[hostId] == token
    }

    override fun onConnected(hostId: String, hostName: String) {
        main.post { onHostConnected?.invoke(hostName) }
    }

    override fun onDisconnected(reason: String) {
        stopStreaming("host_disconnected")
        main.post { onHostDisconnected?.invoke(reason) }
    }

    override fun onMessage(message: Any) {
        when (message) {
            is StreamStartMessage -> {
                // 双保险：即使 onConnected 到 UI 的回调没送达，收到开流请求也要把播放页拉起来，
                // 否则 Surface 永远不会就绪，两端静默对等。
                main.post { onHostConnected?.invoke(control?.connectedHostName ?: "") }
                startStreaming(message)
            }
            is com.ctvlink.tv.core.StreamReconfigMessage -> reconfigureVideo(message)
            is StreamStopMessage -> stopStreaming(message.reason)
            is com.ctvlink.tv.core.AudioModeReqMessage -> { /* Host 要求切音频模式，v1 忽略 */ }
            is com.ctvlink.tv.core.PingMessage -> control?.send(
                com.ctvlink.tv.core.PongMessage(t0 = message.t0, t1 = System.currentTimeMillis())
            )
            is com.ctvlink.tv.core.NackMessage -> { /* TV 不发 nack，收到忽略 */ }
        }
    }

    // ---------------------------------------------------------------- 开流

    /** 最近一次错误（供电视屏幕显示，无 ADB 时这是唯一可观测手段）。 */
    @Volatile var lastError: String = ""
        private set

    /** 当前阶段描述，显示在播放页上。 */
    @Volatile var statusText: String = "等待连接"
        private set

    /** 最近一次成功应用的重配参数，用于幂等判断。 */
    private var lastReconfigKey: String = ""

    private fun startStreaming(req: StreamStartMessage) {
        try {
            startStreamingInner(req)
        } catch (e: Throwable) {
            // 任何一步失败都必须留下痕迹：否则 Host 只会看到「没有 stream_ready」，
            // 而电视端一片黑屏且不报错，排查完全无从下手。
            lastError = "${e.javaClass.simpleName}: ${e.message}"
            statusText = "开流失败：$lastError"
            android.util.Log.e("CTVLink", "startStreaming failed", e)
            runCatching { control?.send(PairErrMessage(code = "err:$lastError")) }
        }
    }

    private fun startStreamingInner(req: StreamStartMessage) {
        statusText = "收到开流请求 ${req.width}x${req.height}@${req.fps} ${req.codec}"

        if (surface == null) {
            // Surface 还没准备好（Activity 尚未 attach），记下来等 attach 后再开。
            // 主动回报卡点：否则 Host 只看到"没有 stream_ready"，无从定位。
            pendingStart = req
            statusText = "已收到开流请求，但屏幕尚未就绪（等待 Surface 回调）"
            // 用 pair_err 承载诊断码：stream_stop 会被 Host 当作"会话结束"处理，
            // 而这里只是暂时挂起，不能中断会话。
            control?.send(PairErrMessage(code = "wait_surface"))
            return
        }
        stopStreaming("reconfig")

        val codecId = when (req.codec.lowercase()) {
            "hevc", "h265" -> ProtocolConstants.CODEC_HEVC
            else -> ProtocolConstants.CODEC_H264
        }

        // 1. 音频先行：它是媒体时钟的来源，必须先建立才能给视频当参照
        val audio = req.audio
        if (audio != null) {
            val ok = audioSink.start(audio.rate, audio.ch, audio.bits, audio.padMs)
            if (!ok) {
                // 音频不可用不阻断投屏，但要明确上报（Host 会在 UI 上提示）
                control?.send(PairErrMessage(code = "caps"))
            }
        }

        // 2. 解码器
        val d = VideoDecoder(surface!!)
        d.configure(codecId, req.width, req.height, null)
        decoder = d

        // 3. 调度器（主线程 Choreographer）
        scheduler = RenderScheduler(clock, d) { userAudioOffsetMs }.also { it.start() }

        // 4. UDP 接收
        val recv = UdpReceiver(
            port = req.udpPort,
            onVideoPacket = { h, buf, off, len ->
                assembler.onPacket(h, buf, off, len, System.currentTimeMillis())
            },
            onAudioPacket = { h, buf, off, len ->
                audioPipeline.onPacket(h, buf, off, len)
            },
            onDropped = { /* 记日志 */ },
        )
        recv.sessionId = req.sessionId
        if (!recv.start()) {
            control?.send(PairErrMessage(code = "caps"))
            return
        }
        udp = recv

        streaming = true
        android.util.Log.i("CTVLink", "开流成功，发送 stream_ready udp=${req.udpPort}")
        control?.send(StreamReadyMessage(udpPort = req.udpPort, recvBufBytes = recv.actualRecvBuffer, audioReady = audio != null))
        statusText = "已就绪 ${req.width}x${req.height}@${req.fps} ${req.codec}，等待视频包…"

        startStatsLoop()
    }

    /**
     * 自适应降级/升级：只按新分辨率重建解码器。
     *
     * 绝不能走 startStreaming —— 那会重建 UdpReceiver（计数归零、解绑端口），
     * 而且原来这里把 session_id 写死成 0，导致重配之后所有媒体包都因
     * 「会话不匹配」被丢弃。现象就是「画面闪一下然后永远黑屏」。
     */
    private fun reconfigureVideo(msg: com.ctvlink.tv.core.StreamReconfigMessage) {
        val s = surface
        if (s == null || decoder == null) return

        /* 幂等 key **不含 fps**。
         *
         * 原先是 "WxH@fps/codec"，结果自适应只把帧率从 60 降到 30 时 key 也变了，
         * 电视端就完整重建了一次解码器（release + configure + 等 IDR），黑屏 0.2~0.5 秒。
         * 用户感受就是「有时候会黑屏然后帧率掉到 30」—— 黑屏正是这次重建造成的。
         *
         * 帧率只影响出帧节奏，MediaCodec 的解码能力与帧率无关，
         * RenderScheduler 也是按 pts 调度、不依赖 fps，所以帧率/码率变化完全不需要重建解码器。
         * 只有分辨率或编码格式变了才必须重建。 */
        val key = "${msg.width}x${msg.height}/${msg.codec}"
        if (key == lastReconfigKey && decoder != null) {
            return
        }

        try {
            val codecId = when (msg.codec.lowercase()) {
                "hevc", "h265" -> ProtocolConstants.CODEC_HEVC
                else -> ProtocolConstants.CODEC_H264
            }
            android.util.Log.i("CTVLink", "reconfig → ${msg.width}x${msg.height}@${msg.fps} ${msg.codec}")

            // 顺序至关重要：MediaCodec 对同一个 Surface 是独占的，
            // 旧解码器没释放就去 configure 新的，会抛 IllegalArgumentException（空消息，极难定位）。
            runCatching { scheduler?.stop() }
            scheduler = null
            val old = decoder
            decoder = null
            runCatching { old?.release() }

            // 底层释放 Surface 占用是异步的，给它几次机会
            var nd: VideoDecoder? = null
            var last: Throwable? = null
            for (attempt in 0 until 4) {
                try {
                    nd = VideoDecoder(s)
                    nd.configure(codecId, msg.width, msg.height, null)
                    break
                } catch (e: Throwable) {
                    last = e
                    nd = null
                    if (attempt < 3) Thread.sleep(70)
                }
            }
            if (nd == null) {
                lastError = "重配失败 ${last?.javaClass?.simpleName}: ${last?.message}"
                statusText = lastError
                return
            }

            decoder = nd
            scheduler = RenderScheduler(clock, nd) { userAudioOffsetMs }.also { it.start() }

            // 注意：绝对不能 clock.reset()。音频流没有变化，而调度器已经用当前时钟
            // 建立了归一化基准（baseClock），把时钟归零会让 now 计算出一个负数，
            // 结果所有帧都被判成"还没到时间"，队列积压、画面冻结。
            assembler.reset()
            lastError = ""
            lastReconfigKey = key
            statusText = "已切换 ${msg.width}x${msg.height}@${msg.fps}"
            requestKeyframe()
        } catch (e: Throwable) {
            lastError = "重配失败 ${e.javaClass.simpleName}: ${e.message}"
            statusText = lastError
            android.util.Log.e("CTVLink", "reconfigure failed", e)
        }
    }

    private var pendingStart: StreamStartMessage? = null

    fun attachSurface(s: Surface) {
        surface = s
        statusText = "屏幕已就绪"
        android.util.Log.i("CTVLink", "attachSurface, pending=${pendingStart != null}")
        pendingStart?.let {
            pendingStart = null
            // 必须切到后台线程：主线程创建 DatagramSocket/Bind 会触发
            // NetworkOnMainThreadException（Surface 回调是在主线程）。
            Thread({ startStreaming(it) }, "ctv-start").start()
        }
    }

    fun detachSurface() {
        stopStreaming("surface_destroyed")
        surface = null
    }

    fun stopStreaming(reason: String) {
        streaming = false
        stopStatsLoop()
        runCatching { udp?.stop() }
        udp = null
        runCatching { scheduler?.stop() }
        scheduler = null
        runCatching { decoder?.release() }
        decoder = null
        runCatching { audioSink.stop() }
        assembler.reset()
        audioPipeline.reset()
        clock.reset()
        if (reason == "user") {
            runCatching { control?.send(StreamStopMessage("user")) }
        }
    }

    fun requestKeyframe() {
        control?.send(KeyframeReqMessage("plc"))
    }

    // ---------------------------------------------------------------- 统计

    /* NACK 重传循环。
     *
     * 原先缺片只有一个动作：requestKeyframe()。但请求 IDR 是「重编一整帧」，
     * 代价高，而且要等编码器出帧 + 传输，期间画面一直是坏的；
     * 实测 0.03% 的包丢失就足够每 1~2 秒损坏一帧（一帧几十个分片，丢一个就废），
     * 观感就是「时不时闪一下马赛克」。
     *
     * 这里改成优先 NACK 重传（Host 侧有 NackCache），只补丢的那几个分片，
     * 便宜得多也快得多。30ms 一轮、每轮最多 64 个分片，避免把上行控制通道打爆。
     */
    /* NACK 重传循环 —— 必须跑在独立线程，不能放主线程。
     *
     * 第一版用 main.postDelayed(30ms) 实现，结果 recv 从 60 掉到 43：
     * missingFragments() 要拿 assembler 的锁并遍历所有槽位，
     * 30ms 一次压在主线程上，直接把渲染节奏拖垮了。
     * 现在改成独立线程，主线程只负责 Choreographer 渲染。
     */
    @Volatile private var nackRunning = false
    private var nackThread: Thread? = null

    private fun startNackLoop() {
        nackRunning = true
        nackThread = Thread({
            while (nackRunning) {
                try {
                    if (streaming) {
                        val missing = assembler.missingFragments()
                        if (missing.isNotEmpty()) {
                            /* 限流从 100ms 收到 30ms。
                             *
                             * FrameAssembler.timeoutMs 只有 120ms —— 一帧从首片到达算起
                             * 只有 120ms 的补齐窗口。原来 100ms 才发一轮 NACK，
                             * 留给 Host 重传 + 网络往返的余量只剩 20ms，基本必然超时。
                             * 改成 30ms 后 NACK 能在 60ms 内发出，余量翻倍。
                             * 每轮最多 64 分片的预算不变，不会打爆上行。 */
                            val now = System.currentTimeMillis()
                            if (now - lastNackAtMs >= 30) {
                                lastNackAtMs = now
                                var budget = 64
                                for ((frameId, frags) in missing.take(3)) {
                                    if (budget <= 0) break
                                    val take = frags.take(minOf(budget, 24))
                                    budget -= take.size
                                    control?.send(NackMessage(frameId = frameId, fragIdxs = take, reqId = nackSeq++))
                                }
                            }
                        }
                    }
                } catch (_: Throwable) {
                    // 重传失败不能影响接收主流程
                }
                try { Thread.sleep(30) } catch (_: InterruptedException) { break }
            }
        }, "ctv-nack").apply { isDaemon = true; start() }
    }

    private fun stopNackLoop() {
        nackRunning = false
        nackThread?.interrupt()
        nackThread = null
    }

    private fun startStatsLoop() {
        lastStatsAt = System.currentTimeMillis()
        lastRendered = 0
        val r = object : Runnable {
            override fun run() {
                if (!streaming) return
                val now = System.currentTimeMillis()
                val dt = (now - lastStatsAt).coerceAtLeast(1) / 1000.0
                val rendered = scheduler?.renderedFrames ?: 0
                val fps = (rendered - lastRendered) / dt
                /* 指数平滑：单周期采样在帧边界上会剧烈跳动
                 * （实测偶发显示 1.0fps，但实际是 45fps），
                 * 平滑后 HUD 读数稳定，也更能反映真实观感。 */
                val sample = if (fps.isFinite() && fps >= 0) fps else 0.0
                displayFps = if (displayFps <= 0.0) sample else displayFps * 0.7 + sample * 0.3
                lastRendered = rendered
                lastStatsAt = now

                /* 关键帧请求降为兜底手段：缺片持续超过 2 秒才要 IDR。
                 * 正常情况下由 startNackLoop 的 NACK 重传解决，
                 * 频繁请求 IDR 反而会让码率暴涨、画面闪。 */
                /* 用 hasPending 做快速判断，避免每次都进锁遍历所有 slot 的位图。 */
                if (assembler.hasPending) {
                    if (missingSinceMs == 0L) missingSinceMs = now
                    else if (now - missingSinceMs > 2000) {
                        requestKeyframe()
                        missingSinceMs = now
                    }
                } else {
                    missingSinceMs = 0
                }

                android.util.Log.i("CTVLink",
                    "RX pkts=${udp?.packetsReceived} bytes=${udp?.bytesReceived} bad=${udp?.badPackets} " +
                    "wrongSess=${udp?.wrongSession} missingFrag=${assembler.missingFragments().size} " +
                    "rendered=${scheduler?.renderedFrames} qDepth=${scheduler?.queueDepth} clock=${clock.nowMs()}")

                control?.send(
                    StatsMessage(
                        video = VideoStats(
                            recvFps = Math.round(fps * 10) / 10.0,
                            lostRate = lossRate(),
                            decQueue = scheduler?.queueDepth ?: 0,
                            bufFrames = assembler.missingFragments().size,
                            decMs = decoder?.avgDecodeMs ?: 0.0,
                        ),
                        audio = AudioStats(
                            bufMs = audioSink.bufferedMs(),
                            underrun = audioSink.underrunCount,
                            plcPkts = audioPipeline.plcPackets,
                            lostRate = 0.0,
                        ),
                        rttMs = 0,
                        avDriftMs = (scheduler?.lastDriftMs ?: 0L).toInt(),
                    )
                )
                main.postDelayed(this, ProtocolConstants.STATS_INTERVAL_MS.toLong())
            }
        }
        statsTick = r
        main.postDelayed(r, ProtocolConstants.STATS_INTERVAL_MS.toLong())
    }

    private fun stopStatsLoop() {
        statsTick?.let { main.removeCallbacks(it) }
        statsTick = null
        stopNackLoop()
    }

    private fun lossRate(): Double {
        val r = udp ?: return 0.0
        if (r.packetsReceived == 0L) return 0.0
        return (r.badPackets + assembler.framesDropped).toDouble() / r.packetsReceived
    }

    // ---------------------------------------------------------------- 事件出口

    var onHostConnected: ((String) -> Unit)? = null
    var onHostDisconnected: ((String) -> Unit)? = null
}
