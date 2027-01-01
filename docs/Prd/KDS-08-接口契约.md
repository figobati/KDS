# 第七部分：接口设计

## 10. 接口契约

### 10.1 接口总览

**契约方向：本文定义的接口即标准，由 KDS 制定并版本化；POS / 第三方适配器向此契约适配**（§9.0）。

标准化 **HTTP + WebSocket 混合接口**，局域网推送：

| 方向 | 通道 | 用途 |
|------|------|------|
| POS / 适配器 → Master | HTTP POST（或 MQTT，可配） | 订单新增、修改、退单、赠菜、菜品修改（临时菜改名）、桌台同步 |
| Master → POS / 适配器 | HTTP POST / MQTT（出站回执） | 菜品状态回调、整单完成、报损、心跳、错误 |
| Master ↔ 终端 | WebSocket（SignalR Hub）+ REST | 配置拉取、全量拉取、增量推送、操作提交、心跳 |
| Master → 总部 | HTTPS / MQTT | 终态订单批量上报（V1 保留能力，报表端 V2） |

**松耦合原则**：POS 不感知 KDS 内部状态，只推送事件；KDS 通过回执告知结果。
**契约纪律**：不因单个 POS 的字段习惯改动本契约；个别差异在适配器内部消化（§9.0）。

### 10.2 统一事件信封（POS ↔ KDS）

```json
{
  "EventId": "3f1c0b7e-8a2d-4c19-9f5a-6b7c8d9e0f11",
  "EventType": "Order.Create",
  "PosSource": "SelfPos01",
  "StoreId": "STORE-001",
  "Timestamp": "2026-09-30T10:30:00+08:00",
  "ProtocolVersion": "1.0",
  "Payload": {}
}
```

| 字段 | 类型 | 必填 | 说明 |
|------|------|:----:|------|
| `EventId` | Guid | 是 | **幂等键**。重复投递（同 `EventId`）直接返回首次处理结果，不重复执行 |
| `EventType` | string | 是 | 事件类型，见 §10.3 |
| `PosSource` | string | 是 | POS 来源标识 |
| `StoreId` | string | 是 | 门店标识 |
| `Timestamp` | datetimeoffset | 是 | 事件发生时间（POS 时钟，仅用于排序与展示） |
| `ProtocolVersion` | string | 是 | 协议版本，当前 `1.0` |
| `Payload` | object | 是 | 业务载荷，结构由 `EventType` 决定 |

### 10.3 入站事件（POS → KDS）

| `EventType` | 说明 | 幂等语义 |
|-------------|------|----------|
| `Order.Create` | 新建订单（含全部明细） | 同 `EventId` 幂等；同 `PosOrderNo` 且未归档时**合并/更新**而非新建；同 `PosOrderNo` 已归档（`OrderStatus=Archived`）→ `404 ORDER_NOT_FOUND`（`Reason=OrderArchived`）；`OrderCreateTime` 早于接收时刻 96h → `404 ORDER_NOT_FOUND`（`Reason=OrderTooOld`，恰 96h 归拒收侧、`>` 才拒）（v7.15） |
| `Order.Update` | 改单（加菜 / 改备注 / 改数量 / 改规格） | 明细按 `LineNo` 匹配：存在则更新（**行全量覆盖**），不存在则新增。**加菜必须用新 `LineNo`**（§4.6.1）；同 `LineNo` 增大 `Qty` 视为改数量（记 `Warning`）。**改 `Qty` 必须同时带 `GiftQty`**（覆盖语义下缺省 `GiftQty` 按兼容规则解析为 0，而非保留旧值）。**联台期间加菜同样走本事件、`PosOrderNo` 不变**（联台即同一订单，v6.98），新增行**必须带 `SourceTableId`** 指明归属桌台 |
| `Item.Remove` | 退菜（**按份**，`Payload.Qty` = 本次退份数） | 幂等键 `EventId`；`CancelledQty` 累加；超退返回 `CANCEL_EXCEEDS_REMAINING`；整行退幂等（`CancelledQty = Qty` 后重复事件忽略） |
| `Item.Rename` | 临时菜改名 | 更新 `OrderDetail.DishName`（进行中明细），历史归档不改 |
| `Order.Cancel` | 整单取消 | 非终态明细全部置 `Cancelled`；已归档明细仅日志 |
| `Order.Remind` | 催菜 | 置 `IsRemind=1` |
| `Order.Rush` | 加急 | 置 `IsRush=1` |
| `Order.Hold` | 等叫（**订单级便捷事件**） | 置 `IsHold=1`、`OrderHeader.IsHeld=1`；**扇出**到该单全部非终态明细 → `NotifyState=30`、`HoldCount+1`、**已用时长归 0**（§2.16.3，**不是"暂停"**） |
| `Order.Release` | 起菜 / 取消等叫（**订单级便捷事件**） | 置 `IsHold=0`、`IsFire=1`；**扇出**到全部非终态明细 → `NotifyState=20`、`LastFireAt=OccurredAt`、**从 0 重新计时** |
| `Order.Split` | 拆单 / 并台 / **换桌**（桌台归属变更） | **重建或删除受影响 `OrderTableRel`**，并把受影响明细改挂到新关联（同时刷新 `TableNo` / `TableSortOrder` 快照）；换桌后卡片按新关联迁移，旧卡消失 |
| `Menu.Sync` | 品项基础资料同步（含 `StagePath`、`StageStandardSeconds`；`Payload.Types[]` 可选携带品类名称表，`TypeName` 为 `LocalizedText`（键 `zh-CN`/`en-US`/`zh-TW`，按 07 §9.16 回退链解析），缺省回落该 TypeCode 首条品项名） | 按 `ItemCode` upsert；**不修改进行中订单的快照字段** |
| `DiningTable.Sync` | 桌台基础资料同步（**必须携带桌台 `Uid`**） | 按 `Uid` upsert；同步 `TableCode` / `SortOrder` / `AreaName` / 启停状态；同时刷新关联 `OrderTableRel` 的快照字段；**改桌号不触发明细重投影**（关联 UID 未变）。**v7.9 补匹配顺序**：`ExternalTableId` →（未命中则按 `TableCode` **认领**本地补录 / 自动创建的行，回填 `ExternalTableId`，`Uid` 保持不变）→ 都不命中才新建；**禁止先删后插**（否则 `TerminalConfig.TableIds` 全成死 GUID、屏静默变空，07 §9.7 关键约定 4） |
| `Station.Sync` | 档口基础资料同步 | 按 `StationCode` upsert |
| **`Item.Notify`** | **通知单状态**（单菜级，`NotifyState` 序号）——⚠️ **方向是 POS → KDS**：POS 用它告诉 KDS"这道菜已下单 / 已起菜 / 等叫 / 已出品"，**不是 KDS 告诉 POS** | 幂等键 `EventId`；按 `OccurredAt` 后到者生效；**未知序号忽略 + 告警，不拒收**（§2.16.6）。POS 不支持（`SupportsNotify=false`）时 KDS 按"`Order.Create` 即起菜"处理（`NotifyState` 恒 `20`），见 §10.9 |
| **`Item.Void`** | **报损**（POS 发起，如客人退已出品菜） | `VoidQty ≤ CompletedQty − 已报损`（`CompletedQty` = 当前阶段已划份数，`Done` 行即整行已出品份数；v7.13），超出返回 `VOID_EXCEEDS_COMPLETED`；原因序号未知归 `99` |
| **`Staff.Sync`** | **员工同步**（POS → KDS） | 按 `ExternalId`/工号 upsert；**只同步身份，绝不同步密码**；POS 删人 → 停用 + **撤销会话**（§13.11.11） |
| **`Item.SoldOut`** | **沽清状态结果**（POS → KDS） | 菜单动作非订单动作，**`PosOrderNo` 可缺省**；`Items[]` 批量；每项 `Status`：`Active`（生效）/ `Rejected`（POS 否决）/ `Ended`（已恢复）；KDS 据此清掉"申请中"或"已沽清"标记（§2.18.3） |

> **`Order.Hold` / `Order.Release` 与 `Item.Notify` 的分工（v6.81 定稿）**
> | 事件 | 粒度 | 用途 |
> |------|------|------|
> | `Order.Hold` / `Order.Release` | **订单级** | POS 的"整桌起菜 / 整桌等叫"动作，**KDS 收到后扇出到每条未完成明细** |
> | `Item.Notify` | **单菜级** | 精确控制某一道菜（§2.16） |
> **覆盖规则**：两者都到达时**按 `OccurredAt` 后到者生效**；`HoldCount` **只在"从非等叫进入等叫"时 +1**（重复等叫不累加）。

| `Heartbeat` | POS 心跳 | 不落业务表，仅更新连接状态 |

**`Order.Create` Payload 示例：**

```json
{
  "PosOrderNo": "T20260930001",
  "TableUids": ["7f1a2b3c-0000-0000-0000-000000000001"],
  "TableNo": "A05",
  "OrderType": "DineIn",
  "GuestCount": 4,
  "IsSharedTable": false,
  "OrderCreateTime": "2026-09-30T10:30:00+08:00",
  "ScheduledTime": null,
  "Remark": { "zh-CN": "客人过生日" },
  "Items": [
    {
      "LineNo": 1,
      "ItemCode": "FOOD001",
      "DishName": { "zh-CN": "宫保鸡丁", "en-US": "Kung Pao Chicken" },
      "TypeName": { "zh-CN": "热菜", "en-US": "Hot Dishes" },
      "Spec": "标准",
      "Taste": "少辣",
      "Method": "爆炒",
      "Qty": 2,
      "IsGift": false,
      "GiftQty": 0,
      "TableId": "7f1a2b3c-0000-0000-0000-000000000001",
      "SpecialFlags": ["Allergy-Peanut"],
      "Toppings": [
        { "ToppingId": "TOP001", "Name": "大肉", "Qty": 1, "Unit": "份" }
      ],
      "TargetStationIds": [],
      "IsComboItem": false,
      "ComboNo": null,
      "ComboName": null,
      "ComboSeq": null,
      "ComboItemTotal": null
    }
  ],
  "Ext": {}
}
```

> **每行明细必须带 `TableId`（堂食）**：Master 据此把明细挂到对应的 `OrderTableRel`（同 `OrderId + TableId` 复用同一条关联记录，不存在则创建）。`TableCode` 由 Master 从 `DiningTable` 取，**POS 不必传桌号字符串**。
> **只传桌号不传 `TableId` 的事件按校验失败处理**（`VALIDATION_FAILED`）——不允许"用桌号兜底匹配"，否则改桌号 / 同号桌必然错乱。
> `TargetStationIds` 为可选**指定档口**（覆盖 §2.2 反选推导结果）；为空时由 Master 按反选规则推导。
> **外卖单**：无桌台时 `TableId` 传 `Guid.Empty`（全零 GUID），**不允许传 `null`**——业务唯一键与分组键都要求它非空；挂了桌台的外卖单则传真实 `TableId`。
> **拼桌**：同桌已有进行中订单时，POS 必须显式传 `IsSharedTable = true`，否则返回 `TABLE_OCCUPIED`（防叠台）。
> **套餐（§2.12）**：POS 必须**展开成子项**，每条子项一个 `LineNo`，`Qty` **已乘套餐份数**；同一套餐的子项共享 `ComboNo` 并各带 `ComboName` / `ComboSeq` / `ComboItemTotal`；**不得推送"套餐本体行"**（Master 忽略并记 `COMBO_HEADER_IGNORED`）。
> **配菜/浇头（D18）**：配菜挂在主菜的 `Toppings[]` 上，**不独立成行**；KDS 入库合并为一条记录、**跟主菜一起流转**（划单/状态/出餐绑定）。**只跟主菜**——D3 合菜归集按主菜名归集，配菜不单独归集。POS 内部多行配菜结构由适配器收敛成 `Toppings[]`；**退配菜 = 主菜更新事件（`Order.Update`）移除对应 `ToppingId`**，不退独立行。
> **赠菜（CR-001）**：明细可选 `GiftQty`（赠菜份数，`0 ≤ GiftQty ≤ Qty`，缺省 0，不拆行不改 `LineNo` 粒度）；`IsGift` 为派生位（`IsGift ≡ GiftQty > 0`），服务端落库重算、不采信 POS 传入值。旧 POS 仅发 `IsGift=true` 不发 `GiftQty` 时按 `GiftQty=Qty`（整行赠）处理。`GiftQty` 是下单/改单快照，不随退菜/划单递减（§4.3）。

**入站处理要求（必须实现）**：

1. **幂等**：同 `EventId` 重复投递 → 返回首次结果，`EventLog.ProcessStatus = Ignored`；
2. **顺序**：同 `PosOrderNo` 事件进同一分片串行处理（§6）；跨订单并行；
3. **时钟**：一切时长以 Master `ReceivedAt` 为基准，`Timestamp` 仅用于排序；
4. **落库优先**：先写 `EventLog` 再执行业务，保证可重放；
5. **失败可重试**：业务失败返回明确错误码，POS 可安全重试（幂等保证不重复生效）；
6. **补推/重放顺序**（v7.15）：同 `PosOrderNo` 事件须按 POS 侧入队顺序到达（`Order.Create` 先于 `Order.Update` / `Item.Remove` / `Order.Cancel` 等，POS 侧见 `docs/POS-补推甄别契约.md` §5.2）；乱序会让后序事件对未建单/已归档单命中 `ORDER_NOT_FOUND`，等同丢事件。

### 10.4 出站回执（KDS → POS）

| `EventType` | 触发时机 | Payload 要点 |
|-------------|----------|--------------|
| `Item.Complete` | 某明细某阶段划单完成（含**部分完成**） | `PosOrderNo` / `LineNo` / `Stage` / **`CompletedQty`（本次份数）** / **`Qty`（整行份数）** / **`RemainingQty`**（本阶段剩余；推进那一笔恒为 0） / **`IsFullComplete`** / `TerminalId` / **`StationId`（当前阶段主档口，§2.2.1）** / `CompletedAt` / `StageElapsedSeconds` / **`GiftQty`（整行赠菜份数，可选透出）** / **`IsGift`（派生，= `GiftQty > 0`，可选透出）** / **`ToppingId`（v7.5 可选：配菜单独划时携带，见下方说明）** |
| **`Item.Cancelled`** | **仅 KDS 主动取消**（跨日清理等）；**POS 发起的退菜不回执**（v6.99） | `PosOrderNo` / `LineNo` / **`CancelledQty`（本次退数）** / **`Qty`** / **`RemainingQty`** / **`IsFullCancel`** / `Reason` / `CancelledAt` / **`GiftQty`（整行赠菜份数快照，可选透出）** / **`IsGift`（派生，可选透出）** |
| `Order.Done` | 整单全部明细到达终态 | `PosOrderNo` / `CompletedAt` / `TotalElapsedSeconds` |
| `Item.Void` | 报损 | `PosOrderNo` / `LineNo` / `Reason` |

> **`IsFullComplete` 怎么读（v6.99 补注）**：它**只表示"本次划单后该行还剩不剩份数"**——`RemainingQty = 0` → `true`，否则 `false`。**不是**"KDS 每次都宣告整单完成"。字段在 `outbound.schema.json` 中为 `required`，部分完成时也必须发，POS 不得静默丢弃（§10.9 `SupportsPartialComplete`）。同理 `IsFullCancel` 看 `RemainingQty`。

| `Heartbeat` | 定时 | `StoreId` / `SentAt` / 待发表积压数 |
| `Error` | 事件处理失败 | `EventId` / `ErrorCode` / `ErrorMessage` |
| **`Item.Undo`** | **撤销划单**（§2.19.6） | `PosOrderNo` / `LineNo` / **`UndoStage`**（被撤销的阶段）/ **`RestoredStage`**（回退到的阶段）/ `Qty` / `OccurredAt`；**越级撤销时中间跳过阶段不发事件**。⚠️ POS 不支持（`SupportsItemUndo=false`）时 **管理端 `EnableUndo` 强制禁用**（§10.9），不得单方面回退 |
| **`Item.UnableToCook`** | **沽清申请**（厨房做不了，请 POS 处理） | `PosOrderNo` / `LineNo` / `Reason` / `RequestedBy` / `RequestedAt`；**POS 收到后由服务员决定是否退菜**，KDS 不自行改数量。POS 不支持（`SupportsUnableToCook=false`）时**隐藏该按钮**（§10.9） |
| **`Item.SoldOutRequest`** | **沽清申请 / 沽清通知** | 菜单动作非订单动作，**`PosOrderNo` 可缺省**；**`Mode`**：`Request`（请 POS 确认后生效，对应 `PosConfirm`）/ `Notify`（KDS 已直接生效，请 POS 同步菜单，对应 `KdsDirect`）；`Items[]` 批量；`SoldOutType` / `LimitQty` / `EndAt` / `ReasonCode` / `RequestedBy`（§2.18.3） |

