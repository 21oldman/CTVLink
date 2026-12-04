/*
 * AudioCapture.cpp — WASAPI Loopback 系统声音采集实现。
 *
 * 关键取舍（改代码前先读）：
 *  - 格式固定 48000/16bit/2ch，靠 AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM 让 Windows 完成
 *    重采样与多声道下混。原生层唯一不写的东西就是 DSP，这是刻意为之：Windows 的 SRC
 *    与 BS.775 下混矩阵已经过验证，自己写只会引入边界 bug。
 *  - 事件驱动（EVENTCALLBACK），不做轮询；读取由 ctv_audio_read 驱动，本类不开线程，
 *    因此「句柄单线程使用」的 ABI 约束天然成立。
 *  - WASAPI 一次交上来的数据量与一包无关（可能 0 帧、也可能几包），所以用环形缓冲累积，
 *    凑够 packetBytes_ 才吐一包。
 *  - 时间戳：环形缓冲尾部约等于「现在」，故 headPtsMs_ = now - 未吐出时长。
 *    每吐一包 +5ms（240 帧），每次 Pump 用 now 重算一次以消除累积漂移。
 *  - 设备热切换只在 IMMNotificationClient 回调里置原子标志，真正重建由 Restart 在上层
 *    线程完成。回调线程绝不碰 IAudioClient（那会死锁）。
 */

#include "AudioCapture.h"

#include <windows.h>
#include <audioclient.h>
#include <mmdeviceapi.h>
#include <wrl/client.h>

#include <atomic>
#include <cstdio>
#include <cstring>
#include <mutex>

#include "NativeTypes.h"

using Microsoft::WRL::ComPtr;

namespace {

/* 每帧固定 2ch × 16bit = 4 字节。AUTOCONVERTPCM 保证实际交付格式就是请求的格式。 */
constexpr size_t kBytesPerFrame = 4;
constexpr int    kFramesPerMs    = 48;          /* 48000 / 1000 */
constexpr DWORD  kBufferDuration = 200000;      /* 20ms，单位 100ns */
constexpr size_t kRingPackets    = 40;          /* 200ms 容量，容忍一次短 GC */

std::string HrHex(HRESULT hr) {
    char buf[32];
    std::snprintf(buf, sizeof(buf), "0x%08lX", static_cast<unsigned long>(hr));
    return std::string(buf);
}

/* 把常见 HRESULT 翻成人能看懂的话，其余只给十六进制 */
std::string HrText(HRESULT hr, const char* stage) {
    std::string s = stage;
    s += ": ";
    switch (hr) {
        case E_NOTFOUND:                        s += "no default render device"; break;
        case E_POINTER:                         s += "null pointer"; break;
        case E_NOINTERFACE:                     s += "interface not supported"; break;
        case E_OUTOFMEMORY:                     s += "out of memory"; break;
        case AUDCLNT_E_DEVICE_INVALIDATED:      s += "device invalidated"; break;
        case AUDCLNT_E_DEVICE_IN_USE:           s += "device in exclusive use (AUDCLNT_E_DEVICE_IN_USE)"; break;
        case AUDCLNT_E_UNSUPPORTED_FORMAT:      s += "unsupported format (AUDCLNT_E_UNSUPPORTED_FORMAT)"; break;
        case AUDCLNT_E_ENDPOINT_CREATE_FAILED:  s += "endpoint create failed (no audio endpoint)"; break;
        case AUDCLNT_E_EXCLUSIVE_MODE_NOT_ALLOWED: s += "exclusive mode not allowed"; break;
        case AUDCLNT_E_SERVICE_NOT_RUNNING:     s += "audio service not running"; break;
        case AUDCLNT_E_BUFFER_SIZE_ERROR:       s += "buffer size error"; break;
        case AUDCLNT_E_CPUUSAGE_EXCEEDED:       s += "cpu usage exceeded"; break;
        case REGDB_E_CLASSNOTREG:               s += "MMDevice COM class not registered"; break;
        default:                                s += "unexpected hresult"; break;
    }
    s += " (";
    s += HrHex(hr);
    s += ")";
    return s;
}

/* 环形缓冲不足时的丢弃策略：丢最旧的整帧，保留最新数据（音频宁可短一截也不要越积越多）。 */
constexpr size_t kRingDropUnit = kBytesPerFrame;

}  // namespace

