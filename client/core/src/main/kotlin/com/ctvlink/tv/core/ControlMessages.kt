package com.ctvlink.tv.core

import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive

object ControlMessageTypes {
    const val PAIR_REQ = "pair_req"
    const val PAIR_OK = "pair_ok"
    const val PAIR_ERR = "pair_err"
    const val HELLO = "hello"
    const val WELCOME = "welcome"
    const val STREAM_START = "stream_start"
    const val STREAM_READY = "stream_ready"
    const val STREAM_RECONFIG = "stream_reconfig"
    const val STREAM_STOP = "stream_stop"
    const val STATS = "stats"
    const val AUDIO_MODE_REQ = "audio_mode_req"
    const val KEYFRAME_REQ = "keyframe_req"
    const val KEYFRAME_ACK = "keyframe_ack"
    const val NACK = "nack"
    const val BUSY = "busy"
    const val PING = "ping"
    const val PONG = "pong"
}

@Serializable
data class DeviceCaps(
    @SerialName("codecs") val codecs: List<String> = emptyList(),
    @SerialName("max_w") val maxW: Int = 1920,
    @SerialName("max_h") val maxH: Int = 1080,
    @SerialName("max_fps") val maxFps: Int = 30,
    @SerialName("hevc_main10") val hevcMain10: Boolean = false,
    @SerialName("audio_pcm") val audioPcm: Boolean = true,
    @SerialName("audio_aac") val audioAac: Boolean = true,
) {
    fun supports(codec: String) = codecs.contains(codec)
}

@Serializable
data class AudioParams(
    @SerialName("codec") val codec: String = "pcm",
    @SerialName("rate") val rate: Int = ProtocolConstants.AUDIO_RATE,
    @SerialName("ch") val ch: Int = ProtocolConstants.AUDIO_CH,
    @SerialName("bits") val bits: Int = ProtocolConstants.AUDIO_BITS,
    @SerialName("packet_ms") val packetMs: Int = ProtocolConstants.AUDIO_PACKET_MS,
    @SerialName("pad_ms") val padMs: Int = 0,
)

@Serializable
data class VideoStats(
    @SerialName("recv_fps") val recvFps: Double = 0.0,
    @SerialName("lost_rate") val lostRate: Double = 0.0,
    @SerialName("dec_queue") val decQueue: Int = 0,
    @SerialName("buf_frames") val bufFrames: Int = 0,
    @SerialName("dec_ms") val decMs: Double = 0.0,
)

@Serializable
data class AudioStats(
    @SerialName("buf_ms") val bufMs: Int = 0,
    @SerialName("underrun") val underrun: Int = 0,
    @SerialName("plc_pkts") val plcPkts: Int = 0,
    @SerialName("lost_rate") val lostRate: Double = 0.0,
)

@Serializable
data class PairReqMessage(
    @SerialName("ver") val ver: Int = ProtocolConstants.VERSION,
    @SerialName("host_id") val hostId: String = "",
    @SerialName("host_name") val hostName: String = "",
    @SerialName("nonce") val nonce: String = "",
    @SerialName("pin_sha256") val pinSha256: String = "",
)

@Serializable
data class PairOkMessage(
    @SerialName("t") val t: String = ControlMessageTypes.PAIR_OK,
    @SerialName("session_token") val sessionToken: String = "",
    @SerialName("tv_id") val tvId: String = "",
    @SerialName("tv_name") val tvName: String = "",
    @SerialName("caps") val caps: DeviceCaps? = null,
)

@Serializable
data class PairErrMessage(
    @SerialName("t") val t: String = ControlMessageTypes.PAIR_ERR,
    @SerialName("code") val code: String = "pin",
    @SerialName("retry_after_ms") val retryAfterMs: Int = 0,
)

@Serializable
data class HelloMessage(
    @SerialName("t") val t: String = ControlMessageTypes.HELLO,
    @SerialName("ver") val ver: Int = ProtocolConstants.VERSION,
    @SerialName("host_id") val hostId: String = "",
    @SerialName("host_name") val hostName: String = "",
    @SerialName("session_token") val sessionToken: String = "",
)

@Serializable
data class WelcomeMessage(
    @SerialName("t") val t: String = ControlMessageTypes.WELCOME,
    @SerialName("ver") val ver: Int = ProtocolConstants.VERSION,
    @SerialName("session_id") val sessionId: Long = 0,
    @SerialName("caps") val caps: DeviceCaps? = null,
)

