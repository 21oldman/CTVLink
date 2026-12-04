using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CTVLink.Protocol;

public static class ControlMessageTypes
{
    public const string PairReq = "pair_req";
    public const string PairOk = "pair_ok";
    public const string PairErr = "pair_err";
    public const string Hello = "hello";
    public const string Welcome = "welcome";
    public const string StreamStart = "stream_start";
    public const string StreamReady = "stream_ready";
    public const string StreamReconfig = "stream_reconfig";
    public const string StreamStop = "stream_stop";
    public const string Stats = "stats";
    public const string AudioModeReq = "audio_mode_req";
    public const string KeyframeReq = "keyframe_req";
    public const string KeyframeAck = "keyframe_ack";
    public const string Nack = "nack";
    public const string Busy = "busy";
    public const string Ping = "ping";
    public const string Pong = "pong";
}

/// <summary>控制消息公共字段。所有消息的 JSON 必带 t。</summary>
public abstract class ControlMessage
{
    /// <summary>消息类型。不直接序列化 —— 见下面的 T。</summary>
    [JsonIgnore] public abstract string Type { get; }

    /// <summary>
    /// 协议线上字段 t。
    /// 不能直接给 Type 打 [JsonPropertyName("t")]：Type 是 abstract、派生类 override，
    /// System.Text.Json 会把 override 当成另一个属性，结果是 JSON 里同时出现 "Type" 和 "t"。
    /// 用一个独立只读属性转发，线上就只会有 t。
    /// </summary>
    [JsonPropertyName("t")] public string T => Type;
}

public sealed class DeviceCaps
{
    [JsonPropertyName("codecs")] public string[] Codecs { get; set; } = [];
    [JsonPropertyName("max_w")] public int MaxW { get; set; }
    [JsonPropertyName("max_h")] public int MaxH { get; set; }
    [JsonPropertyName("max_fps")] public int MaxFps { get; set; }
    [JsonPropertyName("hevc_main10")] public bool HevcMain10 { get; set; }
    [JsonPropertyName("audio_pcm")] public bool AudioPcm { get; set; }
    [JsonPropertyName("audio_aac")] public bool AudioAac { get; set; }

    public bool Supports(string codec) => Array.IndexOf(Codecs, codec) >= 0;
}

public sealed class AudioParams
{
    [JsonPropertyName("codec")] public string Codec { get; set; } = "pcm";
    [JsonPropertyName("rate")] public int Rate { get; set; } = ProtocolConstants.AUDIO_RATE;
    [JsonPropertyName("ch")] public int Ch { get; set; } = ProtocolConstants.AUDIO_CH;
    [JsonPropertyName("bits")] public int Bits { get; set; } = ProtocolConstants.AUDIO_BITS;
    [JsonPropertyName("packet_ms")] public int PacketMs { get; set; } = ProtocolConstants.AUDIO_PACKET_MS;
    /// <summary>为对齐视频而给音频额外垫的静音时长（毫秒）。</summary>
    [JsonPropertyName("pad_ms")] public int PadMs { get; set; }
}

public sealed class PairReqMessage : ControlMessage
{
    public override string Type => ControlMessageTypes.PairReq;
    [JsonPropertyName("ver")] public int Ver { get; set; } = ProtocolConstants.VERSION;
    [JsonPropertyName("host_id")] public string HostId { get; set; } = "";
    [JsonPropertyName("host_name")] public string HostName { get; set; } = "";
    [JsonPropertyName("nonce")] public string Nonce { get; set; } = "";
    [JsonPropertyName("pin_sha256")] public string PinSha256 { get; set; } = "";
}

public sealed class PairOkMessage : ControlMessage
{
    public override string Type => ControlMessageTypes.PairOk;
    [JsonPropertyName("session_token")] public string SessionToken { get; set; } = "";
    [JsonPropertyName("tv_id")] public string TvId { get; set; } = "";
    [JsonPropertyName("tv_name")] public string TvName { get; set; } = "";
    [JsonPropertyName("caps")] public DeviceCaps? Caps { get; set; }
}

public sealed class PairErrMessage : ControlMessage
{
    public override string Type => ControlMessageTypes.PairErr;
    [JsonPropertyName("code")] public string Code { get; set; } = "pin";
    [JsonPropertyName("retry_after_ms")] public int RetryAfterMs { get; set; }
}

