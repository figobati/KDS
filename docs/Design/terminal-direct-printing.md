# TerminalDirect（Kds.App 客户端 USB / 蓝牙本地打印）提前到 V1 架构方案

> **卡**：t_4d2691e0（architect 架构方案卡）· **分支** `wt/t_4d2691e0`（基线 `main 5ab2d21`；打印实现以分支 `kds/t_06fea2ce`（`c04fb54`）核对其 E1–E4 与队列实现；核对日期 2026-12-29）
> **产出**：本文件。**本卡只出方案 + 契约 + 边界用例**；不改 `src/`、`docs/Prd/`（含两份 DDL）、`docs/Prd/schema/`、`docs/Prd/prototype/`、`docs/Design/lang/*.json`、不建卡不拆卡；实施由 PM 拆卡后按本文执行；PRD / 设计原文改动只列清单（§7）。
> **输入真值顺序**（冲突时按此裁决）：用户拍板（卡面「背景」：打印提前点走好了；USB / 蓝牙就近出单；网络机仍可由 Master 串行出单；按打印机粒度可配）→ 本方案 §1 口径裁决 / §2 决策 → 已实现并合并的 `docs/Design/print-subsystem.md`（渲染器 / 模板 / 队列 / 端点契约 / 自检）→ `KDS-12 §16`、`KDS-08 §10.5.7`、`KDS-10 §13.8.1`、`KDS-UI §4.8` → 已核对源码（§1.1）。
> **范围**：① V1 范围裁决（USB 提前进 V1；蓝牙同批）；② Kds.App 打印执行器设计（运行形态 / 任务获取 / 租约与预算 / 本地送字节 / 失败码 / 门禁 / DeviceKey）；③ 管理端配置 UI 契约；④ 新增 1 个管理端窄写端点（`EnablePrint / EnableReprint / PrintPriority` 目前**无任何写入路径**，§1.2 C4 必补）；⑤ 自检增 1 项；⑥ 文档改动清单；⑦ 测试与验收；⑧ 边界用例表。
> **不做**：不改 MasterDirect 语义（路由按档口×阶段、去重规则、渲染只在 Master、`Tcp9100` 只在 Master）；终端只搬字节（不引 SkiaSharp / 字体 / 模板 / 编码转换）；不改已实现端点契约（E1–E4、A1–A12 字段**只增不改**，本方案 E1–E4 零改动）；不落 DeviceKey 写入路径（维持「配置了才校验」）；不建终端本地队列 / 断网本地出单（V1）；不做 USB 直写（免驱 COM / WinUSB）；不做 Master 托管本地打印机；不新增表 / 新增列 / 新增索引；不新增 HTTP 错误码；不做 V1.1 的 `E5` 租约续租端点。

---

## 0. 方案摘要

1. **V1 范围**：**USB 与蓝牙同批进 V1**（都走同一执行器、在 Windows 侧都表现为「系统打印队列」，仅传输介质不同，边际成本 ≈ 驱动/配对验收 + 样机实测，§3.1）。**本地打印的唯一终端形态 = `Kds.App` 作业屏壳（WPF+WebView2，`--mode screen`）**；纯 BS 浏览器终端（含 Win7 Edge 109）不能驱 USB / 蓝牙，只能出网络机（经 Master）。Kds.App 的 `admin` / `setup` 模式不启执行器。
2. **运行形态**：执行器 = **`Kds.App` 作业屏进程内的后台循环**（线程池长任务，随壳启停，**不建 Windows 服务、不建第二进程**）。理由：屏 profile 已带 `TerminalId / ServerBaseUrl / DeviceKeyProtected`；`SingleInstanceGuard`（`Local\Kds.App.Screen.<profile>`）已保证同 profile 单实例；Windows 服务跑在 Session 0 拿不到用户会话的打印队列与蓝牙配对上下文（`KDS-10 §13.8.1 ⑥` 已写明）；屏壳是 kiosk 常驻进程。崩溃恢复不靠本地状态——**租约机制天然兜底**（120s 到期 + ≤15s sweep 回收）。
3. **本地怎么送字节 —— 选 A：Windows 打印队列 RAW**（`winspool.drv`：`OpenPrinter → StartDocPrinter(pDatatype="RAW") → WritePrinter → EndDocPrinter → 等在途作业完成 → GetJob 状态映射`）。**否决 B（直写 USB 虚拟 COM / 蓝牙 SPP COM）**：USB ESC/POS 打印机枚举为 USB Printer Class（`usbprint.sys`），Windows 没有受支持的「用户态直接写 USB 打印机字节」API，直写要 WinUSB/SetupAPI/libusb + 机型私有端点；且 B 仍需为每台机新增一个「端口名」列。A 方案 USB 与蓝牙**同一代码路径**、**零新增配置列**（本地机 `PrinterName` 即 Windows 队列名，§1.2 C8）、字节原样透传（RAW 跳过驱动渲染）、并由 spooler 给作业状态位（缺纸 / 离线 / 错误）。
4. **`RenderMode` 两类字节在终端完全同构**：`Image`（`RasterGsv0`，含多条 `GS v 0` + 末尾 `ESC d 4`）与 `EscPos`（`EscPosStream`）都是 Master 已渲染好的**不透明字节流**；执行器按 E1/E2 给的 `SuggestedChunkBytes`（Usb 1024 / Bluetooth 512）分块 `WritePrinter`，**不改一个字节**（不转编码、不加换页、不做二次渲染）。
5. **执行策略（写死）**：**单并发 · 一次一单 · `max=1` 轮询**；空闲 1500 ms（与屏轮询下限一致），领到即连领（空队列才等）；网络/HTTP 失败退避 `1.5s→3s→5s→10s` 上限；`403 EnablePrintDisabled` 降频 **10s** 并 WARN 一次。**不用 `max=10`**：E1 每领一条即写 `Status=Printing + LeaseUntil=now+120s`，一次领 10 条会让第 2–10 条的租约空转。
6. **租约不续租（V1）**：E1–E4 零改动。每单执行预算 `B = min(90s, LeaseUntil − ServerNow − 15s)`（用 E1 响应里的 `ServerNow/LeaseUntil` 差值换算，本地用单调时钟计时，不看终端墙上时钟）；预算内没等到 spooler 作业结束 → 尽力取消作业 → E3 `Failed / WRITE_TIMEOUT`。**正常热敏单 3–20s 出完，90s 覆盖 99.9%**；卡纸/缺纸这类「长阻塞」正是必须快速失败并浮出告警的故障，不是该续租的场景。V1.1 若要长单再加 `E5` 续租（只增不改）。
7. **语义 = at-least-once，执行器无状态**：不落本地队列、不落本地回执日志。崩溃 / 断电 / 断网在「已 claim 未回执」窗口 → 租约回收 → `RetryCount+1 / Failed / LEASE_EXPIRED` → 退避后重打（**可能重出一张，`PrintIndex` 不变**，第 5 次失败进 `DeadLetter`）。这是 V1 明确接受的代价（§4.6、§9 P4）。
8. **发现并必补的缺口（§1.2 C4）**：`TerminalConfig.EnablePrint / EnableReprint / PrintPriority` **全仓没有写入路径**——`AdminTerminalRequest` / `AdminTerminalDto` 不含这三列，创建终端时 `AdminCommandService` 一律写 `false / false / 0`，`PUT /api/Admin/terminals/{uid}` 整块覆盖也不带它们 ⇒ 真实部署里 E1 **永远** `403 TERMINAL_NOT_ALLOWED Reason=EnablePrintDisabled`，本地打印等于不可用。本方案**新增 1 个窄写端点 `PUT /api/Admin/terminals/{uid}/Print`**（完全复刻语音卡 `PUT …/Voice` 的口径：`CONFIG_EDIT` + 必填/可选校验 + 同值幂等 + 值变才 `ConfigVersion+1` → 重载投影 → 只推该屏 `ConfigChanged` + 不写 `OperationLog`），并在 `AdminTerminalDto` **尾部追加 3 个带默认值的字段**（`EnablePrint=false / EnableReprint=false / PrintPriority=0`）。只增不改、无新表无新列。
9. **数据 / 契约净额**：**表 29 不变 · 列数不变（`PrinterConfig` 21 列不变） · 索引 75 不变 · E1–E4 零改动 · 错误码 0 新增**；**REST 端点 +1**（`PUT /api/Admin/terminals/{uid}/Print`，§10.8 表 +1 行 / 方法 +1；计数按落地时现状累加）；**自检 13 → 14 项**（新增 `EXECUTOR_WITHOUT_PRINTER`(低)）；`PRINTER_NO_EXECUTOR`(高) 判据**必须含 `terminal.EnablePrint`**（`main` 版已含，打印分支版缺——合并后以含者为准，§1.2 C5）；语言包 key 增量由管理端 UI 卡核账（建议清单见 §6.6）。
10. **验收口径**：后端复用 `PrintTerminalEndpointsTests`（7 个用例）补新端点/自检用例；`Kds.App` 用 `IPrinterQueueTransport` 抽象 + fake 做单测（15 条，§8.2）；实机用「**字节抓包假打印机**」（Windows 本地 TCP 监听 ← `Standard TCP/IP Port` 队列 ← RAW 字节，与 E2 `PayloadBase64` **逐字节比对**）+ 真 USB 热敏 + 蓝牙热敏（§8.3）。**Microsoft Print to PDF 不作为字节级验收手段**（它吃 XPS 不吃 RAW ESC/POS）。

---

## 1. 现状盘点与口径裁决（本方案一次收口）

### 1.1 代码 / 文档现状（已核对 2026-12-29：`main 5ab2d21` + 打印分支 `kds/t_06fea2ce`）

| # | 现状（出处） | 与本改造的关系 |
|---|---|---|
| 1 | **E1–E4 已实现**（`src/Kds.Api/Endpoints/PrintEndpoints.cs`、`Services/PrintTerminalService.cs`；在分支 `kds/t_06fea2ce`，reconcile 卡 `t_e48279a5` 正合入 main）：E1 `GET /api/Print/Jobs?terminalId=&max=`、E2 `GET /api/Print/Jobs/{jobId}/Payload?terminalId=`、E3 `POST /api/Print/Jobs/{jobId}/Result`、E4 `POST /api/Terminal/{terminalId}/Print/Reprint` | **直接使用，不改契约**；本方案的执行器就是 E1–E4 的第一个真实调用方（此前无任何调用方） |
| 2 | E1 claim：`PrintQueueStore.ClaimNextCoreAsync` 只领 `ExecutorTerminalId = terminalId` 的 `Pending`；候选按 `Priority DESC, CreatedAt ASC, Uid ASC`；**每领一条即** `Status=Printing, LeaseUntil=now+120s`；`BusyKey` 守卫（同打印机同时只 1 条 `Printing`）；`CreatedAt < QueueClearedAt` 就地 `Cancelled` 不入结果；`max` 缺省 10 / 夹取 1–20（`PrintTerminalService.ClaimJobsAsync`） | 决定执行器必须 `max=1`（§2 D6）；`QueueClearedAt` / `BusyKey` **服务端已兜底**，执行器无需重复实现 |
| 3 | E1 门禁：`!terminal.EnablePrint` → `403 TERMINAL_NOT_ALLOWED Reason=EnablePrintDisabled`；鉴权 `AuthenticateAsync`：终端不存在/软删 → `401 UNAUTHORIZED Reason=TerminalNotFound`；`DeviceKey` **非空才校验**（缺失/不等 → `401 Reason=DeviceKeyMismatch`）；`!IsEnabled` → `403 TERMINAL_DISABLED` | 执行器对 `403 EnablePrintDisabled` 降频 10s；`401 DeviceKeyMismatch` 视为配置错误降频 10s + WARN（§4.7 / §4.8） |
| 4 | E2：校验 `ExecutorTerminalId == terminalId && Status == Printing`（否则 `409 PRINT_JOB_STATE_INVALID Reason=NotClaimedByTerminal`）、`404 PRINT_JOB_NOT_FOUND`、`LeaseUntil < now` → `409 Reason=LeaseExpired`；渲染走 `PrintJobRenderer` + LRU 缓存（重试不重渲）；返回 `PayloadBase64 / ContentType / TotalBytes / SuggestedChunkBytes / WidthDots / TotalRows / Warnings`；`SuggestedChunkBytes`：`Network 4096 / Usb 1024 / Bluetooth 512`（`PrintWire.SuggestedChunkBytes`） | 执行器只认这几个字段；**E2 失败不送打印**（§4.3 错误矩阵） |
| 5 | E3：`Success=true` → `Success + CompletedAt + ElapsedMs + LastPrinterId`；`Success=false` 要求 `ErrorCode` 非空且**白名单归一**（`PRINTER_OFFLINE / PAPER_OUT / COVER_OPEN / BUSY / WRITE_TIMEOUT / IO_ERROR / UNKNOWN`，未知 → `UNKNOWN`），`RetryCount+1`，`>=5` → `DeadLetter`；已 `Success` 重复回执 `200 Idempotent:true`；非 `Printing/Success` → `409 Reason=StatusNotPrintable` | 执行器的失败码**必须落在白名单内**（§4.6 映射表，**不新增任务级 ErrorCode**） |
| 6 | 队列规则常量（`src/Kds.Printing/Queue/PrintClaimSql.cs` `PrintQueueRules`）：`LeaseDuration=120s`、`SweepInterval=15s`、`FallbackDelay=60s`、`MaxRetryCount=5`、退避 `[0,5,15,45,120,300]s`、保留 60 天、清理每日 03:30 | 执行器预算按 120s 租约推导（§4.4）；**不新增常量** |
| 7 | Master 侧：`PrintDispatcher` 只领 `ExecutorTerminalId IS NULL` 的 `Pending`（`PrintClaimSql.SelectCandidates`），且领到后校验 `ConnectionType == Network`（非 Network → `PRINTER_UNAVAILABLE`，不走 TCP）；`Tcp9100Sender` 只在 Master | **MasterDirect 语义不动**；本地机 (`Usb/Bluetooth`) 只要 `ExecutorTerminalId` 非空，Master 就永远不会领到 |
| 8 | `PrintJobFactory`（`src/Kds.Printing/Queue/PrintJobFactory.cs`）：INSERT 时 `ExecutorTerminalId = PrinterConfig.ExecutorTerminalId`（不按 `ConnectionType` 推断）；`ResolvePrinter`：规则绑定的 `PrinterId` 优先；未绑定（或绑定行已删）时自动选——**先取同档口启用的 MasterDirect（`ExecutorTerminalId IS NULL`），没有再取同档口启用的 TerminalDirect 中执行终端 `PrintPriority` 最高者，平手按执行终端 `Uid` 升序，再按打印机 `Uid` 升序**；**不看在线状态** | 回答卡面两问「`PrintPriority` 是否已覆盖」「Master 与 Terminal 谁优先」→ §1.2 C6 / §4.7 |
| 9 | `PrinterConfig`（21 列）：`PrinterName / Model / ConnectionType / PrinterHost / PrinterPort / ExecutorTerminalId / OwnerStationId / FallbackPrinterId / PaperWidth / Encoding / RenderMode / IsEnabled / LastSeenAt / QueueClearedAt + 审计`；**没有「系统队列名」「COM 端口」列** | 裁决：本地机 `PrinterName` 即 Windows 队列名，**不加列**（§1.2 C8） |
| 10 | A1/A2（`Services/PrintConfigService.cs`）：`Network` ⇒ `ExecutorTerminalId` 必须为空（`ExecutorTerminalMustBeNull`）、`PrinterHost` 必填合法、`PrinterPort` 1–65535 缺省 9100；`Usb/Bluetooth` ⇒ `ExecutorTerminalId` 必填且终端存在 + `IsEnabled`（`ExecutorTerminalRequired` / `TerminalNotFound:{uid}`）、`PrinterHost` 被清空；`PaperWidth ∈ Mm58/Mm76/Mm80`；`RenderMode ∈ Image/EscPos`；`Encoder` 恒 `GB18030`；`FallbackPrinterId` 禁自环/成环；`IsOnline` 对本地机 = `presence.IsOnline(ExecutorTerminalId)`（SignalR 连接） | 校验**已够用**，不改；**在线 = 终端在线 ≠ 打印机装好**，UI 提示 + 测试页是唯一端到端证明（§6.1 / §6.3） |
| 11 | A3 测试页（`PrintConfigService.TestPrinterAsync`）：`Network` 3s TCP 探测；`Usb/Bluetooth` 不探测、直接生成 `Trigger=Test` 任务（`ExecutorTerminalId = 打印机.ExecutorTerminalId`）并返回 `Reachable: true` + `PrintJobId` | 本地机的 `Reachable=true` 语义 = 「已入队」而非「已出纸」→ UI 必须轮询 A10 看结果（§6.3，**纯 UI 改动**） |
| 12 | A12 自检：**`main` 版** `src/Kds.Api/Printing/PrintSelfCheckService.cs`（13 个 Code，`PRINTER_NO_EXECUTOR` 判据 = `IsEnabled && EnablePrint && presence.IsOnline`）；**打印分支版** `PrintAdminJobService.SelfCheckAsync`（13 个 Code，`PRINTER_NO_EXECUTOR` **缺 `EnablePrint`**） | 两版合并（reconcile）时**以含 `EnablePrint` 的 `main` 版判据为准**（§1.2 C5）；新增 14 项 `EXECUTOR_WITHOUT_PRINTER`（§2 D12） |
| 13 | **`EnablePrint / EnableReprint / PrintPriority` 无写入路径**：DDL 有 3 列（`KDS-DDL-SQLite.sql` 186–188 行）、实体有属性；`AdminCommandService.cs:130-132` 仅创建时写 `false/false/0`；`AdminTerminalDto` / `AdminTerminalRequest`（`src/Kds.Api/Contracts/AdminContracts.cs`）**不含**这三列；全仓无任何 `Entity.EnablePrint = ...` 赋值（grep 证实） | **必补**：新增窄写端点 `PUT /api/Admin/terminals/{uid}/Print` + DTO 尾部 3 字段（§5.2 / §5.3） |
| 14 | 语音卡已立先例：`PUT /api/Admin/terminals/{uid}/Voice`（窄写，`EnableVoice` 必填 + `CallRepeatCount` 可选）、`PUT /api/Admin/StoreConfig/Voice`；`AdminTerminalDto` 尾部已追加 `EnableVoice / EnableCall / CallRepeatCount` 三个带默认值字段 | 本方案的窄写端点**逐条复刻**该口径（权限 / 幂等 / `ConfigVersion` / 重载投影 / 推送 / 不写 `OperationLog`） |
| 15 | `Kds.App`（`src/Kds.App/`，`net10.0-windows10.0.17763.0`，`TreatWarningsAsErrors`，只引 `Microsoft.Web.WebView2`，**不引用 Kds.Api/Core/Workflow/Infrastructure**）：`App.RunScreen` 加载 profile → 解析 `terminalId`（`--terminal` 覆盖 profile）→ `DeviceKeyProtection.TryUnprotect` 得 `deviceKey` → `ScreenUrl.BuildScreenUrl` → `ScreenWindow`；`SingleInstanceGuard("Local\\Kds.App.Screen.<profile>")`；`ShellLog`（线程安全、`%LOCALAPPDATA%\Kds\App\logs\kds-shell-yyyyMMdd.log`、保留 7 天）；**无任何打印代码** | 执行器挂在 `RunScreen` 内（§4.2）；日志复用 `ShellLog`；本地 DTO 自建（§4.9） |
| 16 | `TerminalPresenceService`：在线只认 SignalR 连接（页面 `app.html` 连 `/hub/KdsHub?terminalId=`），**不设第二个在线真值** | 执行器**不注册在线状态**、不加心跳（§4.2） |
| 17 | 测试：`tests/Kds.Api.Tests/PrintTerminalEndpointsTests.cs`（7 用例：E1 门禁/并发单一胜者/BusyKey+max、E2 payload/未认领/租约过期、E3 幂等/失败归一、E4 补打）+ `PrintTestKit`（种子终端/打印机/任务、`SendDeviceAsync`）；`tests/Kds.Printing.Tests/`（claim SQL / dispatcher / factory 等）；`tests/Kds.App.Tests/` 现有 8 个纯逻辑测试文件；`tests/Kds.Api.Tests/PrintSelfCheckTests.cs`、`TerminalWindowControlsTests.cs`、`VoicePlaybackAdminTests.cs` | 复用清单与新增用例见 §8.1 / §8.2 |
| 18 | PRD：`KDS-12 §16.10` 把「终端本地 USB 打印代理」放 **V1.1**、「蓝牙（原生端）」放 **V2**；`§16.8 EnablePrint` 写「浏览器终端默认 false，USB/蓝牙需原生端或本地代理」；`§16.2` 通道层写 `MasterDirect：网络打印机（TCP 9100 / Windows 队列）`；`§16.3` 去重规则步骤 2 写「且其执行终端**在线**」；`§16.9` 风险写「浏览器终端不能驱 USB/蓝牙」；`KDS-08 §10.5.7` 已列 E1–E4 + A1–A12（13 项） | 全部按新拍板改写：见 §7 变更清单 |

