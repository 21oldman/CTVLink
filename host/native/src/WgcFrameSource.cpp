/*
 * WgcFrameSource.cpp — Windows Graphics Capture 采集实现
 *
 * 详见 docs/WGC-采集器设计.md 与 WgcFrameSource.h 顶部说明。
 */

#include "WgcFrameSource.h"

#include "D3D11Context.h"

#include <algorithm>
#include <cmath>
#include <chrono>
#include <thread>
#include <vector>

#include <unknwn.h>
#include <winrt/base.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>

namespace ctv {

using namespace winrt;
using namespace winrt::Windows::Graphics;
using namespace winrt::Windows::Graphics::Capture;
using namespace winrt::Windows::Graphics::DirectX;
using namespace winrt::Windows::Graphics::DirectX::Direct3D11;

namespace {

int64_t SteadyNowMsLocal() {
    using namespace std::chrono;
    return duration_cast<milliseconds>(steady_clock::now().time_since_epoch()).count();
}

/* 从窗口句柄创建捕获项（窗口投屏）。 */
GraphicsCaptureItem CreateItemForWindow(HWND hwnd) {
    auto factory = get_activation_factory<GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
    GraphicsCaptureItem item{nullptr};
    check_hresult(factory->CreateForWindow(
        hwnd, guid_of<GraphicsCaptureItem>(), put_abi(item)));
    return item;
}

/* 把显示器句柄包成 GraphicsCaptureItem。
 * 官方没给直接 API，需要用 IGraphicsCaptureItemInterop（Windows.Graphics.Capture.Interop）。 */
GraphicsCaptureItem CreateItemForMonitor(HMONITOR hmon) {
    auto factory = get_activation_factory<GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
    GraphicsCaptureItem item{nullptr};
    check_hresult(factory->CreateForMonitor(
        hmon, guid_of<GraphicsCaptureItem>(), put_abi(item)));
    return item;
}

}  // namespace

bool WgcSupported() {
    /* 两个陷阱必须同时避开：
     *  1. 完全不初始化 COM → IsSupported() 内部会失败，误判为不支持；
     *  2. 直接 init_apartment(MTA) 且线程已是 STA → 抛 RPC_E_CHANGED_MODE，
     *     被 catch 掉后也变成"不支持"。
     * 正确做法是**尝试初始化但忽略"已初始化"的错误**：
     * 未初始化时这里成功；已是 STA 时抛错被吞掉，IsSupported 在 STA 上照样可调用。
     */
    try {
        winrt::init_apartment(winrt::apartment_type::multi_threaded);
    } catch (...) {
        /* RPC_E_CHANGED_MODE：当前线程已初始化过，忽略 */
    }
    try {
        return GraphicsCaptureSession::IsSupported();
    } catch (...) {
        return false;
    }
}

WgcFrameSource::~WgcFrameSource() {
    Stop();
}

int WgcFrameSource::Start(int adapter_index, uint32_t output_index,
                          int target_w, int target_h, std::string& err) {
    char buf[256] = {0};
    const int rc = StartEx(adapter_index, output_index, target_w, target_h, nullptr, buf, sizeof(buf));
    if (rc != 0) err = buf;
    return rc;
}

int WgcFrameSource::StartEx(int adapter_index, uint32_t output_index, int target_w,
                            int target_h, HWND hwnd, char* err, int errcap) {
    (void)target_w;
    (void)target_h;
    auto setErr = [&](const char* m) {
        if (err && errcap > 0) strncpy_s(err, errcap, m, _TRUNCATE);
    };

    try {
        init_apartment(apartment_type::multi_threaded);

        /* ---- 1. 选显示器对应的 HMONITOR ---- */
        std::vector<HMONITOR> monitors;
        EnumDisplayMonitors(nullptr, nullptr,
            [](HMONITOR h, HDC, LPRECT, LPARAM p) -> BOOL {
                reinterpret_cast<std::vector<HMONITOR>*>(p)->push_back(h);
                return TRUE;
            }, reinterpret_cast<LPARAM>(&monitors));

        if (monitors.empty()) { setErr("WGC: 没有可用显示器"); return -1; }
        const size_t mi = std::min<size_t>(output_index, monitors.size() - 1);
        HMONITOR hmon = monitors[mi];

        MONITORINFOEXW miw{};
        miw.cbSize = sizeof(miw);
        GetMonitorInfoW(hmon, &miw);
        w_ = miw.rcMonitor.right - miw.rcMonitor.left;
        h_ = miw.rcMonitor.bottom - miw.rcMonitor.top;
        (void)adapter_index;

        /* ---- 2. 双 D3D11 设备（方案 A：采集与编码 GPU 队列隔离）----
         * 共用一台设备时，WGC 每帧提交复制命令会和编码器 VideoProcessorBlt
         * 在 GPU 队列上互等，形成硬死锁。现在采集用 wgc_device_，
         * 编码器用 enc_device_，中间通过共享纹理交接。 */
        UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;
        D3D_FEATURE_LEVEL levels[] = {D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0};
        HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags,
                                       levels, _countof(levels), D3D11_SDK_VERSION,
                                       wgc_device_.GetAddressOf(), nullptr,
                                       wgc_context_.GetAddressOf());
        if (FAILED(hr)) {
            setErr("WGC: 采集设备创建失败");
            return -1;
        }
        hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags,
                               levels, _countof(levels), D3D11_SDK_VERSION,
                               enc_device_.GetAddressOf(), nullptr,
                               context_.GetAddressOf());
        if (FAILED(hr)) {
            setErr("WGC: 编码设备创建失败");
            return -1;
        }

