# KDS 核心引擎 · 领域模型与接口契约

> **卡**：t_90a5ae74（architect 设计卡）· **基线**：PRD v7.12 · **产出**：`docs/Design/core-engine-design.md`（卡上写作 `docs/design/`，本仓 `docs/Design/` 为既有目录，Windows 下同一路径）
> **用途**：供 coder 按 test-first 实现的**唯一契约源**；tester 据此写边界用例。本文**不含生产代码、不改 PRD、不改 DDL**。
> **状态**：draft v1.0，**无待定项**；口径冲突一律标注「待 PM 裁决」并给出建议（见 §7）。

---

## 0. 读法与约定

### 0.1 真值顺序（冲突时按此裁决）

1. **`01 §1.6` D 表**（D1–D19）——最高；
2. `03 §2.15` 状态总表 + `02 §2.2/§2.3/§2.4/§2.6/§2.7`（核心引擎口径）；
3. `05 §4`（业务规则）+ `08 §10.5/§10.6/§10.7`（接口与错误码）；
4. `07 §9`（字段级数据字典）；
5. `docs/Prd/schema/*.json`（机器可读契约）；
6. 两份 DDL SQL 文件——**当前落后于 PRD，见 §0.3**。

### 0.2 本卡范围与非范围

| 在范围内（核心引擎） | 不在范围内（别的卡/别的模块） |
|---|---|
| 状态机、阶段推进、撤销判定、MergeKey、档口反选、行可见性、划单/部分划单/退菜受理、变更计划与写路径契约 | 打印子系统（12）、统计预聚合与归档（07 §9.22–9.24）、认证/会话（10 §13.11）、上云（11）、前端渲染（04）、DB 方言翻译器 |

> 归集、可见性、划单是**同一份内存投影**上的三个纯函数；本卡把它们放在一起定义，避免三处各写一套口径。

### 0.3 ⚠️ DDL 落后清单（实现前必须知道）

两份 DDL SQL 头部为 **v6.64**，缺 PRD v7.5–v7.12 的列。`07 §9` 多处已注明「两份 DDL 的增量由实现卡执行」。**本卡的设计以 `07 §9` 字段为准**，DDL 需要一张对齐卡（建议 PM 单开）。

| 表 | DDL 缺的列 | 出处 |
|---|---|---|
| `TerminalConfig` | `VisibleStages`、`TableIds`、`TableAreaIds`、`Merge_Topping_Prep/Cook/Expo`、`MergeRuleByStageJson` | 07 §9.2（v7.5/7.9/7.11） |
| `OrderDetail` | `IsAdded`、`LastBumpStage`、`LastBumpTerminalId`、`LastBumpOperator`、`LastBumpAt`、`TotalTimeoutSource` | 07 §9.4（v7.5） |
| `OperationLog` | `BatchUid`、`RedoOfOperationUid`、`RedoAt` | 07 §9.12（v7.5） |
| `OrderTableRel` | `OpenedAt` | 07 §9.8（v7.5） |
| `DishItem` | `SearchIndex` | 07 §9.5（v7.5） |
| `DishType` | `DefaultTotalTimeoutSeconds` | 07 §9.6（v7.5） |
| `Station` | 多出 `Role` 列（**v7.7 已删除**）+ 索引 `IX_Station_Role` | 07 §9.9 / 9A.7 |

> 影响：DDL 未对齐前，`OrderDetail` 的 `IsAdded`/`LastBump*` 与 `TerminalConfig.VisibleStages` **在库里不存在**，实体映射会直接编译/运行失败。coder 起手第一件事是确认对齐卡已落地。

### 0.4 通用类型约定

| 逻辑类型 | C# | 约定 |
|---|---|---|
| 主键 | `Guid` | 小写带横线（`"D"`）；`Guid.Empty` = 无桌台哨兵（禁止用 `null` 表达"没有"） |
| 数量 | `decimal` | 口径 `decimal(18,3)`；进领域前一律 `QtyMath.Normalize(x) = decimal.Round(x, 3, MidpointRounding.AwayFromZero)` |
| 时间 | `DateTimeOffset` | ISO 8601 带时区；**策略一律由调用方传 `now`**，Core 不读 `DateTimeOffset.Now` |
| 枚举 | `enum` | 存 TEXT/PascalCase 字符串；**禁止存 int**（除 `NotifyState` / `VoidReasonCode` 这类号段，见 §2.1.6） |
| 多语言 | `string`（LocalizedText JSON） | 归集只认 `MainLang`（§3.2），显示才按屏语言 |
| 集合型配置 | `IReadOnlySet<Guid>` / `IReadOnlySet<string>` | 由逗号串在 Master 启动/配置变更时投影，**运行期不解析字符串** |

**数量比较**：`QtyMath` 是唯一入口，策略内**禁止**直接 `==` 比较两个 `decimal` 数量；`QtyStep` 取模容差 `1e-6`（05 §4.6.2）。

```csharp
public static class QtyMath
{
    public const decimal Tolerance = 0.000001m;
    public const int Scale = 3;
    public static decimal Normalize(decimal value);
    public static bool IsZero(decimal value);                       // |v| <= Tolerance
    public static bool IsPositive(decimal value);
    public static bool IsMultipleOf(decimal value, decimal step);   // value > 0 && step > 0 && |value % step| <= Tolerance || |value % step - step| <= Tolerance
    public static decimal Remaining(decimal qty, decimal cancelledQty, decimal completedQty);  // Normalize(qty - cancelled - completed)
}
```

---

## 1. 领域实体清单

### 1.1 聚合划分（三条理由，先说清）

| 聚合根 | 成员 | 为什么这样切 |
|---|---|---|
| **`OrderDetail`（明细行）** | `OrderDetail` + 其 `OrderDetailStageLog` 行 | 热路径所有写操作（划单/撤销/退菜/通知）都是**单行**操作，乐观锁列在行上（`Version`），并发粒度 = 行。若挂在订单聚合上，一次划单要加载整单明细 → 违反红线 1 且并发冲突面被放大 |
| **`OrderHeader`（订单）** | `OrderHeader` | 只有整单级变更（`OrderStatus`、`CompletedAt`、`Version`）走订单聚合；订单内明细**不是**其集合成员（避免"改一行锁全单"） |
| **`OrderTableRel`（卡）** | `OrderTableRel` | 卡片身份由业务键 `(OrderId, TableId)` 决定（D10），一条关联=一卡；与明细是"引用"关系而非包含 |
| **参考数据（只读）** | `StoreConfig` / `TerminalConfig` / `DishItem` / `DishType` / `Station` / `Workflow` / `DiningTable` | **运行期只读快照**。Master 启动与 `ConfigVersion`/`Menu.Sync` 变更时重建，热路径**只读内存**；写它们的是管理端，不是引擎 |
| **日志/队列（追加写）** | `OperationLog` / `OrderDetailStageLog` / `EventLog` / `OutboxMessage` / `PrintJob` | 不是聚合根，是**一次事务里顺带写的从属记录**；只由命令处理流程创建，不允许业务代码随意改 |

> **推送链路不加载聚合**：屏幕数据来自 Master 内存投影（`LineSnapshot` + 卡片桶，见 §6.4），推送过程 0 次 DB 查询（红线 1）。

### 1.2 核心热路径实体（引擎要操作/读取的）

#### 1.2.1 `OrderDetail`（聚合根，可写）→ `Kds.Core.Domain.OrderDetail`

| 分组 | 字段（C#） | 类型 | 备注 |
|---|---|---|---|
| 标识 | `DetailId` / `OrderId` / `TableId` / `LineNo` | `Guid`,`Guid`,`Guid`,`int` | `(OrderId, LineNo)` 唯一；`TableId` 是分组键成分（D10） |
| 品项快照 | `DishItemId?` / `DishName` / `Spec` / `Taste` / `Method` / `Unit` | `Guid?`,`string`,… | 下单快照；改名不追溯（02 §2.3.5） |
| 数量 | `Qty` / `CompletedQty` / `CancelledQty` / `QtyStepSnapshot` | `decimal` | **`RemainingQty` 不落库**（派生，见 1.4）；`CompletedQty` = 当前阶段已划份数（推进下一阶段归零，`Done` 定格 `Qty − CancelledQty`，v7.13 口径 A） |
| 主状态 | `WorkflowStage` / `StageStatus` / `StagePathSnapshot` | `WorkflowStage`,`StageStatus`,`string` | 8 态 + 4 态（§2.1） |
| 阶段计时 | `StageBeginTime?` / `StageCompleteTime?` / `StageElapsedSeconds?` / `StageStandardSeconds?` | `DateTimeOffset?`,`int?` | 阶段时长**只记录不判定**（05 §4.4.1） |
| 档口 | `CurrentStationId?` | `Guid?` | **随阶段重算**（02 §2.2.1）；多档口看 `MatchedStationIds`（不落库） |
| 计时/超时 | `LastFireAt?` / `FirstFireAt?` / `TotalWaitBeginTime` / `TotalTimeoutSeconds` / `TotalTimeoutSource` / `ProducedAt?` / `ProducedSeconds?` / `IsTimeout` / `TimeoutSeconds?` | — | 超时 = `ProducedAt - LastFireAt > 阈值`（05 §4.4.1） |
| 通知单 | `NotifyState` / `NotifyFlags` / `HoldCount` / `HoldAccumSeconds` / `IsHold` / `IsFire` | `NotifyState`,`NotifyFlags`,`int`,`bool` | `IsHold/IsFire` 是 `NotifyState` 的**派生冗余** |
| 退/报损 | `CancelAt?`/`CancelBy?`/`CancelReason?` / `VoidQty`/`VoidReasonCode?`/`VoidRemark?`/`VoidAt?`/`VoidBy?` / `IsCancel` | — | `IsCancel ≡ CancelledQty == Qty`（派生位，禁止用它判部分退） |
| 标记 | `IsGift`/`GiftQty` / `IsRush` / `IsRemind`/`RemindCount`/`RemindAt?` / `IsAdded` / `IsComboItem`/`ComboNo?`/`ComboName?`/`ComboSeq?`/`ComboItemTotal?` / `SpecialFlags?` | — | `IsGift ≡ GiftQty > 0`（CR-001 双轨，以 `GiftQty` 为权威） |
| 跨日 | `IsCrossDay` / `CrossDayDays` / `ClosedAt?` / `ClosedReason?` | `bool`,`int` | 03 §2.14 |
| 最后出手 | `LastBumpStage?` / `LastBumpTerminalId?` / `LastBumpOperator?` / `LastBumpAt?` | — | v7.5；支撑"只看本机完成"与 5 秒重划 UI |
| 营业日快照 | `BusinessDate` / `MealPeriod?` | `DateOnly`/`string?` | 入库快照、**永不重算**（03 §2.13.2） |
| 并发/审计 | `Version` / `StatusUpdatedAt` / `CreatedAt`/`UpdatedAt` / `IsDeleted` | `int`,`DateTimeOffset` | `Version` 是乐观锁守卫 |

> 与 DDL 的差异：DDL 用 `REAL`（SQLite）存数量，PRD 逻辑类型是 `decimal(18,3)` → **领域用 `decimal`**，读出后立即 `QtyMath.Normalize`。

#### 1.2.2 `OrderHeader`（聚合根）→ `Kds.Core.Domain.OrderHeader`

关键字段：`OrderId`、`PosOrderNo`（幂等键）、`OrderType`、`GuestCount?`、`TableUids?`（冗余投影，**不参与分组**）、`IsSharedTable`、`IsHeld`、`OrderCreateTime`、`ReceivedAt`、`CompletedAt?`、`BusinessDate`、`MealPeriod?`、`OrderStatus`（`Normal/PartlyCancelled/AllCancelled/Archived`）、`Version`。

