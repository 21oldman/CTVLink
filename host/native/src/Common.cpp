// Common.cpp — 全局单调时钟。DLL 内唯一时间源，所有 pts_ms / ts_ms 都来自这里。
#include "NativeTypes.h"

#include <chrono>

namespace ctv {

int64_t SteadyNowMs() {
    using namespace std::chrono;
    static const steady_clock::time_point t0 = steady_clock::now();
    return duration_cast<milliseconds>(steady_clock::now() - t0).count();
}

}  // namespace ctv
