/*
 * WgcFrameSource.h — Windows Graphics Capture 采集实现（主路径）
 *
 * 为什么要有这条路径（详见 docs/WGC-采集器设计.md）：
 *   DXGI Desktop Duplication 有三个绕不过的硬伤：
 *     1. 输出纹理不含鼠标指针，必须 CPU 合成，实测把帧率从 59.8 压到 48；
 *        更严重的是指针单独移动时 LastPresentTime==0，会被当成"无变化"跳过，
 *        用户拖动鼠标时电视画面完全静止。
 *     2. 全屏独占（FSE）程序下 AcquireNextFrame 长时间不返回，采集卡死。
 *     3. 每帧需要整屏 CopyResource（12MB）才能掺入指针。
 *
 *   WGC 走合成器层面：指针原生输出（IsCursorCaptureEnabled）、
 *   FSE 可采、直接给出可编码的 D3D11 纹理，三个问题同时消失。
 *
 * 本实现与 IFrameSource 的契约完全一致，上层无感知。
 * DXGI 实现保留作为兜底，由 FrameSourceFactory 决定用哪个。
 */
#pragma once

#include "NativeTypes.h"

#include <atomic>
#include <thread>
#include <condition_variable>
#include <mutex>
#include <string>

#include <d3d11.h>
#include <dxgi1_2.h>
#include <wrl/client.h>

namespace ctv {

/** WGC 是否可用：系统版本 + 运行时能力双重判断。 */
bool WgcSupported();

/**
 * WGC 采集器。
 *
 * 设计要点：
 *  - WGC 是推模式（FrameArrived 回调），而 IFrameSource 是拉模式（Capture 阻塞等待）。
 *    中间用一个**单槽缓冲**衔接：回调只保留最新一帧，旧帧直接丢弃。
 *    投屏场景"最新即最优"，积压旧帧只会增加延迟。
 *  - 回调可能来自任意线程（FreeThreaded 帧池），所有共享状态用 mutex 保护。
 *  - 交给上层的纹理必须 AddRef 后再 Close 帧对象，否则会出现随机黑帧。
 */
class WgcFrameSource final : public IFrameSource {
public:
    WgcFrameSource() = default;
    ~WgcFrameSource() override;

    WgcFrameSource(const WgcFrameSource&) = delete;
    WgcFrameSource& operator=(const WgcFrameSource&) = delete;

    int Start(int adapter_index, uint32_t output_index,
              int target_w, int target_h, std::string& err) override;

    /** 带窗口句柄的启动：hwnd 非 0 时捕获该窗口，否则捕获整个显示器。 */
    int StartEx(int adapter_index, uint32_t output_index, int target_w, int target_h,
                HWND hwnd, char* err, int errcap);

    /** C 风格版本：内部不出现任何需要析构的 C++ 对象，
     *  供外层用 __try/__except 安全包裹（SEH 与 C++ 对象展开不能共存）。 */
    int StartRaw(int adapter_index, uint32_t output_index, int target_w, int target_h,
                 HWND hwnd, char* err, int errcap);

    int Capture(int timeout_ms, CapturedFrame& out) override;

    /** 真正开启采集。刻意与 Start 分离：
     *  StartCapture 一开始就会持续投递帧，若此时编码器还没 Open 完，
     *  两边会抢 GPU（VideoProcessor 初始化需要独占访问），实测 ctv_enc_create 永久卡住。
     *  所以由上层在编码器就绪后再调用。 */
    void BeginCapture();

    int Reset(int& w, int& h) override;

    ID3D11Device*        Device() override;
    ID3D11DeviceContext* Context() override;

    void SourceSize(int& w, int& h) override;

    void Stop() override;

private:
    /** 帧到达回调。pool 来自事件参数 sender —— 必须是实时引用，
     *  不能用缓存的成员指针（跨线程会悬空，实测导致 TryGetNextFrame 直接崩）。 */
    void OnFrameArrived(void* pool_abc);

    /** 把取到的帧处理成可编码纹理。运行在调用方线程（Capture），不在帧池线程。 */
    int  ProcessFrameToTexture(void* frame_abc, CapturedFrame& out);

    /** 取帧放入单槽。可以有 C++ 对象；崩溃由 OnFrameArrived 的 SEH 兜住。 */
    void TakeFrame(void* pool_abc);

    /** 建立跨设备共享纹理：采集设备创建、编码设备打开同一张。 */
    bool EnsureSharedTextures(int w, int h);

    void ReleaseResources();

