# 🤖 SonicRoute AI 发布与版本更新标准流程（AI Release Playbook）

> **给未来接手发布的 AI 助手**：当用户要求“升版本号”、“推送 Beta”、“发布正式版”、“同步发布文档/Wiki”或“打 Store 包”时，**直接按本手册分场景执行**。不要手改 9 份 `README*.md`、`README.ai.md` 或在常青页面硬编码当前版本号。

---

## 0. 单一事实源与 AI 硬护栏

### 单一事实源（绝不重复手抄）

| 事实 | 唯一来源 | 消费方（全部自动读取） |
|---|---|---|
| 当前桌面源码版本号与通道 | [build/Version.props](../../build/Version.props) (`SonicRouteVersion` / `SonicRouteReleaseChannel`) | MSBuild、Native AOT 产物、Store MSIX、`Build-PortableRelease.ps1`、`Invoke-ReleasePipeline.ps1`、`generate.cjs` (`README.ai.md`) |
| 自动化触发/动作有效数量 | [SonicRoute.Core/Models/AutoRule.cs](../../SonicRoute.Core/Models/AutoRule.cs) | `generate.cjs`（自动注入 9 语 README 与 `README.ai.md`）、`validate-ai.cjs` |
| 已发布最新正式版基线 | [docs/readme/shared.json](../../docs/readme/shared.json) (`release` / `releaseDate` / `releaseCommit` / `androidRelease*`) | `generate.cjs`（展开 `ai-knowledge.json` 中的 `{stable}` / `{android}` 等占位符） |
| 9 语介绍与 GitHub 模板 | [docs/readme/locales/*.json](../../docs/readme/locales/)、`.github/*_TEMPLATE/*.yml` | **常青结构**（动态 GitHub Release 徽章 + `/releases/latest` + 文件名规则），常规发版 **0 改动** |
| GitHub Wiki（14 页） | 同级目录 `../SonicRoute.wiki/` | 13 页常青 **0 改动**；常规发版**仅追加 `09-版本历史.md` 顶部一条记录** |

### AI 执行硬护栏（违反任一条立即停止）

1. **推送 ≠ 发布**：`git push` 到 `Beta` 或 `master` 不会创建 GitHub Release、不会打 tag、不会提审 Store。
2. **正式公开前须明确确认**：执行正式 `Publish`（本地 `-Stage Publish` 或 Actions `dry_run=false`）**仅允许在 `master` 分支**，且必须在用户明确要求发布正式版时才执行。
3. **禁止破坏已发布不可变记录**：禁止覆盖/删除已公开的 tag、Release 或资产；新版本必须严格递增 `build/Version.props`。
4. **禁止手改生成文件**：禁止手工编辑 `README*.md` 与 `README.ai.md`，统一运行 `node docs/readme/generate.cjs` 或 `Sync-ReleaseVersion.ps1`。
5. **禁止改标历史实测**：`docs/performance/generated/*` 的实测数据来自历史版本（如 `v2.02`），未重新运行 BenchmarkLab 严禁改标为新版本。
6. **推送前必过门禁**：任何提交推送前必须通过 `.\packaging\Updates\Sync-ReleaseVersion.ps1 -Check` 与本次改动对应的 `Invoke-ScopedCheck.ps1`。

---

## 1. 一键工具速查：`Sync-ReleaseVersion.ps1`

脚本路径：[packaging/Updates/Sync-ReleaseVersion.ps1](Sync-ReleaseVersion.ps1)（兼容 Windows PowerShell 5.1，零外部依赖）：

```powershell
# A. 升版 / 切通道，同时自动按 git 提交起草 docs/release-v<ver>.md，并重生成+校验全部文档
.\packaging\Updates\Sync-ReleaseVersion.ps1 -Version 2.21 -Channel Beta -InitReleaseNotes

# B. 仅切通道或仅升版（不新建 release notes 草稿）
.\packaging\Updates\Sync-ReleaseVersion.ps1 -Version 2.20 -Channel Stable

# C. 正式版发布完成后，一键从 GitHub Latest 拉取 tag/日期/commit 更新 shared.json、刷新 README.ai.md，并自动追加 Wiki 09-版本历史.md
.\packaging\Updates\Sync-ReleaseVersion.ps1 -MarkPublished -FromGitHub -AppendWikiHistory

# D. 同步新版 Android App 元数据（连同桌面最新基线一起刷新 README.ai.md）
.\packaging\Updates\Sync-ReleaseVersion.ps1 -MarkPublished -FromGitHub -AndroidVersion v1.5 -AndroidDate 2027-01-20 -AndroidVersionCode 7

# E. 只读卫生与一致性检查（校验性能脚本、10 份 README、GitHub 模板、同级 Wiki 头部）
.\packaging\Updates\Sync-ReleaseVersion.ps1 -Check
```

---

## 2. 场景 A：日常更新并推送到 GitHub `Beta` 分支（`测试版` 工作区）

适用请求：*“推送测试版到 GitHub Beta”*、*“测试版升到 2.21 并推到 Beta”*。

1. **确认工作区与分支**：进入 `测试版/`，检查 `git status -sb` 与 `git branch -vv`（当前跟踪 `origin/Beta`）。
2. **（如需升版）执行一键升版**：
   ```powershell
   .\packaging\Updates\Sync-ReleaseVersion.ps1 -Version <X.Y> -Channel Beta
   ```
   如需起草版本说明则加 `-InitReleaseNotes`。
3. **按改动范围运行离线校验**：
   - 仅改文档：`.\packaging\Updates\Sync-ReleaseVersion.ps1 -Check`
   - 含代码改动：`.\packaging\Invoke-ScopedCheck.ps1 -Scope Docs, Core, Audio, Edition -Edition Full`（按实际改动范围选 `Scope`；涉及版型边界时再补 `-Edition Lite`）。
4. **分主题提交并推送到 `origin/Beta`**：
   - 将功能/修复代码与文档/发布流程尽量分为清晰提交（如 `feat(...)`、`docs(...)`）。
   - 推送：`git push origin HEAD:Beta`（自动触发 GitHub Actions `CI Build & Offline Checks` 与 `README consistency`）。
5. **（仅当用户明确要求发布 Beta 预发布包时）构建并上传 prerelease**：
   ```powershell
   .\packaging\Updates\Build-PortableRelease.ps1 -Channel Beta
   ```
   产物在 `outputs/runs/active/release-candidate-beta/assets/`（6 项资产：`SonicRoute-v<ver>-beta-{x64,arm64,Lite-x64,Lite-arm64}.exe`、`SonicRoute-update.json`、`SHA256SUMS.txt`）。仅在用户明确要求时通过 `gh release create v<ver>-beta --prerelease --latest=false` 上传，**绝不标为 Latest**。

---

## 3. 场景 B：正式版（Stable）发布全流程（`master` 分支）

适用请求：*“帮我发布 2.20 正式版”*、*“准备 Stable 发版”*。

### 阶段 1 · 准备源码与文档（本地）
1. 在目标 Stable 工作区切到 `master`（确认功能已合入且无意外未跟踪文件）。
2. 运行升版与发布说明起草：
   ```powershell
   .\packaging\Updates\Sync-ReleaseVersion.ps1 -Version <X.Y> -Channel Stable -InitReleaseNotes
   ```
3. 审阅并润色 [docs/release-v\<X.Y\>.md](../../docs/)（核对更新亮点、能力边界、硬件未验证声明；若是小修复版也可以删除草稿文件，由发布流水线自动按提交生成）。
4. 运行检查：
   ```powershell
   .\packaging\Updates\Sync-ReleaseVersion.ps1 -Check
   .\packaging\Invoke-ScopedCheck.ps1 -Scope Core, Audio, Edition -Edition Full
   .\packaging\Invoke-ScopedCheck.ps1 -Scope Edition -Edition Lite
   ```
5. 提交干净工作树并推送 `master`（等待 GitHub Actions `CI Build & Offline Checks` 与 `README consistency` 全绿）。

### 阶段 2 · 候选构建与 Dry Run（二选一，推荐方式 1）
- **方式 1（推荐：GitHub Actions 托管构建）**：
  在 GitHub Actions 对 `master` 运行 `Build and Release`，保持 `dry_run: true`。CI 自动完成 4 个 Native AOT EXE、2 个未签名 Store MSIX、运行时/更新/回滚验证、Dry Run 与 artifact 往返校验。
- **方式 2（本地完整候选构建）**：
  ```powershell
  $sha = (git rev-parse --short HEAD).Trim()
  $candidate = "E:\releases\SonicRoute-candidate-$sha"
  .\packaging\Updates\Build-PortableRelease.ps1 -OutputDirectory $candidate -Channel Stable
  .\packaging\Updates\Invoke-ReleasePipeline.ps1 -Stage FullPipeline -SkipBuild -DryRun -OutputDirectory $candidate
  ```

### 阶段 3 · 正式公开（须用户明确确认）
- **GitHub Actions**：对同一已验证 `master` 提交运行 `Build and Release`，将 `dry_run` 设为 `false`。
- **本地发布**：使用阶段 2 冻结的同一 `$candidate` 目录（不得重编或改包）：
  ```powershell
  .\packaging\Updates\Invoke-ReleasePipeline.ps1 -Stage Publish -OutputDirectory $candidate
  ```
- 验证 `https://github.com/kunkunkunQoQ/SonicRoute/releases/latest` 指向 `v<X.Y>` 且 6 项资产齐全。
- **无需再补“激活 9 语 README 下载链接”提交**：动态徽章和 `/releases/latest` 入口自动生效。

### 阶段 4 · 发布后一键收尾（AI 基线 + Wiki 历史）
```powershell
.\packaging\Updates\Sync-ReleaseVersion.ps1 -MarkPublished -FromGitHub -AppendWikiHistory
```
此命令自动完成三件事：
1. 更新 `docs/readme/shared.json` 的 `release` / `releaseDate` / `releaseCommit`。
2. 重新生成 `README.ai.md`（19 个模块自动展开最新 `{stable}`，无需手改 `ai-knowledge.json`）。
3. 将本次更新亮点自动插入同级 `../SonicRoute.wiki/09-版本历史.md` 顶部（不自动 commit/push，其余 13 个 Wiki 页面 0 改动）。

检查 `git diff` 确认无误后：
- 若需要同步 `README.ai.md` 基线，提交并推送主仓；
- 若有功能页更新或 `09-版本历史.md` 新增记录，在 `../SonicRoute.wiki` 单独提交并推送（仅在用户同意推送 Wiki 时执行）。

---

## 4. 场景 C：Microsoft Store 打包（Full & Lite）

- `Build and Release` 工作流已自动产出未签名 `Full` x64 MSIX artifact。
- 本地独立打包命令（版本号自动从 `build/Version.props` 映射为 4 段 Store 版本，如 `2.01 -> 2.0.1.0`、`2.20 -> 2.20.0.0`）：
  ```powershell
  .\packaging\Store\Build-Package.ps1 -Edition Full
  .\packaging\Store\Build-Package.ps1 -Edition Lite
  ```
- 签名、安装验收与商店提审见 [packaging/Store/README.md](../Store/README.md)。

---

## 5. 中断与异常处置速查

| 现象 | 正确处置 | 禁止操作 |
|---|---|---|
| 发布中途断网 / 上传失败，远端已有 Draft | 保留远端 Draft 与本地候选，排查后用**同一 commit 与同一 `$candidate`** 重新执行 `-Stage Publish` | 禁止删除未知 Draft 资产、禁止用新 commit 覆盖原 Draft |
| GitHub Actions `publish` job 失败但 `validate` 已过 | 点击 **Re-run failed jobs**（复用原 artifact ID 与 SHA-256 校验） | 不要把 **Re-run all jobs** 当成复用同一候选 |
| `Sync-ReleaseVersion.ps1 -Check` 报版本漂移 | 检查报错行：是否把具体版本号写进了 9 语 README、模板或 Wiki 标题；改回常青写法再重跑 | 禁止跳过 `--check` 强推 |
| `Preflight` 报 `already published` / `not newer` | 递增 `build/Version.props` 为下一新版本号并从头构建 | 禁止重打/覆写已发布版本 |

---

## 6. 给用户的快捷指令参考

以后只需要在对话中告诉 AI 一句话即可按本手册自动执行：
- **推测试版**：`按 AI-RELEASE-GUIDE 把测试版未推送改动验证并推到 GitHub Beta`
- **升版准备**：`按 AI-RELEASE-GUIDE 把测试版升到 2.21 并起草发布说明`
- **正式发版前检**：`按 AI-RELEASE-GUIDE 准备 2.20 正式版并执行 Dry Run`
- **发版后收尾**：`按 AI-RELEASE-GUIDE 同步最新正式版基线和 Wiki 版本历史`
