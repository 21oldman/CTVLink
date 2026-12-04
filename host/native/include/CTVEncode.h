/*
 * CTVEncode.h — CTVLink 原生采集/编码层 C ABI
 *
 * 设计约束（违反即为缺陷）：
 *  1. 全部 extern "C" + __cdecl，C# 侧 DllImport 用 CallingConvention.Cdecl。
 *  2. 本 DLL 不跨边界分配内存，因此没有 ctv_free。所有输出指针指向内部复用缓冲。
 *  3. 句柄非线程安全：一个句柄只允许一个线程使用。视频/音频句柄互不共享状态，可并行。
 *  4. 只用返回值报错，C++ 异常不得穿出任何导出函数。
 *  5. 每个 struct 首字段为 struct_size，由调用方填 sizeof；新增字段只能追加到尾部。
 *
 * 版本：0x00010000
 */

#ifndef CTVENCODE_H
#define CTVENCODE_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#if defined(_WIN32)
#  ifdef CTVENC_BUILD_DLL
#    define CTV_API __declspec(dllexport)
#  else
#    define CTV_API __declspec(dllimport)
#  endif
#else
#  define CTV_API
#endif

#define CTV_CALL __cdecl
#define CTV_ABI_VERSION 0x00010000u

/* ---- 错误码 ---- */
#define CTV_OK              0
#define CTV_E_PARAM        (-1)   /* 参数非法 */
#define CTV_E_DEVICE       (-2)   /* 采集/音频设备不可用 */
#define CTV_E_ENCODER      (-3)   /* 编码器创建或运行失败 */
#define CTV_E_MEMORY       (-4)   /* 内存不足 */
#define CTV_E_STATE        (-5)   /* 状态不允许（如未 capture 就 encode） */
#define CTV_E_UNSUPPORTED  (-6)   /* 平台能力缺失 */
#define CTV_E_INTERNAL     (-9)   /* 兜底异常 */

/* ---- 返回码（capture/encode/read） ---- */
#define CTV_R_ERROR        (-1)
#define CTV_R_NONE          0     /* 无新数据 */
#define CTV_R_OK            1     /* 有新数据 */

typedef struct CtvEncoder CtvEncoder;   /* 不透明 */
typedef struct CtvAudio   CtvAudio;     /* 不透明 */

/* ============================ 视频 ============================ */

typedef struct CtvEncConfig {
    uint32_t struct_size;        /* = sizeof(CtvEncConfig) */
    int32_t  adapter_index;      /* -1 = 自动；否则 DXGI 适配器序号 */
    uint32_t output_index;       /* 第几个显示器输出 */
    int32_t  width;              /* 目标编码宽，可与源不同（GPU 缩放） */
    int32_t  height;
    int32_t  fps;
    int32_t  codec;              /* 1=H264  2=HEVC */
    int32_t  bitrate_kbps;
    int32_t  quality;            /* 0=速度 1=平衡 2=质量 */
    int32_t  gop;                /* 0 → 默认 fps（1 秒关键帧间隔） */
    int32_t  slices;             /* 0 → 自动（1080p:1, 1440p:2, 4K:4~8） */
    int32_t  keep_aspect;        /* 0=拉伸  1=保持比例加黑边 */
    char     encoder_name[32];   /* ""=按优先级探测；否则 pin，如 "hevc_nvenc" */

    /* ---- v2 追加字段（靠 struct_size 做版本兼容，旧调用方不传即为 0）---- */
    int32_t  capture_backend;    /* 0=自动(WGC→DXGI→GDI) 1=仅WGC 2=仅DXGI 3=仅GDI */
    int64_t  window_handle;      /* 0=整屏；否则 HWND，仅 WGC 支持窗口捕获 */
} CtvEncConfig;

typedef struct CtvEncInfo {
    uint32_t struct_size;        /* = sizeof(CtvEncInfo) */
    char     name[32];           /* 如 "hevc_nvenc" */
    int32_t  codec;              /* 1=H264 2=HEVC */
    int32_t  is_hw;              /* 1=硬件 0=软件 */
    int32_t  max_w;
    int32_t  max_h;
} CtvEncInfo;

