# 品项未命中档口（STAGE_NO_STATION）运行期「有痕降级」口径

> 架构裁决 · t_e315ca67 · 2026-12-31
> 基线 main `4210bbb`；受影响 PRD：02 §2.4 / §2.5、03 §2.11.2 / §2.15.1、04 §3.5 / §3.5.2a、06 §5.1、07 §9.12、08 §10.5.1 / §10.5.2 / §10.5.4 / §10.6、09 §11.1、00 版本行（PM 同步）。
> 约定：**只增不改**——不改任何 08 已有字段的语义与取值域；不新增 HTTP 失败码；不改 `StageProgression` 既有语义；不把 Done 行塞回 `ActiveItems`。

---

## 1. 方案摘要（5 行）

1. **划单不拒绝、不滞留**：命中档口为空（含 `DishItemId` 查不到）时，划满整行仍落到 `Done` + `SkippedStages`（与今天写库结果一致），**但必须带一个降级码 `STAGE_NO_STATION`** 随 200 返回、随行下发、随操作留痕——「不允许静默当成已完成」落成**有痕降级**，而不是「阻断」或「卡在 原工序」。
2. **一行三面可见**：事前 `DetailRow.Warnings`（行上角标「未配档口」，划之前就知道这行没有档口屏承接）；事中 `BumpResponse.Warnings` / 批量逐条 `Warnings`（toast 明确「已直接完成，未经过档口」）；事后 `OperationLog.WarningCodes` + 日志（可查、可按码筛）。
3. **`dish is null` 容忍但可分辨**：运行期后果与无档口同族（行级同样带 `STAGE_NO_STATION`），但成因用独立诊断码 `DISH_ITEM_NOT_FOUND` 落到 `OrderCreate` 那笔 `OperationLog.WarningCodes` + `ILogger.LogWarning`，不进屏端、不拒单。
4. **自检从「要人点」变「自动跑」**：启动 + 配置投影重载（debounce）自动跑路由自检，写 `OperationLog(Action="RoutingSelfCheck", OperatorName="System", Result∈{Success,Rejected}, Remark="startup"|"config", AfterState="E:{e};W:{w};I:{i}")`（照抄 i18n 启动自检的形状）；`Overview.Alerts[]` 只增第 6 型 `RoutingSelfCheckErrors` 给管理端角标。
5. **行消失是对的**：`Done` 不进作业视图（PRD 03 §2.15.1）是既有一致口径，本裁决**不改**行集合；「划了去哪看」= 【我的划单记录】抽屉（`OperationLog` 读路径，可撤销），toast 里点明。

---

## 2. 现场复现链（代码事实，逐跳）

以下每条都可在当前 main 上核到；这条链解释了「划一下 → 行没了 → 下拉没了 → 零报错」。

| # | 跳 | 代码事实 |
|:-:|----|----------|
| 1 | 建单恒进 `Prep` | `PosEventService.BuildNewDetail`（`src/Kds.Api/Services/PosEventService.cs:5921-5923`）写死 `WorkflowStage = Prep`、`StageStatus = Waiting`、`StagePathSnapshot = 品类默认或 [Prep,Cook,Expo]`。`StageProgression.ResolveEntryStage`（`src/Kds.Core/StageProgression.cs:42-52`）**只有测试在调**（`tests/Kds.Core.Tests/StageProgressionTests.cs:137-171`），生产路径未接线 → 行一定从 Prep 开始，**[待办 · 未决 Q2]**。 |
| 2 | 命中档口集合＝空 | `SnapshotLoader.LoadAsync`（`src/Kds.Api/Snapshot/SnapshotLoader.cs:166-173`）：`dishById.TryGetValue(detail.DishItemId ?? Guid.Empty, out dish)`；`dish is null` → `matched = 空集`；否则 `StationMatcher.Match(stationRules, dish.Identity)`。`StationMatcher.Match` 跳过 `IsEnabled=false` 的档口（`src/Kds.Core/Engine/StationMatcher.cs:41-56`）。 |
| 3 | 无档口行**只在综合屏**可见 | `RowVisibility.CheckStations`（`src/Kds.Core/Engine/RowVisibility.cs:61-83`）：屏未绑档口且 `Type=Composite` → 不约束档口（放行）；档口屏（`HasStationScope=true`）→ 命中交集为空即不可见。→ 无档口品项只有综合屏看得见、也只有综合屏划得动。 |
| 4 | 划满 → 找不到有屏承接的下一站 | `BumpPolicy.Decide`（`src/Kds.Core/BumpPolicy.cs:253-262`）→ `StageProgression.Advance(Prep, path, served, matched=∅)` → `ScanFrom`（`src/Kds.Core/StageProgression.cs:129-140`）从 `current` 之后逐个问 `IsServedByAny`，全否 → `StageAdvanceTarget(stage:null, skipped:[Cook,Expo])` → `ResolveStageAfterBump` → `Done`、`ToStatus=Completed`、`Advances=false`。**`BumpPolicy` 全文没有读 `MatchedStationIds` 是否为空**（`grep MatchedStationIds src/Kds.Core/BumpPolicy.cs` 只作入参传递）——静默就静默在这里。 |
| 5 | 落库即「一次成功」 | `LineCommandService.ApplyBumpAsync`（`src/Kds.Api/Services/LineCommandService.cs:366-398`）写 `SkippedStages="Cook,Expo"`、`WorkflowStage=Done`、`StageStatus=Completed`、`StageCompleteTime`、并清跨日标记；`OperationLog`（同文件 `446-470`）`Result="Success"`、`Remark` 不写。回执 `Item.Complete`（`~L421-436`）与 `Order.Done`（`EnqueueOrderDoneAsync`，`709-767`：本行落终态且是订单最后一条非终态明细即入队）**照常发** → POS 侧一切"正常"。 |
| 6 | 行从屏上彻底消失 | `DisplayQueryService.TryAssembleSingle`（`src/Kds.Api/Services/DisplayQueryService.cs:233-237`）：终态行「不作业视图，也不推增量」；`SnapshotLoader` 的查询也只用 `Prep/Cook/Expo`（`SnapshotLoader.cs:74-80`）。屏端 `app.html` 的 `rebuild()`（`docs/ProtoType/app.html:4284`）与 `isPending()`（`app.html:4235`）把 `apiRank(row.Stage) >= view.rank` 的**活动行**摊进三份数据、给「已推进到下游」的行写 `S.marks=true`（`app.html:4340`）；`Done` 行不在 `rows` 里 → 没有 mark → `stageHasDone('待切配')`（`app.html:1005`）为 false → 工序页签下拉箭头不渲染（`app.html:1063` `STAGE_ARROW` 判定）。**用户看到的「已切配下拉没了 / 划了的菜去哪了」就是这条链的末端。** |
| 7 | 自检没人跑 | `RoutingCache.GetAsync`（`src/Kds.Api/Routing/RoutingCache.cs`）按 `ConfigRevision` **懒**重建；`RoutingSelfCheckService.GetSelfCheckAsync`（`src/Kds.Api/Routing/RoutingSelfCheckService.cs:57-135`）只读缓存、**不写 `OperationLog`**；启动钩子只有 i18n 自检（`src/Kds.Api/KdsApiHost.cs:439-453` → `I18nSelfCheckService.cs:320-345`，`AfterState = "E:{e};W:{w};I:{i};L:{langs}"`）。**实测那条 `E:0;W:0;I:0;L:3` 是语言包自检，不是路由自检**——`STAGE_NO_STATION` 是 `Error` 级（`src/Kds.Core/Routing/RouteModels.cs:84`）但没有任何自动触发点。 |
| 8 | 管理端也没入口提示 | `AdminOverviewService.LoadAlertsAsync`（`src/Kds.Api/Services/AdminOverviewService.cs:288-350`）只有 5 型 `OverviewAlertDto`（`CrossDayOpen`/`SoldOutPending`/`PrintBacklog`/`ArchiveFailed`/`OutboxDeadLetter`；契约注明「只增不改」，`src/Kds.Api/Contracts/OverviewContracts.cs:80-92`），没有路由自检这一型。 |

