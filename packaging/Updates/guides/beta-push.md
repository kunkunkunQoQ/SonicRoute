# 场景：测试版验证与推送到 GitHub `Beta`

在 Windows Beta 工作树根目录执行。用 `git status -sb` 核对当前分支、上游和已有改动。按授权选择验证、推送或预发布步骤。

## 1. 如需升版（不升版跳过）

将 `$version` 设为目标版本字符串，保留前导零。`-InitReleaseNotes` 会生成 `docs/release-v<版本>.md` 草稿，采用 `-beta.md` 后缀的测试版说明须另核对目标文件。

```powershell
if (!$version) { throw '请先设置目标版本字符串' }
.\packaging\Updates\Sync-ReleaseVersion.ps1 -Version $version -Channel Beta
```

## 2. 按改动范围运行离线检查

推送前运行 `.\packaging\Updates\Sync-ReleaseVersion.ps1 -Check`，已覆盖 Docs。涉及代码时按改动补查，例如共享核心和版型改动可选下列两行。加 `-DryRun` 可预览命令。

```powershell
.\packaging\Invoke-ScopedCheck.ps1 -Scope Core,Edition -Edition Full
.\packaging\Invoke-ScopedCheck.ps1 -Scope Edition -Edition Lite
```

## 3. 提交并推送 `origin/Beta`

获得对应授权后按主题提交。推送前核对远端、目标分支与实际待推提交，确认可快进。遇到分叉先核对差异，保留双方历史。

```powershell
git status -sb
git push origin HEAD:Beta
```

按提交和工作流路径过滤条件核对实际触发的 CI。普通分支推送不会创建 GitHub Release 或 tag。

## 4. 仅在用户明确要求打 Beta 预发布包时执行

```powershell
# $candidate 指向全新的绝对路径，避免复用默认临时槽
if (!$candidate -or ![IO.Path]::IsPathRooted($candidate) -or (Test-Path -LiteralPath $candidate)) { throw '请指定新的候选路径' }
.\packaging\Updates\Build-PortableRelease.ps1 -Channel Beta -OutputDirectory $candidate
```

- 核对 `$candidate/assets/` 下的 6 项资产和 `$candidate/build-receipt.json`。保留候选及原始收据。
- 上传必须显式加 `--prerelease --latest=false`，**绝不标为 Latest**。
