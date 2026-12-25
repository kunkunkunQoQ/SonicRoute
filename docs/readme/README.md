# README 与版本文档维护 / Maintaining READMEs & Release Docs

九份 README 共用**常青静态 Markdown 版式**，不硬编码具体版本号；常规升版和发布无需修改 9 语文案或手写 9 语发版摘要。简体中文为根目录 `README.md`，英文为 `README.en.md`，另有繁体中文、日语、韩语、德语、法语、西班牙语和俄语。

## 单一事实源（Single Source of Truth）

| 事实类别 | 唯一维护位置 | 说明 |
| --- | --- | --- |
| 当前桌面源码版本与通道 | [build/Version.props](../../build/Version.props) | `SonicRouteVersion` 与 `SonicRouteReleaseChannel`，所有构建与 `README.ai.md` 自动读取 |
| 自动化触发/动作数量与枚举 | [AutoRule.cs](../../SonicRoute.Core/Models/AutoRule.cs) | `generate.cjs` 自动解析有效数量并注入 9 语 README 与 `README.ai.md` |
| 已发布基线、仓库链接、语种与 Wiki 路由 | [shared.json](shared.json) | 仅在正式发布后同步 `release` / `releaseDate` / `releaseCommit`（以及 Android 发版时的 `androidRelease*`） |
| 9 语常青简介、功能与常见问答 | [locales/](locales/) | 仅当产品核心功能变化时更新；**不含具体版本号**，常规小版本 0 改动 |
| AI 知识库 `README.ai.md` | [ai-knowledge.json](ai-knowledge.json) | 支持 `{stable}` / `{source}` / `{channel}` / `{android}` / `{triggerCount}` / `{actionCount}` 占位符，由 [generate.cjs](generate.cjs) 自动展开并由 [validate-ai.cjs](validate-ai.cjs) 校验 |
| 单版发布说明（供 GitHub Release 正文） | `docs/release-v<版本>.md` | 可由 `Sync-ReleaseVersion.ps1 -InitReleaseNotes` 一键按提交生成草稿；缺失时发布流水线也会自动生成 |
| 公开性能实测 | [公开性能基准](../performance/README.md) | 数值自动取自 `docs/performance/generated/{latest,summary}.json`，严禁手抄或改标历史版本 |
| 中文使用手册（GitHub Wiki） | [SonicRoute Wiki](https://github.com/kunkunkunQoQ/SonicRoute/wiki) | 正文页保持常青不锁死版本号；常规发版**仅在 `09-版本历史.md` 顶部追加一条记录** |

## 一键升版与同步命令

完整 AI 发布与版本更新 SOP 见 [AI-RELEASE-GUIDE.md](../../packaging/Updates/AI-RELEASE-GUIDE.md)。使用统一脚本 [Sync-ReleaseVersion.ps1](../../packaging/Updates/Sync-ReleaseVersion.ps1)（Node.js 24，零外部依赖）：

```powershell
# 1. 升版本号 / 切通道，自动生成该版 docs/release-v<ver>.md 草稿并同步文档
.\packaging\Updates\Sync-ReleaseVersion.ps1 -Version 2.21 -Channel Beta -InitReleaseNotes

# 2. 仅重新生成并校验全部 10 份 README（9 语 + README.ai.md）
node docs/readme/generate.cjs
node docs/readme/generate.cjs --check

# 3. 正式版在 GitHub 发布完成后，同步已发布基线（自动拉取 GitHub Latest，可选追加 Wiki 版本历史）
.\packaging\Updates\Sync-ReleaseVersion.ps1 -MarkPublished -FromGitHub -AppendWikiHistory

# 4. 只读版本卫生与文档一致性检查（不修改任何文件）
.\packaging\Updates\Sync-ReleaseVersion.ps1 -Check
```

## 常青设计原则（避免每次更新改半天）

1. **9 语 README 不写死版本号**：标题固定为 `# 🎧 音跃 SonicRoute`，版本徽章使用 GitHub 实时动态徽章（`img.shields.io/github/v/release/...`），下载入口统一指向 `releases/latest` 与 `releases`（配合 `SonicRoute-v*-x64.exe` 文件名规则），发版后无需再补“激活下载链接”的二次提交。
2. **不再维护 9 语逐版本发版摘要 JSON**：更新记录区直接链接至 GitHub 最新发行页、全部版本（含 Beta）与 Wiki 版本历史。
3. **AI 知识库版本去重复**：`ai-knowledge.json` 的模块状态、版型标签与说明统一使用 `{stable}` / `{source}` / `{android}` 等占位符；升级版本号时自动展开，无需批量修改 19 个模块。
4. **模板与技术文档去过时版本号**：Issue/Discussion 模板使用 `v2.x` 通用占位符；`docs/automation-reference.md`、`docs/sonicroute-windows-android.md`、`docs/PLUGIN_PROTOCOL.md`、`docs/AI_PLUGIN_GUIDE.md` 仅标注最低能力门槛（如 `Android 1.4+`、`2.20+`），不锁死单一发版号。

### AI 知识库检索提示

维护 `ai-knowledge.json` 而非手改 `README.ai.md`。L0 的 `KNOWLEDGE_RETRIEVAL_ROUTER` 指向 L1 功能卡；需要源码证据时才按段读取 L2 对应的 `SRC-<ID>` 或专题：

```powershell
Select-String -Path README.ai.md -Encoding UTF8 -Pattern '^\| \[.*(私有中继|WLR1)'
$kb = Get-Content README.ai.md -Raw -Encoding UTF8
$kb -split '(?m)(?=^#{2,3} )' | Where-Object { $_ -match '^### (SRC-)?WINDOWS_LINK\r?\n' }
```

---

## English maintenance guide

The nine language READMEs use an **evergreen static Markdown layout** without hardcoded release version numbers:

- **Single source of truth**: `build/Version.props` owns the current desktop version and channel; `SonicRoute.Core/Models/AutoRule.cs` owns automation trigger/action counts; `docs/readme/shared.json` owns the published release baseline (`release`, `releaseDate`, `releaseCommit`, and `androidRelease*`).
- **Zero-edit routine bumps for 9 READMEs**: Headings omit version numbers, the release badge queries GitHub live, and download links point directly to `/releases/latest` with the portable filename pattern (`SonicRoute-v*-*.exe`), eliminating post-release "activate download links" commits and 9-language summary translations.
- **Tokenized AI index**: `docs/readme/ai-knowledge.json` uses `{stable}`, `{source}`, `{channel}`, `{android}`, `{triggerCount}`, and `{actionCount}` tokens expanded automatically by `node docs/readme/generate.cjs` and verified by `validate-ai.cjs`.
- **One-command tooling**: Run `.\packaging\Updates\Sync-ReleaseVersion.ps1` with `-Version` / `-Channel` / `-InitReleaseNotes` when starting a release, `-MarkPublished -FromGitHub [-AppendWikiHistory]` after publishing, or `-Check` for read-only verification.
