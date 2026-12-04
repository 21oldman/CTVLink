// CAbi.Video.cpp — 视频类导出（9 个）。
//
// 这一层只做「编排」：把采集（IFrameSource）与编码（IFrameEncoder）串起来，
// 并把结果按 C ABI 契约交出去。真正的采集/编码实现分别在 CaptureFactory 与 EncoderFactory。
//
// 编排顺序（不要调整，每步都有原因）：
//   capture() 抓一帧 -> encode() 送进编码器并取包 -> read() 交付
// 拆成三步是为了让调用方能在中间插入「变帧检测」与「帧率节流」，而不是被绑死在一次调用里。

#include "CTVEncode.h"
#include "NativeTypes.h"

#include "D3D11Context.h"
#include "WgcFrameSource.h"   /* gpu::Log */

#include <chrono>
#include <cstring>
#include <deque>
#include <memory>
#include <string>
#include <vector>

namespace {

void SetErr(char* err, int32_t cap, const char* msg) {
    if (!err || cap <= 0) return;
    strncpy_s(err, static_cast<size_t>(cap), msg, _TRUNCATE);
}

int64_t NowUs() {
    using namespace std::chrono;
    static const steady_clock::time_point t0 = steady_clock::now();
    return duration_cast<microseconds>(steady_clock::now() - t0).count();
}

std::string FixedToStr(const char* buf, size_t cap) {
    size_t n = 0;
    while (n < cap && buf[n] != '\0') ++n;
    return std::string(buf, n);
}

}  // namespace

// 不透明句柄的真实定义。C ABI 只暴露指针。

/* WGC 启动的 SEH 保护壳。
 *
 * 必须独立成函数，且函数体内**不能有任何需要析构的 C++ 对象**：
 *   - /EHsc 下 C2712「无法在要求对象展开的函数中使用 __try」
 *   - 也不能有 C++ 的 try/catch，否则 C2713「每个函数只允许一种异常处理方式」
 *
 * 所以这里只用裸指针、int、char[]；真正的启动交给 StartRaw()，
 * StartRaw 内部的 WinRT 对象在它自己的栈帧里正常析构，与本函数的 SEH 无冲突。
 */
static int TryWgcSafe(int adapter, uint32_t output, int w, int h, HWND hwnd,
                      ctv::IFrameSource** outSrc, char* err, int errcap) {
    if (err && errcap > 0) err[0] = 0;
    __try {
        ctv::IFrameSource* src = ctv::CreateWgcSource();
        if (!src) {
            if (err && errcap > 0) strncpy_s(err, errcap, "WGC 不可用", _TRUNCATE);
            return -1;
        }
        int rc = static_cast<ctv::WgcFrameSource*>(src)->StartRaw(adapter, output, w, h, hwnd, err, errcap);
        if (rc != 0) {
            delete src;
            return -1;
        }
        *outSrc = src;
        return 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *outSrc = nullptr;
        if (err && errcap > 0) strncpy_s(err, errcap, "WGC 访问违规（已拦截）", _TRUNCATE);
        return -1;
    }
}

struct CtvEncoder {
    std::unique_ptr<ctv::IFrameSource>  source;
    std::unique_ptr<ctv::IFrameEncoder> encoder;

    ctv::CapturedFrame pending{};
    bool  pendingValid = false;
    bool  usedGdi = false;
    std::string backend;    /* 实际使用的采集后端：wgc / dxgi / gdi，供诊断 */

    std::deque<ctv::EncodedPacket> queue;
    std::vector<uint8_t> readBuf;

    std::string encoderName;
    int  srcW = 0;
    int  srcH = 0;
    int  encW = 0;   // 当前编码目标尺寸（与源尺寸可能不同，源更大时需要 GPU 缩放）
    int  encH = 0;
    int  fps = 30;

    int64_t capUs = 0;
    int64_t encUs = 0;
    int64_t framesCaptured = 0;
    int64_t framesSkipped = 0;
    int64_t framesEncoded = 0;

    void ClearPending() {
        if (pendingValid && pending.texture) {
            pending.texture->Release();
            pending.texture = nullptr;
        }
        pendingValid = false;
    }
};

namespace {

bool BuildParams(const CtvEncConfig* cfg, ctv::EncoderOpenParams& p) {
    p.width = cfg->width;
    p.height = cfg->height;
    p.fps = cfg->fps > 0 ? cfg->fps : 30;
    p.codec = cfg->codec;
    p.bitrate_kbps = cfg->bitrate_kbps > 0 ? cfg->bitrate_kbps : 8000;
    p.gop = cfg->gop;
    p.slices = cfg->slices;
    p.quality = cfg->quality;
    p.scale_mode = (cfg->keep_aspect >= 0 && cfg->keep_aspect <= 2) ? cfg->keep_aspect : 1;
    p.encoder_name = FixedToStr(cfg->encoder_name, sizeof(cfg->encoder_name));
    return p.width > 0 && p.height > 0;
}

}  // namespace

