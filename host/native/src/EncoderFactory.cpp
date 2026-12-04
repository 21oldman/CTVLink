// EncoderFactory.cpp — 编码实现工厂。实现体在 EncoderFfmpeg.cpp，这里只做异常隔离。
#include "NativeTypes.h"
#include "EncoderFfmpegInternal.h"

namespace ctv {

IFrameEncoder* CreateFfmpegEncoder() {
    try {
        return CreateFfmpegEncoderImpl();
    } catch (...) {
        return nullptr;  // 异常绝不穿出
    }
}

}  // namespace ctv
