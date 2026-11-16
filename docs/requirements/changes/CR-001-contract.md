# CR-001 契约方案：`GiftQty` 赠菜份数字段

- 关联变更：`docs/requirements/changes/CR-001-gift-qty-on-item.md`（内部结论：采纳，需改契约）
- 看板卡：`t_90c3709a`（architect）｜分支：`kds/t_90c3709a-cr-001-giftqty`
- 方案日期：2026-11-16
- 本文性质：**方案 + 契约 + 边界用例**。不含实现代码，不拆实现卡；PRD 原文未改动，改动点只在 §8 列清单。
- 章节号映射（任务书用的是合并版 PRD 章号）：§4.3 → `KDS-05-业务规则.md` §4.3；§8 → `KDS-07-数据库与数据字典.md` §9.4；§10 → `KDS-08-接口契约.md` §10.3/§10.4/§10.6；§11 → `KDS-09-多语言与国际化.md` + `docs/Design/2026-10-24-语言包key清单.md`。

---

## 1. 方案摘要（给 PM，不读全文就够）

1. **新增 `GiftQty`（赠菜份数）**：整行 `Qty` 份中有几份是赠菜。`decimal(18,3)`，JSON number、`multipleOf 0.001`、`minimum 0`，缺省 0，可选字段；不变式 `0 ≤ GiftQty ≤ Qty`，且 `IsGift ≡ GiftQty > 0`（`IsGift` 降为服务端派生列，POS 值仅在旧兼容路径使用）。
2. **旧 POS 零行为变化**：只发 `IsGift=true`、不发 `GiftQty` → 服务端按 `GiftQty = Qty` 落库；`IsGift=false`/都不发 → `GiftQty = 0`。
3. **冲突以 `GiftQty` 为准、不拒单**：`IsGift=true + GiftQty=0`（或反之）只记 `Warning`，按 `GiftQty` 派生 `IsGift`；结构性非法（负数、`>Qty`、精度超标、`null`）才拒，新增错误码 `GIFT_QTY_EXCEEDS_QTY`（400）。
4. **报告口径拆两列**：`GiftCount` = 赠菜**明细行数**（`GiftQty > 0` 的行数，一行只算 1）；新增 `GiftQty` 统计列 = 赠菜**份数合计**（`ΣGiftQty`）。金额一切照旧（权威在 POS，KDS 只透传、不重算）。
5. **落地面**：入站 `DishLine` 加可选字段（schema 是 strict，不同步就 400）；出站 `Item.Complete`/`Item.Cancelled` 可选透出；`OrderDetail` 加列（双引擎 DDL 对齐 + **旧库必须回填 `GiftQty = Qty WHERE IsGift = 1`**）；PRD 涉及 8 处文件、语言包 2 个新 key。

---

## 2. 字段定义

### 2.1 定义

| 项 | 值 |
|---|---|
| 名称 | `GiftQty` |
| 中文名 | 赠菜份数 |
| 语义 | **一条明细行内部**，该行 `Qty` 份中有几份是赠菜；**不是增量**、**不是赠菜行数**、**不拆行**（D13 行粒度不变，一个 POS `LineNo` 仍是一行） |
| JSON 类型 | `number`（**整数值、负数、字符串 `"1"`、`null` 一律非法**） |
| 精度 | `multipleOf: 0.001`（对齐 `decimal(18,3)`）；**不做静默四舍五入**，超出 3 位小数直接拒 |
| 取值范围 | `minimum: 0`；上限为**同一行的 `Qty`**（跨字段约束，JSON Schema 表达不了，由服务端校验，见 §2.4） |
| 数量级上限 | `decimal(18,3)` 物理上限 `999999999999999.999`（15 位整数 + 3 位小数） |
| 默认值 | 缺省（字段不出现）时**不直接取 0**，按 §3 兼容规则解析；`Order.Create` 无 `IsGift` 无 `GiftQty` → 0 |
| 可选/必选 | **inbound 恒为可选（禁止设 required）**，否则旧 POS 全挂；outbound 也是可选透出，POS 可忽略 |
| 单位 | 与同行 `Qty` 相同（`OrderDetail.Unit`，默认「份」）。**`GiftQty` 不再单独带单位字段** |
| 数量步长 | **不受 `QtyStep` 约束**（赠菜允许整行赠、半份赠）；仅受 `0.001` 精度与 `≤ Qty` 约束 |

### 2.2 出现位置（逐处列全）

