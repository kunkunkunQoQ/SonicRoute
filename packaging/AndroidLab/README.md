# Android 工具与兼容性检查

Windows Full 和 Lite 通过 [Native AOT 产品入口](../../Native/Product/README.md) 构建。Android 手机 App 在独立的 [SonicRoute-App 仓库](https://github.com/kunkunkunQoQ/SonicRoute-App) 维护。

## 构建内嵌组件

- [`Build-Catalog.ps1`](Build-Catalog.ps1) 使用 Android SDK 36 和 JDK 21 编译 `android-helper/`。设备目录、媒体桥接和虚拟屏服务一起封入 `AndroidRuntime/sonicroute-catalog.jar`，脚本同时更新内嵌清单中的大小和 SHA-256。可用 `-ReferenceDirectory` 指定 SDK 参考目录，用 `-JdkBinDirectory` 指定 JDK 的 `bin` 目录。默认参考目录是源码仓库同级的 `android-audio-test`，构建记录写入同级 `outputs`。
- [`Build-PhoneIcon.ps1`](Build-PhoneIcon.ps1) 从共享 `Phone` 图形导出内嵌 PNG。使用 `pwsh -STA -File packaging/AndroidLab/Build-PhoneIcon.ps1` 执行。

## 运行检查

- [`Test-Backend.ps1`](Test-Backend.ps1) 默认运行离线模块检查。`catalog`、`catalog-retained`、`media` 和 `connection-state` 查询已连接设备，`live` 会实际捕获音频。
- [`Test-Ui.ps1`](Test-Ui.ps1) 和 [`Test-Performance.ps1`](Test-Performance.ps1) 使用 WPF 检查项目验证界面和组件性能。`Test-Ui.ps1` 的 `-LiveDrop`、`-LiveMulti` 和 `-Lifecycle` 用于真机场景。`Test-Performance.ps1` 用 `-Label` 指定新输出目录的标签。
- [`Verify-Compatibility.ps1`](Verify-Compatibility.ps1) 编译 Legacy 并运行 WPF 应用行布局检查。[Legacy 启动和更新检查](../Tests/LegacyCompatChecks/README.md) 有独立入口。

从仓库根目录使用 .NET 10 SDK 执行以下命令，可以在隔离目录验证内嵌 JAR 的按需提取、缓存恢复和虚拟屏协议。

```powershell
dotnet run --project checks/AndroidAudioChecks/AndroidAudioChecks.csproj -c Release -- --current-integration ../outputs/android-integration-check
```

旧 WPF 实验包、独立 scrcpy / FFmpeg 工具和当时的使用说明可在 [v1.36 的 Android Lab](https://github.com/kunkunkunQoQ/SonicRoute/tree/v1.36/packaging/AndroidLab) 查阅。[第三方声明](THIRD-PARTY-NOTICES.md)