public sealed class HelloMessage : ControlMessage
{
    public override string Type => ControlMessageTypes.Hello;
    [JsonPropertyName("ver")] public int Ver { get; set; } = ProtocolConstants.VERSION;
    [JsonPropertyName("host_id")] public string HostId { get; set; } = "";
    [JsonPropertyName("host_name")] public string HostName { get; set; } = "";
    [JsonPropertyName("session_token")] public string SessionToken { get; set; } = "";
}

public sealed class WelcomeMessage : ControlMessage
{
    public override string Type => ControlMessageTypes.Welcome;
    [JsonPropertyName("ver")] public int Ver { get; set; } = ProtocolConstants.VERSION;
    [JsonPropertyName("session_id")] public uint SessionId { get; set; }
    [JsonPropertyName("caps")] public DeviceCaps? Caps { get; set; }
}

public sealed class StreamStartMessage : ControlMessage
{
    public override string Type => ControlMessageTypes.StreamStart;
    [JsonPropertyName("session_id")] public uint SessionId { get; set; }
    [JsonPropertyName("w")] public int Width { get; set; }
    [JsonPropertyName("h")] public int Height { get; set; }
    [JsonPropertyName("fps")] public int Fps { get; set; }
    [JsonPropertyName("codec")] public string Codec { get; set; } = "hevc";
    [JsonPropertyName("bitrate_kbps")] public int BitrateKbps { get; set; }
    [JsonPropertyName("gop")] public int Gop { get; set; }
    [JsonPropertyName("udp_port")] public int UdpPort { get; set; } = ProtocolConstants.PORT_MEDIA;
    [JsonPropertyName("audio")] public AudioParams? Audio { get; set; }
}

public sealed class StreamReadyMessage : ControlMessage
{
    public override string Type => ControlMessageTypes.StreamReady;
    [JsonPropertyName("udp_port")] public int UdpPort { get; set; }
    [JsonPropertyName("recv_buf_bytes")] public int RecvBufBytes { get; set; }
    [JsonPropertyName("audio_ready")] public bool AudioReady { get; set; }
}

public sealed class StreamReconfigMessage : ControlMessage
{
    public override string Type => ControlMessageTypes.StreamReconfig;
    [JsonPropertyName("w")] public int Width { get; set; }
    [JsonPropertyName("h")] public int Height { get; set; }
    [JsonPropertyName("fps")] public int Fps { get; set; }
    [JsonPropertyName("codec")] public string Codec { get; set; } = "hevc";
    [JsonPropertyName("bitrate_kbps")] public int BitrateKbps { get; set; }
    [JsonPropertyName("gop")] public int Gop { get; set; }
    [JsonPropertyName("udp_port")] public int UdpPort { get; set; }
    [JsonPropertyName("audio")] public AudioParams? Audio { get; set; }
}

public sealed class StreamStopMessage : ControlMessage
{
    public override string Type => ControlMessageTypes.StreamStop;
    [JsonPropertyName("reason")] public string Reason { get; set; } = "user";
}

public sealed class VideoStats
{
    [JsonPropertyName("recv_fps")] public double RecvFps { get; set; }
    [JsonPropertyName("lost_rate")] public double LostRate { get; set; }
    [JsonPropertyName("dec_queue")] public int DecQueue { get; set; }
    [JsonPropertyName("buf_frames")] public int BufFrames { get; set; }
    [JsonPropertyName("dec_ms")] public double DecMs { get; set; }
}

public sealed class AudioStats
{
    [JsonPropertyName("buf_ms")] public int BufMs { get; set; }
    [JsonPropertyName("underrun")] public int Underrun { get; set; }
    [JsonPropertyName("plc_pkts")] public int PlcPkts { get; set; }
    [JsonPropertyName("lost_rate")] public double LostRate { get; set; }
}

public sealed class StatsMessage : ControlMessage
{
    public override string Type => ControlMessageTypes.Stats;
    [JsonPropertyName("video")] public VideoStats Video { get; set; } = new();
    [JsonPropertyName("audio")] public AudioStats Audio { get; set; } = new();
    [JsonPropertyName("rtt_ms")] public int RttMs { get; set; }
    [JsonPropertyName("av_drift_ms")] public int AvDriftMs { get; set; }
}

public sealed class AudioModeReqMessage : ControlMessage
{
    public override string Type => ControlMessageTypes.AudioModeReq;
    [JsonPropertyName("mode")] public string Mode { get; set; } = "aac";
    [JsonPropertyName("reason")] public string Reason { get; set; } = "bandwidth";
}

