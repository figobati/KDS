# KDS ↔ POS 接口契约（对接文档 v1.1）

> 本文档是 POS 端对接 KDS 厨房显示系统的唯一契约依据。JSON 字段一律 **PascalCase**。
> 权威 schema 在仓库 `docs/Prd/schema/`（`common.schema.json` / `inbound.schema.json` / `outbound.schema.json`），本文档与 schema 冲突时以 schema 为准。
> **v1.1（2026-12-21）**：新增 §9「补推甄别（Backfill Screening）」，完整正文与边界用例见 [`docs/POS-补推甄别契约.md`](POS-补推甄别契约.md)。信封 / 载荷 / schema 零变更，`ProtocolVersion` 仍 `1.0`。

---

## 1. 总览

| 项 | 约定 |
|---|---|
| 协议 | HTTP + JSON（`Content-Type: application/json`），UTF-8 |
| 传输方向 | 双向：POS 推**入站事件**给 KDS；KDS 推**出站回执**给 POS |
| 入站端点 | `POST http://<kds-host>:5000/api/Pos/Events` |
| 出站回执 | KDS 主动 POST 到 POS 提供的回执地址（部署时配置 `PosReceipts:EndpointUrl`） |
| 幂等 | 入站靠信封 `EventId`；出站靠 `IdempotencyKey`（请求头 `X-Idempotency-Key` + 请求体同名字段，双份带出） |
| 认证 | 出站可带 `X-Api-Key` 请求头（部署时配置 `PosReceipts:ApiKey`）；入站暂不做签名，靠内网 + 后续补 |
| 时钟 | 时间一律 ISO 8601 **带时区偏移**，如 `2026-10-21T12:30:00+08:00`。禁止无偏移本地时间 |

## 2. 信封（Envelope，所有入站事件通用）

```json
{
  "EventId": "3f8c...uuid...",
  "EventType": "Order.Create",
  "PosSource": "SelfPos01",
  "StoreId": "123",
  "Timestamp": "2026-12-15T10:30:00+08:00",
  "ProtocolVersion": "1.0",
  "Payload": { "...": "事件数据，见各事件" }
}
```

| 字段 | 类型 | 必填 | 说明 |
|---|---|---|---|
| EventId | uuid | ✅ | 幂等键。同 EventId 重复投递 → 返回首次结果，不重复执行 |
| EventType | string | ✅ | 事件名（见第 3 节） |
| PosSource | string | ✅ | POS 来源标识（如门店 POS 编码） |
| StoreId | string | ✅ | 门店唯一标识（见下方权威格式） |
| Timestamp | datetime | ✅ | POS 侧事件发生时间，**仅用于排序展示**；时长计算以 KDS 接收时间为准 |
| ProtocolVersion | string | ✅ | 协议版本，当前 `1.0` |
| Payload | object | ✅ | 事件数据 |

> **StoreId 权威格式**：`type:string, minLength:1, maxLength:32` —— **门店唯一标识，任意非空字符串**（数字/字母/符号均可，不限定字符集）。必须用 JSON **string** 传递。正确：`"StoreId": "123"`、`"StoreId": "S001"`；错误：`"StoreId": 123`（JSON 数字）、`"StoreId": ""`（空串）、`null`、超 32 字符。`StoreId` 必须与 KDS 部署配置 `Kds:StoreId`（本店门店标识）**完全一致**，不一致 KDS 返回 `400 VALIDATION_FAILED`（Reason `StoreIdMismatch`）并拒收整条事件。

**严格校验**：入站 `additionalProperties: false`，POS 多发字段会被**拒收（4xx）**，不是忽略。

## 3. 入站事件（POS → KDS，17 个）

### 3.1 订单类