| # | 位置 | 出现形态 | 新增/不变 | 说明 |
|---|---|---|---|---|
| 1 | inbound `Order.Create` → `Payload.Lines[].GiftQty` | 可选 number | **新增** | schema：`common.schema.json#/$defs/DishLine`（`additionalProperties:false`，**不同步则新 POS 直接 400**） |
| 2 | inbound `Order.Update` → `Payload.Lines[].GiftQty` | 可选 number | **新增** | 语义 = **整行目标值（覆盖）**，非增量；行是全量覆盖，改 `Qty` 必须同时带 `GiftQty`（§4.2） |
| 3 | outbound `Item.Complete` → `Payload.GiftQty` | 可选 number | **新增** | 整行赠菜份数（**不是本次**完成份数）；与 `CompletedQty` 无运算关系 |
| 4 | outbound `Item.Cancelled` → `Payload.GiftQty` | 可选 number | **新增** | 仅 KDS 主动取消（跨日清理）时发；整行赠菜份数快照 |
| 5 | 总部上报 `KDS-11` `Details[]` | 可选 number | **新增** | 与 `IsGift` 并存，云端按需使用 |
| 6 | DB `OrderDetail.GiftQty` | `decimal(18,3) NOT NULL DEFAULT 0` | **新增列** | SQLite 为 `REAL NOT NULL DEFAULT 0`；见 §7 |
| 7 | L3 `DailyStoreStat.GiftQty` / `DailyDimStat.GiftQty` | `decimal(18,3) NOT NULL DEFAULT 0` | **新增列** | 报表份数口径，见 §5 |
| 8 | 终端 DTO（`ActiveItems` 等只读缓存） | 字段透出 | **新增** | 三视图显示「`Qty 份 · 赠 GiftQty 份`」，热路径仍只读 Master 内存，不查库 |
| 9 | 入站/出站 `IsGift` | 可选 boolean | **语义变更（不改类型）** | 由「权威输入」降为「兼容输入 + 派生输出」：`IsGift ≡ GiftQty > 0` |

### 2.3 写入时必须同时成立的三个不变式（服务端唯一裁决点）

```
(1) 0 ≤ GiftQty ≤ Qty
(2) IsGift == (GiftQty > 0)            ← 落库前由服务端重算，不采信 POS 的 IsGift
(3) GiftQty 不随 CompletedQty / CancelledQty 变化   ← 快照口径（见 §5.3 与待裁决 #1）
```

> 三处解析入口（`Order.Create`、`Order.Update`、兼容补丁）必须共用**同一个解析函数**，禁止各写一遍——这是本卡最容易实现跑偏的点（见 §6 第 16 条）。

### 2.4 校验失败的处理

| 失败类型 | 错误码 | HTTP | 是否落库 | POS 处理 |
|---|---|---|---|---|
| 类型/精度/负数（`null`、字符串、`-1`、`1.0005`、超 `decimal(18,3)`） | `VALIDATION_FAILED` | 400 | 不落库（载荷校验阶段拒绝，与现有 schema 校验同级） | 修正后重试 |
| `GiftQty > Qty`（跨字段） | **`GIFT_QTY_EXCEEDS_QTY`（新增）** | 400 | 不落库 | 修正 `GiftQty` 或 `Qty` 后重试 |

> `GIFT_QTY_EXCEEDS_QTY` 是**追加**到 `KDS-08` §10.6 错误码表的新行，符合「错误码号段只增不改」红线。跨字段关系属载荷语义错误（与状态无关），故用 400 而非 `CANCEL_EXCEEDS_REMAINING` 那类 409。
> 载荷校验失败**不写 `EventLog`**（与现有行为一致：先过 schema/校验，再进事件表）。

---

## 3. 向后兼容规则

### 3.1 服务端解析算法（顺序执行，唯一口径）

对每条 `DishLine`：

1. **`GiftQty` 是否出现**（key 存在且非 null）？
   - **出现** → 显式值 `G`，进入第 2 步。
   - **未出现** → 进入第 4 步（旧 POS 路径）。
2. **校验 `G`**：是 number、`G ≥ 0`、`G` 为 `0.001` 整数倍、`G ≤ Qty`。任一失败 → 按 §2.4 拒绝。
3. **`IsGift` 冲突检查**：若同时出现 `IsGift` 且 `IsGift != (G > 0)` → 写一条结构化 `Warning` 日志（`EventId` / `PosOrderNo` / `LineNo` / `GiftQty` / `IsGift`），**以 `GiftQty` 为准，不拒单**。
4. **`GiftQty` 未出现**（兼容路径）：
   - `IsGift == true` → `GiftQty := Qty`（**旧 POS 整行赠，行为零变化**）
   - `IsGift == false` / `IsGift` 缺省 → `GiftQty := 0`
5. **落库**：`OrderDetail.IsGift := (GiftQty > 0)`（派生列重算）。

> `null` **不等于** 0：`GiftQty: null` 是类型错误（schema `type: number`），直接 `VALIDATION_FAILED`。「清除赠菜」的正确发法是 `GiftQty: 0`。

### 3.2 旧 POS → 新 POS 转换表（全组合，逐条判定）

