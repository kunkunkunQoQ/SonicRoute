# README 维护 / Maintaining the READMEs

九份 README 共用静态 Markdown 版式，GitHub 可直接显示。简体中文使用根目录的 `README.md`，英文为 `README.en.md`，另有繁体中文、日语、韩语、德语、法语、西班牙语和俄语。

| 需要更新的内容 | 维护位置 |
| --- | --- |
| 手册版本、已发布记录、下载与作者链接、语言和 Wiki 导航 | [shared.json](shared.json) |
| 各语言简介、功能、场景、图注和替代文字 | [locales](locales/) 下对应语言的 JSON |
| 排版、徽章、图片尺寸与共同结构 | [generate.cjs](generate.cjs) |
| 各版本的多语言摘要 | [releases](releases/) 下对应版本的 JSON |
| 各版本的详细功能与升级说明 | `docs/release-v<版本>.md` |
| 常见问题中的性能数据与历史 | [公开性能基准](../performance/README.md) |
| AI 知识库 `README.ai.md` | [ai-knowledge.json](ai-knowledge.json) 维护事实和检索词；[generate.cjs](generate.cjs) 的 `renderAI()` 排版；[validate-ai.cjs](validate-ai.cjs) 校验 |
| 操作步骤、排障和截图 | [Wiki](https://github.com/kunkunkunQoQ/SonicRoute/wiki) 和现有 docs 正文 |

`documentationVersion` 选择 README 展示的版本、`docs/release-<documentationVersion>.md` 版本说明，以及 `releases/<documentationVersion>.json` 的九语摘要。上一版摘要由较早的版本记录提供，v1.33 摘要仍保存在各语言的 `releaseSummary`。功能文案、示例和常见问题同步到手册讲解的版本。

`release`、`releaseDate` 和 `releaseNotes` 记录已发布的版本、实际发布日期及该版说明。只有核实发行页和对应附件后才更新这些字段。`arm64LastRelease` 记录确实附带 ARM64 便携包的最近版本。手册版本的对应资产未发布时，表中显示文件名，下载入口统一指向 [GitHub 发行页](https://github.com/kunkunkunQoQ/SonicRoute/releases)。ARM64 资产链接也必须与实际已发布的架构版本一致。Microsoft Store 通过各自商店页面展示在架版本。

2.00 首页并排展示快速面板动图与应用路由画布截图。两张预览均为 1008 × 720 像素，保留界面原始比例。点击预览可打开动图或 Wiki 原图。标题与替代文字随 README 语言切换。[快速面板动图](../images/quick-panel-output-v2.00.gif) · [画布截图原图](https://raw.githubusercontent.com/wiki/kunkunkunQoQ/SonicRoute/images/routing-canvas-v2.00.png)

用 `features` 概括用户能做什么。保持 `useCaseNames` 和 `useCaseActions` 的顺序一致。修改文案时保留原字段所需的占位符，`{release}` 对应手册版本，`{triggerCount}` 和 `{actionCount}` 对应数量，`{faq}` 和 `{history}` 对应文档链接。命令名 `sr` 保持原样，示例规则名称可本地化。界面名称按 `SonicRoute/Resources/Lang` 核对。

从仓库根目录使用 Node.js 24 运行，无需安装依赖。

```powershell
node docs/readme/generate.cjs
node docs/readme/generate.cjs --check
```

第一条生成九份语言 README 和 `README.ai.md`，内容不变就不重写。第二条只读检查语种、字段、列表长度、占位符和生成结果。GitHub Actions 运行同样的检查。修改输入后，重新生成并一起提交输入和变动的输出。

### AI 知识库

维护 `ai-knowledge.json` 而非手改生成文档。每个模块保留稳定的 `id`、中英文检索词、语义描述、版本和适用范围、使用与排障步骤、实现及限制、配置、性能边界、源码与符号、引用和关联模块。改名时把旧 ID 放入 `aliases`，关联仍使用正式 ID。L0 的 `KNOWLEDGE_RETRIEVAL_ROUTER` 指向 L1 功能卡；需要证据时才读 L2 对应的 `SRC-<ID>` 或专题。以下示例只从生成的单文件检索，不需要索引服务。

```powershell
Select-String -Path README.ai.md -Encoding UTF8 -Pattern '^\| \[.*(私有中继|WLR1)'
$kb = Get-Content README.ai.md -Raw -Encoding UTF8
$kb -split '(?m)(?=^#{2,3} )' | Where-Object { $_ -match '^### (SRC-)?WINDOWS_LINK\r?\n' }
```

Windows 发布版、源码、测试版和 Android 独立标记。快捷键、Android 助手元数据和 Store 标识从源码与清单读取；实测值取自 `docs/performance/generated/{latest,summary}.json`，不要手抄进模块。更新实测时先按[性能说明](../performance/README.md)生成公开数据，再生成 README。

两个命令都检查知识库结构、检索跳转、版本记录、自动化枚举、CLI 退出码、Windows 本库路径与关键声明等。校验不联网，不证明功能实测通过；人工核对发布附件、Wiki 内容、Android 对应标签下的 `SonicRoute-App/` 文件和硬件结论。

---

## English maintenance guide

The nine language READMEs share a static Markdown layout. Edit [shared.json](shared.json) for version records, shared facts and links, [locales](locales/) for translated copy, and [generate.cjs](generate.cjs) for layout. Edit [ai-knowledge.json](ai-knowledge.json) for AI facts and retrieval terms, `renderAI()` for layout and [validate-ai.cjs](validate-ai.cjs) for checks. Never patch the generated `README.ai.md` by hand.

`documentationVersion` selects the version shown in the READMEs, the notes at `docs/release-<documentationVersion>.md`, and the localized summaries in `releases/<documentationVersion>.json`. The previous summary comes from the preceding version record. The v1.33 summary remains in each locale’s `releaseSummary`.

`release`, `releaseDate` and `releaseNotes` record the published version, its actual publication date and its notes. Set `arm64LastRelease` to the most recent version that actually shipped the ARM64 portable assets. Update published records after verifying the release and its attachments. When an asset for the documentation version is unavailable, display its filename and direct readers to [GitHub Releases](https://github.com/kunkunkunQoQ/SonicRoute/releases). Microsoft Store listings show their available versions separately.

The 2.00 README places the Quick Panel GIF beside the Apps routing canvas. Both previews use a 1008 × 720 canvas and preserve the original proportions. Click either preview to open the GIF or the full-resolution screenshot on the Wiki. Supply titles and alt text in each README language. [Quick Panel GIF](../images/quick-panel-output-v2.00.gif) · [Original routing canvas screenshot](https://raw.githubusercontent.com/wiki/kunkunkunQoQ/SonicRoute/images/routing-canvas-v2.00.png)

Keep feature descriptions focused on user actions. Preserve placeholders and the pairing between `useCaseNames` and `useCaseActions`. Run the generation and `--check` commands above with Node.js 24. Commit both source files and generated Markdown. The read-only check ensures consistency for all ten outputs. Generation skips unchanged files.

### AI knowledge base

Each module has one stable ID, bilingual terms and intent, version/edition scope, usage, mechanisms, limits, configuration, troubleshooting, performance boundaries, sources, symbols, references and related IDs. Keep old names as `aliases`, not parallel modules. L0 routes to the matching L1 card. For source evidence, follow `SRC-<ID>` or a named L2 section. The PowerShell example above extracts both Windows Link slices directly from the single generated file.

Keep releases, source, beta and companion status distinct. Hotkeys, Android helper metadata and Store identities come from local sources/manifests. Refresh [performance evidence](../performance/README.md) before regenerating the READMEs: numbers come from `generated/latest.json` and `generated/summary.json`. Both generator modes check routing integrity, version references, local paths/declarations, automation enums and CLI exits offline. Review translation and factual changes separately: verify release assets, Wiki content, companion references at the Android tag and hardware claims against their original evidence.
