# 沽清 / 报损子系统架构方案（SoldOutLog 审批流 + 报损 Void + 沽清申请 UnableToCook + 屏端「做不了」按钮）

> **卡**：t_79bf517f（architect 架构方案卡）· **分支** `wt/t_79bf517f`
> **产出**：本文件。**本卡只出方案 + 契约 + 边界用例**，不改 `src/`、`docs/Prd/`、`schema/`、两份 DDL、原型、语言包 json；实施由 PM 拆卡后按本文执行。
> **输入真值顺序**（冲突时按此裁决）：卡面「已落地（不要重做、不要推翻）」→ 本方案 §1 口径裁决 → PRD v7.15 `KDS-03 §2.17 §2.18 §2.18.3 §2.18.7 §2.18.8` / `KDS-05 §4.7.2` / `KDS-07 §9.15b §9.4` / `KDS-08 §10.8.4 §10.9 §10.6` → `docs/Prd/schema/{inbound,outbound,common}.schema.json` → 已合并代码（`SoldOutLog` 表与 EF、`OrderDetail.Void*` 三列、`StoreConfig.SoldOutMode`、`PosReceipts` 三条出站回执、`AdminOutboxService` 三个发起端点、`PosEventService.ProcessVoidAsync/ProcessSoldOutAsync`、`AdminPermission.VoidSoldOutRecover`）。
> **代码现状（已核对，2026-12-27 / main cdc701b）**：数据层（`SoldOutLog` 29 表之一 + EF Configuration + 3 个索引）、`OrderDetail.VoidQty/VoidReasonCode/VoidRemark/VoidAt/VoidBy`、`StoreConfig.SoldOutMode`、出站三回执（`Item.Void` / `Item.UnableToCook` / `Item.SoldOutRequest`）、管理端四写端点（`POST /api/Admin/voids` / `soldouts` / `unable-to-cook` / `crossday/close`，均 `VoidSoldOutRecover`）、入站 `Item.Void` / `Item.SoldOut`（含 `InboundSchemaValidator` 严格校验）、`VoidReasonCode` 枚举（10 间隔 8 值）**均已落地**。**未落地**：`GET /api/Admin/SoldOuts`、`POST /{uid}/Approve`、`POST /{uid}/Release`、屏端「做不了」端点与按钮、POS 能力位配置与读取、限量扣减 / 定时恢复、报损待归因补填、管理端 B-16 页。
> **范围**：V1 = 审批流三端点 + 状态机与对账补齐 + 报损枚举/补归因 + 屏端「做不了」+ 屏端沽清（可裁，Q6）+ B-16 页面契约 + 限量扣减/定时恢复 + 多语言 + 边界用例。**0 新增列 / 0 迁移**（§3.1 逐列核对）。

---

## 0. 方案摘要

1. **`SoldOutLog.Status` 维持 PRD 07 §9.15b 的四态 `Requested / Active / Rejected / Ended`**；卡面与 PRD 08 §10.8.4 的 `Released` 只作**动作/端点名**（`POST …/{uid}/Release`），落库一律写 `Status='Ended'` + `EndReason='Manual'`（C1 / D1）。入站 `Item.SoldOut` 既有实现写的也是 `Ended`，不新增第五态、不改已合并测试口径。
2. **审批流三端点**（§5）：`GET /api/Admin/SoldOuts`（读，`RequireAdminSession`，Dapper 分页——EF SQLite 不能 `ORDER BY DateTimeOffset`）、`POST /{uid}/Approve`（`Requested→Active`，记 `ApprovedBy/ApprovedAt`）、`POST /{uid}/Release`（`Requested|Active→Ended`，记 `EndAt/EndReason=Manual`）。**幂等口径**：目标态已达成 → `200` 原样返回、不写库/不记日志；非法迁移 → `409 SOLD_OUT_INVALID_TRANSITION`；不存在/已删 → `404 SOLD_OUT_NOT_FOUND`；并发用**单条条件 UPDATE**（`WHERE Uid=@uid AND Status=…`）落地。**两个端点都不产生出站回执**（D6 / D7：契约里没有「恢复/审批」出站事件，不回执是红线内的唯一正确选择，UI 给文案提示）。
3. **入站对账补齐（只补缺，不推翻）**：`DishItem.IsSoldOut` 由「存在任一 Active 记录」收敛为**纯函数 `SoldOutRules.IsEffective(log)` = `Status=Active && (SoldOutType≠LimitedQty || SoldQty≥LimitQty)`**（限量未耗尽不算沽清）；`ApprovedBy/ApprovedAt` **只在首次进入 Active 时写**，重复 Active 回传不覆盖；`Ended` 只收口 `StartAt ≤ (item.EndAt ?? 信封 Timestamp)` 的未结束记录（**新沽清不被迟到回传误关**）；迟到 `Active`/`Rejected` 按时间戳判过期回传并告警忽略（§6 矩阵）。`Item.Void` 原因口径不变（缺省留 `NULL`=待归因，合法序号直接采用，未知归 99+告警），补一条管理端**补归因**端点 `POST /api/Admin/voids/{detailId}/Reason` + 读端点 `GET /api/Admin/Voids`（报损候选/记录/待归因三用）。
4. **报损原因枚举**沿用已落地 `VoidReasonCode`（0/10/20/30/40/50/60/70/99，10 间隔只增不改）；**仅 `99 Other` 强制 `VoidRemark`**（管理端发起时校验；POS 入站不拒）；管理端表单=下拉 9 项 + 备注（≤200）；出站 `Item.Void.VoidReasonCode/VoidRemark` 直映整数序号，展示走语言包 `void.reason.*`（已有 9 键）。
5. **屏端**：`POST /api/Terminal/{terminalId}/UnableToCook`（新增，`X-Kds-DeviceKey` 鉴权口径对齐 CardRows 窄写）+ `/Action`、`/ReportAction` 离线别名 `Action="ItemUnableToCook"`；**行级**入口（不做卡级），显隐四条（`SupportsUnableToCook` · `EnableOperate` · 行 ∈ Prep/Cook 且 `RemainingQty>0` · 本地 60s 冷却）；`SupportsUnableToCook=false` → **隐藏按钮 + 端点 409 `POS_CAPABILITY_UNSUPPORTED`**。`SupportsSoldOut=false` → 沽清**一律本地生效**（`Status=Active`、`DishItem.IsSoldOut` 按耗尽规则、**不入队任何 `Item.SoldOutRequest`**、响应 `LocalOnly=true`），`PosOnly` 仍 409 `SOLD_OUT_POS_ONLY`。能力位落 **appsettings `Kds:Pos:Capabilities`**（`PosCapabilities` options，V1 默认全开，见 C8 / Q3）。屏端 `GET /api/Terminal/{id}/Config` 追加 4 个只读字段（`SoldOutMode` / `EnableOperate` / `SupportsUnableToCook` / `SupportsSoldOut`）做按钮显隐。

---

## 1. 口径冲突与缺口盘点（本方案一次收口）

| # | 现状（出处） | 冲突 / 缺口 | 本方案裁决 |
|---|---|---|---|
| **C1** | 卡面 + PRD 08 §10.8.4 写 `Active → Released`；PRD 03 §2.18.8、PRD 07 §9.15b、`common.schema.json#SoldOutStatus` 与已合并的 `PosEventService.ProcessSoldOutAsync` 都写 **`Ended`**（四态 `Requested/Active/Rejected/Ended`） | 第五态 `Released` 与 `Ended` 语义重复；入站与出站/审批两条路会写出两个值 | **落库只留四态**；`Released` = 端点动作名；Release 写 `Status=Ended` + `EndReason=Manual`。PRD 08 §10.8.4 措辞由 PM 在 00 号文件补一行注（Q1） |
| **C2** | PRD 03 §2.18.4「`LimitedQty` 卖出 N 份后自动沽清」、§2.18.7「到 0 转 `Active` 并推 POS」；已合并代码 `shouldBeSoldOut = open.Any(Status=="Active")` | 限量配额未耗尽时就被置 `DishItem.IsSoldOut=true`（=刚设「限量 5 份」立刻变已沽清，自相矛盾）；「到 0 转 Active」与 `Active`=生效中 字面冲突 | **`Active` = 沽清/配额在生效中**；`IsSoldOut`（对外「已沽清」）只在 **`SoldQty ≥ LimitQty`（耗尽）** 时为 true（D3 / §8）；PRD「到 0 转 Active」解释为「到 0 时菜单变沽清（`IsSoldOut`）」。`EndReason=LimitReached` 用于 Ended 无 `EndReason` 时的推断（§6.3） |
| **C3** | PRD 07 §9.15b `EndAt` 定义「结束时间」；`IX_SoldOutLog_Status_End (Status, EndAt)` 又是「`UntilTime` 到点扫描」；出站 `SoldOutRequestItem.EndAt` 是「**预定**恢复时刻」；已合并 `SoldOutAsync` 创建时就把计划 `EndAt` 写进 `EndAt` | `EndAt` 一个列两种含义，实现者必踩 | **`EndAt` 双态语义**：`Status=Active && SoldOutType=UntilTime` 时 = **计划恢复时刻**（供定时器扫索引）；进入 `Ended/Rejected` 后 = **实际结束时刻**（Release/入站 Ended 覆盖）。`UntilManual`/`LimitedQty` 在 Active 期间 `EndAt` 恒 `null`（§3.2） |
| **C4** | 已合并 `SoldOutAsync` 写 `RequestedFrom='Admin'`（有测试钉死）；PRD 07 §9.15b 枚举只有 `Kds` / `Pos` | 值域与 PRD 不一致 | 保留已合并值，**取值域定为 `Kds`（屏端申请）/ `Admin`（管理端发起）/ `Pos`（POS 主动）**；建议 PRD 07 §9.15b 补 `Admin`（Q5） |
| **C5** | 已合并 `AdminOutboxService.ResolveVoidReasonCode(null)` → `Other(99)`；PRD §2.17.1「`0 Unspecified` = 操作人没选原因（允许）」 | 缺省被记成 99 又要求「99 需备注」→ 自相矛盾 | **缺省（null/省略）→ `0 Unspecified`**（不强制备注）；**显式 `99` → 必须带 `VoidRemark`**（管理端 400 `VOID_REMARK_REQUIRED`；POS 入站不拒） |
| **C6** | PRD 08 §10.8.4 只列 4 条（GET/POST/Approve/Release）；管理端「报损入口」需要**选行**与**待归因列表**，仓库无 `GET /api/Admin/Reports/Details` 等任何行级读端点 | 报损表单无从选行；POS 发来无原因的 `Item.Void` 无从补填 | 新增 2 条管理端读/写：`GET /api/Admin/Voids`（候选/记录/待归因三用）+ `POST /api/Admin/voids/{detailId}/Reason`（§5.5）；建议 PRD 08 §10.8.4 追加 2 行 |
| **C7** | PRD 08 §10.9「声明位置 = `PosAdapterConfig.Capabilities`」「**未声明 = 不支持**」；仓库**无任何适配器配置/表/列**（`grep Capabilit` 0 命中），且已合并四写端点与 11 条 Api 测试**默认无条件入队** | 若照字面「未声明=不支持」实现，默认装机即全拒，已合并测试全红 | 能力位落 **appsettings `Kds:Pos:Capabilities`**（options 绑定，非 DB）；**V1 缺省值 = 全开**（`SupportsUnableToCook=true, SupportsSoldOut=true`），仅显式 `false` 才降级；与 PRD 字面的偏差记入 Q3 由 PM 拍板（待适配器配置页落地再翻默认） |
| **C8** | PRD 03 §2.18.3「屏上点【沽清】」+ 原型 `app.html` 有沽清侧栏选择器；但终端侧**没有**沽清端点，也**没有**品项菜单读端点（`ActiveItems` 只有订单行） | 屏端沽清无契约、无数据源 | 新增 `POST /api/Terminal/{terminalId}/SoldOut`（复用同一服务与 `SoldOutMode` 分流）+ 只读 `GET /api/Terminal/{terminalId}/SoldOutCandidates`（快照 0 查库）；**整块可裁**（Q6：V1 只做管理端发起则删该两节） |
| **C9** | PRD 03 §2.18.5「申请中标黄『沽清申请中』」；快照 `LineState`/`DetailRow` 只有 `IsSoldOut`（来自 `DishItem.IsSoldOut`），无「申请中」标记 | 屏上分不清「申请中」与「已沽清」 | 快照加载「未结束 `SoldOutLog`」→ `DetailRow.SoldOutPending`（bool，默认 false，追加字段向后兼容）；`DishState.IsSoldOut` 口径按 D3（§9.4；可放最后一张卡） |
| **C10** | 已合并 `SoldOutAsync`：不限 `UntilTime` 必带 `EndAt`、不限 `LimitedQty` 必带 `LimitQty`、不限非限量不得带 `LimitQty`、不限非到点不得带 `EndAt`；同品项可无限叠加 `Requested`；`KdsDirect` 建 Active 时旧 `Requested` 行永挂 | 入参组合可造出「限量无数量」「到点无时刻」脏行；申请中行永不收敛 | §5.2 补齐 5 条跨字段校验 + 「已有 Active → 409 `SOLD_OUT_ALREADY_ACTIVE`」+ 「KdsDirect/生效时同品项既有 `Requested` 行一并收口为 `Ended/Manual`」。**保留**已合并测试钉死的「`Requested` 可叠加 + 同品项多行」口径 |

---

## 2. 关键决策总表

