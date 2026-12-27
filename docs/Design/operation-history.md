# 操作历史视图与撤销闭环架构方案（PRD §2.19 屏幕级「我的划单记录」+ UndoRate 指标 + 补打作废单）

> **卡**：t_64280dc8（architect 架构方案卡）· **分支** `wt/t_64280dc8`
> **产出**：本文件。**本卡只出方案 + 契约 + 边界用例**，不改 `src/`、`docs/Prd/`、`schema/`、两份 DDL、原型、语言包 json、`tests/`；实施由 PM 拆卡后按本文执行。
> **输入真值顺序**（冲突时按此裁决）：卡面「已落地（不要重做、不要推翻）」→ 本方案 §1 口径裁决 → PRD v7.15 `KDS-03 §2.19 §2.15.1 §2.13` / `KDS-04 §3.5 §3.5.2a` / `KDS-07 §9.12 §9.22 §9.23` / `KDS-08 §10.5 §10.5.4 §10.6` / `KDS-09 §11.1` / `KDS-12 §16` → `docs/Design/{reporting,print-subsystem,core-engine-design}.md` → 已合并代码（见下）。
> **代码现状（已核对 2026-12-27 / main `747526e`）**：
> - **撤销后端已落地（不重做）**：`UndoPolicy`（`src/Kds.Core/UndoPolicy.cs`，六步：开关 → 归属 → 已撤销 → 时间窗 → 状态未被越过 → Version）/ `UndoPlanPolicy` / `UndoBatchPolicy` / `UndoPlan`（`src/Kds.Core/Domain/UndoPlan.cs`）；`POST /api/Terminal/{terminalId:guid}/Undo`（`src/Kds.Api/Endpoints/KdsEndpoints.cs:134`）→ `LineCommandService.UndoAsync`（`LineCommandService.cs:199`）→ `ApplyUndoAsync`（`:476`，同事务写 `OrderDetail` + `OperationLog.RevertedAt/By/IsUndoable=false` + 新 `StageUndo` 行 + Outbox `Item.Undo`；提交后脏日 + 快照 + `LineReverted` 推送）。
> - **`OperationLog` 字段全齐**（`Entities/OperationLog.cs` + 两份 DDL）：`FromStage/ToStage/FromStatus/ToStatus/Qty/VersionAt/IsUndoable/RevertedAt/RevertedBy/BatchUid/RedoOfOperationUid/RedoAt/BusinessDate/OccurredAt/CreatedAt/Result`；索引 `IX_OperationLog_Biz (TerminalId, BusinessDate, CreatedAt)`、`IX_OperationLog_Undo (TerminalId, BusinessDate, IsUndoable, RevertedAt)`、`IX_OperationLog_Batch`、`UX_OperationLog_ClientEventId`（过滤唯一）。
> - **错误码已建**：`UNDO_WINDOW_EXPIRED / UNDO_STATE_ADVANCED / UNDO_ALREADY_REVERTED / UNDO_CONFLICT / UNDO_DISABLED / UNDO_NOT_OWN_ACTION / BatchUndoPartialBlocked`（`ErrorCode.cs` + `ApiContracts.cs` `ErrorCodeText` / `ErrorCodeHttpStatus`；`ErrorCodeHttpStatus.Map` 的 `_ => 409` 覆盖未显式列出的撤销码）。
> - **配置已建（实体/快照/种子/语言包齐）**：`StoreConfig.{EnableUndo, UndoWindowSeconds, UndoScope, UndoRequireSameOperator, UndoPrintVoidSlip, EnableManageUndo}`（`StoreConfig.cs`）；`StoreState` 含撤销 5 字段 + `ToUndoOptions()`（`SnapshotModels.cs`）；`SnapshotLoader.LoadStoreAsync` 已填；`SeedData` 默认 `UndoScope=PerDetail`。
> - **已完成视图实时判定已落地**：`CompletedQueryService.ComputeUndoBlockedReason`（`:404`，`version != versionAt + 1` 判 Version），DTO `CompletedItemDto.{Undoable, UndoBlockedReason}`。
> - **报表侧**：`DailyStoreStat.UndoCount (int)` / `UndoRate (decimal(5,4))` 列已建；`ReportStatBuilder.Build` 恒写 `UndoCount=0 / UndoRate=0`（C17，`reporting.md` §3.4 / Q7 已关）；`DailyDimStat` **没有**撤销列、也**没有** `StageCompleteCount`；`ReportKpisDto` 无撤销字段；`ReportCalcVersion.Current = 1`、`ReportStatBuilder.CalcVersion = 1`；`ReportAggregator.LoadInputCoreAsync` 固定 4 条业务查询（无 `OperationLog` 查询）。
> - **打印子系统（部分落地）**：`PrintJobFactory` 已实现 `Kind=Cancel` 作废筛选（`Pending/Failed → Cancelled + ErrorCode=SOURCE_REVOKED`，`Success` 不动，`print-subsystem.md` B17）；`PrintTaskSink` 经 `AddKdsPrinting()` 注册（`KdsApiHost.cs:173`）；`PrintJobStatuses = {Pending, Failed, Cancelled, Success}`；`PrintJob` 无 `OperationUid` 列。**队列执行端（`PrintDispatcher`/端点）在未合并分支**；**`IPrintTaskSink.EnqueueAsync` 在 main 无任何调用点（`LineCommandService.BumpAsync` 未挂打印入队）** —— 见 C7。
> - **原型/语言包**：`docs/ProtoType/app.html` **没有** A-07 抽屉（只有 5 秒 toast 本地 demo 撤回：`mark` / `bumpDishCard` / `whole` / `unmark`）；`docs/ProtoType/wireframe/app-drawers.html` 有 A-07 线框；`docs/Design/lang/*.json` 已有 `scr.myDone.{title,empty,expired,reprint,undoWindow}`、`cfg.store.undo*.{label,hint}`、`error.undo*.{title,hint}`、`status.*`、`common.label.*`、`adm.report.range.*`、`adm.report.kpi.*`、`print.ticket.void`、`print.print.footer.void`。
> - **管理端门店配置写端点** `GET/PUT /api/Admin/StoreConfig`（PRD 08）在 main **未实现**（`grep` 0 命中）——本方案不补，见 Q13。
> **范围**：V1 = 历史查询端点（`GET /api/Terminal/{terminalId}/MyOperations`）+ 实时判定纯函数与写路径守卫 + 撤销率指标（L3 列/聚合器/KPI）+ 打印作废单（`VoidSlip` 模板类型 + 事后任务）+ 二次确认契约 + A-07 抽屉 UI 契约 + 多语言 + 边界用例。**不做**：整批撤销端点（Q4）、`AllOperations`（Q3）、重划 5 秒倒计时（属工作屏，§2.19.12 已另案）、`EnableManageUndo` 跨屏撤销（V1.1）。

---

## 0. 方案摘要

1. **历史查询**：新增 `GET /api/Terminal/{terminalId}/MyOperations?range=today|5d|7d|30d|3m&businessDate=&operatorName=&undoableOnly=&page=&pageSize=`。只列 `Action='StageComplete' AND Result='Success'` 的记录（撤销流水不列为行，以原行 `Reverted=true` 置灰呈现）；一次走 `IX_OperationLog_Biz`（`TerminalId, BusinessDate, CreatedAt`）取该屏该窗口全部行（**上限 2000 行安全阀 `Truncated`**，PRD 07 量级「当天几百条」），**在内存里逐行用新纯函数 `OperationHistoryPolicy.Decide` 实时判定** → 过滤 `undoableOnly` → 分页；响应带抽屉头 `Stats { StageCompleteCount, UndoableCount, RevertedCount }`（**不受 `undoableOnly` 影响**）。
2. **实时判定与 `UndoPolicy` 的关系 = 复用 + 四个守卫（G1–G4）**：新纯函数 `OperationHistoryPolicy.Decide`（`src/Kds.Core`）内部**原样调用既有 `UndoPolicy.Decide`**（唯一六步真源，不改它），只补：① **前置** `Action/Result` 守卫（G1，防撤 `StageUndo`/非成功记录）；② **前置**营业日只读（G3：`BusinessDate != 今天` → 列表 `HISTORY_READONLY`、POST `UNDO_WINDOW_EXPIRED` + `Reason=CrossBusinessDay`）；③ Version 比较改为 `line.Version == VersionAt + 1`（G2：调用时传 `ExpectedVersion = (VersionAt ?? -1) + 1`，与 `CompletedQueryService` 既有口径一致）；④ **后置** `UndoScope=LastActionOnly` 闸（G4：非本屏当日最新一条 `StageComplete` → 新错误码 **`UNDO_NOT_LAST_ACTION`** 409）。**写路径 `LineCommandService.UndoAsync` 改调同一函数** → 「列表说能撤 ↔ 端点真能撤」同一真源。
3. **撤销率指标**：`StageCompleteCount` = 该营业日 `R`（`OrderDetail.BusinessDate=D AND IsDeleted=0`）内 `OperationLog` 的 `Action='StageComplete' AND Result='Success'` 条数（每划单动作 1 条：越级 1、批量每行 1、部分划每次 1、重划 1）；`UndoCount` = 同一集合中 `RevertedAt IS NOT NULL` 的条数（**分子是分母的子集，恒 ≤ 100%**，撤销与重划同日故同桶）；`UndoRate = StageCompleteCount > 0 ? Round4(UndoCount / StageCompleteCount) : 0`。落点：`ReportDayInput` 加 `StageCompleteCount/UndoCount`（聚合器 +1 条 `OperationLog` 按日查询，走 **新索引 `IX_OperationLog_Biz_Action (BusinessDate, Action)`**）；`ReportStatBuilder` 产出；`DailyStoreStat` **+1 列 `StageCompleteCount`**、`DailyDimStat` **+3 列**（`StageCompleteCount / UndoCount / UndoRate`，逐明细事实累加到桶）；`ReportCalcVersion.Current 1→2` 触发 T5 回填；`ReportKpisDto` 末尾 +3 字段，区间 = `ΣUndoCount / ΣStageCompleteCount` 重算；阈值 `<3% / 3%~10% / >10%` **只在 UI 着色**，服务端只出数值。**指标不是限制，不加撤销次数上限。**
4. **打印作废单**：① **同事务**：撤销时向 `IPrintTaskSink` 投一条 `Kind=Cancel` hint（`Stage` = 划单时的工序 token，二态 `*`）→ 未打印任务 `Pending/Failed → Cancelled + SOURCE_REVOKED`（已 `Success` 不动，复用既有 `PrintJobFactory` 口径）；② **事务提交后（best-effort、幂等）**：`UndoPrintVoidSlip=1` 且该次划单有 `Status='Success'` 的 `ItemSlip` 跟盘单 → 新 `IPrintVoidSlipSink` 生成一张作废单 `PrintJob`（`Trigger='OnUndoVoid'`、`Priority=100`、`IdempotencyKey=VS:{DetailId:N}:{OperationUid:N}`、`SourceJobId=原跟盘单 Uid`、沿用原打印机与语言/渲染模式）；作废单模板 = **新增第 4 类 `TemplateKind='VoidSlip'`**（复用模板树/渲染器/字体绑定/双语，种子一条默认）。`UndoResponse` 末尾追加可空 `VoidSlipJobUid`。
5. **二次确认**：**唯一触发条件 = `UndoPrintVoidSlip == true && row.Printed == true`**（`Printed` 由服务端在 `MyOperations` 行里给出：同 `DetailId + Stage(划单工序) + Trigger='OnStageComplete' + TemplateKind='ItemSlip' + Status='Success' + SourceJobId IS NULL` 的 `PrintJob` 存在）。默认不弹；弹窗文案 `scr.myDone.confirmPrinted.title/.body`，确认后才发 `POST /Undo`。
6. **UI（A-07 抽屉）**：右侧滑出 `min(560px, 40vw)`；头部标题 + 范围切换（**今天 / 最近5日 / 最近7日 / 最近30日 / 最近3月**，**禁止「营业日/营业月」字样**）+「仅看可撤销」开关；表列 `时间 · 桌号 · 菜品 · 当前状态 · 撤销`；可撤 `⤺`，不可撤 `—` + 悬浮原因；撤销后该行置灰 + 「已撤销」徽标；跨营业日行只读；页脚统计；空态/加载/失败/截断提示；`EnableOperate=0` 不渲染入口。
7. **语言包**：**沿用既有 `scr.myDone.*` 前缀**（不新造 `app.undo.*`：PRD 09 §11.1 命名空间 13 个已冻结），新增约 45 键（三语同步），`adm.report.*` 补撤销率 7 键、`print.*` 补作废单 5 键、`error.undoNotLastAction.*` 2 键。

---

## 1. 口径冲突与缺口盘点（本方案一次收口）

| # | 现状（出处） | 冲突 / 缺口 | 本方案裁决 |
|---|---|---|---|
| **C1** | PRD 08 §10.5 有 `GET /api/Terminal/{terminalId}/MyOperations?businessDate=`；PRD 03 §2.19.4 有抽屉字段/统计/仅看可撤销；PRD UI 清单 §3.6 有 A-07 | **端点与抽屉在 main 均不存在**（`grep MyOperations` 0 命中；`app.html` 只有本地 demo 撤回） | 新增端点（§4）+ A-07 抽屉契约（§7）；参数在 PRD 的 `businessDate` 之上**追加** `range/operatorName/undoableOnly/page/pageSize`（§4.1，只增） |
| **C2** | `UndoPolicy.Decide` 六步（`UndoPolicy.cs:25-76`）**不校验 `OperationLog.Action` / `Result`**；`UndoAsync` 只按 `Uid` 取行 | 直接 POST 一条 `StageUndo` 记录的 `Uid`：`RevertedAt` 为空、`CheckUndoStage(current=restoredStage, ToStage=restoredStage)` 通过、`VersionAt+1` 也恰好等于当前 Version → **可以「撤销撤销」把行再推回去（A→B→A→B 抖动，绕过划单校验）** | **G1**：`OperationHistoryPolicy` 第 0 步要求 `Action='StageComplete' AND Result='Success'`，否则 `UNDO_STATE_ADVANCED` + `Reason=NotUndoableAction`（§4.3 / §10 修正 1） |
| **C3** | PRD 03 §2.19.4：`VersionAt`「操作时该明细的 Version（用于比对是否被他人改过）」；§2.19.1 条件 4「`Version` 未变」；`CompletedQueryService` 用 `version == versionAt + 1`；**`UndoAsync` 却把 `command.ExpectedVersion = request.Version`（客户端传来的当前版本）** | 端点判的其实是「乐观锁 vs 客户端」，**不是**「操作后 `Version` 未变」：期间被改过（如 Remind / 部分退菜）但阶段没变时，客户端拿新 Version 就能撤 → 与列表实时判定（`VersionAt+1`）口径漂移 | **G2**：统一 `ExpectedVersion = (VersionAt ?? -1) + 1`（列表与 `UndoAsync` 都传这个值）；`request.Version` 仍作 `UPDATE … WHERE Version=@Version` 的并发闸（`affected=0` → `UNDO_CONFLICT`）。两端判定顺序一致（§4.3 / §10 修正 2） |
| **C4** | PRD 03 §2.19.7 `UndoScope=LastActionOnly`；`UndoPolicy` / `UndoPlanPolicy` 注释都明写「`LastActionOnly` 不在本函数范围」；**全仓无任何实现**；错误码表无对应码（PRD 08 §10.6 只列 6 个 `UNDO_*`） | 配了 `LastActionOnly` 等于没配 | **G4**：`OperationHistoryPolicy` 末步闸 + **新增错误码 `UNDO_NOT_LAST_ACTION`（409）**（只增不改；若 PM 否决新码 → 退化 `UNDO_STATE_ADVANCED` + `Reason=LastActionOnly`，见 Q1）。「最后一条」语义取**字面**：本屏当日 `OccurredAt` 最新的那条 `StageComplete`（§4.3 / Q2） |
| **C5** | PRD 03 §2.19.4「跨营业日后归档为只读历史（仍可查，不再可撤）」；**`UndoAsync` 无营业日守卫**（`UndoWindowSeconds` 最长 1800s：05:59:30 划、06:00:45 撤 = 窗内但已跨营业日） | 跨日仍能撤 → 违反「只读归档」 | **G3**：`OperationHistoryPolicy` 在调 `UndoPolicy` 之前插营业日守卫（`Action/Result` 之后）；列表不可撤原因 `HISTORY_READONLY`；POST 返回 `409 UNDO_WINDOW_EXPIRED` + `Reason=CrossBusinessDay`（不新增错误码） |
| **C6** | 写路径 `LineCommandService.BusinessDateOf(at)` **硬编码 6**（`:940`），而 `StoreConfig.BusinessDayStartHour` 可配（`MarkDetailDirtyAsync` 读的是配置）；`StoreState` 快照无此字段 | `BusinessDayStartHour ≠ 6` 的门店：`OperationLog.BusinessDate` 与「今天」错位 → 抽屉查错日、营业日守卫误判 | `StoreState` 追加 `BusinessDayStartHour`（默认 6，`SnapshotLoader` 从已读行回填，**0 额外查询**）；`BusinessDateOf(at)` 改取 `snapshot.Store.BusinessDayStartHour`；`MyOperations` 的「今天」同源（§4.1 / §10 修正 3） |
| **C7** | `IPrintTaskSink.EnqueueAsync` 在 main **无调用点**（`LineCommandService` 构造无 `IPrintTaskSink`）；`UndoPrintVoidSlip` 在 `src` **零引用**；撤销时也不投 `Kind=Cancel` | 「划单时已打印的跟盘单撤销后 `Cancelled`」这半条链路整段空缺；`Printed` 恒 false | 本方案把 **撤销侧** 两步补全（§6）：同事务 `Kind=Cancel` hint + 事后作废单。**前置依赖**：`BumpAsync` 挂 `IPrintTaskSink`（打印接线卡）不在 main → 未接线时 `Printed` 恒 false、不弹确认、不生成作废单，功能**平滑降级**（Q11） |
| **C8** | `PrintTemplate.TemplateKind` 值域封闭 3 值 `OrderSummary / ItemSummary / ItemSlip`（`TemplateVocabulary.TryParseTemplateKind` + `TemplateSaveValidator` + 3 条种子）；`PrintRule.Trigger` 封闭 6 值 | 没有「作废单」模板类型；复用 `ItemSlip` 模板无处放「作废/撤销」大字与撤销字段 | **新增第 4 类 `VoidSlip`**（模板树/渲染器/字体绑定/双语/LangMode 全复用；无表格节点，同 `ItemSlip`）；种子 +1 条默认模板；`PrintJob.Trigger='OnUndoVoid'` 是**记录值**，**不进** `PrintRule.Trigger`（§6.3 / Q7） |
| **C9** | `reporting.md` C17 / Q7：`UndoCount/UndoRate` 本期不产出；`DailyStoreStat` 有 `UndoCount/UndoRate` 列，**`DailyDimStat` 两列都没有**；`StageCompleteCount` **两表都无列**；`ReportKpisDto` 无撤销字段；`OperationLog` 无 `(BusinessDate, Action)` 索引 | ① 缺索引按日计数只能全表扫（红线）；② 区间撤销率需要**分母落库**（只有日率无法相加）；③ 维度撤销率缺列 | 新增索引 **`IX_OperationLog_Biz_Action (BusinessDate, Action)`**（Q7 原提案）+ **`IX_PrintJob_Detail (DetailId, Status)`**（`Printed` 判定，§6.6）；`DailyStoreStat` +1 列、`DailyDimStat` +3 列；`ReportKpisDto` +3 字段；`CalcVersion 1→2`（§3 / §5） |
| **C10** | PRD 08 §10.5 `GET /api/Terminal/{terminalId}/AllOperations`（综合屏查看全店当日划单） | 无实现、卡面未列 | **V1 不做**（Q3）；`MyOperations` 只按 `TerminalId` 过滤，天然不给综合屏看别人（§2.19.11「撤不到别人的」） |
| **C11** | 卡面写「新增 `app.undo.*`」；PRD 09 §11.1 命名空间 **13 个已冻结**（无 `app`），且 `docs/Design/lang/*.json` 已有 5 个 `scr.myDone.*` key | `app.undo.*` 会开第 14 个命名空间且与既有 `scr.myDone.*` 重复 | **沿用 `scr.myDone.*`**（不新命名空间，§8） |
| **C12** | `UndoResponse`（`TerminalContracts.cs:166`）无「作废单是否已排队」字段 | 前端无法 toast「作废单已补打」 | 末尾**追加** `Guid? VoidSlipJobUid`（可空，只增不改；Q9） |
| **C13** | 批量撤销（`BatchUid` / `StageCompleteBatch` / `StageRedo`）是 PRD v7.5 口径；`UndoBatchPolicy` 纯函数在 main，**端点/批量划单/BatchUid 写入均未实现**（`ApplyBumpAsync` 不写 `BatchUid`，`OperationLog.BatchUid` 现网恒 `null`） | 边界用例 `BatchUndoPartialBlocked` 无触发路径 | **本方案不做整批撤销端点/UI**（Q4）；`MyOperations` 行透传 `BatchUid`（现网恒 `null`，为 v7.5 预留）；附录 A 给契约草图；用例 H25/H26 标注「v7.5 / 附录 A 启用后」 |
| **C14** | 抽屉表列「当前状态」需要 `§2.15.1` 八态中文名（`status.pending/prep/cook/expo/done/cancelled/void/closed` 已齐）；PRD 线框示例写「营业日 2026-10-21」 | UI **禁止**「营业日/营业月」字样（PRD 10 §13.6.8 ⑨ + UI 清单通用规则） | 表头/范围控件一律「今天 / 最近5日 / 最近7日 / 最近30日 / 最近3月」；日期只用 `yyyy-MM-dd` 裸日期（§7） |
| **C15** | `MyOperations` 需要「按 `OperatorName` 过滤」，但服务端**没有**「本屏当前操作人」状态（`TerminalState` 无、`TerminalConfig.StaffName` 仅打印送单人） | 谁来定「我的」 | `operatorName` 由前端从「换人」状态取并**必传**；`UndoRequireSameOperator=1` 且缺 → `400 VALIDATION_FAILED Reason=MissingOperatorName`；`=0` 且缺 → 本屏全部操作人（共用屏语义）（§4.1 / Q12） |