### 1.2 口径裁决（冲突 / 缺口一次收口）

| # | 现状（出处） | 冲突 / 缺口 | 本方案裁决 |
|---|---|---|---|
| **C1** | `KDS-12 §16.10`：USB 本地打印代理 = V1.1，「蓝牙（原生端）」= V2；`print-subsystem.md` §1 亦沿用 | 用户拍板「打印提前点走好了」 | **USB 与蓝牙同批进 V1，且落在 `Kds.App` 作业屏壳内执行器**（不叫「代理」、不建 Windows 服务）。V1.1 里删掉 USB 代理项；V2 里删掉「蓝牙（原生端）」项（V1.1 只留模板编辑器 / EscPos 优化；V2 只留份数双联 / 标签 / 模板导入导出） |
| **C2** | `KDS-12 §16.8 EnablePrint`：「该终端是否允许本地执行打印任务（浏览器终端默认 false，USB/蓝牙需原生端或本地代理）」 | 「原生端 / 本地代理」两种形态的表述已过时 | 改为：「该终端是否允许本地执行打印任务。**只有 `Kds.App` 作业屏壳（WPF+WebView2）能执行本地打印；纯浏览器终端恒为 false**（浏览器不能驱 USB/蓝牙，只能出网络机经 Master）。缺省 false；由 `PUT /api/Admin/terminals/{uid}/Print` 窄写；E1 门禁：未开 → `403 TERMINAL_NOT_ALLOWED Reason=EnablePrintDisabled`」 |
| **C3** | `KDS-12 §16.2` 通道层图：`MasterDirect：网络打印机（TCP 9100 / Windows 队列）`；`TerminalDirect：USB / 蓝牙打印机 → 由指定的执行终端出单`；图下「浏览器终端的硬限制」段 | ① Master **只用 TCP 9100**，「Windows 队列」会被误读成 Master 也走系统打印队列（那是 TerminalDirect 的本地送字节通道）；② 「本地打印代理（小服务/原生壳）」表述过时 | ① `MasterDirect` 行改为「网络打印机（ESC/POS over TCP 9100）→ Master 统一出单，天然串行化」；② `TerminalDirect` 行改为「USB / 蓝牙打印机（Windows 系统打印队列，RAW 字节）→ 由 `Kds.App` 作业屏壳内执行器出单」；③ 硬限制段改为「纯 BS 终端不能驱 USB/蓝牙：该机位要么改网络机经 Master，要么装 `Kds.App` 作业屏壳（本地打印唯一形态）。Win7 只能 Edge 109 → 只能网络机」 |
| **C4** | `TerminalConfig.EnablePrint / EnableReprint / PrintPriority` **无写入路径**（§1.1 #13） | 真实部署 E1 恒 403 ⇒ 本地打印不可用；`PrintPriority` 永远 0 ⇒ 多本地机选择退化成「Uid 升序」 | **新增 `PUT /api/Admin/terminals/{uid}/Print`**（§5.2）+ `AdminTerminalDto` 尾部 +3 字段（§5.3）+ `AdminQueryService.GetTerminals` 映射这 3 列。否则本方案其余部分无法交付 |
| **C5** | 自检 `PRINTER_NO_EXECUTOR`：`main` 版含 `terminal.EnablePrint`；打印分支版不含 | 合并（reconcile）后若取分支版，会把「终端开着但未开打印」误报成「可用」 | **以 `main` 版判据为准**：`ExecutorTerminalId 有值 && 终端存在 && IsEnabled && EnablePrint && presence.IsOnline`，任一不满足 → `PRINTER_NO_EXECUTOR`(高)。`Message` 按失败原因给出可读文案（未绑定 / 已停用 / 未开打印 / 离线） |
| **C6** | `KDS-12 §16.3` 去重规则步骤 2：`否则存在启用的 TerminalDirect 打印机且其执行终端在线 → 选 PrintPriority 最高…` | 实现（`PrintJobFactory.ResolvePrinter`）**不看在线态**：生成任务时一次性写死 `ExecutorTerminalId`，终端离线则滞留 `Pending`，**不漂移、不回退**到另一台 | **以实现为准**（生成时固定、可审计、与「渲染只在 Master + 快照冻结」同源）；PRD 步骤 2 改「（执行终端在线状态不参与选择；离线时任务滞留 `Pending`，由自检 `PRINTER_NO_EXECUTOR` 告警 + 人工补打/改绑恢复）」；并明确「同一 `PrintJob` 永不克隆给第二台终端」 |
| **C7** | `KDS-12 §16.2` 表「USB 打印机 → 终端（本机）」；`KDS-10 §13.8.1 ⑥`「USB / 蓝牙打印通道大概率不可用 → 由指定终端执行」 | 两处只说「终端」，没落到「哪种终端」 | 统一为：**`Kds.App` 作业屏壳（WPF+WebView2）**是唯一能执行 TerminalDirect 的终端形态；`KDS-10 §13.2 / §13.8.1 ⑥ / §13.1` 同步补（§7） |
| **C8** | `PrinterConfig` 无「系统队列名 / 端口」列（§1.1 #9）；卡面 A 方案写「`PrinterName` = 系统队列名」 | 本地机的「显示名」与「Windows 队列名」要不要拆两列？ | **不拆列**：`Usb/Bluetooth` 的 `PrinterName` **就是 Windows 打印队列名**（Windows 队列名大小写不敏感；管理端表单按 `ConnectionType` 切换标签与提示，§6.1）。`Network` 的 `PrinterName` 保持「显示名」语义不变。后果写清：本地机的显示名 = 队列名；`print.banner.fallback` 提示行会显示队列名；无新列、无新迁移、`PrinterConfig` 仍 21 列 |
| **C9** | `KDS-08 §10.5.7 E2` / `print-subsystem.md §9.5 E2`：「终端按 `SuggestedChunkBytes` 分块写入端口（蓝牙/串口尤其）」 | 走 Windows spooler 时还要不要分块？ | **保留分块**：`WritePrinter` 按 `SuggestedChunkBytes` 循环写入（Usb 1024 / Bluetooth 512），字节拼接后与 E2 载荷**完全一致**；避免单次大缓冲、也保持与契约文字一致 |
| **C10** | `PrintJobFactory` 写 `ExecutorTerminalId = Printer.ExecutorTerminalId` 不判 `ConnectionType`；`PrintDispatcher` 领到非 `Network` 会 `PRINTER_UNAVAILABLE` 不 TCP | 脏数据（`Usb` 且 `ExecutorTerminalId` 为空 / `Network` 且非空）如何收场 | **不新增防护**：A2 保存校验已拦截（`ExecutorTerminalMustBeNull` / `ExecutorTerminalRequired`）；历史脏数据由 `PrintDispatcher` 的 `Network` 校验兜底（不 TCP，进重试→`DeadLetter`）+ 自检 `PRINTER_NO_EXECUTOR` 先告警（§9 P23） |
| **C11** | `KDS-08 §10.5.7` 已列 E1–E4 + A1–A12（含 v7.16 新增），`A12` 写「13 项」 | 新端点放哪张表？计数怎么动？ | 新端点 `PUT /api/Admin/terminals/{uid}/Print` 属**管理端窄写** → 放 `KDS-08 §10.8` 端点表（与 `…/WindowControls`、`…/Voice` 同处）；`§10.5.7` 的 E1–E4 **不动**（已列）；`A12` 行「13 项」→「14 项」；计数段 +1 行 / +1 方法，**绝对值按落地时 §10.8 现状累加**（若语音卡 2 条先落，先 +2 再 +1） |
| **C12** | 自检：`PRINTER_NO_EXECUTOR` 已覆盖「本地执行终端离线」 | 卡面问「自检项是否要加（本地执行终端离线 / 执行终端未配打印机 等）」 | 「本地执行终端离线」**已有**（`PRINTER_NO_EXECUTOR`，本次只补 `EnablePrint` 判据，C5）；「执行终端未配打印机」**新增** `EXECUTOR_WITHOUT_PRINTER`(低)：`IsEnabled && EnablePrint` 的终端，没有任何启用的 `Usb/Bluetooth` 打印机以它作执行终端 → 13 → **14 项** |

---

## 2. 关键决策总表

| # | 决策 | 选型 | 为什么不选另一个 |
|---|---|---|---|
| **D1** | V1 范围 | **USB + 蓝牙同批进 V1**（同一执行器、同一 Windows 队列 RAW 通道）；**唯一本地打印终端形态 = `Kds.App` 作业屏壳** | 只放 USB、蓝牙推 V1.1：多一次发版与现场返工；蓝牙走 Windows 蓝牙打印机队列后与 USB **代码完全相同**（差异只有配对/驱动装机步骤与吞吐），边际开发成本 ≈ 0.5–1 人日（样机实测 + 文档）；「蓝牙单独做一套 SPP 直写」才贵——已否决（D4） |
| **D2** | 终端形态 | 仅 `Kds.App --mode screen`（WPF+WebView2）；`admin` / `setup` 模式不启执行器；纯 BS 浏览器终端恒不可本地打印 | 让浏览器用 WebUSB / Web Bluetooth：需要 HTTPS（Master 现为 `http://host:5000`）+ 用户手势授权 + 浏览器支持矩阵（Edge 109 无 Web Bluetooth）+ 每次重开要重新授权，现场不可维护 → 否决；让 Master 在 Session 0 驱动 USB：`KDS-10 §13.8.1 ⑥` 已判不可用 → 否决 |
| **D3** | 运行形态 | **作业屏进程内的后台循环**（`Task.Run(LongRunning)`，随 `RunScreen` 启动 / 随进程退出取消）；单实例由 `SingleInstanceGuard("Local\\Kds.App.Screen.<profile>")` 保证；异常全部在循环内捕获，绝不拖垮壳进程 | ① 独立 Windows 服务：Session 0 拿不到用户会话的打印队列/蓝牙配对（同一个坑 D2 已判）、要装 SCM 服务、要单独拿 `TerminalId/ServerBaseUrl/deviceKey`、DPAPI `CurrentUser` 解不了、现场多一个要装的组件 → 否决；② 独立托盘小进程（本地打印代理）：多一个进程 + 多一份配置 + 多一个单实例约束，收益只是「关屏也能打」——V1 不要求（关屏 = 该终端停机，任务滞留 `Pending`）→ 否决，留作 V1.1 备选 |
| **D4** | 本地送字节 | **A：Windows 打印队列 RAW**（`winspool.drv`：`OpenPrinter → StartDocPrinter(level=1, pDatatype="RAW", pDocName="Kds:{JobUid:N}") → WritePrinter（按 `SuggestedChunkBytes` 分块）→ EndDocPrinter → 轮询 GetJob 直到作业 `PRINTED`/离开队列 → 状态映射`） | **B：直写端口（USB 虚拟 COM / 蓝牙 SPP COM）否决**：① USB ESC/POS 打印机走 USB Printer Class，Windows **没有**受支持的用户态「往 USB 打印机写字节」API（除 spooler），直写要 `WinUSB/SetupAPI/libusb` + 机型端点，碎片化不可交付；② 蓝牙虽有 SPP COM，但需先配对出站 COM 口（口名 `COM3..COM99` 不稳定），仍要新增「端口名」列；③ 无驱动型号在 A 下可用「Generic / Text Only + RAW」或厂商驱动进队列解决，B 的优势（免驱）不成立；④ B 拿不到缺纸/离线/错误状态位，A 由 spooler 给 `JOB_STATUS_*`。代价：A 的 `WritePrinter` 返回 ≠ 已出纸（spooler 异步），所以必须**等作业完成**（§4.5） |
| **D5** | 本地机识别名 | **`PrinterName` = Windows 队列名**（`Usb/Bluetooth`）；执行器直接用 E1 响应里的 `PrinterName`，**不做本地映射表** | 新增 `LocalPrinterName` 列：要 DDL/迁移/文档计数/UI 字段/向 A1/A2 加字段，收益只是「显示名 ≠ 队列名」；而队列名本来就是人起的（如 `XP-80C`、`前台热敏`）。不加列 = 零迁移、零字段漂移（管理端与执行器永远同一个名字） |
| **D6** | 任务获取 | **单并发、一次一单、`max=1`**；空闲 **1500 ms**；领到后不等直接再领（排空）；网络错误退避 `1.5 / 3 / 5 / 10s`；`403 EnablePrintDisabled` 降频 **10s**；`401` 降频 10s（配置错）；不变量：同一时刻本终端最多 **1** 条在途 `Printing`（自己领的） | `max=10`：E1 每领一条立即写 `Printing + LeaseUntil=+120s`，一次领 10 条 = 9 条租约空转，第 2 条起若等前一条打完可能已过期 → 被 sweep 记 `LEASE_EXPIRED`（白增 `RetryCount`）；并发起多个 worker：单台终端只插 1–2 台机、蓝牙吞吐低，并发无收益，且 spooler 对同一队列本就串行 → 否决。1500ms 与屏轮询下限（`ScreenUrl.MinPollMilliseconds`）一致；20 屏门店里 3–5 台带打印的终端 ≈ 2–3 QPS，空响应两次小查询，可忽略 |
| **D7** | 租约 | **不续租（V1）**；每单执行预算 `B = min(90s, max(15s, LeaseUntil − ServerNow − 15s))`；`B` 耗尽 → 尽力 `SetJob(JOB_CONTROL_DELETE)` 取消 spooler 作业 → E3 `Failed / WRITE_TIMEOUT` | 加 `E5 续租`：要新端点 + 新 SQL + 新单测 + 新文档计数，而 120s 对一张热敏单（3–20s）有 6× 余量；长阻塞（缺纸/卡纸/离线）**不该续租**，续租只会让「纸没出来」的信号拖到 10 分钟才浮出。V1.1 若真出现「80mm 超长单 > 90s」，再加 `E5 POST /api/Print/Jobs/{jobId}/Lease`（只增不改）——本方案不留 TBD，就按 V1 不续租 |
| **D8** | 崩溃 / 断网语义 | **at-least-once**；执行器**无状态**（不落本地队列、不落本地回执日志）；E3 失败在预算内重试 3 次（1s / 2s / 4s）；仍失败 → 放弃，等租约回收（≤120s + ≤15s sweep） | 「已出纸但回执未达」落本地回执日志后再补发：只在「Master 在 120s 内恢复」时有用（租约一旦回收，重投的 E3 会 `409 StatusNotPrintable`），收益小、引入文件生命周期/损坏/单实例问题 → 否决；V1 明确接受「可能重出一张（`RetryCount≥1`、`PrintIndex` 不变）」 |
| **D9** | 失败码 | 只用既有白名单 7 个（`PRINTER_OFFLINE / PAPER_OUT / COVER_OPEN / BUSY / WRITE_TIMEOUT / IO_ERROR / UNKNOWN`）；映射表见 §4.6；**`COVER_OPEN` 不主动产出**（spooler 无可靠「开盖」位，归 `IO_ERROR`） | 新增 `PRINTER_QUEUE_NOT_FOUND` 之类：E3 白名单是「只增不改」的对外契约、且文档/测试/语言包都要跟着改；而「队列不存在」语义上就是「打印机不可用」= `PRINTER_OFFLINE`（自检与记录页已能按 `ErrorCode + ErrorMessage` 定位）→ 不新增 |
| **D10** | `EnablePrint` 门禁 | E1 拒绝（**现状**）；E2/E3/E4 **不重复校验 `EnablePrint`**（**现状，保留**）：在途已 claim 的任务照常取字节、照常回执；`EnableReprint` 只门禁 E4 | 给 E2/E3 补 `EnablePrint` 检查：会让「管理员中途关开关」把在途任务变成 `409`，任务被判失败重试，而打印机其实已出纸 → 更糟。保留现状并写明理由 |
| **D11** | 配置写入 | 新增 **`PUT /api/Admin/terminals/{uid}/Print`**（窄写 3 列）；`AdminTerminalDto` 尾部 +3 字段；`GET /api/Admin/terminals` 回填 | 把 3 列加进 `AdminTerminalRequest`（整块 `PUT /api/Admin/terminals/{uid}`）：整块覆盖会波及 20+ 字段（`ConfigVersion+1` + 全量重载），且前端表单没发就会把 `EnablePrint` 覆盖回 `false`；窄写是既有约定（`WindowControls` / `CardRows` / `Voice` 先例）→ 选窄写 |
| **D12** | 自检 | `PRINTER_NO_EXECUTOR` 判据补 `EnablePrint`（C5）；新增 **`EXECUTOR_WITHOUT_PRINTER`**（低，13 → 14 项） | 「执行终端没绑打印机」不报会白占一台 `EnablePrint=true` 的屏（也可能把浏览器终端误开打印）；不新增「本地机离线」项——已有 `PRINTER_NO_EXECUTOR` → 只加 1 项 |
| **D13** | DeviceKey | 维持「**配置了才校验**」；执行器从 profile 解密（`DeviceKeyProtection`）拿到非空值就放 `X-Kds-DeviceKey` 头，为空不发（服务端放行）；**本卡不落 DeviceKey 写入路径**；执行器收到 `401 DeviceKeyMismatch` → 降频 10s + WARN | 在本卡把 DeviceKey 落地（管理端录入 + DPAPI 写入 profile + 轮换）：超出本卡范围且与「不动 DeviceKey 现状」约束冲突 → 留后续；当前全库 `DeviceKey` 恒 NULL = 放行，链路可通 |
| **D14** | 本地队列 / 离线出单 | **V1 不做**：终端离线 → 任务滞留 Master `Pending`（`QUEUE_BACKLOG` / `PRINTER_NO_EXECUTOR` 告警）；Master 断连 → 执行器退避轮询，恢复后续打 | 与 `print-subsystem.md` §8.1「V1 不引入终端本地队列」一致；本地队列会引入「终端自己排序 / 自己补打 / 与 Master 租约对账」一整套第二真相 → 否决 |
| **D15** | 备打类型 | **V1 只允许同 `ConnectionType` 的备打**（本地↔本地、网络↔网络）：A2 保存校验新增 `400 VALIDATION_FAILED Reason=FallbackConnectionTypeMismatch` | 跨类型备打会撞上「任务生成时写死的 `ExecutorTerminalId` 通道」与备打机实际通道不一致（本地主→网络备：终端领到却拿着网络机的名字当 Windows 队列名；网络主→本地备：Master 领到却拿到非 Network 机 → `PRINTER_UNAVAILABLE`），要修就得改 `SwitchToFallback`/`PrintJobFactory` 的通道语义（约束：不改 MasterDirect 语义）→ V1 直接在校验层拦住，跨类型备打留 V1.1 |

