# StoreId 从 Guid 放宽为 string（门店标识改用 POS 编号）

> **卡**：t_12ded4de（architect 架构方案卡）· **基线**：`5835641`（wt/t_12ded4de 出发点）
> **产出**：本文件（`docs/Design/store-id-string-migration.md`）。**本卡只出方案，不实现代码、不改 PRD/schema/DDL/src**；实施由后续卡按本文清单执行。
> **真值顺序**（冲突时按此裁决）：用户拍板（POS 门店标识是整数、放宽成 string）→ 本方案 §1 决策 → `docs/Prd/schema/*.json`（契约机器可读真值）→ `docs/POS-对接契约.md` / PRD 08 → PRD 07 / 两份 DDL → 现有代码。

---

## 0. 方案摘要

1. **确认方案 A（全链路 string）**：`Envelope.StoreId`、`Heartbeat.Payload.StoreId`、25 个实体/表、`OutboxMessage.StoreId`、Snapshot、`PosReceipts` 工厂全部从 `Guid` 改为 `string`；Core / Workflow 业务逻辑零改动（仓内两工程 **0 处** `StoreId` 引用）。
2. **StoreId 权威格式**（写进 POS 契约的那一条）：`^[1-9][0-9]{0,9}$` —— POS 门店编号的**十进制字符串**，1–10 位 ASCII 数字、首位 1–9、**无前导零/空白/符号/字母**；必须用 JSON **string** 传（`"123"`，不得传 JSON number `123`）。
3. **口径更正**：仓内实际是 **29 张表**（不是任务卡写的 30 个实体），其中 **25 张有 `StoreId`**、**4 张没有**（`OrderDetail` / `OrderDetailStageLog` / `OrderTableRel` / `TerminalPane`，靠 `OrderId` / `DetailId` 归属订单）。
4. **单店仍强校验**：入站信封 `StoreId` 与 `StoreConfig.StoreId`（本店部署配置）**逐字符相等**才受理；不一致直接 `400 VALIDATION_FAILED`（Reason `StoreIdMismatch`），**不忽略、不归一为本店**；所有出站/日志/回执的 `StoreId` 一律写本店 `StoreConfig.StoreId`。
5. **StoreId 来源**：部署配置 `Kds:StoreId`（环境变量 `KDS_Kds__StoreId`，默认 `"123"`）→ 首装种子写入 `StoreConfig.StoreId`；`StoreId` 与 `StoreCode`（`SILE-CY-001`）是**两个字段**，不再由 `StoreCode` 派生。
6. **迁移**：EF 迁移 `StoreIdToString` 只改模型/迁移快照（SQLite 列本来就是 `TEXT`，存量值不动）；旧种子 Guid 字符串（`22b16167-2770-5997-bbb4-c2598a99cf26`）→ 配置 StoreId 的值转换由启动期 `StoreIdentityReconciler` 在**单个事务**里对 25 张表统一改写，成功后校验、失败即回滚并中止启动；回滚靠“升级前备份 kds.db + 反向 SQL 模板”，验证 SQL 见 §4.5。

---

## 1. 关键决策（选了什么 + 为什么不选另一个）

| # | 决策 | 选型 | 理由 / 被否决方案 |
|---|---|---|---|
| D1 | `StoreId` 类型路线 | **A：全链路 `Guid` → `string`**（`StoreId` 直接承载 POS 整数编号） | KDS 单店部署，Guid 门店标识是“上云多店/云端签发”（PRD 07 附录 9A.2）才需要的设计；当前无云端，自造 Guid（`SeedIdentifiers.Create("store:...")`）无意义。否决 **B（保留 Guid StoreId + 新增 PosStoreNo）**：同一概念两列、两份唯一索引（`StoreId+PosOrderNo` 与 `PosStoreNo+PosOrderNo`）必长期打架，还要处处决定“以哪个为准”。否决 **C（POS 适配器把整数转成确定性 Guid）**：把契约缺口转嫁给每个 POS 适配器，且门店编号本身不可读、排障/对账都得反查映射表。 |
| D2 | 权威格式 | schema `type:string, minLength:1, maxLength:10, pattern:"^[1-9][0-9]{0,9}$"` | 与用户的“POS 门店标识是整数（如 123）”一致：整数的规范十进制串，不接受 `"00123"`（避免 `"00123"` 与 `"123"` 被当作两个门店而产生两份数据）、不接受空白/字母/符号、不接受 `"0"`。10 位覆盖 int32 正数上限（门店编号长度上限的假设见 §6 U1）。**不写 `format:uuid`、不保留 Guid 兼容分支**（旧 Guid 入站被 pattern 拒收，联调期显式暴露旧配置）。 |
| D3 | 单店是否校验入站 `StoreId` | **强校验（零容忍）**：不一致 → `400 VALIDATION_FAILED`，Reason `StoreIdMismatch`；不加新错误码 | ① 现有 17 个 `Process*` 直接把信封 `StoreId` 写进 `EventLog` / `OperationLog` / `OrderHeader` / `DishItem` / `DiningTable` / `Station` / `UserAccount` / `SoldOutLog`，不校验会产生查不到、不是本店的孤儿数据（所有查询按本店 `StoreId` 过滤）；② 邻店/另台 POS 误接入时会静默混单，`UX_OrderHeader_Store_PosNo` 也不拦；③ “忽略并改成本店”会让 `EventLog.Payload`（POS 原文）与列值自相矛盾，审计失真；④ `VALIDATION_FAILED` 已在契约闭集内，无需改号段。否决“单店忽略直接用本店”：把配置错误藏到事后对账。 |
| D4 | `StoreConfig.StoreId` 新值来源 | 部署配置 **`Kds:StoreId`**（`appsettings.json` → `KDS_Kds__StoreId` 环境变量，默认 `"123"`） | 与现有 `Kds:*` 配置装载路径一致（`KdsApiOptions.FromConfiguration`），KDS 服务化部署由外部配置定；首装种子写 `StoreConfig.StoreId`，升级库由 Reconciler 对齐。未来向导（PRD 10 §13.12）落地时改为向导写同一字段，不另造来源。 |
| D5 | `StoreId` 与 `StoreCode` 关系 | **两个字段、互不派生**：`StoreId` = POS 门店编号（`"123"`），`StoreCode` = KDS 本地门店编码（种子仍 `"SILE-CY-001"`） | 现有 PRD 10 §13.12 第 2 步写「门店编码 ← 写入 StoreId 派生」，与“StoreId 用 POS 编号”冲突 → 需 PM 改 PRD（见 §6 U3）。`StoreCode` 继续服务终端编码前缀/库名建议/展示，不动。 |
| D6 | 数据库存储类型 | SQLite：`TEXT`（不变）；SQL Server：`uniqueidentifier` → **`nvarchar(32)`**；EF `IsRequired().HasMaxLength(32)` | SQLite 的 Guid 本来就存 TEXT（EF Core 写 `D` 格式 36 字符文本），改 string 列类型零 DDL 变更。SQL Server 不再用 `uniqueidentifier`。DB 宽度 32 比契约最大长度 10 宽：**契约窄、存储宽**，以后放宽格式/位数不用再迁移；长度约束由入站 schema 把守。 |
| D7 | 迁移落点 | **EF 迁移只做模型/快照**（SQLite 存量值不动）+ **启动期 `StoreIdentityReconciler`** 做值改写（`MigrateAsync` 之后、`SeedAsync` 之前） | EF 迁移拿不到运行时配置（`Kds:StoreId`），无法通用地把旧 Guid 改成部署门店号。否决“迁移里硬编码 `'123'`”：真实门店号若非 123 需二次改写、回滚 SQL 还会失配。否决“删库重建”：存量订单/日志/主数据全丢。Reconciler 知道配置、单事务、幂等、可校验、可测试。 |
| D8 | 幂等键 / 唯一索引 | **全部不变**：`EventLog.EventId` 唯一；`UX_OrderHeader_Store_PosNo (StoreId, PosOrderNo)` 唯一；`UX_Outbox_IdempotencyKey` 不变（Outbox 幂等键不含 StoreId）；`(StoreId, ...)` 其它唯一索引定义不变，只换列类型 | 幂等语义不因门店标识的表现形式变化；改键格式会让存量 Outbox 行与新行撞号/重复回执。 |
| D9 | 种子/演示默认门店号 | `SeedIdentifiers.StoreId = "123"`（`const string`）；保留 `SeedIdentifiers.StoreCode = "SILE-CY-001"` | 与用户举的示例（如 123）一致，测试与本地演示开箱可用；生产部署显式改 `Kds:StoreId`。 |
| D10 | 入站 StoreId 校验位置 | `PosEventService.HandleCoreAsync` **schema 校验通过之后、事件分发 `switch` 之前**统一做一次（17 个 `Process*` 不各自校验） | 17 个处理器各自校验必然漏；schema 已保证 `StoreId` 存在且是合法格式串，此处只需比对本店配置。 |

---

## 2. 契约变更（`docs/Prd/schema/`）

### 2.1 `common.schema.json`

1. 在 `$defs` 内、`GuidOrEmpty` 之后**新增** `StoreId` 定义（原文可贴）：

