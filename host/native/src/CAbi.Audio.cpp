// CAbi.Audio.cpp — 音频类导出（5 个）。
//
// 这一层只做「编排 + 参数校验 + 异常兜底」，真正的采集在 AudioCapture.cpp（WASAPI loopback）。
// 与视频层保持同一风格：错误只走返回值，err 缓冲里写英文短句（上层直接给日志用）。
//
// 返回值语义（与 CTVEncode.h 一致）：
//   read: 1=有数据 0=超时 -1=设备丢失（必须 restart 或重建）
// 注意：err 在成功时也可能写入内容（例如远程桌面会话的告警），上层应按「非空即提示」处理。

#include "CTVEncode.h"
#include "NativeTypes.h"

#include <cstring>
#include <exception>
#include <new>

#include "AudioCapture.h"

namespace {

void SetErr(char* err, int32_t cap, const char* msg) {
    if (!err || cap <= 0) return;
    strncpy_s(err, static_cast<size_t>(cap), msg ? msg : "", _TRUNCATE);
}

}  // namespace

// 不透明句柄的真实定义。C ABI 只暴露指针。
struct CtvAudio {
    ctv::WasapiLoopbackCapture capture;
};

extern "C" {

CtvAudio* CTV_CALL ctv_audio_create(const CtvAudioConfig* cfg, char* err, int32_t errcap) {
    if (!cfg || cfg->struct_size < sizeof(CtvAudioConfig)) {
        SetErr(err, errcap, "invalid config struct");
        return nullptr;
    }
    // 只支持 48k/16bit/立体声：编码侧（PCM 直传）与 Client 的 AudioTrack 都按这一档写死，
    // 放宽会导致上层静默算错时间轴，所以这里硬性拒绝。
    if (cfg->sample_rate != 48000 || cfg->channels != 2 || cfg->bits != 16) {
        SetErr(err, errcap,
               "unsupported audio format: only 48000Hz/16bit/2ch is supported");
        return nullptr;
    }
    try {
        auto* h = new (std::nothrow) CtvAudio();
        if (!h) {
            SetErr(err, errcap, "out of memory");
            return nullptr;
        }

        const int packetMs = cfg->packet_ms > 0 ? cfg->packet_ms : 5;
        std::string capErr;
        if (h->capture.Start(packetMs, capErr) != 0) {
            SetErr(err, errcap, capErr.empty() ? "audio capture start failed" : capErr.c_str());
            delete h;
            return nullptr;
        }

        // 成功也回填提示：远程桌面下的 loopback 行为不稳定，上层要能提示用户
        if (h->capture.RemoteSession()) {
            SetErr(err, errcap,
                   "remote desktop session: loopback capture may be unstable");
        } else {
            SetErr(err, errcap, "");
        }
        return h;
    } catch (const std::exception& e) {
        SetErr(err, errcap, e.what());
        return nullptr;
    } catch (...) {
        SetErr(err, errcap, "ctv_audio_create: unexpected error");
        return nullptr;
    }
}

int32_t CTV_CALL ctv_audio_read(CtvAudio* a, CtvAudioBlock* out, int32_t timeoutMs) {
    if (!a || !out || out->struct_size < sizeof(CtvAudioBlock)) return CTV_R_ERROR;
    try {
        const uint8_t* data = nullptr;
        int32_t size = 0;
        uint32_t offset = 0;
        int64_t ts = 0;

        const int r = a->capture.Read(timeoutMs, &data, &size, &offset, &ts);
        if (r == 1) {
            out->flags = 0;
            out->data = data;
            out->size = size;
            out->sample_offset = offset;
            out->ts_ms = ts;
            return CTV_R_OK;
        }
        out->data = nullptr;
        out->size = 0;
        out->flags = 0;
        return r == 0 ? CTV_R_NONE : CTV_R_ERROR;
    } catch (...) {
        out->data = nullptr;
        out->size = 0;
        return CTV_R_ERROR;
    }
}

int32_t CTV_CALL ctv_audio_restart(CtvAudio* a) {
    if (!a) return CTV_E_PARAM;
    try {
        std::string err;
        return a->capture.Restart(err) == 0 ? CTV_OK : CTV_E_DEVICE;
    } catch (...) {
        return CTV_E_INTERNAL;
    }
}

int32_t CTV_CALL ctv_audio_latency_ms(CtvAudio* a) {
    if (!a) return 0;
    try {
        return a->capture.LatencyMs();
    } catch (...) {
        return 0;
    }
}

void CTV_CALL ctv_audio_destroy(CtvAudio* a) {
    if (!a) return;
    try {
        a->capture.Stop();
    } catch (...) {
        // 析构路径不抛
    }
    delete a;
}

}  // extern "C"
