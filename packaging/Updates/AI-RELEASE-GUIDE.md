# SonicRoute AI 发布指南

按目标选择阶段。已知入口可直查脚本，跨阶段任务可联查多份手册、[发行清单](RELEASE-CHECKLIST.md)和[工作流](../../.github/workflows/release.yml)。恢复中断时，先核对远端状态、提交、候选收据和资产摘要，再从缺失步骤继续。阅读手册不授予执行权限。

## 按场景直达

| 目标 | 入口 | 关键边界 |
|---|---|---|
| 只查版本与文档 | [Sync-ReleaseVersion.ps1](Sync-ReleaseVersion.ps1) | 在仓库根运行 `.\packaging\Updates\Sync-ReleaseVersion.ps1 -Check`，不升版、不发布 |
| 推送 Beta 或打预发布包 | [Beta 指南](guides/beta-push.md) | 推送和预发布分别按授权执行。预发布不能设为 Latest |
| Stable 升版、候选、Dry Run、Publish | [正式发布](guides/stable-release.md) | Dry Run 可能构建和写入候选。正式发布限 `master` 且须用户明确授权 |
| 同步已发布基线、Android 元数据或 Wiki 历史 | [发布后同步](guides/post-publish-sync.md) | `-MarkPublished` 会写入 Windows 发布基线，即使只想同步 Android 也要核对 Windows 版本、日期和提交。`-AppendWikiHistory` 另写独立 Wiki |
| Store Full / Lite | [MSIX 打包](guides/store-package.md) | 默认取 Stable 对应版型的 x64 输入。未签名包、签名、安装和提审分别核对 |

## 版本来源与验证

- 桌面源码版本和通道见 [Version.props](../../build/Version.props)，自动化计数来自 [AutoRule.cs](../../SonicRoute.Core/Models/AutoRule.cs)，发布基线见 [shared.json](../../docs/readme/shared.json)。修改[生成源](../../docs/readme/README.md)，用 `node docs/readme/generate.cjs` 更新 9 语 README 和 `README.ai.md`。常青正文和模板避免写死当前版本，Wiki 常规版本记录只追加到 `09-版本历史.md`。
- 推送前执行上表的 `-Check`，再按影响选择 [Invoke-ScopedCheck.ps1](../Invoke-ScopedCheck.ps1) 的其他范围。相同输入下 `-Check` 已包含 Docs 的三项检查，反向不能替代。保留 CI 和发行验收。
- 普通分支推送不创建标签或 Release。不得覆盖已发布标签、Release 或资产，不得把 `docs/performance/` 历史测量改标为新版本。