> **沽清为什么用两个事件**
> | 若合成一个 | 问题 |
> |---|---|
> | 出入站共用同名事件 | 适配器要按"我发的还是我收的"分支判断，易错 |
> | 只做出站申请、不收回执 | KDS 永远不知道"批准了还是拒了"，屏幕上的"申请中"消不掉 |
>
> **这两个事件的 `PosOrderNo` 是可选字段**——与其余入站/出站事件不同。因为沽清是**菜单动作**，不对应某一单；POS 方不要把它当成"漏填必填项"。

> ⚠️ **回执推断规则（POS 必须实现）**：KDS 在**手动流转模式（`FlowMode = Manual`，V2 实现）**下存在**越级完成**（§2.7.1 ②）；**V1 恒为 `Auto`，不存在越级完成**，POS 仍须实现该推断规则以兼容后续版本——例如制作屏直接把 `A` 状态的菜推到 `C`。此时 KDS **只发一条"当前阶段完成"**，**不补发前态回执**。
> **POS 侧约定**：**收到某阶段完成，即视为该阶段之前的所有阶段都已完成**；不得依赖逐级事件、不得因缺前态回执而判定"未完成"。这是对接验收项，写在契约测试用例中。

**`Item.Complete` 示例：**

```json
{
  "PosOrderNo": "T20260930001",
  "LineNo": 1,
  "DetailId": "a1b2c3d4-0000-0000-0000-000000000001",
  "Stage": "Cook",
  "TerminalId": "KDS-COOK-01",
  "StationId": "guid-station",
  "CompletedAt": "2026-09-30T10:35:12+08:00",
  "StagePrepSeconds": 312,
  "StageElapsedSeconds": 312
}
```

**可靠性要求（必须实现）**：

1. 回执**先落 `OutboxMessage` 再发送**（事务内），保证不丢；
2. 发送失败按 §9.14 指数退避重试，`IdempotencyKey = DetailId + Stage` 防重复；
3. 离线堆积上限（默认 10,000 条），超限告警并优先保留 `Order.Done`；
4. POS 不可达**不影响 KDS 业务**，仅积压在 Outbox。

**`ToppingId` 口径（v7.5 定案，D18 红线不变）**

| 项 | 规则 |
|---|---|
| 何时出现 | **配菜「分开显示」且可单独划**时，配菜单独划单 → `Item.Complete` 带 `ToppingId`；主菜自身的划单**不带**该字段 |
| 份数口径 | 配菜按**「份」整做整划**：`CompletedQty` 与 `Qty` **恒为 1**，**不做部分划**（配菜没有独立份数簿记，只表达"做/没做"） |
| 行粒度 | **不新增 `OrderDetail` 行、不改 `LineNo`、不单独归集**（D18/D13 红线）；`PosOrderNo` + `LineNo` 仍指向主菜那行 |
| `IsFullComplete` | 按**主菜**的 `RemainingQty` 计算，**不因配菜划单而变 `true`** |
| 兼容性 | 出站 schema **宽松**（`additionalProperties: true`），旧 POS 忽略未知字段即可；适配器须在能力表声明 `SupportsToppingComplete`（§10.9），**未声明 = 不支持 → 屏上配菜合并显示、不提供单独划单** |

### 10.5 终端 ↔ Master 接口

**SignalR Hub 地址与身份：**

```
/hub/KdsHub?terminalId=xxx&lang=en-US&deviceKey=xxx
```

> **鉴权（V1 必须）**：`deviceKey` 与 `TerminalConfig.DeviceKey` 比对，不匹配则拒绝连接（返回 `Unauthorized`）。无鉴权的局域网裸连等价于任何人可改单。

**Master → 终端 推送方法：**

| Hub 方法 | 说明 |
|----------|------|
| `OrderCreated` | 新菜品到达本屏 |
| `StageAdvanced` | 菜品推进到下一阶段（自动联动触发 / 手动划单推进） |
| `LineCompleted` | 某菜品某阶段划单 |
| **`LineReverted`** | **单行撤销成功**（v7.5）：把该行**恢复显示**到原阶段（不是移除），携带新 `Version` |
| **`BatchReverted`** | **整批撤销成功**（v7.5）：按 `BatchUid` 一次恢复整批行（整桌划撤销），**不逐条推** |
| `OrderUpdated` | 订单变更（改单 / 退菜 / 赠菜） |
| `OrderReminded` | 催菜 / 加急告警 |
| `OrderCancelled` | 订单取消 |
| `HoldChanged` | 等叫 / 起菜状态变更（携带 `NotifyState` 序号，§2.16） |
| `ConfigChanged` | 终端配置变更（带新 `ConfigVersion`，终端重载配置）。**v7.14 载荷**：`{ TerminalId, ConfigVersion, EnableScreenWindowControls }`；**v7.18** 叠加 `EnableVoice / EnableCall / CallRepeatCount / VoiceConflictPolicy`（见 §10.5.8）；**只推该终端组** `terminal:{uid:N}`（不广播其它屏） |
| **`VoicePlay`** | **〔v7.18〕屏端语音播报**（voice-screen-playback + voice-playback-conflict-policy）：只推目标屏组 `terminal:{target:uid:N}`；载荷 `{ CallLogUid, Text, Lang, AudioUrl, ContentType, DurationMs, Volume, RepeatCount, ExpireAt, ConflictPolicy }`（PascalCase；`ConflictPolicy` = 目标屏 `VoiceConflictPolicy` 归一化值 `Queue` / `Preempt`，屏端判定依据；字段级契约见 §10.5.8）。**推送方法 11 → 12** |
| `RevisionGap` | 检测到 `Revision` 跳变，终端应主动全量拉取 |

> 推送内容已按屏幕配置**预筛选**（§2.10）：只推本屏 `VisibleStages` 内的工序、本屏档口的品项；菜品名 / 备注已按当前语言解析为单字符串（§9.16）。**卡片摘要（剩余/总/开台时刻）随既有推送与 `Poll` 的 `UpsertCards` 段下发**，不单设通道方法（重复推同一个变化没有收益）。

**终端 → Master 调用：**

| Hub 方法 | Action | 说明 |
|----------|--------|------|
| `ReportAction` | `StageComplete` | 当前阶段划单 |
| **`ReportAction`** | **`StageCompleteBatch`** | **整桌划 / 多选划**（v7.5）：`Scope = Card`（整卡全部剩余行，**卡级不是可见页级**）或 `Selection`（显式 `Items[]`）；返回逐条结果 + `BatchUid` |
| `ReportAction` | `StageUndo` | **撤销一格**（`OperationUid` 定位操作记录），四条条件见 §2.19.1；**v7.5 起也可传 `BatchUid` 撤销整批**（原子：部分行不可撤则整体拒绝） |
| **`ReportAction`** | **`StageRedo`** | **重划**（v7.5）：撤销后 5 秒内重做同一行，`RedoOfOperationUid` 溯源；**= 一次正常划单**，服务端不校验 5 秒窗口 |
| GET | `/api/Terminal/{terminalId}/MyOperations?businessDate=` | **【我的划单记录】抽屉**（§2.19.4）：默认**当前营业日**全量，含**当前状态**、实时可撤销判定与不可撤销原因 |
| GET | `/api/Terminal/{terminalId}/AllOperations?businessDate=` | **综合屏专用**（§2.19.11）：只读查看**全店**当日划单记录（无撤销按钮） |
| `ReportAction` | `OrderDone` | 整单出餐 |
| `ReportAction` | `ItemNotify`（带 `NotifyState` 序号） | 通知单状态变更（等叫 / 起菜 / 出品…，§2.16.7） |

> **划单动作只有 `StageComplete`**（无 `StageAccept`）：终端不需要接单，划单即完成。

```json
{
  "Action": "StageComplete",
  "OrderId": "guid-order",
  "DetailId": "guid-detail",
  "Stage": "Cook",
  "Version": 3,
  "ClientEventId": "guid-client",
  "OccurredAt": "2026-09-30T10:35:12+08:00"
}
```

> `ClientEventId` 为**客户端幂等 ID**（离线补发去重）；`Version` 为客户端已知的明细版本号，用于乐观锁冲突检测。

**`Poll` 返回示例（三种情形）：**

```json
// a. 无变化（绝大多数轮询，响应体极小）
{ "RevChanged": false, "ServerRevision": 10241, "ServerNow": "2026-09-30T10:35:12+08:00" }

// b. 窗口内增量
{
  "RevChanged": true, "ServerRevision": 10288, "ServerNow": "...",
  "UpsertDetails": [ { "DetailId": "guid", "Version": 4, "WorkflowStage": "Cook", "StageStatus": "Completed", "...": "..." } ],
  "DeletedDetails": ["guid-detail-2"],
  "UpsertHeaders": [ { "OrderId": "guid", "Version": 2, "...": "..." } ],
  "RequiredFullSync": false
}

// c. 差异过大 / Revision 缺失 → 终端应立刻全量
{ "RevChanged": true, "ServerRevision": 10288, "RequiredFullSync": true, "ServerNow": "..." }
```

**REST 接口：**

