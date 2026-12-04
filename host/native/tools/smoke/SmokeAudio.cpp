// SmokeAudio.cpp — 系统声音采集链路自检（WASAPI loopback，走 C ABI 全流程）。
//
// 目的：证明「采集 → 5ms 分包 → 时间戳」这条链路在有声卡的机器上真的能跑出连续 PCM。
// 做法：ctv_audio_create / ctv_audio_read 采 N 秒，PCM 落盘，同时校验：
//        1) 每包字节数恒定
//        2) sample_offset 每包严格 +240（按帧计）
//        3) ts_ms 单调不减，包间隔 P99 ≤ 7ms（5ms 包 + 2ms 抖动容限）
//        4) 数据不是全零（否则说明 loopback 抓到了静音或没抓对设备）
//
// 用法：
//   SmokeAudio.exe --sec 3 --out audio.pcm [--packet-ms 5]
//
// 退出码：0=成功且全部校验通过 1=校验不通过 2=参数错误 3=无可用音频设备 4=写文件失败
#define _CRT_SECURE_NO_WARNINGS
#include "CTVEncode.h"

#include <windows.h>

#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <vector>

namespace {

struct Options {
    int         sec       = 3;
    int         packetMs  = 5;
    int         restartAt = -1;   /* 秒；>=0 时在该时刻主动 restart，验证重建路径 */
    std::string out       = "audio.pcm";
};

void Usage() {
    std::printf(
        "SmokeAudio — 系统声音采集自检\n"
        "  --sec N           采集秒数（默认 3）\n"
        "  --out PATH        输出原始 PCM s16le 48k/2ch（默认 audio.pcm）\n"
        "  --packet-ms N     每包毫秒数（默认 5 → 240 帧 / 960 字节）\n"
        "  --restart-at N    第 N 秒主动 restart 一次（验证设备切换重建路径）\n");
}

bool ParseArgs(int argc, char** argv, Options& o) {
    for (int i = 1; i < argc; ++i) {
        const std::string a = argv[i];
        auto next = [&](const char* name) -> const char* {
            if (i + 1 >= argc) {
                std::fprintf(stderr, "%s 缺少参数值\n", name);
                return nullptr;
            }
            return argv[++i];
        };

        if (a == "--sec") {
            const char* v = next("--sec");
            if (!v) return false;
            o.sec = std::atoi(v);
        } else if (a == "--out") {
            const char* v = next("--out");
            if (!v) return false;
            o.out = v;
        } else if (a == "--packet-ms") {
            const char* v = next("--packet-ms");
            if (!v) return false;
            o.packetMs = std::atoi(v);
        } else if (a == "--restart-at") {
            const char* v = next("--restart-at");
            if (!v) return false;
            o.restartAt = std::atoi(v);
        } else if (a == "-h" || a == "--help") {
            Usage();
            return false;
        } else {
            std::fprintf(stderr, "未知参数: %s\n", a.c_str());
            Usage();
            return false;
        }
    }
    if (o.sec <= 0 || o.sec > 600) {
        std::fprintf(stderr, "--sec 必须为 1..600\n");
        return false;
    }
    if (o.packetMs <= 0 || o.packetMs > 20) {
        std::fprintf(stderr, "--packet-ms 必须为 1..20\n");
        return false;
    }
    return true;
}

/* 最近秩法取分位数，样本少的时候比插值更贴近实际观测值 */
int Percentile(std::vector<int> v, double p) {
    if (v.empty()) return -1;
    std::sort(v.begin(), v.end());
    size_t idx = static_cast<size_t>(std::ceil(p / 100.0 * static_cast<double>(v.size())));
    if (idx == 0) idx = 1;
    if (idx > v.size()) idx = v.size();
    return v[idx - 1];
}

}  // namespace

