// SmokeEncode.cpp — 编码链路自检程序（不依赖 D3D11、不经过 IFrameEncoder）。
//
// 目的：在没有显卡/采集设备的机器上，也能证明「FFmpeg + 这套低延迟参数」能出合法 Annex-B 码流。
// 做法：合成 N 帧 YUV420P 渐变（每帧颜色随序号变化，保证有真实运动，不会被编码器判为 skip）
//       → avcodec_send_frame / receive_packet → 追加写 Annex-B 文件 → 打印统计。
//
// 用法：
//   SmokeEncode.exe --frames 30 --out out.h265 --codec hevc|h264 [--size 1920x1080] [--fps 30] [--br 8000]
//
// 说明：本程序直接调用 libavcodec，不经过 IFrameEncoder，因此不依赖 D3D11 / 采集模块；
//       对应的 FFmpeg include 与 import 库由 CMakeLists 的 SmokeEncode 目标按条件补齐。
#define _CRT_SECURE_NO_WARNINGS
#include <chrono>
#include <cstddef>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>

/* 本机 FFmpeg 头文件没有 extern "C" 保护，必须自己包一层，
 * 且所有 C++ 标准头必须在此之上引入。 */
extern "C" {
#include <libavcodec/avcodec.h>
#include <libavutil/error.h>
#include <libavutil/opt.h>
#include <libavutil/pixfmt.h>
}

namespace {

struct Options {
    int         frames = 30;
    int         width  = 1920;
    int         height = 1080;
    int         fps    = 30;
    int         kbps   = 8000;
    std::string codec  = "hevc";
    std::string out    = "out.h265";
};

void Usage() {
    std::printf(
        "SmokeEncode — 编码链路自检\n"
        "  --frames N        帧数（默认 30）\n"
        "  --out PATH        输出 Annex-B 文件（默认 out.h265）\n"
        "  --codec NAME      hevc | h264（默认 hevc）\n"
        "  --size WxH        分辨率（默认 1920x1080）\n"
        "  --fps N           帧率（默认 30）\n"
        "  --br KBPS         码率（默认 8000）\n");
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

        if (a == "--frames") {
            const char* v = next("--frames");
            if (!v) return false;
            o.frames = std::atoi(v);
        } else if (a == "--out") {
            const char* v = next("--out");
            if (!v) return false;
            o.out = v;
        } else if (a == "--codec") {
            const char* v = next("--codec");
            if (!v) return false;
            o.codec = v;
        } else if (a == "--size") {
            const char* v = next("--size");
            if (!v) return false;
            int w = 0, h = 0;
            if (std::sscanf(v, "%dx%d", &w, &h) != 2 || w < 16 || h < 16) {
                std::fprintf(stderr, "无法解析 --size %s（示例 1920x1080）\n", v);
                return false;
            }
            o.width = w & ~1;
            o.height = h & ~1;
        } else if (a == "--fps") {
            const char* v = next("--fps");
            if (!v) return false;
            o.fps = std::atoi(v);
        } else if (a == "--br") {
            const char* v = next("--br");
            if (!v) return false;
            o.kbps = std::atoi(v);
        } else if (a == "-h" || a == "--help") {
            Usage();
            return false;
        } else {
            std::fprintf(stderr, "未知参数: %s\n", a.c_str());
            Usage();
            return false;
        }
    }
    if (o.frames <= 0 || o.fps <= 0 || o.kbps <= 0) {
        std::fprintf(stderr, "帧数/帧率/码率必须为正\n");
        return false;
    }
    return true;
}

