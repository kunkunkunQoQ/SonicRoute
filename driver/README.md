# SonicRoute Virtual Microphone Driver

Windows 虚拟麦克风内核驱动（WDM / PortCls / WaveRT）。它创建一对回环音频端点——
SonicRoute 把手机麦克风的 PCM **渲染**进输入端，任意应用（Discord / OBS / 游戏 /
会议软件）即可从同名捕获端点把它当作电脑麦克风拾取。这是「手机当电脑麦克风」
功能完全自包含所需的最后一块：安装本驱动后，不再依赖 VB-CABLE 等第三方虚拟线缆。

## 架构

```
手机麦克风 ──ADB(PCM)──▶ SonicRoute ──WASAPI 渲染──▶ [SonicRoute Virtual Microphone](播放/渲染端)
                                                              │ 驱动内部回环环形缓冲
                                                              ▼ (loopback.cpp)
                                            [SonicRoute Virtual Microphone](录音/捕获端) ◀── 任意应用拾音
```

- **单设备双端点**：`ROOT\SonicRouteVirtualMic` 枚举出 render + capture 两个端点，
  友好名同为「SonicRoute Virtual Microphone」（录音端在应用麦克风列表里显示干净的名称；
  VB-CABLE 同类产品命名惯例亦如此区分方向）。
- **数据通路**：渲染流把操作系统写出的 PCM 推入环形缓冲（`PushRender`），
  捕获流把环中数据拉入麦克风 DMA 缓冲（`PullCapture`，欠载输出静音、溢出丢弃最旧数据）。
  环为非分页池、自旋锁保护、约 250 ms 深度，仅吸收调度抖动。
- **喂音接口是标准 WASAPI 渲染**——SonicRoute 现有播放管线直接可用，无需自定义
  用户态协议；这也是本驱动与 VB-CABLE/VAC 回退路径共用同一套代码的原因
  （`VirtualMicTargets` 自动配对回环端点并优先选择本驱动）。

与 Iriun Webcam 机制对比：Iriun 的 `iriunaud.sys` 为纯捕获端点，经
`DeviceIoControl` + 共享内存喂音（延迟可再低约 10 ms，但需要自定义用户态协议）。
本驱动取回环模型换取零新增用户态代码与统一回退路径；如需更低延迟，
可在本驱动上追加 IOCTL 直喂接口（见文末「优化路径」）。

## 目录结构

```
driver/
├── README.md                 本文件
├── LICENSE-MIT.txt           基座样本许可（Microsoft Windows-driver-samples，MIT）
├── build.ps1                 WDK 构建入口
└── SonicRouteVirtualMic/     驱动工程（VS + WDK 解决方案）
    ├── SonicRouteVirtualMic.sln
    ├── Package/              打包工程
    └── Source/
        ├── Main/             适配器、WaveRT miniport/流（含回环接线）
        ├── Filters/          端点拓扑/格式表（speaker=渲染、micarray=捕获）
        ├── Utilities/        hw 模拟、loopback.cpp/h（回环环形缓冲，本次新增）
        └── Inc/              公共头
```

## 构建要求

- Visual Studio 2022（含「使用 C++ 的桌面开发」）
- Windows 11 WDK（WindowsDriverModeDriver10.0 工具集）
- 目标：Windows 10 2004+ / Windows 11，x64

```powershell
# 在“x64 Native Tools”或任意已安装 WDK 的环境下：
.\build.ps1                  # 默认 Release|x64
.\build.ps1 -Configuration Debug
```

产物：`SonicRouteVirtualMic\x64\Release\SonicRouteVirtualMic.sys`（及 .inf/.cat）。

## 安装（需管理员；驱动签名）

本驱动未随包签名，测试机须开启测试签名模式（或自行对驱动签名）：

```powershell
# 一次性开启测试签名（需重启）
bcdedit /set testsigning on
# 重启后：
pnputil /add-driver SonicRouteVirtualMic.inf /install
# 或使用 devcon 手工枚举 ROOT 设备（安装包自带 devcon.exe）：
devcon install SonicRouteVirtualMic.inf ROOT\SonicRouteVirtualMic
```

安装后在「声音控制面板」的播放与录音列表各出现一个「SonicRoute Virtual Microphone」。
卸载：`pnputil /delete-driver SonicRouteVirtualMic.inf /uninstall /force`，
或设备管理器中卸载「声音、视频和游戏控制器 → SonicRoute Virtual Microphone」。

## 验证

1. 打开 SonicRoute，连接手机，在设备页点击「手机当麦克风」。
   SonicRoute 自动选中本驱动对（或已安装的 VB-CABLE 等回退对）并开始传输。
2. 在 Discord/OBS/录音机里把麦克风选为「SonicRoute Virtual Microphone」——
   即可拾取手机声音。
3. 无手机流时该端点输出静音（欠载语义），应用侧无杂音。

## 延迟预算（目标路径）

| 环节 | 典型值 |
|---|---|
| 手机采集 + ADB/USB 传输（48 kHz PCM，ultra-low 档） | 5–15 ms |
| SonicRoute 渲染进虚拟设备（WASAPI 事件驱动） | 10–20 ms |
| 驱动回环 + 应用拾音缓冲 | 10–20 ms |
| 端到端（人声可感） | ≈ 25–55 ms |

## 优化路径（未实现，供后续迭代）

- **IOCTL 直喂**（Iriun 式）：在本驱动上暴露 `\\.\SonicRouteVirtualMic` 设备接口 +
  METHOD_BUFFERED IOCTL 环形写入，绕过渲染缓冲，可再降约 10 ms。用户态需新增
  一个内核喂音 sink（对应 `AndroidAudioSession` 的 outputId 分支）。
- **独占模式渲染**：SonicRoute 侧对虚拟设备开 WASAPI 独占，压缩渲染缓冲。

## 来源与许可

改编自 [microsoft/Windows-driver-samples](https://github.com/microsoft/Windows-driver-samples)
`audio/simpleaudiosample`（MIT License，Copyright (c) Microsoft Corporation），
保留原文件头版权申明，完整许可见 `LICENSE-MIT.txt`。改动摘要：

- 新增 `Utilities/loopback.cpp/h`：渲染→捕获回环环形缓冲；
- `minwavertstream.cpp/h`：以回环替换 ToneGenerator（捕获填充）与 SaveData
  （渲染落盘）；移除随之无用的注册表 tone 配置与文件写入生命周期（common.cpp/adapter.cpp）；
- INF/资源/TargetName：设备 `ROOT\SonicRouteVirtualMic`，端点友好名
  「SonicRoute Virtual Microphone」；
- 剥离本功能不需要的样本杂项（tone 参数、捕获落盘）。

**声明**：本驱动源码在无 WDK 的环境中编写，未经编译与真机安装验证；首次构建请以
WDK 编译器告警/错误为准逐项修正，并在测试机验证后再投入使用。