| # | 输入 `GiftQty` | 输入 `IsGift` | 结果 `GiftQty` | 结果 `IsGift` | 合法 | 判定依据 / 备注 |
|:-:|---|---|---|:-:|---|---|
| 1 | 不出现 | 不出现 | `0` | false | ✅ | 旧 POS 普通行，**零行为变化** |
| 2 | 不出现 | `true` | `Qty` | true | ✅ | **硬规则**：旧 POS 整行赠 → 兼容为全赠 |
| 3 | 不出现 | `false` | `0` | false | ✅ | 旧 POS 普通行 |
| 4 | `0` | 不出现 / `false` | `0` | false | ✅ | 新 POS 明确「无赠菜」 |
| 5 | `0` | `true` | `0` | **false** | ✅ + `Warning` | **矛盾输入**：以 `GiftQty` 为准，赠标记消失（见待裁决 #3） |
| 6 | `Qty` | 不出现 / `true` | `Qty` | true | ✅ | 全赠（新 POS 表达方式） |
| 7 | `0 < G < Qty` | 不出现 / `false` | `G` | **true** | ✅ + `Warning`(若 `IsGift=false`) | 部分赠；`IsGift` 由派生纠正 |
| 8 | `0 < G < Qty` | `true` | `G` | true | ✅ | 新 POS 正常部分赠 |
| 9 | `> Qty` | 任意 | — | — | ❌ | 400 `GIFT_QTY_EXCEEDS_QTY` |
| 10 | `< 0` | 任意 | — | — | ❌ | 400 `VALIDATION_FAILED` |
| 11 | 非 `0.001` 整数倍（如 `1.0005`） | 任意 | — | — | ❌ | 400 `VALIDATION_FAILED`（不静默舍入） |
| 12 | `null` | 任意 | — | — | ❌ | 400 `VALIDATION_FAILED`（`null` ≠ 0） |
| 13 | 超 `decimal(18,3)` 上限 | 任意 | — | — | ❌ | 400 `VALIDATION_FAILED` |

### 3.3 兼容边界说明

- **旧 POS 不会因为新 schema 挂掉**：`DishLine` 是 `additionalProperties:false`，新增的是**可选字段**，旧 POS 不发就不受影响；**反向有风险**——旧 KDS 收到 `GiftQty` 会因未知字段 400，所以**上线顺序必须是：先升级 KDS（schema + 校验 + 落库），再让 POS 发 `GiftQty`**。
- **协议版本不升 major**：可选字段 + 旧路径等价，`ProtocolVersion` 仍为 `1.x`。
- **`IsGift` 不再计入「POS 与 KDS 的权威字段」**：POS 仍可发，KDS 只当兼容输入；KDS 回执里的 `IsGift` 是派生输出，POS 不应据此回写自己账单。
- **对账影响**：`GiftQty ≤ Qty` 与 `RemainingQty` 无关，不改任何份数递减公式（`RemainingQty = Qty − CancelledQty − CompletedQty` 原样保留）。
- **合菜归集**：7 项 `MergeKey` 条件**不动**（赠菜不单独拆卡），聚合侧只加一个求和量 `ΣGiftQty`。

---

## 4. 入站/出站契约 diff（可直接贴进实现卡）

### 4.1 inbound `Order.Create` / `Order.Update` → `Payload.Lines[]`（元素 = `common.schema.json#/$defs/DishLine`）

| 字段 | 类型 | 必填 | 变更 | 说明 |
|---|---|:-:|---|---|
| `LineNo` | int ≥1 | ✅ | 不变 | 加菜必须新 `LineNo`（§4.6.1） |
| `Qty` | number, `multipleOf .001`, `min 0` | ✅ | 不变 | 整行份数；**`GiftQty` 的上界就是它** |
| **`GiftQty`** | number, `multipleOf .001`, `min 0` | ❌ | **新增（可选）** | 赠菜份数；`Order.Update` 中为整行目标值 |
| `IsGift` | boolean, default false | ❌ | **语义变更** | 兼容输入，仅在 `GiftQty` 缺省时生效；落库值恒派生 |
| `Unit` | string ≤16 | ❌ | 不变 | `GiftQty` 沿用同行单位 |
| `IsRush` / `Spec` / `Taste` / `Method` / `DishName` / `DishItemId` / `ItemCode` / `UnitPrice` / `Amount` / `WaiterName` / `SourceTableId` / `IsComboItem` / `ComboNo` / `ComboName` / `ComboSeq` / `ComboItemTotal` / `Toppings[]` / `SpecialFlags` / `TargetStationIds` | — | — | 全部不变 | 配菜 **不单独带 `GiftQty`**（跟主菜一起赠/不赠，D18） |

**schema 补丁（贴进 `common.schema.json` 的 `DishLine.properties`，紧跟 `IsGift`）**

```json
"GiftQty": {
  "$ref": "#/$defs/Qty",
  "description": "赠菜份数（该行 Qty 份中有几份是赠菜）。0 ≤ GiftQty ≤ Qty；缺省时按兼容规则解析：IsGift=true → GiftQty=Qty，否则 0。IsGift 为派生位（≡ GiftQty > 0）"
}
```

> `$ref` 指向 `#/$defs/Qty`（`number` / `multipleOf 0.001` / `minimum 0`），与 `Qty` 精度完全对齐；`≤ Qty` 与 `≤ decimal(18,3)` 由服务端校验。
> **不要把 `GiftQty` 加进 `DishLine.required`**。

### 4.2 `Order.Update` 行语义（必须写进实现卡）