void FillYuv420p(AVFrame* f, int idx, int w, int h) {
    auto clamp_u8 = [](int v) -> uint8_t {
        return static_cast<uint8_t>(v < 0 ? 0 : (v > 255 ? 255 : v));
    };
    /* Y：水平渐变 + 每帧整体平移，制造垂直于扫描方向的运动，避免整帧被判 skip */
    for (int y = 0; y < h; ++y) {
        uint8_t* row = f->data[0] + static_cast<ptrdiff_t>(y) * f->linesize[0];
        for (int x = 0; x < w; ++x) {
            const int ramp = ((x * 255) / (w > 1 ? w - 1 : 1) + idx * 9) & 0xFF;
            row[x] = static_cast<uint8_t>(16 + ramp * 219 / 255);
        }
    }
    /* U/V：低频色块，随时间与位置变化 */
    for (int y = 0; y < h / 2; ++y) {
        uint8_t* du = f->data[1] + static_cast<ptrdiff_t>(y) * f->linesize[1];
        uint8_t* dv = f->data[2] + static_cast<ptrdiff_t>(y) * f->linesize[2];
        for (int x = 0; x < w / 2; ++x) {
            du[x] = clamp_u8(128 + ((x + idx * 4) % 64) - 32);
            dv[x] = clamp_u8(128 - ((y + idx * 3) % 64) + 32);
        }
    }
}

}  // namespace