| 事件 | 说明 | Payload 必填字段 | 其余字段 |
|---|---|---|---|
| `Order.Create` | 新建订单（含全部明细） | `PosOrderNo, OrderType, OrderCreateTime, Tables, Lines` | `GuestCount, IsSharedTable, Remark` |
| `Order.Update` | 改单（加菜/改数量/改备注/改规格） | `PosOrderNo, Lines` | `GuestCount, Remark, Tables` |
| `Order.Cancel` | 整单取消 | `PosOrderNo` | `Reason` |
| `Order.Split` | 拆单/并台/换桌 | `PosOrderNo, Tables` | `Moves` |

**`Order.Create` 的 `Lines` 元素（DishLine）**：必填 `LineNo, DishName, Qty`；可选 `DishItemId, ItemCode, Spec, Taste, Method, Unit, QtyStep, IsGift, GiftQty, IsRush, UnitPrice, Amount, WaiterName, SourceTableId, IsComboItem, ComboNo, ComboName, ComboSeq, ComboItemTotal, SpecialFlags, Toppings`。

**`Tables` 元素（TableRef）**：必填 `TableId, TableCode`；可选 `ExternalTableId, SortOrder, AreaName`。**无桌台（快餐/外卖）**：`Tables` 可传空数组 `[]`，或传 1 项且 `TableId` 为空串 `""`（两者等价，`TableCode` 可同时为空串）。

**关键口径**：
- 一行 = 一个 POS `LineNo`，KDS **不合并同品项多行**。
- `GiftQty` 是该行 Qty 份中的赠菜份数，`0 ≤ GiftQty ≤ Qty`。
- 改单 `Order.Update` 改数量时，新 Qty 不得低于「已完成 + 已取消」份数，否则拒收。

### 3.2 明细操作类

| 事件 | 说明 | Payload 必填字段 | 其余字段 |
|---|---|---|---|
| `Item.Remove` | 退菜（按份） | `PosOrderNo, LineNo, Qty` | `Reason, CancelledAt` |
| `Item.Rename` | 临时菜改名 | `PosOrderNo, LineNo, DishName` | — |
| `Item.Notify` | 单菜级通知状态 | `PosOrderNo, LineNo, NotifyState, OccurredAt` | `NotifyFlags, Remark` |
| `Item.Void` | 报损（POS 发起，如客人退已出品菜） | `PosOrderNo, LineNo, VoidQty, OccurredAt` | `VoidReasonCode, VoidRemark` |
| `Item.SoldOut` | 沽清状态结果（POS 回执） | `Items` | `ReasonCode, Remark, RequestedFrom, ApprovedBy, PosOrderNo` |

**`Item.Notify` 的 `NotifyState`**：号段值 `0/10/20/30/40/50/60/70`（见第 5 节）。未知值 → KDS **忽略并告警，不拒收整单**。

**`Item.Void` 不变量**：`VoidQty ≤ CompletedQty − 已报损份数`（跨字段断言，越界拒收）。

### 3.3 状态标记类

| 事件 | 说明 | Payload 必填字段 | 其余字段 |
|---|---|---|---|
| `Order.Remind` | 催菜 | `PosOrderNo` | `LineNo, Count` |
| `Order.Rush` | 加急 | `PosOrderNo` | `LineNo` |
| `Order.Hold` | 等叫（整单扇出到全部非终态明细：NotifyState=30、HoldCount+1、已用时长归 0） | `PosOrderNo` | `Reason, OccurredAt` |
| `Order.Release` | 起菜/取消等叫（NotifyState=20、从 0 重新计时） | `PosOrderNo` | `OccurredAt` |

**Hold/Release 覆盖规则**：两者都到达时按 `OccurredAt` 后到者生效；`HoldCount` 只在「从非等叫进入等叫」时 +1（重复等叫不累加）。

### 3.4 基础资料同步类

| 事件 | 说明 | Payload 必填字段 | Payload 可选字段 |
|---|---|---|---|
| `Menu.Sync` | 品项/类别同步 | `Items` | `SyncMode`、**`Types`** |
| `DiningTable.Sync` | 桌台同步 | `Tables` | `SyncMode` |
| `Station.Sync` | 档口同步 | `Stations` | `SyncMode` |
| `Staff.Sync` | 员工同步 | `SyncMode, Staff` | — |

