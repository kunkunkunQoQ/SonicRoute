# SonicRoute v2.02

- **Windows Link（Full）** 支持在同一局域网内配对电脑、收听对方的应用和系统声音，以及共享窗口和传输文件。接收端按本机环回能力展示可分享的音源。
- **蓝牙 A2DP 接收（Full）** 可接收已配对设备的媒体音频，并使用 SonicRoute 的音量和多输出路由。Android、AirPlay、Windows Link 和蓝牙接收共用设备连接入口。
- **配置备份与恢复（Full / Lite）** `.srconfig` 包含设置、规则、播放路由、自定义语言、应用图标和主题背景图片。Full 同时带上可迁移的 Android 偏好和 Windows Link 设备名称。本地配对、信任与接收器配置保留。仍支持导入早期备份和旧 JSON。
- **界面与主题（Full / Lite）** 主界面和快捷面板可自定义背景与裁切，增加导航与面板动效，更新日志支持鼠标选取和复制。
- **自动化与音频稳定性** 修复长进程名退出触发、后台更新和语言切换的并发问题。Full 改进外部音频切换、端点失效回退及手机移除后的路由清理。

## Downloads / 下载

| 版型 | x64 | ARM64（实验） |
| --- | --- | --- |
| Full | `SonicRoute-v2.02-x64.exe` | `SonicRoute-v2.02-arm64.exe` |
| Lite | `SonicRoute-v2.02-Lite-x64.exe` | `SonicRoute-v2.02-Lite-arm64.exe` |

便携版为自带 .NET 10 Native AOT 运行时的单文件程序。校验值见附件 `SHA256SUMS.txt`。Microsoft Store 版本使用商店更新。

## English summary

- Full adds LAN pairing, audio and window sharing, and file transfer through Windows Link. It can also receive Bluetooth A2DP media and route it to SonicRoute outputs.
- Full and Lite gain portable `.srconfig` backups with custom backgrounds, refreshed navigation and panel motion, background crop controls, and selectable update notes. Full retains local pairing and receiver state when importing settings.
- This release fixes exit rules for long process names and improves recovery from failed audio outputs. ARM64 portable builds remain experimental.
