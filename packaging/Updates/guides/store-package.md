# 场景：Microsoft Store 打包（Full & Lite 独立 MSIX）

> 版本号自动读取 [build/Version.props](../../../build/Version.props) 并映射为 4 段 Store 版本（如 `2.01 -> 2.0.1.0`、`2.20 -> 2.20.0.0`），无需手改 `AppxManifest*.xml`。

## 1. 获取方式

- **CI 产物（推荐）**：GitHub Actions `Build and Release` 已自动上传未签名 Full x64 MSIX artifact。
- **本地打包**（须先有对应版型 x64 Native AOT 产物）：
  ```powershell
  .\packaging\Store\Build-Package.ps1 -Edition Full
  .\packaging\Store\Build-Package.ps1 -Edition Lite
  ```

## 2. 签名与提交边界

- 本脚本只生成**未签名** MSIX，不自动提交 Partner Center。
- 签名、本地侧载安装验收与商店清单差异见 [packaging/Store/README.md](../../Store/README.md)。
