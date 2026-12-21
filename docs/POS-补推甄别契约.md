# KDS ↔ POS 补推甄别契约（对接文档 v1 附录 A · Backfill Screening v1.0）

> **定位**：`docs/POS-对接契约.md` v1.1 第 9 章（补推甄别）的完整正文与设计依据；**KDS 定标准、POS 适配**（PRD §1.6 D12 / §10.1）。
> **适用场景**：KDS 长时间停机（超过数分钟、POS 出站重试已超限）后，POS 将 `KdsOutbox` 积压的历史事件补推给 KDS。补推前 POS 必须执行本契约定义的**订单级状态甄别**；KDS 保留归档 + `ORDER_NOT_FOUND` 兜底拒收作为第二道保险。
> **卡**：`t_643832b0`（architect 架构方案卡）。**本文件只出契约方案**：不改 `src/`、`docs/Prd/`、`docs/Prd/schema/`、DDL、原型；PRD 改动只列清单（§6.4），由 PM 排卡。
> **兼容性**：信封、Payload、26 个事件 schema **零变更**；`ProtocolVersion` 仍为 `1.0`；无新增错误码；只改 POS 侧筛选行为 + KDS 侧两处兜底校验（E1/E2）。
> **真值顺序**（冲突时按此裁决）：本文件 §2 决策 → `docs/POS-对接契约.md` v1.1 → `docs/Prd/KDS-08-接口契约.md` §10 → `docs/Prd/KDS-03-状态机与营业日规则.md` §2.13/§2.14 → 现有代码（现状盘点见 §1，代码不作为语义真值）。

---

## 0. 方案摘要

1. **甄别主责在 POS、粒度是「订单」**：POS 发送器在投递**前**按 `OrderID`（= `PosOrderNo`）把待推事件分组，订单级一次判定「推整单 / 跳过整单」；**不做单行剔除**。订单已终态且 KDS 从未收到过该单 → 整单跳过；订单终态但 KDS 已见过 → 只补投**收敛事件**（`Order.Cancel` / `Item.Remove` / `Item.Void`），其余跳过；订单未终态 → 整单按 `AddTime` 升序投递。
2. **跳过不是死信**：`KdsOutbox` 新增 `Status = 4`「无需推送」（`LastError` 写 `SKIP:<Reason>`），不进死信告警、不自动复活、与 `Status=1` 一样 30 天后清理；`KdsOutbox` 表结构**不加列**。
3. **时间窗只作兜底**：`BackfillMaxAgeHours = 72`（KDS 契约常量；POS 键可下调不可上调），KDS 侧拒收阈值 `96h`（= 72h + 24h 时钟宽容）。72h 严格小于三个保留窗口（POS 已成功行 30 天 / KDS `EventLog` 30 天 / KDS 回执 Outbox 幂等键 7 天），保证同 `EventId` 重放必命中幂等。
4. **POS 三件必改**：① 发送前甄别（含回线自动救援 + 人工补推共用）；② 同订单事件**严格按 `AddTime` 升序**投递（现状按 `NextRetryTime` 排序会让 `Item.Remove` 跑到 `Order.Create` 前面）；③ 已尝试投递过的待发行**不得复用 `EventId` 改 `PayloadJson`**（`KdsPusher` 现状缺陷）。
5. **KDS 只补两处兜底**（不改错误码、不查归档卷、不做「营业日外拒收」）：**E1** `Order.Create` 命中主库已归档同单号 → 404 `ORDER_NOT_FOUND`（Reason `OrderArchived`，现状会撞唯一索引 500）；**E2** `Order.Create` 的 `OrderCreateTime` 早于接收时刻 96h → 404 `ORDER_NOT_FOUND`（Reason `OrderTooOld`）。另列 **E3**（`BusinessDate` 现按接收时刻而非 `OrderCreateTime`，与 PRD §2.13.2 冲突）交 PM 裁决。

---

## 1. 现状盘点（基线 `16810b9`；均已核对源码 / 文档 / POS 只读参考）

### 1.1 KDS 侧

| # | 事实 | 证据 |
|---|---|---|
| 1 | 入站端点 `POST /api/Pos/Events`，一条端点按 `EventType` 分发 17 个入站事件；schema 严格（`additionalProperties:false`）；信封含 `EventId`/`EventType`/`PosSource`/`StoreId`/`Timestamp`/`ProtocolVersion`/`Payload` | `src/Kds.Api/Endpoints/PosEndpoints.cs:27-38`、`PosEventService.HandleCoreAsync`、`docs/Prd/schema/inbound.schema.json`（17 `$defs`） |
| 2 | 入站幂等：`EventLog.EventId` 唯一索引 + 处理前查重；重复投递返回首次结果（`OperationLog.AfterState` 存响应）；`ProcessStatus=Failed` 的可重处理；`EventLog` 文档保留 **30 天**（清理作业尚未落地） | `PosEventService.cs:277-290, 5024-5050`、`docs/Prd/KDS-07` §9.13、DDL `UX_EventLog_EventId` |
| 3 | `Order.Create` 对同 `PosOrderNo` **未归档**订单再发（新 `EventId`）→ `400 VALIDATION_FAILED`（Reason `PosOrderNoAlreadyExists`），**不合并**；与契约文本「同 PosOrderNo 且未归档时合并/更新」+ 确认清单 B13 回复不一致 | `PosEventService.cs:346-361`、`tests/Kds.Api.Tests/PosOrderCreateTests.cs:167-181`、`KDS-08` §10.3、`POS-KDS对接沟通确认清单.md` B13 |
| 4 | `Order.Create` 的订单存在性查询**排除** `OrderStatus = Archived`；但 `UX_OrderHeader_Store_PosNo (StoreId, PosOrderNo)` 是**全表唯一**（无过滤条件）→ 若主库存在同单号 `Archived` 行，插入撞唯一索引、`PosEndpoints` 无 try/catch → **500** | `PosEventService.cs:346-361, 570-600`、`DDL:438`、`PosEndpoints.cs:27-38` |
| 5 | `Order.Update` / `Item.Remove` / `Order.Cancel` / 标记类 / `Item.*` 等所有「找活单」操作均排除 `Archived`，找不到 → `404 ORDER_NOT_FOUND` | `PosEventService.cs:673-685, 4761-4767`（`FindActiveOrderAsync`）；其余处理路径同模式 |
| 6 | 失败响应（含 4xx）会自动入队一条出站 `Error` 回执给 POS（幂等键含随机 `operationUid`，每次失败一条） | `PosEventService.cs:135-142, 4630-4700`、`PosReceipts.Error` / `ErrorIdempotencyKey` |
| 7 | 入站**未实现**时钟偏差校验（`POS_CLOCK_SKEW` 仅为出站 `Error` 允许码）；`Timestamp` 仅用于排序/展示 | `grep PosClockSkew src` 仅命中 `PosReceipts.cs:113`；`KDS-08` §10.2、「入站处理要求」第 3 条 |
| 8 | **`BusinessDate` 现按 `ReceivedAt`（`writtenAt`）计算**，不是 `OrderCreateTime`；`OrderHeader.MealPeriod` 在 `Order.Create` 未落值 | `PosEventService.cs:413-414, 5265-5270`；对照 `KDS-03` §2.13.2 规则 2、`KDS-07` §9.3（均写「按 `OrderCreateTime` 计算」） |
| 9 | 归档/清理作业**未落地**（仅 `ArchiveVolume` 实体与 `StoreConfig.OrderRetentionDays=90` 等配置列）；代码中无 `OrderStatus.Archived` 写入点 | `grep OrderStatus.Archived / ArchiveVolume src`；`KDS-07` §9.22-9.24、§13.6 |
| 10 | KDS 出站回执 `OutboxMessage`：`Sent` 保留 **7 天**后删除（幂等键唯一约束随行消失）、`DeadLetter` 90 天；幂等键如 `Item.Complete:{DetailId}:{Stage}`、`Order.Done:{OrderId}` | `KDS-07` §9.14/§9.14.1、§9.14「幂等窗口 = 7 天」 |
| 11 | 入站 `Order.Create` 要求 `Lines` `minItems=1`（不能发空数组）；`Lines[].LineNo` 为稳定正整数，一行 = 一个 `LineNo`（D13） | `inbound.schema.json` `OrderCreate.Payload.Lines`、`KDS-08` §10.3 |
| 12 | 本卡任务描述中的 `Order.Remove` 在契约中**不存在**：订单级取消是 `Order.Cancel`，按份退菜是 `Item.Remove`（17 事件表） | `inbound.schema.json` `$defs`、`POS-对接契约.md` §3 |