> 四个 Sync 的数组元素字段较多，精确 schema 见 `docs/Prd/schema/inbound.schema.json` 的对应 `$defs`（`MenuSync` / `DiningTableSync` / `StationSync` / `StaffSync`）。

**`SyncMode` 口径**（`Menu.Sync` / `DiningTable.Sync` / `Station.Sync` 可选、缺省 `Incremental`；`Staff.Sync` 必填）：
- `Incremental`（缺省）：只 upsert 变化项，向后兼容现状语义。
- `Full`：POS 推全量快照；KDS 先 upsert 清单内项（含 `IsDeleted=false` 复活），收尾把「本店不在清单里」的项软删（`IsDeleted=true`，不硬删，历史订单仍能解析）。
- `IsEnabled=false` 表「临时停用」，与 `IsDeleted`（删除）区分。

**`Menu.Sync.Payload.Types`（品类名称表，只增字段）**：`Types: [{ "TypeCode": "...", "TypeName": { "zh-CN": "汤品", "en-US": "Soups" } }]`
- `TypeCode` 与 `Items[].TypeCode` 同一取值域（POS `BaseDishType.TypeCode`），**逐字符一致**（不裁剪空白、不忽略大小写）；`TypeName` 为 LocalizedText 对象（键只能 `zh-CN` / `en-US` / `zh-TW`，至少一个键，值 ≤500 字符）。
- **多语言怎么给（`TypeName` 多语言口径）**：`TypeName` 是 `LocalizedText` 对象（与 `Items[].ItemName` 同一 schema `common.schema.json#/$defs/LocalizedText`），**不是纯字符串**（纯字符串 / 语言键不在三语表 / 值超 500 → 400 `VALIDATION_FAILED`）。POS 有多少种语言就带多少个键：`zh-CN` / `en-US` / `zh-TW`，**至少带 `zh-CN`**；没有的语言**省略该键**，不要发空串。**整对象替换**：KDS 按报文原样落 `DishType.TypeName`，本次没带的语言视为删除该语言 —— 要多语言就每次带全。展示解析走 PRD 07 §9.16 回退链：**当前屏 `CurrentLang` → `StoreConfig.DefaultLang` → 字典序第一非空 → 空串**；KDS 不做机器翻译（PRD 09 §11.1）。当前 POS `BaseDishType.TypeName` 只有中文单语（表上无多语言列）→ V1 实际只发 `{"zh-CN":"…"}`，英文/繁体屏回退显示中文，属预期。
- KDS 以本表覆盖 `DishType.TypeName`（按 `(StoreId, TypeCode)` upsert，**`DishType.Uid` 不变** → 档口 `IncludeTypeIds` 等引用不失效）；`TypeName` 整对象替换（不做按键合并）。
- 数组内同 `TypeCode` 重复：**后者有效名覆盖前者**；`TypeName` 全空白视为未提供（不覆盖）。
- **可选 / 向后兼容**：缺省、`Types: []`、或某 `TypeCode` 不在表里 → 该品类视为未下发名称：**新建品类回落该 TypeCode 第一条品项名**（现有行为），**已存在品类保留原名**（不报错、不新增错误码）。
- `Types[]` 里本店不存在且本次 `Items[]` 未引用的 `TypeCode` 被忽略（不新建品类）；已存在品类即使本次 `Items[]` 未引用也照样改名。
- **不在 `Items[]` 里加 `TypeName`**：入站 schema 严格（`additionalProperties:false`），多发的字段整条 400 `VALIDATION_FAILED`。

## 4. 出站回执（KDS → POS，9 个）

**投递格式**（KDS 主动 POST 到 POS 回执地址）：