---

## 3. V1 范围裁决

### 3.1 范围表

| 能力 | V1 是否做 | 说明 |
|---|:--:|---|
| 网络打印机（TCP 9100）由 Master 串行出单（MasterDirect） | ✅（已有） | **语义不变**；本方案不动 |
| USB 打印机由 `Kds.App` 作业屏壳本地出单（TerminalDirect） | ✅ **提前进 V1** | 本方案主体（§4） |
| 蓝牙打印机由 `Kds.App` 作业屏壳本地出单（TerminalDirect） | ✅ **同批进 V1** | 与 USB 同一执行器、同一 Windows 队列 RAW 通道；差异只在装机（配对 + 驱动） |
| 混配（同一门店同时有网络机与本地机，**按打印机粒度**选执行者） | ✅（已有路由） | 规则绑定哪台就哪台；未绑定才自动去重（Master 优先）→ §4.7 |
| 管理端 打印机 / 规则 / 模板 / 记录 / 自检 5 个 Tab | ✅（后端 A1–A12 已有；UI 另开卡） | 本方案出 UI 契约（§6），含本地机字段与默认值口径 |
| 终端 `EnablePrint / EnableReprint / PrintPriority` 配置 | ✅ **本方案新增窄写端点** | C4，必须先落，否则 E1 恒 403 |
| 本地机测试页（端到端） | ✅（A3 已有 + UI 轮询 A10） | §6.3 |
| 纯 BS 浏览器终端本地打印 | ❌ | 硬限制：只能出网络机经 Master（`KDS-10 §13.8.1 ⑥` 已判 Session 0 / 浏览器都不行） |
| Win7 + Edge 109 终端本地打印 | ❌ | 同上（Win7 只能装浏览器，不能装 Kds.App 的 WebView2 壳） |
| Master 托管本地打印机（Master 进程内 `winspool`） | ❌ | Session 0 拿不到会话级打印队列/蓝牙上下文；且会把「终端就近出单」变成「主机远程出单」的另一个设计 |
| 终端本地队列 / 断网本地出单 / 租约续租 `E5` | ❌（V1.1 备选） | D7 / D14 |
| USB 直写（WinUSB / 虚拟 COM 免驱） | ❌ | D4 |
| 双联 / 份数 | ❌（V2） | PRD §16.10 沿用 |

### 3.2 终端形态 × 能力矩阵

| 终端形态 | 页面宿主 | 能出网络机（Master） | 能出本地 USB/蓝牙 | `EnablePrint` | 说明 |
|---|---|:--:|:--:|:--:|---|
| `Kds.App --mode screen`（WPF+WebView2，Win10 1809+ x64） | WebView2 加载 `http://<master>:5000/app.html?terminal=…` | ✅ | ✅（**唯一**） | 配 `true` 才会执行 | 执行器在壳进程内；页面照常是同一份 `app.html`（不因本地打印改页面） |
| `Kds.App --mode admin` / `--mode setup` | WebView2 管理页 / 向导 | — | ❌ | — | 不启执行器（管理端不是打印终端） |
| 系统浏览器（Edge/Chrome，Win10） | 浏览器 | ✅ | ❌ | 恒 `false`（开了也不执行，只能靠自检发现） | 只能出网络机 |
| Win7 + Edge 109 | 浏览器 | ✅（经 Master，网络机） | ❌ | 恒 `false` | 同上 |

**在线状态口径不变**：终端在线 = SignalR 连接存在（`TerminalPresenceService`，页面 `app.html` 连 `/hub/KdsHub?terminalId=`）。**执行器不引入第二个在线真值**、不加心跳端点。含义：页面加载失败（如 WebView2 初始化异常）但壳进程活着 → 管理端显示离线、自检 `PRINTER_NO_EXECUTOR` 告警，即使执行器可能在轮询——**这是可接受的**（壳异常时本来就不该继续断言「健康」；且 E1 照常能领到任务，只是管理端没显示在线）。

---

## 4. Kds.App 打印执行器设计（本卡核心）

### 4.1 组件与数据流

```
Kds.App --mode screen（进程内，.NET 10 WPF）
├── ScreenWindow（不变：kiosk 窗口 + WebView2 加载 app.html）
└── Printing/（新增，纯客户端，不引用 Kds.Api/Core/Printing）
    ├── PrintExecutorLoop        后台循环：状态机 + 轮询节奏 + 退避 + 租约预算
    ├── PrintExecutorOptions     从 profile/CLI 解析出的 { ServerBaseUrl, TerminalId?, DeviceKey?, PollMs }
    ├── PrintApiClient           HttpClient 封装：E1 / E2 / E3（本地 DTO，PascalCase）
    ├── IPrinterQueueTransport   端口抽象（可测）：Exists→Submit→WaitForCompletion→Cancel
    ├── WinSpoolPrinterQueue     winspool.drv P/Invoke 实现（唯一生产实现）
    └── PrintErrorMapper         作业状态位 / Win32 错误 → E3 白名单 ErrorCode
```

```
         (1) E1 GET /api/Print/Jobs?terminalId={tid}&max=1            200 { ServerNow, LeaseUntil, Jobs[] }
   ┌──────────────────────────────────────────────────────────────────────────────────────────────┐
   │ 空 Jobs → 等 1500ms → 回 (1)                                                                  │
   │ 403 EnablePrintDisabled → 等 10s → 回 (1)        网错/5xx → 退避 1.5/3/5/10s → 回 (1)          │
   └───────────────────────────────┬──────────────────────────────────────────────────────────────┘
                                   │ Jobs[0] = { JobId, PrinterId, PrinterName, RenderMode, ContentType,
                                   │             TotalBytes, SuggestedChunkBytes, LeaseUntil, PrintIndex }
                                   ▼
         (2) E2 GET /api/Print/Jobs/{jobId}/Payload?terminalId={tid}    → PayloadBase64（解码成 byte[]）
             ├─ 404/409（NotClaimedByTerminal / LeaseExpired）→ 不送打印、不发 E3 → 回 (1)
             ├─ 5xx（渲染异常）→ 不送打印 → E3 Failed UNKNOWN → 回 (1)
             └─ 200 → 进 (3)
                                   ▼
         (3) 送本地 Windows 队列（RAW）：OpenPrinter(PrinterName) → StartDocPrinter(docName="Kds:{JobId:N}", RAW)
             → WritePrinter × ⌈len / SuggestedChunkBytes⌉ → EndDocPrinter
             → 轮询 GetJob(jobId) 直到 PRINTED / 离开队列 / 错误位 / 预算耗尽（预算内 → 取消作业）
                                   ▼
         (4) E3 POST /api/Print/Jobs/{jobId}/Result
             { TerminalId, Success, ErrorCode?, ErrorMessage?, ElapsedMs }   （失败 1s/2s/4s 重试 ≤3 次）
                                   ▼
         (5) 回 (1)（领到过就不等，立刻再领；空才等 1500ms）
```

### 4.2 运行形态与生命周期

| 项 | 约定（写死） |
|---|---|
| 宿主 | **`Kds.App` 作业屏进程**（`App.RunScreen`），**不建 Windows 服务、不建第二个 exe** |
| 启动点 | `App.RunScreen`：profile 校验通过 → `terminalId`（`--terminal` 覆盖 profile）与 `deviceKey`（DPAPI 解密）已算出 → 构造 `ScreenWindow` 后 **启动执行器**（在 `window.Show()` 之前或之后均可，但必须在 profile 加载成功之后）。**`terminalId` 为空 → 不启动执行器**，`ShellLog.Info("未绑定终端（profile.TerminalId 为空），打印执行器不启动")` 一次 |
| 停止点 | `App.OnExit` / `ScreenWindow.Closed`（含 `SessionEnding` 放行关闭）→ 取消 `CancellationTokenSource`；**不等待在途单**（见下「停止语义」）；最多等循环退出 2s |
| 单实例 | 复用 `SingleInstanceGuard("Local\\Kds.App.Screen.<profile>")`：同 profile 第二个实例会唤起已有窗口并退出 → **不会**存在两个执行器抢同一 profile。**注意**：不同 profile 若指向同一 `TerminalId`，两个进程会同时轮询 E1——**原子 claim 保证每条任务只有一个赢家**、`BusyKey` 保证同一打印机同一时刻只 1 条 `Printing`，正确性不受影响（只是两台进程轮流领单）；管理端/实施口径：**一个 TerminalId 只对应一个 profile**（写进 §6.2 提示） |
| 不阻塞 UI | 循环跑在 `Task.Factory.StartNew(..., CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)`；**不碰 Dispatcher**；`HttpClient` 与 Win32 调用全部在线程池线程上同步/异步执行（`winspool` 是阻塞 API，用 `await Task.Run(...)` 包或直接在该长任务线程上同步调用——**不要**在 UI 线程上 `OpenPrinter/WritePrinter`） |
| 异常隔离 | 循环体每轮 `try/catch(Exception)` 全捕获 → `ShellLog.Error` → 继续下一轮；**任何异常都不得上抛到 `AppDomain`/`Dispatcher`**（与 `v2-windows-service-wpf-shell.md` §3.2「后台单轮异常各自捕获，不得把宿主带下去」同一条铁律）。`TaskScheduler.UnobservedTaskException` 兜底 |
| 崩溃恢复 | 无本地状态：进程被杀/断电/蓝屏 → 在途 `Printing` 任务由 Master 的 sweep（每 15s）在租约到期后回收（`RetryCount+1 / Failed / LEASE_EXPIRED`），重启后的执行器在退避到期后重新领到 → 重打（§9 P3 / P4） |
| 停止语义（优雅退出） | 正在等 spooler 完成的一单：**取消等待、不发 E3**（不伪造失败码，避免白增 `RetryCount`）；该单由租约到期回收（若纸已出 → 重打一张，属 at-least-once 既定代价）。**不做**「退出前必须打完当前单」——那会让解锁退出/注销卡在缺纸的机器上 |
| 配置来源 | `PrintExecutorOptions = { ServerBaseUrl（`--server` 覆盖 profile）, TerminalId?, DeviceKey?, PollIdleMs=1500 }`；**不读任何本地打印机清单**（队列名来自 E1 的 `PrinterName`）；**不写任何本地文件**（不落队列、不落回执） |
| 日志 | `ShellLog`（线程安全、7 天滚动、`%LOCALAPPDATA%\Kds\App\logs\kds-shell-yyyyMMdd.log`）；每单稳态 2 行（claim + result/warn）；**禁止**打印 `PayloadBase64`、`DeviceKey`、队列完整路径 |

### 4.3 任务获取循环（状态机 + 节奏）

状态机（单线程顺序，无并发）：

```
Idle ──wait(1500ms)──► Claim(E1, max=1)
                           ├─ 200 + Jobs=[] ──► Idle
                           ├─ 200 + Jobs[1] ──► FetchPayload(E2) ──► Print(3) ──► Report(E3) ──► Claim(立刻，不等)
                           ├─ 403 EnablePrintDisabled ──► wait(10s) ──► Claim   （WARN 仅首次/状态切换时记 1 行）
                           ├─ 401 / 403 TerminalDisabled ──► wait(10s) ──► Claim（WARN，每条 10s 最多 1 行）
                           ├─ 404/5xx/网络异常 ──► 退避 1.5/3/5/10s（上限）──► Claim（成功后归 0）
```

| 参数 | 值 | 依据 |
|---|---|---|
| `max` | **1**（每轮只领 1 条） | D6；E1 每次 claim 即写 `LeaseUntil=now+120s` |
| 空闲轮询 | **1500 ms** | 与屏轮询下限一致；`PRINTER_NO_EXECUTOR`/`QUEUE_BACKLOG` 已由 master 侧判断，不靠执行器加压 |
| 领到后 | **立刻**再 E1（不在轮次间等待） | 连续出单不卡 1.5s；空队列自然回到 1500ms |
| 网络错误退避 | `1.5s → 3s → 5s → 10s`（上限），成功归零 | 与队列重试退避（5/15/45/120/300s）错开量级，避免与 Master 重启同频打 |
| `403 EnablePrintDisabled` | 10s 轮询 + WARN（状态切换时 1 行） | 关着打印的屏不该被 1.5s 一次 403 刷日志；开回后 ≤10s 恢复 |
| `401 DeviceKeyMismatch` / `403 TERMINAL_DISABLED` | 10s 轮询 + WARN | 属配置错误，需人工处理；不无限快轮 |
| HTTP 超时 | E1/E3：**10s**；E2：**30s** | E2 返回 base64（量级见 §9 P24，最大 ~300KB），放大等待 |
| `HttpClient` | 进程内单实例、`PreferNoDelay`、跟随 `--server`/profile 的 base 地址；请求头 `X-Kds-DeviceKey`（仅当 deviceKey 非空） | 不加 query `deviceKey`（避免出现在 URL 日志；`ScreenUrl.Redact` 也能兜，但头更干净） |
| 并发 | **1**（同终端串行） | 单终端 ≤2 台机；spooler 对同一队列本就串行；蓝牙吞吐低 |
| 禁止 | 不在 UI 线程调用；不在循环里 sleep 阻塞取消（用 `Task.Delay(delay, ct)`） | 停止语义 |

### 4.4 租约与单笔预算（回答「120s 够不够 / 要不要续租」）

**结论：不续租；把「租约」当硬上限，执行器自己先收手。**

```
t0   = E1 200 响应时刻（用 ServerNow 校准：本地单调时钟起点）
lease = LeaseUntil − ServerNow            // 服务端算好的剩余租约（120s 减去 E1 处理耗时）
预算 B = min(90s, max(15s, lease − 15s))  // 留 15s 回执余量；lease 本身由服务端保证 120s
预算从「E2 返回 200、准备写打印机」开始计（不含 E1/E2 网络耗时，最多再扣 5s）
```

| 阶段 | 预算内行为 | 预算耗尽行为 |
|---|---|---|
| E1 → E2 | 用 §4.3 超时（10s / 30s） | 按网络异常处理（重试/退避）；**不**发 E3（还没 claim 成功或还没送打印） |
| 写打印机（OpenPrinter/StartDoc/Write） | 单次调用不应阻塞（spooler 本地 RPC 毫秒级）；`WritePrinter` 按块循环 | 任一步失败 → 按 §4.6 映射立即 E3 Failed；**不重试打印本身**（重试交给队列的 `RetryCount`/退避，避免本机连打 5 遍把「缺纸」打成 5 张纸） |
| 等 spooler 完成（`GetJob` 轮询 250ms） | 看到 `JOB_STATUS_PRINTED` 或作业从队列消失 → **Success** | 预算耗尽 → 尽力 `SetJob(JOB_CONTROL_DELETE)` 取消 → E3 Failed `WRITE_TIMEOUT`（`ErrorMessage` 带最后观察到的状态位与耗时） |

- **为什么 120s 够**：Image 票 58mm 约 10–30 KB、80mm 约 30–100 KB；热敏 80mm 走纸 60–100 mm/s → 一张典型单 3–10s；蓝牙 SPP ~2–10 KB/s → 30 KB 约 3–15s；spooler 接收（`WritePrinter`）毫秒级。**90s 预算 ≈ 6× 余量**。
- **为什么长阻塞不续租**：缺纸/开盖/拔线时 spooler 作业会一直挂在队列里；若续租，任务 10 分钟不结束、纸也不会出来，管理端只看到一条 `Printing` 假装在打。快速按 `WRITE_TIMEOUT` 失败 → 退避重试 → 第 5 次 `DeadLetter` + 自检 `DEAD_LETTER`/`QUEUE_BACKLOG` 告警，运维才看得见。
- **时钟**：预算一律用**本地单调时钟**（`Stopwatch`）从 E1 的 `ServerNow/LeaseUntil` 差值起算；**不看终端墙上时钟**（终端时间可能漂 10 分钟）。
- **不用 `print` 分段续租**：任何「先回执一半」的协议都要新端点；E2 是一次性全量载荷。

### 4.5 本地送字节：Windows 打印队列 RAW（决策落地）

#### 4.5.1 装机前置（实施 / 验收口径，写进实施检查表）

| 连接 | Windows 侧前置 | `PrinterName` 填什么 |
|---|---|---|
| `Usb` | 装厂商热敏驱动（或 `Generic / Text Only` 通用透传驱动）→ 「打印机和扫描仪」出现队列；端口 = USB00x / USB 虚拟口 | 队列名（与「打印机和扫描仪」里完全一致） |
| `Bluetooth` | Windows 设置里配对蓝牙打印机（SPP / 蓝牙打印机）→ 装驱动成队列（或 Windows 自带蓝牙打印机发现） | 队列名 |
| 通用要求 | **Spooler 服务（`Spooler`）运行中**；登录用户对队列有打印权限（同机安装默认有）；队列名 ≤ 200 字符且与 `PrinterName` 一致（大小写不敏感） | — |