| # | 决策 | 选型 | 为什么不选另一个 |
|---|---|---|---|
| **D1** | `Released` 落不落库 | **不落库**；Release 写 `Ended` + `EndReason=Manual` | 落第五态：入站 `Ended` 与本地 `Released` 变成同义两值，`IX_SoldOutLog_Item_Active`、报表、已合并测试全要改；改列宽/PRD 07/03 三份文档；收益 0 |
| **D2** | 状态机纯函数落点 | 新增 `Kds.Core/Domain/SoldOutRules.cs`（**0 IO 静态纯函数**）：`CanApprove(from)` / `CanRelease(from)` / `IsEffective(log)` / `IsExhausted(log)` / `PickOpenForActive(open)` / `PickOpenForRejected(open)` / `CutoffForEnded(step, envelopeTs)` / `InferEndReason(log, payloadEndReason)` / `ShouldFlipIsSoldOut(activeLogs)` | 把判定散在 `AdminOutboxService` / `PosEventService` / 定时器 / 限量扣减四处 → 规则必漂移（C2 已经漂了一次）；Core 纯函数可被 4 处共用 + 单测正反全覆盖 |
| **D3** | `DishItem.IsSoldOut` 唯一判据 | `IsSoldOut = ∃ SoldOutLog(Active) ∧ IsEffective(log)`，`IsEffective = Status=Active && (SoldOutType≠LimitedQty \|\| SoldQty ≥ LimitQty)`；`UntilManual`/`UntilTime` 的 `IsEffective` 恒 `Status==Active` | 「Active 即已沽清」：限量配额期间误报已沽清（C2）；「任意未结束即 true」：`Requested` 申请中会提前标黄 |
| **D4** | 限量的 `SoldQty` 谁加 | **KDS 下单入口累加**（`ProcessCreateAsync` 新明细 + `ProcessUpdateAsync` 加菜明细，按 `DishItemId` 汇总 `Qty`），**只增不减**（退菜/报损不回补配额）；POS 回传 `SoldQty` 时**以 POS 为准覆盖** | 只信 POS 回传：POS 未推 `SoldQty` 时 KDS 永远不耗尽；退菜回补：客流高峰并发下会超卖（保守不放货） |
| **D5** | 「到点恢复 / 跨营业日」定时器 | 新增 `SoldOutExpiryHostedService`（`BackgroundService`，**每 60s 一拍**，复用 `HeartbeatHostedService` 的 `EmitOnceAsync` 可测模式）：① `Status=Active && SoldOutType=UntilTime && EndAt <= now` → `Ended/AutoTime`；② `BusinessDate < 当前营业日 && Status ∈(Requested,Active)` → `Ended/CrossDay`、`EndAt=now`；**时间比较在内存做**（SQLite `datetimeoffset` 是 TEXT），更新用条件 `ExecuteUpdate`；受影响品项重算 `IsSoldOut` + reload 投影 | 等维护窗口（PRD 明令禁止）；SQL 里文本比时间（跨时区/格式漂移踩雷，见 `voice-call` 卡 4 的 EF `OrderBy(DateTimeOffset)` 坑）；`LimitReached` 无需定时（下单即判） |
| **D6** | Approve 是否回执 POS | **不回执** | 契约只有 `Item.SoldOutRequest(Mode=Request/Notify)` 与 `Item.SoldOut`（入站），没有「已批准」出站事件；再发一遍 `Request` 是噪声 + 幂等键要造新 `operationUid` 绕唯一索引；POS 菜单仍归 POS（§2.18.3 两段式） |
| **D7** | Release 是否回执 POS | **不回执**（契约缺口，Q2） | `Item.SoldOutRequest.Items[]` 只有 `Target/SoldOutType/LimitQty/EndAt`，无 `Status`，表达不了「恢复」；硬塞 `EndAt=now` 是对契约的自由解释，POS 端不可能按此实现。管理端 Release 仅本地收口 + UI 提示 `adm.soldOut.releasePosHint`；`PosConfirm` 门店以 POS 回推 `Ended` 为准（收口后幂等） |
| **D8** | 报损补归因端点 | `POST /api/Admin/voids/{detailId:guid}/Reason`（`VoidSoldOutRecover`），**允许覆盖**（含已填） | 只读审计不可纠错：填错原因只能改库；不落 `OperationLog`：成本归因不可追溯 → 每次变更记 1 行 `Action=ItemVoidReason`；**不推 POS**（§10.9 #6 原因由 KDS 填，POS 不需要） |
| **D9** | 能力位载体 | `PosCapabilities` options（`Kds:Pos:Capabilities`），`appsettings` 默认 `{SupportsUnableToCook:true, SupportsSoldOut:true}`；`IOptions<PosCapabilities>` 注入服务（`IConfiguration` 静态读亦可） | 加 `StoreConfig` 两列：改 DDL+迁移+快照+管理端配置页，V1 无适配器配置页承载；读 appsettings：**0 迁移**，运维可改，且与 `Kds:Voice` 同款口径 |
| **D10** | 屏端「做不了」入口 | **行级**（行尾按钮组，与行内【划菜】同排）；不做卡级 | 卡级=多行，`Item.UnableToCook` 落 `PosOrderNo/LineNo` 单行，卡级要弹行选择器（多两步）；行 `Expo/Done`（已出品）不显示（已出品只能报损） |
| **D11** | 屏端写端点鉴权 | 复用 `PUT …/CardRows` 口径：`terminalId` 必须存在（401 `UNAUTHORIZED` `TerminalNotFound`）→ `IsEnabled`（403 `TERMINAL_DISABLED`）→ `DeviceKey` 匹配（配置了就必须等值，401 `UNAUTHORIZED` `DeviceKeyMismatch`）→ `EnableOperate`（403 `TERMINAL_NOT_ALLOWED` `EnableOperateDisabled`） | 不引入管理端 Cookie（屏无会话）；不放开成无鉴权写 |
| **D12** | 屏端离线通道 | `POST /api/Terminal/{id}/Action` 与 `/ReportAction` 追加 `Action="ItemUnableToCook"`（与既有 `CallTable` 同分发器）；`TerminalActionRequest` 追加可空字段；屏端沽清走在线 HTTP（不进离线 Action：离线时菜单状态无意义） | 不新增 Hub 方法（PRD 08 §10.5「11 个方法」计数不动）；`Action` 枚举 `ItemUnableToCook` 本就在 §10.5.3 |
| **D13** | 并发与幂等落地 | Approve/Release 用单条条件更新 `ExecuteUpdateAsync(WHERE Uid=@u AND Status=@expected)`；影响 0 行 → 重读判「幂等（目标态已达成）」或 `409`；`Outbox` 幂等键沿用 `PosReceipts.*` 不动 | 先读后写：SQLite 无行锁 + SQL Server READ COMMITTED 下双审批双写；`if` 判状态再 `SaveChanges` 不是原子 |
| **D14** | 列表读路径 | `GET /api/Admin/SoldOuts` 与 `GET /api/Admin/Voids` 走 **Dapper 原文 SQL + `ISqlDialect`（LIMIT/OFFSET）**；`ORDER BY` 不用 `DateTimeOffset` 列（SQLite provider 不支持排序）——`SoldOuts` 按 `CreatedAt` 用文本排序在 SQLite 可用但**跨引擎不一致**，统一改用 `BusinessDate DESC, Status, Uid` + 内存按 `StartAt` 排序（单页 ≤200 行） | EF LINQ `OrderBy(DateTimeOffset)` 在 SQLite 直抛（`CallService` 冷却 seek 踩过）；EF 排序在 SQL Server 与 SQLite 对 TEXT 时间列结果不同 |
| **D15** | 报损候选/记录/待归因三合一读 | `GET /api/Admin/Voids?voidableOnly=&reasonPending=`（互斥过滤；默认=`VoidQty>0` 报损记录） | 拆三个端点：PRD 计数膨胀 + 三份几乎相同 SQL；不提供：管理端报损表单无数据源（C6） |
| **D16** | 新增错误码 | 新增 4 个：`SOLD_OUT_NOT_FOUND`(404) / `SOLD_OUT_INVALID_TRANSITION`(409) / `POS_CAPABILITY_UNSUPPORTED`(409) / `DETAIL_VOIDED`(409)；报损无记录可归因复用 `VALIDATION_FAILED`+`Reason=VoidNotFound` 还是新码？→ **新码 `VOID_NOT_FOUND`(409)**（共 5 个）。`ErrorCodeHttpStatus` 默认分支是 `_ => 409`，**404 的新码必须显式加到 404 行** | 全塞 `VALIDATION_FAILED`(400)：非法迁移本质是状态冲突（409），前端要区分「可重试/需刷新」 |

---

## 3. 数据层核对（复用已建表列，**0 新增列 / 0 迁移**）

### 3.1 逐列核对（无 DDL 增量，两份 DDL / EF 迁移**均不动**）

| 需要的能力 | 复用列 | 结论 |
|---|---|---|
| 审批流三端点 | `SoldOutLog`: `Status` / `ApprovedBy` / `ApprovedAt` / `EndAt` / `EndReason` / `UpdatedAt` / `IsDeleted` | 够用 |
| 限量退减 | `LimitQty` / `SoldQty` / `SoldOutType` | 够用 |
| 报损归因 | `OrderDetail.VoidQty` / `VoidReasonCode` / `VoidRemark` / `VoidAt` / `VoidBy` | 够用 |
| 能力位 | `appsettings` `Kds:Pos:Capabilities`（D9） | 不进 DB |
| 屏上「申请中」标 | 快照内存派生（`DetailRow.SoldOutPending`，C9） | 不进 DB |
| 审计 | 既有 `OperationLog` | 够用 |

> **结论**：本方案 **0 新增列**，`KDS-DDL-SQLite.sql` / `KDS-DDL-SqlServer.sql`、EF 实体、Configuration、SQLite 迁移**一律不改**。若实施中有人要加列，先回卡上说明（本方案已论证不需要）。

### 3.2 字段语义定稿（写进代码 XML 注释，防再漂）

| 列 | 定稿语义 | 取值 / 约束 |
|---|---|---|
| `Status` | 沽清记录状态（四态，C1） | `Requested` / `Active` / `Rejected` / `Ended`；透明状态机见 §4 |
| `SoldOutType` | 时效类型 | `UntilManual`（默认）/ `UntilTime` / `LimitedQty` |
| `LimitQty` | 仅 `LimitedQty`：配额上限（允许继续售卖的份数）；其它类型恒 `null` | `> 0`（`≤0` → 400 `LimitQtyNotPositive`） |
| `SoldQty` | 自 `StartAt` 起该品项**已下单份数**（含赠菜；只增不减）；POS 回传时覆盖 | `≥ 0`；`RemainingQty = max(0, LimitQty − SoldQty)` |
| `EndAt` | **双态**（C3）：`Active && UntilTime` → 计划恢复时刻；`Ended/Rejected` → 实际结束时刻；`Active && (UntilManual \| LimitedQty)` → `null` | 写入统一 `TruncateToSeconds(now)` |
| `EndReason` | `Manual` / `AutoTime` / `LimitReached` / `CrossDay` | `Requested`/`Active` 恒 `null` |
| `ReasonCode` | 沽清原因（§2.18.6） | `0/10/20/30/40/50/99`；未知入站归 99 + 告警 |
| `RequestedBy` | 发起人（屏账号名/管理端账号；POS 主动发起为空） | ≤64 |
| `RequestedFrom` | `Kds`（屏端申请）/ `Admin`（管理端发起）/ `Pos`（POS 主动沽清） | 长度 ≤8 已满足（`Admin`=5） |
| `ApprovedBy` | 确认/审批人（POS `ApprovedBy` 或管理端会话账号；POS 主动且未给则 `null`） | ≤64；**只在首次进入 Active 写**（§6.2） |
| `ApprovedAt` | 进入 Active 的时刻（首次） | 重复 Active 回传**不覆盖** |
| `StartAt` | 沽清开始（KDS 侧 = 写入时刻；POS 回传带 `StartAt` 则采用） | — |
| `BusinessDate` | 写入时的营业日（`BusinessDayStartHour` 口径） | 跨日/定时失效判据 |

---

## 4. SoldOutLog 状态机

### 4.1 允许的迁移（唯一真值，落 `SoldOutRules`）

| From | To | EndReason | 触发者（合法入口） |
|---|---|---|---|
| （无） | `Requested` | — | `POST /api/Admin/SoldOuts`（`PosConfirm`）· `POST /api/Terminal/{id}/SoldOut`（`PosConfirm`） |
| （无） | `Active` | — | `POST …/SoldOuts`（`KdsDirect`）· 入站 `Item.SoldOut Status=Active`（POS 主动，§6.2） |
| `Requested` | `Active` | — | `POST …/{uid}/Approve` · 入站 `Active`（POS 批复） |
| `Requested` | `Ended` | `Manual` | `POST …/{uid}/Release`（**撤回申请**）· 入站 `Ended`（POS 撤销） |
| `Requested` | `Rejected` | 入站 `EndReason` 或 `null` | 入站 `Rejected` |
| `Active` | `Ended` | `Manual` / `AutoTime` / `CrossDay` / 入站 `EndReason` | `POST …/{uid}/Release` · 入站 `Ended` · 定时器（D5） |
| `Active` | `Active`（刷新） | — | 入站 `Active` 重复回传（只刷 `SoldOutType/LimitQty/SoldQty/StartAt/EndAt/EndReason/ReasonCode/Remark`，§6.2） |
| `Ended` | `Ended` | — | 幂等（Release 重放 / 入站 Ended 迟到）——**不写库** |
| `Rejected` | `Rejected` | — | 幂等（入站 Rejected 重放）——**不写库** |

**非法**（一律 `409 SOLD_OUT_INVALID_TRANSITION`，`Reason=From:{status}:Action:{Approve|Release}`）：`Ended→Active`、`Rejected→Active`、`Active→Requested`、`Active→Rejected`、`Ended→Requested`、`Rejected→Ended`（Release 不接 `Rejected`，POS 已否决即终态）。

> 入站的 `Active/Rejected/Ended` 不会返回 `SOLD_OUT_INVALID_TRANSITION`——POS 回传走 §6 的对账规则（容忍、幂等、告警，**不拒收**，守「绝不静默拒单」同理）。

### 4.2 幂等口径（逐端点写死）

| 场景 | 返回 | 写库 | 日志 | 回执 |
|---|---|---|---|---|
| Approve：`Requested` | `200` + 新 DTO | 迁移 + 可能翻 `IsSoldOut` | `OperationLog(Action=ItemSoldOutApprove)` | 无（D6） |
| Approve：已 `Active` | `200` + 当前 DTO | **不写** | 不写 | 无 |
| Approve：`Rejected`/`Ended` | `409 SOLD_OUT_INVALID_TRANSITION` | 不写 | 不写 | — |
| Approve：不存在 / `IsDeleted` / 他店 | `404 SOLD_OUT_NOT_FOUND` `Reason=Uid:{uid}` | 不写 | — | — |
| Release：`Requested` / `Active` | `200` + 新 DTO | 迁移 + 重算 `IsSoldOut` + reload 投影 | `OperationLog(Action=ItemSoldOutRelease)` | 无（D7） |
| Release：已 `Ended` | `200` + 当前 DTO | **不写** | 不写 | 无 |
| Release：`Rejected` | `409 SOLD_OUT_INVALID_TRANSITION` | 不写 | — | — |
| Release：不存在 | `404 SOLD_OUT_NOT_FOUND` | — | — | — |
| 并发 Approve ×2（同 uid） | 恰 1 次迁移 + 1 次 200 迁移结果；另 1 次 200 幂等 | 1 行 | 1 行 | — |
| 并发 Approve + Release | 按先到者：Approve 先 → Requested→Active 然后 Active→Ended；Release 先 → Ended，Approve 得 409 | — | — | — |

### 4.3 并发写法（D13，进单测）

```
// 条件更新（EF Core ExecuteUpdate，两引擎通用）
rows = db.SoldOutLogs.Where(x => x.Uid == uid && x.StoreId == storeId && !x.IsDeleted && x.Status == "Requested")
         .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "Active")
                                   .SetProperty(x => x.ApprovedBy, actor)
                                   .SetProperty(x => x.ApprovedAt, now)
                                   .SetProperty(x => x.UpdatedAt, now))
// rows == 1 → 成功；rows == 0 → 重读该行：
//   不存在/已删 → 404；Status == 目标态 → 200 幂等（不写）；其它 → 409
```
Release：`Status IN ('Requested','Active')` 作为条件；`SetProperty(EndAt, now).SetProperty(EndReason, "Manual").SetProperty(Status, "Ended")`。
（`IsSoldOut` 与 `OperationLog` 在同一次 `SaveChangesAsync` 提交，失败回滚投影响——与既有「先落业务表 + 回执，同一事务」口径一致。）

### 4.4 `SoldOutRules` 纯函数契约（`src/Kds.Core/Domain/SoldOutRules.cs`）

```csharp
namespace Kds.Core.Domain;

/// <summary>沽清状态机与判定（设计 docs/Design/sold-out-void.md §4；0 IO，纯函数）。</summary>
public static class SoldOutRules
{
    public const string StatusRequested = "Requested";
    public const string StatusActive = "Active";
    public const string StatusRejected = "Rejected";
    public const string StatusEnded = "Ended";
    public const string TypeUntilManual = "UntilManual";
    public const string TypeUntilTime = "UntilTime";
    public const string TypeLimitedQty = "LimitedQty";
    public const string EndManual = "Manual";
    public const string EndAutoTime = "AutoTime";
    public const string EndLimitReached = "LimitReached";
    public const string EndCrossDay = "CrossDay";

    /// <summary>Approve：仅 Requested → Active 合法。</summary>
    public static bool CanApprove(string? from);

    /// <summary>Release：Requested 或 Active → Ended 合法。</summary>
    public static bool CanRelease(string? from);

    /// <summary>限量是否耗尽（非限量恒 false）。</summary>
    public static bool IsExhausted(string soldOutType, decimal? limitQty, decimal soldQty);

    /// <summary>该记录当前是否「导致已沽清」= Status=Active && !(LimitedQty && !Exhausted)。</summary>
    public static bool IsEffective(string status, string soldOutType, decimal? limitQty, decimal soldQty);

    /// <summary>批量重算：任一 Active 且 IsEffective → true。</summary>
    public static bool ShouldFlipIsSoldOut(IEnumerable<(string Status, string SoldOutType, decimal? LimitQty, decimal SoldQty)> logs);

    /// <summary>入站 Ended 收口截止时刻 = item.EndAt ?? 信封 Timestamp；只收口 StartAt ≤ cutoff。</summary>
    public static bool ShouldCloseOnEnded(DateTimeOffset logStartAt, DateTimeOffset cutoff);

    /// <summary>入站 Ended 未给 EndReason 时的推断：LimitedQty 且已耗尽 → LimitReached；否则 Manual。</summary>
    public static string InferEndReason(bool provided, string? payload, string soldOutType, decimal? limitQty, decimal soldQty);
}
```

**单测口径（Core 层，正 + 反各至少 1）**：`CanApprove/CanRelease` 全 4×2 组合；`IsExhausted`（限量为 null 的脏数据 → false）；`IsEffective` 4 组合；`ShouldFlipIsSoldOut`（Active 有耗尽/未耗尽、仅 Requested、仅 Ended）；`ShouldCloseOnEnded` 边界（相等算关）；`InferEndReason`（显式 EndReason 优先、耗尽推断、未耗尽默认 Manual）。

---

## 5. 管理端接口契约（可直接贴进实现卡）

> 通用约定：所有响应/错误信封沿用（成功 `{ErrorCode:"OK", …}`、失败 `ApiError{ErrorCode,ErrorMessage,Reason}` + §10.6 HTTP 状态）；所有写端点（POST/PUT/DELETE）由既有 `AdminAuthMiddleware` 强制 `X-Kds-Request: 1` + 会话 + 权限点；JSON 字段 PascalCase；时间 ISO 8601 带偏移、秒级截断。

### 5.1 `GET /api/Admin/SoldOuts` —— 沽清记录列表（B-16 主表格）

| 项 | 值 |
|---|---|
| 鉴权 | **`RequireAdminSession()`**（任一管理端角色 Owner/Manager/Viewer 可读；无权限点；与 `/api/Admin/VoiceTemplates` 同口径） |
| 查询参数 | 见下表（全部可选） |
| 实现 | Dapper 原文 SQL + `ISqlDialect` 归一（D14）：① 计数 `SELECT COUNT(1)`；② 分页 `ORDER BY BusinessDate DESC, Status ASC, Uid ASC LIMIT @Take OFFSET @Skip`（SQLite）/ `OFFSET … FETCH NEXT`（SQL Server）；③ 本页 `DishItemId` 去重后一次 `SELECT Uid, ItemCode FROM DishItem WHERE Uid IN @ids` 补 `ItemCode`（**禁 N+1**）。排序稳定键之外不依赖 `DateTimeOffset` 列。 |

