/*
 * GdiFrameSource.h — GDI BitBlt 兜底采集
 *
 * 使用场景：远程桌面 / 虚拟显示器 / duplication 被其他进程占用 / DXGI 不可用。
 * 限制：CPU 拷贝，帧率上限约 25fps，不支持独占全屏与安全桌面（设计文档 4.1 表格）。
 * 对外接口与 DXGI 路径完全一致：仍产出一张已 AddRef 的 ID3D11Texture2D。
 */
#ifndef CTV_GDI_FRAME_SOURCE_H
#define CTV_GDI_FRAME_SOURCE_H

#include <windows.h>

#include "NativeTypes.h"

#include <wrl/client.h>

#include <cstdint>
#include <string>

namespace ctv {

class GdiFrameSource final : public IFrameSource {
public:
    GdiFrameSource() = default;
    ~GdiFrameSource() override;

    GdiFrameSource(const GdiFrameSource&) = delete;
    GdiFrameSource& operator=(const GdiFrameSource&) = delete;

    int Start(int adapter_index, uint32_t output_index,
              int target_w, int target_h, std::string& err) override;

    int Capture(int timeout_ms, CapturedFrame& out) override;

    int Reset(int& w, int& h) override;

    ID3D11Device*        Device() override;
    ID3D11DeviceContext* Context() override;

    void SourceSize(int& w, int& h) override;

    void Stop() override;

private:
    bool SelectMonitor(uint32_t output_index, RECT& rect, std::string& err) const;
    bool EnsureBitmap(std::string& err);
    void ReleaseBitmap();

    Microsoft::WRL::ComPtr<ID3D11Device>        device_;
    Microsoft::WRL::ComPtr<ID3D11DeviceContext> context_;
    Microsoft::WRL::ComPtr<ID3D11Texture2D>     texture_;

    HDC     screen_dc_ = nullptr;
    HDC     mem_dc_    = nullptr;
    HBITMAP dib_       = nullptr;
    HGDIOBJ old_bmp_   = nullptr;
    void*   bits_      = nullptr;

    int  x_ = 0;
    int  y_ = 0;
    int  w_ = 0;
    int  h_ = 0;

    uint32_t output_index_ = 0;
    int64_t  last_frame_ms_ = 0;
    int64_t  last_err_log_ms_ = 0;
    bool     started_ = false;
};

}  // namespace ctv

#endif  // CTV_GDI_FRAME_SOURCE_H