| 方法 | 路径 | 说明 |
|------|------|------|
| POST | `/api/Terminal/Bind` | **终端首次绑定 / 重装重绑**：入参 `TerminalCode` + 管理员口令 → 返回 `TerminalId` + `DeviceKey`（终端本地保存，§5.1） |
| GET | `/api/Terminal/{terminalId}/Config` | 拉终端配置（角色、**可见工序 `VisibleStages`**、绑定档口、**显示桌台范围 `TableIds`（v7.9，缺省/空 = 不限桌台）**、视图、联动、**每工序配菜/合菜开关**、语言包、超时阈值、`ConfigVersion`、`IsEnabled`、**`EnableScreenWindowControls`（v7.14）**、**`EnableCall` / `EnableVoice` / `CurrentLang` / `CallRepeatCount` / `VoiceOutput` / `VoiceTerminalId`（v7.18）+ `VoiceConflictPolicy`（v7.18 冲突策略，归一化值）**） |
| GET | `/api/Terminal/{terminalId}/ActiveItems` | 拉当前本屏全量菜品（初始化 / 重连 / 轮询要求全量）：`?stages=Prep,Cook&include=cardSummary`（缺省 = 本屏 `VisibleStages` 全部）。返回**明细行 + `CardSummaries[]` + `Revision` + `ServerNow`** |
| GET | `/api/Terminal/{terminalId}/Poll?sinceRevision={n}` | **本机轻量轮询**（§2.10.2）：无变化只返回 `RevChanged=false`；窗口内返回增量；窗口外返回 `RequiredFullSync=true` |
| POST | `/api/Terminal/{terminalId}/Heartbeat` | 心跳：上报 `LastAppliedRevision` + `AppliedConfigVersion`；Master **只更新内存中的在线状态与已应用版本**（`LastHeartbeatAt` / `LastAppliedRevision` **不落库**，§5.1 / §9.2） |
| POST | `/api/Terminal/{terminalId}/Action` | 操作提交（含离线补发，语义同 `ReportAction`）：`Action` 枚举见下文，含 `StageCompleteBatch` / `StageRedo` / `CallTable` |
| PUT | `/api/Terminal/{terminalId}/SortMode` | **〔v7.19〕屏端窄写本屏「排序方式」（桌台模式 + 菜品模式合并形态）**（只改 `TerminalConfig.TableView_SortMode` / `ItemView_SortMode` 两列；鉴权链与 `PUT …/CardRows` 同口径 `X-Kds-DeviceKey`，未配置放行）：body 两字段**各自可选、至少一个** —— `TableView_SortMode`（5 值 `TableOrder`（默认）/ `TableCode` / `TableName` / `Area` / `WaitDuration`）、`ItemView_SortMode`（同 5 值 + `DishName`，旧别名 `TableFirst` 归一为 `TableOrder`），去空白忽略大小写归一 → 200 `TerminalConfigResponse`；两字段皆缺失 / 空白 → 400 `VALIDATION_FAILED` `Reason=SortModeRequired`，任一字段取值非法 → 400 `VALIDATION_FAILED` `Reason=SortModeInvalid`（两列都不写）；终端不存在 → 401 `UNAUTHORIZED` `TerminalNotFound`，停用 → 403 `TERMINAL_DISABLED`，`deviceKey` 不匹配 → 401 `DeviceKeyMismatch`；同值幂等（按归一侧比较）；任一列值变化写列 + `ConfigVersion + 1`（两字段同改只递增一次）→ 重载投影 → 推 `ConfigChanged`（只推本终端组），不写 `OperationLog`（详见 §10.5.8 ③-bis） |
| GET | `/api/Terminal/{terminalId}/Completed` | **【新增 v7.5】已完成查表**：`?stage=&businessDate=&mine=&keyword=&page=&pageSize=`；返回终态条目（正常完成 / 退菜 / 跨日清理）+ 总数 + **服务端实时 `Undoable`**。走 **Dapper 读路径**，仅当前营业日 |
| GET | `/api/Terminal/{terminalId}/Menu/SearchIndex` | **【新增 v7.5】拼音检索索引**：`?menuRevision=` 命中则 `304`；返回 `{ MenuRevision, Items:[{ ItemCode, Pinyin, Initials }] }`（~15 KB，会话级缓存，客户端本地匹配） |
| POST | `/api/Terminal/{terminalId}/Call` | **【新增 v7.5】叫号提交**：`{ TableId, OrderId, TableNo }` → `{ CalledAt, RenderedText, CooldownSeconds }`；写 `CallLog` + **按播报落点派发**（v7.18：`Screen` 默认 = 推 `VoicePlay` 到目标屏 + 屏端拉音频/回执；`Master` = 本机播报；§3.5.3）。响应尾字段补 `VoiceOutput` / `PlayTerminalId`（见 §10.5.8）。离线补发走 `Action=CallTable` |
| GET | `/api/Admin/Stations` | 档口列表 |
| PUT | `/api/Admin/Stations/{stationId}` | 档口配置（反选规则、超时阈值；**v7.7 起档口无角色**） |
| POST | `/api/Admin/Stations/{stationId}/MatchPreview` | **档口匹配可视化预览**（反向）：给定档口，列出它当前能接哪些品项 |
| GET | `/api/Admin/Routing/Trace?itemCode={code}` | **品项可见性追溯**（§2.11.1）：给定品项，按阶段返回命中档口、接收屏幕与规则来源 |
| GET | `/api/Admin/Routing/SelfCheck` | **路由自检**（§2.11.2）：全量扫描，返回问题清单（含严重度、影响品项数） |
| GET | `/api/Admin/Routing/Matrix?keyword=&typeIds=&stationIds=&role=&onlyAbnormal=&page=` | **全品项路由总表**（§2.11.4）：分页返回品项 × 档口三态（`Active` / `Skipped` / `None` / `ActiveNoScreen`） |
| GET | `/api/Admin/Routing/Matrix/Export` | 导出 CSV（当前筛选条件下的全量结果） |
| GET | `/api/Print/Jobs?terminalId=&max=` | **执行端领取打印任务**（E1：原子 claim + 租约 120s，`max` 默认 10 / 1–20，§16.6） |
| GET | `/api/Print/Jobs/{jobId}/Payload?terminalId=` | **【v7.16】执行端取已渲染字节流**（E2：按快照 + `RenderMode` 现场渲染，进程内 LRU 缓存；返回 `PayloadBase64` + `SuggestedChunkBytes` + `Warnings`） |
| POST | `/api/Print/Jobs/{jobId}/Result` | 执行端回执（E3）：`Success` / `Failed` + 任务级 `ErrorCode` 白名单 + 耗时；对已 `Success` 幂等 |
| POST | `/api/Terminal/{terminalId}/Print/Reprint` | **【v7.16】屏端补打**（E4：`deviceKey` 鉴权 + `EnableReprint=1`；`{ JobId, ReRender }`） |
| GET | `/api/Terminal/{terminalId}/Voice/Audio/{callLogUid}` | **〔v7.18〕屏端拉取播报音频**（voice-screen-playback §4.8）：200 二进制 `audio/wav`（`Content-Type` / `Content-Length` / `Cache-Control: no-store`）；未命中/过期/跨屏 → 404 `VOICE_AUDIO_NOT_FOUND`；鉴权链与 `PUT …/CardRows` 同口径（`X-Kds-DeviceKey`，未配置放行） |
| POST | `/api/Terminal/{terminalId}/Voice/Ack` | **〔v7.18〕屏端播报回执**（§4.9）：`{ CallLogUid, Result: "Played" \| "Failed", Error? }` → 200 `{ ErrorCode:"OK", Item:{ Accepted } }`；`Failed` 时 `Error` 落 `CallLog.ErrorMessage`（缺省 `PlayFailed`，新增码 `Preempted`）；无 pending/迟到/重复 → `Accepted=false` 不改终值 |
| GET | `/api/Admin/Print/Printers` | 打印机列表与在线状态（A1：`IsOnline` / `PendingCount` / `QueueClearedAt`） |
| POST / PUT / DELETE | `/api/Admin/Print/Printers` ／ `/api/Admin/Print/Printers/{uid}` | **【v7.16】打印机 CRUD**（A2：`CONFIG_EDIT`；`PaperWidth` 58/76/80、备打 `FallbackPrinterId`；删除引用检查 `409 PRINT_CONFIG_IN_USE`） |
| POST | `/api/Admin/Print/Printers/{id}/Test` | **打印测试页 / 连通性自检**（A3：3s TCP 探测 + 测试任务 `Trigger=Test`；`{ Reachable, PrintJobId, RenderMode, RenderModeSource, Warnings }`） |
| POST | `/api/Admin/Print/Printers/{uid}/ClearQueue` | **【v7.16】清空队列**（A4：写 `PrinterConfig.QueueClearedAt`，不删任务；body `{ Before? }`） |
| GET / POST | `/api/Admin/Print/Rules` | **【v7.16】打印规则列表 / 新建**（A5：`Stage` ∈ `Prep/Cook/Expo` 或二态门店 `*`） |
| PUT / DELETE | `/api/Admin/Print/Rules/{uid}` | **【v7.16】打印规则改 / 删**（A5：`(StationId, Stage)` 唯一；撞软删行 `RuleAlreadyExistsSoftDeleted:{uid}`） |
| GET / POST | `/api/Admin/Print/Templates` | **【v7.16】模板列表 / 新建**（A6：`BodyJson` 模板树 + 语言模式 / 字体绑定；保存同步校验并返回 `Warnings`） |
| GET / PUT / DELETE | `/api/Admin/Print/Templates/{uid}` | **【v7.16】模板详情 / 改 / 删**（A6：`Version+1`、每类默认互斥、删除引用检查 `TemplateInUse:{ruleUid}`） |
| GET | `/api/Admin/Print/Fonts` | **【v7.16】字体目录**（A7：`FontCatalog` 11 项 + 本机可用性，`Available=false` 也列出灰显） |
| POST | `/api/Admin/Print/Preview` | **模板预览**（A8：按模板 + 样例数据渲染成 PNG，不写 `PrintJob`，所见即所打） |
| GET | `/api/Admin/Print/Jobs` | 打印记录查询（A9：时间 / 状态 / 目标与执行打印机 / 终端 / 桌台 / 品项 / `PrintIndex` / 触发） |
| GET | `/api/Admin/Print/Jobs/{jobId}` | **【v7.16】打印记录详情**（A10：含 `ContentSnapshot` 全文 + 补打链 `ReprintChain`） |
| POST | `/api/Admin/Print/Jobs/{jobId}/Reprint` | **补打**（A11：新建 `PrintIndex + 1` 任务，权限 `REPRINT`；`{ ReRender }`） |
| GET | `/api/Admin/Print/SelfCheck` | 打印自检（A12：**14 项**；`Success(Item)` 信封，`Items[]` 逐实例 `{ Code, Level, Category:"Printing", Message, Refs[], DetailTotal, Truncated }`，契约见 §10.5.7 A12） |
| GET | `/api/Admin/I18n/SelfCheck` | **语言包自检**（§11.7）：各语言 key 差集、占位符不匹配、空值、无效覆盖 |
| GET | `/api/Admin/Health/SelfCheck` | **统一健康检查出口**：汇总路由 / 打印 / 语言包三类自检结果（统一 `Code` / `Level` / `Category` 模型） |
| GET | `/api/Admin/Config/Snapshot/Export` | **导出配置快照**（`ConfigSnapshot.json`，剔除 `DeviceKey` 等敏感字段，§11.7.6） |
| POST | `/api/Admin/Config/Snapshot/Import` | 导入配置快照（用于 CI / 新店复制参考配置；需冲突确认） |
| GET | `/api/Admin/Health/SelfCheck/Report` | 导出自检报告（CSV / PDF，供现场签收留档） |
| GET | `/api/Admin/Outbox/Stats` | **Outbox 监控**：按状态/目标分组计数 + 最老滞留时长（§9.14.1） |
| POST | `/api/Admin/Outbox/Replay` | **死信批量重放**（筛选条件 → 重置为 `Pending`，上限 500 条/次） |
| POST | `/api/Admin/Outbox/{id}/Close` | 单条死信人工关闭（置 `Sent` 并记原因） |
| GET | `/api/Admin/Reports/Daily?from=&to=&dim=` | **运营报表查询**：当日走明细实时算，历史查 `DailyStoreStat` / `DailyDimStat`（§13.6.3） |
| GET | `/api/Admin/Archive/List` | 归档文件列表（按月，含日期区间、行数、大小） |
| GET | `/api/Admin/Archive/Query?posOrderNo=` | **历史查询**：自动挂载对应月份归档库（只读 ATTACH）按单号 / 桌台检索 |
| POST | `/api/Admin/Archive/Export` | 按日期区间导出归档数据（CSV / NDJSON，供财务核对） |
| GET | `/api/Admin/Hq/Stats` | **云端上报统计**（§14.2.8）：待传/成功/失败/死信、最老滞留、能力协商结果 |
| POST | `/api/Admin/Hq/Test` | 测试云端连通性 + 能力协商（配置页"测试连通性"按钮） |
| POST | `/api/Admin/Hq/Resend` | 手动补传（按日期区间 / 数据类型，上限 1,000 条/次） |
| GET | `/api/Admin/Reports/Dashboard` | **报表首页聚合**：KPI（出品/退单/催单/超时）+ 较前 7 营业日对比 + 4 个 Top10 榜单（§13.6.7） |
| GET | `/api/Admin/Reports/Details?type=&from=&to=&mealPeriod=&keyword=&page=&export=` | **五类明细表**（`Cancel` / `Remind` / `Timeout` / **`Void`（报损）** / 通用），含**全量合计行**、跨归档自动切换、`export=csv` 全量导出 |
| GET | `/api/Admin/VoiceTemplates` | **语音模板列表**（§3.5.4）：按场景 × 语言，含内置默认值 |
| PUT | `/api/Admin/VoiceTemplates/{kind}/{lang}` | 保存模板（**强校验变量白名单**，超 60 字仅警告） |
| POST | `/api/Admin/VoiceTemplates/Preview` | **试播**：样例数据渲染 + 可选实际出声，不落库 |
| GET | `/api/Admin/CrossDay/List?mode=Open\|Closed` | **跨营业日未完成清单**（§2.14.4）：按挂的天数排序 |
| POST | `/api/Admin/CrossDay/Close` | 批量清理（置 `Closed` + 记原因 + 回执 POS `Item.Cancelled`） |
| POST | `/api/Admin/CrossDay/Resume` | **恢复**被清理的明细回原阶段（误清兜底，不物理删除） |
| GET / PUT | `/api/Admin/Items/{itemUid}/StagePath` | 查询 / 设置品项流转路径 |
| POST | `/api/Admin/Items/BatchStagePath` | 批量设置品项流转路径（按品类） |
| GET / PUT | `/api/Admin/Terminals/{terminalId}` | 终端配置读写 |
| GET / PUT | `/api/Admin/StoreConfig` | 门店配置读写（流转双开关等） |
| GET | `/api/Admin/Health` | 健康检查（DB / Outbox 积压 / 连接数） |
| GET | `/api/Admin/Logs` | 操作日志 / 事件日志查询 |

**`Config` 返回示例：**

```json
{
  "TerminalId": "guid-terminal",
  // v7.7：显示偏好 9 项（行列数 / 字号 / 主题 / 显示样式 / 桌台卡菜名行数 / 赠菜徽标）已下放终端本地，
  // 不由 Config 下发、也不上报（06 §5.1.1、07 附录 9A.5）；其余视图类字段（排序 / 明细策略 / 分页）仍由 Master 下发
  "TerminalType": "Station",
  "Role": "Cook",
  "StationIds": ["guid-station-1", "guid-station-2"],
  "TableIds": ["guid-table-1", "guid-table-2"],   // v7.9：屏绑桌台范围；**缺省或空数组 = 不限桌台**（全店），
                                                  // 与 StationIds 语义相反（空 = 不绑任何档口）；判定口径见 03 §2.11.5
  "BaseGroupMode": "TableMode",
  "DefaultView": "BaseGroupView",
  "ItemView_SortMode": "TableFirst",
  "SingleView_SortMode": "WaitDuration",
  "SingleView_HideCancelled": false,
  "Merge_DiffOrder": true,
  "Merge_DiffFlavor": true,
  "Merge_DineInTakeaway": true,
  "Merge_ComboAndNormal": true,
  "Merge_Timeout": true,
  "Merge_Rush": true,
  "Merge_Hold": true,
  "Merge_LinkedTable": false,
  "Merge_LinkedTable_CrossArea": false,
  "VisibleStages": ["Prep", "Cook"],          // v7.5：本屏可见工序；空数组/缺省 = 按 Role 推导
  "Merge_Topping_Prep": false,                // v7.5：配菜 0=分开(可单独划) / 1=合并(随主菜)
  "Merge_Topping_Cook": false,
  "Merge_Topping_Expo": true,
  "MergeRuleByStage": {                        // v7.5：每工序合菜设置覆盖；缺省 = 共用上方 7 项 Merge_*
    "Prep": { "Merge_DiffOrder": true, "Merge_DiffFlavor": true, "Merge_DineInTakeaway": true,
              "Merge_ComboAndNormal": true, "Merge_Timeout": true, "Merge_Rush": true, "Merge_Hold": true },
    "Cook": { "Merge_DiffOrder": true, "Merge_DiffFlavor": false, "Merge_DineInTakeaway": true,
              "Merge_ComboAndNormal": true, "Merge_Timeout": true, "Merge_Rush": true, "Merge_Hold": true }
  },
  "ItemView_DetailMode": "SinglePortion",
  "ItemView_SortMode": "TableOrder",     // v7.19：菜品模式（合并形态）排序（合并卡 + 右栏同口径）6 值 TableOrder（默认）/ TableCode / TableName / Area / WaitDuration / DishName；旧别名 TableFirst 归一为 TableOrder；屏端可经 PUT …/SortMode 窄写
  "TableView_SortMode": "TableOrder",   // v7.19：桌台模式排序 5 值 TableOrder（按桌台排序号，默认）/ TableCode / TableName / Area / WaitDuration（按等待时长倒序）；屏端可经 PUT …/SortMode 窄写
  "EnableOperate": true,
  "EnableVoice": true,
  "EnableCall": true,                    // v7.18：【叫号】按钮与 /Call 端点开关（false → 403 EnableCallDisabled）
  "CallRepeatCount": 1,                  // v7.18：本屏作为播报落点的重复次数（1~5；实际值随 VoicePlay 下发）
  "VoiceOutput": "Screen",               // v7.18：门店播报落点模式（Screen / Master；界面提示用）
  "VoiceTerminalId": null,               // v7.18：指定播报屏 Uid（null = 跟随发起屏）
  "VoiceConflictPolicy": "Queue",        // v7.18：本屏冲突策略归一化值（Queue / Preempt；回显/排查，屏端判定看 VoicePlay.ConflictPolicy）
  "EnableWorkflowState": true,
  "FlowMode": "Auto",                  // Auto（V1 唯一）/ Manual（设计保留，V2）
  "CurrentLang": "en-US",
  "ConfigVersion": 7,
  "EnableScreenWindowControls": false,   // v7.14：该屏顶栏是否显示「最小化 / 关闭」窗口按钮（屏级独立，默认 false = kiosk 固定屏）；仅 Kds.App 作业屏壳生效
  "UiPack": { "NewOrder": "New Order", "Complete": "Complete" },
  "TotalTimeoutSeconds": 1200,
  "WarnRatio": 0.8,
  "Sync": {
    "PollingIntervalSeconds": 15,
    "PushSilenceSeconds": 30,
    "DataStaleSeconds": 90,
    "RevisionHistorySize": 300,
    "ServerRevision": 10241
  }
}
```

#### 10.5.1 `DetailRow`（`ActiveItems` / `Poll` 的明细 DTO，v7.5 定稿字段）

| 字段 | 类型 | 必填 | 说明 | v7.5 |
|---|---|:-:|---|:-:|
| `DetailId` | Guid | 是 | 划单主键 | |
| `OrderId` | Guid | 是 | | |
| `TableId` | Guid | 是 | 分组键成分 | |
| `TableNo` | string | 是 | 显示快照（联台拼接 `A05,A06`） | |
| `TableName` / `AreaName` | string? | 否 | 桌台展示名 / 区域名（`TableName` 为**已解析的主语言展示名**，原为多语言 JSON 原文，v7.19 修复；外卖单为空） | v7.19 |
| `CardKey` | string | 是 | **服务端预拼的分组键**（`ZT:{OrderId}:{TableId}` / `G:{OrderId}` / `MK:{MergeKey}`） | ✔ |
| `MergeKey` | object | 是 | **按工序各一份**：`{ "Prep": "...", "Cook": "...", "Expo": "..." }`（只含 `VisibleStages` 内的工序） | ✔ 结构变 |
| `LineNo` | int | 是 | | |
| `DishName` | string | 是 | 按屏 `CurrentLang` **已解析为单串** | |
| `Spec` / `Taste` / `Method` / `DishNote` | string? | 否 | 规格 / 口味 / 做法 / 菜品备注 | |
| `Qty` / `CompletedQty` / `CancelledQty` / `RemainingQty` | decimal | 是 | 份数四件套（`CompletedQty` = 当前阶段已划份数；`RemainingQty` = 当前阶段待划份数 = `Qty − CancelledQty − CompletedQty`，v7.13） | |
| `QtyStep` / `Unit` | decimal / string | 是 | 步长与单位（部分划校验、显示） | |
| `WorkflowStage` | Enum | 是 | 8 态 | |
| `StagePath` | string | 是 | 快照（判断"是不是最后一站"） | |
| **`IsTimeout`** | bool | 是 | **超时判定（v7.20 实时化）**：服务端在 `ActiveItems` / `Poll` / 推送（`DetailRow`）**每次响应时按请求时刻**用 `TimeoutPolicy.Evaluate(…, TotalTimeoutSeconds, StoreConfig.WarnRatio, now)` 现算——与 `SnapshotLoader` 同一套输入、同一公式，**不是快照加载时冻结的值**；`ProducedAt` 定格后沿用定格判定；等叫（`IsHold`）不计时 | v7.20 |
| **`IsWarn`** | bool | 是 | **预警判定（v7.20 新增）**：同一 `TimeoutPolicy.Evaluate` 现算；边界 = 已用总时长 **≥** `TotalTimeoutSeconds × StoreConfig.WarnRatio`（默认 0.8）；已超时行两字段可同为 `true`；客户端只信这两个字段，**不再自行按 0.75 等写死比例推算** | v7.20 |
| `ProducedAt` | datetimeoffset? | 否 | 非空 = 定格，不再变红 | |
| `IsRemind` / `RemindCount` / `IsRush` / `IsHold` / `IsFire` / `IsGift` / `GiftQty` | — | 是 | 徽标与筛选 | |
| **`IsAdded`** | bool | 是 | 加菜（来自 `OrderDetail.IsAdded`，落库位） | ✔ |
| `IsComboItem` / `ComboNo` / `ComboName` / `ComboSeq` | — | 否 | 标注只用 `ComboName`；`ComboSeq` **仅组内排序**，上屏不渲染 `Seq/Total` | |
| `Toppings[]` | array | 否 | `{ ToppingId, Name, Qty, Unit }` | |
| **`SideRender`** | Enum | 是 | `Hidden`（合并到父行）/ `OwnRow`（分开展示）——**由 Master 按当前工序的 `Merge_Topping_*` 算好**，客户端不再实现一遍开关矩阵 | ✔ |
| **`LastBumpStage` / `LastBumpTerminalId` / `LastBumpOperator` / `LastBumpAt`** | — | 否 | 「只看本机完成」与 5 秒重划窗口所需（零查询，直接来自推送） | ✔ |
| `Version` | int | 是 | 乐观锁 | |
| `IsCrossDay` / `CrossDayDays` | bool / int | 是 | 跨日标记 | |
| **`TableSortOrder`** | int? | 否 | **桌台排序号快照**（v7.19）：堂食 = `DiningTable.SortOrder`（无桌台主数据时回落 `OrderDetail.TableSortOrder` 快照）；外卖单（`TableId` 为空）/ 无桌台 = `null`；客户端排序按升序、`null` 排最后 | v7.19 |
| **`Warnings`** | string[] | 是 | **〔v7.23〕行级告警码**：空数组 = 正常。V1 取值只有 `["STAGE_NO_STATION"]`（三态门店且该行命中档口集合为空时）；二态门店恒 `[]`；`ActiveItems` / `Poll` / 推送三处同值（同一 `DisplayQueryService.ToDto`），客户端不得自行反推 | v7.23 |