```json
"StoreId": {
  "type": "string",
  "minLength": 1,
  "maxLength": 10,
  "pattern": "^[1-9][0-9]{0,9}$",
  "description": "门店编号：POS 侧整数门店号的十进制字符串（1–10 位 ASCII 数字，首位 1–9，无前导零/空白/符号/字母）。例：\"123\"。必须用 JSON string 传递，不得传 JSON number"
},
```

2. `$defs.Envelope.properties.StoreId`（基线 L290–291）由：

```json
"StoreId": {
  "$ref": "#/$defs/Guid"
}
```

改为：

```json
"StoreId": {
  "$ref": "#/$defs/StoreId"
}
```

3. `Envelope.required` 中的 `"StoreId"` 保留不动；`$defs.Guid` / `GuidOrEmpty` **不动**（`EventId`、`TableId`、`DishItemId`、`ToppingId` 等仍是 Guid/uuid）。

### 2.2 `inbound.schema.json` / `outbound.schema.json`

- `inbound.schema.json`：**无直接 `StoreId` 引用**（0 处）；17 个事件都经 `#/$defs/Base` → `common.schema.json#/$defs/Envelope`，随 `Envelope.StoreId` 自动生效。**不改**。
- `outbound.schema.json`：
  - 根 `Base` 经 `allOf: Envelope` 自动随 `common` 生效；
  - **唯一直接引用**：`$defs.Heartbeat.properties.Payload.properties.StoreId`（基线 L140）由
    `{ "$ref": "common.schema.json#/$defs/Guid" }` 改为 `{ "$ref": "common.schema.json#/$defs/StoreId" }`；
  - `$defs.ErrorEvent.Payload.EventId` 仍是 Guid，**不改**；其余出站 payload 无 StoreId 字段。
- 校验门禁（AGENTS 命令，改完必须跑）：
  `npx ajv-cli compile -s schema/inbound.schema.json -r schema/common.schema.json`
  `npx ajv-cli compile -s schema/outbound.schema.json -r schema/common.schema.json`
- 运行时校验器影响：`src/Kds.Api/Validation/JsonSchemaValidator.cs` 已支持 `type/minLength/maxLength/pattern`（L236–266），**不需要改代码**；`InboundSchemaValidator` 也只加载 `inbound.schema.json` + `common.schema.json`，新增 `$defs/StoreId` 自动生效。注意：`format` 为 `uuid` 的分支不再适用于 StoreId，改的是 `$ref` 目标，所以无需动校验器。

### 2.3 给 POS 端写进契约文档的权威条款（原文，可直接贴 `docs/POS-对接契约.md` §2）

> **StoreId 权威格式**：`^[1-9][0-9]{0,9}$` —— POS 门店编号的十进制字符串：1–10 位 ASCII 数字，首位 1–9；**无前导零、无空格、无正负号、无字母**；必须用 JSON **string** 传递（正确：`"StoreId": "123"`；错误：`"StoreId": 123`、`"StoreId": "0123"`、`"StoreId": "123A"`、`"StoreId": ""`、UUID 字符串）。`StoreId` 必须与 KDS 部署配置 `Kds:StoreId`（本店门店编号）完全一致；不一致 KDS 返回 `400 VALIDATION_FAILED`（Reason `StoreIdMismatch`）并拒收整条事件。
> 合法示例：`"1"`、`"123"`、`"9999999999"`；非法示例：`""`、`"0"`、`"0123"`、`" 123 "`、`"123A"`、`"22b16167-2770-5997-bbb4-c2598a99cf26"`、`123`（数字类型）。

### 2.4 契约文档同步清单

| 文件 | 位置（基线） | 改法 |
|---|---|---|
| `docs/POS-对接契约.md` | L27 示例 `"22b1...uuid..."`；L39 表格 `StoreId \| uuid \| ✅ \| 门店 Uid`；L126 Heartbeat 行；L179 示例 `"22b16167-0000-..."` | 示例改 `"123"`；L39 改 `string` + 权威格式（§2.3）；§2 增加权威格式块与不一致拒收说明；L126 不变（只列字段名）；L179 改 `"123"` |
| `docs/Prd/KDS-08-接口契约.md` | L28 示例 `"STORE-001"`；L40 表行；L146 Heartbeat | 示例改 `"123"`；L40 说明补权威格式并指向 schema `$defs/StoreId`；L146 补一句「StoreId 同信封格式」 |
| `docs/Prd/schema/README.md` | —（可选） | 在 §2 使用约定补一条 StoreId 格式注记（不改机制） |
| `docs/Prd/KDS-07-数据库与数据字典.md` | 25 行 `\| \`StoreId\` \| Guid \|`（L514/602/700/820/846/865/966/1036/1055/1093/1114/1196/1230/1246/1279/1307/1384/1403/1459/1482/1500/1517/1623/1673/1732）；L433–434；L1778（附录 9A.2 `StoreId` 云端权威） | 25 行类型 `Guid` → `nvarchar(32)`，说明改「门店编号（POS 门店号；Pattern `^[1-9][0-9]{0,9}$`），关联 `StoreConfig.StoreId`」（L514 改为「门店编号（POS 门店号），**业务唯一键**；其余表作逻辑外键」）；L1778 原因改为「门店在 POS 侧的唯一编号；部署配置 `Kds:StoreId` 写入，V2 上云再定映射」 |
| `docs/Prd/KDS-06-系统架构.md` | L388 `KdsEventEnvelope.StoreId` 已是 `string` | **不改**（本就正确），可在附近加注释「POS 门店编号」 |
| `docs/Prd/KDS-10-终端与NFR.md` | L1438 向导第 2 步「门店编码 [S001] ← 写入 StoreId 派生」 | **口径冲突必须改**：改为「门店编号（POS 门店号）→ 写 `Kds:StoreId` / `StoreConfig.StoreId`；门店编码 `StoreCode` 独立，仅用于终端编码前缀/库名建议/展示」（见 §6 U3） |
| `docs/Prd/KDS-11-总部汇总与上云.md` | L181 `"StoreId": "guid"`；L8 幂等键 | L181 示例改 `"123"`；L8/L128 口径不变（`StoreId` 仍是上报键，类型随之为数字串） |
| `docs/Prd/KDS-DDL-SQLite.sql` | 25 处 `StoreId TEXT NOT NULL`（L20/124/204/234/253/275/297/314/326/342/367/409/603/642/663/682/701/732/761/783/819/835/861/904/938） | 类型**不变**（TEXT），注释由「门店业务 UID」改为「门店编号（POS 门店号，纯数字字符串）」；**53 行 StoreId 引用 = 25 列 + 28 索引，索引名/定义全部不动** |
| `docs/Prd/KDS-DDL-SqlServer.sql` | 25 处 `StoreId uniqueidentifier NOT NULL`（L16/105/176/203/222/244/265/282/294/310/335/377/553/591/612/631/650/681/710/732/768/784/810/853/887） | 全部改 `StoreId nvarchar(32) NOT NULL`（同列注释改门店编号）；索引定义不变 |
| `docs/Prd/KDS-00-版本记录.md` | 版本表 | PM 追加一行（建议 v7.14）记录本次契约口径变更 |
| `AGENTS.md` | 关键口径表 | PM 可选补一行「StoreId = POS 门店编号 string（`^[1-9][0-9]{0,9}$`），StoreId ≠ StoreCode」 |

---

## 3. 数据模型与代码改动清单（精确到文件/字段）

> 行号以基线 `5835641` 为准，**以符号名为主**（后续提交会使行号漂移）。仓内共 **29 张表 / 29 个实体**；下表 25 张有 `StoreId`。

### 3.1 25 张有 `StoreId` 的表 / 实体 / Configuration

统一改法：
- 实体（`src/Kds.Infrastructure/Persistence/Entities/<表名>.cs`）：`public Guid StoreId { get; set; }` → `public string StoreId { get; set; } = null!;`（非空必需列，与同文件其它 required string 风格一致；`StoreConfig`/`OutboxMessage` 等保持各自文件风格）。
- Configuration（`src/Kds.Infrastructure/Persistence/Configurations/<表名>Configuration.cs`，均在 L18–19 附近有 `builder.Property(x => x.StoreId);`）：改为 `builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);`（`DbMaxLength = 32`，见 §3.4）。该文件里所有 `HasIndex(... StoreId ...)` 定义**一字不改**。