- 行按键 `PosOrderNo + LineNo` 定位，命中则**整行覆盖**（沿用现语义），未命中则新增。
- 因此改 `Qty` 时**必须同时发 `GiftQty`**：`Qty: 5→1`、原 `GiftQty=2` 且新事件不带 `GiftQty` → 按 §3.1 第 4 步解析（`IsGift` 缺省 → `GiftQty=0`），**不会保留 2**；若显式发 `GiftQty=2` 则 `2 > 1` → 400 `GIFT_QTY_EXCEEDS_QTY`。
- 这是「全量覆盖」而非 patch 语义带来的副作用，是否改为「缺省保留库值」见待裁决 #2。

### 4.3 outbound `Item.Complete`（`outbound.schema.json#/$defs/ItemComplete.Payload`）

| 字段 | 变更 | 说明 |
|---|---|---|
| `PosOrderNo` / `LineNo` / `DetailId` / `Stage` / `CompletedQty` / `Qty` / `RemainingQty` / `IsFullComplete` / `TerminalId` / `StationId` / `CompletedAt` / `StageElapsedSeconds` / `ProducedSeconds` / `SkippedStages` | 不变 | — |
| **`GiftQty`** | **新增（可选透出）** | number，整行赠菜份数；**不是本次完成份数**，与 `CompletedQty` 无运算关系；`GiftQty > 0` 时 POS 可据此标记赠菜 |
| **`IsGift`** | **新增（可选透出）** | boolean，= `GiftQty > 0`；给只能读布尔的旧 POS 兜底，**不是新权威** |

> outbound `Payload` 本就是 `additionalProperties: true`，只加声明不改结构，POS 忽略这两个字段不会坏；但 **POS 对接文档必须登记**（与 §10.9 同级的「可选透出」约定）。

### 4.4 outbound `Item.Cancelled`（`outbound.schema.json#/$defs/ItemCancelled.Payload`）

| 字段 | 变更 | 说明 |
|---|---|---|
| `PosOrderNo` / `LineNo` / `DetailId` / `CancelledQty` / `Qty` / `RemainingQty` / `IsFullCancel` / `Reason` / `CancelledAt` / `Source` | 不变 | 仅 KDS 主动取消（跨日清理）时发，v6.99 口径不变 |
| **`GiftQty`** | **新增（可选透出）** | 整行赠菜份数快照，不因退菜递减（§5.3） |
| **`IsGift`** | **新增（可选透出）** | = `GiftQty > 0` |

### 4.5 出站 `Item.Undo` / `Order.Done` / `Item.Void`

**不改**。撤销只回退阶段状态，不触碰 `GiftQty`；`Order.Done` 不含明细字段。

---

## 5. 报表口径

### 5.1 两个指标必须分开命名（这是 CR 的核心诉求）

| 指标 | 定义 | 取值 | 单位 | 一处 SQL 口径 |
|---|---|---|:-:|---|
| **`GiftCount`（赠菜明细行数）** | 赠菜**明细行**的条数，一行只算 1 次（不论赠几份） | `count(*) where GiftQty > 0` | 条 | `COUNT(CASE WHEN GiftQty > 0 THEN 1 END)` |
| **`GiftQty`（赠菜份数合计）** | 赠菜**份数**求和 | `ΣGiftQty` | 份 | `COALESCE(SUM(GiftQty), 0)` |

> `GiftCount` **保持现有字段名与语义**（PRD 原文「赠菜明细数」就是行数），仅**补注口径为 `GiftQty > 0` 的行数**，避免与新增的份数列混淆。
> 新增份数列命名为 `GiftQty`（与 `CancelledQty` / `RemindQty` / `TimeoutQty` / `VoidQty` 同构），UI 列头写「赠菜份数」，**不得写「赠菜数」**。

### 5.2 受影响的统计 / 不受影响的统计

| 统计项 | 是否受影响 | 口径结论 |
|---|:-:|---|
| `DailyStoreStat.GiftCount` / `DailyDimStat.GiftCount` | ⚠️ **口径需补注** | 仍是行数；赠菜行数在部分赠场景下**不会因 `GiftQty` 变小**（1 份赠 / 5 份赠都算 1 行） |
| `DailyStoreStat.GiftQty` / `DailyDimStat.GiftQty` | 🆕 **新增** | 份数合计；历史数据不可回溯（`CalcVersion` +1） |
| `TotalQty`（下单份数，含赠菜） | ❌ 不变 | 赠菜是后厨要做的，**计入总份数**（现状已如此，不因 `GiftQty` 改变） |
| `OutputQty`（已出品份数） | ❌ 不变 | 与赠/不赠无关 |
| `CancelledQty` / `CancelledCount` / `CancelledAmount` | ❌ 不变 | 退菜口径不引入赠菜维度（见 §5.3 快照口径） |
| `RemindQty` / `RemindCount` / `TimeoutQty` / `TimeoutCount` | ❌ 不变 | — |
| `VoidQty` / `VoidAmount` | ❌ 不变 | 报损口径不变 |
| 热销/退单/催单/易超时 Top10（`DailyDimStat`） | ❌ 排序不变 | 如需「赠菜 Top10」，按 `SUM(GiftQty)` 新开榜单，不改现有榜单 |
| **所有金额（`UnitPrice` / `Amount` / `CancelledAmount` / `VoidAmount`）** | ❌ **完全不变** | **金额权威在 POS，KDS 只存与求和、绝不重算**。赠菜金额可能被 POS 推成 0 或折后价，KDS 原样透传展示；`GiftQty` **不参与任何金额运算**，报表页照旧标注「金额数据来自 POS」 |