> 补充：`ErrorCode.StageNoStation` 已存在（`src/Kds.Core/Domain/Enums/ErrorCode.cs:60-61`，文案「品项未命中任何启用档口」，`src/Kds.Api/Contracts/ApiContracts.cs:76`），但**没有任何端点返回它**，08 §10.6 错误码表里也没有它；`ErrorCodeHttpStatus` 的 `_ => 409`（`ApiContracts.cs:49`）是它的兜底映射。本裁决**不把它变成 HTTP 失败码**（见 §3 D1）。

---

## 3. 关键决策

### D1（问题 1）划单：选 (c) 的强化版 ——「允许完成 + 有痕降级」

**裁决**：三态门店（`EnableWorkflowState = true`）下，本笔划单**划满整行**且 `MatchedStationIds` 为空 → 仍按现有语义落 `Done` + `SkippedStages`（写库结果与今天完全一致），但**整条链路必须带降级码 `STAGE_NO_STATION`**：

| 面 | 载体 | 内容 |
|----|------|------|
| 屏端事前 | `DetailRowDto.Warnings` | 行级 `["STAGE_NO_STATION"]` → 行上角标「未配档口」+ 悬浮说明 |
| 屏端事中 | `BumpResponse.Warnings` / 批量 `BatchItemResult.Warnings` | `ErrorCode="OK"` 不变，`Warnings=["STAGE_NO_STATION"]` → toast |
| 留痕 | `OperationLog.WarningCodes`（新列） | `StageComplete` 那笔写 `"STAGE_NO_STATION"`；`Result` 仍 `"Success"` |
| 运维日志 | `ILogger.LogError` | 一条含 `DetailId/OrderId/DishName/MatchedStations=0/SkippedStages` 的 Error 日志 |
| 配置面 | 路由自检（D3） | `STAGE_NO_STATION` Error 级，自动跑 + 管理端角标 |

**为什么不选 (a) 拒绝（409 `STAGE_NO_STATION`）**：
- 行会停在 `Prep` 永不可清 → 订单永远凑不齐「全部终态」→ `EnqueueOrderDoneAsync` 的 `Order.Done` 回执**永不入队**，POS 侧整单挂死；综合屏会堆满划不掉的行。**一处档口配置漏配 → 整单出不了餐**，比误完成更贵。
- 配置错误是管理端的问题，屏上师傅**没有处置手段**（改档口配置要管理端会话）；把不可处置的错误做成 409，只会训练师傅忽略红色提示，与「禁止静默」的目标相反。
- 08 §10.6 里 `STAGE_NO_STATION` 从未作为 HTTP 码存在（只在自检面），突然变成 409 是新语义，不是「只增」。

**为什么不选 (b) 允许但停在原工序 + 告警**：
- 「停在原工序」只能表达成 `RemainingQty=0` 而阶段不推进 —— 这正是 `BumpPolicy` 第 ④b 步自己定义的**异常态**（`src/Kds.Core/BumpPolicy.cs:169-176`）：「已无可划份数」再点返回 `DETAIL_ALREADY_COMPLETED`。行永久占屏、永远清不掉，同样把订单卡死；还得额外定义「异常态行怎么退菜/怎么解锁」，凭空造一个状态机分叉。