#### 4.5.2 Win32 调用契约（`WinSpoolPrinterQueue`，`DllImport("winspool.drv", SetLastError=true, CharSet=Unicode)`，**不引 NuGet**）

| 步骤 | Win32 | 参数 / 约定 | 失败 → 判定 |
|---|---|---|---|
| 1 | `OpenPrinter(printerName, out hPrinter, IntPtr.Zero)` | `printerName` = E1 的 `PrinterName`（**Trim 后**用；空 → 视为缺打印机名，直接按 `PRINTER_OFFLINE` 回执，不调 Win32） | `ERROR_INVALID_PRINTER_NAME(1801)` → `PRINTER_OFFLINE`；`ERROR_ACCESS_DENIED(5)` → `IO_ERROR`；`RPC_S_SERVER_UNAVAILABLE(1722)` / 服务未启动 → `IO_ERROR` |
| 2 | `StartDocPrinter(hPrinter, 1, ref DOC_INFO_1 { pDocName = "Kds:" + jobId.ToString("N"), pDatatype = "RAW", pOutputFile = null })` | `level=1`；**`pDatatype` 必须 `"RAW"`**（否则驱动会按 GDI/XPS 解释字节）；返回 `jobId`（>0） | 失败：同上映射（`ERROR_SPOOL_FILE_NOT_FOUND` 等 → `IO_ERROR`） |
| 3 | `StartPagePrinter(h)` → 循环 `WritePrinter(h, chunk, chunk.Length, out written)` → `EndPagePrinter(h)` | **按 `SuggestedChunkBytes` 分块**（Usb 1024 / Bluetooth 512），最后一块为余数；`written` 必须等于 `chunk.Length`，否则 `IO_ERROR` | 失败 → `IO_ERROR`；若 `WritePrinter` 调用本身卡住超过剩余预算 → `WRITE_TIMEOUT`（用 `Task.Run` + 超时取消；取消只让本机停止等待，spooler 侧作业由步骤 5 的取消兜底） |
| 4 | `EndDocPrinter(h)` | 结束文档（提交 spooler） | 失败 → `IO_ERROR` |
| 5 | **等完成**：每 **250 ms** 调 `GetJob(h, jobId, 1, buf, size, out needed)` 读 `JOB_INFO_1.Status`（以 `winspool.h` 的 `JOB_STATUS_*` 位为准） | 状态判定（**按优先级**）：① `JOB_STATUS_PAPEROUT` → `PAPER_OUT`；② `JOB_STATUS_OFFLINE` → `PRINTER_OFFLINE`；③ `JOB_STATUS_ERROR` / `JOB_STATUS_BLOCKED_DEVQ` / `JOB_STATUS_USER_INTERVENTION` → `IO_ERROR`；④ `JOB_STATUS_PRINTED` → **成功**；⑤ `GetJob` 返回「作业不存在」（作业已离开队列）且**此前未观察到任何错误位** → **成功**（Windows 打印完成后默认删除作业）；⑥ 此前观察到错误位后又消失 → 按错误位回报；⑦ 预算耗尽 → 走取消 + `WRITE_TIMEOUT` | 见左 |
| 6 | 取消：`SetJob(h, jobId, 0, IntPtr.Zero, JOB_CONTROL_DELETE)` | 仅预算耗尽时；**失败不阻断**（回执仍按 `WRITE_TIMEOUT`，并记 `ShellLog.Warn`） | — |
| 7 | `ClosePrinter(h)` | `finally` 保证释放 | — |

**两条必须写进实现卡的注意事项**：
- **不要用 `GetJob(level=2)` 手抠 `JOB_INFO_2` 结构体偏移**（字段多、含指针数组，C# `StructLayout` 手写下标容易错位）；用 **`JOB_INFO_1`**（`Status` 是第 7 个字段，布局简单）或 `EnumJobs(level=1)` 取本机作业列表按 `JobId` 匹配——两种都行，**以编译期能过、单测能构造的为准**。文档只约束「读哪个状态位、怎么映射」。
- `pDocName = "Kds:{JobUid:N}"` 是**现场排障约定**：卡在 spooler 里的作业能在「打印机队列」窗口一眼认出是哪条 `PrintJob`（与 `PrintJob.Uid` 对应）。

#### 4.5.3 为什么不是「直写端口」（B 方案否决要点，写细）

| 维度 | A：Windows 队列 RAW（选） | B：USB 虚拟 COM / 蓝牙 SPP COM 直写 |
|---|---|---|
| USB ESC/POS 打印机 | 厂商驱动或 `Generic / Text Only` → 队列；`RAW` 透传 | 多数型号枚举为 USB Printer Class，**没有 COM 口**；要 WinUSB/SetupAPI 写端点，机型相关 |
| 蓝牙 | 配对 → Windows 蓝牙打印队列；同一条 RAW 路径 | 配对 → 出站 SPP `COMx`；要新增「端口名」列（口名不稳定） |
| 状态反馈 | spooler `JOB_STATUS_*`（缺纸/离线/错误/完成） | 无（要自己发 ESC/POS `DLE EOT` 实时状态并解析，机型差异大） |
| 配置面 | **零新增**（`PrinterName` 复用） | 新增列（端口名）、UI 字段、DDL/迁移/文档计数 |
| 与现契约的关系 | E1 已经返回 `PrinterName`，执行器无需本地配置 | 执行器需要「PrinterId → 端口名」本地映射（第二份真相） |
| 失败模式 | spooler 异步（`WritePrinter` 返回 ≠ 出纸）→ 必须等完成（已设计） | 写失败直接报错，但「写成功」也不等于出纸；且端口被其它程序占用时不可预测 |

#### 4.5.4 `RenderMode` 两种产物的适配（**终端不关心**）

| 项 | `Image`（`RasterGsv0`） | `EscPos`（`EscPosStream`） |
|---|---|---|
| 字节来源 | Master `BitmapRenderer` → `GsV0Encoder`：多条 `GS v 0`（每带 ≤256 行）+ 末尾 `ESC d 4` | Master `EscPosRenderer`：`ESC @` / `GS !` / 文本（GB18030）等 |
| 大小量级 | 58mm：48 B/行；76mm：60 B/行；80mm：72 B/行 → 20–200 KB 常见 | 单语纯文本：数百 B–数 KB |
| 终端动作 | `WritePrinter` 原样写（分块） | 同样的 `WritePrinter`（分块） |
| 禁止 | 不改字节、不重编码、不裁行、不加 `ESC @`/换页、不做任何“修复” | 同左（尤其**禁止把 GB18030 转 UTF-8**、禁止替打印机补 `ESC t`） |
| 失败差异 | 无（都是字节）；`TotalBytes` 更大 → E2 超时给 30s | 打印机无中文内置字库时乱码 → 属配置错（自检 `ENCODING_MISMATCH`）；验收必须打中文样张 |
| 分块 | 用 E1/E2 的 `SuggestedChunkBytes` | 同左 |

### 4.6 失败场景 → `ErrorCode` → 谁告警

> 任务级 `PrintJob.ErrorCode`（E3 白名单，**不新增**）：`PRINTER_OFFLINE / PAPER_OUT / COVER_OPEN / BUSY / WRITE_TIMEOUT / IO_ERROR / UNKNOWN`；系统内部（Master 写）：`LEASE_EXPIRED / QUEUE_CLEARED / SOURCE_REVOKED / PRINTER_UNAVAILABLE`。`ErrorMessage` ≤ 500 字符（服务端截断），**写清 Windows 侧原因**（如 `OpenPrinter(ERROR_INVALID_PRINTER_NAME): 队列不存在 XP-80C`）。

| 场景 | 终端判定 | `ErrorCode` | 之后谁告警 / 怎么恢复 |
|---|---|---|---|
| 打印机队列名不存在（写错名 / 驱动被卸 / 换机未改名） | `OpenPrinter` = `ERROR_INVALID_PRINTER_NAME(1801)` | `PRINTER_OFFLINE` | 重试 5 次 → `DeadLetter` → 自检 `DEAD_LETTER`(中) + `QUEUE_BACKLOG`(中) 若积压；管理端测试页（A3 + 轮询 A10）立刻可见；修正 `PrinterName` 后**补打**（A11/E4） |
| 打印中被拔线 / 断电 / 蓝牙断连（作业在 spooler 中挂住） | `JOB_STATUS_OFFLINE` → `PRINTER_OFFLINE`；或预算耗尽 → 取消 → `WRITE_TIMEOUT` | `PRINTER_OFFLINE` / `WRITE_TIMEOUT` | 同上重试链；蓝牙重连由 Windows 负责；`ShellLog.Warn` 记最后状态位 |
| 缺纸 | `JOB_STATUS_PAPEROUT` | `PAPER_OUT` | 同上；装纸后**补打**（原任务已 `Failed` 可补打；`Pending` 重复试会自愈） |
| 开盖 / 卡纸 | `JOB_STATUS_USER_INTERVENTION` / `JOB_STATUS_ERROR` / `JOB_STATUS_BLOCKED_DEVQ` | `IO_ERROR`（**`COVER_OPEN` 不主动产出**） | 同上；`ErrorMessage` 写清「用户干预/错误状态位」 |
| Spooler 服务停止 / 无权限 | `OpenPrinter` / `StartDocPrinter` 失败（`RPC_S_SERVER_UNAVAILABLE` / `ERROR_ACCESS_DENIED`） | `IO_ERROR` | 同上；现场：`Restart-Service Spooler` |
| `WritePrinter` 卡住（端口阻塞） | 调用超预算 | `WRITE_TIMEOUT` | 取消作业（尽力）+ 回执；重试链 |
| 打印成功但 E3 回执失败（断网 / Master 重启） | E3 重试 1s/2s/4s 仍失败 | （不发） | **已出纸未回执** → 租约到期 `LEASE_EXPIRED` → 重打（**可能重出一张**）；`RetryCount` 增；见 §9 P4 |
| 已 claim 后客户端崩溃 / 断电 / 被杀 | 无（进程没了） | `LEASE_EXPIRED`（Master sweep 写） | sweep ≤15s 内回收（120s 到期后）→ `Failed` → 退避 → `Pending` → 重启后的执行器重打；第 5 次 `DeadLetter` |
| E1 403 `EnablePrintDisabled` | 服务端拒绝 | —（无任务） | `ShellLog.Warn` 1 行 + 10s 降频；自检 `PRINTER_NO_EXECUTOR`（C5 含 `EnablePrint`）；管理端「终端配置 → 允许本地打印」开回 |
| E2 5xx（渲染异常） | 渲染失败 | `UNKNOWN`（`ErrorMessage` = `E2 render failed: HTTP 5xx`） | 重试 5 次 → `DeadLetter`；自检 `TEMPLATE_RENDER_FAIL`(高) / `TEMPLATE_NODE_UNSUPPORTED` 已能定位（自检独立用默认样例实跑） |
| E2 409 `LeaseExpired` / `NotClaimedByTerminal` | 已不归本终端 | **不发 E3**（状态已变，发了也 409） | 丢弃该单，回 E1；任务由队列自己推进 |
| E1 网络失败 / 超时 | — | — | 退避至 10s；任务留在 Master；恢复后继续；无告警（自检另有 `PRINTER_NO_EXECUTOR` 在终端离线 > SignalR 断开时告警） |
| 打印机被改名 / 换机（同 PrinterId） | 旧名 → `PRINTER_OFFLINE`；新名未改配置 | `PRINTER_OFFLINE` | 改 `PrinterName` 后新单正常；`Pending` 旧单下次重试即走新队列 |
| 队列名对但打印机型号/纸张不符 | spooler 成功、纸面错 | `Success`（终端无法判断） | 验收与培训问题；A8 预览 + 测试页样张兜底；不设自检项 |

**「最终谁告警」总则**：终端侧只写 `ShellLog` + E3 回执；**Master 侧**按既有规则写 `PrintJob` 状态/错误码，并由自检（`DEAD_LETTER` / `QUEUE_BACKLOG` / `PRINTER_NO_EXECUTOR` / `EXECUTOR_WITHOUT_PRINTER`）与管理端 B-12 的「任务记录」「自检」两个 Tab 呈现。**不新增告警通道**（不弹窗、不加系统托盘、不加 Master 新端点）。

### 4.7 `EnablePrint` 门禁 与 `PrintPriority` / 去重（逐条回答卡面两问）

**问一：终端没开 `EnablePrint` 时 E1 是否拒绝？**
- **是**：`PrintTerminalService.ClaimJobsAsync` 在鉴权通过后第一件事就是 `if (!terminal.EnablePrint) → 403 TERMINAL_NOT_ALLOWED Reason=EnablePrintDisabled`（**已实现，不改**）。
- **E2/E3/E4 不校验 `EnablePrint`**（现状，保留，理由 D10）：中途关开关不影响在途已 claim 的单，避免「纸已出但回执被拒」。
- **E4 只校验 `EnableReprint`**；`EnableReprint=true` + `EnablePrint=false` 合法（可补打别人执行的任务，或被当作补打入口；不强制联动，UI 给提示即可）。
- **数据面**：`EnablePrint=false` 的终端即使被配成本地机的执行终端，任务也**只会滞留 `Pending`**（不会有人来领）；**自检 `PRINTER_NO_EXECUTOR`（C5）会把这种情况报成高**，管理端一眼看到「终端未开打印」。
- **执行器**：永远轮询 E1；收到 403 降频 10s（不退出——管理员可能马上开回来）。

**问二：`PrintPriority` 同档口多终端的选择是否已由现有 claim 规则覆盖？**
- **不是 claim 规则覆盖的，而是「任务生成时」由 `PrintJobFactory.ResolvePrinter` 覆盖**（`src/Kds.Printing/Queue/PrintJobFactory.cs`）：
  ```
  ResolvePrinter(rows, rule):
    1. rule.PrinterId 非空且对应打印机存在且未删 → 用它（绑定优先，忽略其它）
    2. 否则：同 OwnerStationId、IsEnabled、!IsDeleted 的打印机集合
       a. 有 ExecutorTerminalId IS NULL（MasterDirect）→ 取 Uid 升序第一个   ← Master 优先
       b. 否则取 ExecutorTerminalId 非空（TerminalDirect）中：
          执行终端 PrintPriority 最高 → 终端 Uid 升序 → 打印机 Uid 升序
    3. 都没有 → 不生成 PrintJob（C10：自检 RULE_WITHOUT_PRINTER 高）
  ```
- **claim 侧只管「谁有这个权限领」**：E1 只领 `ExecutorTerminalId = 自己` 的任务 → 一台终端只会领到在生成时就分给它的单；**同一任务永不被第二台终端领到**（原子 `UPDATE` + `ExecutorTerminalId` 固定）。
- **`PrintPriority` 的语义写死**：**仅在「规则未绑定打印机」的自动选择时生效**，数值大优先；**它不改变队列顺序**（队列顺序 = `Priority DESC, CreatedAt ASC, Uid ASC`，其中 `Priority` 由 `Trigger` 决定）；平手按 `Guid` 升序（**确定性**，不随机）。
- **离线不参与选择**（C6）：生成时选定后不漂移；要换机 = 改规则绑定 / 停用原打印机 / 补打。

### 4.8 DeviceKey（本卡不动现状）

- 服务端：`AuthenticateAsync` 只在 `terminal.DeviceKey` 非空时校验 `X-Kds-DeviceKey`（或 query `deviceKey`）；不匹配/缺失 → `401 UNAUTHORIZED Reason=DeviceKeyMismatch`；**当前 `DeviceKey` 恒 NULL（无写入路径）→ 放行**。
- 执行器：`DeviceKeyProtection.TryUnprotect(profile.DeviceKeyProtected)` 得明文（失败按空 + `ShellLog.Warn`）；**非空**才加 `X-Kds-DeviceKey` 头；为空不加头（**不**放 query 串，避免进 URL 日志）。
- 收到 `401 DeviceKeyMismatch`：视为配置错误 → 10s 降频 + WARN（不无限快轮）。
- **本方案不新增 DeviceKey 管理入口、不改 `TerminalConfig.DeviceKey` 语义、不把 DeviceKey 写入作为本地打印的前置**；DeviceKey 的生成/下发/轮换留后续卡（`KDS-12 §16.8` 已说明）。

### 4.9 工程落点（供 PM 拆实现卡；coder 可改命名，职责不得合并）

| 文件（新增） | 职责 | 依赖 |
|---|---|---|
| `src/Kds.App/Printing/PrintExecutorOptions.cs` | `{ ServerBaseUrl, TerminalId?, DeviceKey?, PollIdleMs }` + 纯函数 `FromProfile(profile, server, terminal)`（**可单测**，不碰 WPF） | `Kds.App.Core`（ScreenProfile / ProfileRules） |
| `src/Kds.App/Printing/PrintApiContracts.cs` | E1/E2/E3 的本地 DTO（只含执行器用到的字段；`JsonPropertyName` 不写、用 `PropertyNameCaseInsensitive`；枚举一律 `string`）；**不得引用 `Kds.Api.Contracts`** | `System.Text.Json` |
| `src/Kds.App/Printing/PrintApiClient.cs` | `ClaimAsync(terminalId, max=1, ct)` / `GetPayloadAsync(jobId, terminalId, ct)` / `SubmitResultAsync(jobId, request, ct)`；错误封装（`PrintApiOutcome`：200 载荷 / HTTP 状态 + `ErrorCode` + `Reason` / 网络异常）；`HttpClient` 注入（测试可替 `HttpMessageHandler`） | `System.Net.Http` |
| `src/Kds.App/Printing/PrintErrorMapper.cs` | 纯函数：Win32 错误码 → `ErrorCode`；`JobStatus` 位（抽象成枚举）→ `ErrorCode`/成功；**单测全覆盖** | 无 |
| `src/Kds.App/Printing/IPrinterQueueTransport.cs` | 端口抽象（见下） | 无 |
| `src/Kds.App/Printing/WinSpoolPrinterQueue.cs` | `winspool.drv` P/Invoke 实现（`OpenPrinter / StartDocPrinter / StartPagePrinter / WritePrinter / EndPagePrinter / EndDocPrinter / GetJob(JOB_INFO_1) / SetJob / ClosePrinter`）；只在 Windows 上编、无 NuGet | `System.Runtime.InteropServices` |
| `src/Kds.App/Printing/PrintExecutorLoop.cs` | 状态机 + 节奏 + 退避 + 预算（`LeaseBudget` 纯函数）+ 主循环 `RunAsync(ct)`；每轮异常捕获；日志 | 上面全部 |
| `src/Kds.App/App.xaml.cs`（改） | `RunScreen` 里创建执行器（`terminalId` 非空才建）；`OnExit`/窗口 `Closed` 取消；`_printExecCts` 字段 | 现有 |
| `tests/Kds.App.Tests/`（新增） | §8.2 的 15 条单测（`PrintExecutorLoopTests` / `PrintErrorMapperTests` / `PrintLeaseBudgetTests` / `PrintApiContractsTests` / `WinSpoolChunkingTests`（纯逻辑：分块序列）） | xUnit（现无？→ 现有 `Kds.App.Tests` 已用 xUnit） |