@Serializable
data class StreamStartMessage(
    @SerialName("t") val t: String = ControlMessageTypes.STREAM_START,
    @SerialName("session_id") val sessionId: Long = 0,
    @SerialName("w") val width: Int = 1920,
    @SerialName("h") val height: Int = 1080,
    @SerialName("fps") val fps: Int = 30,
    @SerialName("codec") val codec: String = "hevc",
    @SerialName("bitrate_kbps") val bitrateKbps: Int = 8000,
    @SerialName("gop") val gop: Int = 30,
    @SerialName("udp_port") val udpPort: Int = ProtocolConstants.PORT_MEDIA,
    @SerialName("audio") val audio: AudioParams? = null,
)

@Serializable
data class StreamReadyMessage(
    @SerialName("t") val t: String = ControlMessageTypes.STREAM_READY,
    @SerialName("udp_port") val udpPort: Int = ProtocolConstants.PORT_MEDIA,
    @SerialName("recv_buf_bytes") val recvBufBytes: Int = 0,
    @SerialName("audio_ready") val audioReady: Boolean = false,
)

@Serializable
data class StreamReconfigMessage(
    @SerialName("t") val t: String = ControlMessageTypes.STREAM_RECONFIG,
    @SerialName("w") val width: Int = 1920,
    @SerialName("h") val height: Int = 1080,
    @SerialName("fps") val fps: Int = 30,
    @SerialName("codec") val codec: String = "hevc",
    @SerialName("bitrate_kbps") val bitrateKbps: Int = 8000,
    @SerialName("gop") val gop: Int = 30,
    @SerialName("udp_port") val udpPort: Int = ProtocolConstants.PORT_MEDIA,
    @SerialName("audio") val audio: AudioParams? = null,
)

@Serializable
data class StreamStopMessage(
    @SerialName("t") val t: String = ControlMessageTypes.STREAM_STOP,
    @SerialName("reason") val reason: String = "user",
)

@Serializable
data class StatsMessage(
    @SerialName("t") val t: String = ControlMessageTypes.STATS,
    @SerialName("video") val video: VideoStats = VideoStats(),
    @SerialName("audio") val audio: AudioStats = AudioStats(),
    @SerialName("rtt_ms") val rttMs: Int = 0,
    @SerialName("av_drift_ms") val avDriftMs: Int = 0,
)

@Serializable
data class AudioModeReqMessage(
    @SerialName("t") val t: String = ControlMessageTypes.AUDIO_MODE_REQ,
    @SerialName("mode") val mode: String = "aac",
    @SerialName("reason") val reason: String = "bandwidth",
)

@Serializable
data class KeyframeReqMessage(
    @SerialName("t") val t: String = ControlMessageTypes.KEYFRAME_REQ,
    @SerialName("reason") val reason: String = "user",
)

@Serializable
data class KeyframeAckMessage(
    @SerialName("t") val t: String = ControlMessageTypes.KEYFRAME_ACK,
)

@Serializable
data class NackMessage(
    @SerialName("t") val t: String = ControlMessageTypes.NACK,
    @SerialName("frame_id") val frameId: Long = 0,
    @SerialName("frag_idxs") val fragIdxs: List<Int> = emptyList(),
    @SerialName("req_id") val reqId: Int = 0,
)

@Serializable
data class BusyMessage(
    @SerialName("t") val t: String = ControlMessageTypes.BUSY,
    @SerialName("owner_name") val ownerName: String = "",
    @SerialName("since_ms") val sinceMs: Long = 0,
)

@Serializable
data class PingMessage(
    @SerialName("t") val t: String = ControlMessageTypes.PING,
    @SerialName("t0") val t0: Long = 0,
)

@Serializable
data class PongMessage(
    @SerialName("t") val t: String = ControlMessageTypes.PONG,
    @SerialName("t0") val t0: Long = 0,
    @SerialName("t1") val t1: Long = 0,
)

/** 控制帧编解码：[4B LE 长度][UTF-8 JSON]。 */
object ControlCodec {
    val json: Json = Json {
        ignoreUnknownKeys = true
        encodeDefaults = true
        explicitNulls = false
    }