#### 1.2.3 `OrderTableRel`（聚合根）→ `Kds.Core.Domain.OrderTableRel`

`Uid`（行主键，**不参与分组**）、`OrderId`、`TableId`、`TableCodeSnapshot?`、`SortOrderSnapshot?`、`AreaNameSnapshot?`、`OpenedAt?`、`Status`（`Active/Closed`）。
不变量：`(OrderId, TableId)` 唯一；`TableId == Guid.Empty` ⇔ 无桌台（外卖/自提/外带）；`TableId == Guid.Empty` 时 `OrderType` 必为 `Takeaway`/`Pickup`。

#### 1.2.4 `DiningTable`（只读参考）→ `Kds.Core.Reference.DiningTableSnapshot`

`Uid`、`TableCode`（可改，**不作外键**）、`TableName?`、`AreaName?`、`SortOrder`、`IsEnabled`、`IsAutoCreated`。
约定：`Uid` 稳定（POS 同步是"认领"不是"重建"，07 §9.7 约定 4）；`AreaName` 去空白后即区域标识（v7.11，无区域表）。

#### 1.2.5 `TerminalConfig`（只读参考）→ `Kds.Core.Reference.TerminalSnapshot`

热路径字段：`Uid`（=`TerminalId`）、`TerminalType`、`Role?`、`VisibleStages?`、`StationIds`（→`IReadOnlySet<Guid>`）、`TableIds`/`TableAreaIds`（→两个集合）、`EnableOperate`、`IsEnabled`、`BaseGroupMode`、7 项 `Merge_*`、`Merge_Topping_*`、`MergeRuleByStageJson?`、`Merge_LinkedTable(_CrossArea)`、`ConfigVersion`。
**不参与**：9 项显示偏好（v7.7 下放终端本地）。

#### 1.2.6 `Station`（只读参考）→ `Kds.Core.Reference.StationRule`

`Uid`、`StationCode`、`Name`（LocalizedText）、`SortOrder`、`IncludeTypeIds`/`ExcludeItemIds`/`IncludeItemIds`（→`IReadOnlySet<Guid>`）、`IsEnabled`、`EnableVoice`。
**无 `Role`**（v7.7）。空集合 = 空集（不是"全部"）。

#### 1.2.7 `Workflow` + `DishType` + `DishItem`（只读参考）

- `Workflow`：`Scope`（`Item`/`Type`）、`ScopeId`、`StagePath`（逗号串）、`IsEnabled` → 解析为 `StagePathSnapshot`（§2.1.4）。
- `DishType`：`Uid`、`ParentTypeId?`、`DefaultStagePath?`、`DefaultTotalTimeoutSeconds?`（超时三级追溯第②级）。
- `DishItem`：`Uid`、`ItemCode`、`ItemName`（LocalizedText）、`DishTypeId`、`SaleMode`、`QtyStep`、`TotalTimeoutSeconds?`、`IsEnabled`、`IsSoldOut`、`SearchIndex?`。

#### 1.2.8 `StoreConfig`（只读参考）→ `Kds.Core.Reference.StoreSnapshot`

引擎用到的子集：`EnableWorkflowState`、`FlowMode`、`DefaultTotalTimeoutSeconds`、`WarnRatio`、`TreatPlacedAsFired`、`EnableUndo`、`UndoWindowSeconds`、`UndoScope`、`UndoRequireSameOperator`、`UndoPrintVoidSlip`、`EnableManageUndo`、`MainLang`、`BusinessDayStartHour`、`CrossDayHandleMode`、`CrossDayAutoCloseDays`、`SoldOutMode`、`AllowKitchenCancel`。

### 1.3 值对象（不可变，`readonly record struct` / `record`）

| 值对象 | 用途 | 关键成员 |
|---|---|---|
| `StagePathSnapshot` | 品项工序序列（下单快照） | `IReadOnlyList<Stage> Stages`、`Stage? First`、`Stage? Next(Stage cur)`、`bool Contains(Stage)`、`IReadOnlyList<Stage> Between(Stage from, Stage to)` |
| `QtyStep` | 数量步长 | `decimal Value`、`bool Accepts(decimal)` |
| `MergeKey` | 归集键 | `string Value`、`bool IsDetailUnique` |
| `MergeRule` | 7 项合并开关 | 见 §3.1 |
| `MergeKeySet` | **每工序一份**键 | `IReadOnlyDictionary<Stage, MergeKey>` |
| `CardKey` | 卡片分组键 | `string Value`（`ZT:{OrderId}:{TableId}` / `G:{OrderId}` / `MK:{MergeKey}`） |
| `StationRule` | 档口反选规则 | 3 个 `IReadOnlySet<Guid>` + `SortOrder` |
| `EffectiveStageSet` | 有效可见工序 | `IReadOnlySet<Stage> Stages` |
| `ScreenScope` | 屏三维范围 | 工序 / 档口 / 桌台范围（并集） |
| `UndoOptions` | 撤销配置 | 5 个字段（§5.5） |
| `TimeoutThreshold` | 超时快照 | `int TotalTimeoutSeconds`、`TimeoutSource Source`、`decimal WarnRatio` |

### 1.4 派生量（**不落库**，禁止建列）

| 派生量 | 计算 | 谁算 |
|---|---|---|
| `RemainingQty` | `QtyMath.Remaining(Qty, CancelledQty, CompletedQty)`（当前阶段待划份数） | Core（`LineSnapshot` 属性） |
| `IsStageComplete` | `QtyMath.IsZero(RemainingQty)` | Core（阶段推进守卫，D13） |
| `MatchedStationIds` | 反选结果集合（可多值，排序稳定） | Core（`StationMatcher`） |
| `EffectiveVisibleStages` | `VisibleStages` 非空取之；空则按 `Role` 推导；`Composite` 默认全集 | Core（`EffectiveStages`） |
| `MergeKey` / `MergeKeySet` | §3 | Core（`MergeKeyBuilder`） |
| `CardKey` | `ZT:{OrderId}:{TableId}`（桌台模式）/ `G:{OrderId}`（联台组卡）/ `MK:{MergeKey}`（菜品模式） | Workflow 组装（禁字符串分组，D10 只要求**不用桌号/订单号字符串**；用 ID 组键） |
| 超时展示态（预警/超时/定格） | §3.6 | Core（`TimeoutPolicy`） |
| `SideRender`（配菜合并/分开） | 按当前工序的 `Merge_Topping_*` | Workflow 组装 |

### 1.5 29 张表 → 归属与建设状态（与 `07 §9` 对账）

| # | 表 | 领域类 | 归属 | V1 状态 | 引擎热路径 |
|---|---|---|---|---|---|
| 1 | `StoreConfig` | `StoreConfig` / `StoreSnapshot` | Core.Reference | 建 | 读（内存快照） |
| 2 | `TerminalConfig` | `TerminalConfig` / `TerminalSnapshot` | Core.Reference | 建 | 读（内存快照） |
| 3 | `OrderHeader` | `OrderHeader` | Core.Domain | 建 | 写（整单级） |
| 4 | `OrderDetail` | `OrderDetail` | Core.Domain | 建 | **读写**（主战场） |
| 5 | `DishItem` | `DishItem` / `ItemSnapshot` | Core.Reference | 建 | 读 |
| 6 | `DishType` | `DishType` / `TypeSnapshot` | Core.Reference | 建 | 读 |
| 7 | `DiningTable` | `DiningTable` / `TableSnapshot` | Core.Reference | 建 | 读 |
| 8 | `OrderTableRel` | `OrderTableRel` | Core.Domain | 建 | 写（建/关） |
| 9 | `Station` | `Station` / `StationRule` | Core.Reference | 建 | 读 |
| 10 | `Workflow` | `Workflow` / `StagePathSnapshot` | Core.Reference | 建 | 读 |
| 11 | `OperationLog` | `OperationLogEntry` | Core.Audit | 建 | 写（撤销依据） |
| 12 | `EventLog` | `EventLogEntry` | Infrastructure/入站 | 建 | 写（幂等） |
| 13 | `OutboxMessage` | `OutboxMessage` | Infrastructure/出站 | 建 | 写（回执） |
| 14 | `ScreenLangPack` | — | 语言包模块 | 建（可选表） | 否 |
| 14a | `VoiceTemplate` | — | 语音/播报模块 | 建 | 否 |
| 15 | `PrinterConfig` | — | 打印子系统 | 建 | 否 |
| 16 | `PrintRule` | — | 打印子系统 | 建 | 否（只被 `PrintTask` 引用） |
| 17 | `PrintTemplate` | — | 打印子系统 | 建 | 否 |
| 18 | `PrintJob` | `PrintTask`（轻量投影） | 打印子系统 | 建 | 写（划单副作用） |
| 19 | `TerminalPane` | — | 分屏（V1.1） | **建空表、不建领域类、不开入口**（`PaneLayout` 恒 `Single`，业务行数恒 0） | 否 |
| 20 | `DailyStoreStat` | — | 统计层 L3 | 建（T+1 预聚合，别的卡） | 否 |
| 21 | `DailyDimStat` | — | 统计层 L3 | 同上 | 否 |
| 22 | `ArchiveVolume` | — | 归档层 L5 | 建（别的卡） | 否 |
| 23 | `OrderDetailStageLog` | `StageLogEntry` | Core.Audit | 建 | 写（每阶段一行） |
| 24 | `SoldOutLog` | `SoldOutRecord` | 沽清模块 | 建 | 否（本卡不设计，仅声明边界） |
| 25 | `CallLog` | — | 叫号模块 | 建 | 否 |
| 26 | `UserAccount` | — | 认证模块 | 建 | 否 |
| 27 | `LoginLog` | — | 认证模块 | 建 | 否 |
| 28 | `UserSession` | — | 认证模块 | 建 | 否 |

> **V1 预留结论**：`TerminalPane` 是唯一"功能预留"表——**建表（结构即终态）+ 不建领域类 + 不建端口**；`DailyStoreStat`/`DailyDimStat`/`ArchiveVolume` 是 V1 要做但**不属核心引擎**（统计/归档卡）；其余表 V1 全建。

---

## 2. 状态机契约

### 2.1 枚举定义（`Kds.Core.Domain.Enums`）

```csharp
/// <summary>主状态 8 态（03 §2.15.1）。终态集中定义，禁止散写。</summary>
public enum WorkflowStage
{
    Pending = 0,    // 待分配（毫秒级瞬时态，不是终态）
    Prep = 1,       // 待切配
    Cook = 2,       // 待制作
    Expo = 3,       // 待传菜
    Done = 4,       // 已完成（终态）
    Cancelled = 5,  // 已退菜（终态，POS 直达）
    Void = 6,       // 已报损（终态）
    Closed = 7      // 已清理（终态，跨营业日）
}

/// <summary>阶段状态 4 态（03 §2.15.2），与主状态正交。无 Accepted（D5）。</summary>
public enum StageStatus { Waiting = 0, Doing = 1, Completed = 2, Skipped = 3 }

/// <summary>工序（StagePath / StageLog / MergeKey 覆盖键）。与 WorkflowStage 的 Prep/Cook/Expo 一一对应。</summary>
public enum Stage { Prep = 1, Cook = 2, Expo = 3 }
```

**终态集合（唯一真源）**

```csharp
public static class WorkflowStageRules
{
    public static readonly IReadOnlySet<WorkflowStage> TerminalStages =
        new HashSet<WorkflowStage> { WorkflowStage.Done, WorkflowStage.Cancelled, WorkflowStage.Void, WorkflowStage.Closed };

    public static bool IsTerminal(WorkflowStage stage) => TerminalStages.Contains(stage);
    public static bool TryGetStage(WorkflowStage stage, out Stage workStage);   // Pending/Done/终态 → false
    public static WorkflowStage FromStage(Stage stage);                        // Prep→WorkflowStage.Prep …
}
```

