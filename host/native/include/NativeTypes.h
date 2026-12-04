/*
 * NativeTypes.h — 原生层内部抽象（不导出）
 *
 * 作用：把「采集」与「编码」切成两组可独立开发的实现，二者只通过本文件的接口通信。
 * 采集侧（CaptureDxgi / GdiFallback）负责产出 D3D11 纹理；
 * 编码侧（ColorConvert / EncoderFfmpeg）负责把纹理变成 Annex-B 码流。
 *
 * 两条铁律：
 *  1. 纹理出采集侧时必须已 AddRef，接收方用完必须 Release。谁 AddRef 谁配对 Release。
 *  2. pts_ms 一律来自 ctv::SteadyNowMs()，禁止在别处另起时钟。
 */

#ifndef CTV_NATIVE_TYPES_H
#define CTV_NATIVE_TYPES_H

#include <d3d11.h>
#include <cstdint>
#include <string>
#include <vector>

namespace ctv {

/* 全局单调时钟（毫秒）。整个 DLL 内唯一时间源。 */
int64_t SteadyNowMs();

/* 一帧采集结果。texture 已 AddRef。 */
struct CapturedFrame {
    ID3D11Texture2D* texture = nullptr;
    int      width  = 0;
    int      height = 0;
    int64_t  pts_ms = 0;
    bool     moved  = false;   /* 内容有变化（false 时可跳过编码以省码率） */
};

/* 编码器打开参数（由 CtvEncConfig 转换而来，已做过合法性校验） */
struct EncoderOpenParams {
    int      width        = 0;
    int      height       = 0;
    int      fps          = 30;
    int      codec        = 2;        /* 1=H264 2=HEVC */
    int      bitrate_kbps = 12000;
    int      gop          = 30;
    int      slices       = 0;
    int      quality      = 1;
    void*    d3d_device   = nullptr;  /* ID3D11Device*，与采集同一个 */
    void*    d3d_context  = nullptr;  /* ID3D11DeviceContext* */
    /* 画面适配模式：
     *   0 = 裁剪填满（居中裁剪源，保持比例，边缘内容丢失）
     *   1 = 完整适配（保持宽高比，多余区域留黑边）
     *   2 = 平铺拉伸（源整体铺满目标，比例会被改变） */
    int      scale_mode   = 1;
    std::string encoder_name;         /* 空 = 自动探测 */
};

/* 编码输出（仅在本层内部使用，C ABI 层会转成 CtvPacket） */
struct EncodedPacket {
    std::vector<uint8_t> data;   /* Annex-B */
    int64_t  pts_ms = 0;
    bool     is_key = false;
    int32_t  enc_ms = 0;
};

/* ---------------- 采集 ---------------- */

class IFrameSource {
public:
    virtual ~IFrameSource() = default;

    /* adapter_index: -1 自动；output_index: 第几个显示器输出 */
    virtual int  Start(int adapter_index, uint32_t output_index,
                       int target_w, int target_h, std::string& err) = 0;

    /* 1=有新帧 0=无变化/超时 -1=失效（需要 Reset） */
    virtual int  Capture(int timeout_ms, CapturedFrame& out) = 0;

    /* 重建 duplication，回填当前源尺寸。0=成功 */
    virtual int  Reset(int& w, int& h) = 0;

    virtual ID3D11Device*        Device()  = 0;
    virtual ID3D11DeviceContext* Context() = 0;

    /* 当前输出的源尺寸（可能与编码目标尺寸不同，需要在 GPU 侧缩放） */
    virtual void SourceSize(int& w, int& h) = 0;

    virtual void Stop() = 0;
};

/* ---------------- 编码 ---------------- */

class IFrameEncoder {
public:
    virtual ~IFrameEncoder() = default;

    virtual int  Open(const EncoderOpenParams& p, std::string& err) = 0;

    /* 送入一帧纹理（内部完成 BGRA→NV12 与缩放），成功返回 0 */
    virtual int  SubmitFrame(ID3D11Texture2D* tex, int src_w, int src_h, int64_t pts_ms) = 0;

    /* 取出编码结果。true = 取到一个包 */
    virtual bool ReadPacket(EncodedPacket& out) = 0;

    virtual int  SetBitrate(int kbps) = 0;
    virtual int  ForceKeyframe() = 0;

    virtual const char* Name() const = 0;

    virtual void Close() = 0;
};

/* 探测可用编码器，按优先级排序（硬件在前）。cfg 用于判断分辨率是否超出能力。 */
struct ProbeResult {
    std::string name;
    int  codec  = 0;
    bool is_hw  = false;
    int  max_w  = 0;
    int  max_h  = 0;
};
std::vector<ProbeResult> ProbeEncoders();

/* ---------------- 工厂（跨组边界，唯一耦合点） ----------------
 * 采集组实现 CreateDxgiSource / CreateGdiSource（CaptureFactory.cpp）；
 * 编码组实现 CreateFfmpegEncoder（EncoderFactory.cpp）。
 * 返回 nullptr 表示该实现不可用（如本机无 D3D11、FFmpeg 未链接）。
 * 调用方负责 delete。
 */
IFrameSource* CreateWgcSource();   /* 主路径：Win10 1803+ / 指针原生 / FSE 可采 */
IFrameSource* CreateDxgiSource();  /* 兜底 1：兼容性最好 */
IFrameSource* CreateGdiSource();   /* 兜底 2：DXGI 不可用时（远程桌面/虚拟显示） */
IFrameEncoder* CreateFfmpegEncoder();

} /* namespace ctv */

#endif /* CTV_NATIVE_TYPES_H */
