// D3D11Context.cpp — 适配器/输出枚举 + D3D11 设备创建（实现见头文件注释）
#include "D3D11Context.h"

#include <windows.h>

#include <algorithm>
#include <cstdarg>
#include <cstdio>
#include <utility>

namespace ctv::gpu {

namespace {

std::string Narrow(const wchar_t* s) {
    if (!s || !*s) return {};
    const int need = ::WideCharToMultiByte(CP_UTF8, 0, s, -1, nullptr, 0, nullptr, nullptr);
    if (need <= 1) return {};
    std::string out(static_cast<size_t>(need - 1), '\0');
    ::WideCharToMultiByte(CP_UTF8, 0, s, -1, out.data(), need, nullptr, nullptr);
    return out;
}

bool IsRotated90(DXGI_MODE_ROTATION r) {
    return r == DXGI_MODE_ROTATION_ROTATE90 || r == DXGI_MODE_ROTATION_ROTATE270;
}

void FillOutputInfo(const DXGI_ADAPTER_DESC1& adesc,
                    UINT adapter_index, UINT output_index, UINT global_index,
                    IDXGIOutput* output, OutputInfo& info) {
    DXGI_OUTPUT_DESC od{};
    if (FAILED(output->GetDesc(&od))) return;

    info = OutputInfo{};
    info.adapter_index = static_cast<int>(adapter_index);
    info.output_index  = output_index;
    info.global_index  = global_index;
    info.desktop_rect  = od.DesktopCoordinates;
    info.attached      = od.AttachedToDesktop != FALSE;
    info.rotation      = od.Rotation;
    info.device_name   = Narrow(od.DeviceName);
    info.adapter_name  = Narrow(adesc.Description);
    info.adapter_luid  = adesc.AdapterLuid;
    info.is_software   = (adesc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0;

    int w = static_cast<int>(od.DesktopCoordinates.right - od.DesktopCoordinates.left);
    int h = static_cast<int>(od.DesktopCoordinates.bottom - od.DesktopCoordinates.top);
    if (w < 0) w = 0;
    if (h < 0) h = 0;
    /* 桌面矩形是「旋转后」的显示尺寸；真实表面尺寸由 duplication 描述再校正。 */
    if (IsRotated90(od.Rotation)) std::swap(w, h);
    info.width  = w;
    info.height = h;
}

}  // namespace

ComPtr<IDXGIFactory1> CreateFactory1() {
    ComPtr<IDXGIFactory1> factory;
    const HRESULT hr = ::CreateDXGIFactory1(IID_PPV_ARGS(factory.GetAddressOf()));
    if (FAILED(hr)) {
        Log("DXGI: CreateDXGIFactory1 失败 %s", HResultToString(hr).c_str());
        return nullptr;
    }
    return factory;
}

bool EnumerateOutputs(std::vector<OutputInfo>& outs, std::string& err) {
    outs.clear();
    ComPtr<IDXGIFactory1> factory = CreateFactory1();
    if (!factory) {
        err = "DXGI 不可用：CreateDXGIFactory1 失败";
        return false;
    }

    UINT global = 0;
    for (UINT ai = 0;; ++ai) {
        ComPtr<IDXGIAdapter1> adapter;
        HRESULT hr = factory->EnumAdapters1(ai, adapter.GetAddressOf());
        if (hr == DXGI_ERROR_NOT_FOUND) break;
        if (FAILED(hr)) {
            err = "EnumAdapters1 失败：" + HResultToString(hr);
            return false;
        }

        DXGI_ADAPTER_DESC1 adesc{};
        if (FAILED(adapter->GetDesc1(&adesc))) continue;

        for (UINT oi = 0;; ++oi) {
            ComPtr<IDXGIOutput> output;
            hr = adapter->EnumOutputs(oi, output.GetAddressOf());
            if (hr == DXGI_ERROR_NOT_FOUND) break;
            if (FAILED(hr)) break;

            OutputInfo info{};
            FillOutputInfo(adesc, ai, oi, global, output.Get(), info);
            if (!info.attached) continue;   /* 未连接的输出无法做 duplication，不计入全局序号 */
            outs.push_back(info);
            ++global;
        }
    }

    if (outs.empty()) {
        err = "未发现任何已连接的显示输出（可能是无头/远程桌面会话）";
        return false;
    }
    return true;
}

bool ResolveOutput(int adapter_index, uint32_t output_index,
                   OutputInfo& out, std::string& err) {
    std::vector<OutputInfo> outs;
    if (!EnumerateOutputs(outs, err)) return false;

    for (const auto& o : outs) {
        if (adapter_index >= 0) {
            if (o.adapter_index == adapter_index && o.output_index == output_index) {
                out = o;
                return true;
            }
        } else if (o.global_index == output_index) {
            out = o;
            return true;
        }
    }

    if (adapter_index >= 0) {
        err = "指定的输出不存在：adapter=" + std::to_string(adapter_index) +
              " output=" + std::to_string(output_index) +
              "（该适配器仅有部分输出，或显示器未连接）";
    } else {
        err = "指定的输出序号不存在：output=" + std::to_string(output_index);
    }
    return false;
}

bool FindPrimaryOutput(OutputInfo& out, std::string& err) {
    std::vector<OutputInfo> outs;
    if (!EnumerateOutputs(outs, err)) return false;

    const POINT origin{0, 0};
    for (const auto& o : outs) {
        RECT r = o.desktop_rect;
        if (::PtInRect(&r, origin)) {
            out = o;
            return true;
        }
    }
    out = outs.front();
    return true;
}

bool QueryOutputAdapter(uint32_t output_index, int& adapter_index, LUID& luid,
                        std::string& err) {
    OutputInfo info{};
    if (!ResolveOutput(-1, output_index, info, err)) return false;
    adapter_index = info.adapter_index;
    luid          = info.adapter_luid;
    return true;
}

ComPtr<IDXGIAdapter1> FindAdapter(const LUID& luid) {
    ComPtr<IDXGIFactory1> factory = CreateFactory1();
    if (!factory) return nullptr;

    for (UINT ai = 0;; ++ai) {
        ComPtr<IDXGIAdapter1> adapter;
        const HRESULT hr = factory->EnumAdapters1(ai, adapter.GetAddressOf());
        if (hr == DXGI_ERROR_NOT_FOUND || FAILED(hr)) break;

        DXGI_ADAPTER_DESC1 desc{};
        if (FAILED(adapter->GetDesc1(&desc))) continue;
        if (desc.AdapterLuid.HighPart == luid.HighPart &&
            desc.AdapterLuid.LowPart == luid.LowPart) {
            return adapter;
        }
    }
    return nullptr;
}

HRESULT CreateDevice(const LUID* luid, ComPtr<ID3D11Device>& device, std::string& err) {
    device.Reset();

    ComPtr<IDXGIAdapter1> adapter;
    if (luid) {
        adapter = FindAdapter(*luid);
        if (!adapter) {
            err = "找不到 LUID 对应的 DXGI 适配器（显卡已移除？）";
            return E_FAIL;
        }
    }

    static const D3D_FEATURE_LEVEL kLevels[] = {
        D3D_FEATURE_LEVEL_11_1,
        D3D_FEATURE_LEVEL_11_0,
        D3D_FEATURE_LEVEL_10_1,
        D3D_FEATURE_LEVEL_10_0,
    };
    constexpr UINT kLevelCount = static_cast<UINT>(sizeof(kLevels) / sizeof(kLevels[0]));

    /* BGRA_SUPPORT 是 Desktop Duplication 的硬性要求；
     * VIDEO_SUPPORT 便于后续 VideoProcessor / 硬编码器互操作，建不出来再降级。 */
    static const UINT kFlagSets[] = {
        D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
        D3D11_CREATE_DEVICE_BGRA_SUPPORT,
    };

    const D3D_DRIVER_TYPE driver = adapter ? D3D_DRIVER_TYPE_UNKNOWN : D3D_DRIVER_TYPE_HARDWARE;

    HRESULT last = E_FAIL;
    for (UINT flags : kFlagSets) {
        /* 11_1 在未装 D3D11.1 运行时的机器上会返回 E_INVALIDARG，此时从头降一级重试 */
        for (UINT first = 0; first < 2; ++first) {
            last = ::D3D11CreateDevice(
                adapter.Get(), driver, nullptr, flags,
                kLevels + first, kLevelCount - first,
                D3D11_SDK_VERSION, device.GetAddressOf(), nullptr, nullptr);
            if (SUCCEEDED(last)) return S_OK;
            if (last != E_INVALIDARG) break;   /* 真正的失败，换 flag 集合重试 */
        }
    }

    err = "D3D11CreateDevice 失败：" + HResultToString(last);
    return last;
}

std::string HResultToString(HRESULT hr) {
    char buf[96];
    const char* name = nullptr;
    switch (hr) {
        case S_OK:                            name = "S_OK"; break;
        case E_FAIL:                          name = "E_FAIL"; break;
        case E_INVALIDARG:                    name = "E_INVALIDARG"; break;
        case E_ACCESSDENIED:                  name = "E_ACCESSDENIED"; break;
        case E_OUTOFMEMORY:                   name = "E_OUTOFMEMORY"; break;
        case DXGI_ERROR_UNSUPPORTED:          name = "DXGI_ERROR_UNSUPPORTED"; break;
        case DXGI_ERROR_DEVICE_REMOVED:       name = "DXGI_ERROR_DEVICE_REMOVED"; break;
        case DXGI_ERROR_DEVICE_RESET:         name = "DXGI_ERROR_DEVICE_RESET"; break;
        case DXGI_ERROR_ACCESS_LOST:          name = "DXGI_ERROR_ACCESS_LOST"; break;
        case DXGI_ERROR_ACCESS_DENIED:        name = "DXGI_ERROR_ACCESS_DENIED"; break;
        case DXGI_ERROR_INVALID_CALL:         name = "DXGI_ERROR_INVALID_CALL"; break;
        case DXGI_ERROR_WAIT_TIMEOUT:         name = "DXGI_ERROR_WAIT_TIMEOUT"; break;
        case DXGI_ERROR_NOT_CURRENTLY_AVAILABLE:
            name = "DXGI_ERROR_NOT_CURRENTLY_AVAILABLE"; break;
        case DXGI_ERROR_SESSION_DISCONNECTED:
            name = "DXGI_ERROR_SESSION_DISCONNECTED"; break;
        default: break;
    }
    if (name) {
        std::snprintf(buf, sizeof(buf), "%s (0x%08lX)", name,
                      static_cast<unsigned long>(hr));
    } else {
        std::snprintf(buf, sizeof(buf), "HRESULT 0x%08lX", static_cast<unsigned long>(hr));
    }
    return std::string(buf);
}

std::timed_mutex& ImmediateContextMutex() {
    static std::timed_mutex m;
    return m;
}

void Log(const char* fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);

    std::string line = "[ctv-capture] ";
    line += buf;
    line += '\n';
    ::OutputDebugStringA(line.c_str());

    /* 可选落盘：排查捕获类问题时要看帧尺寸/格式，OutputDebugString 需要 DebugView，
     * 在无人值守场景下不方便。设了 CTV_CAPTURE_LOG 就同时追加到文件。 */
    char pathBuf[512]{};
    DWORD n = ::GetEnvironmentVariableA("CTV_CAPTURE_LOG", pathBuf, sizeof(pathBuf));
    if (n > 0 && n < sizeof(pathBuf)) {
        FILE* f = nullptr;
        if (fopen_s(&f, pathBuf, "a") == 0 && f) {
            fputs(line.c_str(), f);
            fclose(f);
        }
    }
}

}  // namespace ctv::gpu