**不变量（必须用测试锁死）**

| # | 不变量 | 违反后果 |
|---|---|---|
| A1 | 终态 ∈ `TerminalStages`；任何写操作都先判终态 | 对终态发 `StageComplete` 静默成功 → 幽灵产量 |
| A2 | `StageStatus == Skipped` 只出现在 `WorkflowStage ∈ {Prep,Cook,Expo}` 或行进 Done 的路径上，且**时长记 `null` 不是 0** | 档口均值被拉低（02 §2.7.1 ⑤） |
| A3 | `WorkflowStage == Done` ⇒ `StageStatus == Completed` | 派生展示错 |
| A4 | `WorkflowStage ∈ {Cancelled,Void,Closed}` 时**永不参与**划单/撤销（`Cancelled` 连撤销都不允许，D14） | 出现"屏上恢复了、POS 已作废" |
| A5 | `EnableWorkflowState == false` 时 `WorkflowStage ∈ {Pending, Done, Cancelled, Void, Closed}`，**不得出现** `Prep/Cook/Expo`（D4） | 二态屏出现工序标签 |

#### 2.1.6 其它号段枚举

```csharp
public enum NotifyState { Unknown = 0, Placed = 10, Fired = 20, Held = 30, Produced = 40, Cancelled = 50, Voided = 60, Closed = 70 }   // 10 间隔，只增不改

[Flags] public enum NotifyFlags { None = 0, Remind = 1, Rush = 2, Gift = 4, Booked = 8 }

public enum VoidReasonCode { Unspecified = 0, WrongDish = 10, CustomerReject = 20, TooLate = 30, Dropped = 40, QualityIssue = 50, GuestLeft = 60, OperatorError = 70, Other = 99 }

public enum FlowMode { Auto = 0, Manual = 1 }                    // Manual = V2；V1 引擎按 Auto 运行 + Warning（05 §4.2）
public enum TerminalType { Station = 0, Composite = 1 }
public enum OrderType { DineIn = 0, Takeaway = 1, Pickup = 2 }   // 以 schema/common.schema.json 为准（§7 待裁决 1）
public enum SaleMode { ByPiece = 0, ByWeight = 1 }
public enum MealPeriod { Breakfast, Lunch, Dinner, LateNight, Closed }
public enum UndoScope { PerDetail = 0, LastActionOnly = 1 }
public enum OrderStatus { Normal, PartlyCancelled, AllCancelled, Archived }
```

### 2.2 主状态转换矩阵（`WorkflowStage`）

**触发原因（`TransitionCause`）**：`EngineEnterFirstStage` / `Bump`（本阶段划完）/ `Undo` / `PosCancel` / `Void` / `CrossDayClose` / `CrossDayRecover`。

| From \ To | Pending | Prep | Cook | Expo | Done | Cancelled | Void | Closed |
|---|:-:|:-:|:-:|:-:|:-:|:-:|:-:|:-:|
| **Pending** | — | ✅ ① | ✅ ① | ✅ ① | ⛔ | ✅ ② | ⛔ ③ | ✅ ④ |
| **Prep** | ⛔ | — | ✅ ⑤ | ✅ ⑥ | ✅ ⑦ | ✅ ② | ✅ ③ | ✅ ④ |
| **Cook** | ⛔ | ⛔（不可逆，02 §2.1） | — | ✅ ⑤ | ✅ ⑦ | ✅ ② | ✅ ③ | ✅ ④ |
| **Expo** | ⛔ | ⛔ | ⛔ | — | ✅ ⑤ | ✅ ② | ✅ ③ | ✅ ④ |
| **Done** | ⛔ | ⛔ | ⛔ | ✅ ⑧（仅 Undo） | — | ⛔（D14：已出品不可退） | ✅ ⑨ | ⛔ |
| **Cancelled** | ⛔ | ⛔ | ⛔ | ⛔ | ⛔ | — | ⛔ | ⛔ |
| **Void** | ⛔ | ⛔ | ⛔ | ⛔ | ⛔ | ⛔ | — | ⛔ |
| **Closed** | ⛔ | ⛔ | ✅ ⑩（仅管理端恢复） | ⛔ | ⛔ | ⛔ | ⛔ | — |

脚注（每条都要有用例）：
- ① `StagePathSnapshot` 的**第一个有效阶段**（可为 `Cook`/`Expo`，不是恒为 `Prep`，02 §2.4）；该阶段无屏承接时继续跳到下一个有屏承接的阶段，全部无屏承接 → 直接 `Done` 并记 `ROLE_NO_SCREEN`（02 §2.5）。
- ② `PosCancel`（`Item.Remove` 且 `CancelledQty` 达到 `Qty`）→ **直达** `Cancelled`，绕过中间阶段；部分退**不改** `WorkflowStage`（05 §4.7.2）。
- ③ `Void` 的守卫是**数量上限**：`VoidQty ≤ CompletedQty − 已报损份数`（`CompletedQty` = 当前阶段已划份数；`Done` 行即整行已出品份数）（03 §2.17.4）→ `Pending`（`CompletedQty=0`）**不可报损**；`Prep/Cook/Expo/Done` 仅在已有已完成份时可报损；`Cancelled/Closed` 不可报损（**待 PM 裁决 4**）。
- ④ `CrossDayClose`：`BusinessDate < 当前营业日` 且非终态（03 §2.14.1）。
- ⑤ `Bump` 且 `Path.Next(cur)` 命中该阶段且该阶段有屏承接。
- ⑥ `Bump` 且 `Path` 中没有下一阶段的服务目标（如 `[Prep, Expo]`）→ 直接跳 `Expo`，`Cook` 记 `Skipped`。
- ⑦ `Bump` 且 `Path` 已到末尾（该阶段是最后一站）→ `Done`。
- ⑧ `Undo` 且 `op.ToStage == Done`（传菜屏 `C→Done` 撤销）→ 回 `Expo`。
- ⑨ `Void` 从 `Done` 出发（整行已出品后作废，报损报表口径）。
- ⑩ `Closed` 可由管理端【恢复】回原阶段（`StageStatus = Waiting`，`IsCrossDay = 0`，03 §2.14.3）；**恢复不记 `OperationLog.Action` 之外的任何终态转换**。

**非法转换统一行为**：拒绝 + 返回错误码，**不静默成功、不部分落库**（02 §2.6.4）。

### 2.3 `StageStatus` 转换矩阵

| From \ To | Waiting | Doing | Completed | Skipped |
|---|:-:|:-:|:-:|:-:|
| **Waiting** | — | ✅ 首次操作 | ✅ 一次划完 | ✅ 引擎跳过（不在 `StagePath` / 无屏承接） |
| **Doing** | ⛔ | — | ✅ 划完剩余 | ⛔ |
| **Completed** | ✅ 仅 `Undo`（回 `Waiting`） | ⛔ | — | ⛔ |
| **Skipped** | ⛔ | ⛔ | ⛔ | — |

> **部分划单不改 `StageStatus`**：`0 < CompletedQty` 且 `RemainingQty > 0` 时仍为 `Doing`（02 §2.6.4 行 3）。

### 2.4 `StagePathSnapshot`（解析契约）

```csharp
public static class StagePathParser
{
    /// <summary>优先级：Workflow(Item) > Workflow(Type) > DishType.DefaultStagePath > [Prep,Cook,Expo]。</summary>
    public static StagePathSnapshot Resolve(string? itemScopePath, string? typeScopePath, string? typeDefaultPath);
    /// <summary>规范化：去空白 → 去未知值 → 去重（保留首次）→ 按 Prep,Cook,Expo 系统序重排。</summary>
    public static StagePathSnapshot Normalize(string? raw);
}
```

| 输入 | 期望（`02 §2.4` 降级规则） |
|---|---|
| `null` / `""` / `"  "` | `[Prep,Cook,Expo]` |
| `"Cook,Prep"` | `[Prep,Cook]`（按系统序重排，**不是** `[Cook,Prep]`） |
| `"Prep,Prep,Cook"` | `[Prep,Cook]`（去重保留首次） |
| `"Prep,Wok,Cook"` | `[Prep,Cook]` + `Warning: STAGE_PATH_UNKNOWN_STAGE`（丢弃 `Wok`） |
| `"xx,yy"` | `[Expo]` + `Error: STAGE_PATH_ALL_INVALID`（02 §2.4：全部非法降级为 `[Expo]`） |
| 品项级 `"Cook,Expo"` + 品类级 `"Prep,Cook,Expo"` | `[Cook,Expo]`（品项级优先，**不做交集/并集**） |
| 品项级空 + 品类级 `"Prep,Expo"` | `[Prep,Expo]` |
| 品项级空 + 品类级空 + `DishType.DefaultStagePath="Expo"` | `[Expo]` |

> 解析结果是**下单快照**（`OrderDetail.StagePathSnapshot`），后续配置变更不影响进行中订单（07 §9.4 快照原则）。

### 2.5 阶段推进判定（扩展既有 `StageProgression`）

既有雏形 `CanAdvanceStage(int remainingQty)` 保留并改为 `decimal` 重载；完整契约如下（`Kds.Core.Engine`）：

```csharp
public static class StageProgression
{
    // 兼容既有单测（保留 int 重载，内部转 decimal）
    public static bool CanAdvanceStage(int remainingQty);
    public static bool CanAdvanceStage(decimal remainingQty);                 // QtyMath.IsZero

    /// <summary>该行本阶段是否已划完（D13：RemainingQty = 0 才推进）。</summary>
    public static bool IsStageComplete(decimal qty, decimal cancelledQty, decimal completedQty);

    /// <summary>下一站：Path 中当前阶段之后的第一个"有屏承接"阶段；没有 → null（= 该行进 Done）。</summary>
    public static StageAdvanceTarget Advance(Stage current, StagePathSnapshot path, IServedStageProbe served);

    /// <summary>本阶段完成后的主状态（Done 或下一阶段）。</summary>
    public static WorkflowStage ResolveStageAfterBump(StageAdvanceTarget target, WorkflowStage fallbackDone = WorkflowStage.Done);
}

/// <summary>某阶段在给定档口集合下是否有屏承接（由 Master 预计算的拓扑，热路径 0 查库）。</summary>
public interface IServedStageProbe { bool IsServed(Guid stationId, Stage stage); }

public readonly record struct StageAdvanceTarget(Stage Stage, IReadOnlyList<Stage> Skipped);
```

**判定顺序（`Advance` 内部固定顺序，保证可复现）**

```
从 path.Stages 中 current 之后的元素按序取 s：
   ① 若 ∃ 命中档口 m ∈ MatchedStationIds 使 served.IsServed(m, s)  → 返回 (s, 之前被跳过的累计)
   ② 否则把 s 记入 Skipped（记 Warning 级 ROLE_NO_SCREEN），继续
遍历完仍未命中 → 返回 null（该行进 Done）
```

| 用例 | 输入 | 期望 |
|---|---|---|
| 全流程 | `Path=[Prep,Cook,Expo]`，`cur=Prep`，三阶段都有屏 | `(Cook, [])` |
| 跳过工序 | `Path=[Prep,Expo]`，`cur=Prep` | `(Expo, [Cook])` |
| 无屏承接 | `Path=[Prep,Cook,Expo]`，`cur=Prep`，Cook 无屏、Expo 有屏 | `(Expo, [Cook])` + `Warning` |
| 全无屏 | 三阶段都没屏 | `null` → 进 `Done` + `Error` |
| 最后一站 | `Path=[Cook,Expo]`，`cur=Expo` | `null` → `Done` |
| 单阶段 | `Path=[Expo]`，订单创建 | 首阶段 `Expo`（`Pending → Expo`） |

### 2.6 转换判定结果（所有策略共用的返回类型）

