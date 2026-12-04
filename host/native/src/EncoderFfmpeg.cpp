// EncoderFfmpeg.cpp — IFrameEncoder 的 FFmpeg 实现。
//
// 两条输入通路：
//   1) GPU 零拷贝（推荐）：采集纹理 → ID3D11VideoProcessor（BGRA→NV12 + 缩放）→ NV12 纹理
//      → AVFrame(AV_PIX_FMT_D3D11) → hevc_nvenc / hevc_amf / h264_*
//      —— 全程不落 CPU，4K 一帧约 1.5ms（设计文档 6.1）。
//   2) 软件输入：编码器吃 AV_PIX_FMT_NV12（libx264 / libx265 用 YUV420P）CPU 缓冲，
//      由 SubmitSoftwareFrame 提供（SmokeEncode / GDI 兜底）。
//      qsv 当前也走这条：FFmpeg 的 hevc_qsv 不接受 d3d11 纹理（只接受 qsv/nv12/bgra），
//      零拷贝需要 MFX-D3D11 桥接，留待有 Intel 机器实测后再做；这里用
//      「GPU 转换 → 回读 NV12」保证正确性，代价是每帧多一次 PCIe 回读。
//
// 关键约束（违反即为缺陷）：
//   * 无 B 帧、无 lookahead、low_delay —— 低延迟前提；
//   * 私有选项逐个 av_opt_set 后立刻 av_opt_get 回读（风险 #1：静默失败）；
//   * 任何异常不穿出接口；AVFrame/AVPacket/AVCodecContext 全部 RAII；
//   * SubmitFrame 绝不阻塞：池耗尽时丢帧计数。
#include "NativeTypes.h"
#include "EncoderFfmpegInternal.h"
#include "D3D11Context.h"

#include <windows.h>
#include <d3d11.h>
#include <wrl/client.h>

#include <algorithm>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <deque>
#include <memory>
#include <new>
#include <string>
#include <vector>

/* 这套 FFmpeg 头文件没有 extern "C" 保护（本机 third_party 拷贝已剥离），
 * 必须自己包一层，否则 C++ 名字修饰会让链接器找不到 av* 符号。
 * 所有 C++ 标准头必须在下面之前引入（C 头放进 extern "C" 里会污染模板声明）。 */
extern "C" {
#include <libavcodec/avcodec.h>
#include <libavutil/error.h>
#include <libavutil/hwcontext.h>
#include <libavutil/hwcontext_d3d11va.h>
#include <libavutil/imgutils.h>
#include <libavutil/opt.h>
#include <libavutil/pixfmt.h>
}

namespace ctv {
namespace {

/* ============================ 日志 / 小工具 ============================ */

std::string Format(const char* fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    const int n = vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);
    if (n < 0) return {};
    if (static_cast<size_t>(n) < sizeof(buf)) return std::string(buf, static_cast<size_t>(n));
    std::string big(static_cast<size_t>(n) + 1, '\0');
    va_start(ap, fmt);
    vsnprintf(big.data(), big.size(), fmt, ap);
    va_end(ap);
    big.resize(static_cast<size_t>(n));
    return big;
}

/* DLL 里没有日志器（日志基建在托管侧），先用 OutputDebugStringA，DebugView / 调试器可见。 */
void TraceLog(const std::string& msg) {
    OutputDebugStringA(("[CTVENC] " + msg + "\n").c_str());
}

std::string AvErr(int err) {
    char buf[AV_ERROR_MAX_STRING_SIZE] = {0};
    if (av_strerror(err, buf, sizeof(buf)) < 0) return Format("err=%d", err);
    return Format("%s (%d)", buf, err);
}

double NowUs() {
    static const int64_t freq = [] {
        LARGE_INTEGER f{};
        QueryPerformanceFrequency(&f);
        return f.QuadPart;
    }();
    LARGE_INTEGER c{};
    QueryPerformanceCounter(&c);
    return static_cast<double>(c.QuadPart) * 1e6 / static_cast<double>(freq);
}

/* AVFrame / AVPacket / AVCodecContext / AVBufferRef 的 RAII 包装 */
struct FrameDeleter { void operator()(AVFrame* p) const noexcept { if (p) av_frame_free(&p); } };
struct PacketDeleter { void operator()(AVPacket* p) const noexcept { if (p) av_packet_free(&p); } };
struct CtxDeleter { void operator()(AVCodecContext* p) const noexcept { if (p) avcodec_free_context(&p); } };
struct BufferDeleter { void operator()(AVBufferRef* p) const noexcept { if (p) av_buffer_unref(&p); } };

using FramePtr  = std::unique_ptr<AVFrame, FrameDeleter>;
using PacketPtr = std::unique_ptr<AVPacket, PacketDeleter>;
using CtxPtr    = std::unique_ptr<AVCodecContext, CtxDeleter>;
using BufferPtr = std::unique_ptr<AVBufferRef, BufferDeleter>;

bool NameHas(const std::string& name, const char* needle) {
    return name.find(needle) != std::string::npos;
}

int AutoSlices(int w, int h) {
    const long long px = static_cast<long long>(w) * h;
    if (px >= 3840LL * 2160 * 8 / 10) return 4;   /* 4K → 4 片 */
    if (px >= 2560LL * 1440 * 8 / 10) return 2;   /* 1440p → 2 片 */
    return 1;
}

/* ============================ D3D11 NV12 转换/缩放 ============================ */

/* BGRA→NV12 与缩放都在 GPU 上做（ID3D11VideoProcessor）。
 * CPU sws_scale 4K→1080p 单帧 8~15ms，会直接毁掉延迟预算（设计文档 6.2 第 2 条）。 */
class Nv12Converter {
public:
    ~Nv12Converter() { Reset(); }

    void Reset() {
        out_views_.clear();
        in_view_.Reset();
        processor_.Reset();
        enumerator_.Reset();
        video_ctx_.Reset();
        video_dev_.Reset();
        mid_tex_.Reset();
        black_tex_.Reset();
        two_stage_ = false;
        content_w_ = content_h_ = 0;
        in_tex_cache_ = nullptr;
        in_slice_cache_ = 0;
        in_fmt_cache_ = DXGI_FORMAT_UNKNOWN;
        src_w_ = src_h_ = dst_w_ = dst_h_ = 0;
    }

    bool Matches(int src_w, int src_h) const { return src_w == src_w_ && src_h == src_h_; }
    bool Valid() const { return processor_ != nullptr; }

