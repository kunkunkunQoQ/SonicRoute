# SonicRoute 2.10 Full 与 Android App 互联

Windows Full 的「设备 → 连接设备 → Android」提供附近手机配对（SRAP，无需无线调试）和无线/USB 调试（ADB，无需安装手机端 App）。打开手机「电脑」页的配对入口，在 Windows 选择附近手机，确认两端的八位数字一致。配对后，这部手机可直接收听电脑声音，手机和电脑都可以停止播放；手机端可在「设置」开启「开机自启动」，并在「电脑」页开启「自动连接电脑」，以后回到同一网络会自动尝试重连。

通过 SonicRoute Android App 1.3 连接时：

- **授权复用**：Android 14 及以上直接弹出系统授权确认（跳过系统投送范围选择器，API 29–33 或不支持的机型自动回退）；同一电脑连接内，投屏、整机声音与指定应用声音可复用同一次投影授权并行或切换，纯音频共享不创建虚拟显示。
- **动态多应用采集**：配合 Windows 2.10 Full，电脑端可在运行中选择「全部手机声音」「仅采集此应用」或增删采集目标（1–32 个应用），手机端原地热切换不中断声音；Windows 快捷面板按实际播放会话显示应用图标。设备页的「智能音量」默认关闭，开启后所有通过 App 传到电脑的手机声音都会平衡音量。
- **双通道与解绑**：同一手机同时绑定 ADB 与 App 后，可在设备工具切换通道模式（自动协同 / 仅 ADB / 仅手机 App）或「解除 App 绑定」（解除后手机 App 仍保留为独立配对设备）。

使用已授权的无线调试或 USB 调试（ADB），无需安装手机端 App 即可按手机应用分别设置智能音量、固定应用和选择传输规格与音画编码，也可以操作独立应用虚拟屏、传输文件和同步文字剪贴板。

手机的「声音」页支持不连电脑独立管理本机应用与输出（切换第三方应用或多设备同时播放需 Shizuku 或直接 Root）。「来源应用」可按名称或包名搜索并显示安装图标。「电脑」页可发起投屏、在电脑播放手机声音、在手机播放电脑声音；只有一台在线电脑时直接使用它，Windows 的手机设备行也能发起这些操作。系统投影授权、音频范围和来源应用捕获策略按实际设备执行。

- [Android 应用源码与构建入口](https://github.com/kunkunkunQoQ/SonicRoute-App)
- [Android 1.3 发布说明](https://github.com/kunkunkunQoQ/SonicRoute-App/releases/tag/v1.3)
- [Android 项目说明与构建指南](https://github.com/kunkunkunQoQ/SonicRoute-App/blob/main/README.md)
- [SRAP 协议](https://github.com/kunkunkunQoQ/SonicRoute-App/blob/main/docs/protocol.md)
- [Windows Full 和 Lite 构建脚本](../Native/Build-Product.ps1)