---

## 2. 关键决策总表

| # | 决策 | 选型 | 为什么不选另一个 |
|---|---|---|---|
| **D1** | 实时判定的唯一入口 | 新纯函数 `OperationHistoryPolicy.Decide`（`src/Kds.Core/OperationHistoryPolicy.cs`）**包住**既有 `UndoPolicy.Decide`（六步原样、不改它）；列表与 `UndoAsync` **都调它** | 在 `CompletedQueryService` 里再抄一遍四条（现状）→ 三处口径漂移（C3 已经漂了一次）；直接改 `UndoPolicy` 签名/顺序 → 推翻已合并纯函数与既有测试 |
| **D2** | 「Version 未变」的判法 | `line.Version == (operation.VersionAt ?? -1) + 1` → 作为 `UndoPolicy` 的 `ExpectedVersion` 传入 | 用客户端 `request.Version` 判（现状）→ 只防并发不防「期间被改过」，与 PRD 条件 4 字面不符（C3） |
| **D3** | 列表数据形态 | **一次取全窗口行（≤2000）→ 内存实时判定 → 过滤 → 分页**；全部判定所需 `OrderDetail` 列在**同一条 SQL 的 JOIN 里带出** | 把可撤性做成 SQL 谓词：时间窗/状态/Version 可写，但 `LastActionOnly`、`UndoScope`、原因细项会写进 SQL 且改配置要改 SQL → 双份逻辑；N+1 逐行查 `OrderDetail` 违反红线 7 |
| **D4** | `Stats` 与 `Total` 的区别 | `Stats`（抽屉头三个数）= **窗口 + 操作人过滤下**按实时判定统计，**不受 `undoableOnly` 影响**；`Total` = 当前筛选（含 `undoableOnly`）下的条数，作分页依据 | Stats 跟着 `undoableOnly` 走 → 一开「仅看可撤销」页头就变「划单 2 · 可撤销 2」，看不出全貌；PRD 线框页头恒为「共 47 条 / 划单 47 · 可撤销 2 · 已撤销 1」 |
| **D5** | 历史行的范围 | 只列 `Action='StageComplete' AND Result='Success'`；`StageUndo` 行**不列为行**（原行 `Reverted=true` 置灰 + 徽标）；失败划单不列 | 把撤销流水也列行 → 一行菜出现「划单 + 撤销」两条，页头「划单 47」口径与 `StageCompleteCount` 打架；PRD 线框里撤销是**行态**不是行 |
| **D6** | 时间窗与范围参数 | `range` 预设（`today/5d/7d/30d/3m`，`to` 恒 = 今天）+ `businessDate` 单日（只读历史）；两者同传 → 400；**`Undoable` 只看该行 `BusinessDate == 今天`**，与 `range` 无关（`5d` 视图里今天的行仍可撤） | 把「非 `today` 范围」整页置只读 → 师傅选了「最近7日」就撤不了刚划错的；按 `BusinessDate` 逐行判定天然自洽 |
| **D7** | `UndoScope=LastActionOnly` 的「最后一条」 | 本屏 `BusinessDate=今天` 且 `Action='StageComplete' AND Result='Success'` 的 **`OccurredAt DESC, VersionAt DESC, CreatedAt DESC` 第一条**（唯一候选）；撤掉它之后**不再**能撤更早的（要等新的划单） | 「栈式」（永远允许撤最近一条**未撤销**的）→ 越旧的行会随时间窗/状态变化时隐时现，师傅说不清「为什么这条能撤那条不能」；字面语义最保守、最好解释（Q2） |
| **D8** | 新错误码 | 追加 **`UNDO_NOT_LAST_ACTION`**（409） | 复用 `UNDO_STATE_ADVANCED`（「状态已被推进」）+ `Reason=LastActionOnly` → 前端按错误码出文案时会显示「已被推进」，误导（Q1 留备选） |
| **D9** | 撤销率分子分母 | 同一次按日扫描里：分母 = `R` 内 `StageComplete & Success` 条数；分子 = 同集合中 `RevertedAt IS NOT NULL` 条数；**按明细分组后再上卷** | 分子取 `Action='StageUndo'` 行数：跨日撤销被 G3 拦住前会错桶、且与分母来自两张集合（可能 >100%）；分子取「所有被撤操作」→ 会被 G1 排除后不一致 |
| **D10** | `StageCompleteCount` 落库 | `DailyStoreStat` / `DailyDimStat` 都**新增 `StageCompleteCount` 列** | 不落分母、区间撤销率用「各日撤销率平均」→ 数学错（大日小日权重相同）；区间现算 → 要扫 `OperationLog`（违反「历史读 L3」） |
| **D11** | 撤销率阈值 | 服务端**只出数值**（`UndoCount / StageCompleteCount / UndoRate`）；`<0.03` 正常 / `0.03 ≤ r ≤ 0.10` 关注 / `>0.10` 异常 **在前端着色** | 服务端出 `Band` 枚举 → 报表契约多一个派生字段、快照缓存要跟着失效；阈值是展示策略，且未来调阈值不应改后端与缓存 |
| **D12** | 作废单模板 | 新增 `TemplateKind='VoidSlip'`（第 4 类）+ 每条门店种子 1 条默认模板（`IsDefault=1, Version=1`） | 复用 `ItemSlip`：模板树没有「作废」位，只能把字样塞进 `DishName`/备注变量（污染语义、样式改不了）；不改模板类型直接不发作废单 → 丢掉 PRD §2.19.5 的纸面闭环（Q7 留退化） |
| **D13** | 作废单任务的时机 | **事务外、提交后**（best-effort + 幂等键 `VS:{DetailId:N}:{OperationUid:N}`）；同**事务内**只做 `Kind=Cancel`（纯 UPDATE，零模板/零渲染） | 作废单也在事务内：要读模板/原任务/语言绑定，任何一步缺模板 → 回滚已成功的撤销（「纠错失败」不可接受）；`Cancel` 放事务外：撤销提交后进程崩 → 未打印单还会出纸 |
| **D14** | 作废单的打印机与语言 | **沿用原成功跟盘单**（`PrinterId` / `ExecutorTerminalId` / `RenderMode` / `RenderModeSource` / 快照 `Lang.Primary/Secondary`）；模板用自己的 `VoidSlip` 默认模板（字体绑定取模板的 `FontBindingsJson`） | 再走 `PrintRule`：`PrintRule.Trigger` 封闭 6 值（要加 `OnUndoVoid` 触发点并拉上规则治理），且规则可能被停用/改绑 → 作废单跑到别的打印机上 |
| **D15** | 「已打印」的判定 | `EXISTS PrintJob(StoreId, DetailId, Stage=划单工序 token, Trigger='OnStageComplete', Status='Success', SourceJobId IS NULL, TemplateId→TemplateKind='ItemSlip')`；**不新增 `PrintJob.OperationUid` 列** | 给 `PrintJob` 加 `OperationUid`：`IS:{DetailId}:{Stage}:{OnStageComplete}` 幂等键已保证**同一明细同一工序只有一张自动跟盘单**，加列收益 0、多一次迁移；聚合单（`ItemSummary/OrderSummary`）不含明细归属 → 作废单**只针对 `ItemSlip` 跟盘单**（§6.6 局限写死） |
| **D16** | 二次确认触发 | `UndoPrintVoidSlip == true && row.Printed == true`（服务端给 `Printed`，前端不自己查打印） | 前端查打印记录：屏端没有打印读端点（`/api/Print/*` 未并入 main），且权限/筛选口径要重造 |
| **D17** | `operatorName` 缺省语义 | `UndoRequireSameOperator=1` → 必传（缺 → 400 `MissingOperatorName`）；`=0` → 缺省 = 本屏全部操作人 | 服务端兜底取 `TerminalConfig.StaffName`：它是打印送单人快照，不随「换人」更新，会张冠李戴（Q12） |
| **D18** | 管理端撤销率呈现 | B-04/B-05 6 张 KPI 卡**后追加第 7 张**「撤销率」（不改原 6 张）；`Comparison.Metrics` 恒 7 条**不动**（不加对比项），副行写 `撤销 {undo} 次 / 划单 {total} 次` | 改原 6 张之一或改 Comparison 固定 7 条 → 推翻已合并报表契约与 36+ 用例 |
| **D19** | `EnableUndo=0` | 列表照常（全部行 `Undoable=false`、原因 `UNDO_DISABLED`），抽屉入口照常显示；POST 仍 403 `UNDO_DISABLED` | 隐藏入口 → 「历史仍可看」失效（PRD §2.19.7 明写） |
| **D20** | `EnableOperate=0`（综合屏只读态） | 端点 200 + 空列表（`Stats` 全 0），**不新增错误码**；UI 不渲染入口（PRD 04 §3.5 ②） | 403：`TERMINAL_NOT_ALLOWED` 对「查看自己（空）记录」过重，且屏本来不调；返回全店记录 → 隐私泄漏（PRD 04 §3.5 ③） |

---

## 3. 数据层增量（DDL + EF 迁移）

> 复用：`OperationLog` 不新增列（字段已在）；`PrintJob` / `PrintTemplate` / `PrintRule` **不新增列**（`TemplateKind`/`Trigger` 是字符串列，值域扩在代码侧）；`DailyStoreStat.UndoCount / UndoRate` 已有列。**净增：4 列 + 2 索引。**

### 3.1 新增列（4 列）

| 表 | 列 | 类型 | 空 | 默认 | 说明 |
|---|---|---|---|---|---|
| `DailyStoreStat` | `StageCompleteCount` | SQLite `INTEGER` / SQLServer `int` | 否 | 0 | 当日 `R` 内 `StageComplete & Success` 条数（撤销率分母，§5.1） |
| `DailyDimStat` | `StageCompleteCount` | 同上 | 否 | 0 | 维度桶内同上（= Σ `detail.StageCompleteCount`） |
| `DailyDimStat` | `UndoCount` | 同上 | 否 | 0 | 维度桶内被撤销的划单次数（§5.1） |
| `DailyDimStat` | `UndoRate` | SQLite `REAL` / SQLServer `decimal(5,4)` | 否 | 0 | 桶内 `StageCompleteCount>0 ? Round4(UndoCount/StageCompleteCount) : 0`（写库值，读侧不重算） |

> 既有列直接填：`DailyStoreStat.UndoCount`（已有，int）、`DailyStoreStat.UndoRate`（已有，decimal(5,4) / SQLite REAL）。

### 3.2 新增索引（2 个）

| # | 索引 | 列 | 用途 |
|:-:|---|---|---|
| ① | `IX_OperationLog_Biz_Action` | `OperationLog (BusinessDate, Action)` | 按日统计撤销率（`WHERE BusinessDate=@D AND Action='StageComplete'` → 索引范围扫 + 残余 `Result` 过滤，单日几百行）；关闭 `reporting.md` C17 / Q7 |
| ② | `IX_PrintJob_Detail` | `PrintJob (DetailId, Status)` | `MyOperations` 行 `Printed` 判定（§6.6 批量 1 次 SQL：`WHERE DetailId IN @Ids AND Status='Success' AND …`）；现有 6 个 `PrintJob` 索引无一以 `DetailId` 为前导 |

> 不新增 `(BusinessDate, Action, Result)`：单日 `StageComplete` 行量级百级，残余过滤可忽略；保持 Q7 原提案列序。
> **索引计数**：两份 DDL 实测 `CREATE [UNIQUE] INDEX` 各 **79** 条（`grep -cE "^CREATE (UNIQUE )?INDEX "` = 79）；本次 +2 → **81**（PM 文档卡同步 07 附录 / 性能设计；勿再沿用 72 / 75 旧值）。
> `IX_OperationLog_Undo (TerminalId, BusinessDate, IsUndoable, RevertedAt)` **保留但抽屉不依赖它**（实时判定不读写入时 `IsUndoable`）；`IX_OperationLog_Biz (TerminalId, BusinessDate, CreatedAt)` 承担 `MyOperations`（`TerminalId` 等值 + `BusinessDate` 范围命中前两列，`OccurredAt` 排序在当日小集合内内存排序）。

### 3.3 DDL 增量脚本（两份同步）

**SQLite**（追加到 `docs/Prd/KDS-DDL-SQLite.sql` 两表 `CREATE TABLE` 末尾 + 索引区 + 文件头增量注记）：

```sql
-- 操作历史与撤销率增量（t_64280dc8，设计 docs/Design/operation-history.md §3）
ALTER TABLE DailyStoreStat ADD COLUMN StageCompleteCount INTEGER NOT NULL DEFAULT 0;
ALTER TABLE DailyDimStat   ADD COLUMN StageCompleteCount INTEGER NOT NULL DEFAULT 0;
ALTER TABLE DailyDimStat   ADD COLUMN UndoCount          INTEGER NOT NULL DEFAULT 0;
ALTER TABLE DailyDimStat   ADD COLUMN UndoRate           REAL    NOT NULL DEFAULT 0;
CREATE INDEX IX_OperationLog_Biz_Action ON OperationLog (BusinessDate, Action);
```

**SQL Server**：

```sql
ALTER TABLE DailyStoreStat ADD StageCompleteCount int          NOT NULL CONSTRAINT DF_Dss_Scc DEFAULT 0;
ALTER TABLE DailyDimStat   ADD StageCompleteCount int          NOT NULL CONSTRAINT DF_Dds_Scc DEFAULT 0;
ALTER TABLE DailyDimStat   ADD UndoCount          int          NOT NULL CONSTRAINT DF_Dds_Uc  DEFAULT 0;
ALTER TABLE DailyDimStat   ADD UndoRate           decimal(5,4) NOT NULL CONSTRAINT DF_Dds_Ur  DEFAULT 0;
CREATE INDEX IX_OperationLog_Biz_Action ON OperationLog (BusinessDate, Action);
```

### 3.4 EF 迁移口径（沿用 `store-id-string-migration.md` / `reporting.md` §3.3 约定）

- 实体：`Entities/DailyStoreStat.cs` + `StageCompleteCount`；`Entities/DailyDimStat.cs` + `StageCompleteCount / UndoCount / UndoRate`。
- 配置：`DailyStoreStatConfiguration`：`StageCompleteCount` `.HasDefaultValue(0)`；`DailyDimStatConfiguration`：`StageCompleteCount` `.HasDefaultValue(0)`、`UndoCount` `.HasDefaultValue(0)`、`UndoRate` `.HasPrecision(5,4).HasDefaultValue(0m)`；`OperationLogConfiguration` + `builder.HasIndex(x => new { x.BusinessDate, x.Action }, "IX_OperationLog_Biz_Action");`。
- 生成：`dotnet ef migrations add AddUndoRateStats --project src/Kds.Infrastructure --output-dir Persistence/Migrations/Sqlite`（产 `<ts>_AddUndoRateStats.cs` + `.Designer.cs` + `KdsDbContextModelSnapshot.cs`）：迁移体 = 4 × `AddColumn` + 2 × `CreateIndex`（`IX_OperationLog_Biz_Action`、`IX_PrintJob_Detail`）+ `Sql("UPDATE DailyStoreStat SET CalcVersion = 0")`（旧行标记为过期，T5 回填重算，保留 `Uid`/`HqUploadedAt`）；`HasPendingModelChanges()==false`。
- 两份 PRD DDL 与迁移同步；`ReportCalcVersion.Current` / `ReportStatBuilder.CalcVersion` **1 → 2**（§5.2）。

---

## 4. 历史查询端点契约（可直接贴进实现卡）

### 4.1 路由与参数

```
GET /api/Terminal/{terminalId:guid}/MyOperations
```