    /* ---- 双设备架构（方案 A）----
     * 采集与编码各自持有独立的 D3D11 设备，GPU 队列完全隔离：
     * 采集设备的命令不会阻塞编码器初始化，反之亦然。
     * 两边通过共享纹理（D3D11_RESOURCE_MISC_SHARED）交接画面。
     */
    Microsoft::WRL::ComPtr<ID3D11Device>        wgc_device_;    /* 仅用于 WGC 采集与复制 */
    Microsoft::WRL::ComPtr<ID3D11DeviceContext> wgc_context_;
    Microsoft::WRL::ComPtr<ID3D11Device>        enc_device_;    /* 交给编码器 */
    Microsoft::WRL::ComPtr<ID3D11DeviceContext> context_;       /* enc_device_ 的 immediate context */
    /* 多缓冲共享纹理（环形）。
     *
     * 演进过程：1 张 → 帧撕裂；2 张 → 仍撕裂；3 张 → skip 降了但仍偶发。
     * 用户反馈的**错位 + 拖影**是典型的"采集覆盖了编码器还没读完的那张"。
     *
     * 根本原因：`VideoProcessorBlt` 是异步的，提交后还要在 GPU 队列里排队。
     * 3 张只给 3 帧（50ms）余量，一旦 GPU 队列积压（编码耗时抖动到 13ms+、
     * 或系统有别的 GPU 负载），就会追上写指针 → 拖影/错位。
     *
     * 用 8 张：133ms 余量，且 1080p BGRA 每张 8MB，总共 64MB 显存，
     * 对现代独显/核显都可接受。宁可用显存换稳定，也不要画质事故。 */
    static constexpr int kTexCount = 8;

    Microsoft::WRL::ComPtr<ID3D11Texture2D>     shared_tex_[kTexCount];
    Microsoft::WRL::ComPtr<ID3D11Texture2D>     enc_tex_[kTexCount];
    int                                         write_idx_ = 0;

    /* 帧回调线程必须用自己的 deferred context：
     * D3D11 的 immediate context 不是线程安全的，
     * 回调里做 CopySubresourceRegion 会和编码器初始化/编码互相踩，实测直接死锁。 */
    Microsoft::WRL::ComPtr<ID3D11DeviceContext> cb_context_;
    std::timed_mutex cb_ctx_mutex_;   /* 超时锁：SEH 不展开栈，普通锁会永久泄漏 */

    /* WinRT 对象。放在 void* 里避免头文件污染 WinRT 头（编译时间） */
    void* session_ = nullptr;    /* winrt::Windows::Graphics::Capture::GraphicsCaptureSession */
    /* 帧池由 worker_ 线程创建，但回调线程要读它 —— 必须 atomic，
     * 否则可能读到半写状态或旧值（null），表现为回调里直接 return、永不产帧。 */
    std::atomic<void*> frame_pool_{nullptr};
    void* item_ = nullptr;       /* winrt::Windows::Graphics::Capture::GraphicsCaptureItem */
    void* rt_device_ = nullptr;  /* IDirect3DDevice，帧池宿主线程要用，必须活到 Stop */
    void* frame_event_ = nullptr;

    int  w_ = 0, h_ = 0;
    bool running_ = false;

    /* ---- 单槽缓冲 ---- */
    std::mutex              slot_mutex_;   /* condition_variable 只支持 std::mutex */
    std::condition_variable slot_cv_;
    /* 单槽里存的是**未处理的 WGC 帧对象**，不是已复制好的纹理。
     * 依据官方示例：FrameArrived 在帧池的内部工作线程上触发，
     * 那里只应该 TryGetNextFrame 然后立刻返回；任何 GPU 操作
     * （Surface/复制）都放到调用方线程做，否则会拖住帧池投递。 */
    void* slot_frame_abc_ = nullptr;   /* Direct3D11CaptureFrame 的 abi 指针 */
    bool  slot_ready_ = false;

    /* 上一帧的纹理。WGC 在画面不变时不投递新帧，Capture 会一直超时；
     * 上层看到的现象就是"静止时卡住、一动鼠标才跳一下"。
     * 超时时把上一帧再交出去，保持流连续（编码器会把它压成极小的 P 帧）。 */
    Microsoft::WRL::ComPtr<ID3D11Texture2D> last_tex_;
    int64_t last_pts_ = 0;

    /** 因尺寸不匹配被丢弃的帧数（诊断用，正常应恒为 0）。 */
    std::atomic<uint64_t> dropped_{0};

    /* 常驻 MTA 线程：WinRT 帧池的生命周期绑定在创建它的线程上，
     * 如果 ctv_enc_create 的调用线程退出，FrameArrived 回调会停止
     * （实测只触发 2 次就再也不来了）。所以帧池必须由一个常驻线程持有。 */
    /* 帧池把"是否还持有 frame"当作缓冲区回收条件，长期持有 Surface 会让池子满
     * （实测 FrameArrived 只触发 3 次就停）。所以每帧先 CopyResource 到这张自有纹理，
     * 立刻 Close 归还帧，槽里存的是副本。 */
    Microsoft::WRL::ComPtr<ID3D11Texture2D> out_tex_;
    int comp_w_ = 0, comp_h_ = 0;

    std::thread        worker_;
    std::atomic<bool>  worker_run_{false};

    std::atomic<int64_t> frames_{0};
    std::atomic<int64_t> cb_calls_{0};    /* FrameArrived 回调次数 */
    std::atomic<int64_t> cb_no_frame_{0}; /* 回调里 TryGetNextFrame 返回空 */
    std::atomic<int64_t> cb_bad_tex_{0};  /* GetInterface 失败 */
    std::atomic<int64_t> cap_calls_{0};   /* Capture 调用次数 */
    std::atomic<int64_t> cap_timeout_{0}; /* Capture 超时次数 */
};

}  // namespace ctv
