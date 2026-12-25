# 场景：发版后基线同步、Android 同步与 Wiki 历史追加

> 常青原则：9 语 README、GitHub 模板与 Wiki 除 `09-版本历史.md` 外的 13 页日常均 **0 改动**。

## 1. Windows 正式版发布后一键同步

```powershell
# 自动拉取 GitHub Latest 更新 docs/readme/shared.json、重生成 README.ai.md，
# 并在同级 ../SonicRoute.wiki/09-版本历史.md 顶部追加一条记录（不自动 commit/push）
.\packaging\Updates\Sync-ReleaseVersion.ps1 -MarkPublished -FromGitHub -AppendWikiHistory
```

- 若不想动 Wiki，去掉 `-AppendWikiHistory`。
- 若需手动指定（离线环境）：传 `-ReleaseVersion <X.Y> -ReleaseDate <YYYY-MM-DD> -ReleaseCommit <40位SHA>`。

## 2. Android 伴侣 App 发版后同步

```powershell
.\packaging\Updates\Sync-ReleaseVersion.ps1 -MarkPublished -FromGitHub `
  -AndroidVersion v<A.B> -AndroidDate <YYYY-MM-DD> -AndroidVersionCode <N>
```

只更新 `docs/readme/shared.json` 并自动重生成 `README.ai.md`（19 个模块占位符自动展开，无需手改 `ai-knowledge.json`）。

## 3. 核对与提交边界

- 主仓：检查 `git diff`（通常只有 `shared.json` 与 `README.ai.md`），确认通过 `Sync-ReleaseVersion.ps1 -Check` 后再按用户指令提交/推送。
- Wiki（独立仓库 `../SonicRoute.wiki`）：检查 `09-版本历史.md` 新增记录无误后，仅在用户要求推送 Wiki 时单独提交并推送。