| 参数 | 类型 | 必填 | 说明 |
|---|---|---|---|
| `terminalId` | route guid | ✅ | 终端 `Uid`（`MasterSnapshot.TryGetTerminal`） |
| `range` | string | ❌ | `today`（默认）/ `5d` / `7d` / `30d` / `3m`；非 `today` 的预设 `To` 恒 = 今天 |
| `businessDate` | `yyyy-MM-dd` | ❌ | 单日查询（指定历史日）；**与 `range` 同传 → 400**；`> 今天` → 400 |
| `operatorName` | string | 条件 | `UndoRequireSameOperator=1` 时**必传**（缺/空白 → 400 `MissingOperatorName`）；`=0` 时可缺省 = 本屏全部操作人 |
| `undoableOnly` | bool | ❌ | 默认 `false`；`true` → 只返回 `Undoable=true` 的行（分页在过滤后集合上做） |
| `page` | int | ❌ | 1 起；缺省/非正 → 1 |
| `pageSize` | int | ❌ | 缺省 30；`> 200` 夹到 200（与 `CompletedQueryService.MaxPageSize` 同口径） |

**窗口解析（纯函数 `OperationHistoryWindow.Resolve(range, businessDate, today)`，`src/Kds.Core`，单测覆盖）**：

| token | `From` | `To` | 说明 |
|---|---|---|---|
| `today`（缺省） | `today` | `today` | 今天（当前营业日） |
| `5d` | `today − 4d` | `today` | 最近 5 日（日历跨度，按 `BusinessDate` 比较） |
| `7d` | `today − 6d` | `today` | 最近 7 日 |
| `30d` | `today − 29d` | `today` | 最近 30 日 |
| `3m` | `today` 所在月首日 − 2 个月 | `today` | 最近 3 月（= 当前月 + 前 2 个月，连续日历；与 `reporting.md` D5 `3m` 同口径） |
| `date`（传了 `businessDate`） | `businessDate` | `businessDate` | 指定日 |
| 其他 | — | — | 400 `VALIDATION_FAILED` `Reason=InvalidRange:{token}` |

**「今天」= 当前营业日** = `BusinessDateOf(now, StoreState.BusinessDayStartHour)`（`now` 取 `TimeProvider.GetLocalNow()`；`local.Hour < startHour ? date.AddDays(-1) : date`）。**不使用客户端本机日期。**

**参数校验顺序（错误码固定，进单测）**：
1. `terminal` 不存在 → `401 UNAUTHORIZED` `Reason=TerminalNotFound`（与既有 `Completed`/`Undo` 一致）。
2. `terminal.IsEnabled == false` → `403 TERMINAL_DISABLED`（`ErrorCodeHttpStatus.Map`：`TERMINAL_DISABLED → 403`）。
3. `range` 与 `businessDate` 同传 → `400 VALIDATION_FAILED` `Reason=RangeWithBusinessDate`。
4. `range` 非法 token → `400` `Reason=InvalidRange:{token}`；`businessDate` 晚于今天 → `400` `Reason=DateInFuture`。
5. `UndoRequireSameOperator == true` 且 `operatorName` 空 → `400` `Reason=MissingOperatorName`。
6. `page/pageSize` 非法：按缺省/夹取（不报错，同 `Completed`）。
7. `terminal.EnableOperate == false` → **不报错**，`200` + `Items=[]` + `Stats` 全 0（D20）。

### 4.2 过滤 / 排序 / 上限 / 分页

- **行范围**：`o.TerminalId = @TerminalId AND o.BusinessDate BETWEEN @From AND @To AND o.Action = 'StageComplete' AND o.Result = 'Success' AND (@OperatorName IS NULL OR o.OperatorName = @OperatorName)`。
- **排序**：`OccurredAt DESC, CAST(VersionAt AS INTEGER) DESC, Uid ASC`（**逐字段固定**：同秒多划用逐次递增的 `VersionAt` 决胜，`Uid` 兜稳定序；与 `CompletedQueryService.OperationSql` 同思路）。
- **取数上限 `MaxRows = 2000`**：SQL 侧 `LIMIT 2000`（SQL Server：`OFFSET 0 ROWS FETCH NEXT 2000 ROWS ONLY`）；命中上限 → `Truncated=true`（`Stats` 只覆盖实际取到的行；抽屉显示 `scr.myDone.truncated`）。PRD 07 量级「当天几百条」，2000 为安全阀。
- **排序 / 过滤 / 分页顺序**：SQL 取（已排序）→ 逐行实时判定 → `undoableOnly` 过滤 → `Total` = 过滤后条数 → 内存切片 `[ (page−1)*pageSize, +pageSize )`。
- **统计口径**：`Stats` 在 `undoableOnly` 过滤**之前**统计（= 窗口 + 操作人过滤下的全量，见 D4）。

### 4.3 实时判定函数与 `UndoPolicy` 的关系（**复用 + 四个守卫 G1–G4**，不改 `UndoPolicy`）

**新增纯函数（`src/Kds.Core/OperationHistoryPolicy.cs`，0 IO、不读时钟，`src/Kds.Core/Domain/OperationHistoryContracts.cs` 放入参）**：

```csharp
public sealed record OperationHistoryFacts(
    Guid OperationUid, Guid DetailId, Guid? TerminalId, string? OperatorName,
    string Action, string Result,
    WorkflowStage? FromStage, WorkflowStage? ToStage,
    StageStatus? FromStatus, StageStatus? ToStatus,
    decimal? Qty, int? VersionAt,
    DateTimeOffset OccurredAt, DateTimeOffset? RevertedAt,
    DateOnly? BusinessDate);

public sealed record OperationHistoryContext(
    Guid TerminalId,
    string? OperatorName,            // 请求方操作人（UndoAsync 用 request.OperatorName）
    DateOnly TodayBusinessDate,      // 当前营业日
    Guid? LatestStageCompleteUid);   // LastActionOnly 唯一候选；PerDetail 时传 null 不参与

public static class OperationHistoryPolicy
{
    public static TransitionDecision Decide(
        in OperationHistoryFacts row,
        in LineSnapshot line,          // 现有 LineSnapshot（OrderDetail 21 字段，JOIN 一次带出）
        in UndoOptions options,        // StoreState.ToUndoOptions()（既有）
        in OperationHistoryContext context,
        DateTimeOffset now);
}
```

**判定顺序（固定；顺序即契约，同一行命中多条返回靠前者；实现形态 = 「两个前置自判」包「既有 `UndoPolicy` 一次调用」+「一个后置闸」，**不复制 `UndoPolicy` 任何一步**）**：

| 步 | 判定 | 失败返回 | 来源 |
|:-:|---|---|---|
| 0 | `Action == "StageComplete" && Result == "Success"`（否则不可撤销） | `UNDO_STATE_ADVANCED` + `Reason="NotUndoableAction"` | **G1 新增**（C2） |
| 1 | **营业日**：`row.BusinessDate is { } bd && bd != ctx.TodayBusinessDate`（`BusinessDate == null` 的遗留行**不拦**，回落时间窗） | `UNDO_WINDOW_EXPIRED` + `Reason="CrossBusinessDay"` | **G3 新增**（C5） |
| 2 | **调 `UndoPolicy.Decide(command, ToSnapshot(row), line, options, now)`**，其中 `command.ExpectedVersion = (row.VersionAt ?? -1) + 1`（**G2**）、`ClientEventId = Guid.Empty`、`OccurredAt = now`；`UndoPolicy` 内部六步顺序原样：`EnableUndo`→`UNDO_DISABLED` · 归属（终端 / `RequireSameOperator`+操作人）→`UNDO_NOT_OWN_ACTION` · `RevertedAt != null`→`UNDO_ALREADY_REVERTED` · `now − OccurredAt > UndoWindowSeconds`（**含右端点**）→`UNDO_WINDOW_EXPIRED` · `StageGuards.CheckUndoStage(line.WorkflowStage, row.ToStage)`（`Cancelled/Void/Closed` → `Reason="Terminal"`）→`UNDO_STATE_ADVANCED` · `line.Version != ExpectedVersion`→`UNDO_CONFLICT` | 同左（原样返回） | `UndoPolicy.Decide`（**既有，不改**；G2 只改入参） |
| 3 | **`UndoScope == LastActionOnly`** 且（`ctx.LatestStageCompleteUid is null` 或 `row.OperationUid != ctx.LatestStageCompleteUid`） | **`UNDO_NOT_LAST_ACTION`** + `Reason="LastActionOnly"` | **G4 新增**（C4） |
| — | 全部通过 → `TransitionDecision.Allow()` | — | — |

> **为什么营业日放最前（步 1）而不是跟在 `UndoPolicy` 后**：① 不复制 `UndoPolicy` 前几步；② 跨营业日的行**统一**给 `HISTORY_READONLY`（列表）/`UNDO_WINDOW_EXPIRED Reason=CrossBusinessDay`（POST），不因「昨天的行恰好也被推进」而变成「已推进」文案（归档语义一口清）；③ `EnableUndo=0` 时**昨天**的行显示 `HISTORY_READONLY` 而非 `UNDO_DISABLED`（昨天本来就只读）—— 可接受且更贴近「归档」直觉。
> **返回类型 = `TransitionDecision`**（既有类型：`IsAllowed` / `ErrorCode` / `Reason`；`TransitionDecision.Allow()` 无需 `UndoPlan`）。`UndoAsync` 与列表服务按 `IsAllowed / ErrorCode / Reason` 消费。
> **`OperationHistoryPolicy` 必须调用 `UndoPolicy.Decide`**（而不是内联六步）：`ToSnapshot(row)` 组装既有 `OperationSnapshot`（`Uid/DetailId/TerminalId/OperatorName/FromStage/ToStage/FromStatus/ToStatus/Qty/VersionAt/OccurredAt/RevertedAt` 全来自 `row`；`RedoOfOperationUid` 传 `null` — `UndoPolicy` 不用该字段）。

**列表 → DTO 映射（`MyOperationsQueryService`）**：

| `TransitionDecision`（不可撤时） | `Undoable` | `UndoBlockedReason` | `UndoBlockedDetail` |
|---|---|---|---|
| `UNDO_DISABLED` | false | `UNDO_DISABLED` | null |
| `UNDO_NOT_OWN_ACTION` | false | `UNDO_NOT_OWN_ACTION` | null |
| `UNDO_ALREADY_REVERTED` | false | `UNDO_ALREADY_REVERTED` | null |
| `UNDO_WINDOW_EXPIRED`（`Reason=CrossBusinessDay`） | false | **`HISTORY_READONLY`**（列表专有，非错误码） | null |
| `UNDO_WINDOW_EXPIRED`（其他） | false | `UNDO_WINDOW_EXPIRED` | null |
| `UNDO_STATE_ADVANCED`（`Reason=Terminal`） | false | `UNDO_STATE_ADVANCED` | `Terminal` |
| `UNDO_STATE_ADVANCED`（其他） | false | `UNDO_STATE_ADVANCED` | null |
| `UNDO_CONFLICT` | false | `UNDO_CONFLICT` | null |
| `UNDO_NOT_LAST_ACTION` | false | `UNDO_NOT_LAST_ACTION` | `LastActionOnly` |
| `UNDO_STATE_ADVANCED`（`Reason=NotUndoableAction`） | false | `UNDO_STATE_ADVANCED` | `NotUndoableAction` |
| `Allow` | **true** | `null` | `null` |
| 明细物理缺失（`d` 行不存在，§4.4） | false | `HISTORY_READONLY` | null |

**`LatestStageCompleteUid` 计算（仅 `UndoScope=LastActionOnly` 时 1 次查询；`PerDetail` 不查）**：

```sql
SELECT Uid FROM OperationLog
WHERE TerminalId = @TerminalId AND BusinessDate = @Today
  AND Action = 'StageComplete' AND Result = 'Success'
ORDER BY OccurredAt DESC, CAST(VersionAt AS INTEGER) DESC, CreatedAt DESC
LIMIT 1;        -- SQL Server: SELECT TOP (1) ...
```
（命中 `IX_OperationLog_Biz (TerminalId, BusinessDate, CreatedAt)` 范围扫 + 当日小集合排序。）

**`StageAdvanced`（当前状态列是否加「（已被推进）」后缀，独立于 `Undoable`）**：

```
StageAdvanced = !Reverted && CurrentStage is { } cs
              && cs != ToStage
              && cs not in { Done, Cancelled, Void, Closed }      // 终态只显示状态名，不加后缀
```

**写路径 `LineCommandService.UndoAsync` 对齐（最小修正，§10）**：把 `UndoPolicy.Decide(command, ToSnapshot(operation), line.Line, snapshot.Store.ToUndoOptions(), now)` 换成 `OperationHistoryPolicy.Decide(ToFacts(operation), line.Line, snapshot.Store.ToUndoOptions(), new OperationHistoryContext(terminalId, request.OperatorName, BusinessDateOf(now), LastActionOnly 时查 LatestStageCompleteUid), now)`；`command.ExpectedVersion` 不再进 `UndoPolicy`（`request.Version` 仅留给 `ApplyUndoAsync` 的 `WHERE Version=@Version` 与 `StageUndo` 行的 `VersionAt`）；**其余写路径/回执/推送/`ApplyUndoAsync` 逻辑全部不动**。`UndoPlanPolicy` 保持不动（其他消费者与测试不动）。

**`CompletedQueryService.ComputeUndoBlockedReason`（已完成视图）** 本轮**不改**（其 `version == versionAt + 1` 口径已与 G2 一致）；差异仅：已完成视图不判 `LastActionOnly`/营业日，后续可收敛到 `OperationHistoryPolicy`（记入 §11 文档联动，不阻塞）。

### 4.4 响应 JSON（逐字段）

**顶层**：

```json
{
  "ErrorCode": "OK",
  "BusinessDate": "2026-12-27",
  "Range": "today",
  "FromBusinessDate": "2026-12-27",
  "ToBusinessDate": "2026-12-27",
  "ServerNow": "2026-12-27T12:04:02+08:00",
  "TerminalId": "3f1c…",
  "OperatorName": "张师傅",
  "UndoWindowSeconds": 120,
  "UndoScope": "PerDetail",
  "UndoRequireSameOperator": true,
  "UndoPrintVoidSlip": false,
  "Total": 47,
  "Page": 1,
  "PageSize": 30,
  "Truncated": false,
  "Stats": { "StageCompleteCount": 47, "UndoableCount": 2, "RevertedCount": 1 },
  "Items": [ /* MyOperationItemDto[]，§下 */ ]
}
```

| 字段 | 类型 | 说明 |
|---|---|---|
| `ErrorCode` | string | 成功恒 `OK`；失败走 `ApiError` 信封（`ErrorCode/ErrorMessage/Reason` + HTTP 状态，同既有） |
| `BusinessDate` | `yyyy-MM-dd` | **当前营业日**（服务端时钟 + `BusinessDayStartHour`；客户端不得用本机日期） |
| `Range` | string | 回显：`today`/`5d`/`7d`/`30d`/`3m`/`date` |
| `FromBusinessDate` / `ToBusinessDate` | `yyyy-MM-dd` | 生效窗口（含两端） |
| `ServerNow` | ISO-8601 带偏移 | 服务端当前时刻（前端倒计时基准） |
| `TerminalId` | guid | 回显 |
| `OperatorName` | string? | 生效的操作人过滤（`null` = 本屏全部） |
| `UndoWindowSeconds` | int | 倒计时 / 「可撤销（剩 {n} 秒）」 |
| `UndoScope` | `PerDetail` / `LastActionOnly` | 回显配置 |
| `UndoRequireSameOperator` | bool | 回显（前端决定是否显示操作人筛选） |
| `UndoPrintVoidSlip` | bool | 回显（二次确认条件之一） |
| `Total` | int | 当前筛选（含 `undoableOnly`）下总条数（分页依据） |
| `Page` / `PageSize` | int | 生效值（`PageSize` 夹取后回显） |
| `Truncated` | bool | 命中 `MaxRows=2000` 截断 |
| `Stats.StageCompleteCount` | int | 抽屉头「划单 N」（窗口 + 操作人过滤下 `StageComplete` 行数，**不受 `undoableOnly` 影响**） |
| `Stats.UndoableCount` | int | 抽屉头「可撤销 N」（`Undoable=true` 行数，同上不受 `undoableOnly` 影响） |
| `Stats.RevertedCount` | int | 抽屉头「已撤销 N」（`Reverted=true` 行数） |
| `Items` | array | 见下 |

**行 `MyOperationItemDto`**（PascalCase，命名与 `CompletedItemDto` 对齐）：

| 字段 | 类型 | 来源 / 说明 |
|---|---|---|
| `OperationUid` | guid | `OperationLog.Uid`（撤销时 `UndoRequest.OperationUid`） |
| `OccurredAt` | ISO-8601 带偏移 | `OperationLog.OccurredAt`（秒级） |
| `BusinessDate` | `yyyy-MM-dd` | `OperationLog.BusinessDate`（`null` → 回显 `OccurredAt` 推导的营业日或 `null`，行仍只读） |
| `DetailId` / `OrderId` | guid | `OperationLog.DetailId` / `OrderId` |
| `PosOrderNo` | string | `OrderHeader.PosOrderNo`（缺 → `""`） |
| `LineNo` | int | `OrderDetail.LineNo` |
| `TableNo` | string? | `COALESCE(NULLIF(OrderDetail.TableNo,''), DiningTable.TableCode)` |
| `DishName` | string? | `OrderDetail.DishName`（明细已物理清理 → `null`） |
| `Qty` | decimal | `OperationLog.Qty`（**本次划单份数**，不是整行 `Qty`） |
| `Stage` | string? | `OperationLog.Stage`（划单时所在工序；二态 `null`） |
| `FromStage` / `ToStage` | string | `OperationLog.FromStage` / `ToStage`（八态枚举名） |
| `FromStatus` / `ToStatus` | string? | `OperationLog.FromStatus` / `ToStatus` |
| `CurrentStage` | string? | **明细此刻** `OrderDetail.WorkflowStage`（八态枚举名；UI 用 `status.*` 映射中文；明细缺失 → `null`） |
| `CurrentStatus` | string? | `OrderDetail.StageStatus` |
| `StageAdvanced` | bool | 公式见 §4.3 |
| `Version` | int | 明细**当前** `OrderDetail.Version`（= `UndoRequest.Version` 直接取值） |
| `OperatorName` | string? | `OperationLog.OperatorName` |
| `Undoable` | bool | 实时判定（§4.3） |
| `UndoBlockedReason` | string? | 可撤 = `null`；否则见 §4.3 映射表 |
| `UndoBlockedDetail` | string? | `Terminal` / `LastActionOnly` / `NotUndoableAction` / `null` |
| `Reverted` | bool | `OperationLog.RevertedAt != null` |
| `RevertedAt` | ISO-8601? | `OperationLog.RevertedAt` |
| `RevertedBy` | string? | `OperationLog.RevertedBy` |
| `Printed` | bool | §6.6 判定的「该次划单的 `ItemSlip` 跟盘单已 `Success`」 |
| `BatchUid` | guid? | `OperationLog.BatchUid`（现网恒 `null`，v7.5 预留） |
| `DetailAvailable` | bool | `OrderDetail` 行是否存在（`false` → 行只读、`CurrentStage=null`、`DishName=null`；物理清理后的历史日） |