### 1.2 POS 侧（`D:/work/tfs/CaimomoClientV6/Caimomo.Bussiness/Handlers/Kds/`，只读参考）

| # | 事实 | 证据 |
|---|---|---|
| 1 | `KdsOutbox` 列：`EventId` PK、`EventType`、`OrderID`（**NOT NULL**，= `OrderInfo.UID` = `PosOrderNo`）、`PayloadJson`、`Status`（`0` 待发 / `1` 成功 / `2` 重试 / `3` 死信）、`RetryCount`、`NextRetryTime`、`LastHttpStatus`、`LastError`(500)、`GroupID`、`StoreID`、`AddUser`、`AddTime`、`UpdateTime`；**无「跳过」态** | `KdsStorage.cs:158-188` |
| 2 | 发送器轮询：`SELECT TOP 20 … WHERE Status IN (0,2) AND NextRetryTime <= ? ORDER BY NextRetryTime ASC, AddTime ASC`；轮询间隔 2s；网络异常/超时/408/429/5xx 指数退避（base 2s，封顶 1800s），`RetryCount ≥ RetryMaxCount(8)` → `Status=3`；4xx（除 408/429）**直接** `Status=3` | `KdsOutboxSender.cs:61-79, 205-338, 343-354`、`KdsConfig.cs:25-27` |
| 3 | 停机进死信极快：默认 `RetryMaxCount=8`、`base=2s` → 约 **8.5 分钟**内全部积压行变 `Status=3`；`Status=3` **不再被自动消费**；POS 当前**无补推机制**（`grep 补推` 无命中），死信只能靠改库或人工重放 | 同上 + `KdsStorage.cs:89-91`（清理只删 `Status=1` 30 天前，0/2/3 永不删） |
| 4 | 重试始终投递原始 `PayloadJson`、`EventId` 不变（注释明写契约幂等键） | `KdsOutboxSender.cs:45-50` |
| 5 | **复用缺陷**：`KdsPusher.SaveOutboxEvent` 对同 `(OrderID, EventType)` 的 `Status IN (0,2)` 待发行**复用同一 `EventId` 并就地 `UPDATE PayloadJson`**（`Order.Update` 增量按 `LineNo` 合并）→ 若该行已尝试投递但超时未确认（`Status=2`），改报文后重试仍带原 `EventId`，KDS 返回首次结果 → **新增量被静默丢弃** | `KdsPusher.cs:864-900, 957-980`、`MergeUpdatePayload` |
| 6 | 一期 POS 实际发出的事件只有 `Order.Create` / `Order.Update` / `Item.Remove`；`KdsOutbox.OrderID` NOT NULL → 无「无订单归属」事件行 | `Models/KdsModels.cs:10-16`、`KdsPusher.cs`（`NotifySongDan` / `NotifyTuiCai`）、`KdsStorage.cs:161` |
| 7 | 订单终态字段（只读参考，POS 自行映射）：`OrderInfo.OrderStatus`（`0` 正常 / `1` 已结账，结账时置 1）；结账后订单迁入 `HisOrderInfo`（同 `UID` 的继承类）；明细在 `OrderZhuoTaiDish` / `OrderPackageDishDetail`（`DishStatusID=1` 已送单、`DishNum`/`DishZengSongNum`、`IsHuaCai`/`IfHuaCai`），结账后读 `His*` 同名表；套餐主菜 `IsHuaCai=1` 汇总子项 | `Entitys.cs:4942, 3356, 4373, 5278, 5329-5407`、`QianTai.cs:5422-5439`、`KdsPusher.cs:176-224`、`KdsHuaDanService.cs:206-256` |
| 8 | 系统配置 9 个 `Kds:*` 键（`Enabled`/`Host`/`StoreId`/`ApiKey`/`FinalStage`/`ReceiptPath`/`RetryMaxCount`/`RetryBaseSeconds`/`DedupRetentionHours`）；默认 `RetryMaxCount=8`、`RetryBaseSeconds=2`、`DedupRetentionHours=24` | `KdsConfig.cs:11-27` |
| 9 | 回执去重窗口 `Kds:DedupRetentionHours=24`（KDS→POS 方向）；本契约范围外，保持现状 | `KdsStorage.cs:79, 98-101`、`KdsConfig.cs:27` |

**结论**：KDS 侧的「订单状态甄别」信息只在 POS（结账/划单/退菜终态），KDS 停机时确实无从自判 → 评审结论 1 成立；POS 侧缺失的正是「**补推定义（死信救援）+ 发送前订单级甄别 + 同单有序**」三件事，且现有 `Status=3` 死信无法自动复出，必须在契约里把「回线补推」一并定死，否则「长停机后补推」根本不会发生。

---

## 2. 关键决策（选了什么 + 为什么不选另一个）