```csharp
public sealed record TransitionDecision
{
    public required bool IsAllowed { get; init; }
    public required ErrorCode ErrorCode { get; init; }      // 允许时 = ErrorCode.OK
    public string? Reason { get; init; }                     // 机器可读补充（如 "Terminal" / "RedoConsumed"）
    public LineTransitionPlan? Plan { get; init; }            // 允许时必非 null
    public static TransitionDecision Allow(LineTransitionPlan plan);
    public static TransitionDecision Reject(ErrorCode code, string? reason = null);
}

/// <summary>一次行变更的完整"要写什么"清单，对齐《数据库性能设计》§2.2 七步写路径 ②~⑤。</summary>
public sealed record LineTransitionPlan
{
    public required Guid DetailId { get; init; }
    public required int ExpectedVersion { get; init; }        // 乐观锁守卫（步骤②的 WHERE Version）
    public required WorkflowStage FromStage { get; init; }
    public required WorkflowStage ToStage { get; init; }
    public required StageStatus FromStatus { get; init; }
    public required StageStatus ToStatus { get; init; }
    public decimal CompletedQtyDelta { get; init; }           // 本次划单份数（回执/打印用）；推进下一阶段时明细列 CompletedQty 归零，不由此增量表达
    public decimal CancelledQtyDelta { get; init; }
    public Guid? CurrentStationId { get; init; }              // 推进后重算值（推进时才非空）
    public DateTimeOffset? StageBeginTime { get; init; }      // 推进时 = now
    public DateTimeOffset? StageCompleteTime { get; init; }   // 完成时 = now；撤销时 null
    public int? StageElapsedSeconds { get; init; }
    public bool ClearProducedSnapshot { get; init; }          // 撤销"制作完成"时 true（清 ProducedAt/ProducedSeconds/IsTimeout/TimeoutSeconds）
    public IReadOnlyList<Stage> SkippedStages { get; init; }
    public Stage? BumpStage { get; init; }                    // 写 LastBumpStage
    public required DateTimeOffset OccurredAt { get; init; }
    public required IReadOnlyList<OutboundReceipt> Receipts { get; init; }   // 步骤⑤ Outbox
    public required StageLogWrite StageLog { get; init; }                    // 步骤③
    public required OperationLogWrite Audit { get; init; }                   // 步骤④
    public IReadOnlyList<ScreenEvent> ScreenEvents { get; init; }            // 步骤⑦（提交后推送）
    public IReadOnlyList<PrintTaskHint> Prints { get; init; }                // 异步打印（不在本事务内出纸）
}
```

### 2.7 撤销四条件 → 接口签名（`03 §2.19.1`）

```csharp
public static class UndoPolicy
{
    /// <summary>四条全满足才允许；判定顺序固定：开关 → 归属 → 已撤销 → 时间窗 → 状态未被越过 → Version。</summary>
    public static TransitionDecision Decide(
        in UndoCommand command,
        in OperationSnapshot operation,
        in LineSnapshot line,
        in UndoOptions options,
        DateTimeOffset now);
}

public readonly record struct UndoOptions(
    bool EnableUndo,
    int UndoWindowSeconds,          // 默认 120，可配 30~1800
    UndoScope Scope,                // PerDetail / LastActionOnly
    bool RequireSameOperator,
    bool PrintVoidSlip);

public readonly record struct UndoCommand(
    Guid OperationUid,
    Guid TerminalId,
    string? OperatorName,
    int ExpectedVersion,
    Guid ClientEventId,
    DateTimeOffset OccurredAt);

public sealed record OperationSnapshot(
    Guid Uid, Guid DetailId, Guid? TerminalId, string? OperatorName,
    WorkflowStage? FromStage, WorkflowStage? ToStage,
    StageStatus? FromStatus, StageStatus? ToStatus,
    decimal? Qty, int? VersionAt,
    DateTimeOffset OccurredAt, DateTimeOffset? RevertedAt, string? RedoOfOperationUid);
```

### 2.8 状态机边界用例表（≥6，含最容易跑偏的点）

| # | 输入 | 期望 | 合法/非法 |
|---|---|---|---|
| S1 | `Pending` + `Path=[Cook,Expo]`，首站 `Cook` 有屏 | `Pending→Cook`，`StageStatus=Waiting`，`StageBeginTime=now`，`CurrentStationId` 重算 | 合法 |
| S2 | `Prep` 划完，`Path=[Prep,Expo]` | `Prep→Expo`，`SkippedStages=[Cook]` | 合法 |
| S3 | `Cook` 划完，`Path=[Prep,Cook,Expo]`，`Expo` 无屏承接 | `Cook→Done`，`SkippedStages=[Expo]`，`Order.Done` 回执 | 合法（**不是**停在 Expo） |
| S4 | 部分划：`Qty=3`，`RemainingQty=2`，本次划 2 | `CompletedQty=2`，`StageStatus=Doing`（**不推进**） | 合法 |
| S5 | 部分划 + 退份：`Qty=3`，`CancelledQty=1`，本次划 2 → `RemainingQty=0` | `CompletedQty=2`（本阶段），`StageStatus=Completed`，推进到下一阶段后 `CompletedQty` 归零 | 合法（**守卫是 `RemainingQty==0`，不是 `CompletedQty==Qty`**） |
| S6 | `Expo` 划完（最后一站） | `WorkflowStage=Done`，`StageStatus=Completed` | 合法 |
| S7 | `Done` 再发 `StageComplete` | `DETAIL_ALREADY_COMPLETED` | 非法 |
| S8 | `Cancelled` 发 `StageComplete` | `DETAIL_CANCELLED` | 非法 |
| S9 | `Closed` 发 `StageComplete` | `DETAIL_CLOSED` | 非法（与 `DETAIL_CANCELLED` 必须区分） |
| S10 | `Prep` 状态下发 `Stage=Cook` 的划单 | `STAGE_MISMATCH` | 非法 |
| S11 | `Prep→Cook` 后 `Cook→Expo`（被推进），再撤销切配那次 | `UNDO_STATE_ADVANCED`（不可跳状态撤销） | 非法 |
| S12 | 二态模式（`EnableWorkflowState=false`）+ 带 `Stage` 的划单 | `WORKFLOW_DISABLED` | 非法 |
| S13 | 二态模式 + 不带 `Stage` 的划单（`Stage=null`） | 行直接 `Done`，`StageStatus=Completed` | 合法（**待 PM 裁决 3**） |
| S14 | `Cancelled` 行发起撤销 | `UNDO_STATE_ADVANCED`（`Reason=Terminal`） | 非法（D14：永不可撤销） |
| S15 | `FlowMode=Manual`（配置异常） | 引擎按 `Auto` 运行 + `Warning: FLOW_MODE_FALLBACK` | 合法（不中断出餐） |
| S16 | `Cook` 推进到 `Expo` 后（`CompletedQty=0`）在 `Expo` 划 `1/2` | `CompletedQty=1`、`Doing`、不推进；再划 1 → `Done`、`CompletedQty=2` | 合法（口径 A 回归：新阶段 `RemainingQty = Qty − CancelledQty`） |

---

## 3. MergeKey 归集契约

### 3.1 输入与开关

```csharp
/// <summary>菜品模式 · 合并形态的 7 项合并条件（03 §2.3.2，默认全开）。</summary>
public readonly record struct MergeRule(
    bool Merge_DiffOrder,         // ① 不同订单合并
    bool Merge_DiffFlavor,        // ② 不同口味/做法合并
    bool Merge_DineInTakeaway,    // ③ 堂食外卖合并
    bool Merge_ComboAndNormal,    // ④ 套餐与普通菜合并
    bool Merge_Timeout,           // ⑤ 超时菜与未超时菜合并
    bool Merge_Rush,              // ⑥ 催菜/加急与正常菜合并
    bool Merge_Hold)              // ⑦ 等叫菜与正常菜合并
{
    public static MergeRule AllOn { get; } = new(true, true, true, true, true, true, true);
    /// <summary>MergeRuleByStageJson 覆盖：空 = 用屏级 7 项；非空 = 该工序用覆盖值（差项继承屏级）。</summary>
    public MergeRule OverrideWith(MergeRuleOverride? stage);
}

/// <summary>某工序的覆盖项（JSON 里只出现显式写出的键；未出现的键 = null = 继承屏级）。</summary>
public readonly record struct MergeRuleOverride(
    bool? Merge_DiffOrder,
    bool? Merge_DiffFlavor,
    bool? Merge_DineInTakeaway,
    bool? Merge_ComboAndNormal,
    bool? Merge_Timeout,
    bool? Merge_Rush,
    bool? Merge_Hold);

/// <summary>MergeRuleByStageJson 的解析结果（键 = 工序；缺键 = 该工序无覆盖）。</summary>
public sealed record MergeRuleByStage(IReadOnlyDictionary<Stage, MergeRuleOverride> ByStage)
{
    /// <summary>解析失败 / 空串 / null → 空覆盖集（不抛异常，记 Warning: MERGE_RULE_JSON_INVALID）。</summary>
    public static MergeRuleByStage Parse(string? json);
}

public readonly record struct MergeKeyInput(
    Guid DetailId,
    string MergeBaseName,          // 主语言名（§3.2），已由 MergeBaseNameResolver 解析
    string? Spec,
    string? Taste,
    string? Method,
    Guid OrderId,
    OrderType OrderType,
    bool IsComboItem,
    bool IsTimeoutNow,             // 实时超时判定（§3.6），不是落库位
    bool IsRushOrRemind,           // IsRush ∨ IsRemind（PRD 的 #IsRushOrRemind）
    bool IsHold,
    SaleMode SaleMode,
    bool SinglePortion);           // 屏端「拆成单份」开关
```

### 3.2 算法（实现口径，必须逐字照做）

```
前置：
  若 SinglePortion == true        → key = "DETAIL:" + DetailId         （不做任何合并，D3）
  若 SaleMode == ByWeight         → key = "DETAIL:" + DetailId         （称重菜恒不合并，05 §4.5.1）
否则按固定 10 段拼接（**段序固定、非参与段留空并保留 tag**）：

  n = Normalize(MergeBaseName)                          恒参与
  s = Normalize(Spec)                                   恒参与（规格不可配，D3 硬边界 4）
  t = Merge_DiffFlavor    ? "" : Normalize(Taste)
  m = Merge_DiffFlavor    ? "" : Normalize(Method)
  o = Merge_DiffOrder     ? "" : OrderId.ToString("D")
  y = Merge_DineInTakeaway? "" : OrderType.ToString()
  c = Merge_ComboAndNormal? "" : (IsComboItem ? "1" : "0")
  x = Merge_Timeout       ? "" : (IsTimeoutNow ? "1" : "0")
  r = Merge_Rush          ? "" : (IsRushOrRemind ? "1" : "0")
  h = Merge_Hold          ? "" : (IsHold ? "1" : "0")

  key = join('|', "n="+Escape(n), "s="+Escape(s), "t="+Escape(t), "m="+Escape(m),
             "o="+Escape(o), "y="+Escape(y), "c="+Escape(c), "x="+Escape(x),
             "r="+Escape(r), "h="+Escape(h))

Normalize(v) = (v ?? "").Trim().ToLowerInvariant()      // 只这两步：禁止简繁转换/去标点/同义词
Escape(v)    = v.Replace("\\","\\\\").Replace("|","\\|")  // 防止 "|" 造成段错位
空值统一按 "" 参与（禁止 null 拼入，否则产生 "null" 幽灵键）
```

**为什么保留固定段 + tag**：① 段位固定 ⇒ 同一行在不同开关组合下键结构一致、可 diff；② tag 前缀 + 转义 ⇒ 不会出现 `["a","b"]` 与 `["a|b",""]` 撞键。

### 3.3 函数签名