| # | 表 / 实体 / Configuration（三者同名） | StoreId 参与的索引（DDL/配置名，全部不变） |
|:--:|---|---|
| 1 | `ArchiveVolume` | `UX_ArchiveVolume_Month (StoreId, VolumeMonth)` |
| 2 | `CallLog` | `IX_CallLog_Cooldown (StoreId, TableId, CreatedAt)`；`IX_CallLog_Biz (StoreId, BusinessDate)` |
| 3 | `DailyDimStat` | `UX_DailyDimStat (StoreId, StatDate, Dimension, DimKey)` |
| 4 | `DailyStoreStat` | `UX_DailyStoreStat_Date (StoreId, StatDate)` |
| 5 | `DiningTable` | `UX_DiningTable_Code (StoreId, TableCode)`；`UX_DiningTable_External (StoreId, ExternalTableId) WHERE ExternalTableId IS NOT NULL`；`IX_DiningTable_Sort (StoreId, SortOrder)` |
| 6 | `DishItem` | `UX_DishItem_Code (StoreId, ItemCode)`；`IX_DishItem_Type (StoreId, DishTypeId)` |
| 7 | `DishType` | `UX_DishType_Code (StoreId, TypeCode)` |
| 8 | `EventLog` | 无 StoreId 索引（`UX_EventLog_EventId (EventId)` 不变） |
| 9 | `LoginLog` | `IX_LoginLog_User_Time (StoreId, UserName, OccurredAt)`；`IX_LoginLog_Fail (StoreId, Success, OccurredAt)` |
| 10 | `OperationLog` | 无 StoreId 索引 |
| 11 | `OrderHeader` | `UX_OrderHeader_Store_PosNo (StoreId, PosOrderNo)` **幂等/唯一键，定义不变** |
| 12 | `OutboxMessage` | 无 StoreId 索引（`UX_Outbox_IdempotencyKey`、`IX_Outbox_Status`、`IX_Outbox_DeadLetter` 不变） |
| 13 | `PrinterConfig` | `IX_PrinterConfig_Station (StoreId, OwnerStationId)` |
| 14 | `PrintJob` | 无 StoreId 索引 |
| 15 | `PrintRule` | 无 StoreId 索引 |
| 16 | `PrintTemplate` | `IX_PrintTemplate_Kind (StoreId, TemplateKind, Lang)` |
| 17 | `ScreenLangPack` | `UX_ScreenLangPack (StoreId, TerminalId, Lang)` |
| 18 | `SoldOutLog` | `IX_SoldOutLog_Item_Active (StoreId, DishItemId, Status)`；`IX_SoldOutLog_Biz (StoreId, BusinessDate)` |
| 19 | `Station` | `UX_Station_Code (StoreId, StationCode)` |
| 20 | `StoreConfig` | `UX_StoreConfig_Store (StoreId)` |
| 21 | `TerminalConfig` | `UX_TerminalConfig_Code (StoreId, TerminalCode)` |
| 22 | `UserAccount` | `UX_UserAccount_Name (StoreId, UserName)`；`IX_UserAccount_Type (StoreId, AccountType, IsEnabled)`；`IX_UserAccount_Role (StoreId, Role)`；`UX_UserAccount_External (StoreId, ExternalId) WHERE ExternalId IS NOT NULL` |
| 23 | `UserSession` | 无 StoreId 索引（`FK_UserSession_User` 走 `UserId`，不受影响） |
| 24 | `VoiceTemplate` | `UX_VoiceTemplate (StoreId, TemplateKind, Lang)` |
| 25 | `Workflow` | `UX_Workflow_Scope (StoreId, Scope, ScopeId)` |

> 校验：25 列 + 28 个索引引用 = DDL / `InitialCreate.cs` / `KdsDbContextModelSnapshot.cs` 中各自的 53 行 `StoreId`（已核对一致）。

### 3.2 4 张**没有** `StoreId` 的表（确认不改）

`OrderDetail`、`OrderDetailStageLog`、`OrderTableRel`、`TerminalPane` —— 实体/配置/表结构均无 `StoreId` 列；归属通过 `OrderId`/`DetailId` 传递。**不需要改，也不新增列**。

### 3.3 EF / 迁移快照 / 启动报告

| 文件 | 改动 |
|---|---|
| `src/Kds.Infrastructure/Persistence/KdsDbContext.cs` | **无逻辑改动**（29 个 `DbSet` 不变，表/索引计数仍 29/72）；可更新类注释不涉及总数变化 |
| `src/Kds.Infrastructure/Persistence/Migrations/Sqlite/20261213123357_InitialCreate.cs` / `.Designer.cs` | **不改**（历史迁移不可编辑） |
| 新增 `src/Kds.Infrastructure/Persistence/Migrations/Sqlite/<timestamp>_StoreIdToString.cs` / `.Designer.cs` | 由 `dotnet ef` 生成，见 §4.3；提交 `.Designer.cs` |
| `src/Kds.Infrastructure/Persistence/Migrations/Sqlite/KdsDbContextModelSnapshot.cs` | **由 EF 自动更新**：25 处 `b.Property<Guid>("StoreId").HasColumnType("TEXT")` → `b.Property<string>("StoreId").IsRequired().HasMaxLength(32).HasColumnType("TEXT")`；索引 28 处引用不变。不得手改 |
| `src/Kds.Infrastructure/Persistence/KdsDatabaseInitializer.cs` | 构造函数增加 `string? storeId = null`（默认 `SeedIdentifiers.StoreId`，兼容现有 15 处 `new KdsDatabaseInitializer(context)` 测试调用）；`InitializeAsync` 顺序改为 **`MigrateAsync` → `StoreIdentityReconciler.ReconcileAsync(db, _storeId, ct)` → `SeedData.SeedAsync(db, _storeId, ct)`**；报告建议追加 `StoreId` / `StoreIdReboundFrom` / `StoreIdReboundRows`（若加，`Program.cs` 日志同步打印） |
| `src/Kds.Api/KdsApiHost.cs` | `InitializeAsync` 先把 `KdsApiOptions` 取出来，`new KdsDatabaseInitializer(db, options.StoreId)`（现 L188 传单参） |
| `src/Kds.Api/Program.cs` | 无必改；若报告加字段，日志模板补打印（可选） |

### 3.4 规则常量 + 种子 + Reconciler（Infrastructure）

| 文件 | 改动 |
|---|---|
| 新增 `src/Kds.Infrastructure/Seed/StoreIdRules.cs`（位置/命名空间 coder 可定，全仓只此一处定义） | `public const string Pattern = "^[1-9][0-9]{0,9}$";` / `public const int ContractMaxLength = 10;` / `public const int DbMaxLength = 32;` / `public static bool IsValid(string? value)`（`Regex.IsMatch` + 长度，`CultureInvariant`）。schema 的 `pattern`/`maxLength` 必须与常量一致（加契约测试比对，见 §3.9） |
| `src/Kds.Infrastructure/Seed/SeedIdentifiers.cs` | L32 `public static Guid StoreId => Create("store:" + StoreCode);` → `public const string StoreId = "123";`（D9）；建议新增 `public const string LegacyStoreId = "22b16167-2770-5997-bbb4-c2598a99cf26";`（旧种子 Guid 小写 `D` 格式，供迁移测试/文档校验用）；`StoreCode`/`StoreName`/`Create(...)` 等其它成员不动。更新 `<summary>`（不再是 Guid） |
| `src/Kds.Infrastructure/Seed/SeedData.cs` | ① `EnsureStoreConfigAsync` L82 返回类型 `(Guid StoreId, bool Inserted)` → `(string StoreId, bool Inserted)`；L93 `var storeId = SeedIdentifiers.StoreId;` 改为使用传入参数（不再取静态默认）。② `SeedAsync` 增加重载 `SeedAsync(KdsDbContext db, string storeId, CancellationToken ct = default)`；现有 `SeedAsync(KdsDbContext db, CancellationToken ct = default)` 保留并委托 `SeedIdentifiers.StoreId`（测试 L259 直接调 `SeedData.SeedAsync(context)` 不破）。③ 10 个私有方法签名 `Guid storeId` → `string storeId`：`EnsureStoreConfigAsync`(82)、`SeedDishTypesAsync`(141)、`SeedDishItemsAsync`(187)、`SeedStationsAsync`(247)、`SeedDiningTablesAsync`(296)、`SeedWorkflowsAsync`(354)、`SeedTerminalConfigsAsync`(398)、`SeedVoiceTemplatesAsync`(474)、`SeedPrintTemplatesAsync`(521)、`SeedUserAccountsAsync`(584)；方法体内 `x.StoreId == storeId` 等比较不变；`GuidList(...)` 等与 `Uid` 相关的代码不动 |
| 新增 `src/Kds.Infrastructure/Persistence/StoreIdentityReconciler.cs` | 启动期值迁移，契约见 §4.4（算法/守卫/返回结果），只做这一个职责 |

### 3.5 Api 配置 / 服务