typedef struct CtvPacket {
    uint32_t struct_size;        /* = sizeof(CtvPacket) */
    uint32_t flags;              /* 见 CTV_PKT_* */
    const uint8_t* data;         /* Annex-B 码流；有效期见条款 2 */
    int32_t  size;
    int32_t  is_key;
    int64_t  pts_ms;             /* 采集时刻，DLL 单调时钟毫秒 */
    int32_t  enc_ms;             /* 本次编码耗时（毫秒） */
    int32_t  reserved;
} CtvPacket;

#define CTV_PKT_KEYFRAME 0x1u

/* ============================ 音频 ============================ */

typedef struct CtvAudioConfig {
    uint32_t struct_size;        /* = sizeof(CtvAudioConfig) */
    int32_t  sample_rate;        /* 必须 48000 */
    int32_t  channels;           /* 必须 2 */
    int32_t  bits;               /* 必须 16 */
    int32_t  packet_ms;          /* 5 → 每包 240 帧 = 960 字节 */
} CtvAudioConfig;

typedef struct CtvAudioBlock {
    uint32_t struct_size;        /* = sizeof(CtvAudioBlock) */
    uint32_t flags;              /* 保留，恒 0 */
    const uint8_t* data;         /* PCM s16le 交织；有效期见条款 2 */
    int32_t  size;               /* 字节数 */
    uint32_t sample_offset;      /* 自首次 read 起的累计样点（按帧计，含左右） */
    int64_t  ts_ms;              /* 本包首样点采集时刻，与视频同一时钟域 */
} CtvAudioBlock;

/* ============================ 导出函数（17） ============================ */

/* -- 通用 -- */
CTV_API uint32_t CTV_CALL ctv_abi_version(void);
CTV_API int64_t  CTV_CALL ctv_clock_now_ms(void);
/* 枚举可用编码器。arr 可为 NULL 表示只查询数量。返回总数（可能 > cap，表示被截断）。 */
CTV_API int32_t  CTV_CALL ctv_enc_enumerate(CtvEncInfo* arr, int32_t cap);

/* -- 视频 -- */
CTV_API CtvEncoder* CTV_CALL ctv_enc_create(const CtvEncConfig* cfg, char* err, int32_t errcap);
/* 抓一帧。1=有新帧 0=画面无变化/超时 -1=采集失效，需调用 reset_capture */
CTV_API int32_t CTV_CALL ctv_enc_capture(CtvEncoder* e, int32_t timeout_ms);
/* 把已抓取帧送入编码器。1=产出至少一个包 0=无 -1=错误 */
CTV_API int32_t CTV_CALL ctv_enc_encode(CtvEncoder* e);
/* 取一个编码包。1=有 0=无 */
CTV_API int32_t CTV_CALL ctv_enc_read(CtvEncoder* e, CtvPacket* out);
CTV_API int32_t CTV_CALL ctv_enc_reconfigure(CtvEncoder* e, const CtvEncConfig* cfg);
CTV_API int32_t CTV_CALL ctv_enc_force_keyframe(CtvEncoder* e);
/* 仅重建 Desktop Duplication（分辨率变更/安全桌面返回后）。回填新尺寸。 */
CTV_API int32_t CTV_CALL ctv_enc_reset_capture(CtvEncoder* e, int32_t* w, int32_t* h);
/* which: 0=capture_us 1=convert_us 2=encode_us */
CTV_API int64_t CTV_CALL ctv_enc_stats(CtvEncoder* e, int32_t which);
CTV_API void    CTV_CALL ctv_enc_destroy(CtvEncoder* e);

/* -- 音频 -- */
CTV_API CtvAudio* CTV_CALL ctv_audio_create(const CtvAudioConfig* cfg, char* err, int32_t errcap);
/* 1=有数据 0=超时 -1=设备丢失（需 restart 或重建） */
CTV_API int32_t CTV_CALL ctv_audio_read(CtvAudio* a, CtvAudioBlock* out, int32_t timeout_ms);
CTV_API int32_t CTV_CALL ctv_audio_restart(CtvAudio* a);
/* 采集侧当前缓冲水位（毫秒），用于诊断与 pad 估算 */
CTV_API int32_t CTV_CALL ctv_audio_latency_ms(CtvAudio* a);
CTV_API void    CTV_CALL ctv_audio_destroy(CtvAudio* a);

#ifdef __cplusplus
} /* extern "C" */
#endif

#endif /* CTVENCODE_H */