`IPrinterQueueTransport` 契约（**端口抽象**，生产 = `WinSpoolPrinterQueue`，测试 = `FakePrinterQueue`）：

```csharp
public enum PrintJobOutcome { Success, PrinterOffline, PaperOut, CoverOpen, Busy, WriteTimeout, IoError, Unknown }

public sealed record PrintSubmitRequest(string QueueName, string DocumentName, byte[] Payload, int ChunkBytes, TimeSpan Budget);

public interface IPrinterQueueTransport
{
    /// <summary>提交并等待完成（内部完成分块写 + 等 spooler 作业结束 + 超时取消）。不抛异常：失败一律 return outcome + detail。</summary>
    Task<PrintTransportResult> PrintAsync(PrintSubmitRequest request, CancellationToken ct);
}

public sealed record PrintTransportResult(PrintJobOutcome Outcome, string? Detail, TimeSpan Elapsed);
```

> 语义约定：`PrintAsync` **不抛异常**（异常在实现内部捕获并映射为 `IoError`/`Unknown` + `Detail`）；`ct` 被取消（应用退出）时抛 `OperationCanceledException` 或返回 `WriteTimeout`——由 `PrintExecutorLoop` 判断：**退出取消 → 不发 E3**（§4.2 停止语义），**预算超时 → 发 E3 `WRITE_TIMEOUT`**（两种取消用不同 `CancellationTokenSource` 区分）。

### 4.10 日志与可观测性（写死格式，便于现场 grep）

| 时机 | 级别 | 行格式（示例） |
|---|---|---|
| 启动 / 不启动 | INFO | `打印执行器启动 terminal={tid} server={url} poll=1500ms` / `未绑定终端（profile.TerminalId 为空），打印执行器不启动` |
| claim 到任务 | INFO | `打印认领 job={jobId:N} printer="{QueueName}" mode={RenderMode} bytes={TotalBytes} lease={LeaseUntil:o}` |
| 出纸成功 | INFO | `打印完成 job={jobId:N} elapsed={ms}ms` |
| 失败 | WARN | `打印失败 job={jobId:N} code={ErrorCode} detail="{Detail}" elapsed={ms}ms` |
| 回执失败重试 / 放弃 | WARN / ERROR | `打印回执失败 job={jobId:N} attempt={n} http={status}` / `打印回执放弃 job={jobId:N}（等待租约回收）` |
| 403 / 401 | WARN（状态切换 1 行） | `打印执行器被拒：EnablePrintDisabled（降频 10s）` |
| 循环异常 | ERROR | `打印执行器异常：{ExceptionType}: {Message}` |

**禁止记录**：`PayloadBase64` / 载荷字节、`DeviceKey`、profile 全文。`Detail` 只放 Win32 错误名/状态位名（< 200 字符）。日志走 `ShellLog`，**不新开日志文件**（§7 的 KDS-10 变更注明终端侧日志在壳日志内）。

---

## 5. 接口契约（可直接贴进实现卡）

### 5.1 E1–E4 使用口径（**契约零改动**，只列执行器怎么用）

**E1 `GET /api/Print/Jobs?terminalId={tid}&max=1`**（头 `X-Kds-DeviceKey` 可选）

```json
{ "ErrorCode": "OK", "ServerNow": "2026-12-29T18:00:00+08:00",
  "Jobs": [ { "JobId": "…", "PrinterId": "…", "PrinterName": "XP-80C", "PaperWidth": "Mm80",
              "RenderMode": "Image", "RenderModeSource": "Printer", "ContentType": "RasterGsv0",
              "TotalBytes": 18432, "SuggestedChunkBytes": 1024,
              "LeaseUntil": "2026-12-29T18:02:00+08:00", "PrintIndex": 1,
              "PayloadPath": "/api/Print/Jobs/{jobId}/Payload" } ] }
```

| 响应 | 执行器行为 |
|---|---|
| 200 空 `Jobs` | 等 1500ms 再 E1 |
| 200 1 条 | `PrinterName` → 队列名（**唯一来源**，D5）；`SuggestedChunkBytes` → 分块；`LeaseUntil − ServerNow` → 预算（§4.4）；`PayloadPath` 忽略（E2 地址由 `JobId + terminalId` 拼，不信任响应里的相对路径） |
| 400 `VALIDATION_FAILED Reason=TerminalIdRequired` | 不应发生（执行器保证 terminalId 非空）→ 按 401 降频 10s |
| 401 `UNAUTHORIZED`（`TerminalNotFound` / `DeviceKeyMismatch`） | 降频 10s + WARN |
| 403 `TERMINAL_NOT_ALLOWED Reason=EnablePrintDisabled` | 降频 10s + WARN（状态切换 1 行） |
| 403 `TERMINAL_DISABLED` | 降频 10s + WARN |
| 5xx / 网络异常 / 超时(10s) | 退避 1.5→3→5→10s |

**E2 `GET /api/Print/Jobs/{jobId}/Payload?terminalId={tid}`**

```json
{ "ErrorCode": "OK", "JobId": "…", "RenderMode": "Image", "ContentType": "RasterGsv0",
  "WidthDots": 576, "TotalRows": 256, "TotalBytes": 18432, "SuggestedChunkBytes": 1024,
  "PayloadBase64": "…", "Warnings": [] }
```

| 响应 | 执行器行为 |
|---|---|
| 200 | `Convert.FromBase64String(PayloadBase64)` → `byte[]`；**校验 `bytes.Length == TotalBytes`**（不等 → `IO_ERROR`，不送打印？→ **按 `UNKNOWN` 回执**，属服务端渲染/传输异常）→ 送打印（§4.5） |
| 404 `PRINT_JOB_NOT_FOUND` | 不送打印、**不发 E3**、`ShellLog.Warn`、回 E1 |
| 409 `PRINT_JOB_STATE_INVALID`（`NotClaimedByTerminal` / `LeaseExpired`） | 不送打印、**不发 E3**、`ShellLog.Warn`、回 E1 |
| 5xx / 网络异常 | 不送打印；**发 E3 `Failed / UNKNOWN`**（`ErrorMessage="E2 render failed: HTTP {status}"` 或 `"E2 fetch failed: {ex.Message}"`）；网络异常建议重试 E2 一次（1s 后）再定性——**仅 1 次**，避免占满预算 |

**E3 `POST /api/Print/Jobs/{jobId}/Result`**（头 `X-Kds-DeviceKey` 可选）

```json
{ "TerminalId": "…", "Success": true, "ErrorCode": null, "ErrorMessage": null, "ElapsedMs": 850 }
```
- 失败：`{ "TerminalId": "…", "Success": false, "ErrorCode": "PAPER_OUT", "ErrorMessage": "JOB_STATUS_PAPEROUT; waited 12000ms", "ElapsedMs": 12000 }`；`ErrorCode` 必须 ∈ §4.6 映射（白名单）。
- `ElapsedMs`：从 `E2` 返回到打印机给出的完成/失败时刻（不含 E1/E2 网络耗时），`int`，非负。
- 响应：200 `{ Status: Success }` 或 `{ Status: Failed/DeadLetter, RetryCount, NextRetryAt }` → 记 INFO/结束；409 `StatusNotPrintable`（租约已被回收）→ WARN，丢弃；网络异常 → 1s/2s/4s 重试 ≤3 次，仍失败 → ERROR「等待租约回收」。
- **E4 屏端补打**：页面已有入口时照旧（`app.html` 调 E4，与执行器无关）；执行器**不调用 E4**。

### 5.2 新增端点：`PUT /api/Admin/terminals/{uid}/Print`（窄写，**只增不改**）

> 与 `PUT /api/Admin/terminals/{uid}/WindowControls`、`PUT /api/Admin/terminals/{uid}/Voice` 同一套口径（`AdminCommandEndpoints.cs` 注册，`AdminCommandService` 实现）。

- **路由**：`PUT /api/Admin/terminals/{uid:guid}/Print`
- **鉴权**：管理端会话 + `X-Kds-Request: 1`（CSRF，现有中间件）+ 权限点 `CONFIG_EDIT`（`.RequireAdminPermission(AdminPermission.ConfigEdit)`）。未登录 `401 AUTH_REQUIRED`；缺权限 `403 FORBIDDEN Reason=MissingPermission:CONFIG_EDIT`；缺 CSRF 头 `403 FORBIDDEN Reason=MissingCsrfHeader`。
- **请求体**（`AdminTerminalPrintRequest`）：
```json
{ "EnablePrint": true, "EnableReprint": false, "PrintPriority": 10 }
```
| 字段 | 类型 | 必填 | 约束 | 缺省/缺失 |
|---|---|:--:|---|---|
| `EnablePrint` | bool? | **是** | — | 缺失/null → `400 VALIDATION_FAILED Reason=EnablePrintRequired` |
| `EnableReprint` | bool? | 否 | — | 缺失/null = 保持原值 |
| `PrintPriority` | int? | 否 | `0..100` | 缺失/null = 保持原值；越界 → `400 VALIDATION_FAILED Reason=PrintPriorityOutOfRange` |
- **校验顺序**（写死，便于测试）：① `EnablePrint` 为空 → `EnablePrintRequired`；② `PrintPriority` 越界 → `PrintPriorityOutOfRange`；③ 终端不存在/已软删 → `400 VALIDATION_FAILED Reason=TerminalNotFound:{uid}`（与 `Voice` 一致：不是 404）。
- **语义**：
  1. 取 `TerminalConfig`（`Uid=uid && !IsDeleted`）；不存在 → 上条错误。
  2. `newReprint = request.EnableReprint ?? entity.EnableReprint`；`newPriority = request.PrintPriority ?? entity.PrintPriority`。
  3. **同值幂等**：`entity.EnablePrint == EnablePrint && entity.EnableReprint == newReprint && entity.PrintPriority == newPriority` → **不写库、不递增 `ConfigVersion`、不重载投影、不推送**，直接返回 200 + 当前 DTO。
  4. 变化：写 3 列 + `UpdatedAt = TruncateToSeconds(now)` + `UpdatedBy = OperatorName` + `ConfigVersion += 1` → `SaveChanges`（失败 → `400 VALIDATION_FAILED Reason=ConstraintViolation:TerminalUid={uid}`）→ `ReloadProjectionAsync` → `PushConfigChangedAsync(uid)`（**只推该终端组**）。
  5. **不写 `OperationLog`**（与 `WindowControls`/`CardRows`/`Voice` 一致，窄写不审计）。
  6. **交叉校验**：无（`EnableReprint=true` 而 `EnablePrint=false` 合法——E4 不检查 `EnablePrint`，D10）。`PrintPriority` 仅在自动选打印机时生效（§4.7），不限制「未开打印的终端填了优先级」。
- **响应**：`200 { "ErrorCode": "OK", "Item": AdminTerminalDto }`（Item 含新 `EnablePrint / EnableReprint / PrintPriority / ConfigVersion`，其余字段同 `GET /api/Admin/terminals` 单条）。
- **幂等**：重复 PUT 同值 → 200，`ConfigVersion` 不变，无推送。
- **错误一览**：`401 AUTH_REQUIRED` / `403 FORBIDDEN`（`MissingPermission:CONFIG_EDIT` / `MissingCsrfHeader`）/ `400 VALIDATION_FAILED`（`EnablePrintRequired` / `PrintPriorityOutOfRange` / `TerminalNotFound:{uid}` / `ConstraintViolation:TerminalUid={uid}`）/ `500 INTERNAL_ERROR`。**不新增 HTTP 错误码。**

### 5.3 `AdminTerminalDto` 尾部 +3 字段（additive）

```csharp
// src/Kds.Api/Contracts/AdminContracts.cs —— AdminTerminalDto 记录尾部追加（带默认值，老构造调用不破）
bool EnablePrint = false,
bool EnableReprint = false,
int PrintPriority = 0
```
- `AdminQueryService.GetTerminals` 映射这 3 列；窄写端点返回的 `Item` 同构。
- `AdminTerminalRequest`（整块 `POST/PUT /api/Admin/terminals`）**不加**这 3 个字段（D11；整块覆盖不触碰打印三列，新建默认 `false/false/0` 现状不变）。
- `GET /api/Terminal/{terminalId}/Config`（终端拉配置）**不加**（执行器只认 E1 403，页面不消费这三列；少一个契约变更面）。
- `ConfigChanged` 载荷**不要求**新增字段（页面不消费；执行器不订阅 Hub）。

### 5.4 数据 / 计数净额（写死，给 PM 文档卡与门禁对账）

| 项 | 变化 | 现值 → 新值 |
|---|---|---|
| 表 | 0 | **29 不变** |
| 列 | 0 | `PrinterConfig` **21**、`PrintRule` 14、`PrintTemplate` 19、`PrintJob` 31、`TerminalConfig` 不变（`EnablePrint / EnableReprint / PrintPriority` 列**早已存在**，只是没有写入路径） |
| 索引 | 0 | **75 不变** |
| DDL / EF 迁移 | 0 | **不改两份 DDL、不加迁移**（本方案纯应用层） |
| REST 端点 | **+1**（`PUT /api/Admin/terminals/{uid}/Print`） | `KDS-08 §10.8` 行数 43 → **44**；REST **106 → 107 端点 / 116 → 117 方法**（**以落地时 §10.8 现状累加**：若语音卡的 2 条窄写端点先落，先在 43 上加 2 再 +1） |
| E1–E4 / A1–A12 端点 | 0 | 契约不变（`AdminTerminalDto` 尾部 +3 字段属响应增字段，只增不改） |
| HTTP 错误码 | 0 | 复用 `VALIDATION_FAILED`（**新增 Reason 3 个**：`EnablePrintRequired` / `PrintPriorityOutOfRange` / `FallbackConnectionTypeMismatch`；`TerminalNotFound:{uid}` 为既有）+ `FORBIDDEN` + `AUTH_REQUIRED` |
| 任务级 `PrintJob.ErrorCode` | 0 | 白名单 7 个不变 |
| 自检项 | **+1** | **13 → 14**（`EXECUTOR_WITHOUT_PRINTER`(低)）；`PRINTER_NO_EXECUTOR` 判据补 `EnablePrint` |
| 语言包 key | 增量（由 UI 卡落地核账） | 建议清单见 §6.6（`adm.print.*` 既有批次之上追加，三语同步） |
| Hub 方法 | 0 | 11（语音卡 +1 后按现状）不变 |

### 5.5 A2 打印机保存校验（现状 + **1 条新增**：`FallbackConnectionTypeMismatch`，D15；其余不改，只补本地机文案与 UI 侧拦截口径）

| 规则 | Reason（已实现） | 本地机 UI 怎么配合 |
|---|---|---|
| `PrinterName` 空 / 超 200 | `PrinterNameRequired` | `Usb/Bluetooth` 标签改「Windows 打印队列名」，提示「与『打印机和扫描仪』中的队列名完全一致（大小写不敏感）」 |
| `ConnectionType` ∉ 3 值 | `ConnectionTypeInvalid` | 单选 3 值，缺省 `Network` |
| `Network`：`PrinterHost` 空 / 非法（≤64） | `PrinterHostRequired` / `PrinterHostInvalid` | 仅 `Network` 显 IP + 端口 |
| `Network`：`ExecutorTerminalId` 非空 | `ExecutorTerminalMustBeNull` | 切到 `Network` 时把执行终端置空并置灰 |
| `Usb/Bluetooth`：`ExecutorTerminalId` 空 | `ExecutorTerminalRequired` | 切到 `Usb/Bluetooth` 时必选执行终端 |
| `Usb/Bluetooth`：终端不存在/停用 | `TerminalNotFound:{uid}` | 下拉只列启用终端；已停用终端显示为「已停用（需重选）」 |
| `PrinterPort` 越界 | `PrinterPortInvalid`（缺省 9100） | 仅 `Network` |
| `PaperWidth` ∉ 三值 | `PaperWidthInvalid` | 下拉 58/76/80，缺省 `Mm58` |
| `RenderMode` ∉ 两值 | `RenderModeInvalid` | 下拉 Image（默认）/ EscPos + 提示「EscPos 需模板 = 单语 + `Builtin` 字体 + zh-CN + 无图形，否则任务生成时被强制 Image」 |
| `Encoding` 传且 ≠ GB18030 | `EncodingNotSupported` | 只读显示 `GB18030` |
| `FallbackPrinterId` 自身 / 不存在 / 成环 | `FallbackPrinterInvalid` / `PrinterNotFound:{uid}` / `FallbackCycle` | 下拉排除自身；后端成环校验兜底 |
| **`FallbackPrinterId` 目标 `ConnectionType` ≠ 本机 `ConnectionType`**（D15，**本方案新增校验**） | `FallbackConnectionTypeMismatch`（**新增 Reason，不新增错误码**） | 备打下拉按 `ConnectionType` 过滤（本地机只列本地机、网络机只列网络机）；提示「V1 备打需与主打印机同连接类型」 |
| `OwnerStationId` 不存在 | `StationNotFound:{uid}` | 下拉列档口 |

> **注意（本地机 `ExecutorTerminalId` 的下拉数据源）**：`GET /api/Admin/terminals` 现返回 `IsOnline`（SignalR）与（本方案加上）`EnablePrint / EnableReprint / PrintPriority`。UI 在下拉里对「`EnablePrint=false`」的终端显示 ⚠ 标记（仍允许选，保存后由自检 `PRINTER_NO_EXECUTOR` 提示），对「离线」显示离线标记（允许选）。

### 5.6 SQL / 队列不变性（**零新增 SQL**）

| 不变性 | 由谁保证（已实现） |
|---|---|
| 同一 `PrintJob` 只被一个执行者领走 | `UPDATE PrintJob SET Status='Printing' … WHERE Uid=@uid AND Status='Pending'`（affected==1） |
| 同打印机同时只 1 条 `Printing` | `Claim` 的 `NOT EXISTS (SELECT 1 FROM PrintJob b WHERE b.Status='Printing' AND b.PrinterId IN @busyPrinters)` |
| 终端只领自己的单 | `SelectCandidatesForTerminal`：`j.ExecutorTerminalId = @terminalId` |
| `Printing` 超时必被回收 | `RecoverExpiredLeases`（sweep 每 15s）：`LeaseUntil < now` → `RetryCount+1`、`Failed/DeadLetter`、`LEASE_EXPIRED` |
| 失败重试退避 | `PromoteRetryableFailed`：`Failed && RetryCount<5 && UpdatedAt + Backoff(RetryCount) <= now` → `Pending` |
| 清空队列不改在途 | `QueueClearedAt` 只在 claim 时判 `CreatedAt < T` 的 `Pending` 就地 `Cancelled`；`Printing` 不动（E3 照常回执） |
| 备打切换 | `SwitchToFallback`（失败持续 ≥60s 且 `FallbackPrinterId` 启用未删）；本地机同样适用（V1 备打限同 `ConnectionType`，D15：本地↔本地 / 网络↔网络） |

