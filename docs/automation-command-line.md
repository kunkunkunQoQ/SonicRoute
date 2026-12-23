# 命令行直接执行自动化规则

当前 Windows 产品有 Full 和 Lite 两个版型，都支持便携版与商店版。各版型和分发方式使用独立实例与命名管道。`--legacy` 只用于连接旧客户端。商店版的更新由 Microsoft Store 管理。下载见 [Wiki · 版本相关](https://github.com/kunkunkunQoQ/SonicRoute/wiki/08-%E7%89%88%E6%9C%AC%E7%9B%B8%E5%85%B3)。

## 基本用法

SonicRoute 已运行时，在任意目录直接执行：

```powershell
sr "规则名称"
sr "规则ID"
```

首次正常启动新版会自动登记用户级命令入口，请关闭并重新打开终端（Windows Terminal 需关闭旧进程，单开新标签可能仍沿用旧环境）。之后无需切换到软件所在目录，不需要管理员权限。登记只向用户 PATH 追加 `%LocalAppData%\SonicRoute\Command`，保留其他路径；文件内容及 PATH 未变化时不会反复写入。

短命令把请求发给已运行的实例。找不到实例时返回退出码 6。默认按 Full、Lite、Legacy、Store、StoreLite 的顺序查找。便携版登记的 `sr.cmd` 优先调用 `SonicRoute.exe --sr`。原生客户端指定 `--full` 或 `--lite` 时先找对应便携版，再找同版型商店版。商店版登记的入口和原生程序路径失效时使用的 PowerShell 客户端只执行规则，显式指定这两个选项时只找对应便携版。

```powershell
sr --full "规则名称"
sr --lite "规则名称"
sr --legacy "规则名称"
sr --help
```

原生客户端将 `status`、`route` 等[公开命令](../Native/Product/Protocol/NativeCliClient.cs)优先作为控制请求处理。规则与命令同名时请使用规则 ID。

参数使用规则的完整名称或 JSON 内的 `Id`，忽略大小写。Id 优先匹配，也支持 GUID 的带连字符形式。名称重复时拒绝执行，请改用 Id。名称含空格时加引号，一次调用一条规则。

这是直接执行入口，无需满足快捷键、应用、定时或启动条件；关闭自动触发的规则也可以执行。保留全部步骤、顺序和延时，按每步“失败后停止”设置处理，不修改规则的启用状态、快捷键或定时执行记录。

命令交给同一用户、同一登录会话的现有实例，不打开主窗口。收到请求后不会因规则失败而尝试另一个版本；没有重复执行或自动重试。

## 软件未运行时的兼容入口

保留完整程序路径调用，另增加 `-r` 简写：

```powershell
.\SonicRoute.exe -r "规则名称"
.\SonicRoute.exe --run-rule "规则名称"
```

软件未运行时，临时初始化音频与 OSD，执行完成后退出；不会启动托盘、快捷键、自动触发、定时调度或常驻监听，也不会顺带运行其他“SonicRoute 启动时”规则。最后一条 OSD 会按原显示时间和淡出完成后退出；麦克风常驻提示在此模式下临时显示，长期常驻需要正常启动软件。

同一规则正在执行时，重复请求返回忙碌，不排队、不重复运行。不同规则可并发。临时执行进程退出前等待已经接收的其他请求完成。

## 脚本中等待完成及读取结果

短命令会直接等待结果，在 PowerShell 中不再需要 `Start-Process -Wait`：

```powershell
$json = sr "规则名称"
$code = $LASTEXITCODE
$result = $json | ConvertFrom-Json
$result
$code
```

直接保存 JSON：

```powershell
sr "规则名称" > result.json
$LASTEXITCODE
```

输出示例：

```json
{"ExitCode":0,"Code":"ok","RuleId":"示例ID","RuleName":"规则名称","Succeeded":2,"Failed":0,"Stopped":false,"Skipped":0}
```

输出的字段和 `Code` 是固定协议；`sr --help` 跟随最近一次正常启动软件的语言，完整程序入口的 `--help` 跟随配置语言。

完整程序入口是 GUI 程序，需要在脚本里等待时仍应使用 `Start-Process -Wait -PassThru`；无控制台的快捷方式调用不会弹出命令行窗口。

| 退出码 | Code | 含义 |
|---|---|---|
| 0 | ok | 全部步骤成功 |
| 1 | step_failed | 至少一个步骤失败；是否继续由该步的停止设置决定 |
| 2 | invalid_arguments | 参数缺失、混用或格式错误 |
| 3 | rule_not_found | 未找到规则 |
| 4 | ambiguous_rule | 名称或 Id 匹配多条规则 |
| 5 | rule_busy | 同一规则正在执行 |
| 6 | server_unavailable | 现有实例无法连接、通道断开或无法取得结果 |
| 7 | canceled | 程序退出导致执行取消 |
| 8 | internal_error | 执行器内部异常 |

短命令只查找已经运行的实例，每版连接等待最多 250ms；完整程序入口等待启动中的实例最多 5 秒。规则执行没有固定超时，以支持长延时。通道失败不会自动重试或另起进程执行：断开时可能已有步骤执行，调用者应先确认结果再决定是否再次调用。旧版运行实例不支持此通道，需先正常退出旧实例并启动本构建。

规则中的启动程序 / PowerShell 沿用原语义：成功表示已提交启动，不等待所启动程序或脚本自身运行完毕。

## v1.21 步骤结果与规则菜单

每个操作步骤可以独立选择“步骤失败后停止”，默认关闭。不勾选时步骤照常执行，失败后继续；勾选时仍执行该步骤，只有它失败才跳过本规则剩余步骤。退出码 1 仍表示步骤失败，结果 JSON 增加 `Stopped`（是否因失败停止）和 `Skipped`（本规则跳过步骤数），原有字段保持。

每条规则的 `⋯` 菜单可复制按 ID 定位的短命令；新增“执行另一条规则”操作，等待目标完成后继续，调用步骤失败时按该步骤的选择决定是否停止。详见 [Wiki：自动化规则](https://github.com/kunkunkunQoQ/SonicRoute/wiki/04-%E8%87%AA%E5%8A%A8%E5%8C%96%E8%A7%84%E5%88%99)。

短命令客户端自行报告参数或连接错误时，结果可能不含 `Stopped`、`Skipped`，脚本可分别按 `false`、`0` 处理缺省值。1.22 将复制命令的剪贴板写入和有限重试迁移到后台 STA 线程，避免阻塞界面。
