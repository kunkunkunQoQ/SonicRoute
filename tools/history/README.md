# v1.36 对照工具

这两个独立项目均不进入产品解决方案、打包或自动更新。旧桌面应用及原发布流程以 [v1.36](https://github.com/kunkunkunQoQ/SonicRoute/tree/v1.36) 为准。旧桌面测试的最后一份本地源码可在清理前的 Git 历史中查看。

- [WpfSnapshot](WpfSnapshot/) 是供冻结的 x64 WPF 进程加载的启动钩子。构建和哈希限制见[测量说明](../../Native/Measurements/README.md)。
- [UpdateBridgeCheck](UpdateBridgeCheck/) 用外部 v1.36 检出中的更新器验证 HostProbe 文件事务。将 `$updates` 指向该检出内含 UpdateProtocol.cs 和 UpdateInstaller.cs 的 Updates 目录，保留原始目录层次及仓库根的 build/FullRelease.files.json。执行时依次传入含 Full-x64、Full-arm64 等子目录的探针根、对应原始发行包目录及全新隔离输出目录。

```powershell
dotnet build tools/history/UpdateBridgeCheck -c Release -p:SonicRouteEdition=Full "-p:BaselineUpdates=$updates"
```

日常兼容性测试使用 [RuntimeChecks](../../packaging/Updates/tests/README.md) 和 [LegacyCompatChecks](../../packaging/Tests/LegacyCompatChecks/README.md)，无需外部检出。