| # | 决策 | 选型 | 理由 / 被否决方案 |
|---|---|---|---|
| **D1** | 甄别主责 | **POS 侧**。KDS 只保留归档 + `ORDER_NOT_FOUND` 兜底（评审结论 1/4） | KDS 停机期间没看到订单终态；只有 POS 持有结账/划单/退菜权威状态。KDS 主动拉取 POS 订单状态需新接口 + 新鉴权，违反「POS 推、KDS 接」的单向契约（§10.1）。 |
| **D2** | 主判据与辅判据 | **订单终态（主）+ KDS 已见标记（修正项）+ 72h 年龄（兜底上限）**，见 §3.4 决策表 R1–R4 | 评审结论 3 写「订单已终态 → 整单跳过」；但**订单终态且 KDS 停机前已收到过该单**时，一刀切跳过会让 KDS 上已显示的卡片永不收敛（停机期间整单取消/退菜/报损全丢 → 屏上一直挂着已取消的菜，厨房可能照做）。故补一个「KDS 是否见过该单」（`hasKdsSeen`）修正项：**未见**才整单跳过；**已见**则只补投收敛类事件。纯时间窗作主判据会误杀跨营业日慢单——否决。 |
| **D3** | 粒度 | **整单跳过 / 整单投递；不按明细行剔除**。订单未终态时，`Order.Create` / `Order.Update` 的 `Lines[]` 原样全量投递 | ① 入站契约没有「行初始状态」字段，剔行后 KDS 对已出品行的 `Item.Remove`/`Order.Update` 会 `DETAIL_NOT_FOUND`，且行号缺口让对账/`CancelledQty` 口径错乱；② `Order.Create` 被剔成空 `Lines` 违反 schema `minItems=1`；③ 订单未终态时任何增量（尤其退菜）都是 KDS 收敛所必需，跳行 = 人为制造分叉。代价（已终态行在未见单的 Create 里重现）在 §7 第 5 条明示并写入已知代价。 |
| **D4** | 跳过行的 Outbox 归宿 | **新增 `Status = 4`「无需推送」**；`LastError = "SKIP:<Reason>"`、`LastHttpStatus = NULL`、`UpdateTime = now`；不进死信告警、不自动复活；清理规则 `Status IN (1,4) AND AddTime < now-30d` | 不标 `Status=3` 死信：死信语义是「失败、需人工介入」，甄别跳过是**预期的正确行为**，混进死信会触发「`DeadLetter > 0` 告警」并污染运维队列（KDS-07 §9.14.1 同源原则）。不标 `Status=1`：没送达，会污染回执对账。不加列、不建新表：`Status` 是 tinyint，`LastError` 现成可承载 `SKIP:` 原因。 |
| **D5** | 时间窗取值 | **`BackfillMaxAgeHours = 72`（契约常量，POS 可下调至 1..72，不可上调）**；KDS 拒收阈值 **96h**（72h + 24h 时钟/传播宽容） | 必须 **> 1 个营业日** 才容得下「跨营业日未完成慢单」（§2.14 明确默认 `MarkOnly` 保留；1 天窗会把它误杀），又不能接近保留窗口。72h 同时严格小于：POS `Status=1` 保留 30 天、KDS `EventLog` 30 天、KDS 回执 Outbox 幂等键 7 天 → 72h 内重放必然命中 `EventLog` 幂等。96h 仍远小于 30 天。否决「无限兜底」：卡住的死信/测试数据会把数周前旧单刷上屏。 |
| **D6** | 配置归属 | 语义/判据/Reason 码/72h 常量**全部写死在 KDS 契约**（`POS-对接契约.md` v1.1 §9 + 本文件）；POS 只有 2 个键：`Kds:BackfillScreenEnabled`（默认 `1`）、`Kds:BackfillMaxAgeHours`（默认 `72`，只可收紧）；KDS 侧**不新增** `StoreConfig` 列 | 评审结论 2：筛选口径由 KDS 定死，不下放各家 POS 各自配。开关只为「对接未升级 KDS 的排障回退」，日常必须为 1；上限键只允许收紧（门店可更保守，不可更宽松）。给 KDS 加 `StoreConfig` 列会让语义变成可配口径，且要动两份 DDL + 迁移——否决。 |
| **D7** | 甄别时机 | **发送器每次取到期行后、投递前常驻执行**（不是只在「检测到恢复」那一刻执行一次） | 实时单也会命中：下单后 2 分钟即结账的快单若还没发出去，甄别后跳过正是期望；统一路径没有「补推集合 vs 实时集合」两套代码/两套 bug。人工重放（死信）走同一入口，天然复用。 |
| **D8** | 同订单顺序 | **同 `OrderID` 事件严格按 `AddTime ASC, EventId ASC` 投递；前序未终态（`Status IN (0,2)` 且 OrderID 相同、`(AddTime, EventId)` 更小的行）存在时，后续行顺延**（不得跳序） | 现状 `ORDER BY NextRetryTime ASC, AddTime ASC`：`Order.Create` 退避到 30 分钟后、新 `Item.Remove` 恰好到期 → 先投 Remove → KDS `404 ORDER_NOT_FOUND` → 事件被判死丢失。补推批次是按 `AddTime` 顺序「历史重放」，乱序必炸；同单串行也是 KDS 分片队列的既有语义（`KDS-08` §10.3 入站处理要求 2）。 |
| **D9** | 死信复出（补推触发） | POS **自动回线救援** + **人工重放**，两条入口都必须先过甄别：自动救援只针对「连接类死信」（`Status=3 AND (LastHttpStatus IS NULL OR >= 500 OR IN (408,429))`）；探测器 = `GET {Kds:Host}/`（超时 5s，收到任意 HTTP 状态即视为 KDS 已恢复），间隔 60s；恢复后批量 `Status→0, RetryCount→0, NextRetryTime→now`，再走常规循环（含甄别） | 默认重试 8 次 ≈ 8.5 分钟就把积压全打成死信且永不复出 → 没有 D9 则「长停机补推」根本不会发生。不用「无限重试」：会改坏既有退避语义且永久占用轮询；不用「进程内内存恢复检测」：重启丢失。探测器选 `GET {Host}/` 而不是发业务事件：业务事件会落 `EventLog`/入队 Error 回执，污染数据；`GET /` 无业务副作用。4xx 类死信（真错误）**绝不自动复活**，只能人工重放。 |
| **D10** | KDS 兜底增强 | **只做 E1（归档单号 404）+ E2（`OrderCreateTime` 超 96h 404）**；**不做**「营业日外订单一律拒收」；写路径**不** `ATTACH` 归档卷查历史 | 「营业日外拒收」会误杀跨营业日未完成慢单（§2.14 明确跨日菜默认保留可继续划），与 D2/D5 冲突——否决。查归档卷每事件要挂载/查询只读卷，写路径代价大且归档 MOVE 尚未落地——否决。E1 修现状 500（真实缺陷）；E2 用「下单时间」上限覆盖归档 MOVE 后主库无行的盲区（`Order.Create` 超龄幽灵单）。错误码**只增不改**，复用 `ORDER_NOT_FOUND`(404) + `Reason` 区分。 |
| **D11** | EventId / payload 不变 | **同 `EventId` 的 `PayloadJson` 一经生成不得再改**（重试投递的必须是原始报文）；`KdsPusher` 待发复用仅允许在「从未尝试投递」（`Status=0 AND RetryCount=0 AND LastHttpStatus IS NULL`）时并入增量；已尝试过的行新增量必须**新 `EventId` 新行** | 现状复用缺陷（§1.2 #5）在长时间停机场景下必现：KDS 恢复慢/响应超时 → 行处于 `Status=2` → 期间加菜复用同 EventId 合并 → 重试 KDS 返回首次结果 → 菜丢。契约级约束 + 甄别同单有序共同保证「EventId 不变 ⇒ 幂等；报文变了必换 EventId」。 |
| **D12** | 契约版本化与落点 | `docs/POS-对接契约.md` 升 **v1.1**，新增 **§9 补推甄别**；完整正文/边界/改选清单落本文件（附录 A）；`ProtocolVersion` 仍 `1.0`；`docs/Prd/schema/` **零变更**；无新错误码 | 本次不改任何报文字段，只改「什么时候发、发不发」，属协议层前置筛选规则而非报文结构 → 不该动 schema/版本号，避免所有 POS 端重验 schema。规则写进 POS 唯一契约文档（v1.1 §9）才具备约束力；本文件承载长表与设计依据供 PM/POS 查阅。 |

---

## 3. 甄别语义（规范性，POS 必须逐条实现）

### 3.1 作用域：哪些事件参与甄别

| 事件（入站 17） | 作用域 | 参与订单级甄别 |
|---|---|---|
| `Order.Create` / `Order.Update` / `Order.Cancel` / `Order.Split` | 订单类（`Payload.PosOrderNo` 必填） | **是** |
| `Item.Remove` / `Item.Rename` / `Item.Notify` / `Item.Void` | 明细类（`Payload.PosOrderNo` 必填） | **是**（按 `PosOrderNo` 归组到订单） |
| `Order.Remind` / `Order.Rush` / `Order.Hold` / `Order.Release` | 状态标记类（`Payload.PosOrderNo` 必填） | **是** |
| `Item.SoldOut` | 菜单级（`PosOrderNo` 可选） | **否**，始终投递 |
| `Menu.Sync` / `DiningTable.Sync` / `Station.Sync` / `Staff.Sync` | 基础资料 | **否**，始终投递 |

- 分组键：`KdsOutbox.OrderID`（POS 口径 = `OrderInfo.UID` = 入站 `Payload.PosOrderNo`；确认清单 B1/§二已对齐）。
- 若某行 `OrderID` 为空/空白（未来扩展基础资料事件）→ 豁免甄别，直接投递。
- 甄别的原子单位是**订单**：同一 `OrderID` 的待推事件集合作为一个整体判定（D3）。

### 3.2 订单终态判定（POS 是权威方；按下列顺序**首个命中**生效）

| 顺序 | 状态（Reason 码） | 判定语义（POS 侧用自有字段实现，参考字段见 §5.1） |
|:-:|---|---|
| 1 | `OrderGone` | 该 `PosOrderNo` 在 POS 活表 `OrderInfo` 与历史表 `HisOrderInfo` **均不存在**（已日结清理/删除/不存在） |
| 2 | `OrderSettled` | 订单**已结账**：已迁入 `HisOrderInfo`，或活表 `OrderInfo.OrderStatus` 为已结账终态（POS 参考实现：`OrderStatus = 1`） |
| 3 | `OrderCancelled` | 订单**已作废/整单取消**：订单头作废终态；或（POS 无独立作废值时）全部已送单明细已退净且订单已结束（`EndTime` 非空/已撤台） |
| 4 | `OrderAllDispatched` | **无可作业内容**：该单 `DishStatusID = 1` 且未退净（`DishNum + DishZengSongNum > 0`）的明细**全部已完成划单**（主菜 `IsHuaCai = 1`；套餐子项 `IfHuaCai = 1` 且主菜汇总为 1）；不存在此类明细时同样命中 |
| 5 | `Active`（未终态） | 以上均不命中（订单仍在 POS 活表、未结账、未作废、仍有未划单的已送单明细） |

> 判据以**语义**为准；POS 工程按其真实列名映射（`OrderInfo.OrderStatus` / `HisOrderInfo` / `OrderZhuoTaiDish.IsHuaCai` / `OrderPackageDishDetail.IfHuaCai` 等为当前 POS 侧只读参考，见 §1.2 #7）。POS 若同时命中多条，按上表顺序取第一个 Reason。

### 3.3 `hasKdsSeen`：KDS 是否见过该单

```
hasKdsSeen(orderId) ⇔ EXISTS (
    SELECT 1 FROM KdsOutbox WHERE OrderID = :orderId AND Status = 1
)
```

- `Status = 1` 表示 KDS 已返回 2xx 确认收到过该单至少一条事件（`Order.Create` 必已成功，否则不会有后续成功事件）。
- 批量取全量：`SELECT DISTINCT OrderID FROM KdsOutbox WHERE Status = 1 AND OrderID IN (...)`，禁止循环逐单查（AGENTS 红线 7）。
- 30 天清理会删 `Status = 1`，但本契约下任何被甄别的行 `AddTime` 都在 72h 内 → `Status = 1` 行必在。

### 3.4 决策表（对每个 `OrderID` 分组按顺序判定；命中即停）