| 文件 | 改动（符号为主，括号基准行） |
|---|---|
| `src/Kds.Api/Configuration/KdsApiOptions.cs` | 新增 `public const string DefaultStoreId = "123";`；新增 `public string StoreId { get; init; } = DefaultStoreId;`；`FromConfiguration` 读 `configuration["Kds:StoreId"]`：空白/缺省 → `DefaultStoreId`；非空 → `Trim()` 后校验，非法直接 `throw new InvalidOperationException(...)`（启动即失败，不静默）。env 覆盖 `KDS_Kds__StoreId` 自动可用 |
| `src/Kds.Api/appsettings.json` | `Kds` 节增加 `"StoreId": "123"` |
| `src/Kds.Api/Snapshot/SnapshotModels.cs` | L26 `Guid StoreId` → `string StoreId`；L42 `StoreState.Empty` 第 1 个参数 `Guid.Empty` → `string.Empty` |
| `src/Kds.Api/Snapshot/SnapshotLoader.cs` | 无类型改动（L258 `config.StoreId` 已是 string）；随编译通过 |
| `src/Kds.Api/Services/PosEventService.cs` | 见下方 E1–E6 |
| `src/Kds.Api/Services/AdminCommandService.cs` | `ResolveStoreIdAsync`(L989) `Task<Guid>` → `Task<string>`，L992 `storeId != Guid.Empty` → `!string.IsNullOrEmpty(storeId)`，DB 回退 `FirstOrDefaultAsync` 返回 `string`（缺省 `string.Empty`）；5 个显式参数 `Guid storeId` → `string storeId`：`ApplyDishStationBindingsAsync`(633)、`ParseTableAsync`(677)、`ParseDishAsync`(744)、`ParseTerminalAsync`(1008)、`ParseStationAsync`(1132)；其余 `.Where(x => x.StoreId == storeId)` / `StoreId = storeId` 不变 |
| `src/Kds.Api/Services/AdminOutboxService.cs` | `ResolveStoreIdAsync`(L689) `Task<Guid>` → `Task<string>`；L692 `storeId != Guid.Empty` → `!string.IsNullOrEmpty(storeId)`；其余随类型编译通过（无显式 `Guid storeId` 参数） |
| `src/Kds.Api/Services/HeartbeatHostedService.cs` | L55/L64 `storeId == Guid.Empty` → `string.IsNullOrEmpty(storeId)`（`storeId` 随 `snapshot.Store.StoreId` 变为 string）；`PosReceipts.Heartbeat` 参数随之；日志不变 |
| `src/Kds.Api/Services/LineCommandService.cs` | **无显式代码改动**：3 处 `PosReceipts.*(snapshot.Store.StoreId, ...)`（L370/483/705）与 2 处 `OperationLog.StoreId = snapshot.Store.StoreId`（L392/497）随类型自动编译通过；确认无 `Guid storeId` 局部变量 |
| `src/Kds.Api/Seeding/DemoOrderSeeder.cs` | **无显式代码改动**：L98 `StoreId = store.StoreId` 随类型编译通过 |
| `src/Kds.Api/Contracts/*.cs`（`AdminContracts`/`ApiContracts`/`PollContracts`/`PosContracts`/`TerminalContracts`） | **无改动**：已核对无任何 DTO 字段携带 `StoreId`（`PosEventResponse` 也不含 StoreId） |
| `src/Kds.Api/Endpoints/*.cs` / `Realtime/*.cs` | **无改动**（0 处 `StoreId`） |
| `src/Kds.Api/Outbox/HttpOutboxTransport.cs` | **无改动**（不引用 StoreId；关于出站信封根级缺 `StoreId` 的既有问题见 §6 U4） |

**PosEventService.cs 明细**（17 个处理器 + 6 个辅助点）：

- **E1｜17 处信封读取** `var storeId = root.GetProperty("StoreId").GetGuid();` → `var storeId = root.GetProperty("StoreId").GetString()!;`，行号（基线）：L250（`ProcessCreateAsync`）、L607（`ProcessUpdateAsync`）、L960（`ProcessRemoveAsync`）、L1152（`ProcessRenameAsync`）、L1303（`ProcessCancelAsync`）、L1507（`ProcessRemindAsync`）、L1672（`ProcessRushAsync`）、L1832（`ProcessHoldAsync`）、L1998（`ProcessReleaseAsync`）、L2158（`ProcessItemNotifyAsync`）、L2419（`ProcessSplitAsync`）、L2844（`ProcessMenuSyncAsync`）、L3083（`ProcessDiningTableSyncAsync`）、L3293（`ProcessStationSyncAsync`）、L3432（`ProcessStaffSyncAsync`）、L3665（`ProcessVoidAsync`）、L3879（`ProcessSoldOutAsync`）。其余 `GetGuid()`（`EventId`、`TableId`、`ToTableId`、`DishItemId`、`SourceTableId`、`DishTypeId`）**保持 Guid 不动**。
- **E2｜辅助方法签名**：`FinalizeSyncAsync` L4350 `Guid storeId` → `string storeId`；`NextSplitPosOrderNoAsync` L4489 `Guid storeId` → `string storeId`；`NewEventLog` L4749 `Guid storeId` → `string storeId`。方法体内 `== storeId` / `StoreId = storeId` 不需要改。
- **E3｜中心校验（新增，D10）**：在 `HandleCoreAsync` 的 `if (violations.Count > 0) return ...;`（L201–203）之后、`return eventType switch { ... }`（L205）之前插入：
  ```csharp
  var inboundStoreId = root.GetProperty("StoreId").GetString()!;
  var configuredStoreId = snapshot.Store.StoreId;
  if (string.IsNullOrEmpty(configuredStoreId))
  {
      configuredStoreId = await db.StoreConfigs.AsNoTracking()
          .OrderBy(config => config.Uid).Select(config => config.StoreId)
          .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
  }
  if (string.IsNullOrEmpty(configuredStoreId))
  {
      return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.InternalError, "StoreConfigMissing"));
  }
  if (!string.Equals(inboundStoreId, configuredStoreId, StringComparison.Ordinal))
  {
      return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.ValidationFailed, "StoreIdMismatch"));
  }
  ```
  （HTTP 400 `VALIDATION_FAILED`，Reason `StoreIdMismatch`；不写 EventLog/业务行。）
- **E4｜`TryEnqueueErrorReceiptAsync`（L4596–4686）**：删掉 `Guid? envelopeStoreId` 与 `TryReadEnvelopeGuid(document.RootElement, "StoreId")`（L4610/4617）；`storeId` 一律取 `snapshot.Store.StoreId`，空则查 `db.StoreConfigs`（现有 L4631–4636 兜底保留），仍空则跳过回执并告警；`if (storeId == Guid.Empty)`（L4629/4638）→ `string.IsNullOrEmpty(storeId)`。`TryReadEnvelopeGuid`（L4680）**保留**，只服务 `EventId`（Guid）读取，更新注释。
- **E5｜`Header.StoreId` 传递**：L2569 `NextSplitPosOrderNoAsync(header.StoreId, ...)`、L2575 `StoreId = header.StoreId` —— `header.StoreId` 已随实体变 string，无额外修改。
- **E6｜其余 `storeId` 使用点**（按 `== storeId` 查询 / `StoreId = storeId` 落库：L416/495/510/841/856/1080/1238/1438/1601/1762/1930/2090/2340/2759/2862/2866/2870/2915/2948/3015/3101/3146/3311/3331/3457/3511/3599/3805/3918/3923/4054/4099/4188/4370/4500）：全部不需要改，类型随局部变量/实体变为 string；`StoreId + PosOrderNo` 唯一索引语义不变（D8）。

### 3.6 Outbox / 回执

| 文件 | 改动 |
|---|---|
| `src/Kds.Infrastructure/Persistence/Entities/OutboxMessage.cs` | L10 `public Guid StoreId` → `public string StoreId { get; set; } = null!;` |
| `src/Kds.Infrastructure/Persistence/Configurations/OutboxMessageConfiguration.cs` | L18 `builder.Property(x => x.StoreId)` → `.IsRequired().HasMaxLength(StoreIdRules.DbMaxLength)`；三个索引不变 |
| `src/Kds.Api/Outbox/PosReceipts.cs` | 10 个方法的 `Guid storeId` 参数 → `string storeId`：`ItemComplete`(152)、`ItemUndo`(208)、`OrderDone`(255)、`ItemCancelled`(316)、`ItemVoid`(399)、`ItemUnableToCook`(474)、`ItemSoldOutRequest`(568)、`Heartbeat`(751)、`Error`(834)、`Create<T>`(891)。`Heartbeat` 的 `["StoreId"] = storeId` 现在必然序列化成 JSON 字符串（`"123"`）；`OutboxMessage.StoreId = storeId`（L898）随类型；各 `<param name="storeId">门店 Uid</param>` 注释改「门店编号」；**幂等键/EventType/payload 其它字段全部不动** |
| 回执 payload 里的 StoreId | **只有 `Heartbeat.Payload.StoreId` 一个**（`outbound.schema.json` L140 改 `$ref`，见 §2.2）。其余 8 个出站 payload（`ItemComplete`/`ItemCancelled`/`OrderDone`/`ItemVoid`/`ItemUndo`/`ItemUnableToCook`/`ItemSoldOutRequest`/`Error`）**不含 StoreId 字段**；它们的 `OutboxMessage.StoreId` 列随实体改为 string 即可 |

### 3.7 Core / Workflow

- `src/Kds.Core/**` 与 `src/Kds.Workflow/**`：grep `StoreId` **0 处** → **不改**（符合约束「不改 Core/Workflow 业务逻辑」）。
- `src/Kds.Core` 不新增 StoreId 类型/规则（规则常量放 Infrastructure，见 §3.4）。

### 3.8 测试影响清单

**必须改的既有测试（12 个文件，均在 `tests/Kds.Api.Tests/`）：**