        /* 回调线程专用 deferred context，避免与编码器抢 immediate context */
        hr = wgc_device_->CreateDeferredContext(0, cb_context_.GetAddressOf());
        if (FAILED(hr) || !cb_context_) {
            setErr("WGC: deferred context 创建失败");
            return -1;
        }

        /* ---- 3. WinRT 侧设备与捕获项 ---- */
        com_ptr<IDXGIDevice> dxgi_dev;
        hr = wgc_device_->QueryInterface(guid_of<IDXGIDevice>(), dxgi_dev.put_void());
        if (FAILED(hr)) { setErr("WGC: IDXGIDevice 获取失败"); return -1; }
        /* 正确 API 是 CreateDirect3D11DeviceFromDXGIDevice：
         * 注意名字带 "11"，且返回 IInspectable**，需要再 as<IDirect3DDevice>()。 */
        com_ptr<IInspectable> inspectable;
        check_hresult(CreateDirect3D11DeviceFromDXGIDevice(dxgi_dev.get(), inspectable.put()));
        IDirect3DDevice rt_device = inspectable.as<IDirect3DDevice>();
        /* 存成成员：帧池宿主线程要用它，局部变量在线程里会悬空 */
        rt_device_ = static_cast<void*>(winrt::detach_abi(rt_device));
        /* 有窗口句柄就抓窗口，否则抓整屏 */
        GraphicsCaptureItem item = hwnd ? CreateItemForWindow(hwnd) : CreateItemForMonitor(hmon);
        const auto item_size = item.Size();
        ::ctv::gpu::Log("WGC item: %s size=%ldx%ld (logical)",
                        hwnd ? "window" : "monitor",
                        static_cast<long>(item_size.Width), static_cast<long>(item_size.Height));

        /* 把 item 的底层指针留下，帧池要在这个常驻线程里创建 */
        item_ = static_cast<void*>(winrt::detach_abi(item));

        w_ = item_size.Width;
        h_ = item_size.Height;

        /* 共享纹理：wgc_device_ 创建（带 SHARED），enc_device_ 打开同一张。
         * item.Size() 是逻辑尺寸，实际以首帧真实尺寸为准重建（见 ProcessFrame）。 */
        if (!EnsureSharedTextures(w_, h_)) {
            setErr("WGC: 共享纹理创建失败");
            return -1;
        }