namespace ctv {

/* ---------------- 设备通知 ---------------- */

class DeviceNotifyClient final : public IMMNotificationClient {
public:
    explicit DeviceNotifyClient(std::atomic<bool>& changed) : changed_(changed) {}

    void SetCurrentId(std::wstring id) {
        std::lock_guard<std::mutex> lk(mu_);
        id_ = std::move(id);
    }

    /* IUnknown */
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == __uuidof(IUnknown) || riid == __uuidof(IMMNotificationClient)) {
            *ppv = static_cast<IMMNotificationClient*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return static_cast<ULONG>(++ref_); }
    ULONG STDMETHODCALLTYPE Release() override {
        const long n = --ref_;
        if (n == 0) delete this;
        return static_cast<ULONG>(n);
    }

    /* IMMNotificationClient */
    HRESULT STDMETHODCALLTYPE OnDeviceStateChanged(LPCWSTR deviceId, DWORD newState) override {
        if (newState == DEVICE_STATE_ACTIVE || !deviceId) return S_OK;
        std::lock_guard<std::mutex> lk(mu_);
        if (!id_.empty() && id_ == deviceId) changed_.store(true, std::memory_order_release);
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE OnDeviceAdded(LPCWSTR) override { return S_OK; }
    HRESULT STDMETHODCALLTYPE OnDeviceRemoved(LPCWSTR) override { return S_OK; }

    HRESULT STDMETHODCALLTYPE OnDefaultDeviceChanged(EDataFlow flow, ERole role,
                                                     LPCWSTR deviceId) override {
        if (flow != eRender) return S_OK;
        /* eConsole 是我们请求的角色；eMultimedia 变化同样意味着默认播放设备变了 */
        if (role != eConsole && role != eMultimedia) return S_OK;
        if (deviceId) {
            std::lock_guard<std::mutex> lk(mu_);
            if (!id_.empty() && id_ == deviceId) return S_OK;   /* 还是同一台，别惊动上层 */
        }
        changed_.store(true, std::memory_order_release);
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE OnPropertyValueChanged(LPCWSTR, const PROPERTYKEY) override {
        return S_OK;
    }

private:
    ~DeviceNotifyClient() = default;

    std::atomic<long>   ref_{1};
    std::atomic<bool>&  changed_;
    std::mutex          mu_;
    std::wstring        id_;
};

/* ---------------- COM 设备会话 ---------------- */

struct WasapiLoopbackCapture::Impl {
    ComPtr<IMMDeviceEnumerator> enumerator;
    ComPtr<IAudioClient>        client;
    ComPtr<IAudioCaptureClient> capture;
    DeviceNotifyClient*         notify = nullptr;
    HANDLE                      event  = nullptr;
    std::atomic<bool>           changed{false};
    bool                        comInit = false;
    std::wstring                deviceId;

    int  Open(int* mixRate, int* mixChannels, std::string& err);
    void Close();

    void MarkChanged() { changed.store(true, std::memory_order_release); }
    bool Changed() const { return changed.load(std::memory_order_acquire); }
};

int WasapiLoopbackCapture::Impl::Open(int* mixRate, int* mixChannels, std::string& err) {
    /* 1) COM：调用方线程可能已被 C# / WPF 初始化成 STA，此时 RPC_E_CHANGED_MODE 是正常的，
     *    继续用即可（COM 已可用），只是我们不拥有这次初始化，也就不配对 CoUninitialize。 */
    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (hr == RPC_E_CHANGED_MODE) {
        comInit = false;
    } else if (SUCCEEDED(hr)) {
        comInit = true;
    } else {
        err = HrText(hr, "CoInitializeEx");
        return -1;
    }

    /* 2) 设备枚举器 */
    hr = CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL,
                          __uuidof(IMMDeviceEnumerator),
                          reinterpret_cast<void**>(enumerator.GetAddressOf()));
    if (FAILED(hr)) {
        err = HrText(hr, "CoCreateInstance(MMDeviceEnumerator)");
        Close();
        return -1;
    }

    /* 3) 默认播放设备（loopback 抓的是渲染端，不是麦克风） */
    ComPtr<IMMDevice> device;
    hr = enumerator->GetDefaultAudioEndpoint(eRender, eConsole, device.GetAddressOf());
    if (FAILED(hr)) {
        err = HrText(hr, "GetDefaultAudioEndpoint(eRender)");
        if (hr == E_NOTFOUND) err += " — no audio output device on this machine";
        Close();
        return -1;
    }

    LPWSTR wid = nullptr;
    if (SUCCEEDED(device->GetId(&wid)) && wid) {
        deviceId.assign(wid);
        CoTaskMemFree(wid);
    }

    /* 4) 激活 IAudioClient */
    hr = device->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr,
                          reinterpret_cast<void**>(client.GetAddressOf()));
    if (FAILED(hr)) {
        err = HrText(hr, "IMMDevice::Activate(IAudioClient)");
        Close();
        return -1;
    }