```csharp
public static class MergeKeyBuilder
{
    /// <summary>单工序键（纯函数，无状态、无 IO）。</summary>
    public static MergeKey Build(in MergeKeyInput line, in MergeRule rule);

    /// <summary>每工序一份键（只算 VisibleStages 内的工序，08 §10.5.1）。</summary>
    public static MergeKeySet BuildForStages(
        in MergeKeyInput line,
        in MergeRule baseRule,
        MergeRuleByStage? stageOverrides,
        EffectiveStageSet visibleStages);

    /// <summary>称重菜 / 拆成单份的唯一键。</summary>
    public static MergeKey DetailUnique(Guid detailId);   // "DETAIL:{detailId:D}"
}

/// <summary>LocalizedText → 归集主名（必须语言无关，02 §2.3.3 注 5）。</summary>
public static class MergeBaseNameResolver
{
    /// <summary>取 MainLang 值（Trim 后非空）；缺失 → 按 key 字典序第一个非空值；全空 → ""（并记 Warning MERGE_NAME_EMPTY）。</summary>
    public static string Resolve(string localizedJson, string mainLang);
}
```

### 3.4 每工序覆盖（`MergeRuleByStageJson`，v7.5）

```json
{ "Prep": { "Merge_DiffOrder": true, "Merge_Timeout": false }, "Cook": { "...": "..." } }
```

| 规则 | 口径 |
|---|---|
| 空 / null | 三工序统一用屏级 7 项 `Merge_*` |
| 某工序出现在 JSON 里 | 该工序：只覆盖**显式出现的键**，未出现的键继承屏级值 |
| 某工序不在 JSON 里 | 该工序用屏级值 |
| 工序不在 `VisibleStages` 内 | **不计算该工序的键**（不展示、不下发） |
| 下游消费 | `DetailRow.MergeKey` = `{ "Prep": "...", "Cook": "...", "Expo": "..." }`（08 §10.5.1） |

### 3.5 边界用例表（每项条件开/关 + 归一化 + 稳定性）

> 约定：`L1`、`L2` 除"变化列"外其余完全相同；`MainLang=zh-CN`。

| # | 开关 / 场景 | L1 | L2 | 期望 | 说明 |
|---|---|---|---|---|---|
| M1 | `Merge_DiffOrder` 开 | 名"可乐"，Order=A | 名"可乐"，Order=B | **同键（合并）** | 默认全开 |
| M2 | `Merge_DiffOrder` 关 | 同上 | 同上 | **不同键（拆卡）** | 段 `o` 参与 |
| M3 | `Merge_DiffFlavor` 开 | Taste="少辣" | Taste="正常" | **合并** | 默认全开 |
| M4 | `Merge_DiffFlavor` 关 | 同上 | 同上 | **不合并** | 段 `t` 参与；`Method` 同理（M4b） |
| M5 | `Merge_DineInTakeaway` 开 | DineIn | Takeaway | **合并** | 卡片需带"含外卖 N"标签（02 §2.3.4） |
| M6 | `Merge_DineInTakeaway` 关 | 同上 | 同上 | **不合并** | 段 `y` 参与 |
| M7 | `Merge_ComboAndNormal` 开 | `IsComboItem=false` | `IsComboItem=true` | **合并** | |
| M8 | `Merge_ComboAndNormal` 关 | 同上 | 同上 | **不合并** | 段 `c` 参与 |
| M9 | `Merge_Timeout` 开 | 未超时 | 超时 | **合并** | 超时那一刻不拆卡 |
| M10 | `Merge_Timeout` 关 | 未超时 | 超时 | **不合并**；且该行超时瞬间**键变化 → 拆卡并移动**（刷新周期 3s，带过渡） | 02 §2.3.3 注 3 |
| M11 | `Merge_Rush` 开 | 普通 | `IsRush=true` | **合并** | |
| M12 | `Merge_Rush` 关 | 普通 | `IsRemind=true`（无 Rush） | **不合并** | 段 `r` = `IsRush ∨ IsRemind` |
| M13 | `Merge_Hold` 开 / 关 | 普通 | `IsHold=true` | 开=合并 / 关=不合并 | |
| M14 | **规格恒参与**（全开） | Spec="大杯" | Spec="中杯" | **不合并** | 唯一硬性不可配维度 |
| M15 | 归一化 | " 可乐 " | "可乐" | **合并** | `Trim + ToLowerInvariant` |
| M16 | 归一化边界 | "牛肉面" | "牛肉面（加辣）" | **不合并** | **禁止去标点/同义词**（D3 边界 1） |
| M17 | 空值 | Spec=null | Spec="" | **合并** | 空值一律 `""`（D3 边界 2） |
| M18 | 主名语言无关 | `{"zh-CN":"宫保鸡丁"}` | `{"zh-CN":"宫保鸡丁","en-US":"Kung Pao"}`，MainLang=zh-CN | **合并** | 若用屏语言（en-US）算会分裂（反例必须写） |
| M19 | 主名缺失回退 | `{"en-US":"Cola"}`，MainLang=zh-CN | `{"en-US":"Cola"}` | **合并**，主名取字典序第一个非空值 | |
| M20 | 主名全空 | `{}` | `{"zh-CN":"  "}` | **合并**，键 `n=` | + `Warning: MERGE_NAME_EMPTY` |
| M21 | 称重菜 | `ByWeight`，同名同规格两行 | 同左 | **不合并**（`DETAIL:{id}`） | 05 §4.5.1 ① |
| M22 | 拆成单份开 | 两行完全一样（仅 DetailId 不同） | 同左 | **不合并**（`DETAIL:{id}`） | D3；且 7 项开关全部不参与 |
| M23 | 段错位防护 | 名含段分隔符字符（`Escape()` 转义），Spec="" | 名="a"、Spec="b"（原始串拼接后恰好相同） | **不合并** | 转义保证段不错位 |
| M24 | 每工序覆盖 | Prep 关 `Merge_Timeout`，Cook 开 | 一行超时 | Prep 键不同、Cook 键相同 | §3.4 |
| M25 | 等叫不超时 | `IsHold=true` 且已等 2h | 未超时行 | **合并** | 等叫期间已用时长归 0（05 §4.4.1） |

> **最容易跑偏的 3 点**：M12（`IsRemind` 必须算进 `IsRushOrRemind`）、M16（不许"顺手"去括号/去空格做归一化）、M18（不许用屏语言解析主名）。

### 3.6 超时判定契约（MergeKey 的输入依赖，`Kds.Core.Engine.TimeoutPolicy`）

```csharp
public static class TimeoutPolicy
{
    public readonly record struct TimeoutState(bool IsWarn, bool IsTimeout, TimeSpan Elapsed, DateTimeOffset? TimeoutAt, DateTimeOffset? WarnAt);

    /// <summary>实时判定：ProducedAt 非空 → 定格用 ProducedSeconds；Held → 已用时长 0；否则 now - LastFireAt。</summary>
    public static TimeoutState Evaluate(in LineTimeoutInput line, int totalTimeoutSeconds, decimal warnRatio, DateTimeOffset now);

    /// <summary>三级追溯：菜品 → 类别 → 门店；空值与 0 都视为未配置（05 §4.4.2）。</summary>
    public static TimeoutThreshold Resolve(int? itemSeconds, int? typeSeconds, int storeSeconds);
}
```

口径（写死）：`计时起点 = LastFireAt`；`Held` → 已用 = 0；`ProducedAt` 非空 → 定格；`超时 ⟺ 已用 > 阈值`（严格大于）；`预警 ⟺ 已用 ≥ 阈值 × WarnRatio`；`停留 Pending/Placed 且 TreatPlacedAsFired=1` → `LastFireAt = OrderCreateTime`。

---

## 4. 档口反选与行可见性契约

### 4.1 反选判定（D1，唯一口径）

```csharp
public readonly record struct ItemIdentity(Guid ItemId, Guid DishTypeId);

public readonly record struct StationRule(
    Guid StationId,
    int SortOrder,
    IReadOnlySet<Guid> IncludeTypeIds,
    IReadOnlySet<Guid> ExcludeItemIds,
    IReadOnlySet<Guid> IncludeItemIds,
    bool IsEnabled);

public static class StationMatcher
{
    /// <summary>D1：(类型命中 AND NOT 黑名单) OR (类型未命中 AND 白名单)。黑名单优先。</summary>
    public static bool BelongsTo(in StationRule rule, in ItemIdentity item);

    /// <summary>所有启用档口里命中的集合，按 (SortOrder, StationId) 升序稳定返回。</summary>
    public static IReadOnlyList<StationRule> Match(IEnumerable<StationRule> enabledStations, in ItemIdentity item);

    /// <summary>当前阶段主档口 = 命中集合中"本工序有屏承接"的第一个（SortOrder 最小）。候选空 → null（该工序跳过）。</summary>
    public static Guid? ResolveCurrentStation(IReadOnlyList<StationRule> matched, Stage stage, IServedStageProbe served);
}
```

实现体（照抄，`07 §9.10` 内存投影）：

```csharp
public static bool BelongsTo(in StationRule r, in ItemIdentity item)
{
    var typeIn = r.IncludeTypeIds.Contains(item.DishTypeId);
    var itemExcluded = r.ExcludeItemIds.Contains(item.ItemId);
    var itemIncluded = r.IncludeItemIds.Contains(item.ItemId);
    return (typeIn && !itemExcluded) || (!typeIn && itemIncluded);
}
```

### 4.2 有效可见工序 + 行可见性（三维，`03 §2.11.5`）

```csharp
public static class EffectiveStages
{
    /// <summary>VisibleStages 非空 → 取之；空 → 按 Role 推导；Composite 空 → 全集。</summary>
    public static EffectiveStageSet Resolve(TerminalType type, Stage? role, string? visibleStagesCsv);
}

public readonly record struct ScreenScope(
    Guid TerminalId,
    TerminalType Type,
    EffectiveStageSet VisibleStages,
    IReadOnlySet<Guid> StationIds,      // 空：Station 屏 = 无数据；Composite = 不约束（03 §2.11.5 括注）
    IReadOnlySet<Guid> TableIds,        // 与 TableAreaIds 并集，两列都空 = 不限
    IReadOnlySet<string> TableAreaIds);

public readonly record struct LineVisibilityInput(
    Guid DetailId, Stage CurrentStage, IReadOnlySet<Guid> MatchedStationIds, Guid TableId, string? AreaName);

public static class RowVisibility
{
    /// <summary>① 工序 ∧ ② 档口 ∧ ③ 桌台范围（并集）。过滤落在明细行、在分组之前、0 查库。</summary>
    public static bool IsVisible(in ScreenScope screen, in LineVisibilityInput line);
}
```

判定式（逐字）：

```
r 出现在 p 上 ⟺
      Stage(r) ∈ EffectiveVisibleStages(p)
   ∧  ( p.TerminalType == Composite && p.StationIds.Count == 0      // 综合屏档口维度不约束
        ∨ MatchedStationIds(r) ∩ p.StationIds ≠ ∅ )
   ∧  ( (p.TableIds.Count == 0 && p.TableAreaIds.Count == 0)                          // 不限（全店）
        ∨ r.TableId ∈ p.TableIds
        ∨ (r.AreaName != null && p.TableAreaIds.Contains(NormalizeArea(r.AreaName))) )
```

`NormalizeArea(s) = s.Trim()`，比较**序数忽略大小写**（v7.11）。

### 4.3 边界用例表