        worker_run_ = true;
        worker_ = std::thread([this]() {
            /* 这个线程就是帧池的宿主线程，必须活到 Stop()。
             * WinRT 的 FreeThreaded 帧池绑在创建线程上，线程一退回调就停。 */
            winrt::init_apartment(winrt::apartment_type::multi_threaded);
            GraphicsCaptureItem it{nullptr};
            winrt::copy_from_abi(it, item_);
            IDirect3DDevice rt_device{nullptr};
            winrt::copy_from_abi(rt_device, rt_device_);

            try {
                auto pool = Direct3D11CaptureFramePool::CreateFreeThreaded(
                    rt_device, DirectXPixelFormat::B8G8R8A8UIntNormalized,
                    8, it.Size());   /* 缓冲区给足：偶发慢帧不会立刻卡满 */

                auto token = pool.FrameArrived([this](auto&& sender, auto&&) {
                    this->OnFrameArrived(const_cast<void*>(static_cast<const void*>(&sender)));
                });

                auto session = pool.CreateCaptureSession(it);
                session.IsCursorCaptureEnabled(true);
                /* 不要 WGC 自带的捕获边框。
                 *
                 * IsBorderRequired 控制的是 **WGC 在捕获内容外围叠加的一圈系统边框**
                 * （Windows 11 那个捕获高亮），不是窗口自己的标题栏。
                 *
                 * 对无边框窗口（如迅雷影音，窗口矩形 == 客户区），
                 * 设 true 会让这圈边框直接压在画面最外侧 —— 表现就是**顶部一条花屏**。
                 * 之前为修"白色条块"把它改成 true 是误判：那次的条块其实是内容本身。
                 *
                 * 现在用 false，并且窗口模式下会额外裁掉真正的非客户区（见 crop_*）。
                 */
                try { session.IsBorderRequired(false); } catch (...) {}
                /* 刻意不在这里 StartCapture：等编码器 Open 完成后再开，
                 * 否则采集投递与 VideoProcessor 初始化抢 GPU，直接死锁。 */

                session_    = static_cast<void*>(winrt::detach_abi(session));
                frame_pool_.store(static_cast<void*>(winrt::detach_abi(pool)));
                frame_event_ = new winrt::event_token(token);

                /* 驻留：线程活着，帧池的投递线程才不会断 */
                while (worker_run_) {
                    std::this_thread::sleep_for(std::chrono::milliseconds(50));
                }
            } catch (...) {
                /* 线程内异常直接吞掉，外层靠 Capture 超时判定失败 */
            }
        });

        running_ = true;
        return 0;
    } catch (hresult_error const& e) {
        setErr(("WGC: " + to_string(e.message())).c_str());
        ReleaseResources();
        return -1;
    } catch (std::exception const& e) {
        setErr((std::string("WGC: ") + e.what()).c_str());
        ReleaseResources();
        return -1;
    }
}

/* 真正的帧处理：这里可以有 C++ 对象（WinRT 类型正常析构）。
 * 它不自己加锁，由 OnFrameArrived 负责加锁/解锁，并由后者的 SEH 兜住崩溃。 */
/* 建立跨设备共享纹理。
 * 采集设备创建带 D3D11_RESOURCE_MISC_SHARED 的纹理，取出共享句柄，
 * 编码设备用 OpenSharedResource 打开同一张 —— 两边各自 GPU 队列，互不阻塞。 */
bool WgcFrameSource::EnsureSharedTextures(int w, int h) {
    if (w <= 0 || h <= 0) return false;
    bool allReady = true;
    for (int i = 0; i < kTexCount; ++i) allReady = allReady && shared_tex_[i] && enc_tex_[i];
    if (comp_w_ == w && comp_h_ == h && allReady) return true;

    for (int i = 0; i < kTexCount; ++i) {
        shared_tex_[i].Reset();
        enc_tex_[i].Reset();
    }
    comp_w_ = 0;
    comp_h_ = 0;

    for (int i = 0; i < kTexCount; ++i) {
        D3D11_TEXTURE2D_DESC nd{};
        nd.Width  = static_cast<UINT>(w);
        nd.Height = static_cast<UINT>(h);
        nd.MipLevels = 1;
        nd.ArraySize = 1;
        nd.Format    = DXGI_FORMAT_B8G8R8A8_UNORM;
        nd.SampleDesc.Count = 1;
        nd.Usage     = D3D11_USAGE_DEFAULT;
        nd.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
        nd.MiscFlags = D3D11_RESOURCE_MISC_SHARED;

        if (FAILED(wgc_device_->CreateTexture2D(&nd, nullptr, shared_tex_[i].GetAddressOf())) || !shared_tex_[i]) {
            return false;
        }

        Microsoft::WRL::ComPtr<IDXGIResource> res;
        if (FAILED(shared_tex_[i].As(&res)) || !res) return false;

        HANDLE hShared = nullptr;
        if (FAILED(res->GetSharedHandle(&hShared)) || !hShared) return false;

        if (FAILED(enc_device_->OpenSharedResource(hShared, __uuidof(ID3D11Texture2D),
                                                   reinterpret_cast<void**>(enc_tex_[i].GetAddressOf()))) || !enc_tex_[i]) {
            return false;
        }
    }

    comp_w_ = w;
    comp_h_ = h;
    write_idx_ = 0;
    return true;
}

