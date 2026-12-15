# Beta 无线 ADB 重连排查与修复方案

2026-12-15 · Windows Full 2.10 · `release/windows-link-2.01-beta` · `cde0cea`

## 2026-12-15 修复及复测

Beta Full x64 已在固定候选路径完成 Native AOT 构建。以下记录基于修复版。

- 旧端口失效时，手动与自动请求共享同一部手机、同一 Android 用户与同一身份凭据的连接任务。保留 20 秒总时限，最多追加两轮探测，分别退避 350 毫秒和 1 秒。已成功发出的连接请求不重复拨号。失败日志记录触发来源、阶段、耗时、候选数、拨号次数和错误分类。
- 设备页可见时检查当前手机并复用系统服务发现事件，退出页面释放页面需求。直连页可独立搜索。设备列表被并发更新后，自动恢复与手动连接都能复核同一连接实例。
- [重连回归测试](WirelessReconnectChecks.cs) 与现有检查合计通过 139 项断言，其中 `--pairing-fixes` 66 项、`--mdns-discovery` 27 项、`--managed-connections` 46 项。九种语言均包含新增的五类错误提示。
- [可选真机检查](WirelessReconnectLive.cs) 可用 `--wireless-reconnect-live <android-phone.json 路径> <已保存的手机 IP>` 单独运行。它使用已有电脑授权和两次独立直连会话，核实同一设备、Android 用户、指纹及连接复用。测试不更改档案，不启动手机端辅助服务。
- 实机界面中，直连页首次和手动搜索均找到目标手机。进入配置页后自动连接，原档案更新了端口。手动断开后切换页面仍保持离线。点击重新连接，约 0.47 秒后观察到已连接。随后手机端重新开关无线调试，电脑端从未连接自动恢复为已连接。新端口与该程序的实际 TCP 连接一致，目标设备仍只有一条记录。
- 实测限制仍包括旧地址失效且整个探测窗口均无 mDNS 应答。此时程序会提示在「直连 / USB」填写无线调试首页的当前地址。实测有一轮在约 12 秒后触发此提示。手机解锁后重新发现成功，未确定漏收广播的底层原因。没有在活动音频与虚拟屏并行时断网压测。

## 修复前的结论

同一台已配对手机的 IP 保持不变，ADB 连接端口已经改变。旧地址失效时，Beta 依赖短时间内发现新的连接服务。实机验证时，一次重连请求在发起 ADB 握手前就结束了，紧接着指定当前地址便成功连接。原配对授权仍然有效。

自动连接另有触发条件。当前配置中，两条已保存的 ADB 记录都未命中音频恢复监听条件。打开设备页或等在已保存设备列表上，不能保证这类手机回到网络时有程序主动连接它。

## 修复前的实机证据

使用 Beta 源码编译的连接库、已有的电脑配对身份和独立直连会话。只对身份线索匹配的手机验证无线 ADB，未写入手机档案，未操作正在运行的产品窗口或共享 ADB。以下耗时是单次观测。

| 条件 | 结果 |
| --- | --- |
| 手机刚回到局域网 | 旧地址在 550 ms 内不可达。原 IP 上发现匹配的 `_adb-tls-connect._tcp` 新端口，后续查询有时返回空。 |
| 从已保存地址正常重连 | 成功的一轮耗时 3.117 秒，设备身份和指纹匹配。再次调用耗时 283 ms，复用同一连接。 |
| 同一手机、另一轮重连 | 请求前刚发现可达的新端口。以原记录开始，3.566 秒后返回 `DeviceNotConnectedWifiHint`，实际 ADB 拨号 0 次。立即传入新地址，432 ms 后成功。再用旧档案调用，68 ms 复用成功。 |
| 对照用户提供的端口 | 用户提供的端口能建立 TCP 连接，但 ADB 握手期间出现套接字异常。同 IP 上广播的另一端口完成 ADB 握手，设备、Android 用户和指纹均匹配。未确定前一个端口的用途或变化时间。 |

默认数据目录的 `diagnostics.log` 中有 165 条 `NativePhone.WirelessRecovery` 错误，堆栈均经过 `ReconnectSavedDeviceAsync`。这些历史记录可能跨设备、版本和离线时段，不能据此计算本次失败率。现场未确定漏收 mDNS 的底层原因，也未复现完整的界面点击过程。