---

## 6. 管理端配置 UI 契约（只出契约，实现另开卡）

> 落点：`docs/Prd/KDS-UI清单与原型说明.md §4.8 B-12 打印配置`（5 个 Tab 结构不变：打印机 / 打印规则 / 模板 / 任务记录 / 自检）+ **终端配置页**（现 `B-04`/终端管理，加「打印」分区）+ 自检 Tab 增项。

### 6.1 打印机 Tab（A1–A4）—— 本地机字段与默认值

| 字段（表单） | `Network` | `Usb` | `Bluetooth` | 默认 | 说明 / 校验（前端预检 + 后端兜底 Reason） |
|---|---|:--:|:--:|---|---|
| 名称 / 队列名 | 显示名（必填 ≤200） | **Windows 打印队列名**（必填 ≤200） | 同 `Usb` | 空 | 标签随 `ConnectionType` 变：`Network` →「打印机名称」；`Usb/Bluetooth` →「Windows 打印队列名」+ 灰字提示「与『打印机和扫描仪』里的队列名一致；测试页可验证」。校验 `PrinterNameRequired` |
| 型号 | 可选 ≤100 | 可选 ≤100 | 可选 ≤100 | 空 | `ModelTooLong` |
| 连接方式 | ● `Network` | ○ `Usb` | ○ `Bluetooth` | `Network` | `ConnectionTypeInvalid`；切换时**清空**另一组的字段（IP/端口 ↔ 执行终端），避免提交脏字段触发 `ExecutorTerminalMustBeNull` |
| IP / 端口 | 必填 / 1–65535 | 隐藏 | 隐藏 | 端口 9100 | `PrinterHostRequired` / `PrinterHostInvalid` / `PrinterPortInvalid` |
| **执行终端**（`ExecutorTerminalId`） | **置灰 + 提示「网络机由 Master 执行」** | **必填下拉** | **必填下拉** | 空 | `ExecutorTerminalRequired` / `TerminalNotFound`。下拉项来自 `GET /api/Admin/terminals`：显示 `TerminalName（TerminalCode）` + 在线 🟢/🔴 + 若 `EnablePrint=false` 加 ⚠「未开打印」；排序 `PrintPriority DESC → TerminalCode ASC`；提示「同一档口多台本地机时，规则未绑定打印机的自动选择按此优先级」 |
| 归属档口 | 可选下拉 | 可选 | 可选 | 空 | `StationNotFound` |
| 纸张宽度 | 58 / 76 / 80 mm | 同 | 同 | `Mm58` | `PaperWidthInvalid` |
| 编码 | 只读 `GB18030` | 同 | 同 | `GB18030` | 不提交 / 提交同值；`EncodingNotSupported` |
| 渲染模式 | `Image`（默认）/ `EscPos` | 同 | 同 | `Image` | `RenderModeInvalid`；提示语同 §5.5 |
| 备打打印机 | 可选下拉（排除自身） | 同 | 同 | 空 | `FallbackPrinterInvalid` / `FallbackCycle`；**V1 限同 `ConnectionType`**（D15，跨类型 → `FallbackConnectionTypeMismatch`）；提示「主打印机持续失败 ≥60s 自动切备打」 |
| 启用 | 开关 | 同 | 同 | `true` | — |
| 清空队列 | 行操作 | 行操作 | 行操作 | — | A4；二次确认「只记时间点、不删记录，在途任务不受影响」；返回 `AffectedPendingCount` |
| 在线状态（列表列） | `IsOnline`（TCP 探测 60s 内） | `IsOnline`（= 执行终端在线，SignalR） | 同 | — | 列头提示：本地机的「在线」只表示**执行终端在线**，不代表 Windows 队列存在；端到端验证用【测试页】 |
| 待打数 | `PendingCount` | 同 | 同 | — | — |

### 6.2 终端配置页：打印分区（`PUT /api/Admin/terminals/{uid}/Print`）

| 字段 | 控件 | 默认 | 说明 |
|---|---|---|---|
| 允许本地打印 `EnablePrint` | 开关 | `false` | 提示「仅 `Kds.App` 作业屏壳（WPF+WebView2）能执行本地 USB/蓝牙打印；纯浏览器终端请保持关闭」。保存调 §5.2 窄写端点（只发这 3 个字段） |
| 允许本屏补打 `EnableReprint` | 开关 | `false` | 提示「开启后该屏显示补打入口（E4）；综合屏默认关」 |
| 打印优先级 `PrintPriority` | 数字 0–100 | `0` | 提示「同档口多台本地机、且规则未绑定打印机时，数值大者优先；相同按终端编码升序」。`PrintPriorityOutOfRange` |
| （只读）在线状态 | 文本 | — | `IsOnline`（SignalR）；离线时提示「离线时任务会滞留 Pending，恢复后自动补打」 |
| （只读）已绑本地打印机 | 列表/链接 | — | 列出 `Usb/Bluetooth` 且 `ExecutorTerminalId=本终端` 的打印机名；**为空且 `EnablePrint=true` 时显示 ⚠「未绑定任何本地打印机」**（对应自检 `EXECUTOR_WITHOUT_PRINTER`） |

- 保存：整块发送 `{ EnablePrint, EnableReprint, PrintPriority }`；成功用返回的 `AdminTerminalDto` 刷新本行；同值保存后端不递增版本（幂等，无副作用）。
- 一个 `TerminalId` 只应对应一台机器上的一个 profile（提示语，非强校验）。

### 6.3 测试页（A3）在本地机上的行为（**纯 UI 改动**）

1. 点【测试页】→ `POST /api/Admin/Print/Printers/{uid}/Test` → 本地机返回 `{ Reachable: true, PrintJobId, RenderMode, RenderModeSource, Warnings }`。**`Reachable=true` 对本地机只表示「测试任务已入队」**，不表示已出纸。
2. UI 立刻用 `PrintJobId` 轮询 `GET /api/Admin/Print/Jobs/{printJobId}`（A10），间隔 500ms、上限 **15s**：
   - 状态变 `Success` → ✅「测试页已出纸」+ 展示 `RenderMode / RenderModeSource` 与 `Warnings`（如 `FontUnavailable:LiSu`）。
   - 状态变 `Failed` / `DeadLetter` → ⚠ 展示 `ErrorCode` + `ErrorMessage`（例：`PRINTER_OFFLINE · OpenPrinter(1801): 队列不存在 XP-80C`）+ 链接【去任务记录】/【去自检】。
   - 15s 仍 `Pending` → ⚠「执行终端未领取（终端离线 / 未开 `EnablePrint` / 被清空队列）」+ 链接【去终端配置】/【去自检】。
   - 状态 `Printing` 且超过 90s 未变 → 提示「打印超时，稍后查看任务记录」。
3. 测试页任务不写补打标识（`PrintIndex=1`、`Trigger=Test`，现状）。

### 6.4 自检 Tab（A12）增项

| Code | 级别 | 判定 | 文案（zh-CN 基准） |
|---|---|:--:|---|
| `PRINTER_NO_EXECUTOR`（沿用，**判据补 `EnablePrint`**） | 高 | `Usb/Bluetooth` 且 `IsEnabled` 的打印机：`ExecutorTerminalId` 空 / 终端不存在 / 终端停用 / **终端 `EnablePrint=false`** / 执行终端离线（SignalR） | 分原因：「…未指定执行屏幕」/「…执行屏幕与已停用」/「…执行屏幕 X 未开启本地打印」/「…执行屏幕 X 离线」 |
| **`EXECUTOR_WITHOUT_PRINTER`**（新增，**13 → 14 项**） | 低 | `TerminalConfig`（`!IsDeleted && IsEnabled && EnablePrint`）中，没有任何 `IsEnabled && !IsDeleted` 的 `Usb/Bluetooth` 打印机以 `ExecutorTerminalId = 该终端` | 「屏幕 X 已开启本地打印，但没有绑定本地（USB/蓝牙）打印机」；`RefUid` = 终端 `Uid` |

- 统一结果模型 `{ Code, Level, Category:"Print", Message, RefUid? }` 不变；`Category` 仍 `Print`，子类归 `Print.Printer`（`PrintSelfCheckService.CodeCategory`）。
- 自检 Tab 行数：13 → 14；`KDS-08 §10.5.7 A12` 的「13 项」→「14 项」。

### 6.5 默认值口径（一句话版）

- **网络机 → Master 执行（`ExecutorTerminalId` 为空）**：新增打印机缺省 `ConnectionType=Network`、`PrinterPort=9100`、`ExecutorTerminalId=null`、`PaperWidth=Mm58`、`RenderMode=Image`、`IsEnabled=true`。
- **本地机**：`Usb`/`Bluetooth` 必须选 `ExecutorTerminalId`；`PrinterHost/PrinterPort` 落库为空；`PrinterName` = Windows 队列名。
- **终端**：新建 `EnablePrint=false / EnableReprint=false / PrintPriority=0`（现状）；要出本地单必须显式开 `EnablePrint`。

### 6.6 语言包 key 建议（`adm.print.*` 既有批次之上追加；三语同步，计数由语言包卡核账）

| Key | zh-CN 基准 |
|---|---|
| `adm.print.printer.queueName` | `Windows 打印队列名` |
| `adm.print.printer.queueNameHint` | `与 Windows「打印机和扫描仪」中的队列名一致（大小写不敏感）；测试页可验证` |
| `adm.print.printer.connectionType.network` | `网络（TCP 9100，Master 执行）` |
| `adm.print.printer.connectionType.usb` | `USB（执行终端本地出单）` |
| `adm.print.printer.connectionType.bluetooth` | `蓝牙（执行终端本地出单）` |
| `adm.print.printer.executorTerminal` | `执行终端` |
| `adm.print.printer.executorTerminal.networkHint` | `网络机由 Master 执行，无需指定终端` |
| `adm.print.printer.executorTerminal.printDisabled` | `未开启本地打印` |
| `adm.print.printer.onlineHint` | `本地机的「在线」只表示执行终端在线，不代表打印机已装好` |
| `adm.print.printer.test.localEnqueued` | `测试任务已发往终端，等待出纸…` |
| `adm.print.printer.test.localSuccess` | `测试页已出纸` |
| `adm.print.printer.test.localFailed` | `测试页失败：{code}（{message}）` |
| `adm.print.printer.test.localPending` | `执行终端未领取（终端离线 / 未开启本地打印）` |
| `adm.terminal.print.section` | `打印` |
| `adm.terminal.enablePrint` | `允许本地打印` |
| `adm.terminal.enablePrintHint` | `仅 Kds.App 作业屏壳可执行本地 USB/蓝牙打印；纯浏览器终端请保持关闭` |
| `adm.terminal.enableReprint` | `允许本屏补打` |
| `adm.terminal.printPriority` | `打印优先级` |
| `adm.terminal.printPriorityHint` | `同档口多台本地机且规则未绑定打印机时，数值大者优先` |
| `adm.print.selfcheck.executorWithoutPrinter` | `屏幕已开启本地打印，但没有绑定本地（USB/蓝牙）打印机` |
| `adm.print.selfcheck.noExecutor.enablePrintOff` | `执行屏幕未开启本地打印` |

> 既有 `adm.print.printer`（`打印机`）等只在终端管理/打印机页使用，不受影响。**本卡不改语言包文件**。

---

## 7. 文档改动清单（只列清单，本卡不改原文）

| 目标文件 | 改动 | 备注 |
|---|---|---|
| `docs/Prd/KDS-12-打印子系统.md` **§16.2 架构** | 通道层图：`MasterDirect` 改为「网络打印机（ESC/POS over TCP 9100）→ Master 统一出单」；`TerminalDirect` 改为「USB / 蓝牙打印机（Windows 系统打印队列，RAW 字节）→ `Kds.App` 作业屏壳内执行器出单」；「浏览器终端的硬限制」段按 C3 改写（唯一本地形态 = `Kds.App` 作业屏壳；Win7 Edge 109 只能网络机） | 只改表述，不改结构 |
| `KDS-12 §16.3 去重规则` | 步骤 2 去掉「且其执行终端在线」，改为「（执行终端在线状态不参与生成时选择；离线则任务滞留 `Pending`，自检 `PRINTER_NO_EXECUTOR` 告警 + 人工补打/改绑）」；补一句「同一 `PrintJob` 永不克隆给第二台终端」 | 对齐 C6 与实现 |
| `KDS-12 §16.7 管理端：配置、记录、预览、自检` | 自检表加 `EXECUTOR_WITHOUT_PRINTER`(低)（13 → **14 项**）；`PRINTER_NO_EXECUTOR` 行补「含执行终端未开 `EnablePrint`」 | 与 §6.4 一致 |
| `KDS-12 §16.8 配置项` | `EnablePrint` 说明按 C2 改写（浏览器终端恒 false；`Kds.App` 作业屏壳是唯一本地执行形态；由 `PUT /api/Admin/terminals/{uid}/Print` 窄写）；`PrintPriority` 行补「仅规则未绑定打印机时生效，平手按终端编码升序」；加一行 `PrinterConfig.PrinterName`（本地机 = Windows 队列名）；`FallbackPrinterId` 行补「V1 备打限同 `ConnectionType`（`FallbackConnectionTypeMismatch`）」 | D15 |
| `KDS-12 §16.9 边界与风险` | 「浏览器终端不能驱 USB/蓝牙」行改为「纯浏览器终端不能驱 USB/蓝牙 → 该机位装 `Kds.App` 作业屏壳或改网络机经 Master」；新增风险行：① 本地机「在线」≠ 队列存在（缓解：测试页 + 任务记录 + 自检）；② Windows 打印队列 RAW 的异步语义（缓解：等作业完成 + 预算 + 状态位映射）；③ 终端中断可能重出一张（缓解：at-least-once 声明 + `RetryCount/PrintIndex` 可辨 + 补打链） | — |
| `KDS-12 §16.10 版本切分` | **V1 行**：加「+ **TerminalDirect：`Kds.App` 作业屏壳本地 USB / 蓝牙打印**（Windows 打印队列 RAW，含 `EnablePrint/PrintPriority` 配置、测试页、自检 14 项）」；**V1.1 行**：删「终端本地 USB 打印代理（Windows 服务）」；**V2 行**：删「蓝牙（原生端）」，保留「份数/双联、标签打印（TSPL）、模板导入/导出」；末尾「建议」段同步改为「V1 = 网络机（MasterDirect）+ 本地 USB/蓝牙（TerminalDirect，Kds.App 壳）」 | C1 |
| `docs/Prd/KDS-08-接口契约.md` **§10.5.7** | E1–E4 **已列，零改动**（仅核对 §10.5.7 A12「13 项」→「14 项」；A2 校验补一句「`Usb/Bluetooth` 的 `PrinterName` 为 Windows 队列名」；A3 补一句「本地机 `Reachable=true` 表示任务已入队，结果看 A10」） | — |
| `KDS-08 §10.8 管理端端点表` | **+1 行** `PUT /api/Admin/terminals/{uid}/Print`（窄写 3 列；契约按 §5.2）；计数段按 C11 更新（+1 行 / +1 方法；绝对值按落地时现状累加） | — |
| `KDS-08 §10.6 错误码` | **零新增错误码**；`VALIDATION_FAILED` 的 `Reason` 清单补 `EnablePrintRequired` / `PrintPriorityOutOfRange` / `FallbackConnectionTypeMismatch`（`TerminalNotFound:{uid}` 已有） | D15 |
| `docs/Prd/KDS-07-数据库与数据字典.md` **§9.17 PrinterConfig** | **零列变更**；`PrinterName` 行说明补「`Usb`/`Bluetooth` 时本列即 **Windows 打印队列名**（唯一标识，无独立列）」；`ExecutorTerminalId` 行补「`Usb/Bluetooth` 必填且指向启用的终端；`Network` 恒空」；列数对账（21 列）不变 | 不改 DDL |
| `docs/Prd/KDS-10-终端与NFR.md` **§13.8.1 ⑥ 实测坑 / §13.2 / §13.1** | §13.8.1 ⑥「USB / 蓝牙打印机」行：补「由 **`Kds.App` 作业屏壳（WPF+WebView2）内的打印执行器**出单（Windows 系统打印队列 RAW）；服务（Session 0）不参与；本地机需在终端 Windows 里装驱动/配对成打印队列，`PrinterName` = 队列名」；§13.2 网络与离线：补「终端离线时本地机任务滞留 Master `Pending`（V1 无终端本地队列）；网络机照常”；§13.1 兼容性：补「Win7 + Edge 109 不能本地打印」；§13.9.1 日志：注明终端侧打印日志写入壳日志 `%LOCALAPPDATA%\Kds\App\logs\kds-shell-yyyyMMdd.log`（不新开目录、不落 ProgramData） | — |
| `docs/Prd/KDS-UI清单与原型说明.md` **§4.8 B-12** + 终端配置页 | ① 打印机 Tab：按 §6.1 补本地机字段标签/提示/默认值/执行终端下拉（含 `EnablePrint` ⚠ 与在线标记）/测试页轮询 A10；② 终端配置页打印分区（§6.2）；③ 自检 Tab 13 → 14 项 + `PRINTER_NO_EXECUTOR` 文案分原因（§6.4） | 实现另开卡 |
| `docs/Design/lang/zh-CN.json` / `en-US.json` / `zh-TW.json` | §6.6 的 `adm.print.*` / `adm.terminal.*` 新 key（三语同步）；语言包总条数由语言包卡核账 | 本卡不改 |
| `docs/Prd/KDS-13-项目结构与附录.md` | `src/Kds.App/Printing/`（新增目录：执行器 + `winspool` P/Invoke，**无新 NuGet**）；`tests/Kds.App.Tests/` 增执行器单测；路径/端点/计数口径以 §5.4 为准 | — |
| `docs/Design/print-subsystem.md` | §1「USB/蓝牙本地代理按 PRD §16.10 留 V1.1」与 §12 相应句 → 加一行交叉引用「TerminalDirect 执行器见 `docs/Design/terminal-direct-printing.md`（USB/蓝牙已提前进 V1）」 | 本卡**已补**该交叉引用行 |
| 门禁 / 对账 | G1 构建门禁：自检项计数 13 → 14；`KDS-08` 计数段按 C11；`PrinterConfig` 列数仍 21；新增端点 1 个（§10.8） | PM 文档卡核 |