记 `minAddTime = MIN(AddTime)`（该 `OrderID` 本次被甄别集合中所有行的最早入队时间），`now = 当前时刻`。

| 规则 | 条件 | 动作 | `Status` 归宿 / `LastError` |
|---|---|---|---|
| **R1** | `now − minAddTime > Kds:BackfillMaxAgeHours`（默认 72h） | **整单跳过**（无论终态/已见；该组全部行） | `4` / `SKIP:BackfillMaxAge` |
| **R2** | 非 R1，且 `终态 ∈ {OrderGone, OrderSettled, OrderCancelled, OrderAllDispatched}` 且 `hasKdsSeen = false` | **整单跳过**（KDS 从未见过，不补建/不投任何行） | `4` / `SKIP:<终态Reason>` |
| **R3** | 非 R1，且 `终态` 且 `hasKdsSeen = true` | 逐行：事件 ∈ **收敛集** `{Order.Cancel, Item.Remove, Item.Void}` → **投递**；其余事件 → **跳过** | 投递走正常结果；跳过 `4` / `SKIP:OrderTerminalNoop` |
| **R4** | 非 R1，且 `Active`（未见或已见均同） | **整单投递**（组内全部行，按 §5.1 顺序约束） | 正常结果（2xx→1 / 4xx→3 或 4 / 重试） |

补充：

1. R3 的收敛集只解决「KDS 已显示、拒台/退菜要清屏」；`Order.Create` / `Order.Update` / `Order.Split` / 标记类 / `Item.Rename` / `Item.Notify` 在终态单上不再补投（避免给已结账/已出品单回加菜、重新点亮卡片）。
2. R3 投递的收敛事件被 KDS 判 `404 ORDER_NOT_FOUND`（如 KDS 已归档/跨日清理）→ POS 按 §5.4 置 `Status = 4`、`LastError = SKIP:KdsOrderNotFound`（不再重试）。
3. 同一批中不同订单互不影响；`R1` 优先于 `R2/R3`。
4. 甄别只在**发送器/补推器**内部生效，不改 Outbox 入队逻辑（送单/退菜主流程照常写行）。

### 3.5 粒度：整单跳过 vs 单行跳过

**裁决：只有整单跳过 / 整单投递；不存在「单行跳过」**（R3 的逐行是「按事件类型」而非「按明细行」）。

| 场景 | 处理 |
|---|---|
| 订单 `Active`，其中部分明细已终态（已划单/已退净） | 整单投递，**不剔除行**：`Order.Create` / `Order.Update` 的 `Lines[]` 原样全量；已退净行的 `Item.Remove` 照投（它正是 KDS 收敛需要的增量） |
| 订单终态且 KDS 未见 | 整单跳过，一行不留 |
| 订单终态且 KDS 已见 | 按事件类型：收敛集投递，其余跳过（与明细行无关） |

已知代价（写入契约，不视为缺陷）：未见单的 `Order.Create` 里若含 POS 侧在停机期间被人工划单/退净的行，KDS 恢复后这些行会以「待制作」重新出现；门店对**补推批**（`LastError`/日志可筛）按整桌划处理即可。不选「行剔除」的理由见 §2 D3。

### 3.6 跳过后的 Outbox 行归宿（新增 `Status = 4`）

| 项 | 规定 |
|---|---|
| 枚举值 | `4` = **Skipped / 无需推送**（POS `KdsOutbox.Status` 新增，tinyint 兼容；**表结构不加列、不改索引**） |
| 落库字段 | `Status=4`、`LastError='SKIP:<Reason>'`（≤500，超长截断）、`LastHttpStatus=NULL`、`UpdateTime=now`；`RetryCount` 保持原值；`PayloadJson` 原样保留（审计） |
| Reason 闭集 | `SKIP:OrderGone`、`SKIP:OrderSettled`、`SKIP:OrderCancelled`、`SKIP:OrderAllDispatched`、`SKIP:OrderTerminalNoop`、`SKIP:BackfillMaxAge`、`SKIP:KdsOrderNotFound` |
| 发送器 | 到期查询维持 `Status IN (0,2)`（天然不含 4）；**不得**把 4 当失败重试 |
| 死信告警/运维 | `Status=4` **不计入**死信数量、不触发告警；可单独按 `LastError LIKE 'SKIP:%'` 统计（可选日志汇总：本轮跳过 N 条，按 Reason 分组） |
| 清理 | 与 `Status=1` 同规则：`CleanupHistory` 改为 `DELETE FROM KdsOutbox WHERE Status IN (1,4) AND AddTime < now-30d` |
| 复活 | **不自动复活**；人工重放 `Status=4` 行必须重跑同一条甄别链（结果可能仍为 4） |
| 日志 | 每条跳过写 `[KDS]` 一行：`Outbox 跳过（补推甄别）EventId=… EventType=… OrderID=… Reason=…`，每批一条汇总 |

### 3.7 时间窗与各保留窗口的关系

| 窗口 | 值 | 出处 | 与 72h 的上限关系 |
|---|---|---|---|
| 补推年龄上限（POS） | **72h**（可收紧 1..72） | 本契约 `Kds:BackfillMaxAgeHours` | — |
| KDS 拒收阈值 | **96h**（`ReceivedAt − OrderCreateTime`） | 本契约 E2 | 72h + 24h 时钟宽容 |
| POS 已成功 Outbox 行保留 | 30 天 | `KdsStorage.CleanupHistory` | 72h ≪ 30d |
| KDS `EventLog` 幂等保留 | 30 天 | `KDS-07` §9.13 | 72h ≪ 30d |
| KDS 回执 Outbox 幂等键窗口 | 7 天 | `KDS-07` §9.14.1 | 72h < 7d（补推事件不会撞回执幂等键） |
| POS 回执去重窗口 | 24h（`Kds:DedupRetentionHours`） | `KdsConfig` | 反方向，本契约不涉及 |

**结论**：只要 POS 遵守 72h 上限且 `EventId` 不变，任何补推重放都落在 `EventLog` 30 天保留期内 → 命中幂等返回首次结果；超过 72h 的事件由 POS 甄别 R1 拦截 + KDS E2 兜底拦截，不进入 `EventLog` 已清空后的「重新执行」区间。

---

## 4. 配置归属与版本化

| 项 | 归属 | 值 / 默认 | 说明 |
|---|---|---|---|
| 甄别语义（作用域、终态判据、`hasKdsSeen`、R1–R4、收敛集、粒度、Reason 闭集） | **KDS 契约**（`docs/POS-对接契约.md` v1.1 §9 + 本文件） | 写死，**不可配** | 评审结论 2；各家 POS 只做实现适配 |
| `BackfillMaxAgeHours = 72` | **KDS 契约常量** | 72 | POS 键只允许向下收紧；KDS 不设配置列 |
| `Kds:RejectAgeHours = 96`（E2） | **KDS 契约常量**（实现为代码常量） | 96 | 不进 `StoreConfig`、不加列、不改 DDL |
| `Kds:BackfillScreenEnabled` | POS `BaseSystemConfig` | **默认 `1`**；取值 `0/1` | 仅用于「对接未升级 KDS 的排障回退」；日常必须为 `1`。为 `0` 时发送器保持旧行为（不甄别、不跳过），KDS 兜底 E1/E2 仍生效 |
| `Kds:BackfillMaxAgeHours` | POS `BaseSystemConfig` | **默认 `72`**；允许 `1..72`，>72 按 72 封顶，非法值回退 72 | 门店只能更保守（如 12h），不能放大 |
| `Status = 4` 枚举常量 | POS `KdsOutbox.Status` | `4 = 无需推送` | 非配置项 |
| 契约文档版本 | `docs/POS-对接契约.md` | `v1 → v1.1`（新增 §9） | 协议 `ProtocolVersion` 仍 `1.0`（信封/载荷/schema 零变更）；向后兼容：旧 POS 不实现甄别也能工作（KDS E1/E2 兜底），新 POS 对接旧 KDS 时可用开关 `0` 回退 |

---

## 5. POS 侧契约要求（可直接交 POS PM 落地）

### 5.1 发送前流程（常驻；每个到期批次执行一次）