**为什么 (c) 是对的**：
- 与 PRD 02 §2.4 表格最后一行「某工序在本店**无屏承接** → 该工序自动跳过（不阻塞流转）」同源：运行期不能因为配置缺失卡住出餐（红线是「不阻塞流转」）。
- `StageProgression.Advance` 的既有语义与既有测试 `Advance_NoMatchedStation_NeverReachesAnyScreen`（`tests/Kds.Core.Tests/StageProgressionTests.cs:192-201`，断言 `skipped=[Cook,Expo]`）**一字不改**。
- 「不允许静默当成已完成」的落点被明确定义为：**有痕**（OperationLog.WarningCodes + Error 日志）+ **可见**（角标 + toast）+ **可发现**（自动自检 + 管理端角标）。「静默」才是被禁的东西，`Done` 不是。

**判据（一行，写死，不要扩写）**：

```
降级码触发 ⟺ EnableWorkflowState ∧ (本笔 RemainingQtyAfter == 0，即整行划满)
            ∧ MatchedStationIds.Count == 0
```

- **不是** `advance.Stage == null`（那是「下一站无屏承接」= `ROLE_NO_SCREEN`，合法跳过，**不得**带降级码——否则每个只开了两三块屏的小店会天天告警）。
- **不是**「每一站逐个判有没有屏」——只判命中档口集合的空/非空，一次判完。
- 部分划单（`RemainingQtyAfter > 0`）**不触发**：那一笔不推进、不完成，谈不上「当成已完成」。
- 二态（`EnableWorkflowState = false`）**不触发**：二态没有工序推进，「划单=完成」是模式定义本身（PRD 02 §2.6.3），不存在「静默跳过工序」这回事。二态无档口的配置错误照旧由路由自检报（自检与模式无关）。

**落点（给 coder，Core 层）**：
- `LineTransitionPlan` 尾加 `IReadOnlyList<string> WarningCodes`（默认空列表），`BumpPolicy.Decide` 在「本阶段划完」分支算出 `advance` 之后填（二态分支恒空）；`StageCompleteBatch` 把每条 `decision.Plan.WarningCodes` 透到 `BatchItemResult`。
- 常量放一处：`StageNoStation` 线上码字符串**复用** `ErrorCode.StageNoStation.ToWireName()`（与 `DisplayWarningCodes.ScreenNoStation` 的既有做法一致：`src/Kds.Workflow/Display/DisplayOutputs.cs:123-133`「与 ErrorCode 同一个线上码，不另立新码」）。不要另造 `STAGE_UNMATCHED` / `NO_STATION` 之类的别名。

### D2（问题 2）`dish is null`：容忍 + 可观测，但与「无档口」可分辨

**裁决**：
- **不拒单、不拒划单**（POS 已经下单；`OrderDetail.DishItemId` 保存 POS 给的 Guid，现状 `PosEventService.cs:5891` `DishItemId = dish?.Uid ?? line.DishItemId` 不改）。
- 运行期后果与「无档口」同族：行级 `DetailRowDto.Warnings` 带 `STAGE_NO_STATION`（师傅只关心「这行没有档口屏能看到」，不关心是"没配档口"还是"品项主数据缺失"）。
- 成因单独落诊断码 **`DISH_ITEM_NOT_FOUND`**：
  - `OrderCreate`（及 `LineCreated` 加菜）那笔 `OperationLog.WarningCodes` 写 `DISH_ITEM_NOT_FOUND`（同一事件多条明细去重，事件级码集合）；
  - 同时 `ILogger.LogWarning("DISH_ITEM_NOT_FOUND PosOrderNo={..} LineNo={..} DishItemId={..} DishName={..}")`。
  - **不进** `BumpResponse.Warnings`、**不进**屏端角标（屏端只认 `STAGE_NO_STATION`）。
- **不在 `Menu.Sync` 落告警**：`Menu.Sync` 只 upsert `DishItem`/`DishType`，**看不到档口拓扑**（`ProcessMenuSyncAsync`，`PosEventService.cs:3375+`）；且「某品项命中哪个档口」会随档口配置、启停变化，不是 Menu.Sync 时刻的静态事实。品项级的「无档口」判定唯一正确的家是**路由自检**（D3，它扫 `ActiveItems` 全量）+ 运行期投影（`SnapshotLoader` 每次重载现算 `matched`）。在 Menu.Sync 里判是第二套口径，迟早和自检打架。
- **不落 `EventLog`**：`EventLog.ProcessStatus` 的取值域是 POS 入站处理态（`Pending/Processed/Failed/Ignored`，`src/Kds.Infrastructure/Persistence/Entities/EventLog.cs`），往里塞告警会污染「入站事件处理」的语义和诊断包口径。

### D3（问题 3）自检 `STAGE_NO_STATION`：自动跑 + 留痕 + 管理端角标 —— 要

**裁决**：

1. **启动自动跑一次**：MasterSnapshot 首次加载完成后（启动钩子，与 i18n 自检同一处，`KdsApiHost.cs:439` 附近）异步跑一次路由自检；任何异常只 `LogWarning`，**绝不抛出、绝不阻塞启动**（照抄 i18n 钩子的 `catch (Exception) when (exception is not OperationCanceledException)`）。
2. **配置投影重载后自动跑**（debounce）：`MasterSnapshot.Load`（`ConfigRevision + 1`）触发 → 由后台服务合并 1.5 s 内的多次重载（一次管理端保存可能引发多次重载）→ 跑一次。
3. **留痕形状（照抄 I18nSelfCheck，不新立表）**：

   | 列 | 值 |
   |----|----|
   | `Action` | `"RoutingSelfCheck"`（新 Action 值；`AdminLogsService` 的 Action 白名单要同步只增一项，否则按 Action 筛不到） |
   | `OperatorName` | `"System"` |
   | `TerminalId` / `OrderId` / `DetailId` | `null` |
   | `Result` | `Errors > 0 ? "Rejected" : "Success"`（**只用既有 2 值**，`AdminLogsService.cs:48` `CanonicalResults=["Success","Rejected"]` 不动；Warning/Info 计数进 `AfterState`） |
   | `Remark` | `"startup"` 或 `"config"` |
   | `AfterState` | `"E:{errors};W:{warnings};I:{infos}"`（≤ 200 字符） |
   | `IsUndoable` | `false` |
   | `BusinessDate` / `OccurredAt` / `CreatedAt` | 同 i18n：`BusinessDay.BusinessDateOf(runAt, store.BusinessDayStartHour)` / 秒级 |