---

## 8. 测试与验收

### 8.1 后端：可复用测试 + 需新增用例

**已有可复用**（`tests/Kds.Api.Tests/PrintTerminalEndpointsTests.cs`，7 用例）：
- `E1_rejects_missing_enable_print_bad_device_key_and_returns_empty_when_no_jobs` —— E1 三道门（未开打印 403 / deviceKey 不匹配 401 / 空队列 200）→ **本地打印门禁的直接回归**；
- `E1_concurrent_claim_has_single_winner_and_does_not_claim_other_channel` —— 并发单赢家 + 不越通道领；
- `E1_busy_key_serializes_same_printer_and_max_limits_claim_count` —— `BusyKey` 串行 + `max`；**加一条 `max=1` 断言**（执行器用法）可复用同套 seed；
- `E2_payload_renders_base64_and_rejects_unclaimed_or_expired_lease` —— E2 状态/租约校验；
- `E3_result_success_is_idempotent_and_updates_job` / `E3_result_failure_requires_error_code_normalizes_unknown_and_rejects_cancelled` —— E3 幂等 / 归一 / 409；
- `E4_reprint_requires_enable_reprint_and_creates_new_print_index_for_terminal_jobs` —— E4。

**需新增**（`tests/Kds.Api.Tests`）：

| 用例（建议名） | 断言 |
|---|---|
| `TerminalPrintSwitchTests`：PUT 成功写 3 列 + `ConfigVersion+1` + 返回 DTO 含新值 | DB 三列值、`ConfigVersion` 增 1、响应 `Item.EnablePrint=true` |
| 同值幂等：重复 PUT 同值 → `ConfigVersion` 不变、`UpdatedAt` 不变、无推送（用推送 fake 计数） | — |
| 缺 `EnablePrint` → 400 `EnablePrintRequired`；`PrintPriority=101/-1` → 400 `PrintPriorityOutOfRange`；终端不存在/软删 → 400 `TerminalNotFound:{uid}` | 状态 + `ErrorCode` + `Reason` |
| `EnableReprint`/`PrintPriority` 省略 = 保持原值（只改 `EnablePrint`） | DB 另外两列不变 |
| 权限：无 `CONFIG_EDIT` → 403；无 `X-Kds-Request: 1` → 403 `MissingCsrfHeader`；未登录 → 401 | — |
| `GET /api/Admin/terminals` 返回 3 个新字段（默认 false/false/0；改后回显） | DTO 字段 |
| E1 在 `EnablePrint=true` 后可领到（与窄写联动端到端，在测试内先 PUT 再 E1） | 200 + `Jobs.Count==1` |
| `PrintSelfCheckTests` 新增：`EXECUTOR_WITHOUT_PRINTER`（`EnablePrint=true` 且无本地机 → 1 条低）；`PRINTER_NO_EXECUTOR` 含 `EnablePrint=false` 场景（终端在线且启用但未开打印 → 高） | Code / Level / RefUid |
| `PrintTerminalEndpointsTests` 补：`max=1` 时一次只领 1 条、连续两次 E1 领下一条（执行器节奏的服务端前提） | — |
| 合同回归：`E1` 响应 `PrinterName` 即 `PrinterConfig.PrinterName`（本地机队列名直传，无映射） | — |

### 8.2 `Kds.App` 执行器可测性（**不依赖真实打印机**）

**抽象**：`IPrinterQueueTransport`（§4.9）+ `HttpMessageHandler` 替身（`FakePrintApiHandler`）；时间用注入的 `TimeProvider`（`Microsoft.Extensions.TimeProvider` 或自写 `FakeClock`，不引新包——`Kds.App` 现无 `Microsoft.Extensions.*` 依赖，可在 `Kds.App/Printing/` 内用 `Func<TimeSpan, CancellationToken, Task>` 延时委托替身，避免新增 NuGet）。

**单测清单（`tests/Kds.App.Tests/Printing/`，15 条）**：

| # | 用例 | 断言 |
|---|---|---|
| T1 | 空队列 → 等 1500ms 再 E1 | 记录到的 poll 时间戳间隔 = 1500ms；E1 请求 `max=1` |
| T2 | 领到 1 条 → E2 → 送打印 → E3 Success | 请求序列 `E1 → E2 → E3`；E3 body `Success=true`、`TerminalId`、`ElapsedMs≥0`；`PrintAsync` 收到 `QueueName == E1.PrinterName`、`Payload` 逐字节 == base64 解码、`ChunkBytes == SuggestedChunkBytes` |
| T3 | E2 404 / 409(`NotClaimedByTerminal`/`LeaseExpired`) | **不调用** `PrintAsync`、**不发** E3；回到 E1 |
| T4 | E2 5xx | 不调用 `PrintAsync`；发 E3 `Success=false, ErrorCode=UNKNOWN`；`ErrorMessage` 含 `HTTP 5xx` |
| T5 | `PrintErrorMapper` 映射矩阵（表驱动） | `ERROR_INVALID_PRINTER_NAME→PRINTER_OFFLINE`、`ERROR_ACCESS_DENIED→IO_ERROR`、`RPC_S_SERVER_UNAVAILABLE→IO_ERROR`、`JOB_STATUS_PAPEROUT→PAPER_OUT`、`JOB_STATUS_OFFLINE→PRINTER_OFFLINE`、`JOB_STATUS_USER_INTERVENTION/ERROR/BLOCKED_DEVQ→IO_ERROR`、`JOB_STATUS_PRINTED→Success`、作业消失且无错误位→`Success` |
| T6 | 预算耗尽 | 用 fake 时钟推进到 `B` → `Cancel` 被调用 1 次 → E3 `WRITE_TIMEOUT`；`ElapsedMs` ≈ `B` |
| T7 | 预算计算 `PrintLeaseBudget.Compute(leaseUntil, serverNow, now)` | `120s → 90s`；`60s → 45s`；`10s → 15s`（下限）；`0s 或负 → 15s` |
| T8 | E1 403 `EnablePrintDisabled` | 下次 E1 间隔 = 10s；WARN 只记 1 行（状态切换）；再收到 200 后恢复 1500ms |
| T9 | E1 网络异常序列 | 间隔序列 `1.5s, 3s, 5s, 10s, 10s`；成功后归零为 1500ms |
| T10 | E3 网络失败 | E3 重试 3 次（间隔 1s/2s/4s）后放弃；不抛异常；循环继续 |
| T11 | 退出取消 | 取消 `ct` → 循环在 ≤2s 内退出；**在途单不发 E3**（`PrintAsync` 取消与预算超时用不同 token 区分） |
| T12 | 分块 | `Payload=2500B, ChunkBytes=512` → `WritePrinter` 调用 5 次（512/512/512/512/452），拼接 == 原字节（`WinSpoolChunking.Split` 纯函数） |
| T13 | 单并发不变量（fake transport 内断言） | 任意时刻 `PrintAsync` 并发度 ≤1；E3 未返回前不会发下一个 E1 |
| T14 | `PrintExecutorOptions.FromProfile` | `TerminalId` 为空/空白 → `null`（不启动）；`--terminal` 覆盖 profile；`DeviceKeyProtected` 解不了 → `DeviceKey=""`；`ServerBaseUrl` 归一化 |
| T15 | 头与 URL | 有 `deviceKey` → 请求头带 `X-Kds-DeviceKey` 且 URL **不含** `deviceKey=`；无则都不带；E2 URL = `{base}/api/Print/Jobs/{jobId}/Payload?terminalId={tid}`（忽略 E1 的 `PayloadPath`） |

**真机自动化（可选，`tests` 外脚本）**：`WinSpoolPrinterQueue` 的集成测试用「假队列」不可替代（要真 `winspool`）→ 放 §8.3 手工/脚本验收；不做 CI 依赖（CI 无打印机）。

### 8.3 实机验收口径

| 手段 | 用途 | 步骤 | 通过判据 |
|---|---|---|---|
| **字节抓包假打印机**（推荐主手段） | 验证「E2 载荷 == 送到队列的字节」 | ① 在终端机起一个本地 TCP 监听（PowerShell `TcpListener` 或 `nc -l 9101 > cap.bin`）；② Windows 加一台打印机：驱动选 `Generic / Text Only`，端口选 `Standard TCP/IP Port` → `127.0.0.1:9101`，队列名 `KDS-FAKE`；③ KDS 配 `ConnectionType=Usb`、`PrinterName=KDS-FAKE`、`ExecutorTerminalId=该终端`；④ 点测试页 / 划单；⑤ 抓 `cap.bin` + 从 `E2`（或任务记录详情）取 `PayloadBase64` 解码 | `cap.bin` 与 `PayloadBase64` 解码结果**逐字节相等**（含末尾 `ESC d 4`）；`PrintJob.Status=Success`；`ElapsedMs` 合理（< 5s） |
| 真 USB 热敏（58 / 80mm，ESC/POS） | 纸面正确性 | 装厂商驱动（或 `Generic / Text Only`）→ 队列名进 KDS → 测试页（中文样张 `print.test.sample`）→ 划单 `Image` 与 `EscPos` 各一张 → 拆纸/断电/拔线各一次 | 中文无乱码、版式与 A8 预览一致；`Image` 与 `EscPos` 都能出；缺纸 → `PAPER_OUT`、拔线/断电 → `PRINTER_OFFLINE`/`WRITE_TIMEOUT`、装回后补打成功 |
| 蓝牙热敏 | 配对 + 断连恢复 | Windows 配对 → 装队列 → 同 USB 流程；打印中关打印机电源再开 | 正常出单；断连期间回执失败/超时；重连后补打成功；`ErrorCode` 合理 |
| Spooler 停止 | 错误映射 | `Stop-Service Spooler` → 测试页；`Start-Service Spooler` → 再打 | 前者 `IO_ERROR`（`ErrorMessage` 含 spooler 不可用）；后者成功 |
| Microsoft Print to PDF | **不作为字节级验收**（它吃 XPS 不吃 RAW ESC/POS，RAW 会失败或产出无效 PDF） | 仅可用于「确认作业进了 spooler 并被系统队列处理」的冒烟 | **不用于通过判据**；验收报告不引用 |
| 长单 / 压力 | 预算与吞吐 | 80mm `OrderSummary` 造 50 品项（约 1500 行 / ~108 KB）；连打 20 单 | 每单 `ElapsedMs` 记录；无 `WRITE_TIMEOUT`；无租约过期（`RetryCount=0`） |
| 断网 / Master 重启 | 退避与租约 | 打印中途 `Restart-Service KdsMaster`（或拔网线 30s） | 执行器日志退避 `1.5/3/5/10s`；恢复后继续；在途单最多 `RetryCount=1`（`LEASE_EXPIRED`）后成功 |

### 8.4 端到端验收步骤（可贴进 tester 卡）

1. **前置**：Master 服务运行（`:5000`）；管理端已登录；终端机（Win10 1809+）跑 `Kds.App --mode screen --profile <p>`，profile 已绑 `TerminalId` 且 `ServerBaseUrl` 正确；本地打印机已装成 Windows 队列（USB 或蓝牙）。
2. **配置打印机**：B-12 → 打印机 → 新增：`名称/队列名` = 该 Windows 队列名、`连接方式=Usb`、`执行终端` = 该终端、`纸张` = 80mm、`渲染模式=Image`、`归属档口`=热菜 → 保存成功（A2 200）。
3. **开本地打印**：终端配置页 → 该终端 → 打开「允许本地打印」→ 保存（`PUT /api/Admin/terminals/{uid}/Print` 200，`ConfigVersion+1`）→ `GET /api/Admin/terminals` 回显 `EnablePrint=true`，且 `IsOnline=true`。
4. **规则**：B-12 → 打印规则 → 新增：档口=热菜、阶段=如 `Cook`（二态门店为 `*`）、触发=`OnStageComplete`、模板=`ItemSlip` 默认模板、打印机=上一步那台 → 保存成功。
5. **测试页**：打印机行【测试页】→ 响应 `PrintJobId` → UI 轮询 A10 → `Success`；实机出中文样张；`PrintJob`：`Trigger=Test`、`ExecutorTerminalId=该终端`、`LastPrinterId=该打印机`、`ElapsedMs`。
6. **作业屏执行器日志**：`kds-shell-yyyyMMdd.log` 出现 `打印执行器启动 terminal=…`、`打印认领 job=… printer="…"`、`打印完成 job=…`。
7. **划单出单**：任一作业屏对某品项执行 `StageComplete` → `PrintJob` 生成（`Status=Pending`、`ExecutorTerminalId=该终端`）→ ≤1.5s 内该终端 E1 领（`Printing`）→ 出纸 → `Success`；管理端 B-12 任务记录 Tab 该行显示：执行终端 / 目标→实际打印机 / 渲染模式（含来源）/ 状态 Success / 耗时。
8. **网络机对照（MasterDirect 不变）**：另配一台 `Network` 打印机（`ExecutorTerminalId` 空）+ 规则绑定 → 划单 → `PrintJob.ExecutorTerminalId IS NULL` → `PrintDispatcher` 领 → `Tcp9100` 出单 → `Success`；**该任务不会出现在任何终端的 E1 结果里**。
9. **同档口本地机多台**：再配一台本地机（终端 B，`PrintPriority` 更低）+ 同一档口；**规则绑定**时只有绑定那台出单；**规则不绑定打印机**（临时清空 `PrinterId` 测自动选择，或看既有自动选择单测）→ 生成时选 `PrintPriority` 高者，平手按终端 `Uid` 升序。
10. **失败与恢复**：把 `PrinterName` 改成不存在的队列 → 划单 → 打印记录出现 `Failed`（`PRINTER_OFFLINE`，`RetryCount` 递增）→ 第 5 次 `DeadLetter`；自检出现 `DEAD_LETTER`(中)；改回正确队列 → 任务记录【补打】→ 新 `PrintIndex=2` 出单成功。
11. **崩溃恢复**：打印前 `taskkill /F` 杀 `Kds.App` 进程（或打印中杀）→ 任务停在 `Printing` → 等 120s + ≤15s → 状态变 `Failed`、`ErrorCode=LEASE_EXPIRED`、`RetryCount+1` → 重启 `Kds.App` → 退避到期后重打 → `Success`（`RetryCount=1`）。
12. **自检**：停掉终端（或关 WebView2 断连）→ A12 `PRINTER_NO_EXECUTOR`(高)；关 `EnablePrint` → 同码（高，文案「未开启本地打印」）；开回 `EnablePrint` 但不绑任何本地机 → `EXECUTOR_WITHOUT_PRINTER`(低)；A12 总项数 14。
13. **DeviceKey 现状回归**：不配置 `DeviceKey` → E1 无头 200；手工在 DB 写该终端 `DeviceKey='k'` → 不带头 401 `DeviceKeyMismatch`、带头 `k` 200（执行器读 profile 的 `DeviceKeyProtected`，当前恒空 → 放行）。测完恢复 `NULL`。
14. **回归**：`dotnet test Kds.sln -c Release` 全绿；`npm test --prefix tests/web` 全绿（前端 UI 卡落地后）。

---

## 9. 边界用例表（★ = 最容易实现跑偏）