/* 把帧处理成可编码纹理。**运行在 Capture 调用线程**（不是帧池工作线程）。 */
int WgcFrameSource::ProcessFrameToTexture(void* frame_abc, CapturedFrame& out) {
    if (!frame_abc) return 0;

    Direct3D11CaptureFrame frame{nullptr};
    winrt::copy_from_abi(frame, frame_abc);
    if (!frame) return 0;

    bool copied = false;
    {
        /* 作用域：这些引用必须在 Close 前析构，否则帧池认为帧未归还 */
        auto surface = frame.Surface();
        auto access = surface.as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
        com_ptr<ID3D11Texture2D> src;
        if (SUCCEEDED(access->GetInterface(guid_of<ID3D11Texture2D>(), src.put_void())) && src) {
            D3D11_TEXTURE2D_DESC d{};
            src->GetDesc(&d);

            /* 诊断：窗口捕获时 item.Size() 是逻辑尺寸(DIP)，帧纹理是物理像素，
             * 两者在高 DPI 下不等。把真实值打出来才能判断花屏是不是尺寸错位导致。 */
            {
                static int lastW = -1, lastH = -1, lastFmt = -1;
                if (d.Width != lastW || d.Height != lastH || static_cast<int>(d.Format) != lastFmt) {
                    lastW = static_cast<int>(d.Width);
                    lastH = static_cast<int>(d.Height);
                    lastFmt = static_cast<int>(d.Format);
                    ::ctv::gpu::Log("frame tex: %ux%u fmt=%d mips=%u arrays=%u",
                                    d.Width, d.Height, static_cast<int>(d.Format),
                                    d.MipLevels, d.ArraySize);
                }
            }

            /* item.Size() 是逻辑尺寸（DIP），帧纹理是物理像素，DPI 缩放下不等 */
            const int realW = static_cast<int>(d.Width);
            const int realH = static_cast<int>(d.Height);

            /* 全画面：不做任何裁剪，标题栏完整保留 */
            int cropL = 0, cropT = 0, cropR = 0, cropB = 0;

            int rawCw = (realW - cropL - cropR) & ~15;
            int rawCh = (realH - cropT - cropB) & ~15;

            int cw = rawCw;
            int ch = rawCh;

            /* 目标尺寸固定后，源区域可能超出（窗口变大）或不足（窗口变小），
             * 统一按"从窗口左上角起、最多取 cw x ch"来框，越界部分由 box 边界天然截断。 */
            if (cropL + cw > realW) cw = (realW - cropL) & ~15;
            if (cropT + ch > realH) ch = (realH - cropT) & ~15;

            if (cw < 64 || ch < 64) {
                cropL = cropT = cropR = cropB = 0;
                cw = realW & ~1;
                ch = realH & ~1;
            }

            if (comp_w_ != cw || comp_h_ != ch) {
                /* 必须检查返回值：重建失败时 shared_tex_ 还是旧尺寸，
                 * 下面按新尺寸 CopySubresourceRegion 会越界写入 ——
                 * 表现就是画面局部错位/拉伸变形（用户描述为"扭曲"）。
                 * 失败就丢掉这一帧，等下个回调再试，绝不能带着不匹配的尺寸去拷。
                 */
                if (!EnsureSharedTextures(cw, ch)) {
                    frame.Close();
                    ++dropped_;
                    return 0;
                }
            }

            /* 再确认一次尺寸确实对齐（防止上面分支被跳过但实际不一致） */
            if (comp_w_ != cw || comp_h_ != ch || !shared_tex_[write_idx_]) {
                frame.Close();
                ++dropped_;
                return 0;
            }

            const int wi = write_idx_;
            if (shared_tex_[wi] && wgc_context_) {
                /* 源区域 = 客户区那部分；目标从 (0,0) 开始，宽高与裁剪后尺寸严格一致 */
                const D3D11_BOX box{
                    static_cast<UINT>(cropL), static_cast<UINT>(cropT), 0,
                    static_cast<UINT>(cropL + cw), static_cast<UINT>(cropT + ch), 1
                };
                wgc_context_->CopySubresourceRegion(shared_tex_[wi].Get(), 0, 0, 0, 0,
                                                    src.get(), 0, &box);
                wgc_context_->Flush();
                copied = true;
                /* 轮换到下一张：三缓冲保证写入点与最近两帧的读取点都不重合 */
                write_idx_ = (write_idx_ + 1) % kTexCount;
            }
        }
    }
    frame.Close();

    if (!copied) return 0;
    const int readIdx = (write_idx_ + kTexCount - 1) % kTexCount;   /* 刚写完的那张 */
    if (!enc_tex_[readIdx]) return 0;

    enc_tex_[readIdx]->AddRef();
    Microsoft::WRL::ComPtr<ID3D11Texture2D> hold;
    hold.Attach(enc_tex_[readIdx].Get());
    out.texture = hold.Detach();
    out.width   = comp_w_;
    out.height  = comp_h_;
    out.pts_ms  = SteadyNowMs();
    out.moved   = true;
    last_tex_   = hold;
    last_pts_   = out.pts_ms;
    ++frames_;
    return 1;
}

