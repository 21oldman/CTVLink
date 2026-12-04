// EncoderFfmpegInternal.h — 编码组内部接口（不导出、不进 C ABI）。
// 只用于让 EncoderFactory.cpp 与 EncoderFfmpeg.cpp 解耦：工厂不认识具体实现。
#ifndef CTV_ENCODER_FFMPEG_INTERNAL_H
#define CTV_ENCODER_FFMPEG_INTERNAL_H

#include "NativeTypes.h"

namespace ctv {

/* 返回 nullptr 表示本机 FFmpeg 未链接或内存不足。调用方负责 delete。 */
IFrameEncoder* CreateFfmpegEncoderImpl();

}  // namespace ctv

#endif /* CTV_ENCODER_FFMPEG_INTERNAL_H */