**行示例**：

```json
{
  "OperationUid": "9b2c…", "OccurredAt": "2026-12-27T12:03:15+08:00", "BusinessDate": "2026-12-27",
  "DetailId": "d001…", "OrderId": "o001…", "PosOrderNo": "D2026122700123", "LineNo": 3,
  "TableNo": "A05", "DishName": "宫保鸡丁", "Qty": 1,
  "Stage": "Prep", "FromStage": "Prep", "ToStage": "Cook", "FromStatus": "Waiting", "ToStatus": "Waiting",
  "CurrentStage": "Cook", "CurrentStatus": "Waiting", "StageAdvanced": false,
  "Version": 5, "OperatorName": "张师傅",
  "Undoable": true, "UndoBlockedReason": null, "UndoBlockedDetail": null,
  "Reverted": false, "RevertedAt": null, "RevertedBy": null,
  "Printed": false, "BatchUid": null, "DetailAvailable": true
}
```

### 4.5 SQL（Dapper；命中索引；单条查询取全需列，禁 N+1）

```sql
SELECT
    o.Uid                     AS Uid,
    o.OccurredAt              AS OccurredAt,
    o.BusinessDate            AS BusinessDate,
    o.DetailId                AS DetailId,
    o.OrderId                 AS OrderId,
    o.OperatorName            AS OperatorName,
    o.Action                  AS Action,
    o.Result                  AS Result,
    o.Stage                   AS Stage,
    o.FromStage               AS FromStage,
    o.ToStage                 AS ToStage,
    o.FromStatus              AS FromStatus,
    o.ToStatus                AS ToStatus,
    o.Qty                     AS Qty,
    o.VersionAt               AS VersionAt,
    o.RevertedAt              AS RevertedAt,
    o.RevertedBy              AS RevertedBy,
    o.BatchUid                AS BatchUid,
    h.PosOrderNo              AS PosOrderNo,
    d.DetailId                AS LineDetailId,
    d.OrderId                 AS LineOrderId,
    d.TableId                 AS TableId,
    d.LineNo                  AS LineNo,
    COALESCE(NULLIF(d.TableNo, ''), t.TableCode) AS TableNo,
    d.DishName                AS DishName,
    d.Qty                     AS LineQty,
    d.CompletedQty            AS CompletedQty,
    d.CancelledQty            AS CancelledQty,
    d.QtyStepSnapshot         AS QtyStepSnapshot,
    d.WorkflowStage           AS WorkflowStage,
    d.StageStatus             AS StageStatus,
    d.StagePathSnapshot       AS StagePathSnapshot,
    d.Version                 AS Version,
    d.GiftQty                 AS GiftQty,
    d.IsRush                  AS IsRush,
    d.IsRemind                AS IsRemind,
    d.IsHold                  AS IsHold,
    d.NotifyState             AS NotifyState,
    d.LastFireAt              AS LastFireAt,
    d.ProducedAt              AS ProducedAt,
    d.TotalTimeoutSeconds     AS TotalTimeoutSeconds,
    d.CurrentStationId        AS CurrentStationId
FROM OperationLog o
LEFT JOIN OrderDetail d ON d.DetailId = o.DetailId
LEFT JOIN OrderHeader h ON h.OrderId = o.OrderId
LEFT JOIN DiningTable t ON t.Uid = d.TableId
WHERE o.TerminalId = @TerminalId
  AND o.BusinessDate >= @FromBusinessDate
  AND o.BusinessDate <= @ToBusinessDate
  AND o.Action = 'StageComplete'
  AND o.Result = 'Success'
  AND (@OperatorName IS NULL OR o.OperatorName = @OperatorName)
ORDER BY o.OccurredAt DESC, CAST(o.VersionAt AS INTEGER) DESC, o.Uid ASC
LIMIT @MaxRows;        -- SQLite；SQL Server 改 "OFFSET 0 ROWS FETCH NEXT @MaxRows ROWS ONLY"
```

- **索引命中**：主 SQL 走 `IX_OperationLog_Biz (TerminalId, BusinessDate, CreatedAt)`（`TerminalId` 等值 + `BusinessDate` 双端范围）；`OrderDetail` / `OrderHeader` / `DiningTable` 均走主键连接；**`Printed` 不在主 SQL 里**，另行 1 次批量查询（§6.6，对当页/当日 `DetailId` 集合）走 `IX_PrintJob_Detail (DetailId, Status)`。
- **双引擎**：份数/时间按既有约定（SQLite `decimal` 存 TEXT、时间戳文本序；数值比较 `CAST(... AS REAL)`，行全按字符串读后 `InvariantCulture` 解析）；`LIMIT @MaxRows`（SQLite）↔ `OFFSET 0 ROWS FETCH NEXT @MaxRows ROWS ONLY`（SqlServer）集中在服务一处（同 `CompletedQueryService`）。
- **`Stage` / `FromStage` / `ToStage` / `WorkflowStage`**：`OrderDetail.WorkflowStage` 存枚举名（TEXT / nvarchar(16)），按字符串读后 `Enum.TryParse`；`OperationLog.Stage` 可能为 `null`（二态）。
- **`Printed`**：主 SQL 不取；服务在拿到最终页（≤ `pageSize`，≤200）后，用当页 `DetailId` + 当日 `(DetailId, Stage)` 集合做 1 次批量查询回填（§6.6）。

### 4.6 服务与 DI

- 新 `src/Kds.Api/Services/MyOperationsQueryService.cs`（scoped；`(KdsDbContext db, MasterSnapshot snapshot)`；`GetMyOperationsAsync(terminalId, range, businessDate, operatorName, undoableOnly, page, pageSize, now, ct) → ApiOutcome<MyOperationsResponse>`）。
- 新 `src/Kds.Api/Contracts/OperationHistoryContracts.cs`（`MyOperationsResponse` / `MyOperationStatsDto` / `MyOperationItemDto`）。
- `KdsEndpoints.MapTerminalEndpoints` 追加 `app.MapGet("/api/Terminal/{terminalId:guid}/MyOperations", …)`（参数 cookie-cutter 同 `Completed`）。
- `KdsApiHost`：`builder.Services.AddScoped<MyOperationsQueryService>();`。
- 鉴权：与 `Completed`/`ActiveItems` 同层（终端路由无额外 `AdminPermission`；`AdminAccessGateTests` 计数 +1 读端点）。

---

## 5. UndoRate 指标契约（PRD §2.19.10）

### 5.1 精确定义（唯一口径，写进 `ReportStatBuilder` XML 注释）

记号：`D` = 营业日；`R` = `OrderDetail` 中 `BusinessDate = D AND IsDeleted = 0` 的行；`O(d)` = `OperationLog` 中 `DetailId = d.DetailId AND Action = 'StageComplete' AND Result = 'Success'`（按 `d` 当日事实归属，不按撤销发生日）。

| 量 | 定义 | 说明 |
|---|---|---|
| `detail.StageCompleteCount` | `O(d)` 条数 | 每「划单动作」计 1，**与份数无关** |
| `detail.UndoCount` | `O(d)` 中 `RevertedAt IS NOT NULL` 的条数 | 被撤销的划单动作数（一条操作只能被撤一次） |
| 全店 `StageCompleteCount` | `Σ_{d ∈ R} detail.StageCompleteCount` | = `DailyStoreStat.StageCompleteCount` |
| 全店 `UndoCount` | `Σ_{d ∈ R} detail.UndoCount` | = `DailyStoreStat.UndoCount`（**已有列**） |
| 全店 `UndoRate` | `StageCompleteCount > 0 ? Round4(UndoCount / StageCompleteCount) : 0m`（`MidpointRounding.AwayFromZero`，与 `TimeoutRate` 同法） | 恒 ∈ [0, 1.0000]（分子是分母子集）；0 分母 → 0 |
| 维度桶内 | `StageCompleteCount`/`UndoCount` = Σ `detail.*`（同一次行扫描分桶累加）；`UndoRate` 同公式 | `DailyDimStat` +3 列（§3.1） |

**计数边界（全部锁进 `ReportStatBuilderTests`）**：

| 场景 | `StageCompleteCount` | `UndoCount` | 说明 |
|---|---|---|---|
| 越级 `A→C`（1 条 `StageComplete` 行：`FromStage=Prep, ToStage=Expo`） | **1** | 撤销则 1，否则 0 | 按动作计，不按跨了几格 |
| 批量 / 整桌划（`StageCompleteBatch`，逐行 1 条 `StageComplete`，共享 `BatchUid`） | **N**（每行 1） | 整批撤销（附录 A）则 **N** | 逐行撤销则每条被撤行 +1 |
| 部分划单（一行 3 份，划 2 份 → 1 条；再划 1 份 → 1 条） | **2** | 撤第 2 笔 → 1 | 按「动作」不按份数 |
| 重划（`StageRedo` 落一条新 `StageComplete`，带 `RedoOfOperationUid`） | **各计 1** | 原笔被撤计入分子 → 该对 `1/2 = 0.5` | 「撤销 + 重划」= 一次误操作；50% 是预期 |
| `StageUndo` 行 | **不计**（`Action ≠ StageComplete`） | — | 撤销次数 = 被撤的 `StageComplete` 行数（与 `StageUndo` 行一一对应，G3 保证同日） |
| 其它 `Action`（`OrderDone` / `ItemCancel` / `ItemVoid` / `ItemRemind` …） | 不计 | 不计 | — |
| 失败划单（`Result != 'Success'`） | 不计 | 不计 | 现网 `ApplyBump` 失败不写 `OperationLog`（仅成功路径落行）；过滤留着防未来 |
| 明细不在 `R`（已删 / 跨日行的明细 / 两张表集合不一致） | 不计 | 不计 | 两侧同时排除 → `Σ(MealPeriod 行) == DailyStoreStat` 不变量保持 |
| 2 态门店（`EnableWorkflowState=false`，`Stage=null`） | 计 | 计 | `Action` 仍 `StageComplete` |
| 当日无 `StageComplete` | 0 | 0 | `UndoRate = 0m`；UI 按 `HasData=false` 显示 `--` |

> **不做**：撤销次数上限、按人/按屏的硬阈值拦截、跨日调窗。撤销率只做展示与诊断。

### 5.2 落点与接入点（`ReportStatBuilder` / `ReportAggregator` / L3）

1. **`ReportDayInput` 追加**（`ReportStatBuilder.cs:568`，追加在末尾/或并入 `ReportDetailFact`）：
   - `ReportDetailFact` **+2 字段**：`int StageCompleteCount = 0, int UndoCount = 0`（**带默认值**，既有 `ReportStatBuilderTests` 的构造点不必全改）。
   - `ReportDayInput` 其余不变（全店 = Σ `Details` 内，保持「输入顺序无关、无额外事实源」）。
2. **`ReportAggregator.LoadInputCoreAsync` 追加 1 条查询**（在 ① OrderDetail 之后、③ StageLog 之前，固定第 5 条）：

```sql
SELECT DetailId,
       COUNT(*) AS StageCompleteCount,
       SUM(CASE WHEN RevertedAt IS NOT NULL THEN 1 ELSE 0 END) AS UndoCount
FROM OperationLog
WHERE BusinessDate = @Date AND Action = 'StageComplete' AND Result = 'Success'
GROUP BY DetailId;
```
   - 走新索引 `IX_OperationLog_Biz_Action (BusinessDate, Action)`；参数 `@Date` = `date`（`yyyy-MM-dd` 文本，同 `CompletedQueryService`）；结果按 `DetailId` 建字典，组装 `ReportDetailFact` 时 `TryGetValue(detail.DetailId, out var g) ? g : (0,0)`。
   - 事务/幂等：与既有 4 条同一次只读；`AggregateAsync` 覆盖写逻辑不变（`CopyStoreBusinessFields` **+ `StageCompleteCount`**；dim 行整批重建自动带新列）。
3. **`ReportStatBuilder.Build`**：
   - `Bucket`（全店与每维桶共用）**+2 累加器**：`StageCompleteCount += row.StageCompleteCount; UndoCount += row.UndoCount;`（在 `Bucket.Add` / `Accumulate` / `AccumulateDish` 里同点累加）。
   - `store.StageCompleteCount = storeAcc.StageCompleteCount; store.UndoCount = storeAcc.UndoCount; store.UndoRate = storeAcc.StageCompleteCount > 0 ? Math.Round((decimal)storeAcc.UndoCount / storeAcc.StageCompleteCount, 4, MidpointRounding.AwayFromZero) : 0m;`（**替换现在的 `UndoCount = 0, UndoRate = 0m` 两行 + 新增 `StageCompleteCount`**）。
   - `ToDimStat`：`StageCompleteCount / UndoCount / UndoRate` 同公式（桶内 `UndoRate` 写库值 = 桶内比率；**读侧不重算**）。
   - `ReportStatBuilder.CalcVersion` 与 `ReportCalcVersion.Current` **1 → 2**（口径变更；T5 回填 `CalcVersion < Current` 的营业日，保留 `Uid`）。
4. **`AdminReportService`（B-04/B-05）**：
   - `StoreStatSelectSql`（`:98`）**+ `StageCompleteCount, UndoCount`**（`UndoRate` 读库值不用于区间合并，**单日可直接取库值但为统一口径仍按 Σ 分子/Σ 分母重算**）；`DimStatSelectSql` 同 +3 列（若 `DimRow` 需要）。
   - `StoreStatRow` + `StoreStatRow.FromEntity` + `SliceData` + `SliceAccumulator.Add` **+ `StageCompleteCount / UndoCount`**（可加字段；`UndoRate` 不进累加器）。
   - `BuildKpis`：`var undoRate = aggregate.StageCompleteCount > 0 ? Round4((decimal)aggregate.UndoCount / aggregate.StageCompleteCount) : 0m;`；`HasData=false` 分支传 `0, 0, 0m`。`LiveDay`（今日实时）走 `FromStoreEntity` 自动带出（因 `ReportStatBuilder` 已产出）。
   - `ReportKpisDto` **末尾 +3 字段**：`int StageCompleteCount, int UndoCount, decimal UndoRate`（`UndoRate` 非空 decimal，与 `TimeoutRate` 同型；`HasData=false` → 0，UI 按 `HasData` 显示 `--`）。
   - **`Comparison.Metrics` 恒 7 条不动**（不加撤销率对比项，§D18）。
5. **维度表**：`DailyDimStat` 的 `StageCompleteCount / UndoCount / UndoRate` 随 `ReportAggregator` 整批重建；`ReportKpisDto` 之外本轮**没有**维度撤销率读端点（管理端 B-04 仅全店 KPI 卡；`adm.report.col.undoRate/undoCount` 为后续明细/维度表预留 key）。

### 5.3 幂等 / 回填（沿用 `reporting.md` D2/D3）

- 全部触发（T0/T1/T2/T3/T4/T5）都是「按营业日全量重算 + 覆盖写」：`OperationLog` 计数来自源表，**无增量累加**；同一日连跑 N 次结果逐字段相等。
- 脏日钩子**无需新增**：`ApplyBumpAsync` / `ApplyUndoAsync` 提交后既有 `MarkDetailDirtyAsync` 已登记（今日忽略；跨日行如撤销`昨天`的行 → 登记 `昨天` → 下一拍 T3 重算，正好把 `UndoCount` 刷新）。
- 升级：`CalcVersion 1 → 2` → T5 逐日重算（`BackfillDaysPerTick=5`；90 天约 18 拍 18 分钟）；或由迁移 `Sql("UPDATE DailyStoreStat SET CalcVersion = 0")` 立即标记（两者任一即可，**推荐迁移里做**，见 §3.4）。
- 回填期间历史撤销率短时可能为 0（旧行未重算）→ 与 `HasData` 区分：`HasData` 只取决于明细行是否存在，不是 `UndoCount`。

### 5.4 阈值与 UI 呈现（PRD §2.19.10）

| 条件（对 **未四舍五入的比率** 判，前端用 `UndoCount / StageCompleteCount` 或服务端 4 位值——**契约：服务端 4 位 `UndoRate` 已与阈值边界无关歧义（0.03 / 0.10 在 4 位下精确）**） | 等级 token | 文案 key | 着色 |
|---|---|---|---|
| `UndoRate < 0.03` | `Normal` | `adm.report.undoRate.normal`「正常」 | 默认文本色（不绿不红，避免与超时红抢眼） |
| `0.03 ≤ UndoRate ≤ 0.10` | `Watch` | `adm.report.undoRate.watch`「关注」 | 预警橙黄（同 `--st-warn`） |
| `UndoRate > 0.10` | `High` | `adm.report.undoRate.high`「异常」 | 超时红（同 `--st-timeout`） |
| `HasData=false` 或 `StageCompleteCount=0` | — | KPI 主值 `--` | 灰 |

- **呈现位置**：管理端 `admin.html` 报表页（B-04/B-05）KPI 卡区**第 7 张**（追加在原 6 张之后）：
  - 主值：`adm.report.kpi.undoRate` 标题 + `{UndoRate×100}` 保留 **1 位小数**（`x.x%`，同报表比率格式 `reporting.md` §7.1）+ 等级徽标（`.Normal/.Watch/.High` 色）。
  - 副行：`adm.report.kpi.undoRateSub`（`{undo}` / `{total}` 填 `UndoCount` / `StageCompleteCount`）；`HasData=false` → 副行空。
  - 悬浮：`adm.report.kpi.undoRateTip`（公式 + 三档阈值说明）。
  - **禁止**任何「限制/上限/封顶」控件或文案。
- 屏端抽屉**不显示**撤销率（作业屏不承载管理指标）。`DailyDimStat` 的撤销率本轮只在 L3 落库（为后续「档口/品项撤销率」留数据，见 §15 Q5）。

---

## 6. 打印作废单契约（PRD §2.19.5 / §2.19.9）

### 6.1 三件事 + 前后顺序（**同事务 1 件、提交后 1 件**）

