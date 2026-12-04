/*
 * DxgiFrameSource.h — DXGI Desktop Duplication 采集实现（主路径）
 *
 * 契约（见 NativeTypes.h / 设计文档 4.1、6.2）：
 *  - Capture 返回的纹理已 AddRef，接收方负责 Release；
 *  - pts_ms 一律取 ctv::SteadyNowMs()；
 *  - 一个实例只允许一个线程使用。
 */
#ifndef CTV_DXGI_FRAME_SOURCE_H
#define CTV_DXGI_FRAME_SOURCE_H

#include "NativeTypes.h"

#include <dxgi1_6.h>
#include <wrl/client.h>

#include <cstdint>
#include <string>

namespace ctv {

class DxgiFrameSource final : public IFrameSource {
public:
    DxgiFrameSource() = default;
    ~DxgiFrameSource() override;

    DxgiFrameSource(const DxgiFrameSource&) = delete;
    DxgiFrameSource& operator=(const DxgiFrameSource&) = delete;

    int Start(int adapter_index, uint32_t output_index,
              int target_w, int target_h, std::string& err) override;

    int Capture(int timeout_ms, CapturedFrame& out) override;

    int Reset(int& w, int& h) override;

    ID3D11Device*        Device() override;
    ID3D11DeviceContext* Context() override;

    void SourceSize(int& w, int& h) override;

    void Stop() override;

    /* 当前输出所在适配器的 LUID（供上层挑选同 GPU 的编码器，见 6.2 第 1 条）。 */
    LUID AdapterLuid() const { return luid_; }

private:
    /* 在已选定的 output_ 上建立 duplication，并刷新 surface_w_/surface_h_。 */
    int OpenDuplication(std::string& err);

    Microsoft::WRL::ComPtr<ID3D11Device>           device_;
    Microsoft::WRL::ComPtr<ID3D11DeviceContext>    context_;
    Microsoft::WRL::ComPtr<IDXGIAdapter1>          adapter_;
    Microsoft::WRL::ComPtr<IDXGIOutput>            output_;
    Microsoft::WRL::ComPtr<IDXGIOutputDuplication> dup_;

    /* ---- 鼠标指针叠加 ----
     * DXGI 抓到的桌面纹理**不包含鼠标指针**，且指针单独移动时
     * LastPresentTime==0 会被当成"无变化"跳过 —— 用户完全看不到鼠标轨迹。
     * 这里缓存指针位图，指针位置变化时把指针合成进画面。
     */
    Microsoft::WRL::ComPtr<ID3D11Texture2D> stage_tex_;   /* CPU 可写小块 */
    Microsoft::WRL::ComPtr<ID3D11Texture2D> out_tex_;     /* 合成结果 */
    int      comp_w_ = 0, comp_h_ = 0;

    std::vector<uint8_t> ptr_shape_;
    DXGI_OUTDUPL_POINTER_SHAPE_INFO ptr_info_{};
    bool     ptr_shape_valid_ = false;
    POINT    last_ptr_{-1, -1};
    bool     last_ptr_visible_ = false;

    bool EnsureCompositeTextures(int w, int h);
    void BlendPointer(uint8_t* base, int pitch, int w, int h);

    LUID    luid_{};
    UINT    output_index_ = 0;     /* 适配器内序号 */
    int     surface_w_ = 0;
    int     surface_h_ = 0;
    int64_t frames_ = 0;
    bool    started_ = false;
};

}  // namespace ctv

#endif  // CTV_DXGI_FRAME_SOURCE_H
