package com.ctvlink.tv.core

/**
 * 协议常量。**唯一真源是 shared/protocol.md 的 contract:kv 块**，
 * 每项后的注释键名必须与之一致，由 tools/verify-contracts.py 校验。
 * 修改任何一项都必须同步 protocol.md、C# 端 ProtocolConstants.cs 与 vectors。
 */
object ProtocolConstants {
    // <contract
    const val MAGIC = 0xC7A1                     // magic
    const val VERSION = 1                        // version
    const val HEADER_SIZE = 28                   // header_size
    const val UDP_PAYLOAD_MAX = 1400             // udp_payload_max
    const val VIDEO_FRAG_PAYLOAD_MAX = 1360      // video_frag_payload_max
    const val AUDIO_PAYLOAD = 960                // audio_payload
    const val AUDIO_PACKET_MS = 5                // audio_packet_ms
    const val AUDIO_RATE = 48000                 // audio_rate
    const val AUDIO_CH = 2                       // audio_ch
    const val AUDIO_BITS = 16                    // audio_bits
    const val AUDIO_SAMPLES_PER_PACKET = 240     // audio_samples_per_packet
    const val TYPE_VIDEO = 1                     // type_video
    const val TYPE_AUDIO = 2                     // type_audio
    const val TYPE_FEC = 3                       // type_fec
    const val CODEC_H264 = 1                     // codec_h264
    const val CODEC_HEVC = 2                     // codec_hevc
    const val FLAG_KEYFRAME = 1                  // flag_keyframe
    const val FLAG_FEC_REPAIR = 2                // flag_fec_repair
    const val FLAG_FEC_BLOCK_END = 4             // flag_fec_block_end
    const val PORT_CONTROL = 47820               // port_control
    const val PORT_MEDIA = 47821                 // port_media
    const val PORT_DISCOVERY = 47822             // port_discovery
    const val MULTICAST = "239.255.47.82"        // multicast
    const val HEARTBEAT_MS = 2000                // heartbeat_ms
    // 15s：电脑端在解码高峰偶尔晚回 pong，6s 一次抖动就会误判断线
    const val HEARTBEAT_TIMEOUT_MS = 15000       // heartbeat_timeout_ms
    const val STATS_INTERVAL_MS = 1000           // stats_interval_ms
    const val CONTROL_MAX_JSON = 65536           // control_max_json
    const val FEC_BLOCK_SIZE = 8                 // fec_block_size
    // contract>

    /** 每毫秒的音频帧数（48 帧 = 48kHz / 1000）。用于样点与毫秒互换。 */
    const val AUDIO_FRAMES_PER_MS = AUDIO_RATE / 1000
}