### 5.3 快照口径（关键取舍，需 PM 确认）

`GiftQty` 是**下单/改单时刻的赠菜份数快照**，**不随后续 `CancelledQty` 或 `CompletedQty` 递减**。理由：

- POS 只告诉我们「这一行 5 份里有 1 份是赠」，**没告诉我们退掉的 2 份是赠还是非赠**；任何自动扣减都是猜。
- KDS 自行按比例扣减，会让「赠菜份数」与 POS 账单永久对不上账。
- 后果必须写清：`Qty=5, GiftQty=1, CancelledQty=4` 时，报表仍计「1 行、1 份赠菜」，而实际剩余 1 份可能不是赠菜。**这是已知口径缺口**，列为待裁决 #1。

---

## 6. 边界用例表（实现按此写测试，正反各至少 1 条）

> 「合法」= 事件被接受并落库；「非法」= 整条事件被拒、**不落任何业务数据**（同现有校验失败行为）。

| # | 输入 | 期望行为 | 合法 |
|:-:|---|:-:|:-:|
| 1 | `Qty=5, GiftQty=0`（`IsGift` 缺省） | 落库 `GiftQty=0, IsGift=false`；屏幕**不显示**「赠 X 份」；三视图外观与现状一致 | ✅ |
| 2 | `Qty=2, GiftQty=2`（全赠） | `GiftQty=2, IsGift=true`；显示 `2 份 · 赠 2 份`；`ΣGiftQty += 2` | ✅ |
| 3 | `Qty=5, GiftQty=1`（部分赠） | `GiftQty=1, IsGift=true`；显示 `5 份 · 赠 1 份`；报表 `GiftCount +1`、`GiftQty +1`（**不是 +5**） | ✅ |
| 4 | `Qty=5, GiftQty=6` | 拒绝，`400 GIFT_QTY_EXCEEDS_QTY`；库里无该行/该行原值不变 | ❌ |
| 5 | `Qty=5, GiftQty=-1` | 拒绝，`400 VALIDATION_FAILED`（schema `minimum:0`） | ❌ |
| 6 | `Qty=5, GiftQty=-0.001` | 同上，拒绝（负数最小刻度也不放过） | ❌ |
| 7 | `Qty=5, GiftQty=1.0005`（非 0.001 整数倍） | 拒绝，`400 VALIDATION_FAILED`；**不得静默四舍五入成 1.001** | ❌ |
| 8 | `Qty=5, GiftQty=1.001`（合法三位小数） | 接受，落库 `1.001` | ✅ |
| 9 | `Qty=999999999999999.999, GiftQty=999999999999999.999` | 接受（正好 `decimal(18,3)` 上限） | ✅ |
| 10 | `GiftQty=1000000000000000`（超 15 位整数） | 拒绝，`400 VALIDATION_FAILED`（反序列化/精度校验） | ❌ |
| 11 | 旧 POS：`Qty=5, IsGift=true`，**无 `GiftQty` 键** | 落库 `GiftQty=5, IsGift=true`（**整行赠**）；与改动前完全一致 | ✅ |
| 12 | 旧 POS：`Qty=5, IsGift=false`，**无 `GiftQty` 键** | `GiftQty=0, IsGift=false` | ✅ |
| 13 | 旧 POS：`Qty=5`，`IsGift`/`GiftQty` **都没有** | `GiftQty=0, IsGift=false`（`DishLine` 的 `required` 不含二者） | ✅ |
| 14 | `IsGift=true` + `GiftQty=0`（矛盾） | 接受，落库 `GiftQty=0, IsGift=false`，记 `Warning`（结构化日志含 `EventId/LineNo`）；屏幕无赠标记 | ✅ |
| 15 | `IsGift=false` + `GiftQty=3`（矛盾） | 接受，落库 `GiftQty=3, IsGift=true`，记 `Warning`；屏幕显示 `赠 3 份` | ✅ |
| 16 | `GiftQty=null` | 拒绝，`400 VALIDATION_FAILED`（`null` ≠ 0；清赠菜要发 `0`） | ❌ |
| 17 | 合菜聚合：3 行同名（`Qty=5,Gift=1` / `Qty=2,Gift=2` / `Qty=1,Gift=0`），7 项 `MergeKey` 全开 | 合成 1 张卡（**不因赠/不赠拆卡**）；卡内 `ΣQty=8`、`ΣGiftQty=3`，显示 `8 份 · 赠 3 份`；`DetailCount=3` | ✅ |
| 18 | 合菜聚合：`ΣGiftQty = 0`（全部 `GiftQty=0`） | 卡片**不显示**赠菜后缀，与现状完全一致（避免全店满屏「赠 0 份」） | ✅ |
| 19 | `Order.Update` 把 `Qty 5→1`，原 `GiftQty=2`，新行**不带** `GiftQty` | 按全量覆盖 + §3.1 规则 4：`GiftQty` 解析为 0（`IsGift` 也缺省时）；若显式带 `GiftQty=2` → `400 GIFT_QTY_EXCEEDS_QTY` | ✅ / ❌ |
| 20 | `Order.Update`：`Qty=5, GiftQty=1 → Qty=5, GiftQty=0`（取消赠送） | 接受，`GiftQty=0, IsGift=false`；屏幕赠标记消失；报表已聚合的历史日数据不回改 | ✅ |
| 21 | 部分划单：`Qty=5, GiftQty=1`，划 2 份 | `CompletedQty=2`、`GiftQty` **仍为 1**；回执 `Item.Complete` 带 `GiftQty=1`；`RemainingQty=3` 公式不变 | ✅ |
| 22 | 部分退菜：`Qty=5, GiftQty=1`，退 4 份 | `CancelledQty=4`、`GiftQty` **仍为 1**（快照口径，见 §5.3）；报表计 1 行 1 份赠菜 | ✅（已知口径缺口） |
| 23 | 称重菜：`Qty=0.5, GiftQty=0.25` | 接受（不受 `QtyStep` 约束，仅受 `≤ Qty` 与 0.001 精度约束） | ✅ |
| 24 | 套餐子项：`ComboNo` 相同、各子项独立带 `GiftQty` | 各子项独立落库与聚合；**套餐本体行不存在**（原有规则）；`ΣGiftQty` 只由子项构成 | ✅ |
| 25 | 同一 `EventId` 重投（含 `GiftQty`） | 幂等命中，返回首次结果，`GiftQty` **不重复累加**（`GiftQty` 是目标值不是增量） | ✅ |
| 26 | 旧库存量数据：`IsGift=1` 的行在迁移后 | 回填后 `GiftQty = Qty`；不变式 `IsGift ≡ GiftQty>0` 成立（见 §7.3） | ✅ |