| # | 场景 / 输入 | 期望结果 |
|---|---|---|
| **P1 ★** | 正常本地出单：`Usb` + `ExecutorTerminalId=TERM-5`，队列存在；划单 | `PrintJob`：`ExecutorTerminalId=TERM-5`、`Status=Pending` → 该终端 `E1(max=1)` 领到（`Printing`、`LeaseUntil=ServerNow+120s`）→ E2 取字节 → RAW 写队列 → 等 `PRINTED`/离开队列 → E3 `Success`；`PrintJob`：`Success`、`LastPrinterId=PrinterId`、`ElapsedMs`、`CompletedAt` 有值；**`PrintDispatcher` 全程不碰它**（`ExecutorTerminalId IS NULL` 才被 Master 领） |
| **P2 ★** | 执行终端离线 / 关机 / 停用（`IsEnabled=false`） | 任务**滞留 `Pending`、不重路由、不克隆**；A12 `PRINTER_NO_EXECUTOR`(高)（离线/停用文案不同）；自检 `QUEUE_BACKLOG`(中) 在 `Pending > 50` 时告警；终端恢复上线后 ≤1.5s 被领 |
| **P3** | 执行终端重启（`kill -9` / 断电）发生在 claim 之后 | 任务停 `Printing`；120s 到期 + ≤15s sweep → `RetryCount+1`、`Failed`、`ErrorCode=LEASE_EXPIRED`、`LeaseUntil=NULL` → 退避 `[5,15,45,120,300]s` 到期 → `Pending` → 重启后的执行器重打 → `Success`（`RetryCount=1`） |
| **P4 ★** | 打印一半崩溃 / 纸已出但 E3 未达（断网、Master 重启） | **at-least-once**：租约回收后重打，**可能重出一张**（`PrintIndex` 不变、`RetryCount≥1`、`ErrorCode` 可能 `LEASE_EXPIRED`）；连续 5 次 → `DeadLetter`；执行器本地**无任何残留状态**（不落文件）；运营处置：按任务记录识别 + 作废/忽略 |
| **P5 ★** | 同一档口多台本地机（TERM-5 / TERM-6） | **规则绑定打印机**：只有绑定那台的执行终端能领（`ExecutorTerminalId` 固定）；**规则未绑定**：生成时 `PrintPriority DESC → 终端 Uid ASC → 打印机 Uid ASC` 选 1 台写入 `ExecutorTerminalId`；**永不生成两条 / 永不两台同时打** |
| **P6 ★** | 同档口同时有 MasterDirect（网络机）与 TerminalDirect（本地机） | 规则绑定哪台 → 哪台执行（绑定优先，不看类型）；**规则未绑定**→ 自动选择**恒先取 `ExecutorTerminalId IS NULL` 的 Network 机**（Master 优先）；只有没有启用的 MasterDirect 才轮到本地机；运行期同一 `PrintJob` 只会被一台执行者领 |
| **P7** | `PrintPriority` 相同（两台本地机都是 0 / 都是 10） | 按执行终端 `Uid` 升序（Guid 序）→ 再按打印机 `Uid` 升序；**结果确定、稳定、不随机**；同档口多台机不会因重启/重建字典顺序而换机 |
| **P8 ★** | `PrinterName` 在 Windows 上不存在（写错名 / 驱动被卸 / 换机未改名） | `OpenPrinter` = `ERROR_INVALID_PRINTER_NAME` → E3 `Failed / PRINTER_OFFLINE`（`ErrorMessage` 含 `1801` 与队列名）；重试 5 次 → `DeadLetter`；自检 `DEAD_LETTER`(中)；管理端测试页轮询 A10 立刻可见；改对名字后【补打】成功。**不新增自检项**（Master 无法枚举终端队列） |
| **P9 ★** | 打印中被拔线 / 断电 / 蓝牙断连（作业挂在 spooler） | `JOB_STATUS_OFFLINE` → `PRINTER_OFFLINE`；或等待预算耗尽 → 取消作业 + `WRITE_TIMEOUT`；**不超过 90s 必有 E3 回执**；不会卡到租约过期（不会白增 `LEASE_EXPIRED`）；重连后重试/补打成功 |
| **P10** | 缺纸 / 开盖 / 卡纸 | 缺纸：`JOB_STATUS_PAPEROUT` → `PAPER_OUT`；开盖/卡纸/用户干预：`JOB_STATUS_USER_INTERVENTION/ERROR/BLOCKED_DEVQ` → `IO_ERROR`（**`COVER_OPEN` 不主动产出**）；`ErrorMessage` 带状态位名；装纸后重试/补打 |
| **P11** | 蓝牙慢速 + 长单（80mm，~100 KB） | `SuggestedChunkBytes=512` 分块写；E2 超时 30s 覆盖 fetch；预算 90s 内完成 → `Success`；若 90s 未完成 → 取消 + `WRITE_TIMEOUT`（**不续租、不拖到 120s**） |
| **P12 ★** | 重复 claim / 并发：两个进程同 `TerminalId`（两 profile 误绑同一终端）或同进程重入 | `UPDATE … WHERE Status='Pending'` 只 1 个 `affected=1`；另一执行器拿空或拿下一条；`BusyKey` 守卫保证同一打印机同时只 1 条 `Printing`；**绝不重复出单**（除 P4 的 at-least-once 情形） |
| **P13 ★** | 实现者误用 `max=10`（不走 D6） | 一次领 10 条 → 第 2–10 条立即 `Printing` 且租约开始计时；第 1 条打完第 2 条可能已过租约 → 被 sweep `LEASE_EXPIRED`（白增 `RetryCount`）→ **判为跑偏**；实现必须 `max=1`，并单测断言「同一时刻本终端最多 1 条 `Printing` 由自己领」（T13） |
| **P14 ★** | 打印中管理员把 `EnablePrint` 关掉 | E2/E3 **不校验** `EnablePrint`（现状，保留）→ 在途单照常取字节、照常回执 `Success`；之后 E1 返 `403 EnablePrintDisabled` → 执行器 10s 降频 + WARN 1 行；队列里的 `Pending` 滞留；自检 `PRINTER_NO_EXECUTOR`(高) 因 `EnablePrint=false` 告警 |
| **P15** | `EnablePrint=true` 但该终端没绑任何本地打印机 | E1 正常 200 空队列（**不报错**）；A12 新增 `EXECUTOR_WITHOUT_PRINTER`(低)；管理端终端页显示 ⚠「未绑定任何本地打印机」 |
| **P16 ★** | `RenderMode=Image` 位图大小 / 分块 | 58mm 48 B/行、76mm 60 B/行、80mm 72 B/行；多带 `GS v 0`（每带 ≤256 行）+ 末尾 `ESC d 4`；E2 返回 `TotalBytes` 与 `PayloadBase64` 解码长度**必须相等**（不等 → E3 `UNKNOWN`）；执行器按 `SuggestedChunkBytes` 分块写入，拼接后**逐字节等于 E2 载荷**；不做二次压缩/重渲/裁行 |
| **P17 ★** | `RenderMode=EscPos`（单语 + `Builtin` + zh-CN + 无图形） | 字节流含 `GS !`/文本（GB18030）→ RAW 原样送；执行器**不得**改编码（禁转 UTF-8）、不得加 `ESC @`/换页；打印机无中文内置字库 → 乱码属配置错（自检 `ENCODING_MISMATCH`），验收必须打中文样张 |
| **P18** | `ClearQueue`（本地机）后执行器再 E1 | 服务端在 claim 时把 `CreatedAt < QueueClearedAt` 的 `Pending` 就地 `Cancelled`（`QUEUE_CLEARED`），**不返回给执行器**；执行器看不到它们（不会调 E2/E3）；`CreatedAt == T` 照常出单；在途 `Printing` 不受影响、照常回执 |
| **P19** | 补打（A11 / E4）指向本地机 | 新任务 `ExecutorTerminalId = 打印机.ExecutorTerminalId`、`PrintIndex=MAX+1`、`SourceJobId` 指向原单、`Priority=90`；该终端 E1 领到 → 出纸（`PrintIndex>1` → 页脚补打标识行由 Master 渲染注入，终端不拼） |
| **P20** | 测试页（A3）本地机 | A3 返 `Reachable=true` + `PrintJobId`（`Trigger=Test`、`ExecutorTerminalId=终端`）；**不等于已出纸** → UI 轮询 A10 ≤15s；终端离线 → 15s 仍 `Pending` → 提示「执行终端未领取」；出纸失败 → 展示 `ErrorCode` |
| **P21** | USB 打印机换机 / 改名 | 队列名变了 → 改 `PrinterName` 即可（`Pending` 旧单下次重试走新队列；旧错误记录保留）；若未改名 → P8 路径（`PRINTER_OFFLINE` → `DeadLetter`）；同型号同队列名替换 → 无感 |
| **P22** | 客户端重装（profile 丢、`%LOCALAPPDATA%` 清空） | 队列在 Master 不丢；重装期间 `Pending` 滞留；用 setup 向导重新绑同一 `TerminalId` → 执行器恢复轮询；重装前 `Printing` 的单由租约回收（≤120s+15s）后重打；`DeviceKeyProtected` 为空 = 放行（现状） |
| **P23** | 历史脏数据：`ConnectionType=Usb` 但 `ExecutorTerminalId IS NULL`（DB 手改）/ `Network` 但 `ExecutorTerminalId` 非空 | 前者：`PrintJobFactory` 写 `ExecutorTerminalId=NULL` → Master `PrintDispatcher` 领到后 `ConnectionType != Network` → `PRINTER_UNAVAILABLE`（**不 TCP**）→ 重试→`DeadLetter`；自检 `PRINTER_NO_EXECUTOR`(高) 先告警。后者：任务被指定终端 E1 领到、但该终端只是搬 RAW 字节到 `PrinterName`（若该名字恰是本地队列会出纸；否则 `PRINTER_OFFLINE`）。**A2 校验已拦**（`ExecutorTerminalMustBeNull` / `ExecutorTerminalRequired`），不新增防护 |
| **P24** | 超长单（80mm `OrderSummary`，50 品项 ≈ 1500 行 ≈ 108 KB） | E2（30s 超时）返回；`WritePrinter` 108 次（1024 B 块）；出纸 ≥ 10s；预算 90s 内 `Success`；`ElapsedMs` 记录；异常超长（> 10 000 行 / > 1 MB）→ 预算兜底 `WRITE_TIMEOUT` → 重试/`DeadLetter`；**不截断** |
| **P25 ★** | `ServerNow` 与终端墙上时钟差 10 分钟 | 预算一律用 `LeaseUntil − ServerNow` + 本地单调时钟（`Stopwatch`）→ 不受终端时钟漂移影响；**禁止** `LeaseUntil − DateTimeOffset.Now`（会把预算算成 0 或 10 分钟） |
| **P26** | Master 不可达（断网 / 重启 / 服务停） | E1 失败 → 退避 1.5/3/5/10s；任务留在 Master；恢复后续打；在途单 E3 失败 3 次后放弃 → 租约回收 → 可能重出一张（P4）；**无本地队列**（不攒本地单） |
| **P27** | `DeviceKey` 已配置（未来启用） | 执行器带 `X-Kds-DeviceKey` 头（profile DPAPI 解密）；缺失/不等 → `401 DeviceKeyMismatch` → 降频 10s + WARN；当前全库 `DeviceKey` 恒 NULL → 放行（现状不变） |
| **P28** | 备打跨类型（本地主 → 网络备 / 网络主 → 本地备） | `SwitchToFallback` 置 `LastPrinterId=备打`、`Status=Pending`；`PrintJobFactory` 的通道不变（`ExecutorTerminalId` 仍是生成时的值）→ **跨类型备打按「谁领」而定**：`ExecutorTerminalId` 非空 → 终端领到后按 `PrinterName`（备打机名字）写本地队列；若备打是网络机而 `ExecutorTerminalId` 非空 → 终端会尝试把备打网络机的 `PrinterName` 当 Windows 队列名 → 需在文档/UI 提示「备打请同类型，或备打两端都按同名 Windows 队列安装」；`ExecutorTerminalId IS NULL` → Master 领到后 `LastPrinterId` 的 `ConnectionType != Network` → `PRINTER_UNAVAILABLE` → 重试。**裁决**：V1 **备打必须与主打印机同 `ConnectionType`**（A2 保存校验补一条：`FallbackPrinterId` 目标的 `ConnectionType` 必须等于本机 `ConnectionType`，否则 `400 VALIDATION_FAILED Reason=FallbackConnectionTypeMismatch`）；跨类型备打留 V1.1 |
| **P29** | `print.banner.fallback` 页首提示行 | 走备打时由 Master 渲染注入（`LastPrinterId != PrinterId`）；本地机 `PrinterName` = 队列名 → 提示行显示队列名（可接受，C8） |
| **P30** | 停用终端（`DELETE /api/Admin/terminals/{uid}` → 软删） | 该终端作为执行者的本地机：A2 拒绝重选（`TerminalNotFound`）；`PRINTER_NO_EXECUTOR`(高)；E1 鉴权 `TerminalNotFound` 401 → 执行器 10s 降频；任务滞留 `Pending` |

> **新增裁决（由 P28 逼出，写入 §6.1/§6.5）**：**V1 只允许同 `ConnectionType` 的备打**（本地 ↔ 本地、网络 ↔ 网络）；A2 校验新增 `Reason=FallbackConnectionTypeMismatch`；这是**校验层新增 Reason**（不新增错误码），`KDS-08 §10.6` 的 `Reason` 清单同步 +1。

---

## 10. 影响面与不动清单

### 10.1 改动文件清单（实施参考）

| 文件 | 改动 | 归属（建议切片） |
|---|---|---|
| `src/Kds.Api/Contracts/AdminContracts.cs` | `AdminTerminalDto` 尾部 +3 字段；新增 `AdminTerminalPrintRequest` | S1 |
| `src/Kds.Api/Services/AdminCommandService.cs` | 新增 `UpdateTerminalPrintAsync`（复刻 `UpdateTerminalVoiceAsync` 结构） | S1 |
| `src/Kds.Api/Services/AdminQueryService.cs` | `GetTerminals` 映射 3 列 | S1 |
| `src/Kds.Api/Endpoints/AdminCommandEndpoints.cs` | 新增 `PUT /api/Admin/terminals/{uid:guid}/Print`（`.RequireAdminPermission(AdminPermission.ConfigEdit)`） | S1 |
| `src/Kds.Api/Services/PrintConfigService.cs` | A2 新增 `FallbackConnectionTypeMismatch` 校验（P28） | S1 |
| `src/Kds.Api/Printing/PrintSelfCheckService.cs` | `CodeExecutorWithoutPrinter` + `CodeOrder/CodeLevel/CodeCategory` + finding（`EnablePrint` 的终端无本地机）；确认 `PRINTER_NO_EXECUTOR` 含 `EnablePrint`（C5） | S2 |
| `src/Kds.App/Printing/*`（新增 7 个文件，§4.9） | 执行器全套 | S3 |
| `src/Kds.App/App.xaml.cs` | `RunScreen` 启动 / 退出取消执行器 | S3 |
| `tests/Kds.App.Tests/Printing/*`（新增） | §8.2 的 15 条单测 | S3 |
| `tests/Kds.Api.Tests/TerminalPrintSwitchTests.cs`（新增） | §8.1 的窄写端点用例 | S1 |
| `tests/Kds.Api.Tests/PrintSelfCheckTests.cs` | `EXECUTOR_WITHOUT_PRINTER` + `PRINTER_NO_EXECUTOR(EnablePrint)` 用例 | S2 |
| `tests/Kds.Api.Tests/PrintTerminalEndpointsTests.cs` | `max=1` 节奏用例（可加） | S1 |
| 管理端前端（`docs/ProtoType/admin.html` 等） | B-12 打印机 Tab 本地机字段/提示/测试页轮询；终端配置页打印分区；自检 14 项；语言包 key | S4（另开卡） |
| `docs/Prd/KDS-12/08/10/07/UI/13` + `docs/Design/lang/*.json` | §7 清单 | S5（文档卡） |

### 10.2 不动清单（红线核对）

| 红线 / 约束 | 本方案 |
|---|---|
| 不改 MasterDirect 语义（路由按档口×阶段、去重规则、渲染只在 Master、`Tcp9100` 只在 Master） | ✅ 不动 `PrintDispatcher` / `Tcp9100Sender` / `PrintJobFactory` / `PrintSnapshotBuilder` / `BitmapRenderer` / `EscPosRenderer`（除 `PrintConfigService` 的一条备打类型校验 A2） |
| 终端只搬字节，不把字体/渲染依赖塞进 `Kds.App` | ✅ `Kds.App` 零新增 NuGet、不引用 `Kds.Printing`/SkiaSharp；只 `System.Text.Json` + `winspool.drv` P/Invoke |
| 不改已实现端点契约（只增不改） | ✅ E1–E4 / A1–A12 字段与语义零改动；`AdminTerminalDto` 仅尾部追加带默认值字段；新增 1 个窄写端点 |
| 不动 DeviceKey 现状（无写入路径） | ✅ 执行器只在 profile 有值时才带头；不新增 DeviceKey 管理 |
| 不新增表 / 列 / 索引 / 迁移 / HTTP 错误码 | ✅（`PrinterConfig` 21 列、表 29、索引 75 不变；`EnablePrint/EnableReprint/PrintPriority` 列早已存在） |
| `Kds.App` 不引用 `Kds.Api/Core/Workflow/Infrastructure` | ✅ 本地 DTO（`PrintApiContracts.cs`） |
| 后端热路径不查库 / 禁 N+1 | ✅ 执行器只走 HTTP；新端点 1 次读 1 次写（与 `Voice` 窄写同构） |
| 状态机推进走七步写路径 / 乐观锁单条 UPDATE | ✅ 不碰工作流；队列 SQL 零改动 |
| 测试先行 / 全量回归 / 禁止空断言 | ✅ 每切片卡面给用例名 + 断言（§8.1 / §8.2） |
| 不改 `AGENTS.md` | ✅（只读） |

---

## 11. 需 PM / 用户裁决点

> 本方案**已给出默认结论并可直接按此实现**；下列仅需 PM 确认后落文档 / 或有异议时改一行。

| # | 问题 | 本方案默认（可直接实现） | 需谁定 |
|---|---|---|---|
| **Q1** | 蓝牙是否与 USB 同批进 V1 | **同批**（同一执行器 + Windows 队列 RAW；成本 ≈ 装机/验收） | 用户已拍「提前」；PM 确认即可 |
| **Q2** | `EnablePrint / EnableReprint / PrintPriority` 无写入路径，必须新增 `PUT /api/Admin/terminals/{uid}/Print` | **必须新增**（否则 E1 恒 403，本地打印不可用） | PM 确认（建卡） |
| **Q3** | 本地机 `PrinterName` 复用为 Windows 队列名（不加列） | **复用**（零迁移、零字段漂移；接受「显示名 = 队列名」） | PM 确认（若坚持拆列 → 加 1 列 + 1 迁移 + 文档计数，本方案不推荐） |
| **Q4** | 自检新增 `EXECUTOR_WITHOUT_PRINTER`（13 → 14 项）；`PRINTER_NO_EXECUTOR` 补 `EnablePrint` | **采纳** | PM 确认 |
| **Q5** | V1 备打是否允许跨 `ConnectionType` | **不允许**（A2 新增 `FallbackConnectionTypeMismatch`；跨类型备打留 V1.1） | PM 确认 |
| **Q6** | V1 不做租约续租（长阻塞按 `WRITE_TIMEOUT` 快速失败） | **不做**；V1.1 若要长单再加 `E5` | PM 确认 |
| **Q7** | 本地机测试页 UI 需轮询 A10（A3 对本地机 `Reachable=true` 仅表示已入队） | **UI 轮询 ≤15s**（不改 A3 契约） | PM 确认（UI 卡） |

---

## 12. 实施切片建议（供 PM 参考，**不建卡**）

| 切片 | 内容 | 依赖 | 验收 |
|---|---|---|---|
| **S1 后端配置面** | `PUT /api/Admin/terminals/{uid}/Print` + `AdminTerminalDto` +3 + `AdminQueryService` 映射 + A2 `FallbackConnectionTypeMismatch` + 单测 | 无 | §8.1 用例全绿；`GET /api/Admin/terminals` 回显 3 列；全量回归 |
| **S2 自检** | `EXECUTOR_WITHOUT_PRINTER`(低) + `PRINTER_NO_EXECUTOR` 含 `EnablePrint` + 单测 | S1（DTO 不依赖，可并行） | `PrintSelfCheckTests` 新用例；A12 返回 14 项 |
| **S3 Kds.App 执行器** | `Printing/` 7 文件 + `App.RunScreen` 接线 + 15 条单测（fake transport + fake HTTP handler） | S1（真实跑通需窄写端点，但单测可先绿） | §8.2 全绿；`dotnet build Kds.sln -c Release` 零警告 |
| **S4 管理端 UI** | B-12 打印机 Tab 本地机字段/提示/测试页轮询；终端配置页打印分区；自检 14 项；三语语言包；Playwright E2E | S1 / S2 | §6 契约逐条；`npm test --prefix tests/web` |
| **S5 文档卡** | §7 清单（KDS-12 / 08 / 10 / 07 / UI / 13 + 计数 + 语言包计数） | 无（可与 S1–S4 并行） | 计数对账一行不差 |
| **S6 实机验收** | §8.3 A–E + §8.4 步骤 1–14（tester 持真 USB / 蓝牙打印机 + 字节抓包假打印机） | S1–S4、S5 | 通过判据逐条留记录（抓包文件 + 截图 + 日志片段） |

---

## 13. 变更记录

- `2026-12-29` 初始稿（t_4d2691e0）：V1 范围（USB + 蓝牙同批；Kds.App 作业屏壳为唯一本地形态）；执行器设计（进程内后台循环 / `max=1` 轮询 1500ms / 不续租 + 90s 预算 / Windows 打印队列 RAW / 错误码映射 / at-least-once）；新增窄写端点 `PUT /api/Admin/terminals/{uid}/Print` 与 `AdminTerminalDto` +3 字段；自检 13 → 14；备打同类型校验；文档改动清单；测试与验收口径；30 条边界用例。

*（完）*
