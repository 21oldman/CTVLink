// SmokeCapture — 采集链路验证。
//
// 只回答一个问题：**采到的画面是不是黑的**。
// 判断方式：编码后的码流大小。全黑帧在 HEVC 里压缩率极高（1080p 3 秒仅几十 KB），
// 有内容的桌面通常 1-3MB。这比"肉眼看一下"更可靠，也能进 CI。
//
// 顺带打印采集/编码耗时与出帧率，用于确认 GDI 兜底路径的实际性能。

#include "CTVEncode.h"

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>   /* CommandLineToArgvW */

#include <chrono>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

namespace {

int64_t NowMs() {
    using namespace std::chrono;
    static const steady_clock::time_point t0 = steady_clock::now();
    return duration_cast<milliseconds>(steady_clock::now() - t0).count();
}

void Usage() {
    printf("SmokeCapture.exe --sec 3 --out cap.h265 [--size 1920x1080] [--fps 30] [--codec hevc|h264] [--br 8000]\n");
}

}  // namespace

int main(int argc, char** argv) {
    // 采集程序必须声明 DPI 感知：否则高 DPI 机器上 GetDC/EnumDisplayMonitors 返回逻辑坐标，
    // 与实际像素错位，采到的画面会缺边（并在电视上表现为绿边）。
    ::SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);

    int seconds = 3;
    int w = 1920, h = 1080, fps = 30, kbps = 8000;
    std::wstring windowTitle;   /* 非空则用 WGC 捕获该窗口，验证窗口模式的画面 */
    int scaleMode = 1;          /* 0=裁剪填满 1=完整适配(黑边) 2=拉伸，与 UI 的 AspectMode 对应 */

    /* 参数里的中文标题必须从宽字符命令行取。
     * main() 的 argv 是 ANSI 的，UTF-8 源码/终端传进来会乱码，
     * 导致 FindWindowW 永远找不到窗口。 */
    {
        int wargc = 0;
        LPWSTR* wargv = ::CommandLineToArgvW(::GetCommandLineW(), &wargc);
        if (wargv) {
            for (int i = 0; i + 1 < wargc; ++i) {
                if (std::wstring(wargv[i]) == L"--window") { windowTitle = wargv[i + 1]; break; }
            }
            ::LocalFree(wargv);
        }
    }
    int codec = 2;
    std::string outPath = "cap.h265";

    for (int i = 1; i < argc; ++i) {
        std::string a = argv[i];
        auto next = [&](const char* def) -> std::string {
            return (i + 1 < argc) ? std::string(argv[++i]) : std::string(def);
        };
        if (a == "--sec") seconds = std::stoi(next("3"));
        else if (a == "--out") outPath = next("cap.h265");
        else if (a == "--fps") fps = std::stoi(next("30"));
        else if (a == "--br") kbps = std::stoi(next("8000"));
        else if (a == "--codec") codec = (next("hevc") == "h264") ? 1 : 2;
        else if (a == "--scale") scaleMode = std::stoi(next("1"));
        else if (a == "--size") {
            std::string s = next("1920x1080");
            if (sscanf_s(s.c_str(), "%dx%d", &w, &h) != 2) { Usage(); return 2; }
        } else if (a == "--window") {
            /* 值已从宽字符命令行单独解析（见上面），这里只需跳过参数 */
            (void)next("");
        } else if (a == "-h" || a == "--help") { Usage(); return 0; }
    }

    CtvEncConfig cfg{};
    cfg.struct_size = sizeof(CtvEncConfig);
    cfg.adapter_index = 0;
    cfg.output_index = 0;
    cfg.width = w;
    cfg.height = h;
    cfg.fps = fps;
    cfg.codec = codec;
    cfg.bitrate_kbps = kbps;
    cfg.gop = fps;
    cfg.slices = 4;
    cfg.quality = 0;
    cfg.keep_aspect = scaleMode;   /* 默认 1：和 UI 的"完整比例"一致，否则会裁掉标题栏 */

    /* 窗口模式：给了标题就用 WGC 抓该窗口，否则整屏 */
    if (!windowTitle.empty()) {
        HWND hwnd = ::FindWindowW(nullptr, windowTitle.c_str());
        if (!hwnd) {
            printf("window not found: %ls\n", windowTitle.c_str());
            return 1;
        }
        cfg.window_handle = reinterpret_cast<int64_t>(hwnd);
        cfg.capture_backend = 1;   /* 仅 WGC，窗口投屏只有它支持 */
        printf("window: %ls (hwnd=%p)\n", windowTitle.c_str(), (void*)hwnd);

        /* 打印本进程视角下的窗口/客户区几何，用来核对裁剪切边是否正确 */
        RECT rcWin{}, rcClient{};
        ::GetWindowRect(hwnd, &rcWin);
        ::GetClientRect(hwnd, &rcClient);
        POINT ptClient{0, 0};
        ::ClientToScreen(hwnd, &ptClient);
        printf("geom: win=(%ld,%ld)-(%ld,%ld) %ldx%ld | client %ldx%ld at (%ld,%ld)\n",
               rcWin.left, rcWin.top, rcWin.right, rcWin.bottom,
               rcWin.right - rcWin.left, rcWin.bottom - rcWin.top,
               rcClient.right, rcClient.bottom, ptClient.x, ptClient.y);
        printf("geom: crop top=%ld left=%ld right=%ld bottom=%ld\n",
               ptClient.y - rcWin.top, ptClient.x - rcWin.left,
               rcWin.right - (ptClient.x + rcClient.right),
               rcWin.bottom - (ptClient.y + rcClient.bottom));
    }
    // 必须显式指定：不指定时实现会默认挑 hevc_nvenc，而本机无 NVIDIA 卡会直接失败
    // （这也暴露了一个缺陷——创建失败时没有自动回退到下一个可用编码器）
    std::string encName = "";
    for (int i = 1; i < argc; ++i) {
        if (std::string(argv[i]) == "--encoder" && i + 1 < argc) encName = argv[i + 1];
    }
    if (encName.empty()) encName = (codec == 1) ? "h264_qsv" : "hevc_qsv";
    strncpy_s(cfg.encoder_name, sizeof(cfg.encoder_name), encName.c_str(), _TRUNCATE);

    char err[512] = {0};
    CtvEncoder* enc = ctv_enc_create(&cfg, err, sizeof(err));
    if (!enc) {
        printf("create FAILED: %s\n", err[0] ? err : "(no detail)");
        return 1;
    }
    printf("create: ok  %s\n", err[0] ? err : "");

    FILE* fp = nullptr;
    fopen_s(&fp, outPath.c_str(), "wb");
    if (!fp) { printf("open output failed\n"); ctv_enc_destroy(enc); return 1; }

    long long bytes = 0;
    int frames = 0, keyframes = 0, captures = 0, skipped = 0;
    long long capUsSum = 0, encUsSum = 0;
    const int64_t deadline = NowMs() + seconds * 1000LL;

    // 每帧一个 CtvPacket；read 的内部缓冲在下次 read 前有效，必须立刻消费
    std::vector<uint8_t> frameBuf;

    while (NowMs() < deadline) {
        int r = ctv_enc_capture(enc, 16);
        if (r == CTV_R_NONE) { skipped++; continue; }
        if (r == CTV_R_ERROR) { printf("capture error\n"); break; }
        captures++;
        capUsSum += ctv_enc_stats(enc, 0);

        if (ctv_enc_encode(enc) != CTV_R_OK) continue;

        while (true) {
            CtvPacket pkt{};
            pkt.struct_size = sizeof(CtvPacket);
            int rr = ctv_enc_read(enc, &pkt);
            if (rr == CTV_R_NONE) break;
            if (rr != CTV_R_OK) break;
            if (pkt.size <= 0) break;
            fwrite(pkt.data, 1, static_cast<size_t>(pkt.size), fp);
            bytes += pkt.size;
            frames++;
            if (pkt.is_key) keyframes++;
            encUsSum += pkt.enc_ms * 1000;
            break;  // 低延迟模式下一帧一包
        }
    }

    fclose(fp);
    ctv_enc_destroy(enc);

    double secs = seconds > 0 ? seconds : 1;
    printf("frames=%d keyframes=%d captures=%d skipped=%d\n", frames, keyframes, captures, skipped);
    printf("bytes=%lld  fps=%.1f  bitrate=%.0f kbps\n", bytes, frames / secs, bytes * 8.0 / secs / 1000.0);
    printf("avg_per_frame=%.0f bytes\n", frames > 0 ? static_cast<double>(bytes) / frames : 0.0);
    printf("cap_avg_ms=%.1f  enc_avg_ms=%.1f\n",
           captures > 0 ? capUsSum / 1000.0 / captures : 0.0,
           frames > 0 ? encUsSum / 1000.0 / frames : 0.0);

    // 全黑判定：1080p 有内容的桌面，单帧通常 > 10KB；全黑帧常低于 1KB
    double perFrame = frames > 0 ? static_cast<double>(bytes) / frames : 0.0;
    const char* verdict = "HAS_CONTENT";
    if (frames == 0) verdict = "NO_FRAMES";
    else if (perFrame < 2000.0) verdict = "LIKELY_BLACK";
    printf("verdict: %s (avg %.0f B/frame)\n", verdict, perFrame);
    printf("out=%s\n", outPath.c_str());
    return frames > 0 ? 0 : 1;
}