| 时机 | 动作 | 失败处理 |
|---|---|---|
| **撤销事务内**（与 `OrderDetail`/`OperationLog`/`Outbox` 同事务，`ApplyUndoAsync` 内 `SaveChangesAsync` 之前） | 向 `IPrintTaskSink.EnqueueAsync` 投 **1 条 `Kind=Cancel`** hint：`DetailId = line.DetailId`、`Stage = 划单工序 token`（三态 = `OperationLog.Stage` 的 `Stage` 枚举名；二态 = `"*"`）、`Trigger = "OnStageComplete"`（`Cancel` 不匹配规则，仅占位）、`OrderId = line.OrderId` → `PrintJobFactory.Plan` → `PrintJobCancel` → `Pending/Failed → Cancelled + ErrorCode='SOURCE_REVOKED'`，`Success` **不动** | 抛异常 → 事务回滚，撤销失败（与 Outbox 同事务可靠性口径一致：`PrintTaskSink` 复用同一 `scoped KdsDbContext`，设计 `print-subsystem.md` §9.1 / `PrintingServiceCollectionExtensions` 注释已声明） |
| **事务提交后**（`CommitAsync` 之后、快照/推送前后均可；放在 `PublishAsync` 之前，返回前完成） | 若 `options.PrintVoidSlip == true` 且该次划单存在 `Status='Success'` 的 `ItemSlip` 跟盘单 → `IPrintVoidSlipSink.EnqueueAsync(VoidSlipRequest)` 生成**作废单任务**（`Pending`，见 §6.4）；把 `VoidSlipJobUid` 回填 `UndoResponse` | **不影响撤销结果**：内部全 `try/catch`，失败只 `logger.LogWarning` + 自检告警（不重试、不回滚）；幂等键保证后续补打/重放不重复 |

**★ 坑点（必须进卡）**：撤销 `Kind=Cancel` hint 的 `Stage` 必须与**划单时** `PrintTaskHint.Stage` 同值（划单完成的是 `FromStage`，即 `OperationLog.Stage`），**不是** `Item.Undo` 回执里的 `UndoStage`（那是 `ToStage` 映射到 `Stage`，`Done→Expo`）。写成 `ToStage` → 匹配不到 `PrintJob.Stage`，未打印任务**永远作废不掉**（`PrintTaskSink.ApplyCancelAsync` 按 `job.Stage == cancel.Stage` 过滤）。

### 6.2 未打印 / 打印失败 → 直接作废（复用既有，不新造）

- `PrintJob.Status ∈ {Pending, Failed}`（`PrintJobStatuses`）→ 置 `Cancelled` + `ErrorCode = 'SOURCE_REVOKED'`（`PrintJobErrorCodes.SourceRevoked`）+ `UpdatedAt = now`；**不删行**（打印记录可查）。
- `Status == 'Success'` → **不动**（纸已出）。
- `Printing`（队列执行端在途）→ 不在 `Pending/Failed` 集合内 → 不动（允许其回执 `Success` 或 `Failed`；若回执 `Success` 则进入「已打印」分支——但作废单是在撤销提交后按当时快照判定的，见 §6.6 局限）。
- 边界：`Cancel` hint 的 `Stage` 在二态门店 = `"*"` → `PrintJobFactory.AddCancel` 置 `AnyStage = true`（不限阶段作废，覆盖二态 `PrintJob.Stage = null`）。

### 6.3 作废单模板：新增 `TemplateKind = 'VoidSlip'`（第 4 类，复用模板树）

| 项 | 契约 |
|---|---|
| 值域 | `TemplateKind` ∈ `{OrderSummary, ItemSummary, ItemSlip, VoidSlip}`（`Kds.Printing.Templates.TemplateVocabulary.TryParseTemplateKind` + `TemplateSaveValidator` 同步；`PrintTemplate.TemplateKind` 是 `nvarchar(32)` 字符串列，**无 DDL 变更**） |
| 模板树 | 复用封闭 11 节点 + `SchemaVersion:1`；**表格节点禁止**（同 `ItemSlip`：`TableHeader/TableRow` → `TemplateColumnNotAllowed`） |
| 语言 | 语言无关（`LangMode`/`DualLayout`/`FontBindingsJson` 全复用）；实际语言沿用原跟盘单（§D14） |
| 布局 | `LayoutEngine` / `PaperLayout` 的 `TemplateKind` 分支：`VoidSlip` 与 `ItemSlip` 同路径（无表格、无列宽三角） |
| 种子 | `PrintTemplateSeeds` **+1 条默认模板**（`Kind='VoidSlip'`, `IsDefault=true`, `Version=1`, `LangMode='Single'`, `DualLayout='SecondLine'`, `FontBindingsJson="{}"`, `TasteLayout='OwnLine'`）；既有门店升级由启动种子按 `UX_PrintTemplate_Default` 幂等补齐（同 3 条默认模板写法） |
| 变量 | **0 新增变量**：用既有 `TableNo` / `DishName` / `Qty` / `Unit` / `PosOrderNo` / `OperatorName` / `PrintTime`（= 作废单打印时刻）/ `StageName`（= 被撤销的工序名，`status.stage.{Stage}` 既有规则） |
| 静态文案 | 既有 `print.ticket.void`「作废单」+ 新增 5 键（§8）：`print.void.headline`「作废 / 撤销」、`print.void.stage`「撤销工序：{stage}」、`print.void.restored`「退回至：{stage}」、`print.void.operator`「撤销人：{name}」、`print.void.time`「撤销时间：{time}」；`print.print.footer.void`「** 作废 **」既有可复用 |

**默认 `VoidSlip` 模板树（种子，`BodyJson`）**：

```json
{ "SchemaVersion": 1, "Root": { "Type": "Column", "Children": [
  { "Type": "Text", "Props": { "Key": "print.void.headline", "Size": 5, "Align": "Center" } },
  { "Type": "Divider", "Props": {} },
  { "Type": "Text", "Props": { "Key": "print.label.table", "Args": { "table": "TableNo" }, "Size": 3, "Align": "Center" } },
  { "Type": "Text", "Props": { "Key": "print.label.dishTotal", "Args": { "dish": "DishName", "qty": "Qty" }, "Size": 4, "Align": "Center" } },
  { "Type": "Spacer", "Props": { "Lines": 1 } },
  { "Type": "Text", "Props": { "Key": "print.void.stage", "Args": { "stage": "StageName" }, "Align": "Left" } },
  { "Type": "Text", "Props": { "Key": "print.label.qty", "Args": { "qty": "Qty", "unit": "Unit" }, "Align": "Left" } },
  { "Type": "Text", "Props": { "Key": "print.label.orderNo", "Args": { "no": "PosOrderNo" }, "Align": "Left" } },
  { "Type": "Text", "Props": { "Key": "print.void.operator", "Args": { "name": "OperatorName" }, "Align": "Left" } },
  { "Type": "Text", "Props": { "Key": "print.void.time", "Args": { "time": "PrintTime" }, "Align": "Left" } }
] } }
```
（`print.label.dishTotal` 既有 = 「品项：{dish}（{qty}）」；`print.label.qty/table/orderNo` 既有；渲染走既有 `LayoutEngine` + `RenderModeDecider`。）

**`PrintJob.Trigger` 新记录值**：`OnUndoVoid`（`PrintJob.Trigger` 是 `nvarchar(32)` 字符串，**不进** `PrintRule.Trigger` 六值枚举 → `PrintRuleSaveValidator`/规则抓取不改）。`PrintJob.Priority` 新常量 `PriorityOnUndoVoid = 100`（与退菜作废单 `OnItemCancel=100` 同级，高于自动单 80 / 补打 90）。管理端打印记录页若按 Trigger 展示需 `print.trigger.onUndoVoid`（可选，见 Q8）。

### 6.4 作废单任务生成契约（`IPrintVoidSlipSink`）

**位置**：新端口 `src/Kds.Core/Ports/IPrintVoidSlipSink.cs`（Core 不引用模板/打印机，同 `IPrintTaskSink` 分层）；实现 `src/Kds.Infrastructure/Printing/PrintVoidSlipSink.cs`（scoped，`(KdsDbContext db, PrintJobFactory factory, TimeProvider clock)`）；`PrintingServiceCollectionExtensions.AddKdsPrinting` 注册 `services.AddScoped<IPrintVoidSlipSink, PrintVoidSlipSink>();`。

```csharp
public sealed record VoidSlipRequest(
    string StoreId, Guid TerminalId, Guid OperationUid,
    Guid DetailId, Guid OrderId, Guid? TableId, string? TableCodeSnapshot, string? ItemNameSnapshot,
    decimal Qty, string UndoStageToken, string RestoredStageToken,
    string? OperatorName, DateTimeOffset OccurredAt);
public interface IPrintVoidSlipSink
{
    Task<Guid?> EnqueueAsync(VoidSlipRequest request, CancellationToken cancellationToken = default); // 返回作废单 PrintJob.Uid；不生成 → null
}
```

**实现步骤（纯内存裁决 + 1 次读 + 1 次幂等 INSERT）**：
1. 查**原成功跟盘单**：`PrintJob` WHERE `StoreId AND DetailId = req.DetailId AND Trigger='OnStageComplete' AND Status='Success' AND SourceJobId IS NULL AND Stage = (@StageToken 三态 ? Split : NULL)` JOIN `PrintTemplate` `TemplateKind='ItemSlip'`，`ORDER BY CreatedAt DESC` 取第一条；**无 → 返回 `null`**（未打印 / 打印失败 / 只有聚合单 → 不生成作废单，也不弹确认）。
2. 取 `VoidSlip` 默认模板：`PrintTemplate WHERE StoreId AND TemplateKind='VoidSlip' AND IsDefault=1 AND IsDeleted=0`；**无（门店未补种子）→ 返回 `null` + Warn**（不抛）。
3. 取原任务打印机（`PrinterId = orig.PrinterId`、`ExecutorTerminalId = orig.ExecutorTerminalId`）；打印机已删/停用 → 仍建任务（队列执行端按既有「打印机不可用」路径记 `Failed`，不静默丢）。
4. 组装 `ContentSnapshot`（裁剪：Store/Order/Detail 1 条 + `Lang.Primary/Secondary` 沿用原任务快照的 `Lang`；`PrintIndex = 1`；`Stage` = `req.UndoStageToken`；`OperatorName = req.OperatorName`）→ `RenderMode`/`RenderModeSource` 沿用原任务值（不重裁）。
5. 幂等 INSERT：`PrintJob{ Uid=new, StoreId, DetailId=req.DetailId, OrderId=req.OrderId, StationId=orig.StationId, Stage=orig.Stage, Trigger="OnUndoVoid", PrinterId=orig.PrinterId, ExecutorTerminalId=orig.ExecutorTerminalId, TemplateId=voidTemplate.Uid, TemplateVersion=voidTemplate.Version, RenderMode=orig.RenderMode, RenderModeSource=orig.RenderModeSource, ContentSnapshot, PrintIndex=1, IdempotencyKey=$"VS:{DetailId:N}:{OperationUid:N}", Status="Pending", Priority=100, SourceJobId=orig.Uid, TableId=req.TableId, TableCodeSnapshot=req.TableCodeSnapshot, ItemNameSnapshot=req.ItemNameSnapshot, CreatedAt=now, UpdatedAt=now }`；命中 `UX_PrintJob_Idempotency (IdempotencyKey, PrintIndex)` → 静默返回已存在行的 `Uid`（同一撤销重放不生成第二张）。
6. 返回 `Uid`（`UndoAsync` 写入 `UndoResponse.VoidSlipJobUid`）。

> `UndoPrintVoidSlip = 0` → **根本不调用** `IPrintVoidSlipSink`（不做查询、不生成）。
> `UndoPrintVoidSlip = 1` 但 `Printed=false` → §6.4 第 1 步返回 `null` → `VoidSlipJobUid = null`。

### 6.5 二次确认契约（PRD §2.19.9）

| 输入 | 来源 | 说明 |
|---|---|---|
| `row.Printed` | `MyOperations` 行字段（服务端算，§4.4） | 「该单已成功打印」唯一真值 |
| `UndoPrintVoidSlip` | `MyOperations` 顶层字段（= `StoreState.UndoPrintVoidSlip`） | 门店是否开了补打作废单 |
| 判定条件 | `confirm = resp.UndoPrintVoidSlip && row.Printed` | 其余一律**不弹**（含打印失败、未打印、未配打印机） |

**必须弹**：`UndoPrintVoidSlip=1 && row.Printed=true` → 弹 `scr.myDone.confirmPrinted.title`（「该单已打印」）+ `scr.myDone.confirmPrinted.body`（「该单已打印，撤销将补打作废单，确认？」），按钮 `common.action.cancel` / `common.action.undo`；点取消 = 不发任何请求，行保持原样。
**不弹**（直接发 `POST /Undo`）：① `UndoPrintVoidSlip=0`（无论 `Printed`）；② `Printed=false`；③ 其余全部（默认不打扰，PRD 原则）。
**确认后流程**：`POST /api/Terminal/{terminalId}/Undo` body 见 §7.4；成功后重拉 `MyOperations`（或本地更新该行：`Reverted=true, Undoable=false, UndoBlockedReason=UNDO_ALREADY_REVERTED`，`Stats` 重拉）；toast：`VoidSlipJobUid != null` → `scr.myDone.undoneWithVoidSlip`「已撤销，作废单已补打」，否则 `scr.myDone.undone`「已撤销该次划单」。
**作废单生成失败**（`VoidSlipJobUid == null` 但 `Printed && UndoPrintVoidSlip`）：toast 仍按 `scr.myDone.undone`（不误导用户）；日志 `Warning`。

### 6.6 「已打印」判定与已知局限（写进实现卡注释）

- `Printed` 判定（`MyOperationsQueryService` 批量 1 次 SQL，对当页 `DetailId` 集合）：
```sql
SELECT DISTINCT pj.DetailId
FROM PrintJob pj
INNER JOIN PrintTemplate pt ON pt.Uid = pj.TemplateId
WHERE pj.StoreId = @StoreId
  AND pj.DetailId IN @DetailIds
  AND pj.Trigger = 'OnStageComplete'
  AND pj.Status = 'Success'
  AND pj.SourceJobId IS NULL
  AND pt.TemplateKind = 'ItemSlip'
  AND (@StageToken = '*' OR pj.Stage = @StageToken);
```
  —— **注意**：`@StageToken` 若按行不同（跨阶段），改为不带 `Stage` 条件再在内存按行比对 `(DetailId, Stage)`；推荐**查询按天全量取 `(DetailId, Stage)` 的 Success 跟盘单集合**（`WHERE StoreId AND Status='Success' AND Trigger='OnStageComplete' AND SourceJobId IS NULL AND CreatedAt >= @WindowStart`），内存里 `HashSet<(DetailId, Stage?)>` 判定——1 条 SQL 服务整页且与每行 `Stage` 无关。索引 `IX_PrintJob_Detail (DetailId, Status)` 新增（§3.2 ②）。
- **局限（V1 接受并文档化）**：
  1. 作废单**只针对 `ItemSlip` 跟盘单**；`ItemSummary` / `OrderSummary` 聚合单据（含多道菜）撤销单条明细时**无法追回**，原纸留在现场——管理端应知悉；需要整单作废走整单退菜流程（`OnItemCancel`）。
  2. 同一明细同一工序的自动跟盘单受幂等键 `IS:{DetailId}:{Stage}:{OnStageComplete}` 约束**最多 1 张**：多次「部分划单」只出第一张纸；撤销后补的作废单份数 = 被撤操作 `Qty`（可能与纸上份数不同）——提示语不写份数，避免误导。
  3. 撤销时原任务仍 `Printing`（在途）→ 不算 `Success` → 不出作废单、不弹确认；若随后回执 `Success`，纸已出但无作废单（概率极低，记录为已知）。
  4. `Printed` 是**当前时刻**的判定（原任务可能刚在打开抽屉与点撤销之间变成 `Success`）：`POST /Undo` 不因 `Printed` 变化而失败；服务端生成作废单的判定以**撤销提交后那一刻**为准（§6.4 第 1 步），前端确认只影响「是否提醒」，不影响正确性。

---

## 7. UI 契约（A-07「我的划单记录」抽屉；`docs/ProtoType/app.html`）

### 7.1 入口与显隐

| 屏态 | 入口行为 | 依据 |
|---|---|---|
| 工序屏（`Role` 必填，`EnableOperate=1`） | 顶栏/侧栏按钮 `scr.myDone.entry`（图标 `⤺` + 文案「我的划单记录」），点开右侧抽屉 | PRD UI 清单 A-07 |
| 综合屏 `EnableOperate=0`（只读态） | **不渲染**入口（且 `/MyOperations` 返回空） | PRD 04 §3.5 ② / §3.5 ③ |
| 综合屏 `EnableOperate=1` | 与工序屏一致；行可能跨 `Prep/Cook/Expo`，逐行独立判定 | PRD 03 §2.19.11 |
| `EnableUndo=0` | 入口**照常显示**；抽屉照常可看；所有行 `—` + 悬浮「本店未开启撤销」 | PRD 03 §2.19.7 / D19 |
| 离线 / 数据滞后 | 入口可点；打开时若请求失败 → 错误态 + `common.action.retry`（`scr.myDone.loadFailed`）；离线不缓存旧数据 | 与 A-10 状态条一致 |

> 与 PRD 04 §3.5 划单交互一致：**划单瞬间不出现「撤销」悬浮按钮**（现有 5 秒 toast 撤回是原型 demo，接真端点后**保留 toast 仅作提示/或改为「已划」toast + 去重划入口**见 §7.4 末条与 Q14）。

### 7.2 布局（右侧抽屉）

```
┌─ 我的划单记录 ────────────────────────────── ✕ ┐   ← 宽 min(560px, 40vw)，右侧滑出，黑 34% 遮罩
│ [今天][最近5日][最近7日][最近30日][最近3月]  [◻ 仅看可撤销] │   ← 范围切换 + 过滤（同屏一行）
│ 2026-12-27                                          │   ← 当前查看日期（裸日期，不写「营业日」）
│─────────────────────────────────────────────────────│
│ 时间      桌号  菜品         当前状态          撤销  │   ← 列头（common.label.time / tableNo / scr.myDone.col.dish / scr.myDone.col.currentStatus / 空）
│─────────────────────────────────────────────────────│
│ 12:03:15  A05   宫保鸡丁     待制作              ⤺  │
│ 12:02:40  A08   拍黄瓜       待制作              ⤺⏳12│   ← 可撤 + 剩余秒数（scr.myDone.undoWindow）
│ 12:01:05  C1    佛跳墙       待制作（已被推进）   —  │   ← ┄ 悬浮：已被推进
│ 11:58:33  A05   米饭         待传菜              —  │
│ 11:40:12  B07   干炒牛河     已完成              —  │
│ 11:20:08  A03   清蒸鲈鱼     已退菜              —  │
│ 11:10:02  A02   麻辣烫       已退菜        [已撤销] │   ← 置灰 + 徽标（整行 opacity/去色）
│─────────────────────────────────────────────────────│
│ 划单 47 · 可撤销 2 · 已撤销 1          [‹] 1/2 [›] │   ← Stats + 分页
└─────────────────────────────────────────────────────┘
```

