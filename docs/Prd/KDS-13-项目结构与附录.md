# 第十部分：项目结构

## 15. 项目结构

```
Kds.sln
├── src/
│   ├── Kds.Core/              // 领域模型、事件契约、状态机、档口匹配（含 IPrintTaskSink / PrintTaskHint 端口）
│   ├── Kds.App/               // Windows 客户端壳（WPF + WebView2，不含服务端；Printing/ = 本地打印执行器）
│   ├── Kds.Api/               // Master 服务端（Windows 服务宿主 + Kestrel 固定端口，v7.12；引用 Kds.Printing）
│   ├── Kds.Infrastructure/    // EF Core、MQTT、SignalR、PrintTaskSink（打印落库）
│   ├── Kds.Workflow/          // 工作流引擎（StagePath、联动判定、档口筛选）
│   ├── Kds.Printing/          // 打印子系统（v7.16 已建）：Fonts/ Templates/ Layout/ Rendering/ Snapshot/ Queue/ Delivery/ Rules/
│   ├── Kds.Terminal.Maui/     // Android/iOS Worker（评估后启用）
│   └── Kds.Web/               // Web 前端（BS 终端 + 管理端）
└── tests/
    ├── Kds.Core.Tests/        // 档口匹配、StagePath、状态机单测
    ├── Kds.Workflow.Tests/    // 引擎规则与边界用例
    ├── Kds.Infrastructure.Tests/ // 双引擎 DDL 契约（29 表 / 77 索引）+ 种子 + 迁移 + 数据层
    ├── Kds.Printing.Tests/    // 打印子系统：Golden 1bpp 图、折行/对齐/字号/字体回退/双语/裁决/快照幂等/队列 + G1 渲染自检
    ├── Kds.Api.Tests/         // 接口契约与幂等测试（含打印端点 E1–E4 / A1–A12）
    ├── Kds.App.Tests/         // 客户端壳单测（含 Printing/ 本地打印执行器 T1–T15）
    └── Kds.AcceptanceTests/   // 验收/契约测试（M1-M15 + schema 24 条），独立项目
```

**打印子系统结构（v7.16，设计 `docs/Design/print-subsystem.md` §3.1）**：

