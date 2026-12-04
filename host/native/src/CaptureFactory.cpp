// CaptureFactory.cpp — 采集实现工厂（DXGI 主路径 / GDI 兜底）
//
// 返回 nullptr 表示该实现不可用（本机无 DXGI 或 D3D11 运行时）。
// 调用方负责 delete。
#include "NativeTypes.h"

#include "D3D11Context.h"
#include "DxgiFrameSource.h"
#include "GdiFrameSource.h"
#include "WgcFrameSource.h"

#include <string>

namespace ctv {

IFrameSource* CreateWgcSource() {
    try {
        /* WGC 走合成器层面：指针原生输出、全屏独占可采、无需整屏复制。
         * 系统版本不够（<1803）或被组策略禁用时返回 nullptr，由调用方降级。 */
        if (!WgcSupported()) return nullptr;
        return new WgcFrameSource();
    } catch (...) {
        return nullptr;
    }
}

IFrameSource* CreateDxgiSource() {
    try {
        /* DXGI 工厂都建不出来（系统过旧/被禁用）时视为不可用 */
        if (!gpu::CreateFactory1()) return nullptr;
        return new DxgiFrameSource();
    } catch (...) {
        return nullptr;
    }
}

IFrameSource* CreateGdiSource() {
    try {
        /* GDI 路径也要一个最小 D3D11 设备，先探测运行时是否可用 */
        Microsoft::WRL::ComPtr<ID3D11Device> probe;
        std::string err;
        if (FAILED(gpu::CreateDevice(nullptr, probe, err))) {
            gpu::Log("GDI 兜底不可用：%s", err.c_str());
            return nullptr;
        }
        return new GdiFrameSource();
    } catch (...) {
        return nullptr;
    }
}

}  // namespace ctv