| 参数 | 类型 | 缺省 | 校验 / 规则 |
|---|---|---|---|
| `businessDate` | string | 当前营业日（`BusinessDayStartHour` 口径） | `yyyy-MM-dd` 或 `all`；非法 → `400 VALIDATION_FAILED` `Reason=InvalidBusinessDate` |
| `status` | string | `all` | `Requested` / `Active` / `Rejected` / `Ended` / `all`；非法 → `Reason=InvalidStatus` |
| `soldOutType` | string | `all` | `UntilManual` / `UntilTime` / `LimitedQty` / `all`；非法 → `Reason=InvalidSoldOutType` |
| `dishItemId` | guid | — | 非法 guid → `400 Reason=InvalidDishItemId`；不存在的 guid → 200 空列表 |
| `keyword` | string | — | trim，≤64（超 → `Reason=KeywordTooLong`）；对 `DishNameSnapshot` / `ItemCode` 不区分大小写包含（SQL `LIKE`，`ISqlDialect` 处理大小写差异：SQLite `LIKE` 对 ASCII 不敏感、对中文按字面；不做 Unicode 折叠） |
| `page` | int | `1` | `<1` → `400 Reason=InvalidPage` |
| `pageSize` | int | `100` | `1..200`；`>200` **夹到 200**；`<1` → `400 Reason=InvalidPageSize` |

**200 响应**（复用既有 `AdminListResponse<T>` 外壳）：

```json
{
  "ErrorCode": "OK",
  "Total": 37,
  "Items": [
    {
      "Uid": "5a3b…", "DishItemId": "…", "DishTypeId": "…", "DishName": "清蒸鲈鱼", "ItemCode": "d_waterfish",
      "SoldOutType": "LimitedQty", "LimitQty": 5, "SoldQty": 5, "RemainingQty": 0,
      "ReasonCode": 10, "Remark": "午市备货 5 条",
      "StartAt": "2026-12-27T11:20:05+08:00", "EndAt": null, "EndReason": null,
      "Status": "Active", "RequestedBy": "COOK-01", "RequestedFrom": "Admin",
      "ApprovedBy": "manager", "ApprovedAt": "2026-12-27T11:20:05+08:00",
      "BusinessDate": "2026-12-27",
      "CreatedAt": "2026-12-27T11:20:05+08:00", "UpdatedAt": "2026-12-27T12:01:00+08:00",
      "IsEffective": true
    }
  ]
}
```

| `AdminSoldOutLogDto` 字段 | 类型 | 来源 / 规则 |
|---|---|---|
| `Uid` / `DishItemId` / `DishTypeId` | Guid / Guid / Guid? | 列直取 |
| `DishName` | string? | `DishNameSnapshot` |
| `ItemCode` | string? | ② 补查（品项被删/找不到 → `null`，**不报错**） |
| `SoldOutType` | string | 列直取 |
| `LimitQty` / `SoldQty` | decimal? / decimal | 列直取 |
| `RemainingQty` | decimal? | `SoldOutType=="LimitedQty" && LimitQty!=null` → `max(0, LimitQty−SoldQty)`；否则 `null` |
| `ReasonCode` | int | 列直取 |
| `Remark` | string? | 列直取 |
| `StartAt` / `EndAt` / `EndReason` | datetimeoffset / datetimeoffset? / string? | 列直取（`EndAt` 双态见 §3.2） |
| `Status` | string | 列直取 |
| `RequestedBy` / `RequestedFrom` | string? / string | 列直取 |
| `ApprovedBy` / `ApprovedAt` | string? / datetimeoffset? | 列直取 |
| `BusinessDate` | string `yyyy-MM-dd` | `DateOnly` 序列化 |
| `CreatedAt` / `UpdatedAt` | datetimeoffset | 列直取 |
| `IsEffective` | bool | `SoldOutRules.IsEffective(Status, SoldOutType, LimitQty, SoldQty)` |

### 5.2 `POST /api/Admin/SoldOuts`（已合并 → **补齐校验 + 能力位降级 + 冲突**，不改路径/权限）

| 项 | 值 |
|---|---|
| 鉴权 | `RequireAdminPermission(VoidSoldOutRecover)`（既有） |
| 请求 | `AdminSoldOutRequest`（既有，不变：`Items[]` / `PosOrderNo` / `ReasonCode` / `Remark` / `RequestedBy`） |

**新增校验（全部 `400 VALIDATION_FAILED`，按以下顺序短路；任一失败整单不写库）**：

| # | 规则 | `Reason` |
|---|---|---|
| V1 | `Items` 空 / 含 null | `ItemsRequired` / `ItemNull`（既有） |
| V2 | 既有：`SoldOutMode` 未知 / `PosOnly` 拒绝 | `UnknownSoldOutMode:{mode}` / `409 SOLD_OUT_POS_ONLY`（既有） |
| V3 | `ReasonCode ∉ {0,10,20,30,40,50,99}` | `UnknownSoldOutReasonCode:{n}`（既有） |
| V4 | `SoldOutType` 缺省 → `UntilManual`；非三值 | `UnknownSoldOutType:{v}`（既有） |
| V5 | `SoldOutType=UntilTime` 且 `EndAt` 缺省/null | **`EndAtRequired`** |
| V6 | `SoldOutType=UntilTime` 且 `EndAt ≤ now` | **`EndAtNotFuture`** |
| V7 | `SoldOutType≠UntilTime` 且 `EndAt` 非空 | **`EndAtNotAllowed`** |
| V8 | `SoldOutType=LimitedQty` 且 `LimitQty` 缺省/null | **`LimitQtyRequired`** |
| V9 | `LimitQty ≤ 0`（任意类型） | `LimitQtyNotPositive`（既有） |
| V10 | `SoldOutType≠LimitedQty` 且 `LimitQty` 非空 | **`LimitQtyNotAllowed`** |
| V11 | 目标解析失败（既有） | `TargetNotFound:…` / `Target:empty` |
| V12 | 某目标品项**已存在 `Status=Active` 记录**（`!IsDeleted && StoreId` 同店） | **`409 SOLD_OUT_ALREADY_ACTIVE`** `Reason=DishItemId:{uid}`（整单原子拒绝，不写任何行/不建任何 `SoldOutLog`） |
| V13 | 去重后无目标 | `ItemsRequired`（既有） |

**分流（`SoldOutMode` × 能力位 `SupportsSoldOut`）**：

| 门店 `SoldOutMode` | `SupportsSoldOut` | 结果 |
|---|---|---|
| `PosOnly` | 任意 | `409 SOLD_OUT_POS_ONLY`（既有，优先判） |
| `PosConfirm` | `true` | 每品项 1 行 `SoldOutLog(Status=Requested, RequestedFrom="Admin")` + 1 条 `Outbox(Item.SoldOutRequest, Mode=Request)`（既有） |
| `KdsDirect` | `true` | 每品项 1 行 `SoldOutLog(Status=Active, ApprovedBy=actor, ApprovedAt=now)` + `Outbox(Mode=Notify)` + 翻 `IsSoldOut`（按 D3；**`LimitedQty` 未耗尽不翻**） + reload 投影（既有 + D3 修正） |
| `PosConfirm` 或 `KdsDirect` | **`false`** | **本地生效**：每品项 1 行 `SoldOutLog(Status=Active, ApprovedBy=actor, ApprovedAt=now)`；**不入队任何 Outbox**；`IsSoldOut` 按 D3；`LocalOnly=true`；reload 投影 |
| 任意 | `true`（KdsDirect 建 Active） | **同品项既有 `Requested` 行一并收口** `Status=Ended, EndReason=Manual, EndAt=now`（C10） |

**响应 200**（新 `AdminSoldOutResponse`，替代原 `AdminOutboxResponse` 返回值；既有测试 `Parse<AdminOutboxResponse>` 按子集反序列化仍通过：字段名/类型不变）：

```json
{
  "ErrorCode": "OK",
  "EventType": "Item.SoldOutRequest",      // SupportsSoldOut=false → null
  "OutboxUid": "…",                        // SupportsSoldOut=false → null
  "IdempotencyKey": "Item.SoldOutRequest:…", // SupportsSoldOut=false → null
  "LocalOnly": false,
  "Items": [
    { "Uid": "log-guid", "DishItemId": "…", "ItemCode": "d_waterfish", "DishName": "清蒸鲈鱼",
      "Status": "Requested", "SoldOutType": "UntilManual", "LimitQty": null, "IsEffective": false }
  ]
}
```

| 字段 | 类型 | 规则 |
|---|---|---|
| `ErrorCode` | string | `"OK"` |
| `EventType` | string? | `Item.SoldOutRequest`；`LocalOnly` 时 `null` |
| `OutboxUid` | Guid? | 入队回执 `Uid`；`LocalOnly` 时 `null` |
| `IdempotencyKey` | string? | 回执幂等键（`PosReceipts.ItemSoldOutRequestIdempotencyKey`）；`LocalOnly` 时 `null` |
| `LocalOnly` | bool | `true` = POS 不支持沽清事件，本次仅本地生效 |
| `Items[]` | array | 本次写入的每个 `SoldOutLog`（顺序 = 请求 `Items[]` 展开顺序，同品项去重）：`Uid`/`DishItemId`/`ItemCode`(可空)/`DishName`/`Status`/`SoldOutType`/`LimitQty`/`IsEffective` |

> 报损 / 做不了 / 跨日清理三个既有端点仍返回 `AdminOutboxResponse`，**不动**。

### 5.3 `POST /api/Admin/SoldOuts/{uid:guid}/Approve` —— 审批通过

| 项 | 值 |
|---|---|
| 鉴权 | `RequireAdminPermission(VoidSoldOutRecover)` + CSRF（中间件） |
| 请求体 | **无**（不读 body；带 body 也忽略） |
| 操作人 | `AdminSessionContext.Account.UserName`（`HttpContext.Items[AdminSessionContext.ItemKey]`，同 `VoiceEndpoints.OperatorNameOf`）；空 → `"Admin"` |
| 语义 | `Requested → Active`；写 `ApprovedBy=操作人`、`ApprovedAt=now`、`UpdatedAt=now` |
| 副作用 | ① `IsSoldOut` 重算（按 §4.1 规则，`UntilManual/UntilTime` 直接翻 true；`LimitedQty` 耗尽才翻）② `OperationLog{ Action="ItemSoldOutApprove", OperatorName=操作人, TerminalId=null, DetailId=null, OrderId=null, Qty=null, AfterState="SoldOutLog:{uid:N}:Requested->Active", Result="Success", Remark=log.DishNameSnapshot, BusinessDate=log.BusinessDate, OccurredAt=now, CreatedAt=now, IsUndoable=false }` ③ 发生 `IsSoldOut` 变化 → `ReloadProjectionAsync(now)`（否则可省）④ **不入队 Outbox**（D6） |
| 200 | `AdminWriteResponse<AdminSoldOutLogDto>`（复用既有外壳）`{ "ErrorCode":"OK", "Item":{ …§5.1 DTO… } }`，`Item.Status="Active"` |
| 错误 | `404 SOLD_OUT_NOT_FOUND`（不存在 / `IsDeleted` / `StoreId` 不符，`Reason=Uid:{uid}`）· `409 SOLD_OUT_INVALID_TRANSITION`（`Reason=From:{status}:Action:Approve`）· `401 AUTH_REQUIRED` · `403 FORBIDDEN`（`MissingPermission:VOID_SOLD_OUT_RECOVER` / `MissingCsrfHeader`） |
| 幂等 | 已是 `Active` → `200` 原 DTO，**不写库/不记日志/不重载** |

**JSON 示例**

```
POST /api/Admin/SoldOuts/5a3b…/Approve
X-Kds-Request: 1
→ 200 {"ErrorCode":"OK","Item":{"Uid":"5a3b…","Status":"Active","ApprovedBy":"manager","ApprovedAt":"2026-12-27T11:25:00+08:00", …}}
→ 409 {"ErrorCode":"SOLD_OUT_INVALID_TRANSITION","ErrorMessage":"沽清记录状态不允许该操作","Reason":"From:Ended:Action:Approve"}
→ 404 {"ErrorCode":"SOLD_OUT_NOT_FOUND","ErrorMessage":"沽清记录不存在","Reason":"Uid:5a3b…"}
```

### 5.4 `POST /api/Admin/SoldOuts/{uid:guid}/Release` —— 恢复售卖（Active→Ended；兼「撤回申请」）

| 项 | 值 |
|---|---|
| 鉴权 / 操作人 / 请求体 | 同 §5.3 |
| 语义 | `Requested` 或 `Active` → `Ended`；写 `EndAt=now`（**覆盖** `UntilTime` 的计划时刻）、`EndReason="Manual"`、`UpdatedAt=now` |
| 副作用 | ① 重算 `IsSoldOut`（同品项无其它 `IsEffective` 的 Active 行 → `false`；有则保持 `true`）② `OperationLog{ Action="ItemSoldOutRelease", AfterState="SoldOutLog:{uid:N}:{from}->Ended", Remark=log.DishNameSnapshot, … }` ③ 必做 `ReloadProjectionAsync(now)`（清屏标）④ **不入队 Outbox**（D7） |
| 200 | `AdminWriteResponse<AdminSoldOutLogDto>`，`Item.Status="Ended"`、`Item.EndReason="Manual"`、`Item.EndAt=now` |
| 错误 | `404 SOLD_OUT_NOT_FOUND` · `409 SOLD_OUT_INVALID_TRANSITION`（`From:Rejected:Action:Release`）· `401` / `403` |
| 幂等 | 已 `Ended` → `200` 原 DTO，不写库/不记日志/不重载（**不再改 `EndAt`**） |

### 5.5 报损读/补归因（新增 2 条；C6 / D8 / D15）

#### 5.5.1 `GET /api/Admin/Voids` —— 报损候选 / 报损记录 / 待归因（三用一表）

| 项 | 值 |
|---|---|
| 鉴权 | `RequireAdminSession()` |
| 查询参数 | `businessDate`（默认当前营业日；`all` 允许；非法 → `InvalidBusinessDate`）· `keyword`（`DishName`/`PosOrderNo`/`TableNo` 包含，≤64）· `voidableOnly`（bool，默认 false）· `reasonPending`（bool，默认 false）· `page`/`pageSize`（同 §5.1） |
| 过滤语义 | `voidableOnly=true` → `CompletedQty − VoidQty > 0` **且** `WorkflowStage NOT IN ('Void','Cancelled','Closed')`（报损表单候选行）· `reasonPending=true` → `VoidQty > 0 AND VoidReasonCode IS NULL`（POS 报损待归因）· 两个都不给 → `VoidQty > 0`（报损记录）· 两个都给 → `400 Reason=MutuallyExclusiveFilters` |
| 排序 | `BusinessDate DESC, PosOrderNo ASC, LineNo ASC`（Dapper + `ISqlDialect`；不按 `DateTimeOffset` 列排序） |
| 200 | `AdminListResponse<AdminVoidLineDto>` |

| `AdminVoidLineDto` 字段 | 类型 | 来源 |
|---|---|---|
| `DetailId` / `OrderId` | Guid | `OrderDetail` |
| `PosOrderNo` | string | `OrderHeader.PosOrderNo`（JOIN） |
| `TableNo` | string? | `OrderDetail.TableNo` |
| `LineNo` | int | `OrderDetail.LineNo` |
| `DishItemId` | Guid? | `OrderDetail.DishItemId` |
| `DishName` | string | `OrderDetail.DishName` |
| `Qty` / `CompletedQty` / `CancelledQty` | decimal | `OrderDetail` |
| `VoidQty` | decimal | `OrderDetail.VoidQty` |
| `VoidableQty` | decimal | `max(0, CompletedQty − VoidQty)`（终态行为 0） |
| `VoidReasonCode` | int? | `OrderDetail.VoidReasonCode`（`null` = 待归因） |
| `VoidRemark` | string? | `OrderDetail.VoidRemark` |
| `VoidAt` / `VoidBy` | datetimeoffset? / string? | `OrderDetail` |
| `WorkflowStage` | string | `OrderDetail.WorkflowStage` |
| `BusinessDate` | string `yyyy-MM-dd` | `OrderDetail.BusinessDate` |

#### 5.5.2 `POST /api/Admin/voids/{detailId:guid}/Reason` —— 补填 / 纠正报损原因

