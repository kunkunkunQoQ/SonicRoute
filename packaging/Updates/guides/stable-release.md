# 场景：Stable 正式版发布流程（仅限 `master`）

> 前置条件：目标代码已合入 `master`，工作树干净；正式公开步骤必须获得用户明确确认。完整策略与协议细节见 [RELEASE-CHECKLIST.md](../RELEASE-CHECKLIST.md)。

## 1. 升版、起草说明与推送 `master`

```powershell
.\packaging\Updates\Sync-ReleaseVersion.ps1 -Version <X.Y> -Channel Stable -InitReleaseNotes
```

- 校对 `docs/release-v<X.Y>.md`（小修复版可不保留该文件，由流水线自动从提交生成）。
- 跑完校验后提交并推送 `master`，等 `CI Build & Offline Checks` 与 `README consistency` 全绿：
  ```powershell
  .\packaging\Updates\Sync-ReleaseVersion.ps1 -Check
  .\packaging\Invoke-ScopedCheck.ps1 -Scope Core, Edition -Edition Full
  .\packaging\Invoke-ScopedCheck.ps1 -Scope Edition -Edition Lite
  ```

## 2. 候选构建与 Dry Run（推荐方式 A）

- **方式 A（GitHub Actions，推荐）**：在 `master` 手动运行 `Build and Release`，保持 `dry_run: true`。
- **方式 B（本地候选，使用全新绝对路径）**：
  ```powershell
  $sha = (git rev-parse --short HEAD).Trim()
  $candidate = "E:\releases\SonicRoute-candidate-$sha"
  .\packaging\Updates\Build-PortableRelease.ps1 -OutputDirectory $candidate -Channel Stable
  .\packaging\Updates\Invoke-ReleasePipeline.ps1 -Stage FullPipeline -SkipBuild -DryRun -OutputDirectory $candidate
  ```

## 3. 正式公开（须用户明确拍板）

- **Actions**：对同一 `master` 提交运行 `Build and Release`，将 `dry_run` 取消勾选。
- **本地**：对阶段 2 冻结的同一 `$candidate` 执行：
  ```powershell
  .\packaging\Updates\Invoke-ReleasePipeline.ps1 -Stage Publish -OutputDirectory $candidate
  ```
- 核对 `/releases/latest` 指向 `v<X.Y>` 且 6 项资产完整。9 语 README 徽章与下载入口自动生效，**无需补“激活链接”提交**。
- 发布后收尾按需再读 [post-publish-sync.md](post-publish-sync.md)。

## 4. 中断与异常处理

| 现象 | 处置 | 禁止 |
|---|---|---|
| 上传中断、远端已有 Draft | 保留 Draft 与原 `$candidate`，用同一 commit 重跑 `-Stage Publish` | 禁止删未知资产或换 commit 覆写 |
| Actions `publish` 失败但 `validate` 已过 | 点 **Re-run failed jobs** 复用原 artifact ID | 勿把 Re-run all 当成复用候选 |
| `Preflight` 报版本已存在/未递增 | 递增 `build/Version.props` 后用新目录重建 | 禁止覆写已发布版本 |