> **体积与取舍**：~40 字段 × 300 行 ≈ 120–150 KB/全量，只在启动 / 重连 / `Revision` 越窗时发生。若实测超 200 KB，优先砍 `CardKey`（客户端可拼）与 `StagePath`（可走配置映射），**不要砍 `IsTimeout`/`IsWarn`**——砍了颜色与筛选计数就没有服务端口径。
>
> **v7.20 口径变更**：原 `WarnAt` / `TimeoutAt` **两个绝对时刻字段不再下发**（DTO 不提供）；超时/预警判定改由服务端在每次响应现算并发 `IsTimeout` / `IsWarn`，屏端按已有轮询（8s）与推送刷新即可在到点后变色。

#### 10.5.2 `CardSummary`（卡片摘要，`include=cardSummary`）

| 字段 | 类型 | 说明 |
|---|---|---|
| `CardKey` | string | 与 `DetailRow.CardKey` 同源 |
| `PendingCount` | int | **剩余**（本工序、本卡） |
| `TotalCount` | int | **总**（本营业日该卡全部明细行，含已推进到下游的） |
| `DoneCount` | int | 已完成（本工序） |
| `GuestCount` | int? | 人数 |
| `OpenedAt` | datetimeoffset? | 开台时刻（用餐时长起点，来自 `OrderTableRel.OpenedAt`） |
| `OrderNote` | string? | 整单备注（单语已解析） |
| `TableNo` / `OrderTail` | string | 联台/拼桌时的标题与订单尾号 |

> **为什么不让客户端算 `TotalCount`**：客户端只持有本工序待处理行，**看不到已推进到下游的行**，算不出"总"；要么全量推（违反红线 1），要么推摘要（一次算、多次用）。

#### 10.5.3 `Action` 枚举（v7.5 扩容后）

| Action | 用途 | v7.5 |
|---|---|:-:|
| `StageComplete` | 单行划单（含部分份数） | 既有 |
| **`StageCompleteBatch`** | 整桌划 / 多选划（带 `Scope` + `Items`） | **新增** |
| `StageUndo` | 撤销单行（`OperationUid`）或整批（`BatchUid`） | 既有（扩参数） |
| **`StageRedo`** | 重划（撤销后 5 秒内重做） | **新增** |
| `OrderDone` | 整单出餐 | 既有 |
| `ItemNotify` | 通知单状态变更（带 `NotifyState`） | 既有 |
| `ItemVoid` / `ItemUnableToCook` | 报损 / 沽清申请 | 既有 |
| **`CallTable`** | 叫号（离线补发通道；在线走 `POST /Call`） | **新增** |

> **二态模式（`EnableWorkflowState = false`）的划单口径（v7.13 补齐）**：划单 = **`Action = StageComplete` + `Stage` 不传（`null` / 缺省）**，此为**合法请求**，服务端直接把该行置 `Done`（二态：待出 → 已划单，03 §2.15 / 01 D4），不产生任何工序推进、不写 `OrderDetailStageLog`。**若此时仍带 `Stage`（Prep/Cook/Expo）→ 返回 `WORKFLOW_DISABLED`（409）**，屏上按该码降级为不带 `Stage` 重提（不是错误提示，是模式不符）。`StageCompleteBatch` / `StageUndo` / `StageRedo` 同理：二态下 `Stage` 一律缺省。

#### 10.5.4 整桌划 / 撤销 / 重划的请求-响应（v7.5）

```json
// ① 整桌划（卡级）
{ "Action": "StageCompleteBatch",
  "Scope": "Card",                          // Card（整卡全部剩余行）| Selection（显式 Items）
  "CardKey": "ZT:8f2e...:7f1a...",
  "Stage": "Prep",
  "Items": [ { "DetailId": "a1b2...", "Qty": 2, "Version": 3 } ],   // Scope=Selection 时必填
  "ClientEventId": "9c0f...",               // 整批幂等键
  "OccurredAt": "2026-11-20T18:02:11+08:00" }

// 响应
{ "BatchUid": "b7d1...",
  "Results": [ { "DetailId": "a1b2...", "Qty": 2, "Success": true, "Warnings": ["STAGE_NO_STATION"] },
               { "DetailId": "a1b3...", "Qty": 1, "Success": false,
                 "ErrorCode": "VERSION_CONFLICT", "ErrorMessage": "已被制作屏推进", "Warnings": [] } ] }

// ② 撤销整批 / 单行
{ "Action": "StageUndo", "BatchUid": "b7d1...", "ClientEventId": "...", "OccurredAt": "..." }
{ "Action": "StageUndo", "OperationUid": "c1d2...", "ClientEventId": "...", "OccurredAt": "..." }
// 撤销响应
{ "Success": true, "RestoredStage": "Prep", "RevertedOperationUids": ["c1d2..."] }

// ③ 重划（= 一次正常划单 + 溯源）
{ "Action": "StageRedo", "RedoOfOperationUid": "c1d2...",
  "DetailId": "a1b2...", "Qty": 2, "Version": 4, "ClientEventId": "...", "OccurredAt": "..." }
```

| 规则 | 内容 |
|---|---|
| **`Scope=Card` 语义** | **该卡该工序的全部 `RemainingQty > 0` 行**，**不是"当前可见页"**——卡内分页时可见 3 行、实际 28 行，用户点【整桌划】要的是整桌 |
| **谁展开 `Items`** | `Scope=Card` 由**服务端展开**（不受客户端视图差异影响，天然覆盖不可见行）；`Scope=Selection` 用客户端传入的 `Items[]` |
| **逐条结果** | 批量**逐条乐观锁**：部分行失败不回滚已成功的行（划单是"能做几道做几道"）；返回 `Results[]` 让屏上只把失败项标红 |
| **整批撤销是原子的** | 批次内**任一行**不满足 §2.19.1 四条 → **整体拒绝**（`BATCH_UNDO_PARTIAL_BLOCKED`），**不做部分回滚**。"半张桌回来"比"撤不了"更危险 |
| **5 秒窗口** | 只是 UI 门槛（按钮是否可点）。**服务端不记 deadline、不跑定时器、不校验窗口**；重划按正常划单全量校验（无豁免） |
| **广播** | 撤销成功推 `LineReverted`（单行）/ `BatchReverted`（整批），让其它屏把行**恢复显示** |
| **`Warnings`（v7.23）** | `BatchItemResult` 逐条尾 + `Warnings: string[]`（空数组 = 正常）。**降级不是失败**：`Success` 仍 `true`、`ErrorCode` / `ErrorMessage` 仍 `null`；失败行 `Warnings` 为 `[]`（见 §10.5.9） |

#### 10.5.5 `Completed` 响应（v7.5 新接口）

```json
{ "BusinessDate": "2026-11-20", "Total": 237, "Page": 1, "PageSize": 50,
  "Items": [ { "DetailId": "…", "TableNo": "A05", "DishName": "宫保鸡丁",
               "Qty": 2, "CompletedQty": 2,
               "TerminalMark": "Done",              // Done | Cancelled | Closed
               "CancelReason": "客人不要了", "CancelAt": "…", "CancelBy": "…",
               "CompletedAt": "18:02:11",
               "Undoable": true, "UndoBlockedReason": null,
               "DoneByOperator": "张师傅", "DoneByTerminalId": "…" } ] }
```

| 规则 | 内容 |
|---|---|
| **分页大小** | **按屏幕分辨率高度计算**（客户端按实测行高算 `pageSize` 后传入），**不是固定 50/页**；服务端仍兜底上限 **200** |
| **范围** | **仅当前营业日**（`businessDate` 必带，客户端**不得用本机日期**——时钟漂移会让跨日数据串台） |
| **`mine=1`** | 只看本机完成（按 `LastBumpTerminalId = 本屏` 过滤），对应 04 §3.5.2a「只看本机完成」 |
| **`Undoable`** | **服务端实时算**四条条件（03 §2.19.1），**不得沿用写入时的 `IsUndoable`** |
| **`TerminalMark`** | 区分正常完成 / 退菜 / 跨日清理（D14 要求退菜有独立终止标记） |
| **半退行** | 同一明细可能出现两条：`退 N 份` + `完成 M 份`（按 `DetailId + 终态类型` 聚合） |

#### 10.5.6 两条"不做"（写死，防止实现自行加接口）

| 不做 | 原因 |
|---|---|
| ❌ **明细弹窗不查接口** | 弹窗所需字段必须已在 `DetailRow` 里（02 §2.3.6 零请求）。做成接口 → 300 行 × 20 屏的点击变 QPS 尖峰，且离线态看不了 |
| ❌ **搜索不做服务端接口** | 拼音索引会话级下发 + 客户端本地匹配：离线可用、零 QPS、算法单一来源（06 §5.2）。`GET /Search?q=` 每键一次 HTTP，20 屏 × 5 键/秒 = 100 QPS 打同一进程 |

#### 10.5.7 打印子系统端点契约（v7.16，设计 `docs/Design/print-subsystem.md` §9.5–§9.7）

> 执行端 E1–E4 鉴权 `X-Kds-DeviceKey`（或 query `deviceKey`）；管理端 A1–A12 写端点需会话 + `X-Kds-Request: 1`，权限点见各条（打印机 / 规则 / 模板 / 清空队列 / 测试页 = `CONFIG_EDIT`；补打 = `REPRINT`；查询 / 预览 / 自检 / 字体 = 有效管理端会话）。写成功统一 `AdminWriteResponse<T>` = `{ "ErrorCode": "OK", "Item": T }`。

**E1 `GET /api/Print/Jobs?terminalId={guid}&max={n}`**：只领 `ExecutorTerminalId = terminalId` 的任务；过滤 `BusyKey` 已占用的打印机；`QueueClearedAt` 命中就地 `Cancelled`；`max` 默认 10 / 1–20；领到 → `Status=Printing, LeaseUntil=now+120s`。响应 `{ ErrorCode, ServerNow, Jobs: [ { JobId, PrinterId, PrinterName, PaperWidth, RenderMode, RenderModeSource, ContentType, TotalBytes, SuggestedChunkBytes, LeaseUntil, PrintIndex, PayloadPath } ] }`（空队列 200 + 空 `Jobs`）。

**E2 `GET /api/Print/Jobs/{jobId}/Payload?terminalId={guid}`**
- 校验 `job.ExecutorTerminalId == terminalId && job.Status == 'Printing'`，否则 `409 PRINT_JOB_STATE_INVALID`（`Reason=NotClaimedByTerminal`）/ `404 PRINT_JOB_NOT_FOUND`；`LeaseUntil < now` → `409` `Reason=LeaseExpired`。
- 渲染：按快照 + `Job.RenderMode` 现场渲染（进程内 LRU 缓存，key = `JobUid:RetryCount:LastPrinterId`，重试不重渲）；页首备打提示行 `print.banner.fallback`；页脚 `PrintIndex>1` 补打标识行 `print.footer.reprint`（`Args={n}`；测试页 `PrintIndex=1` 不写补打标识）。
- 响应：`{ ErrorCode, JobId, RenderMode, ContentType, WidthDots, TotalRows, TotalBytes, SuggestedChunkBytes, PayloadBase64, Warnings[] }`；`ContentType` = `RasterGsv0`（`GS v 0` 分带 + 末尾 `ESC d 4`）｜`EscPosStream`；终端按 `SuggestedChunkBytes` 分块写入端口（`Network→4096` / `Usb→1024` / `Bluetooth→512`）。

**E3 `POST /api/Print/Jobs/{jobId}/Result`**
- 请求 `{ TerminalId, Success, ErrorCode, ErrorMessage, ElapsedMs }`；`Success=false` 时 `ErrorCode` 必填且 ∈ 任务级白名单（见 §10.6 补注；白名单外归一 `UNKNOWN`），`ErrorMessage` ≤500 字符截断。
- 响应：`{ ErrorCode:"OK", JobId, Status:"Success", FinishedAt }` 或 `{ ErrorCode:"OK", JobId, Status:"Failed", RetryCount, NextRetryAt }`（`NextRetryAt` = `UpdatedAt + Backoff`）。
- 幂等：已 `Success` 重复回执 → `200 { ErrorCode:"OK", Status:"Success", Idempotent:true }` 不改库；已 `DeadLetter` / `Cancelled` → `409 PRINT_JOB_STATE_INVALID` `Reason=StatusNotPrintable`。

**E4 `POST /api/Terminal/{terminalId}/Print/Reprint`**
- 校验 `TerminalConfig.IsEnabled && EnableReprint == true`，否则 `403 TERMINAL_NOT_ALLOWED` `Reason=EnableReprintDisabled`（综合屏默认 0 → 不渲染补打入口）。
- 请求 `{ JobId, ReRender }`（缺省 false）；语义同 A11（不经管理端会话、不要求 `REPRINT` 权限点；`OperatorName` 取 `TerminalConfig.StaffName`；仅允许补打 `Status ∈ {Success, Failed, DeadLetter, Cancelled}`）；返回 `{ ErrorCode:"OK", Item: PrintJobDto }`。
- 错误：`404 PRINT_JOB_NOT_FOUND`；`409 PRINT_JOB_STATE_INVALID` `Reason=StatusNotPrintable`（仍在 `Pending`/`Printing`）；`400 VALIDATION_FAILED`。

**A1 `GET /api/Admin/Print/Printers`**：`{ ErrorCode:"OK", Total, Items: [ { Uid, PrinterName, Model, ConnectionType, PrinterHost, PrinterPort, ExecutorTerminalId, OwnerStationId, PaperWidth, Encoding, RenderMode, FallbackPrinterId, IsEnabled, IsOnline, QueueClearedAt, LastSeenAt, PendingCount, CreatedAt, UpdatedAt } ] }`。`IsOnline`：`Network` = 最近 60s 内 TCP 探测成功（后台每 30s 探测，`LastSeenAt` 落库 ≤1 次/分钟）；`Usb`/`Bluetooth` = 执行终端在线（内存投影）。

**A2 `POST /api/Admin/Print/Printers` / `PUT /api/Admin/Print/Printers/{uid}` / `DELETE /api/Admin/Print/Printers/{uid}`**
- Body：`{ PrinterName, Model?, ConnectionType, PrinterHost?, PrinterPort?, ExecutorTerminalId?, OwnerStationId?, PaperWidth, Encoding?, RenderMode?, FallbackPrinterId?, IsEnabled }`。
- 校验（`400 VALIDATION_FAILED` + `Reason`）：`PrinterNameRequired`（空/超 200）、`ConnectionTypeInvalid`、`PrinterHostRequired`/`PrinterHostInvalid`（`Network`）、`ExecutorTerminalMustBeNull`（`Network` 带执行终端）、`ExecutorTerminalRequired`/`TerminalNotFound:{uid}`（`Usb/Bluetooth`）、`PrinterPortInvalid`（1–65535，缺省 9100）、`PaperWidthInvalid`（`Mm58/Mm76/Mm80`）、`RenderModeInvalid`（`Image/EscPos`）、`EncodingNotSupported`（传且 ≠ GB18030；服务端恒写 GB18030）、`FallbackPrinterInvalid`/`PrinterNotFound:{uid}`/`FallbackCycle`（备打 = 自身 / 不存在 / 成环）、`FallbackConnectionTypeMismatch`（备打 `ConnectionType` ≠ 本机，V1 备打限同类型）、`StationNotFound:{uid}`。`Usb`/`Bluetooth` 时 `PrinterName` 为 **Windows 打印队列名**（不另设列）。
- `DELETE`（软删 `IsDeleted=1, IsEnabled=0`）：被启用 `PrintRule.PrinterId` 引用 → `409 PRINT_CONFIG_IN_USE` `Reason=PrinterInUse:{ruleUid}`；被他机 `FallbackPrinterId` 引用 → `409` `Reason=PrinterIsFallbackOf:{printerUid}`；存在 `Pending/Printing` 任务 → `409` `Reason=PrinterHasActiveJobs`。**不删 `PrintJob`**。返回 A1 单条结构。