| 项 | 值 |
|---|---|
| 鉴权 | `RequireAdminPermission(VoidSoldOutRecover)` + CSRF |
| 请求体 | `{ "VoidReasonCode": 20, "VoidRemark": "客人说太咸" }` |
| 校验 | `VoidReasonCode` 缺省 → `400 Reason=VoidReasonCodeRequired`；不在 `VoidReasonCode` 枚举 → `400 Reason=UnknownVoidReasonCode:{n}`；`99` 且 `VoidRemark` 空 → `400 Reason=VoidRemarkRequired`；`VoidRemark` >200 → `400 Reason=VoidRemarkTooLong` |
| 状态校验 | 明细不存在/软删 → `404 DETAIL_NOT_FOUND`；`VoidQty <= 0` → **`409 VOID_NOT_FOUND`** `Reason=DetailId:{id}`（该行没有报损可归因） |
| 写入 | `OrderDetail.VoidReasonCode = 值`；`VoidRemark` 非空才写（`null`/空串 = 不改）；`UpdatedAt=now`；**不动 `VoidBy`/`VoidAt`/`VoidQty`**；`Version += 1` |
| 审计 | `OperationLog{ Action="ItemVoidReason", OperatorName=会话账号, DetailId, OrderId, AfterState="VoidReason:{detailId:N}:{old}->{new}", Remark=VoidRemark(可空), Result="Success", BusinessDate=detail.BusinessDate }` |
| 幂等 | 新 code+remark 与现值相同 → `200` 不写库/不记日志 |
| 回执 | **不入队 Outbox**（§10.9 #6：原因由 KDS 填，POS 不收） |
| 200 | `AdminWriteResponse<AdminVoidLineDto>` |

#### 5.5.3 `POST /api/Admin/voids`（已合并 → 增量校验，不改路径/权限/请求体）

| # | 增量规则 | 结果 |
|---|---|---|
| 1 | `VoidReasonCode` 缺省 → **`0 Unspecified`**（C5；原 `99`） | 写入 `detail.VoidReasonCode = 0` |
| 2 | 最终 `VoidReasonCode == 99` 且 `VoidRemark` 空 | `400 VALIDATION_FAILED` `Reason=VoidRemarkRequired` |
| 3 | `WorkflowStage == Void`（整行已报损） | `409 DETAIL_VOIDED` `Reason=LineNo:{n}`（原会落到 `VOID_EXCEEDS_COMPLETED`，显式化） |
| 4 | 其余（`VOID_EXCEEDS_COMPLETED`、`DETAIL_CLOSED`、`DETAIL_CANCELLED`、`VoidQtyNotPositive`、`UnknownVoidReasonCode`、`VoidedByTooLong`、`VoidRemarkTooLong`） | 全部保持既有 |

### 5.6 错误码增量（`Kds.Core/Domain/Enums/ErrorCode.cs` + `ErrorCodeText.Describe` + `ErrorCodeHttpStatus.Map`）

| 线上码 | 枚举名 | HTTP | 说明 | 典型 `Reason` |
|---|---|---:|---|---|
| `SOLD_OUT_NOT_FOUND` | `SoldOutNotFound` | **404** | 沽清记录不存在（或已删除/他店） | `Uid:{guid}` |
| `SOLD_OUT_INVALID_TRANSITION` | `SoldOutInvalidTransition` | 409 | 当前状态不允许该迁移 | `From:{status}:Action:{Approve\|Release}` |
| `POS_CAPABILITY_UNSUPPORTED` | `PosCapabilityUnsupported` | 409 | POS 未声明该能力（能力位=false） | `SupportsUnableToCook` / `SupportsSoldOut` |
| `DETAIL_VOIDED` | `DetailVoided` | 409 | 该明细已整行报损 | `LineNo:{n}` |
| `VOID_NOT_FOUND` | `VoidNotFound` | 409 | 该明细没有报损可归因（`VoidQty=0`） | `DetailId:{guid}` |

> ⚠️ `ErrorCodeHttpStatus.Map` 的 `_ => 409` 兜底分支：**`SOLD_OUT_NOT_FOUND` 必须显式写进 404 行**（否则会返回 409）。`SOLD_OUT_POS_ONLY` 维持既有写法（`new ApiError("SOLD_OUT_POS_ONLY", …)`，走 `_ => 409`），不入枚举。

### 5.7 端点鉴权矩阵（新增/变更）

| 端点 | 方法 | 会话 | 权限点 | CSRF |
|---|---|:-:|---|---|
| `/api/Admin/SoldOuts`（查） | GET | `RequireAdminSession` | — | 不要求（GET） |
| `/api/Admin/SoldOuts`（发起，既有） | POST | 会话 | `VOID_SOLD_OUT_RECOVER` | 必须 |
| `/api/Admin/SoldOuts/{uid}/Approve` | POST | 会话 | `VOID_SOLD_OUT_RECOVER` | 必须 |
| `/api/Admin/SoldOuts/{uid}/Release` | POST | 会话 | `VOID_SOLD_OUT_RECOVER` | 必须 |
| `/api/Admin/Voids` | GET | `RequireAdminSession` | — | 不要求 |
| `/api/Admin/StoreConfig`（只读版，新增；PRD §10.5 已列） | GET | `RequireAdminSession` | — | 不要求 |
| `/api/Admin/voids/{detailId}/Reason` | POST | 会话 | `VOID_SOLD_OUT_RECOVER` | 必须 |
| `/api/Admin/voids` · `/soldouts` · `/unable-to-cook` · `/crossday/close`（既有） | POST | 会话 | `VOID_SOLD_OUT_RECOVER` | 必须 |
| `/api/Terminal/{terminalId}/UnableToCook`（新） | POST | — | `X-Kds-DeviceKey`（D11） | — |
| `/api/Terminal/{terminalId}/SoldOut`（新，Q6 可裁） | POST | — | `X-Kds-DeviceKey` | — |
| `/api/Terminal/{terminalId}/SoldOutCandidates`（新，Q6 可裁） | GET | — | 终端存在/启用 | — |
| `/api/Terminal/{terminalId}/Action` · `/ReportAction`（既有两个路径，加 `Action=ItemUnableToCook`） | POST | — | 终端存在/启用/`EnableOperate` | — |

> 守卫测试（沿用 `AdminAccessGateTests` 模式）：新增 3 个 `/api/Admin/*` 非 GET 端点（Approve / Release / void Reason）必须带 `AdminEndpointPolicy` 元数据（`gate` 计数同步 +3）；新增 3 个 GET（SoldOuts / Voids / StoreConfig）带 `RequireAdminSession`。

---

## 6. 入站回传对账口径（§2.18.3 / §2.17.4）

> 基线 = 已合并 `PosEventService.ProcessSoldOutAsync` / `ProcessVoidAsync`（严格 schema 校验 + `EventId` 幂等 + `EventLog`/`OperationLog` 已接）。本节只写**对已合并实现的增量规则**（实现卡按此改，不重写）。

### 6.1 `Item.Void`（POS 发起报损）

| 情况 | 行为（不变 / 增量） |
|---|---|
| `VoidReasonCode` 出现且合法（`0/10/20/30/40/50/60/70/99`） | 采用并写 `OrderDetail.VoidReasonCode`（不变；多次部分报损**以最近一次带原因的为准**） |
| `VoidReasonCode` 出现但未知 | 归 `99` + `EventLog.ErrorCode="UNKNOWN_VOID_REASON"`（既有告警码）+ 不拒收（不变） |
| `VoidReasonCode` 缺省 | **保持 `OrderDetail.VoidReasonCode` 原值（`null` = 待归因）**，不写 0/99；补归因走 §5.5.2（不变） |
| `VoidRemark` 出现 | 覆盖 `OrderDetail.VoidRemark`（不变） |
| `VoidQty` 累计 / 上限 `≤ CompletedQty − VoidQty` / 超 → `409 VOID_EXCEEDS_COMPLETED` | 不变 |
| 整行报损（`Qty − CancelledQty − VoidQty = 0`） | `WorkflowStage=Void`、`StageStatus=Completed`、`NotifyState=60`、行从作业屏移除（不变） |
| 终态行（`Closed`/`Cancelled`） | `DETAIL_CLOSED` / `DETAIL_CANCELLED`（不变）；`Void` 行再次报损 → qty 守卫自然拦（`VoidExceedsCompleted`）（不变） |
| 同 `EventId` 重投 | 原样返回（不变） |

### 6.2 `Item.SoldOut` 状态回传矩阵（`Status = Active / Rejected / Ended`）

> 匹配顺序（不变）：`Requested` 最早一条（`OrderBy Uid`）→ 否则 `Active` 最早一条 → 否则新建。`DishItem.IsSoldOut` 重算改为 **`SoldOutRules.ShouldFlipIsSoldOut(open)`**（D3，增量）。

**A. `Status = Active`（POS 生效 / 批复申请）**

| 既有未结束记录 | 结果 | 写入字段 | 增量点 |
|---|---|---|---|
| 有 `Requested`（最早） | 复用该行 → `Active`（不新增行） | `Status=Active`、`SoldOutType`、`LimitQty`(给了才写)、`SoldQty`(给了才写)、`StartAt`(给了才写)、`EndAt`(给了才写)、`EndReason`(给了才写)、`ReasonCode`(载荷有才写)、`Remark`(有才写)、`RequestedFrom`(载荷显式才写)、`ApprovedBy`(载荷给了才写)、`ApprovedAt=now`、`UpdatedAt=now` | **`ApprovedAt/ApprovedBy` 只在本次迁移写**；`RequestedFrom` 保留原值（`Kds`/`Admin`） |
| 仅 `Active`（无 `Requested`） | 复用最早 `Active` 行**刷新** | 只写 `SoldOutType`/`LimitQty`/`SoldQty`/`StartAt`/`EndAt`/`EndReason`/`ReasonCode`/`Remark`/`UpdatedAt` | **不覆盖 `ApprovedBy`/`ApprovedAt`**（原实现每次都写 `ApprovedAt=now`，会抹掉首次确认时间） |
| 无未结束记录（含已 `Ended`/`Rejected`） | **迟到判定**：若同品项同店同日存在 `Ended` 记录且 `ended.EndAt > (item.StartAt ?? 信封 Timestamp)` → **忽略**（不建行、不翻 `IsSoldOut`）+ `EventLog.ErrorCode="STALE_SOLDOUT_ACTIVE"` + Warning 日志；否则**新建** `Active` 行：`RequestedFrom = 载荷 RequestedFrom ?? "Pos"`、`RequestedBy=null`、`ApprovedBy=载荷 ApprovedBy`、`ApprovedAt=now`、`StartAt=item.StartAt ?? now`、`SoldQty=item.SoldQty ?? 0`、`RequestedFrom='Pos'`（POS 主动） | 迟到规则是新增；`STALE_SOLDOUT_ACTIVE` 加入 `EventLog.ErrorCode` 告警码（与既有 `UNKNOWN_SOLDOUT_REASON` 同列，不入 `ErrorCode` 枚举 HTTP 表） |
| 多品项批量 | 任一项校验失败整单拒收（不变）；成功时逐项独立落库（不变） | — | — |

**B. `Status = Rejected`（POS 否决）**

| 既有未结束记录 | 结果 | 写 | 增量点 |
|---|---|---|---|
| 有 `Requested`（最早） | 复用 → `Rejected` | `Status=Rejected`、`EndAt=item.EndAt ?? now`、`EndReason`(有才写)、`ReasonCode`/`Remark`(有才写)、`RequestedFrom`(显式才写)、`UpdatedAt=now` | 不变 |
| 无 `Requested`、有 `Active` | **不动 `Active` 行**（否决只对申请有效），落在下一行「无 Requested」规则 | — | **修正**：原实现 `open.FirstOrDefault(Requested) ?? open.FirstOrDefault()` 会把 `Active` 行打成 `Rejected` |
| 无 `Requested`：同日已有 `Rejected` 记录 | 忽略（幂等）+ `EventLog.ErrorCode="DUPLICATE_SOLDOUT_REJECTED"` | — | 新增 |
| 无 `Requested`：同日有 `Ended` 且 `ended.EndAt >= 信封 Timestamp` | 忽略 + `EventLog.ErrorCode="STALE_SOLDOUT_REJECTED"` | — | 新增（原实现会新建一条 `Rejected` 留痕） |
| 无 `Requested`：其它 | **新建 `Rejected` 留痕行**（`EndAt=item.EndAt ?? now`、`ApprovedBy=null`、`ApprovedAt=null`、`RequestedFrom=载荷 ?? "Pos"`） | — | 保持既有（有测试钉死） |

**C. `Status = Ended`（POS 恢复 / 到点 / 限量售完）**

| 既有未结束记录 | 结果 | 写 | 增量点 |
|---|---|---|---|
| `Requested`/`Active` 且 `StartAt ≤ cutoff` | 逐行收口 → `Ended` | `Status=Ended`、`EndAt=cutoff`、`EndReason=item.EndReason ?? SoldOutRules.InferEndReason(...)`、`ReasonCode`/`Remark`(有才写)、`UpdatedAt=now` | `cutoff = item.EndAt ?? 信封 Timestamp`；**只收口 `StartAt ≤ cutoff`**（原实现无脑全关） |
| `Requested`/`Active` 且 `StartAt > cutoff`（新沽清） | **不收口**（迟到回传不误关新记录） | — | 新增 |
| 无符合条件的未结束记录 | 幂等空操作（仍重算 `IsSoldOut`） | — | 不变 |
| `EndReason` 缺省 | 推断：`LimitedQty` 且 `SoldQty ≥ LimitQty` → `LimitReached`；否则 `Manual` | — | 新增（原实现恒 `Manual`） |

**三条不变量（任何 `Item.SoldOut` 处理完毕后成立，进单测）**

1. `DishItem.IsSoldOut == SoldOutRules.ShouldFlipIsSoldOut(该品项所有未删除的未结束 SoldOutLog)`；
2. `Status=Requested` 的记录**不**使 `IsSoldOut=true`；`Status=Active && SoldOutType=LimitedQty && SoldQty<LimitQty` 也**不**使 `IsSoldOut=true`；
3. 同一 `EventId` 重投 → 响应字节级一致（既有 replay），不新增/不修改任何行。

### 6.3 迟到回传时序用例（示意）

| 时间 | KDS 本地 | POS 回传 | 结果 |
|---|---|---|---|
| t0 | 管理端发起（PosConfirm）→ `Requested`(S1) | — | — |
| t1 | 管理端 `Release` → S1=`Ended/Manual`，`EndAt=t1` | — | `IsSoldOut=false` |
| t2 > t1 | — | `Active`（`StartAt=t0`，对 S1 的迟到批复） | `ended.EndAt(t1) > StartAt(t0)` → **忽略** + `STALE_SOLDOUT_ACTIVE`；`IsSoldOut=false` |
| t3 | 管理端再发起 → S2 `Requested`(t3) | — | — |
| t4 | — | `Ended`（`EndAt=t2`，对应上一轮） | `cutoff=t2 < S2.StartAt(t3)` → **S2 不受影响**，仍 `Requested` |
| t5 | — | `Rejected`（`EndAt` 缺省，信封 Timestamp=t5） | 有 `Requested`(S2) → S2=`Rejected` ✅ |

> 边界：`item.StartAt` 与 `item.EndAt` 都缺省的 `Active` 迟到报文 → 用信封 `Timestamp` 做 `StartAt` 比对（`ended.EndAt > Timestamp` 才忽略）。
> 信封 `Timestamp` 是 **POS 时钟**（`sourceTimestamp`），与 Master 时钟可能有偏差（既有 `POS_CLOCK_SKEW` 告警码）；规则只用**同一来源的时间做相对比较**（POS 时间 vs POS 时间 / 同列 `EndAt` 本地时间 vs POS `StartAt`），不跨钟比。

---

## 7. 报损原因枚举落地（§2.17.1 / §10.9 #6）

### 7.1 `VoidReasonCode` 枚举表（已落地 `Kds.Core/Domain/Enums/NotifyEnums.cs`，只增不改）

| 序号 | 枚举 | 语言包 key | zh-CN | en-US | zh-TW | 需备注 | 典型场景 |
|---:|---|---|---|---|---|:-:|---|
| 0 | `Unspecified` | `void.reason.unspecified` | 未指定 | Unspecified | 未指定 | 否 | 操作人没选（报表标「未归类」） |
| 10 | `WrongDish` | `void.reason.wrongDish` | 做错菜 | Wrong dish | 做錯菜 | 否 | 做成别的菜 / 口味做反 |
| 20 | `CustomerReject` | `void.reason.customerReject` | 客人不满意 | Guest complaint | 客人不滿意 | 否 | 上桌后客人退 |
| 30 | `TooLate` | `void.reason.tooLate` | 超时太久 | Too late | 超時太久 | 否 | 上来太晚客人不要 |
| 40 | `Dropped` | `void.reason.dropped` | 打翻掉落 | Dropped | 打翻掉落 | 否 | 传菜翻洒 |
| 50 | `QualityIssue` | `void.reason.qualityIssue` | 质量问题 | Quality issue | 品質問題 | 否 | 变质 / 异物 / 不新鲜 |
| 60 | `GuestLeft` | `void.reason.guestLeft` | 客人已离开 | Guest left | 客人已離開 | 否 | 未结账走人 / 整桌取消 |
| 70 | `OperatorError` | `void.reason.operatorError` | 操作失误 | Operator error | 操作失誤 | 否 | 误点出餐 / 误划单 |
| 99 | `Other` | `void.reason.other` | 其他 | Other | 其他 | **是**（`VoidRemark` 必填，管理端发起时） | 兜底 |

> 语言包 `void.reason.*` 9 个 key **已存在**（`docs/Design/lang/{zh-CN,en-US,zh-TW}.json`），本卡**不新增**（§11 表里只列需要新增的）。
> **只传序号**：DB/报文/日志一律整数；展示靠语言包；未知序号入站 → 归 99 + Warning（不拒收）。