> **最容易实现跑偏的三处**：① 第 13/14 条——把「字段缺省」当 0 直接落库，会让旧 POS 的整行赠在 `IsGift=true` 时被清零（正向兼容被破坏）；② 第 3 条——报表把 `GiftQty` 当成行数累计（`GiftCount` 与 `GiftQty` 混用）；③ 第 17 条——有人顺手把「赠/不赠」加进 `MergeKey` 的第 8 项，直接违反 D3。

---

## 7. DDL 变更（双引擎逐表对齐）

### 7.1 `OrderDetail` 加列

**SQLite（`docs/Prd/KDS-DDL-SQLite.sql`，紧跟 `IsGift`）**

```sql
    IsGift                          INTEGER NOT NULL DEFAULT 0,
    GiftQty                         REAL    NOT NULL DEFAULT 0,      -- 赠菜份数（0 ≤ GiftQty ≤ Qty）；IsGift 为派生位（≡ GiftQty > 0）
```

**SQL Server（`docs/Prd/KDS-DDL-SqlServer.sql`，紧跟 `DF_OrderDetail_Ig`）**

```sql
    IsGift                          bit              NOT NULL CONSTRAINT DF_OrderDetail_Ig  DEFAULT 0,
    GiftQty                         decimal(18,3)    NOT NULL CONSTRAINT DF_OrderDetail_Gq  DEFAULT 0,
```

对齐要点：类型（`REAL` ↔ `decimal(18,3)`）、`NOT NULL`、默认值 0、**不加 CHECK 约束**（现有两份 DDL 零 `CHECK`，保持一致；`0 ≤ GiftQty ≤ Qty` 由领域校验 + 契约测试守卫。若 PM 要求 DB 兜底，SQL Server/SQLite 都支持 `CHECK (GiftQty >= 0 AND GiftQty <= Qty)`，但需先解决 `Order.Update` 改 `Qty` 时的校验顺序，故本期不引入）。

### 7.2 L3 统计表加列（报表份数口径所需）

```sql
-- SQLite：DailyStoreStat / DailyDimStat
    GiftQty                         REAL    NOT NULL DEFAULT 0,      -- 赠菜份数合计（ΣGiftQty）
-- SQL Server：DailyStoreStat / DailyDimStat
    GiftQty                         decimal(18,3) NOT NULL CONSTRAINT DF_DailyStoreStat_Gq DEFAULT 0,
    GiftQty                         decimal(18,3) NOT NULL CONSTRAINT DF_DailyDimStat_Gq   DEFAULT 0,
```

表数/索引数不变（**仍 29 表 / 72 索引**）。**索引建议（可选，本期默认不加）**：若赠菜报表需要按日筛 `GiftQty > 0`，可加 `IX_OrderDetail_Biz_Gift (BusinessDate, GiftQty)`；加则索引数 73，需与 PM 的索引预算一并确认。

