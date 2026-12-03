# JS 单元测试移植对照与跳过说明 (`PORTING.md`)

本文档对照原版仓库 12 个 JS 测试文件，逐项说明移植到 `windows-native\tests\` 的验收测试覆盖情况，并逐条列出未移植的测试标题、原因及对应的 C# 测试或原生架构替代项。

---

## 一、各文件移植统计汇总

> 注：参数化循环展开后的实际执行条数标于括号内；`TestRunnerProgram` 运行时将每个展开后的参数组合作为独立测试用例执行并计数。

| 原 JS 测试文件 | 原文件用例数（展开后） | 已移植用例数（展开后） | 未移植用例数（展开后） | 目标 C# 测试文件 |
|---|---:|---:|---:|---|
| `tests/client-sync-service.test.js` | 25 (25) | **25 (25)** | 0 | `SyncServicePortedTests.cs` |
| `tests/client-loop-guard.test.js` | 3 (3) | **3 (3)** | 0 | `LoopGuardAndSourceTests.cs` |
| `tests/client-policy.test.js` | 19 (19) | **19 (19)** | 0 | `PolicyAndReceivePolicyTests.cs` |
| `tests/receive-policy.test.js` | 5 (5) | **5 (5)** | 0 | `PolicyAndReceivePolicyTests.cs` |
| `tests/client-source-ignore.test.js` | 5 (5) | **5 (5)** | 0 | `LoopGuardAndSourceTests.cs` |
| `tests/client-hub-client.test.js` | 8 (8) | **8 (8)** | 0 | `HubClientTests.cs` |
| `tests/paste-target-memory.test.js` | 7 (7) | **4 (4)** | 3 (3) | `LoopGuardAndSourceTests.cs` |
| `tests/client-config-store.test.js` | 12 (12) | **11 (11)** | 1 (1) | `ConfigAndStateTests.cs` |
| `tests/client-combination-regressions.test.js` | 45 (95) | **45 (95)** | 0 | `AuditAndCombinationTests.cs` |
| `tests/audit-regressions.test.js` | 26 (46) | **20 (40)** | 6 (6) | `AuditAndCombinationTests.cs`、`ProtocolAndJsonTests.cs` |
| `tests/audit-round2.test.js` | 12 (16) | **11 (12)** | 1 (4) | `HubClientTests.cs`、`ConfigAndStateTests.cs`、`ProtocolAndJsonTests.cs` |
| `tests/audit-state-and-transport.test.js` | 17 (19) | **11 (13)** | 6 (6) | `HubClientTests.cs`、`ConfigAndStateTests.cs`、`ProtocolAndJsonTests.cs`、`AuditAndCombinationTests.cs` |
| **合计** | **184 (260)** | **167 (240)** | **17 (20)** | 共 7 个测试套件文件 |

此外，针对原生 C# 客户端特有的边界条件（`JsonLite` 孤立代理项与非法 JSON、协议字段省略不写 `null`、JPEG/WebP VP8/VP8L/VP8X 头解析、纯数字设备 ID 与 IPv4 区分、NTFS 当前用户独享 ACL、Electron 旧版配置迁移与新设备 ID 生成、`Requirement A` 历史大图卸载与回源失败/不存在明确退路、`HubClient` 心跳超时断连与 `64 MiB` 发送缓冲背压、`StatusTracker` 10 秒瞬态衰减、`I18n` 菜单助记符转义等），额外编写了 **14 条原生 C# 测试**。

---

平台和界面开发增加了原生测试。当前默认验收为 274 项，其中 240 项是上表移植用例，25 项是核心与平台原生单测，9 项是无窗口的界面逻辑单测。集成开关另运行 4 项回环与隔离窗口站测试。具体覆盖见 [设计第 10 节](../DESIGN.md#10-测试计划无测试框架控制台测试程序)。

## 二、未移植用例逐条说明（共 17 个声明 / 展开后 20 条）

### 1. `tests/paste-target-memory.test.js`（跳过 3 条：纯 macOS `bundleId` 规则）

| 原 JS 测试标题 | 不移植原因 | 替代的 C# 测试或设计项 |
|---|---|---|
| `pasteTargetMemoryAction keeps unknown ordinary macOS app focus as the paste target` | 仅测试 `platform: 'darwin'` 下 macOS 应用 `bundleId`（`com.brave.Browser`、`com.apple.Notes`）及 `focusState: 'frontmost-only'` 分支；Windows 原生端无 macOS Bundle ID 概念。 | 已由同文件移植的 `pasteTargetMemoryAction keeps Windows ordinary frontmost windows with unknown pasteability`（`LoopGuardAndSourceTests.cs`）覆盖 Windows 普通顶层窗口（如 `Chrome_WidgetWin_1`）在 `CanPaste == null` 时的焦点保留行为。 |
| `pasteTargetMemoryAction clears Finder instead of keeping a stale paste target` | 仅测试 macOS `com.apple.finder` 专属硬编码清除规则；Windows 资源管理器托盘/桌面壳窗口对应的是 `Keep` 或显式 `CanPaste == false` 清除。 | 已由 `LoopGuardAndSourceTests.cs` 中的 `pasteTargetMemoryAction keeps remembered target when Windows shell or own app takes focus` 与 `nextPasteTargetMemory preserves input target through menu focus and clears explicit non-paste targets` 覆盖。 |
| `pasteTargetMemoryAction keeps remembered target when system UI takes focus` | 仅测试 macOS `com.apple.systemuiserver` 与 `dev.liuqi.clipboardsync` Bundle ID；Windows 下对应任务栏/托盘壳类（`Shell_TrayWnd`、`NotifyIconOverflowWindow` 等）与自身 `PID` 判断。 | 已由 `LoopGuardAndSourceTests.cs` 中的 `pasteTargetMemoryAction keeps remembered target when Windows shell or own app takes focus` 完整替代。 |

---

### 2. `tests/client-config-store.test.js`（跳过 1 条：POSIX 文件权限位）

| 原 JS 测试标题 | 不移植原因 | 替代的 C# 测试或设计项 |
|---|---|---|
| `ConfigStore tightens POSIX permissions on an existing token config file` | 测试 `chmod 0o644 -> 0o600` 与 POSIX `stat.mode & 0o777`；原 JS 测试本身在 Windows 上也标记了 `{ skip: process.platform === 'win32' }`。 | 由 `ConfigAndStateTests.cs` 中的原生测试 `ConfigStore restricts directory and config file NTFS ACLs to the current Windows user SID` 替代：校验配置目录与 `config.json` 均启用了继承保护（`AreAccessRulesProtected == true`），且显式 ACE 仅授予当前登录用户的 `SecurityIdentifier`（`DESIGN.md` 第 6.3 节）。 |

---

### 3. `tests/audit-regressions.test.js`（跳过 6 条：均为 Node.js Hub 服务端 `EventStore` 存储引擎测试）

| 原 JS 测试标题 | 不移植原因 | 替代的 C# 测试或设计项 |
|---|---|---|
| `audit: identical content from independent devices and routes is delivered` | 直接实例化服务端 `src/event-store.js`（`EventStore.append`），验证 Hub 服务端按 `sourceDeviceId + clientEventId` 去重而非按内容哈希全局去重。本次重写仅限 Windows 客户端，Hub 服务端保持 Node.js 原封不动。 | 客户端侧 `clientEventId` 路由签名与重发去重契约已由 `AuditAndCombinationTests.cs` 中的 `retry identity is stable...`、`a genuinely different target set uses a new operation identity` 及 `InMemoryHubServer` 联调测试覆盖。 |
| `audit: committed append survives failed compaction` | 测试 Node.js Hub 服务端 `EventStore` 的 `history.jsonl` 日志追加与压缩失败恢复逻辑，客户端不存在 JSONL 历史落盘文件。 | 客户端配置文件的 `.tmp` 写入失败回滚与恢复已由 `ConfigAndStateTests.cs` 的 `audit: concurrent config updates leave one complete latest snapshot on disk` 与 `AuditAndCombinationTests.cs` 的 `ConfigStore does not publish a failed filesystem write...` 覆盖。 |
| `audit: failed clear preserves in-memory history` | 测试 Node.js Hub 服务端 `EventStore.clear()` 写盘失败时保留服务端内存数组。 | 客户端调用 `DELETE /v1/history` 失败时的状态提示与本地历史保留由 `HubClient.ClearHistoryAsync` 及 `DESIGN.md` 第 7.2 节清除失败分支覆盖。 |
| `audit: idle queries do not expose expired history` | 测试 Node.js Hub 服务端 `EventStore` 的 `maxHistoryAgeMs` 过期淘汰逻辑。 | 客户端按 `HistoryDisplayLimit` 与接收规则裁剪可见历史由 `PolicyAndReceivePolicyTests.cs` 的 `filterVisibleHistory...` 覆盖；客户端大图内存定时卸载与回源退路由 `ConfigAndStateTests.cs` 的 `ClientHistoryManager... (Requirement A)` 覆盖。 |
| `audit: valid JSON with invalid record shape is quarantined` | 测试 Node.js Hub 服务端 `EventStore` 启动加载 `history.jsonl` 时隔离非法记录行。 | 客户端侧收到非法/残缺 Hub 消息及损坏 `config.json` 的隔离恢复已分别由 `ProtocolAndJsonTests.cs`、`HubClientTests.cs` 及 `ConfigAndStateTests.cs` 的 `ConfigStore backs up a corrupt user config and keeps the client bootable` 覆盖。 |
| `audit: history byte budget also applies to a single oversized record` | 测试 Node.js Hub 服务端 `EventStore` 的 `maxHistoryBytes` 单条超限拒绝。 | 客户端侧发送前 `MaxSendBytes` 预算拦截与图片解码前头部尺寸/像素预算拦截分别由 `SyncServicePortedTests.cs` 的 `ClipboardSyncService skips oversized local clipboard payloads` 和 `ProtocolAndJsonTests.cs` 的 `audit: image dimensions are checked before native decoding` 覆盖。 |

---

### 4. `tests/audit-round2.test.js`（跳过 1 组共 4 条展开用例：Node.js Hub 服务端 JSONL 行尾恢复）

| 原 JS 测试标题 | 不移植原因 | 替代的 C# 测试或设计项 |
|---|---|---|
| `S5: ${ending} history survives append and restart`（含 `LF`、`no-LF`、`corrupt-tail`、`CRLF` 共 4 条） | 直接测试服务端 `src/event-store.js` 对 `history.jsonl` 不同换行符与半截损坏尾行的恢复及 `store.fileBytes` 统计；属于纯 Node.js Hub 服务端持久化内部实现。 | 客户端侧 JSON 解析严格性由 `ProtocolAndJsonTests.cs`（`JsonLite`）覆盖，客户端配置损坏备份与自愈启动由 `ConfigAndStateTests.cs`（`ConfigStore backs up a corrupt user config...`）覆盖。 |

---

### 5. `tests/audit-state-and-transport.test.js`（跳过 6 条：macOS 本地代理、Node 服务端内部与 Electron PowerShell 脚本粘合）

| 原 JS 测试标题 | 不移植原因 | 替代的 C# 测试或设计项 |
|---|---|---|
| `audit: old proxy exit cannot discard the replacement and stop kills its owner` | 专门测试 `src/client/mac-local-proxy.js`（`MacLocalProxy` 子进程管理，用于规避 macOS App Transport Security / 本地网络权限限制）。Windows 客户端直连 Hub，无本地代理子进程。 | Windows 原生客户端直连与重连世代隔离（旧连接关闭/报错不影响新连接）已由 `HubClientTests.cs` 中的 `audit: reconnect preserves an error boundary and ignores old socket business events` 覆盖；配置层清理遗留 `127.0.0.1:18787` 代理地址已由 `ConfigAndStateTests.cs` 覆盖。 |
| `audit: latest proxy request wins a concurrent Hub switch` | 专门测试 macOS 专属 `MacLocalProxy.ensureForHubUrl` 并发切换目标 URL 的竞态。 | Windows 原生客户端并发切换 `HubUrl` 与重命名设备的世代串行化已由 `AuditAndCombinationTests.cs` 中的 `a Hub change followed by rename restarts the latest connection without reviving old work`（`ClientSettingsCoordinator`）覆盖。 |
| `audit: queue admission is bounded before appends can accumulate` | 直接操作服务端 `EventStore.appendQueue` 与 `maxQueuedEntries`，验证 Hub 服务端写入队列上限。 | Hub 写入队列满或阻塞时不影响客户端控制面与接收策略初始化的端到端行为，已由 `HubClientTests.cs` 中移植的 `S7: exhausted business capacity does not block control-plane initialization` 与 `S7: a real blocked store queue leaves receive-policy initialization and filtering available` 覆盖。 |
| `audit: slow socket cannot accumulate an unbounded outbound buffer` | 直接调用服务端 `src/server.js` 导出的 `sendSocketJson(ws, ...)` 函数。 | 客户端侧对等的发送缓冲上限保护（`HubClientOptions.MaxBufferedBytes = 64 MiB`）已由 `HubClientTests.cs` 中的原生测试 `HubClient enforces 64 MiB MaxBufferedBytes outbound backpressure without throwing` 完整覆盖。 |
| `audit: malformed HTTP Host and invalid WebSocket frames cannot kill the Hub` | 使用原始 TCP 套接字向 Node.js Hub 发送畸形 `Host: [` 请求头和未掩码客户端 WebSocket 帧，测试服务端容错。 | 客户端侧对畸形 URL（如 `http://[`）和非法入站 JSON 消息的容错已分别由 `ProtocolAndJsonTests.cs`（`HubEndpoints`、`JsonLite`）与 `AuditAndCombinationTests.cs`（`settings result explicitly distinguishes failed validation...`）覆盖。 |
| `audit: source query has a bounded lifetime and Windows paste checks the final foreground target` | 原测试通过拦截 Electron 的 `child_process.execFile` 参数，用字符串匹配断言内联 PowerShell 脚本包含 `$foreground -ne $hwnd`、`$targetProcessId -ne 456` 与 `SendWait('^v')`。C# 原生客户端彻底移除了外部 `powershell.exe` 子进程，无法对 PowerShell 脚本源码做字符串断言。 | 由 `DESIGN.md` 第 4.3 / 4.4 节的原生 Win32 + UI Automation 设计替代（将在第 3 轮平台层实现并验证）：① 复制来源查询直接调内存态 Win32 API（`GetClipboardOwner` + `GetWindowThreadProcessId` + `QueryFullProcessImageName`），微秒级返回无子进程挂起；② UIA 焦点探测运行于独立后台线程并带 `500 ms` `CancellationToken` 硬超时与 `SingleFlightSampler`（已在 `ConfigAndStateTests.cs` 测试）；③ `DirectPaster` 发送 `SendInput(Ctrl+V)` 前用 `GetForegroundWindow()` 与 `GetWindowThreadProcessId()` 二次核对 `HWND` 与 `PID` 一致。 |
