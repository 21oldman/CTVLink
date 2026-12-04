// EncoderProbe.cpp — 编码器能力探测。
//
// 只查 FFmpeg 的编码器注册表（avcodec_find_encoder_by_name），**不创建**编码器上下文：
// 建一次 NVENC/QSV 上下文要几十毫秒，UI 线程枚举编码器会被卡住。
//
// 但**必须按本机 GPU 厂商过滤**：FFmpeg 编进来的编码器是全集，
// Intel 机器上同样能查到 hevc_amf（AMD）。不过滤的话 UI 会列出根本用不了的选项，
// 用户选了之后 Open 阶段失败、静默回退到别家的编码器 ——
// 界面上写着 hevc_amf·4096×2160，实际跑的是 h264_qsv，完全是误导。
//
// 顺序与设计文档 4.2 / 6.3 的降级链一致，硬件在前、软编兜底：
//   hevc_nvenc → hevc_qsv → hevc_amf → h264_nvenc → h264_qsv → h264_amf → libx265 → libx264
#include "NativeTypes.h"

#ifdef CTV_HAVE_FFMPEG
/* 本机 FFmpeg 头文件没有 extern "C" 保护，必须自己包一层（见 EncoderFfmpeg.cpp 同处注释） */
extern "C" {
#include <libavcodec/avcodec.h>
}
#endif

#ifdef _WIN32
#include <dxgi.h>
#pragma comment(lib, "dxgi.lib")
#endif

namespace ctv {
namespace {

struct Candidate {
    const char* name;
    int         codec;    /* 1=H264 2=HEVC */
    bool        is_hw;
    int         max_w;
    int         max_h;
};

// max_w/max_h 取保守值：真实上限还取决于驱动、显存与编码会话数，
// 这里只用于上层判断「这个分辨率该不该选它」，宁可给低不要给高。
constexpr Candidate kCandidates[] = {
    {"hevc_nvenc", 2, true,  7680, 4320},
    {"hevc_qsv",   2, true,  4096, 2304},
    {"hevc_amf",   2, true,  4096, 2160},
    {"h264_nvenc", 1, true,  7680, 4320},
    {"h264_qsv",   1, true,  4096, 2304},
    {"h264_amf",   1, true,  4096, 2160},
    {"libx265",    2, false, 7680, 4320},
    {"libx264",    1, false, 4096, 2160},
};

/* 本机主显卡的厂商 ID：0x8086 Intel、0x10DE NVIDIA、0x1002 AMD。
 * 拿不到就返回 0，此时不做过滤（宁可多列，也不能把能用的编码器滤掉）。 */
unsigned GpuVendorId() {
#ifdef _WIN32
    IDXGIFactory* factory = nullptr;
    if (FAILED(CreateDXGIFactory(__uuidof(IDXGIFactory), reinterpret_cast<void**>(&factory))) || !factory)
        return 0;
    unsigned vendor = 0;
    IDXGIAdapter* adapter = nullptr;
    if (SUCCEEDED(factory->EnumAdapters(0, &adapter)) && adapter) {
        DXGI_ADAPTER_DESC desc{};
        if (SUCCEEDED(adapter->GetDesc(&desc))) vendor = desc.VendorId;
        adapter->Release();
    }
    factory->Release();
    return vendor;
#else
    return 0;
#endif
}

/* 编码器名是否属于该厂商。软件编码器（libx264/libx265）任何厂商都保留。 */
bool VendorMatches(const std::string& name, unsigned vendor) {
    if (vendor == 0) return true;
    if (name.find("_nvenc") != std::string::npos) return vendor == 0x10DE;
    if (name.find("_qsv")   != std::string::npos) return vendor == 0x8086;
    if (name.find("_amf")   != std::string::npos) return vendor == 0x1002;
    return true;   /* libx264 / libx265 等 */
}

}  // namespace

std::vector<ProbeResult> ProbeEncoders() {
    std::vector<ProbeResult> out;
#ifdef CTV_HAVE_FFMPEG
    try {
        out.reserve(std::size(kCandidates));
        const unsigned vendor = GpuVendorId();
        for (const auto& c : kCandidates) {
            if (avcodec_find_encoder_by_name(c.name) == nullptr) continue;
            if (!VendorMatches(c.name, vendor)) continue;
            ProbeResult r;
            r.name  = c.name;
            r.codec = c.codec;
            r.is_hw = c.is_hw;
            r.max_w = c.max_w;
            r.max_h = c.max_h;
            out.push_back(std::move(r));
        }
    } catch (...) {
        // 探测失败宁可返回已收集到的部分，也不要让异常穿出 DLL 边界
    }
#endif
    return out;
}

}  // namespace ctv