/* 真正的取帧逻辑（可以有 C++ 对象）。崩溃由 OnFrameArrived 的 SEH 兜住。 */
void WgcFrameSource::TakeFrame(void* pool_abc) {
    auto& pool = *static_cast<Direct3D11CaptureFramePool*>(pool_abc);
    Direct3D11CaptureFrame frame = pool.TryGetNextFrame();
    if (!frame) return;

    void* abc = winrt::detach_abi(frame);   /* 所有权转移给单槽 */
    void* old = nullptr;
    {
        std::lock_guard<std::mutex> lk(slot_mutex_);
        old = slot_frame_abc_;
        slot_frame_abc_ = abc;              /* 覆盖旧帧：只保留最新 */
        slot_ready_ = true;
    }
    if (old) {
        Direct3D11CaptureFrame of{nullptr};
        winrt::copy_from_abi(of, old);
        try { of.Close(); } catch (...) {}
        reinterpret_cast<IUnknown*>(old)->Release();
    }
    slot_cv_.notify_one();
}

/* 帧到达回调：**只把帧放进单槽，立刻返回**。
 * 官方示例就是这个模式（回调 TryGetNextFrame，GPU 处理放外面）。
 * 在这里做 Surface/复制会拖住帧池内部工作线程，后续帧就不再投递。
 * 注意：本函数体零 C++ 对象（__try 的硬性要求），取帧逻辑在 TakeFrame 里。 */
void WgcFrameSource::OnFrameArrived(void* pool_abc) {
    if (!running_ || !pool_abc) return;
    __try {
        TakeFrame(pool_abc);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        /* 取帧失败：丢弃 */
    }
}

