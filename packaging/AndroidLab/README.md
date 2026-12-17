# Android 工具与兼容性检查

Windows Full 和 Lite 通过 [Native AOT 产品入口](../../Native/Product/README.md) 构建。Android 手机 App 在独立的 [SonicRoute-App 仓库](https://github.com/kunkunkunQoQ/SonicRoute-App) 维护。

## 构建内嵌组件

- [`Build-Catalog.ps1`](Build-Catalog.ps1) 使用 Android SDK 36 和 JDK 21 编译 `android-helper/`。设备目录、媒体桥接和虚拟屏服务一起封入 `AndroidRuntime/sonicroute-catalog.jar`，脚本同时更新内嵌清单中的大小和 SHA-256。可用 `-ReferenceDirectory` 指定 SDK 目录，用 `-JdkBinDirectory` 指定 JDK 的 `bin` 目录。默认依次查找共享缓存 `outputs/cache/native-sdk-tools/android-sdk` 与 `$env:ANDROID_HOME`，构建记录写入 `outputs/runs/active/catalog-build`。
- [`Build-PhoneIcon.ps1`](Build-PhoneIcon.ps1) 从脚本内的手机轮廓导出内嵌 PNG。使用 `pwsh -STA -File packaging/AndroidLab/Build-PhoneIcon.ps1` 执行。

## 运行检查

- [`Test-Backend.ps1`](Test-Backend.ps1) 默认运行离线模块检查。`catalog`、`catalog-retained`、`media` 和 `connection-state` 查询已连接设备，`live` 会实际捕获音频。
- [FullProbe](../../Native/FullProbe/README.md) 验证模拟连接、文件传输和媒体链路。[版型检查](../../checks/EditionChecks/) 覆盖 Native 的程序集和语言资源。
- [旧客户端兼容测试](../Tests/LegacyCompatChecks/README.md) 独立验证 net48 更新启动流程。

从仓库根目录使用 .NET 10 SDK 执行以下命令，可以在隔离目录验证内嵌 JAR 的按需提取、缓存恢复和虚拟屏协议。

```powershell
dotnet run --project checks/AndroidAudioChecks/AndroidAudioChecks.csproj -c Release -- --current-integration ../outputs/runs/active/android-integration-check
```

旧 WPF 实验包、独立 scrcpy / FFmpeg 工具和当时的使用说明可在 [v1.36 的 Android Lab](https://github.com/kunkunkunQoQ/SonicRoute/tree/v1.36/packaging/AndroidLab) 查阅。[第三方声明](THIRD-PARTY-NOTICES.md)