    bool Init(ID3D11Device* device, ID3D11DeviceContext* context,
              int src_w, int src_h, int dst_w, int dst_h, int scale_mode, std::string& err) {
        Reset();
        if (!device || !context) { err = "D3D11 设备为空"; return false; }

        HRESULT hr = device->QueryInterface(IID_PPV_ARGS(&video_dev_));
        if (FAILED(hr)) { err = Format("ID3D11VideoDevice 不可用 (hr=0x%08lX)", static_cast<unsigned long>(hr)); return false; }
        hr = context->QueryInterface(IID_PPV_ARGS(&video_ctx_));
        if (FAILED(hr)) { err = Format("ID3D11VideoContext 不可用 (hr=0x%08lX)", static_cast<unsigned long>(hr)); return false; }

        /* 比例不同就分两步做，让 VideoProcessor 只承担等比缩放 */
        const double srcAr = static_cast<double>(src_w) / static_cast<double>(src_h);
        const double dstAr = static_cast<double>(dst_w) / static_cast<double>(dst_h);
        two_stage_ = (scale_mode == 1) && (std::fabs(srcAr - dstAr) > 0.002);

        int enum_w = dst_w;
        int enum_h = dst_h;
        if (two_stage_) {
            if (srcAr < dstAr) {
                enum_h = dst_h;
                enum_w = static_cast<int>(dst_h * srcAr) & ~1;
            } else {
                enum_w = dst_w;
                enum_h = static_cast<int>(dst_w / srcAr) & ~1;
            }
        }
        content_w_ = enum_w;
        content_h_ = enum_h;

        D3D11_VIDEO_PROCESSOR_CONTENT_DESC cd{};
        cd.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
        cd.InputWidth       = static_cast<UINT>(src_w);
        cd.InputHeight      = static_cast<UINT>(src_h);
        cd.OutputWidth      = static_cast<UINT>(enum_w);
        cd.OutputHeight     = static_cast<UINT>(enum_h);
        cd.Usage            = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;

        hr = video_dev_->CreateVideoProcessorEnumerator(&cd, &enumerator_);
        if (FAILED(hr)) { err = Format("CreateVideoProcessorEnumerator 失败 (hr=0x%08lX)", static_cast<unsigned long>(hr)); return false; }

        hr = video_dev_->CreateVideoProcessor(enumerator_.Get(), 0, &processor_);
        if (FAILED(hr)) { err = Format("CreateVideoProcessor 失败 (hr=0x%08lX)", static_cast<unsigned long>(hr)); return false; }

        UINT out_flags = 0;
        if (FAILED(enumerator_->CheckVideoProcessorFormat(DXGI_FORMAT_NV12, &out_flags)) ||
            !(out_flags & D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_OUTPUT)) {
            err = "GPU 不支持 NV12 作为 VideoProcessor 输出格式";
            return false;
        }

        if (two_stage_) {
            D3D11_TEXTURE2D_DESC md{};
            md.Width = static_cast<UINT>(content_w_);
            md.Height = static_cast<UINT>(content_h_);
            md.MipLevels = 1;
            md.ArraySize = 1;
            md.Format = DXGI_FORMAT_NV12;
            md.SampleDesc.Count = 1;
            md.Usage = D3D11_USAGE_DEFAULT;
            md.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
            hr = device->CreateTexture2D(&md, nullptr, mid_tex_.GetAddressOf());
            if (FAILED(hr)) { err = Format("mid_tex 创建失败 (hr=0x%08lX)", static_cast<unsigned long>(hr)); return false; }

            /* 黑底：NV12 的"黑"是 Y=16 / UV=128（BT.709 limited），
             * 全 0 会解成绿色，所以必须显式填。 */
            D3D11_TEXTURE2D_DESC bd = md;
            bd.Width = static_cast<UINT>(dst_w);
            bd.Height = static_cast<UINT>(dst_h);
            bd.BindFlags = D3D11_BIND_SHADER_RESOURCE;
            hr = device->CreateTexture2D(&bd, nullptr, black_tex_.GetAddressOf());
            if (FAILED(hr)) { err = Format("black_tex 创建失败 (hr=0x%08lX)", static_cast<unsigned long>(hr)); return false; }

            const size_t ySize = static_cast<size_t>(dst_w) * dst_h;
            const size_t uvSize = static_cast<size_t>(dst_w) * (dst_h / 2);
            std::vector<unsigned char> fill(ySize + uvSize);
            std::memset(fill.data(), 16, ySize);
            std::memset(fill.data() + ySize, 128, uvSize);
            context->UpdateSubresource(black_tex_.Get(), 0, nullptr, fill.data(), dst_w, 0);
        }

        src_w_ = src_w; src_h_ = src_h; dst_w_ = dst_w; dst_h_ = dst_h;
        scale_mode_ = scale_mode;
        ctx_ = context;
        return true;
    }