```json
// 请求头：X-Idempotency-Key: <幂等键>   X-Api-Key: <密钥（若配置）>
{
  "EventType": "Item.Complete",
  "IdempotencyKey": "Item.Complete:16e36dcf...:Prep:e1b136bc...",
  "Payload": { "...": "事件数据，见下表" }
}
```

POS 侧收到后按 `X-Idempotency-Key`（或 body 里 `IdempotencyKey`）去重。HTTP 2xx 视为投递成功；非 2xx / 超时，KDS 会**指数退避重试**，超限转死信（不丢）。

| 事件 | 触发时机 | Payload 必填字段 | 其余字段 |
|---|---|---|---|
| `Item.Complete` | 某明细某工序划单完成（含部分完成） | `PosOrderNo, LineNo, Stage, CompletedQty, Qty, RemainingQty, IsFullComplete, CompletedAt` | `DetailId, GiftQty, IsGift, TerminalId, StationId, StageElapsedSeconds, ProducedSeconds, SkippedStages` |
| `Item.Cancelled` | 退菜（含部分退） | `PosOrderNo, LineNo, CancelledQty, Qty, RemainingQty, IsFullCancel, CancelledAt` | `DetailId, GiftQty, IsGift, Reason, Source` |
| `Item.Undo` | 撤销划单 | `PosOrderNo, LineNo, UndoStage, RestoredStage, OccurredAt` | `DetailId, Qty` |
| `Item.Void` | 报损（KDS 管理端发起） | `PosOrderNo, LineNo, VoidQty, VoidedAt` | `DetailId, VoidReasonCode, VoidRemark, VoidedBy` |
| `Order.Done` | 整单全部明细到终态 | `PosOrderNo, CompletedAt` | `TotalElapsedSeconds` |
| `Item.UnableToCook` | 沽清申请（厨房做不了，请 POS 处理） | `PosOrderNo, LineNo, Reason, RequestedAt` | `DetailId, RequestedBy` |
| `Item.SoldOutRequest` | 沽清申请/通知（`Mode`: `Request`=请确认 / `Notify`=我已生效请同步） | `Mode, Items` | `ReasonCode, Remark, RequestedBy, RequestedAt, PosOrderNo` |
| `Heartbeat` | 定时心跳 | `StoreId, SentAt` | `PendingOutboxCount, OldestPendingSeconds, DbHealthy` |
| `Error` | 事件处理失败 | `ErrorCode, ErrorMessage` | `EventId, TraceId` |

**关键字段口径**：
- `IsFullComplete` / `IsFullCancel` 必填，漏了 schema 报错。
- `CompletedQty` / `CancelledQty` 是**本次**完成/取消份数（不是累计）；`RemainingQty` 是剩余未完成份数。

## 5. 公共枚举

| 枚举 | 取值 |
|---|---|
| `OrderType` | `DineIn`(堂食) `Takeaway`(外带) `Pickup`(自提) |
| `Stage`（工序，出站回执用） | `Prep`(切配) `Cook`(制作) `Expo`(传菜) |
| `WorkflowStage`（全生命周期） | `Pending` `Prep` `Cook` `Expo` `Done` `Cancelled` `Void` `Closed` |
| `StageStatus` | `Waiting` `Doing` `Completed` `Skipped` |
| `NotifyState`（号段，KDS 定义 / POS 填） | `0` 未知 `10` 待叫起 `20` 已起菜 `30` 等叫 `40` 已出品 `50` 已退菜 `60` 已报损 `70` 已清理（只增不改，未知号段忽略+告警） |
| `SoldOutType` | `UntilManual`(手动恢复) `UntilTime`(到时恢复) `LimitedQty`(限量) |
| `SoldOutStatus` | `Requested` `Active` `Rejected` `Ended` |
| `MealPeriod` | `Breakfast` `Lunch` `Dinner` `LateNight` `Closed` |
| `SyncMode` | `Full`(全量快照+软删清单外项) `Incremental`(增量，缺省) |

