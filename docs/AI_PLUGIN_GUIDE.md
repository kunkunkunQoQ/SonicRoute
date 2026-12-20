# 给 AI 的 SonicRoute 插件速查页

把本页和你的需求一起发给 AI，要求它交付一个可直接导入的文件夹，写明每个文件的内容、构建命令、所需权限和验证方法。目标为 Windows SonicRoute 2.20 Beta，`api:1`。完整字段见[原生插件协议](PLUGIN_PROTOCOL.md)。

**先选最简单的形态。** 皮肤、快捷操作用纯 JSON。需要网络、自动化或动态界面用进程。处理捕获或转发的音频用原生 DSP。同时需要自定义界面和实时处理再选混合包。每个包根目录只有一份 `plugin.json`。四个模板分别使用独立目录，改成自己的小写唯一 ID 和名称。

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

加 `ui.visuals` 后可以只用 `"ui":{"theme":{"accent":"#20C997","radius":10}}` 做皮肤。加 `ui.modify_existing` 后可给侧栏视图加 `"tray":true`，或在 `ui` 内加 `"hotkeys":[{"id":"hello","vk":75,"modifiers":3}]`，按 Ctrl+Alt+K 执行同名动作。请避开已有快捷键。

## 2 · 独立进程

~~~json
{"api":1,"id":"my.panel","name":"Panel","version":"1","runtime":"process","entry":"Panel.exe","permissions":["ui.page"],"nodes":[]}
~~~

**免编译**  将 `entry` 改为 `main.ps1` 或 `main.py`，混合包也适用。将脚本和 `plugin.json` 放在同一目录拖入插件页。Windows PowerShell 遵循本机执行策略，Python 需已安装并能找到真实解释器。脚本本身连接 `\\.\pipe\` 加环境变量 `SR_PLUGIN_PIPE`，照下文发送 hello、注册、挂载页面和心跳。用无 BOM 的 UTF-8，每行立即刷新。不要用标准输出或另启子进程通信。运行数据写在 `configure.data`，错误写到 stderr。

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

- 视图用 `persist:["gain"]` 保存指定状态。多行编辑加 `multiline:true`，动态 PNG 用 `data:cover.png` 和 `ui.image_dirty`。用 `onDrop` 接收文件路径，`frames:true` 仅在确实需要逐帧绘制时开启。
- 插件互通需双方声明 `plugins.connect`。只公开需要共享的键（peer.publish/get）和标为 `public:true` 的动作（peer.call）。用 peer.send 发消息。先探测 `wire.large_frames`，视图、状态增量、绘制、自动化曲线和跨包消息等大帧可达 10 MiB，普通帧仍限 32 KiB（含换行）。自动化用 trigger.payload 传数据，result.payload 返回数据，失败填 text。条件用 automation_condition。
- 同包 `dsp.set` 加 stream 可建独立实例。`dsp.automate` 的 ui 是由 key、points 和 loop 组成的数组，点为 [毫秒,原始整数]。用 dsp.telemetry 读数。麦克风目标为 `capture:端点ID`，另需 audio.capture。后台分析要授权 audio.background 并显式设 ui.background，普通仪表保持前台即可。

- `row / column / grid / stack / scroll` 组合 `text / icon / button / toggle / slider / knob / select / curve`。用 `"$bind":"gain"` 绑定视图的 `state.gain`。`meter / spectrum` 另需 `audio.analysis`。频谱控件或订阅的 `ui` 可加 `"fftSize":2048,"bands":128`，默认 512 点、32 频段。进程只发 `ui.patch_state` 更新数值，收到 `ui.suspend` 停止推帧，保留心跳。
- 动作可写 `{"type":"openPage","value":"home"}`、`{"type":"run-rule","value":"直播模式"}` 或 `{"type":"control","verb":"group","args":["level","分组ID","65"]}`。后两项需要 `control.write`。`control.read` 可用 `status`（含 `theme:"dark"|"light"` 与 `accent:"#RRGGBB"`）、`rules`、`apps`（同步应用别名）、`devices`（`Name` 为自定义名，另含 `rawName`、`hidden`）或 `group ["list"]`，进程加 `"format":"json"` 取结构化结果。`args` 一律为字符串数组。
- `device_picker` 默认过滤设置中隐藏的设备并显示自定义设备名，可选 `flow:"render"|"capture"`、`includeHidden:true`、`includeDefault:true`；`device_picker / app_picker / group_picker` 选中后自动显示可读名称，`icon.pid` 自动优先显示应用自定义图标。`configure` 含 `theme` 与 `accent`（深浅色或主强调色变更自动重发），订阅 `theme`（JSON 含 `accent`）、`device`、`preferences` 可接收主题和别名/显隐变更通知。
- `settingsSchema` 支持 `enum / bool / int / string`。权限须覆盖节点类型。不要用网页、反射、宿主绘制指针或任意命令。实时回调只处理 48 kHz 立体声交错 float，禁止阻塞。DLL 有宿主进程权限，仅加载可信代码。
- 将文件夹或根目录直接含清单的 ZIP（改后缀为 `.srplugin`）拖入插件页。首次导入默认停用。目录开发可在详情开启热重载、复制诊断。同 ID 会覆盖，先核对来源。无法启动时用 `SonicRoute.exe --safe-mode --main` 恢复。
