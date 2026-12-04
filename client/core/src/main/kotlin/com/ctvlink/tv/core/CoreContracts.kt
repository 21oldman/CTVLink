package com.ctvlink.tv.core

/** 数据报出口（UDP socket / 测试注入）。 */
interface DatagramSink {
    fun send(buf: ByteArray, off: Int, len: Int)
}

/** 一帧重组完成的视频数据（Annex-B）。 */
class AssembledFrame(
    val frameId: Long,
    val ptsMs: Long,
    val isKey: Boolean,
    val codec: Int,
    val data: ByteArray,
    /* 有效字节数。
     *
     * data 可能是按 fragCnt×1360 预分配的超大 buffer（尾部有未使用的空间），
     * 只有前 size 字节是真正的码流。消费方必须用 size 而不是 data.size，
     * 否则会把尾部垃圾字节一起喂给解码器。 */
    val size: Int = data.size,
)

interface FrameSink {
    fun onFrame(frame: AssembledFrame)
}

/**
 * 媒体时间轴。单位毫秒，刻度与 Host 的 ts_ms 相同（同为"自会话开始"的毫秒）。
 *
 * currentMediaTs = (已写入音频帧数 - 缓冲中未播帧数) / 48
 * 这是整个音画同步的基准，见设计文档 5.3.4。
 */
interface MediaClock {
    val valid: Boolean
    /** 此刻扬声器正在播放的媒体时间（毫秒）。未初始化时返回 0。 */
    fun nowMs(): Long
    /** 写入 n 个音频帧（每帧含左右声道）。 */
    fun onWritten(frames: Int)
    /** 用首个音频包的 sample_offset 初始化时间轴。 */
    fun resetTo(sampleOffset: Long)
}

interface VideoDecoderSink {
    fun configure(codec: Int, width: Int, height: Int, csd: ByteArray?)
    fun submit(frame: AssembledFrame)
    fun flush()
    fun release()
}

interface AudioSink {
    fun start(sampleRate: Int, channels: Int, bitsPerSample: Int, padMs: Int): Boolean
    fun write(pcm: ByteArray, off: Int, len: Int)
    /** 已写入但尚未播出的时长。 */
    fun bufferedMs(): Int
    fun stop()
}

interface ControlTransport {
    fun send(frame: ByteArray)
    fun setListener(listener: (ByteArray) -> Unit)
}