    fun encode(msg: Any): ByteArray {
        val text = when (msg) {
            is PairReqMessage -> json.encodeToString(PairReqMessage.serializer(), msg)
            is PairOkMessage -> json.encodeToString(PairOkMessage.serializer(), msg)
            is PairErrMessage -> json.encodeToString(PairErrMessage.serializer(), msg)
            is HelloMessage -> json.encodeToString(HelloMessage.serializer(), msg)
            is WelcomeMessage -> json.encodeToString(WelcomeMessage.serializer(), msg)
            is StreamStartMessage -> json.encodeToString(StreamStartMessage.serializer(), msg)
            is StreamReadyMessage -> json.encodeToString(StreamReadyMessage.serializer(), msg)
            is StreamReconfigMessage -> json.encodeToString(StreamReconfigMessage.serializer(), msg)
            is StreamStopMessage -> json.encodeToString(StreamStopMessage.serializer(), msg)
            is StatsMessage -> json.encodeToString(StatsMessage.serializer(), msg)
            is AudioModeReqMessage -> json.encodeToString(AudioModeReqMessage.serializer(), msg)
            is KeyframeReqMessage -> json.encodeToString(KeyframeReqMessage.serializer(), msg)
            is KeyframeAckMessage -> json.encodeToString(KeyframeAckMessage.serializer(), msg)
            is NackMessage -> json.encodeToString(NackMessage.serializer(), msg)
            is BusyMessage -> json.encodeToString(BusyMessage.serializer(), msg)
            is PingMessage -> json.encodeToString(PingMessage.serializer(), msg)
            is PongMessage -> json.encodeToString(PongMessage.serializer(), msg)
            else -> error("unsupported message: ${msg::class.simpleName}")
        }
        val payload = text.toByteArray(Charsets.UTF_8)
        val out = ByteArray(4 + payload.size)
        MediaHeader.putU32(out, 0, payload.size.toLong())
        payload.copyInto(out, 4)
        return out
    }

    /** 从 JSON 文本解析；未知 t 返回 null（调用方记日志并忽略）。 */
    fun decode(text: String): Any? {
        return try {
            val root = json.parseToJsonElement(text).jsonObject
            val t = root["t"]?.jsonPrimitive?.content ?: return null
            when (t) {
                ControlMessageTypes.PAIR_REQ -> json.decodeFromString(PairReqMessage.serializer(), text)
                ControlMessageTypes.PAIR_OK -> json.decodeFromString(PairOkMessage.serializer(), text)
                ControlMessageTypes.PAIR_ERR -> json.decodeFromString(PairErrMessage.serializer(), text)
                ControlMessageTypes.HELLO -> json.decodeFromString(HelloMessage.serializer(), text)
                ControlMessageTypes.WELCOME -> json.decodeFromString(WelcomeMessage.serializer(), text)
                ControlMessageTypes.STREAM_START -> json.decodeFromString(StreamStartMessage.serializer(), text)
                ControlMessageTypes.STREAM_READY -> json.decodeFromString(StreamReadyMessage.serializer(), text)
                ControlMessageTypes.STREAM_RECONFIG -> json.decodeFromString(StreamReconfigMessage.serializer(), text)
                ControlMessageTypes.STREAM_STOP -> json.decodeFromString(StreamStopMessage.serializer(), text)
                ControlMessageTypes.STATS -> json.decodeFromString(StatsMessage.serializer(), text)
                ControlMessageTypes.AUDIO_MODE_REQ -> json.decodeFromString(AudioModeReqMessage.serializer(), text)
                ControlMessageTypes.KEYFRAME_REQ -> json.decodeFromString(KeyframeReqMessage.serializer(), text)
                ControlMessageTypes.KEYFRAME_ACK -> json.decodeFromString(KeyframeAckMessage.serializer(), text)
                ControlMessageTypes.NACK -> json.decodeFromString(NackMessage.serializer(), text)
                ControlMessageTypes.BUSY -> json.decodeFromString(BusyMessage.serializer(), text)
                ControlMessageTypes.PING -> json.decodeFromString(PingMessage.serializer(), text)
                ControlMessageTypes.PONG -> json.decodeFromString(PongMessage.serializer(), text)
                else -> null
            }
        } catch (e: Exception) {
            null
        }
    }
}