    /* src 可以是任意 VideoProcessor 支持的输入格式（BGRA / NV12 / P010…），
     * dst 必须是本类 Init 尺寸的 NV12 纹理（通常是 hwframe 池里的一片）。 */
    bool Convert(ID3D11Texture2D* src, UINT src_slice,
                 ID3D11Texture2D* dst, UINT dst_slice, std::string& err) {
        if (!processor_ || !src || !dst) { err = "converter 未初始化"; return false; }

        D3D11_TEXTURE2D_DESC sd{};
        src->GetDesc(&sd);
        if (static_cast<int>(sd.Width) != src_w_ || static_cast<int>(sd.Height) != src_h_) {
            err = Format("源尺寸变化 %ux%u（converter 期望 %dx%d），需要重建", sd.Width, sd.Height, src_w_, src_h_);
            return false;
        }

        if (!EnsureInputView(src, src_slice, sd.Format, err)) return false;
        ID3D11Texture2D* blt_target = two_stage_ ? mid_tex_.Get() : dst;
        const UINT blt_slice = two_stage_ ? 0u : dst_slice;
        if (!EnsureOutputView(blt_target, blt_slice, err)) return false;

        /* 源与目标的宽高比往往不同（本机 21:9 的桌面投到 16:9 的电视）。
         *
         * 实测：把非等比的源直接塞给 VideoProcessor 做缩放，**它会把输出顶部约 20 行
         * 的色度平面写成 0**，解码后就是一条纯绿横条（同比例时完全正常，已用
         * 3440x1440 采集验证过）。
         *
         * 因此这里先在源上做居中裁剪，裁成与目标一致的比例，让 VideoProcessor
         * 只承担等比缩放。代价是画面左右（或上下）边缘会被切掉一点，
         * 但不会变形，也不会出现绿边。
         */
        RECT src_rect{};
        src_rect.right  = static_cast<LONG>(sd.Width);
        src_rect.bottom = static_cast<LONG>(sd.Height);
        RECT dst_rect{};
        /* 两步缩放时，VideoProcessor 的输出是 mid_tex_（content 尺寸），
         * dst_rect 必须跟它一致，否则 Blt 会返回 E_INVALIDARG。 */
        dst_rect.right  = static_cast<LONG>(two_stage_ ? content_w_ : dst_w_);
        dst_rect.bottom = static_cast<LONG>(two_stage_ ? content_h_ : dst_h_);

        const double srcArAll = static_cast<double>(sd.Width) / static_cast<double>(sd.Height);
        const double dstArAll = static_cast<double>(dst_w_) / static_cast<double>(dst_h_);

        if (two_stage_) {
            /* enumerator 的输出尺寸已经是等比内容尺寸，这里全源 → 全目标即可，
             * VideoProcessor 只做等比缩放，不会再触发色度错乱。 */
        } else if (scale_mode_ == 2) {
            /* 平铺拉伸：源完整铺进目标，长宽比随之改变。
             * 内容一点不丢，但画面会被压扁/拉长，适合"不想看到黑边、也不想丢内容"的场景。 */
            /* src_rect / dst_rect 保持初始值（全源 → 全目标），无需裁剪 */
        } else if (scale_mode_ == 1) {
            /* 完整适配：**不裁剪源**，把画面居中放进目标区域，多余的一边留黑。 */
            if (srcArAll > dstArAll + 1e-6) {
                // 源更宽：上下留黑
                LONG h = static_cast<LONG>(dst_w_ / srcArAll) & ~1L;
                if (h > 0 && h <= dst_h_) {
                    LONG top = (static_cast<LONG>(dst_h_) - h) / 2;
                    dst_rect.top    = top & ~1L;
                    dst_rect.bottom = dst_rect.top + h;
                }
            } else if (dstArAll > srcArAll + 1e-6) {
                // 源更高：左右留黑
                LONG w = static_cast<LONG>(dst_h_ * srcArAll) & ~1L;
                if (w > 0 && w <= dst_w_) {
                    LONG left = (static_cast<LONG>(dst_w_) - w) / 2;
                    dst_rect.left  = left & ~1L;
                    dst_rect.right = dst_rect.left + w;
                }
            }
        } else {
            const double srcAr = srcArAll;
            const double dstAr = dstArAll;
            if (srcAr > dstAr + 1e-6) {
                // 源更宽：裁左右，偶数对齐（4:2:0 要求）
                LONG w = static_cast<LONG>(sd.Height * dstAr) & ~1L;
                if (w > 0 && w < static_cast<LONG>(sd.Width)) {
                    LONG left = (static_cast<LONG>(sd.Width) - w) / 2;
                    src_rect.left  = left & ~1L;
                    src_rect.right = src_rect.left + w;
                }
            } else if (dstAr > srcAr + 1e-6) {
                // 源更高：裁上下
                LONG h = static_cast<LONG>(sd.Width / dstAr) & ~1L;
                if (h > 0 && h < static_cast<LONG>(sd.Height)) {
                    LONG top = (static_cast<LONG>(sd.Height) - h) / 2;
                    src_rect.top    = top & ~1L;
                    src_rect.bottom = src_rect.top + h;
                }
            }
        }

        /* 4:2:0 色度要求偶数边界。
         * fit 模式下 dst_rect 会出现奇数（例如 149/1771），实测奇数边界会让
         * VideoProcessor 在输出顶部若干行写出错乱的色度 —— 解码后就是顶部一条花屏。
         * 统一向下取偶，最多损失 1px。 */
        src_rect.left  &= ~1L;
        src_rect.top   &= ~1L;
        src_rect.right &= ~1L;
        src_rect.bottom&= ~1L;
        dst_rect.left  &= ~1L;
        dst_rect.top   &= ~1L;
        dst_rect.right &= ~1L;
        dst_rect.bottom&= ~1L;

        video_ctx_->VideoProcessorSetStreamFrameFormat(processor_.Get(), 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
        video_ctx_->VideoProcessorSetStreamSourceRect(processor_.Get(), 0, TRUE, &src_rect);
        video_ctx_->VideoProcessorSetStreamDestRect(processor_.Get(), 0, TRUE, &dst_rect);

        /* 输出目标矩形必须是**全屏**，不能跟内容区共用同一个矩形。
         * 两者都设成内容区时，缩放会被应用两次，实际内容区比计算的更小，
         * 于是我们自己填黑的位置与实际画面错开，留出一条绿边。
         */
        RECT full_target{};
        /* 必须与本次 Blt 的输出纹理尺寸一致（两步缩放时是 mid_tex_ 的 content 尺寸） */
        full_target.right  = static_cast<LONG>(two_stage_ ? content_w_ : dst_w_);
        full_target.bottom = static_cast<LONG>(two_stage_ ? content_h_ : dst_h_);
        video_ctx_->VideoProcessorSetOutputTargetRect(processor_.Get(), TRUE, &full_target);
        video_ctx_->VideoProcessorSetStreamOutputRate(processor_.Get(), 0,
                                                      D3D11_VIDEO_PROCESSOR_OUTPUT_RATE_NORMAL, FALSE, nullptr);

        /* 桌面采集是 sRGB 全范围；编码输出统一 BT.709 电视范围（studio），
         * 让电视端的去矩阵是标准路径，避免偏色。 */
        D3D11_VIDEO_PROCESSOR_COLOR_SPACE in_cs{};
        in_cs.Usage        = 0;
        in_cs.RGB_Range    = 0;   /* 0 = 0..255（full） */
        in_cs.YCbCr_Matrix = 1;   /* 1 = BT.709 */
        in_cs.YCbCr_xvYCC  = 0;
        in_cs.Nominal_Range = (sd.Format == DXGI_FORMAT_NV12)
                                  ? D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235
                                  : D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_0_255;
        video_ctx_->VideoProcessorSetStreamColorSpace(processor_.Get(), 0, &in_cs);

        D3D11_VIDEO_PROCESSOR_COLOR_SPACE out_cs{};
        out_cs.Usage         = 0;
        out_cs.RGB_Range     = 0;
        out_cs.YCbCr_Matrix  = 1;
        out_cs.YCbCr_xvYCC   = 0;
        out_cs.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235;
        video_ctx_->VideoProcessorSetOutputColorSpace(processor_.Get(), &out_cs);

        D3D11_VIDEO_PROCESSOR_STREAM stream{};
        stream.Enable         = TRUE;
        stream.pInputSurface  = in_view_.Get();

        /* immediate context 与采集回调共享，必须持锁（见 D3D11Context.h 说明） */
        std::lock_guard<std::timed_mutex> ctx_lk(gpu::ImmediateContextMutex());
        HRESULT hr = video_ctx_->VideoProcessorBlt(processor_.Get(), out_view_.Get(), 0, 1, &stream);
        if (FAILED(hr)) {
            err = Format("VideoProcessorBlt 失败 (hr=0x%08lX)", static_cast<unsigned long>(hr));
            return false;
        }

        if (two_stage_) {
            /* 先用黑底铺满整个输出，再把等比内容贴到中心。
             * 偏移必须偶数：NV12 的色度平面按 2x2 采样。 */
            ctx_->CopyResource(dst, black_tex_.Get());
            const UINT ox = static_cast<UINT>(((dst_w_ - content_w_) / 2) & ~1);
            const UINT oy = static_cast<UINT>(((dst_h_ - content_h_) / 2) & ~1);
            ctx_->CopySubresourceRegion(dst, dst_slice, ox, oy, 0, mid_tex_.Get(), 0, nullptr);
        }

        return true;
    }

private:
    bool EnsureInputView(ID3D11Texture2D* src, UINT slice, DXGI_FORMAT fmt, std::string& err) {
        if (in_view_ && in_tex_cache_ == src && in_slice_cache_ == slice && in_fmt_cache_ == fmt) return true;

        in_view_.Reset();
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC ivd{};
        ivd.FourCC                       = 0;
        ivd.ViewDimension                = D3D11_VPIV_DIMENSION_TEXTURE2D;
        ivd.Texture2D.MipSlice           = 0;
        ivd.Texture2D.ArraySlice         = slice;

        /* 视图可能持有纹理引用：先释放旧视图，避免缓存指针悬空后被误判为命中 */
        const HRESULT hr = video_dev_->CreateVideoProcessorInputView(src, enumerator_.Get(), &ivd, &in_view_);
        if (FAILED(hr)) { err = Format("CreateVideoProcessorInputView 失败 (hr=0x%08lX)", static_cast<unsigned long>(hr)); return false; }
        in_tex_cache_   = src;
        in_slice_cache_ = slice;
        in_fmt_cache_   = fmt;
        return true;
    }

    bool EnsureOutputView(ID3D11Texture2D* dst, UINT slice, std::string& err) {
        for (const auto& e : out_views_) {
            if (e.tex == dst && e.slice == slice && e.view) {
                out_view_ = e.view;
                return true;
            }
        }
        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ovd{};
        ovd.ViewDimension        = D3D11_VPOV_DIMENSION_TEXTURE2D;
        ovd.Texture2D.MipSlice   = 0;

        Microsoft::WRL::ComPtr<ID3D11VideoProcessorOutputView> view;
        const HRESULT hr = video_dev_->CreateVideoProcessorOutputView(dst, enumerator_.Get(), &ovd, &view);
        if (FAILED(hr)) { err = Format("CreateVideoProcessorOutputView 失败 (hr=0x%08lX)", static_cast<unsigned long>(hr)); return false; }

        OutView e;
        e.tex   = dst;
        e.slice = slice;
        e.view  = view;
        out_views_.push_back(std::move(e));
        out_view_ = view;
        return true;
    }

    struct OutView {
        ID3D11Texture2D* tex = nullptr;   /* 只作 key，不持有引用 */
        UINT slice = 0;
        Microsoft::WRL::ComPtr<ID3D11VideoProcessorOutputView> view;
    };

    Microsoft::WRL::ComPtr<ID3D11VideoDevice>              video_dev_;
    Microsoft::WRL::ComPtr<ID3D11VideoContext>             video_ctx_;
    Microsoft::WRL::ComPtr<ID3D11VideoProcessorEnumerator> enumerator_;
    Microsoft::WRL::ComPtr<ID3D11VideoProcessor>           processor_;
    Microsoft::WRL::ComPtr<ID3D11VideoProcessorInputView>  in_view_;
    Microsoft::WRL::ComPtr<ID3D11VideoProcessorOutputView> out_view_;

    /* ---- 两步缩放（仅 fit 且源/目标比例不同时启用）----
     *
     * VideoProcessor 在**源与目标宽高比不同**时，会把输出顶部若干行的色度写成 0，
     * 解码后就是顶部一条花屏。之前用"裁源到目标比例"规避，但那样会切掉标题栏。
     * 现在改成两步：先等比缩放到 mid_tex_（比例与源一致），再把 mid 居中贴到黑底 dst 上。
     */
    Microsoft::WRL::ComPtr<ID3D11Texture2D> mid_tex_;    /* 等比内容区 */
    Microsoft::WRL::ComPtr<ID3D11Texture2D> black_tex_;  /* 全黑底，用于每帧清 dst */
    bool two_stage_ = false;
    int  content_w_ = 0;
    int  content_h_ = 0;
    std::vector<OutView> out_views_;

    ID3D11DeviceContext* ctx_ = nullptr;   /* 仅借用，生命周期由调用方保证 */
    ID3D11Texture2D* in_tex_cache_ = nullptr;
    UINT             in_slice_cache_ = 0;
    DXGI_FORMAT      in_fmt_cache_ = DXGI_FORMAT_UNKNOWN;

    int  scale_mode_ = 1;   /* 0=裁剪 1=保持比例 2=拉伸 */
    int src_w_ = 0, src_h_ = 0, dst_w_ = 0, dst_h_ = 0;
};

/* ============================ NV12 纹理池 ============================ */

constexpr int kTexPoolSize = 8;   /* 1080p 约 25MB、4K 约 100MB；够覆盖 NVENC 异步深度 */

struct D3dTexPool {
    std::vector<Microsoft::WRL::ComPtr<ID3D11Texture2D>> textures;
    std::vector<uint8_t> in_use;
};

struct D3dTexTag {
    std::shared_ptr<D3dTexPool> pool;
    size_t                      idx = 0;
};

/* AVFrame 的 buf[0] 释放回调：编码器彻底放手（含内部 av_frame_ref 的引用）后归还纹理槽。
 * 用 shared_ptr 持有池，避免编码器先于 frame 析构导致悬空。 */
void ReleaseD3dTexSlot(void* opaque, uint8_t* /*data*/) {
    auto* tag = static_cast<D3dTexTag*>(opaque);
    if (!tag) return;
    if (tag->pool && tag->idx < tag->pool->in_use.size()) tag->pool->in_use[tag->idx] = 0;
    delete tag;
}

/* ============================ 编码器 ============================ */

class FfmpegEncoder final : public IFrameEncoder {
public:
    ~FfmpegEncoder() override { Close(); }