### 7.2 管理端报损表单（UI 契约，字段级）

| 控件 | 字段 | 规则 |
|---|---|---|
| 行选择 | `DetailId`（来自 `GET /api/Admin/Voids?voidableOnly=true`） | 只列 `VoidableQty > 0` 的行；选中后展示 `DishName` / `TableNo` / `LineNo` / `CompletedQty` / `VoidQty` / `VoidableQty` |
| 报损份数 | `VoidQty`（decimal，默认 1，步进 `QtyStepSnapshot`? → 用 `0.001` 精度 + 上限 `VoidableQty`） | `>0` 且 `≤ VoidableQty`；前端超限禁用提交并提示 `adm.void.exceeds`；服务端 `409 VOID_EXCEEDS_COMPLETED` 兜底 |
| 报损原因 | `VoidReasonCode`（下拉 9 项，文案 `void.reason.*`；默认 `0 未指定`） | 选 `99` → 备注变必填（`adm.void.remarkRequired`，前端禁用提交；服务端 400 `VoidRemarkRequired`） |
| 备注 | `VoidRemark`（textarea，≤200，显示字数） | 选 99 必填；其它可选 |
| 操作人 | `VoidedBy`（默认 = 登录账号 `AdminSessionContext.Account.UserName`，可改） | ≤64 |
| 提交 | `POST /api/Admin/voids` | 成功后 `adm.void.done`；不做「报损并退菜」合成动作（§2.18.9 红线：两事件不合成） |

### 7.3 出站 `Item.Void` 报文映射（`PosReceipts.ItemVoid`，已合并）

| payload 字段 | 来源 | 规则 |
|---|---|---|
| `PosOrderNo` / `LineNo` / `DetailId` | 明细 | 既有 |
| `VoidQty` | 本次报损份数 | `> 0`（`PositiveQty`） |
| `VoidReasonCode` | `VoidReasonCode` 枚举整数 | 管理端：`请求值 ?? 0`；`0/10/…/99` 之一（§5.5.3 规则 1、2） |
| `VoidRemark` | `VoidRemark`（trim 后非空才写） | ≤200；`null` 不写字段（出站 schema 可选） |
| `VoidedBy` | `VoidedBy`（可空） | ≤64；`null` 不写 |
| `VoidedAt` | `now`（`TruncateToSeconds`） | schema 字段名是 `VoidedAt`（不是 `OccurredAt`） |

---

## 8. 限量沽清与定时恢复

### 8.1 语义（D3 / D4）

- `LimitQty` = 配额上限（`>0`）；`SoldQty` = 自 `StartAt` 起的已下单份数（只增不减）；`RemainingQty = max(0, LimitQty − SoldQty)`；
- **耗尽** = `LimitQty != null && SoldQty >= LimitQty` → 该记录 `IsEffective` 变 `true`（`IsSoldOut=true`）；
- 耗尽后记录**保持 `Active`**（`IsSoldOut` 靠 `IsEffective` 维持 true），直到人工 `Release` / POS `Ended` / 跨营业日 → `Ended`；
- 入站 `Active` 带 `SoldQty` → 覆盖本地值（POS 权威）；不带 → 保留本地累计。

### 8.2 下单扣减挂点（`PosEventService`）

| 挂点 | 行为 |
|---|---|
| `ProcessCreateAsync`（`Order.Create`）新建明细后 | 按 `DishItemId` 汇总本次 **`Qty`**（含赠菜 `GiftQty`，因为下单即占库存；`CancelledQty/VoidQty` 不回补） |
| `ProcessUpdateAsync`（`Order.Update` 加菜新增明细） | 同上（只算**新增**明细） |
| （其它改量事件 `Item.Remove`/`Order.Cancel`/`Item.Void`） | **不扣不回补**（保守不放货） |

**算法（铁律 7：循环内 0 SQL）**：
1. 汇总 `qtyByDish: Dictionary<Guid, decimal>`；
2. **一次**查询：`SoldOutLog WHERE StoreId=@s AND !IsDeleted AND Status='Active' AND SoldOutType='LimitedQty' AND DishItemId IN @ids ORDER BY Uid`；
3. 内存累加 `log.SoldQty += qty`；记录「本次跨线」品项（`before < LimitQty && after >= LimitQty`）；
4. 跨线品项：加载/更新 `DishItem.IsSoldOut=true`（`UpdatedBy="PosEvent:LimitReached"`，`UpdatedAt=now`）；
5. 若 `SupportsSoldOut=true` 且 `SoldOutMode != "PosOnly"` → 入队 1 条 `Item.SoldOutRequest(Mode=Notify, Items=[每跨线品项 {Target:{DishItemId, ItemCode}, SoldOutType="LimitedQty", LimitQty}], ReasonCode=log.ReasonCode, Remark=null, RequestedBy=null, operationUid=新 Guid, now)`（**同事务**随订单写入提交；`Outbox` 唯一索引兜底）；
6. `ReloadProjectionAsync(now)`（跨线品项才需要）。
7. 失败隔离：本步骤任何异常只记 `Warning`，**不影响订单落库**（outbox/投影失败不回滚订单）。

> 幂等：`Order.Create` 同 `EventId` 重投被既有 `BeginEventAsync` replay 拦截（不会二次累加）；`Order.Update` 同 EventId 同理。

### 8.3 定时恢复 / 跨营业日失效（`SoldOutExpiryHostedService`，D5）

| 步骤 | 规则 |
|---|---|
| 周期 | `Task.Delay(TimeSpan.FromSeconds(60), ct)`（可配 `Kds:SoldOut:ExpiryScanSeconds`，默认 60，测试用 `EmitOnceAsync(now)` 直调） |
| 取数 | ① `Status='Active' AND SoldOutType='UntilTime' AND EndAt IS NOT NULL`（走 `IX_SoldOutLog_Status_End`）；② `Status IN ('Requested','Active') AND BusinessDate < @currentBusinessDate`（走 `IX_SoldOutLog_Biz`）；**时间比较在内存做**（SQLite `datetimeoffset` 是 TEXT） |
| 到点恢复 | `EndAt <= now` → 条件更新 `WHERE Uid=@u AND Status='Active'`：`Status=Ended, EndReason=AutoTime`（`EndAt` **保持计划时刻**，不再改写）；`EndAt > now` 跳过 |
| 跨日失效 | 规则②命中（`BusinessDate < 当前营业日`，任意未结束态）→ `Status=Ended, EndReason=CrossDay, EndAt=now, EndReason`；**`Requested` 也收口**（昨天的申请不该管今天） |
| 收尾 | 受影响 `DishItemId` 去重 → 一次取这些品项其余未结束记录 → 重算 `IsSoldOut`（`ShouldFlipIsSoldOut`）→ 有变化则 `ReloadProjectionAsync(now)`；写 1 行 `OperationLog(Action="ItemSoldOutExpire", AfterState="Auto:{n};CrossDay:{m}")`（仅当有行被收口） |
| 并发 | 与人工 `Release`/入站 `Ended` 竞态由条件更新化解（影响 0 行即跳过，不重试）；不抛异常（整拍 `try/catch` 记 Warning） |

---

## 9. 屏端契约

### 9.1 屏端「做不了」按钮（§2.18 + §10.9 #4）

**入口与显隐（全部满足才渲染，D10）**

| # | 条件 | 不满足 |
|:-:|---|---|
| 1 | `Config.SupportsUnableToCook == true` | **不渲染**（`SupportsUnableToCook=false` → 隐藏；`adm.soldOut`/`scr.unableToCook.unsupported` 仅在管理端配置页提示） |
| 2 | `Config.EnableOperate == true` | 不渲染（只读屏） |
| 3 | 行 `WorkflowStage ∈ {Prep, Cook}` 且 `RemainingQty > 0` | 不渲染（`Expo/Done` 已出品 → 只能报损；`Void/Cancelled/Closed` 行本就不在作业屏） |
| 4 | 本行本地冷却（提交成功后 60s）未生效 | `disabled` + 文案 `scr.unableToCook.cooldown`（`{s}` 剩余秒） |

**位置**：每条明细行尾按钮组（与行内【划菜】同排），按钮文案 `scr.unableToCook.button`（「做不了」）。**卡级无入口**（不做卡级）。

**交互**：点【做不了】→ 行内抽屉/模态：菜品名 + 桌号 + 份数 · 原因文本框（必填 ≤200，`scr.unableToCook.reasonPlaceholder`）· 【提交给 POS】(`scr.unableToCook.submit`)。
成功（200 ok）→ toast `scr.unableToCook.done`，行进入 60s 冷却；
`409 POS_CAPABILITY_UNSUPPORTED` → 隐藏按钮 + 红 toast `scr.unableToCook.unsupported`；
`403 TERMINAL_NOT_ALLOWED`(EnableOperateDisabled) → 隐藏按钮；
`404 DETAIL_NOT_FOUND` / `409 DETAIL_CLOSED|DETAIL_CANCELLED|DETAIL_VOIDED` → toast 提示并触发一次 `ActiveItems` 重拉（行已变）；
网络失败 → 红 toast `scr.unableToCook.failed`，允许立即重试。

**端点：`POST /api/Terminal/{terminalId:guid}/UnableToCook`（新增）**

| 项 | 值 |
|---|---|
| 鉴权 | D11：`X-Kds-DeviceKey`（`DeviceKey` 未配置放行；配置了必须 `Ordinal` 等值）；`terminalId` 不存在 → `401 UNAUTHORIZED` `Reason=TerminalNotFound`；`IsEnabled=false` → `403 TERMINAL_DISABLED`；`EnableOperate=false` → `403 TERMINAL_NOT_ALLOWED` `Reason=EnableOperateDisabled` |
| 请求 | 见下表（PascalCase） |
| 语义 | 与 `POST /api/Admin/unable-to-cook` 同一核心：**不改任何数量**（红线 §4.7.2），只写 `OperationLog(Action="ItemUnableToCook", TerminalId=terminalId)` + 入队 `Item.UnableToCook`（同事务） |
| 能力位 | `SupportsUnableToCook=false` → **`409 POS_CAPABILITY_UNSUPPORTED`** `Reason=SupportsUnableToCook`（防御性；屏端已隐藏按钮） |
| 200 | `{ "ErrorCode":"OK", "EventType":"Item.UnableToCook", "OutboxUid":"…", "IdempotencyKey":"Item.UnableToCook:{detailId}:{operationUid}", "DetailId":"…" }`（= 既有 `AdminOutboxResponse` 形状，复用类型） |
| 错误 | `400 VALIDATION_FAILED`（`Reason=ReasonRequired` / `ReasonTooLong` / `RequestedByTooLong` / `DetailIdOrPosOrderNoLineNoRequired`）· `401 UNAUTHORIZED` · `403 TERMINAL_DISABLED` / `TERMINAL_NOT_ALLOWED` · `404 ORDER_NOT_FOUND` / `DETAIL_NOT_FOUND` · `409 DETAIL_CLOSED` / `DETAIL_CANCELLED` / **`DETAIL_VOIDED`** / `POS_CAPABILITY_UNSUPPORTED` |

| 请求字段 | 类型 | 必填 | 规则 |
|---|---|:-:|---|
| `DetailId` | Guid? | 二选一之首选 | 非空优先；找不到 → `404 DETAIL_NOT_FOUND` |
| `PosOrderNo` + `LineNo` | string? + int? | 无 `DetailId` 时必填 | 定位 `OrderHeader(OrderStatus ≠ Archived)` + `OrderDetail`（同既有 `FindDetailAsync`） |
| `Reason` | string | **是** | trim 后非空与 ≤200（`ReasonMaxLength`） |
| `RequestedBy` | string? | 否 | ≤64；缺省 = 请求体无 → 屏账号名/`TerminalCode`（端点侧补：`RequestedBy ?? terminal.TerminalCode`? 采用 `RequestedBy` 原值透传，缺省 = `OperatorName` 若有。**定稿**：缺省 = `TerminalCode`（屏级操作时无登录态）） |
| `ClientEventId` | Guid? | 否 | 仅透传入 `OperationLog.ClientEventId`（不参与幂等；幂等键带 `operationUid`） |
| `OccurredAt` | datetimeoffset? | 否 | 仅日志；不参与业务判定（服务端用 Master `now`） |

**离线补发别名（D12）**：`POST /api/Terminal/{terminalId}/Action` 与 `/ReportAction` 在既有 `CallTable` 分发器上追加 `Action="ItemUnableToCook"`：
```json
{ "Action": "ItemUnableToCook", "DetailId": "…", "PosOrderNo": null, "LineNo": null,
  "Reason": "鲈鱼已售完", "RequestedBy": "张师傅", "ClientEventId": "…", "OccurredAt": "…" }
```
→ 调同一服务方法，响应同上；`TerminalActionRequest` 追加可空属性 `DetailId` / `PosOrderNo` / `LineNo` / `Reason` / `RequestedBy`（既有 5 个属性不变，兼容既有 `CallTable`）。其它 `Action` 仍 `400 UnsupportedAction:{x}`。

**服务实现落点（不重复实现）**：把 `AdminOutboxService.UnableToCookAsync` 的业务体抽为私有 `UnableToCookCoreAsync(header, detail, reason, requestedBy, terminalId, operationUid, writtenAt, storeId, ct)`；`Admin` 版传 `terminalId=null`、`requestedBy=request.RequestedBy ?? "Admin"`；`Terminal` 版传 `terminalId`、`requestedBy=request.RequestedBy`（null 时用 `TerminalCode`）。*不得*为屏端复制一份逻辑。

### 9.2 屏端沽清（§2.18.3；**Q6 可裁**）

| 项 | 值 |
|---|---|
| 入口 | 屏侧栏【沽清】（既有原型 `app.html` 侧栏按钮）→ 选择器（多选品项，来自 `SoldOutCandidates`）→ 原因（`adm.soldOut.reason.*` 7 项）+ 时效（`UntilManual`/`UntilTime`/`LimitedQty` + `LimitQty`/`EndAt`）→ 提交 |
| 显隐 | `Config.EnableOperate==true` 且 `Config.SoldOutMode != "PosOnly"`；`SoldOutMode=="PosOnly"` → 按钮隐藏（`adm.soldOut.mode.posOnly` 文案在管理端设置页） |
| 请求 | `POST /api/Terminal/{terminalId:guid}/SoldOut`：body = `AdminSoldOutRequest` 同形（`Items[]`/`ReasonCode`/`Remark`/`RequestedBy`，`PosOrderNo` 恒省略）；`RequestedBy` 缺省 = 屏账号/`TerminalCode` |
| 语义 | **复用** `AdminOutboxService.SoldOutAsync` 核心（同 §5.2 全量校验与分流），仅 `RequestedFrom="Kds"`；`PosOnly` → `409 SOLD_OUT_POS_ONLY`（防御）；`SupportsSoldOut=false` → 本地生效（`LocalOnly=true`，无回执） |
| 200 | `AdminSoldOutResponse`（§5.2）；屏端按 `Items[].Status` 反馈：`Requested` → toast `scr.soldOut.done`；`Active` → toast `scr.soldOut.localDone`（`LocalOnly=true`）/`scr.soldOut.done` |
| 错误 | 同 §5.2（`SOLD_OUT_ALREADY_ACTIVE` → `adm.soldOut.alreadyActive`）；终端鉴权错误同 §9.1 |
| 候选读 | `GET /api/Terminal/{terminalId:guid}/SoldOutCandidates`（`RequireAdminSession` 不适用；终端存在/启用即读，**快照 0 查库**）：`{ "ErrorCode":"OK", "Items":[ { "DishItemId":"…","ItemCode":"…","Name":"…","DishTypeId":"…","IsSoldOut":false,"SoldOutPending":false,"LimitedRemaining":null } ] }`，集合 = 快照 `Dishes` 中 `IsEnabled && !IsSoldOut` 且命中本屏档口反选（`StationRule`，与作业屏同一口径）；`LimitedRemaining` = 该品项 Active 限量记录的 `max(0, LimitQty−SoldQty)`（无则 null） |
| 屏上标记 | `DishItem.IsSoldOut` → 行/卡标黄「已沽清」（`status.badge.soldOut`）；有 `Requested` 记录 → 「沽清申请中」（`scr.soldOut.pending`，§9.4）；限量未耗尽 → 「剩 N 份」（`scr.soldOut.remain`，`SoldOutCandidates[].LimitedRemaining` 或 §9.4 快照） |

### 9.3 `GET /api/Terminal/{terminalId}/Config` 追加字段（屏端按钮显隐数据源）

既有响应 `TerminalConfigResponse(ErrorCode, TerminalId, ConfigVersion, IsEnabled, EnableScreenWindowControls, CardRows)` **追加 4 个位置参数（带默认值，不破坏既有测试构造）**：

