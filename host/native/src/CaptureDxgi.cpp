// CaptureDxgi.cpp — DXGI Desktop Duplication 采集（主路径，零 CPU 拷贝）
//
// 关键点：
//  * duplication 设备与输出同适配器（6.2 第 1 条），否则 DuplicateOutput 可能直接 E_ACCESSDENIED；
//  * LastPresentTime == 0 表示桌面无变化（仅指针移动/无 present），返回 0 让上层跳过编码；
//  * 任何路径都必须 ReleaseFrame，否则下一次 AcquireNextFrame 永久失败；
//  * pts_ms 只用 ctv::SteadyNowMs()。
#include "DxgiFrameSource.h"

#include "D3D11Context.h"

#include <dxgi1_2.h>

#include <utility>

namespace ctv {

namespace {

/* 保证 AcquireNextFrame 成功后一定会 ReleaseFrame（含异常/提前 return）。 */
class FrameGuard {
public:
    explicit FrameGuard(IDXGIOutputDuplication* dup) : dup_(dup) {}
    ~FrameGuard() {
        if (dup_) dup_->ReleaseFrame();
    }
    FrameGuard(const FrameGuard&) = delete;
    FrameGuard& operator=(const FrameGuard&) = delete;

private:
    IDXGIOutputDuplication* dup_ = nullptr;
};

}  // namespace

DxgiFrameSource::~DxgiFrameSource() {
    Stop();
}

int DxgiFrameSource::OpenDuplication(std::string& err) {
    dup_.Reset();
    if (!output_) {
        err = "内部状态错误：尚未绑定输出";
        return -1;
    }

    Microsoft::WRL::ComPtr<IDXGIOutput1> output1;
    HRESULT hr = output_->QueryInterface(IID_PPV_ARGS(output1.GetAddressOf()));
    if (FAILED(hr)) {
        err = "当前系统 DXGI 版本过低（需要 1.2+）：" + gpu::HResultToString(hr);
        return -1;
    }

    hr = output1->DuplicateOutput(device_.Get(), dup_.GetAddressOf());
    switch (hr) {
        case S_OK:
            break;
        case E_ACCESSDENIED:
        case DXGI_ERROR_ACCESS_DENIED:
            err = "该显示器已被其他进程独占（录屏/远程桌面/另一个 duplication），"
                  "DXGI 采集不可用，请改用 GDI 兜底";
            return -1;
        case DXGI_ERROR_UNSUPPORTED:
            err = "该输出不支持 Desktop Duplication（常见于远程桌面/虚拟显示器/部分虚拟显卡），"
                  "请改用 GDI 兜底";
            return -1;
        case DXGI_ERROR_NOT_CURRENTLY_AVAILABLE:
            err = "Desktop Duplication 当前不可用（会话限制或已达系统最大 duplication 数量）";
            return -1;
        default:
            if (FAILED(hr)) {
                err = "DuplicateOutput 失败：" + gpu::HResultToString(hr);
                return -1;
            }
            break;
    }

    DXGI_OUTDUPL_DESC dd{};
    dup_->GetDesc(&dd);
    surface_w_ = static_cast<int>(dd.ModeDesc.Width);
    surface_h_ = static_cast<int>(dd.ModeDesc.Height);
    if (surface_w_ <= 0 || surface_h_ <= 0) {
        /* 极少见：ModeDesc 为空时退化为输出桌面矩形 */
        if (output_) {
            DXGI_OUTPUT_DESC od{};
            if (SUCCEEDED(output_->GetDesc(&od))) {
                surface_w_ = static_cast<int>(od.DesktopCoordinates.right - od.DesktopCoordinates.left);
                surface_h_ = static_cast<int>(od.DesktopCoordinates.bottom - od.DesktopCoordinates.top);
            }
        }
    }
    if (dd.Rotation != DXGI_MODE_ROTATION_IDENTITY &&
        dd.Rotation != DXGI_MODE_ROTATION_UNSPECIFIED) {
        gpu::Log("警告：输出处于旋转模式（%d），采集表面按未旋转方向返回，"
                 "上层需自行处理方向", static_cast<int>(dd.Rotation));
    }
    return 0;
}

int DxgiFrameSource::Start(int adapter_index, uint32_t output_index,
                           int target_w, int target_h, std::string& err) {
    (void)target_w;   /* 目标分辨率由编码侧 GPU 缩放，采集侧只报源尺寸 */
    (void)target_h;
    err.clear();
    try {
        Stop();

        gpu::OutputInfo info{};
        if (!gpu::ResolveOutput(adapter_index, output_index, info, err)) return -1;

        std::string devErr;
        const HRESULT hr = gpu::CreateDevice(&info.adapter_luid, device_, devErr);
        if (FAILED(hr)) {
            err = devErr;
            Stop();
            return -1;
        }
        device_->GetImmediateContext(context_.GetAddressOf());
        if (!context_) {
            err = "GetImmediateContext 返回空";
            Stop();
            return -1;
        }

        /* 用设备自己的适配器反查输出，保证「设备 == 输出所在 GPU」 */
        Microsoft::WRL::ComPtr<IDXGIDevice> dxgiDevice;
        Microsoft::WRL::ComPtr<IDXGIAdapter> dxgiAdapter;
        if (FAILED(device_.As(&dxgiDevice)) ||
            FAILED(dxgiDevice->GetAdapter(dxgiAdapter.GetAddressOf())) ||
            FAILED(dxgiAdapter.As(&adapter_))) {
            err = "无法从 D3D11 设备反查 DXGI 适配器";
            Stop();
            return -1;
        }

        Microsoft::WRL::ComPtr<IDXGIOutput> output;
        const HRESULT ohr = adapter_->EnumOutputs(info.output_index, output.GetAddressOf());
        if (FAILED(ohr)) {
            err = "EnumOutputs 失败：" + gpu::HResultToString(ohr);
            Stop();
            return -1;
        }

        luid_         = info.adapter_luid;
        output_index_ = info.output_index;
        output_       = output;

        std::string dupErr;
        if (OpenDuplication(dupErr) != 0) {
            err = dupErr;
            Stop();
            return -1;
        }

        started_ = true;
        gpu::Log("DXGI 采集启动：adapter=%d (%s) output=%u %s %dx%d",
                 info.adapter_index, info.adapter_name.c_str(),
                 info.global_index, info.device_name.c_str(),
                 surface_w_, surface_h_);
        return 0;
    } catch (...) {
        err = "DXGI 采集初始化抛出异常";
        Stop();
        return -1;
    }
}

/* 指针合成用的两张纹理：CPU 可写的小块 + GPU 输出整屏。 */
bool DxgiFrameSource::EnsureCompositeTextures(int w, int h) {
    if (w <= 0 || h <= 0) return false;
    if (comp_w_ == w && comp_h_ == h && stage_tex_ && out_tex_) return true;

    stage_tex_.Reset();
    out_tex_.Reset();

    D3D11_TEXTURE2D_DESC d{};
    d.Width  = 128;                 /* 小块：多数指针 ≤64px */
    d.Height = 128;
    d.MipLevels = 1;
    d.ArraySize = 1;
    d.Format    = DXGI_FORMAT_B8G8R8A8_UNORM;
    d.SampleDesc.Count = 1;
    d.Usage          = D3D11_USAGE_STAGING;
    d.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
    d.BindFlags      = 0;
    if (FAILED(device_->CreateTexture2D(&d, nullptr, stage_tex_.GetAddressOf()))) {
        stage_tex_.Reset();
        return false;
    }

    d.Width  = static_cast<UINT>(w);
    d.Height = static_cast<UINT>(h);
    d.Usage          = D3D11_USAGE_DEFAULT;
    d.CPUAccessFlags = 0;
    d.BindFlags      = D3D11_BIND_SHADER_RESOURCE;
    if (FAILED(device_->CreateTexture2D(&d, nullptr, out_tex_.GetAddressOf()))) {
        stage_tex_.Reset();
        out_tex_.Reset();
        return false;
    }

    comp_w_ = w;
    comp_h_ = h;
    return true;
}

/* 把缓存的指针位图按 alpha 混合到小块里（base 以指针左上角为原点）。 */
void DxgiFrameSource::BlendPointer(uint8_t* base, int pitch, int w, int h) {
    if (!base || ptr_shape_.empty()) return;
    const bool isColor = (ptr_info_.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_COLOR);
    const bool isMono  = (ptr_info_.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME);
    if (!isColor && !isMono) return;

    const int pw = static_cast<int>(ptr_info_.Width);
    const int ph = static_cast<int>(ptr_info_.Height);
    if (pw <= 0 || ph <= 0) return;

    const int srcPitch = static_cast<int>(ptr_info_.Pitch);
    const int visibleH = isMono ? ph / 2 : ph;

    for (int y = 0; y < visibleH && y < h; ++y) {
        for (int x = 0; x < pw && x < w; ++x) {
            uint8_t* dst = base + static_cast<size_t>(y) * pitch + static_cast<size_t>(x) * 4;
            const uint8_t* src = ptr_shape_.data() + static_cast<size_t>(y) * srcPitch
                                 + static_cast<size_t>(x) * 4;
            if (isColor) {
                const int a = src[3];
                if (a == 0) continue;
                if (a == 255) { dst[0]=src[0]; dst[1]=src[1]; dst[2]=src[2]; dst[3]=255; }
                else {
                    dst[0] = static_cast<uint8_t>((src[0]*a + dst[0]*(255-a)) / 255);
                    dst[1] = static_cast<uint8_t>((src[1]*a + dst[1]*(255-a)) / 255);
                    dst[2] = static_cast<uint8_t>((src[2]*a + dst[2]*(255-a)) / 255);
                    dst[3] = 255;
                }
            } else {
                const int byteIdx = x >> 3;
                const int bitMask = 0x80 >> (x & 7);
                const uint8_t* andRow = ptr_shape_.data() + static_cast<size_t>(y) * srcPitch;
                const uint8_t* xorRow = ptr_shape_.data() + static_cast<size_t>(y + visibleH) * srcPitch;
                const bool andBit = (andRow[byteIdx] & bitMask) != 0;
                const bool xorBit = (xorRow[byteIdx] & bitMask) != 0;
                if (andBit && !xorBit) continue;
                const uint8_t v = (!andBit && xorBit) ? 0 : 255;
                dst[0]=v; dst[1]=v; dst[2]=v; dst[3]=255;
            }
        }
    }
}

int DxgiFrameSource::Capture(int timeout_ms, CapturedFrame& out) {
    out = CapturedFrame{};
    if (!started_ || !dup_) return -1;

    try {
        DXGI_OUTDUPL_FRAME_INFO info{};
        Microsoft::WRL::ComPtr<IDXGIResource> resource;

        const UINT timeout = timeout_ms < 0 ? 0u : static_cast<UINT>(timeout_ms);
        HRESULT hr = dup_->AcquireNextFrame(timeout, &info, resource.GetAddressOf());

        if (hr == DXGI_ERROR_WAIT_TIMEOUT) {
            return 0;   /* 正常超时，不是错误，不要刷日志 */
        }
        if (hr == DXGI_ERROR_ACCESS_LOST || hr == DXGI_ERROR_INVALID_CALL ||
            hr == DXGI_ERROR_SESSION_DISCONNECTED) {
            /* 安全桌面切换 / 分辨率变更 / DPI 变更：交给上层 Reset */
            gpu::Log("DXGI 采集失效（%s），需要 Reset", gpu::HResultToString(hr).c_str());
            dup_.Reset();
            return -1;
        }
        if (FAILED(hr)) {
            gpu::Log("AcquireNextFrame 失败：%s", gpu::HResultToString(hr).c_str());
            dup_.Reset();
            return -1;
        }

        /* 从这里开始必须 ReleaseFrame，无论成功失败 */
        FrameGuard guard(dup_.Get());

        /* 指针位置/可见性变化也算"有变化"：否则拖鼠标时完全不出帧，
         * 电视上画面是静止的。 */
        const POINT ptrPos = info.PointerPosition.Position;
        const bool  ptrVisible = info.PointerPosition.Visible != 0;
        const bool  ptrChanged =
            ptrVisible != last_ptr_visible_ ||
            (ptrVisible && (ptrPos.x != last_ptr_.x || ptrPos.y != last_ptr_.y));

        if (info.LastPresentTime.QuadPart == 0 && !ptrChanged) {
            return 0;
        }

        /* 指针形状可能变化（切换光标样式） */
        if (ptrVisible && info.PointerShapeBufferSize > 0) {
            if (ptr_shape_.size() < info.PointerShapeBufferSize) {
                ptr_shape_.resize(info.PointerShapeBufferSize);
            }
            UINT need = 0;
            DXGI_OUTDUPL_POINTER_SHAPE_INFO si{};
            if (SUCCEEDED(dup_->GetFramePointerShape(info.PointerShapeBufferSize,
                                                     ptr_shape_.data(), &need, &si))) {
                ptr_info_ = si;
                ptr_shape_valid_ = true;
            } else {
                ptr_shape_valid_ = false;
            }
        }
        last_ptr_ = ptrPos;
        last_ptr_visible_ = ptrVisible;
        if (!resource) {
            return 0;
        }

        Microsoft::WRL::ComPtr<ID3D11Texture2D> texture;
        hr = resource.As(&texture);
        if (FAILED(hr) || !texture) {
            gpu::Log("IDXGIResource -> ID3D11Texture2D 转换失败：%s",
                     gpu::HResultToString(hr).c_str());
            return -1;
        }

        D3D11_TEXTURE2D_DESC desc{};
        texture->GetDesc(&desc);

        /* 有指针就合成到 out_tex_（整屏复制一次 + 只改指针小块） */
        if (ptrVisible && ptr_shape_valid_) {
            const UINT W = desc.Width, H = desc.Height;
            int px = ptrPos.x, py = ptrPos.y;
            int pw = static_cast<int>(ptr_info_.Width);
            int ph = static_cast<int>(ptr_info_.Height);
            if (ptr_info_.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME) ph /= 2;

            if (pw > 0 && ph > 0 && px < static_cast<int>(W) && py < static_cast<int>(H)
                && EnsureCompositeTextures(static_cast<int>(W), static_cast<int>(H))) {
                if (px < 0) px = 0;
                if (py < 0) py = 0;
                const UINT cw = static_cast<UINT>(std::min(pw, static_cast<int>(W) - px));
                const UINT ch = static_cast<UINT>(std::min(ph, static_cast<int>(H) - py));

                context_->CopyResource(out_tex_.Get(), texture.Get());

                D3D11_BOX box{};
                box.left = static_cast<UINT>(px);
                box.top  = static_cast<UINT>(py);
                box.right = box.left + cw;
                box.bottom = box.top + ch;
                box.back = 1;
                context_->CopySubresourceRegion(stage_tex_.Get(), 0, 0, 0, 0,
                                                out_tex_.Get(), 0, &box);

                D3D11_MAPPED_SUBRESOURCE map{};
                if (SUCCEEDED(context_->Map(stage_tex_.Get(), 0, D3D11_MAP_READ_WRITE, 0, &map))) {
                    BlendPointer(static_cast<uint8_t*>(map.pData), static_cast<int>(map.RowPitch),
                                 static_cast<int>(cw), static_cast<int>(ch));
                    context_->Unmap(stage_tex_.Get(), 0);
                    context_->CopySubresourceRegion(out_tex_.Get(), 0, box.left, box.top, 0,
                                                    stage_tex_.Get(), 0, nullptr);
                }

                out_tex_->AddRef();
                out.texture = out_tex_.Get();
                out.width   = static_cast<int>(W);
                out.height  = static_cast<int>(H);
                out.pts_ms  = SteadyNowMs();
                out.moved   = true;
                surface_w_  = out.width;
                surface_h_  = out.height;
                ++frames_;
                return 1;
            }
        }

        /* Detach 把已 AddRef 的引用交给调用方，配对 Release 由调用方负责 */
        out.texture = texture.Detach();
        out.width   = static_cast<int>(desc.Width);
        out.height  = static_cast<int>(desc.Height);
        out.pts_ms  = SteadyNowMs();
        out.moved   = true;

        if (out.width > 0 && out.height > 0) {
            surface_w_ = out.width;
            surface_h_ = out.height;
        }
        ++frames_;
        return 1;
    } catch (...) {
        return -1;
    }
}

int DxgiFrameSource::Reset(int& w, int& h) {
    w = 0;
    h = 0;
    if (!started_) return -1;

    try {
        /* 第一步：仅重建 output + duplication（最常见路径：分辨率变更、返回桌面） */
        if (adapter_) {
            Microsoft::WRL::ComPtr<IDXGIOutput> output;
            if (SUCCEEDED(adapter_->EnumOutputs(output_index_, output.GetAddressOf()))) {
                output_ = output;
                std::string err;
                if (OpenDuplication(err) == 0) {
                    w = surface_w_;
                    h = surface_h_;
                    gpu::Log("DXGI 采集已重建：%dx%d", w, h);
                    return 0;
                }
                gpu::Log("重建 duplication 失败：%s", err.c_str());
            }
        }

        /* 第二步：设备也可能被重置/移除，连设备一起重建 */
        std::string devErr;
        if (FAILED(gpu::CreateDevice(&luid_, device_, devErr))) {
            gpu::Log("Reset 重建 D3D11 设备失败：%s", devErr.c_str());
            return -1;
        }
        context_.Reset();
        device_->GetImmediateContext(context_.GetAddressOf());

        Microsoft::WRL::ComPtr<IDXGIDevice> dxgiDevice;
        Microsoft::WRL::ComPtr<IDXGIAdapter> dxgiAdapter;
        adapter_.Reset();
        if (FAILED(device_.As(&dxgiDevice)) ||
            FAILED(dxgiDevice->GetAdapter(dxgiAdapter.GetAddressOf())) ||
            FAILED(dxgiAdapter.As(&adapter_))) {
            gpu::Log("Reset 无法反查适配器");
            return -1;
        }

        Microsoft::WRL::ComPtr<IDXGIOutput> output;
        if (FAILED(adapter_->EnumOutputs(output_index_, output.GetAddressOf()))) {
            gpu::Log("Reset 找不到原输出 output=%u", output_index_);
            return -1;
        }
        output_ = output;

        std::string err;
        if (OpenDuplication(err) != 0) {
            gpu::Log("Reset 重建 duplication 最终失败：%s", err.c_str());
            return -1;
        }

        w = surface_w_;
        h = surface_h_;
        gpu::Log("DXGI 采集已整体重建：%dx%d", w, h);
        return 0;
    } catch (...) {
        gpu::Log("Reset 抛出异常");
        return -1;
    }
}

ID3D11Device* DxgiFrameSource::Device() {
    return device_.Get();
}

ID3D11DeviceContext* DxgiFrameSource::Context() {
    return context_.Get();
}

void DxgiFrameSource::SourceSize(int& w, int& h) {
    w = surface_w_;
    h = surface_h_;
}

void DxgiFrameSource::Stop() {
    try {
        dup_.Reset();
        output_.Reset();
        adapter_.Reset();
        context_.Reset();
        device_.Reset();
        started_    = false;
        surface_w_  = 0;
        surface_h_  = 0;
        output_index_ = 0;
        luid_ = LUID{};
    } catch (...) {
        /* Stop 不允许抛出 */
    }
}

}  // namespace ctv