| # | 类型命中 | 黑名单 | 白名单 | 期望 | 备注 |
|---|:-:|:-:|:-:|---|---|
| R1 | ✅ | ❌ | — | **归属** | 类型批量纳入 |
| R2 | ✅ | ✅ | — | **不归属** | 类型纳入但被剔除 |
| R3 | ✅ | ✅ | ✅ | **不归属** | **黑名单优先于白名单**（D1，最易错） |
| R4 | ✅ | ❌ | ✅ | **归属** | 白名单冗余，不改变结果 |
| R5 | ❌ | ❌ | ✅ | **归属** | 跨类型单独追加 |
| R6 | ❌ | ✅ | ✅ | **归属** | 公式直接结果：黑名单只在"类型命中"分支生效；**测试必须锁死** |
| R7 | ❌ | ✅ | ❌ | **不归属** | |
| R8 | ❌ | ❌ | ❌ | **不归属** | |
| R9 | 三字段全 null | | | **全部不归属**（不是"全部归属"） | 空 = 空集（07 §9.10） |
| R10 | 品项 `DishTypeId = Guid.Empty` | | 白名单含该品项 | **归属**（TypeIncluded=false 分支） | 临时菜/无类型品项 |
| R11 | 命中 2 个档口，SortOrder 3 与 1 | | | `Match` 返回 [档口1, 档口3]；`CurrentStationId=档口1` | 稳定排序 |
| R12 | 命中 2 档口，仅档口3 在该工序有屏 | | | `CurrentStationId=档口3` | 候选 = "本工序有屏承接"的命中档口 |
| R13 | 命中 0 档口 | | | `CurrentStationId=null`，记 `Error: STAGE_NO_STATION`，该工序按"无屏承接"跳过；**v7.23 有痕降级**：划满整行落 `Done` 但带 `WarningCodes=STAGE_NO_STATION`（见 `stage-no-station-degradation.md`） | 禁止静默当完成 |
| V1 | 桌台屏 `TableIds` 空 `TableAreaIds` 空 | | | **任意桌都可见**（不限） | v7.9/v7.11 |
| V2 | `TableIds={A}`，行 `TableId=B`；`TableAreaIds` 空 | | | **不可见** | |
| V3 | `TableIds` 空，`TableAreaIds={"一楼大厅"}`，行 `AreaName=" 一楼大厅 "` | | | **可见**（Trim + 忽略大小写） | |
| V4 | `TableIds={B}`，行 `TableId=B`，`TableAreaIds` 不含其区域 | | | **可见**（并集） | **不是交集** |
| V5 | 范围非空，行 `TableId=Guid.Empty`（外卖） | | | **不可见** | `Guid.Empty ∉ TableIds`（03 §2.11.5 边界 1） |
| V6 | `StationIds` 空 + `TerminalType=Station` | | | **不可见**（`SCREEN_NO_STATION`） | 与 V7 语义相反 |
| V7 | `StationIds` 空 + `TerminalType=Composite` | | | **可见**（档口维度不约束） | 03 §2.11.5 ③ 括注 |
| V8 | `VisibleStages=""` + `Role=Cook` | | | 有效工序 = `{Cook}` | |
| V9 | `VisibleStages="Prep,Cook"` + `Role=Cook` | | | 有效工序 = `{Prep,Cook}`（`VisibleStages` 优先） | |
| V10 | `VisibleStages=""` + `Role=null` + `Composite` | | | 有效工序 = `{Prep,Cook,Expo}` | |
| V11 | 请求工序 ∉ 有效工序 | | | `STAGE_NOT_VISIBLE`（403），不下发、不接收 | 08 §10.6 |

> **最容易跑偏的 3 点**：R3（黑名单优先）、R6（类型未命中时黑名单不生效）、V4（桌台范围是并集，两列都空才"不限"）。

---

## 5. 划单 / 部分划单 / 撤单契约

### 5.1 命令与快照

```csharp
public readonly record struct BumpCommand(
    Guid DetailId,
    Stage? Stage,            // 二态模式 = null（§7 待裁决 3）
    decimal Qty,             // 本次份数；调用方未给时由服务端补 RemainingQty
    int ExpectedVersion,
    Guid TerminalId,
    string? OperatorName,
    Guid ClientEventId,      // 幂等键
    DateTimeOffset OccurredAt);

public readonly record struct LineSnapshot(
    Guid DetailId, Guid OrderId, Guid TableId, int LineNo,
    decimal Qty, decimal CompletedQty, decimal CancelledQty, decimal QtyStepSnapshot,
    WorkflowStage WorkflowStage, StageStatus StageStatus, string StagePathSnapshot, int Version,
    decimal? GiftQty, bool IsRush, bool IsRemind, bool IsHold, NotifyState NotifyState,
    DateTimeOffset? LastFireAt, DateTimeOffset? ProducedAt, int TotalTimeoutSeconds,
    Guid? CurrentStationId)
{
    public decimal RemainingQty => QtyMath.Remaining(Qty, CancelledQty, CompletedQty);
    public bool IsTerminal => WorkflowStageRules.IsTerminal(WorkflowStage);
}

public readonly record struct BumpContext(
    bool EnableOperate,
    bool EnableWorkflowState,
    FlowMode FlowMode,
    EffectiveStageSet VisibleStages,
    StagePathSnapshot Path,
    IReadOnlySet<Guid> MatchedStationIds,
    IServedStageProbe Served,
    DateTimeOffset Now);
```

### 5.2 划单判定（`BumpPolicy`，落库即确认，02 §2.8）

```csharp
public static class BumpPolicy
{
    public static TransitionDecision DecideStageComplete(in BumpCommand cmd, in LineSnapshot line, in BumpContext ctx);
    public static TransitionDecision DecideTwoState(in BumpCommand cmd, in LineSnapshot line, in BumpContext ctx);   // EnableWorkflowState=false
}
```

**校验顺序（固定，决定返回哪个错误码 —— coder 不许自行调整）**

| 步 | 校验 | 失败错误码 |
|---|---|---|
| 1 | 终端可划单 `EnableOperate` | `TERMINAL_NOT_ALLOWED`（403） |
| 2 | 工序是否合法：二态下 `Stage != null`；三态下 `Stage == null` | `WORKFLOW_DISABLED` / `VALIDATION_FAILED` |
| 3 | 工序可见性 `Stage ∈ VisibleStages` | `STAGE_NOT_VISIBLE`（403） |
| 4 | 行终态：`Closed` / `Cancelled` / `Done` 或 `Void` | `DETAIL_CLOSED` / `DETAIL_CANCELLED` / `DETAIL_ALREADY_COMPLETED` |
| 5 | 阶段匹配 `Stage == line.WorkflowStage` | `STAGE_MISMATCH`（409） |
| 6 | 乐观锁 `cmd.ExpectedVersion == line.Version` | `VERSION_CONFLICT`（409） |
| 7 | 份数 `Qty > 0` 且 `QtyStep` 倍数 | `VALIDATION_FAILED` / `QTY_STEP_MISMATCH` |
| 8 | `Qty ≤ RemainingQty` | `QTY_EXCEEDS_REMAINING`（409） |
| 9 | 称重菜 `Qty == RemainingQty` | `WEIGHED_ITEM_NOT_SPLITTABLE`（409） |

> 顺序理由：先判"该不该做"（权限/配置/可见/状态），再判"并发是否过期"，最后判"做多少"。第 6 步必须在 7–9 之前——数量校验以快照为基准，快照过期时数量结论无意义。

**允许时生成的 `LineTransitionPlan`**

| 情形 | ToStage | ToStatus | Qty 副作用 | 回执 | 推送 | 打印 |
|---|---|---|---|---|---|---|
| `Qty < RemainingQty`（部分） | 不变 | `Doing` | `CompletedQty += Qty`（本阶段进度） | `Item.Complete`（`IsFullComplete=false`，`CompletedQty=本次`、`RemainingQty`） | 无（仅本屏自更新） | 数量 = 本次 |
| `Qty == RemainingQty`，有下一站 | 下一站 | `Waiting` | **`CompletedQty = 0`**（新阶段进度归零）；`StageCompleteTime=now`、`StageElapsedSeconds`；`StageBeginTime=now`（新阶段）；`CurrentStationId` 重算 | `Item.Complete`（`IsFullComplete=true`） | `LineCompleted`（上游屏移除）+ `StageAdvanced`（下游） | 数量 = 本次 |
| `Qty == RemainingQty`，最后一站 | `Done` | `Completed` | `CompletedQty += Qty`（= `Qty − CancelledQty`，定格）；`StageCompleteTime=now`、`StageElapsedSeconds`；+ `Order.Done` 回执 | `Item.Complete` + `Order.Done` | `LineCompleted` / 整单完成事件 | 数量 = 本次 |
| 二态模式 | `Done` | `Completed` | `CompletedQty += Qty`（单阶段即累计，定格 `Qty − CancelledQty`） | `Item.Complete`（`IsFullComplete = RemainingQty==0`） | `LineCompleted` | 数量 = 本次 |

**`ProducedAt` 写入时点（最容易错）**：`ProducedAt` = **进入待传菜那一刻**（05 §4.4.1），即"本阶段完成且 `ToStage == Expo`（含越级直接 Done）"时写入；若 `Path` 不含 `Expo`（如 `[Prep]`）→ 完成即 `Done`，同样写 `ProducedAt`。**不得**在每次部分划单时写。写作规则：

```
写 ProducedAt ⟺ plan.ToStage ∈ { Expo, Done } ∧ line.ProducedAt == null
同时写 ProducedSeconds = ProducedAt - (LastFireAt ?? OrderCreateTime)
       IsTimeout = ProducedSeconds > TotalTimeoutSeconds
       TimeoutSeconds = max(0, ProducedSeconds - TotalTimeoutSeconds)（未超时 = null）
```

### 5.3 部分划单语义（`05 §4.6` / D13）

| 概念 | 定义 | 禁止 |
|---|---|---|
| 行粒度 | 一行 = 一个 POS `LineNo`；加菜必须新 `LineNo`（KDS 不合并同品项多行） | 按品项合并明细行 |
| 划单粒度 | `DetailId + 本次份数`；`CompletedQty` 记**本阶段**进度（推进归零） | "整行全有或全无" |
| 跨阶段 | `CompletedQty` 推进下一阶段归零、`CancelledQty` 保留；`Done` 定格 `Qty − CancelledQty`（历史阶段产量看 `OperationLog` / `OrderDetailStageLog`） | 把 `CompletedQty` 跨阶段累加（新阶段 `RemainingQty` 恒为 0、第二站起无法划单） |
| 推进守卫 | `RemainingQty == 0`（= `CompletedQty + CancelledQty == Qty`） | `CompletedQty == Qty`（退份后永远不成立） |
| 恒等式 | `0 ≤ CompletedQty + CancelledQty ≤ Qty` | 超划、负值 |
| 合并卡份数 | 卡上"待出" = `Σ RemainingQty`；来源明细弹窗每条显示 `RemainingQty` | 用 `Qty` 当待出 |
| 批量划分配（卡级） | 按等待时长倒序 → `TableSortOrder` 升序 → `OrderCreateTime` 升序，逐行填满（05 §4.6.4） | 平均分/数组顺序 |
| 幂等 | `ClientEventId` 去重；重复到达不重复累加 | 靠"再查一次 CompletedQty"去重 |

### 5.4 整卡划单（`StageCompleteBatch`）

```csharp
public enum BumpScope { Card, Selection }

public sealed record BatchBumpCommand(
    BumpScope Scope,
    string? CardKey,                       // Scope=Card 必填
    IReadOnlyList<BatchItem> Items,        // Scope=Selection 必填
    Stage? Stage,
    Guid TerminalId,
    string? OperatorName,
    Guid ClientEventId,
    DateTimeOffset OccurredAt);

public readonly record struct BatchItem(Guid DetailId, decimal Qty, int ExpectedVersion);

public sealed record BatchBumpResult(Guid BatchUid, IReadOnlyList<BatchItemResult> Results);
public readonly record struct BatchItemResult(Guid DetailId, decimal Qty, bool Success, ErrorCode? ErrorCode, string? ErrorMessage);
```

规则（08 §10.5.4）：`Scope=Card` 由**服务端展开**该卡该工序全部 `RemainingQty > 0` 行（不受分页影响）；逐条独立乐观锁，**部分失败不回滚已成功行**；全部无可划行 → `NOTHING_TO_BUMP`（静默刷新）。

