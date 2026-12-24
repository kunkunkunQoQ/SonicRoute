# 场景：测试版验证与推送到 GitHub `Beta`

> 工作区：`测试版/`（跟踪 `origin/Beta`）。只读此卡即可完成常规测试版更新与推送。

## 1. 如需升版（不升版跳过）

```powershell
.\packaging\Updates\Sync-ReleaseVersion.ps1 -Version <X.Y> -Channel Beta
# 需要同时按提交生成 docs/release-v<X.Y>.md 草稿时追加 -InitReleaseNotes
```

## 2. 按改动范围运行离线检查

- 仅改文档：`.\packaging\Updates\Sync-ReleaseVersion.ps1 -Check`
- 含代码改动（按涉及范围选 `Scope`）：
  ```powershell
  .\packaging\Invoke-ScopedCheck.ps1 -Scope Docs, Core, Edition -Edition Full
  .\packaging\Invoke-ScopedCheck.ps1 -Scope Edition -Edition Lite   # 涉及版型/核心代码时补跑
  .\packaging\Updates\Sync-ReleaseVersion.ps1 -Check
  ```

## 3. 提交并推送 `origin/Beta`

```powershell
git status -sb
# 按主题分组提交（代码改动与文档/流程改动分开提交）
git push origin HEAD:Beta
```

推送会自动触发 `CI Build & Offline Checks` 与 `README consistency`，不会创建 GitHub Release 或 tag。

## 4. 仅在用户明确要求打 Beta 预发布包时执行

```powershell
.\packaging\Updates\Build-PortableRelease.ps1 -Channel Beta
```

- 产物位置：`outputs/runs/active/release-candidate-beta/assets/`（6 项资产）。
- 上传必须显式加 `--prerelease --latest=false`，**绝不标为 Latest**。