| 项 | 约定 |
|---|---|
| 项目与引用 | `src/Kds.Printing/`（新建，引用 `Kds.Core` + SkiaSharp）；`Kds.Api` 引用 `Kds.Printing`（端点 E1–E4 / A1–A12）；`Kds.Infrastructure` 的 `PrintTaskSink` 实现 `Kds.Core.Ports.IPrintTaskSink` |
| 目录划分 | `Fonts/`（FontCatalog / FontResolver）、`Templates/`（PrintTemplateNode / TemplateParser / TemplateSaveValidator / TemplateVocabulary / TemplateLanguagePack）、`Layout/`（LayoutEngine / LineBreaker / PaperLayout / TextWidthMeasurer / BaselineLayout / DotMath / LayoutValueResolver / PrintLanguagePacks）、`Rendering/`（BitmapRenderer / GsV0Encoder / EscPosRenderer / RenderModeDecider / Gb18030Encoding）、`Snapshot/`（ContentSnapshot / PrintSnapshotBuilder / SnapshotReader）、`Queue/`（PrintJobFactory / PrintJobRenderer / PrintDispatcher / PrintQueueStore / PrintClaimSql / PrintRetentionService）、`Rules/`（PrintRuleStage / PrintPaperWidth）、`Delivery/`（Tcp9100Sender）、`Resources/Fonts/`（随包 Noto Sans SC/TC/Latin + SIL OFL LICENSE） |
| NuGet（版本写死不浮动） | **`SkiaSharp` 3.119.1** + **`SkiaSharp.NativeAssets.Win32` 3.119.1（仅 x64，随 Master 分发）**；渲染只用 SkiaSharp（不用 System.Drawing.Common / ImageSharp / 无头浏览器 / FreeType P/Invoke） |
| 字体来源 | **不随包分发 Windows 字体**：探测顺序 `%ProgramData%\Kds\fonts\` → `%WINDIR%\Fonts\` → `<AppDir>/Resources/Fonts/`（随包 Noto）；缺文件记 `FontUnavailable:{FontId}` 并按回退链逐字回退（永不出空白） |
| 测试归属 | `tests/Kds.Printing.Tests`：Golden 1bpp（`Golden/*.1bpp` + `.sha256`，`KDS_UPDATE_GOLDEN=1` 重生成）+ 折行 / 对齐 / 字号 / 字体回退 / 双语 / 渲染模式裁决 / 快照幂等 / 队列重试备打清理；`tests/Kds.Api.Tests`：端点契约（claim 并发、回执、补打、清空队列、模板校验、字体语言校验）；`tests/Kds.Infrastructure.Tests`：迁移 + 种子 + 29 表 / 77 索引契约 |
| **G1 门禁（打印模板渲染自检）** | 构建门禁跑 `tests/Kds.Printing.Tests` 的 `PrintSeedRenderGateTests`：**3 种子模板（`OrderSummary` / `ItemSummary` / `ItemSlip`）× 58/76/80mm × 单/双语（`SecondLine` / `Parenthesis`）× 随包默认字体**，实跑 `LayoutEngine` + `BitmapRenderer`，要求 0 异常 / 0 告警 / 非空白页 / `WidthDots` = 384/480/576；失败退出码非 0（对齐 09 §11.7.6 G1） |

**本地打印执行器结构（v7.17 TerminalDirect，设计 `docs/Design/terminal-direct-printing.md` §4.9）**：

| 项 | 约定 |
|---|---|
| 目录 | `src/Kds.App/Printing/`（执行器 + `winspool.drv` P/Invoke，**无新 NuGet**）：`PrintExecutorOptions`、`PrintApiContracts`、`PrintApiClient`、`PrintErrorMapper`、`IPrinterQueueTransport`、`WinSpoolPrinterQueue`、`PrintExecutorLoop`；`src/Kds.App/App.xaml.cs` 的 `RunScreen` 在窗口显示后且 `terminalId` 非空时启动执行器，退出时取消 CTS 并最多等 2s |
| 运行形态 | 仅 `Kds.App --mode screen` 作业屏壳内进程内后台循环（`max=1`、空闲 1500ms、不续租、单笔预算 `min(90s, max(15s, LeaseUntil−ServerNow−15s))`）；不新增 Windows 服务、不引用 `Kds.Api`/`Kds.Printing` |
| 测试 | `tests/Kds.App.Tests/Printing/`（`FakePrintApiHandler` / `FakePrinterQueueTransport` / `FakeClock`，不依赖真实打印机）：执行器循环 T1–T15、错误码映射、租约预算、API 契约、spooler 分块 |
| 计数口径（v7.17） | 表 **29** 不变 / 索引 **77** 不变 / `PrinterConfig` **21 列** 不变 / DDL 与 EF 迁移 **0** 改动；REST 端点 **+1**（`PUT /api/Admin/terminals/{uid}/Print` → 08 §10.8 43 行变 **44 行**，REST **106→107 端点 / 116→117 方法**）；自检 **13 → 14 项**；语言包三语各 **1303** 条（卡4 +94；**v7.18 语音冲突策略再 +4 → 1307**） |

**测试框架（v6.95 定案）**：

| 项 | 约定 |
|:---|:---|
| 框架 | **xUnit**（+ `Moq` 或 `NSubstitute` 做替身，+ `FluentAssertions` 做断言） |
| 命令 | `dotnet test Kds.sln -c Release`（交付必须附**原始输出**，不接受截图或摘要） |
| 覆盖率 | 新增/修改的业务逻辑必须有测试；核心模块（`Kds.Core` / `Kds.Workflow`）行覆盖率目标 **≥ 70%**（用 `coverlet` 收集） |
| 命名 | 测试类 `{被测类}Tests`，方法 `{场景}_ {预期}`；一个测试只断言一个行为 |
| 边界要求 | 状态机四条件撤销、部分划单份数、`MergeKey` 归集、档口反选、乐观锁冲突、幂等去重 —— **每类至少 1 个正向 + 1 个反向用例** |
| CI 门禁 | `dotnet build` 零警告视为通过（`TreatWarningsAsErrors` 对 `Kds.Core` / `Kds.Workflow` 生效）；**G1 构建门禁** = 语言包自检（三语 key 一致）+ 打印模板渲染自检（`PrintSeedRenderGateTests`）+ 契约用例集（09 §11.7.6） |

---


# 附录 A：术语表

| 术语 | 英文 / 枚举 | 定义 |
|------|-------------|------|
| 档口 | `Station` | 逻辑分组（非物理位置），绑定角色与品项反选规则，是品项归属的判定单位 |
| 角色屏 | `Role` | `Prep`（切配）/ `Cook`（制作）/ `Expo`（传菜），屏幕固定三类 |
| 阶段 | `WorkflowStage` | 品项流转中的一个工序位置 |
| 流转路径 | `StagePath` | 品项经过的阶段序列，如 `Prep,Cook,Expo` |
| 品项 | `DishItem` | 菜单基础资料 |
| 明细 / 菜品实例 | `OrderDetail` | 最小业务单元，划单与流转操作的对象；同品项多份 = 多条明细 |
| 份数 | `Qty` | 明细数量，支持小数 |
| 桌台 | `DiningTable` | 传菜与整桌划单的物理单位；**卡片分组键是业务键 `(OrderId, TableId)`**（不是桌台 UID，也不是关联行主键），桌号仅作展示、可随时改 |
| 无桌台 | `TableId = Guid.Empty` | 外卖 / 自提 / 外带等无实体桌位；用固定哨兵而非 NULL，业务键始终有效 |
| 订单-桌台关联 | `OrderTableRel` | **一条关联 = 一卡 = 订单在某张桌上的一份**；主键 `Uid`，业务键 `(OrderId, TableId)`（分组用业务键） |
| 联台 | — | 一个订单对应多个桌台 |
| 拼桌 | — | 多个订单对应同一桌台 |
| 划单 | Bump | 当前阶段完成并推进流转 |
| 整桌划 | — | 一次性划掉某桌台全部待制作菜品 |
| 桌台分组键（配置） | `BaseGroupMode = TableMode` | **配置页选项（基础分组模式，V1 默认）**：桌台模式内部按**业务键 `(OrderId, TableId)`** 分组，一条关联一卡，整桌划单（§3.1）；**不占屏幕 Tab** |
| 订单分组键（配置） | `BaseGroupMode = OrderMode` | **配置页选项（V2 预留）**：桌台模式内部改按**订单 UID**（`OrderId`）分组，与桌台分组键二选一；**不占屏幕 Tab** |
| 桌台模式 | `ActiveView = TableMode` | **屏幕 Tab ①**：按桌分组，一条 `OrderTableRel` 一卡，卡内逐条展示不合并（§3.1）；分组键由 `BaseGroupMode` 决定，不改变 Tab 数量 |
| 菜品模式 | `ActiveView = DishMode` | **屏幕 Tab ②**：按菜名归集——默认「合并形态」按合并条件把跨桌/跨单的同菜合成一张卡（§3.2）；开「拆成单份」则为逐条独立行（§3.3） |
| 拆成单份 | `SinglePortion`（屏端开关，默认关） | **菜品模式内的形态开关**：开 = 不分组不合并、每条明细一行、行内直接划单（即原「单菜视图」语义，§3.3）；关 = 合并形态（§3.2）。屏端可切、终端本地记忆，不写库、不递增 `ConfigVersion` |
| 模式切换 | `ActiveView`（运行时） | 屏幕上两个 Tab（桌台 / 菜品）实时切换，不发请求、不改配置、不递增 `ConfigVersion`（§3.0.2） |
| 合并条件 | `Merge_*` | **菜品模式 · 合并形态**中决定 `MergeKey` 的 7 个开关（§2.3.2） |
| 联台组卡 | `Merge_LinkedTable` | 桌台模式把多桌订单合并成一张卡（默认关）；行内必带桌台标签（§3.1.4） |
| 流转模式 | `FlowMode` | `Auto`（自动模式，V1 实现：划单即推到下一站）/ `Manual`（手动模式，设计保留、V2 实现） |
| 广播 | `Broadcast` | 同档口多屏的**唯一**分配模式：所有屏都可见，先划者生效（§2.9） |
| 催菜 | `IsRemind` | POS 推送的催菜标记 |
| 加急 | `IsRush` | POS 推送的加急标记 |
| 等叫 | `IsHold` | 暂缓制作（计时暂停） |
| 起菜 | `IsFire` | 解除等叫，开始制作（计时恢复） |
| 沽清 | `IsSoldOut` | 品项售罄标记 |
| 退菜 | `IsCancel` | 取消该明细 |
| 赠菜 | `IsGift` | 赠送菜品，正常流转 |
| 报损 | `Void` | 菜品作废，不计入出餐 |
| 终态 | — | `Done` / `Cancelled` / `Void` |
| Revision | `Revision` | 门店级单调递增序号，任何影响屏幕展示的变更都使其 +1，用于增量同步与漏单检测（§2.10） |
| 本机轮询 | Poll | 终端定时带 `sinceRevision` 向 Master 比对版本，发现漏推即补增量；网络开销约一次整数比较（§2.10.2） |
| 推送静默看门狗 | Push Silence Watchdog | 连接"显示正常"但长时间（默认 30s）无推送时，主动触发轮询，兜住"WS 未断但推送被吞"（§2.10.2） |
| 权威数据 | Authoritative Snapshot | 来自 Master 的全量/增量结果；客户端只以它为准，不自行推断状态 |
| 离线态 | Offline | 连续轮询失败或连接断开时的界面状态：只浏览、禁提交、显示提示条（§3.6） |
| 数据滞后 | Data Stale | 超过 `DataStaleSeconds`（默认 90s）无权威数据到达，界面挂常驻提示（§2.10.2） |

---

# 附录 B：待确认项

> 本表**只列尚未定论、会阻塞或影响实现口径**的事项；已定口径一律写进正文与 §1.6，不再列在此。
>
> **状态汇总（v7.12 实点）**：全表 **15 行** = 已决 **15** 行（全部划删除线，并已在下方「已决归档」留痕）+ **真待定 0 行**。
> 🎯 **待定项清零（v7.12）**——最后 6 条（#1 机器选型 / #6 屏数上限 / #7 菜品模式聚拢 / #8 台卡内同菜合并 / #14 撤销时间窗 / #15 跨屏撤销）已全部拍板：**4 条已决 + 2 条明确 V1 不做**，本表**不再有任何阻塞实现口径的未决事项**。
> **已决项保留划删行是为了留决策痕迹**，不是待办；行内「已决（版本）」说明与下方「已决归档」一一对应。

| # | 待确认项 | 当前建议 / 阻塞点 |
|---|----------|-------------------|
| 1 | ~~Master 机器选型~~ | **已决（v7.12）**：**4 核 8G / SSD / 千兆网口 / Win10 LTSC 工控机**（或迷你主机），见 §13.8 第 5 条 |
| 2 | ~~自动流转触发条件~~ | **已决（v6.96）**：触发条件**恒为"屏上划单"**，不存在定时自动推进；原 `AutoFlowEnable`(bit) 重构为 `FlowMode`(`Auto`/`Manual`)，`Auto` 为 V1 唯一实现口径，`Manual` 设计保留、V2 实现；`AutoFlowStages` 废止（见 §2.7 / §4.2 / D2） |
| 3 | ~~沽清业务规则~~ | **已决（v6.59）**：见 §2.18（粒度 / 两段式生效 / 三种时效 / 跨营业日失效 / 绝不隐式退菜） |
| 4 | ~~划单打印~~ | **已决（v6.24–v6.26）**：见 §16 打印子系统（三类票据、版式折行、ESC/POS 与图片双渲染） |
| 5 | ~~前厅进度查询~~ | **已决（v6.97）**：**不做独立前厅端、不新增只读页面**。用**综合屏 + 只读配置**（`EnableOperate = 0`）承担：隐藏所有写操作入口，仅保留全景查看、两模式切换、检索查询（§3.5 ②）。复用既有 `ActiveItems` 接口与终端鉴权，无新增 REST / 账号模型 |
| 6 | ~~单店终端数上限~~ | **已决（v7.12）**：**20 屏封顶**——20 屏 × 15s 轮询 ≈ 1.3 QPS，服务化下无压力；**> 30 屏**才需改「推送流 + 共享变更日志」，**留到后续评估、本版不做**（§13.4 / §13.8.1 ⑤） |
| 7 | ~~菜品模式 · 拆成单份形态是否增加「按品项聚拢」~~ | **已决（v7.12）：V1 不做**——保持平铺清单 + 检索过滤；「只读分组、不合并份数」的聚拢开关列为**后续可选增强**，不新增屏幕 Tab、不改 `ActiveView` 枚举（D9） |
| 8 | ~~桌台模式卡内是否同菜合并~~ | **已决（v7.12）：V1 不做**——卡内逐条展示（§3.0.4）；门店强诉求时再作为后续版本的屏幕级开关 |
| 9 | ~~联台期间加菜是否复用原单号~~ | **已决（v6.98）**：**订单号不变**——**联台本身就是同一个订单**（一单多桌，`OrderHeader 1—N OrderTableRel`），联台期间加菜走 `Order.Update` + **新 `LineNo`**，`OrderId` 不变、新增 `OrderDetail` 行，**天然不裂卡**。新行由 `DishLine.SourceTableId` 标注归属桌台（§10.3 / §4.6.1 / D11） |
| 10 | ~~部分退菜~~ | **已决（V1 支持）**：退菜按份（`CancelledQty`），已出品份改走报损；见 §4.7 |
| 11 | ~~POS 是否接受部分完成 / 部分退字段~~ | **已决（v6.99）**：① **"部分退"这个操作不存在**——KDS 无退菜按钮（`Action=ItemCancel` 已移除），退菜**只能 POS 发起**，退几份由 POS 说了算；且 KDS **不再对 POS 发起的退菜回执** `Item.Cancelled`（避免重复扣账）。② **部分完成由 POS 选择性接受**：POS 在对接时二选一声明 `SupportsPartialComplete`——**A 接受**（按份记账）或 **B 不接受**（自行累计直到整行 `true`）。③ 两条硬底线：**不允许静默丢弃事件**、**选择必须登记在对接文档**（§4.7.3 / §10.9） |
| 12 | ~~POS 是否支持 3 个新增出站事件~~ | **已决（v6.99）**：① **原表述有分类错误**——`Item.Notify` **不是出站事件**，方向是 **POS → KDS**（POS 告诉 KDS"已起菜/等叫/已出品"），不存在"POS 是否支持我发给你"。② 真正需要 POS 表态的是**出站**两个：`Item.Undo`（撤销划单）与 `Item.UnableToCook`（做不了，请 POS 处理），**POS 均可选择性接受**。③ 降级写死：`SupportsItemUndo=false` → **管理端 `EnableUndo` 强制禁用**（不允许单方面回退，否则账实不符）；`SupportsUnableToCook=false` → **隐藏「做不了」按钮**（改用沽清申请或口头）。④ `SupportsNotify=false` → KDS 按"下单即起菜"处理（§10.9 能力表） |
| 13 | ~~报损原因由谁填~~ | **已决（v6.99）**：**由 KDS 填**。报损原因是**内部成本归因**，只有厨房/管理端知道真实原因（做错/打翻/变质）；POS 只掌握"客人退了"，硬要它按 KDS 号段填只会被填成 `99 其他`。因此 **POS 发 `Item.Void` 时 `VoidReasonCode` 可缺省**（schema 本就是可选），KDS 收到后由**发起报损的操作人**在屏上/管理端选原因；POS 若顺手填了合法序号则直接采用、不覆盖（§2.17.4） |
| 14 | ~~撤销时间窗最终值~~ | **已决（v7.12）**：**默认 120 秒**（§2.19.7），可配范围 30~1800 秒不变；不再作为待定项，门店嫌短自行上调 |
| 15 | ~~综合屏是否启用跨屏撤销~~ | **已决（v7.12）**：`EnableManageUndo` **默认 0（关）**；跨屏撤销列为 **V1.1 可选**，仅在门店明确要求"综合屏替各档口纠错"时开启（§2.19.11） |

### 附录 B-已决归档（从待确认表迁出，保留决策痕迹）

| 原 # | 事项 | 决策与生效版本 | 落地位置 |
|:--:|:---|:---|:---|
| 1 | Master 机器选型 | **已决 v7.12**：4 核 8G / SSD / 千兆网口 / Win10 LTSC 工控机（或迷你主机） | 10 §13.8 第 5 条 |
| 6 | 单店终端数上限 | **已决 v7.12**：**20 屏封顶**（15s 轮询 ≈ 1.3 QPS）；> 30 屏才考虑推送架构，本版不做 | 10 §13.4 / §13.8.1 ⑤ |
| 7 | 菜品模式「按品项聚拢」 | **已决 v7.12：V1 不做**（保持平铺 + 检索）；聚拢开关列为后续可选增强 | 04 §3.3 / §13 附录 B |
| 8 | 桌台模式卡内同菜合并 | **已决 v7.12：V1 不做**（卡内逐条展示）；后续版本可作屏幕级开关 | 04 §3.0.4 |
| 14 | 撤销时间窗 | **已决 v7.12**：默认 **120 秒**（可配 30~1800 秒） | 03 §2.19.7 |
| 15 | 跨屏撤销 | **已决 v7.12**：`EnableManageUndo` **默认关**；V1.1 可选 | 03 §2.19.11 |
| 13 | 报损原因填报方 | **已决 v6.99**：由 KDS 填；POS 发 `Item.Void` 可缺省 `VoidReasonCode`，KDS 由报损操作人选择 | §2.17.4 |
| 12 | 三个新增出站事件 | **已决 v6.99**：`Item.Notify` 属**入站**（原分类错误）；出站 `Item.Undo` / `Item.UnableToCook` 由 POS 选择性接受，降级写入 §10.9 能力表 | §10.3 / §10.4 / §10.9 |
| 11 | 部分完成 / 部分退字段 | **已决 v6.99**：无"部分退"操作（退菜仅 POS 发起）；部分完成由 POS 声明 `SupportsPartialComplete` 选择性接受 | §4.7.3 / §10.9 |
| 9 | 联台加菜单号 | **已决 v6.98**：联台即同一订单，加菜订单号不变、`OrderId` 不变；`Order.Update` + 新 `LineNo` + `SourceTableId` 标归属；组卡不裂 | §3.1.4 / §4.6.1 / §10.3 / D11 |
| 5 | 前厅进度查询 | **已决 v6.97**：综合屏 + `EnableOperate=0` 只读态承担；不做独立端、不加 REST、不建账号模型 | §3.5 ②③ / §1.3 |
| 2 | 自动流转触发条件 | **已决 v6.96**：划单是唯一触发条件，无定时推进；`FlowMode` 取代 `AutoFlowEnable`；`AutoFlowStages` 废止 | §2.7 / §4.2 / §9.1 |
| 3 | 沽清业务规则 | **已决 v6.59**：粒度 / 两段式生效 / 三种时效 / 跨营业日失效 / 绝不隐式退菜 | §2.18 |
| 4 | 划单打印 | **已决 v6.24–v6.26**：三类票据、版式折行、ESC/POS 与图片双渲染 | §16 |
| 10 | 部分退菜 | **已决（V1 支持）**：按份退（`CancelledQty`），已出品份改走报损 | §4.7 |

---

*拆分版文档 **v7.12** 结束。全文口径以 §1.6（D1–D17）为准；术语以 §1.5 / 附录 A 为准。*
*后续可输出：① 建表 DDL（SQLite + SQL Server 双套）；② EF Core 实体类与迁移；③ 工作流引擎 C# 代码；④ 档口匹配伪代码 + 单元测试；⑤ 两模式页面组件（桌台 / 菜品 + 「拆成单份」开关）；⑥ 推送与轮询同步层。*