| 文件 | 改动点 |
|---|---|
| `PosOrderCreateTests.cs` | `SeedRefs` L388 `Guid StoreId` → `string StoreId`；L329 `["StoreId"] = refs.StoreId.ToString("D")` → `refs.StoreId`；L45 断言随类型编译通过；新增/调整断言 `EventLog.StoreId == refs.StoreId`（建议） |
| `PosOrderUpdateTests.cs` | `SeedRefs` L470 `Guid StoreId` → `string`；L332/394 `refs.StoreId.ToString("D")` → `refs.StoreId` |
| `PosOrderCancelRemoveRenameTests.cs` | `SeedRefs` L638 `Guid StoreId` → `string`；L482/565/582/614 `refs.StoreId.ToString("D")` → `refs.StoreId` |
| `PosOrderStatusMarkTests.cs` | `SeedRefs` L925 `Guid StoreId` → `string`；L710/773 同上 |
| `PosOrderSplitTests.cs` | `SeedRefs` L737 `Guid StoreId` → `string`；L588/704 同上；L245/259/382/442/547 查询/断言随类型通过 |
| `PosItemVoidSoldOutTests.cs` | `SeedRefs` L896 `Guid StoreId` → `string`；L771/813/831 `refs.StoreId.ToString("D")` → `refs.StoreId`；L699 `StoreId = storeId` 随类型 |
| `PosMasterDataSyncTests.cs` | L650 `LoadStoreIdAsync` 返回 `Task<Guid>` → `Task<string>`；L644 `storeId.ToString("D")` → `storeId` |
| `OrderDoneReceiptTests.cs` | L181 `storeId = store.StoreId` 随类型 string；L205 `storeId.ToString("D")` → `storeId` |
| `AdminOutboxEndpointsTests.cs` | L384 `storeId` 变 string；L392 `root.GetProperty("StoreId").GetGuid()` → `.GetString()` 并断言 `== storeId`；L415 模板 `{{storeId:D}}` → `{{storeId}}` |
| `HeartbeatErrorReceiptTests.cs` | L23 `Guid StoreId` → `const string StoreId = "123"`（合法 POS 号）；L42/122 `message.StoreId` 断言自动通过；L55/78 `root.GetProperty("StoreId").GetGuid()` → `.GetString()` 断言 `StoreId`；L238 信封根 `["StoreId"] = StoreId`（原 `ToString("D")`）；`PosReceipts.*` 调用参数类型随改 |
| `ItemCancelledReceiptTests.cs` | 同上：L23 `Guid` → `const string "123"`；L330 信封根 `["StoreId"] = StoreId`；L47 `message.StoreId` 断言随类型 |
| `VoidSoldOutReceiptTests.cs` | 同上：L26 `Guid` → `const string "123"`；L542 信封根 `["StoreId"] = StoreId`；L189/289 `message.StoreId` 断言随类型 |

> `KdsApiTestHost.cs`：可加可选参数 `StartAsync(string? storeId = null)`（写进 `KdsApiOptions.StoreId`），供“StoreId 不匹配/自定义门店号”用例；默认不传走 `"123"`。既有的 11 个测试文件里 `refs.StoreId` 均从库读 `StoreConfig.StoreId`，值自动是 `"123"`，无需硬编码。

**必须新增的测试（建议落点，名称可 coder 微调）：**

| 落点 | 用例 |
|---|---|
| `tests/Kds.Infrastructure.Tests/StoreIdReconcileTests.cs`（新） | ① 模拟旧库：`InitializeAsync` 新建库（StoreId=`"123"`）→ 手写 SQL 把 25 张表的 `StoreId` 全改回 `SeedIdentifiers.LegacyStoreId`（并确认 StoreConfig 也是旧值）→ 再跑 `new KdsDatabaseInitializer(db, "456").InitializeAsync()`：断言 25 表全部行 `StoreId == "456"`、各表行数不变、`StoreIdReboundRows` 合计 == 25 表总行数、第二次再跑无改写（幂等）② 混合值/冲突（某表仍是旧值而 StoreConfig 已是 `"456"`，或目标 `"456"` 已被某行占用）→ 抛异常且事务回滚（复查原值仍在）③ 配置 StoreId 非法（`"12A"`）→ `KdsApiOptions.FromConfiguration` / Reconciler 拒绝 |
| `tests/Kds.Infrastructure.Tests/StoreIdContractTests.cs`（新，或并入 `SchemaContractTests`） | 读 `docs/Prd/schema/common.schema.json` 的 `$defs.StoreId.pattern` / `maxLength`，断言与 `StoreIdRules.Pattern` / `ContractMaxLength` 相等；`SchemaContractTests` 既有 4 条（29 表 / 72 索引 / 无待迁移 / 无模型漂移）保持全绿 |
| `tests/Kds.Api.Tests/StoreIdStringContractTests.cs`（新，真宿主） | ① 合法 `"123"`：Order.Create 200 OK、`OrderHeader.StoreId == "123"`、`EventLog.StoreId == "123"`、`OperationLog.StoreId == "123"` ② `"123A"` / `""` / 缺 StoreId / null / JSON 数字 `123` / `"0123"` / `"0"` / 11 位 `"12345678901"` / `" 123 "` / 旧 UUID 串：各 400 `VALIDATION_FAILED`，且零业务写入（`OrderHeaders` 计数不变）③ 合法格式但不匹配 `"456"`（配置 `"123"`）：400 `VALIDATION_FAILED` + Reason 含 `StoreIdMismatch`，零 Order/EventLog/OperationLog 写入；Outbox 恰有 1 条 `Error`，其 `OutboxMessage.StoreId == "123"` 且 payload `ErrorCode == "VALIDATION_FAILED"` ④ 自定义宿主 `StartAsync(storeId: "456")`：`"456"` 受理、`"123"` 拒收 ⑤ Heartbeat 工厂产物 payload `StoreId` 是字符串 `"123"` 且过 `outbound.schema.json`（含根信封 StoreId 用 `"123"`） |
| `tests/Kds.Infrastructure.Tests/SeedDataTests.cs` | 补断言 `storeConfig.StoreId == SeedIdentifiers.StoreId`（现只断言 StoreCode/StoreName） |

### 3.9 文档/契约/DDL 同步由谁做

- 本卡只产出本设计文档。
- 实施卡（coder）：§3 代码 + §2.1/2.2 schema + §2.4 中 DDL/契约文档改动（若 PM 把文档同步并入代码卡，按表逐条改；若单开文档卡，则以本表为核对清单）。
- PRD 口径文档（00/07/08/10/11）由 PM 安排文档卡按 §2.4 落地（`AGENTS.md` 规定改 PRD 只在 00 号文件追加一行 + 改拆分文件，不回首改合并版）。

---

## 4. 迁移策略（SQLite 存量库无损；SQL Server 说明）

### 4.1 迁移边界与前置事实

- 现网/演示库由 `20261213123357_InitialCreate` + `SeedData` 生成；`StoreConfig` 单行表只有 1 行，`StoreId` 恒等于 `SeedIdentifiers.Create("store:SILE-CY-001")` 的确定性 Guid：
  **`22b16167-2770-5997-bbb4-c2598a99cf26`**（小写 `D` 格式，36 字符；EF Core SQLite 把 Guid 存成 TEXT 文本）。
- 全部 25 张表的 `StoreId` 都等于该值（单店）；**旧值只会在 `StoreId` 列**，`EventLog.Payload` / `OperationLog.BeforeState/AfterState` 等原始 JSON 里的历史 StoreId 文本**不改**（审计原文保留）。
- 无物理 FK 指向 `StoreConfig.StoreId`（`FK_*` 只涉及 `OrderId`/`DetailId`/`UserId`），改写 25 张表 `StoreId` 不会撞 FK。
- 既有待发 Outbox（`Status IN ('Pending','Failed')`）里若有旧 `Heartbeat` 行，其 `Payload` JSON 的 `StoreId` 仍是旧 Guid 文本，升级后按新契约投递会被 POS/schema 拒；**升级前须让 Outbox 排空或删除待发 Heartbeat**（见 §4.2 步骤 4）。

### 4.2 升级步骤（门店运维顺序，停服窗口内）

1. **停 Master 服务**（`KdsMaster`；确保无写事务）。
2. **备份数据库**（SQLite）：
   ```bash
   # 停服后先合并 WAL，再复制库文件（kds.db 与 data 目录按实际部署路径）
   sqlite3 data/kds.db "PRAGMA wal_checkpoint(TRUNCATE);"
   cp data/kds.db data/kds.db.bak-<yyyyMMddHHmm>
   ```
3. **确认/设置部署配置**：`appsettings.json` 的 `Kds:StoreId` 或环境变量 `KDS_Kds__StoreId` = 本店 POS 门店编号（如 `"123"`）；确认它是 `^[1-9][0-9]{0,9}$`。
4. **检查待发 Outbox**（有则处理）：
   ```sql
   SELECT EventType, COUNT(*) FROM OutboxMessage WHERE Status IN ('Pending','Failed') GROUP BY EventType;
   ```
   若存在 `Heartbeat` 待发行，等投递成功或删除该行（心跳是可再生监控事件）；其余事件 payload 不含 StoreId，可保留。
