namespace CTVLink.Protocol;

/// <summary>
/// 协议常量。**唯一真源是 shared/protocol.md 的 contract:kv 块**，
/// 本文件每一项后面的注释键名必须与之一致，由 tools/verify-contracts.py 校验。
/// 修改任何一项都必须同步 protocol.md、Kotlin 端 ProtocolConstants.kt 与 vectors。
/// </summary>
public static class ProtocolConstants
{
    // <contract
    public const int MAGIC = 0xC7A1;                     // magic
    public const int VERSION = 1;                        // version
    public const int HEADER_SIZE = 28;                   // header_size
    public const int UDP_PAYLOAD_MAX = 1400;             // udp_payload_max
    public const int VIDEO_FRAG_PAYLOAD_MAX = 1360;      // video_frag_payload_max
    public const int AUDIO_PAYLOAD = 960;                // audio_payload
    public const int AUDIO_PACKET_MS = 5;                // audio_packet_ms
    public const int AUDIO_RATE = 48000;                 // audio_rate
    public const int AUDIO_CH = 2;                       // audio_ch
    public const int AUDIO_BITS = 16;                    // audio_bits
    public const int AUDIO_SAMPLES_PER_PACKET = 240;     // audio_samples_per_packet
    public const int TYPE_VIDEO = 1;                     // type_video
    public const int TYPE_AUDIO = 2;                     // type_audio
    public const int TYPE_FEC = 3;                       // type_fec
    public const int CODEC_H264 = 1;                     // codec_h264
    public const int CODEC_HEVC = 2;                     // codec_hevc
    public const int FLAG_KEYFRAME = 1;                  // flag_keyframe
    public const int FLAG_FEC_REPAIR = 2;                // flag_fec_repair
    public const int FLAG_FEC_BLOCK_END = 4;             // flag_fec_block_end
    public const int PORT_CONTROL = 47820;               // port_control
    public const int PORT_MEDIA = 47821;                 // port_media
    public const int PORT_DISCOVERY = 47822;             // port_discovery
    public const string MULTICAST = "239.255.47.82";     // multicast
    public const int HEARTBEAT_MS = 2000;                // heartbeat_ms
    // 15s：电视在解码/渲染高峰时偶尔会晚回 pong，6s 过于激进，
    // 一次网络抖动或 GC 就会误判断线，表现为「投屏不一会就断开」。
    public const int HEARTBEAT_TIMEOUT_MS = 15000;       // heartbeat_timeout_ms
    public const int STATS_INTERVAL_MS = 1000;           // stats_interval_ms
    public const int CONTROL_MAX_JSON = 65536;           // control_max_json
    public const int FEC_BLOCK_SIZE = 8;                 // fec_block_size
    // contract>
}