4. **去重**：与上一次已记录运行的三元组 `(E,W,I)` 相同 → **不写新行**（每次配置推送都写会刷屏；`ILogger` 仍留一条 Error）。首次运行必写。
5. **管理端角标**：`OverviewAlertDto` 第 6 型 `Type="RoutingSelfCheckErrors"`、`Count = 最近一次路由快照里 Level==Error 的 findings 条数`（读 `RoutingCache` 单例；未建过快照时 `Count=0`，**不要在概览请求里现场触发全量重建**——概览是 L3 汇总接口，不能因为看一眼首页就扫全量）。admin 概览「异常提醒」多一条「路由自检错误」。
6. `GET /api/Admin/Routing/SelfCheck` / `Health/SelfCheck` / CSV 报告**行为不变**（仍是实时读缓存）；本裁决只增加「自动触发 + 留痕 + 概览一型」。

### D4（问题 4）屏端提示：事前角标 + 事后 toast —— 要；「行不消失」—— 不做

**裁决**：

- **事前（待处理视角，划之前）**：`DetailRowDto.Warnings` 含 `STAGE_NO_STATION` → 行上角标「未配档口」（复用现有角标槽位/样式，不新造视觉体系）；卡片/详情悬浮说明：「该品项未配置档口：划单将直接完成，不经过任何档口屏」。
  这是「不能让人误以为菜做完了」最有效的一处——**在划之前就告诉师傅这菜没有档口在做**。
- **事后（刚划完）**：`BumpResponse.Warnings` 含 `STAGE_NO_STATION` → toast：「『{菜名}』未配档口，已直接完成（未经过档口）」+ 一处补救提示（「可在【我的划单记录】撤销」）。批量划单逐条同样处理（只对带码的行提示，不整批红）。
- **客户端不得自算**：不许用 `StagePath` / 档口列表在屏端反推「这行能不能到下一站」，只认 `Warnings`（与 `IsTimeout`/`IsWarn` 的 v7.20 口径一致：服务端算，客户端读）。
- **行消失不改**：`Done` 不在作业视图（PRD 03 §2.15.1），不为这个场景把 Done 行塞回 `ActiveItems` —— 那会同时污染 `CardSummaries` 计数、合并归集键、卡片分页、`FilteredOutCount` 与所有屏的可见性判定，代价远大于收益。「已切配」箭头（`stageHasDone`）依赖活动行，其消失与行消失**同因**，也由 D5 的口径回答，不在本卡改屏端渲染逻辑。

### D5「划了去哪看」的既有口径（只确认，不改）

- 划单落到 `Done` 的行，**作业视图看不到是设计如此**（PRD 03 §2.15.1 / 04 §3.9）。
- 「这一卡这一工序我刚划的 / 还来得及撤」的入口是 **卡尾下拉「本工序已切配」**（PRD 04 §3.5.2a），它依赖该行仍在活动集合里且 `LastBump*` 可撤 —— 对「划一下直接落 Done」的行**天然不成立**（没有下一站可停）。
- 「今天在我这块屏划过的」入口是 **【我的划单记录】抽屉**（读 `OperationLog`，`StageUndo` 仍可用 —— 现场 15:22:05 撤销成功即此路径）。toast 里点这一句就够，不新开入口。
- **既有缺口（另卡，不在本卡）**：`app.html` 的「已完成」页签（`apiRank('Done')=4`）在 `ActiveItems` 永不下发 `Done` 行的前提下**恒为空**；屏端没有接 `GET /api/Terminal/{terminalId}/Completed`。→ 未决 Q1。

---

## 4. 接口契约（可直接贴进实现卡）

### 4.1 新增常量：告警码（wire strings，UPPER_SNAKE）

> 这两码**不是** 08 §10.6 的 HTTP 错误码：**永远不会作为失败信封的 `ErrorCode` 返回**，客户端不得按 409/400 处理，也不得据此禁用按钮。它们只出现在 `Warnings[]` / `OperationLog.WarningCodes` / 自检码面。

| 码 | 值域 | 含义 | 出现位置 |
|----|------|------|----------|
| `STAGE_NO_STATION` | 既有（`ErrorCode.StageNoStation` / `RoutingSelfCheckCodes.StageNoStation`，**同一个线上码**） | 该行命中档口集合为空：不命中任何启用档口（类型反选未命中、被黑名单排除、档口全停用），或 `DishItemId` 在 `DishItem` 表查不到 | `DetailRow.Warnings`、`BumpResponse.Warnings`、`BatchItemResult.Warnings`、`OperationLog.WarningCodes`、自检 `Code` |
| `DISH_ITEM_NOT_FOUND` | 新（诊断码） | `OrderDetail.DishItemId` 在 `DishItem` 表查不到（主数据缺失 / 菜单未同步先到单） | **只**出现在 `OperationLog.WarningCodes`（`OrderCreate` / `LineCreated` 那笔）与 `ILogger.LogWarning` |

### 4.2 `DetailRowDto`（`ActiveItems` / `Poll` 增量 / SignalR 推送 同一份）