public sealed class KeyframeReqMessage : ControlMessage
{
    public override string Type => ControlMessageTypes.KeyframeReq;
    [JsonPropertyName("reason")] public string Reason { get; set; } = "user";
}

public sealed class KeyframeAckMessage : ControlMessage
{
    public override string Type => ControlMessageTypes.KeyframeAck;
}

public sealed class NackMessage : ControlMessage
{
    public override string Type => ControlMessageTypes.Nack;
    [JsonPropertyName("frame_id")] public uint FrameId { get; set; }
    [JsonPropertyName("frag_idxs")] public int[] FragIdxs { get; set; } = [];
    [JsonPropertyName("req_id")] public int ReqId { get; set; }
}

public sealed class BusyMessage : ControlMessage
{
    public override string Type => ControlMessageTypes.Busy;
    [JsonPropertyName("owner_name")] public string OwnerName { get; set; } = "";
    [JsonPropertyName("since_ms")] public long SinceMs { get; set; }
}

public sealed class PingMessage : ControlMessage
{
    public override string Type => ControlMessageTypes.Ping;
    [JsonPropertyName("t0")] public long T0 { get; set; }
}

public sealed class PongMessage : ControlMessage
{
    public override string Type => ControlMessageTypes.Pong;
    [JsonPropertyName("t0")] public long T0 { get; set; }
    [JsonPropertyName("t1")] public long T1 { get; set; }
}

/// <summary>
/// 控制帧编解码：<c>[u32 LE length][UTF-8 JSON]</c>，length 不含自身。
/// </summary>
public static class ControlCodec
{
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public static byte[] EncodeJson(ControlMessage msg) => JsonSerializer.SerializeToUtf8Bytes(msg, msg.GetType(), Options);

    /// <summary>序列化为带 4 字节长度前缀的完整帧。</summary>
    public static byte[] EncodeFrame(ControlMessage msg)
    {
        var json = EncodeJson(msg);
        if (json.Length > ProtocolConstants.CONTROL_MAX_JSON)
            throw new InvalidOperationException($"control message too large: {json.Length}");

        var frame = new byte[4 + json.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)json.Length);
        json.CopyTo(frame.AsSpan(4));
        return frame;
    }

    /// <summary>从 JSON 字节解析为具体消息类型。无法识别返回 null。</summary>
    public static ControlMessage? DecodeJson(ReadOnlySpan<byte> json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json.ToArray());
            if (!doc.RootElement.TryGetProperty("t", out var tEl)) return null;
            var t = tEl.GetString();
            return t switch
            {
                ControlMessageTypes.PairReq => JsonSerializer.Deserialize<PairReqMessage>(json, Options),
                ControlMessageTypes.PairOk => JsonSerializer.Deserialize<PairOkMessage>(json, Options),
                ControlMessageTypes.PairErr => JsonSerializer.Deserialize<PairErrMessage>(json, Options),
                ControlMessageTypes.Hello => JsonSerializer.Deserialize<HelloMessage>(json, Options),
                ControlMessageTypes.Welcome => JsonSerializer.Deserialize<WelcomeMessage>(json, Options),
                ControlMessageTypes.StreamStart => JsonSerializer.Deserialize<StreamStartMessage>(json, Options),
                ControlMessageTypes.StreamReady => JsonSerializer.Deserialize<StreamReadyMessage>(json, Options),
                ControlMessageTypes.StreamReconfig => JsonSerializer.Deserialize<StreamReconfigMessage>(json, Options),
                ControlMessageTypes.StreamStop => JsonSerializer.Deserialize<StreamStopMessage>(json, Options),
                ControlMessageTypes.Stats => JsonSerializer.Deserialize<StatsMessage>(json, Options),
                ControlMessageTypes.AudioModeReq => JsonSerializer.Deserialize<AudioModeReqMessage>(json, Options),
                ControlMessageTypes.KeyframeReq => JsonSerializer.Deserialize<KeyframeReqMessage>(json, Options),
                ControlMessageTypes.KeyframeAck => JsonSerializer.Deserialize<KeyframeAckMessage>(json, Options),
                ControlMessageTypes.Nack => JsonSerializer.Deserialize<NackMessage>(json, Options),
                ControlMessageTypes.Busy => JsonSerializer.Deserialize<BusyMessage>(json, Options),
                ControlMessageTypes.Ping => JsonSerializer.Deserialize<PingMessage>(json, Options),
                ControlMessageTypes.Pong => JsonSerializer.Deserialize<PongMessage>(json, Options),
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