## 6. 错误码（入站响应 / ErrorResponse）

入站处理失败返回 `ErrorResponse`（`ErrorCode` + `Message`），HTTP 状态码按语义映射（4xx 校验类 / 409 冲突类 / 5xx 内部）。

| 错误码 | 含义 |
|---|---|
| `VALIDATION_FAILED` | schema 校验失败（缺字段/多余字段/类型错） |
| `DUPLICATE_EVENT` | EventId 重复（返回首次结果） |
| `ORDER_NOT_FOUND` | 订单不存在（Update/Cancel 等找不到 PosOrderNo） |
| `DETAIL_NOT_FOUND` | 明细行不存在 |
| `DETAIL_CANCELLED` / `DETAIL_CLOSED` | 明细已取消/已关闭，不可操作 |
| `CANCEL_EXCEEDS_REMAINING` | 退菜/取消份数超过剩余可退 |
| `VOID_EXCEEDS_COMPLETED` | 报损份数超过已出品可报损 |
| `VERSION_CONFLICT` | 并发版本冲突（重传最新版本） |
| `STAGE_INVALID` | 工序不合法 |
| `ITEM_SOLDOUT` | 品项已沽清 |
| `POS_CLOCK_SKEW` | POS 时钟偏差过大 |
| `UNKNOWN_NOTIFY_STATE` | NotifyState 未知号段（忽略+告警，一般不返回此码） |
| `POS_ROLE_UNMAPPED` | POS 角色无法映射 |
| `UNDO_WINDOW_EXPIRED` | 撤销超时窗（120s） |
| `UNDO_STATE_ADVANCED` / `UNDO_ALREADY_REVERTED` / `UNDO_CONFLICT` | 撤销状态已推进/已撤销/冲突 |
| `AUTH_REQUIRED` / `AUTH_FAILED` / `FORBIDDEN` | 认证/授权 |
| `INTERNAL_ERROR` | 内部错误 |

## 7. 完整示例

### 7.1 入站：开台下单（Order.Create）

```json
{
  "EventId": "3f8c2a11-9d4e-4b6a-8c1e-7f2a3b4c5d6e",
  "EventType": "Order.Create",
  "PosSource": "SelfPos01",
  "StoreId": "123",
  "Timestamp": "2026-12-15T10:30:00+08:00",
  "ProtocolVersion": "1.0",
  "Payload": {
    "PosOrderNo": "T20261215001",
    "OrderType": "DineIn",
    "GuestCount": 4,
    "OrderCreateTime": "2026-12-15T10:30:00+08:00",
    "IsSharedTable": false,
    "Remark": { "zh-CN": "少盐" },
    "Tables": [
      { "TableId": "a1b2c3d4-0000-0000-0000-000000000000", "TableCode": "ka001", "SortOrder": 1, "AreaName": "一楼大厅" }
    ],
    "Lines": [
      { "LineNo": 1, "ItemCode": "d_kungpao", "DishName": "宫保鸡丁", "Spec": "标准", "Qty": 2, "GiftQty": 0 },
      { "LineNo": 2, "ItemCode": "d_fish", "DishName": "清蒸鲈鱼", "Qty": 1, "GiftQty": 0 }
    ]
  }
}
```

### 7.2 出站：划单完成回执（Item.Complete）

```json
{
  "EventType": "Item.Complete",
  "IdempotencyKey": "Item.Complete:16e36dcf-6789-49b9-8651-27372d496382:Prep:e1b136bc-0000-0000-0000-000000000000",
  "Payload": {
    "PosOrderNo": "T20261215001",
    "LineNo": 1,
    "DetailId": "16e36dcf-6789-49b9-8651-27372d496382",
    "Stage": "Prep",
    "CompletedQty": 1.0,
    "Qty": 2.0,
    "RemainingQty": 1.0,
    "IsFullComplete": false,
    "GiftQty": 0.0,
    "IsGift": false,
    "TerminalId": "2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a",
    "StationId": null,
    "CompletedAt": "2026-12-15T10:35:00+08:00",
    "StageElapsedSeconds": 300,
    "SkippedStages": []
  }
}
```

