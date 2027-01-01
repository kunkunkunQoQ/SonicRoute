# SonicRoute 原生插件协议 v1

适用于支持原生插件宿主（`api:1`，2.20+）的 Windows Full 和 Lite。插件安装和授权按版型隔离。宿主仍是单文件 Native AOT。插件自行携带依赖，不向宿主加载托管程序集，也不能获取 Direct2D 上下文。

第一次写插件可先看 [AI 插件速查页](AI_PLUGIN_GUIDE.md)，其中有四种运行时的最小模板。

## 快速试用

在仓库根目录，用安装了 .NET 10 SDK、Windows SDK 和 MSVC x64 的 PowerShell 7 运行以下命令。

~~~powershell
./examples/Plugins/Build-Samples.ps1
~~~

脚本输出三个 x64 包及其 SHA-256，默认位于工作区的 `outputs/runs/active/plugin-samples/`。每次运行会重建该专用测试目录。

1. 在侧边栏的“插件”页导入 `Probe.srplugin` 或选择包含 `plugin.json` 的文件夹。两个选择器均支持多选，也可把包和文件夹混合拖到本页。每次最多 64 项，超出时整批拒绝。每项单独校验，某项损坏或 ID 重复不影响后续导入。目录必须直接包含清单，宿主不搜索子目录。首次导入默认停用，失败项在本页列出文件名和原因。检查名称、版本、路径、运行时和能力后点击“启用”。
2. 在应用画布给一个正在播放的本机应用添加转发，目标选 Probe · Monitor。保留原来的播放设备。探针消费数据，不播放、不录音。把 Report 选为 Frames。
3. 在自动化编辑器新增规则，触发器选插件事件 Probe ready，动作选 Report。参数下拉框中把 Scope 设为 Audio，按需编辑 Prefix 并打开 OSD。手动执行后展开插件卡片可看到累计帧数，打开 OSD 时还会收到短提示。重启探针会触发该规则。执行历史沿用产品原有开关。
4. 可选导入 `Gain.srplugin`，为 DSP 选中本机应用、插件源、Full 外部音源、分组或具体转发边。启用后展开卡片，调整增益或旁路，观察输入与输出的振幅曲线。默认增益 50%，作用于捕获或转发信号，Windows 直接播放的主输出保持原样。
5. 直接导入同 ID 包可覆盖升级。宿主先在临时目录校验文件与清单，再切换安装目录，保留 `PluginData`、导航偏好和通过新字段校验的设置。新字段或失效值使用默认值。原来启用的插件在运行时和授权范围不变或权限缩减时自动恢复，进程注册失败或加载失败会尝试回滚。新增权限或切换 `runtime` 时先停用并重新询问授权，拒绝后新版保持停用。安全模式不会启动插件。同批次重复 ID 仅处理第一份通过文件校验的包。

   ID 和版本号不能证明作者身份。覆盖会让新代码继承原有授权，请先核对来源。移除再安装会重置宿主侧设置，私有数据目录保留。

6. 导入并启用 `Studio.srplugin`（[进程](../examples/Plugins/Studio/Program.cs) · [视图](../examples/Plugins/Studio/view.json)）。展开侧边栏，在 Signal Studio 分组点波形图标进入信号监测，`LIVE` 徽标随页面显示或挂起。播放其他应用的音频，观察电平、频谱、矢量峰值条和右上角像素色条。在 GAIN 1 行点击 0、50 或 100，观察分段指示器、旋钮与第一条滑块联动，点右侧数字微调。拖动曲线和滑块，点 Reset 复位。点击 FFT ↗ 或柱形图标进入 FFT 页，通过托盘的信号监测入口返回。徽标 `32` 表示频段数。示例仅编辑曲线，不处理播放信号。

源码见 [Probe](../examples/Plugins/Probe/Program.cs)、[Probe 清单](../examples/Plugins/Probe/plugin.json)、[Gain](../examples/Plugins/Gain/Gain.c) 和 [宿主](../Native/Product/Plugins/)。

