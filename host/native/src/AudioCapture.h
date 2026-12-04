/*
 * AudioCapture.h — WASAPI Loopback 系统声音采集（内部抽象，不导出）
 *
 * 为什么用 loopback：这是 Windows 上抓「系统正在播放的全部声音」的唯一常规手段，
 * 不需要虚拟声卡驱动，用户装完就能用。
 *
 * 三条约束（改动前先看）：
 *  1. 句柄非线程安全：Read/Restart/Stop 只允许同一个线程调用（与 C ABI 条款 3 一致）。
 *     IMMNotificationClient 的回调来自 COM 自己的线程，因此只允许回调写原子标志，
 *     绝不允许回调里碰 IAudioClient。
 *  2. 格式固定 48000/16bit/2ch。转换（重采样 + 5.1→立体声下混）全部交给 Windows 的
 *     AUTOCONVERTPCM，原生层不写重采样器、不写下混矩阵。
 *  3. ts_ms 一律来自 ctv::SteadyNowMs()，与视频同一时钟域。音画同步完全依赖这一点，
 *     不允许在这里另起时钟。
 */

#ifndef CTV_AUDIO_CAPTURE_H
#define CTV_AUDIO_CAPTURE_H

#include <cstdint>
#include <string>
#include <vector>

namespace ctv {

class WasapiLoopbackCapture {
public:
    WasapiLoopbackCapture();
    ~WasapiLoopbackCapture();

    WasapiLoopbackCapture(const WasapiLoopbackCapture&) = delete;
    WasapiLoopbackCapture& operator=(const WasapiLoopbackCapture&) = delete;

    /* 打开默认播放设备的 loopback。packetMs = 每包毫秒数（5 → 240 帧 / 960 字节）。
     * 返回 0 成功；失败时 err 里写清原因（含 HRESULT 与常见成因）。 */
    int Start(int packetMs, std::string& err);

    /* 1=有一包 0=超时 -1=设备丢失（需 Restart）。
     * 成功时 data 指向内部复用缓冲，size 恒为 packetBytes，有效期到下一次 Read。 */
    int Read(int timeoutMs, const uint8_t** data, int32_t* size,
             uint32_t* sampleOffset, int64_t* tsMs);

    /* 设备切换 / 上层要求重新对齐时重建 IAudioClient。sample_offset 与时间轴继续递增。 */
    int Restart(std::string& err);

    /* 采集侧缓冲水位：环形缓冲里尚未吐出的毫秒数 */
    int32_t LatencyMs() const;

    /* 诊断用：系统混音原始格式（GetMixFormat 的结果） */
    int MixRate() const { return mixRate_; }
    int MixChannels() const { return mixChannels_; }
    bool RemoteSession() const { return remoteSession_; }

    void Stop();

private:
    struct Impl;                 /* COM 相关全部藏在 .cpp，头文件不引入 windows.h */
    Impl* impl_ = nullptr;

    /* 内部环形缓冲（PCM s16le 交织，固定 4 字节/帧） */
    std::vector<uint8_t> ring_;
    size_t  ringCap_   = 0;
    size_t  ringHead_  = 0;
    size_t  ringSize_  = 0;

    std::vector<uint8_t> outBuf_;   /* 交付给调用方的稳定副本 */
    int32_t packetBytes_  = 960;
    int32_t packetFrames_ = 240;

    uint32_t sampleOffset_ = 0;
    int64_t  headPtsMs_    = 0;     /* 环形缓冲中最早样点的采集时刻 */
    uint64_t droppedBytes_ = 0;

    int  mixRate_       = 0;
    int  mixChannels_   = 0;
    bool remoteSession_ = false;

    void RingReset();
    void RingAppend(const uint8_t* p, size_t n);
    bool RingPop(uint8_t* dst, size_t n);
    size_t RingFrames() const { return ringSize_ / 4; }

    bool Pump(std::string* err);    /* 把 WASAPI 里现有的数据全部取进环形缓冲 */
    bool TryEmit(int64_t* tsMs);    /* 环形缓冲够一包就吐出来，回填该包首样点时刻 */
    void RingAppendSilence(size_t n);
};

}  // namespace ctv

#endif  // CTV_AUDIO_CAPTURE_H