## 8. 联调建议

1. POS 侧先实现 `Order.Create` + 接收 `Item.Complete` 回执，跑通「下单 → 划单 → 回执」最小闭环。
2. 再补 `Order.Update`（改单）、`Item.Remove`（退菜）+ `Item.Cancelled` 回执。
3. 其余事件按需逐步接入。
4. 幂等务必做：入站同 `EventId` 重放返回首次结果；出站按 `X-Idempotency-Key` 去重。
5. 时间一律带时区偏移，否则 `POS_CLOCK_SKEW` / 校验失败。

---

## 9. 补推甄别（Backfill Screening，v1.1 新增，ProtocolVersion 仍 1.0）

> 适用：KDS 长时间停机后 POS 将 `KdsOutbox` 积压的历史事件补推给 KDS。**甄别主责在 POS**（订单终态权威方），KDS 保留归档 + `ORDER_NOT_FOUND` 兜底拒收。完整规则、伪代码、验收点见 [`docs/POS-补推甄别契约.md`](POS-补推甄别契约.md)；本节为可直接落进 POS 实现卡的规范条款。

### 9.1 作用域与分组

- **参与甄别**（按 `Payload.PosOrderNo` 归组，组键 = POS `KdsOutbox.OrderID`）：`Order.Create` / `Order.Update` / `Order.Cancel` / `Order.Split`、`Item.Remove` / `Item.Rename` / `Item.Notify` / `Item.Void`、`Order.Remind` / `Order.Rush` / `Order.Hold` / `Order.Release`。
- **不参与**（始终投递）：`Item.SoldOut`、`Menu.Sync`、`DiningTable.Sync`、`Station.Sync`、`Staff.Sync`；`OrderID` 为空/空白的行。
- 甄别在发送器**每次取到期行之后、投递之前**执行（常驻，不是仅恢复瞬间执行一次）；人工重放（死信）必须先过同一甄别。

### 9.2 订单终态判据（POS 权威；按序首个命中）

| 顺序 | 终态 | 判据（语义） |
|:-:|---|---|
| 1 | `OrderGone` | `OrderInfo` 与 `HisOrderInfo` 均无该 `PosOrderNo` |
| 2 | `OrderSettled` | 已结账（已迁 `HisOrderInfo` 或 `OrderInfo.OrderStatus = 1`） |
| 3 | `OrderCancelled` | 订单作废/整单取消（或全部已送单明细退净且订单已结束） |
| 4 | `OrderAllDispatched` | `DishStatusID=1` 且未退净的明细全部已划单（`IsHuaCai=1`；套餐子项 `IfHuaCai=1` 且主菜完成）；无此类明细同样命中 |
| 5 | `Active` | 以上均不命中 |

- `hasKdsSeen` = `EXISTS(SELECT 1 FROM KdsOutbox WHERE OrderID = :orderId AND Status = 1)`（KDS 是否已确认收到过该单）。
- `minAddTime` = 该订单本次待推集合的最早 `KdsOutbox.AddTime`。

### 9.3 决策规则（命中即停）

| 规则 | 条件 | 动作 | Outbox 归宿 / `LastError` |
|---|---|---|---|
| **R1** | `now − minAddTime > Kds:BackfillMaxAgeHours`（默认 72h） | 整单跳过 | `Status=4` / `SKIP:BackfillMaxAge` |
| **R2** | 非 R1、终态、`hasKdsSeen=false` | 整单跳过（KDS 从未见过，不补建历史单） | `Status=4` / `SKIP:<终态>` |
| **R3** | 非 R1、终态、`hasKdsSeen=true` | 收敛集 `{Order.Cancel, Item.Remove, Item.Void}` 投递；其余跳过 | 投递走正常结果；跳过 `Status=4` / `SKIP:OrderTerminalNoop` |
| **R4** | 非 R1、`Active` | 整单投递（不按明细行剔除） | 正常结果 |