| 元素 | 规格 |
|---|---|
| 宽度 / 位置 | 右侧抽屉 `min(560px, 40vw)`；遮罩点击**不关闭**（防误触，只能点 `✕` 或 `Esc` 关闭；`Esc` 需可配置——默认关闭） |
| 头部 | 标题 `scr.myDone.title`；右侧 `✕`（`common.action.close`） |
| 范围切换 | 5 个分段按钮：`scr.myDone.range.today/5d/7d/30d/3m`；**默认「今天」**；切换即重置 `Page=1` 并重新请求 `range=` |
| 日期行 | 显示 `FromBusinessDate`（`ToBusinessDate` 与 `From` 不同时显示 `From ~ To`，`adm.report.detail.fromTo` 样式 `{from} ~ {to}` 可复用）；**禁止出现「营业日/营业月」字样** |
| 过滤 | `[◻] 仅看可撤销`（`scr.myDone.filter.undoableOnly`），`undoableOnly=true`；**不改变 `Stats`** |
| 表格列 | 时间（`HH:mm:ss`，`OccurredAt` 本地钟面）、桌号、菜品、当前状态、撤销（操作列） |
| 当前状态列 | `CurrentStage` → `status.*` 八态中文名（`Pending`→`status.pending`、`Prep`→`status.prep`、`Cook`→`status.cook`、`Expo`→`status.expo`、`Done`→`status.done`、`Cancelled`→`status.cancelled`、`Void`→`status.void`、`Closed`→`status.closed`）；`StageAdvanced=true` → 渲染 `scr.myDone.stageAdvanced`（`{stage}（已被推进）`）；`CurrentStage=null`（明细缺失）→ `—` |
| 撤销列（可撤） | `⤺` 按钮（`aria-label=common.action.undo`）+ 剩余秒数（`scr.myDone.undoWindow`，`{n}` = `UndoWindowSeconds − (ServerNow − OccurredAt)` 向上取整，前端每秒本地递减；到 0 后**本地淡化并禁用**，下一次刷新/重拉时服务端返回 `UNDO_WINDOW_EXPIRED`）。倒计时仅提示，**以服务端判定为准** |
| 撤销列（不可撤） | `—`（文本）+ `title` 悬浮原因（见 §7.4 表）；键盘可达（`aria-describedby` 读屏） |
| 已撤销行 | 整行置灰（`opacity:.55` / 去色）+ 状态列后挂徽标 `scr.myDone.reverted`「已撤销」；`⤺` 不渲染（`—` 悬浮「已撤销」） |
| 排序 | 服务端序（时间倒序）；前端不改序 |
| 刷新时机 | 打开抽屉（请求）、切换范围/过滤/页（请求）、`POST /Undo` 成功后（**重拉当前页**，若当前页空且 `Page>1` 则回退一页再拉）、`Poll` 检测到本屏 `LineReverted`/`LineCompleted` 且抽屉打开（节流 ≥1s 重拉；或仅对当前页行做局部更新——**实现取重拉，简单一致**） |
| 页脚 | 左：`Stats` 三段 `scr.myDone.stats.total/undoable/reverted`（`{n}` = `StageCompleteCount/UndoableCount/RevertedCount`）；右：`‹ page/totalPages ›`（`pageSize` = 30 固定，可用屏高自适应 10/20/30，服务端夹取 200） |
| 截断提示 | `Truncated=true` → 列头下方细条 `scr.myDone.truncated`（`{n}`=2000） |
| 只读提示 | 当前查看窗口不含今天（`ToBusinessDate != 今天` 或 `businessDate != 今天`）→ 顶部细条 `scr.myDone.readonlyHint`「历史记录仅可查看」（此窗口内所有行 `—`，原因 `scr.myDone.blocked.readonly`） |

### 7.3 时间范围切换（**禁止「营业日/营业月」字样**）

| 控件文案（key） | `range` | 生效窗口（营业日域） | 可撤？ |
|---|---|---|---|
| 今天（`scr.myDone.range.today`） | `today` | `{today, today}` | 行级判定（窗内 + 未推进 + 未撤 + Version + 范围） |
| 最近5日（`scr.myDone.range.5d`） | `5d` | `{today−4, today}` | 今天的行仍可撤；其余只读（`HISTORY_READONLY`） |
| 最近7日（`scr.myDone.range.7d`） | `7d` | `{today−6, today}` | 同上 |
| 最近30日（`scr.myDone.range.30d`） | `30d` | `{today−29, today}` | 同上 |
| 最近3月（`scr.myDone.range.3m`） | `3m` | `{today 月首日 − 2 月, today}` | 同上 |

- 多日窗口内**行按 `OccurredAt` 倒序连排**（不分组；时间为 `HH:mm:ss`，跨日行在时间前加 `MM-dd` 小字，同一天内不重复显示日期）。`DishName` 单元格 `title` 可显示 `BusinessDate`。
- **不出现**：`营业日`、`营业月`、`今天所在营业日`、`当前营业日` 等任何字样；也不要换成 `业务日`（同样禁止）。
- 窗口语义为「营业日字段的日历跨度」（D6 / §4.1），与报表「近 N 个营业日」的差异记入 Q6。

### 7.4 行交互与原因文案映射（前端判定顺序）

**不可撤悬浮原因**（`title` + 读屏）选择规则（按序命中，取第一条）：

| 顺序 | 条件（服务端字段） | 文案 key |
|:-:|---|---|
| 1 | `Reverted == true` | `scr.myDone.reverted`「已撤销」 |
| 2 | `BusinessDate` 非今日 或 `UndoBlockedReason == "HISTORY_READONLY"` | `scr.myDone.blocked.readonly`「已归档，仅可查看」 |
| 3 | `UndoBlockedReason == "UNDO_DISABLED"` | `scr.myDone.blocked.disabled`「本店未开启撤销」 |
| 4 | `UndoBlockedReason == "UNDO_STATE_ADVANCED" && UndoBlockedDetail == "Terminal"` | `scr.myDone.blocked.terminal`「已终态，不可撤销」 |
| 5 | `UndoBlockedReason == "UNDO_STATE_ADVANCED"` | `scr.myDone.blocked.advanced`「已被推进」 |
| 6 | `UndoBlockedReason == "UNDO_WINDOW_EXPIRED"` | `scr.myDone.expired`「已超过撤销时间窗」（既有） |
| 7 | `UndoBlockedReason == "UNDO_CONFLICT"` | `scr.myDone.blocked.conflict`「已被他人修改」 |
| 8 | `UndoBlockedReason == "UNDO_NOT_LAST_ACTION"` | `scr.myDone.blocked.notLast`「仅本屏最后一条划单可撤销」 |
| 9 | `UndoBlockedReason == "UNDO_NOT_OWN_ACTION"` | `scr.myDone.blocked.notOwn`「仅原操作人可撤销」 |
| 10 | 其他兜底 | `scr.myDone.blocked.advanced` |

**点 `⤺` 的流程**：
1. 若 `resp.UndoPrintVoidSlip && row.Printed` → 弹确认（§6.5）；取消 → 结束。
2. 发 `POST /api/Terminal/{terminalId}/Undo`：
```json
{ "OperationUid": "<row.OperationUid>", "Version": <row.Version>, "ClientEventId": "<uuid v4>", "OperatorName": "<当前操作人>", "OccurredAt": "<row.OccurredAt>" }
```
   （`Version` 取行上的 `Version`（明细当前版本）；`ClientEventId` 同一次点击生成 1 个，重试复用同值幂等。）
3. 响应 `200`（`UndoResponse`）：toast `scr.myDone.undone` 或 `scr.myDone.undoneWithVoidSlip`；关确认框；**重拉当前页**。
4. 响应错误：按 `ErrorCode` 用既有 `error.undo*.title/.hint` 弹条（`UNDO_NOT_LAST_ACTION` → 新增 `error.undoNotLastAction.*`）；`UNDO_CONFLICT` / `UNDO_STATE_ADVANCED` / `UNDO_WINDOW_EXPIRED` / `UNDO_ALREADY_REVERTED` → 提示后**重拉当前页**（该行会变成新状态/置灰）；`UNDO_DISABLED` / `UNDO_NOT_OWN_ACTION` → 提示不重拉。
5. **抽屉内不提供「重划」倒计时**（§2.19.12 的重划入口在工作屏卡尾按钮；抽屉撤销后如需重划走工作屏正常划单，见 §15 Q14）。

### 7.5 空态 / 加载 / 错误

| 状态 | 呈现 |
|---|---|
| 加载中（首次打开 / 切换范围） | 骨架行 × 5（同 C6 抽屉「加载中」规范） |
| `Total==0` 且 `undoableOnly==false` 且 `Range==today` | 空态 `scr.myDone.empty`「今天还没有划单记录」 |
| `Total==0` 且 `undoableOnly==false` 且 `Range != today` | 空态 `scr.myDone.emptyRange`「该时间范围内没有划单记录」 |
| `Total==0` 且 `undoableOnly==true` 且 `Stats.StageCompleteCount>0` | 空态 `scr.myDone.emptyUndoable`「当前没有可撤销的划单记录」（页头统计照常显示） |
| 请求失败 | `scr.myDone.loadFailed`「加载失败，请重试」+ `common.action.retry` |
| 未登录/令牌失效 | 走既有全屏回登录（不在抽屉内特殊处理） |

### 7.6 管理端报表撤销率卡（B-04/B-05，`admin.html`）

- 6 张 KPI 卡之后追加第 7 张：标题 `adm.report.kpi.undoRate`；主值 `{UndoRate×100}` 1 位小数 `x.x%` + 等级徽标（`adm.report.undoRate.normal/watch/high`）；副行 `adm.report.kpi.undoRateSub`（`{undo}`/`{total}`）；悬浮 `adm.report.kpi.undoRateTip`。
- `HasData=false` → 主值 `--`、副行空、无徽标（`reporting.md` §7.1 数值规范）。
- 区间（5d/7d/30d/3m/custom）→ 服务端已重算 `UndoRate`；前端不做加权/平均。
- 徽标颜色：`Normal` 默认文本色；`Watch` 预警橙黄；`High` 超时红。**无任何设置项/限制开关。**
- 文案禁词检查：`adm.report.kpi.undoRateTip` 等不得含「营业日/营业月」（用「日」「月」「划单次数」「撤销次数」）。

---

## 8. 多语言 key（`docs/Design/lang/{zh-CN,en-US,zh-TW}.json`，三语同步）

> **命名空间纪律**：沿用 PRD 09 §11.1 的 13 个命名空间（**不开 `app.*`**，C11）；点分小驼峰。三语 key 集合必须全等（`ReportLanguagePackTests` / 启动自检口径）；占位符逐 key 一致；zh-TW 人工术语（撤銷 / 劃單 / 記錄 / 印製 / 歸檔）。

### 8.1 新增 key（45 条）

| key | zh-CN | en-US | zh-TW | 用途 |
|---|---|---|---|---|
| `scr.myDone.entry` | 我的划单记录 | My Bumps | 我的劃單記錄 | 入口按钮 |
| `scr.myDone.filter.undoableOnly` | 仅看可撤销 | Undoable only | 僅看可撤銷 | 过滤开关 |
| `scr.myDone.col.dish` | 菜品 | Dish | 菜品 | 列头 |
| `scr.myDone.col.currentStatus` | 当前状态 | Current status | 目前狀態 | 列头 |
| `scr.myDone.range.today` | 今天 | Today | 今天 | 范围切换 |
| `scr.myDone.range.5d` | 最近5日 | Last 5 days | 最近5日 | 范围切换 |
| `scr.myDone.range.7d` | 最近7日 | Last 7 days | 最近7日 | 范围切换 |
| `scr.myDone.range.30d` | 最近30日 | Last 30 days | 最近30日 | 范围切换 |
| `scr.myDone.range.3m` | 最近3月 | Last 3 months | 最近3月 | 范围切换 |
| `scr.myDone.stats.total` | 划单 {n} | Bumped {n} | 劃單 {n} | 页脚统计 |
| `scr.myDone.stats.undoable` | 可撤销 {n} | Undoable {n} | 可撤銷 {n} | 页脚统计 |
| `scr.myDone.stats.reverted` | 已撤销 {n} | Undone {n} | 已撤銷 {n} | 页脚统计 |
| `scr.myDone.reverted` | 已撤销 | Undone | 已撤銷 | 行徽标 / 悬浮原因 |
| `scr.myDone.stageAdvanced` | {stage}（已被推进） | {stage} (advanced) | {stage}（已被推進） | 当前状态列后缀 |
| `scr.myDone.blocked.advanced` | 已被推进 | Already advanced | 已被推進 | 悬浮原因 |
| `scr.myDone.blocked.terminal` | 已终态，不可撤销 | Final state, cannot undo | 已終態，不可撤銷 | 悬浮原因 |
| `scr.myDone.blocked.conflict` | 已被他人修改 | Changed by someone else | 已被他人修改 | 悬浮原因 |
| `scr.myDone.blocked.notLast` | 仅本屏最后一条划单可撤销 | Only the latest bump can be undone | 僅本屏最後一條劃單可撤銷 | 悬浮原因 |
| `scr.myDone.blocked.disabled` | 本店未开启撤销 | Undo is disabled | 本店未開啟撤銷 | 悬浮原因 |
| `scr.myDone.blocked.notOwn` | 仅原操作人可撤销 | Only the original operator can undo | 僅原操作人可撤銷 | 悬浮原因 |
| `scr.myDone.blocked.readonly` | 已归档，仅可查看 | Archived, view only | 已歸檔，僅可查看 | 悬浮原因 |
| `scr.myDone.emptyUndoable` | 当前没有可撤销的划单记录 | No undoable bumps right now | 目前沒有可撤銷的劃單記錄 | 空态 |
| `scr.myDone.emptyRange` | 该时间范围内没有划单记录 | No bumps in this period | 該時間範圍內沒有劃單記錄 | 空态 |
| `scr.myDone.undone` | 已撤销该次划单 | Bump undone | 已撤銷該次劃單 | toast |
| `scr.myDone.undoneWithVoidSlip` | 已撤销，作废单已补打 | Undone; void slip queued | 已撤銷，作廢單已補印 | toast |
| `scr.myDone.confirmPrinted.title` | 该单已打印 | This slip was printed | 該單已列印 | 确认框标题 |
| `scr.myDone.confirmPrinted.body` | 该单已打印，撤销将补打作废单，确认？ | This slip has been printed. Undoing will print a void slip. Continue? | 該單已列印，撤銷將補印作廢單，確認？ | 确认框正文 |
| `scr.myDone.loadFailed` | 加载失败，请重试 | Failed to load, please retry | 載入失敗，請重試 | 错误态 |
| `scr.myDone.truncated` | 记录过多，仅显示最近 {n} 条 | Too many records; showing the latest {n} | 記錄過多，僅顯示最近 {n} 條 | 截断提示 |
| `scr.myDone.readonlyHint` | 历史记录仅可查看 | History is view only | 歷史記錄僅可查看 | 只读细条 |
| `error.undoNotLastAction.title` | 仅本屏最后一条划单可撤销 | Only the latest bump can be undone | 僅本屏最後一條劃單可撤銷 | 错误码文案 |
| `error.undoNotLastAction.hint` | 请先撤销最新的一条划单 | Undo the latest bump first | 請先撤銷最新的一條劃單 | 错误码文案 |
| `adm.report.kpi.undoRate` | 撤销率 | Undo rate | 撤銷率 | 报表 KPI 卡标题 |
| `adm.report.kpi.undoRateSub` | 撤销 {undo} 次 / 划单 {total} 次 | {undo} undos / {total} bumps | 撤銷 {undo} 次 / 劃單 {total} 次 | KPI 副行 |
| `adm.report.kpi.undoRateTip` | 撤销率 = 撤销次数 ÷ 划单次数。<3% 正常，3%~10% 关注，>10% 异常 | Undo rate = undos ÷ bumps. <3% normal, 3%~10% watch, >10% high | 撤銷率 = 撤銷次數 ÷ 劃單次數。<3% 正常，3%~10% 關注，>10% 異常 | KPI 悬浮 |
| `adm.report.undoRate.normal` | 正常 | Normal | 正常 | 等级徽标 |
| `adm.report.undoRate.watch` | 关注 | Watch | 關注 | 等级徽标 |
| `adm.report.undoRate.high` | 异常 | High | 異常 | 等级徽标 |
| `adm.report.col.undoRate` | 撤销率 | Undo rate | 撤銷率 | 维度/明细表头（预留） |
| `adm.report.col.undoCount` | 撤销次数 | Undos | 撤銷次數 | 维度/明细表头（预留） |
| `print.void.headline` | 作废 / 撤销 | VOID | 作廢 / 撤銷 | 作废单模板 |
| `print.void.stage` | 撤销工序：{stage} | Undone stage: {stage} | 撤銷工序：{stage} | 作废单模板 |
| `print.void.restored` | 退回至：{stage} | Restored to: {stage} | 退回至：{stage} | 作废单模板（可选行） |
| `print.void.operator` | 撤销人：{name} | Undone by: {name} | 撤銷人：{name} | 作废单模板 |
| `print.void.time` | 撤销时间：{time} | Undone at: {time} | 撤銷時間：{time} | 作废单模板 |

（表内 45 行：含 `print.void.restored` 备用；实际落 45 键，`adm.report.col.*` 2 键为预留可裁。`print.trigger.onUndoVoid` 若打印记录页按 Trigger 展示再加 1 键，Q8。）

### 8.2 既有复用（**不改值**）

`scr.myDone.title` / `.empty` / `.expired` / `.undoWindow` / `.reprint`；`common.action.undo/.cancel/.close/.confirm/.refresh/.retry`；`common.label.time/.tableNo/.status/.qty`；`status.pending/prep/cook/expo/done/cancelled/void/closed`；`error.undoDisabled/undoStateAdvanced/undoAlreadyReverted/undoWindowExpired/undoConflict/undoNotOwnAction` 的 `.title/.hint`；`cfg.store.enableUndo/undoWindowSeconds/undoScope/undoRequireSameOperator/undoPrintVoidSlip` 的 `.label/.hint`；`adm.report.range.*`（管理端报表用）；`print.ticket.void`、`print.print.footer.void`、`print.label.table/dishTotal/qty/orderNo`、`print.header.dish`。

---

## 9. 边界用例表（实施卡 & tester 用；★ = 最容易实现跑偏）

> 约定：`today` = 服务端算出的当前营业日；`T` = `UndoWindowSeconds`（默认 120）；「列表」= `GET /MyOperations`；「POST」= `POST /Undo`。`H1–H20` 属历史查询/撤销判定，`H21–H28` 属打印/作废单，`H29–H31` 属报表指标。

