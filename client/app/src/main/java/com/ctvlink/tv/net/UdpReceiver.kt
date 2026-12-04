package com.ctvlink.tv.net

import com.ctvlink.tv.core.MediaHeader
import com.ctvlink.tv.core.ProtocolConstants
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetSocketAddress
import java.net.SocketException

/**
 * 媒体通道接收端：绑定 UDP 端口，按包头 type 分流到视频/音频管线。
 *
 * 单线程收包 + 分发。分发本身是廉价的（只做一次头解析和两次函数调用），
 * 真正的耗时（重组、解码、写音频）都在各自的线程里，不阻塞这里。
 */
class UdpReceiver(
    private val port: Int,
    private val onVideoPacket: (MediaHeader, ByteArray, Int, Int) -> Unit,
    private val onAudioPacket: (MediaHeader, ByteArray, Int, Int) -> Unit,
    private val onDropped: (String) -> Unit = {},
) {
    @Volatile private var running = false
    private var socket: DatagramSocket? = null
    private var thread: Thread? = null

    /** 实测接收缓冲大小，用于回填 stream_ready.recv_buf_bytes。 */
    @Volatile var actualRecvBuffer = 0
        private set

    @Volatile var packetsReceived = 0L
        private set
    @Volatile var bytesReceived = 0L
        private set
    @Volatile var badPackets = 0L
        private set
    @Volatile var wrongSession = 0L
        private set

    var sessionId: Long = -1

    fun start(): Boolean {
        if (running) return true
        return try {
            val s = DatagramSocket(null)
            s.reuseAddress = true
            s.broadcast = false
            // 必须在 bind 之前设置：4K 关键帧一次 300 片，默认 64KB 缓冲会丢在协议栈里
            runCatching { s.receiveBufferSize = 2 * 1024 * 1024 }
            s.bind(InetSocketAddress(port))
            actualRecvBuffer = runCatching { s.receiveBufferSize }.getOrDefault(0)
            socket = s
            running = true
            thread = Thread({ loop(s) }, "ctv-udp").apply {
                priority = Thread.MAX_PRIORITY
                start()
            }
            true
        } catch (e: SocketException) {
            onDropped("UDP 绑定失败（端口 $port）：${e.message}")
            false
        }
    }

    private fun loop(s: DatagramSocket) {
        val buf = ByteArray(ProtocolConstants.UDP_PAYLOAD_MAX)
        val pkt = DatagramPacket(buf, buf.size)

        while (running) {
            try {
                pkt.setLength(buf.size)
                s.receive(pkt)
            } catch (e: Exception) {
                if (running) onDropped("收包异常：${e.message}")
                continue
            }

            val n = pkt.length
            if (n < ProtocolConstants.HEADER_SIZE) {
                badPackets++
                continue
            }

            /* 注意：这里绝不能用 return@loop。
             *
             * return@loop 是从 loop() 函数返回，等于把整个收包线程干掉 ——
             * 而 while (running) 循环也就此结束，socket 还在监听但再没人读。
             * 现象：RX pkts 停住、clock 不再前进、画面完全卡死，
             * 但 KeyframeReq / Stats 这些走另一条线程的还照常发。
             *
             * 一个错包（旧会话残留、UDP 延迟包、跨网段广播）就足以触发，
             * 实测 wrongSess=1 之后必然卡死。必须 continue。 */
            val h = MediaHeader.parse(buf, 0)
            if (h == null) {
                badPackets++
                continue
            }

            if (sessionId >= 0 && h.sessionId != sessionId) {
                wrongSession++
                continue
            }

            packetsReceived++
            bytesReceived += n

            val off = ProtocolConstants.HEADER_SIZE
            val len = n - off
            if (len <= 0) continue

            when (h.type) {
                ProtocolConstants.TYPE_VIDEO, ProtocolConstants.TYPE_FEC ->
                    onVideoPacket(h, buf, off, len)
                ProtocolConstants.TYPE_AUDIO ->
                    onAudioPacket(h, buf, off, len)
                else -> badPackets++
            }
        }
    }

    fun stop() {
        running = false
        runCatching { socket?.close() }
        socket = null
        thread?.let { runCatching { it.join(300) } }
        thread = null
    }
}
