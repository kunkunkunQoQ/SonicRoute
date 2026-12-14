<!-- Generated from docs/readme/shared.json, docs/readme/locales/zh-CN.json, and docs/readme/releases/v2.02.json. Run node docs/readme/generate.cjs after editing. -->
<!-- AI / LLM Context: https://github.com/kunkunkunQoQ/SonicRoute/wiki/AI -->
# 🎧 音跃 SonicRoute 2.02

**简体中文** | [English](README.en.md) | [繁體中文](README.zh-TW.md) | [日本語](README.ja.md) | [한국어](README.ko.md) | [Deutsch](README.de.md) | [Français](README.fr.md) | [Español](README.es.md) | [Русский](README.ru.md) | [🤖 AI](README.ai.md)

[![版本：v2.02](https://img.shields.io/static/v1?label=%E7%89%88%E6%9C%AC&message=v2.02&color=34A853&logo=github&logoColor=white)](docs/release-v2.02.md) [![许可证：GPL-3.0-only](https://img.shields.io/static/v1?label=%E8%AE%B8%E5%8F%AF%E8%AF%81&message=GPL-3.0-only&color=blue)](LICENSE) [![系统：Windows 10 | 11](https://img.shields.io/static/v1?label=%E7%B3%BB%E7%BB%9F&message=Windows+10+%7C+11&color=blue)](https://github.com/kunkunkunQoQ/SonicRoute) [![架构：x64 | ARM64](https://img.shields.io/static/v1?label=%E6%9E%B6%E6%9E%84&message=x64+%7C+ARM64&color=orange)](https://github.com/kunkunkunQoQ/SonicRoute/releases) [![下载量](https://img.shields.io/github/downloads/kunkunkunQoQ/SonicRoute/total?color=blue&label=%E4%B8%8B%E8%BD%BD%E9%87%8F)](https://github.com/kunkunkunQoQ/SonicRoute/releases) [![在爱发电赞助](https://img.shields.io/static/v1?label=&message=%E5%9C%A8%E7%88%B1%E5%8F%91%E7%94%B5%E8%B5%9E%E5%8A%A9&color=946CE6&logo=afdian&logoColor=white)](https://afdian.com/a/koukou021)

# 分支版本需知
该版本新增「连接手机后，把手机麦克风作为电脑麦克风输入」功能。电脑端可独立工作（ADB 路径，不依赖手机 App）；同时打通 SRAP App 通道，使已配对手机经 App 也能共享麦克风。手机拾音写入虚拟回环线缆的播放端，Windows 与任意录音软件（会议、直播、录音机）从同名捕获端拾取，等效于一台虚拟麦克风。

**让每个应用的声音从你选的设备播放。**

SonicRoute 是一款常驻 Windows 通知区域的音频工具。你可以让音乐从音箱播放、通话走耳机，也可以让同一个应用同时在多个设备上播放。

📥 [GitHub 发行页](https://github.com/kunkunkunQoQ/SonicRoute/releases) · [选择版本](#downloads) · [快速上手](#quick-start) · [使用指南](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97) · [社区讨论](https://github.com/kunkunkunQoQ/SonicRoute/discussions) · [支持 SonicRoute](https://afdian.com/a/koukou021)

Windows 10 2004+ / Windows 11 · x64 / ARM64（实验版） · 九种语言 · [GPL-3.0](LICENSE)

<a name="interface-preview"></a>

<table width="100%">
<tr>
<th scope="col" width="50%">快速面板 · 选择电脑与手机应用的播放输出</th>
<th scope="col" width="50%">应用路由画布 · 主输出与附加转发</th>
</tr>
<tr>
<td width="50%" valign="top"><a href="docs/images/quick-panel-output-v2.00.gif"><img src="docs/images/quick-panel-output-v2.00.gif" width="100%" alt="在快速面板中展开电脑和手机应用，选择各自的播放输出。"></a></td>
<td width="50%" valign="top"><a href="https://raw.githubusercontent.com/wiki/kunkunkunQoQ/SonicRoute/images/routing-canvas-v2.00.png"><img src="docs/images/routing-canvas-v2.00-preview.png" width="100%" alt="SonicRoute 2.00 的应用路由画布。实线连接主播放设备，虚线连接附加输出。"></a></td>
</tr>
</table>

<a name="downloads"></a>

## 🚀 下载与开始使用

**v2.02** · [更新说明](docs/release-v2.02.md) · [GitHub 发行页](https://github.com/kunkunkunQoQ/SonicRoute/releases)

v2.02 提供 **Full** 和 **Lite** 两种便携版。需要 Windows Link、蓝牙接收、Android 互联或 AirPlay 接收，请选 Full。只管理电脑音频，可选 Lite。请按电脑的处理器架构选择 x64 或 ARM64。

| 版本或渠道 | 下载 | 安装与运行 |
|---|---|---|
| ⭐ Full（电脑音频、Windows Link、蓝牙、Android 和 AirPlay） | [`SonicRoute-v2.02-x64.exe`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-v2.02-x64.exe)<br>[`SonicRoute-v2.02-arm64.exe`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-v2.02-arm64.exe) | 单个 EXE，内置 .NET 10 Native AOT 运行时，无需另行安装 .NET 运行时。 |
| ⚡ Lite（仅电脑音频） | [`SonicRoute-v2.02-Lite-x64.exe`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-v2.02-Lite-x64.exe)<br>[`SonicRoute-v2.02-Lite-arm64.exe`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-v2.02-Lite-arm64.exe) | 单个 EXE，内置 .NET 10 Native AOT 运行时，无需另行安装 .NET 运行时。 |
| 🔄 **Microsoft Store** | [Full](https://apps.microsoft.com/detail/9NQZGRTPM1NT) / [Lite](https://apps.microsoft.com/detail/9N37LQ8SMLF6) | 通过 Microsoft Store 单独安装和更新，在架版本以商店页面为准。 |

📱 **SonicRoute Android App（可选）。** 连接电脑不强制安装手机端 App，Windows Full 可直接通过 USB 或无线调试（ADB）互联；安装后除局域网免调试配对外，也可在手机上独立为应用设置播放设备（切换第三方应用需 Shizuku 或 Root 权限）。 [Android App 下载页](https://github.com/kunkunkunQoQ/SonicRoute-App/releases) · [安装说明](https://github.com/kunkunkunQoQ/SonicRoute-App/blob/main/README.md#install)

> [!NOTE]
> 桌面版支持 Windows 10 2004（内部版本 19041）及更新版本，包括 Windows 11。逐进程音频转发取决于 Windows 在运行时能否启动捕获并返回 PCM 音频。

<a name="quick-start"></a>

### 🏁 快速上手

1. **启动程序。** 运行与电脑架构匹配的 EXE。双击通知区域的 SonicRoute 图标打开主窗口。
2. **选择播放设备。** 打开「应用」页，选择正在播放声音的应用。拖动实线，将它连到要用的主播放设备。点击「+」可添加转发，再单独调节每路的音量和静音。
3. **用滚轮调节声音。** 将指针移到托盘图标上，滚动调节当前应用的音量，按住 Alt 滚动切换该应用的输出，按住 Shift 滚动调节系统默认播放设备的音量。默认优先控制最近在前台使用且有音频会话的应用。

## ✨ 主要功能

- **在快速面板选择要捕获的应用声音。** 展开目标电脑应用的设备列表，按住 `Ctrl` 单击另一台播放设备，就能让该应用同时从两处播放。在设置中启用「麦克风选项」和「在快速面板显示麦克风」后，还能在同一行选择应用使用的麦克风。
- **按转发输出保存音量设置。** 画布上可拖动实线切换主输出，点「+」添加转发。音量、静音状态和音量上限按应用与输出设备分别保存。右键单击该路转发的音量滑块，可将上限设为 1%–300%。
- **查看和调节应用音量。** 快速面板的电平表会显示哪些应用正在发声。拖动滑块可单独调节应用音量，也可在托盘图标上滚动滚轮调节当前应用。用全局快捷键可将所有麦克风静音或恢复。
- **让常用操作自动执行。** 从 6 种触发条件和 39 种操作中组合规则，例如在游戏启动时切换到耳机并调节音量。也可用 `sr` 从命令行执行已保存的规则。
- **连接 Windows 电脑、蓝牙、Android 或接收 AirPlay（Full）。** Windows Link 支持在同一局域网内配对另一台 Full 电脑，双向共享应用或整机声音与传收文件及文件夹（不含窗口或屏幕共享）。蓝牙接收可接入已配对手机或音源的 A2DP 音频（Windows 10 2004+）。无需安装手机端 App，Full 可直接通过已授权的 USB 或无线调试（ADB）实现手机音频接管、独立应用虚拟屏、文件传输与剪贴板同步；也可搭配可选的 SonicRoute Android App 局域网配对双向传声或查看授权投屏，并在手机独立切换应用输出（需 Shizuku 或 Root 权限）。Full 同时支持接收 Apple 设备的 AirPlay 音频和屏幕镜像。

## 🎮 使用场景

例如，为游戏启动和退出分别设置规则，让 Windows 随游戏切换播放设备。 [配置自动化](https://github.com/kunkunkunQoQ/SonicRoute/wiki/04-%E8%87%AA%E5%8A%A8%E5%8C%96%E8%A7%84%E5%88%99)

| 场景 | 可以这样做 |
|---|---|
| 🎮 **游戏声音盖过队友的语音** | 单独调高 Discord 或 YY 的音量，或调低游戏音量。也可以让游戏和语音分别使用不同的播放设备。 |
| 🎵 **玩游戏时听音乐或看视频** | 让音乐从音箱播放、游戏从耳机播放。需要调整某个应用时，可在快速面板中直接选择它。 |
| ⚡ **启动游戏时要切换好几项设置** | 为游戏启动设置一条规则：切换到耳机、将音量设为 40%、打开语音软件。再为游戏退出设置一条切回音箱的规则。 |
| 🎙️ **通话中需要暂时关闭麦克风** | 默认按 Ctrl+Shift+N 可将所有麦克风静音，再按一次恢复。开启常驻屏幕提示后，静音期间可随时查看状态。 |
| 📹 **用 OBS 直播游戏或录制教程** | 将游戏和聊天分配给不同的物理或虚拟输出设备，再在 OBS 中选择要录制的音频源。 |
| 📱 **在电脑上听手机音频或操作手机应用** | 无需安装手机端 App，Full 可直接通过 ADB 接管手机声音、传输文件，或在独立虚拟屏中用鼠标、手柄操作手机应用；也可与可选的 SonicRoute Android App 在同一局域网配对双向传声和看画面。需要时，Android App 还能在手机上独立为各个应用设置播放设备。 |

### ⚡ 从命令行执行规则

首次启动 SonicRoute 后，关闭并重新打开终端，即可使用 `sr` 按名称或 ID 执行规则。它通过命名管道连接正在运行的 SonicRoute，可用于脚本、AutoHotkey 或 Stream Deck。如果 SonicRoute 尚未运行，命令会返回错误。详见[常见问题](https://github.com/kunkunkunQoQ/SonicRoute/wiki/06-%E5%B8%B8%E8%A7%81%E9%97%AE%E9%A2%98)。

```powershell
# 触发指定自动化规则（需 SonicRoute 正在运行）
sr "规则名称或 ID"
```

## ❓ 常见问题

**退出 SonicRoute 后，设备选择和应用音量还会保留吗？**

Windows 会保留应用的主播放设备、录音设备以及现有音频会话的音量。要同时在多个设备上播放，或使用快捷键、托盘控制、自动化、手机音频、屏幕镜像和剪贴板同步，需要保持 SonicRoute 运行。

**各版本需要安装哪种运行库？**

Full 和 Lite 的便携包内置 .NET 10 Native AOT 运行时，无需额外安装 .NET 运行时。Microsoft Store 版通过商店独立安装和更新。

**SonicRoute 在后台运行时会持续占用 CPU 吗？**

Windows 版 v2.02 实测，托盘待机时 CPU 占用约 0%。打开快速面板时，Full 和 Lite 分别使用约 24 MB 和 21 MB 内存。数字回采实测：把声音转发到 Windows 输出设备约需 47–50 毫秒（不含扬声器或蓝牙声学延迟）。 [完整实测](docs/performance/README.md)

**使用 ADB 时，怎样调节从 Android 手机传到电脑的声音延迟？**

在 Full 中通过 ADB 连接手机后，打开设备页的音频设置。默认选项是「平衡」。想缩短延迟可试「超低延迟」，如果声音时断时续，可切换到「稳定」。默认使用 Opus，需要未压缩音频时可选 Raw PCM。设置按手机保存，下次开始传输时生效。

## 🆕 v2.02 更新要点

**Windows Link、蓝牙音频接收与配置迁移**。Full 支持局域网电脑互联及蓝牙 A2DP 接收。Full 与 Lite 增加背景裁切、界面动效和可携带背景图片的配置备份。详见[版本历史](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2)。

<details>
<summary>v2.01</summary>

**共享音频转发优化、回环兼容与 Android 双通道协同**

Full 和 Lite 重构共享 WASAPI 转发与时钟恢复管线：优先通过 `IAudioClient3` 协商共享周期并支持常规流回退，使用池化 PCM、浮点立体声重采样及基于捕获 QPC、`IAudioClock` 与队列水位的漂移校正，并允许故障输出独立恢复。逐进程音频回环捕获由 Windows Build 20348 放宽至从 Windows 10 2004（内部版本 19041）起按运行时实际激活与 PCM 返回判定可用性，取消虚拟回环客户端引擎自动转换并在 16 位 PCM 被拒时自动回退至 32 位浮点立体声转换。

Full 统一同一手机的 ADB 与 SonicRoute Android App 通道管理，新增连接模式切换、实时设备能力视图与协同共享声音（ADB 音频捕获受限时可通过已绑定的手机 App 协同共享，同时保留 ADB 虚拟屏与输入），并动态同步手机“收听电脑声音”可用状态。同时扩展 Android 辅助组件的音视频与有线/USB 输出回退，改进 H.264/HEVC 重配重置、原生触控映射、视频窗失焦按键释放、跨通道图标保留及按设备兼容性日志导出。详见[版本历史](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2)。

</details>

## 📚 使用文档

| 想了解什么 | 文档 |
|---|---|
| 安装、面板与常见操作 | [使用指南](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97) · [功能特性](https://github.com/kunkunkunQoQ/SonicRoute/wiki/02-%E5%8A%9F%E8%83%BD%E7%89%B9%E6%80%A7) · [设备互联](https://github.com/kunkunkunQoQ/SonicRoute/wiki/10-%E8%AE%BE%E5%A4%87%E4%BA%92%E8%81%94) |
| 默认按键、录制与作用范围 | [快捷键](https://github.com/kunkunkunQoQ/SonicRoute/wiki/03-%E5%BF%AB%E6%8D%B7%E9%94%AE) |
| 触发条件、多步操作与脚本调用 | [自动化规则](https://github.com/kunkunkunQoQ/SonicRoute/wiki/04-%E8%87%AA%E5%8A%A8%E5%8C%96%E8%A7%84%E5%88%99) · [命令行](https://github.com/kunkunkunQoQ/SonicRoute/wiki/05-%E5%91%BD%E4%BB%A4%E8%A1%8C%E6%89%A7%E8%A1%8C%E8%A7%84%E5%88%99) |
| 安装与功能排障 | [常见问题](https://github.com/kunkunkunQoQ/SonicRoute/wiki/06-%E5%B8%B8%E8%A7%81%E9%97%AE%E9%A2%98) |
| 源码、构建与版本记录 | [技术实现](https://github.com/kunkunkunQoQ/SonicRoute/wiki/07-%E6%8A%80%E6%9C%AF%E5%AE%9E%E7%8E%B0) · [版本相关](https://github.com/kunkunkunQoQ/SonicRoute/wiki/08-%E7%89%88%E6%9C%AC%E7%9B%B8%E5%85%B3) · [版本历史](https://github.com/kunkunkunQoQ/SonicRoute/wiki/09-%E7%89%88%E6%9C%AC%E5%8E%86%E5%8F%B2) |

> [!TIP]
> **供 AI 助手查阅的项目索引**：使用 Cursor、Copilot、ChatGPT 或 Claude 排查问题或编写脚本时，可先提供 [README.ai.md](README.ai.md)，其中整理了主要功能的实现位置、命令参数和排查步骤。

## 📌 后续计划

- **使用体验与交互。** 计划持续优化整体使用体验并改善操作交互，让日常使用更加流畅顺手。
- **开发节奏公告（2026-12-06）。** 因学业与考试安排，近期更新暂时放缓，预计于 2027 年 1 月中旬恢复正常迭代；项目不会停止维护，后续更新频率将视个人时间与精力安排，详见 [GitHub Issues (#14)](https://github.com/kunkunkunQoQ/SonicRoute/issues/14)。

[提交建议或问题](https://github.com/kunkunkunQoQ/SonicRoute/issues/new/choose) · [社区讨论](https://github.com/kunkunkunQoQ/SonicRoute/discussions)。

## 💖 支持 SonicRoute

SonicRoute 的 Windows 版和安卓版都免费开源。如果它帮你省去了反复打开声音设置的麻烦，欢迎通过[爱发电](https://afdian.com/a/koukou021)请作者喝杯咖啡，支持后续开发。

你也可以在 GitHub 点个 Star，或把 SonicRoute 推荐给朋友。遇到问题时，请到 [Windows](https://github.com/kunkunkunQoQ/SonicRoute/issues) 或 [Android](https://github.com/kunkunkunQoQ/SonicRoute-App/issues) 问题区留下设备型号和复现步骤。

## 📜 许可证

- **GPL-3.0 开源协议**：SonicRoute 采用 GNU 通用公共许可证第 3 版，仅限该版本（GPL-3.0-only），详见 [LICENSE](LICENSE)。允许商用、销售和收费分发，须遵守 GPL 条款。
- **再分发要求**：保留必要的版权和许可声明，标明修改，并以 GPL 第 3 版分发所涵盖的修改作品；分发所涵盖的二进制文件时，须按 GPL 第 6 条提供完整对应源码，详见 [LICENSE](LICENSE)。
- **适用范围与历史许可**：自 2026-11-17 本次 GPL 转换起，在版权所有者有权授权的范围内，当前版本所涵盖的完整项目（含此前代码）采用 GPL-3.0-only。此前已授予的 MIT 和旧自定义许可权限继续有效，旧标签和已发布二进制文件不因此改标；第三方组件保留各自许可（见 [第三方许可说明](packaging/AndroidLab/THIRD-PARTY-NOTICES.md)）。

---

<a href="EASTER_EGGS.md" title="关于昨天是否经过明天的讨论"><img src="docs/images/mascot-cozy-knit.png" width="56" align="right" alt="点击看板娘发现一个彩蛋"></a>

感谢使用 SonicRoute。 [查看文档](https://github.com/kunkunkunQoQ/SonicRoute/wiki) · [社区讨论](https://github.com/kunkunkunQoQ/SonicRoute/discussions) · [反馈问题](https://github.com/kunkunkunQoQ/SonicRoute/issues)。

**作者主页：[哔哩哔哩](https://b23.tv/TDqSAKM) | [爱发电](https://afdian.com/a/koukou021) | [GitHub](https://github.com/kunkunkunQoQ)**

<div align="right"><sub><a href="https://github.com/kunkunkunQoQ/SonicRoute/wiki/AI">🤖 AI 助手参考资料</a></sub></div>
