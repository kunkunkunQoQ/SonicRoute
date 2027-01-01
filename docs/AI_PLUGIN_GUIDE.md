# 给 AI 的 SonicRoute 插件速查页

把本页和你的需求一起发给 AI，要求它交付一个可直接导入的文件夹，写明每个文件的内容、构建命令、所需权限和验证方法。目标为支持原生插件宿主的 Windows SonicRoute（`api:1`，2.20+）。完整字段见[原生插件协议](PLUGIN_PROTOCOL.md)。

**先选最简单的形态。** 皮肤、快捷操作用纯 JSON。需要网络、自动化或动态界面用进程。处理捕获或转发的音频用原生 DSP。同时需要自定义界面和实时处理再选混合包。每个包根目录只有一份 `plugin.json`。四个模板分别使用独立目录，改成自己的小写唯一 ID 和名称。

Windows Beta 提供 [多语言 SDK 和示例](../examples/Plugins/Sdk/README.md)。新项目先读 [Beta 可选能力](PLUGIN_PROTOCOL.md#beta-plugin-extensions)，运行时使用 `host.describe` 确认可用特性。旧版不认识新权限或新控件，需面向旧版分发时保留原清单和界面。

## 1 · 纯 JSON

只保存下面这个 `plugin.json`。启用后侧栏出现快捷页，点击按钮显示原生提示。

~~~json
{
  "api":1,"id":"my.quick","name":"Quick","names":{"zh-CN":"快捷操作"},
  "version":"1","runtime":"declarative","permissions":["ui.page","osd.show"],
  "ui":{
    "views":[{"id":"home","slot":"main.sidebar","root":{
      "type":"column","padding":16,"gap":8,"children":[
        {"type":"text","text":"SonicRoute","height":32},
        {"type":"accent_button","text":"Hello","height":38,"onClick":"hello"}
      ]}}],
    "actions":{"hello":{"type":"osd.show","text":"Hello!"}}
  }
}
~~~

加 `ui.visuals` 后可以只用 `"ui":{"theme":{"accent":"#20C997","accent.iconInk":"#FFFFFF","radius":10}}` 做皮肤。加 `ui.modify_existing` 后可给侧栏视图加 `"tray":true`，在 `tray.menu`/`*_context_menu` 用 `"menu":[...]` 挂原生图标/勾选/子菜单，或在 `ui` 内加 `"hotkeys":[{"id":"hello","vk":75,"modifiers":3}]`；动作支持 `osd.show`、`openPage`（含 `host:apps`、`plugin:id/view`）、`control`（`value` 支持点分 JSON 路径提取）、`run-rule`、`setState`、`sequence` 宏步骤与 `"音量: $value% ($state.name)"` 字符串插值，另可用 `"events":{"volume":"sync"}` 绑定低频总线事件。请避开已有快捷键。

## 2 · 独立进程

~~~json
{"api":1,"id":"my.panel","name":"Panel","version":"1","runtime":"process","entry":"Panel.exe","permissions":["ui.page"],"nodes":[]}
~~~

**免编译**  将 `entry` 改为 `main.ps1`（可选 `"interpreter":"pwsh"` 选 PowerShell 7，默认 PS 5.1 已自动 `-ExecutionPolicy Bypass` 并兼容中文 stderr）、`main.py` 或 `main.js`/`main.mjs`（Node.js），混合包也适用。将脚本和 `plugin.json` 放在同一目录拖入插件页。脚本连接 `\\.\pipe\` 加环境变量 `SR_PLUGIN_PIPE`；Python / PowerShell 同步句柄推荐在 `hello` 中附加 `"verb":"split"`，再连 `\\.\pipe\<SR_PLUGIN_PIPE>.rx` 专收宿主下行消息以避免读写互锁。用无 BOM 的 UTF-8，每行立即刷新。不要用标准输出或另启子进程通信。运行数据写在 `configure.data`，错误写到 stderr。

用 .NET 10 SDK 运行 `dotnet new console -n Panel`，将 `Panel/Program.cs` 换成下文。运行 `dotnet publish Panel -c Release -r win-x64 --self-contained false -o bundle`，把清单放入 `bundle`。目标机需有 .NET 10 运行时，也可把 `false` 改成 `true` 并注意包大小。进程可换任意语言，启动的 EXE 本身要连接管道。

~~~csharp
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
string Env(string key) => Environment.GetEnvironmentVariable("SR_PLUGIN_" + key)!;
using var pipe = new NamedPipeClientStream(".", Env("PIPE"), PipeDirection.InOut, PipeOptions.Asynchronous);
pipe.Connect(4000);
using var input = new StreamReader(pipe);
using var output = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
output.WriteLine("{\"type\":\"hello\",\"api\":1,\"token\":\"" + Env("TOKEN") + "\"}");
if (await input.ReadLineAsync() is null) return;
output.WriteLine("""{"type":"register","nodes":[],"verb":"host.describe"}""");
output.WriteLine("""{"type":"ui.set_view","id":"home","ui":{"slot":"main.sidebar","root":{"type":"text","text":"Hello!"}}}""");
var line = input.ReadLineAsync();
var tick = Task.Delay(4000);
while (true) {
    if (await Task.WhenAny(tick, line) == tick) {
        output.WriteLine("""{"type":"heartbeat"}""");
        tick = Task.Delay(4000);
        continue;
    }
    if (await line is not string json) break;
    var msg = JsonElement.Parse(json);
    if (msg.GetProperty("type").GetString() == "shutdown") break;
    line = input.ReadLineAsync();
}
~~~

## 3 · 原生 DSP

~~~json
{"api":1,"id":"my.half","name":"Half","version":"1","runtime":"native_dsp","entry":"Half.dll","permissions":["audio_dsp"],"nodes":[{"id":"fx","kind":"audio_dsp","name":"Half"}]}
~~~

在 x64 开发者命令行用 `cl /LD /O2 /MT Half.c` 编译。只打包清单和 DLL。启用后在插件卡片选定目标，转发信号的振幅减半。

~~~c
__declspec(dllexport) int __cdecl sr_init_v1(const unsigned char *s, int n) { return 0; }
__declspec(dllexport) int __cdecl sr_process_v1(float *p, int frames, long long stream) {
    for (int i = 0; i < frames * 2; ++i) p[i] *= 0.5f;
    return 0;
}
~~~

## 4 · 混合包

复制第 2 节的整个 `bundle` 并放入第 3 节的 `Half.dll`。用以下清单替换旧清单。进程注册时可以省略宿主管理的 DSP 节点。

~~~json
{"api":1,"id":"my.studio","name":"Studio","version":"1","runtime":"hybrid","entry":"Panel.exe","dspEntry":"Half.dll","permissions":["ui.page","audio_dsp"],"nodes":[{"id":"fx","kind":"audio_dsp","name":"Half"}]}
~~~

在进程注册后发送 `{"type":"dsp.set","id":"b","ui":{"bypass":true}}` 可让同包 DSP 直通。用 `dsp.get` 读取 `reply.payload`。要做可调参数和曲线，参考现有 [Gain.c](../examples/Plugins/Gain/Gain.c) 的 v2 导出。

## 常用积木和排错

- 清单支持可选元数据 `description`/`descriptions`、`author`、`homepage`、`minHostVersion`、`editions`（`["Full"]`/`["Lite"]`）和 `arch`（`"any"`/`"x64"`/`"arm64"`），导入与启用时自动校验兼容性；专用于 `audio.tap` 的 `audio_sink` 节点可加 `internal:true` 隐藏于输出选择器。
- 视图用 `persist:["gain"]` 保存指定状态（随 `.srconfig` 导出/恢复）。收到 `ui.resize` 后可按 `payload.widthPx/heightPx` 适配响应式布局与 `canvas.surface` 分辨率。`select`/`segmented`/`tabs`/`menu_button`/`dock_rail`/`reorder_list` 支持 `optionsBind` 绑定状态键中的 JSON 字符串数组实现免重绘热更新选项；`slider`/`knob`/`range_slider` 支持 ±10⁹ 范围、`step` 步进与 `scale:"log"` 对数刻度（旋钮按住 Shift 精调）；`file_picker` 支持 `filter`/`save`/`defaultExt`；多行编辑加 `multiline:true`，`ui.confirm`/`ui.prompt`/`shell.open` 均为非阻塞原生弹窗，动态 PNG 用 `data:cover.png`（支持 `fit:"contain"|"cover"`）和 `ui.image_dirty`。用 `onDrop` 接收文件路径，画布支持 `enter`/`leave` 和 `cursor` 光标，`scroll` 支持 `onScroll`，`frames:true` 仅在确实需要逐帧绘制时开启。
- 插件互通需双方声明 `plugins.connect`。用 `peer.list`/`peer.describe` 发现其他插件能力，只公开需要共享的键（`peer.publish`/`get`，订阅 `peer` 事件可收轻量 `publish`/`remove` 变更通知）和标为 `public:true` 的动作（`peer.call` 内置环路与深度保护），用 `peer.send` 发消息。先探测 `wire.large_frames`，大帧可达 10 MiB，普通帧仍限 32 KiB（含换行）。多轨录音 `open.payload` 附带音源元数据，共享环头带丢帧与时间戳（主动 `pause` 不计丢帧），`flow` 支持按流切换 `dry`/`wet`（`dry` 需 `preFader:true`）。
- 同包 `dsp.set` 加 `stream` 可建独立实例（单调实例号无哈希碰撞）。`dsp.automate` 的 `ui` 是由 `key`/`points`/`loop` 组成的数组。`dsp.curve` 与 `dsp.telemetry` 互不阻塞；原生 DLL 可额外导出 `sr_set_paths_v1`（接收只读包目录与可写数据目录）和 `sr_shutdown_v1`（卸载前安全清理）；支持 `dsp.reset`（DLL 可导出 `sr_reset_v1`/`sr_release_stream_v1`）、`dsp.presets`/`dsp.preset.save|load|delete` 预设桥接（支持多实例与子集恢复），以及可见时自动推数的 `dsp.telemetry` 事件订阅。麦克风目标为 `capture:端点ID`，另需 `audio.capture`。
- `row / column / grid / stack / scroll / collapsible` 组合 `text`（支持 `fontFamily`/`italic`）`/ icon / image / button / toggle / slider / range_slider / knob / select / reorder_list`（支持自定义 `children` 行）`/ curve`。用 `"$bind":"gain"` 绑定视图的 `state.gain`。`meter`（支持 `stereo:true` 双声道）`/ spectrum`（支持 `scale:"log"` 对数分频）另需 `audio.analysis`。频谱控件或订阅的 `ui` 可加 `"fftSize":2048,"bands":128,"scale":"log","stereo":true`。进程只发 `ui.patch_state` 更新数值，收到 `ui.suspend` 停止推帧，保留心跳。
- `control.read` 可用 `status`、`rules`（含 `get`/`history`）、`apps`（含自定义别名与会话 `volume`/`muted`）、`devices`（含自定义名、`rawName`、`hidden` 与 `sampleRate`/`channels`/`bitsPerSample`）、`group ["list"]`、`mirror-status`、`mirror-gain`、`volume-links`、`mic-mute`、`auto-restore`、`diagnostics`、`hotkeys`（Full 另含 `bluetooth`/`airplay`/`windows-link`/`phone outputs`）。`control.write` 支持 `group`（含 `input`/`mirror`）、`mirror-gain`、`volume-links`（`set`/`clear`）、`mic-mute`（`true`/`false`/`toggle`）、`rules enable|disable`（禁止启用可执行脚本规则）、`auto-restore release`、`run-rule` 等（Full 另含 `bluetooth`/`airplay`/`windows-link`/`phone stop-all`）。进程加 `"format":"json"` 取结构化结果，`args` 一律为字符串数组。
- `device_picker` 默认过滤设置中隐藏的设备并显示自定义设备名，可选 `flow:"render"|"capture"`、`includeHidden:true`、`includeDefault:true`；`device_picker / app_picker / group_picker` 选中后自动显示可读名称，`icon.pid` 自动优先显示应用自定义图标。`configure` 含 `theme` 与 `accent`（深浅色或主强调色变更自动重发），订阅 `theme`（JSON 含 `accent`）、`device`、`preferences` 可接收主题和别名/显隐变更通知。
- `settingsSchema` 支持 `enum / bool / int / string`。权限须覆盖节点类型。不要用网页、反射、宿主绘制指针或任意命令。实时回调只处理 48 kHz 立体声交错 float，禁止阻塞。DLL 有宿主进程权限，仅加载可信代码。
- 将文件夹或根目录直接含清单的 ZIP（改后缀为 `.srplugin`）拖入插件页。首次导入默认停用。目录开发可在详情开启热重载、复制诊断。同 ID 会覆盖，先核对来源。无法启动时用 `SonicRoute.exe --safe-mode --main` 恢复。