extern "C" {

CtvEncoder* CTV_CALL ctv_enc_create(const CtvEncConfig* cfg, char* err, int32_t errcap) {
    if (!cfg || cfg->struct_size < sizeof(CtvEncConfig)) {
        SetErr(err, errcap, "ctv_enc_create: invalid config struct");
        return nullptr;
    }
    try {
        auto* h = new CtvEncoder();
        ctv::EncoderOpenParams params;
        if (!BuildParams(cfg, params)) {
            SetErr(err, errcap, "ctv_enc_create: invalid width/height");
            delete h;
            return nullptr;
        }

        /* 1) 采集：WGC 优先 → DXGI 兜底 → GDI 兜底
         *
         * WGC（Windows Graphics Capture）走合成器层面，解决了 DXGI 的三个硬伤：
         *   - 指针原生随帧输出（DXGI 不含指针，且指针单独移动时被当成"无变化"跳过，
         *     实测表现为用户拖鼠标时电视画面静止）；
         *   - 全屏独占程序也能采到（DXGI 在 FSE 下 AcquireNextFrame 长时间不返回）；
         *   - 直接给出可编码纹理，不需要每帧整屏 CopyResource(12MB)，帧率可回满。
         *
         * 降级策略：WGC 创建/启动任一环节失败就静默退到 DXGI，再退 GDI，全程不中断。
         */
        h->backend = "wgc";

        /* WGC 暂不启用（见下方说明），直接走 DXGI。
         * WGC 实现在 WgcFrameSource.cpp 里已就绪，但还差两处 WinRT 生命周期问题：
         *   1) CreateFreeThreaded 传参后仍有访问违规（detach 时机已修，疑似设备/尺寸入参）；
         *   2) 崩溃防护需要 SEH，而 CTVENC 的函数里有 C++ 对象，/EHsc 与 /EHa 都不兼容，
         *      需把 WGC 启动路径抽成"无 C++ 对象"的独立函数才能安全兜住。
         * 在这两点收敛前保持关闭，避免拖垮投屏进程。等 WGC 调试通过后把开关打开即可。
         */
        /* WGC 调试中：即使启动被 SEH 兜住，后续 Capture 仍会让循环卡住。
         * 先整体关闭，保留代码与保护壳，定位清楚副作用后再启用。 */
        /* WGC 在两轮调试后仍未跑通（详见 docs/WGC-采集器设计.md 末尾记录）：
         * 启动成功（backend=wgc），但 VideoLoop 的首次 Capture 后不再推进，
         * diag 停在 video-loop-enter、recv=0。锁泄漏与 SEH 均已排除，
         * 疑似 WinRT 帧回调线程与 D3D11 设备的交互问题，需专门调试。
         * 保持关闭，走 DXGI（当前稳定可用）。 */
        /* WGC 四轮调试结论（详见 docs/WGC-采集器设计.md 末尾）：
         * Start 成功（backend=wgc），但 FrameArrived 只触发 3 次就永久停止，
         * 之后 Capture 全部超时。已排除：detach 生命周期、SEH 锁泄漏、
         * 帧池宿主线程、缓冲区回收（改成复制后 Close 仍无效）。
         * 剩余嫌疑：FreeThreaded 帧池在本机/该 GPU 上的投递机制，
         * 需要挂调试器观察 WinRT 内部状态，不适合盲改。
         * 保持关闭，走 DXGI（稳定可用）。 */
        /* ---- 采集后端选择 ----
         * cfg->capture_backend：0=自动 1=仅WGC 2=仅DXGI 3=仅GDI
         * 自动模式下按 WGC → DXGI → GDI 依次尝试；指定模式则只用该后端，
         * 失败就报错，便于用户定位问题而不是被静默降级。
         *
         * 窗口投屏（cfg->window_handle != 0）只有 WGC 支持，
         * 这种情况下即使选了自动也必须走 WGC。
         */
        std::string srcErr;
        const HWND hwnd = reinterpret_cast<HWND>(static_cast<intptr_t>(cfg->window_handle));
        const int want = cfg->capture_backend;
        const bool needWgc = (hwnd != nullptr);

        auto tryWgc = [&](bool required) -> bool {
            char wgcErr[256] = {0};
            ctv::IFrameSource* src = nullptr;
            const int rc = TryWgcSafe(cfg->adapter_index, cfg->output_index,
                                      params.width, params.height, hwnd,
                                      &src, wgcErr, sizeof(wgcErr));
            if (rc == 0 && src) {
                h->source.reset(src);
                h->backend = "wgc";
                return true;
            }
            if (wgcErr[0]) srcErr = wgcErr;
            else if (required) srcErr = "WGC 启动失败";
            return false;
        };
        auto tryDxgi = [&](bool required) -> bool {
            std::string e;
            auto src = std::unique_ptr<ctv::IFrameSource>(ctv::CreateDxgiSource());
            if (src && src->Start(cfg->adapter_index, cfg->output_index,
                                  params.width, params.height, e) == 0) {
                h->source = std::move(src);
                h->backend = "dxgi";
                return true;
            }
            if (required) srcErr = e.empty() ? "DXGI 启动失败" : e;
            return false;
        };
        auto tryGdi = [&](bool required) -> bool {
            std::string e;
            auto src = std::unique_ptr<ctv::IFrameSource>(ctv::CreateGdiSource());
            if (src && src->Start(cfg->adapter_index, cfg->output_index,
                                  params.width, params.height, e) == 0) {
                h->source = std::move(src);
                h->usedGdi = true;
                h->backend = "gdi";
                return true;
            }
            if (required) srcErr = e.empty() ? "GDI 启动失败" : e;
            return false;
        };

        bool started = false;
        if (needWgc && want != 1) {
            srcErr = "窗口投屏只能由 WGC 完成，请把采集方式设为 WGC 或自动";
        } else if (want == 1) {
            started = tryWgc(true);
        } else if (want == 2) {
            started = tryDxgi(true);
        } else if (want == 3) {
            started = tryGdi(true);
        } else {
            /* 自动：窗口投屏强制 WGC，否则 WGC→DXGI→GDI */
            started = tryWgc(needWgc) || tryDxgi(false) || tryGdi(false);
        }

        if (!started) {
            SetErr(err, errcap, ("no usable capture source: " + srcErr).c_str());
            delete h;
            return nullptr;
        }
        ctv::gpu::Log("capture backend = %s (window=%p)", h->backend.c_str(), (void*)hwnd);

        h->source->SourceSize(h->srcW, h->srcH);
        h->fps = params.fps;

        // 2) 编码
        h->encoder.reset(ctv::CreateFfmpegEncoder());
        if (!h->encoder) {
            SetErr(err, errcap, "no encoder available (FFmpeg not linked?)");
            delete h;
            return nullptr;
        }

        params.d3d_device = h->source->Device();
        params.d3d_context = h->source->Context();

        std::string encErr;
        if (h->encoder->Open(params, encErr) != 0) {
            SetErr(err, errcap, encErr.empty() ? "encoder open failed" : encErr.c_str());
            delete h;
            return nullptr;
        }
        h->encoderName = h->encoder->Name();
        h->encW = params.width;
        h->encH = params.height;

        /* 编码器就绪后再开启 WGC 采集。
         * 顺序很重要：VideoProcessor 初始化需要独占 GPU，如果采集同时在投递帧，
         * 两边会在 GPU 队列上互等（实测 ctv_enc_create 永久卡在 Open）。 */
        if (h->backend == "wgc") {
            static_cast<ctv::WgcFrameSource*>(h->source.get())->BeginCapture();
        }

        // 3) 交出去
        SetErr(err, errcap, h->usedGdi ? "using GDI fallback (limited fps)" : "");
        return h;
    } catch (const std::exception& e) {
        SetErr(err, errcap, e.what());
        return nullptr;
    } catch (...) {
        SetErr(err, errcap, "ctv_enc_create: unexpected error");
        return nullptr;
    }
}

int32_t CTV_CALL ctv_enc_capture(CtvEncoder* e, int32_t timeoutMs) {
    if (!e) return CTV_R_ERROR;
    try {
        if (e->pendingValid) return CTV_R_OK;  // 上一帧还没送进编码器

        const int64_t t0 = NowUs();
        const int r = e->source->Capture(timeoutMs, e->pending);
        e->capUs = NowUs() - t0;

        if (r > 0) {
            e->pendingValid = true;
            e->framesCaptured++;
            return CTV_R_OK;
        }
        if (r == 0) {
            // 无变化或超时：这是正常情况，不递增失败计数
            e->framesSkipped++;
            return CTV_R_NONE;
        }
        return CTV_R_ERROR;  // 需要 reset_capture
    } catch (...) {
        return CTV_R_ERROR;
    }
}

int32_t CTV_CALL ctv_enc_encode(CtvEncoder* e) {
    if (!e) return CTV_R_ERROR;
    try {
        if (!e->pendingValid) return CTV_R_NONE;

        const int64_t t0 = NowUs();
        const int rc = e->encoder->SubmitFrame(e->pending.texture, e->pending.width,
                                               e->pending.height, e->pending.pts_ms);
        // 纹理交给编码器后，本地引用必须还回去（编码器内部会按需 AddRef）
        e->ClearPending();
        if (rc != 0) return CTV_R_ERROR;

        e->framesEncoded++;

        // 一趟把能取的包全取出来（低延迟模式下通常一帧一包）
        ctv::EncodedPacket pkt;
        int produced = 0;
        while (e->encoder->ReadPacket(pkt)) {
            e->encUs = NowUs() - t0;
            e->queue.push_back(std::move(pkt));
            pkt = ctv::EncodedPacket{};
            produced++;
            if (e->queue.size() > 32) break;  // 防止下游不读导致无限增长
        }
        return produced > 0 ? CTV_R_OK : CTV_R_NONE;
    } catch (...) {
        return CTV_R_ERROR;
    }
}

int32_t CTV_CALL ctv_enc_read(CtvEncoder* e, CtvPacket* out) {
    if (!e || !out || out->struct_size < sizeof(CtvPacket)) return CTV_R_ERROR;
    try {
        if (e->queue.empty()) {
            out->size = 0;
            out->is_key = 0;
            return CTV_R_NONE;
        }
        ctv::EncodedPacket& p = e->queue.front();

        // 拷到稳定缓冲：调用方在下次 read 前都可以安全使用
        e->readBuf.assign(p.data.begin(), p.data.end());

        out->flags = p.is_key ? CTV_PKT_KEYFRAME : 0u;
        out->data = e->readBuf.data();
        out->size = static_cast<int32_t>(e->readBuf.size());
        out->is_key = p.is_key ? 1 : 0;
        out->pts_ms = p.pts_ms;
        out->enc_ms = p.enc_ms;
        out->reserved = 0;

        e->queue.pop_front();
        return CTV_R_OK;
    } catch (...) {
        return CTV_R_ERROR;
    }
}

int32_t CTV_CALL ctv_enc_reconfigure(CtvEncoder* e, const CtvEncConfig* cfg) {
    if (!e || !cfg) return CTV_E_PARAM;
    try {
        ctv::EncoderOpenParams params;
        if (!BuildParams(cfg, params)) return CTV_E_PARAM;

        const bool sizeChanged = (params.width != e->encW || params.height != e->encH);

        // 只改码率：编码器支持运行时调整，最省事
        if (!sizeChanged) {
            return e->encoder->SetBitrate(params.bitrate_kbps) == 0 ? CTV_OK : CTV_E_ENCODER;
        }

        // 改分辨率：必须重建编码器（编码器不支持中途改尺寸），采集侧只需 reset
        e->ClearPending();
        e->queue.clear();

        int newW = 0, newH = 0;
        if (e->source->Reset(newW, newH) != 0) return CTV_E_DEVICE;
        e->srcW = newW;
        e->srcH = newH;

        e->encoder->Close();
        std::string err;
        params.d3d_device = e->source->Device();
        params.d3d_context = e->source->Context();
        if (e->encoder->Open(params, err) != 0) return CTV_E_ENCODER;

        e->fps = params.fps;
        e->encW = params.width;
        e->encH = params.height;
        return CTV_OK;
    } catch (...) {
        return CTV_E_INTERNAL;
    }
}

int32_t CTV_CALL ctv_enc_force_keyframe(CtvEncoder* e) {
    if (!e) return CTV_E_PARAM;
    try {
        return e->encoder->ForceKeyframe() == 0 ? CTV_OK : CTV_E_ENCODER;
    } catch (...) {
        return CTV_E_INTERNAL;
    }
}

int32_t CTV_CALL ctv_enc_reset_capture(CtvEncoder* e, int32_t* w, int32_t* h) {
    if (!e) return CTV_E_PARAM;
    try {
        e->ClearPending();
        int nw = 0, nh = 0;
        if (e->source->Reset(nw, nh) != 0) return CTV_E_DEVICE;
        e->srcW = nw;
        e->srcH = nh;
        if (w) *w = nw;
        if (h) *h = nh;
        e->encoder->ForceKeyframe();
        return CTV_OK;
    } catch (...) {
        return CTV_E_INTERNAL;
    }
}

int64_t CTV_CALL ctv_enc_stats(CtvEncoder* e, int32_t which) {
    if (!e) return 0;
    switch (which) {
        case 0: return e->capUs;
        case 1: return 0;  // 色彩转换在编码器内部完成，耗时并入 enc
        case 2: return e->encUs;
        case 3: return e->framesCaptured;
        case 4: return e->framesSkipped;
        case 5: return e->framesEncoded;
        default: return 0;
    }
}

void CTV_CALL ctv_enc_destroy(CtvEncoder* e) {
    if (!e) return;
    try {
        e->ClearPending();
        if (e->encoder) e->encoder->Close();
        if (e->source) e->source->Stop();
    } catch (...) {
        // 析构路径不抛
    }
    delete e;
}

}  // extern "C"