| # | 场景 / 输入 | 期望输出 | 归属 |
|---|---|---|---|
| **H1** ★ | 切配屏 `Prep→Cook` 划单 30s 前；明细现 `Cook`、`Version = VersionAt+1`、未撤 | 列表：`CurrentStage=Cook`、`StageAdvanced=false`、`Undoable=true`、`UndoBlockedReason=null`、`Printed=false`；`Stats.{StageCompleteCount=1,UndoableCount=1,RevertedCount=0}`；POST（`Version=row.Version`）→ 200 | Api |
| **H2** ★ | 同 H1 之后制作屏 `Cook→Expo`（明细现 `Expo`） | 列表：该行 `CurrentStage=Expo`、`StageAdvanced=true`、`Undoable=false`、`UNDO_STATE_ADVANCED`（detail null）；POST → 409 `UNDO_STATE_ADVANCED` | Api |
| **H3** ★ | 越级 `Prep→Expo`（`FromStage=Prep, ToStage=Expo`）；明细仍 `Expo` | `Undoable=true`；POST → `RestoredStage=Prep`（**不是 Cook**）、`OrderDetail.WorkflowStage=Prep`、`SkippedStages` 清空；列表刷新该行 `Reverted=true`、`CurrentStage=Prep`、`Undoable=false`、`UNDO_ALREADY_REVERTED` | Api |
| **H4** ★ | 已撤销的行再 POST 一次 | 409 `UNDO_ALREADY_REVERTED`；不写库；列表 `Reverted=true`、`Undoable=false` | Api |
| **H5** ★ | 划单后明细被改（`Remind`/部分退菜 → `Version` 增）但 `WorkflowStage` 仍 `== ToStage`；客户端拿新 `Version` 来撤 | 列表：`UNDO_CONFLICT`（`Version != VersionAt+1`）；POST → 409 `UNDO_CONFLICT`（**G2 生效**：不是 200） | Api |
| **H6** ★ | 明细当前 `Cancelled`（POS 退菜直入）/ `Void` / `Closed` | 列表：`StageAdvanced=false`、`Undoable=false`、`UNDO_STATE_ADVANCED` + `UndoBlockedDetail=Terminal`；悬浮「已终态，不可撤销」；POST → 409 `UNDO_STATE_ADVANCED` `Reason=Terminal` | Api |
| **H7** ★ | 传菜屏 `Expo→Done`，明细 `Done` | `Undoable=true`（`Done` 允许撤）；POST → 回退 `Expo`，`CompletedQty` 回滚 | Api |
| **H8** | 时间窗边界：`now−OccurredAt = 120.000s`（= T） vs `120.001s`（T+ε） | = T：`Undoable=true`（含右端点 `>` 判超）；T+ε：`UNDO_WINDOW_EXPIRED`；POST 同判 | Api |
| **H9** | 综合屏 `EnableOperate=0` 调列表 | 200 + `Items=[]` + `Stats` 全 0（不报错、不返回别人） | Api |
| **H10** | 综合屏 `EnableOperate=1`：跨 `Prep/Cook/Expo` 的三条划单 | 三条都列出，各自独立判定（可撤/不可撤互不影响）；`UNDO_STATE_ADVANCED` 按各自 `ToStage` 判 | Api |
| **H11** ★ | 跨营业日：① 昨日行；② 05:59:30 划、06:00:45 撤（窗内但跨日） | ① 列表：`Undoable=false`、`UndoBlockedReason=HISTORY_READONLY`（detail null）；② POST → 409 `UNDO_WINDOW_EXPIRED` `Reason=CrossBusinessDay`（**G3 生效**）；不写库 | Api |
| **H12** ★ | `range=5d` 且今天有一条窗内可撤行 + 昨日一条 | 今日行 `Undoable=true`；昨日行 `HISTORY_READONLY`；`FromBusinessDate=today−4, ToBusinessDate=today, Range=5d` | Api |
| **H13** ★ | `UndoRequireSameOperator=1`：不带 `operatorName` / 带「李师傅」（该屏有张、李各一条） | 不带 → 400 `VALIDATION_FAILED` `Reason=MissingOperatorName`；带「李师傅」→ 只列李的 1 条；`Stats.StageCompleteCount=1` | Api |
| **H14** | `UndoRequireSameOperator=0`：不带 `operatorName` | 列本屏全部人的行（`OperatorName=null` 回显）；行 `Undoable` 按其余条件判（归属不拦）；带 `operatorName` → 只列该人 | Api |
| **H15** ★ | `UndoScope=LastActionOnly`：本屏今日 3 条 `StageComplete`（L1<L2<L3） | 仅 L3 `Undoable=true`；L1/L2 `UNDO_NOT_LAST_ACTION`（detail `LastActionOnly`）；POST L1 → 409 `UNDO_NOT_LAST_ACTION`；撤 L3 成功后：L3 `UNDO_ALREADY_REVERTED`，L1/L2 仍 `UNDO_NOT_LAST_ACTION`；再划一条新的 L4 → 仅 L4 可撤 | Api（Core 测 `OperationHistoryPolicy`） |
| **H16** ★ | `EnableUndo=0` | 列表 200，全部行 `Undoable=false`、`UNDO_DISABLED`；`Stats.StageCompleteCount>0`；POST → 403 `UNDO_DISABLED` | Api |
| **H17** ★ | 正常撤销全流程（无打印） | POST 200 `{RestoredStage, StageStatus=Waiting, CompletedQty, RemainingQty, Version=旧+1, Revision, ServerNow, VoidSlipJobUid=null}`；列表重拉：该行 `Reverted=true`、`Undoable=false`、`UNDO_ALREADY_REVERTED`；`Stats.UndoableCount−1 / RevertedCount+1`；`OperationLog` 多一条 `StageUndo`（`IsUndoable=false`）；Outbox 多一条 `Item.Undo` | Api |
| **H18** ★ | 并发双撤同一行（两个请求都带 `Version=V`） | 先到 200；后到 409（`UNDO_ALREADY_REVERTED` 或 `UNDO_CONFLICT`）；仅 1 条 `StageUndo`、1 条 `Item.Undo`、`OrderDetail.Version` 只 +1 | Api |
| **H19** | 不存在的 `OperationUid` / 明细不在快照 | POST → 404 `DETAIL_NOT_FOUND`（`OperationNotFound` / `LineNotInSnapshot`，既有行为不变） | Api |
| **H20** ★ | 直接 POST 一条 `StageUndo` 记录的 `Uid`（或 `Result≠Success` 的行） | 409 `UNDO_STATE_ADVANCED` `Reason=NotUndoableAction`（**G1 生效**）；列表不列这类行 | Api + Core |
| **H21** ★ | `undoableOnly=true`（当日 47 行、2 行可撤） | `Total=2`、`Items` 仅 2 行、`Stats={47,2,1}`（不受过滤影响）；`page=1&pageSize=30` 只 1 页 | Api |
| **H22** | 分页与稳定序：47 行、`pageSize=30` | `page=1` 30 行、`page=2` 17 行、`Total=47`；同秒多划按 `VersionAt DESC` 排、`Uid ASC` 兜底（两次请求序相同） | Api |
| **H23** | 当日无记录 / `operatorName` 无记录 | 200、`Items=[]`、`Total=0`、`Stats` 全 0；`Range=today` | Api |
| **H24** ★ | 2 态门店（`EnableWorkflowState=false`）：划单后 `ToStage=Done`、明细 `Done` | 列表：`Stage=Cook?→null`（`OperationLog.Stage` 原始值）、`CurrentStage=Done`、`StageAdvanced=false`、`Undoable=true`；POST 回退到 `FromStage`（`Pending/…` 原值）；`Printed` 按 `StageToken="*"` 判 | Api |
| **H25** | 批量/整桌划（`BatchUid` 非空，v7.5/附录 A 后）：3 行同批 | 列表 3 行独立展示、`BatchUid` 透传；`PerDetail` 下逐行可撤；V1 无整批按钮 | Api（v7.5） |
| **H26** ★ | 整批撤销部分被阻（附录 A 端点）：3 行中 1 行已被推进 | 409 `BATCH_UNDO_PARTIAL_BLOCKED`，**3 行全不撤**；列表 3 行 `Undoable` = `true/true/false`；`UndoCount` 不变 | 附录 A |
| **H27** ★ | 未打印 / 打印失败：`Printed=false`，`PrintJob(Pending/Failed)` 存在 | 不弹确认；POST 成功后该 `PrintJob → Cancelled` + `ErrorCode='SOURCE_REVOKED'`（同事务生效）；`VoidSlipJobUid=null`；**不生成**作废单；`Success` 任务不受影响（无则无） | Api |
| **H28** ★ | 已成功打印 + `UndoPrintVoidSlip=1`：`Printed=true`，`PrintJob(Success, ItemSlip, Stage=Prep)` | 前端条件成立 → 弹确认；POST：原 `Success` 任务不动；新增 `PrintJob{Trigger='OnUndoVoid', Status='Pending', Priority=100, PrintIndex=1, IdempotencyKey='VS:{DetailId:N}:{OperationUid:N}', SourceJobId=原Uid, PrinterId/语言/RenderMode 沿用原任务, TemplateId=VoidSlip 默认模板}`；响应 `VoidSlipJobUid` 非空；同 `OperationUid` 重放 → 409 且不重复生成（幂等键） | Api + Printing |
| **H29** ★ | 已成功打印 + `UndoPrintVoidSlip=0` | 前端条件不成立**不弹确认**；POST 成功；原 `Success` 不动；**不生成**作废单；`VoidSlipJobUid=null` | Api |
| **H30** ★ | 作废单生成失败：`VoidSlip` 默认模板缺失 / 打印机已删 | POST 仍 200（撤销成功）；`VoidSlipJobUid=null`；日志 Warning；不重试；库内无 `VS:` 任务 | Api |
| **H31** ★ | 撤销后 5 秒内重划（新 `StageComplete` 行） | 原行 `Reverted=true`；新行 `Undoable=true`；`StageCompleteCount=2, UndoCount=1, UndoRate=0.5000` | Api |
| **H32** | 撤销后列表当前状态列 | 该行 `CurrentStage=FromStage`（如 `Prep`）、`StageAdvanced=false`、`Reverted=true`；UI 整行置灰 + 徽标「已撤销」 | 前端 |
| **H33** | 参数非法：`range=99` / `range=5d&businessDate=2026-12-27` / `businessDate=2099-01-01` | 400 `VALIDATION_FAILED` `Reason=InvalidRange:99` / `RangeWithBusinessDate` / `DateInFuture` | Api |
| **H34** | 截断：单日 > 2000 条（构造） | `Items` ≤ 2000、`Truncated=true`、`Stats` 只覆盖取到的行；UI 显示 `scr.myDone.truncated` | Api |
| **H35** | 明细已物理清理（`OrderDetail` 行不存在，旧营业日） | 行仍在列表（`LEFT JOIN`）：`DetailAvailable=false`、`DishName=null`、`CurrentStage=null`、`StageAdvanced=false`、`Undoable=false`、`UndoBlockedReason=HISTORY_READONLY` | Api |
| **H36** ★ | 营业日 `BusinessDayStartHour=8`：07:30 划单 vs 08:00 划单 | `OperationLog.BusinessDate` 分别为昨日 / 今日（**C6 修正后**）；07:30 划的单在 08:05 看「今天」→ `HISTORY_READONLY`（跨营业日）；列表 `BusinessDate` 与 `today` 同源 | Api |
| **H37** ★ | 报表指标：一日内 StageComplete 行 = 越级 1（未撤）+ 部分划 2（未撤）+ 正常整段 2（未撤）+ 「撤销+重划」1 对（原行 `RevertedAt` 非空 + 重划新行）；另有 `StageUndo` 行 1 条、`Result≠Success` 行 1 条 | `StageCompleteCount=7`、`UndoCount=1`、`UndoRate=0.1429`（`StageUndo` / 失败行不计）；`DailyStoreStat` 与各 `DailyDimStat` 桶 `UndoRate = Round4(桶内 UndoCount / 桶内 StageCompleteCount)`；`Σ(MealPeriod 行) == DailyStoreStat` 逐字段（含新 3 列） | Api（Builder 单测） |
| **H38** ★ | 报表区间：2 日（日1: 1/10; 日2: 3/10） | `ReportKpisDto.{StageCompleteCount=20, UndoCount=4, UndoRate=0.2}`（Σ分子/Σ分母重算，**不是** 0.5 平均）；`Comparison.Metrics` 仍 7 条 | Api |
| **H39** | `ReportCalcVersion.Current=2` 后 T5 回填 | 旧 `CalcVersion=1` 的行被重算并写 `CalcVersion=2`，`Uid`/`HqUploadedAt` 保留；重跑逐字段相等（幂等） | Api |
| **H40** | 阈值边界 UI：`UndoRate=0.0299/0.0300/0.1000/0.1001` | Normal / Watch / Watch / High（`<0.03`、`0.03≤r≤0.10`、`>0.10`）；`HasData=false` → `--` 无徽标 | 前端 |
| **H41** | 语言包三语 | 新增 45 键三语 key 集全等、非空、占位符一致；`adm.report.kpi.undoRateTip` 与全部新 key 不含「营业日/营业月」；`scr.myDone.range.*` 5 键逐字 = 今晚 / 最近5日 / 最近7日 / 最近30日 / 最近3月 | Api（语言包门禁） |

---

## 10. 对已合并代码的最小修正清单（只补缺，不推翻）

| # | 文件 / 位置 | 修正 | 依据 |
|:-:|---|---|---|
| 1 | `src/Kds.Core/OperationHistoryPolicy.cs`（新）+ `Domain/OperationHistoryContracts.cs`（新） | `OperationHistoryPolicy.Decide`（§4.3）：内部调 `UndoPolicy.Decide` + 前置 G1 + 后置 G3/G4 + `ExpectedVersion=VersionAt+1`（G2） | C2–C5 |
| 2 | `src/Kds.Core/Domain/Enums/ErrorCode.cs`（**枚举末尾追加** `UndoNotLastAction`） + `src/Kds.Api/Contracts/ApiContracts.cs`（`ErrorCodeText.Describe` + 中文说明；`ErrorCodeHttpStatus.Map` 可显式加 `or "UNDO_NOT_LAST_ACTION"` 或沿用 `_ => 409`） | 新码 `UNDO_NOT_LAST_ACTION`（409） | C4 |
| 3 | `src/Kds.Core/Domain/Enums/ErrorCode.cs` 不用改 → `src/Kds.Core/UndoHistoryWindow.cs`（新，纯函数） | `Resolve(range, businessDate, today)`（§4.1） | C1 |
| 4 | `src/Kds.Api/Services/LineCommandService.cs` `UndoAsync`（`:199-278`） | 改调 `OperationHistoryPolicy.Decide`；`ToFacts(operation)`；`TodayBusinessDate = BusinessDateOf(now)`；`UndoScope=LastActionOnly` 时查 `LatestStageCompleteUid`（1 条 SQL，§4.3）；`request.Version` 不再进 `UndoPolicy`；**其余不变** | C3/C4/C5 |
| 5 | `src/Kds.Api/Snapshot/SnapshotModels.cs` `StoreState` + `src/Kds.Api/Snapshot/SnapshotLoader.cs` `LoadStoreAsync` | `StoreState` 末尾 + `int BusinessDayStartHour = 6`（`StoreState.Empty` 传 6）；`SnapshotLoader` 传 `config.BusinessDayStartHour` | C6 |
| 6 | `src/Kds.Api/Services/LineCommandService.cs` `BusinessDateOf(at)`（`:940`） | 改为 `BusinessDateOf(at, snapshot.Store.BusinessDayStartHour)`（3 处调用点自动生效：`ApplyBumpAsync`、`ApplyUndoAsync`、`UndoAsync`） | C6 |
| 7 | `Kds.Api/Contracts/TerminalContracts.cs` `UndoResponse`（`:166`） | **末尾追加** `Guid? VoidSlipJobUid = null`（record 位置参数追加可空尾参；JSON 缺省 `null` 向后兼容） | C12 |
| 8 | `Kds.Api/Services/LineCommandService.cs` 构造 + `ApplyUndoAsync`（`:476`） + `UndoAsync` | 注入 `IPrintTaskSink` + `IPrintVoidSlipSink`；事务内 `db.SaveChangesAsync` 前 `await printSink.EnqueueAsync([Cancel hint], ct)`；提交后 `if (options.PrintVoidSlip) voidSlipJobUid = await voidSlipSink.EnqueueAsync(req, ct)`（外层 `try/catch` 仅 Warn）；回填 `UndoResponse.VoidSlipJobUid` | C7 / §6 |
| 9 | `Kds.Core/Ports/IPrintVoidSlipSink.cs`（新）+ `Kds.Infrastructure/Printing/PrintVoidSlipSink.cs`（新）+ `PrintingServiceCollectionExtensions.AddKdsPrinting` + `KdsApiHost` | 作废单生成（§6.4） | C7/C8 |
| 10 | `Kds.Printing/Templates/TemplateVocabulary.cs`、`TemplateSaveValidator.cs`、`Layout/LayoutEngine.cs`、`Layout/PaperLayout.cs`、`Kds.Infrastructure/Seed/PrintTemplateSeeds.cs` | `TemplateKind` + `VoidSlip`（校验无表格、布局同 `ItemSlip`、种子 1 条默认模板） | C8 / §6.3 |
| 11 | `Kds.Api/Services/MyOperationsQueryService.cs`（新）+ `Contracts/OperationHistoryContracts.cs`（新）+ `Endpoints/KdsEndpoints.cs`（+ `MapGet`）+ `KdsApiHost`（`AddScoped`） | 历史查询端点（§4） | C1 |
| 12 | `Kds.Core/Domain/UndoContracts.cs` **不改**；`UndoPolicy` / `UndoPlanPolicy` / `UndoBatchPolicy` / `UndoPlan` **不改**；`ApplyUndoAsync` 的 `OrderDetail`/`OperationLog`/`Outbox` 写入逻辑 **不改**；`CompletedQueryService` **不改** | — | 约束 |
| 13 | `Entities/DailyStoreStat.cs`、`DailyDimStat.cs`、`Configurations/*`、`OperationLogConfiguration`、`Migrations/Sqlite/*`、两份 PRD DDL | §3 的 4 列 + 2 索引（`IX_OperationLog_Biz_Action`、`IX_PrintJob_Detail`）| C9 |
| 14 | `Kds.Api/Reporting/ReportStatBuilder.cs`、`ReportAggregator.cs`、`Contracts/ReportContracts.cs`、`Services/AdminReportService.cs` | §5.2 全部接入点 + `CalcVersion 1→2` | C9 |

---

## 11. 文档联动（PM 排卡；本卡未改这些文件）与建议拆卡

### 11.1 文档联动

