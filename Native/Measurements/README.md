# 后台候选与冻结 1.36 的测量

`IdleProfile.json` 和 `Idle-UnboundProfile.json` 保留冻结 WPF 1.36 基准读取的 `StartMinimized`。当前候选的启动显示逻辑见 [HostStartup](../Product/HostStartup.cs)，取决于启动参数和 `StartPanelOnStart`。

在目标 Windows 的 64 位 PowerShell 7 中运行。WPF 测量取 1.36 冻结发布的 x64 Full/Lite，脚本先验证发布 SHA-256，再复制到新建的独立实例目录。两者都使用 IdleProfile.json，托盘启动、禁用自动启动修复与自动检查、空规则、Hotkeys={} 继承原有默认键盘与鼠标快捷键、暂停托盘滚轮、使用 last 模式。此配置仍允许原产品依配置监测麦克风变化。Full 没有手机配置。脚本只在子进程环境中设置根目录、实例标识和启动钩子。基线无更新标记和历史事务、不启用监听端口，旧版短命令注册遇自定义根目录直接返回。候选配置和安装路径由 CandidateEnvironment 派生，无需包注册。

~~~powershell
& $dotnet10 build tools/history/WpfSnapshot/WpfSnapshot.csproj -c Release -o $tools
Native/Measurements/Measure-Product.ps1 -Mode Wpf -Edition Full -Executable $frozenExe -WpfHook "$tools/WpfSnapshot.dll" -OutputDirectory $newWpfRun
Native/Measurements/Measure-Product.ps1 -Mode Native -Edition Full -Executable $candidate -OutputDirectory $newNativeRun
~~~

附加的 Measure-Private.ps1 使用同一隔离流程，在未切换的私有桌面运行。其 Idle-UnboundProfile.json 为默认动作逐个指定空字符串，解除对应快捷键并保持托盘滚轮暂停，供区分交互桌面和输入监听所产生的活动。私有桌面可能没有 Explorer 通知区域，实托盘验证以互动桌面门禁为准。

两边启动真实产品并等待隐藏窗口，预热采样、静置 4 秒后开始 8 秒观察。旧版启动钩子只加载在允许的发布文件副本上，复用该 PID 的专属激活 HWND，按请求读取 GC 和 WPF 消息计数，结束时让同一副本通过 Application.Shutdown 正常退出。原生版通过其已有产品 CLI 读取 status 并 exit。没有主动触发 GC。初次运行使用的测量宿主已安装 SDK，工作集包含本机共享页面行为。WPF 旧版测试附带一个测量程序集；原生版模块列表来自原始 AOT EXE 自身。

PSAPI 读取 PrivateUsage、PagefileUsage、PrivateWorkingSetSize 和 SharedCommitUsage；前两者都是进程私有提交，不能累加。PDH 双快照收集 Thread 原始上下文切换计数，并分别记录只在任一边出现的线程。该数字是可观察的调度活动，无法区分抢占、主动阻塞和硬件唤醒。GC Heap 分别报告当前估计与上次 GC 结束值，分配速率包含两次采样协议在区间中的开销；额外一次紧邻采样给出参考开销。尚未 GC 时 LastGcHeap 可为 0。WPF 消息统计仅计算 ComponentDispatcher.ThreadFilterMessage 可见的消息，原生计数来自 HWND，两者覆盖范围不同。完整模块名与 GPU 实例数组随每次采样写入原始 JSON。GPU 空数组代表没有该 PID 的实例。Windows API 定义见 [进程内存统计](https://learn.microsoft.com/en-us/windows/win32/api/psapi/ns-psapi-process_memory_counters_ex2) 和 [GDI/USER 对象](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getguiresources)。

## Windows 捕获转发

Full 和 Lite 的 Windows 桌面镜像共用 [Native Audio](../Audio/) 和 [产品路由](../Product/Routing/)。每个源进程只启动一次 Process Loopback，PCM 经池化后交给各输出的有界队列。各输出用独立的 MMCSS 渲染线程。格式匹配时直接写入 WASAPI，需做漂移补偿或转换时使用浮点重采样。Full 的 Android 和 AirPlay 接收复用共享 WASAPI 渲染和校正逻辑。既有输出选择、增益、静音和恢复继续使用原有配置，SRAP 音频继续使用 48 kHz 双声道 PCM16。

渲染按设备能力协商 `IAudioClient3` 共享周期，必要时回退到常规共享流。实际填充量决定写入量，桌面镜像在收到数据后开始播放。漂移校正结合捕获 QPC、`IAudioClock` 和软件队列低水位，失效的时钟估计会过期。积压时丢弃过期音频，断续时重置时序，故障输出独立恢复。 [微软低延迟音频文档](https://learn.microsoft.com/en-us/windows-hardware/drivers/audio/low-latency-audio)

2026-12-02 的本机 x64 测量中，30 秒双路端点回采的 P50 从 93.46 降至 63.08 ms（HDA），从 68.94 降至 66.95 ms（MIXLINE）。后续分段试验中，Steam 源的端点回采标记到取到捕获 PCM 约为 43–45 ms，单路与双路都付出这段耗时。最终候选双路冒烟各匹配 13/13 个标记，队列零溢出。不同运行的设备相位会影响结果。

捕获请求设为 0、1、5、20 ms 时，本机 Steam 源持续交付 480 帧（10 ms）。该 Process Loopback 客户端不提供 `IAudioClient3`，更频繁的轮询增加了唤醒次数。受控 HDA 源以低周期播放时可交付 128 帧（约 2.67 ms）。系统和源端音频引擎决定实际捕获节奏，目标输出周期依设备协商。更小的目标周期和扩大提前唤醒在试验中没有可重复的端点收益。 [微软 Process Loopback 示例](https://github.com/microsoft/Windows-classic-samples/blob/main/Samples/ApplicationLoopback/cpp/LoopbackCapture.cpp)

端点时移取同一音频标记在源、目标端点回采的 QPC 时间差。`mirror-status` 的分发耗时只覆盖产品的捕获分发回调。设备周期、队列容量和 `IAudioClock` 投影用于解释分段差异。回采与投影能相差一个或多个设备周期，声学出声、蓝牙最后一跳和实际休眠恢复以硬件使用为准。 [WASAPI 捕获时间戳](https://learn.microsoft.com/en-us/windows/win32/api/audioclient/nf-audioclient-iaudiocaptureclient-getbuffer)

定向验收使用 [产品镜像检查](../ProductChecks/Test-ProductMirrors.ps1) 的隔离候选，覆盖实际双路转发、无效设备回滚、播放选择保存及 PID 变化后的恢复，以及活动路由退出时释放资源。