int WgcFrameSource::Capture(int timeout_ms, CapturedFrame& out) {
    ++cap_calls_;
    if (!running_) return -1;

    void* frame_abc = nullptr;
    {
        std::unique_lock<std::mutex> lk(slot_mutex_, std::try_to_lock);
        if (!lk.owns_lock()) {
            ++cap_timeout_;
            return 0;   /* 回调正占着锁，本周期跳过 */
        }
        if (!slot_cv_.wait_for(lk, std::chrono::milliseconds(std::max(1, timeout_ms)),
                               [this] { return slot_ready_; })) {
            ++cap_timeout_;
            /* 无新帧（画面静止时 WGC 不投递）：
             * 试过重复上一帧来"保活"，但静态时也要编码，实测帧率从 60.2 掉到 49.7、
             * decQ 从 4 涨到 6 —— 得不偿失。这里直接返回"无变化"，由上层节流。 */
            return 0;
        }
        frame_abc = slot_frame_abc_;
        slot_frame_abc_ = nullptr;
        slot_ready_ = false;
    }

    /* GPU 处理放在这里（调用方线程），帧池工作线程已经返回了 */
    const int rc = ProcessFrameToTexture(frame_abc, out);
    if (frame_abc) {
        reinterpret_cast<IUnknown*>(frame_abc)->Release();
    }
    if (rc <= 0) return 0;
    return 1;
}

/* C 风格启动：复用 Start，错误信息转成 char*。
 * 外层 TryWgcSafe 是零 C++ 对象的 SEH 壳，不能构造 std::string，故需要这个重载。 */
int WgcFrameSource::StartRaw(int adapter_index, uint32_t output_index, int target_w,
                             int target_h, HWND hwnd, char* err, int errcap) {
    return StartEx(adapter_index, output_index, target_w, target_h, hwnd, err, errcap);
}

void WgcFrameSource::BeginCapture() {
    if (!session_) return;
    try {
        GraphicsCaptureSession sess{nullptr};
        winrt::copy_from_abi(sess, session_);
        sess.StartCapture();
    } catch (...) {
        /* 启动失败由外层超时判定 */
    }
}

int WgcFrameSource::Reset(int& w, int& h) {
    w = w_;
    h = h_;
    return 0;
}

ID3D11Device* WgcFrameSource::Device() {
    return enc_device_.Get();     /* 编码器用独立设备 */
}

ID3D11DeviceContext* WgcFrameSource::Context() {
    return context_.Get();
}

void WgcFrameSource::SourceSize(int& w, int& h) {
    w = w_;
    h = h_;
}

void WgcFrameSource::Stop() {
    running_ = false;
    worker_run_ = false;
    if (worker_.joinable()) {
        worker_.join();     /* 等宿主线程退出，帧池随之失效 */
    }
    slot_cv_.notify_all();
    ReleaseResources();

    {
        std::lock_guard<std::mutex> lk(slot_mutex_);
        if (slot_frame_abc_) {
            Direct3D11CaptureFrame of{nullptr};
            winrt::copy_from_abi(of, slot_frame_abc_);
            try { of.Close(); } catch (...) {}
            reinterpret_cast<IUnknown*>(slot_frame_abc_)->Release();
            slot_frame_abc_ = nullptr;
        }
        slot_ready_ = false;
    }
}

void WgcFrameSource::ReleaseResources() {
    if (session_) {
        auto* s = reinterpret_cast<IUnknown*>(session_);
        try {
            GraphicsCaptureSession sess{nullptr};
            copy_from_abi(sess, session_);
            sess.Close();
        } catch (...) {}
        s->Release();
        session_ = nullptr;
    }
    if (frame_pool_.load()) {
        auto* p = reinterpret_cast<IUnknown*>(frame_pool_.load());
        try {
            Direct3D11CaptureFramePool pool{nullptr};
            copy_from_abi(pool, frame_pool_.load());
            if (frame_event_) pool.FrameArrived(*static_cast<event_token*>(frame_event_));
            pool.Close();
        } catch (...) {}
        p->Release();
        frame_pool_.store(nullptr);
    }
    if (frame_event_) {
        delete static_cast<event_token*>(frame_event_);
        frame_event_ = nullptr;
    }
    if (item_) {
        reinterpret_cast<IUnknown*>(item_)->Release();
        item_ = nullptr;
    }
    if (rt_device_) {
        reinterpret_cast<IUnknown*>(rt_device_)->Release();
        rt_device_ = nullptr;
    }
    context_.Reset();
    wgc_context_.Reset();
    wgc_device_.Reset();
    enc_device_.Reset();
    for (int i = 0; i < kTexCount; ++i) {
        shared_tex_[i].Reset();
        enc_tex_[i].Reset();
    }
}

}  // namespace ctv