    /* 5) 系统混音格式：仅用于诊断（实际交付格式由我们指定，Windows 负责转换） */
    WAVEFORMATEX* mix = nullptr;
    hr = client->GetMixFormat(&mix);
    if (FAILED(hr) || !mix) {
        err = HrText(hr, "IAudioClient::GetMixFormat");
        Close();
        return -1;
    }
    *mixRate     = static_cast<int>(mix->nSamplesPerSec);
    *mixChannels = static_cast<int>(mix->nChannels);
    CoTaskMemFree(mix);

    /* 6) 请求 48k/16bit/2ch。AUTOCONVERTPCM 让音频引擎自己做 SRC 与下混。 */
    WAVEFORMATEX wfx{};
    wfx.wFormatTag      = WAVE_FORMAT_PCM;
    wfx.nChannels       = 2;
    wfx.nSamplesPerSec  = 48000;
    wfx.wBitsPerSample  = 16;
    wfx.nBlockAlign     = static_cast<WORD>(2 * 2);
    wfx.nAvgBytesPerSec = 48000 * 2 * 2;
    wfx.cbSize          = 0;

    const DWORD flags = AUDCLNT_STREAMFLAGS_LOOPBACK |
                        AUDCLNT_STREAMFLAGS_EVENTCALLBACK |
                        AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM |
                        AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
    hr = client->Initialize(AUDCLNT_SHAREMODE_SHARED, flags, kBufferDuration, 0, &wfx, nullptr);
    if (FAILED(hr)) {
        err = HrText(hr, "IAudioClient::Initialize(loopback 48k/16/2)");
        Close();
        return -1;
    }

    /* 7) 采集服务 + 事件句柄 */
    hr = client->GetService(__uuidof(IAudioCaptureClient),
                            reinterpret_cast<void**>(capture.GetAddressOf()));
    if (FAILED(hr)) {
        err = HrText(hr, "GetService(IAudioCaptureClient)");
        Close();
        return -1;
    }

    event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (!event) {
        err = "CreateEventW failed";
        Close();
        return -1;
    }
    hr = client->SetEventHandle(event);
    if (FAILED(hr)) {
        err = HrText(hr, "SetEventHandle");
        Close();
        return -1;
    }

    /* 8) 先注册通知再 Start，避免漏掉启动瞬间的设备切换 */
    notify = new DeviceNotifyClient(changed);
    notify->SetCurrentId(deviceId);
    hr = enumerator->RegisterEndpointNotificationCallback(notify);
    if (FAILED(hr)) {
        notify->Release();
        notify = nullptr;
        /* 通知注册失败不影响采集，只是热切换需要上层重启 */
    }

    hr = client->Start();
    if (FAILED(hr)) {
        err = HrText(hr, "IAudioClient::Start");
        Close();
        return -1;
    }
    return 0;
}

void WasapiLoopbackCapture::Impl::Close() {
    if (client) client->Stop();
    if (enumerator && notify) {
        enumerator->UnregisterEndpointNotificationCallback(notify);
    }
    if (notify) {
        notify->Release();
        notify = nullptr;
    }
    capture.Reset();
    client.Reset();
    enumerator.Reset();
    if (event) {
        CloseHandle(event);
        event = nullptr;
    }
    if (comInit) {
        CoUninitialize();
        comInit = false;
    }
    deviceId.clear();
}

/* ---------------- 对外实现 ---------------- */

WasapiLoopbackCapture::WasapiLoopbackCapture() = default;

WasapiLoopbackCapture::~WasapiLoopbackCapture() { Stop(); }

void WasapiLoopbackCapture::RingReset() {
    ring_.assign(ringCap_, 0);
    ringHead_ = 0;
    ringSize_ = 0;
}

