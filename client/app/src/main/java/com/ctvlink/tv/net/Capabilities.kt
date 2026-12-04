package com.ctvlink.tv.net

import android.media.MediaCodecList
import android.media.MediaFormat
import android.os.Build
import android.util.DisplayMetrics
import android.view.Display
import com.ctvlink.tv.core.DeviceCaps

/**
 * 设备能力探测。这一项直接决定 Host 会发出什么码流 —— 报错了就是「发出 4K HEVC 结果电视解不了」。
 *
 * 探测策略：不只查 codecInfo 是否宣称支持，还要看 VideoCapabilities.isSizeSupported，
 * 因为很多低价盒子会宣称支持 HEVC 但 4K 尺寸直接拒绝。
 */
object Capabilities {

    private var cached: DeviceCaps? = null

    /**
     * 物理显示分辨率，取不到时回退 1920x1080。
     *
     * 用 Resources.getSystem() 而非 WindowManager：后者要 context，而能力探测
     * 可能在 Activity 之外被调用（发现应答、配对响应都会走这里）。
     */
    private fun displaySize(): Pair<Int, Int> = try {
        val dm = android.content.res.Resources.getSystem().displayMetrics
        if (dm.widthPixels > 0 && dm.heightPixels > 0) {
            dm.widthPixels to dm.heightPixels
        } else {
            1920 to 1080
        }
    } catch (e: Throwable) {
        1920 to 1080
    }

    @Synchronized
    fun current(): DeviceCaps {
        cached?.let { return it }

        val hevc = supports(MediaFormat.MIMETYPE_VIDEO_HEVC, 3840, 2160)
        val avc = supports(MediaFormat.MIMETYPE_VIDEO_AVC, 3840, 2160)

        val codecs = buildList {
            if (hevc) add("hevc")
            if (avc) add("avc")
        }.ifEmpty { listOf("avc") }

        // 上限取「解码能力」与「物理显示分辨率」的较小值。
        //
        // 只报解码上限会误导 Host 发 4K：这台电视解码 4K 没问题，但面板只有 1080p，
        // 电视内部还要做一次 4K→1080p 缩放，而这次缩放在画面最顶部引入了一条绿线
        // （Host 侧编码帧已验证干净，绿线是电视缩放器产生的）。
        // 按实际显示分辨率协商，就能完全避开这次多余缩放。
        val display = displaySize()
        val maxW = minOf(if (hevc || avc) 3840 else 1920, display.first)
        val maxH = minOf(if (hevc || avc) 2160 else 1080, display.second)

        val caps = DeviceCaps(
            codecs = codecs,
            maxW = maxW,
            maxH = maxH,
            maxFps = maxSupportedFps(if (hevc) MediaFormat.MIMETYPE_VIDEO_HEVC else MediaFormat.MIMETYPE_VIDEO_AVC, maxW, maxH),
            hevcMain10 = false,   // 暂不支持 10bit，避免 Host 误发 Main10
            audioPcm = true,
            audioAac = supportsAudio(MediaFormat.MIMETYPE_AUDIO_AAC),
        )
        cached = caps
        return caps
    }

    private fun supports(mime: String, w: Int, h: Int): Boolean = runCatching {
        MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos.any { info ->
            !info.isEncoder &&
                mime in info.supportedTypes &&
                runCatching {
                    info.getCapabilitiesForType(mime).videoCapabilities?.isSizeSupported(w, h) == true
                }.getOrDefault(false)
        }
    }.getOrDefault(false)

    private fun supportsAudio(mime: String): Boolean = runCatching {
        MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos.any {
            !it.isEncoder && mime in it.supportedTypes
        }
    }.getOrDefault(false)

    private fun maxSupportedFps(mime: String, w: Int, h: Int): Int = runCatching {
        val rates = MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos
            .filter { !it.isEncoder && mime in it.supportedTypes }
            .mapNotNull {
                runCatching {
                    it.getCapabilitiesForType(mime).videoCapabilities?.getSupportedFrameRatesFor(w, h)?.upper
                }.getOrNull()
            }
        val best = rates.maxOrNull()?.toInt() ?: 0
        when {
            best >= 60 -> 60
            best >= 30 -> 30
            else -> 30
        }
    }.getOrDefault(30)

    /** 电视当前 HDMI 输出分辨率（用于 HUD 提示"电视输出非 4K"）。 */
    fun displaySize(display: Display?): Pair<Int, Int> {
        val d = display ?: return 1920 to 1080
        val m = DisplayMetrics()
        @Suppress("DEPRECATION")
        d.getRealMetrics(m)
        return m.widthPixels to m.heightPixels
    }

    fun deviceName(): String = Build.MODEL ?: "Android TV"

    /** 稳定的设备标识（同型号多台会撞，但局域网内够用）。 */
    fun deviceId(): String = com.ctvlink.tv.core.ControlCodec.let {
        val raw = (Build.FINGERPRINT ?: "") + "|" + (Build.SERIAL ?: "")
        ControlServer.sha256Hex(raw).take(16)
    }
}