| 字段 | 类型 | 来源 | 说明 |
|---|---|---|---|
| `EnableOperate` | bool | `TerminalState.EnableOperate`（已有字段） | 屏是否有操作权限（显隐【做不了】/【沽清】） |
| `SoldOutMode` | string | `StoreState.SoldOutMode`（**快照新增 1 字段**，`SnapshotLoader` 从已读 `StoreConfig.SoldOutMode` 填，0 额外查询；`StoreState.Empty` 默认 `"PosConfirm"`） | `PosConfirm`/`KdsDirect`/`PosOnly` |
| `SupportsUnableToCook` | bool | `PosCapabilities.SupportsUnableToCook`（options，D9；默认 true） | 隐藏【做不了】 |
| `SupportsSoldOut` | bool | `PosCapabilities.SupportsSoldOut`（默认 true） | 本地生效提示 / 生效方式 |

> `PosCapabilities`（`src/Kds.Api/Outbox/PosCapabilities.cs` 或 `src/Kds.Api/Configuration/`）：
> ```csharp
> public sealed class PosCapabilities
> {
>     public bool SupportsUnableToCook { get; set; } = true;   // D9：V1 默认全开（C7/Q3）
>     public bool SupportsSoldOut { get; set; } = true;
>     // 预留（§10.9 其余项，V1 不接线）：SupportsPartialComplete / SupportsNotify / SupportsItemUndo / SupportsToppingComplete
> }
> ```
> `appsettings.json` 增 `"Pos": { "Capabilities": { "SupportsUnableToCook": true, "SupportsSoldOut": true } }`（`Kds:Pos:Capabilities`）；`KdsApiHost` 注册 `services.Configure<PosCapabilities>(config.GetSection("Kds:Pos:Capabilities"))`。

### 9.4 屏上沽清标记（C9，可放最后一张卡）

| 项 | 契约 |
|---|---|
| 快照 | `SnapshotLoader.LoadAsync` 追加 1 次查询：`SoldOutLog WHERE !IsDeleted AND StoreId=@s AND Status IN ('Requested','Active')`（量小，走 `IX_SoldOutLog_Item_Active`）→ `MasterSnapshotData.SoldOutByDish: IReadOnlyDictionary<Guid, SoldOutState>`，`SoldOutState(bool Pending, bool ActiveEffective, decimal? LimitedRemaining)` |
| 派生 | `Pending` = 存在 `Requested`；`ActiveEffective` = 存在 `IsEffective` 的 `Active`；`LimitedRemaining` = Active 限量记录的 `max(0, LimitQty−SoldQty)`（多条取最小） |
| DTO | `DetailRow` 追加 `SoldOutPending`（bool，默认 false）= 该行 `DishItemId` 的 `Pending`；`IsSoldOut` 仍来自 `DishItem.IsSoldOut` |
| 屏端 | `IsSoldOut` → 「已沽清」标黄；`SoldOutPending` → 「沽清申请中」标黄（`scr.soldOut.pending`）；顶栏「本档口已沽清 N 项」= 客户端按 `ActiveItems.Details` 去重统计（不新增字段） |
| 刷新 | 入站 `Item.SoldOut` / 管理端 Approve·Release·发起 / 定时器 / 限量扣减 均须 `ReloadProjectionAsync`（§13 修正清单逐条列出） |

---

## 10. 管理端 B-16 沽清页 + 报损入口 UI 契约（页面由 coder 落地）

### 10.1 页面结构（`admin.html` 新增 `soldout` 视图 + 导航「运营 / 沽清管理」`adm.soldOut.title`）

| 区块 | 元素 | 数据源 / 动作 |
|---|---|---|
| 顶部状态条 | 当前模式徽标 `adm.soldOut.mode.{posConfirm\|kdsDirect\|posOnly}`；`SupportsSoldOut=false` 时黄条 `adm.soldOut.localOnlyHint`；`SoldOutMode=PosOnly` 时主按钮【发起沽清】禁用 + 提示 `adm.soldOut.mode.posOnly` | **数据源 = 新增只读端点 `GET /api/Admin/StoreConfig`**（PRD 08 §10.5 列了 `GET / PUT /api/Admin/StoreConfig`，**仓库当前未实现** → 实现卡补只读版）：`RequireAdminSession`；响应 `{ "ErrorCode":"OK", "StoreId", "StoreName", "SoldOutMode", "BusinessDayStartHour", "MainLang", "DefaultLang", "PosCapabilities": { "SupportsUnableToCook": true, "SupportsSoldOut": true } }`（`StoreConfig` 行 + `PosCapabilities` options，0 写、不改 DB；校验用性可在卡上申请） |
| 筛选条 | 营业日（日期选择 + 「全部」`adm.soldOut.filter.all`，默认今日营业日）· 状态下拉（`all` + 4 态 `adm.soldOut.status.*`）· 类型下拉（`all` + 3 类 `adm.soldOut.type.*`）· 关键字（菜品名/编码 ≤64）· 分页（`pageSize` 100，上一页/下一页） | `GET /api/Admin/SoldOuts?businessDate=&status=&soldOutType=&keyword=&page=&pageSize=` |
| 主表格 | 列：菜品（`DishName` + 小字 `ItemCode`）· 类型（`adm.soldOut.type.*`）· 限量/已售（`LimitQty`/`SoldQty`/`RemainingQty`，仅限量列值否则 `—`）· 开始/预计恢复（`StartAt`；`UntilTime` 且 Active 展示 `EndAt`）· 原因（`adm.soldOut.reason.*`，`ReasonCode` 映射；`Remark` 悬浮 title）· 营业日 · 状态徽标（4 态颜色：Requested 黄 / Active 红 / Rejected 灰 / Ended 绿）· 审批（`ApprovedBy` + `ApprovedAt`）· 操作 | 行操作：`Status=Requested` → 【批准】(`adm.soldOut.approve`) + 【恢复售卖】(`adm.soldOut.restore`，即撤回申请)；`Status=Active` → 【恢复售卖】；`Ended`/`Rejected` → 无操作 |
| 批准 | 点击 → 二次确认（可选：直接提交）→ `POST /api/Admin/SoldOuts/{uid}/Approve` → 成功 toast `adm.soldOut.approved` + 重拉列表；`409 SOLD_OUT_INVALID_TRANSITION` / `404` → toast + 重拉（记录已被他人处理） | — |
| 恢复售卖 | 点击 → 二次确认 `adm.soldOut.releaseConfirm`（`{dish}`）→ `POST /api/Admin/SoldOuts/{uid}/Release` → 成功 toast `adm.soldOut.released`；`PosConfirm` 模式且 `SupportsSoldOut=true` 时 toast 附 `adm.soldOut.releasePosHint`（文案合并或次行黄字） | — |
| 发起沽清（抽屉） | 单品搜索（`GET /api/Admin/dishes`，过滤 `IsEnabled`）/ 批量多选（支持品类多选 `DishTypeId`）· 时效 radio（`adm.soldOut.type.*`）· 限量份数（仅 `LimitedQty`，`>0`）· 到点时刻（仅 `UntilTime`，`datetime-local` → ISO）· 原因下拉（`adm.soldOut.reason.*`）· 备注（≤200）· 发起人（默认登录账号，可改）· 提交【发起沽清】(`adm.soldOut.apply`) | `POST /api/Admin/SoldOuts`；`LocalOnly=true` → toast `adm.soldOut.localOnlyHint`；`409 SOLD_OUT_ALREADY_ACTIVE` → `adm.soldOut.alreadyActive`；`409 SOLD_OUT_POS_ONLY` → `adm.soldOut.mode.posOnly`；成功后重拉列表 |
| 权限 | 无 `VOID_SOLD_OUT_RECOVER`（Viewer）→ 全部写按钮 disabled + 黄条提示（沿用 voice 页只读模式口径）；列表仍可读 | `GET /api/Auth/Me` → `Permissions[]` 含 `VOID_SOLD_OUT_RECOVER` |

### 10.2 报损入口（`admin.html` 新增 `voids` 视图或 B-16 第二 tab，导航「运营 / 报损」`adm.void.title`）

| 区块 | 元素 | 数据源 / 动作 |
|---|---|---|
| Tab 1「可报损行」（`voidableOnly=true`） | 表格列：单号 `PosOrderNo` · 桌号 `TableNo` · 行号 `LineNo` · 菜品 `DishName` · 份数 `Qty` · 已划 `CompletedQty` · 已报损 `VoidQty` · 可报损 `VoidableQty`（`adm.void.col.voidable`）· 状态 `WorkflowStage` · 操作【报损】 | `GET /api/Admin/Voids?voidableOnly=true&businessDate=&keyword=&page=&pageSize=`；行操作打开报损抽屉（§7.2 表单）→ `POST /api/Admin/voids` → 成功 `adm.void.done` + 重拉 |
| Tab 2「报损记录」（默认） | 表格列：单号 · 桌号 · 菜品 · 报损份数 `VoidQty` · 原因 `adm.void.col.reason`（`void.reason.*`；`null` → 「待归因」`adm.void.pendingReason` 灰标）· 备注 · 报损时间 `VoidAt` · 报损人 `VoidBy` · 操作【补填原因】(`adm.void.setReason`)（仅 `VoidReasonCode==null` 或允许纠错时可见） | `GET /api/Admin/Voids?businessDate=&keyword=&page=&pageSize=` |
| 待归因筛选 | 开关「只看待归因」→ `reasonPending=true`；黄条 `adm.void.pendingHint` | — |
| 补填抽屉 | 原因下拉（9 项，预选现值；无现值默认 `0`）+ 备注 → 【保存】→ `POST /api/Admin/voids/{detailId}/Reason` → toast `adm.void.reasonSaved` + 重拉；`409 VOID_NOT_FOUND` / `404` → toast + 重拉 | — |
| 权限 | 同 §10.1（`VOID_SOLD_OUT_RECOVER` 写；Viewer 只读） | — |

---

## 11. 多语言 key（`docs/Design/lang/{zh-CN,en-US,zh-TW}.json`，三语同步）

> 规则（沿用 `VoiceLanguagePackTests` 严格自检）：三语 key 集全等、无重复、非空、≤200 字、**占位符逐 key 一致**（`{s}` / `{n}` / `{dish}`）。已存在且**复用**的键：`void.reason.*`（9）、`adm.soldOut.apply/mode.kdsDirect/mode.posConfirm/mode.posOnly/notCancelHint/pending/rejected/restore/title`、`cfg.store.soldOutMode.*`、`status.badge.soldOut`、`status.void`、`scr.call.soldOutHint`。下表为**本方案新增**（三语逐字）：

| key | zh-CN | en-US | zh-TW |
|---|---|---|---|
| `adm.soldOut.reason.unspecified` | 未指定 | Unspecified | 未指定 |
| `adm.soldOut.reason.outOfStock` | 食材售罄 | Out of stock | 食材售罄 |
| `adm.soldOut.reason.equipmentDown` | 设备故障 | Equipment down | 設備故障 |
| `adm.soldOut.reason.prepCapacity` | 产能不足 | Capacity short | 產能不足 |
| `adm.soldOut.reason.qualityHold` | 质量不合格 | Quality hold | 品質不合格 |
| `adm.soldOut.reason.manualStop` | 临时停售 | Manual stop | 臨時停售 |
| `adm.soldOut.reason.other` | 其他 | Other | 其他 |
| `adm.soldOut.status.requested` | 申请中 | Requested | 申請中 |
| `adm.soldOut.status.active` | 生效中 | Active | 生效中 |
| `adm.soldOut.status.rejected` | POS 已拒绝 | Rejected by POS | POS 已拒絕 |
| `adm.soldOut.status.ended` | 已恢复 | Ended | 已恢復 |
| `adm.soldOut.type.untilManual` | 手动恢复 | Until manual | 手動恢復 |
| `adm.soldOut.type.untilTime` | 到点恢复 | Until time | 到點恢復 |
| `adm.soldOut.type.limitedQty` | 限量 | Limited quantity | 限量 |
| `adm.soldOut.col.dish` | 菜品 | Dish | 菜品 |
| `adm.soldOut.col.type` | 类型 | Type | 類型 |
| `adm.soldOut.col.qty` | 限量 / 已售 | Limit / Sold | 限量 / 已售 |
| `adm.soldOut.col.period` | 开始 / 预计恢复 | Start / Resume at | 開始 / 預計恢復 |
| `adm.soldOut.col.reason` | 原因 | Reason | 原因 |
| `adm.soldOut.col.status` | 状态 | Status | 狀態 |
| `adm.soldOut.col.approvedBy` | 审批 | Approved | 審批 |
| `adm.soldOut.col.businessDate` | 营业日 | Business date | 營業日 |
| `adm.soldOut.filter.date` | 营业日 | Business date | 營業日 |
| `adm.soldOut.filter.all` | 全部 | All | 全部 |
| `adm.soldOut.approve` | 批准 | Approve | 批准 |
| `adm.soldOut.approved` | 已批准 | Approved | 已批准 |
| `adm.soldOut.releaseConfirm` | 确认恢复售卖「{dish}」？ | Resume selling "{dish}"? | 確認恢復售賣「{dish}」？ |
| `adm.soldOut.released` | 已恢复售卖 | Resumed | 已恢復售賣 |
| `adm.soldOut.limitQty` | 限量份数 | Portions left | 限量份數 |
| `adm.soldOut.endAt` | 到点恢复时刻 | Resume at | 到點恢復時刻 |
| `adm.soldOut.requestedBy` | 发起人 | Requested by | 發起人 |
| `adm.soldOut.submit` | 发起沽清 | Mark sold out | 發起沽清 |
| `adm.soldOut.alreadyActive` | 该菜品已在沽清中 | Already sold out | 該菜品已在沽清中 |
| `adm.soldOut.localOnlyHint` | POS 不支持沽清事件，本次仅在 KDS 本地生效 | POS does not support sold-out events — applied locally in KDS only | POS 不支援沽清事件，本次僅在 KDS 本地生效 |
| `adm.soldOut.releasePosHint` | 恢复售卖仅在本机生效，POS 菜单请在 POS 侧同步恢复 | Resume applies to KDS only — restore the POS menu on the POS side | 恢復售賣僅在本機生效，POS 選單請在 POS 側同步恢復 |
| `adm.soldOut.empty` | 暂无沽清记录 | No records | 暫無沽清記錄 |
| `adm.void.title` | 报损 | Item void | 報損 |
| `adm.void.qty` | 报损份数 | Portions | 報損份數 |
| `adm.void.reason` | 报损原因 | Reason | 報損原因 |
| `adm.void.remark` | 备注 | Note | 備註 |
| `adm.void.remarkRequired` | 选择「其他」时必须填写备注 | A note is required for "Other" | 選擇「其他」時必須填寫備註 |
| `adm.void.submit` | 提交报损 | Submit | 提交報損 |
| `adm.void.done` | 已提交报损 | Void submitted | 已提交報損 |
| `adm.void.exceeds` | 报损份数超过可报损份数 | Exceeds voidable portions | 報損份數超過可報損份數 |
| `adm.void.pendingReason` | 待归因 | Reason missing | 待歸因 |
| `adm.void.pendingHint` | POS 发起的报损未填原因，请补填 | POS-initiated voids without a reason — please fill in | POS 發起的報損未填原因，請補填 |
| `adm.void.setReason` | 补填原因 | Set reason | 補填原因 |
| `adm.void.reasonSaved` | 原因已保存 | Reason saved | 原因已儲存 |
| `adm.void.col.voidable` | 可报损 | Voidable | 可報損 |
| `adm.void.col.voidQty` | 已报损 | Voided | 已報損 |
| `adm.void.col.voidAt` | 报损时间 | Voided at | 報損時間 |
| `adm.void.col.voidBy` | 报损人 | Voided by | 報損人 |
| `adm.void.col.reason` | 报损原因 | Reason | 報損原因 |
| `scr.unableToCook.button` | 做不了 | Can't do | 做不了 |
| `scr.unableToCook.title` | 做不了的原因 | Why can't you make it | 做不了的原因 |
| `scr.unableToCook.reasonPlaceholder` | 例如：鲈鱼已售完 | e.g. sea bass sold out | 例如：鱸魚已售完 |
| `scr.unableToCook.reasonRequired` | 请填写原因 | Reason required | 請填寫原因 |
| `scr.unableToCook.submit` | 提交给 POS | Send to POS | 提交給 POS |
| `scr.unableToCook.done` | 已通知 POS，等待服务员处理 | POS notified, waiting for staff | 已通知 POS，等待服務員處理 |
| `scr.unableToCook.cooldown` | 已提交，请 {s} 秒后再试 | Submitted, retry in {s}s | 已提交，請 {s} 秒後再試 |
| `scr.unableToCook.failed` | 提交失败，请重试 | Failed, please retry | 提交失敗，請重試 |
| `scr.unableToCook.unsupported` | 当前 POS 不支持「做不了」 | Not supported by POS | 目前 POS 不支援「做不了」 |
| `scr.soldOut.pending` | 沽清申请中 | Sold-out pending | 沽清申請中 |
| `scr.soldOut.remain` | 剩 {n} 份 | {n} left | 剩 {n} 份 |
| `scr.soldOut.done` | 已申请沽清 | Sold-out requested | 已申請沽清 |
| `scr.soldOut.localDone` | 已沽清（仅本机生效） | Sold out (local only) | 已沽清（僅本機生效） |
| `scr.soldOut.failed` | 沽清失败，请重试 | Sold-out failed, please retry | 沽清失敗，請重試 |
| `scr.soldOut.posOnly` | 本店仅 POS 可沽清 | POS only in this store | 本店僅 POS 可沽清 |

