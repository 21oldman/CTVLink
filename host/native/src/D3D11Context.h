/*
 * D3D11Context.h — DXGI 适配器/输出枚举与 D3D11 设备创建（采集层内部工具，不导出）
 *
 * 核心约束（设计文档 6.2 第 1 条）：
 *   Desktop Duplication 的设备必须建在「被捕获输出所在的那块 GPU」上。
 *   跨适配器会让纹理走 PCIe 往返，延迟 +20ms 且带宽吃紧。
 *   因此本模块只提供「按输出找到适配器 LUID，再在该 LUID 上建设备」的路径。
 */
#ifndef CTV_D3D11_CONTEXT_H
#define CTV_D3D11_CONTEXT_H

#include <d3d11.h>
#include <dxgi1_6.h>
#include <wrl/client.h>

#include <cstdint>
#include <mutex>
#include <string>
#include <vector>

namespace ctv::gpu {

using Microsoft::WRL::ComPtr;

/* 一个 DXGI 输出的静态信息。 */
struct OutputInfo {
    int         adapter_index = -1;   /* IDXGIFactory1::EnumAdapters1 中的序号 */
    UINT        output_index  = 0;    /* 该适配器内 EnumOutputs 的序号 */
    UINT        global_index  = 0;    /* 跨适配器连续编号（仅统计 attached 的） */
    RECT        desktop_rect{};       /* 桌面坐标 */
    int         width  = 0;
    int         height = 0;
    bool        attached = false;
    bool        is_software = false;
    DXGI_MODE_ROTATION rotation = DXGI_MODE_ROTATION_IDENTITY;
    LUID        adapter_luid{};
    std::string device_name;          /* \\.\DISPLAY1 */
    std::string adapter_name;         /* 显卡型号 */
};

/* 创建 IDXGIFactory1；失败返回 nullptr（DXGI 不可用）。 */
ComPtr<IDXGIFactory1> CreateFactory1();

/* 枚举所有适配器上的全部输出。err 非空时写入可读原因。 */
bool EnumerateOutputs(std::vector<OutputInfo>& outs, std::string& err);

/* 按 (adapter, output) 定位输出。
 * adapter_index >= 0 : output_index 为该适配器内的序号；
 * adapter_index <  0 : output_index 为跨适配器全局序号（只数 attached 的）。
 * 仅返回已连接的输出，未连接视为不可用。 */
bool ResolveOutput(int adapter_index, uint32_t output_index,
                   OutputInfo& out, std::string& err);

/* 主输出（桌面坐标含 (0,0) 的那个），找不到则退化为第一个已连接输出。 */
bool FindPrimaryOutput(OutputInfo& out, std::string& err);

/* 便捷查询：全局输出序号 → 所在适配器序号与 LUID。
 * 上层据此选择「同一块 GPU」的硬件编码器（设计文档 6.2 第 1 条）。 */
bool QueryOutputAdapter(uint32_t output_index, int& adapter_index, LUID& luid,
                        std::string& err);

/* 按 LUID 找适配器。luid 为 nullptr 时返回 nullptr（表示用默认硬件适配器）。 */
ComPtr<IDXGIAdapter1> FindAdapter(const LUID& luid);

/* 在指定 LUID 的适配器上建 D3D11 设备（luid == nullptr 表示默认硬件适配器）。
 * 强制 D3D11_CREATE_DEVICE_BGRA_SUPPORT（Desktop Duplication 必需）；
 * FeatureLevel 11_1 → 11_0 降序尝试。 */
HRESULT CreateDevice(const LUID* luid, ComPtr<ID3D11Device>& device, std::string& err);

std::string HResultToString(HRESULT hr);

/* 采集层统一日志：走 OutputDebugStringA，不产生文件、不阻塞。 */
void Log(const char* fmt, ...);

/* D3D11 的 immediate context **不是线程安全的**。
 * 采集回调（WGC 的 ExecuteCommandList）和编码（VideoProcessorBlt）会同时碰它，
 * 不加锁就是死锁（实测 ctv_enc_create 卡住、VideoLoop 卡在入口）。
 * 所有对 Device()->GetImmediateContext() 的操作都必须持有这把锁。 */
std::timed_mutex& ImmediateContextMutex();

}  // namespace ctv::gpu

#endif  // CTV_D3D11_CONTEXT_H