void WasapiLoopbackCapture::RingAppend(const uint8_t* p, size_t n) {
    if (!p || n == 0 || ring_.empty() || n > ringCap_) return;

    /* 放不下就丢最旧的整帧：音频宁可短一截，也不能越积越晚（那是延迟的死循环） */
    if (ringSize_ + n > ringCap_) {
        size_t need = ringSize_ + n - ringCap_;
        need = ((need + kRingDropUnit - 1) / kRingDropUnit) * kRingDropUnit;
        if (need > ringSize_) need = ringSize_;
        ringHead_ = (ringHead_ + need) % ringCap_;
        ringSize_ -= need;
        droppedBytes_ += need;
    }

    const size_t tail = (ringHead_ + ringSize_) % ringCap_;
    const size_t first = (n < ringCap_ - tail) ? n : (ringCap_ - tail);
    std::memcpy(ring_.data() + tail, p, first);
    if (n > first) std::memcpy(ring_.data(), p + first, n - first);
    ringSize_ += n;
}

void WasapiLoopbackCapture::RingAppendSilence(size_t n) {
    /* 静音同样按帧数补齐（不能跳过），否则按 sample_offset 推出来的时间轴会断 */
    static const uint8_t kZeros[1024] = {0};
    while (n > 0) {
        const size_t chunk = (n < sizeof(kZeros)) ? n : sizeof(kZeros);
        RingAppend(kZeros, chunk);
        n -= chunk;
    }
}

bool WasapiLoopbackCapture::RingPop(uint8_t* dst, size_t n) {
    if (!dst || n == 0 || ringSize_ < n) return false;
    const size_t first = (n < ringCap_ - ringHead_) ? n : (ringCap_ - ringHead_);
    std::memcpy(dst, ring_.data() + ringHead_, first);
    if (n > first) std::memcpy(dst + first, ring_.data(), n - first);
    ringHead_ = (ringHead_ + n) % ringCap_;
    ringSize_ -= n;
    return true;
}

int WasapiLoopbackCapture::Start(int packetMs, std::string& err) {
    err.clear();
    if (impl_) return 0;   /* 重复 Start 视为无操作 */

    if (packetMs <= 0) packetMs = 5;
    if (packetMs > 20) {
        err = "packet_ms out of range (1..20)";
        return -1;
    }
    packetFrames_ = 48000 * packetMs / 1000;
    if (packetFrames_ <= 0) {
        err = "packet_ms too small";
        return -1;
    }
    packetBytes_ = packetFrames_ * static_cast<int32_t>(kBytesPerFrame);

    ringCap_ = static_cast<size_t>(packetBytes_) * kRingPackets;
    RingReset();
    outBuf_.assign(static_cast<size_t>(packetBytes_), 0);

    remoteSession_ = (GetSystemMetrics(SM_REMOTESESSION) != 0);

    impl_ = new Impl();
    int rc = impl_->Open(&mixRate_, &mixChannels_, err);
    if (rc != 0) {
        delete impl_;
        impl_ = nullptr;
        return -1;
    }

    headPtsMs_ = SteadyNowMs();
    return 0;
}

bool WasapiLoopbackCapture::Pump(std::string* err) {
    if (!impl_ || !impl_->capture) return false;

    for (;;) {
        UINT32 avail = 0;
        HRESULT hr = impl_->capture->GetNextPacketSize(&avail);
        if (FAILED(hr)) {
            if (err) *err = HrText(hr, "GetNextPacketSize");
            return false;
        }
        if (avail == 0) break;

        BYTE* data = nullptr;
        UINT32 frames = 0;
        DWORD flags = 0;
        hr = impl_->capture->GetBuffer(&data, &frames, &flags, nullptr, nullptr);
        if (hr == AUDCLNT_S_BUFFER_EMPTY) break;
        if (FAILED(hr)) {
            if (err) *err = HrText(hr, "IAudioCaptureClient::GetBuffer");
            return false;
        }

        const size_t bytes = static_cast<size_t>(frames) * kBytesPerFrame;
        if (flags & AUDCLNT_BUFFERFLAGS_SILENT) {
            RingAppendSilence(bytes);
        } else if (data && bytes) {
            RingAppend(data, bytes);
        }

        /* 必须还回去，否则下一轮 GetBuffer 会一直返回同一块。
         * AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY（休眠/驱动重置后丢了一段）无需单独处理：
         * 下面用 now 重算时间轴时，丢失的时长自然体现为 ts 的前跳。 */
        impl_->capture->ReleaseBuffer(frames);
    }

    /* 时间轴：ring 尾部约等于「现在」，据此倒推缓冲里最早未吐出样点的时刻。
     * 只用 now 校准「向前」方向：设备按 20ms 大块交付时，倒推值会在 ±(块长) 内抖动，
     * 允许它回退就等于让 ts 非单调 —— 而 Client 的视频调度直接依赖 ts 单调。
     * 真实的停顿（休眠/驱动重置）会让倒推值变大，正常向前跳。
     * 进程刚起来的头 20ms 里 now < 缓冲时长，倒推为负，夹到 0。 */
    const int64_t pendingMs = static_cast<int64_t>(RingFrames()) / kFramesPerMs;
    const int64_t est = SteadyNowMs() - pendingMs;
    if (est > headPtsMs_) headPtsMs_ = est;
    if (headPtsMs_ < 0) headPtsMs_ = 0;
    return true;
}