5. **部署新版 KDS**（含新迁移与 Reconciler），启动服务。
6. **看启动日志**：`Applying migration '..._StoreIdToString'` → `StoreId 归一：'22b16167-...' → '123'，改写 N 行（25 表）` → `seedRows=0（或首装 >0）`。若日志报 `StoreId 数据不一致` / `StoreId 配置冲突`，服务**不监听并中止**（按 §4.5 校验 SQL 排查，不要绕过）。
7. **执行 §4.5 校验 SQL**（或重启后跑 `SchemaContractTests` + `StoreIdReconcileTests`）。
8. **POS/适配器同步切换**：POS 端 `StoreId` 改为同一数字字符串 `"123"`，然后放开入站流量。⚠️ 新旧不兼容：旧 KDS 只收 UUID 串、新 KDS 只收数字串，**KDS 升级与 POS 配置切换必须在同一维护窗完成**（或由适配器按版本切换）；升级后旧 UUID 报文会被 400 拒收（见 §5 #11）。
9. 观察一个营业日 / Outbox 投递正常后删除备份文件（保留策略由运维定）。

### 4.3 EF 迁移 `StoreIdToString` 要点

- 生成命令（与 `KdsDbContextFactory` 注释一致）：
  ```bash
  dotnet ef migrations add StoreIdToString --project src/Kds.Infrastructure --output-dir Persistence/Migrations/Sqlite
  ```
- **期望生成物**：SQLite 下新旧列都是 `TEXT`（`Guid` 与 `string` 的 store type 同为 TEXT），EF 可能生成一个**空 `Up` 迁移**（仅更新 `KdsDbContextModelSnapshot.cs`）或仅带列定义变更的 `AlterColumn`（可能触发 SQLite `ef_temp_*` 重建表）。**两种都接受**：
  - 若 `Up` 为空：正常提交（迁移的作用是钉住 `ModelSnapshot`，让 `SchemaContractTests.Model_HasNoPendingChanges_AgainstMigrationSnapshot` 继续通过）；
  - 若生成 `AlterColumn`/表重建：保留 EF 产物（SQLite provider 重建表时原样拷贝 `StoreId` TEXT 值，不会丢数据），但**不要**在其中写死数据值转换 SQL（值转换归 Reconciler，见 D7）。
- **不得手改** `KdsDbContextModelSnapshot.cs`；一切由 `dotnet ef` 生成。生成后检查快照：25 处 `StoreId` 为 `Property<string>` + `IsRequired()` + `HasMaxLength(32)` + `HasColumnType("TEXT")`，28 处索引引用未变；表数 29、索引名 72 不变。
- `Down` 迁移：EF 自动反向（恢复 `Guid` 模型）；SQLite 列仍 TEXT 不需改值 → **但旧版代码要读 Guid**，所以数据值必须同时回滚（§4.6），单独 `database update` 回滚只恢复模型与旧版代码兼容的列类型，不恢复旧 Guid 值。
- **SQL Server**：仓内目前只有 `Persistence/Migrations/Sqlite`（无 SQL Server 迁移历史），本次只改 `KDS-DDL-SqlServer.sql` 的列类型为 `nvarchar(32)`。已有 SQL Server 存量库升级需在目标实例单独执行并实测：25 列 `uniqueidentifier` → `nvarchar(32)`，因涉及 28 个索引引用，推荐脚本模式（逐表）：加 `StoreIdNew nvarchar(32) NULL` → `UPDATE SET StoreIdNew = CONVERT(nvarchar(36), StoreId)` → 删除/重建涉及 StoreId 的索引 → 删旧列 → `sp_rename` 新列 → 重建索引；数据值再按 §4.4 规则改写成配置门店号。**该路径不能在开发环境验证前承诺**（未实测，见 §6 U5）。

### 4.4 `StoreIdentityReconciler` 值转换规则（核心）

**输入**：`KdsDbContext db`、`string configuredStoreId`（来自 `KdsApiOptions.StoreId`，先过 `StoreIdRules.IsValid`，非法直接抛）。**时机**：`MigrateAsync` 之后、`SeedData.SeedAsync` 之前（首次建库时不触发，StoreConfig 为空由种子写配置值）。

**25 张表的清单**：与 §3.1 表格逐行一致（`StoreConfig` 也在这 25 张里，最后/最先更新都行，同事务）。实现用一个 `private static readonly string[] Tables = { ... }` 常量清单（顺序与 §3.1 一致），表名用 SQL 白名单（不接受外部输入），`UPDATE "{Table}" SET "StoreId" = {0} WHERE "StoreId" = {1}` 通过 EF `ExecuteSqlInterpolatedAsync` / 参数化命令执行（**不拼字符串值**）；不要用 `ExecuteUpdateAsync` 逐表也可以，但必须单事务且逐表回报 affected rows。

**算法（`ReconcileAsync`，返回 `StoreIdReconcileResult(string StoreId, string? ReboundFrom, int ReboundRows)`）：**

1. 读 `StoreConfig` 首行（`OrderBy Uid`）：
   - **无行**（首装/空库）→ 返回 no-op（`ReboundFrom=null, ReboundRows=0`），等 `SeedData` 用 `configuredStoreId` 建行。
   - `current = config.StoreId`。若 `string.IsNullOrWhiteSpace(current)` → **抛异常**（`StoreConfig.StoreId 为空，拒绝启动`）。
2. `current == configuredStoreId`（`StringComparison.Ordinal`）：
   - 校验其余 24 张表无 `StoreId <> configuredStoreId` 的行（25 条 `SELECT COUNT(*) WHERE StoreId <> @configured` 或逐表 `SUM(CASE WHEN StoreId <> @configured THEN 1 ELSE 0 END)`）；有 → **抛异常**（`StoreId 数据不一致：表 X 有 N 行不是本店`）；全 0 → 返回 no-op（幂等）。
3. `current` 是**旧 Guid 文本**（`Guid.TryParseExact(current, "D", out _)` 为真，36 字符）→ 走**升级改写**：
   - 目标值冲突检查：任何一张表存在 `StoreId == configuredStoreId` 的行 → **抛异常**（`目标 StoreId 已存在，拒绝合并两个门店`），不写任何一行；
   - `await using var tx = await db.Database.BeginTransactionAsync(ct)`：
     - 对 25 张表依次 `UPDATE <t> SET StoreId = @new WHERE StoreId = @old`，累加 `rows += affected`（`StoreConfig` 行也经此更新；或单独用 EF 实体更新 `config.StoreId = configured`，二选一，建议统一 SQL 循环含 StoreConfig）；
     - **事务内后置校验**：对 25 张表 `SELECT COUNT(*) WHERE StoreId <> @new`（应全 0）且 `COUNT(*) WHERE StoreId = @old`（应全 0）；任一不为 0 → `Rollback` + 抛异常；
     - `Commit`；
   - 返回 `ReboundFrom = current`、`ReboundRows = rows`；`db.ChangeTracker.Clear()`（避免跟踪旧实体）。
4. `current` 已是合法 POS 格式（`StoreIdRules.IsValid(current)`）但 `!= configuredStoreId` → **抛异常，不自动改写**（`StoreConfig.StoreId='<current>' 与 Kds:StoreId='<configured>' 不一致；门店编号安装后不可自动变更，请核对配置或联系实施`）。理由：避免配置笔误把全库门店号整体改掉；如确需变更门店号，走手工维护脚本（改 25 张表 + StoreConfig）并先备份（不在本卡自动化范围）。
5. **任何异常**：事务回滚（SQLite 写事务支持回滚），异常上抛使 `InitializeAsync` 失败、服务不监听（宁可停服也不带混合 StoreId 启动）。

**值转换表（规则汇总）**：

| 源值（旧/当前） | 目标值 | 触发 | 处理 |
|---|---|---|---|
| 不存在（空库） | `configuredStoreId` | 首装 | SeedData 直接写配置值 |
| 旧种子 Guid `22b16167-2770-5997-bbb4-c2598a99cf26`（大小写不敏感识别，36 字符 `D`） | `configuredStoreId`（如 `"123"`，或部署配置的 `"456"`） | 升级 | Reconciler 单事务 25 表改写 + 后置校验 |
| 任意其它 36 字符 GUID 文本（若曾自造 Guid） | `configuredStoreId` | 升级 | 同上看作 legacy（`Guid.TryParseExact` 识别）；若多表值不一致 → 目标冲突/混合校验会拦截 |
| 合法 POS 数字串且 `== configured` | 不变 | 每次启动 | 校验无杂值，no-op |
| 合法 POS 数字串且 `!= configured` | 不改写 | 每次启动 | 抛异常（fail fast） |
| 混合值（部分表旧 Guid、部分表别的值） | 不改写 | 启动 | 抛异常，人工按 §4.5 校验 SQL 排查 |

> `SeedData.SeedAsync(db, configuredStoreId)` 在 Reconciler 之后执行：升级时 `EnsureStoreConfigAsync` 命中现有行返回 `configuredStoreId`，其余 seed 方法按 `StoreId == configuredStoreId && 业务键` 命中已有行 → **不重复插种子**；首装时正常写入 57 行种子。`SeedResult.InsertedRows` 升级后应为 0（若为 57 说明 Reconciler 把行改丢了 → 立即失败排查）。