| 文件 | 改动 |
|---|---|
| `docs/Prd/KDS-03-状态机与营业日规则.md` | §2.19.4：时间范围口径补充（`range` 5 档、抽屉只读历史）；§2.19.1/§2.19.4：条件 4 用 `VersionAt + 1` 的判法确认；§2.19.7：`UndoScope=LastActionOnly` 字面语义（D7）；§2.19.10：`StageCompleteCount` 精确定义（§5.1）+ 落表（`DailyStoreStat` +`StageCompleteCount`、`DailyDimStat` +3 列）+ 阈值级别 |
| `docs/Prd/KDS-07-数据库与数据字典.md` | §9.12 `OperationLog`：索引 + `IX_OperationLog_Biz_Action`；§9.22 `DailyStoreStat` +`StageCompleteCount`、`UndoCount/UndoRate` 改为有产出；§9.23 `DailyDimStat` +3 列；§9.19 `PrintTemplate.TemplateKind` 3→4（`VoidSlip`）；§9.20 `PrintJob.Trigger` 保留值 `OnUndoVoid`（无列变更）；§9.20 索引 +`IX_PrintJob_Detail`；`UndoScope`/`UndoPrintVoidSlip`/`UndoRequireSameOperator` 的「已生效」注 |
| `docs/Prd/KDS-08-接口契约.md` | §10.5 `MyOperations` 行补全参数（`range/operatorName/undoableOnly/page/pageSize`）与响应结构；`AllOperations` 标注「V1 未实现」；§10.6 + `UNDO_NOT_LAST_ACTION`（409）行；§10.5.4 整批撤销标注「V1.1 以上 / 附录 A」；§10.5 撤销副作用「撤销时 `PrintJob` 作废 + 作废单」 |
| `docs/Prd/KDS-12-打印子系统.md` | §16.5 模板类型 3→4（`VoidSlip`）；§16.7 B17 口径更新：撤销侧作废单由 `StoreConfig.UndoPrintVoidSlip` 主导（不再要求 `PrintRule` 配 `OnItemCancel`）；§16.4 作废单票样 |
| `docs/Prd/KDS-09-多语言与国际化.md` + `docs/Design/2026-10-24-语言包key清单.md` | §11.1 key 清单登记（§8 的 45 键；三语 767 → 812 条） |
| `docs/Prd/KDS-DDL-SQLite.sql` / `KDS-DDL-SqlServer.sql` | §3.3 增量（4 列 + 2 索引）；索引计数 **79 → 81**（实测两文件 79 条 `CREATE [UNIQUE] INDEX`） |
| `docs/Prd/KDS-数据库性能设计.md` | 索引清单补 `IX_OperationLog_Biz_Action`（按日撤销率）、`IX_PrintJob_Detail`（`Printed` 判定）；`IX_OperationLog_Undo` 说明改「保留备用，列表实时判定不读 `IsUndoable`」；§7 `MyOperations` 分页口径（内存分页 ≤2000 行） |
| `docs/Design/reporting.md` | §3.1 `DailyStoreStat` 行表 + `StageCompleteCount`/`UndoCount`/`UndoRate`；§3.2 维度表 +3 列；§3.4「不产出清单」移除 `UndoCount/UndoRate`（C17 关闭）；§4.2 查询数 4→5；§6.2 `ReportKpisDto` +3 字段；§13 Q7 关闭注 |
| `docs/Design/print-subsystem.md` | §4.1/§4.4 `TemplateKind` 4 类 + `VoidSlip` 校验；§4.2 默认模板种子 +1；§9.1 触发点表 `StageUndo` 行（`Kind=Cancel` 由撤销写路径投、作废单由 `UndoPrintVoidSlip` 触发 `OnUndoVoid`）；§8.1 优先级表 + `OnUndoVoid=100`；B17 注；§9.8 `OnUndoVoid` 记录值 |
| `docs/ProtoType/app.html` / `admin.html` | A-07 抽屉（§7）；报表页第 7 张 KPI 卡（§7.6） |
| `docs/Prd/KDS-00-版本记录.md` | 追加一行：操作历史视图与撤销闭环落地（MyOperations 端点、A-07 抽屉、`VoidSlip` 作废单、`UndoRate` 指标、`UNDO_NOT_LAST_ACTION`） |

> 本方案**未**修改上述任何文件。`UndoPolicy`/`UndoPlanPolicy`/`UndoBatchPolicy`/`UndoPlan` 文档口径不变（本文只加外围入口）。

### 11.2 建议拆卡（供 PM 参考；一次只干一件事）

| # | 卡 | 范围 | 依赖 | 测试归属 |
|:-:|---|---|---|---|
| 1 | Core 纯函数 + 守卫 + 错误码 | §4.3 `OperationHistoryPolicy` + `OperationHistoryFacts/Context` + `UndoHistoryWindow` + `ErrorCode.UndoNotLastAction` + `UndoAsync` 切入口（G1–G4）+ `StoreState.BusinessDayStartHour` + `BusinessDateOf` 修正；核心单测（H1–H8/H11/H15/H20/H24/H36 的 Core 部分）+ 既有 `UndoPolicyTests` 不回归 | — | `Kds.Core.Tests` + `Kds.Api.Tests` |
| 2 | 历史查询端点 | §4.1–§4.6：`MyOperationsQueryService` + `OperationHistoryContracts` + `KdsEndpoints` 路由 + `KdsApiHost` 注册 + 测（H1–H2/H9–H14/H16–H17/H21–H23/H33–H35/H41 的 Api 部分） | 1 | `Kds.Api.Tests` |
| 3 | 打印侧 `VoidSlip` 模板类型 | §6.3：`TemplateKind` 4 类（Vocabulary/Validator/Layout/Factory 分支）+ 默认模板种子 + 渲染自检（票样）+ 模板保存校验用例 | — | `Kds.Printing.Tests` + `Kds.Infrastructure.Tests` |
| 4 | 撤销写路径副作用（打印） | §6.1/§6.4：注入 `IPrintTaskSink` + `IPrintVoidSlipSink`、`ApplyUndoAsync` 事务内 `Kind=Cancel`、提交后作废单、`UndoResponse.VoidSlipJobUid`、`PrintVoidSlipSink` 实现 + 测（H27–H30）；**前置**：`BumpAsync` 挂 `IPrintTaskSink`（若打印接线卡未合，`Printed` 恒 false，见 Q11） | 1, 3 | `Kds.Api.Tests` |
| 5 | 撤销率指标（数据层 + 聚合器 + KPI） | §3 + §5.2：DDL 增量（两份）+ EF 迁移 `AddUndoRateStats` + 实体/配置 + 索引 + `ReportAggregator` 第 5 条查询 + `ReportStatBuilder` + `CalcVersion 1→2` + `ReportKpisDto`/`AdminReportService` + 测（H37–H39） | 1（仅 `OperationLog` 口径不变，可并行） | `Kds.Api.Tests` + `Kds.Infrastructure.Tests` |
| 6 | 前端原型 + 语言包 | §7 + §8：`app.html` A-07 抽屉（真实端点、真实确认、置灰、悬浮原因、范围切换、仅看可撤销、分页、空态、截断/只读提示）+ `admin.html` 第 7 张 KPI 卡（阈值着色）+ 三语 json 45 键 + `ReportLanguagePackTests`/新屏语言包测（H40–H41） | 2, 5 | `Kds.Api.Tests` + 走查 |
| 7 | 文档联动（PM） | §11.1 全部 | 1–6 | — |
| 8 | 验证卡（tester） | §9 全表 + §11.3 验收清单 + 真机走查 | 1–6 | — |

> 卡 1 与卡 5 互不改同一文件（Core vs Reporting/Entities），可并行；卡 3 与卡 1 可并行；卡 4 依赖 1+3；卡 2 依赖 1；卡 6 依赖 2+5。

### 11.3 验证 / 验收清单

| # | 项 | 怎么验 |
|:-:|---|---|
| V1 | 构建零警告 | `dotnet build Kds.sln -c Release` |
| V2 | 全量测试绿（原始输出附卡） | `dotnet test Kds.sln -c Release`（既有 Core / Api / Printing / Infrastructure 不回归） |
| V3 | 已合并撤销后端未被推翻 | `git diff --stat` 不含 `UndoPolicy.cs` / `UndoPlanPolicy.cs` / `UndoBatchPolicy.cs` / `UndoPlan.cs` 语义改动；`UndoPolicyTests` 全绿 |
| V4 | 守卫 G1–G4 | 用例 H5/H11/H15/H20 逐条红→绿；`UNDO_NOT_LAST_ACTION` 在 `ApiContracts` 有文案、HTTP 409 |
| V5 | 端点契约 | curl：`/MyOperations?range=today` 响应顶层 + 行字段逐字段对 §4.4；`undoableOnly`/分页/`operatorName` 缺省/非法参数（H13/H21/H22/H33） |
| V6 | 实时判定一致性 | 同一行「列表 `Undoable=true`」→ 立即 `POST /Undo` 必 200；「列表 `Undoable=false`」→ `POST /Undo` 必返回对应 `UndoBlockedReason` 码（抽样 6 种原因） |
| V7 | 撤销率 | 构造 H37/H38 数据 → `DailyStoreStat`/`DailyDimStat`/`ReportKpisDto` 逐字段；`Σ(MealPeriod)==DailyStoreStat`；T5 回填旧行 `CalcVersion 1→2` |
| V8 | 打印 | H27/H28/H29/H30：`Cancelled+SOURCE_REVOKED`、原 `Success` 不动、`VoidSlip` 任务字段逐字段（`Trigger/Priority/IdempotencyKey/SourceJobId/TemplateId/PrintIndex`）、`UndoResponse.VoidSlipJobUid` |
| V9 | 前端走查 | A-07：入口显隐（综合屏只读/`EnableUndo=0`）、5 档范围切换、仅看可撤销、置灰已撤销、悬浮 10 种原因、确认弹窗只在 `Printed && UndoPrintVoidSlip` 出现、空态三态、截断/只读细条、三语切换无「营业日/营业月」字样；`admin.html` 第 7 张 KPI 卡阈值三色 |
| V10 | 语言包 | 三语 key 集全等；新增 45 键占位符一致；`ReportLanguagePackTests` + 屏语言包测全绿 |

---

## 12. 未决问题（需 PM / 用户拍板；未拍板前按「本方案默认」实施）

| # | 问题 | 本方案默认 | 需谁拍 |
|:-:|---|---|---|
| **Q1** | 是否允许新增错误码 `UNDO_NOT_LAST_ACTION`（409）？PRD 08 §10.6 现无此行 | 新增（只增不改）；若否决 → 退化 `UNDO_STATE_ADVANCED` + `Reason=LastActionOnly`（前端按 `Reason` 选文案） | PM |
| **Q2** | `UndoScope=LastActionOnly` 的「最后一条」：字面（最新一条 `StageComplete`，撤掉后不再能撤更早）vs 栈式（最近一条未撤销的） | 字面（D7） | 用户 / PM |
| **Q3** | PRD 08 的 `GET /api/Terminal/{terminalId}/AllOperations`（综合屏全店只读）V1 是否要做？ | 不做（卡面未列；综合屏只读态无划单记录入口） | PM |
| **Q4** | 整批撤销端点（`BatchUid` 原子撤销 + `BATCH_UNDO_PARTIAL_BLOCKED`）与整桌划 `StageCompleteBatch` / `StageRedo` 未实现（仅纯函数在） | 本方案不做；附录 A 给契约草图，PM 定是否另开 v7.5 卡 | PM |
| **Q5** | 撤销率是否要在屏/管理端提供「按档口/按品项」维度展示（`DailyDimStat` 已落 3 列） | L3 落库留数据；本轮 UI 只做全店 KPI 卡；维度展示后续卡 | PM |
| **Q6** | 抽屉「最近5日/7日/30日/3月」= 营业日字段的**日历跨度**；报表同名按钮 = **营业日序列**（闭店日跳过，读 L3 有行日） | 抽屉按日历跨度（简单、单表可算）；若要求两处严格一致 → 抽屉改读 `DailyStoreStat` 日序列（多一次查询） | PM |
| **Q7** | 作废单模板是否新增第 4 类 `TemplateKind='VoidSlip'`（改 `PrintTemplate` 值域 + 种子 + 管理端模板页）？ | 新增；若否决 → 退化：撤销只作废未打印任务、不补打作废单（撤销仍可用） | PM |
| **Q8** | `PrintJob.Trigger='OnUndoVoid'` 不进 `PrintRule.Trigger`；管理端打印记录页是否需要 DisplayName key `print.trigger.onUndoVoid` | 进记录值不进入规则枚举；打印记录页展示名后续加键（+1 键） | PM |
| **Q9** | 允许 `UndoResponse` 末尾追加可空 `VoidSlipJobUid`（已合并契约只增不改）？ | 允许（亦为 PRD 08 §10.5 撤销响应补一行） | PM |
| **Q10** | C2/C3/C5/C6 的既有缺口是否一并随卡 1 修（G1/G2/G4 + 营业日守卫 + `BusinessDateOf` 硬编码 6）？ | 是（列表与端点必须同一真源；否则跨营业日/Version 边界用例会红） | PM |
| **Q11** | `BumpAsync` 未挂 `IPrintTaskSink`（打印接线卡未合并）→ `Printed` 恒 false | 先按降级实现（不弹确认、不生成作废单）；排卡顺序上打印接线卡先于卡 4 或并行 | PM |
| **Q12** | `UndoRequireSameOperator=1` 时 `operatorName` 必传（缺 → 400）；是否允许服务端用 `TerminalConfig.StaffName` 兜底？ | 不兜底（`StaffName` 仅打印送单人、不随换人更新）；前端必传 | PM |
| **Q13** | `GET/PUT /api/Admin/StoreConfig` 在 main 未实现（`UndoScope/UndoRequireSameOperator/UndoPrintVoidSlip` 现只能种子/直改库） | 不在本方案范围，另开管理端配置卡；本方案只保证三项配置在判定中生效 | PM |
| **Q14** | 原型现有 5 秒 toast「撤回」（`app.html` 本地 demo）接真端点后如何处置？ | 保留划单 toast 文案但不提供「撤回」按钮（PRD 04 §3.5「划单瞬间不给撤销悬浮按钮」）；撤销统一走 A-07 抽屉 | PM |
| **Q15** | 抽屉是否需要「重划 5 秒」（§2.19.12）入口？ | 不做（重划属工作屏卡尾按钮；抽屉撤销后仅置灰） | PM |

---

## 附录 A：整批撤销端点契约草图（**本方案不实现**，Q4 拍板后另开卡）

```
POST /api/Terminal/{terminalId:guid}/UndoBatch
{ "BatchUid": "…", "VersionPerDetail": { "<detailId>": 12, … } | null, "ClientEventId": "…", "OperatorName": "…", "OccurredAt": "…" }
```
- 取 `OperationLog WHERE BatchUid=@BatchUid AND Action='StageComplete' AND Result='Success'`（走 `IX_OperationLog_Batch`）→ 逐行 `OperationHistoryPolicy.Decide`（若 `VersionPerDetail` 缺省则用各行明细当前 `Version` 作并发闸）→ `UndoBatchPolicy.Decide` 收敛：**任一行不可撤 → 409 `BATCH_UNDO_PARTIAL_BLOCKED`，整批不撤**（逐行原因放 `Results`）；全可撤 → 单事务逐行回滚 + 每行 `StageUndo` 行 + 每行 `Item.Undo` Outbox + 聚成一条 `BatchReverted` 推送。
- 响应：`{ ErrorCode, BatchUid, Results: [{ OperationUid, DetailId, Success, ErrorCode?, Reason? }], Revision, ServerNow }`；幂等：`ClientEventId` 唯一（`UX_OperationLog_ClientEventId` 思路，整批共用首行）。
- 抽屉行为（届时）：同 `BatchUid` 行头显示「整桌」小标 + 「撤销本批」一次请求；任一行不可撤 → 整批按钮置灰（悬浮列首个被阻原因）。

---

## 附录 B：`OperationHistoryPolicy` 伪代码（给实现卡直接翻译）

```csharp
public static TransitionDecision Decide(
    in OperationHistoryFacts row, in LineSnapshot line,
    in UndoOptions options, in OperationHistoryContext ctx, DateTimeOffset now)
{
    // 0) G1：只有成功的划单操作可撤
    if (!string.Equals(row.Action, "StageComplete", StringComparison.Ordinal)
        || !string.Equals(row.Result, "Success", StringComparison.Ordinal))
        return TransitionDecision.Reject(ErrorCode.UndoStateAdvanced, "NotUndoableAction");

    // 1) G3：跨营业日只读（BusinessDate 为空的历史行不拦，回落时间窗）
    if (row.BusinessDate is { } bd && bd != ctx.TodayBusinessDate)
        return TransitionDecision.Reject(ErrorCode.UndoWindowExpired, "CrossBusinessDay");

    // 2) 复用 UndoPolicy 六步（开关→归属→已撤销→时间窗→状态→Version）；G2：ExpectedVersion = VersionAt + 1
    var command = new UndoCommand(
        OperationUid: row.OperationUid, TerminalId: ctx.TerminalId, OperatorName: ctx.OperatorName,
        ExpectedVersion: (row.VersionAt ?? -1) + 1, ClientEventId: Guid.Empty, OccurredAt: now);
    var gate = UndoPolicy.Decide(command, ToSnapshot(row), line, options, now);
    if (!gate.IsAllowed) return gate;           // 错误码 / Reason 原样透传

    // 3) G4：LastActionOnly（仅当其余条件全部通过才判，避免掩盖更精确原因）
    if (options.Scope == UndoScope.LastActionOnly
        && (ctx.LatestStageCompleteUid is null || row.OperationUid != ctx.LatestStageCompleteUid.Value))
        return TransitionDecision.Reject(ErrorCode.UndoNotLastAction, "LastActionOnly");

    return TransitionDecision.Allow();
}

private static OperationSnapshot ToSnapshot(in OperationHistoryFacts row) => new(
    row.OperationUid, row.DetailId, row.TerminalId, row.OperatorName,
    row.FromStage, row.ToStage, row.FromStatus, row.ToStatus,
    row.Qty, row.VersionAt, row.OccurredAt, row.RevertedAt, RedoOfOperationUid: null);
```

> `UndoAsync` 用它替换原来对 `UndoPolicy.Decide` 的直接调用（`command.ExpectedVersion` 用 `VersionAt+1`，`request.Version` 只进 `ApplyUndoAsync` 的 `WHERE Version=@Version`）；`MyOperationsQueryService` 对每行用它得到 `Undoable`/`TransitionDecision.ErrorCode`/`Reason` 再按 §4.3 映射表转 DTO。

---

## 13. 变更记录

| 日期 | 变更 |
|---|---|
| 2026-12-27 | 初版（卡 t_64280dc8）：缺口盘点 C1–C15 + 决策 D1–D20 + 历史查询端点契约（`MyOperations`，§4）+ `OperationHistoryPolicy` 八步判定与 G1–G4 守卫（§4.3 / §10）+ DDL 增量 4 列 / 2 索引 / EF 迁移（§3）+ UndoRate 定义与聚合接入（§5）+ VoidSlip 作废单与事务先后（§6）+ 二次确认（§6.5）+ A-07 抽屉与管理端 KPI UI 契约（§7）+ 45 条语言包 key（§8）+ 41 条边界用例（§9）+ 最小修正清单（§10）+ 文档联动与拆卡 8 张（§11）+ 15 条未决（§12）+ 附录 A 整批撤销草图 / 附录 B 伪代码 |
