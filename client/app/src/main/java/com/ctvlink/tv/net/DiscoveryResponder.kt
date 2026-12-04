package com.ctvlink.tv.net

import com.ctvlink.tv.core.ProtocolConstants
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.buildJsonArray
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.MulticastSocket
import java.net.NetworkInterface
import java.util.concurrent.atomic.AtomicBoolean

/**
 * 发现协议应答端。
 *
 * Host 向子网广播地址与组播地址 239.255.47.82 同时发 probe（双保险：部分 AP 屏蔽广播但放行组播），
 * 电视端收到后单播回 announce。
 *
 * 必须用 MulticastSocket 并 joinGroup，否则收不到组播包；
 * 同时要开启 SO_REUSEADDR，允许多实例/系统服务共存。
 */
class DiscoveryResponder(
    private val controlPort: Int = ProtocolConstants.PORT_CONTROL,
    private val pinProvider: () -> Pair<String, String>,   // pin to nonce
    private val busyProvider: () -> String?,               // 非空表示正被某台电脑占用
) {
    private val running = AtomicBoolean(false)
    private var socket: MulticastSocket? = null
    private var thread: Thread? = null

    @Volatile var probesReceived = 0L
        private set

    /**
     * 只加入一个「有默认网关」的接口进组播组。全部加入会把包收重复，
     * 而且虚拟网卡（Hyper-V/Docker）经常会带来无效接口。
     */
    private fun bestInterface(): NetworkInterface? = runCatching {
        NetworkInterface.getNetworkInterfaces().toList()
            .filter { it.isUp && !it.isLoopback && !it.isVirtual }
            .filter { nif -> nif.inetAddresses.toList().any { !it.isLoopbackAddress && it is java.net.Inet4Address } }
            .maxByOrNull { it.inetAddresses.toList().count { a -> a is java.net.Inet4Address } }
    }.getOrNull()

    fun start(): Boolean {
        if (running.get()) return true
        return try {
            val s = MulticastSocket(null)
            s.reuseAddress = true
            s.bind(InetSocketAddress(ProtocolConstants.PORT_DISCOVERY))
            bestInterface()?.let { nif ->
                runCatching { s.joinGroup(InetSocketAddress(InetAddress.getByName(ProtocolConstants.MULTICAST), ProtocolConstants.PORT_DISCOVERY), nif) }
            }
            socket = s
            running.set(true)
            thread = Thread({ loop(s) }, "ctv-discovery").apply { isDaemon = true; start() }
            true
        } catch (e: Exception) {
            false
        }
    }

    private fun loop(s: MulticastSocket) {
        val buf = ByteArray(2048)
        val pkt = DatagramPacket(buf, buf.size)

        while (running.get()) {
            try {
                pkt.setLength(buf.size)
                s.receive(pkt)
            } catch (e: Exception) {
                if (running.get()) continue else break
            }

            val text = String(pkt.data, 0, pkt.length, Charsets.UTF_8)
            val obj = runCatching { Json.parseToJsonElement(text).jsonObject }.getOrNull() ?: continue
            val t = runCatching { obj["t"]?.jsonPrimitive?.content }.getOrNull() ?: continue
            if (t != "probe") continue

            probesReceived++

            val (pin, nonce) = pinProvider()
            val busy = busyProvider()

            val announce = buildJsonObject {
                put("t", "announce")
                put("ver", ProtocolConstants.VERSION)
                put("tv_id", Capabilities.deviceId())
                put("name", Capabilities.deviceName())
                put("model", android.os.Build.MODEL ?: "Android TV")
                put("w", Capabilities.current().maxW)
                put("h", Capabilities.current().maxH)
                put("codecs", buildJsonArray {
                    Capabilities.current().codecs.forEach { add(kotlinx.serialization.json.JsonPrimitive(it)) }
                })
                put("need_pair", busy == null)
                put("nonce", nonce)
                put("tcp_port", controlPort)
                busy?.let { put("busy_owner", it) }
            }

            val payload = announce.toString().toByteArray(Charsets.UTF_8)
            runCatching {
                s.send(DatagramPacket(payload, payload.size, pkt.address, pkt.port))
            }
        }
    }

    fun stop() {
        running.set(false)
        runCatching { socket?.close() }
        socket = null
        thread = null
    }

    @Suppress("unused")
    private fun unusedJsonObjectType(o: JsonObject) = o
}
