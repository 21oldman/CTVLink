# 视连 CTVLink

**V1.0.1** · 2026 · Powered by 21oldman with AI

Windows 电脑 → Android TV 局域网投屏。解决有线网络不能投屏电视的问题，不依赖外网、不需要 HDMI 线。

| | |
|---|---|
| 电脑端 | `CTVLink.Host.exe`（.NET 8 + WPF，采集/编码由 C++20 原生 DLL 承担） |
| 电视端 | `CTVLink-TV.apk`（Kotlin，MediaCodec 硬解 + Surface 直渲 + AudioTrack） |
| 协议 | 控制 TCP/JSON · 媒体 UDP 自研分片（视频 FEC+NACK / 音频 PCM 直传） |

## 特性

- **硬件编码**：优先 QSV / NVENC，按本机 GPU 厂商过滤编码器，失败自动回退软件编码
- **硬件解码**：电视端 MediaCodec 表面直渲，不经过 CPU 拷贝
- **低延迟**：无 B 帧、无 lookahead、单帧异步深度，端到端几十毫秒量级
- **弱网对抗**：XOR FEC（每 8 片 1 个修复片）+ NACK 重传（30ms 一轮、每轮最多 64 片）
- **自适应码率**：按丢包、延迟、解码队列深度自动降档，阶梯 4K → 360p
- **场景切换检测**：镜头切换时主动插 IDR，避免切换瞬间糊成一片
- **音画同步**：视频按到达节奏播、音频独立播放，固定偏差由滑块手动校准

## 组成

```
host/       电脑端：src/（WPF + Core + Protocol）· native/（C++ 采集编码 DLL）
client/     电视端：core/（纯 JVM 可测算法）· app/（Android 壳 + 解码渲染）
branding/   应用图标源文件
```

## 构建

### 电脑端

需要 .NET 8 SDK、Visual Studio 2022（C++ 工作负载）、FFmpeg 开发包。

```bash
# FFmpeg 开发包放在 host/third_party/ffmpeg/（体积大，不入库）
dotnet build host/src/CTVLink.Host/CTVLink.Host.csproj -c Release
```

产物在 `host/src/CTVLink.Host/bin/Release/net8.0-windows/`。

### 电视端

需要 Android SDK、JDK 17、Gradle 8.9。

```bash
cd client
gradle assembleDebug
```

产物在 `client/app/build/outputs/apk/debug/app-debug.apk`（仓库里已附带一份编译好的）。

### 安装包

需要 WiX Toolset 5：

```bash
dotnet tool install --global wix --version 5.0.2
wix build installer/CTVLink.wxs -d SourceDir=<产物目录> -arch x64 -o CTVLink-Setup.msi
```

## 使用

1. 电视和电脑接同一个局域网
2. 电视端安装并打开 `CTVLink-TV.apk`，记下屏幕上显示的 IP
3. 电脑端打开 `CTVLink.Host.exe`，在设备列表里选电视，点「投屏」
4. 投屏中可在「设置」里调分辨率/帧率/码率（**停止投屏后修改才生效**，投屏中设置项会锁定）

## 默认配置

| 项 | 值 | 说明 |
|---|---|---|
| 编码器 | 自动（H.264 优先） | 实测 QSV 上 H.264 画质优于 HEVC，且 HEVC 下电视解码队列长期偏高 |
| 分辨率 | 自动（按电视能力） | 起点取电视上报的最大分辨率，之后按网络自适应降档 |
| 帧率 | 60fps | 自适应只能降、不能升过用户设定值 |
| 码率 | 20000kbps | 切换分辨率时会自动匹配（4K 40000 / 1080p 20000 / 720p 14000 …） |

## 已知限制

- 只支持局域网，不支持跨网段
- 电视端需要 Android 7.0+ 且支持 H.264 硬解（HEVC 可选）
- 4K 需要电视支持对应分辨率的硬解，否则自适应会降到 1080p
- 音频为 AAC 立体声，不做多声道
- 静态画面会被采集端判重跳过（`recv` 掉到 0 属正常，画面静止时不需要编码）

## 下载

编译好的安装包和 APK 见 [Releases](https://github.com/21oldman/CTVLink/releases)。

## 许可证

[Apache License 2.0](LICENSE)

第三方组件（FFmpeg 等）遵循其各自许可证，详见 [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)。