在尾部追加（既有字段一个不动）：

| 字段 | 类型 | 必填 | 说明 |
|---|---|:-:|---|
| `Warnings` | `string[]` | 是 | 行级告警码，**空数组 = 正常**。V1 取值只有一个：`["STAGE_NO_STATION"]`（三态门店且该行 `MatchedStationIds` 为空时）。二态门店恒 `[]`。同一行在 `ActiveItems` / `Poll` / 推送里**必须同值**（三处都走 `DisplayQueryService.ToDto`）。 |

计算口径：`StoreState.EnableWorkflowState && LineState.MatchedStationIds.Count == 0` → `["STAGE_NO_STATION"]`；否则 `[]`。**0 查库**（`MatchedStationIds` 是投影现成值）；**不得**在屏端反推。

JSON 示例（切片）：

```json
{ "DetailId": "…", "DishName": "雪碧", "Stage": "Prep", "StageStatus": "Waiting",
  "Qty": 1, "CompletedQty": 0, "RemainingQty": 1, "IsTimeout": false, "IsWarn": false,
  "TableSortOrder": 12, "Warnings": ["STAGE_NO_STATION"] }
```

### 4.3 `BumpResponse`（`POST /api/Terminal/{terminalId}/Bump`，200 成功响应）

尾部追加：

| 字段 | 类型 | 必填 | 说明 |
|---|---|:-:|---|
| `Warnings` | `string[]` | 是 | 本次操作的降级码，空数组 = 正常完成。三态 + 整行划满 + 命中档口为空 → `["STAGE_NO_STATION"]`；部分划单 → `[]`；正常推进 → `[]`；`ErrorCode="DUPLICATE_EVENT"` 的幂等重放 → `[]`。 |

**既有字段语义与取值一个字不改**：`ErrorCode="OK"`、`FromStage="Prep"`、`ToStage="Done"`、`StageStatus="Completed"`、`IsFullComplete=true`、`Advances=false`、`NextStage=null`。

```json
{ "ErrorCode": "OK", "DetailId": "…", "OperationUid": "…", "Qty": 1, "RemainingQty": 0,
  "Version": 2, "FromStage": "Prep", "ToStage": "Done", "StageStatus": "Completed",
  "IsFullComplete": true, "Advances": false, "NextStage": null,
  "Revision": 10291, "ServerNow": "2026-12-31T15:21:45+08:00",
  "Warnings": ["STAGE_NO_STATION"] }
```

### 4.4 批量划单逐条结果（`StageCompleteBatch` / 整桌划 / 多选划）

`BatchItemResult`（`src/Kds.Core/Domain/BatchBumpContracts.cs`，08 §10.5.4 `Results[]`）逐条追加 `Warnings: string[]`（空数组 = 正常）；`BatchBumpResult` 既有 `BatchUid` / `Results` / `ErrorCode`（批次级）不动：

```json
{ "BatchUid": "b7d1…",
  "Results": [ { "DetailId": "a1b2…", "Qty": 1, "Success": true, "ErrorCode": null, "ErrorMessage": null, "Warnings": ["STAGE_NO_STATION"] },
               { "DetailId": "a1b3…", "Qty": 1, "Success": true, "ErrorCode": null, "ErrorMessage": null, "Warnings": [] } ] }
```

- 降级**不是失败**：`Success` 仍 `true`、`ErrorCode` 仍 `null`、`ErrorMessage` 仍 `null`；`BatchBumpResult.ErrorCode`（批次级）仍 `null`。
- 失败行（如 `VERSION_CONFLICT`）`Warnings` 为 `[]`（失败行没有发生降级）。

### 4.5 `OperationLog` 新列 `WarningCodes`（只增列）

| 项 | 约定 |
|----|------|
| 列 | `WarningCodes` `nvarchar(200) NULL`（SQLite `TEXT NULL`）；两份 DDL + EF 实体/配置/迁移同步（只增列，不动任何既有列） |
| 值 | 分号分隔、去重、稳定顺序的告警码集合；无 = `NULL`（不是空串）。超过 200 字符按码边界截断（V1 最多 2 个码，不会触发） |
| 写点 A | `Action="StageComplete"` 那笔：`Warnings` 非空时写 `"STAGE_NO_STATION"`。**`Result` 仍 `"Success"`**、`Remark` 仍不写、`SkippedStages` 仍写 `OrderDetail.SkippedStages`（不动） |
| 写点 B | `Action="OrderCreate"` / `Action="LineCreated"` 那笔：该事件里存在 `dish is null` 的明细 → 写 `"DISH_ITEM_NOT_FOUND"`（事件级去重） |
| 不写点 | `StageUndo` / `StageRedo`（重划按新一笔重新判定，原行 `WarningCodes` 是历史事实不随撤销清除）/ `SelfCheckReport` / `RoutingSelfCheck`（自检行本身不带 `WarningCodes`） |
| 读端 | `AdminOperationLogDto` 尾 + `WarningCodes`（`string?`）；`GET /api/Admin/Logs?kind=Operation` 原样返回；关键字检索 `Remark LIKE` 不动（可另加 `?warningCode=` 精确筛，非本卡必须） |

### 4.6 路由自检自动运行的 `OperationLog` 行

`Action="RoutingSelfCheck"`、`OperatorName="System"`、`Result ∈ {"Rejected","Success"}`、`Remark ∈ {"startup","config"}`、`AfterState="E:{e};W:{w};I:{i}"`（见 §3 D3 表）。

- 触发 1：启动完成、首次投影加载后一次（`Remark="startup"`）；
- 触发 2：`ConfigRevision` 变化后 debounce 1.5 s 合并一次（`Remark="config"`）；
- `(E,W,I)` 与上一次记录相同 → 不写新行；写库失败只 `LogWarning`。