int main(int argc, char** argv) {
    Options o;
    if (!ParseArgs(argc, argv, o)) return 2;

    const bool is_hevc = (o.codec == "hevc" || o.codec == "h265" || o.codec == "H265");
    const char* encoder_name = is_hevc ? "libx265" : "libx264";

    const AVCodec* codec = avcodec_find_encoder_by_name(encoder_name);
    if (!codec) {
        std::fprintf(stderr, "找不到编码器 %s（本 FFmpeg 构建未包含）\n", encoder_name);
        return 3;
    }

    AVCodecContext* ctx = avcodec_alloc_context3(codec);
    if (!ctx) {
        std::fprintf(stderr, "avcodec_alloc_context3 失败\n");
        return 3;
    }

    ctx->width        = o.width;
    ctx->height       = o.height;
    ctx->time_base    = AVRational{1, o.fps};
    ctx->framerate    = AVRational{o.fps, 1};
    ctx->pix_fmt      = AV_PIX_FMT_YUV420P;          /* libx265 只接受 yuv420p */
    ctx->bit_rate     = static_cast<int64_t>(o.kbps) * 1000;
    ctx->rc_max_rate  = ctx->bit_rate;
    ctx->rc_buffer_size = static_cast<int>(ctx->bit_rate);
    ctx->gop_size     = o.fps;                        /* 1 秒一个关键帧 */
    ctx->max_b_frames = 0;
    ctx->flags       |= AV_CODEC_FLAG_LOW_DELAY;
    ctx->slices       = 1;
    ctx->thread_type  = FF_THREAD_SLICE;              /* 避免帧级多线程引入整帧延迟 */
    ctx->thread_count = 0;

    if (is_hevc) {
        ctx->profile = AV_PROFILE_HEVC_MAIN;
        av_opt_set(ctx->priv_data, "preset", "ultrafast", 0);
        av_opt_set(ctx->priv_data, "tune", "zerolatency", 0);
        av_opt_set(ctx->priv_data, "x265-params", "bframes=0:rc-lookahead=0:slices=1", 0);
    } else {
        ctx->profile = AV_PROFILE_H264_HIGH;
        av_opt_set(ctx->priv_data, "preset", "ultrafast", 0);
        av_opt_set(ctx->priv_data, "tune", "zerolatency", 0);
        av_opt_set(ctx->priv_data, "x264-params", "bframes=0:rc-lookahead=0:slices=1", 0);
    }

    int ret = avcodec_open2(ctx, codec, nullptr);
    if (ret < 0) {
        char buf[AV_ERROR_MAX_STRING_SIZE] = {0};
        av_strerror(ret, buf, sizeof(buf));
        std::fprintf(stderr, "avcodec_open2(%s) 失败: %s\n", encoder_name, buf);
        avcodec_free_context(&ctx);
        return 4;
    }

    std::FILE* fp = std::fopen(o.out.c_str(), "wb");
    if (!fp) {
        std::fprintf(stderr, "无法写入 %s\n", o.out.c_str());
        avcodec_free_context(&ctx);
        return 5;
    }

    AVFrame* frame = av_frame_alloc();
    frame->format = ctx->pix_fmt;
    frame->width  = ctx->width;
    frame->height = ctx->height;
    if (av_frame_get_buffer(frame, 32) < 0) {
        std::fprintf(stderr, "av_frame_get_buffer 失败\n");
        av_frame_free(&frame);
        std::fclose(fp);
        avcodec_free_context(&ctx);
        return 6;
    }

    AVPacket* pkt = av_packet_alloc();

    long long total_bytes = 0;
    int       packets     = 0;
    int       keyframes   = 0;
    double    enc_us_sum  = 0.0;
    long long enc_us_max  = 0;
    int       enc_count   = 0;

    auto drain = [&]() -> bool {
        for (;;) {
            const int r = avcodec_receive_packet(ctx, pkt);
            if (r == AVERROR(EAGAIN) || r == AVERROR_EOF) return true;
            if (r < 0) {
                char buf[AV_ERROR_MAX_STRING_SIZE] = {0};
                av_strerror(r, buf, sizeof(buf));
                std::fprintf(stderr, "receive_packet 失败: %s\n", buf);
                return false;
            }
            std::fwrite(pkt->data, 1, static_cast<size_t>(pkt->size), fp);
            total_bytes += pkt->size;
            ++packets;
            if (pkt->flags & AV_PKT_FLAG_KEY) ++keyframes;
            av_packet_unref(pkt);
        }
    };

    bool ok = true;
    for (int i = 0; i < o.frames && ok; ++i) {
        if (av_frame_make_writable(frame) < 0) { ok = false; break; }
        FillYuv420p(frame, i, o.width, o.height);
        frame->pts = i;
        frame->pict_type = (i == 0) ? AV_PICTURE_TYPE_I : AV_PICTURE_TYPE_NONE;

        const auto t0 = std::chrono::steady_clock::now();
        ret = avcodec_send_frame(ctx, frame);
        if (ret < 0) {
            char buf[AV_ERROR_MAX_STRING_SIZE] = {0};
            av_strerror(ret, buf, sizeof(buf));
            std::fprintf(stderr, "frame %d send_frame 失败: %s\n", i, buf);
            ok = false;
            break;
        }
        ok = drain();
        const auto dt = std::chrono::duration_cast<std::chrono::microseconds>(
                            std::chrono::steady_clock::now() - t0).count();
        enc_us_sum += static_cast<double>(dt);
        if (dt > enc_us_max) enc_us_max = dt;
        ++enc_count;
    }

    if (ok) {
        /* 冲刷：送 NULL 帧，把编码器内部残留全部取出 */
        avcodec_send_frame(ctx, nullptr);
        ok = drain();
    }

    std::fclose(fp);

    const double avg_enc_ms = enc_count > 0 ? (enc_us_sum / enc_count / 1000.0) : 0.0;
    std::printf("encoder=%s\n", encoder_name);
    std::printf("size=%dx%d fps=%d bitrate=%dkbps\n", o.width, o.height, o.fps, o.kbps);
    std::printf("frames_in=%d packets=%d keyframes=%d\n", ok ? o.frames : -1, packets, keyframes);
    std::printf("bytes=%lld avg_pkt_bytes=%lld\n", total_bytes,
                packets > 0 ? total_bytes / packets : 0);
    std::printf("enc_avg_ms=%.2f enc_max_ms=%.2f\n", avg_enc_ms,
                static_cast<double>(enc_us_max) / 1000.0);
    std::printf("out=%s\n", o.out.c_str());

    av_packet_free(&pkt);
    av_frame_free(&frame);
    avcodec_free_context(&ctx);
    return ok ? 0 : 1;
}
