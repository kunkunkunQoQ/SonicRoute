# SonicRoute 插件 SDK · Windows Beta

这些源码与示例只供插件作者使用。宿主不内置脚本解释器、SDK 或示例。基础接口沿用 [API v1](../../../docs/PLUGIN_PROTOCOL.md)，新能力先查 `host.describe`。脚本包根目录包含各自的 `plugin.json`、入口和同目录的库，复制时请一起保留。

| 目录 | 用途与运行条件 |
| --- | --- |
| [dotnet](dotnet/PluginClient.cs) 和 [probe](probe/Program.cs) | .NET 10 Windows。异步收发、心跳、配置、关联请求、共享内存接收。示例在 Ping 时读一块音频，连续录制请单独等待读取事件。 |
| [native](native/sonicroute.h) | MSVC C11 或 C++17。DSP 导出宏与进程插件用的单消费者环形缓冲读取。可直接编译 [trim.c](native/trim.c)。 |
| [node](node/main.mjs) | Node.js，使用内置模块。回调可发关联请求，异步回调可能重叠，需由插件管理状态顺序。 |
| [python](python/main.py) | Windows Python 3，标准库双管道、独立心跳及 AudioReader。处理 close 时关闭映射。 |
| [powershell](powershell/main.ps1) | Windows PowerShell 5.1，双管道客户端。回调请尽快返回，避免阻塞心跳。 |
| [quick-tools](quick-tools/plugin.json) | 纯声明式设置页和快捷面板入口。演示保存 EQ 与时间轴状态，只演示控件，不会修改实际音频。需支持新控件的测试版。 |

在测试版仓库根目录运行 `./checks/PluginChecks/RunSdk.ps1` 可使用临时目录执行管道和原生 DSP 检查。安装 .NET 10 SDK、MSVC x64、Windows SDK、Python 3 和 Node.js 后运行。检查使用独立的测试管道和合成 PCM。

## 接入方式

1. 复制对应示例，修改清单 ID、版本和权限。进程必须由自己的入口完成握手。脚本示例支持名为 ping 的自动化动作。
2. C# 可引用 `dotnet/SonicRoute.PluginSdk.csproj`。运行 `dotnet publish examples/Plugins/Sdk/probe/ProbeSdk.csproj -c Release -r win-x64 --self-contained false -o <包目录>` 生成示例。ARM64 改用 win-arm64。
3. C/C++ 在开发者终端运行 `cl /LD /O2 /MT /std:c11 trim.c`，另配 `runtime` 为 `native_dsp` 的清单。把 [Gain 示例](../Gain/plugin.json) 中的入口和 ID 改为实际值。不要在 DSP 回调中访问管道、磁盘或阻塞等待。
4. 每个 open 流使用独立的读取器，按 stream 处理 close、重连和退出。Node 与 PowerShell 示例提供控制面，需实时 PCM 时建议用 C# 或原生入口。不要将进程凭据落盘。
5. UI 和事件扩展的示例见[能力说明](../../../docs/PLUGIN_PROTOCOL.md#beta-plugin-extensions)。插件目录是独立仓库，开发中的新权限需要目录端同时支持才能登记。