### 4.7 `Overview.Alerts[]` 第 6 型

`GET /api/Admin/Overview` → `Alerts[]` 尾追加：

```json
{ "Type": "RoutingSelfCheckErrors", "Count": 0 }
```

- `Count` = 最近一次路由快照 `Findings` 中 `Level == "Error"` 的条数；`RoutingCache` 尚未建过快照时 `0`（**不在此请求里触发重建**）。
- 既有 5 型不动（`OverviewAlertDto` 契约注明「只增不改」）。

---

## 5. 不改的清单（防止卡面被理解成"顺手改一下"）

| 不改 | 理由 |
|------|------|
| `StageProgression.Advance` / `ScanFrom` / `ResolveEntryStage` | 纯「有屏承接」语义，既有测试锁死；降级判定在上层（`BumpPolicy`） |
| `OrderDetail.SkippedStages` 语义与写法 | `SkippedStages` 仍 = 系统序上被跨过的工序（含无屏承接与无档口）；**它是工序事实，不是错误码**，别往里拼 `STAGE_NO_STATION` |
| `OrderDetail.WorkflowStage/StageStatus` 落点 | 仍 `Done` / `Completed`（D1） |
| `OperationLog.Result` 值域 | 仍 `Success` / `Rejected`；告警走新列 |
| `OperationLog.Remark` 语义 | StageComplete 仍不写；不把码塞进 `Remark` 冒充备注 |
| `ActiveItems` 行集合 / `CardSummary` 计数 | Done 行仍不下发 |
| POS 出站契约（`Item.Complete` / `Order.Done`，`docs/Prd/schema/`） | POS 不关心档口降级；现有 `SkippedStages` 透出已够 |
| `EventLog` | 入站处理态语义不掺告警 |
| `DetailRowDto` / `BumpResponse` 既有字段语义 | 只能尾加 |
| `Menu.Sync` 行为 | 不看档口拓扑（D2） |

---

## 6. 边界用例表（★ = 最容易实现跑偏）

| # | 场景 | 输入 | 期望 | 落点 |
|:-:|------|------|------|------|
| B1 | 无档口品项（dish 存在、反选 0 命中），三态，综合屏一次划满 | `matched=∅`、`Qty=1/Remaining=1`、`Stage=Prep` | 200 `OK`；`ToStage=Done`、`StageStatus=Completed`、`Advances=false`、`NextStage=null`；`OrderDetail.SkippedStages="Cook,Expo"`；`BumpResponse.Warnings=["STAGE_NO_STATION"]`；`OperationLog.Action="StageComplete"`、`Result="Success"`、`WarningCodes="STAGE_NO_STATION"`；`ILogger.LogError` 一条；`Item.Complete` + `Order.Done` 照常入 Outbox | Core `BumpPolicy`、Api `LineCommandService` |
| B2 ★ | 同上，但先部分划单 | `Qty=2`，先划 `Qty=1` | 第一笔：`ToStage=Prep`、`StageStatus=Doing`、`Advances=false`、`Warnings=[]`、`WarningCodes=null`（**不降级**）；行级 `DetailRow.Warnings` 仍 `["STAGE_NO_STATION"]`（角标从建单起就在）；第二笔（划满）才带 `["STAGE_NO_STATION"]` | 判据必须挂在「划满」分支，不能挂在 `Decide` 入口 |
| B3 ★ | `DishItemId` 在 `DishItem` 查不到 | 明细 `DishItemId=guid 不存在`，三态 | 行级 `Warnings=["STAGE_NO_STATION"]`；划满时 `BumpResponse.Warnings=["STAGE_NO_STATION"]`（**不是** `DISH_ITEM_NOT_FOUND`）；`OrderCreate` 那笔 `OperationLog.WarningCodes="DISH_ITEM_NOT_FOUND"` + `LogWarning`；不拒单 | 两个码分属两个面，别混写 |
| B4 ★★ | 有命中档口、但下一站无屏承接（`ROLE_NO_SCREEN`） | `matched={S1}`，S1 只承接 `Prep`，`Path=[Prep,Cook,Expo]` | `Prep` 划满 → `Done` + `SkippedStages="Cook,Expo"`；**`Warnings=[]`、`WarningCodes=null`**（合法跳过，不是降级）；自检报 `ROLE_NO_SCREEN`（不报 `STAGE_NO_STATION`） | 最易跑偏：把 `advance.Stage == null` 当判据 → 把合法跳过也报成降级 |
| B5 | 多档口、只命中部分工序：`matched={S1,S2}`，S1 承接 `Prep`，S2 承接 `Cook`，`Expo` 无屏 | `Path=[Prep,Cook,Expo]` | Prep 划满 → `Cook`（`Advances=true`、`NextStation=S2`、`Warnings=[]`）；Cook 划满 → `Done`、`SkippedStages="Expo"`、`Warnings=[]` | 只判集合空/非空，不做逐站判定 |
| B6 ★★ | 有命中档口、但**当前工序**无屏承接 | `matched={S2}`，S2 只承接 `Cook`；行仍在 `Prep`（建单恒 Prep） | 综合屏 Prep 划满 → `matched` 非空 → 按 `ROLE_NO_SCREEN` 跳过 Prep 之后找 `Cook`（有屏）→ `ToStage=Cook`、`Advances=true`、`Warnings=[]`；**不出现降级码**（它与 B1 只差 `matched` 是否为空） | 同时暴露 §2 跳 1 的未接线（未决 Q2） |
| B7 ★ | 二态模式（`EnableWorkflowState=false`） | 无档口品项，`Stage=null` 划单 | `ToStage=Done`；`Warnings=[]`；`WarningCodes=null`；行级 `Warnings=[]`（无角标）；自检仍可报 `STAGE_NO_STATION`（自检与模式无关） | 别把二态也拉进降级：二态没有「跳过工序」这回事 |
| B8 | 降级后撤销 / 重划 | 对 B1 那笔 `StageUndo`，再 `StageRedo` | 撤销：回 `Prep`、`StageStatus=Waiting`；原 `OperationLog` 行的 `WarningCodes="STAGE_NO_STATION"` **保留**（历史事实）；撤销那笔 `WarningCodes=null`。重划：按新一笔重新判定，再带 `["STAGE_NO_STATION"]` | 不要把 `WarningCodes` 挂到撤销上或试图回滚 |
| B9 | 幂等重放（同 `ClientEventId`） | 重发 B1 的 Bump | 200 `ErrorCode="DUPLICATE_EVENT"`、`Warnings=[]`、不新增 `OperationLog`（原行已带码） | 幂等分支要显式给空数组 |
| B10 | 整桌划 / 多选划混批 | 3 行无档口 + 2 行正常 | 5 条全 `Success=true`；无档口 3 条 `Warnings=["STAGE_NO_STATION"]`、其余 2 条 `[]`；各自 `OperationLog` 行按行带码 | `Results[].Success` 不因降级变 false |
| B11 | 配置修复后 | 管理端把品类配上档口 → 投影重载 | 活动行的 `DetailRow.Warnings` 立刻变 `[]`（`matched` 重算）；已 `Done` 的历史行不变；自检 `STAGE_NO_STATION` 条数下降；`RoutingSelfCheck` 自检行写 `Remark="config"` | 别缓存行级 `Warnings` 到别处 |
| B12 | 被反选黑名单排除 / 档口被停用 | `ExcludeItemIds` 命中品项；或唯一命中的档口 `IsEnabled=0` | `matched=∅` → 与 B1 完全一致（`STAGE_NO_STATION`）；自检同样报（停用档口不参与 `Match`） | 「停用一个档口」就能让一批品项降级 —— 运维须知（§8 Q4） |
| B13 | 综合屏自己绑了档口（`HasStationScope=true`） | 无档口行不该出现 | 该行在这块屏上**不可见**（`RowVisibility` 档口交集为空）→ 既无角标也划不了；只有「未绑档口」的综合屏能看到并触发降级 | 别用「是不是综合屏」代替「有没有命中档口」 |
| B14 | 并发两屏同时划同一条无档口行 | 两个 `Bump` 同 `Version` | 先到者 200 + `Warnings=["STAGE_NO_STATION"]`；后到者 409 `VERSION_CONFLICT`、`Warnings=[]` | 失败信封不带 `Warnings` |
| B15 ★ | 自检自动运行失败隔离 | 启动时 DB 不可用 / 配置重载抛异常 | 只 `LogWarning`，**不阻塞启动、不影响配置保存响应**；不写 `OperationLog`；`RoutingSelfCheckErrors` 角标读上次快照（或 0） | 不能因为告警把主流程带崩 |
| B16 | 自检去重 | 连续两次配置保存，`(E,W,I)` 相同 | 只写 1 行 `RoutingSelfCheck`；`ILogger.LogError` 仍每次留条 | 别每次保存都插一行 |