Android 分开发布配对和连接服务，见 [AOSP 无线 ADB 架构](https://android.googlesource.com/platform/packages/modules/adb/+/refs/heads/main/docs/dev/adb_wifi.md) 和 [Android 无线调试排查](https://developer.android.com/tools/adb#wireless)。首次配对完成后应使用当前连接端口，保留既有授权。

## 修复依据与方案

### 1. 手动重连遇到短暂失败时，允许在同一次请求中恢复

[AndroidWirelessConnection.cs](../../SonicRoute.AndroidAudio/AndroidWirelessConnection.cs#L340) 中的 `ReconnectSavedDeviceAsync` 会先查在线连接，再尝试保存地址、本机发现和 ADB 后端发现。`attempted` 在 TCP 探测前记录地址，`checkedAddresses` 和 `unavailable` 在整次请求内保留失败结果。只有一次连接命令已成功返回时，`awaitingTransport` 才允许进入等待循环，循环也只重读设备列表。20 秒是上限，未发现候选时可能几秒就退出。

- 保留已验证在线连接的快速路径。旧地址失败后先使用当前发现的候选。首次没有结果、探测超时或连接临时失败时，建议在现有总时限内最多追加两轮，初始退避 350 ms、1 秒。优先消费新到的服务通知，同一轮对同一地址去重。
- 把短暂失败与明确身份冲突分开。允许重新探测稍晚才监听的地址、重新验证临时读失败的连接。已成功发送连接请求时先等设备就绪，避免反复建立会话。身份冲突、授权撤销、用户取消或删除设备立即停止。
- 复用已发现的候选作为本次连接线索，且只在身份、Android 用户和已有指纹验证通过后更新原档案的 `LastWirelessAddress`。保持每台设备的候选数限制，禁止按 IP、机型或 TCP 可达性直接认定身份。
- [AndroidMdnsDiscovery.cs](../../SonicRoute.AndroidAudio/AndroidMdnsDiscovery.cs#L339) 对只收到 PTR 的 ADB 实例仅立即查询一次 SRV。可在已有查询窗口内重试缺失的 SRV，收到完整记录后停止。该丢包场景需用拆包测试验证。

### 2. 补齐自动恢复的触发条件和并发处理

- [PhonePreview.AudioRecovery.cs](../../Native/Product/Views/PhonePreview.AudioRecovery.cs#L111) 按音频恢复键筛选需要监听的手机。[PhonePreview.cs](../../Native/Product/Views/PhonePreview.cs#L311) 另有打开音频窗口、恢复音源等入口。建议把当前可见设备页选中的离线 ADB 手机也纳入现有事件监听，进入页面时主动查一次，离开时释放该页面的需求。保留音频等已有后台需求，避免闲时轮询或无条件连接所有历史设备。
- 手动和自动请求按手机合并，保留进行中收到的最新匹配地址。当前 [OnWirelessAdvertisement](../../Native/Product/Views/PhonePreview.AudioRecovery.cs#L269) 在有可用快照和实际发起恢复之前就登记 20 秒抑制时间。改为实际尝试后再计时，跳过或取消的请求不消耗重试机会。
- 自动路径使用 `PublishConnection`，手动路径使用 [PublishReconnectAsync](../../SonicRoute.AndroidAudio/AndroidDeviceDiscovery.cs#L68)。连接本身会触发设备列表更新。自动路径也应在快照过期时只复核一次同一连接实例，保留 `AcceptRecovery`、手动断开、撤销、移除和版本校验，禁止复活旧设备。

### 3. 修复直连页搜索，并区分错误原因

- [直连页](../../Native/Product/Views/PhoneDevicePageView.Connection.cs#L264) 的搜索按钮调用 [SearchSaved](../../Native/Product/Views/PhoneDevicePageView.cs#L2474)，入口却要求 `CanShowQr`，仅二维码页满足。改用现有 `CanAcceptSavedSearch` 和直连页可见条件，手动搜索可重复发起。避免覆盖已输入地址，退出页面取消请求。该问题与设备列表的“连接”按钮属于不同入口。
- 在现有错误码和本地化机制中区分未发现新地址、地址不可达、握手失败、身份冲突、等待设备超时。无结果时引导至「无线调试（ADB）→ 直连 / USB」。诊断只记录触发方式、阶段、耗时、候选数、拨号次数和结果分类，省略地址、配对码、密钥、序列号和指纹。

## 回归场景

修复前 `AndroidAudioChecks` 的 `--pairing-fixes`、`--mdns-discovery`、`--managed-connections` 分别通过 60、14、46 项断言。下表记录原始复现场景和验收条件。

| 场景 | 修复后应满足 |
| --- | --- |
| 旧端口失效，新端口正常公布 | 一次操作成功，更新原记录。重启后使用新地址，保留设备设置。 |
| 同地址先拒绝后监听、第一次连接临时失败、服务延迟出现 | 本次回环测试均需第二次调用才成功。修复后在同一请求内恢复，超过预算停止。 |
| 已在线连接的首次身份确认临时失败 | 本次模拟中多次读列表只确认一次身份。修复后可复核，同一健康连接不重复拨号。 |
| 连接触发列表版本变化 | 本次模拟自动发布失败、手动复核成功。修复后两者都能确认相同实例，替换设备或撤销后拒绝发布。 |
| 无待恢复音源，手机晚于设备页上线 | 当前选中的手机可按事件恢复，手动断开不再恢复。关闭页面并释放其他需求后无新增轮询。 |
| 直连页重复点击搜索、mDNS 长期不可用 | 搜索确实执行且可取消。无发现时可输入当前连接地址，已授权手机无需重新配对。 |
| 同 IP 换机、指纹冲突、切换 Android 用户 | 拒绝错误设备。另有模拟发现 `ConfirmLiveTransportAsync` 将裸序列号与含 `/user/N` 的键比较，次用户可能被误拒。应分开核验序列号、当前用户与指纹。实测目标为主用户。 |
