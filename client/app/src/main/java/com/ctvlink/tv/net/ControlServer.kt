package com.ctvlink.tv.net

import com.ctvlink.tv.core.ControlCodec
import com.ctvlink.tv.core.PairErrMessage
import com.ctvlink.tv.core.PairOkMessage
import com.ctvlink.tv.core.ProtocolConstants
import com.ctvlink.tv.core.WelcomeMessage
import java.io.DataInputStream
import java.io.DataOutputStream
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.security.MessageDigest
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.random.Random

/**
 * 控制通道服务端（电视端）。同一时刻只服务一个 Host —— 一台电视被两台电脑同时投屏没有意义，
 * 而且会让 UDP 媒体流互相干扰。
 *
 * 消息帧：[4B 小端长度][UTF-8 JSON]，长度不含自身。
 */
class ControlServer(
    private val port: Int = ProtocolConstants.PORT_CONTROL,
    private val listener: Listener,
) {

    interface Listener {
        /** 返回 true 表示配对通过。实现方负责校验 pin 哈希与锁定策略。 */
        fun onPairRequest(hostId: String, hostName: String, pinSha256: String, nonce: String): PairDecision

        /** 配对通过、令牌已下发。实现方必须把 token 记下来，否则下次还得重新输码。 */
        fun onPaired(hostId: String, token: String) {}

        /** 已信任设备的免密连接。 */
        fun onHello(hostId: String, hostName: String, token: String): Boolean

        fun onConnected(hostId: String, hostName: String)

        /** 收到任意消息（已解析成具体类型）。 */
        fun onMessage(message: Any)

        fun onDisconnected(reason: String)
    }

    sealed class PairDecision {
        object Ok : PairDecision()
        data class Err(val code: String, val retryAfterMs: Int = 0) : PairDecision()
        data class Busy(val ownerName: String, val sinceMs: Long) : PairDecision()
    }

    private var server: ServerSocket? = null
    private var client: Socket? = null
    private var out: DataOutputStream? = null
    private val running = AtomicBoolean(false)
    private var thread: Thread? = null
    private val sendLock = Any()

    /** 串行写线程：保证消息顺序，且任何线程调用 send 都不会碰主线程网络限制。 */
    private val writeExecutor = java.util.concurrent.Executors.newSingleThreadExecutor { r ->
        Thread(r, "ctv-ctrl-tx").apply { isDaemon = true }
    }

    /** 当前配对码与随机数。Host 用 announce 里拿到的 nonce 计算 pin 哈希。 */
    @Volatile var currentPin: String = ""
        private set
    @Volatile var currentNonce: String = ""
        private set
    @Volatile var pinIssuedAt: Long = 0
        private set

    @Volatile var connectedHostName: String = ""
        private set
    @Volatile var isBusy: Boolean = false
        private set

    val isConnected: Boolean get() = client?.isConnected == true

    fun rotatePin() {
        currentPin = (1..6).map { Random.nextInt(0, 10) }.joinToString("")
        currentNonce = randomToken(16)
        pinIssuedAt = System.currentTimeMillis()
    }

    fun start(): Boolean {
        if (running.get()) return true
        rotatePin()
        return try {
            val s = ServerSocket()
            s.reuseAddress = true
            s.bind(InetSocketAddress(port))
            server = s
            running.set(true)
            thread = Thread({ acceptLoop(s) }, "ctv-ctrl").apply { isDaemon = true; start() }
            true
        } catch (e: Exception) {
            false
        }
    }

    private fun acceptLoop(s: ServerSocket) {
        while (running.get()) {
            val c = try {
                s.accept()
            } catch (e: Exception) {
                if (running.get()) continue else break
            }
            if (client != null) {
                // 已有连接：直接拒绝，避免两台电脑抢一台电视
                runCatching { c.close() }
                continue
            }
            client = c
            runCatching {
                c.tcpNoDelay = true
                c.soTimeout = 0
            }
            out = DataOutputStream(c.getOutputStream())
            serve(c)
        }
    }

    private fun serve(socket: Socket) {
        var hostName = ""
        try {
            val input = DataInputStream(socket.getInputStream())
            while (running.get() && !socket.isClosed) {
                // 协议规定长度前缀是**小端**，而 DataInputStream.readInt() 读的是**大端**。
                // 不翻转的话，200 字节的报文会被读成 0x0A000000（约 167MB），
                // 直接命中 MAX_JSON 判定并断开连接 —— 表现为「配对时连接被重置」。
                val len = Integer.reverseBytes(input.readInt())
                if (len <= 0 || len > ProtocolConstants.CONTROL_MAX_JSON) break
                val buf = ByteArray(len)
                input.readFully(buf)

                val msg = ControlCodec.decode(String(buf, Charsets.UTF_8)) ?: continue

                when (msg) {
                    is com.ctvlink.tv.core.PairReqMessage -> {
                        hostName = msg.hostName
                        val decision = listener.onPairRequest(msg.hostId, msg.hostName, msg.pinSha256, msg.nonce)

                        // 锁定与占用优先于配对结果：这两种情况不该泄露"码对不对"
                        when (decision) {
                            is PairDecision.Busy -> {
                                send(com.ctvlink.tv.core.BusyMessage(ownerName = decision.ownerName, sinceMs = decision.sinceMs))
                                break
                            }
                            is PairDecision.Err -> {
                                send(PairErrMessage(code = decision.code, retryAfterMs = decision.retryAfterMs))
                                if (decision.code == "locked") continue
                                break
                            }
                            is PairDecision.Ok -> {
                                val token = randomToken(32)
                                // 先记住再下发：否则对方下次用这个 token 来 hello 必然失败，
                                // 表现就是「每次投屏都要重新输配对码」。
                                listener.onPaired(msg.hostId, token)
                                send(
                                    PairOkMessage(
                                        sessionToken = token,
                                        tvId = Capabilities.deviceId(),
                                        tvName = Capabilities.deviceName(),
                                        caps = Capabilities.current(),
                                    )
                                )
                                isBusy = true
                                connectedHostName = hostName
                                listener.onConnected(msg.hostId, msg.hostName)
                            }
                        }
                    }

                    is com.ctvlink.tv.core.HelloMessage -> {
                        hostName = msg.hostName
                        if (!listener.onHello(msg.hostId, msg.hostName, msg.sessionToken)) {
                            // token 失效（电视重启后 token 会变）时**不能断开连接**。
                            // 协议约定是：告知失效，然后继续用同一条连接走配对流程。
                            // 原来这里 break 掉连接，Host 弹出配对框、用户输完码再发 pair_req 时
                            // 连接早就没了，表现为「输入配对码后提示 控制通道未连接」。
                            send(PairErrMessage(code = "token"))
                        } else {
                            isBusy = true
                            connectedHostName = msg.hostName
                            send(
                                WelcomeMessage(
                                    sessionId = (System.currentTimeMillis() and 0x7FFFFFFF).toLong(),
                                    caps = Capabilities.current(),
                                )
                            )
                            listener.onConnected(msg.hostId, msg.hostName)
                        }
                    }

                    else -> listener.onMessage(msg)
                }
            }
        } catch (e: Exception) {
            // 断开属于常态，不打印堆栈
        } finally {
            disconnect("closed")
        }
    }

    fun send(message: Any) {
        // 必须在专用写线程上完成写出。
        // 调用方可能是主线程（Surface 回调、1Hz 统计定时器），而 Android 的
        // StrictMode 会对主线程 socket 写入抛 NetworkOnMainThreadException ——
        // 这个异常以前被 runCatching 静默吞掉，表现为"电视端明明开流成功，
        // 但 Host 永远收不到 stream_ready 和 stats"。
        val frame = try {
            ControlCodec.encode(message)
        } catch (e: Exception) {
            android.util.Log.e("CTVLink", "encode failed: ${message.javaClass.simpleName}", e)
            return
        }
        writeExecutor.execute {
            synchronized(sendLock) {
                val o = out
                if (o == null) {
                    android.util.Log.w("CTVLink", "send: 连接已关闭，丢弃 ${message.javaClass.simpleName}")
                    return@synchronized
                }
                try {
                    o.write(frame)
                    o.flush()
                    android.util.Log.i("CTVLink", "TX ${frame.size}B ${message.javaClass.simpleName}")
                } catch (e: Exception) {
                    android.util.Log.e("CTVLink", "send failed: ${message.javaClass.simpleName}", e)
                }
            }
        }
    }

    private fun disconnect(reason: String) {
        val was = client != null
        runCatching { out?.close() }
        runCatching { client?.close() }
        out = null
        client = null
        isBusy = false
        connectedHostName = ""
        if (was) listener.onDisconnected(reason)
    }

    fun stop() {
        running.set(false)
        disconnect("shutdown")
        runCatching { server?.close() }
        server = null
        thread = null
        // 用 shutdown 而不是 shutdownNow：让已排队的消息尽量写出去
        runCatching { writeExecutor.shutdown() }
    }

    /** 校验：pin 的 SHA256 必须等于 Host 送来的值，且 nonce 未过期。 */
    fun verifyPin(pinSha256: String, nonce: String): Boolean {
        if (System.currentTimeMillis() - pinIssuedAt > 300_000) return false  // 码 5 分钟过期
        if (nonce != currentNonce) return false
        val expected = sha256Hex(currentPin + ":" + nonce)
        return constantTimeEquals(expected, pinSha256)
    }

    companion object {
        fun randomToken(bytes: Int): String {
            val b = ByteArray(bytes)
            Random.nextBytes(b)
            return b.joinToString("") { "%02x".format(it) }
        }

        fun sha256Hex(s: String): String {
            val d = MessageDigest.getInstance("SHA-256").digest(s.toByteArray(Charsets.UTF_8))
            return d.joinToString("") { "%02x".format(it) }
        }

        /** 避免逐字节比较泄露时序信息。 */
        private fun constantTimeEquals(a: String, b: String): Boolean {
            if (a.length != b.length) return false
            var r = 0
            for (i in a.indices) r = r or (a[i].code xor b[i].code)
            return r == 0
        }
    }
}