**A3 `POST /api/Admin/Print/Printers/{uid}/Test`**：`uid` 存在且启用；`Network` → 3s TCP 探测，不通 `409 PRINTER_UNREACHABLE`；通 → 生成测试任务（`Trigger=Test`，快照 = 内置测试数据 + `print.test.sample`，`PaperWidth` 取打印机，`RenderMode` 按 §16.5 裁决）并由 Master 直发；`Usb/Bluetooth` → 测试任务进该终端队列（`Pending`）。响应 `{ ErrorCode:"OK", Reachable, PrintJobId, RenderMode, RenderModeSource, Warnings[] }`；`PrintIndex=1` 不写补打标识。本地机（`Usb`/`Bluetooth`）`Reachable=true` 仅表示测试任务已入队（不探测），结果由 UI 用 `PrintJobId` 轮询 A10 查看。

**A4 `POST /api/Admin/Print/Printers/{uid}/ClearQueue`**：body 可空 / `{}` / `{ Before }`（缺省 = 服务器 now 秒级；`Before > now` → `400 VALIDATION_FAILED` `Reason=BeforeInFuture`；同值幂等）；写 `PrinterConfig.QueueClearedAt`，**不删任务**，`Cancelled` 在下次 claim 时惰性生效（在途 `Printing` 不受影响）。响应 `{ PrinterUid, QueueClearedAt, AffectedPendingCount }`（此刻 `Pending && CreatedAt < QueueClearedAt` 的条数，仅展示）。

**A5 `GET/POST /api/Admin/Print/Rules`、`PUT/DELETE /api/Admin/Print/Rules/{uid}`**：body `{ StationId, Stage, Trigger, TemplateId, PrinterId, Copies, IsEnabled }`；`Stage` ∈ `Prep/Cook/Expo`（`EnableWorkflowState=true`）或 `*`（`false` 二态门店；混用 → `400 VALIDATION_FAILED` `Reason=StageModeMismatch`）；`Trigger` ∈ 6 值，`Trigger=None` 时 `TemplateId/PrinterId` 必须为空（`TriggerNoneMustBeEmpty`）；`Trigger != None && IsEnabled` ⇒ `TemplateId` + `PrinterId` 必填且存在未删启用（`TemplateRequired`/`TemplateNotFound:{uid}`/`PrinterRequired`/`PrinterNotFound:{uid}`）；同 `(StationId, Stage)` 冲突 → `400` `Reason=RuleAlreadyExists`；撞软删行 → `Reason=RuleAlreadyExistsSoftDeleted:{uid}`（V1 不复活）；`Copies` 只接受 1（`CopiesNotSupported`）。返回 `{ ErrorCode, Item: RuleDto }`（含 `StationName`/`TemplateName`/`PrinterName`）。

**A6 `GET /api/Admin/Print/Templates`、`GET /api/Admin/Print/Templates/{uid}`、`POST/PUT/DELETE`**
- 列表项：`{ Uid, TemplateName, TemplateKind, TasteLayout, LangMode, PrimaryLang, SecondaryLang, DualLayout, FontBindingsJson, Version, IsDefault, UpdatedAt }`；详情多 `BodyJson` + `Variables[]` + `Warnings[]`（+ `CreatedAt`）。
- 写 body：`{ TemplateName, TemplateKind, TasteLayout, LangMode?, PrimaryLang?, SecondaryLang?, DualLayout?, FontBindingsJson?, BodyJson, IsDefault }`；校验见 12 号 §16.5（保存期 9 条：`BodyJson` 结构/节点/Props、变量、`Text.Key`、列宽允许集、枚举、`Dual` 副语言必填且 ≠ 主语言、语言码白名单、`FontBindingsJson` 字族覆盖（`FontUnknown:{id}` / `FontLangUnsupported:{fontId}:{lang}`）、`Barcode`/`Qr` 拒绝 `TemplateNodeUnsupported:{node}`）；字体文件缺失不拒绝，返回顶层 `Warnings: ["FontUnavailable:{fontId}"]`。成功 `Version+1`（新建为 1）；`IsDefault=true` 同事务清同类其它默认位。响应 `{ ErrorCode:"OK", Item: TemplateDetailDto, Warnings[] }`。
- `DELETE`：被启用 `PrintRule.TemplateId` 引用 → `409 PRINT_CONFIG_IN_USE` `Reason=TemplateInUse:{ruleUid}`。

**A7 `GET /api/Admin/Print/Fonts`**：`{ ErrorCode:"OK", Total, Items: [ { FontId, DisplayName, Langs[], Source, Available, ResolvedPath, DefaultForLangs[], IsBundled, License } ] }`；`Source` ∈ `System` / `StoreFonts` / `Bundled` / `Device` / `Missing`；`Available=false` 也列出（管理端下拉灰显「未安装」）。

**A8 `POST /api/Admin/Print/Preview`**：请求 `{ TemplateId?, TemplateKind?, PaperWidth?, LangMode?, PrimaryLang?, SecondaryLang?, DualLayout?, Sample?, PrinterId? }`；`TemplateId` 空 ⇒ 取该 `TemplateKind` 默认模板（无 → `400 VALIDATION_FAILED` `Reason=TemplateNotFoundForKind`）；`Sample` V1 只 `Default`；**不写 `PrintJob`、不改任何表**，请求覆盖只作用于本次预览。响应 `{ ErrorCode:"OK", PngBase64, RenderMode, RenderModeSource, WidthDots, HeightDots, Warnings[] }`（预览恒出位图 PNG）。

**A9 `GET /api/Admin/Print/Jobs`**：参数 `from` / `to` / `tableNo`（模糊 `TableCodeSnapshot`）/ `dish`（模糊 `ItemNameSnapshot`）/ `printerId` / `lastPrinterId` / `terminalId` / `status`（6 值可多选逗号）/ `printIndex` / `trigger` / `page`（≥1 默认 1）/ `pageSize`（1–200 默认 50）；排序 `CreatedAt DESC, Uid`；响应 `{ ErrorCode, Total, Page, PageSize, Items: [ PrintJobListItemDto ] }`（含 `RenderModeSource`、`LastPrinterId`、`ElapsedMs`、`SourceJobId` 等 v7.16 新列）。

**A10 `GET /api/Admin/Print/Jobs/{jobId}`**
- 响应 `{ ErrorCode:"OK", Item: { Uid, Status, Trigger, PrintIndex, StationId, Stage, OrderId, DetailId, TableCodeSnapshot, ItemNameSnapshot, PrinterId, LastPrinterId, ExecutorTerminalId, TemplateId, TemplateVersion, RenderMode, RenderModeSource, RetryCount, ErrorCode, ErrorMessage, ElapsedMs, SourceJobId, CreatedAt, UpdatedAt, CompletedAt, ContentSnapshot, ReprintChain: { RootJobId, Jobs: [ { Uid, PrintIndex, Status, CreatedAt, ReRender } ] } } }`。
- `ReprintChain`：`SourceJobId` 上溯到根 + 根全部后代（**一次查询** `WHERE SourceJobId = @root OR Uid = @root`，禁 N+1）；父任务过期被清时容错，`RootJobId` 取链上最早存在者。任务不存在 / 已过 60 天清理 → `404 PRINT_JOB_NOT_FOUND`。

**A11 `POST /api/Admin/Print/Jobs/{jobId}/Reprint`**
- 权限 `REPRINT`；请求 `{ ReRender }`（缺省 false，body 可空）；任务不存在 → `404 PRINT_JOB_NOT_FOUND`；`Status ∉ {Success, Failed, DeadLetter, Cancelled}` → `409 PRINT_JOB_STATE_INVALID` `Reason=StatusNotPrintable`；目标打印机（`LastPrinterId ?? PrinterId`）不存在/停用 → `400 VALIDATION_FAILED` `Reason=PrinterUnavailable`。
- 生成：同事务 `PrintIndex = MAX(PrintIndex)+1`（按原 `IdempotencyKey`）、`SourceJobId = jobId`、`Priority = 90`、`Status = Pending`、`IdempotencyKey` 沿用原值、`ExecutorTerminalId` 随打印机通道；`RenderMode`/`RenderModeSource`：`ReRender=false` 沿用原值、`ReRender=true` 重裁；`ContentSnapshot`：`ReRender=false` **逐字复制原快照**（不读库不重解析）、`ReRender=true` 用当前订单/品项/模板 + 当前 `PrintIndex` 重建（`Meta.PrintIndex = 新值`、`Warnings` 重算）；`CreatedAt = now`。响应 `{ ErrorCode:"OK", Item: PrintJobDto }`。

**A12 `GET /api/Admin/Print/SelfCheck`**：权限 `RequireAdminSession`；查询参数 `probe`（bool，缺省 `true`；`?probe=false` 跳过网络打印机 TCP 探测）。响应走 `Success(Item)` 信封 `{ ErrorCode:"OK", Item: { CheckedAt, DurationMs, Scale{ Printers, Rules, Templates, PendingJobs, DeadLetterJobs }, Summary{ Errors, Warnings, Infos, ByCode:[ { Code, Level, Count } ] }, Items:[ { Code, Level, Category:"Printing", Message, Refs:[ { Kind, Uid?, Name? } ], DetailTotal, Truncated } ] } }`：`Items` 为逐实例明细（每 `Code` 最多 50 条，超出置 `Truncated=true` 且 `DetailTotal` = 未截断总数），`Refs[].Kind` ∈ `Printer` / `Rule` / `Template` / `Job` / `Terminal`；`Summary.ByCode` 只列失败 Code。输出 12 号 §16.7 全部 **14 项**（`PRINTER_UNREACHABLE` / `PRINTER_NO_EXECUTOR`（判据含执行终端 `EnablePrint`）/ `RULE_WITHOUT_PRINTER` / `RULE_WITHOUT_TEMPLATE` / `TEMPLATE_RENDER_FAIL` / `TEMPLATE_NODE_UNSUPPORTED` / `FONT_MISSING` / `FONT_LANG_UNSUPPORTED` / `RENDER_MODE_DOWNGRADED` / `ENCODING_MISMATCH` / `QUEUE_BACKLOG` / `DEAD_LETTER` / `SECONDARY_LANG_MISSING` / `EXECUTOR_WITHOUT_PRINTER`）；`TEMPLATE_RENDER_FAIL` 用默认样例实跑渲染判定。

#### 10.5.8 语音播报落点与冲突策略契约（v7.18，设计 `voice-screen-playback.md` + `voice-playback-conflict-policy.md`）

**① Hub `VoicePlay`（Master → 目标屏组，PascalCase；只推 `terminal:{target:uid:N}`）**

```jsonc
{ "CallLogUid": "c0a1e2f3-…", "Text": "A05桌，菜品已好", "Lang": "zh-CN",
  "AudioUrl": "/api/Terminal/3f0a…/Voice/Audio/c0a1e2f3-…", "ContentType": "audio/wav",
  "DurationMs": 3183, "Volume": 100, "RepeatCount": 2,
  "ExpireAt": "2026-12-29T12:01:00+08:00",
  "ConflictPolicy": "Queue" }   // "Queue" | "Preempt"（目标屏 VoiceConflictPolicy 归一化值；缺省/未知屏端按 Queue）
```

**② `POST /api/Terminal/{terminalId}/Call` 响应尾 +2**：`VoiceOutput`（`Screen`/`Master`，缺省 `Master` 兼容旧行为）、`PlayTerminalId`（`Screen` 模式 = 目标屏 Uid，即使 `Skipped/VoiceDisabled` 也填；`Master`/无目标/冷却命中 = `null`）。`CallResponse` **不含** `ConflictPolicy`。

**③ `GET …/Config` 尾 +7 / `ConfigChanged` 尾 +4**：见 §10.5 `Config` 返回示例；`ConfigChanged` 载荷 `{ TerminalId, ConfigVersion, EnableScreenWindowControls, CardRows, EnableVoice, EnableCall, CallRepeatCount, VoiceConflictPolicy, TableView_SortMode, ItemView_SortMode }`（只推该终端组；`VoiceOutput`/`VoiceTerminalId` 为门店级，变更**不推** `ConfigChanged`、不递增 `ConfigVersion`；`TableView_SortMode` / `ItemView_SortMode` 为 v7.19 追加）。

**③-bis 排序方式可配置（v7.19，架构 t_5b36684a；含 t_cf8d030f 排序补齐）**：`GET …/Config` 与 `ConfigChanged` 尾 +`TableView_SortMode`（5 值：`TableOrder`（默认）/ `TableCode` / `TableName` / `Area` / `WaitDuration`）+ `ItemView_SortMode`（6 值：同 5 值 + `DishName`；旧别名 `TableFirst` 读端归一为 `TableOrder`，未知值回落 `TableOrder`；归一后值随 `Config` / `ConfigChanged` 下发）；屏端窄写端点 `PUT /api/Terminal/{terminalId}/SortMode`（见 §10.5 端点表）：body `{ TableView_SortMode?: …, ItemView_SortMode?: … }` 两字段各自可选、至少一个，两字段皆空 → `SortModeRequired`、任一非法 → `SortModeInvalid`（两列都不写）；返回 `TerminalConfigResponse`（与 `GET …/Config` 同形）；同值幂等；任一列变化写 `TerminalConfig` + `ConfigVersion + 1`（两字段同改只递增一次）→ 重载投影 → 推 `ConfigChanged`（只推本终端组），不写 `OperationLog`。`DetailRow` 尾 +`TableSortOrder`（int?，堂食 = `DiningTable.SortOrder`，无桌台主数据回落 `OrderDetail.TableSortOrder` 快照，外卖 / 无桌台 = `null` 排最后）；`DetailRow.TableName` 改为**已解析主语言展示名**（原为多语言 JSON 原文，客户端按 `TableName` / `Area` 排序依赖此修复），`DetailRow.AreaName` 为区域名。排序比较规则见 KDS-04 §3.1.1 / §3.2.3 / §3.2.3-补。

**④ 终端端点**：`GET …/Voice/Audio/{callLogUid}`（二进制 WAV / 404 `VOICE_AUDIO_NOT_FOUND` / 401 `UNAUTHORIZED Reason=TerminalNotFound|DeviceKeyMismatch` / 403 `TERMINAL_DISABLED`）；`POST …/Voice/Ack`（`{ CallLogUid, Result: "Played"|"Failed", Error? }` → `{ ErrorCode:"OK", Item:{ Accepted } }`；`CallLogUid` 空 → `MissingCallLogUid`；`Result` 非法 → `InvalidAckResult`；`Error` >200 → `AckErrorTooLong`；`Failed` 缺省 `Error` = `PlayFailed`）。已终值行不被覆盖（`WHERE SpeakResult='Skipped' AND SkipReason IS NULL`）。

**⑤ 管理端窄写（均 `CONFIG_EDIT` + `X-Kds-Request: 1`）**

- `PUT /api/Admin/terminals/{uid}/Voice`：body `{ EnableVoice: bool（必填）, CallRepeatCount?: int（1..5）, VoiceConflictPolicy?: "Queue"|"Preempt" }`（三值一并带亦可；省略 `CallRepeatCount`/`VoiceConflictPolicy` = 不改）。校验顺序：① `EnableVoiceRequired` ② `CallRepeatCountOutOfRange` ③ `InvalidVoiceConflictPolicy`（v7.18）④ `TerminalNotFound:{uid}`；三值幂等（同值不写/不递增/不重载/不推）；变化写列 + `ConfigVersion+1` + 只推本屏 `ConfigChanged`；返回 `AdminWriteResponse<AdminTerminalDto>`（`Item` 尾部含 `EnableVoice / EnableCall / CallRepeatCount / VoiceConflictPolicy`）。整块 `PUT /api/Admin/terminals/{uid}` 不碰这些列。
- `PUT /api/Admin/StoreConfig/Voice`：body `{ VoiceOutput: "Screen"|"Master"（必填）, VoiceTerminalId?: guid|null }` → `{ ErrorCode:"OK", Item:{ VoiceOutput, VoiceTerminalId } }`；`InvalidVoiceOutput` / `VoiceTerminalNotFound` / `StoreConfigNotFound`；同值幂等；变化**不推** `ConfigChanged`；不写 `OperationLog`。

**⑥ `CallLog` 列级值域**：`SkipReason` +`VoiceTargetInvalid`；`ErrorMessage` +`ScreenOffline` / `ScreenPushFailed` / `ScreenAckTimeout` / `AudioTooLarge` / `AudioNotFound` / `AudioFetchFailed` / `AutoplayBlocked` / `PlayError` / `PlayQueueFull` / `PlayFailed` / **`Preempted`**（v7.18，被抢占/排队被清空，与 `SpeakResult='Failed'` 组合；`SpeakResult` 仍三值）。

#### 10.5.9 告警码（非 HTTP 错误码，v7.23，设计 `docs/Design/stage-no-station-degradation.md`）