---

## 7. 受影响 PRD 章节（PM 同步清单）

| 文档 | 位置 | 要改什么 |
|------|------|----------|
| KDS-02 | §2.4 L320（「若品项未命中任何档口…」） | 改写成有痕降级口径：**允许完成、必须带 `STAGE_NO_STATION` 降级码**（行级 Warnings / Bump 响应 / OperationLog.WarningCodes / Error 日志），不得静默；引用本设计 §3 D1 |
| KDS-02 | §2.5（`CurrentStationId` 候选为空 / 未命中档口） | 补一句：命中档口为空时 `CurrentStationId` 仍不写（现状），降级码见 §2.4 |
| KDS-02 | §2.6.4 状态转移表「无下一阶段 → Done」行 | 副作用列补「命中档口为空时带 `WarningCodes=STAGE_NO_STATION`」 |
| KDS-03 | §2.11.2 自检表 `STAGE_NO_STATION` 行 | 补「运行期：降级不静默（02 §2.4）；自检启动 + 配置变更后自动运行；概览告警第 6 型」 |
| KDS-03 | §2.15.1（作业屏可见性 / 已完成） | 明确「划一下直接落 Done 的行不进作业视图；撤销走我的划单记录 / StageUndo」 |
| KDS-04 | §3.5（工序页签下拉）/ §3.5.2a（本机完成子视图） | 明确「已切配/已制作箭头只由活动行决定；落 Done 的行不出现」；新增 §3.x 行级角标「未配档口」+ toast 文案（六语 key 见 09） |
| KDS-06 | §5.1 / 自检钩子段 | 补「路由自检自动运行（启动 + 配置重载 debounce）+ `OperationLog(Action="RoutingSelfCheck")` + 概览第 6 型告警」 |
| KDS-07 | §9.12 `OperationLog` | 新增列 `WarningCodes nvarchar(200) NULL`；两份 DDL 同步 |
| KDS-08 | §10.5.1 `DetailRow` | 尾 +`Warnings`（`string[]`，空=正常；V1 值 `STAGE_NO_STATION`） |
| KDS-08 | §10.5 / §10.5.4（Bump 响应、批量逐条） | 尾 +`Warnings`；`BatchItemResult` 逐条 +`Warnings` |
| KDS-08 | §10.6 错误码表 | **不新增** HTTP 码；新增一小节「§10.5.9 告警码（非 HTTP 错误码）」列 `STAGE_NO_STATION` / `DISH_ITEM_NOT_FOUND` 及出现位置 |
| KDS-08 | §10.5 端点表 / 概览段 | `Overview.Alerts[]` 第 6 型 `RoutingSelfCheckErrors` |
| KDS-09 | §11.1 屏端内联六语 | +3 条（角标「未配档口」/ 悬浮说明 / toast）→ `APP_I18N_EXTRA` |
| KDS-UI清单 | 角标与提示 | 行级角标「未配档口」（作业屏 待处理视角）+ toast |
| KDS-00 | 版本行 | 下一版号一条（PM 维护） |
| KDS-实施检查表 | §5.A L211 | `STAGE_NO_STATION` 写「高」与 03 §2.11.2「致命」不一致（既有 C2）→ 统一为「致命」 |
| docs/Design/core-engine-design.md | §5 R13 行（L761） | 「记 `Error: STAGE_NO_STATION`，该工序按'无屏承接'跳过」→ 补「有痕降级，见 stage-no-station-degradation.md」 |
| docs/ProtoType/app.html | 行级角标 + toast | 依 04/09 改；`apiRank`/`stageHasDone` 不动 |