bool WasapiLoopbackCapture::TryEmit(int64_t* tsMs) {
    if (ringSize_ < static_cast<size_t>(packetBytes_)) return false;
    if (!RingPop(outBuf_.data(), static_cast<size_t>(packetBytes_))) return false;

    if (tsMs) *tsMs = headPtsMs_;
    sampleOffset_ += static_cast<uint32_t>(packetFrames_);
    /* 240 帧 @48k 正好 5ms，整数推进不累积误差；下次 Pump 会用 now 重新校准 */
    headPtsMs_ += packetFrames_ / kFramesPerMs;
    return true;
}

int WasapiLoopbackCapture::Read(int timeoutMs, const uint8_t** data, int32_t* size,
                                uint32_t* sampleOffset, int64_t* tsMs) {
    if (data) *data = nullptr;
    if (size) *size = 0;
    if (!impl_ || !impl_->client) return -1;

    /* 设备已切换：一律让上层 restart，不要在半死状态上继续吐旧数据 */
    if (impl_->Changed()) return -1;

    int64_t ts = 0;
    auto deliver = [&]() -> int {
        *data = outBuf_.data();
        *size = packetBytes_;
        *sampleOffset = sampleOffset_ - static_cast<uint32_t>(packetFrames_);
        *tsMs = ts;
        return 1;
    };

    if (TryEmit(&ts)) return deliver();

    if (timeoutMs < 0) timeoutMs = 0;
    if (timeoutMs > 1000) timeoutMs = 1000;   /* 上限防止调用方传错值把自己挂死 */
    const int64_t deadline = SteadyNowMs() + timeoutMs;

    for (;;) {
        std::string perr;
        if (!Pump(&perr)) return -1;
        if (impl_->Changed()) return -1;
        if (TryEmit(&ts)) return deliver();

        const int64_t remain = deadline - SteadyNowMs();
        if (remain <= 0) return 0;

        const DWORD w = WaitForSingleObject(impl_->event, static_cast<DWORD>(remain));
        if (w == WAIT_TIMEOUT) return 0;
        if (w != WAIT_OBJECT_0) return -1;
    }
}

int WasapiLoopbackCapture::Restart(std::string& err) {
    err.clear();
    if (!impl_) return -1;

    const uint32_t keepOffset = sampleOffset_;   /* sample_offset 连续，上层据此判丢包 */

    impl_->Close();
    ringHead_ = 0;
    ringSize_ = 0;                               /* 旧设备的残留直接丢掉 */

    const int rc = impl_->Open(&mixRate_, &mixChannels_, err);
    impl_->changed.store(false, std::memory_order_release);
    if (rc != 0) return -1;

    sampleOffset_ = keepOffset;
    headPtsMs_ = SteadyNowMs();
    return 0;
}

int32_t WasapiLoopbackCapture::LatencyMs() const {
    /* 4 字节/帧 × 48 帧/ms = 192 字节/ms */
    return static_cast<int32_t>(ringSize_ / (kBytesPerFrame * kFramesPerMs));
}

void WasapiLoopbackCapture::Stop() {
    if (impl_) {
        impl_->Close();
        delete impl_;
        impl_ = nullptr;
    }
    ringHead_ = 0;
    ringSize_ = 0;
    ring_.clear();
    outBuf_.clear();
}

}  // namespace ctv
