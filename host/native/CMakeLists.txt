cmake_minimum_required(VERSION 3.20)
project(CTVEncode LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

# 产物统一落到 out/bin/<Config>/，csproj 按此路径引用，双方都不许改
set(CMAKE_RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/$<CONFIG>")
set(CMAKE_LIBRARY_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/$<CONFIG>")
set(CMAKE_ARCHIVE_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/lib/$<CONFIG>")

if(NOT DEFINED FFMPEG_ROOT)
    set(FFMPEG_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/../third_party/ffmpeg")
endif()
file(TO_CMAKE_PATH "${FFMPEG_ROOT}" FFMPEG_ROOT)

set(CTV_HAVE_FFMPEG FALSE)
if(EXISTS "${FFMPEG_ROOT}/include/libavcodec/avcodec.h" AND EXISTS "${FFMPEG_ROOT}/lib/avcodec.lib")
    set(CTV_HAVE_FFMPEG TRUE)
    message(STATUS "FFmpeg found at ${FFMPEG_ROOT}")
else()
    message(WARNING "FFmpeg dev libs NOT found at ${FFMPEG_ROOT} — 编码功能将不可用，仅可编译桩")
endif()

# WGC 的访问违规需要 SEH 壳（__try/__except）。
# 注意：CMake 默认往 CMAKE_CXX_FLAGS 塞 /EHsc，必须在这里全局替换成 /EHa，
# 否则 target_compile_options 里的 /EHa 会和默认的 /EHsc 同时出现在命令行，
# 编译器实际仍按 /EHsc 处理，报 C2712「无法在要求对象展开的函数中使用 __try」。
if(MSVC)
    string(REPLACE "/EHsc" "/EHa" CMAKE_CXX_FLAGS "${CMAKE_CXX_FLAGS}")
endif()

# 源文件用 GLOB 收集：任何 Agent 新增 .cpp 都不需要改本文件（避免并行冲突）
file(GLOB_RECURSE CTV_SOURCES CONFIGURE_DEPENDS
    "${CMAKE_CURRENT_SOURCE_DIR}/src/*.cpp")

add_library(CTVEncode SHARED ${CTV_SOURCES})

target_include_directories(CTVEncode PUBLIC "${CMAKE_CURRENT_SOURCE_DIR}/include")

# C++/WinRT 投影头（WGC 需要）。优先用 CMake 探测到的 Windows SDK，取最新版本。
if(NOT CPPWINRT_INCLUDE_DIR)
    file(GLOB _CPPWINRT_CANDIDATES
        "C:/Program Files (x86)/Windows Kits/10/Include/*/cppwinrt")
    if(_CPPWINRT_CANDIDATES)
        list(SORT _CPPWINRT_CANDIDATES)
        list(GET _CPPWINRT_CANDIDATES -1 CPPWINRT_INCLUDE_DIR)
    endif()
endif()
if(CPPWINRT_INCLUDE_DIR)
    message(STATUS "C++/WinRT headers: ${CPPWINRT_INCLUDE_DIR}")
    target_include_directories(CTVEncode PRIVATE "${CPPWINRT_INCLUDE_DIR}")
else()
    message(WARNING "未找到 C++/WinRT 头文件，WGC 采集将不可用（自动降级 DXGI）")
endif()
target_compile_definitions(CTVEncode PRIVATE CTVENC_BUILD_DLL UNICODE _UNICODE NOMINMAX WIN32_LEAN_AND_MEAN)
target_compile_options(CTVEncode PRIVATE /utf-8 /W3 /permissive- /EHa /MP)

target_link_libraries(CTVEncode PRIVATE
    d3d11 dxgi d3dcompiler
    ole32 oleaut32 uuid
    winmm
    # Windows Runtime：WGC（Windows.Graphics.Capture）需要
    windowsapp)

if(CTV_HAVE_FFMPEG)
    target_include_directories(CTVEncode PRIVATE "${FFMPEG_ROOT}/include")
    target_link_directories(CTVEncode PRIVATE "${FFMPEG_ROOT}/lib")
    target_link_libraries(CTVEncode PRIVATE avcodec avutil swscale)
    target_compile_definitions(CTVEncode PRIVATE CTV_HAVE_FFMPEG=1)

    # 只拷运行时真正用到的 FFmpeg DLL。
    # avfilter(37MB) / avformat(23MB) / avdevice 一个都用不上 ——
    # 实测 avcodec 只依赖 avutil + swresample，swscale 只依赖 avutil。
    file(GLOB FF_RUNTIME_DLLS
        "${FFMPEG_ROOT}/bin/avcodec-*.dll"
        "${FFMPEG_ROOT}/bin/avutil-*.dll"
        "${FFMPEG_ROOT}/bin/swscale-*.dll"
        "${FFMPEG_ROOT}/bin/swresample-*.dll")
    if(FF_RUNTIME_DLLS)
        add_custom_command(TARGET CTVEncode POST_BUILD
            COMMAND ${CMAKE_COMMAND} -E copy_if_different ${FF_RUNTIME_DLLS} "$<TARGET_FILE_DIR:CTVEncode>"
            COMMENT "Copying FFmpeg runtime DLLs (trimmed)")
    endif()
endif()

# 冒烟测试程序：tools/smoke/ 下每个 .cpp 自动生成一个同名 exe。
# 用 GLOB 而不是逐个 if(EXISTS)：新增验证程序（SmokeAudio 等）不需要再改本文件，
# 避免并行开发时多人改同一个 CMakeLists 产生冲突。
file(GLOB CTV_SMOKE_SOURCES CONFIGURE_DEPENDS
    "${CMAKE_CURRENT_SOURCE_DIR}/tools/smoke/*.cpp")

foreach(SMOKE_SRC ${CTV_SMOKE_SOURCES})
    get_filename_component(SMOKE_NAME "${SMOKE_SRC}" NAME_WE)
    add_executable(${SMOKE_NAME} "${SMOKE_SRC}")
    target_include_directories(${SMOKE_NAME} PRIVATE
        "${CMAKE_CURRENT_SOURCE_DIR}/include"
        "${CMAKE_CURRENT_SOURCE_DIR}/src")
    target_compile_options(${SMOKE_NAME} PRIVATE /utf-8 /W3 /EHa)
    target_link_libraries(${SMOKE_NAME} PRIVATE CTVEncode)
    # 冒烟程序直接调 libavcodec（不经过 IFrameEncoder），需要 FFmpeg 的 include 与 import 库
    if(CTV_HAVE_FFMPEG)
        target_include_directories(${SMOKE_NAME} PRIVATE "${FFMPEG_ROOT}/include")
        target_link_directories(${SMOKE_NAME} PRIVATE "${FFMPEG_ROOT}/lib")
        target_link_libraries(${SMOKE_NAME} PRIVATE avcodec avutil swscale)
    endif()
endforeach()