> 自检测试（新增 `tests/Kds.Api.Tests/SoldOutLanguagePackTests.cs`）：三语 key 集全等 + 上表 zh-CN 逐字相等 + 占位符一致（`{s}`/`{n}`/`{dish}`）。

---

## 12. 边界用例表（实施卡 & tester 用；★ = 最容易实现跑偏）

| # | 场景 | 输入 / 前置 | 期望 | 层 |
|---|---|---|---|---|
| B1 | ★ 重复审批（顺序） | `Requested` 行先 Approve 成功 → 再 Approve 同 uid | 第 2 次 `200` 原样 DTO；`ApprovedAt` 不变；`OperationLog` 仍 1 行；无 Outbox | Api |
| B2 | ★ 重复审批（并发） | 两个 Approve 同时打同 uid（`Task.WhenAll`） | 恰 1 次迁移、1 行 `OperationLog`；两响应均 `200`（一迁移一幂等）；`ApprovedBy` 稳定 | Api |
| B3 | 审批不存在 | Approve 随机 guid | `404 SOLD_OUT_NOT_FOUND` `Reason=Uid:{guid}`；无写入 | Api |
| B4 | 审批已软删 | `IsDeleted=1` 的行 Approve | `404 SOLD_OUT_NOT_FOUND` | Api |
| B5 | 审批他店记录 | `StoreId` 不符 | `404 SOLD_OUT_NOT_FOUND`（不泄露存在性） | Api |
| B6 | ★ 审批非法迁移 | 对 `Ended` / `Rejected` 行 Approve | `409 SOLD_OUT_INVALID_TRANSITION` `Reason=From:Ended:Action:Approve`（/`From:Rejected:…`）；库不变 | Api |
| B7 | 审批 `Requested` 后 `IsSoldOut` | `UntilManual` + `Requested` + `DishItem.IsSoldOut=false` → Approve | `IsSoldOut=true`、`DishState.IsSoldOut=true`、`ActiveItems.Details[].IsSoldOut=true`（reload 生效） | Api |
| B8 | ★ 审批限量未耗尽 | `LimitedQty LimitQty=5 SoldQty=2` → Approve | `Status=Active` 但 **`IsSoldOut=false`**；`IsEffective=false` | Api |
| B9 | 恢复售卖（Active） | `Active`（`UntilManual`）→ Release | `Status=Ended`、`EndReason=Manual`、`EndAt=now`、`IsSoldOut=false`、`OperationLog(ItemSoldOutRelease)`、投影已清 | Api |
| B10 | ★ 恢复售卖 `UntilTime` 覆盖计划时刻 | `UntilTime`，计划 `EndAt=14:00` → 12:00 Release | `EndAt=12:00`（实际结束覆盖计划）；`EndReason=Manual` | Api |
| B11 | 撤回申请 | `Requested` → Release | `Status=Ended`、`EndReason=Manual`、`EndAt=now`；不产生 Outbox | Api |
| B12 | 恢复售卖幂等 | 已 `Ended` 再 Release | `200` 原 DTO；`EndAt` **不被刷新**；`OperationLog` 不增 | Api |
| B13 | 恢复售卖 `Rejected` | `Rejected` → Release | `409 SOLD_OUT_INVALID_TRANSITION` `Reason=From:Rejected:Action:Release` | Api |
| B14 | ★ 越权 | 无 Cookie 调 Approve/Release/Reason；Viewer 角色（无 `VOID_SOLD_OUT_RECOVER`）；缺 `X-Kds-Request:1` | 依次 `401 AUTH_REQUIRED` / `403 FORBIDDEN MissingPermission:VOID_SOLD_OUT_RECOVER` / `403 FORBIDDEN MissingCsrfHeader`；库不变 | Api |
| B15 | 读端点门禁 | 无会话 `GET /api/Admin/SoldOuts` | `401 AUTH_REQUIRED`；Viewer 带会话 → `200` | Api |
| B16 | ★ 列表筛选 + 分页 | 造 205 行（跨 2 营业日/4 态/3 类型） | `?businessDate=2026-12-27&status=Active` 只回当日 Active；`pageSize=500` 夹到 200；`page=0` → 400 `InvalidPage`；`pageSize=0` → 400 `InvalidPageSize`；`businessDate=2026/12/27` → 400 `InvalidBusinessDate`；`status=Foo` → 400 `InvalidStatus` | Api |
| B17 | 列表 `RemainingQty`/`IsEffective` | 限量 5/5、限量 5/2、以及 `UntilManual` Active | `0`/`true`、`3`/`false`、`null`/`true` | Api |
| B18 | ★ `PosOnly` 拒（管理端） | 门店 `SoldOutMode=PosOnly` → `POST /api/Admin/SoldOuts` | `409 SOLD_OUT_POS_ONLY`；不写 `SoldOutLog`/`Outbox`；`DishItem.IsSoldOut` 不变 | Api |
| B19 | `PosOnly` 拒（屏端） | 同门店 → `POST /api/Terminal/{id}/SoldOut` | `409 SOLD_OUT_POS_ONLY`；且 `Config.SoldOutMode=PosOnly` 时按钮不渲染 | Api |
| B20 | ★ 能力位关闭：做不了 | `SupportsUnableToCook=false` → `POST /api/Admin/unable-to-cook` 与 `/api/Terminal/{id}/UnableToCook` | 均 `409 POS_CAPABILITY_UNSUPPORTED` `Reason=SupportsUnableToCook`；无 `Outbox`/`OperationLog`；`/Config.SupportsUnableToCook=false` | Api |
| B21 | ★ 能力位关闭：沽清降级 | `SupportsSoldOut=false` 且 `SoldOutMode=PosConfirm`（再测 `KdsDirect`）→ 发起沽清 | 两模式均：`SoldOutLog.Status=Active`、`ApprovedBy=actor`、`DishItem.IsSoldOut=true`（限量按 D3）、**`Outbox` 0 条**、响应 `LocalOnly=true` + `EventType/OutboxUid/IdempotencyKey=null`；`/Config.SupportsSoldOut=false` | Api |
| B22 | ★ 限量跨字段校验 | `SoldOutType=LimitedQty` 无 `LimitQty`；`UntilTime` 无 `EndAt`；`UntilTime` `EndAt=过去`；`UntilManual` 带 `LimitQty`；`UntilManual` 带 `EndAt` | 依次 `400 VALIDATION_FAILED` `Reason=` `LimitQtyRequired` / `EndAtRequired` / `EndAtNotFuture` / `LimitQtyNotAllowed` / `EndAtNotAllowed`；库不变 | Api |
| B23 | 重复发起（已有 Active） | 品项已有 `Active` → 再发起同品项（含批量里只 1 项冲突） | `409 SOLD_OUT_ALREADY_ACTIVE` `Reason=DishItemId:{uid}`；**整单不写**（批量里其它品项也不写） | Api |
| B24 | 批量部分目标不存在 | `Items=[存在, ItemCode=不存在]` | `400 VALIDATION_FAILED TargetNotFound:ItemCode=…`；整单不写（既有） | Api |
| B25 | ★ KdsDirect 收口旧 Requested | 品项有 `Requested`(S1) → 门店切 `KdsDirect` → KdsDirect 建 Active(S2) | S1 → `Ended/Manual`；S2 `Active`；`SoldOutLog` 共 2 行（既有测试 `Assert(2)` 保持绿）；`IsSoldOut=true` | Api |
| B26 | ★ 限量扣减 + 自动沽清 | `LimitedQty LimitQty=2` Active（`KdsDirect`）；`Order.Create` 下该菜 `Qty=1` → 再下 1 份 → 再下 1 份 | 第 1 份后 `SoldQty=1`、`IsSoldOut=false`；第 2 份后 `SoldQty=2`、`IsSoldOut=true`、入队 1 条 `Item.SoldOutRequest(Mode=Notify, SoldOutType=LimitedQty, LimitQty=2)`；第 3 份后 `SoldQty=3`（不封顶）、不再入队 | Api |
| B27 | 限量扣减退菜不回补 | 同上 `SoldQty=2`；POS 推 `Item.Remove` 退 1 份 | `SoldQty` 仍 2；`IsSoldOut` 仍 true | Api |
| B28 | 限量售罄后再恢复 | 耗尽后 Release | `Status=Ended/Manual`、`IsSoldOut=false`；再发起新限量记录 → `SoldQty` 从 0 计 | Api |
| B29 | ★ 沽清中菜下单 | 品项 `Active`（`IsSoldOut=true`）→ `Order.Create` 含该菜 | **接受**（绝不拒单）；入队 1 条（按 B26 仅限量跨线才入队；`UntilManual` 不入队）；`EventLog` 记 Warning `ITEM_SOLDOUT`（`common.schema.json` 已有告警码）；行 `IsSoldOut=true` | Api |
| B30 | ★ 入站 Active 迟到 | KDS `Release`（`EndAt=t1`）后 POS 推 `Active`（`StartAt=t0<t1`） | 忽略：不新增行、`IsSoldOut=false`、`EventLog.ErrorCode=STALE_SOLDOUT_ACTIVE`、响应 `200 OK` | Api |
| B31 | 入站 Active 迟到（新沽清） | KDS 再发起 S2(`StartAt=t3>t1`) 后 POS 推 `Active`（`StartAt=t4>t3`） | 复用 S2 刷新（不新建行） | Api |
| B32 | ★ 入站 Ended 迟到不误关新沽清 | S2 `Requested(StartAt=t3)`；POS 推 `Ended(EndAt=t2<t3)` | S2 仍 `Requested`；`IsSoldOut=false`；`EventLog.ErrorCode` 无 | Api |
| B33 | 入站 Ended 正常收口 | `Active(StartAt=t0)`；POS 推 `Ended(EndAt=t1, EndReason=Manual)` | `Status=Ended`、`EndAt=t1`、`EndReason=Manual`、`IsSoldOut=false` | Api |
| B34 | 入站 Ended `EndReason` 推断 | `LimitedQty 5/5 Active`；POS 推 `Ended` 不带 `EndReason` | `EndReason=LimitReached`；`IsSoldOut=false` | Api |
| B35 | 入站 Rejected 不影响 Active | `Active` 行；POS 推 `Rejected`（同日无 `Rejected`、无 `Ended`） | `Active` 行**不动**；新建 1 条 `Rejected` 留痕行；`IsSoldOut` 仍 true | Api |
| B36 | 入站 Rejected 重复 | 同日已有 `Rejected` 行；再推 `Rejected` | 不新建；`EventLog.ErrorCode=DUPLICATE_SOLDOUT_REJECTED`；`200 OK` | Api |
| B37 | ★ 入站 Active 不抹 `ApprovedAt` | `Requested`→POS 批复 `Active`（`ApprovedAt=T1`）→ POS 再推 `Active`（刷新 `SoldQty`） | `ApprovedAt` 仍 `T1`；`SoldQty` 已刷；`ApprovedBy` 不变 | Api |
| B38 | 入站 Active 限量未耗尽 | 新建 `Active LimitedQty 5 / SoldQty=2` | `Status=Active`、`SoldQty=2`、**`IsSoldOut=false`** | Api |
| B39 | 入站 `Item.SoldOut` 重复 EventId | 同 EventId 重投 | 响应字节一致；`SoldOutLog`/`EventLog`/`OperationLog` 行数不变（既有 replay） | Api |
| B40 | 入站 `Item.Void` 缺原因 → 待归因 → 补填 | POS `Item.Void`（无 `VoidReasonCode`）→ `GET /api/Admin/Voids?reasonPending=true` → `POST …/Reason {VoidReasonCode:20}` | 明细 `VoidReasonCode=null` → 列表命中；补填后 `20`、`VoidRemark` 写入、`OperationLog(ItemVoidReason)` 1 行、`Outbox` 不增；再调同值 → 200 不写 | Api |
| B41 | 入站 `Item.Void` 未知原因 | `VoidReasonCode=77` | `detail.VoidReasonCode=99`、`EventLog.ErrorCode=UNKNOWN_VOID_REASON`、`200 OK` | Api |
| B42 | 管理端报损 99 无备注 | `POST /api/Admin/voids {VoidReasonCode:99, VoidRemark:""}` | `400 VALIDATION_FAILED` `Reason=VoidRemarkRequired`；无写入 | Api |
| B43 | 管理端报损缺省原因 | `VoidReasonCode` 省略 | `detail.VoidReasonCode=0`；`Outbox.Item.Void` payload `VoidReasonCode=0`；无需备注 | Api |
| B44 | 报损已 `Void` 行 | 整行报损后再次 `POST /api/Admin/voids` | `409 DETAIL_VOIDED` `Reason=LineNo:{n}` | Api |
| B45 | 补归因无报损行 | `VoidQty=0` 的行 `POST …/Reason` | `409 VOID_NOT_FOUND` | Api |
| B46 | ★ 屏端做不了：不改数量 | 对 `Prep` 行 `Qty=2 Remaining=2` 调 `/UnableToCook` | `200` + `Outbox(Item.UnableToCook)` 1 条（`Payload` 含 `PosOrderNo/LineNo/DetailId/Reason/RequestedAt`，`RequestedBy` 给了才有）；`OrderDetail` 的 `Qty/CompletedQty/CancelledQty/Version==原值`（红线） | Api |
| B47 | 屏端做不了鉴权 | 无/错 `X-Kds-DeviceKey`；停用终端；`EnableOperate=false`；不存在 terminalId | `401 UNAUTHORIZED`(DeviceKeyMismatch/TerminalNotFound) / `403 TERMINAL_DISABLED` / `403 TERMINAL_NOT_ALLOWED`(EnableOperateDisabled) | Api |
| B48 | 屏端做不了终态行 | 对 `Void` / `Cancelled` / `Closed` 行调 | `409 DETAIL_VOIDED` / `DETAIL_CANCELLED` / `DETAIL_CLOSED`；无 Outbox | Api |
| B49 | 屏端 `/Action` 离线别名 | `POST /api/Terminal/{id}/Action {Action:"ItemUnableToCook",…}` 与 `/ReportAction` | 行为同 `/UnableToCook`；`Action:"Unknown"` → 400 `UnsupportedAction:Unknown`；`Action:"CallTable"` 仍走叫号（不回归） | Api |
| B50 | ★ 定时到点恢复 | `UntilTime` `Active EndAt=now-1s`；`EmitOnceAsync(now)` | `Status=Ended`、`EndReason=AutoTime`、`EndAt` 保持原计划时刻、`IsSoldOut=false`；`EndAt=now+30s` 的行不动 | Api |
| B51 | ★ 跨营业日失效 | `BusinessDate=昨天` 的 `Requested` 与 `Active`；`EmitOnceAsync(今天)` | 两行均 `Ended`、`EndReason=CrossDay`、`EndAt=now`；`IsSoldOut=false` | Api |
| B52 | 定时器与人工 Release 并发 | `EndAt` 已到，定时器与 Release 同时 | 条件更新只成功 1 次；另一侧「影响 0 行」→ 幂等 `200`（Release）或跳过（定时器）；`OperationLog` 不双写（定时器写仅当其更新成功） | Api |
| B53 | ★ 限量 `SoldQty` 由 POS 覆盖 | 本地 `SoldQty=1`；POS 推 `Active SoldQty=4` | `SoldQty=4`；`LimitQty=5` → 未耗尽 `IsSoldOut=false` | Api |
| B54 | 批量 `Item.SoldOut` 一项非法 | `Items=[合法, Status="Unknown"]` | 整单 `400 VALIDATION_FAILED UnsupportedStatus:Unknown`；无写入（既有） | Api |
| B55 | 语言包自检 | 三语 key 集 / 占位符 / 上表 zh-CN 逐字 | 全绿（新增 `SoldOutLanguagePackTests`） | Api |
| B56 | 端点守卫 | 所有 `/api/Admin/*` 非 GET 带 `AdminEndpointPolicy`；新 GET 带 `RequireAdminSession` | `AdminAccessGateTests` 计数同步 +3 写端点，新 3 读端点（SoldOuts / Voids / StoreConfig）断言 | Api |
| B57 | 不回归 | 既有 Api 304 + Core 1324 全量 | 全绿（含 `AdminOutboxEndpointsTests` 4 例、`PosItemVoidSoldOutTests` 6 例、`VoidSoldOutReceiptTests` 13 例） | 全量 |

---

## 13. 对已合并代码的最小修正清单（只补缺，不推翻）