### 5.5 撤销 / 撤单（`03 §2.19`）

判定顺序（`UndoPolicy.Decide`）：

| 步 | 条件 | 失败错误码 |
|---|---|---|
| 1 | `EnableUndo == true` | `UNDO_DISABLED`（403，**新码**，§7 待裁决 5） |
| 2 | 归属：`op.TerminalId == cmd.TerminalId`；`RequireSameOperator` 时 `op.OperatorName == cmd.OperatorName` | `UNDO_NOT_OWN_ACTION`（403，**新码**） |
| 3 | `op.RevertedAt == null`（一条只能撤一次） | `UNDO_ALREADY_REVERTED` |
| 4 | `now - op.OccurredAt <= UndoWindowSeconds` | `UNDO_WINDOW_EXPIRED` |
| 5 | `line.WorkflowStage == op.ToStage`，且 `line.WorkflowStage ∉ {Cancelled, Void, Closed}`（`Done` **允许**：撤销"交付"= 回退到 `Expo`） | `UNDO_STATE_ADVANCED`（`Reason=Terminal` 区分终态） |
| 6 | `line.Version == cmd.ExpectedVersion` | `UNDO_CONFLICT` |
| 7 | `UndoScope=PerDetail` 已满足；`LastActionOnly` 时 `op.Uid` 必须是本屏最后一条可撤操作 | `UNDO_STATE_ADVANCED`（`Reason=NotLastAction`） |

**回滚清单（漏一项就出错账，03 §2.19.3）** —— 全部体现在 `LineTransitionPlan`：

| 数据 | 处理 |
|---|---|
| `WorkflowStage` | `ToStage = op.FromStage`（回本操作的 `FromStage`，**不是"上一格"**） |
| `StageStatus` | `Waiting` |
| `StageCompleteTime` / `StageElapsedSeconds` | `null` |
| `OrderDetailStageLog` | `ExitAt=null`、`ElapsedSeconds=null`、`IsReverted=1` |
| `ProducedAt` / `ProducedSeconds` / `IsTimeout` / `TimeoutSeconds` | 若 `line.ProducedAt >= op.OccurredAt` → `ClearProducedSnapshot=true` |
| `CompletedQty` | 被撤操作为**整段完成**（`ToStatus=Completed`）→ `Qty − CancelledQty − op.Qty`；部分划单（`ToStatus=Doing`）→ `CompletedQty − op.Qty`；下限 0。⚠️ 不是 `Qty − CancelledQty`（会抹掉推进前部分进度，令 `RemainingQty=0` 再次卡死；v7.13） |
| `SkippedStages` | 撤销越级操作时清空 |
| `NotifyState` / `NotifyFlags` | 回退到 `op.BeforeState` 中的值（如 `40→20`） |
| POS 回执 | `Item.Undo`（`UndoStage=op.ToStage`、`RestoredStage=op.FromStage`；中间跳过阶段不发） |
| 打印 | 已打印：`PrintJob.Status=Cancelled` + 可选"作废单"；未打印：任务作废 |
| 推送 | `LineReverted`（单行）/ `BatchReverted`（整批） |

> `UndoPlanPolicy.RevertedQty`（Core 判定层，当前生产撤销路径 `UndoAsync` 未消费）仍按旧式 `min(op.Qty, line.CompletedQty)`，待撤销编排/批量撤销接入时随本口径改为 `RestoredCompletedQty`。

**整批撤销是原子的**：批次内任一行不满足 → `BATCH_UNDO_PARTIAL_BLOCKED`，整体拒绝（08 §10.5.4）。

**重划（`StageRedo`）**：5 秒窗口**仅 UI 门槛**，服务端不校验窗口、不记 deadline；重划 = **一次全新划单**（走 §5.2 全部校验，无豁免），`OperationLog.RedoOfOperationUid` 指向被撤销操作；被撤销记录已重划过 → `REDO_TARGET_GONE`（`Reason=Consumed`）。

### 5.6 写路径（七步，`KDS-数据库性能设计 §2.2`）

| 步 | 动作 | 归属 | 约束 |
|---|---|---|---|
| ① | 校验（内存，0 查库） | Core（`BumpPolicy` / `UndoPolicy`） | 输入只用 `LineSnapshot` + 配置快照 |
| ② | 单条 `ExecuteUpdate` 更新 `OrderDetail`（`Version` 守卫） | Infrastructure | `affected == 0` → `VERSION_CONFLICT` / `QTY_EXCEEDS_REMAINING` |
| ③ | 插 `OrderDetailStageLog`（1 行） | Infrastructure | `(DetailId, Stage)` 唯一 |
| ④ | 插 `OperationLog`（1 行，含 `FromStage`/`ToStage`/`VersionAt`/`Qty`/`ClientEventId`） | Infrastructure | `ClientEventId` 唯一索引 = 幂等 |
| ⑤ | 插 `OutboxMessage`（回执，入队即返回） | Infrastructure | `IdempotencyKey = DetailId + Stage + OccurredAt` |
| ⑥ | 提交事务 | Infrastructure | ②–⑤ 同一事务；**回执不在这里发 HTTP** |
| ⑦ | 更新内存投影 → 推送各屏 | Workflow | 提交后执行；推送失败不回滚写 |

### 5.7 边界用例表（≥6）

| # | 输入 | 期望 | 合法/非法 |
|---|---|---|---|
| B1 | `Qty=3, Remaining=3`，划 `Qty=3`，`Version` 对 | `CompletedQty=3`，`Completed`，推进；`Item.Complete(IsFullComplete=true)` | 合法 |
| B2 | 同上，划 `Qty=2` | `CompletedQty=2`，`Doing`，不推进；`IsFullComplete=false`；打印 2 份 | 合法 |
| B3 | `Remaining=1`，划 `Qty=2` | `QTY_EXCEEDS_REMAINING`（**不写入任何行**） | 非法 |
| B4 | `Qty=0` | `VALIDATION_FAILED` | 非法 |
| B5 | `QtyStep=0.5`，划 `0.3` | `QTY_STEP_MISMATCH` | 非法 |
| B6 | `QtyStep=0.5`，划 `0.5` | 合法；`Remaining` 减 0.5（`QtyMath` 归一，无浮点误差） | 合法 |
| B7 | 称重菜 `Qty=1.2`，划 `0.6` | `WEIGHED_ITEM_NOT_SPLITTABLE` | 非法 |
| B8 | 称重菜 `Qty=1.2`，划 `1.2` | 合法 | 合法 |
| B9 | `Version=3` 提交，库里已 `4` | `VERSION_CONFLICT` | 非法 |
| B10 | 同 `ClientEventId` 重投 | `DUPLICATE_EVENT`（HTTP 200，视为成功） | 合法（幂等） |
| B11 | `CancelledQty=3=Qty` 后划单 | `DETAIL_CANCELLED` | 非法 |
| B12 | `Remaining=0`（已划完）但阶段未推进（异常态）再划 | `DETAIL_ALREADY_COMPLETED` | 非法 |
| B13 | 撤销：`100s` 前 `Prep→Cook`，现仍 `Cook`，`Version` 未变 | 成功，回 `Prep`、`Waiting` | 合法 |
| B14 | 撤销：`121s` 前 | `UNDO_WINDOW_EXPIRED` | 非法 |
| B15 | 撤销：现为 `Expo`（已被制作屏推进） | `UNDO_STATE_ADVANCED` | 非法 |
| B16 | 撤销：`op.RevertedAt` 非空 | `UNDO_ALREADY_REVERTED` | 非法 |
| B17 | 撤销：`Version` 变了 | `UNDO_CONFLICT` | 非法 |
| B18 | 撤销：别的屏的操作（`RequireSameOperator=1`） | `UNDO_NOT_OWN_ACTION` | 非法 |
| B19 | 撤销制作完成（写过 `ProducedAt`） | `ProducedAt/ProducedSeconds/IsTimeout/TimeoutSeconds` 全清空 | 合法（**漏清 = 幽灵超时**） |
| B20 | 撤销 `A→C` 越级（`SkippedStages=[B]`） | 回 `A`，`SkippedStages` 清空 | 合法（**不是回 `B`**） |
| B21 | 整批撤销中 1 行已被推进 | `BATCH_UNDO_PARTIAL_BLOCKED`，整批不撤 | 非法 |
| B22 | 二态模式划单（`Stage=null`） | 行 `Done`，`Remaining=0`；`IsFullComplete=true` | 合法（待 PM 裁决 3） |
| B23 | 二态模式 + `Stage=Prep` | `WORKFLOW_DISABLED` | 非法 |
| B24 | `EnableOperate=false` 的屏提交划单 | `TERMINAL_NOT_ALLOWED` | 非法 |
| B25 | 综合屏（`EnableOperate=1`）撤销自己划的单 | 与其他屏**同一套四条**，无特殊化（03 §2.19.11） | 合法 |
| B26 | 撤销传菜屏 `Expo→Done`（现 `Done`，`op.ToStage=Done`） | 成功，回 `Expo` + `Waiting`；`Item.Undo(UndoStage=Done, RestoredStage=Expo)` | 合法（**`Done` 允许作为当前态，只要等于 `op.ToStage`**） |
| B27 | 撤销一条 `op.ToStage=Cook`，而现态是 `Cancelled` | `UNDO_STATE_ADVANCED`（`Reason=Terminal`） | 非法 |
| B28 | 撤销后 5 秒内点【重划】，但该行已被别人推进（`Version` 变） | `VERSION_CONFLICT`（重划无豁免，走普通划单校验） | 非法 |

---

## 6. 依赖方向与工程约束

### 6.1 分层

```
                 ┌──────────────────────────┐
                 │   Kds.Api / Kds.App      │  端点、DTO、DI 组合根
                 └───────────┬──────────────┘
                             │ 依赖
                 ┌───────────▼──────────────┐        ┌──────────────────────────┐
                 │      Kds.Workflow        │        │  Kds.Infrastructure      │
                 │  引擎编排（七步写路径）   │        │  EF Core / Dapper /       │
                 └───────────┬──────────────┘        │  SignalR / MQTT / 方言    │
                             │ 依赖                   └───────────┬──────────────┘
                 ┌───────────▼──────────────┐                    │ 实现 Core 的端口
                 │        Kds.Core          │◄───────────────────┘
                 │  领域/纯逻辑/端口接口     │   （Core/Workflow 不引用 Infrastructure）
                 └──────────────────────────┘
```

- **依赖方向**：`Api/App → Workflow → Core`；`Infrastructure → Core`（只实现端口）。**Core 与 Workflow 不得引用 Infrastructure、EF Core、Dapper、SignalR、ASP.NET、MQTT、任何 OS API。**
- 唯一的第三方例外：Workflow 允许 `Microsoft.Extensions.Logging.Abstractions`（只用 `ILogger<T>`）；Core **零第三方依赖**（§7 待裁决 6）。

### 6.2 放 Core 还是放 Workflow