```
每轮循环（2s，或满批立即续轮）：
  1. 取到期行：Status IN (0,2) AND NextRetryTime <= now（既有 DueRowsSql，BatchSize=20）
  2. 若 cfg.BackfillScreenEnabled == 1 且行非空：
     a) 过滤豁免行：OrderID 为空/空白，或事件 ∈ {Item.SoldOut, Menu.Sync, DiningTable.Sync, Station.Sync, Staff.Sync}
        → 直接进入投递队列（不参与分组）
     b) 订单行按 OrderID 分组
     c) 批量取全量（禁止循环查库，铁律 7）：
        - 订单生命周期/终态：
            SELECT UID, OrderStatus … FROM OrderInfo   WHERE UID IN (:orderIds)   -- 活表
            SELECT UID              FROM HisOrderInfo WHERE UID IN (:orderIds)   -- 历史表
            明细（活表 + His 表按需）：DishStatusID=1 且 DishNum+DishZengSongNum>0 的
              OrderZhuoTaiDish / OrderPackageDishDetail 及 His* 对应表的 IsHuaCai / IfHuaCai
        - hasKdsSeen：SELECT DISTINCT OrderID FROM KdsOutbox WHERE Status=1 AND OrderID IN (:orderIds)
        - minAddTime：本批各组 MIN(AddTime)
     d) 组内先剔除「未到序」行（见 §5.2 顺序规则）——被阻塞的组本轮不参与判定与投递
     e) 按 §3.2/§3.3/§3.4 计算 终态、hasKdsSeen → 套 R1..R4：
          R1/R2 → 组内全部行 UPDATE Status=4, LastError='SKIP:<Reason>', LastHttpStatus=NULL, UpdateTime=now
          R3    → 收敛集行进投递队列；其余 UPDATE Status=4, LastError='SKIP:OrderTerminalNoop'
          R4    → 组内全部行进投递队列
  3. 投递队列按 OrderID 分组、组内 AddTime ASC 逐个 Send（既有 2xx/4xx/退避逻辑 + §5.4 404 规则）
  4. 跳过日志：单行 + 每批汇总
```

**实现口径提醒**

- 判定语义见 §3.2；POS 侧字段映射示例（只读参考，非契约字段名）：`HisOrderInfo` 命中 → `OrderSettled`；`OrderInfo.OrderStatus = 1` → `OrderSettled`；活表/历史表都无 → `OrderGone`；作废终态（或全部明细退净且 `EndTime` 非空）→ `OrderCancelled`；`DishStatusID=1` 未退净行全部 `IsHuaCai=1`（套餐子项 `IfHuaCai=1` 且主菜完成）/无此类行 → `OrderAllDispatched`；否则 `Active`。
- 订单生命周期查询**不要带 `WITH(NOLOCK)` 以外的非常规写法**；只读子查询按 POS 既有 `DataManager` 通用写法写，双引擎兼容（POS 本地 SQL Server / SQLite）。
- 失败吞异常：甄别抛异常时**本批不投递**并记 `[KDS]` 日志（宁可晚 2 秒，不可盲推历史单），下一轮重试甄别；**不设降级盲推路径**，通过既有 `[KDS]` 日志暴露异常。

### 5.2 同订单严格有序（新增约束）

1. 同一 `OrderID` 的多条待推行必须按 **`AddTime ASC, EventId ASC`** 顺序投递。
2. 若某行存在同 `OrderID`、`(AddTime, EventId)` 更小的行仍处于 `Status IN (0,2)`（含未到 `NextRetryTime` 的行），则该行**本轮顺延**（不投、不改状态），直到前序行到达 `1`/`3`/`4`。
3. 现状 `ORDER BY NextRetryTime ASC, AddTime ASC` 不够：退避时间不同会让后序事件先到期。实现建议：取到到期批后，对同 `OrderID` 查一次「更早的待发行是否存在」（一次 `SELECT OrderID, MIN(AddTime) … WHERE Status IN (0,2) GROUP BY OrderID`），或把同单前序未完成的行一并纳入本轮投递集合（推荐后者：一次性按 `AddTime` 升序把同单到期前序行带出来；带出的行仍经同一甄别）。
4. 单批 `BatchSize=20` 被同单占满时允许继续下一轮（既有满批续轮逻辑）。

### 5.3 幂等与 `EventId` 不变约束

| 约束 | 规定 |
|---|---|
| `EventId` 不变 | 同一条 Outbox 行的每次重试（含回线救援、人工重放）必须投递**原始 `EventId` 与原始 `PayloadJson`**（现状已满足：`KdsOutboxSender` 投 `row.PayloadJson`） |
| 报文不变 | **同 `EventId` 的 `PayloadJson` 一经生成不得再改**。`KdsPusher.SaveOutboxEvent` 的待发复用合并只允许在「**从未尝试投递**」的行上（`Status = 0 AND RetryCount = 0 AND LastHttpStatus IS NULL`）；一旦该行有过投递尝试（`RetryCount > 0` 或 `LastHttpStatus IS NOT NULL`），后续增量必须生成**新 `EventId` 新 Outbox 行**（`Order.Update` 不再合并进该行） |
| 禁止重新生成 | 补推/重放**不得**重新生成 `EventId`、不得重算 `Timestamp`/Payload、不得改 `StoreId`/`PosSource` |
| 同单顺序 | 见 §5.2（顺序错误会让后续事件 404，等同丢事件） |
| 超期禁推 | 超过 `Kds:BackfillMaxAgeHours` 的行 R1 强制跳过；人工重放同规则 |
| KDS 幂等预期 | `200` + `ErrorCode=OK`（首次）或首次结果（重复，可能 `OK`/原错误）；POS 只要 HTTP 2xx 即置 `Status=1`（与现有发送器一致） |

### 5.4 KDS 响应处理（在既有规则上只改 404 与 4xx 细分）

| KDS 响应 | 既有一期行为 | 本契约要求 |
|---|---|---|
| HTTP 2xx（`OK` / `DUPLICATE_EVENT` 等） | `Status=1` | 不变 |
| **404 `ORDER_NOT_FOUND`** | 4xx（非 408/429）→ `Status=3` 死信 | **`Status=4`（Skipped）**，`LastError='SKIP:KdsOrderNotFound'`（建议附 KDS 响应 `Message` 截断，不超过 500）、`LastHttpStatus=404`、`UpdateTime=now`；**不重试、不进死信告警** |
| 409 `TABLE_OCCUPIED` / `DETAIL_*` / 其它 4xx | `Status=3` 死信 | 不变（真实冲突/错误，需人工；人工重放前先过甄别） |
| 408 / 429 / 5xx / 网络异常/超时 | 指数退避重试；`RetryCount ≥ RetryMaxCount` → `Status=3` | 不变；`Status=3` 由 §5.5 回线救援 / 人工重放复出 |
| 出站 `Error` 回执（KDS → POS 推送） | 2xx 并记日志忽略 | 不变（B9）；不得因收到 `Error` 回执改变 Outbox 行状态 |

> 404 → `Status=4` 在「甄别开启」下必须生效；甄别关闭（`BackfillScreenEnabled=0`）时也建议生效（`ORDER_NOT_FOUND` 本质是终态等价信号），但为兼容旧版行为允许维持死信。

### 5.5 回线补推（死信救援，新增；否则长停机后无补推）

1. **候选集 D**：`Status = 3 AND (LastHttpStatus IS NULL OR LastHttpStatus >= 500 OR LastHttpStatus IN (408, 429))`（连接类死信；4xx 类死信永不在 D 中）。
2. **探测**：当 `D` 非空、本轮无待发行可投（或最近一次投递结果为连接类失败），且距上次探测 ≥ 60s：
   - 发 `GET {Kds:Host}/`（超时 5s，不带业务报文；**任意 HTTP 响应**（含 4xx/5xx）→ 判定 KDS 进程已可达；连接失败/超时 → 不可达，等 60s 后再探）。
   - 可达 → `UPDATE KdsOutbox SET Status=0, RetryCount=0, NextRetryTime=now, UpdateTime=now WHERE Status=3 AND (LastHttpStatus IS NULL OR LastHttpStatus >= 500 OR LastHttpStatus IN (408,429))`（一次批量，按 `AddTime ASC` 后续自然有序）。
   - 之后走常规循环 → §5.1 甄别 → 投递。
3. **人工重放**（运维工具/管理入口，POS 侧实现）：选择 `Status=3`（或 4）行 → 入队前必须执行同一甄别（按 OrderID 分组，规则 R1–R4）；终态/超龄 → 直接 `Status=4`；否则 `Status=0, RetryCount=0, NextRetryTime=now`。
4. 探测不写 `KdsOutbox`、不产生入站事件、不产生 KDS 回执。
5. 回线救援与人工重放均**不受** `BackfillScreenEnabled=0` 影响（`=0` 只跳过甄别步骤，仍按旧逻辑重投）。

### 5.6 配置键（POS）

```csharp
// KdsConfig.cs 新增（常量/默认值）
public const string KeyBackfillScreenEnabled = "Kds:BackfillScreenEnabled"; // 默认 "1"，取值 0/1
public const string KeyBackfillMaxAgeHours   = "Kds:BackfillMaxAgeHours";   // 默认 72，允许 1..72，>72 按 72
public const int DefaultBackfillMaxAgeHours  = 72;
```