    int Open(const EncoderOpenParams& p, std::string& err) override;
    int SubmitFrame(ID3D11Texture2D* tex, int src_w, int src_h, int64_t pts_ms) override;
    bool ReadPacket(EncodedPacket& out) override;
    int SetBitrate(int kbps) override;
    int ForceKeyframe() override;
    const char* Name() const override { return name_.c_str(); }
    void Close() override;

    /* 非 IFrameEncoder 接口：CPU NV12 直送（SmokeEncode / GDI 兜底 / 无 D3D11 环境）。 */
    int SubmitSoftwareFrame(const uint8_t* nv12, int w, int h, int stride, int64_t pts_ms);

    const std::string& Diagnostics() const { return diag_; }

private:
    bool ResolveEncoder(const EncoderOpenParams& p, std::string& err);
    bool SetupD3d(const EncoderOpenParams& p, std::string& err);
    void ApplyCodecParams(const EncoderOpenParams& p);
    void ApplyTuningOptions(const EncoderOpenParams& p);
    int  SendFrame(AVFrame* frame);
    bool ReceiveIntoQueue();
    int  EncodeCpuNv12(const uint8_t* y, int y_stride,
                       const uint8_t* uv, int uv_stride,
                       int64_t pts_ms, int fix_top_rows = 0);
    void NoteOnce(const std::string& msg);
    /* 从纹理池取一片 NV12 纹理并包成 AV_PIX_FMT_D3D11 帧；池空返回 nullptr（丢帧，不阻塞） */
    FramePtr AcquireD3dFrame();

    CtxPtr    ctx_;
    BufferPtr dev_ref_;
    BufferPtr frames_ref_;
    std::shared_ptr<D3dTexPool> pool_;

    ID3D11Device*        device_  = nullptr;  /* 已 AddRef */
    ID3D11DeviceContext* context_ = nullptr;  /* 已 AddRef */
    Nv12Converter        conv_;

    std::string name_;
    std::string diag_;
    const AVCodec* codec_ = nullptr;

    int  scale_mode_ = 1;       /* 0=裁剪 1=保持比例 2=拉伸 */
    int  src_w_now_ = 0, src_h_now_ = 0;   /* 当前源的尺寸（算黑边用） */
    int  w_ = 0, h_ = 0, fps_ = 30;
    AVPixelFormat sw_fmt_ = AV_PIX_FMT_NV12;  /* 软件输入帧格式（NV12 或 YUV420P） */
    bool hw_ = false;                          /* D3D11 零拷贝 */
    bool have_d3d_ = false;
    bool pending_force_ = false;
    bool closed_ = true;