### 7.3 存量数据回填（**不许漏，漏了不变式就破**）

```sql
-- 迁移顺序：① 加列（DEFAULT 0）→ ② 回填 → ③ 上线新读写代码
UPDATE OrderDetail SET GiftQty = Qty WHERE IsGift = 1;   -- 幂等，重复执行结果相同
```

- 不回填的后果：旧库所有 `IsGift=1` 行 `GiftQty=0`，`IsGift ≡ GiftQty>0` 立刻不成立，屏幕「赠」标签与份数文案自相矛盾。
- 回填是**一次性**的；之后 `GiftQty` 只由入站事件写入，**不做任何 SQL 反推**（日志/轨迹零反查红线）。
- SQLite `REAL` 与 SQL Server `decimal(18,3)` 的比较/聚合：`GiftQty` 全部为 0.001 整数倍，求和无精度漂移；SQLite 侧报表用 `ROUND(SUM(GiftQty), 3)` 收敛（与现有份数口径一致）。

### 7.4 双引擎契约测试（兜底）

按项目铁律补一条契约测试：同一份 `Order.Create`/`Order.Update`（含 `GiftQty` 边界值）分别打到 SQLite 与 SQL Server 测试库，断言 `OrderDetail.GiftQty` / `IsGift` / L3 聚合 `GiftQty` **结果集完全一致**。

---

## 8. PRD 变更清单（**只列清单，不改原文**，落笔由 PM 决定）

| # | 文件 | 位置（章/行锚点） | 要改什么 | 性质 |
|:-:|---|---|---|---|
| 1 | `docs/Prd/KDS-05-业务规则.md` | §4.3 表格「赠菜」行（约 L42） | 「仅标记 `IsGift = true`」→ 改为 `GiftQty` 份数口径 + `IsGift` 派生 + 旧 POS 兼容句（§3.1） | 改口径 |
| 2 | `docs/Prd/KDS-07-数据库与数据字典.md` | §9.4 `OrderDetail` 表（`IsGift` 行后，约 L705） | 加 `GiftQty` 行（`decimal(18,3)` / 非空 / 默认 0 / 赠菜份数，0 ≤ GiftQty ≤ Qty）；`IsGift` 说明改「派生：≡ GiftQty > 0」 | 加字段 |
| 3 | 同上 | §9.22 `DailyStoreStat`（约 L1563） | `GiftCount` 补注「赠菜明细**行数**」；新增 `GiftQty` 行「赠菜**份数合计**」 | 补注 + 加列 |
| 4 | 同上 | §9.23 `DailyDimStat`（约 L1622） | 同上 | 补注 + 加列 |
| 5 | `docs/Prd/KDS-08-接口契约.md` | §10.3 `Order.Create` Payload 示例（约 L99 的 `IsGift` 行附近） | 示例明细加 `"GiftQty": 1`；补一句字段表/说明：可选、缺省语义、`≤ Qty` | 加字段 |
| 6 | 同上 | §10.3 `Order.Update` 行 + 说明段（约 L50 / L76–123） | 明确「行是全量覆盖，改 `Qty` 必须同时带 `GiftQty`」 | 补规则 |
| 7 | 同上 | §10.4 `Item.Complete` / `Item.Cancelled` 的 Payload 要点列（L137–138） | 各加「可选透出 `GiftQty`（整行赠菜份数）/ `IsGift`（派生）」 | 加字段 |
| 8 | 同上 | §10.6 错误码表（约 L356，`VALIDATION_FAILED` 之后） | 追加 `GIFT_QTY_EXCEEDS_QTY` \| 400 \| 赠菜份数超过整行份数 \| 修正 `GiftQty`/`Qty` 后重试 | 追加一行 |
| 9 | `docs/Prd/KDS-11-总部汇总与上云.md` | 上报结构 `Details[]`（L206） | 字段串加 `GiftQty`（与 `IsGift` 并存） | 加字段 |
| 10 | `docs/Prd/KDS-04-屏幕视图与UI规格.md` | §3.1 桌台卡逐条 / §3.2 合菜卡行 / §3.3 单菜视图 ④份数列 | 份数显示规则：`GiftQty > 0` 时 `{Qty} 份 · 赠 {GiftQty} 份`，合菜卡为 `ΣQty 份 · 赠 ΣGiftQty 份`；`=0` 不显示 | 显示口径 |
| 11 | `docs/Prd/KDS-09-多语言与国际化.md` + `docs/Design/2026-10-24-语言包key清单.md` + `docs/Design/lang/{zh-CN,en-US,zh-TW}.json` | §11 语言包 | 新增 2 个 key（下表），三份语言包同步 761 → 763，占位符三语一致（§11.7 自检） | 加 key |
| 12 | `docs/Prd/schema/common.schema.json` | `$defs/DishLine.properties`（`IsGift` 之后） | 加 `GiftQty`（§4.1 补丁） | 契约 |
| 13 | `docs/Prd/schema/outbound.schema.json` | `ItemComplete.Payload` / `ItemCancelled.Payload` | 各加可选 `GiftQty` / `IsGift` 声明（`additionalProperties:true` 下仅补文档性声明） | 契约 |
| 14 | `docs/Prd/KDS-DDL-SQLite.sql` / `KDS-DDL-SqlServer.sql` | `OrderDetail` / `DailyStoreStat` / `DailyDimStat` | 按 §7.1–§7.2 加列 | DDL |
| 15 | `docs/Prd/KDS-00-版本记录.md` | §0 版本表首行 | 追加一行：v7.2 —— CR-001 `GiftQty` 赠菜份数（契约/DDL/报表口径/语言包） | 版本日志 |
| 16 | `docs/Prd/KDS-03-状态机与营业日规则.md` | §2.16.2 `NotifyFlags` 说明（L730） | **不改**，但建议加一句「`NotifyFlags` 位 4 与 `OrderDetail.IsGift` 双轨并存，本次不合并」——是否加由 PM 定（待裁决 #6） | 待定 |