“设置”下方依次是“自动化”和“插件”。“获取插件 ↗”通过系统默认应用打开 [SonicRoute-Plugins](https://github.com/kunkunkunQoQ/SonicRoute-Plugins)，没有内置商店或后台下载。

## 安全模式

退出当前版型的 SonicRoute 后运行 `SonicRoute.exe --safe-mode --main`。该启动参数只影响本次进程。若已有实例在运行，会提示先退出并返回 6。安全模式跳过启用索引恢复，打开插件页也不会启动 EXE 或脚本、加载 DLL、调用驱动安装器或应用插件主题。仍可导入、检查、停用或移除插件。保留的授权在下次普通启动时按原规则校验。

## 信任与文件

- 进程插件有当前用户的系统权限。能力列表限制宿主协议调用，不能保护本机文件或阻止联网。Job Object 负责生命周期，无法沙箱化不可信代码。安装前应核对发布者、签名和来源。包摘要只用于检测安装后更改。
- 进程内 DLL 可以读取宿主内存。访问冲突、死循环、堆损坏均可能导致宿主退出或无响应。仅启用完全信任的 DLL。加载期间磁盘授权保持关闭，正常退出并成功卸载后恢复授权。宿主崩溃后须手动重新启用。
- 配置根目录下的 `Plugins/<Full|Lite>/` 分成 `packages/<id>/`、`data/<id>/`、`state/<id>.json` 和启用索引 `enabled/<id>`。只向子进程提供自己的数据目录。安装目录按只读约定使用。修改其中任何文件会使授权摘要失效。`.srconfig` 可单独确认导出设置、DSP 参数/旁路、实例与顺序、导航偏好与持久视图状态（`ViewState`，恢复时超 524,288 字符直接报错拒绝而非静默丢弃）。恢复只处理已安装的同 ID 插件，校验后写入并停用，需重新启用。包、私有数据、热重载路径和授权不随文件传输。设置可能包含敏感值。导入含插件动作的规则时沿用可执行步骤保护。
- ZIP 使用 `.srplugin` 后缀，根目录必须有 `plugin.json`，有程序的包还必须含相应入口。最多 4096 项，压缩包与解压后的总文件大小各不超过 1 GiB，路径最多 12 段。清单最多 1 MiB。禁止绝对路径、空段、点段、设备名、备用数据流、重解析点、符号链接、尾点、尾空格、短名波浪号和大小写冲突。目录导入复制文件。暂存校验成功后同卷改名安装。配置经 `ConfigurationFiles.WriteAtomic` 提交。
- 模式 A 的虚拟麦克风插件可以读取 `audio_sink` 流，写入用户已有虚拟线缆的播放端，由会议软件选择线缆的录音端。模式 B 可额外声明 `driver` 相对 EXE 路径（兼容旧名 `installer`，二者只能选一）及 `driver_installer` 权限。只有用户点击独立安装按钮并确认时，才对安装器调用 `runas`。导入、启用和重启都不调用它。宿主不提权，不安装驱动，不生成系统麦克风设备。

从目录导入后可在详情手动开启「目录热重载」。确认可信源目录后才开始监听，合并 500 ms 内的变化。宿主按原导入流程重新暂存、核对 ID、摘要和授权。权限扩大、运行时变化或更换目录会关闭监听。停用、熔断与退出时撤销监听。开发中可在详情复制近期诊断，避免把凭据写入 stderr 或 log。

## 清单

UTF-8 JSON，字段名区分大小写。v1 严格拒绝未知字段。最小进程插件示例见下方。

~~~json
{
  "api": 1,
  "id": "studio.marker",
  "name": "Marker",
  "names": { "zh-CN": "标记" },
  "version": "1.0",
  "runtime": "process",
  "entry": "Marker.exe",
  "permissions": ["automation_action"],
  "nodes": [
    { "id": "mark", "kind": "automation_action", "name": "Add marker" }
  ],
  "settingsSchema": [
    { "key": "color", "name": "Color", "type": "enum", "choices": ["red", "blue"], "default": "red" },
    { "key": "active", "name": "Active", "type": "bool", "default": true },
    { "key": "level", "name": "Level", "type": "int", "min": -10, "max": 10, "default": 0 },
    { "key": "prefix", "name": "Prefix", "type": "string", "maxLength": 32, "default": "" }
  ]
}
~~~

| 字段 | v1 约定 |
|---|---|
| `id`、节点 ID、配置键 | 1–64 字符，以小写英文字母开头，只含小写字母、数字、点、连字符和下划线。不可重名。持久 ID 保持稳定。 |
| `name`、`version`、选项 | 非空文本，最多 96 个 UTF-16 代码单元。插件和节点的 `names` 按当前语言、en-US、name 回退。 |
| `runtime`、`entry`、`interpreter` | `process` 使用 `.exe`、`.ps1`、`.py`、`.js` 或 `.mjs` 入口。`.ps1` 默认用 Windows PowerShell 5.1，可选 `"interpreter":"pwsh"` 切换 PowerShell 7（修改 `interpreter` 需重新授权）。`native_dsp` 对应与宿主架构一致的 DLL。`hybrid` 使用上述进程入口和额外的 `dspEntry` DLL。`declarative` 只提供 `ui`，省略入口。 |
| `nodes` | 最多 256 个。进程支持 `audio_sink`、`audio_source`、`automation_action`、`automation_trigger`、`automation_condition`。纯 DSP 只声明一个 `audio_dsp`。混合包在进程节点之外必须声明一个 `audio_dsp`。纯声明式省略节点或用空数组。`audio_sink` 可设 `internal:true` 仅用于 `audio.tap` 内部采集，不出现在路由画布与输出选择器中。 |
| 元数据（可选） | `description` / `descriptions`（≤512 字符，语言回退同 `names`）、`author`（≤96 字符）、`homepage`（HTTPS 地址，≤512 字符）、`minHostVersion`（如 `"2.20"`）、`editions`（`["Full"]` / `["Lite"]` / 二者）、`arch`（`"any"` / `"x64"` / `"arm64"`）。导入与启用时校验版型、架构与最低宿主版本。 |
| `permissions` | 最多 64 项，必须精确覆盖所有节点种类，进程可选加 `control.read`、`control.write`、`osd.show` 和下文列出的 UI、事件、音频分析权限，带独立安装器的输出插件还要加 `driver_installer`。 |
| `settingsSchema` | 最多 256 个字段，每个含 `key`、`name`、`default`。省略 `type` 时沿用 `enum`。默认值和恢复的值都要通过字段校验。 |
| `nodes[].parameter` | 动作或触发器的单个字段，沿用 `settingsSchema` 的四种类型与校验。通过 `value` 传字符串，例如 `"false"`、`"-25"`。无参数时用空字符串或省略。 |
| `nodes[].parameters` | 仅动作可用，1–128 个字段，键唯一，不能与 `parameter` 同时出现。编辑器在一行内切换参数名并编辑对应值。 |

| 字段类型 | 控件与约束 |
|---|---|
| `enum` | 下拉框，`choices` 包含 2–512 个不同的字符串，默认值须在其中。 |
| `bool` | 开关，取值为 `true` 或 `false`。 |
| `int` | 数值滑块，每步 1。`min`、`max` 默认 0、100，取值范围为 −10⁹ 至 10⁹，下限须小于上限。可选 `scale` 和 `unit` 仅改变显示，见 DSP 示例。 |
| `string` | 单行文本框，允许空字符串，禁止控制字符。`maxLength` 为 1–4096 个 UTF-16 代码单元，默认 128。 |

字段可另给 `names` 语言映射，按当前语言、`en-US`、`name` 回退。为兼容 v1，`configure.settings` 和 DSP 初始化参数仍使用字符串字典。布尔值用小写字符串，整数用不带分组符的十进制字符串。进程插件接收热更新。改变 DSP 的清单设置会重新初始化 DLL（混合包同时重启进程），更换挂载目标无需重启，需要实时更改的控件请使用以下参数导出。

音频和自动化地址使用 `plugin:<插件 ID>/<节点 ID>`。外部源的偏好键使用该地址，分组和应用选择器使用 `ext:plugin:<插件 ID>/<节点 ID>`。触发器持久编号为 8，TriggerApp 存地址并按需追加 `:值`。动作编号为 43，TargetApp 存地址，TargetDeviceId 存选项。39、40 保留停用。节点离线时动作返回失败，已有规则和保存的地址可在节点重新注册后使用。

## 纯声明式运行时

`runtime:"declarative"` 无需程序文件，界面、皮肤和输入动作由宿主解析。无管道、心跳或专用线程，静态界面无需定时刷新。启用时仅挂载界面、主题和热键，停用时一起撤销。沿用相同的摘要、授权、升级和语言回退规则。

~~~json
{
  "api":1,"id":"my.quick","name":"Quick","version":"1","runtime":"declarative",
  "permissions":["ui.page","ui.visuals","ui.modify_existing","osd.show","control.write"],
  "ui":{
    "theme":{"accent":"#20C997","radius":10},
    "views":[
      {"id":"home","slot":"main.sidebar","title":"Quick","titles":{"zh-CN":"快捷操作"},"tray":true,
       "root":{"type":"button","text":"OK","onClick":"notice"}},
      {"id":"mute","slot":"group.context_menu","root":{"type":"button","text":"Mute","onClick":"quiet"}}
    ],
    "actions":{
      "notice":{"type":"osd.show","text":"OK"},
      "home":{"type":"openPage","value":"home"},
      "quiet":{"type":"control","verb":"group","args":["mute","$context","true"]},
      "live":{"type":"run-rule","value":"直播模式"}
    },
    "hotkeys":[{"id":"home","vk":75,"modifiers":3}]
  }
}
~~~

- `ui.theme`、`ui.views[]`、`ui.hotkeys[]`、`ui.events` 至少提供一项。主题沿用 `theme.override` 令牌，视图沿用 `ui.set_view` 的 `ui` 结构，在每个对象内加唯一 `id`。可只做皮肤，或只在 `tray.menu` 等插槽放菜单或按钮。热键最多 128 个，带 `page` 时直接开页，否则调用与热键 ID 同名的动作。
- `ui.actions` 最多 1024 条。节点通过 `onClick`、`onDoubleClick`、`onRightClick` 或 `onChange` 指向动作名。支持 `osd.show`、`openPage`、`control`、`run-rule`、`setState`（直接写入当前或指定 `id` 视图的状态键 `node`）以及 `sequence`（顺序执行 1–16 步声明动作，嵌套上限 4 层并静态拒绝循环）。`openPage` 支持本包侧栏页、`host:<tab>`（`apps`/`devices`[仅 Full]/`hotkeys`/`theme`/`settings`/`automation`/`plugins`/`experimental`）或 `plugin:<插件ID>/<视图ID>`。`run-rule` 仅执行已有且启用的规则。`osd.show` 沿用节流限制。控制和规则按下文读写权限校验。加载清单时不会执行命令。
- 模板字符串支持在 `control.args`、`osd.show.text`、`setState.value`、`run-rule.value` 中嵌入插值（如 `"音量: $value%"`），变量支持 `$value`、`$context` 和 `$state.<键名>`。无表达式求值，不能替换命令名。`control.node` 可指定状态键接收成功结果；搭配 `control.value` 点分路径（如 `"a.b.0"`）可从 JSON 响应提取标量字段。点击动作按 FIFO 队列顺序执行（上限 16），不再因忙碌丢点击；滑块等 `change` 事件按键合并保留最后一次。
- `ui.events`（最多 32 项，需 `events.subscribe`）可将低频事件总线主题（不含 `audio.meter`、`audio.fft`、`dsp.telemetry`、`peer`）直接绑定到声明动作，按需触发更新。
- 可按需声明 `ui.page`、`ui.modify_existing`、`ui.visuals`、`audio.analysis`、`osd.show`、`events.subscribe`、`control.read` 和 `control.write`。无程序入口或驱动安装器。

## 进程控制面

宿主以入口所在目录为工作目录，通过进程创建属性 `PROC_THREAD_ATTRIBUTE_JOB_LIST` 绑定启用 `KILL_ON_JOB_CLOSE` 的 Job，禁止继承句柄。主进程强杀时 Windows 清理 Job 内进程。入口自身必须连接，不能转交给另一个 PID。

**脚本入口**  例如 `"runtime":"process","entry":"main.py"`。随 `plugin.json` 一起导入目录或包，安装后手动启用。脚本和 EXE 使用相同的权限确认、Job Object、工作目录（入口所在目录）、热重载和故障处理。脚本同样拥有当前用户权限。保持安装包只读，运行时文件写入 `configure.data`。

- Windows PowerShell 5.1 使用系统 `powershell.exe -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File`，宿主读取 stderr 时按 UTF-8 优先、失败回退系统 ANSI（CP_ACP）解码避免中文乱码。含中文的 PS 5.1 脚本建议保存为 UTF-8 BOM；管道输出用无 BOM UTF-8 并立即刷新。清单指定 `"interpreter":"pwsh"` 时查找本地 `pwsh.exe`（PowerShell 7）。
- Python 3 优先查找 PATH 中的本地解释器，其次查 PythonCore 注册信息。跳过商店占位别名，不自动安装依赖。启动参数为 `-B -u -X utf8`（保留用户环境变量以便加载虚拟环境/依赖）。用系统安装的 Python 3.7 以上版本。
- Node.js（`.js` / `.mjs`）查找 PATH 与 Program Files 中的 `node.exe` 启动。
- **双工拆分管道（`wire.split_pipe`）**：同步句柄脚本（如 Python / PowerShell）可在 `hello` 帧附加 `"verb":"split"`，宿主随即创建仅限当前用户且校验同子进程 PID 的单向下行管道 `\\.\pipe\<SR_PLUGIN_PIPE>.rx` 并在主管道回复 `{"type":"split","map":"<SR_PLUGIN_PIPE>.rx"}`。插件收到该确认后以只读方式连接 `\\.\pipe\<map>` 专收下行消息、主管道专发上行消息，彻底避免 Windows 同步命名管道读写互锁；省略 `verb` 保持原有单管道兼容。
- 由脚本所在解释器直接连接管道，不能转交子进程。标准输出不是协议通道。异常写入 stderr，详情中可复制。脚本也必须及时处理心跳、挂起和退出。连续三次崩溃熔断停用或界面渲染异常断连时，宿主会弹出明确 OSD 提示并记录日志。

1. 从环境读取 `SR_PLUGIN_PIPE`（管道短名称）和 `SR_PLUGIN_TOKEN`（32 随机字节的十六进制表示）。连接本机命名管道，使用 UTF-8、每行一个 JSON 对象、LF 结束。普通帧和握手上限 32 KiB。上行 `ui.register_view`、`ui.set_view`、`ui.patch_state`、`canvas.draw_list`、`dsp.automate`、`peer.publish`、`peer.send`、`peer.call`、`trigger`、`result`、`log`、`choices`、`events.subscribe`、`control` 可达 10 MiB。下行 `configure`、`action`、`peer.message`、`ui.event` 与带 `payload` 的帧同为 10 MiB。大小按 UTF-8 编码后含 LF 计算。单个字段和节点仍须通过下文的业务校验。不要把令牌写入参数、日志、配置或传给子进程。
2. 启动后 5 秒内发送 `{"type":"hello","api":1,"token":"..."}`。服务器限制当前 SID，检查发起连接的 PID，恒时比较令牌并一次性消费。重新连接需由宿主重启进程。
3. 收到 `{"type":"configure","settings":{"color":"red"},"data":"..."}` 后在 5 秒内回复 `{"type":"register","nodes":["mark"]}`。必须一次注册清单中的全部进程节点，顺序任意。混合包的 DSP 节点可以省略或一起列出。只有 control 时传空数组。`configure` 同时含 `language`、`edition`、`version`（宿主版本）、`theme`（当前生效深浅色：`"dark"` 或 `"light"`）与 `accent`（当前解析后的主强调色，如 `"#2F80ED"`）。切换语言、生效深浅色、主强调色或配置时重发，无需重复注册。
4. 建议每 4 秒发 `{"type":"heartbeat"}`，服务器回复 pong。15 秒未收到心跳、管道中断、非法消息、普通消息超过每秒 128 条会终止本次会话。`canvas.draw_list`、`canvas.surface`、`ui.patch_state` 单独受 UI 队列和绘制预算限制。`dsp.set/get/telemetry/curve`、`osd.show`、`peer.send/publish/get`、`trigger`、`result` 不计入普通消息限速，批量消息按每 64 条约 16 ms 的节奏施加背压。DSP 请求按序执行。高频请求需要回包时请带 `id`，队列拥堵时无 ID 的回包可被省略。失败后延迟 0.5、1 秒重试，连续三次停用并保存。运行满 60 秒后的故障重新计数。手动重启只替换选定实例。
5. 停用时宿主尝试发送 shutdown，给子进程 500 毫秒退出。收到后立即停止工作并关闭映射、事件和管道。对端关闭也应退出。控制写队列最多 64 项，排队的超 32 KiB JSON 负载帧共用 32 MiB，动作等待上限 64 个，插件应持续读管道。

| 方向 | 消息示例和语义 |
|---|---|
| 宿主 → 插件 | `{"type":"open","node":"meter","stream":"s","map":"...","signal":"...","payload":{"kind":"app","source":"...","label":"...","dry":false}}`。按节点方向打开命名共享内存和事件，`payload` 附带音源元数据。每条流有独立的 stream ID。 |
| 宿主 → 插件 | `{"type":"close","stream":"s"}`。停止该流并释放本地句柄。 |
| 插件 → 宿主 | `{"type":"flow","stream":"s","value":"pause"|"resume"|"dry"|"wet"}`。暂停发往该输出的帧，或按流切换干/湿声（`dry` 仅对声明 `preFader:true` 的 `audio_sink` 生效，否则返回 `error: denied`）。 |
| 宿主 → 插件 | `{"type":"action","id":"r","node":"mark","value":""}`。插件 5 秒内回复 `{"type":"result","id":"r","ok":true}`。超时或失败按引擎原有策略处理。 |
| 插件 → 宿主 | `{"type":"trigger","node":"ready","id":"r"}`。只运行匹配本插件节点和参数的已启用规则。可使用冷却、条件、历史与失败策略。 |
| 插件 → 宿主 | `{"type":"control","id":"r","verb":"devices","args":["render"]}`。按下表声明所需权限。 |
| 宿主 → 插件 | `{"type":"reply","id":"r","text":"ok"}`。trigger 的 ok 代表已分派，具体步骤见执行历史。control 返回原控制结果文本。每插件同时处理一个上行请求，忙时返回 error: busy。按实际 UTF-8 帧大小检查，超限返回 `error: overflow`，不截短内容。 |
| 插件 → 宿主 | `{"type":"log","text":"ready"}`。每条最多保留 65,536 个 UTF-16 代码单元，详情预览最近四条，复制详情可取最近 256 条（合计最多约 200 万个代码单元），包含子进程 stderr 和故障信息，不应包含秘密。 |

所有消息共享帧模型，可能带默认的 api、ok 字段。接收方按 type 分派。发送动作结果和心跳时不能等待 trigger 处理完成，否则同一管道上的回调可能互相等待。

### 轻提示与自动化参数

- 声明 `osd.show` 后，发 `{"type":"osd.show","id":"toast","text":"EQ +2 dB"}`。标题固定为本地化插件名，正文为 1–96 个 UTF-16 代码单元，拒绝纯空白、控制字符和格式字符。沿用宿主 OSD 的位置、淡出与静音提示恢复，无需视图或 `osd.replace`。同一插件连续调用会刷新当前提示，80 ms 内合并保留最后一条。不同插件间隔 500 ms。成功返回 `reply` 和 `text:"ok"`，失败返回 `error: denied`、`error: invalid_text` 或 `error: throttled`。
- 例如触发器声明 `"parameter":{"key":"bank","name":"Bank","type":"int","min":0,"max":7,"default":0}`，发送 `{"type":"trigger","node":"change","value":"3"}`。按节点和参数精确匹配，字符串中的冒号、空格保留。参数无效时回复 `error: invalid_trigger`。
- 多参数动作按键传字符串字典。例如 [Probe](../examples/Plugins/Probe/plugin.json) 会收到 `{"type":"action","id":"r","node":"report","value":"Audio","parameters":{"scope":"Audio","prefix":"监听 · ","notify":"true"}}`。旧规则的单值映射到首个参数，新增字段取默认值，现有字段按键恢复。宿主在发出动作前再次校验。多参数的 `value` 镜像首项，单参数旧清单只收原来的 `value`。

### 协作与自动化

同一管道按 `id` 关联 `reply`，请使用唯一请求 ID。控制、触发器、同包 DSP 管理、插件通信分开限流，并发预算分别为 4、4、1、4。繁忙返回 `error: busy`。请异步读取，等待结果期间仍要处理心跳与收到的动作。

- 双方均须声明 `plugins.connect`。发 `peer.publish`，用 `node` 指定公开键，`payload` 可以是任意 JSON，省略即撤回。每个进程最多 128 个公开键，值合计不超过 32 MiB，重启清空。其他插件用 `peer.get` 查询，用 `peer.list` 列出所有在线可通信插件，用 `peer.describe`（`value` 为目标插件 ID）查询其已发布键名与 `public:true` 公开动作。订阅 `"peer"` 事件主题（需 `events.subscribe` + `plugins.connect`）可在键发布/撤回时收到轻量变更通知 `{"target":"插件ID","key":"键名","change":"publish"|"remove"}`（不推送大负载，按需再调 `peer.get`）。跨包请求的 `value` 一律为目标插件 ID，不能指向自己。
- `peer.send` 以 `node` 指定主题，宿主投递 `peer.message`，原样传递主题与 `payload`，并在 `value` 写入实际发送方 ID。成功仅表示已入队。查询与发送都不会启动离线插件。
- `peer.call` 只能调用对方清单中 `public:true` 的 `automation_action`。用 `node` 指定节点，`text` 提供旧式值，`parameters` 提供多参数，`payload` 提供业务数据。宿主校验字段后发送 `action`，`verb` 为调用方 ID。宿主同时执行跨插件调用环路与深度（上限 8）保护，检测到循环调用或超深立即返回 `error: cycle` / `error: max_depth`。返回 `result` 的 `payload` 或失败 `text`，等待最多 5 秒。
- `trigger.payload` 随执行上下文传给动作。`result.payload` 更新后续动作输入，失败用 `ok:false` 和 `text` 说明原因，历史记录保留最多 512 字符。触发方加 `format:"json"` 可取最后的结果或错误。未返回新负载时沿用已有值。
- 插件条件节点声明 `kind:"automation_condition"` 及同名权限，用 `condition`、`node`、字符串 `value:"true"` 或 `"false"` 更新。编辑器可选作前置条件，离线或未上报时条件不成立。规则判断只读缓存。
- 动作或触发器的 string 字段可给 `picker`，可选 app、device、capture、group、file、folder。也可发 `choices`，以 `node` 指定动作或触发器，`verb` 指定字段键，`args` 提供最多 512 个有效字符串。候选项随当前会话有效，旧值仍按字段校验。

### 控制权限

| 权限 | 允许的命令与参数 |
| --- | --- |
| `control.read` | `status`、`rules`（空参列全部、`["get","规则ID"]` 查详情并隐去脚本正文标记 `hasScript:true`、`["history","数量?"]` 查历史）、`devices`、`apps`、`current`、`default`、`outputs-get`、`mirror-status [源]`、`mirror-gain [源,输出]`、`volume-links`、`mic-mute`、`auto-restore`、`diagnostics`、`hotkeys`，以及双参数查询 `route [pid,flow]` 和 `volume [flow,target]` |
| `control.read` | `group` 配 `["list"]` 或 `["status","分组ID"]`；**仅 Full**：`bluetooth`、`airplay`（隐去配对码与封面）、`windows-link`（隐去中继地址/令牌/指纹/共享目录）、`phone ["outputs"]` |
| `control.write` | `default-set [flow,id,role?]`（`console`、`multimedia` 或 `communications`，省略同时切前两项）、`outputs-set`、`cycle-output`、带目标的 `route`、带 `level` 或 `mute` 的四参数 `volume`、`mute`、`mic-mute [true|false|toggle]`、`mirror-gain [源,输出,level|mute,值]` 或 `[源,输出,toggle]`、`volume-links ["set",源,输出1,输出2,...]` 或 `["clear",源]`、`auto-restore ["release","规则ID"]` |
| `control.write` | `group` 配 `["outputs","分组ID","主输出ID","转发ID..."]`、`["input","分组ID","输入设备ID"]`、`["mirror","分组ID","输出ID","level"|"mute","值"]`、`["level","分组ID","65"]`（0–100）、`["mute","分组ID","true"]`（true / false） |
| `control.write` | `group` 配 `["create","名称"]`、`["rename","分组ID","名称"]`、`["delete","分组ID"]`、`["add","分组ID","源目标"]` 或 `["remove","分组ID","源目标或成员键"]` |
| `control.write` | `run-rule` 配已有且已启用规则的 ID 或唯一名称；`rules ["enable"|"disable","规则ID"]`（禁止启用含 `RunPowerShell` 或 `LaunchProgram` 及经 `ExecuteRule` 传递调用可执行步骤的规则）；**仅 Full**：`bluetooth ["enable"|"disable"|"refresh"]`/`["connect"|"disconnect",key]`/`["auto-reconnect",key,"true"|"false"]`、`airplay ["enable"|"disable"|"disconnect"]`、`windows-link ["enable"|"disable"]`/`["connect"|"disconnect",id]`、`phone ["stop-all"]` |

~~~json
{"type":"control","id":"g1","verb":"group","args":["list"]}
{"type":"control","id":"g2","verb":"group","args":["level","my-group","65"]}
{"type":"control","id":"r1","verb":"run-rule","args":["直播模式"]}
~~~

每条请求最多 256 个字符串参数。只读、写入可分开授权，写权限不会自动授予查询。旧清单的 `control` 等价于两项，能力回复同时保留旧名。升级到等价拆分声明无需再次授权。禁止混用旧名和新名。插件无法改写规则库、拦截宿主事件或调用任意 CLI 指令。

创建或改名使用 1–96 字符的有效名称，分组 ID 取自创建回复或 `group list`。`add` 使用 `apps` JSON 返回的 `target`，如 `app:123`、`plugin:my.input/in` 或 Full 的 `ext:…`，需能解析到稳定身份。加入会迁移原分组关系并沿用转发。`remove` 也可传 `group list` 中的原始 `Members[].Key` 以移除离线成员，只有当前仍属该组的成员可以移除，之后转回系统默认输出。文本模式创建成功返回 ID，其余四项成功返回 `ok`。通过 `events.subscribe` 订阅 `group` 可收到变更通知，文本模式 `text` 为组 ID，`value` 为 `create / rename / delete / members / update`，JSON 模式为 `{"target":"组ID","change":"members"}`。成员变动后可重查列表。

### 结构化返回

默认沿用 `text`。每条控制命令或每次订阅可分别指定 `"format":"json"`。成功的控制回复含 `ok:true` 和原生 JSON `payload`，错误仍返回 `ok:false` 和 `text`。只解析整行一次，不要拆分逗号、引号或反斜杠。文本帧上限 32768 字节，JSON 负载帧上限 10 MiB，均包含换行。

```json
{"type":"control","id":"q","verb":"apps","args":["0"],"format":"json"}
{"type":"reply","id":"q","ok":true,"payload":[{"pid":123,"process":"player","label":"A, B","active":true,"target":"app:123"}]}
{"type":"events.subscribe","nodes":["volume","audio.meter"],"format":"json","ui":{"targets":["app:123"]}}
{"type":"event","node":"volume","payload":{"target":"windows:123","percent":65,"muted":false}}
```

| 控制命令 | `payload` |
|---|---|
| `apps` | 数组，小驼峰字段见上例，`label` 同步宿主设置中的应用自定义别名。支持可选偏移量，返回后续全部会话，仍受帧大小限制。含可选 `path`、`windowTitle`、`group` 以及当前音频会话 `volume`（0–100）与 `muted`。无法读取的进程信息会省略。分析目标请取 `target`，外部源的 PID 可以为 0 |
| `devices` | 保留 `Id`、`Name` 大小写，其中 `Name` 优先返回宿主设置中的设备自定义名称；另含 `rawName`（原始系统名称）、`hidden`（布尔，是否在设置中隐藏）及可选格式元数据 `sampleRate`、`channels`、`bitsPerSample` |
| `current`、`volume`、`mute`、`outputs-get`、`group list` | 保留原查询的 JSON 结构和字段大小写，如 `Id`、`Name`、`Percent` 和 `Muted`。`current` 可为 null |
| `group status` | 含数值 `live`、`failed`、`unsupported`、`offline` 的对象 |
| `group create / rename / delete / add / remove` | `{"id":"分组ID","operation":"add"}`，操作名与请求一致 |
| `status`、`rules` | 版本、版型、语言、默认播放与录音端点、在线插件 ID、`theme`（`"dark"` / `"light"`）与 `accent`（解析后的 `#RRGGBB` 强调色），或规则 `id/name/enabled` 数组 |
| `run-rule` 和普通写操作 | 成功返回 `operation/result`，规则额外含 `succeeded`。音量、静音和分组管理保持各自的结构化结果 |
| 其余 | 字符串，如端点 ID、`"default"`、`"ok"` 或操作反馈。ID 即使形似 JSON 也保持字符串 |

结构化事件保留 `node` 主题，`payload` 替代 `value` 和 `text`。`app.session`、`foreground`、`device` 分别提供数字 `pid`、`hwnd`（`foreground` 另附非阻塞读取的 `pid`、`process`、`windowTitle`）、`code`。`device.devices` 含 `id/name/flow/rawName/hidden`（`name` 同步自定义设备名；修改设备别名或显隐触发时另带 `change:"preferences"`），`route.routes` 含 `target/outputs/group`。同一批变化会合并。`mic.mute` 提供布尔值 `muted`。`volume` 含 `percent`、`muted` 和可选宿主标识 `target`。分析事件提供 `target` 和数字 `level` 或频谱数组 `bins`（默认 32 个数）。重新订阅时省略 `format` 或传 `"text"` 恢复旧格式。

## 音频数据面

固定 48,000 Hz，双声道交错 IEEE 754 float32，小端。每帧 8 字节。映射总长 65728 字节。宿主创建自动复位事件，生产者发布数据后调用 SetEvent。消费者等待事件并尽量排空，唤醒可合并。每条流仅一个生产者和一个消费者。输出节点接收多条路由时应按 stream 分开读取并按自己的时钟混音。

| 字节偏移 | 类型 | 内容 |
|---|---|---|
| 0 | uint32 | `0x31525253`，ASCII SRR1 |
| 4 | uint32 | 8192 帧 |
| 8 | uint32 | 扩展头标志位：bit 0 (`1`) 表示已发布下方遥测字段 |
| 64 | int64 | 已提交写游标 W，生产者独占写 |
| 72 | int64 | 宿主累计写入丢帧数（Drops） |
| 80 | int64 | 最近一次写入的单调时间戳（微秒） |
| 88 | uint32 | 状态标志：bit 0 (`1`) = 静音/零增益（`silent`），bit 1 (`2`) = 已暂停（`paused`），bit 2 (`4`) = 干声（`dry`） |
| 128 | int64 | 已消费读游标 R，消费者独占写 |
| 192 | float32[] | 样本地址为 `192 + 8 * (frame & 8191)`，先左后右 |

跨进程共享游标使用自然对齐的 64 位原子 acquire 读取和 release 写入。初值均为 0。写入前检查 `0 <= W-R <= 8192`，空间足够才写样本、发布 W、发信号。空间不足时整块丢弃并累计丢帧，不能等待消费者（插件主动 `flow:pause` 暂停不计入丢帧）。消费者读取已发布区域后再推进 R。读写游标用帧数，不能用字节数。插件源向宿主写，插件输出由宿主写。输入非有限值归零，越界振幅限幅。

音源可选本机设备、系统默认、插件输出、分组和转发，Full 还能选 `android-out:*` 手机输出。应用到手机的转发边执行独立 DSP。`audio_sink` 节点的 `preFader:true` 直接接收路由原声，绕过宿主 DSP 和增益（包括静音），录音时须向用户说明。无 senderId 的 AirPlay 源按名称保持目标，同名发送端无法可靠区分。插件输出可以接收本机进程环回或插件音源。仅设置插件为主输出时，需要已有静音路径或可安全迁移的本地端点，失败会返回错误并保留原路径。混合路由仍有一个 Windows 播放端点。插件 ID 不能设为 Windows 系统默认设备。

Full 的手机、蓝牙、AirPlay 与 Windows Link 接收音频可选插件主输出或转发目标，也可经音频分组路由。接收器在解码及重采样后取分析信号，依次处理源/分组 DSP、分支 DSP、原有播放增益和插件输出增益。插件热重启期间暂停向该目标写入，同 ID 节点恢复后重新打开流。没有新增采集线程。手机自身的原声回放不经过 PC 的 DSP。

## 原生 DSP ABI

~~~c
__declspec(dllexport) int __cdecl sr_init_v1(const unsigned char *settings_utf8, int bytes);
__declspec(dllexport) int __cdecl sr_process_v1(float *stereo, int frames, long long stream);
~~~

初始化接收 UTF-8 配置对象和字节数，无结尾 NUL 保证。返回 0–48000 的固有延迟帧数，其他值拒绝加载。处理函数只在调用期间持有指针，不得缓存。stream 是不透明标识，多个音源可能并发调用。不得跨 ABI 抛异常、分配阻塞资源或执行 I/O。禁用后宿主等待正在执行的调用返回，最长 500 毫秒，超时保留模块以避免释放正在执行的代码，同时撤销下次启动授权，本次宿主进程内禁止重新初始化这个路径的 DLL。

宿主传入 64 字节对齐的 48 kHz 双声道交错浮点缓冲，每次 1–1024 帧。插件原地处理，自行处理 SIMD 尾部，不能越界。宿主复用当前调用栈上的对齐工作区，只提交验证通过的块。非零返回、非有限样本，或单块耗时超过硬上限（15 ms 与两倍块时长取较大值）时立即保留原声并永久旁路；单次轻微超过软上限（1 ms 与半块时长取较大值）时仅放弃该块湿声，连续 3 块超限时再触发永久旁路。已成功提交的前序块保留。耗时只在回调返回后判定，无法抢占卡死的原生代码。重启插件可重试。

在插件卡片设置“DSP 顺序”（−999 至 999，默认 0），数值小的先执行，相同时按插件 ID 的序数顺序。卡片列出同目标同分支已启用的链。顺序独立保存，改变顺序会发布新的处理器列表，无需重新加载 DLL。应用和分组在扇出前处理，每个分组成员独立处理。仅对某条边生效时，宿主从池中取隔离帧，保护其他分支的干声。多本机转发的边延迟加入 MirrorSyncPlanner 的同步窗口计算，不能补偿由插件自身网络或驱动产生的未知延迟。

插件页的效果链支持拖动手柄调整先后、单独旁路和恢复。关掉效果开关会跳过运算与延迟补偿，保留 DLL、参数和进程。故障旁路优先，无法用开关清除。输入预设名称后用加号保存或覆盖，用模板按钮加载。最多保存 256 套（总计 8 MiB），按版型写入 `dsp-presets.json`。预设保存整条链的 ID、目标、边、顺序、旁路、实时参数及附加实例，恢复时要求预设内引用的全部 DSP 已加载（允许宿主同时加载其他无关 DSP，不会导入或启用新代码）。

诊断按需读取计数器。DSP 显示算法申报延迟和最近一次处理耗时。进程音频节点显示当前各流中最长的排队时间（积压帧数除以 48 得到毫秒数）、最近一次宿主传输耗时的最大值和宿主写入丢帧总数。队列读数只覆盖共享缓冲，插件内部损耗、声卡和网络延迟需另测。

### 可选的实时控件和曲线

清单仍为 `api:1`。宿主按导出符号探测能力，优先 `sr_process_v2`，缺少时使用 `sr_process_v1`。新 DLL 可同时导出两个处理入口以兼容旧宿主。`sr_init_v1` 始终必需。

~~~c
__declspec(dllexport) void __cdecl sr_set_paths_v1(const unsigned char *package_utf8, int package_bytes,
                                                     const unsigned char *data_utf8, int data_bytes);
__declspec(dllexport) int __cdecl sr_parameters_v1(unsigned char *utf8, int capacity);
__declspec(dllexport) int __cdecl sr_process_v2(float *stereo, int frames, long long stream,
                                               const int *values, int count);
__declspec(dllexport) int __cdecl sr_curve_v1(const int *values, int count, float *y, int capacity);
__declspec(dllexport) void __cdecl sr_reset_v1(long long instance);
__declspec(dllexport) void __cdecl sr_release_stream_v1(long long stream);
__declspec(dllexport) void __cdecl sr_shutdown_v1(void);
~~~

- 可选 `sr_set_paths_v1` 在 `sr_init_v1` 之前调用，提供包安装目录（只读）和私有数据目录（可写）的 UTF-8 路径，便于加载 IR 脉冲响应或模型权重。
- 可选 `sr_shutdown_v1` 在所有流排空后、`FreeLibrary` 之前调用（不在 Windows Loader Lock 内），便于安全销毁线程池、FFT 计划或原生运行时。

1. 启用 v2 DLL 并成功初始化后，宿主调用可选的 `sr_parameters_v1`。写入 UTF-8 JSON 数组并返回字节数，容量 32768 字节，不含结束 NUL。最多 256 个字段，复用清单的 `int`、`bool`、`enum` 约束和可选 `names`。键必须唯一且与清单字段分开。无效元数据拒绝启用。整数可选 `scale`（1–10000 的整数，默认 1）和 `unit`（1–16 个 UTF-16 代码单元）。以原始整数除以 `scale` 显示，最多四位小数。例如 `[{"key":"gain","name":"Gain","type":"int","min":-120,"max":120,"default":-25,"scale":10,"unit":"dB"},{"key":"q","name":"Q","type":"int","min":1,"max":2000,"default":71,"scale":100}]` 显示 −2.5 dB、0.71。DLL 及曲线回调仍收到 −25、71。
2. 宿主直接在插件卡片绘制滑块、开关和下拉框，按键保存，按数组顺序传入只读的 32 位整数。整数取原值，布尔用 0/1，枚举用从 0 开始的选项下标。缺失或失效的保存值回退到默认值。管理线程保存后原子发布快照，音频线程每包只读一次引用，同包分块共享基值，曲线在每个音频块开始时求值。无参数时 count 为 0，指针可为空。
3. 可选 `sr_curve_v1` 为每组参数生成一条只读响应曲线，v1 处理器也可单独导出它。横轴等距，返回 2 至 capacity 个归一化纵坐标，0 在底部、1 在顶部。默认预览 capacity 为 128。返回无效长度、非有限值或越界坐标时忽略曲线。展开卡片且图表进入可见区或同包进程请求曲线时才在工作线程取样，结果缓存到下一次调参。请保持回调短小并允许与音频回调并发。无需子进程、HWND 或自建绘制线程。参考 [Gain.c](../examples/Plugins/Gain/Gain.c)。

## 混合运行时和 DSP 桥接

`runtime:"hybrid"` 用 `entry` 指定进程 EXE 或脚本，`dspEntry` 指定同包 DLL。权限须含 `audio_dsp` 和其余节点所需权限。宿主先按上述 ABI 初始化 DLL，再通过原 Job 和认证管道启动进程。只有进程注册成功后才将 DSP 接入音频图。断线重连期间先从链路移除，连续失败熔断后卸载。DLL 故障旁路不会被进程强行解除。正常退出前仍关闭磁盘上的 DLL 启动授权。

同一管道发送下列消息，无需另建 IPC。`node` 可省略，指定时只能是本包 DSP 节点。每条请求带独立 `id`，等待对应 `reply` 后再发下一条控制请求，成功返回 `ok:true` 与 `payload`，失败返回 `text`。会话同时只处理一个控制、触发或 DSP 请求。

~~~json
{"type":"dsp.get","id":"a"}
{"type":"dsp.targets","id":"b"}
{"type":"dsp.set","id":"c","parameters":{"gain":"25"},"ui":{"target":"group:实际组ID","edge":null,"order":-2,"bypass":false}}
{"type":"dsp.curve","id":"d"}
~~~

- `dsp.get` 和 `dsp.set` 返回 `state`（`id / target / edge / order / bypass / parameters`）、参数定义 `fields`、故障旁路 `fault`、曲线可用性 `curve`、算法延迟 `latencyFrames`、累计成功帧数 `frames` 和最近处理耗时 `lastMs`。未设置的可空字段可能省略。
- `dsp.set` 只修改给出的字段，`parameters` 是元数据键到原始字符串的字典，使用缩放前整数。`ui.order` 取 −999 至 999。切换 `target` 默认清掉旧边，`target:null` 解除挂载。挂载目标和边必须匹配宿主候选项。更新不重载 DLL，参数快照在音频包边界生效。只在数值变化时发送。
- `dsp.targets` 额外要求 `control.read`，返回与宿主目标选择器相同的 `label / key / edge` 数组。把 `key` 原样传作 `target`，它是持久挂载键，与分析用 PID 目标不同。`dsp.curve` 返回缓存的归一化采样数组，等待上限 500 毫秒。仅需调参或读取自身状态时不需要通用控制权限。

### 多实例、参数自动化与采集

- 在插件详情用目标旁的加号复制当前参数到另一条边。混合包也可给 `dsp.set` 加 `stream`（包内唯一标识符，不得与包 ID 相同）新建或更新实例。省略时操作主实例。用 `dsp.instances` 列出附加实例，`dsp.remove` 配 `stream` 移除。每包最多 128 个附加实例。绑定、参数、顺序与旁路独立，按顺序串联。同一 DLL 只初始化一次，处理函数必须按 64 位 stream 区分并发流，不能把所有音频状态放在同一个全局变量中。
- `audio_dsp` 节点可声明 `automation` 数组。运行时 `dsp.automate` 的 `ui` 使用同一格式，如 `[{"key":"gain","points":[[0,10],[500,80],[1000,10]],"loop":true}]`。仅允许导出的 int 键，原始整数须在范围内。每条曲线 2–4096 个点，时间从 0 开始严格递增，单位毫秒，最长一天。以启用或替换时的单调时钟为起点，各音频块线性插值取整。默认到末点保持，空数组恢复基础参数。动态曲线随实例释放，重启恢复清单值。
- `dsp.telemetry` 读取当前整数值数组。DLL 可导出 `int __cdecl sr_telemetry_v1(int64_t instance, uint8_t* utf8, int capacity)` 返回 UTF-8 JSON 字节数，容量 65536。主实例标识为 0，附加实例使用单调递增的高 32 位实例号（`(instanceId << 32) | (stream & 0xFFFFFFFF)`，消除哈希碰撞）。`sr_telemetry_v1` 与 `sr_curve_v1` 独立加锁不再互相返回 `busy`。为 `dsp.curve` 给出 `ui.count`（2–4096）按当前值重新取样，允许归一化范围之外的有限值。省略 ui 仍取缓存的归一化曲线。两者均支持 `stream`。另支持 `dsp.reset` 主动复位内部滤波/延迟线（宿主在目标/边/旁路变化或移除流时也会自动调用可选 `sr_reset_v1` / `sr_release_stream_v1`）。
- 宿主预设桥接：`dsp.presets`（需 `control.read`）列出 `dsp-presets.json` 中的预设名，`dsp.preset.save` / `dsp.preset.load` / `dsp.preset.delete`（需 `control.write`，`value` 为预设名）读写宿主预设。
- 混合包若同时拥有 `events.subscribe`，可订阅 `"dsp.telemetry"` 主题：仅当插件视图可见时按宿主分析节奏推送有变化的遥测快照（不可见时零轮询开销）。
- `capture:<端点ID>` 是录音目标，另需 `audio.capture`，`device:<端点ID>` 是播放端点。目标可用于 DSP、分析订阅和控件。录音设备只在有采集需求时打开。物理播放设备绑定对宿主送往指定端点的分支和宿主环回采集信号生效。免驱动宿主无法改写其他进程直接发往 Windows 混音器的原声。
- 进程可发 `audio.tap`，用 `node` 指定本包 audio_sink，`value` 传上述端点目标，复用采集并以标准 open/close 环形缓冲接收处理后的音频。要求 `audio.analysis`，麦克风另需录音授权。默认随视图显隐，`ui.background:true` 另需 `audio.background`。省略 value 撤销该节点的采集。应用、设备和分组的分析目标互相独立。其他目标和授权见 [Beta 可选能力](#beta-plugin-extensions)。

## 原生 UI 扩展

### 按权限查询宿主能力

进程插件可在首次 `register` 消息中附加 `"verb":"host.describe"`。支持查询的宿主会回复 `host.capabilities`，未实现的 v1 宿主可忽略该字段。建议保留基本界面，仅收到回复后再开启增强功能。已确认支持此协议后也可在注册完成后单独发送 `{"type":"host.describe","id":"query"}`。可选请求 ID 遵循插件 ID 规则，回复原样带回。

可选版本协商沿用 `host.describe`，也可在带 `verb:"host.describe"` 的注册帧中提供相同 `ui` 字段。`versions` 为客户端各能力的最高版本，`required` 为启动增强功能所需的最低版本。两者各最多 96 个正整数条目。宿主在已授权能力中选取双方兼容的最高版本，目前均为 1。省略 `versions` 返回全部可用版本。缺少必需项时回复 `ok:false` 和 `capabilities.missing`，连接仍保持，插件可退回基础功能。协商不更改授权。

~~~json
{"type":"host.describe","id":"caps","ui":{"versions":{"ui.register_view":2,"group.members":1},"required":{"ui.register_view":1}}}
~~~

可探测 `host.negotiate`、`runtime.declarative`、`runtime.hybrid`、`runtime.scripts`、`wire.large_frames` 和 `ui.register_view`。`maxViewBytes` 报告大帧容量（字节），有 `audio.analysis` 权限时可探测 `audio.fft_config`。`control.write` 增加 `group.manage`、`group.members`，混合包增加 `dsp.get`、`dsp.set`、`dsp.curve`，兼有 `control.read` 时还提供 `dsp.targets`。具体 DLL 的曲线导出以 `dsp.get` 为准。

仅声明 `ui.page` 的插件会收到类似以下回复（`widgets` 节选）。查询不会注册界面或订阅事件。`multiPage` 表示可创建多个侧栏页。`widgets` 列出可用节点类型，`features` 列出已授权的扩展能力。插件应按名称探测，旧宿主缺少这两个数组时沿用基础组件、内联样式和静态指令。请忽略新增的回复字段。节点与指令按视图计数。`maxFps:0` 表示按需跟随宿主窗口的帧时钟。读写分组、运行规则和独立音频目标分别探测 `group.read`、`group.write`、`run-rule` 和 `audio.targets`。2.20 扩展按权限公布 `osd.show`、`control.json`、`events.json`、`action.parameters`、`trigger.typed`。Full 向声明 `audio_sink`、`audio.analysis` 或 `control.read` 的插件提供 `audio.external` 标识，各自仍受原权限约束。原生 DLL 由导出符号协商，不使用管道。

```json
{"type":"host.capabilities","id":"query","api":1,"ok":true,"capabilities":{"permissions":["ui.page"],"slots":["main.sidebar"],"events":[],"multiPage":true,"maxViews":64,"maxNodes":4096,"maxCommands":16384,"maxFps":0,"widgets":["row","text","slider","canvas"],"features":["ui.patch_state","ui.styles","ui.component_args","canvas.draw_list","canvas.bind","canvas.dirty","ui.shared_slots","ui.sidebar","ui.patch_nav","ui.open_page"]}}
```

### 视图与插槽

进程插件用同一条经过鉴权的 v1 管道，发完 `register` 才能发 UI 消息。纯 UI 插件可声明空 `nodes`，注册时也发送空数组。原有 `settingsSchema` 仍由管理页渲染。宿主管理窗口、焦点、线程、DPI 和绘制资源，插件不持有宿主的 D2D 指针。以下 JSON 为方便阅读可以换行，在线路上每条压成一行。顶层 `id` 是本插件内的视图 ID，`node` 指定画布，`ui` 放扩展数据。

### 权限和挂载位置

每个视图的根都接受同一套组件或 `canvas`。所有坐标和尺寸默认使用 DIP。普通页面的坐标原点是内容区左上角，重复插槽的原点是每次提供的局部矩形左上角。

| 清单权限 | slot | 矩形与上下文 |
| --- | --- | --- |
| `ui.page` | `main.sidebar` | 独立侧栏页面，支持多个视图 ID。超出可用高度时用滚轮或滚动条浏览，底部主题切换保持固定 |
| `ui.modify_existing` | `main.header.actions` | 主标题和系统按钮之间的区域 |
| `ui.visuals` | `main.backdrop`, `main.overlay` | 主窗背景与前景，受窗口圆角裁剪。装饰节点不声明手势时透传点击 |
| `ui.modify_existing` | `quickpanel.header`, `quickpanel.footer`, `quickpanel.app_row.trailing` | 标题右侧、底栏右侧和各应用行尾。行上下文是应用 identity。设备报错时优先显示错误 |
| `ui.modify_existing` | `canvas.node.overlay`, `canvas.wire.badge`, `canvas.context_menu` | 画布节点矩形、连线中点上方及应用、设备或连线菜单行。上下文为应用 identity、设备 ID 或连线 key，命中考虑缩放和平移 |
| `ui.modify_existing` | `group.context_menu`, `device.context_menu`, `device.presets` | 分组菜单、画布设备菜单和输出设备预设菜单。`context` 分别提供分组 ID 或设备 ID。菜单点击返回事件，控制音频另需写权限 |
| `ui.visuals` | `osd.replace` | OSD 内容区，上下文为标题与正文。沿用原生显示时间、位置、点击穿透和淡出。空画布、位置调整或失联时使用原生绘制 |
| `ui.modify_existing` | `tray.menu`, `hotkeys.register` | 托盘菜单行、快捷键页顶部。实际注册快捷键另发同名消息 |
| `events.subscribe` | 事件总线 | 订阅通知，无权发控制命令 |
| `audio.analysis` | 音频分析 | 允许使用电平和频谱控件。订阅分析事件还需 `events.subscribe` |
| `ui.visuals` | 其他 | 主题覆写和共享像素面，像素面还须有目标插槽权限 |

同一插件最多 64 个视图，`main.sidebar`、`tray.menu`、`*_context_menu`、`device.presets`、`main.header.actions` 与 `quickpanel.*` 均允许按不同 ID 并列多个视图；`osd.replace`、`main.backdrop`、`main.overlay` 仍每插件限一个。`tray.menu` 与 `*_context_menu` 插槽还支持直接在视图对象上提供 `menu` 原生菜单数组（支持 `icon`、`checked`、`disabled`、`separator`、`items` 多级子菜单、`$context`/`$state.*` 插值、`openPage` 和声明式 `action`），此时可省略 `root`。侧栏页可在 `ui` 中设置 `title` 和语言映射 `titles`，按当前语言、`en-US`、`title` 顺序回退。标题最长 96 字符，不能含控制或格式字符。宿主保留插件名以标识来源，未给标题时显示插件名，存在多个未命名页时追加视图 ID。每个页面单独接收状态补丁、挂起与恢复。不同插件按启用顺序共存。菜单逐项排列，工具栏等共享区域横向均分（`main.header.actions` 右对齐，始终为标题栏保留 ≥88 DIP 拖拽区），`main.backdrop`、`main.overlay`、`canvas.node.overlay` 按顺序叠画。`osd.replace` 独占，优先使用最后启用的在线实例。使用相同 ID 重新提交可替换视图，并释放旧的画布、映射和交互状态。发送 `{"type":"ui.remove_view","id":"studio"}` 撤下视图。断管、超时、停用或重启会清除本会话的注册，重新选取仍在线的提供方，没有提供方则恢复原生界面。重连需要重新注册。

### 原生侧边栏入口

`ui.sidebar` 表示支持可选的 `ui.nav`。宿主将页面排在内置导航之后，统一处理悬停、按压、选中、切页、折叠和高 DPI。标题使用 `ui.title` 和 `ui.titles`，提示与无障碍名称保留插件来源。未提供 `nav` 时使用默认拼图图标。

```json
{"type":"ui.set_view","id":"studio","ui":{"slot":"main.sidebar","title":"Monitor","titles":{"zh-CN":"信号监测"},"nav":{"group":"Signal Studio","order":10,"path":"M 2 12 L 6 12 L 9 4 L 13 20 L 16 9 L 18 12 L 22 12","badgeColor":"#36D5AB"},"root":{"type":"text","text":"Signal Studio"}}}
```

| 字段 | 规则 |
| --- | --- |
| `icon` 或 `path` | 二选一。`icon` 使用[内置图标名](../Native/Product/Ui/UiIcons.cs)，例如 `Speaker`、`Microphone`、`Plugins`。`path` 是 24 × 24 坐标系内的线条，跟随主题和选中颜色。由 `M x y` 起笔，支持 `L x y`、`C x1 y1 x2 y2 x y` 和 `Z`。命令与数字用空格或逗号隔开，坐标 0–24，至少一段线或曲线，最多 1024 字符、192 个标记。 |
| `order`、`group` | 整数 −999 至 999，默认 0，较小值靠前。非空同名组连续排列，区分大小写，最长 32 字符。组的位置取首个可见页面的顺序，组内同序保留原注册顺序。空字符串取消分组。 |
| `hidden` | 默认 `false`。隐藏保留页面和状态，当前页被隐藏、撤下或断开时返回插件管理。 |
| `badge`、`badgeColor` | 徽标是最多 6 个 UTF-16 代码单元的字符串。`""` 清除，`"•"` 显示圆点，其他文字或数字在展开时显示为标签、折叠时显示为圆点。颜色可用主题令牌或十六进制色，默认 `@accent`。 |

确认 `features` 包含 `ui.patch_nav` 后，可单独修改入口，每个视图每秒最多 10 次。`ui` 直接放需要变更的字段，未提供的字段保持原值。无需重新提交组件树。页面挂起后停止高频刷新，可在可见性变化时更新一次徽标。以下为两条独立消息。

```jsonl
{"type":"ui.patch_nav","id":"studio","ui":{"badge":"LIVE"}}
{"type":"ui.patch_nav","id":"studio","ui":{"badge":"","icon":"Speaker"}}
```

用户可在插件详情的「侧边栏页面」中设置分组、顺序和显示开关。设置按插件 ID 与视图 ID 本地保存，仅覆盖用户改过的字段。还原按钮恢复插件当前声明值。请在更新版本时保留稳定的视图 ID。

### 跳转到侧栏页

- 在 `main.sidebar` 视图的 `ui` 里设置 `"tray":true` 添加托盘快捷入口。也可发送 `{"type":"hotkeys.register","id":"show","ui":{"vk":75,"modifiers":3,"page":"studio"}}`，按下组合键时打开页面并送达原有热键事件。两者都需 `ui.page` 和 `ui.modify_existing`。
- 可点击节点可写 `{"type":"accent_button","text":"FFT","openPage":"analyzer"}`，也支持跳转到宿主原生页（`"host:apps"`、`"host:devices"`[仅 Full]、`"host:hotkeys"`、`"host:theme"`、`"host:settings"`、`"host:automation"`、`"host:plugins"`、`"host:experimental"`）或其他已上线插件的未隐藏页（`"plugin:<插件ID>/<视图ID>"`）。仅在用户点击时跳转。插件管理页也提供入口。
- 自动化编辑器的插件动作可直接选择侧栏页。保存的地址形如 `plugin:example.studio/@page/analyzer`。页面离线或隐藏时跳转失败。协议不提供任意抢焦点的指令。

### 声明式树、模板与状态

~~~json
{
  "type":"ui.set_view","id":"studio","ui":{
    "slot":"main.sidebar",
    "state":{"n":2,"advanced":true,"gain0":32,"gain1":80},
    "styles":{"panel":{"background":"@surface.card","radius":10,"hover":{"border":"@accent"}}},
    "components":{"fader":{"type":"slider","id":"level","$bind":"$arg.key","style":"panel","weight":1}},
    "root":{"type":"column","padding":12,"gap":8,"children":[
      {"type":"toggle","text":"EQ","$bind":"advanced"},
      {"type":"row","when":"advanced","children":[{"for":"n","template":{"use":"fader","args":{"key":"gain$index"}}}]},
      {"type":"canvas","id":"plot","height":96,"style":{"radius":12,"clip":true}}
    ]}
  }
}
~~~

发送 `{"type":"ui.patch_state","id":"studio","ui":{"gain0":55,"advanced":false,"gain1":null}}` 合并增量。值可为字符串、数值、布尔，null 删除。最多 4096 键，每值 32768 字符，总计 524288 字符。键使用清单标识符语法。普通值修改保留树和滚动位置，只有 `for` 或 `when` 依赖变化才重新展开模板。失败的更新不会覆盖前一份有效状态。视图状态在会话内有效，跨重启持久化由插件自己写私有目录。

- `use` 引用当前视图 `components` 里的模板。重复使用可指定不同的实例 `id`。`for` 引用计数键，配合 `template` 展开 0–1024 次。`$index` 替换 ID、绑定键和文字中的零基索引。重复项和模板实例自动增加 ID 前缀。根节点须始终展开为一个节点。
- `ui.component_args` 支持在 `use` 上传入 `args` 对象，最多 128 个字符串参数。模板内的 `id`、`text`、`$bind`、`for`、`when`、样式名可用整个字符串 `$arg.键名` 取值。每次调用有自己的参数作用域，子模板须显式传参。`ui.styles` 支持把样式对象集中在视图的 `styles` 中，用 `"style":"名字"` 复用。未解析的参数或样式引用会拒绝本次展开。
- `when` 引用状态键，值为 true 或 1 才显示。`selected`、`disabled` 可为布尔量或状态键。节点 `$bind` 指定读写键，读取不到时使用 `text` 或字符串 `value`。修改时先更新本地状态，随后发 `ui.event` 的 `change`，插件可用 patch 校正。文本里的首个 `$context` 替换为当前插槽的上下文。
- 最多展开 4096 个节点，模板和循环调用也计入预算，深度不超过 32。节点 ID 在展开结果中唯一，不超过 128 字符。交互节点建议明确写 ID。未知节点、越权请求和超限提交会收到 `ui.error`，其中 `id` 关联原请求。

| 布局 | 属性与行为 |
| --- | --- |
| `row`, `column` | `children` 按行或列排列。`gap` 默认 6，`padding` 内边距，`align` 为 stretch、start、center、end，`justify` 控制主轴剩余空间。`wrap` 允许换行或换列。按子项 `weight` 分配剩余长度 |
| `grid` | `columns` 指定列数上限，`minWidth` 指定最小列宽，宽度不足时减少列数 |
| `stack` | 按列表顺序覆盖。子节点可指定 `anchor` 如 top-left、center、bottom-right，`x`、`y` 是可为负的偏移 |
| `split` | 默认水平，`vertical:true` 改为垂直。按权重分割，缺省权重 1 |
| `scroll` | 纵向滚轮滚动并裁剪，内容高度由各子项的高度和边距决定 |

尺寸、`margin`、`padding`、`gap`、`weight` 可放在节点或 `style` 中，后者优先。尺寸为 `width`、`height`，内外边距是四边统一数值。背景色 `background` 配合 `gradient` 结束色创建线性渐变，默认垂直，`horizontal:true` 切为水平。另有 `color`、`accent`、`border`、`stroke`、`radius`、`opacity`（0–1）、`clip`、`shadow`、`fontSize`、`fontWeight`。颜色采用 #RRGGBB、#AARRGGBB 或下文 Token。状态样式放在 `style.hover`、`style.active`、`style.selected`、`style.disabled` 中，例如 `{"background":"@surface.card","hover":{"background":"@accent","color":"@text.onAccent"},"transition":140}`。颜色、圆角和透明度的过渡使用宿主 UiFrameClock，`transition` 范围 0–600 毫秒，默认 120。原生按钮的悬停、按压和选中反馈复用宿主交互，开关、分段、进度与滑块值也支持过渡。拖动滑块即时跟手，系统关闭动画时跳到目标值。动画收尾后停止请求帧。

| 控件 | 字段 |
| --- | --- |
| `box`, `text`, `divider`, `spacer` | 文本用 `text` 或 `$bind`，`tabular-nums:true` 使用等宽数字字体，支持单节点 `fontFamily` 与 `italic:true`（或 `style.fontStyle:"italic"`），`wrap:true` 允许换行，`autoHeight:true` 按可用宽度测高（已适配 `grid` 折列宽度），`align` 选 left/center/right，`valign` 选 top/center/bottom，`ellipsis:false` 关闭省略 |
| `icon`, `image` | `icon` 填内置 UiIcon 名称，如 Speaker，或指定数字 `pid`（优先显示用户在设置中替换的应用自定义图标）、矢量 `path`。`image.src` 为包内相对 PNG 路径或 `data:子目录/封面.png`，上限 16 MiB，异步解码，支持 `fit:"fill"|"contain"|"cover"`。替换图片后发 `ui.image_dirty`，`id` 为视图，`node` 为图片节点 ID 或画布贴图路径 |
| `button`, `toggle`, `slider`, `range_slider`, `knob` | 开关为布尔值，滑块与旋钮使用数值 `min`、`max`（范围 −10⁹ 至 10⁹，默认 0–100），可选 `step` 步进与 `scale:"log"` 对数刻度（需 `min > 0`）。滑块支持 `vertical:true`，`range_slider` 绑定 `"low,high"` 双滑块区间，旋钮按垂直相对位移拖动（按住 Shift 精调） |
| `collapsible` | 原生卡片折叠面板，支持 `title`/`text`、`icon`、`headerHeight`（默认 34）、初始 `expanded:true` 或 `$bind` 双向布尔状态，展开时纵向排列 `children` |
| `segmented`, `select` | `options` 为字符串数组（最多 512 项），也支持 `optionsBind` 绑定含 JSON 字符串数组的状态键，通过 `ui.patch_state` 热更新候选项而不重建视图树 |
| `text_input`, `hotkey_recorder`, `color_picker` | 文本默认 4096 字符，`maxLength` 最多 32768，`multiline:true` 支持多行编辑、键盘组合录制和宿主颜色选择器。录制只产生值，不自动占用快捷键 |
| `device_picker`, `app_picker`, `file_picker` | 用户选择后返回端点 ID、应用 identity 或本机路径。`device_picker` 与 `app_picker` 同步宿主自定义别名并在选中后自动显示可读名称；`device_picker` 默认过滤设置中隐藏的设备，支持 `includeHidden:true` 显示全部、`includeDefault:true` 按需包含“系统输出 / 系统输入”默认项（遵循隐藏勾选与自定义别名）、`flow:"render"|"capture"` 按方向筛选；`file_picker` 可选 `filter`（如 `"WAV (*.wav)|*.wav|All (*.*)|*.*"`）、`save:true` 保存对话框与 `defaultExt` |
| `card`, `section_header`, `badge`, `progress` | 原生卡片、带 `icon` 的节标题、徽标和进度。进度使用 `min`、`max`，默认 0–100 |
| `accent_button`, `secondary_button`, `icon_button`, `menu_button` | 主按钮、次按钮、图标按钮及菜单，可设 `icon`。菜单用 `options`，最多 512 项 |
| `checkbox`, `radio`, `settings_switch` | 复选、单选（共用绑定键，每项设置 `option`）、设置开关行（可带 `hint`、`icon`、`divider`） |
| `volume_slider`, `value_slider`, `numeric` | 音量滑块、普通滑块和数值弹窗。音量滑块支持 `muted` 与 `peak`（0–1 数值或状态键） |
| `search`, `folder_picker`, `group_picker` | 原生搜索输入、文件夹和分组选择。返回文本、目录路径或分组 ID，`group_picker` 选中后自动显示分组名 |
| `tabs`, `dock_rail`, `reorder_list` | 使用最多 512 个字符串的 `options`。前两者按选项文本绑定，停靠栏可指定 `icons` 数组。`reorder_list` 也支持提供 `children` 自定义每行组件（可选 `itemHeight`，默认 38），左侧 28 DIP 手柄拖动排序、右侧子控件独立交互；拖动排序后 `change` 返回从 0 开始的索引序列，如 `"2,0,1"` |
| `meter`, `spectrum`, `curve` | 前两者直接读取宿主后台共享分析结果（不阻塞 UI 线程，保留立体声防反相抵消）。`meter` 可设 `stereo:true` 绘制双声道 L/R 条；`spectrum` 可设 `scale:"log"` 按 20 Hz–24 kHz 对数分频。曲线值为 2–2048 个逗号分隔的 0–1 纵坐标，横向等距，拖动最近控制点 |
| `canvas` | 使用节点 ID 或 `canvas` 字符串关联图层，先贴像素面后绘制指令。可在任何插槽独立作为根或嵌入布局 |

视图可声明 `persist:["gain","page"]`，仅恢复列出的标量状态。宿主以插件和视图 ID 分区，输入和补丁更新后合并 250 ms 内的落盘，停用时刷新。每包持久字段的键和值合计最多 524288 个字符，优先保留原有快照。不要保存口令或每帧采样。视图的 `minWidth` 指定共享槽位最小宽度，默认 24 DIP，空间不足的尾部视图通过省略号菜单打开。装饰层仍然叠放。

### 手势、可见性与事件

节点可指定字符串动作名 `onClick`、`onDoubleClick`、`onRightClick`、`onWheel`、`onDrag`、`onDrop`、`onEnter`、`onLeave`、`onScroll`（`scroll` 滚轮或拖滚动条时上报新偏移），以及鼠标光标 `cursor`（`arrow`/`hand`/`ibeam`/`crosshair`/`move`/`ew`/`ns`/`nwse`/`nesw`）。右键菜单可给 `menu` 字符串数组，选择后返回 `menu` 事件。将路由画布上的应用或设备节点拖入同窗中的投放区域，返回 `app:<identity>` 或 `device:<id>`。若插件页根节点声明 `onDrop`，也可直接拖到它的侧栏入口，宿主会切到该页，投放坐标和宽高置零。成功投放不改变原画布布局。画布的 `hit` 区支持 down、move、up、enter、leave、onDrag、onWheel 与 `cursor`，点击聚焦后接收 keyDown、keyUp，Esc 释放焦点。

~~~json
{"type":"ui.event","id":"studio","node":"plot","verb":"onDrag","text":"","args":["12","7","240","96","adjust"]}
~~~

`text` 是上下文，`args` 前四项是相对命中区的 X、Y、宽、高（不受 DPI 影响），最后一项是动作名、change 的绑定键或键盘 Ctrl/Shift/Alt 的三位标志。非定位事件忽略坐标。`value` 可为修改值、指针按钮、滚轮刻度、虚拟键码或投放对象。输入输出沿用 v1 的字符串约定。

鼠标进入与离开时，`verb` 分别为 `enter` 和 `leave`，`args[4]` 返回 `onEnter` 或 `onLeave` 声明的动作名。画布的 `hit` 指令可单独覆写这两个动作，未指定的动作沿用画布节点的声明。`node` 仍为命中区 ID。鼠标离开整个窗口时使用最后记录的指针位置计算相对坐标。

每个视图初始收到 `ui.suspend`，首次实际可见发 `ui.resume`，随后以及每次视口宽高或 DPI 变化时宿主主动推送 `ui.resize`（`id` 为视图 ID，`payload` 含 `width`、`height`、`dpiScale`、`widthPx`、`heightPx`，便于响应式布局与按物理像素重建 `canvas.surface`）。最后一个承载窗口隐藏、最小化、菜单关闭或切出页面时再次发 `ui.suspend`，均带视图 `id`。挂起时插件必须停止该视图的高频更新并保持原协议心跳。宿主保留最后状态，取消绘制调度。每视图共用 16384 条指令、最多 64 份指令表。相同指令、未改变的脏区和无变化的状态补丁无需持续重绘。脏帧交由宿主窗口的 UiFrameClock 合并，随显示器刷新，不设固定 60 Hz 提交上限。每个窗口每帧最多处理 81920 个节点和指令、8192 个命中区。每个进程最多排队 16 条 UI 消息，满时通过管道施加背压。

- 发送 `{"type":"events.subscribe","nodes":["foreground","volume","audio.meter"]}` 替换订阅，空数组取消。`event` 的 `node` 为主题。`app.session` 报告新播放会话 PID，`foreground` 报告前台 HWND，`device` 报告设备广播代码，`route` 是重新查询路由的通知，`volume` 返回宿主写入的百分比和静音位（逗号分隔，`text` 是相关标识），`mic.mute` 为全局麦克风静音操作结果。需要查询或改变状态时另行声明 `control.read` 或 `control.write`。
- `{"type":"events.subscribe","nodes":["audio.meter","audio.fft"],"ui":{"targets":["app:123","device:端点ID","group:分组ID"]}}` 同时订阅多个目标，需要 `events.subscribe` 和 `audio.analysis`。默认替换全部订阅，`targets` 可列一个或多个目标，重复项自动合并。省略时沿用 `system`（排除宿主进程树）。`windows:123` 会规范成 `app:123`，也支持插件音源 `plugin:example.fm/radio`。回复的 `text` 是目标，默认系统流省略该字段。`audio.meter` 的 `value` 为 0–1 峰值，`audio.fft` 默认为 32 个逗号分隔的幅度值。
- 订阅可加 `"ui":{"fftSize":2048,"bands":128,"scale":"log","stereo":true}`，控件可写 `{"type":"spectrum","fftSize":4096,"bands":256,"scale":"log"}`。窗口可选 512（默认）、1024、2048、4096 点，频段数为 1 至 `min(512, fftSize/2)`，默认 32。`scale:"linear"`（默认）等宽分段，`"log"` 按 20 Hz–24 kHz 对数分段。`stereo:true` 时 `audio.meter` 额外附带 `levelL`、`levelR`、`rms`。增量订阅保留未指定项。不同精度与频率按轨独立调度、共享同源采集。
- Full 外部源通过 `apps` 结构化返回的 `target`，或 `{"type":"app_picker","analysisTarget":true,"$bind":"target"}` 选择。把这个值原样传到 `ui.targets` 或电平和频谱控件。外部目标以 `ext:` 开头，键中的百分号和换行分别编码为 `%25` 和 `%0A`。缺少稳定标识的 AirPlay 发送端仅在当前连接有效。省略 `analysisTarget` 保留旧选择器值。
- 控件可直接写 `{"type":"spectrum","source":"app:123"}` 或 `{"type":"meter","source":"$target","scope":"device"}`。后者从状态读取选择器返回的裸设备 ID，分组用 `scope:"group"`。没有按视图或插件计数的目标上限，仍受帧、节点和系统资源限制。
- 默认在视图可见时按需运行，首次读数后有变化才推送。`ui.hz` 取 1–240，默认 20，实际频率取决于调度和管道背压。显式授权 `audio.background` 并设置 `ui.background:true` 可无界面持续接收，挂起仍停止绘制。最后一份需求撤销后释放采集。同源共用采集，队列拥堵时轮转分发。应用按进程树环回，设备使用本机播放端点环回，分组对当前 Windows 播放进程、插件音源及 Full 外部源混合后再做 Hann 窗 FFT。受保护内容、不支持的端点或资源不足的流可能没有读数。
- `{"type":"hotkeys.register","id":"show","ui":{"vk":75,"modifiers":3}}` 请求 Alt+Ctrl+K。修饰位为 Alt 1、Ctrl 2、Shift 4、Win 8。最多 128 个，需至少一个修饰键。注册结果为 `hotkeys.result` 的 `ok`，触发为 `hotkey` 加 ID，`vk:0` 注销。

- OS 文件或目录投放给命中的 `onDrop`，逐项返回 `file:<路径>`。插件扩展页不会触发管理页导入。任意控件可写 `tooltip` 和 `keyboard:true`，聚焦后收到 keyDown、keyUp、char，后者传完整 Unicode 字符。`consumeEscape:true` 让聚焦节点先处理 Esc。滚动条可拖动，`ui.scroll` 用视图 id、滚动节点 node 及 `ui.offset`（DIP）定位。
- 菜单数组也接受对象，`label/value/icon/checked/disabled/items` 表示标题、返回值、图标、勾选、禁用和子项。`separator:true` 插入分隔线。最多 6 层子菜单，合计 1024 项。
- 进程可发非阻塞原生弹窗 `ui.confirm`（确认弹窗）或 `ui.prompt`（文本输入弹窗：`text` 为提示、`value` 为初始值、可选 `ui.placeholder` / `ui.password` / `ui.maxLength`，确认后 `reply` 返回 `ok:true` 与输入 `text`），两者均需 `ui.page` 或 `ui.modify_existing`。另有 `ui.shell` 权限的进程可发 `shell.open`，`value` 必须为 HTTPS 地址，或配合 `verb:"folder"` 给出插件私有数据目录下的相对目录（根目录用 `.`）。宿主以非阻塞确认窗显示真实目标，确认后才打开。结果见 reply.ok。每次关闭后等待一秒。
- 视图的 `frames:true` 启用可见时的 `ui.frame`，value 为单调时钟毫秒数字符串，跟随宿主帧调度，拥堵跳帧。静态视图请省略。
- `events.subscribe` 默认替换，`verb:"add"` 或 `"remove"` 增量修改主题，保留未指定的参数。新增 `rule`（规则 ID 和执行结果）、`external`（Full 音频源连接/断开）、`theme`（当前生效 `"dark"` / `"light"`，或插件覆写的 `override` / `removed`，JSON 负载另附当前解析后的 `accent` 十六进制色值）、`language`、`preferences`（`devices` / `apps`，用户修改设备或应用别名、设备显隐勾选或应用自定义图标时通知；设备侧变更同时触发 `device` 事件）、`main`、`quickpanel`、`plugin`（上下线）。JSON 用 target 和 change，文本用 text 和 value。切换语言、生效深浅色或主强调色也会主动重发 configure。

### 主题

`{"type":"theme.override","ui":{"accent":"#138A80","surface.card":"#26333B","font":"Segoe UI","radius":10,"opacity":94}}` 替换该插件的整组覆写，空对象清空。支持 `accent`、`accent.iconInk`、`surface.window`、`surface.bg`、`surface.alt`、`surface.card`、`text.primary`、`text.secondary`、`border`、`accent.hover`、`accent.pressed`、`accent.disabled`、`accent.peak`、`nav.hover`、`nav.selected`、`slider.bg`、`overlay`、`text.onAccent`、`success`、`fail` 的十六进制颜色、字体族、0–24 DIP 的窗口、卡片与按钮/控件动态圆角、20–100 的背景不透明度百分比。可选 `monoFont` 等宽字体和 `background` PNG（同 image 路径，主窗与快面板）。`enabled:false` 暂停本份覆写。`priority` 整数从低到高逐键合并，同级按启用顺序，不写入用户配置。高对比度模式优先保留原生颜色。样式引用在键名前加 @，还可用 `@accent.hover`、`@accent.pressed`、`@text.onAccent`、`@success`、`@fail`。

### 同帧直接绘制

~~~json
{"type":"canvas.draw_list","id":"studio","node":"plot","ui":[
  {"op":"clip","w":240,"h":96},
  {"op":"gradient","color":"@surface.card","end":"@surface.alt","radius":8},
  {"op":"bezier","p":[10,80,60,0,160,80,210,10],"stroke":2,"color":"@accent"},
  {"op":"hit","id":"gain","x":10,"y":10,"w":200,"h":70},
  {"op":"pop"}
]}
~~~

每次原子替换指定画布的指令表。矩形字段为 `x,y,w,h`，宽高默认画布尺寸。`clip` 和 `transform` 入栈，`pop` 逆序出栈，必须平衡且深度不超过 8。`transform.m` 是可逆的六元素矩阵 [m11,m12,m21,m22,dx,dy]。命中区随矩阵逆变换并受裁剪约束。

- `rect`（可带 radius）、`ellipse` 使用 color。stroke 大于 0 描边，否则填充。`gradient` 为 color 到 end 的圆角渐变，或给 `colors` 数组设置 2–32 个等距色标，horizontal 选择水平方向。
- `polyline.p` 为交替 X、Y，最多 8192 点，每表折线共 32768 点。`bezier.p` 为起点、两个控制点、终点共八个数。`path.path` 使用 24×24 坐标，支持空格或逗号分隔的绝对命令，如 `M 1 12 L 7 20 C 10 18 16 4 23 2 Z`。
- `text` 支持 text、$bind、size、color、tabular-nums、wrap、align、valign、ellipsis 与 weight（100–900）。`image` 通过 src 贴图。`app_icon.pid` 指向进程。`hit.id` 是可返回的区域标识。
- 有 `canvas.bind` 时，`x/y/w/h/radius/stroke/size` 可使用 `{"$bind":"peak","scale":220,"offset":2}`。每次绘制从当前状态读取数值，乘以 scale（默认 1）再加 offset（默认 0），结果仍受原字段范围约束。键缺失或值无效时使用字段默认值。这样电平条和命中区可以只发 `ui.patch_state` 就同步更新。

路径最多 65536 字符、16384 个词元。显式写出每条命令，使用十进制有限数。另支持 H、V、Q 和 A，圆弧参数依次为两个半径、旋转角、大弧标志、顺时针标志、终点 X 与 Y。路径用 `fill:true` 填充，路径和三次贝塞尔可用 `dashed:true` 绘制虚线。

### 共享像素面

1. 发 `{"type":"canvas.surface","id":"studio","node":"plot","ui":{"width":480,"height":192}}` 申请物理像素面。宿主回复同类型消息，`map` 为宿主创建的随机本地映射名。每个视图一面，最多 64 个视图，每插件总面积最多 67,108,864 像素。边长 1–16384，面积最多 33,554,432 像素。重建至少间隔 250 毫秒。
2. 从偏移 0 开始连续存放两页，没有头部。行序从上到下，步长 width×4，像素为预乘 Alpha 的 BGRA8，第二页偏移 width×height×4。不要写仍在等待确认的页。
3. 写完再发 `{"type":"canvas.surface","id":"studio","node":"plot","ui":{"plane":1,"x":12,"y":8,"width":80,"height":32}}`。坐标相对于完整像素面，省略矩形时整页刷新。宿主校验边界、复制脏区并回复 `surface.ack`，value 是可复用的页号。连续版本用 ID2D1Bitmap::CopyFromMemory 局部刷新，跨版本或重建目标时使用完整宿主副本。位图按控件 DIP 范围缩放，和矢量层一起提交给 UpdateLayeredWindow。

插件绘制全部由宿主窗口合成。旧版窗口扩展请求会收到 `ui.error` 和 `unsupported_extension`，不会导致会话重启。宿主渲染插件时遇到异常会报告 `render_failed`，撤销该会话的 UI、主题和热键，恢复原生界面或上一位在线提供方。重启插件可重新注册。

<a id="beta-plugin-extensions"></a>

## Windows Beta 可选能力

协议仍为 `api:1`。旧清单、管道帧和 DSP ABI 可继续使用。先查询 `host.describe` 的 `features`，按可用能力发送请求。纯声明式插件需要在分发前确认目标宿主支持新控件。旧宿主在启动子进程前即校验清单，新增权限需单独提供兼容包。旧包无需补权限。

### 按需音频采集

`audio.tap` 要求同一插件声明 `audio_sink` 节点和权限、`audio.analysis`。每个节点只能保持一项采集，省略 `value` 撤销。下例中的 `monitor` 是节点 ID。

```json
{"type":"audio.tap","id":"watch","node":"monitor","value":"default","ui":{"health":true}}
```

| 能力 | 目标和行为 |
| --- | --- |
| `audio.tap.default` | `default` 跟随默认播放设备。固定设备继续用 `device:<端点ID>`。录音仍用 `capture:<端点ID>` 并单独授权 `audio.capture`。 |
| `audio.tap.app` | `app:1234` 按进程树采集，接受 `windows:1234` 别名。额外需要 `audio.apps`。进程结束后由插件重新选择进程，避免误采复用的 PID。 |
| `audio.tap.group` | `group:<分组ID>` 同样需要 `audio.apps`。按需跟踪成员，按本机时钟对齐，48 kHz 立体声，10 ms 一块，约 30 ms 缓冲。分组就绪表示存在成员，不能证明每个成员正在发声或设备间采样时钟完全同步。 |
| `audio.tap.raw` | `ui.raw:true` 读取该采集点 DSP 之前的 PCM。保留输出节点电平。缺省仍使用处理后的流。 |
| `audio.tap.health` | `ui.health:true` 在状态变化时接收 `audio.health`。以 `node` 和 `stream` 关联流，`value` 为 `starting`、`ready`、`offline` 或 `retrying`，`text` 为重试计数。端点连续失败时短暂重试，之后等待设备通知。 |

后台采集必须另外声明 `audio.background` 并指定 `ui.background:true`。只需要电平、频谱时继续使用分析订阅。只有分组混音、可视分析或遥测等有相应需求时才启动分析工作线程。

### 自动化、消息与控件

- `condition.compare` 支持 `{"type":"condition","node":"loud","verb":"compare","payload":{"actual":80,"op":"gte","threshold":65}}`。节点需为 `automation_condition`。支持有限数值和 `gt`、`gte`、`eq`、`lt`、`lte`。旧布尔值继续生效。
- `peer.typed` 可为 `peer.publish`、`peer.send`、`peer.call` 指定 `format:"typed"` 和 `payload:{"schema":"mix.level","version":1,"data":{"level":80}}`。宿主校验标识符、正整数版本及 data 字段是否存在，双方自行校验内容和支持的版本。原有 `plugins.connect` 授权和节点公开范围保持不变。
- `chart` 绘制只读曲线，`equalizer` 可拖动各频段，二者绑定逗号分隔的归一化值。`timeline` 按滑块方式绑定单个值。参考 [快捷面板和设置页示例](../examples/Plugins/Sdk/quick-tools/plugin.json)。控件不会自动接入 DSP。

### 插件管理和开发

只有用户打开在线目录或刷新时才请求 GitHub 清单。按版本、架构和版型筛选，下载前展示版本、仓库、摘要与权限变化。下载后校验 SHA-256、包身份、版本、运行时、权限和兼容性，再走原有导入及授权流程。哈希不能代替对发布者的信任。可选择目录列出的适配版本。详情中的版本锁会阻止同 ID 包替换和目录热重载，解锁后才能更换。

`.srpreset` 用于分享单个 DSP 链的参数和实例。导入同名预设自动改名，不会启动 DLL 或切换正在使用的效果。应用时仍检查已启用的插件和录音权限。导出内容可能含设备或路由标识，分享前请检查。

[多语言 SDK](../examples/Plugins/Sdk/README.md) 包含 C#、C/C++、Node.js、Python、Windows PowerShell 示例。可运行 `./checks/PluginChecks/RunSdk.ps1` 做本地验证。独立插件目录需先支持新权限才能登记相应包。

## 离线检查

~~~powershell
./checks/PluginChecks/Run.ps1 -Edition Full
./checks/PluginChecks/Run.ps1 -Edition Lite
~~~

测试在各自的受管临时目录运行，使用真实命名管道、Job、共享内存、事件、独立进程和测试 DLL。无需声卡、手机、网络或管理员权限。不会运行驱动安装器。生产环境仍需验证实际声卡、同步、独占输出隔离与恢复、第三方插件故障、DPI 和多语言布局。