| 配置键 | 默认 | 允许 | 说明 |
|---|---|---|---|
| `Kds:BackfillScreenEnabled` | `1` | `0`/`1` | 1 = 启用补推甄别（默认）；0 仅排障回退 |
| `Kds:BackfillMaxAgeHours` | `72` | `1..72`（>72 按 72；非整数/≤0 回退 72） | 补推年龄上限（按 Outbox `AddTime`）；只可收紧 |

### 5.7 Outbox 表与清理改动（POS）

| 项 | 改动 |
|---|---|
| `KdsOutbox` DDL | **不变**（`Status` tinyint 直接存 4；无新列/新索引） |
| 状态常量 | 加 `OutboxSkipped = 4`（`KdsOutboxSender` 内部常量） |
| 到期查询 | 不变（`Status IN (0,2)`） |
| 清理 | `CleanupHistory`：`DELETE FROM KdsOutbox WHERE Status IN (1,4) AND AddTime < :cutoff` |
| 发送器主循环 | 加 §5.1 甄别前处理 + §5.2 顺序 + §5.5 探测/救援；`SendRow` 的 404 分支改 `Status=4` |
| `KdsPusher` | `FindPending` 复用的 `WHERE … Status IN (0,2)` 收紧为 `AND RetryCount = 0 AND LastHttpStatus IS NULL`；`MarkSuccess` 后不再有可复用行（`Status=1`） |
| 配置 | `KdsConfig` 加 2 键 + 解析/封顶（沿用 `ParseInt` 风格） |

### 5.8 POS 侧验收点（联调/单测）

1. 停机 20 分钟后恢复：全部积压行在 8.5 分钟内已 `Status=3` → 回线探测成功 → 批量置 0 → 甄别：
   - 期间已结账/已全划单且从未送达的订单 → `Status=4`（`SKIP:OrderSettled` / `SKIP:OrderAllDispatched`），KDS 无该单；
   - 期间未终态订单 → 按 `AddTime` 升序整单投递，KDS 建单/加菜/退菜末态与 POS 一致。
2. 同单 3 行（Create/Update/Remove）不同退避时间：Remove 到期而 Create 未到期 → Remove 顺延；Create 成功后 Update→Remove 依次送达；KDS 无 `ORDER_NOT_FOUND`。
3. KDS 已收单后停机，期间 `Order.Cancel`：恢复后 `Order.Cancel` 投递成功，KDS 卡片消失；该单其它待推非收敛项为 `Status=4 SKIP:OrderTerminalNoop`。
4. KDS 停 80h：全部积压行 `SKIP:BackfillMaxAge`（Status=4），无任何入站请求。
5. KDS 返回 404：对应行 `Status=4 SKIP:KdsOrderNotFound`；死信计数不增加。
6. `Status=2` 行期间有加菜：原行报文不变，新 `Order.Update` 新 `EventId` 新行；重试后 KDS 不丢菜。
7. 真机/日志核对：每条跳过行有 `LastError='SKIP:*'`、每批一条汇总日志；`Status=4` 行 30 天后被清理；`CleanupHistory` 不误删 0/2/3。
8. 双引擎：SQL Server 与 SQLite（若门店用）两条 SQL 路径结果一致（甄别查询、救援更新）。

---

## 6. KDS 侧改动

### 6.1 保留的兜底（不新增，维持现状）

| 机制 | 现有行为 | 地位 |
|---|---|---|
| `Order.Update` / `Item.Remove` / `Order.Rename` / `Order.Cancel` / 标记类 / `Item.*` 对「不存在或已归档」订单 | `404 ORDER_NOT_FOUND`（`FindActiveOrderAsync` 排除 `Archived`） | 第二道保险（评审结论 4） |
| `EventId` 幂等（`EventLog` 30 天；重复返回首次结果 `200`） | 已实现 | 补推重放不重复生效的根基 |
| `Order.Create` 同单号未归档、新 `EventId` | `400 VALIDATION_FAILED`（`PosOrderNoAlreadyExists`） | 防重复建单（文案与实现差异见 §8 C2） |
| 归档后订单 | 文档口径：迟到事件 → `ORDER_NOT_FOUND`（B15） | 归档 MOVE 落地后继续适用 |

### 6.2 必做增强（E1 / E2；实现卡落地，不改错误码）

**E1 `Order.Create` 命中主库已归档同单号 → 404 `ORDER_NOT_FOUND`（Reason `OrderArchived`）**

- 位置：`PosEventService.ProcessCreateAsync`，替换现 `orderExists` 查询（`PosEventService.cs:346-361`）。
- 逻辑：按 `!IsDeleted && PosOrderNo == posOrderNo` 取主库任意状态订单（**不再排除 `Archived`**）：
  - 命中且 `OrderStatus == Archived` → `Fail(ApiError.From(ErrorCode.OrderNotFound, "OrderArchived"))`（HTTP 404；`HandleAsync` 自动入队一条 `Error` 回执）。
  - 命中且非归档 → 维持现状 `400 VALIDATION_FAILED` `PosOrderNoAlreadyExists`（或按 §8 C2 裁决改）。
  - 未命中 → 继续建单。
- 理由：现状 `orderExists` 排除 `Archived` 后直接插入，撞 `UX_OrderHeader_Store_PosNo` → `DbUpdateException` 未捕获 → `500 INTERNAL_ERROR`（`PosEndpoints` 无 try/catch）；且 `ORDER_NOT_FOUND` 让 POS 走终态归置（`Status=4`）。
- 不改表/索引；不查归档卷。

**E2 `Order.Create` 超龄拒收 → 404 `ORDER_NOT_FOUND`（Reason `OrderTooOld`）**

- 位置：`PosEventService.ProcessCreateAsync`，在 `EventId` 幂等查重之后、任何业务写之前（解析出 `orderCreateTime` 后，参考 `PosEventService.cs:312`）。
- 逻辑：`if (now - orderCreateTime > TimeSpan.FromHours(96)) return Fail(ErrorCode.OrderNotFound, "OrderTooOld");`（`now` 为 Master 接收时刻；比较用绝对时间，不受时区偏移影响）。
- 效果：不建单、不落 `OrderHeader`/`OrderDetail`/`OrderTableRel`/`OperationLog`；`HandleAsync` 自动入队 `Error` 回执；POS 按 §5.4 置 `Status=4`。
- 理由：归档 MOVE 落地后主库无行、无法判「历史重放 vs 新单同号复用」；用下单时间 96h 兜底（= 契约 72h + 24h 宽容），同时覆盖「运维绕过 POS 甄别强推」与「`EventLog` 30 天清空后重放同 `EventId`」两条风险路径。
- 仅作用于 `Order.Create`；`Order.Update` 等对不存在/归档单已经 404，无需再判。

### 6.3 明确不做（否决项，写死防止实现自行加）

| 不做 | 理由 |
|---|---|
| 「营业日外订单一律拒收」（`BusinessDate < 当前营业日 → 拒`） | 误杀跨营业日未完成慢单（§2.14 默认 `MarkOnly` 保留、可继续划单）；与 R4 冲突 |
| 写路径 `ATTACH`/查询归档卷判断历史单 | 每事件挂卷/查卷代价大；归档 MOVE 未落地；E2 已覆盖 |
| 新增错误码（如 `ORDER_ARCHIVED`/`ORDER_TOO_OLD`） | 错误码只增不改（红线 3），但本次无需增：复用 `ORDER_NOT_FOUND` + `Reason` 即可闭合 POS 处理 |
| 新增入站事件 / 字段 / schema 变更 | 报文零变更，`ProtocolVersion=1.0` 不变 |
| 新增 KDS `StoreConfig` 配置列（补推上限可配） | 语义由 KDS 定死（评审结论 2）；常量即可 |
| KDS 侧「补推白名单/黑名单 PosSource」 | 无此需求；单店 `StoreId` 强校验已有 |

### 6.4 变更清单（只列不改；PM 排卡）

