# SonicRoute AI 发布路由入口（按需单读）

> **省上下文规则**：先看下表选定本次场景，**只读对应的 1 份子手册**，不要通读其余文件。

## 按场景直达

| 本次任务 | 只读这份文件 | 统一命令 |
|---|---|---|
| 日常验证并推送到 GitHub `Beta`（或打 Beta 预发布） | [guides/beta-push.md](guides/beta-push.md) | `.\packaging\Updates\Sync-ReleaseVersion.ps1 -Check` |
| 发布 Stable 正式版（升版、Dry Run、Publish、中断恢复） | [guides/stable-release.md](guides/stable-release.md) | `.\packaging\Updates\Invoke-ReleasePipeline.ps1` |
| 发版后同步已发布基线、Android 元数据或 Wiki 历史 | [guides/post-publish-sync.md](guides/post-publish-sync.md) | `.\packaging\Updates\Sync-ReleaseVersion.ps1 -MarkPublished` |
| Microsoft Store Full / Lite MSIX 打包 | [guides/store-package.md](guides/store-package.md) | `.\packaging\Store\Build-Package.ps1` |

## 5 条通用红线

1. **单一事实源**：桌面当前版本/通道只在 [build/Version.props](../../build/Version.props)，自动化计数自动读 [AutoRule.cs](../../SonicRoute.Core/Models/AutoRule.cs)，已发布基线只在 [docs/readme/shared.json](../../docs/readme/shared.json)。
2. **禁止手改生成文档**：9 语 `README*.md` 与 `README.ai.md` 由 `node docs/readme/generate.cjs` 生成；常青页（9 语 README、模板、Wiki 除 `09-版本历史.md` 外 13 页）禁止硬编码当前版本号。
3. **推送 ≠ 发布**：`git push` 不创建 Release/tag；正式 `Publish` 仅限 `master` 且必须用户明确确认。
4. **已发布不可变**：禁止覆盖已有 tag/Release；禁止在无新实测下改标 `docs/performance/` 历史版本。
5. **推送前必检**：执行 `.\packaging\Updates\Sync-ReleaseVersion.ps1 -Check` 及改动范围对应的 `Invoke-ScopedCheck.ps1`。