### 4.5 校验 SQL（升级后逐表核对，SQLite）

> 把 `'123'` 换成实际 `Kds:StoreId`。期望：`rows_total` 与升级前行数一致（升级前先跑同查询存基线），`rows_non_target = 0`；`StoreConfig` 恰 1 行且值为目标值。

```sql
-- ① StoreConfig 单行检查
SELECT COUNT(*) AS store_rows, MIN(StoreId) AS store_id, MAX(StoreId) AS max_store_id
FROM StoreConfig;                       -- 期望: 1 | 123 | 123

-- ② 25 张表逐表：总行数 + 非目标值行数（rows_non_target 必须全为 0）
SELECT 'StoreConfig'      AS tbl, COUNT(*) AS rows_total, SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) AS rows_non_target FROM StoreConfig
UNION ALL SELECT 'TerminalConfig', COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM TerminalConfig
UNION ALL SELECT 'DishItem',       COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM DishItem
UNION ALL SELECT 'DishType',       COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM DishType
UNION ALL SELECT 'DiningTable',    COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM DiningTable
UNION ALL SELECT 'Station',        COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM Station
UNION ALL SELECT 'Workflow',       COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM Workflow
UNION ALL SELECT 'ScreenLangPack', COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM ScreenLangPack
UNION ALL SELECT 'VoiceTemplate',  COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM VoiceTemplate
UNION ALL SELECT 'PrinterConfig',  COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM PrinterConfig
UNION ALL SELECT 'PrintTemplate',  COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM PrintTemplate
UNION ALL SELECT 'PrintJob',       COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM PrintJob
UNION ALL SELECT 'PrintRule',      COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM PrintRule
UNION ALL SELECT 'OrderHeader',    COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM OrderHeader
UNION ALL SELECT 'EventLog',       COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM EventLog
UNION ALL SELECT 'OperationLog',   COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM OperationLog
UNION ALL SELECT 'OutboxMessage',  COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM OutboxMessage
UNION ALL SELECT 'SoldOutLog',     COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM SoldOutLog
UNION ALL SELECT 'CallLog',        COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM CallLog
UNION ALL SELECT 'UserAccount',    COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM UserAccount
UNION ALL SELECT 'LoginLog',       COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM LoginLog
UNION ALL SELECT 'UserSession',    COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM UserSession
UNION ALL SELECT 'DailyStoreStat', COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM DailyStoreStat
UNION ALL SELECT 'DailyDimStat',   COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM DailyDimStat
UNION ALL SELECT 'ArchiveVolume',  COUNT(*), SUM(CASE WHEN StoreId <> '123' THEN 1 ELSE 0 END) FROM ArchiveVolume;

-- ③ 旧 Guid 残留（应 0；与 ② 等价，便于直接看旧值）
SELECT 'StoreConfig' AS tbl, COUNT(*) AS legacy_rows FROM StoreConfig
WHERE LOWER(StoreId) = '22b16167-2770-5997-bbb4-c2598a99cf26';   -- 其余 24 表同理用循环或 UNION

-- ④ 待发 Heartbeat 旧 payload 残留（升级前处理，升级后应为 0 条待发）
SELECT COUNT(*) FROM OutboxMessage
WHERE Status IN ('Pending','Failed') AND EventType = 'Heartbeat'
  AND Payload LIKE '%22b16167-2770-5997-bbb4-c2598a99cf26%';
```

> `rows_non_target` 里 NULL 只会在空表出现（`COUNT(*)` 为 0 时 SUM 为 NULL）；验收按 `COALESCE(SUM(...),0)` 判读即可，或直接看“非 0 即异常”。

### 4.6 回滚方案

**首选：备份文件还原（SQLite）**：停服务 → 用 §4.2 步骤 2 的 `kds.db.bak-*` 覆盖 `kds.db`（并删除残留 `kds.db-wal` / `kds.db-shm`）→ 回退部署包到旧版 → 启动。要求升级前必须做备份（写进上线 checklist）。

**次选：SQL 反向改写 + 旧版部署包**（仅升级前是旧种子态的库；改回 36 字符 GUID 文本，SQLite 列仍 TEXT，旧版 EF `Guid` 读取可正常解析）：

```sql
BEGIN;
UPDATE "StoreConfig"    SET "StoreId" = '22b16167-2770-5997-bbb4-c2598a99cf26' WHERE "StoreId" = '123';
UPDATE "TerminalConfig" SET "StoreId" = '22b16167-2770-5997-bbb4-c2598a99cf26' WHERE "StoreId" = '123';
-- …… 其余 23 张表按 §3.1 清单逐条照写（值里的 '123' 换成本次部署配置值）……
COMMIT;
```

- 旧版 EF 模型会把该列当 `Guid` 读，值必须是标准 `D` 格式（上面即旧种子值）。若升级时配置的不是 `"123"`，回滚 SQL 的 `WHERE StoreId = '<configured>'` 替换即可。
- EF `Down` 迁移（`dotnet ef database update 20261213123357_InitialCreate`）只恢复模型快照/列类型（SQLite 无实质变化），**不会**还原数据值；必须配合上面的反向 SQL 或备份还原。
- 若已升级后重新接入了新事件（新行 StoreId 是数字串），整体回滚到 Guid 版会丢失“新行→旧 Guid”的映射；**不要在产生新业务数据后再回滚**，用“停机回滚”窗口内完成或按备份恢复。

### 4.7 迁移验收测试（必须绿的）

1. `SchemaContractTests` 4 条：`Migrate_CreatesExactly29Tables_MatchingDdl` / `CreatesExactly72Indexes_MatchingDdl` / `LeavesNoPendingMigrations` / `Model_HasNoPendingChanges_AgainstMigrationSnapshot`。
2. `StoreIdReconcileTests`（§3.8 新增）：旧 Guid 全库改写、行数守恒、幂等、混合值/冲突 fail fast、非法配置拒绝。
3. `StoreIdStringContractTests`（§3.8 新增）：格式/类型/不匹配/Error 回执/Heartbeat 出站 schema。
4. 既有 1158 条测试全绿（更新 §3.8 的 12 个文件后无回归）。
5. 手工验收：`dotnet build Kds.sln -c Release` 0 警告 0 错误；`dotnet test Kds.sln -c Release` 附原始输出；`npx ajv-cli compile` 两个 schema 通过；升级演练：用旧版生成的临时 `kds.db`（含种子 + 演示订单）跑新版 `KdsDatabaseInitializer` → 跑 §4.5 SQL 全 0 非目标行、行数不变；再模拟 POS 发 `"123"` 订单 200、发 `"456"` 400、发 `"123A"` 400。

---

## 5. 边界用例表（★ = 最容易实现跑偏）

> 约定：`StoreConfig.StoreId = "123"`（默认部署配置）；`Kds:StoreId` 非法时启动即失败；入站校验顺序 = JSON 解析 → schema（类型/required/pattern/length）→ 中心 StoreId 比对 → 处理器/幂等/落库。