| 文件 | 改什么 | 关联 |
|---|---|---|
| `src/Kds.Core/Domain/SoldOutRules.cs`（新） | 纯函数（§4.4） | D2 |
| `src/Kds.Core/Domain/Enums/ErrorCode.cs` | +5 枚举 + `ErrorCodeText.Describe` + `ErrorCodeHttpStatus.Map`（`SOLD_OUT_NOT_FOUND`→404；其余走 409 兜底，但建议显式列出 5 个） | §5.6 |
| `src/Kds.Api/Outbox/PosCapabilities.cs`（新）+ `appsettings.json` | 能力位 options（D9） | C7 / §9.3 |
| `src/Kds.Api/Services/AdminOutboxService.cs` | ① `SoldOutAsync` 补齐 V5–V12 校验、能力位降级、Active 冲突、KdsDirect 收口 Requested、限量 `IsSoldOut` 按 D3、返回 `AdminSoldOutResponse` ② `VoidAsync`：缺省原因 → 0、99 必带备注、`Void` 行 409 `DETAIL_VOIDED` ③ 抽 `UnableToCookCoreAsync` + 加 `UnableToCookFromTerminalAsync` / `SoldOutFromTerminalAsync`（复用核心，不复制） ④ 新增 `ApproveAsync` / `ReleaseAsync` / `GetSoldOutsAsync`（或拆 `SoldOutAdminService`，推荐后者：`src/Kds.Api/Services/SoldOutAdminService.cs` 免得 `AdminOutboxService` 继续膨胀）⑤ 新增 `SetVoidReasonAsync` / `GetVoidsAsync` | §5 |
| `src/Kds.Api/Services/PosEventService.cs` | `ProcessSoldOutAsync`：`IsSoldOut` 改 `ShouldFlipIsSoldOut`（D3）、`ApprovedAt/ApprovedBy` 只首次写、`Ended` cutoff 与 `StartAt` 过滤、`EndReason` 推断、`Rejected` 不动 Active + 重复/迟到告警、迟到 `Active` 忽略；`ProcessCreateAsync`/`ProcessUpdateAsync` 加限量扣减（§8.2）；`ProcessVoidAsync`：`Void` 行显式；告警码常量加 `STALE_SOLDOUT_ACTIVE` / `STALE_SOLDOUT_REJECTED` / `DUPLICATE_SOLDOUT_REJECTED` / `ITEM_SOLDOUT` | §6 / §8 |
| `src/Kds.Api/Services/SoldOutExpiryHostedService.cs`（新）+ `KdsApiHost` 注册 | 定时恢复/跨日（§8.3，`AddHostedService`） | D5 |
| `src/Kds.Api/Snapshot/SnapshotModels.cs` + `SnapshotLoader.cs` | `StoreState` +`SoldOutMode`（默认 `PosConfirm`）；`MasterSnapshotData` +`SoldOutByDish`；`DetailRow` +`SoldOutPending`（仅 A6 卡） | §9.4 |
| `src/Kds.Api/Contracts/AdminContracts.cs` / 新 `SoldOutContracts.cs` | `AdminSoldOutLogDto`、`AdminSoldOutResponse`、`AdminVoidLineDto`、`AdminVoidReasonRequest`、`TerminalUnableToCookRequest`、`TerminalSoldOutRequest`（或复用 `AdminSoldOutRequest`）、`SoldOutCandidatesResponse`、`AdminStoreConfigDto` | §5 / §9 |
| `src/Kds.Api/Contracts/TerminalContracts.cs` | `TerminalConfigResponse` 追加 4 字段（带默认值，向后兼容既有测试） | §9.3 |
| `src/Kds.Api/Contracts/VoiceContracts.cs` | `TerminalActionRequest` 目前在**本文件**——就地追加 5 个可空属性（`DetailId` / `PosOrderNo` / `LineNo` / `Reason` / `RequestedBy`），**不搬文件** | D12 |
| `src/Kds.Api/Endpoints/AdminOutboxEndpoints.cs`（或新 `SoldOutAdminEndpoints.cs`） | +3 端点（GET SoldOuts / Approve / Release）+ `GET /api/Admin/Voids` + `POST /api/Admin/voids/{detailId}/Reason` + 只读 `GET /api/Admin/StoreConfig` | §5 |
| `src/Kds.Api/Endpoints/KitchenActionEndpoints.cs`（新） | `POST /api/Terminal/{terminalId}/UnableToCook`、`/SoldOut`、`GET …/SoldOutCandidates`；`KdsEndpoints.MapKdsApi` 调 `MapKitchenActionEndpoints` | §9 |
| `src/Kds.Api/Endpoints/VoiceEndpoints.cs` | `HandleActionAsync` 分发器追加 `ItemUnableToCook`（与 `CallTable` 并列） | D12 |
| `src/Kds.Api/Services/TerminalConfigService.cs`（或快照响应处） | `GetConfig` 填 4 个新字段 | §9.3 |
| `docs/Design/lang/{zh-CN,en-US,zh-TW}.json` | +§11 全部 key（三语同步） | §11 |
| `docs/ProtoType/admin.html` / `app.html`（原型落地由 coder 按 PM 裁决路径改，参考 voice 卡落 `docs/ProtoType/`） | B-16 页 + 报损页；行尾【做不了】+ 沽清入口 + 标记 | §10 / §9 |
| `tests/` | 新增 `SoldOutRulesTests`（Core）、`SoldOutAdminApiTests`（§5）、`SoldOutInboundReconcileTests`（§6）、`KitchenActionEndpointTests`（§9.1/§9.2）、`SoldOutExpiryTests`（§8.3）、`SoldOutLanguagePackTests`（§11）；`AdminAccessGateTests` 计数 +3；**既有测试零改动** | §12 |

**不动清单（红线核对）**

| 红线 / 约束 | 核对 |
|---|---|
| 不改消费（§4.7.2） | 报损改 `OrderDetail.VoidQty`（记账口径，既有）但不改 `Qty/CancelledQty`；`UnableToCook` / `SoldOut` **0 数量变更**；无「沽清并退单」合成按钮（B46 断言 `Qty/CompletedQty/CancelledQty/Version` 不变） |
| 热路径不查库 | 按钮显隐读 `/Config`（快照 + options，0 查库）；作业屏标记走快照；消息推送路径 0 改动 |
| 乐观锁单条 UPDATE | Approve/Release/定时器全部条件 `ExecuteUpdate` |
| 契约号段只增不改 | 状态四态/`SoldOutType`/`EndReason`/`VoidReasonCode`/`SoldOutReasonCode` 均不改值；仅加 5 个新错误码、3 个告警码（`EventLog.ErrorCode` 非 HTTP 枚举） |
| 入站 schema 严格 / 出站宽松 | `schema/` 不改（`Item.SoldOut` / `Item.Void` / `Item.SoldOutRequest` / `Item.UnableToCook` 现有字段够用） |
| 双引擎 | 0 DDL；读走 Dapper + `ISqlDialect`；写走 EF 条件 UPDATE；**不 `ORDER BY DateTimeOffset`**（D14）；时间统一 `TruncateToSeconds` |
| 离线可用 | 沽清/报损本地先写 `SoldOutLog`/`VoidQty` + Outbox 同事务，Outbox 投递失败不影响动作；屏端离线做不了走 `/Action` 别名 |
| 禁 N+1 | 列表 2 条 SQL；`Item.SoldOut`/扣减/定时器一次取全量 → 内存字典 |
| 日志零反查 | `OperationLog.OperatorName` 用会话账号/请求体；`Remark` 用已有快照（`DishNameSnapshot`/`PosOrderNo`）；不额外查库拼展示字段 |
| 权限 | 写端点全 `VOID_SOLD_OUT_RECOVER`；读端点 `RequireAdminSession`（Viewer 可读）；屏端 `X-Kds-DeviceKey` |

---

## 14. 文档联动（PM 排卡；本卡未改这些文件）与建议拆卡

### 14.1 文档联动

| 文件 | 改什么 |
|---|---|
| `docs/Prd/KDS-00-版本记录.md` | 追加一行：沽清审批流状态口径（`Released`=动作名，落库 `Ended`）+ 新增 2 端点（Voids 读 / 补归因）+ `RequestedFrom` 含 `Admin` |
| `docs/Prd/KDS-08-接口契约.md` | §10.8.4 补：`GET /api/Admin/SoldOuts` 参数/响应形状、Approve/Release 请求响应与错误码、`GET /api/Admin/Voids`、`POST /api/Admin/voids/{detailId}/Reason`；§10.5 终端侧补 `POST /api/Terminal/{id}/UnableToCook`、`/SoldOut`、`/SoldOutCandidates`、`/Config` 4 字段、`Action=ItemUnableToCook`；§10.6 错误码表 +5；§10.9 补「能力位落 appsettings，V1 默认全开」注（Q3） |
| `docs/Prd/KDS-07-数据库与数据字典.md` | §9.15b：`EndAt` 双态语义（C3）、`RequestedFrom` 值域 +`Admin`（Q5）、`SoldQty` 只增不减（D4） |
| `docs/Prd/KDS-03-状态机与营业日规则.md` | §2.18.7「到 0 转 Active」措辞澄清（Q4）；§2.18.5 屏上标黄两态（已沽清 / 申请中）来源 |
| `docs/Design/2026-10-24-语言包key清单.md` | §11 的 key 清单登记（三语同步） |
| `docs/ProtoType/{admin,app}.html` | B-16 页 + 报损页；行尾【做不了】+ 沽清入口 |
| PRD 两份 DDL | **不改**（0 列增量） |

### 14.2 建议拆卡（供 PM 参考；一次只干一件事）

| # | 卡 | 范围 | 依赖 | 测试归属 |
|:-:|---|---|---|---|
| 1 | Core 状态机纯函数 | §4.4 `SoldOutRules` + Core 单测（全矩阵正反） | — | `Kds.Core.Tests` |
| 2 | 错误码 + 能力位 + 快照字段 | §5.6 五个错误码；`PosCapabilities` options + appsettings；`StoreState.SoldOutMode`；`TerminalConfigResponse` +4 | — | Api（门禁/守卫） |
| 3 | 管理端沽清审批流 | §5.1–§5.4：`SoldOutAdminService`（列表/Approve/Release）+ `SoldOutAsync` 补齐 V5–V12、能力位降级、Active 冲突、旧 Requested 收口 + `AdminSoldOutResponse` + 端点 + B1–B19、B22–B25 | 1,2 | Api |
| 4 | 报损读与补归因 | §5.5：`GET /api/Admin/Voids`、`POST …/Reason`、`VoidAsync` 增量（C5 / `DETAIL_VOIDED`）+ B40–B45 | 1,2 | Api |
| 5 | 入站对账补齐 | §6：`Item.SoldOut` 矩阵（D3 / Approved* / Ended cutoff / 迟到 / Rejected 不动 Active / EndReason 推断）+ 告警码 + B30–B39 | 1 | Api |
| 6 | 限量扣减 + 定时恢复 | §8：`ProcessCreate/Update` 扣减 + `SoldOutExpiryHostedService` + B26–B29、B50–B53 | 1,5 | Api |
| 7 | 屏端做不了 + 屏端沽清 | §9.1–§9.3：`KitchenActionEndpoints`（`/UnableToCook`、`/SoldOut`、`/SoldOutCandidates`）、`/Action` 别名、`UnableToCookCoreAsync` 抽取、`/Config` 4 字段填充 + B20–B21、B46–B49 | 2,3 | Api |
| 8 | 屏上标记（可选） | §9.4：`SoldOutByDish` + `DetailRow.SoldOutPending` + 投影刷新点核对 | 3,5,6 | Api |
| 9 | 前端 + 语言包 | §10 / §11：`admin.html` B-16 + 报损页、`app.html` 行尾【做不了】/沽清入口/标记、三语 key + `SoldOutLanguagePackTests` | 3,4,7,(8) | Api + 走查 |
| 10 | 验证卡（tester） | §12 全表 + §14.3 验收清单 + 真机走查 | 3–9 | — |

### 14.3 验证 / 验收清单

| # | 项 | 怎么验 |
|:-:|---|---|
| V1 | 构建零警告 | `dotnet build Kds.sln -c Release` |
| V2 | 全量测试绿（原始输出附卡） | `dotnet test Kds.sln -c Release`（既有 304 Api / 1324 Core 不回归） |
| V3 | 0 DDL 核对 | `git diff` 不出现 `KDS-DDL-*.sql` / `Migrations/` / `Entities/` |
| V4 | 状态机正反 | `SoldOutRulesTests` 全绿（4×2 迁移矩阵、`IsEffective`、`InferEndReason`、`ShouldCloseOnEnded`） |
| V5 | 审批流手工走查 | curl：发起 → `GET SoldOuts` 见 `Requested` → Approve → `Active`+`ApprovedBy` → 再 Approve `200` 不写 → Release → `Ended`+`EndAt` → 再 Release `200` 不写；对 `Ended` Approve → `409` |
| V6 | 限量端到端 | `KdsDirect` 设 `LimitedQty 2` → 下 1 份 `IsSoldOut=false` → 下第 2 份 `IsSoldOut=true` + Outbox `Mode=Notify`；屏上该菜行标黄 |
| V7 | 定时恢复 | 设 `UntilTime EndAt=now+70s` → 等 2 拍 → `Ended/AutoTime`、屏标清除 |
| V8 | 能力位降级 | 置 `Kds:Pos:Capabilities:SupportsUnableToCook=false` 重启 → `/Config` 该字段 false、【做不了】不渲染、直接 curl 端点 `409`；`SupportsSoldOut=false` → 发起沽清 `LocalOnly=true`、`OutboxMessage` 0 条 |
| V9 | 前端走查 | B-16：筛选四维/分页/批准/恢复（含二次确认与 POS 提示）/发起抽屉（批量 + 限量 + 到点）；报损：候选行→报损（99 无备注被拦）→记录→待归因补填；Viewer 只读；三语切换文案齐 |
| V10 | 屏端走查 | 行尾【做不了】显隐（Prep/Cook 有、Expo/Done 无）；提交后 60s 冷却；`PASS` 后行数量不变；`SupportsUnableToCook=false` 时按钮消失 |

---

## 15. 未决问题（需 PM / 用户拍板；未拍板前按「本方案默认」实施）

| # | 问题 | 本方案默认 | 需谁拍 |
|:-:|---|---|---|
| **Q1** | `Released`（卡面/08 §10.8.4）vs `Ended`（03/07/schema/已合并代码）口径不一致 | 落库 `Ended`，`Released` 只作动作名；PRD 00 追加一行澄清 | PM |
| **Q2** | Release（恢复售卖）**无出站事件**通知 POS：`PosConfirm` 门店 KDS 恢复后 POS 菜单仍沽清，需人工在 POS 恢复 | 不回执 + UI 文案 `adm.soldOut.releasePosHint`；V2 再评估新增 `Item.SoldOutRequest.Mode=Release`（改 schema+POS 契约） | 用户 / PM |
| **Q3** | 能力位「未声明 = 不支持」（§10.9）vs V1 `appsettings` 默认全开（C7） | V1 默认全开（保已合并行为与测试）；适配器配置页落地后再翻默认 false | PM |
| **Q4** | PRD 03 §2.18.7「限量扣到 0 **转 `Active`**」字面与 `Active`=生效中 冲突 | 按 D3：限量记录创建/批准即 `Active`，`IsSoldOut` 在耗尽时为 true | 用户（规格语义） |
| **Q5** | `SoldOutLog.RequestedFrom` 实际值含 `Admin`（已合并有测试钉死），PRD 07 枚举只有 `Kds`/`Pos` | 保留 `Admin`，PRD 07 补值域 | PM |
| **Q6** | 屏端沽清入口（`POST /api/Terminal/{id}/SoldOut` + `SoldOutCandidates`）V1 是否做？ | 做（PRD §2.18.3 明写「屏上点【沽清】」；C8）；若砍则删 §9.2 并保留管理端发起 | PM |
| **Q7** | 新增 3 个管理端端点（`GET /api/Admin/Voids`、`POST /api/Admin/voids/{detailId}/Reason`、**只读版 `GET /api/Admin/StoreConfig`**）+ 3 个终端端点是否纳入 PRD 08 计数 | 纳入（§14.1）；`GET /api/Admin/StoreConfig` 只读版返回 §10.1 所列字段 + `PosCapabilities` | PM |
| **Q8** | 限量 `LimitQty` 允许 `0` 吗（= 立即沽清）？ | 不允许（`>0`，`LimitQtyNotPositive`）；「立即沽清」用 `UntilManual` | 用户 |
| **Q9** | 限量扣减是否包含**赠菜**/退菜是否回补配额？ | 含赠菜；退菜/报损**不回补**（只增不减，防超卖） | 用户（业务口径） |
| **Q10** | 管理端报损是否要给「从屏端/订单视图」的快捷入口（本卡只给 `GET /api/Admin/Voids?voidableOnly=true` 的选行表） | 只给报损页选行（§10.2）；订单视图内嵌入口归后续 | PM |

---

## 16. 变更记录

| 日期 | 变更 |
|---|---|
| 2026-12-27 | 初版（卡 t_79bf517f）：状态机四态 + `Released` 动作名裁决（C1/D1）+ 审批流三端点契约（§5.1–5.4）+ 报损读/补归因（§5.5）+ 5 个新错误码（§5.6）+ 入站对账补齐（§6，含迟到三规则）+ 报损枚举表（§7）+ 限量扣减/定时恢复（§8）+ 屏端做不了/沽清/Config/标记（§9）+ B-16 页面契约（§10）+ 68 条语言包 key（§11）+ 57 条边界用例（§12）+ 最小修正清单（§13）+ 拆卡 10 张（§14）+ 10 条未决（§15） |