| # | 文件 / 位置 | 变更点 | 关联 |
|---|---|---|---|
| 1 | `docs/POS-对接契约.md` | 版本 `v1` → `v1.1`；新增 **§9 补推甄别（Backfill Screening）**（本卡已写入，见该文件） | D12 |
| 2 | `docs/Prd/KDS-08-接口契约.md` §10.3 `Order.Create` 幂等语义行 | 追加：「同 `PosOrderNo` 已归档（`OrderStatus=Archived`）→ `404 ORDER_NOT_FOUND`（`Reason=OrderArchived`）；`OrderCreateTime` 早于接收时刻 96h → `404 ORDER_NOT_FOUND`（`Reason=OrderTooOld`）」 | E1/E2 |
| 3 | `docs/Prd/KDS-08-接口契约.md` §10.6 `ORDER_NOT_FOUND` 行 | 处理建议补：「POS 补推场景视为终态信号，终止重试（`KdsOutbox.Status=4`）」；不新增错误码 | D4/E1/E2 |
| 4 | `docs/Prd/KDS-08-接口契约.md` §10.3 入站处理要求 | 增一条「补推/重放顺序」：同 `PosOrderNo` 事件须按 POS 侧入队顺序到达 | D8 |
| 5 | `docs/Prd/KDS-03-状态机与营业日规则.md` §2.13.2 / §2.13.6 | 规则 2 口径落实为「`BusinessDate` 按 `OrderCreateTime` 计算」；§2.13.6 边界用例加「06:00 前后补推归原营业日」 | E3 |
| 6 | `docs/Prd/KDS-00-版本记录.md` | 追加一行（版本号由 PM 定）：补推甄别契约 v1.0 + 08/03 联动 + E1/E2/E3 | 流程 |
| 7 | `docs/Prd/KDS-07-数据库与数据字典.md` §9.3 / §9.13 | 无需改字段（`BusinessDate` 说明已是 `OrderCreateTime`，E3 是代码对齐文档）；可选：§9.14.1「幂等窗口 7 天」旁注补一句「补推上限 72h < 7 天/30 天，重放必命中 `EventLog` 幂等」 | D5 |
| 8 | `docs/Prd/schema/*.json` | **不改** | D12 |

### 6.5 KDS 侧验收点（实现卡 & tester）

1. `Order.Create` 命中主库 `Archived` 行（构造：置 `OrderStatus=Archived`，新 `EventId`）→ `404 ORDER_NOT_FOUND`，`Message/Reason` 含 `OrderArchived`；不新增订单、不 500。
2. `Order.Create` 的 `OrderCreateTime = now − 97h` → `404`，Reason `OrderTooOld`、库中无新订单；`now − 95h` → 正常建单（96h 边界：恰好 96h 归拒收侧，`>` 才拒，写死）。
3. `Order.Create` 同 `EventId` 重复投递（含归档/超龄场景）→ 先命中幂等返回首次结果（`200`/原错误），不因 E1/E2 改写幂等结果。
4. `Order.Update`/`Item.Remove`/`Order.Cancel` 对归档或不存在单 → 既 `404 ORDER_NOT_FOUND` 不变。
5. 跨营业日：`BusinessDate`（及 `MealPeriod`）按 `OrderCreateTime` 归属（E3 落地后单测：05:59:59 归前一日、06:00:00 归新营业日、23:50 下单次日补推仍归前一日）；E3 未落地前该用例标记为已知偏差（§7 第 1/2 条）。
6. 失败路径均入队 `Error` 回执（既有 `TryEnqueueErrorReceiptAsync`），且 `Error` 回执中 `ErrorCode=ORDER_NOT_FOUND`、`Payload.EventId` 为原事件 `EventId`。
7. 既有 Api 全量测试不回归（`Order.Create` 既有 `PosOrderNoAlreadyExists` 测试不变）。

---

## 7. 边界用例表（每条：输入 → 期望 → 合法/非法；★ = 最容易实现跑偏）

| # | 输入 / 场景 | 期望（POS 甄别 → Outbox 归宿 → KDS 行为） | 合法/非法 |
|:-:|---|---|---|
| 1 ★ | **跨营业日补推**：门店 06:00 营业日；KDS 22:00 停机至次日 08:00；订单 23:00 下单，未结账、仍有未划单明细，`Create` 仍在 Outbox（`AddTime`=23:00，距今 9h） | `Active` + `hasKdsSeen=false` + `9h≤72h` → **R4 整单有序投递**；KDS 建单、三屏可见；`BusinessDate` 应为下单日（E3；**当前 KDS 按 `ReceivedAt` 记次日 —— 违约，须 E3 修**），`MealPeriod` 同时段快照 | 合法（E3 落地后）；当前实现归日错误 |
| 2 ★ | **营业日边界（夜宵跨零点）**：订单 `05:55:00` 下单（属营业日 D），`06:20` KDS 恢复补推；另一单 `06:00:00` 整点下单（属 D+1） | `05:55` 单 `BusinessDate=D`（左闭右开 `[D 06:00, D+1 06:00)`，`05:59:59` 属 D）；`06:00:00` 单 `BusinessDate=D+1`；两单都由 R4 投递（未终态、74h/71h 内） | 合法；KDS 按 `ReceivedAt` 归日则两单都错 → 违约（E3） |
| 3 | **进行中慢单**：下单 20h 前、未结账、未全划单，`AddTime`=20h 前（KDS 停机 1 天） | `Active`、`20h≤72h` → R4 投递；KDS 接受，跨日标记按 §2.14 正常显示 | 合法 |
| 4 ★ | **已结账快单**：KDS 停机期间下单 5 分钟后结账并迁 `HisOrderInfo`，POS 从未送达该单（`hasKdsSeen=false`） | `OrderSettled` + 未见 → **R2 整单跳过** → 全部行 `Status=4`、`SKIP:OrderSettled`；KDS 无该单、无报错 | 合法（快餐「先结账后出餐」的冲突见 §8 C4） |
| 5 ★ | **部分明细已终态**：订单未终态（line1 已划单、line2 未划），Outbox 含 `Order.Create`（两行）与一条针对已退净行的 `Item.Remove` | `Active` → **R4 不按行剔除**：`Create` 两行原样投递、`Item.Remove` 照投；line1 在 KDS 重现为待制作（已知代价）；不得把 `Lines` 剔成空数组（schema `minItems=1`） | 合法（按行剔除=非法） |
| 6 ★ | **KDS 已见 + 停机期间整单取消**：KDS 先收 `Order.Create` 成功（`Status=1`）→ 停机 → POS `Order.Cancel` 待推 | `OrderCancelled` + `hasKdsSeen=true` → **R3**：`Order.Cancel` ∈ 收敛集 → 投递，KDS 卡片清掉；同单其它待推非收敛事件 → `Status=4 SKIP:OrderTerminalNoop` | 合法；**一刀切「终态整单跳过」= 非法**（KDS 残留已取消卡，见 §8 C1） |
| 7 | **KDS 已见 + 停机期间加菜并结账**：`Order.Update`（新行）待推，期间订单结账 | `OrderSettled` + 已见 → R3：`Order.Update` 不在收敛集 → `Status=4 SKIP:OrderTerminalNoop`；KDS 不回加已结账单的菜 | 合法 |
| 8 | **订单已消亡**：POS `OrderInfo` 与 `HisOrderInfo` 均无该 `PosOrderNo`（已日结清理） | `OrderGone`：未见 → R2 skip `SKIP:OrderGone`；已见 → R3（收敛事件投递，KDS 404 → `Status=4 SKIP:KdsOrderNotFound`） | 合法 |
| 9 ★ | **死信超限**：KDS 停机 15 分钟，网络类失败 8 次 → `Status=3`（无待发行） | 回线探测 `GET {Host}/` 成功 → 连接类死信批量重置 0 → 甄别：未终态且 `≤72h` → 投递；终态/超龄 → `Status=4`；`Status=3` 永不自动直投、**不得**把连接类死信留而不救 | 合法；不救援=违约（无补推） |
| 10 | **4xx 永久死信**：KDS 回 `400 VALIDATION_FAILED` → `Status=3` | 不自动复活；人工重放前先过甄别（终态/超龄 → 4；否则重投仍 4xx → 回 3） | 合法 |
| 11 ★ | **幂等窗口 7 天 / 30 天**：同 `EventId` 在恢复后重放（72h 内）；或极端 8 天前死信被强推 | 72h 上限 < `EventLog` 30d / POS `Status=1` 30d / KDS 回执 Outbox 幂等键 7d → 重放必命中 `EventLog`：`200` 返回首次结果（`DUPLICATE_EVENT`/原结果），不重复建单/退菜；POS 置 `Status=1`。**非法**：重新生成 `EventId` 或改 `PayloadJson` 重放（重复生效） | 合法（同 EventId 不改报文）；重新生成 EventId=非法 |
| 12 ★ | **超 72h 强推**：运维把 10 天前 `Status=3` 行直接改 `Status=0` 绕过甄别 | POS R1 仍拦（`AddTime >72h` → `Status=4 SKIP:BackfillMaxAge`）；即便绕过 POS 甄别，KDS E2 以 `OrderCreateTime` 早于 96h 拒收 `Order.Create`（`404 ORDER_NOT_FOUND` `Reason=OrderTooOld`）；`Update/Remove` 对归档/不存在单 → `404` | 非法（违约）；双侧拦截 |
| 13 ★ | **序列重放**：KDS 从未见过该单，同单 `Order.Create` → `Order.Update` → `Item.Remove` 三行待推（退避时间不同） | 修 §5.2 后按 `AddTime ASC` 投递 Create→Update→Remove → KDS 建单→加菜→退菜，末态与 POS 一致 | 合法；**现状乱序非法**（Remove 先到 → 404 → 事件丢） |
| 14 ★ | **同 `EventId` 改报文**：`Order.Create` 已尝试投递但响应超时（`Status=2, RetryCount≥1`），期间 POS 加菜复用同一行改 `PayloadJson` 并沿用 `EventId` | KDS 对已受理的 `EventId` 返回首次结果（旧报文）→ 新菜丢失。契约：尝试过的行不得复用（§5.3），新增量新 `EventId` 新行 | 非法（POS 现状需改） |
| 15 ★ | **归档单号重放**：主库存在 `OrderStatus=Archived` 的同 `PosOrderNo`，POS 用**新 `EventId`** 再发 `Order.Create` | KDS 应 `404 ORDER_NOT_FOUND`（`Reason=OrderArchived`），不新建、不合并、不 500；POS → `Status=4 SKIP:KdsOrderNotFound` | 合法请求；**现状 500 = 违约**（E1） |
| 16 | **同单号未归档、新 `EventId` 再发 `Order.Create`** | 现状 KDS `400 VALIDATION_FAILED` `PosOrderNoAlreadyExists`；契约文本写「合并/更新」→ 见 §8 C2。POS 侧要求：不得重发不同 `EventId` 的 `Order.Create`（加菜走 `Order.Update`，B13） | POS 侧非法；KDS 文案待裁（C2） |
| 17 | **`Kds:BackfillMaxAgeHours` 调参**：设为 `12` → 13h 前的未终态慢单；设为 `200` | 12h：13h 单 R1 跳过 `SKIP:BackfillMaxAge`（合法收紧）；200：无效，按 72 封顶（非法放大） | 收紧合法；放大非法 |
| 18 | **POS 漏筛的旧单**：POS 未启用甄别/旧版本，把已归档单的 `Order.Update` 投给 KDS | KDS `404 ORDER_NOT_FOUND`；POS 改后置 `Status=4 SKIP:KdsOrderNotFound`（非死信、不重试）；KDS 另入队一条 `Error` 回执，POS 2xx 忽略（B9） | 合法（第二道保险生效） |
| 19 | **同单跨批（BatchSize=20）**：同单 25 行待推 | 每批都须保证同单内 `AddTime` 升序；未被带出的后序行不得越过前序投递 | 合法（跳序非法） |