| # | 输入 / 场景 | 期望结果 | 落点 | 易错 |
|:--:|---|---|---|:--:|
| 1 | 信封 `"StoreId": "123"`，与配置一致，合法 Order.Create | 200 OK；`OrderHeader`/`EventLog`/`OperationLog` 的 `StoreId` 均 `"123"` | schema + HandleCore + ProcessCreate | |
| 2 | `"StoreId": 123`（JSON 数字，非 string） | 400 `VALIDATION_FAILED`（类型应为 string）；零业务写入；Error 回执 `OutboxMessage.StoreId="123"` | schema `type:string` | ★ POS 很可能直接把整数塞进来 |
| 3 | `"StoreId": "123A"`（非数字） | 400 `VALIDATION_FAILED`（pattern）；零写入 | schema pattern | ★ 不能退化成 `int.TryParse` 宽松解析 |
| 4 | `"StoreId": ""` / `null` / 字段缺失 | 三者都 400 `VALIDATION_FAILED`（分别 minLength/type/required）；零写入 | schema | ★ 不要 `string.IsNullOrEmpty` 后当“用本店” |
| 5 | `"StoreId": "0123"`（前导零） | 400 `VALIDATION_FAILED`（pattern）；不得 Trim 成 `"123"` 或存成两个门店 | schema pattern | ★ 不要静默规范化 |
| 6 | `"StoreId": " 123 "`（前后空白） | 400 `VALIDATION_FAILED`（pattern）；不自动 Trim | schema pattern | ★ |
| 7 | `"StoreId": "0"` / `"12345678901"`（11 位）/ 超长串 | 400 `VALIDATION_FAILED`（pattern / maxLength） | schema | |
| 8 | `"StoreId": "1"` / `"9999999999"`（不同合法长度，但配置为 `"123"`） | 格式通过 schema，但**不匹配本店** → 400 `VALIDATION_FAILED` Reason `StoreIdMismatch`；零业务写入 | HandleCore 中心校验 | ★ “格式合法 ≠ 本店” |
| 9 | `"StoreId": "456"`（合法格式，配置 `"123"`，单店） | 400 `VALIDATION_FAILED` Reason `StoreIdMismatch`；不写 `EventLog`/`OrderHeader`/`OperationLog`/主数据；Outbox 入 1 条 `Error`（`StoreId="123"`，`ErrorCode=VALIDATION_FAILED`，`EventId` 可读则带） | HandleCore + TryEnqueueErrorReceipt | ★ 不要“忽略直接用本店”，也不要拿信封 StoreId 写 Error 回执 |
| 10 | `"StoreId": "22b16167-2770-5997-bbb4-c2598a99cf26"`（旧 UUID 串） | 400 `VALIDATION_FAILED`（pattern）；旧 POS 配置未同步时显式失败 | schema | ★ 升级窗口必须与 POS 同步切换 |
| 11 | 同一 `EventId`：首次 `"123"` 成功，重投带 `"456"` | 第二次 400 `StoreIdMismatch`（中心校验在幂等查重之前），不返回首次结果 | HandleCore 顺序 | ★ 校验必须早于 `Process*` 的 `BeginEventAsync`/幂等查询 |
| 12 | 4 个 `Sync` 事件（`Menu.Sync`/`DiningTable.Sync`/`Station.Sync`/`Staff.Sync`）带 `"123"` | 200；新增/更新行 `StoreId="123"`，不会产生别店孤儿行；投影刷新正常 | Process*Sync | ★ 这些处理器按信封 StoreId 查/插，校验在前才安全 |
| 13 | 配置 StoreId 缺失（`StoreConfig` 无行）且收到合法报文 | 500 `INTERNAL_ERROR` Reason `StoreConfigMissing`；零写入；不静默用空串 | HandleCore | ★ 空串不能当合法 StoreId 去落库 |
| 14 | `Kds:StoreId` 配成 `"12A"`/`"0123"`/空白后启动 | 启动即抛异常/中止（不监听）；日志点明非法配置 | `KdsApiOptions.FromConfiguration` / Reconciler | ★ 不要留到首条报文才报错 |
| 15 | 升级旧库（旧种子 Guid 全 25 表），配置 `"123"` | Reconciler 单事务改写 25 表全部行为 `"123"`；行数不变；第二次启动 no-op；`HasPendingModelChanges=false` | Reconciler / Initializer | ★ 只改 StoreConfig 不漏其它 24 表是最大风险 |
| 16 | 升级旧库，某表仍旧 Guid / 目标 `"456"` 已被部分行占用 / 混合值 | 启动抛异常、事务回滚、原值不变；服务不启动；按 §4.5 SQL 排查 | Reconciler 守卫 | ★ 宁可停服不带混合值启动 |
| 17 | 升级后 `StoreConfig.StoreId="123"`，部署配置误改为 `"456"` 后重启 | fail fast 抛异常（不自动改写），日志提示核对配置/手工变更 | Reconciler 规则 4 | ★ 防止配置笔误全库改号 |
| 18 | 升级前 `OutboxMessage` 有 Pending `Heartbeat`（payload 内旧 Guid 文本） | 升级前步骤 4 排空/删除；升级后校验 SQL ④ 应为 0；否则该行投递时违反新 schema | 升级步骤 | ★ `OutboxMessage.StoreId` 列被改写但 payload JSON 不会自动改 |
| 19 | 出站 `Heartbeat` 工厂：`PosReceipts.Heartbeat("123", ...)` | payload `StoreId` 是 JSON 字符串 `"123"`（非 Guid），过 `outbound.schema.json`；`OutboxMessage.StoreId="123"` | PosReceipts + schema | ★ 别只改列不改 `outbound.schema.json` 的 Heartbeat `$ref` |
| 20 | 并发/重放：同事件重投、Outbox 重试 | 幂等键/唯一索引口径不变（`EventId`、`StoreId+PosOrderNo`、`IdempotencyKey`），不新增/改键格式 | D8 | ★ 不要顺手把 StoreId 拼进 Outbox 幂等键 |
| 21 | `EventLog.Payload` 里历史报文含旧 Guid 文本 | 历史 payload 原样保留（不改 JSON 原文）；只改 `StoreId` 列 | Reconciler 范围 | ★ 可用 `LOWER(StoreId)=...` 只查列，别去替换 Payload |
| 22 | SQLite 升级重启两次 / 迁移后 `dotnet ef` 生成新迁移 | 第二次无改写；`HasPendingModelChanges()==false`；迁移快照 25 处 string + 28 索引引用 | EF 迁移 + 测试 | ★ 忘了提交 `.Designer.cs`/快照会测失败 |

---

## 6. 未决问题（需 PM / 用户拍板，不阻塞按本方案出卡）

| # | 问题 | 本方案建议 / 假设 | 若拍板不同需要改什么 |
|:--:|---|---|---|
| U1 | 门店编号的**外部事实**：POS 实际门店号是否一定纯数字、≤10 位、无前导零？ | 按用户“整数（如 123）”采用 `^[1-9][0-9]{0,9}$` | 若 POS 会发 `"00123"`/字母编号/超 10 位：只改 `common.schema.json#/$defs/StoreId` 的 pattern/maxLength + `StoreIdRules` 常量（DB `nvarchar(32)` 不必迁移）；在动手前 PM 向 POS 方确认一次即可 |
| U2 | 默认 `Kds:StoreId = "123"` 是否允许（vs 生产必须显式配置、缺省启动失败） | 默认 `"123"` 保本地演示/测试开箱可用；上线 checklist 强制部署时显式配置 | 若要生产强制显式：`FromConfiguration` 在 `Kds:StoreId` 缺失时 throw（测试 `KdsApiOptions` 构造不读配置，不受影响） |
| U3 | PRD 10 §13.12 第 2 步「门店编码 → 写入 StoreId 派生」与 PRD 07 附录 9A.2「StoreId 云端权威」与本次口径冲突 | 以 D4/D5 为准：`StoreId` = POS 门店编号（`Kds:StoreId` 部署配置），`StoreCode` 独立；9A.2 原因改为“POS 门店编号” | PM 安排 PRD 文档卡改 KDS-10 §13.12、KDS-07 §9.1/9A.2、KDS-00 追加版本行 + 同步 §2.4 其余文档 |
| U4 | **既有缺口（非本卡引入）**：`outbound.schema.json` 的 `Base` 继承 `Envelope` 要求根级 `StoreId`/`EventId`/`Timestamp` 等，但 `HttpOutboxTransport.BuildBody` 只发 `{EventType, IdempotencyKey, Payload}`，根级 `StoreId` 根本没发；若后续补发，必须用 string StoreId | 本卡不扩大范围；建议 PM 另开卡修出站信封（同时统一处理 StoreId 类型）；本方案已把 `StoreId` 契约/存储/仓储层都改成 string，补发时直接用 `OutboxMessage.StoreId` | 另开卡（出站传输层/契约测试） |
| U5 | SQL Server 存量库升级脚本未在真实 SQL Server 2016+ 实例验证（仓内只有 SQLite 迁移） | 本期按 SQLite 路径交付；SQL Server DDL 同步 `nvarchar(32)`，存量库升级脚本待有 SQL Server 实例的卡实测 | 若本期交付范围含 SQL Server 存量库：需预留实测/脚本卡 |

---

## 7. PM 验收清单（本方案是否可交付）

- [x] 契约变更精确到 `common.schema.json` 具体 `$defs`/`$ref`（§2.1）与 `outbound.schema.json` 唯一直接引用（§2.2），含可直接贴 POS 对接文档的权威格式条款（§2.3）。
- [x] 25 张有 StoreId 的表完整清单（实体/Configuration/索引）+ 4 张无 StoreId 表的明确排除（§3.1–3.2）；纠正“30 个实体”为仓内实际 29 表/25 有列。
- [x] EF Configuration / DbContext / 迁移快照 / SnapshotModels / DTO 联动点全覆盖（§3.3–3.6；DTO 明确无 StoreId 字段，Core/Workflow 0 引用）。
- [x] `PosEventService` 17 处 `GetGuid()`（逐行号）+ `ResolveStoreIdAsync`（两处）+ `Header.StoreId` / `NextSplitPosOrderNoAsync` / `FinalizeSyncAsync` / `NewEventLog` / `TryEnqueueErrorReceiptAsync` 全覆盖（§3.5）。
- [x] 唯一索引与幂等键口径（不变）说明（D8）+ `OutboxMessage.StoreId`/`Heartbeat.Payload.StoreId` 具体改法（§3.6）。
- [x] 迁移可执行：步骤（§4.2）、EF 迁移生成命令与产物判据（§4.3）、值转换规则与 fail-fast 守卫（§4.4）、校验 SQL（§4.5）、回滚方案（§4.6）、必须绿的测试（§4.7）。
- [x] 边界用例 22 条，含非数字/空/null/数字类型/前导零/不同长度/不匹配/UUID 旧值/升级冲突/Outbox 旧 payload（§5）。
- [x] 未决问题 5 条（均给默认建议，不阻塞先按本方案实施；U1/U3 需 PM 对外/改 PRD 拍板）。