> **这两个码不是 §10.6 的 HTTP 错误码**：**永远不会作为失败信封的 `ErrorCode` 返回**，客户端不得按 409/400 处理，也不得据此禁用按钮。它们只出现在 `Warnings[]` / `OperationLog.WarningCodes` / 自检 `Code` 面。

| 码 | 值域 | 含义 | 出现位置 |
|----|------|------|----------|
| `STAGE_NO_STATION` | **既有**（`ErrorCode.StageNoStation` / `RoutingSelfCheckCodes.StageNoStation`，**同一个线上码**） | 该行命中档口集合为空：不命中任何启用档口（类型反选未命中、被黑名单排除、档口全停用），或 `DishItemId` 在 `DishItem` 表查不到 | `DetailRow.Warnings`、`BumpResponse.Warnings`、`BatchItemResult.Warnings`、`OperationLog.WarningCodes`、自检 `Code` |
| `DISH_ITEM_NOT_FOUND` | 新（诊断码） | `OrderDetail.DishItemId` 在 `DishItem` 表查不到（主数据缺失 / 菜单未同步先到单） | **只**出现在 `OperationLog.WarningCodes`（`OrderCreate` / 加菜那笔）与 `ILogger.LogWarning`；不进屏端 |

**`POST /api/Terminal/{terminalId}/Bump` 200 响应尾 + `Warnings: string[]`**（必填，空数组 = 正常）：三态 + 整行划满 + `MatchedStationIds` 为空 → `["STAGE_NO_STATION"]`；部分划单 / 正常推进 / `DUPLICATE_EVENT` 幂等重放 → `[]`。**既有字段语义与取值不改**：`ErrorCode="OK"`、`ToStage="Done"`、`StageStatus="Completed"`、`Advances=false`、`NextStage=null`。失败信封（409 `VERSION_CONFLICT` 等）**不带 `Warnings`**。

**`Overview.Alerts[]` 第 6 型（v7.23）**：`GET /api/Admin/Overview` → `Alerts[]` 尾追加 `{ "Type": "RoutingSelfCheckErrors", "Count": 0 }`；`Count` = 最近一次路由快照 `Findings` 中 `Level == "Error"` 的条数；`RoutingCache` 尚未建过快照时为 `0`（**不在此请求里触发重建**）。既有 5 型（`CrossDayOpen` / `SoldOutPending` / `PrintBacklog` / `ArchiveFailed` / `OutboxDeadLetter`）不动。

**`OperationLog.WarningCodes` 读端**：`AdminOperationLogDto` 尾 + `WarningCodes`（`string?`，分号分隔，无 = `null`）；`GET /api/Admin/Logs?kind=Operation` 原样返回。

### 10.6 错误码表

> **〔v7.23〕告警码不是 HTTP 错误码**：`STAGE_NO_STATION` / `DISH_ITEM_NOT_FOUND` 永不作为失败信封的 `ErrorCode` 返回（见 §10.5.9）；本表**不新增** HTTP 码。

| 错误码 | HTTP | 含义 | 处理建议 |
|--------|:----:|------|----------|
| `OK` | 200 | 成功 | — |
| `DUPLICATE_EVENT` | 200 | 事件已处理（幂等命中） | 视为成功，勿重试 |
| `VALIDATION_FAILED` | 400 | 载荷校验失败（`Menu.Sync` 的 `Types[]` 含未定义字段 / 语言码非 `zh-CN` / `en-US` / `zh-TW` / 值超 500 字符 → `VALIDATION_FAILED`；`Items[]` 带 `TypeName` 同） | 修正后重试 |
| `GIFT_QTY_EXCEEDS_QTY` | 400 | 赠菜份数超过整行份数（`GiftQty > Qty`） | 修正 `GiftQty` 或 `Qty` 后重试 |
| `QTY_EXCEEDS_REMAINING` | 409 | 本次划单份数超过剩余份数 | 刷新后按 `RemainingQty` 重试 |
| `QTY_STEP_MISMATCH` | 400 | 份数不符合 `QtyStep`（如 0.5 步长传了 0.3） | 按步长重新提交 |
| `WEIGHED_ITEM_NOT_SPLITTABLE` | 409 | 称重菜不允许分份划单 / 部分退 | 必须整行处理 |
| `CANCEL_EXCEEDS_REMAINING` | 409 | 退菜份数超过剩余待制作份数（已出品的份不可退，应走报损） | 刷新后按 `RemainingQty` 重试 |
| `DETAIL_CLOSED` | 409 | 该明细已被跨营业日清理（`WorkflowStage = Closed`） | 需先在管理端【恢复】才能操作（§2.14.3） |
| `UNDO_WINDOW_EXPIRED` | 409 | 撤销时间窗已过（`UndoWindowSeconds`，默认 **120s**，可调 30~1800） | 刷新历史列表，该行已不可撤 |
| **`UNDO_STATE_ADVANCED`** | 409 | **该明细状态已被推进**（不再是本操作产生的状态），不能跳状态撤销（§2.19.1） | 越界保护：只能撤"未被越过的那一格" |
| `UNDO_ALREADY_REVERTED` | 409 | 该操作已被撤销过一次 | 刷新后重试 |
| `UNDO_CONFLICT` | 409 | 该明细在此期间被他人修改（`Version` 变化） | 刷新后确认最新状态 |
| **`UNDO_DISABLED`** | 403 | **门店未启用撤销**（`StoreConfig.EnableUndo = false`，v7.13 新增，只增不改） | 屏上不渲染撤销入口；确需撤销由管理端开启 `EnableUndo` |
| **`UNDO_NOT_OWN_ACTION`** | 403 | **该操作不是本终端 / 本操作人做的**（`UndoRequireSameOperator = true` 且 `OperationLog.TerminalId` / `OperatorName` 与请求不匹配，v7.13 新增，只增不改） | 只有原操作人在原终端可撤；管理端走 `EnableManageUndo` 通道 |
| **`BATCH_UNDO_PARTIAL_BLOCKED`** | 409 | **整批撤销时批次内有行已不可撤**（已被推进 / 已撤 / 版本变了，v7.5） | **整体不撤**（不做部分回滚），刷新该卡后重试 |
| **`REDO_TARGET_GONE`** | 409 | **重划时目标行已被他人推进或撤销**（v7.5） | 按普通划单错误提示，刷新该行 |
| **`NOTHING_TO_BUMP`** | 409 | **整桌划时该卡该工序已无可划行**（他人刚划完，v7.5） | 静默刷新，不提示用户 |
| **`STAGE_NOT_VISIBLE`** | 403 | **请求的工序不在这块屏的 `VisibleStages` 内**（工序 Tab 越权，v7.5） | 刷新配置、隐藏该 Tab；管理端检查终端可见工序配置 |
| **`SEARCH_INDEX_STALE`** | 200 | **检索索引落后于 `MenuRevision`**（v7.5，**非错误**，仅提示） | 客户端后台刷新索引，不打断输入 |
| `ORDER_NOT_FOUND` | 404 | 订单不存在（入站 `Reason` 可为 `OrderArchived` / `OrderTooOld`，v7.15） | 检查 `PosOrderNo`；POS 补推场景视为终态信号，终止重试（`KdsOutbox.Status=4`）（v7.15） |
| `DETAIL_NOT_FOUND` | 404 | 明细不存在（退菜 / 改单无法定位） | 检查 `LineNo` / `DetailId` |
| `STAGE_MISMATCH` | 409 | 阶段不匹配（如已推进到 Cook 却提交 Prep 完成） | 终端应刷新全量 |
| `DETAIL_ALREADY_COMPLETED` | 409 | 明细该阶段已完成 | 视为成功并刷新 |
| `VERSION_CONFLICT` | 409 | 乐观锁冲突 | 刷新该条明细后重试 |
| `DETAIL_CANCELLED` | 409 | 已退菜，禁止划单 | 刷新并提示 |
| `TABLE_OCCUPIED` | 409 | **叠台**：该桌台已有进行中订单，且事件未声明拼桌 | POS 确认是否为拼桌（`IsSharedTable=true`）后重推 |
| **`DUPLICATE_TABLE_CODE`** | 409 | **〔v7.9〕桌台补录时店内已有同 `TableCode` 的桌台**（`UX_DiningTable_Code` 唯一） | 改为编辑既有桌台（按 `Uid` 走 `PUT`），不要新建——新建会产生两条同号桌，`TableIds` 与卡片分组都会错乱 |
| `TERMINAL_NOT_ALLOWED` | 403 | 终端无划单权限（`EnableOperate=false`） | 隐藏按钮，勿提交 |
| `TERMINAL_NOT_BOUND` | 403 | 终端未绑定该档口 | 检查终端配置 |
| `UNAUTHORIZED` | 401 | `deviceKey` 无效 | 重新绑定终端 |
| **`AUTH_REQUIRED`** | 401 | 未登录或管理端会话失效（无 Cookie / 会话过期 / 已撤销 / 账号停用） | 走管理端登录（`POST /api/Auth/Login`）；`ErrorMessage` 统一「未登录或登录已过期」，机器可读 `Reason` ∈ `NotAuthenticated` / `SessionExpired` / `SessionRevoked` / `AccountDisabled` |
| **`AUTH_FAILED`** | 401 | 管理端账号或密码错误（防枚举：账号不存在 / 口令错 / 停用 / 非 Admin / 未设口令 / 锁定 对外统一） | 重新输入账号口令；`ErrorMessage` 统一「账号或密码错误」，差异只在内部 `LoginLog.FailReason` |
| **`FORBIDDEN`** | 403 | 无权限（缺 `X-Kds-Request: 1` / 非管理端账号 / 缺权限点） | 按 `Reason` 处理：`MissingCsrfHeader` / `NotAdmin` / `MissingPermission:{WIRE_CODE}` |
| `TERMINAL_DISABLED` | 403 | 终端已在管理端停用（`IsEnabled = 0`） | 屏上提示"本终端已被停用，请联系管理员" |
| `WORKFLOW_DISABLED` | 409 | 流转未开启却提交阶段操作 | 降级为二态划单 |
| **`ARCHIVE_VOLUME_MISSING`** | 409 | **归档卷不存在**（卷行缺失 / 卷文件丢失 / `Status=Deleted`；`Reason=Volume:{yyyy-MM}`；归档设计附录 B / Q1，只增不改） | 检查卷文件与 `ArchiveVolume` 登记；恢复备份或联系运维 |
| **`ARCHIVE_VOLUME_CORRUPTED`** | 409 | **归档卷已损坏**（`Status=Corrupted` / 打不开 / integrity_check 或 Checksum 失败；`Reason=Volume:{yyyy-MM}`） | 从备份恢复并重校验；勿重试写 |
| **`ARCHIVE_SCHEMA_UNSUPPORTED`** | 409 | **归档卷 `SchemaVersion` 高于当前程序支持**（`Reason=Volume:{yyyy-MM}`） | 升级到较新版本程序后再查历史单 |
| **`PRINT_JOB_NOT_FOUND`** | 404 | **〔v7.16〕打印任务不存在**（或已过 60 天清理） | 刷新记录列表 |
| **`PRINT_JOB_STATE_INVALID`** | 409 | **〔v7.16〕任务状态不允许该操作**（`Reason`：`NotClaimedByTerminal` / `LeaseExpired` / `StatusNotPrintable`） | 重新 claim 或刷新状态；补打仅限终态任务（`Success/Failed/DeadLetter/Cancelled`） |
| **`PRINT_CONFIG_IN_USE`** | 409 | **〔v7.16〕配置删除被引用**（`Reason`：`PrinterInUse:{ruleUid}` / `TemplateInUse:{ruleUid}` / `PrinterIsFallbackOf:{printerUid}` / `PrinterHasActiveJobs`） | 先停用 / 改绑引用方 |
| **`PRINTER_UNREACHABLE`** | 409 | **〔v7.16〕测试页 / 连通性检查失败**（TCP 连接超时 / 拒绝） | 检查 IP / 端口 / 电源 / 网线；自检页复查 |
| **`VOICE_AUDIO_NOT_FOUND`** | 404 | **〔v7.18〕播报音频不存在**（未知 / TTL 过期 / 被逐出 / 不属于本屏，跨屏同样 404 不泄露） | 不重试；屏端回执 `Failed/AudioNotFound`；重新叫号由 `/Call` 重新合成 |
| `INTERNAL_ERROR` | 500 | 服务内部错误 | 可重试（幂等保证） |

