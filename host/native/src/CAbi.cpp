// CAbi.cpp — 通用导出（3 个）。视频/音频的具体实现在 CAbi.Video.cpp / CAbi.Audio.cpp，
// 这样两组可以并行开发而不用碰同一个文件。
#include "CTVEncode.h"
#include "NativeTypes.h"

#include <cstring>

namespace {

void SetErr(char* err, int32_t cap, const char* msg) {
    if (!err || cap <= 0) return;
    strncpy_s(err, static_cast<size_t>(cap), msg, _TRUNCATE);
}

}  // namespace

extern "C" {

uint32_t CTV_CALL ctv_abi_version(void) {
    return CTV_ABI_VERSION;
}

int64_t CTV_CALL ctv_clock_now_ms(void) {
    return ctv::SteadyNowMs();
}

int32_t CTV_CALL ctv_enc_enumerate(CtvEncInfo* arr, int32_t cap) {
    if (cap < 0 || (cap > 0 && arr == nullptr)) return CTV_E_PARAM;

    try {
        const auto list = ctv::ProbeEncoders();
        const int32_t total = static_cast<int32_t>(list.size());
        if (arr != nullptr) {
            const int32_t n = (cap < total) ? cap : total;
            for (int32_t i = 0; i < n; ++i) {
                std::memset(&arr[i], 0, sizeof(CtvEncInfo));
                arr[i].struct_size = sizeof(CtvEncInfo);
                strncpy_s(arr[i].name, sizeof(arr[i].name), list[i].name.c_str(), _TRUNCATE);
                arr[i].codec = list[i].codec;
                arr[i].is_hw = list[i].is_hw ? 1 : 0;
                arr[i].max_w = list[i].max_w;
                arr[i].max_h = list[i].max_h;
            }
        }
        return total;
    } catch (...) {
        return CTV_E_INTERNAL;
    }
}

}  // extern "C"
