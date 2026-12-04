// GdiFallback.cpp — GDI BitBlt 兜底采集（远程桌面 / 虚拟显示器 / duplication 被占用）
#include "GdiFrameSource.h"

#include "D3D11Context.h"

#include <algorithm>
#include <cstring>
#include <vector>

namespace ctv {

namespace {

/* GDI 走 CPU 拷贝，限速到 25fps，避免把采集线程跑满反而抬高延迟 */
constexpr int64_t kMinFrameIntervalMs = 40;

struct MonitorList {
    std::vector<RECT> rects;
};

BOOL CALLBACK MonitorEnumProc(HMONITOR /*mon*/, HDC /*dc*/, LPRECT rect, LPARAM lp) {
    auto* list = reinterpret_cast<MonitorList*>(lp);
    if (rect) list->rects.push_back(*rect);
    return TRUE;
}

bool IsPrimary(const RECT& r) {
    POINT origin{0, 0};
    return ::PtInRect(&r, origin) != FALSE;
}

/* 主显示器固定排第一，其余按 (left, top) 排序，保证 output_index 稳定 */
std::vector<RECT> EnumerateMonitorRects() {
    MonitorList list;
    ::EnumDisplayMonitors(nullptr, nullptr, MonitorEnumProc,
                          reinterpret_cast<LPARAM>(&list));
    std::stable_sort(list.rects.begin(), list.rects.end(),
                     [](const RECT& a, const RECT& b) {
                         const bool pa = IsPrimary(a);
                         const bool pb = IsPrimary(b);
                         if (pa != pb) return pa;   /* 主显示器优先 */
                         if (a.left != b.left) return a.left < b.left;
                         return a.top < b.top;
                     });
    return list.rects;
}

}  // namespace

GdiFrameSource::~GdiFrameSource() {
    Stop();
}

bool GdiFrameSource::SelectMonitor(uint32_t output_index, RECT& rect, std::string& err) const {
    const std::vector<RECT> rects = EnumerateMonitorRects();
    if (rects.empty()) {
        err = "GDI 兜底：EnumDisplayMonitors 未发现任何显示器";
        return false;
    }
    if (output_index >= rects.size()) {
        err = "GDI 兜底：output_index=" + std::to_string(output_index) +
              " 超出显示器数量 " + std::to_string(rects.size());
        return false;
    }
    rect = rects[output_index];
    if (rect.right <= rect.left || rect.bottom <= rect.top) {
        err = "GDI 兜底：显示器矩形非法";
        return false;
    }
    return true;
}

int GdiFrameSource::Start(int adapter_index, uint32_t output_index,
                          int target_w, int target_h, std::string& err) {
    (void)adapter_index;   /* GDI 用默认硬件适配器即可，缩放由编码侧在 GPU 上做 */
    (void)target_w;
    (void)target_h;
    err.clear();
    try {
        Stop();

        RECT rect{};
        if (!SelectMonitor(output_index, rect, err)) return -1;

        /* 仍需一个最小 D3D11 设备，供上层做 BGRA→NV12 与 GPU 缩放 */
        std::string devErr;
        if (FAILED(gpu::CreateDevice(nullptr, device_, devErr))) {
            err = "GDI 兜底：" + devErr;
            return -1;
        }
        device_->GetImmediateContext(context_.GetAddressOf());
        if (!context_) {
            err = "GDI 兜底：GetImmediateContext 返回空";
            Stop();
            return -1;
        }

        x_ = static_cast<int>(rect.left);
        y_ = static_cast<int>(rect.top);
        w_ = static_cast<int>(rect.right - rect.left);
        h_ = static_cast<int>(rect.bottom - rect.top);
        output_index_ = output_index;

        screen_dc_ = ::GetDC(nullptr);
        if (!screen_dc_) {
            err = "GDI 兜底：GetDC(nullptr) 失败";
            Stop();
            return -1;
        }
        mem_dc_ = ::CreateCompatibleDC(screen_dc_);
        if (!mem_dc_) {
            err = "GDI 兜底：CreateCompatibleDC 失败";
            Stop();
            return -1;
        }

        if (!EnsureBitmap(err)) {
            Stop();
            return -1;
        }

        last_frame_ms_ = 0;
        started_ = true;
        gpu::Log("GDI 兜底采集启动：output=%u rect=(%d,%d %dx%d)，性能受限（≤25fps），"
                 "建议排查 DXGI 不可用的原因", output_index, x_, y_, w_, h_);
        return 0;
    } catch (...) {
        err = "GDI 兜底初始化抛出异常";
        Stop();
        return -1;
    }
}

bool GdiFrameSource::EnsureBitmap(std::string& err) {
    if (w_ <= 0 || h_ <= 0) {
        err = "GDI 兜底：非法尺寸";
        return false;
    }
    if (texture_ && bits_ && w_ > 0 && h_ > 0) {
        D3D11_TEXTURE2D_DESC desc{};
        texture_->GetDesc(&desc);
        if (static_cast<int>(desc.Width) == w_ && static_cast<int>(desc.Height) == h_) {
            return true;
        }
    }
    ReleaseBitmap();

    /* 1) 动态纹理：上层拿到的是 ID3D11Texture2D，接口与 DXGI 路径一致 */
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width            = static_cast<UINT>(w_);
    desc.Height           = static_cast<UINT>(h_);
    desc.MipLevels        = 1;
    desc.ArraySize        = 1;
    desc.Format           = DXGI_FORMAT_B8G8R8A8_UNORM;
    desc.SampleDesc.Count = 1;
    desc.Usage            = D3D11_USAGE_DYNAMIC;
    desc.BindFlags        = D3D11_BIND_SHADER_RESOURCE;
    desc.CPUAccessFlags   = D3D11_CPU_ACCESS_WRITE;

    HRESULT hr = device_->CreateTexture2D(&desc, nullptr, texture_.GetAddressOf());
    if (FAILED(hr)) {
        err = "GDI 兜底：CreateTexture2D 失败 " + gpu::HResultToString(hr);
        return false;
    }

    /* 2) 32bpp 自顶向下 DIB，BitBlt 直接写进这块内存 */
    BITMAPINFO bmi{};
    bmi.bmiHeader.biSize        = sizeof(BITMAPINFOHEADER);
    bmi.bmiHeader.biWidth       = w_;
    bmi.bmiHeader.biHeight      = -h_;   /* 负值 = top-down */
    bmi.bmiHeader.biPlanes      = 1;
    bmi.bmiHeader.biBitCount    = 32;
    bmi.bmiHeader.biCompression = BI_RGB;

    void* bits = nullptr;
    dib_ = ::CreateDIBSection(mem_dc_, &bmi, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (!dib_ || !bits) {
        err = "GDI 兜底：CreateDIBSection 失败";
        ReleaseBitmap();
        return false;
    }
    bits_ = bits;
    old_bmp_ = ::SelectObject(mem_dc_, dib_);
    return true;
}

void GdiFrameSource::ReleaseBitmap() {
    if (mem_dc_ && old_bmp_) {
        ::SelectObject(mem_dc_, old_bmp_);
        old_bmp_ = nullptr;
    }
    if (dib_) {
        ::DeleteObject(dib_);
        dib_ = nullptr;
    }
    bits_ = nullptr;
    texture_.Reset();
}

int GdiFrameSource::Capture(int timeout_ms, CapturedFrame& out) {
    out = CapturedFrame{};
    if (!started_ || !mem_dc_ || !texture_ || !bits_) return -1;

    try {
        const int64_t now = SteadyNowMs();
        const int64_t elapsed = now - last_frame_ms_;
        if (elapsed < kMinFrameIntervalMs) {
            const int64_t wait = kMinFrameIntervalMs - elapsed;
            if (timeout_ms == 0) return 0;   /* 非阻塞轮询：本周期还没到帧 */
            int64_t sleep_ms = wait;
            if (timeout_ms > 0 && sleep_ms > timeout_ms) sleep_ms = timeout_ms;
            if (sleep_ms > 0) ::Sleep(static_cast<DWORD>(sleep_ms));
        }

        if (!::BitBlt(mem_dc_, 0, 0, w_, h_, screen_dc_, x_, y_,
                      SRCCOPY | CAPTUREBLT)) {
            const DWORD gle = ::GetLastError();
            const int64_t t = SteadyNowMs();
            if (t - last_err_log_ms_ > 5000) {
                last_err_log_ms_ = t;
                gpu::Log("GDI BitBlt 失败（GetLastError=%lu），可能处于安全桌面/全屏独占",
                         static_cast<unsigned long>(gle));
            }
            return -1;
        }

        D3D11_MAPPED_SUBRESOURCE mapped{};
        HRESULT hr = context_->Map(texture_.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped);
        if (FAILED(hr)) {
            gpu::Log("GDI 兜底：纹理 Map 失败 %s", gpu::HResultToString(hr).c_str());
            return -1;
        }

        const auto* src = static_cast<const uint8_t*>(bits_);
        const size_t row_bytes = static_cast<size_t>(w_) * 4u;
        auto* dst = static_cast<uint8_t*>(mapped.pData);
        for (int row = 0; row < h_; ++row) {
            std::memcpy(dst + static_cast<size_t>(row) * mapped.RowPitch,
                        src + static_cast<size_t>(row) * row_bytes, row_bytes);
        }
        context_->Unmap(texture_.Get(), 0);

        out.texture = texture_.Get();
        out.texture->AddRef();   /* 交接契约：交给调用方时已 AddRef */
        out.width   = w_;
        out.height  = h_;
        out.pts_ms  = SteadyNowMs();
        out.moved   = true;      /* GDI 无法廉价判重，一律视为有变化 */
        last_frame_ms_ = out.pts_ms;
        return 1;
    } catch (...) {
        return -1;
    }
}

int GdiFrameSource::Reset(int& w, int& h) {
    w = 0;
    h = 0;
    if (!started_) return -1;

    try {
        RECT rect{};
        std::string err;
        if (!SelectMonitor(output_index_, rect, err)) {
            gpu::Log("GDI 兜底 Reset 失败：%s", err.c_str());
            return -1;
        }

        const int nx = static_cast<int>(rect.left);
        const int ny = static_cast<int>(rect.top);
        const int nw = static_cast<int>(rect.right - rect.left);
        const int nh = static_cast<int>(rect.bottom - rect.top);
        if (nw <= 0 || nh <= 0) return -1;

        x_ = nx;
        y_ = ny;
        w_ = nw;
        h_ = nh;

        if (!EnsureBitmap(err)) {
            gpu::Log("GDI 兜底 Reset 重建位图失败：%s", err.c_str());
            return -1;
        }

        w = w_;
        h = h_;
        last_frame_ms_ = 0;
        gpu::Log("GDI 兜底采集已重建：%dx%d", w, h);
        return 0;
    } catch (...) {
        return -1;
    }
}

ID3D11Device* GdiFrameSource::Device() {
    return device_.Get();
}

ID3D11DeviceContext* GdiFrameSource::Context() {
    return context_.Get();
}

void GdiFrameSource::SourceSize(int& w, int& h) {
    w = w_;
    h = h_;
}

void GdiFrameSource::Stop() {
    try {
        ReleaseBitmap();
        if (mem_dc_) {
            ::DeleteDC(mem_dc_);
            mem_dc_ = nullptr;
        }
        if (screen_dc_) {
            ::ReleaseDC(nullptr, screen_dc_);
            screen_dc_ = nullptr;
        }
        texture_.Reset();
        context_.Reset();
        device_.Reset();
        started_ = false;
        w_ = 0;
        h_ = 0;
        x_ = 0;
        y_ = 0;
        last_frame_ms_ = 0;
    } catch (...) {
        /* Stop 不允许抛出 */
    }
}

}  // namespace ctv