- `SKIP:<终态>` ∈ `SKIP:OrderGone` / `SKIP:OrderSettled` / `SKIP:OrderCancelled` / `SKIP:OrderAllDispatched`。
- 粒度：**只有整单跳过 / 整单投递**；`Order.Create` / `Order.Update` 的 `Lines[]` 原样全量，不剔行。
- `Status=4` = **无需推送**（新增枚举值，不加列、不改索引）：不进死信告警、不自动复活、不自动重试；与 `Status=1` 同规则 30 天后清理（`Status IN (1,4)`）。

### 9.4 顺序、幂等与响应

- **同订单严格有序**：同 `OrderID` 按 `AddTime ASC, EventId ASC` 投递；存在更早的未完成行（`Status IN (0,2)`）时后序行顺延，不得跳序（`Order.Update`/`Item.Remove` 先于 `Order.Create` 到达会被 KDS `404 ORDER_NOT_FOUND` 丢掉）。
- **`EventId` 不变**：重试/回线救援/人工重放投递原始 `EventId` 与原始 `PayloadJson`；同 `EventId` 的 `PayloadJson` 一经生成不得再改（待发复用合并只在 `Status=0 AND RetryCount=0 AND LastHttpStatus IS NULL` 时允许；已尝试过的行，新增量必须新 `EventId` 新行）。
- **响应**：2xx → `Status=1`（不变）；**404 `ORDER_NOT_FOUND` → `Status=4`、`LastError=SKIP:KdsOrderNotFound`**（不重试、不进死信）；其它 4xx → `Status=3`（不变）；408/429/5xx/网络 → 退避重试，超限 `Status=3`（不变）。
- **回线补推**：连接类死信（`Status=3 AND (LastHttpStatus IS NULL OR >=500 OR IN (408,429))`）在探测 `GET {Kds:Host}/` 收到任意 HTTP 响应后批量重置为 `Status=0, RetryCount=0, NextRetryTime=now`（探测间隔 60s，超时 5s），再走 §9.3 甄别；4xx 类死信不自动复活。

### 9.5 契约常量与 POS 配置键

| 项 | 位置 | 默认 | 说明 |
|---|---|---|---|
| 补推年龄上限 | KDS 契约常量 | **72h** | 语义定死，不可放宽 |
| KDS 拒收阈值（E2） | KDS 契约常量 | **96h**（`ReceivedAt − OrderCreateTime`） | 72h + 24h 时钟宽容；超限 `Order.Create` 回 `404 ORDER_NOT_FOUND`（`Reason=OrderTooOld`） |
| 归档单号（E1） | KDS 行为 | — | `Order.Create` 命中主库已归档同 `PosOrderNo` → `404 ORDER_NOT_FOUND`（`Reason=OrderArchived`） |
| `Kds:BackfillScreenEnabled` | POS `BaseSystemConfig` | `1` | `0` 仅排障回退（不甄别、不跳过） |
| `Kds:BackfillMaxAgeHours` | POS `BaseSystemConfig` | `72` | 允许 `1..72`，>72 按 72 封顶；只可收紧 |

### 9.6 与既有条款的关系

- §3 / §4 / 第 5 节事件表与字段：**不变**。
- §6 错误码：**不新增**；`ORDER_NOT_FOUND`(404) 在补推场景作为终态信号使用；`DUPLICATE_EVENT`(200) 视为成功。
- 时间窗 < KDS `EventLog` 30 天保留 / POS `Status=1` 30 天保留 / KDS 回执 Outbox 幂等键 7 天 → 72h 内同 `EventId` 重放必命中幂等，不重复生效。