int main(int argc, char** argv) {
    SetConsoleOutputCP(CP_UTF8);   /* 输出里有中文，GBK 控制台会显示成乱码 */

    Options o;
    if (!ParseArgs(argc, argv, o)) return 2;

    CtvAudioConfig cfg{};
    cfg.struct_size = sizeof(cfg);
    cfg.sample_rate = 48000;
    cfg.channels    = 2;
    cfg.bits        = 16;
    cfg.packet_ms   = o.packetMs;

    const int framesPerPkt = 48000 * o.packetMs / 1000;
    const int bytesPerPkt  = framesPerPkt * 4;

    std::printf("== SmokeAudio ==\n");
    std::printf("cfg: 48000Hz/16bit/2ch packet_ms=%d (%d frames / %d bytes)\n",
                o.packetMs, framesPerPkt, bytesPerPkt);

    char err[512] = {0};
    CtvAudio* a = ctv_audio_create(&cfg, err, static_cast<int32_t>(sizeof(err)));
    if (!a) {
        std::printf("create: FAILED — %s\n", err[0] ? err : "(no detail)");
        std::printf("（本机可能没有音频输出设备：loopback 抓的是渲染端，没有渲染设备就无法采集）\n");
        return 3;
    }
    std::printf("create: ok%s%s\n", err[0] ? "  warn: " : "", err);

    std::FILE* fp = std::fopen(o.out.c_str(), "wb");
    if (!fp) {
        std::fprintf(stderr, "无法写入 %s\n", o.out.c_str());
        ctv_audio_destroy(a);
        return 4;
    }

    const int64_t targetMs = static_cast<int64_t>(o.sec) * 1000;

    const auto t0 = std::chrono::steady_clock::now();

    CtvAudioBlock blk{};
    blk.struct_size = sizeof(blk);

    long long packets      = 0;
    long long totalBytes   = 0;
    long long badSize      = 0;
    long long badOffset    = 0;
    long long badTs        = 0;
    long long timeouts     = 0;
    long long losses       = 0;
    int       peak         = 0;
    bool      offsetOk     = true;
    bool      tsOk         = true;
    bool      sizeOk       = true;
    uint32_t  firstOffset  = 0;
    uint32_t  lastOffset   = 0;
    int64_t   firstTs      = 0;
    int64_t   lastTs       = 0;
    int       latMin = 1 << 30, latMax = 0;
    long long latSum = 0, latN = 0;
    std::vector<int> intervals;
    bool restarted = false;

    for (;;) {
        const int64_t elapsed = std::chrono::duration_cast<std::chrono::milliseconds>(
                                    std::chrono::steady_clock::now() - t0).count();
        if (elapsed >= targetMs) break;

        if (o.restartAt >= 0 && !restarted &&
            elapsed >= static_cast<int64_t>(o.restartAt) * 1000) {
            restarted = true;
            const int rc = ctv_audio_restart(a);
            std::printf("restart@%lldms: %s (sample_offset 应继续递增，ts 允许向前跳)\n",
                        static_cast<long long>(elapsed), rc == CTV_OK ? "ok" : "FAILED");
            continue;
        }

        const int r = ctv_audio_read(a, &blk, 20);
        if (r == 0) {
            ++timeouts;
            continue;   /* 系统静音时 loopback 可能暂时没有数据，这是正常的 */
        }
        if (r < 0) {
            ++losses;
            if (ctv_audio_restart(a) != CTV_OK) {
                std::printf("restart: FAILED\n");
                break;
            }
            continue;
        }

        if (blk.size != bytesPerPkt) {
            sizeOk = false;
            ++badSize;
        }
        if (packets == 0) {
            firstOffset = blk.sample_offset;
            firstTs     = blk.ts_ms;
        } else {
            if (blk.sample_offset - lastOffset != static_cast<uint32_t>(framesPerPkt)) {
                offsetOk = false;
                ++badOffset;
            }
            if (blk.ts_ms < lastTs) {
                tsOk = false;
                ++badTs;
            }
            intervals.push_back(static_cast<int>(blk.ts_ms - lastTs));
        }
        lastOffset = blk.sample_offset;
        lastTs     = blk.ts_ms;

        if (blk.size > 0 && blk.data) {
            std::fwrite(blk.data, 1, static_cast<size_t>(blk.size), fp);
            totalBytes += blk.size;

            const int16_t* s = reinterpret_cast<const int16_t*>(blk.data);
            const int n = blk.size / 2;
            for (int i = 0; i < n; ++i) {
                const int v = s[i] < 0 ? -static_cast<int>(s[i]) : static_cast<int>(s[i]);
                if (v > peak) peak = v;
            }
        }
        ++packets;

        const int lat = ctv_audio_latency_ms(a);
        if (lat < latMin) latMin = lat;
        if (lat > latMax) latMax = lat;
        latSum += lat;
        ++latN;
    }

    const int64_t wallMs = std::chrono::duration_cast<std::chrono::milliseconds>(
                               std::chrono::steady_clock::now() - t0).count();
    std::fclose(fp);
    ctv_audio_destroy(a);

    const long long totalFrames = totalBytes / 4;
    const long long mediaMs     = totalFrames / 48;
    const int p50 = Percentile(intervals, 50.0);
    const int p99 = Percentile(intervals, 99.0);
    const int worst = intervals.empty() ? -1 : *std::max_element(intervals.begin(), intervals.end());

    /* 全零判定：峰值 < 1 LSB 视为静音（也可能是系统真的没在放声音） */
    const bool silent = peak <= 0;
    const double dbfs = peak > 0 ? 20.0 * std::log10(static_cast<double>(peak) / 32768.0) : -999.0;

    std::printf("packets=%lld bytes=%lld frames=%lld\n", packets, totalBytes, totalFrames);
    std::printf("pkt_bytes=%d (constant: %s)\n", bytesPerPkt, sizeOk ? "yes" : "NO");
    std::printf("duration: media=%lldms wall=%lldms (target=%lldms)\n", mediaMs, wallMs, targetMs);
    std::printf("sample_offset: step +%d (ok: %s) first=%u last=%u\n",
                framesPerPkt, offsetOk ? "yes" : "NO", firstOffset, lastOffset);
    std::printf("ts_ms: monotonic=%s first=%lld last=%lld span=%lldms\n",
                tsOk ? "yes" : "NO", static_cast<long long>(firstTs),
                static_cast<long long>(lastTs),
                static_cast<long long>(lastTs - firstTs));
    std::printf("interval: p50=%dms p99=%dms max=%dms\n", p50, p99, worst);
    std::printf("latency_ms: min=%d avg=%.1f max=%d\n", latMin, latN ? double(latSum) / double(latN) : 0.0, latMax);
    std::printf("level: peak=%d (%.1f dBFS) silent=%s\n", peak, dbfs, silent ? "yes" : "no");
    std::printf("anomalies: bad_size=%lld bad_offset=%lld bad_ts=%lld timeouts=%lld device_loss=%lld\n",
                badSize, badOffset, badTs, timeouts, losses);
    std::printf("out=%s\n", o.out.c_str());

    /* 校验：包数太少（< 1 秒）几乎必然是设备/权限问题，直接判失败 */
    std::vector<std::string> fails;
    if (packets < 48) fails.emplace_back("采到的包太少（< 1 秒数据）");
    if (!sizeOk)      fails.emplace_back("包字节数不恒定");
    if (!offsetOk)    fails.emplace_back("sample_offset 未严格按包递增");
    if (!tsOk)        fails.emplace_back("ts_ms 非单调");
    if (p99 > 7)      fails.emplace_back("包间隔 P99 > 7ms");
    if (silent)       fails.emplace_back("PCM 全零（系统静音或未抓到渲染端）");

    if (fails.empty()) {
        std::printf("verdict: PASS\n");
        return 0;
    }
    std::printf("verdict: FAIL\n");
    for (const auto& f : fails) std::printf("  - %s\n", f.c_str());
    return 1;
}