**新增语言包 key（三语必须同时加，占位符一致）**

| key | zh-CN | en-US（待母语复核） | zh-TW |
|---|---|---|---|
| `common.qty.withGift` | `{qty} 份 · 赠 {giftQty} 份` | `{qty} pcs · {giftQty} gift` | `{qty} 份 · 贈 {giftQty} 份` |
| `scr.merge.summaryWithGift` | `{n} 桌 · 共 {qty} 份 · 赠 {giftQty} 份` | `{n} tables · {qty} pcs · {giftQty} gift` | `{n} 桌 · 共 {qty} 份 · 贈 {giftQty} 份` |

> **不改** `scr.merge.row.qty` / `scr.merge.summary` 的占位符集合——改占位符会同时触发三语改文案 + §11.7 占位符自检，且 `GiftQty=0` 时仍要走旧 key。新增 key 与旧 key 按 `GiftQty` 是否为 0 二选一。
> 既有 `status.badge.gift`（「赠」紫徽标）**保持不变**，`GiftQty > 0` 时照旧显示。

---

## 9. 待 PM 裁决（我不自行拍板的部分）

| # | 问题 | 本方案的默认取值 | 不裁决的后果 |
|:-:|---|---|---|
| 1 | `GiftQty` 是否随退菜/划单递减？ | **不递减（快照口径）** | 报表「赠菜份数」与实际剩余可能不一致（§5.3），需在报表脚注写清 |
| 2 | `Order.Update` 行是「全量覆盖」还是「缺省保留」？ | **全量覆盖**（沿用现语义），故要求 POS 每次带 `GiftQty` | 若 POS 无法保证，改数量会静默清掉赠菜份数 |
| 3 | `IsGift` 与 `GiftQty` 冲突时以谁为准？ | **以 `GiftQty` 为准 + `Warning`，不拒单** | 若要求拒单，`IsGift=true + GiftQty=0` 会 400，联调期易误伤旧适配器 |
| 4 | L3 两张统计表是否本期就加 `GiftQty` 列？ | **加**（报表要出份数 KPI），`CalcVersion` +1 | 不加则报表只能出行数，CR-001 的「几份」诉求在报表侧落空 |
| 5 | 新增错误码 `GIFT_QTY_EXCEEDS_QTY`（400）是否接受？ | 接受，追加进 §10.6 | 若拒绝，只能统一回 `VALIDATION_FAILED`，POS 排障信息变少 |
| 6 | `NotifyFlags` 位 4（赠菜）与 `OrderDetail.IsGift` 双轨是否统一？ | **本次不动**，`NotifyFlags` 仍按 POS 透传 | 两处可能不一致，报表/展示以谁为准需要一句话口径 |
| 7 | 称重菜 `GiftQty` 不受 `QtyStep` 约束是否接受？ | **接受**（赠 0.25 斤合法） | 若要按步长校验，需 POS 把赠菜量对齐步长，联调成本上升 |
| 8 | 英文文案 `{qty} pcs · {giftQty} gift` 是否可用？ | 待母语复核（§11.6 要求） | 语言包 verified 标记无法回收，G3 门禁过不了 |
| 9 | 上线顺序：先升级 KDS 再放开 POS 发 `GiftQty`？ | **硬要求**（旧 KDS + strict schema 会 400） | 顺序反了会造成新 POS 下单全量失败 |

---

## 10. 与本卡无关但被扫到的既有不一致（仅告知 PM，未改）

1. `KDS-08` §10.3 的 `Order.Create` **示例用的是 `Items[]`，而 schema 用的是 `Lines[]`**（`inbound.schema.json#/$defs/OrderCreate.Payload.Lines`）——示例与契约不一致，建议 PM 一并修正（本次 CR 只加字段，不顺手改示例结构，避免混入无关 diff）。
2. `KDS-07` §9.4 表格中 `VoidQty` / `VoidReasonCode` 等若干行的「可空」「默认」两列只有单个值（排版错位），与 §7 混排；不影响本次口径，记录备查。