---

## 8. 未决问题（需 PM / 用户拍板）

| # | 问题 | 我的建议 |
|:-:|------|----------|
| Q1 | `app.html`「已完成」页签在 `ActiveItems` 永不下发 `Done` 行的前提下**恒为空**（屏端没接 `GET /Terminal/{id}/Completed`）——是否另立卡接上？ | 另立卡（屏端）· 本卡不做；不做的话「划了去哪看」只有【我的划单记录】一条路 |
| Q2 | `StageProgression.ResolveEntryStage` 生产路径**未接线**（建单恒进 `Prep`，见 §2 跳 1）：有档口但 Prep 无屏承接的行（B6）会先出现在 Prep，再靠划单才跳走 | 另立卡修「订单接入按首站有屏承接选站」（改 Order.Create 的初始 `WorkflowStage`）；**不要**和本卡混做 |
| Q3 | 只用综合屏、不配任何档口的门店 → 全部品项未命中 → 自检全量 `STAGE_NO_STATION` Error、概览角标长期亮红 | 若产品承认「无档口门店」是合法态，自检需豁免或降级为 Info —— 要 PM 定；本裁决按 PRD 03 §2.11.2「致命」执行 |
| Q4 | 是否要把「无档口划单」升级成**二次确认**（默认 409 `STAGE_NO_STATION`，屏端确认后带 `ConfirmNoStation=true` 重提）？ | **不推荐**：整桌划混批会变成"逐条失败 + 重新确认提交"，屏端要加一层对话框与重提流程，且 194/209 未配档口的现状下会连续弹 194 次确认；本裁决的角标已经让问题「在划之前」可见 |
| Q5 | 「停用一个档口」会让一批品项当场变无档口（B12）→ 是否要在管理端保存档口时先跑自检、把新增 `STAGE_NO_STATION` 条数摆在保存确认里？ | 推荐（与「保存即拦」同精神）；本卡只出建议，不扩范围 |
| Q6 | 概览加第 6 型告警要改 admin 原型 `OV_ALERTS`（`docs/ProtoType/admin.html:1131`）与文案六语 | 接受；文案建议「路由自检错误」 |
| Q7 | 实施检查表把 `STAGE_NO_STATION` 标「高」、03 §2.11.2 标「致命」（既有 C2 不一致） | 统一为「致命」 |
| Q8 | 角标/toast 的中文原文 key 命名（建议：「未配档口」/「该品项未配置档口：划单将直接完成，不经过任何档口屏」/「『{name}』未配档口，已直接完成（未经过档口）· 可在【我的划单记录】撤销」） | 由 PM/前端定稿；09 §11.1 记账 |

---

## 9. 验收清单（给 tester 的最小证据集）

1. **单测（Core）**：`BumpPolicy` — B1/B2/B4/B5/B6/B7/B10 各 1 例（`WarningCodes` 只在「三态∧划满∧matched=∅」出现）。
2. **单测/集成（Api）**：B1 落库断言 `OrderDetail.SkippedStages="Cook,Expo"`、`WorkflowStage=Done`、`OperationLog.WarningCodes="STAGE_NO_STATION"`、`Result="Success"`、`Order.Done` 仍入 Outbox；B3 `OrderCreate` `WarningCodes="DISH_ITEM_NOT_FOUND"`；B8/B9 撤销与幂等；B14 并发。
3. **契约（DTO 序列化）**：`DetailRowDto` / `BumpResponse` / `BatchItemResult` 新增 `Warnings` 为 `string[]`、缺省 `[]`（不是 `null`）；既有字段名/Casing 不变。
4. **自检钩子**：启动后自动出现 1 行 `OperationLog(Action="RoutingSelfCheck", OperatorName="System", Remark="startup", Result="Rejected"|"Success", AfterState="E:…;W:…;I:…")`；再保存一次档口配置（不改结构）→ 因 `(E,W,I)` 相同**不新增**行；改坏档口 → 新增 `Remark="config"` 行且 `E` 变化；启动时 DB 故障不影响启动（B15）。
5. **概览**：`GET /api/Admin/Overview` 的 `Alerts[]` 末项 `{"Type":"RoutingSelfCheckErrors","Count":N}`，`N` 与路由自检 `Summary.Errors` 一致；`RoutingCache` 未建快照时为 0 且不触发重建。
6. **屏端（可选，若同卡带屏端）**：无档口行角标「未配档口」；划单后 toast 文案；正常行无角标；二态门店无角标。
7. **回归**：`StageProgressionTests.Advance_NoMatchedStation_NeverReachesAnyScreen` 仍绿；`ROLE_NO_SCREEN` 场景（B4）不出现 `STAGE_NO_STATION`（防过度告警）。