    double last_send_us_ = 0.0;
    int    submitted_ = 0;
    int    dropped_ = 0;
    std::deque<EncodedPacket> queue_;
};

/* ---------- 编码器选择 ---------- */

bool FfmpegEncoder::ResolveEncoder(const EncoderOpenParams& p, std::string& err) {
    if (!p.encoder_name.empty()) {
        codec_ = avcodec_find_encoder_by_name(p.encoder_name.c_str());
        if (!codec_) {
            err = Format("指定的编码器 '%s' 不存在（本 FFmpeg 构建未包含）", p.encoder_name.c_str());
            return false;
        }
        name_ = p.encoder_name;
        return true;
    }

    for (const auto& r : ProbeEncoders()) {
        if (r.codec != p.codec) continue;
        if (p.width > r.max_w || p.height > r.max_h) continue;
        /* 设计文档 4.2：4K30 单核跑不动 libx265，仅 ≤1440p 兜底使用 */
        if (r.name == "libx265" && p.width > 2560) continue;
        codec_ = avcodec_find_encoder_by_name(r.name.c_str());
        if (!codec_) continue;
        name_ = r.name;
        return true;
    }

    err = Format("没有可用的 %s 编码器（分辨率 %dx%d 超出所有候选能力）",
                 p.codec == 1 ? "H.264" : "HEVC", p.width, p.height);
    return false;
}

/* ---------- D3D11 设备与帧池 ---------- */

bool FfmpegEncoder::SetupD3d(const EncoderOpenParams& p, std::string& err) {
    auto* device  = static_cast<ID3D11Device*>(p.d3d_device);
    auto* context = static_cast<ID3D11DeviceContext*>(p.d3d_context);
    if (!device) { err = "d3d_device 为空"; return false; }

    device->AddRef();   /* 我们自己的引用：转换器用，Close 时 Release */
    device_ = device;
    if (context) { context->AddRef(); context_ = context; }

    dev_ref_.reset(av_hwdevice_ctx_alloc(AV_HWDEVICE_TYPE_D3D11VA));
    if (!dev_ref_) { err = "av_hwdevice_ctx_alloc(D3D11) 失败"; return false; }

    auto* hwdev  = reinterpret_cast<AVHWDeviceContext*>(dev_ref_->data);
    auto* d3ddev = reinterpret_cast<AVD3D11VADeviceContext*>(hwdev->hwctx);
    /* 关键：填进 hwctx 的接口会被 AVHWDeviceContext 接管，
     * 其 device_uninit 会直接 Release（无论是否 user-allocated，见 hwcontext_d3d11va.h 注释），
     * 所以必须为它单独加一次引用，否则就是双重释放（表现为收尾时 d3d11.dll 内崩溃）。 */
    device->AddRef();
    d3ddev->device = device;
    /* device_context 故意留空：让 FFmpeg 自己 GetImmediateContext（自己加、自己放）。 */
    d3ddev->device_context = nullptr;

    int ret = av_hwdevice_ctx_init(dev_ref_.get());
    if (ret < 0) {
        err = "av_hwdevice_ctx_init(D3D11) 失败: " + AvErr(ret);
        return false;
    }

    /* 帧池：FFmpeg 的 hwframe 池默认用「NV12 纹理数组」承载，但本机驱动（Intel Arc）
     * 拒绝 NV12 数组纹理（CreateTexture2D → E_INVALIDARG，仅 ArraySize=1 或 BIND_DECODER 允许），
     * 因此这里 initial_pool_size=0，纹理由我们自己的单切片池提供（见 SetupD3d 尾部）。 */
    frames_ref_.reset(av_hwframe_ctx_alloc(dev_ref_.get()));
    if (!frames_ref_) { err = "av_hwframe_ctx_alloc 失败"; return false; }

    auto* fctx = reinterpret_cast<AVHWFramesContext*>(frames_ref_->data);
    fctx->format            = AV_PIX_FMT_D3D11;
    fctx->sw_format         = AV_PIX_FMT_NV12;
    fctx->width             = w_;
    fctx->height            = h_;
    fctx->initial_pool_size = 0;

    ret = av_hwframe_ctx_init(frames_ref_.get());
    if (ret < 0) {
        err = "av_hwframe_ctx_init(NV12) 失败: " + AvErr(ret) +
              "（显卡可能不支持 NV12 视频处理器输出）";
        return false;
    }

    /* 单切片 NV12 纹理池：VideoProcessor 输出要求 BIND_RENDER_TARGET（实测可行），
     * 引用计数交给 AVBufferRef 的 free 回调（encode 内部 av_frame_ref 会自动延长寿命）。 */
    auto pool = std::make_shared<D3dTexPool>();
    D3D11_TEXTURE2D_DESC td{};
    td.Width            = static_cast<UINT>(w_);
    td.Height           = static_cast<UINT>(h_);
    td.MipLevels        = 1;
    td.ArraySize        = 1;
    td.Format           = DXGI_FORMAT_NV12;
    td.SampleDesc.Count = 1;
    td.Usage            = D3D11_USAGE_DEFAULT;
    td.BindFlags        = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;

    pool->textures.reserve(kTexPoolSize);
    for (int i = 0; i < kTexPoolSize; ++i) {
        Microsoft::WRL::ComPtr<ID3D11Texture2D> tex;
        const HRESULT hr = device->CreateTexture2D(&td, nullptr, &tex);
        if (FAILED(hr)) {
            err = Format("创建 NV12 纹理失败 (%dx%d, hr=0x%08lX)：显卡不支持该格式的渲染目标",
                         w_, h_, static_cast<unsigned long>(hr));
            return false;
        }
        pool->textures.push_back(std::move(tex));
    }
    pool->in_use.assign(pool->textures.size(), 0);
    pool_ = std::move(pool);

    have_d3d_ = true;
    return true;
}

/* ---------- 参数落实 ---------- */

void FfmpegEncoder::ApplyCodecParams(const EncoderOpenParams& p) {
    AVCodecContext* c = ctx_.get();
    scale_mode_ = p.scale_mode;

    c->width          = w_;
    c->height         = h_;
    c->bit_rate       = static_cast<int64_t>(p.bitrate_kbps) * 1000;
    /* 允许短时突发：VBR 而不是严格 CBR。
     *
     * 原来是 rc_max_rate = bit_rate + 1 秒缓冲，等于把码率钉死在平均值。
     * 投屏场景里画面复杂度极不均匀（桌面静止 → 视频高动态），
     * 严格 CBR 会把"视频里一秒钟的激烈运动"压成马赛克。
     * 给 1.6 倍瞬时上限 + 2 秒缓冲，简单画面省下来的码率能补给复杂画面。 */
    c->rc_max_rate    = static_cast<int64_t>(c->bit_rate * 16 / 10);
    c->rc_buffer_size = static_cast<int>(std::min<int64_t>(c->bit_rate * 2, INT32_MAX));
    c->gop_size       = p.gop > 0 ? p.gop : p.fps;
    c->max_b_frames   = 0;                       /* 无 B 帧 → 无重排序延迟 */

    /* 色彩信息必须写进码流（H.264/H.265 的 VUI）。
     *
     * VideoProcessor 输出的是 BT.709 + limited(16-235)，但原先**没有把这件事告诉解码端**：
     * 码流里 color_range / colorspace / color_primaries / color_trc 全是"未指定"，
     * 电视只能按默认值猜。一旦被当成 full range(0-255) 解读，
     * 16-235 会被线性拉伸到 0-255 —— 黑位抬高、中间调整体上移，
     * 主观感受就是「亮度偏亮、颜色发飘（偏蓝）」。
     *
     * 解码器侧的 MediaFormat COLOR_Standard_BT709 只是提示，不保证生效；
     * VUI 才是码流内的权威声明。
     */
    c->color_range     = AVCOL_RANGE_MPEG;   /* limited 16-235，与 VideoProcessor 输出一致 */
    c->colorspace      = AVCOL_SPC_BT709;
    c->color_primaries = AVCOL_PRI_BT709;
    c->color_trc       = AVCOL_TRC_BT709;
    c->time_base      = AVRational{1, p.fps};
    c->framerate      = AVRational{p.fps, 1};
    c->flags         |= AV_CODEC_FLAG_LOW_DELAY;
    c->slices         = p.slices > 0 ? p.slices : AutoSlices(w_, h_);
    c->profile        = (p.codec == 1) ? AV_PROFILE_H264_HIGH : AV_PROFILE_HEVC_MAIN;

    if (!hw_) {
        /* 软编：线程用 slice 并行，避免帧级线程引入整帧延迟 */
        c->thread_type  = FF_THREAD_SLICE;
        c->thread_count = 0;
    }
}

namespace {

/* 设一个私有选项并回读。数值型枚举读回来是数字，只验证「可读」；
 * 字符型（preset 名、params 串）要求逐字一致。 */
bool SetPrivVerified(AVCodecContext* c, const char* key, const char* val, std::string& diag,
                     bool fatal) {
    const int r = av_opt_set(c->priv_data, key, val, 0);
    if (r < 0) {
        diag += Format("  [opt] %s=%s 设置失败: %s\n", key, val, AvErr(r).c_str());
        return !fatal;
    }
    int64_t iv = 0;
    if (av_opt_get_int(c->priv_data, key, 0, &iv) >= 0) return true;

    uint8_t* got = nullptr;
    if (av_opt_get(c->priv_data, key, 0, &got) >= 0 && got) {
        const bool same = _stricmp(reinterpret_cast<const char*>(got), val) == 0;
        if (!same) diag += Format("  [opt] %s 期望 '%s' 回读 '%s'\n", key, val,
                                  reinterpret_cast<const char*>(got));
        av_free(got);
        return !fatal || same;
    }
    diag += Format("  [opt] %s=%s 设置后无法回读\n", key, val);
    return !fatal;
}

}  // namespace

void FfmpegEncoder::ApplyTuningOptions(const EncoderOpenParams& p) {
    AVCodecContext* c = ctx_.get();
    const int q = std::clamp(p.quality, 0, 2);
    std::string& d = diag_;

    if (NameHas(name_, "nvenc")) {
        const char* preset = q == 0 ? "p1" : (q == 1 ? "p2" : "p4");
        SetPrivVerified(c, "preset", preset, d, false);
        SetPrivVerified(c, "tune", "ull", d, false);          /* ultra low latency */
        SetPrivVerified(c, "rc", "cbr", d, true);
        SetPrivVerified(c, "delay", "0", d, true);
        SetPrivVerified(c, "zerolatency", "1", d, true);
        SetPrivVerified(c, "rc-lookahead", "0", d, true);
        SetPrivVerified(c, "forced-idr", "1", d, false);      /* ForceKeyframe 出 IDR */
        SetPrivVerified(c, "b_ref_mode", "0", d, false);
    } else if (NameHas(name_, "qsv")) {
        /* 质量档位映射到 MFX Target Usage：
         *   veryfast=TU7  faster=TU6  medium=TU4  slow=TU2
         *
         * 试过 slow(TU2)：平均编码耗时 12.7ms 看着够用（60fps 预算 16ms），
         * 但复杂帧的峰值会顶穿预算，实测编码帧率掉到 27fps，
         * 自适应再误判成带宽不足把码率砍到 3000 —— 比 medium 差得多。
         * 回到 medium(TU4)，画质靠码率和 GOP 优化，不靠拖慢编码。
         */
        SetPrivVerified(c, "preset", q == 2 ? "medium" : (q == 1 ? "faster" : "veryfast"), d, false);
        SetPrivVerified(c, "async_depth", "1", d, true);      /* 异步深度 1：少排一帧 */
        SetPrivVerified(c, "low_delay_brc", "1", d, true);
        SetPrivVerified(c, "forced_idr", "1", d, false);
        SetPrivVerified(c, "look_ahead_depth", "0", d, true);
    } else if (NameHas(name_, "amf")) {
        SetPrivVerified(c, "usage", "ultralowlatency", d, true);
        SetPrivVerified(c, "quality", q == 0 ? "speed" : (q == 1 ? "balanced" : "quality"), d, true);
        SetPrivVerified(c, "rc", "cbr", d, true);
        SetPrivVerified(c, "latency", "1", d, false);
        SetPrivVerified(c, "preanalysis", "0", d, false);
    } else if (NameHas(name_, "x264")) {
        SetPrivVerified(c, "preset", q == 0 ? "ultrafast" : (q == 1 ? "superfast" : "veryfast"), d, false);
        SetPrivVerified(c, "tune", "zerolatency", d, true);
        const std::string params =
            Format("bframes=0:rc-lookahead=0:slices=%d:sync-lookahead=0", c->slices);
        SetPrivVerified(c, "x264-params", params.c_str(), d, true);
    } else if (NameHas(name_, "x265")) {
        SetPrivVerified(c, "preset", q == 0 ? "ultrafast" : (q == 1 ? "superfast" : "fast"), d, false);
        SetPrivVerified(c, "tune", "zerolatency", d, true);
        const std::string params =
            Format("bframes=0:rc-lookahead=0:slices=%d", c->slices);
        SetPrivVerified(c, "x265-params", params.c_str(), d, true);
    }
}

/* ---------- Open ---------- */

int FfmpegEncoder::Open(const EncoderOpenParams& p, std::string& err) {
    try {
        Close();
        diag_.clear();

        if (p.width < 16 || p.height < 16 || p.fps <= 0) {
            err = Format("非法参数 %dx%d@%d", p.width, p.height, p.fps);
            return -1;
        }
        /* NV12 是 4:2:0，宽高必须是偶数 */
        w_ = p.width & ~1;
        h_ = p.height & ~1;
        fps_ = std::clamp(p.fps, 1, 240);
        if (w_ != p.width || h_ != p.height)
            diag_ += Format("  [size] %dx%d 取偶后为 %dx%d\n", p.width, p.height, w_, h_);

        if (!ResolveEncoder(p, err)) return -1;

        ctx_.reset(avcodec_alloc_context3(codec_));
        if (!ctx_) { err = "avcodec_alloc_context3 失败（内存不足）"; return -1; }

        const bool want_hw = (p.d3d_device != nullptr) &&
                             (NameHas(name_, "nvenc") || NameHas(name_, "amf"));

        if (p.d3d_device != nullptr) {
            std::string d3d_err;
            if (SetupD3d(p, d3d_err)) {
                /* d3d 可用：硬件零拷贝，或 qsv/软编走 GPU 转换+回读 */
            } else if (want_hw) {
                err = Format("编码器 %s 需要 D3D11 帧池，但初始化失败: %s", name_.c_str(), d3d_err.c_str());
                Close();
                return -1;
            } else {
                diag_ += "  [d3d] 硬件上下文初始化失败，降级软编: " + d3d_err + "\n";
                have_d3d_ = false;
            }
        }

        hw_ = have_d3d_ && want_hw;

        ApplyCodecParams(p);

        if (hw_) {
            ctx_->pix_fmt       = AV_PIX_FMT_D3D11;
            ctx_->hw_frames_ctx = av_buffer_ref(frames_ref_.get());
            if (!ctx_->hw_frames_ctx) { err = "av_buffer_ref(hw_frames_ctx) 失败"; Close(); return -1; }
        } else {
            /* libx265 只接受 yuv420p；其余（含 qsv/nvenc 软输入）用 nv12 */
            sw_fmt_ = NameHas(name_, "x265") ? AV_PIX_FMT_YUV420P : AV_PIX_FMT_NV12;
            ctx_->pix_fmt = sw_fmt_;
            /* 裸 Annex-B 流：不要 GLOBAL_HEADER（那是给 MP4/FLV 用的） */
            ctx_->flags &= ~AV_CODEC_FLAG_GLOBAL_HEADER;
        }

        ApplyTuningOptions(p);

        const int ret = avcodec_open2(ctx_.get(), codec_, nullptr);
        if (ret < 0) {
            err = Format("打开编码器 %s 失败: %s", name_.c_str(), AvErr(ret).c_str());
            if (!diag_.empty()) err += "\n" + diag_;
            Close();
            return -1;
        }

        /* 打开后回读「说话算数」的字段，任何偏差都记下来（静默失败是这个模块的头号风险） */
        if (ctx_->bit_rate != static_cast<int64_t>(p.bitrate_kbps) * 1000)
            diag_ += Format("  [check] bit_rate 期望 %lld 实际 %lld\n",
                            static_cast<long long>(p.bitrate_kbps) * 1000,
                            static_cast<long long>(ctx_->bit_rate));
        if (ctx_->max_b_frames != 0)
            diag_ += Format("  [check] max_b_frames 期望 0 实际 %d\n", ctx_->max_b_frames);
        if (ctx_->gop_size != (p.gop > 0 ? p.gop : p.fps))
            diag_ += Format("  [check] gop_size 期望 %d 实际 %d\n",
                            p.gop > 0 ? p.gop : p.fps, ctx_->gop_size);
        if (ctx_->time_base.num != 1 || ctx_->time_base.den != fps_)
            diag_ += Format("  [check] time_base 期望 1/%d 实际 %d/%d\n",
                            fps_, ctx_->time_base.num, ctx_->time_base.den);
        if (!(ctx_->flags & AV_CODEC_FLAG_LOW_DELAY))
            diag_ += "  [check] low_delay 未生效\n";

        if (!diag_.empty()) TraceLog("Open(" + name_ + "):\n" + diag_);

        closed_ = false;
        return 0;
    } catch (const std::exception& e) {
        err = std::string("异常: ") + e.what();
        Close();
        return -1;
    } catch (...) {
        err = "未知异常";
        Close();
        return -1;
    }
}

/* ---------- 送帧 ---------- */

bool FfmpegEncoder::ReceiveIntoQueue() {
    bool any = false;
    for (;;) {
        PacketPtr pkt(av_packet_alloc());
        if (!pkt) return any;

        const double t0 = NowUs();
        const int ret = avcodec_receive_packet(ctx_.get(), pkt.get());
        const double recv_us = NowUs() - t0;

        if (ret == AVERROR(EAGAIN) || ret == AVERROR_EOF) return any;
        if (ret < 0) {
            diag_ += "  [recv] " + AvErr(ret) + "\n";
            return any;
        }

        EncodedPacket out;
        out.data.assign(pkt->data, pkt->data + pkt->size);
        out.pts_ms = (pkt->pts != AV_NOPTS_VALUE)
                         ? static_cast<int64_t>(std::llround(pkt->pts * 1000.0 / fps_))
                         : 0;
        out.is_key = (pkt->flags & AV_PKT_FLAG_KEY) != 0;
        out.enc_ms = static_cast<int32_t>((last_send_us_ + recv_us) / 1000.0 + 0.5);

        queue_.push_back(std::move(out));
        any = true;
    }
}

int FfmpegEncoder::SendFrame(AVFrame* frame) {
    if (!ctx_) return -1;

    for (int attempt = 0; attempt < 3; ++attempt) {
        const double t0 = NowUs();
        const int ret = avcodec_send_frame(ctx_.get(), frame);
        last_send_us_ = NowUs() - t0;

        if (ret == 0) { ++submitted_; return 0; }
        if (ret == AVERROR(EAGAIN)) {
            /* 输入队列满：先收一个包腾位置，再重试；仍然满就丢这一帧，绝不阻塞 */
            if (!ReceiveIntoQueue()) break;
            continue;
        }
        diag_ += "  [send] " + AvErr(ret) + "\n";
        return -1;
    }
    ++dropped_;
    return 0;
}

FramePtr FfmpegEncoder::AcquireD3dFrame() {
    if (!pool_ || !frames_ref_) return nullptr;

    size_t slot = pool_->in_use.size();
    for (size_t i = 0; i < pool_->in_use.size(); ++i) {
        if (!pool_->in_use[i]) { slot = i; break; }
    }
    if (slot == pool_->in_use.size()) return nullptr;   /* 池满：调用方丢帧 */

    FramePtr f(av_frame_alloc());
    if (!f) return nullptr;

    ID3D11Texture2D* dst = pool_->textures[slot].Get();
    auto* tag = new (std::nothrow) D3dTexTag{pool_, slot};
    if (!tag) return nullptr;

    /* buf[0] 的 free 回调负责归还纹理槽；av_frame_ref / unref 由 FFmpeg 自动配对 */
    AVBufferRef* buf = av_buffer_create(reinterpret_cast<uint8_t*>(dst), 0, ReleaseD3dTexSlot, tag, 0);
    if (!buf) { delete tag; return nullptr; }

    pool_->in_use[slot] = 1;

    f->format        = AV_PIX_FMT_D3D11;
    f->width         = w_;
    f->height        = h_;
    f->hw_frames_ctx = av_buffer_ref(frames_ref_.get());
    f->buf[0]        = buf;
    f->data[0]       = reinterpret_cast<uint8_t*>(dst);
    f->data[1]       = reinterpret_cast<uint8_t*>(static_cast<intptr_t>(0));  /* 数组切片 0 */
    if (!f->hw_frames_ctx) return nullptr;   /* 析构会触发 buf 回调，槽自动归还 */
    return f;
}

int FfmpegEncoder::SubmitFrame(ID3D11Texture2D* tex, int src_w, int src_h, int64_t pts_ms) {
    try {
        if (!ctx_ || closed_) return -1;
        if (!tex) return -1;

        if (!have_d3d_) {
            NoteOnce("SubmitFrame 需要 D3D11 设备；无设备时请用 SubmitSoftwareFrame 送 CPU NV12");
            return -1;
        }
        if (src_w <= 0 || src_h <= 0) {
            D3D11_TEXTURE2D_DESC d{};
            tex->GetDesc(&d);
            src_w = static_cast<int>(d.Width);
            src_h = static_cast<int>(d.Height);
        }

        src_w_now_ = src_w;
        src_h_now_ = src_h;

        if (!conv_.Valid() || !conv_.Matches(src_w, src_h)) {
            std::string e;
            if (!conv_.Init(device_, context_, src_w, src_h, w_, h_, scale_mode_, e)) {
                NoteOnce("VideoProcessor 初始化失败（" + e + "）：无法做 GPU 缩放/转换");
                return -1;
            }
            TraceLog(Format("converter: %dx%d -> %dx%d (VideoProcessor)", src_w, src_h, w_, h_));
        }

        FramePtr hwf = AcquireD3dFrame();
        if (!hwf) {
            /* 池被编码器占满（或分配失败）：丢帧，绝不阻塞采集线程 */
            ++dropped_;
            return 0;
        }

        std::string cerr;
        if (!conv_.Convert(tex, 0, reinterpret_cast<ID3D11Texture2D*>(hwf->data[0]), 0, cerr)) {
            NoteOnce("GPU 转换失败: " + cerr);
            ::ctv::gpu::Log("convert failed: %s", cerr.c_str());
            return -1;
        }

        if (hw_) {
            hwf->pts = static_cast<int64_t>(std::llround(pts_ms * static_cast<double>(fps_) / 1000.0));
            if (pending_force_) {
                hwf->pict_type = AV_PICTURE_TYPE_I;
                pending_force_ = false;
            }
            /* 送出去后 encoder 内部持引用，这里释放自己的引用即可 */
            return SendFrame(hwf.get());
        }

        /* 回读路径（qsv / 软编 + D3D 设备）：GPU 转好 NV12 后取回 CPU */
        FramePtr nv12(av_frame_alloc());
        if (!nv12) return -1;
        nv12->format = AV_PIX_FMT_NV12;
        nv12->width  = w_;
        nv12->height = h_;
        if (av_frame_get_buffer(nv12.get(), 32) < 0) return -1;
        const int tret = av_hwframe_transfer_data(nv12.get(), hwf.get(), 0);
        if (tret < 0) {
            NoteOnce("av_hwframe_transfer_data 失败: " + AvErr(tret));
            return -1;
        }
        // 只在真正发生缩放时压边（1:1 时 VideoProcessor 输出正常，不必动画面）
        const int fixTop = (src_w != w_ || src_h != h_) ? (h_ / 32) : 0;
        return EncodeCpuNv12(nv12->data[0], nv12->linesize[0],
                             nv12->data[1], nv12->linesize[1], pts_ms, fixTop);
    } catch (...) {
        return -1;
    }
}

/* NV12（平面布局：Y 后紧跟交织 UV）→ 目标像素格式，然后送编码器。 */
int FfmpegEncoder::EncodeCpuNv12(const uint8_t* nv12, int stride,
                                 const uint8_t* nv12_uv, int uv_stride,
                                 int64_t pts_ms, int fix_top_rows) {
    if (!ctx_ || !nv12) return -1;
    if (stride <= 0) stride = w_;

    FramePtr f(av_frame_alloc());
    if (!f) return -1;
    f->format = sw_fmt_;
    f->width  = w_;
    f->height = h_;
    if (av_frame_get_buffer(f.get(), 32) < 0) return -1;

    const uint8_t* src_y  = nv12;
    /* 必须用 FFmpeg 给出的 data[1]/linesize[1]，不能假设 UV 紧跟在 Y 之后：
     * av_frame_get_buffer 会按 32 字节对齐分配，UV 平面起点可能带额外偏移。
     * 用 stride*h_ 估算会让色度整体错位几行 —— 表现为文字出现红绿分离的重影。 */
    const uint8_t* src_uv = nv12_uv;
    if (uv_stride <= 0) uv_stride = stride;

    if (sw_fmt_ == AV_PIX_FMT_NV12) {
        /* fix_top_rows：压掉顶部绿边。
         * Intel 的 VideoProcessor 做缩放时会把输出顶部若干行的色度写成 0
         * （Y 正常、UV=0 → 纯绿）。这里在 CPU 侧把顶部这些行**映射到下方正常行**，
         * 视觉上是顶部几行像素重复，远好于一条绿边，且开销为零。 */
        for (int y = 0; y < h_; ++y) {
            const int sy = (fix_top_rows > 0 && y < fix_top_rows) ? fix_top_rows : y;
            memcpy(f->data[0] + static_cast<size_t>(y) * f->linesize[0],
                   src_y + static_cast<size_t>(sy) * stride, static_cast<size_t>(w_));
        }
        /* 保持比例显示时，内容区上下（或左右）会留边。
         * VideoProcessor 对未覆盖区域输出的是**绿色**（Y 正常、UV=0），
         * 不是黑 —— 所以必须在这里主动填成标准黑（Y=16, UV=128）。
         */
        int padTop = 0, padBottom = h_;
        if (scale_mode_ == 1 && src_w_now_ > 0 && src_h_now_ > 0) {
            const double srcAr = static_cast<double>(src_w_now_) / static_cast<double>(src_h_now_);
            const double dstAr = static_cast<double>(w_) / static_cast<double>(h_);
            if (srcAr > dstAr + 1e-6) {
                int contentH = static_cast<int>(w_ / srcAr) & ~1;
                if (contentH > 0 && contentH < h_) {
                    padTop = (h_ - contentH) / 2 & ~1;
                    padBottom = padTop + contentH;
                }
            }
        }
        {   /* 一次性把关键尺寸写到文件，便于核对内容区与填黑是否一致 */
            static bool logged = false;
            if (!logged) {
                logged = true;
                if (FILE* fp = fopen("ctvenc-pad.txt", "a")) {
                    fprintf(fp, "mode=%d src=%dx%d dst=%dx%d pad=%d..%d\n",
                            scale_mode_, src_w_now_, src_h_now_, w_, h_, padTop, padBottom);
                    fclose(fp);
                }
            }
        }

        /* 把内容区外的留边填成标准黑（Y=16, UV=128）。
         * VideoProcessor 对未覆盖区域输出绿色（Y 正常、UV=0），不是黑。
         * 这里只做 memset，不拼字符串——之前为了诊断往 diag_ 追加内容，
         * 那是无界增长的 std::string，几秒内就把推流线程拖死（iter 停止增长）。 */
        for (int y = 0; y < h_; ++y) {
            if (y >= padTop && y < padBottom) continue;
            memset(f->data[0] + static_cast<size_t>(y) * f->linesize[0], 16, static_cast<size_t>(w_));
        }
        for (int y = 0; y < h_ / 2; ++y) {
            const int yy = y * 2;
            if (yy >= padTop && yy < padBottom) continue;
            memset(f->data[1] + static_cast<size_t>(y) * f->linesize[1], 128, static_cast<size_t>(w_));
        }

        const int fix_uv = fix_top_rows > 0 ? fix_top_rows / 2 : 0;
        for (int y = 0; y < h_ / 2; ++y) {
            const int sy = (fix_uv > 0 && y < fix_uv) ? fix_uv : y;
            memcpy(f->data[1] + static_cast<size_t>(y) * f->linesize[1],
                   src_uv + static_cast<size_t>(sy) * uv_stride, static_cast<size_t>(w_));
        }
    } else if (sw_fmt_ == AV_PIX_FMT_YUV420P) {
        for (int y = 0; y < h_; ++y)
            memcpy(f->data[0] + static_cast<size_t>(y) * f->linesize[0],
                   src_y + static_cast<size_t>(y) * stride, static_cast<size_t>(w_));
        for (int y = 0; y < h_ / 2; ++y) {
            const uint8_t* s = src_uv + static_cast<size_t>(y) * uv_stride;
            uint8_t* du = f->data[1] + static_cast<size_t>(y) * f->linesize[1];
            uint8_t* dv = f->data[2] + static_cast<size_t>(y) * f->linesize[2];
            for (int x = 0; x < w_ / 2; ++x) {
                du[x] = s[2 * x];
                dv[x] = s[2 * x + 1];
            }
        }
    } else {
        NoteOnce("不支持的软件输入格式");
        return -1;
    }

    f->pts = static_cast<int64_t>(std::llround(pts_ms * static_cast<double>(fps_) / 1000.0));
    if (pending_force_) {
        f->pict_type = AV_PICTURE_TYPE_I;
        pending_force_ = false;
    }
    return SendFrame(f.get());
}

int FfmpegEncoder::SubmitSoftwareFrame(const uint8_t* nv12, int w, int h, int stride,
                                       int64_t pts_ms) {
    try {
        if (!ctx_ || closed_ || !nv12) return -1;
        if (hw_) {
            NoteOnce("当前是 D3D11 零拷贝模式，SubmitSoftwareFrame 不可用");
            return -1;
        }
        if (w != w_ || h != h_) {
            NoteOnce(Format("SubmitSoftwareFrame 尺寸不符：传入 %dx%d，编码器 %dx%d（不在此层缩放）",
                            w, h, w_, h_));
            return -1;
        }
        // CPU 直送时 UV 确实紧随 Y（调用方按平面连续布局给出）
        return EncodeCpuNv12(nv12, stride, nv12 + static_cast<size_t>(stride) * h_, stride, pts_ms, 0);
    } catch (...) {
        return -1;
    }
}

/* ---------- 取包 / 控制 ---------- */

bool FfmpegEncoder::ReadPacket(EncodedPacket& out) {
    try {
        if (!ctx_) return false;
        if (queue_.empty()) ReceiveIntoQueue();
        if (queue_.empty()) return false;
        out = std::move(queue_.front());
        queue_.pop_front();
        return true;
    } catch (...) {
        return false;
    }
}

int FfmpegEncoder::SetBitrate(int kbps) {
    try {
        if (!ctx_ || closed_ || kbps <= 0) return -1;
        if (!(NameHas(name_, "nvenc") || NameHas(name_, "qsv"))) {
            TraceLog("SetBitrate: " + name_ + " 不支持运行时改码率");
            return -1;
        }
        const int64_t br = static_cast<int64_t>(kbps) * 1000;
        ctx_->bit_rate       = br;
        ctx_->rc_max_rate    = br;
        ctx_->rc_buffer_size = static_cast<int>(std::min<int64_t>(br, INT32_MAX));
        return 0;
    } catch (...) {
        return -1;
    }
}

int FfmpegEncoder::ForceKeyframe() {
    try {
        if (!ctx_ || closed_) return -1;
        pending_force_ = true;
        return 0;
    } catch (...) {
        return -1;
    }
}

void FfmpegEncoder::NoteOnce(const std::string& msg) {
    if (diag_.find(msg) != std::string::npos) return;
    diag_ += "  " + msg + "\n";
    TraceLog(name_ + ": " + msg);
}

void FfmpegEncoder::Close() {
    queue_.clear();
    /* 先把 GPU 命令队列推下去再拆对象：VideoProcessorBlt 是异步的，
     * 直接释放纹理/处理器在某些驱动（Intel Arc）上会让驱动线程踩到已释放资源。 */
    if (context_) context_->Flush();
    /* 先放编码器（内部可能还持着 hwframe），再放转换器与纹理池 */
    ctx_.reset();
    conv_.Reset();
    pool_.reset();
    frames_ref_.reset();
    dev_ref_.reset();
    if (context_) { context_->Release(); context_ = nullptr; }
    if (device_)  { device_->Release();  device_ = nullptr; }
    codec_ = nullptr;
    hw_ = false;
    have_d3d_ = false;
    pending_force_ = false;
    last_send_us_ = 0.0;
    submitted_ = 0;
    dropped_ = 0;
    closed_ = true;
}

}  // namespace

IFrameEncoder* CreateFfmpegEncoderImpl() {
#ifndef CTV_HAVE_FFMPEG
    return nullptr;   /* 未链接 FFmpeg：工厂返回空，上层报「编码不可用」 */
#else
    try {
        return new FfmpegEncoder();
    } catch (...) {
        return nullptr;
    }
#endif
}

}  // namespace ctv