> **v7.16 补注（打印子系统，设计 `docs/Design/print-subsystem.md` §9.8）**：新增 4 个 HTTP 错误码（上表，只增不改）；`VALIDATION_FAILED`(400) 承载打印配置 / 模板全部保存期 `Reason`（打印机：`PrinterNameRequired` / `ConnectionTypeInvalid` / `PrinterHostRequired` / `PrinterHostInvalid` / `ExecutorTerminalMustBeNull` / `ExecutorTerminalRequired` / `TerminalNotFound:{uid}` / `PrinterPortInvalid` / `PaperWidthInvalid` / `RenderModeInvalid` / `EncodingNotSupported` / `FallbackPrinterInvalid` / `PrinterNotFound:{uid}` / `FallbackCycle` / **`FallbackConnectionTypeMismatch`**（v7.17 TerminalDirect，D15） / `StationNotFound:{uid}` / `BeforeInFuture`；终端打印窄写（`PUT /api/Admin/terminals/{uid}/Print`，v7.17）：`EnablePrintRequired` / **`PrintPriorityOutOfRange`**（0–100） / `TerminalNotFound:{uid}` / `ConstraintViolation:TerminalUid={uid}`；规则：`StageModeMismatch` / `TriggerNoneMustBeEmpty` / `TemplateRequired` / `TemplateNotFound:{uid}` / `PrinterRequired` / `PrinterNotFound:{uid}` / `RuleAlreadyExists` / `RuleAlreadyExistsSoftDeleted:{uid}` / `CopiesNotSupported`；模板：§16.5 校验 `Reason`；预览：`TemplateNotFoundForKind`）；`TERMINAL_NOT_ALLOWED`(403，`Reason=EnablePrintDisabled` / `EnableReprintDisabled`）；复用 `AUTH_REQUIRED` / `FORBIDDEN` / `PRINTER_UNREACHABLE`。
> **任务级 `PrintJob.ErrorCode` 白名单（独立域，不是 HTTP 错误码）**：终端回执 `PRINTER_OFFLINE` / `PAPER_OUT` / `COVER_OPEN` / `BUSY` / `WRITE_TIMEOUT` / `IO_ERROR` / `UNKNOWN`（回执中白名单外的值**归一为 `UNKNOWN`**；`ErrorMessage` ≤500 字符截断）；系统内部 `LEASE_EXPIRED` / `QUEUE_CLEARED` / `SOURCE_REVOKED` / `PRINTER_UNAVAILABLE`。
>
> **v7.18 补注（语音播报落点 + 冲突策略，设计 `voice-screen-playback.md` §4.15 + `voice-playback-conflict-policy.md` §4.8）**：新增 1 个 HTTP 错误码 `VOICE_AUDIO_NOT_FOUND`(404)（上表，只增不改）；`VALIDATION_FAILED`(400) `Reason` 新增：`MissingCallLogUid` / `InvalidAckResult` / `AckErrorTooLong` / `EnableVoiceRequired` / `CallRepeatCountOutOfRange` / `InvalidVoiceOutput` / `VoiceTerminalNotFound` / `StoreConfigNotFound` / **`InvalidVoiceConflictPolicy`**（`PUT /api/Admin/terminals/{uid}/Voice` 的 `VoiceConflictPolicy` 非法）；`UNAUTHORIZED`(401) 复用 `TerminalNotFound` / `DeviceKeyMismatch`；`TERMINAL_DISABLED`(403) 复用；`TERMINAL_NOT_ALLOWED`(403) 复用 `EnableCallDisabled`。**不新增请求/出站事件 schema**（`VoicePlay` 是 SignalR 推送，不改 `docs/Prd/schema/`）。
> **v7.15 补注（补推甄别）**：不新增错误码——归档单号重放与超龄订单均复用 `ORDER_NOT_FOUND`，差异只在 `Reason`（`OrderArchived` / `OrderTooOld`）；POS 侧对它置 `KdsOutbox.Status=4`（无需推送）并终止重试（`docs/POS-补推甄别契约.md` §5.4）。

### 10.7 并发与一致性要求（V1 必须实现）

| 场景 | 要求 |
|------|------|
| 多终端同时划同一明细 | 乐观锁（`OrderDetail.Version`）：`UPDATE ... WHERE DetailId=@id AND Version=@v`，影响行数 0 → 返回 `VERSION_CONFLICT` |
| 批量划单部分失败 | 返回**逐条结果数组**：`{ DetailId, Qty, Success, ErrorCode, ErrorMessage }`；前端按条回滚显示，**不做整体事务回滚**（避免一条冲突导致整批失败） |
| **部分划单并发（两屏同时划同一条的不同份数）** | 乐观锁 `OrderDetail.Version`：`UPDATE ... SET CompletedQty = CompletedQty + @q, Version = Version + 1 WHERE DetailId=@id AND Version=@v AND CompletedQty + @q <= Qty`。影响行数 0 → 返回 `VERSION_CONFLICT` 或 `QTY_EXCEEDS_REMAINING`（按失败原因区分），前端刷新后重试 |
| **部分划单幂等** | 以 `ClientEventId` 去重；重复到达不得重复累加 `CompletedQty`（离线补发场景必现） |
| **部分划单与退菜竞态** | 退菜累加 `CancelledQty` 后若 `RemainingQty = 0`，任何划单请求返回 `DETAIL_CANCELLED`；划单与退菜同源乐观锁，先提交者生效 |
| **部分退菜并发** | 条件更新：`UPDATE ... SET CancelledQty = CancelledQty + @q, Version = Version + 1 WHERE DetailId=@id AND Version=@v AND CompletedQty + CancelledQty + @q <= Qty`；影响行数 0 → `VERSION_CONFLICT` 或 `CANCEL_EXCEEDS_REMAINING` |
| 广播模式并发划单 | 双方都能看到 → 乐观锁（`OrderDetail.Version`）判定，后到者返回 `VERSION_CONFLICT` 并收到 `LineCompleted` 推送自动移除该行 |
| **整桌划（`Scope=Card`）与可见性** | 服务端按"**该卡该工序全部 `RemainingQty > 0` 行**"展开，**与客户端卡内是否分页无关**；客户端不得只为当前可见页提交（08 §10.5.4） |
| **整桌划幂等** | `ClientEventId` 是**整批**幂等键；批次内每行仍按 `DetailId + Stage` 幂等——离线补发整批重复到达不得重复累加 |
| **整批撤销的原子性** | 同一 `BatchUid` 的 N 条记录在**一个事务**内逐条校验 §2.19.1 四条；任一条不满足 → **整批回滚 + `BATCH_UNDO_PARTIAL_BLOCKED`**，**不允许部分回滚**（"半张桌回来"比"撤不了"更危险） |
| **撤销 → 重划的竞态** | 重划 = 一次正常划单（`Version` 必须最新）；若目标行已被他人推进/撤销 → `REDO_TARGET_GONE`，**不得静默成功**；5 秒窗口只约束 UI，服务端不校验 |
| 屏幕关机 / 断网 | 广播模式下**天然无影响**：其他屏都持有同一份菜品，继续可做（这正是广播相对指派模式的容错优势） |
| 重复投递 | `EventLog.EventId` 唯一索引 + 处理前查重 |
| **叠台（同桌多单）** | 新建 `OrderTableRel` 前查 `IX_OrderTableRel_Table (TableId, Status='Active')` 且 `TableId <> Guid.Empty`：<br>• 命中且事件 `IsSharedTable = true`（拼桌）→ 允许，新建一条关联；<br>• 命中且未声明拼桌 → 拒绝，返回 `TABLE_OCCUPIED`；<br>• 未命中 → 正常新建。**并发下由业务唯一键 `UX_OrderTableRel_Order_Table (OrderId, TableId)` 兜底**，捕获冲突后重查 |
| **同订单同桌台重复建关联** | 业务唯一键 `UX_OrderTableRel_Order_Table (OrderId, TableId)`；重复事件复用已有记录，不新建 |
| 乱序投递 | 同订单分片串行；`Revision` 单调递增，终端丢弃旧序号消息 |
| 断电 / 重启恢复 | 未完成明细状态与时长按墙钟继续；`Outbox` 未发送项启动后继续重试；`Revision` 从库中最大值继续递增 |
| 时钟漂移 | 一切时长以 Master 时钟为准；`ServerNow` 随全量拉取与 `Poll` 下发给终端用于本地自增校准 |
| Worker 本地缓存 | 断网只读；重连后**全量替换**本地视图（不做增量合并），保证权威一致 |
| 推送与轮询同时到达 | 终端按 `DetailId` upsert 应用，重复收到同一变更不产生重复行（幂等，§2.10.4-6） |
| 漏推自愈 | 本机轮询以 `Revision` 比对发现落后 → 补增量；窗口外 → 全量；详见 §2.10 |

---


### 10.8 管理端 / 认证 / 运维接口补充清单（**v6.95 新增**）

> **为什么补这一节**：§10.5 的 REST 表只覆盖"终端 ↔ Master"与部分管理端查询，**认证、账号、初始化向导、沽清、主数据启停、备份监盘六类端点缺席**——而 UI 清单 B-01/B-02/B-09/B-10/B-14/B-15/B-16/B-20/B-21/B-22 都是 V1 屏，没有契约就没法并行开发。本节按**屏号一一对应**补齐，与 §10.5 合计构成完整 REST 清单。
> **计数口径**：一个"方法 + 路径"算一条。§10.5 表内 `GET / PUT` 合并行按 2 条计。

#### 10.8.1 认证与会话（§13.11；A-01 / B-01 / B-15）

| 方法 | 路径 | 对应屏 | 说明 |
|:---|:---|:--:|:---|
| POST | `/api/Auth/Login` | B-01 | 管理端账号登录（`UserName` + `Password`）→ 成功 `Set-Cookie: Kds.AdminSession`（httpOnly + SameSite=Lax + Path=/，无 Max-Age/Expires）+ `User`/`Session`；失败统一 `401 AUTH_FAILED`「账号或密码错误」并按 `LoginLockoutCount` 锁定（每次尝试写 `LoginLog(EventType=Login)`） |
| POST | `/api/Auth/DeviceLogin` | A-01 | **屏无感登录**：`{ deviceToken, terminalCode, deviceKey }` → 换发新令牌（轮转，旧令牌立即作废）；失败返回具体原因码（`TOKEN_EXPIRED` / `SESSION_REVOKED` / `ACCOUNT_DISABLED` / `TERMINAL_MISMATCH`） |
| POST | `/api/Auth/ScreenLogin` | A-01 | 屏**首次登录**（账号 + PIN 或密码）→ 返回 `TerminalId` + `DeviceKey` + 首个 `deviceToken`；此后走 `DeviceLogin` |
| POST | `/api/Auth/Handover` | A-01 | **【新增 v7.5】屏上换人**：`{ terminalId, userCode, pin }` → 返回新 `OperatorName` + 权限位。**只换操作人**：不重绑 `DeviceKey`、不换会话、屏幕不中断（06 §5.1.2）；失败按 `LoginLockoutCount` 锁定，**出错也不影响在岗人员继续划单之外的查看** |
| POST | `/api/Auth/Logout` | 两端 | 撤销当前会话（`UserSession.RevokedAt`、`RevokedReason=Logout`）；管理端同时回 `Set-Cookie: Kds.AdminSession=; ...; Max-Age=0`；**幂等**（无/无效 Cookie 也 200，不写 `LoginLog`）。**这是唯一需要重新登录的动作**（§13.11.3），禁止"假退出" |
| GET | `/api/Auth/Me` | 两端 | 当前身份、角色、权限位（`CanOperate` / `CanManageUndo` / `CanConfig`）；管理端无效会话统一 `401 AUTH_REQUIRED`「未登录或登录已过期」 |
| POST | `/api/Auth/AdminAccess` | B-01 | **进入管理端留痕**：需有效管理端会话；一次进入写一行 `LoginLog(EventType=AdminAccess, Success=true, SessionId=当前会话)` → `200 {ErrorCode:"OK"}`；会话有效但 `!CanAccessAdmin` → 写 `Success=false, FailReason=NotAdmin` + `403 FORBIDDEN Reason=NotAdmin`；无会话 → `401` 且不写行 |
| POST | `/api/Auth/ChangePassword` | 两端 | 自助改密（校验旧密码 + 口令策略 §13.11.8）；成功后**该账号其他会话全部失效** |
| GET | `/api/Admin/Sessions` | B-15 | 在线会话列表（终端/账号/类型/最后活动/到期） |
| DELETE | `/api/Admin/Sessions/{sessionUid}` | B-15 | **强制下线**（仅 `Owner`；Manager 只读） |
| POST | `/api/Admin/Terminals/{terminalId}/ResetDeviceKey` | B-08 | 重置设备密钥（换机 / 重装 / 疑似泄漏）→ 该终端所有屏会话立即失效 |
| **PUT** | **`/api/Admin/Terminals/{terminalId}/WindowControls`** | **B-08** | **〔v7.14〕只改窗口按钮开关**（窄写端点，`TerminalConfig.EnableScreenWindowControls` 一列；不改终端其它字段）：body `{ EnableScreenWindowControls: bool }`（字段缺失 / null → 400 `VALIDATION_FAILED`，`Reason=EnableScreenWindowControlsRequired`）；终端不存在 / 已软删 → 400 `TerminalNotFound:{uid}`。**幂等**：同值重复 PUT 不写库、不递增、不重载、不推送；值变化时 `ConfigVersion + 1` → 重载投影 → **推 `ConfigChanged`（只推该终端组）**。成功返回 `AdminWriteResponse<AdminTerminalDto>`（Item 含新 `EnableScreenWindowControls` 与 `ConfigVersion`） |
| **PUT** | **`/api/Admin/terminals/{uid}/Print`** | **B-08 / B-12** | **〔v7.17 TerminalDirect〕只改终端打印三列**（窄写端点：`EnablePrint` / `EnableReprint` / `PrintPriority`，不改终端其它字段）：body `{ EnablePrint, EnableReprint?, PrintPriority? }`——`EnablePrint` 必填（缺失 / null → 400 `VALIDATION_FAILED` `Reason=EnablePrintRequired`）；`PrintPriority` 越界（不在 0–100）→ 400 `Reason=PrintPriorityOutOfRange`；终端不存在 / 已软删 → 400 `TerminalNotFound:{uid}`；省略 `EnableReprint` / `PrintPriority` = 保持原值。**幂等**：同值重复 PUT 不写库、不递增 `ConfigVersion`、不重载投影、不推送；值变化才写 3 列 + `UpdatedAt`（秒级）+ `UpdatedBy` + `ConfigVersion + 1` → 重载投影 → 推 `ConfigChanged`（只推该终端组）；不写 `OperationLog`。成功返回 `AdminWriteResponse<AdminTerminalDto>`（Item 含 `EnablePrint` / `EnableReprint` / `PrintPriority` / `ConfigVersion`；`GET /api/Admin/terminals` 同样回填这 3 列） |
| **PUT** | **`/api/Admin/terminals/{uid}/Voice`** | **B-08** | **〔v7.18〕只改该屏语音相关列**（窄写端点：`EnableVoice` / `CallRepeatCount` / `VoiceConflictPolicy`）：body `{ EnableVoice（必填）, CallRepeatCount?, VoiceConflictPolicy? }`——省略可选字段 = 保持原值；校验顺序 `EnableVoiceRequired` → `CallRepeatCountOutOfRange`(1..5) → `InvalidVoiceConflictPolicy`（`Queue`\|`Preempt`，去空白忽略大小写）→ `TerminalNotFound:{uid}`（400 `VALIDATION_FAILED`）。**三值幂等**（同值不写库 / 不递增 / 不重载 / 不推）；变化写列 + `UpdatedAt`（秒级）+ `UpdatedBy` + `ConfigVersion + 1` → 重载投影 → 推 `ConfigChanged`（只推该终端组，载荷含新 `VoiceConflictPolicy`）；不写 `OperationLog`。成功返回 `AdminWriteResponse<AdminTerminalDto>`（Item 尾部含 `EnableVoice / EnableCall / CallRepeatCount / VoiceConflictPolicy / ConfigVersion`） |
| **PUT** | **`/api/Admin/StoreConfig/Voice`** | **B-08 / B-23** | **〔v7.18〕只改门店级播报落点两列**（窄写端点：`StoreConfig.VoiceOutput` / `VoiceTerminalId`）：body `{ VoiceOutput: "Screen"\|"Master"（必填；否则 `InvalidVoiceOutput`）, VoiceTerminalId?: guid\|null }`（非空必须是存在且未软删终端，否则 `VoiceTerminalNotFound`；无 `StoreConfig` 行 → `StoreConfigNotFound`）；同值幂等；变化更新两列并重载投影，**不推 `ConfigChanged`、不递增终端 `ConfigVersion`**；不写 `OperationLog`。成功返回 `AdminWriteResponse<AdminStoreVoiceDto>`（`Item` = `{ VoiceOutput, VoiceTerminalId }`） |

> **管理端会话 / CSRF 口径（权限门禁切片）**：
> - Cookie 名 `Kds.AdminSession`：`Set-Cookie: ***; Path=/; HttpOnly; SameSite=Lax`（**不设 Max-Age/Expires**，浏览器关闭即失效，对齐 §13.11.1「每次浏览器新开需登录」）；登出同名同属性 + `Max-Age=0`。
> - 时长：**绝对上限 12h**（`ExpiresAt`，不滑动）+ **闲置 30min**（`StoreConfig.AdminSessionIdleMinutes`，缺省 30；`LastSeenAt` 30s 节流回写）；过期/撤销原因闭集 `Logout` / `IdleTimeout` / `Expired` / `Disabled`（既有 `StaffSync:Inactive` 保持）。
> - CSRF：`X-Kds-Request: 1` 覆盖 `/api/Auth/*` 与 `/api/Admin/*` 的**所有非 GET/HEAD/OPTIONS**；缺失/值≠1 → `403 FORBIDDEN Reason=MissingCsrfHeader`（`POST /api/Auth/Login` 同样要求，防登录 CSRF）。
> - 错误：未登录/会话失效 `401 AUTH_REQUIRED`（`Reason` ∈ `NotAuthenticated` / `SessionExpired` / `SessionRevoked` / `AccountDisabled`，`ErrorMessage` 统一「未登录或登录已过期」，不泄露账号状态）；账号或密码错误 `401 AUTH_FAILED`（唯一文案「账号或密码错误」，不区分账号不存在/口令错/停用/Operator/未设口令/锁定）；无权限 `403 FORBIDDEN`（`Reason` = `MissingPermission:{WIRE_CODE}` / `NotAdmin`）。
> - 权限门禁范围：`/api/Admin/*` 的**非 GET 写端点**全部要求有效会话 + 权限点（配置写 = `CONFIG_EDIT`，报损/沽清/做不了/跨日 = `VOID_SOLD_OUT_RECOVER`，`LoginLogs` = `ACCOUNT_MANAGE`）；`GET /api/Admin/terminals|stations|tables|dishes|overview` 本切片暂保持不锁（`Kds.App` SetupWindow 探活依赖，锁读留待后续卡）。

#### 10.8.2 账号与员工（§13.11.10；B-14）

| 方法 | 路径 | 说明 |
|:---|:---|:---|
| GET | `/api/Admin/Users?accountType=&role=&keyword=&page=` | 账号列表（管理账号 + 屏账号两类同表 §9.15d） |
| POST | `/api/Admin/Users` | 新建账号（初始密码强制首登修改） |
| PUT | `/api/Admin/Users/{uid}` | 修改账号（姓名/角色/启停/是否上花名册）；**停用即撤销该账号全部会话** |
| DELETE | `/api/Admin/Users/{uid}` | 删除（软删；有历史操作记录时只允许停用） |
| POST | `/api/Admin/Users/{uid}/ResetPassword` | 重置密码（`Owner` 权限；返回一次性初始密码） |
| POST | `/api/Admin/Users/SyncFromPos` | **从 POS 拉员工**（`StaffSource` / `PosRoleMapJson`，§13.11.11）；返回新增/更新/停用条数 |
| GET | `/api/Admin/LoginLogs?from=&to=&userName=&success=&eventType=&page=&pageSize=` | 登录/进入管理端留痕（失败/锁定排查；**Owner 专用**，需 `ACCOUNT_MANAGE`）。参数全可选：`from`/`to` 为 `yyyy-MM-dd`（`from` 含当日 00:00、`to` 排他到次日 00:00）或 ISO 8601 datetimeoffset；`userName` 不区分大小写包含；`success=true\|false`；`eventType=Login\|AdminAccess`；`page≥1`（默认 1）、`pageSize` 1..200（默认 50，超 200 截到 200）。排序 `OccurredAt DESC, Uid`；非 Owner → `403 FORBIDDEN MissingPermission:ACCOUNT_MANAGE`；非法参数 → `400 VALIDATION_FAILED`（`Reason` = `InvalidFrom` / `InvalidTo` / `InvalidDateRange` / `InvalidSuccess` / `InvalidEventType` / `InvalidPage` / `InvalidPageSize`） |

#### 10.8.3 初始化向导（§13.12；B-02 / C-01）

| 方法 | 路径 | 说明 |
|:---|:---|:---|
| GET | `/api/Admin/Setup/Status` | 是否已初始化 + 已完成到第几步（未初始化时前端强制跳向导） |
| POST | `/api/Admin/Setup/TestDb` | 数据库连通性与权限自检（`DbSetup.exe` 同款检测项 §13.10.3） |
| POST | `/api/Admin/Setup/Init` | 写入门店信息 + 首个 `Owner` 账号 + `StoreConfig` 默认值（**幂等**：已初始化则返回 `ALREADY_INITIALIZED`） |
| POST | `/api/Admin/Setup/Complete` | 收尾：建种子数据（默认档口/打印模板/语言包校验）+ 标记初始化完成 |

#### 10.8.4 沽清（§2.18；B-16）

| 方法 | 路径 | 说明 |
|:---|:---|:---|
| GET | `/api/Admin/SoldOuts?businessDate=&status=` | 沽清记录（`SoldOutLog`：类型/限量/原因/申请审批/营业日） |
| POST | `/api/Admin/SoldOuts` | 发起沽清。按 `SoldOutMode` 分流：`PosConfirm` → 置 `Requested` 等 POS 确认；`KdsDirect` → 直接生效；`PosOnly` → 拒绝（`SOLD_OUT_POS_ONLY`） |
| POST | `/api/Admin/SoldOuts/{uid}/Approve` | 审批通过（`Requested` → `Active`） |
| POST | `/api/Admin/SoldOuts/{uid}/Release` | 恢复售卖（`Active` → `Released`，记 `EndAt`） |

#### 10.8.5 主数据：只读 + 有限补录（B-09 / B-10，v7.9 扩）

> **主数据权威在 POS**（`Menu.Sync` / `DiningTable.Sync` / `Station.Sync` 入站推送，§10.3）。管理端的能力边界**按"写入后会不会和 POS 打架"分三档**，v7.9 明确：
>
> | 对象 | 管理端能力 | 边界（写死） |
> |---|---|---|
> | 品项 / 品类（`DishItem` / `DishType`） | **只读 + 启停 + 作业配置写入** | 不改编码、名称、价格、售卖模式（POS 权威）；**可以写**工序路径与超时阈值——它们是**KDS 侧作业口径**，`Menu.Sync` 只提供初始值 |
> | 桌台（`DiningTable`） | **只读 + 有限补录 + 展示属性 + 启停** | **不改 `TableCode`**（POS 对齐键）；**不做物理删除**（软删走运维）；本地新建的行必须 `ExternalTableId = null` + `IsAutoCreated = 1` |
> | 档口（`Station`） | 完整可写（KDS 自建实体，POS 只在声明了档口能力时同步） | 见 §10.8.1～§10.8.4 之外的档口页；反选三字段校验见 07 §9.10 |

| 方法 | 路径 | 说明 |
|:---|:---|:---|
| GET | `/api/Admin/DishItems?typeId=&keyword=&enabled=&page=` | 品项列表（含类型、售卖模式、**生效超时阈值 + 来源**：`Item` / `Type` / `Store`、沽清状态） |
| GET | `/api/Admin/DishTypes` | 品类树（含 `ParentTypeId` 层级、`DefaultStagePath`、**生效率工序路径 + 来源**、`DefaultTotalTimeoutSeconds`） |
| GET | `/api/Admin/DiningTables?area=&keyword=&enabled=` | 桌台列表（含区域、排序号、启用状态、`IsAutoCreated`、**覆盖本桌的屏清单**——`ScreenScope` 倒排结果） |
| PUT | `/api/Admin/DishItems/{uid}/Enabled` | 启停品项（`IsEnabled`；正在制作的订单不受影响） |
| **POST** | **`/api/Admin/DiningTables`** | **〔v7.9〕桌台本地补录**（POS 未同步 / 适配层自动建了行需补全）：必带 `TableCode` + `TableName`/`AreaName`/`SortOrder` 之一；`ExternalTableId` **强制为空**、`IsAutoCreated = 1`；店内 `TableCode` 重复 → `DUPLICATE_TABLE_CODE`（409）。POS 后续 `DiningTable.Sync` 按 `TableCode` **认领**本行（`Uid` 不变，07 §9.7 关键约定 4） |
| PUT | `/api/Admin/DiningTables/{uid}` | 修改桌台展示属性（排序号 / 区域 / 名称 / 座位数 / 启停；**不改 `TableCode`**，它是 POS 对齐键）；保存成功即置 `IsAutoCreated = 0`（视为已补录），该行不再进 `AUTO_CREATED_TABLE` 清单 |
| **POST** | **`/api/Admin/DiningTables/ScreenScope`** | **〔v7.9〕倒排批量设置「桌台 → 屏」范围**（桌台管理页用，04 §3.11.3）：body `{ TerminalIds: [guid…], TableIds: [guid…], Mode: "Replace" \| "Add" \| "Remove" }`。**单事务**批量改写各屏 `TerminalConfig.TableIds`，任一行失败**整体回滚**（不允许"改了一半的屏"）；成功后逐屏 `ConfigVersion + 1` 并推 `ConfigChanged`；响应返回每屏新范围 + 本次自检摘要（含 `TABLE_NO_SCREEN`）。`Mode = Replace` 且 `TableIds` 为空 = **解除该屏的桌台限制**（回到全店） |
| **PUT** | **`/api/Admin/DishTypes/{typeUid}/StagePath`** | **〔v7.9〕品类级流程工序**（04 §3.11.4「按类别批量」的落点）：写 **一条** `Workflow(Scope=Type)`，优先级 `Workflow(Item) > Workflow(Type) > DishType.DefaultStagePath > 系统默认`（07 §9.11）；body `{ StagePath: [...] }`，**非空且为 `Prep/Cook/Expo` 的有序子集**；**已下单明细按 `StagePathSnapshot` 不受影响** |
| **PUT** | **`/api/Admin/DishTypes/{typeUid}/Timeout`** | **〔v7.9〕品类级总超时**（超时三级第②级）：写 `DishType.DefaultTotalTimeoutSeconds`；body `{ TotalTimeoutSeconds: int \| null }`，`3600 ~ 7200` 之外仅告警不拒绝，`null` = 未设置（回退门店默认）；**预警时间不可按类别设**（= 超时 × 门店 `WarnRatio`，只读派生，见 04 §3.11.4） |
| **PUT** | **`/api/Admin/Items/{itemUid}/Timeout`** | **〔v7.9〕菜品级总超时**（超时三级第①级）：写 `DishItem.TotalTimeoutSeconds`；body `{ TotalTimeoutSeconds: int \| null }`，**`null` = 继承品类**（清空覆盖，不是"设为 0"）；写入后 `OrderDetail` 快照口径不变（只对之后新下的单生效） |

> **品项级工序端点不重复登记**：`GET / PUT /api/Admin/Items/{itemUid}/StagePath` 与 `POST /api/Admin/Items/BatchStagePath` 已在 §10.5 端点表内，本节只补**品类级**与**超时**两类。⚠️ 实现时注意：**「按类别批量设工序」必须走品类级端点**（一条 `Workflow(Scope=Type)`）；用 `BatchStagePath` 给该类别下 N 个品项各写一条 `Workflow(Scope=Item)` 会把继承关系锁死——之后改类别默认，这些品项**不再跟随**（04 §3.11.4 校验项）。
>
> **v7.9 计数**：§10.8 由 **36 行 → 41 行**（新增 5 行：桌台补录 / 桌台倒排范围 / 品类工序 / 品类超时 / 菜品超时）；本节（§10.8.5）由 5 行 → **10 行**。总口径见 §10.8 末尾计数说明。

> **〔v7.21〕品项列表响应补 `DishTypeName`**（实现卡 t_79e343b6）：`GET /api/Admin/DishItems` 每项尾加 `DishTypeName: string?` —— `DishType.TypeName`（`LocalizedText`）按 `Store.MainLang` 主语言解析（主语言优先 → 字典序第一非空 → 回落原串；不泄漏 JSON）；`DishTypeId` 为空 / 类型不存在 / 解析为空 → `null`。管理端「菜品管理 → 流程工序」左侧品类导航显示该名（无值时前端回落「品类N」，`DishTypeId` 为空仍显示「未分类」）。**只增字段**，不新增端点、不改既有字段，REST 计数不变。**〔v7.22〕`DishTypeName` 来源**：`DishType.TypeName` 由 POS `Menu.Sync` 的 `Payload.Types[].TypeName` 覆盖（按 `(StoreId, TypeCode)` upsert，`DishType.Uid` 不变）；POS 未下发（`Types` 缺省 / 该项该码不在表内）→ 新建品类回落该 TypeCode 首条品项名（仅新建时一次），已存在品类保留原名；管理端不改名称（§10.5 只读口径）。

#### 10.8.6 运维：备份 / 监盘 / 诊断（B-20 / B-21 / B-22）

| 方法 | 路径 | 说明 |
|:---|:---|:---|
| GET | `/api/Admin/Db/Status` | 数据库只读检测（引擎/版本/文件大小/页数/碎片率/最后备份时间，§13.10.3） |
| POST | `/api/Admin/Backup` | 触发备份（SQLite 在线备份 API / SQL Server BACKUP），返回文件路径与校验和（§13.8） |
| POST | `/api/Admin/Restore` | 还原（**需二次确认 + Owner 口令**；执行前强制自动备份当前库） |
| GET | `/api/Admin/Diagnostics/Package` | 生成诊断包（配置快照 + 近期日志 + 自检报告 + 库状态，敏感字段脱敏，§13.9.1） |

#### 10.8.7 终端侧补充

| 方法 | 路径 | 说明 |
|:---|:---|:---|
| PUT | `/api/Terminal/{terminalId}/Config` | ⚠️ **v7.7 停用**：9 项显示偏好改为终端本地保存，白名单**清空**，任何字段提交一律 `FORBIDDEN_FIELD`（端点号段保留，V2 若重引入"屏上可写回字段"再启用）。以下为 v7.5 原文（历史）：**屏端设置页保存**（A-12 / A-13，§17.6）。**字段白名单**（v7.5，06 §5.1.1）：`DishColumns` / `DishRows` / `OrderColumns` / `OrderRows` / `FontScale` / `Theme` / `DisplayStyle` / `TableCardDishNameLines` / `ShowGiftBadge`。**除 `Theme` 外**的显示偏好必须在 body 带 `AdminPin`（服务端校验，缺失/错误 → `UNAUTHORIZED`）；**`Theme` 单独提交时不需 PIN**（顶栏随时切）。白名单外字段 → `FORBIDDEN_FIELD`（403，**报错不静默忽略**）。保存后写 `TerminalConfig`（**不落本机**）并 `ConfigVersion + 1` |
| GET | `/api/Admin/CallLogs?businessDate=&tableId=` | 叫号记录（`CallLog`：桌号/渲染文本/播报结果/冷却判定），用于排查"没叫出声"。**v7.18**：展示建议把 `SpeakResult=Failed + ErrorMessage=Preempted` 标为「被抢占」（非故障、不计失败率）；另显示 `PlayTerminalId` / `ErrorMessage` 以区分屏离线 / 回执超时 / 被抢占 |

> **计数（v7.18 语音播报 + 冲突策略更新，以本表为准）**：§10.5 **65 行**（其中 3 行为 `GET / PUT` 合并、5 行为多方法合并行（打印 5 行，v7.16）→ **75 条方法**；v7.18 +2 行：`GET …/Voice/Audio/{callLogUid}`、`POST …/Voice/Ack`） + §10.8 **46 行**（无合并 → 46 条方法；v7.17 44 行 + v7.18 +2：`PUT /api/Admin/terminals/{uid}/Voice`、`PUT /api/Admin/StoreConfig/Voice`）= **REST 111 个端点 / 121 条方法**；Hub 推送方法 **12 个**（§10.5，v7.18 新增 `VoicePlay`；v7.5 `LineReverted` / `BatchReverted`；v7.14 `ConfigChanged` 载荷扩展不新增方法）。README 与 13 号文件的接口口径以此为准，勿再沿用旧值（v7.17 前为 "107 端点 / 117 方法 / 11 Hub"；更早的 "46 个" / "85 端点 / 88 方法 / 9 Hub" / v7.5 "89 端点 / 92 方法" / v7.9 "94 端点 / 97 方法" / v7.14 "95 端点 / 98 方法" / v7.16 前 "96 端点 / 99 方法" / v7.17 前 "106 端点 / 116 方法"）。

---

### 10.9 POS 能力声明表（对接必填，v6.99 新增）

> **为什么需要这张表**：附录 B-11 / B-12 / B-13 的本质都是"**POS 侧能力不一致**"。与其在文档里反复猜"POS 支不支持"，不如让 POS 在对接时**显式声明**，KDS 按声明**自动降级或禁用功能**——功能要么真能用，真不能用就在界面上藏掉，绝不出现"按了没反应"或"账实不符"。

**声明位置**：适配器配置（`PosAdapterConfig.Capabilities`），管理端「POS 对接」页展示与编辑；**未声明的项按"不支持"处理**（保守优先，宁可少功能不可错账）。

| # | 能力键 | 含义 | 支持的后果 | **不支持的降级** |
|:-:|:---|:---|:---|:---|
| 1 | `SupportsPartialComplete` | 能否按份记账（`IsFullComplete=false`） | 每次划单 POS 立即按份更新出餐状态 | **POS 自行累计**份数，直到整行为 `true`（§4.7.3 方案 B）；KDS 侧无变化 |
| 2 | `SupportsNotify` | 能否发**入站** `Item.Notify`（通知单状态） | KDS 完整支持起菜 / 等叫 / 出品状态与计时 | **KDS 按"已下单即起菜"处理**：`NotifyState` 恒为 `20`，不计"等叫"；`Order.Hold` / `Order.Release` 一并失效（本就不发） |
| 3 | `SupportsItemUndo` | 能否接收**出站** `Item.Undo`（撤销划单） | 撤销后 POS 出餐状态退回一格 | ⚠️ **管理端 `EnableUndo` 强制置灰并提示"POS 不支持撤销"**——不允许 KDS 单方面回退，否则 POS 认定已出餐、账单与出品账实不符 |
| 4 | `SupportsUnableToCook` | 能否接收**出站** `Item.UnableToCook`（做不了，请 POS 处理） | 屏上「做不了」按钮可用，POS 弹给服务员决定是否退菜 | **隐藏「做不了」按钮**；厨房改用沽清申请（若 #5 支持）或口头通知服务员。**KDS 不会静默改数量**，故不影响账务 |
| 5 | `SupportsSoldOut` | 能否收发沽清事件（`Item.SoldOutRequest` ↔ `Item.SoldOut`） | 沽清可推 POS、状态可回传 | 沽清**只在 KDS 侧生效**（屏上标"已沽清"），不通知 POS 菜单；`KdsDirect` 模式不可用，仅 `PosConfirm` 降级为本地提示 |
| 6 | `VoidReasonByKds` | 报损原因由谁填（§2.17.4） | — | 本项 **V1 恒为 `true`（由 KDS 填）**；POS 发 `Item.Void` 时 `VoidReasonCode` 可缺省；若 POS 主动填了合法序号，KDS 直接采用 |
| **7** | **`SupportsToppingComplete`** | **能否接收带 `ToppingId` 的 `Item.Complete`**（配菜单独划单，v7.5） | 配菜「分开显示」时**可单独划**，回执带 `ToppingId`（`Qty` 恒 1，§10.4） | **屏上配菜一律合并显示、不提供单独划单**（`SideRender = Hidden`）；主菜划单连带配菜，回执不带 `ToppingId`。**不静默丢弃**：屏上不出现"点了没反应"的配菜行 |

**降级原则（三条）**

1. **能不藏就不藏，藏了要说明**——降级导致功能消失时，管理端配置页必须显示原因（如"该功能需 POS 支持撤销事件"），不能让运维以为是自己配错了。
2. **账务相关的降级必须"禁用"而非"降质"**——#3 撤销 是唯一必须**禁用**的项：让用户在屏上撤销、KDS 本地回退、POS 却认为已出餐，是最坏的组合。宁可没有撤销功能。
3. **未声明 = 不支持**——避免"以为支持"。

> **与附录 B 的关系**：本表落地后，附录 B-11 / B-12 / B-13 三条**全部关闭**——它们问的"POS 接不接受"，现在由 POS 自己填表回答，而且是**逐项独立**的，不再需要一个笼统的"支不支持新增事件"。