---

## 8. 未决问题（需 PM / 用户拍板；发现冲突处，不擅自推翻已定结论）

| # | 冲突 / 问题 | 备选 | 建议 |
|:-:|---|---|---|
| **C1** | **与评审结论 3 字面冲突**：结论写「订单已终态 → 整单事件序列跳过」；但订单终态且 **KDS 停机前已收到过该单** 时，一刀切跳过会让 KDS 上已显示卡片永不收敛（停机期间整单取消/退菜/报损全丢，屏上仍挂已取消的菜） | (a) **本方案**：加 `hasKdsSeen` 修正——未见 → 整单跳过；已见 → 只补收敛集 `{Order.Cancel, Item.Remove, Item.Void}`，其余 `SKIP:OrderTerminalNoop`；(b) 严格按结论 3：终态一律跳过（KDS 残留靠跨日清理/人工清理） | 建议 **(a)**：不推翻「主责在 POS / 状态甄别为主」，只补边界；(b) 会在「KDS 先收单→停机→期间取消」这个最常见组合下留脏屏。若 PM 选 (b)，需同时在 §3.4 删 R3 并接受该残留 |
| **C2** | **契约文案 vs 实现冲突（既有）**：`KDS-08` §10.3 与确认清单 B13 回复写「同 `PosOrderNo` 且未归档 → 合并/更新而非新建」；实际代码 `Order.Create` 对未归档同单号（新 `EventId`）返回 `400 VALIDATION_FAILED` `PosOrderNoAlreadyExists`（`PosOrderCreateTests:174` 锁定），**不合并** | (a) 以实现为准：更新 08 §10.3 + B13 口径为「拒绝（`PosOrderNoAlreadyExists`），加菜一律 `Order.Update`」；(b) 按文案排卡实现合并（成本高、与 D13/`Order.Update` 语义重叠） | 建议 **(a)**：POS 本来就用 `Order.Update` 加菜（B13 已确认）；本契约 §5.3 也禁止重发不同 `EventId` 的 `Order.Create`。E1 与 (a) 一致：归档 → 404、未归档 → 400 |
| **C3** | **`BusinessDate` 计算基准冲突（既有代码 vs PRD）**：PRD §2.13.2 规则 2 与 07 §9.3 写「按 `OrderCreateTime` 计算并落库快照」；现状 `PosEventService.cs:414` 按 `ReceivedAt`（`writtenAt`）计算，且 `MealPeriod` 未在 `Order.Create` 落值 | (a) **E3**：排卡把 `BusinessDate`/`MealPeriod` 改为按 `OrderCreateTime`（含边界单测）；(b) 改 PRD 口径为按接收时刻（会导致跨零点/停机补推归错日，报表对不上，不建议） | 建议 **(a)**：补推场景下（06:00 前后、跨零点）按接收时刻归日会直接把昨天的单记进今天日报，且与「按`OrderCreateTime` 归属」的 §2.13 硬规则矛盾 |
| **C4** | **快餐「先结账后出餐」 vs 「已结账=终态跳过」**：B15 写「快餐结账后 KDS 保留订单展示（不随 POS 归档而清）」；而本契约把「已结账且 KDS 未见」的补推单整单跳过。若门店是先买单后出餐，KDS 停机期间大量已结账订单会被跳过 → KDS 不再显示（需 POS 本地小票/离线流程兜底） | (a) 维持「已结账=终态」：KDS 停机期间的先结账单由 POS 本地出票/手工流程兜底，恢复后不补（补了反而重复做）；(b) 快餐类门店（按 `OrderType`/门店参数）例外：已结账但仍有未划单明细 → 按 `Active` 投递 | 建议 **(a)**：KDS 停机期间单已收银并出餐，恢复后重放会二次制作；B15 的「保留展示」只针对 **KDS 已收到的单**，不适用于补推。若快餐门店要求 (b)，需另立门店级开关（会引入语义可配，违反 D6），建议谨慎 |
| **C5** | **回线自动救援是否纳入 POS 本期实现**：长停机后行全部 `Status=3` 且现状没有任何补推路径；本契约 §5.5 要求自动探测+救援 | (a) 纳入（自动救援 + 人工重放共用甄别）；(b) 仅人工重放（运维手动重置），自动救援下一期 | 建议 **(a)**：否则「长停机后补推」必须有人值守改库，与评审背景不符；实现量小（一条探测 + 一条 `UPDATE` + 复用 §5.1） |
| **C6** | **`Kds:BackfillScreenEnabled` 是否需要**：评审结论 2 说语义不下放配置；本文仍留一个总开关默认 `1` | (a) 保留（仅排障回退）；(b) 去掉开关，永远启用 | 建议 **(a)**：旧 KDS（未升级）遇到被跳过场景无感知，不需要回退；开关只在「POS 升级先于 KDS 且现场要 100% 保持旧行为」时用，默认 `1` 不影响口径 |
| **C7** | 任务卡事件名笔误：卡面写 `Order.Remove`；契约无此事件（订单取消 `Order.Cancel`、退菜 `Item.Remove`） | 按契约事件名落地 | 无需拍板，本文件已统一为 `Order.Cancel` / `Item.Remove`；PRD/契约无需为笔误改动 |

---

## 9. 变更记录

- `2026-12-21` architect（卡 `t_643832b0`，基线 `16810b9`）建立本契约附录：`docs/POS-补推甄别契约.md` + `docs/POS-对接契约.md` 升 v1.1 增 §9。只改 `docs/` 下两份契约文件 + journal，未改 `src/`、`docs/Prd/`、`docs/Prd/schema/`、DDL、原型。决策 D1–D12、甄别语义 §3（R1–R4、`Status=4`、72h/96h）、POS 要求 §5、KDS 改动 §6（E1/E2/E3 与变更清单）、边界用例 19 条 §7、待裁决 C1–C7 §8。