| 内容 | 放哪 | 判据 |
|---|---|---|
| 枚举、错误码、值对象（`StagePathSnapshot` / `MergeRule` / `MergeKey` / `StationRule` / `ScreenScope`…） | **Core** | 纯数据 + 纯逻辑，无 IO |
| 快照与命令 DTO（`LineSnapshot` / `BumpCommand` / `LineTransitionPlan`…） | **Core** | 策略入参/出参，禁止出现 EF 实体 |
| 纯策略：`MergeKeyBuilder`、`MergeBaseNameResolver`、`StationMatcher`、`EffectiveStages`、`RowVisibility`、`StagePathParser`、`StageProgression`、`BumpPolicy`、`UndoPolicy`、`TimeoutPolicy`、`QtyMath`、`BusinessDateCalculator`、`SeasonMealPeriodResolver` | **Core** | 可 100% 内存单测，给定 `now` 结果确定 |
| 端口接口（`IOrderDetailRepository` / `IOperationLogStore` / `IOutboxQueue` / `IClock` / `IRevisionCounter` / `IScreenNotifier` / `IReferenceDataProvider` / `ICardIndex` / `IPrintTaskSink` / `IUnitOfWork`） | **Core.Ports** | 由 Infrastructure 实现；Core 不 new 实现 |
| 七步写路径编排（`LineCommandService`：策略→事务→Outbox→投影→推送） | **Workflow** | 涉及事务/端口/顺序 |
| 阶段推进编排（`StageAdvancer`：`Advance` + `CurrentStationId` 重算 + `SkippedStages` 落库） | **Workflow** | 需要拓扑探针 + 端口 |
| 屏幕组装（`DisplayProjection` / `CardAssembler`：先过滤→再分组→每工序 `MergeKey`） | **Workflow** | 内存投影的宿主 |
| 批量划单/整批撤销编排 | **Workflow** | 逐条判定 + 部分失败语义 |
| 入站事件解析与幂等（`EventLog`） | Workflow（解析在适配层）+ Infrastructure（落库） | 事件契约 → 命令 |
| EF Core 映射、仓储实现、方言翻译、Outbox 派发、打印执行 | **Infrastructure** | 唯一允许碰 DB/网络的地方 |
| HTTP/SignalR 端点、DTO 序列化、鉴权 | **Api** | |
| 前端渲染、本地显示偏好 | Kds.Web / Kds.App | 不参与业务判定 |

### 6.3 端口清单（最小集，够跑通本卡所有契约）

```csharp
namespace Kds.Core.Ports;

public interface IClock { DateTimeOffset Now { get; } }

public interface IReferenceDataProvider          // 只读参考快照（内存）
{
    StoreSnapshot Store { get; }
    TerminalSnapshot GetTerminal(Guid terminalId);
    StationRule? GetStation(Guid stationId);
    StagePathSnapshot ResolveStagePath(Guid? dishItemId, Guid dishTypeId);
    ItemIdentity GetItemIdentity(Guid dishItemId);      // 品项 → (Uid, DishTypeId)
    IServedStageProbe ServedStages { get; }             // (StationId, Stage) 可达集合
    string? GetAreaName(Guid tableId);
}

public interface ILineSnapshotStore               // 内存投影（热路径）
{
    bool TryGet(Guid detailId, out LineSnapshot line);
    IReadOnlyList<LineSnapshot> Query(Guid terminalId);       // 已按 ScreenScope 过滤
}

public interface ILineRepository                  // 写路径（单条条件更新）
{
    Task<int> ApplyAsync(LineTransitionPlan plan, CancellationToken ct);     // ②
}

public interface IAuditWriter                     // ③④
{
    Task AppendStageLogAsync(StageLogWrite log, CancellationToken ct);
    Task AppendOperationAsync(OperationLogWrite log, CancellationToken ct);
}

public interface IOutboxQueue                     // ⑤
{
    Task EnqueueAsync(OutboundReceipt receipt, CancellationToken ct);
}

public interface IScreenNotifier                  // ⑦
{
    Task PublishAsync(IReadOnlyList<ScreenEvent> events, CancellationToken ct);
}

public interface IRevisionCounter
{
    long Current { get; }
    long Next();                                  // 与业务落库同一事务内递增（02 §2.10.4）
}

public interface ICardIndex
{
    IReadOnlyList<Guid> ResolveLineIds(string cardKey, Stage stage);        // Scope=Card 展开
}

public interface IPrintTaskSink
{
    Task EnqueueAsync(IReadOnlyList<PrintTaskHint> hints, CancellationToken ct);
}

public interface IUnitOfWork
{
    Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct);  // ②–⑤ 同一事务
}
```

### 6.4 三条工程铁律（可测）

| # | 铁律 | 怎么测 |
|---|---|---|
| E1 | Core 内 **零 IO、零静态可变状态**：策略不读 `DateTime.Now`、不读配置单例、不查库 | 代码评审 + `Core` 项目引用清单断言（无 EF/Dapper/Http） |
| E2 | **热路径 0 查库**：`Query`（组装）与 `DecideXxx`（判定）只吃内存快照；写路径一次事务 | `Workflow.Tests` 用 fake 端口，断言 `ILineRepository.ApplyAsync` 调用次数；`Api.Tests` 断言推屏期间无 SQL（用计数型 DbConnection 拦截器） |
| E3 | 策略**返回错误码而非抛异常**（业务失败是正常返回） | 单测断言 `decision.IsAllowed == false && ErrorCode == ...`，不 `Assert.Throws` |

### 6.5 测试归属（供 tester 拆用例，核心模块行覆盖 ≥70%）

| 被测目标 | 测试项目 | 至少覆盖 |
|---|---|---|
| `StagePathParser` / `StageProgression` | `Kds.Core.Tests` | §2.4 八条 + §2.5 六条 |
| `MergeKeyBuilder` / `MergeBaseNameResolver` | `Kds.Core.Tests` | §3.5 M1–M25（**每项条件 1 正 1 反**） |
| `StationMatcher` | `Kds.Core.Tests` | §4.3 R1–R13（R3/R6 必含） |
| `EffectiveStages` / `RowVisibility` | `Kds.Core.Tests` | §4.3 V1–V11（V4/V5/V7 必含） |
| `TimeoutPolicy` | `Kds.Core.Tests` | 起菜/等叫/定格/严格大于/预警 ≥ |
| `BumpPolicy` / `UndoPolicy` | `Kds.Core.Tests` | §5.7 B1–B25 |
| 七步写路径（幂等、Version 守卫、部分失败） | `Kds.Workflow.Tests` | `DUPLICATE_EVENT`、`VERSION_CONFLICT`、`BATCH_UNDO_PARTIAL_BLOCKED` |
| 组装顺序（过滤→分组→MergeKey） | `Kds.Workflow.Tests` | 桌台/菜品两模式 + 已完成视图同口径 |

---

## 7. 未决问题（需 PM / 用户拍板）

> 每项都给出**我的建议**，`待 PM 裁决` 前 coder 按建议实现并在 PR 描述里标 `DECISION-PENDING`。

| # | 问题 | 冲突点 | 建议（本卡已按此写契约） |
|---|---|---|---|
| 1 | `OrderType` 值域 | `07 §9.3` 写 `DineIn/Takeaway/Banquet(V2)`；`schema/common.schema.json` 写 `DineIn/Takeaway/Pickup` | **以 schema 为准**（契约真值）：`DineIn/Takeaway/Pickup`；`Banquet` 等 V2 再加值（枚举只增不改） |
| 2 | **DDL 落后 PRD**（v6.64） | 缺 `VisibleStages`/`TableIds`/`TableAreaIds`/`Merge_Topping_*`/`MergeRuleByStageJson`/`IsAdded`/`LastBump*`/`TotalTimeoutSource`/`BatchUid`/`RedoOfOperationUid`/`RedoAt`/`OpenedAt`/`SearchIndex`；`Station.Role` 待删 | 建议 PM 单开一张「DDL 对齐 07 §9」卡，**排在核心引擎实现卡之前** |
| 3 | 二态模式（`EnableWorkflowState=false`）的划单动作 | `08 §10.6` 有 `WORKFLOW_DISABLED`，但 `02 §2.6.3` 要求二态能划单（直接置 `Done`） | 二态划单 = `Action=StageComplete` + `Stage=null`（合法）；带 `Stage` → `WORKFLOW_DISABLED`。需在 08 §10.5.3 补一句 |
| 4 | `Void` 能否从 `Done` 发起 | `02 §2.6.2` 图示"任意状态→Void"；`03 §2.15.1` 与 `§2.15.7` 写"任意**非终态**→Void"；`03 §2.17.4` 要求 `VoidQty ≤ CompletedQty`（意味着已出品可报损） | 允许 `{Pending,Prep,Cook,Expo,Done} → Void`，禁止 `Cancelled/Closed`。理由：报损本义就是"已出品后作废"，禁掉 `Done` 会让整行出品后的打翻无处记录 |
| 5 | 新增错误码 | `08 §10.6` 无 `UNDO_DISABLED` / `UNDO_NOT_OWN_ACTION` | 按"只增不改"补两条（403），由 PM 登记 08 §10.6 与语言包（`err.UNDO_DISABLED`） |
| 6 | Workflow 是否允许引用 `Microsoft.Extensions.Logging.Abstractions` | `13 §15` 未写死 | 允许（仅 `ILogger<T>`），Core 保持零第三方依赖 |
| 7 | `RemainingQty` 是否可能为负 | 退菜与划单并发时条件更新已挡住；但历史脏数据可能为负 | 建议领域层**夹紧为 0** 并记 `Warning: QTY_UNDERFLOW`；写入前 `QtyMath.Normalize` + `Math.Max(0, …)` |

---

## 附录 A 本卡用到的错误码（与 `08 §10.6` 对齐）

| 场景 | 错误码 | HTTP | 来源 |
|---|---|---|---|
| 划单成功 / 幂等命中 | `OK` / `DUPLICATE_EVENT` | 200 | 08 |
| 超划 / 步长 / 称重 / 版本 / 阶段 / 已退 / 已清 / 已完成 | `QTY_EXCEEDS_REMAINING` / `QTY_STEP_MISMATCH` / `WEIGHED_ITEM_NOT_SPLITTABLE` / `VERSION_CONFLICT` / `STAGE_MISMATCH` / `DETAIL_CANCELLED` / `DETAIL_CLOSED` / `DETAIL_ALREADY_COMPLETED` | 409 | 08 |
| 权限 / 可见性 | `TERMINAL_NOT_ALLOWED` / `STAGE_NOT_VISIBLE` | 403 | 08 |
| 撤销 | `UNDO_WINDOW_EXPIRED` / `UNDO_STATE_ADVANCED` / `UNDO_ALREADY_REVERTED` / `UNDO_CONFLICT` / `BATCH_UNDO_PARTIAL_BLOCKED` / `REDO_TARGET_GONE` | 409 | 08 |
| 撤销（**新增**） | `UNDO_DISABLED` / `UNDO_NOT_OWN_ACTION` | 403 | 本卡 §7-5 |
| 整卡划无可划 | `NOTHING_TO_BUMP` | 409 | 08 |
| 二态模式误传工序 | `WORKFLOW_DISABLED` | 409 | 08 |
| 入站格式 | `VALIDATION_FAILED` / `GIFT_QTY_EXCEEDS_QTY` | 400 | 08 |

## 附录 B 本卡验收项自查

| 验收要求 | 本文位置 |
|---|---|
| 领域实体与 29 表对得上、V1 预留明确 | §1.5（29 行全列，`TerminalPane` 标 V1.1 预留） |
| 状态枚举 8 态 + 4 阶段态 + 标记位 | §2.1 / §2.1.6 |
| 状态 → 下一步转换矩阵（合法/非法） | §2.2 / §2.3（含 10 条脚注 + S1–S15） |
| 撤销四条件接口签名 | §2.7 + §5.5（判定顺序 + 回滚清单 + B13–B21） |
| MergeKey 算法 + 7 项参与方式 | §3.2 / §3.3 / §3.4 |
| MergeKey 边界用例（每项开/关） | §3.5 M1–M25 |
| 档口反选签名 + 边界 | §4.1 + §4.3 R1–R13 |
| 划单 / 部分划单 / 撤单签名 + 边界 | §5.1–§5.5 + §5.7 B1–B28 |
| 依赖方向 Core/Workflow 划分 | §6.1 / §6.2 / §6.3 |
| 无待定项 | 每一个接口都有签名 + 边界用例；不确定项集中在 §7 且每条都给了建议 |
