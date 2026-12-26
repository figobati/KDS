# 报表子系统架构方案（B-04 日报 / B-05 区间 / B-06 明细 + L3 聚合器）

> **卡**：t_8345c8a9（architect 架构方案卡）· **分支** `wt/t_8345c8a9`（基于 `main c52ddc5`）
> **产出**：本文件。**本卡只出方案 + 接口契约 + 边界用例**，不改 `src/`、`docs/Prd/`、`schema/`、两份 DDL、原型、语言包 json；实施由 PM 拆卡后按本文执行。
> **输入真值顺序**（冲突时按此裁决）：卡面「已落地（不要重做、不要推翻）」→ PRD `KDS-10 §13.6.3 / §13.6.7 / §13.6.8`、`KDS-03 §2.13.1a / §2.13.3 / §2.13.4`、`KDS-07 §9.22 / §9.23`、`KDS-11 §14.1.6`、`KDS-UI清单 §4.3 / §4.4` → 本方案 §1 口径裁决 → 已合并代码（`AdminOverviewService` / `OverviewContracts` / `DailyStoreStat` / `DailyDimStat` / `OrderDetail` / `OrderHeader` / `OrderDetailStageLog` / `StoreConfig` / `AdminPermission.ViewReports`）。
> **代码现状（已核对 2026-12-27 / main `c52ddc5`）**：`DailyStoreStat` / `DailyDimStat` 两表 + 实体 + EF Configuration + 3 个索引已建；`OrderDetail` 报表字段齐全；`GET /api/Admin/overview`（B-03，`AdminOverviewService`）已合并、**只读 L3、当前无人写入**；`AdminPermission.ViewReports`（P04）已定义且 Owner/Manager/Viewer 三角色都有。**仓库无任何聚合器 / 报表服务 / 报表端点 / `IMemoryCache` 注册 / 归档卷实现**（`grep Aggregat|Reports/|AddMemoryCache` 0 命中）。
> **范围**：L3 聚合器（写 `DailyStoreStat` / `DailyDimStat`，含今日滚动行）+ B-04/B-05 聚合报表端点 + B-06 五类明细端点（含 `export=csv`）+ 报表快照（`IMemoryCache`）+ 对比口径 + 归档卷数据源抽象（**只留接口**）+ 三页 UI 契约 + 多语言 key + 边界用例。**7 列 DDL 增量 + 1 索引增量**（§3.3），其余全部复用既有列。

---

## 0. 方案摘要

1. **聚合器唯一口径**：新增纯函数 `ReportStatBuilder.Build(ReportDayInput) → ReportDayStat`（0 IO，无数据库依赖）——「从一天的 `OrderDetail` + `OrderHeader` + `OrderDetailStageLog` 算一次 `DailyStoreStat` + `DailyDimStat` 全套」。**三条路都调它**：① 当日实时算（B-04/B-05 查今天）；② T+1 收口写 L3；③ 今日滚动行（给只读 L3 的 B-03）。禁止任何报表查询自己写第二套 SUM。
2. **触发策略 = 「按营业日全量重算 + 覆盖写」，不做增量累加**：`ReportAggregationHostedService`（`BackgroundService`，每 60s 一拍，复用 `SoldOutExpiryHostedService` 的 `EmitOnceAsync(now)` 可测模式）执行 6 条触发：**T0** 今日滚动行（每 5 分钟，供 B-03）· **T1** T+1 收口（**营业日结束后 +30 分钟**，PRD 03 §2.13.4，不再用 `StatAggregateHour=3` 固定钟点）· **T2** 读时补齐（历史日缺 L3 行但明细有数 → 同步补算）· **T3** 脏日重算（写路径改动 `BusinessDate < today` 的明细 → `ReportDirtyTracker.Mark`，下一拍重算该日）· **T4** 每日对账重算（兜底进程重启丢脏标记）· **T5** 首次/升级回填（`CalcVersion` 或缺口）。幂等靠唯一键 upsert + 维度行「先删后插」单事务 + 进程内 `SemaphoreSlim(1,1)` 串行。
3. **分界与一致性**：「**当日（`StatDate == today`）实时算**（同 builder，内存里拿到与 L3 行同构的结果，不读今日 L3）；**历史（`< today`）读 L3**（缺行 → T2 补齐后读）」。跨日窗口在内存合并。`DailyStoreStat.CreatedAt` 改为「最近一次重算时刻」（T4 脏检测依赖）。
4. **聚合报表端点合并为一个**：`GET /api/Admin/Reports/Summary?range=today|prev|5d|7d|30d|3m|custom&date=&from=&to=&mealPeriod=`（B-04 日报 = `range=today/prev` 或 `custom` 单日；B-05 区间 = 其余 token；`Mode=SingleDay|Range` 由解析后跨度派生）。PRD 08 里登记的 `Reports/Daily` / `Reports/Dashboard` 由本端点与 B-03 `/api/Admin/overview` 吸收（§15 文档联动）。
5. **明细端点**：`GET /api/Admin/Reports/Details?type=Cancel|Remind|Timeout|Void|All&range=|from=&to=&mealPeriod=&keyword=&page=&pageSize=&export=csv`。`Summary` 是全量筛选的 `COUNT/SUM`（非当前页）并按（type×筛选）缓存 5 分钟；`Seq = (page−1)×pageSize + i + 1` 服务端连续；`export=csv` 全量、UTF-8 BOM、不分页。读走 Dapper 原文 SQL + provider 分页子句（沿用 `SoldOutAdminService` 写法），SQLite 下 decimal 一律 `CAST(... AS REAL)`。
6. **快照**：`IMemoryCache`，**slot key = `rpt:{storeId}:{from:yyyyMMdd}:{to:yyyyMMdd}:{meal|All}`**，TTL 5 分钟（绝对过期）；slot 内 `DataUpdatedAt` = slot 生成时刻（秒级）；Summary 结果与全部 Details 结果（按附加筛选键）都挂在 slot 下 → 同一页所有查询同一个 `DataUpdatedAt`、翻页 `Summary` 不变。失效只靠 TTL + 首次访问同步生成；**不落库**。
7. **对比口径**：单日比「前 7 个营业日同餐别**日均**」（分母 `CompareDivisorMode`：`EffectiveDays` 默认 = 前 7 个营业日中实际有数据的天数；`FixedSeven` = 7）；区间比「上一个等长营业日区间**合计**」（`CompareDivisor=1`）；新店（`to − FirstBusinessDate < 2` 天）→ `Comparable=false` `NotComparableReason=NewStore`；同餐别基准同源（选午餐 → 基准也只取午餐，走 `MealPeriod` 维度行）。
8. **数据层只补缺**：`DailyStoreStat` **+3 列**（`DoneCount` / `CancelledAmountCount` / `VoidAmountCount`）、`DailyDimStat` **+4 列**（`DoneCount` / `CancelledAmountCount` / `VoidAmountCount` / `P50ElapsedSeconds`）；`DailyDimStat.Dimension` **新增 2 个取值** `ItemMealPeriod` / `HourMealPeriod`（让「餐别筛选」下的四榜单与时段分布也能读 L3，PRD §9.23 的 8 种 → 10 种）；`OrderDetail` **+1 索引**（可选，见 §3.3，T4 用不到也可砍）。**不新增表、不改既有列类型、不新增 ErrorCode**（错误一律 `400 VALIDATION_FAILED` + `Reason`）。

---

## 1. 现状核对与口径冲突裁决（本方案一次收口）

| # | 现状（出处） | 冲突 / 缺口 | 本方案裁决 |
|---|---|---|---|
| **C1** | PRD 10 §13.6.3「每日 **03:00** 聚合前一日数据（T+1），聚合成功后才允许 04:00 清理」；PRD 03 §2.13.4「**营业日结束后 + 30 分钟**（如 06:30）聚合上一个营业日；原 03:00 是错的；`CleanupHour=4` 同理作废」 | 两处时钟口径直接打架；默认 `BusinessDayStartHour=6` 下 03:00 还在营业日中（`BusinessDateOf` 仍是前一营业日） | **以 PRD 03 §2.13.4 为准**：T+1 触发 = 营业日边界 + 30 分钟（`today` 切换后 `now − todayStart ≥ 30min`）。`StoreConfig.StatAggregateHour` 保留列、**本期不参与触发**（Q1 请 PM 在 PRD 10 §13.6.3 补一句指向 §2.13.4） |
| **C2** | PRD 07 §9.22「`SkipDoneCount / DoneCount` = 越级完成率」；表里**没有 `DoneCount` 列**；`CancelledAmount` / `VoidAmount` 是 `NOT NULL DEFAULT 0`，**无法区分「金额缺失」与「金额为 0」**（PRD §13.6.7 要求缺失显示「—」不显示 0） | 产品要的 3 个分母/语义在 L3 上算不出来 | 加列：`DailyStoreStat` + `DoneCount` / `CancelledAmountCount` / `VoidAmountCount`；`DailyDimStat` 同 3 列 + `P50ElapsedSeconds`（餐别筛选下的 P50）→ §3.3 两份 DDL 增量 + EF 迁移 |
| **C3** | `DailyDimStat` 的 `Item` 维度 DimKey 只有 `{DishItemId}`、`Hour` 只有 `HH`（PRD 07 §9.23）；而四榜单要按**餐别筛选**（选午餐 → 榜单只算午餐），时段分布也要随餐别筛选（PRD §13.6.8 ③「基准同源」） | 「历史读 L3」在餐别筛选下拿不到数（要么回去扫明细 = 违反 §13.6.4 硬规则，要么前端造假） | `Dimension` 枚举**新增 2 个取值**：`ItemMealPeriod`（`{DishItemId}#{MealPeriod}`）、`HourMealPeriod`（`{HH}#{MealPeriod}`），同一次扫描里与 `Item` / `Hour` 一起产出（同一聚合器 → 不会漂）。8 种 → **10 种**；表结构零改动（`Dimension` 是 `nvarchar(32)` 字符串）。不批准时的退化方案见 Q2 |
| **C4** | B-03 `/api/Admin/overview` 只读 `DailyStoreStat` / `DailyDimStat`（已合并）；T+1 聚合意味着**今天没有 L3 行** → 概览「今日」整页 `--` | 概览看板 B-03 的「核心缺口」是「今日也读 L3」 | 聚合器加 **T0 今日滚动行**：每 5 分钟（`Kds:Reports:RollingSeconds`，默认 300s）用同一 builder 重算并 upsert 今日行 → B-03 零改动即得真数。**报表端点对今日仍按 PRD「当日实时算」**（不读滚动行），两者同一 builder，差异只有「数据时点 ≤ 1 拍」（§4.6） |
| **C5** | UI 清单 §4.3 线框第三张榜写「**易报损菜品**」；PRD §13.6.8 ⑤ 与卡面写四榜 = **退单 / 催单 / 易超时 / 热销**（全按份数） | 榜单张数/名称不一致 | **以 PRD §13.6.8 ⑤ 四榜为准**（`Cancelled` / `Remind` / `Timeout` / `Hot`）；「报损品项榜」不做（Q3）。UI 线框第三张画「易超时菜品」 |
| **C6** | UI 清单 §2 表：B-04「报表 · 日报」、B-05「报表 · 区间」——**同 B-04，换时间控件**；卡面要 Daily + Range 两端点或合并 | 两屏一页、还是两端点 | **合并**：一个页面 `reports` + 一个端点 `Summary`（`range` token 区分）；时间控件 7 个按钮 `[昨日][今天][最近5日][最近7日][最近30日][最近3月][选择日期]`（同时覆盖 B-04 与 B-05 的形态）|
| **C7** | PRD 08 §10 端点表已登记 `GET /api/Admin/Reports/Daily?from=&to=&dim=`、`GET /api/Admin/Reports/Dashboard`、`GET /api/Admin/Reports/Details?...`；卡面写 `Reports/Daily` + `Reports/Range` | 三套命名 | 聚合 = `GET /api/Admin/Reports/Summary`（吸收 `Daily` 的 `from/to` 语义与 `Dashboard` 的四榜）；`dim` 参数**不采用**（本报表的维度块是固定的：四榜+时段+餐段）；`Details` 沿用 PRD 08 名称。PRD 08 需补行（§15） |
| **C8** | 语言包现存 `adm.report.col.businessDate` = “营业日”、`adm.report.newStoreHint` = “新店开业不足 3 天，暂不提供同比” | 与「UI 禁止出现『营业日/营业月』字样」「文案是『数据不足，暂无对比』（不是『同比』）」两条硬规则冲突 | 两键**改值**（`日期` / `数据不足，暂无对比`）+ 新增 §12 的 key；`adm.report.dim.*` 5 键本期不用、**保留不删** |
| **C9** | `GET /api/Admin/overview` 注册时**没有挂 `AdminEndpointPolicy`**（`KdsEndpoints.cs:150`）；`AdminAuthMiddleware` 注释：无元数据 = 不校验会话/权限；PRD 08 §10 注「terminals/stations/tables/dishes/overview 暂不锁读（Kds.App SetupWindow 探活依赖）」 | 卡面要求读端点按 `AdminAccessGate` 挂 `RequireAdminPermission(ViewReports)` | **新 3 个报表端点全部挂 `RequireAdminPermission(AdminPermission.ViewReports)`**（401/403 语义由中间件给出）；`overview` 是否补挂留给 PM（补挂要同步改既有 `AdminOverviewTests` 的 host 登录，见 Q4）；`terminals|stations|tables|dishes` 不动 |
| **C10** | PRD 07 §9.22 `OutputQty` 口径写「按划单事件累计：`OperationLog` 中 `Action=StageComplete` 的 `Qty` 合计，或按 `OrderDetailStageLog` 已完成阶段统计」 | 三阶段菜（Prep→Cook→Expo）每次推进都写一条 `StageComplete` → 按 OperationLog 累加会把一道菜算 2~3 份；且 `BumpPolicy` 已把 `ProducedAt/ProducedSeconds/IsTimeout/TimeoutSeconds` 定在「**进入 Expo 或 Done 的那一刻**」写定（`ProducedAt IS NOT NULL` 即制作完成） | **`OutputQty` = Σ(`Qty − CancelledQty`) 于 `ProducedAt IS NOT NULL` 的行**（「已出品份数」= 已写完出品四件套的份数）；`TimeoutQty` = Σ(`Qty − CancelledQty`) 于 `IsTimeout=1` 的行；`TimeoutCount` = 这些行的行数。不再用 OperationLog 累加（Q5 请 PM 改 §9.22 注） |
| **C11** | PRD 10 §13.6.7 明细表列「下单时间 `OrderDetail.OrderCreateTime`」 | `OrderDetail` 实体**没有** `OrderCreateTime` 列，它在 `OrderHeader.OrderCreateTime` | 明细查询 **JOIN `OrderHeader`**（同时取 `PosOrderNo`）；`OrderCreateTime` 口径 = 订单头的下单时间 |
| **C12** | PRD §13.6.7「退菜金额合计 = Σ Amount（退菜行）」+「KDS 不做金额计算（只存只求和）」；部分退菜行的 `Amount` 是**整行小计**（`Item.Remove` 只加 `CancelledQty`，不动 `Amount`） | 部分退/部分报损的金额只能取整行 `Amount`（不按比例折算） | **按字面只求和**：`CancelledAmount` = Σ`Amount`（`CancelledQty>0` 且 `Amount IS NOT NULL` 的行）；`VoidAmount` = Σ`Amount`（`VoidQty>0` 且 `Amount IS NOT NULL`）。**不折算**（折算=做金额计算，违规）。整行 `Amount` 计入的偏差由 POS 通过 `Order.Update` 改 `Amount` 纠正；写入 §13 边界用例 B10 |
| **C13** | 「催单份数」PRD 无展开定义（只写「催单份数合计」「`RemindCount` 是条数」） | 一份菜被催 3 次算 1 份还是 3 份？ | `RemindQty` = Σ `Qty`（`RemindCount > 0` 的行，**每行只计一次**，不乘催单次数）；`RemindCount` = Σ `RemindCount`（催单**次数**）。「「催单数」KPI 卡 = `RemindQty`（份），括号小字可加次数」 |
| **C14** | 入站 schema `Item.Remove` / `Order.Remind` 的 Payload **没有操作人字段**（`additionalProperties:false`，只有 `Reason`/`CancelledAt`/`Count` 等）；已合并实现把 `CancelBy` / `RemindBy` 写成合成值 `PosEvent:Item.Remove` / `PosEvent:Order.Remind`；`VoidBy` 同理（POS 推 = `PosEvent:Item.Void`，管理端发起/补填 = 账号名） | 报表「退菜人 / 催单人 / 报损人」三列对 POS 发起的行拿不到真人 | **不改 schema、不改已合并写入**（改=推翻）；**响应原样回传 `CancelBy`/`RemindBy`/`VoidBy`**；契约约定：**值以 `PosEvent:` 开头的合成操作人，前端渲染为 `adm.report.operator.pos`（“POS 推送”）**，管理端账号名原样显示（Q6：要不要加 POS 推送操作人字段属契约变更，另立 CR） |
| **C15** | PRD §13.6.8 ① 按钮写 `[昨天]`；PRD 03 §2.13.1a「营业日序列跳过闭店日（无 `DailyStoreStat` 记录即闭店日）」「`[近30天]` = 最近 30 个**营业日**」 | 「昨天」在闭店日跳过语义下 ≠ 日历昨天；预设窗口不是简单 `to − (N−1)` 天 | API 加 `range=prev` = **上一营业日**（`to` 之前最近的、有 L3 行的营业日）；UI 按钮文案用「**昨日**」；`5d/7d/30d` 的窗口 = 今天 + 往前 N−1 个**有 L3 行的营业日**（§5.1、§5.2） |
| **C16** | `OrderDetailStageLog` **没有 Qty 列**，且撤销不回写 `IsReverted`（全仓无任何写入点） | 档口维度（B-03 档口负荷的 `Dimension=Station`）的「产量」只能从 StageLog 推 | `Station` / `StationStage` / `ItemStation` 维度 = 按 `OrderDetailStageLog`（`ExitReason='StageComplete'` 且 `IsReverted=0`）每行记该明细的 `Qty−CancelledQty`；**已知局限**：撤销被清（`IsReverted` 从不置位）时档口维度会轻微偏高，V1 接受（§3.2 记明） |
| **C17** | `DailyStoreStat.UndoCount / UndoRate / SumWaitBeforeBumpSeconds / CrossDayOpenCount / CrossDayClosedCount` 在已有列里；`OperationLog` 唯一带 `BusinessDate` 的索引是 `IX_OperationLog_Biz (TerminalId, BusinessDate, CreatedAt)`（前导列是 `TerminalId`，按日统计 = 索引扫不了） | 填这些字段要么全表扫 `OperationLog`（违反「禁止全表扫」），要么加索引 | **本期不产出**：`UndoCount=0 / UndoRate=0 / SumWaitBeforeBumpSeconds=null / CrossDayOpenCount=0 / CrossDayClosedCount=0`（无任何报表消费；`IsCrossDay` 现网无写入点恒 0）。Q7 是否要补 `IX_OperationLog_Biz_Action (BusinessDate, Action)` 再算 `UndoCount` |

---

## 2. 关键决策总表

| # | 决策 | 选型 | 为什么不选另一个 |
|---|---|---|---|
| **D1** | 聚合口径落点 | 新建 **`src/Kds.Api/Reporting/ReportStatBuilder.cs`**（pure static，0 IO；输入 `ReportDayInput` 记录 + 输出 `ReportDayStat` 记录）→ `ReportAggregator` 负责取数与落库映射 | 放 `Kds.Core`：Core 不引用 `Kds.Infrastructure` 实体，要再造一套镜像记录（重复）；放各报表服务：必漂（§13.6.4 明令禁止），且 B-03 的 `AdminOverviewService` 已经在读 L3，口径在 builder 里统一后三路共用。测试归属 `tests/Kds.Api.Tests`（纯单测，不起 host） |
| **D2** | 聚合触发 | **6 条触发（T0 今日滚动 / T1 T+1 收口 / T2 读时补齐 / T3 脏日重算 / T4 每日对账 / T5 回填）**，全部「**按营业日全量重算 + 覆盖写**」 | 写路径增量累加（`+=`）：退菜/报损/撤销/改价/补推任一改数都要写「反算」，一处漏算永久错且难发现；增量只省几十毫秒（1,500 行/日重算 < 50ms），不值得 |
| **D3** | 幂等与并发 | 唯一键 upsert（`UX_DailyStoreStat_Date` / `UX_DailyDimStat`）：store 行「有则改字段（保 `Uid`/`HqUploadedAt`）无则插」；dim 行 **`DELETE WHERE StoreId+StatDate` 后整批插入**，同一事务；进程内 `SemaphoreSlim(1,1)` 串行；**同一日重跑 N 次结果恒等** | 逐行 merge dim：残值风险（维度键消失后旧行残留）；跨进程锁：Master 单进程（`Kds.Api` 宿主机），无第二个写者 |
| **D4** | 当日 vs 历史 | `StatDate == today` → **实时**（builder 现算，不落库）；`StatDate < today` → **读 L3**；L3 缺行且明细有行 → T2 同步补算后读；窗口含 today 时内存合并 | 今日也读 L3 滚动行：报表与 B-03 无差，但违反 PRD §13.6.3「当日走明细实时算」字面；纯实时算全部日期：90 天窗口要扫 13.5 万明细（违反「历史走 `DailyDimStat`」与性能约束） |
| **D5** | 窗口解析 | 「**营业日序列** = `DailyStoreStat` 有行的日期 ∪ 今天」；`5d/7d/30d` = 今天 + 往前 N−1 个营业日序列日；`3m` = 当前营业月 + 前 2 营业月（连续日历，≤92 日）；`custom` = 日历连续区间（同营业月、跨度 ≤31；**任意窗口 ≤92 天**）；`prev` = 上一营业日 | 日历减 N−1 天：闭店日把日均拉低（PRD 03 §2.13.1a 举的例）；用「自然日」第二套：口径双轨 |
| **D6** | 对比 | 单日：`Baseline = Σ(前 7 个营业日同餐别) / CompareDivisor`；区间：`Baseline = Σ(上一等长营业日区间)`，`CompareDivisor=1`；`Delta=Current−Baseline`；`DeltaPercent=Delta/Baseline`（4 位，`Baseline≤0 → null`） | 用 `DeltaRate` 名字：卡面点名要 `Delta`/`DeltaPercent`/`CompareDivisor`；与 `OverviewComparisonDto.DeltaRate` 名字不同但值同义（各自独立 DTO，不改 `OverviewContracts`） |
| **D7** | 聚合端点 | **一个** `GET /api/Admin/Reports/Summary`（`range` + `date` + `from` + `to` + `mealPeriod`）；`Mode` 由解析后 `FromDate==ToDate` 派生 | 拆 `Daily` + `Range` 两端点：同一 handler 两份注册/两份校验/两份文档，收益 0；另开 `Dashboard`：与 B-03 `overview` 重复 |
| **D8** | 快照 | `IMemoryCache`（`KdsApiHost` 加 `AddMemoryCache()`，当前**未注册**）；**slot key `rpt:{storeId}:{from:yyyyMMdd}:{to:yyyyMMdd}:{meal}`**；slot 存 `DataUpdatedAt`（生成时刻，秒）；Summary 与 Details 的每个查询结果挂在 slot 下（key 前缀同 slot + 后缀）；TTL 5 分钟**绝对过期**；单飞用 `Lazy<Task<...>>` + 失败即移除 | 只缓存 Summary：明细与卡片 `DataUpdatedAt` 会差最多 5 分钟（PRD §13.6.8 ⑥ 明令同页同快照）；用 `GetOrCreateAsync` 无单飞：并发首访把 DB 打 20 遍 |
| **D9** | 明细读路径 | Dapper 原文 SQL + `db.Database.IsSqlite() ? LIMIT/OFFSET : OFFSET…FETCH`（同 `SoldOutAdminService`）；`ORDER BY` 只用 `DateOnly`/文本列（`BusinessDate`/`CancelAt`/`RemindAt`/`VoidAt`/`TimeoutSeconds`/`PosOrderNo`/`LineNo`）——**不按 `DateTimeOffset` 列排序**（SQLite 文本序陷阱，D14 前车之鉴）；SQLite 下 decimal 是 TEXT：`CancelledQty > 0` 必须 `CAST(CancelledQty AS REAL) > 0`；`keyword` `LIKE @kw ESCAPE '\'`；参数化防注入 | EF LINQ 分页：SQLite 上 `OrderBy(DateTimeOffset)` 直抛（`CallService` 踩过）；拼接 LIMIT 代替参数：注入面 |
| **D10** | 归档卷预留 | 新抽象 **`IReportDetailDataSource`**（`Main` 实现本期落地）+ `ReportDetailPlanner` 按 `RetentionStartDate = today − OrderRetentionDays` 切段；归档段无实现时 **不报错、不静默**：夹取到主库段 + 响应 `Coverage{Partial=true,Notice="ArchiveUnavailable",UncoveredFrom/To}`；卷缺失/损坏的 `Notice` 取值预留给阶段⑥ | 直接报 400：前端拿不到任何数（用户想看能看的部分）；静默返回空：被误读成「这 30 天没退菜」（PRD §13.6.4 ⑥ ⑥ 明令禁止）；本期实现 ATTACH：卡面明确「不实现归档子系统本身」 |
| **D11** | 权限 | 3 个端点 `.RequireAdminPermission(AdminPermission.ViewReports)`（GET 属安全方法，不需要 CSRF 头）；Owner/Manager/Viewer 均放行 | `RequireAdminSession` 不校验权限点：Viewer 以外的 Operator 拿到管理端会话也能看（矩阵里 Operator 无 P04）；不挂：卡面明确要求挂 |
| **D12** | 数据层增量 | `DailyStoreStat` +3 列、`DailyDimStat` +4 列、`Dimension` +2 取值、**不新增表/不改既有列/不新增 ErrorCode**（可选 1 索引见 §3.3） | 改 `CancelledAmount` 为可空：要重建 SQLite 表 + 改 `AdminOverviewService` 已合并读法（推翻）；新增 `ReportDirty` 表：1 行级小数据不进库（用内存 + T4 对账兜底） |
| **D13** | 金额边界 | L3 存 `CancelledAmount`/`VoidAmount`（`NOT NULL DEFAULT 0`）+ 新计数列；API 层 `Amount = Count>0 ? 值 : null`；`Loss.AmountMissing` 标记；CSV 空单元格；UI `—` | 把 0 当缺失：真 0（赠菜/0 元菜）被显示成「—」；把缺失当 0：误读成免费（PRD 明令） |
| **D14** | 分位数 | 单日：直接 L3 `P50/P90`；区间：**直方图重算**（`ElapsedBuckets` 12 桶累加 → 命中桶上界，秒）；餐别 ≠ 全部 且跨日：`null`（维度表无直方图，不造假） | 日均再平均：PRD §9.22 明令不可加总；给维度表加 `ElapsedBuckets`：为极少数场景加 12 桶 JSON 列，不值 |
| **D15** | 错误口径 | 全部 `400 VALIDATION_FAILED` + `Reason`（`InvalidRange` / `InvalidDate` / `InvalidFrom` / `InvalidTo` / `InvalidDateRange` / `DateInFuture` / `DateRangeTooLarge` / `CrossMonthNotAllowed` / `InvalidMealPeriod` / `InvalidType` / `InvalidExport` / `KeywordTooLong` / `InvalidLang`），与 `AdminOverviewService` / `SoldOutAdminService` 同构 | 新增错误码：`ErrorCode` 号段只增不改，这批全是入参校验，无一需要专属码 |
| **D16** | 改数修正 | `ReportDirtyTracker`（singleton：`Mark(businessDate, today)` / `Drain()`）+ 8 个写路径挂点（§4.5 清单）；漏挂由 T4 每日对账兜底 | 靠每拍重算最近 K 天：多写多读又覆盖不了更早日；靠 `OperationLog` 反查：索引不支持 |
| **D17** | 响应契约 | JSON 全部 PascalCase（`ApiContracts` 既有约定）；时间 ISO 8601 带时区（秒级）；份数/金额 `decimal`；比率 0~1 四位小数（`Round4`，与 overview 同）；`AvgProducedSeconds` 整数（四舍五入） | 比率用百分数字符串：前端格式化职责归前端；时间给 `HH:mm:ss` 短串：跨日/时区解析会错 |

---

## 3. 数据层：字段口径 + DDL 增量

### 3.1 `DailyStoreStat` 逐字段产出口径（`ReportStatBuilder` 唯一产出）

> 记号：`D` = `StatDate`；`R` = `OrderDetail` 中 `BusinessDate = D AND IsDeleted = 0` 的行集合；`H` = `OrderHeader` 中 `BusinessDate = D AND IsDeleted = 0`；`S` = `OrderDetailStageLog` 中 `BusinessDate = D AND IsReason('StageComplete') AND IsReverted = 0`。
> 「已出品行」= `ProducedAt IS NOT NULL`；`PQ(r) = r.Qty − r.CancelledQty`（该行已出品份数）。

| 字段 | 口径（可执行） | 空数据 |
|---|---|---|
| `StoreId` / `StatDate` | 入参 | — |
| `OrderCount` | `COUNT(H)`（订单头按营业日） | 0 |
| `DetailCount` | `COUNT(R)` | 0 |
| `TotalQty` | `Σ R.Qty`（下单份数，含赠菜、含已退份数） | 0 |
| `OutputQty` | `Σ PQ(r)` for r ∈ R 且 `r.ProducedAt IS NOT NULL`（**已出品份数**，C10） | 0 |
| `CancelledCount` | `COUNT(r ∈ R : r.CancelledQty > 0)`（退菜明细**条数**） | 0 |
| `CancelledQty` | `Σ r.CancelledQty`（退单数 KPI = **份数**） | 0 |
| `CancelledAmount` | `Σ r.Amount` for r ∈ R 且 `r.CancelledQty > 0` 且 `r.Amount IS NOT NULL`（C12：整行 `Amount`，不折算） | 0 |
| `CancelledAmountCount` ★ | `COUNT(r ∈ R : r.CancelledQty > 0 且 r.Amount IS NOT NULL)`（金额样本数；0 → API 出 `null`） | 0 |
| `RemindCount` | `Σ r.RemindCount`（催单**次数**，条） | 0 |
| `RemindQty` | `Σ r.Qty` for r ∈ R 且 `r.RemindCount > 0`（C13：每行只计一次） | 0 |
| `GiftCount` | `COUNT(r ∈ R : r.GiftQty > 0)` | 0 |
| `GiftQty` | `Σ r.GiftQty` | 0 |
| `GuestCount` | `Σ (h.GuestCount ?? 0)` for h ∈ H | 0 |
| `TableCount` | `COUNT(DISTINCT r.TableId)` for r ∈ R 且 `r.TableId ≠ Guid.Empty` | 0 |
| `SumElapsedSeconds` | `Σ r.ProducedSeconds` for r ∈ R 且 `r.ProducedSeconds IS NOT NULL` | 0 |
| `ElapsedCount` | `COUNT(r ∈ R : r.ProducedSeconds IS NOT NULL)` | 0 |
| `AvgElapsedSeconds` | `ElapsedCount > 0 ? round(SumElapsedSeconds / ElapsedCount) : 0`（四舍五入，AwayFromZero；**0 表示无样本**，API 层用 `ElapsedCount>0` 判空） | 0 |
| `P50ElapsedSeconds` | 样本为 `r.ProducedSeconds`（非空）；N ≥ 1 时取排序后第 `ceil(0.50·N)` 个（1-based；**nearest-rank**，整数秒，不插值） | `null` |
| `P90ElapsedSeconds` | 同上，`ceil(0.90·N)` | `null` |
| `MaxElapsedSeconds` | `MAX(r.ProducedSeconds)` | `null` |
| `ElapsedBuckets` | 12 桶计数 JSON 数组 `[b0..b11]`（`int[12]`，按索引升序；桶边界见 §3.2 注）；`ElapsedCount=0` → `null` | `null` |
| `TimeoutCount` | `COUNT(r ∈ R : r.IsTimeout)` | 0 |
| `TimeoutQty` | `Σ PQ(r)` for r ∈ R 且 `r.IsTimeout` | 0 |
| `TimeoutRate` | `OutputQty > 0 ? Round4(TimeoutQty / OutputQty) : 0` | 0 |
| `DoneCount` ★ | `COUNT(r ∈ R : r.WorkflowStage == Done)` | 0 |
| `SkipDoneCount` | `COUNT(r ∈ R : r.WorkflowStage == Done 且 r.SkippedStages 非空)`（V1 恒 0：自动模式不跳过） | 0 |
| `VoidCount` | `COUNT(r ∈ R : r.VoidQty > 0)` | 0 |
| `VoidQty` | `Σ r.VoidQty` | 0 |
| `VoidAmount` | `Σ r.Amount` for r ∈ R 且 `r.VoidQty > 0` 且 `r.Amount IS NOT NULL` | 0 |
| `VoidAmountCount` ★ | `COUNT(r ∈ R : r.VoidQty > 0 且 r.Amount IS NOT NULL)` | 0 |
| `UndoCount` / `UndoRate` | **不产出（恒 0）**，C17 | 0 |
| `SumWaitBeforeBumpSeconds` / `CrossDayOpenCount` / `CrossDayClosedCount` | **不产出（null / 0）**，C17 | — |
| `HqUploadedAt` | 保留既有值（重算不动），新行为 `null` | null |
| `CreatedAt` | **本次重算时刻** `TruncateToSeconds(now)`（重算会刷新；T4 脏检测的基准） | — |
| `CalcVersion` | `ReportCalcVersion.Current`（本期 = **1**） | 1 |
| `Uid` | 新行 `Guid.NewGuid()`；已有行**保留原 `Uid`** | — |

**`ElapsedBuckets` 12 桶定义（唯一真值）**：按 `ProducedSeconds`（秒）落入左闭右开区间：
`[0,120) [120,300) [300,480) [480,600) [600,900) [900,1200) [1200,1500) [1500,1800) [1800,2700) [2700,3600) [3600,5400) [5400,+∞)`（对应 PRD 的 0-2 / 2-5 / 5-8 / 8-10 / 10-15 / 15-20 / 20-25 / 25-30 / 30-45 / 45-60 / 60-90 / 90+ 分钟）。**区间分位数重算**（D14）：`rank = ceil(percentile/100 · N)`，累加桶直到 `cum ≥ rank`，返回**该桶上界秒数**；命中第 12 桶（无上界）取 `MaxElapsedSeconds`（多日取各日 max 的最大值，无则 `5400`）。

### 3.2 `DailyDimStat` 维度清单（10 个：8 既有 + 2 扩展）与每桶指标

**每桶指标（所有维度共用同一组，全部来自 `ReportStatBuilder` 的同一次行扫描）**：`OrderCount`(去重 `OrderId`)、`DetailCount`、`TotalQty`、`OutputQty`、`CancelledQty`、`CancelledCount`、`CancelledAmount`、`CancelledAmountCount` ★、`RemindCount`、`RemindQty`、`TimeoutQty`、`TimeoutCount`、`VoidQty`、`VoidAmount`、`VoidAmountCount` ★、`GiftCount`、`GiftQty`、`SumElapsedSeconds`、`ElapsedCount`、`AvgElapsedSeconds`（int?：`ElapsedCount>0 ? round(...) : null`）、`P50ElapsedSeconds` ★、`P90ElapsedSeconds`、`DoneCount` ★；`HqUploadedAt` 保留既有、`CreatedAt=now`、`CalcVersion=1`。**行级口径与 §3.1 完全一致**（同一字段算子的同一实现，只是「先按维度分桶再累加」）。

| # | `Dimension` | `DimKey` 格式 | `DimNameSnapshot` | 行归属条件 | 消费方 |
|:-:|---|---|---|---|---|
| 1 | `Station` | `{StationId:D}` | `Station.Name` | `S` 中 `StationId` 非空 | **B-03 档口负荷**（既有读法不变） |
| 2 | `StationStage` | `{StationId:D}#{Stage}` | `Station.Name` | 同上（`Stage = s.Stage`） | 云端/瓶颈（本期不消费） |
| 3 | `Item` | `{DishItemId:D}` | `DishItem.ItemName`（缺 → 该组首行 `DishName`） | `R` 中 `DishItemId` 非空 | **四榜单**（餐别 = 全部） |
| 4 | `ItemStation` | `{DishItemId:D}#{StationId:D}` | `DishItem.ItemName` | `S` 且 `s.StationId` 非空 且 对应 `R.DishItemId` 非空 | 云端（本期不消费） |
| 5 | `OrderType` | `DineIn` / `Takeaway` / `Pickup` | `null` | `R` 行所属 `H.OrderType` 名 | 云端/后续 |
| 6 | `MealPeriod` | `Breakfast` / `Lunch` / `Dinner` / `LateNight` / `Closed` / **`Unspecified`** | `null` | `R.MealPeriod.ToString()`；`null` → `Unspecified`（保证 `Σ(MealPeriod 行) == DailyStoreStat` 的不变量） | **餐别筛选 KPI 切片**、餐段对比 |
| 7 | `Area` | `OrderTableRel.AreaNameSnapshot`（空 → `Unspecified`） | `= DimKey` | 按 `(OrderId, TableId)` 关联 `OrderTableRel`（当日订单 1 次查表→内存字典；缺 → `Unspecified`） | 云端（本期不消费） |
| 8 | `Hour` | `00`..`23`（两位） | `null` | `OrderHeader.OrderCreateTime` 的**本地小时**（按下单小时分桶，不是出餐小时） | **时段分布**（餐别 = 全部） |
| 9 | `ItemMealPeriod` ★ | `{DishItemId:D}#{MealPeriod}` | `DishItem.ItemName` | `Item` 条件 + `MealPeriod` 名（null → `Unspecified`） | **四榜单（餐别 ≠ 全部）** |
| 10 | `HourMealPeriod` ★ | `{HH}#{MealPeriod}` | `null` | `Hour` 条件 + `MealPeriod` 名 | **时段分布（餐别 ≠ 全部）** |

**维度产出不变量**（进单测）：
- `Σ(MealPeriod 全部 DimKey 行) == DailyStoreStat` 逐字段相等（`Hour` 同；`Item` ≤ 总量，少了 `DishItemId IS NULL` 的行）；
- `Σ(Hour 行) == DailyStoreStat`（24 桶）；`Σ(ItemMealPeriod 某餐别) == MealPeriod 该餐别行`（少了无 `DishItemId` 的行 → 占比分母用 `MealPeriod` 行，不用榜内和）
- **空维度不写行**（该维度当日没有任何桶 → 0 行）；`Hour` 只写**有数据的小时**（不写 24 行零）；`HourDistribution` 的 24 条由查询层补齐零。
- `Station` 维度的 `OutputQty` = Σ PQ(r)（r = StageLog 对应明细）；同一明细经过 2 个档口 → 两个档口各得一份（「档口负荷 = 产出占比」，与 B-03 既有 `LoadPercent = 本档口产出 / Σ档口产出` 口径一致）。

### 3.3 DDL 增量（SQLite + SQL Server）+ EF 迁移口径

**新增列（7 列）**

| 表 | 列 | 类型 | 空 | 默认 | 说明 |
|---|---|---|---|---|---|
| `DailyStoreStat` | `DoneCount` | SQLite `INTEGER` / SQLServer `int` | 否 | 0 | 完成明细行数（`WorkflowStage=Done`） |
| `DailyStoreStat` | `CancelledAmountCount` | 同上 | 否 | 0 | 退菜金额样本行数 |
| `DailyStoreStat` | `VoidAmountCount` | 同上 | 否 | 0 | 报损金额样本行数 |
| `DailyDimStat` | `DoneCount` | 同上 | 否 | 0 | 同上 |
| `DailyDimStat` | `CancelledAmountCount` | 同上 | 否 | 0 | 同上 |
| `DailyDimStat` | `VoidAmountCount` | 同上 | 否 | 0 | 同上 |
| `DailyDimStat` | `P50ElapsedSeconds` | SQLite `INTEGER` / SQLServer `int` | **是** | `NULL` | 餐别筛选下的单日 P50 |

**SQLite 增量**（追加到 `docs/Prd/KDS-DDL-SQLite.sql` 两张 `CREATE TABLE` 末尾对应位置，并另附升级脚本注释）：

```sql
-- 报表聚合器增量（t_8345c8a9，设计 docs/Design/reporting.md §3.3）
ALTER TABLE DailyStoreStat ADD COLUMN DoneCount             INTEGER NOT NULL DEFAULT 0;
ALTER TABLE DailyStoreStat ADD COLUMN CancelledAmountCount  INTEGER NOT NULL DEFAULT 0;
ALTER TABLE DailyStoreStat ADD COLUMN VoidAmountCount       INTEGER NOT NULL DEFAULT 0;
ALTER TABLE DailyDimStat   ADD COLUMN DoneCount             INTEGER NOT NULL DEFAULT 0;
ALTER TABLE DailyDimStat   ADD COLUMN CancelledAmountCount  INTEGER NOT NULL DEFAULT 0;
ALTER TABLE DailyDimStat   ADD COLUMN VoidAmountCount       INTEGER NOT NULL DEFAULT 0;
ALTER TABLE DailyDimStat   ADD COLUMN P50ElapsedSeconds     INTEGER;
```

**SQL Server 增量**：

```sql
ALTER TABLE DailyStoreStat ADD DoneCount            int NOT NULL CONSTRAINT DF_Dss_Done DEFAULT 0;
ALTER TABLE DailyStoreStat ADD CancelledAmountCount int NOT NULL CONSTRAINT DF_Dss_CaCnt DEFAULT 0;
ALTER TABLE DailyStoreStat ADD VoidAmountCount      int NOT NULL CONSTRAINT DF_Dss_VaCnt DEFAULT 0;
ALTER TABLE DailyDimStat   ADD DoneCount            int NOT NULL CONSTRAINT DF_Dds_Done DEFAULT 0;
ALTER TABLE DailyDimStat   ADD CancelledAmountCount int NOT NULL CONSTRAINT DF_Dds_CaCnt DEFAULT 0;
ALTER TABLE DailyDimStat   ADD VoidAmountCount      int NOT NULL CONSTRAINT DF_Dds_VaCnt DEFAULT 0;
ALTER TABLE DailyDimStat   ADD P50ElapsedSeconds    int NULL;
```

> 存量数据说明：两张 L3 表**上线前无人写入**（本方案即首个写者），升级不需要回填旧行；增量列对历史行的默认值（0 / NULL）只影响手工插入的测试行。`ReportCalcVersion.Current = 1` 为**含新列后的首版口径**；日后口径变更 → `Current += 1` → T5 自动发现 `CalcVersion < Current` 的日期并重算（保留 `Uid`）。

**索引增量（可选，1 个）**

| 索引 | 用途 | 建议 |
|---|---|---|
| `IX_OrderDetail_UpdatedAt (UpdatedAt)` | T4 对账若想用「`UpdatedAt > since`」走索引探测 | **不需要**：T4 用的是 `GROUP BY BusinessDate`（走既有 `IX_OrderDetail_Biz`）+ 内存比较 `MAX(UpdatedAt)`，**不加索引**。若实施中改成 since 探测，再回来加索引（另开增量，不预埋） |

**EF 迁移口径**（沿用 `store-id-string-migration.md` 约定）：
- 改 `src/Kds.Infrastructure/Persistence/Entities/DailyStoreStat.cs` / `DailyDimStat.cs` 加 7 个属性；`Configurations/DailyStoreStatConfiguration.cs` / `DailyDimStatConfiguration.cs` 加 `HasDefaultValue(0)`（`P50ElapsedSeconds` 不加默认）。
- 生成迁移：`dotnet ef migrations add AddReportStatColumns --project src/Kds.Infrastructure --output-dir Persistence/Migrations/Sqlite`（产 `<ts>_AddReportStatColumns.cs` + `.Designer.cs` + `KdsDbContextModelSnapshot.cs`）；迁移体只含 7 个 `AddColumn`（+ `Sql("UPDATE ... SET CalcVersion = 0")` 两条）；**不动其它表/索引**；`HasPendingModelChanges()==false`。
- 两份 PRD DDL 文件与迁移**同步**（DDL 增列在 `CREATE TABLE` 内 + 文件头“增量”注记一条）。

### 3.4 不产出 / 不采用清单

`UndoCount` / `UndoRate` / `SumWaitBeforeBumpSeconds` / `CrossDayOpenCount` / `CrossDayClosedCount`（C17）；`P50ElapsedSeconds`（维度跨日）；`dim` 查询参数（C7）；「报损品项榜」（C5）；自然日统计（PRD §13.6.8 ⑨：营业日是唯一基准）。

---

## 4. L3 聚合器设计

### 4.1 组件与数据流

```
                 ┌──────────────────────────── ReportAggregationHostedService (BackgroundService, 每 60s 一拍, EmitOnceAsync(now))
                 │   T0 今日滚动行(每 300s)   T1 T+1 收口(营业日结束+30min)   T3 脏日 Drain   T4 每日对账   T5 回填
                 ▼
OrderDetail ─┐   ┌──────────────────────────┐      ┌──────────────────────────┐
OrderHeader ─┼──▶│ ReportAggregator (scoped) │─────▶│ DailyStoreStat / DailyDimStat (L3, 覆盖写) │
StageLog    ─┤   │  取数 → Builder → upsert  │      └──────────────────────────┘
OrderTableRel┘   └───────────┬──────────────┘                 ▲ 读（历史）
                             │ 调（唯一口径）                    │
                 ┌───────────▼──────────────┐      ┌───────────┴──────────────────────┐
                 │ ReportStatBuilder (pure)  │◀─────│ AdminReportService (scoped)        │
                 └──────────────────────────┘      │  Summary / Details / 实时今日      │
                                                   └───────────┬──────────────────────┘
                                        ReportSnapshotStore (IMemoryCache, TTL 5min, slot) │
                                                   ┌───────────▼──────────────────────┐
                                                   │ AdminReportEndpoints               │
                                                   │ GET /api/Admin/Reports/Summary     │
                                                   │ GET /api/Admin/Reports/Details     │
                                                   └────────────────────────────────────┘
```

**文件落点（新建）**：`src/Kds.Api/Reporting/ReportStatBuilder.cs`（pure）· `ReportAggregator.cs`（scoped，取数+落库）· `ReportAggregationHostedService.cs`（BackgroundService）· `ReportDirtyTracker.cs`（singleton）· `ReportWindowResolver.cs`（pure，窗口/对比基准解析）· `ReportSnapshotStore.cs`（singleton，IMemoryCache）· `ReportDetailSource.cs`（`IReportDetailDataSource` + `MainReportDetailSource` + `ReportDetailPlanner`）· `src/Kds.Api/Services/AdminReportService.cs`（scoped，3 端点业务）· `src/Kds.Api/Contracts/ReportContracts.cs` · `src/Kds.Api/Endpoints/AdminReportEndpoints.cs`。

**DI 注册（`KdsApiHost.cs`）**：`builder.Services.AddMemoryCache();`（当前缺）· `AddSingleton<ReportDirtyTracker>()` · `AddSingleton<ReportSnapshotStore>()` · `AddScoped<ReportAggregator>()` · `AddScoped<AdminReportService>()` · `AddSingleton<ReportAggregationHostedService>()` + `AddHostedService(sp => sp.GetRequiredService<ReportAggregationHostedService>())`（照 `SoldOutExpiryHostedService` 既有写法）· `AddSingleton<IReportDetailDataSource, MainReportDetailSource>()`。

**配置项（`appsettings.json` 新节）**：`Kds:Reports:ScanSeconds`（缺省 60，拍周期）· `Kds:Reports:RollingSeconds`（缺省 300，T0 今日滚动最小间隔）· `Kds:Reports:BackfillDaysPerTick`（缺省 5，T5 每拍最多回填天数）· `Kds:Reports:CaptureSeconds`（**不做**，无此配置）。

### 4.2 唯一口径函数 `ReportStatBuilder`（`src/Kds.Api/Reporting/ReportStatBuilder.cs`）

```csharp
public static class ReportStatBuilder
{
    public const int CalcVersion = 1;

    /// <summary>从一天的明细事实算一次：DailyStoreStat + DailyDimStat（与落库行同构，字段逐一对齐 §3.1/§3.2）。</summary>
    public static ReportDayStat Build(ReportDayInput input);
}

public sealed record ReportDayInput(
    string StoreId,
    DateOnly StatDate,
    DateTimeOffset BuiltAt,                       // 写入 CreatedAt（TruncateToSeconds 后）
    IReadOnlyList<ReportDetailFact> Details,      // OrderDetail 投影（同 §3.1 记号 R）
    IReadOnlyList<ReportOrderFact> Orders,        // OrderHeader 投影（H）
    IReadOnlyList<ReportStageFact> StageLogs,     // OrderDetailStageLog 投影（S）
    IReadOnlyDictionary<Guid, string> StationNames,   // Station.Uid → Name（含已停用/已删，历史也要有名字）
    IReadOnlyDictionary<Guid, string> DishNames,      // DishItem.Uid → ItemName
    IReadOnlyDictionary<(Guid OrderId, Guid TableId), string?> AreaNames); // OrderTableRel.AreaNameSnapshot

public sealed record ReportDetailFact(
    Guid DetailId, Guid OrderId, Guid TableId, Guid? DishItemId, string DishName,
    decimal Qty, decimal CancelledQty, decimal GiftQty, bool IsGift,
    decimal? UnitPrice, decimal? Amount,
    int RemindCount, bool IsRemind,
    decimal VoidQty,
    bool ProducedAtSet, int? ProducedSeconds, bool IsTimeout,
    WorkflowStage WorkflowStage, string? SkippedStages,
    MealPeriod? MealPeriod, OrderType OrderType, int OrderCreateLocalHour);

public sealed record ReportOrderFact(Guid OrderId, OrderType OrderType, int? GuestCount);
public sealed record ReportStageFact(Guid DetailId, Guid? StationId, string Stage);

public sealed record ReportDayStat(
    DailyStoreStat StoreStat,                       // Uid 由 ReportAggregator 填（新行 Guid / 旧行保留）
    IReadOnlyList<DailyDimStat> DimStats);          // Uid 同上，逐行新 Guid
```

**纯函数约定**：Builder 不读库、不读时钟（`BuiltAt` 入参）、不生成随机数（`Uid` 留给 `ReportAggregator` 填）；输入顺序无关（所有分组后按 `DimKey` 排序输出，`DailyDimStat` 行序固定 = 维度序号（§3.2 表 1→10）再 `DimKey` 序 → **快照比对/幂等测试可逐字段断言**）；同一输入两次调用结果逐字段相等。

**明细层数据来源（`ReportAggregator.LoadInputAsync(date, ct)`，4 条只读查询，均走索引）**：
1. `OrderDetail`：`Where(d => d.BusinessDate == date && !d.IsDeleted)` → 投影 `ReportDetailFact`（走 `IX_OrderDetail_Biz`；需 `OrderHeader.OrderType`/`OrderCreateLocalHour` → 先查 2）。
2. `OrderHeader`：`Where(h => h.BusinessDate == date && !h.IsDeleted)` → `ReportOrderFact`（走 `IX_OrderHeader_BusinessDate`；订单按 `OrderId` 与明细关联取 `OrderType`/`GuestCount`）。
3. `OrderDetailStageLog`：`Where(l => l.BusinessDate == date && l.ExitReason == "StageComplete" && !l.IsReverted)`（走 `IX_StageLog_Biz_Stage`）。
4. `OrderTableRel`：`Where(r => orderIds.Contains(r.OrderId))`（`IX_OrderTableRel_Order`）→ `AreaNameSnapshot`；名称：`Station`（全表小表）/ `DishItem`（按需 `Contains`）各 1 条。
   - **禁 N+1**：4 条查询取全量 → 内存字典；`OrderCreateLocalHour = orderCreateTime.ToLocalTime().Hour`（明细行不带该列，按订单头 `OrderCreateTime` 换算；缺失/孤儿明细按 0 点桶）。

### 4.3 触发时机（6 条）与幂等

| # | 触发 | 条件（可执行） | 行为 | 说明 |
|:-:|---|---|---|---|
| **T0** | 今日滚动行 | 每拍检查 `now − 上次T0 ≥ RollingSeconds`（300s）且今日 `EXISTS R` | `AggregateAsync(today)`（**仅当今日有明细**；无明细不写行） | 供 **B-03**（只读 L3）。今日行是「滚动快照」，T1 会覆盖为终值；`CreatedAt` 随每次重算刷新 |
| **T1** | T+1 收口 | `today = BusinessDateOf(now, startHour)`；`now − TodayStart ≥ 30min`（如 `startHour=6` → 06:30 起）；`D = today − 1`；`D` 在 `[today − OrderRetentionDays, today − 1]` 内；**且** `D` 有明细（`EXISTS R`）；**且**（无 `DailyStoreStat(D)` 行 或 `CalcVersion < Current`） | `AggregateAsync(D)`（无明细 → 不写行 = 闭店日无记录） | 每拍都查，`EXISTS` 走 `IX_OrderDetail_Biz`（毫秒级） |
| **T2** | 读时补齐 | `AdminReportService` 读历史窗口时：某 `D < today` 无 `DailyStoreStat(D)` 行 且 `EXISTS R(D)` | 同步 `await AggregateAsync(D)` 后读 L3 | 「06:05 看昨日」不等 06:30；与 T1 并发由 `SemaphoreSlim` 串行 + upsert 幂等 |
| **T3** | 脏日重算 | Hosted 每拍 `var dirty = tracker.Drain()`（原子取出并清空）→ 对每个 `D`：`D < today` 且 `EXISTS R(D)` | `AggregateAsync(D)` | 写入点见 §4.5；同一日多次 Mark 只重算 1 次 |
| **T4** | 每日对账 | 每自然日一次（在 T1 之后；`now − 上次T4 ≥ 24h` 或「本营业日首次」）：`SELECT BusinessDate, MAX(UpdatedAt) FROM OrderDetail WHERE BusinessDate >= @min AND BusinessDate < @today AND IsDeleted = 0 GROUP BY BusinessDate` 对比 `SELECT StatDate, CreatedAt FROM DailyStoreStat WHERE StatDate >= @min AND StatDate < @today` → `maxUpdatedAt > createdAt` 的日期重算（+ 缺行且有明细的日期） | 逐日 `AggregateAsync` | 兜底「进程重启 / 漏挂 hook / 升级」；`@min = today − OrderRetentionDays` |
| **T5** | 回填 / 升级 | 启动后每拍：取 `[today − OrderRetentionDays, today − 1]` 内**有明细的营业日** 减去 **已有 `DailyStoreStat` 行且 `CalcVersion == Current` 的日期** → 升序取前 `BackfillDaysPerTick`（5）个重算 | 逐日 `AggregateAsync` | 首次上线 90 天约 18 拍（18 分钟）补齐；与 T2 并行安全 |

**幂等（逐条写死）**：
- `AggregateAsync(D)`：事务内 ① 查/建 `DailyStoreStat(StoreId, D)`：有 → 覆盖业务字段 + `CreatedAt` + `CalcVersion`（**保留 `Uid` / `HqUploadedAt`**）；无 → 插入新行（`Uid = Guid.NewGuid()`）。② `ExecuteDeleteAsync(DailyDimStat WHERE StoreId=@s AND StatDate=@d)` ③ `AddRange(新 dim 行)`（`Uid = Guid.NewGuid()`）④ `SaveChangesAsync` + `Commit`。
- 同一日连跑 N 次：`DailyStoreStat` 行数 1、内容逐字段相等（`CreatedAt` 为最后一次时刻）；`DailyDimStat` 行数/内容相等（`Uid`/`CreatedAt` 不同）。
- 并发：`private readonly SemaphoreSlim _gate = new(1, 1);`（static，进程内）；`AggregateAsync` 全程 `await _gate.WaitAsync(ct)` … `finally Release()`；**跨进程**：Master 单进程（`Kds.Api` 单宿主），不引入 DB 锁表。
- 失败：整个事务回滚（无半写）；异常在 Hosted 侧只 `LogWarning` 不抛（沿用 `SoldOutExpiryHostedService` 口径）；不影响出餐。
- **不做「聚合成功才允许清理」的 gate 实现**：归档清理属阶段⑥；预留 `IReportAggregationGate.IsSettledAsync(DateOnly d)` 判定 = `DailyStoreStat(d) 存在 或 D 无明细`（阶段⑥的清理任务调用）。

### 4.4 全量重算 vs 增量（裁决：**只做按营业日全量重算**）

| 方案 | 结论 | 理由 |
|---|---|---|
| 写路径增量累加（`OutputQty += q` 等） | ❌ | 退菜 / 报损 / 撤销 / 改价 / 补推 / 跨日关闭任一改数都要写反算；`Qty−CancelledQty` 的可变性让「+1 后再 −1」要还原当时状态；漏一处永久错且对账无基准 |
| 按营业日全量重算（本方案） | ✅ | 1 天 ≈ 1,500 明细 + 300 头 + ≤3,000 阶段日志；EF 投影 4 条查询 + 内存分桶 + upsert ≈ **数十毫秒**；正确性只取决于「明细当前状态」一个输入，天然幂等；补算/重算/回填全部是同一操作 |

### 4.5 改数 / 撤销 / 退菜后的修正（T3 钩子清单）

`ReportDirtyTracker`（`src/Kds.Api/Reporting/ReportDirtyTracker.cs`，singleton）：
```csharp
public sealed class ReportDirtyTracker
{
    /// <summary>登记「营业日 &lt; 今日」的明细被改动。businessDate &gt;= today 直接 return（当日实时算，无需登记）。</summary>
    public void Mark(DateOnly businessDate, DateOnly today);
    /// <summary>原子取出并清空（Hosted 每拍调用）。</summary>
    public IReadOnlyList<DateOnly> Drain();
}
```
**挂点（在写事务成功提交之后调用；一律 `Mark(detail.BusinessDate, today)`，`today` 用 `BusinessDateOf(now, storeConfig.BusinessDayStartHour)`）**：

| 写路径 | 位置 | 影响字段 |
|---|---|---|
| `Item.Remove`（退菜） | `PosEventService.ProcessRemoveAsync` 提交后 | CancelledQty / CancelledAmount / CancelledCount |
| `Item.Void`（POS 报损） | `PosEventService.ProcessVoidAsync` 提交后 | VoidQty / VoidAmount / VoidCount |
| `Order.Remind` | `PosEventService.ProcessRemindAsync` 提交后 | RemindQty / RemindCount |
| `Order.Create`（含补推旧营业日） | `PosEventService.ProcessCreateAsync` 提交后 | 全部（新行落在旧日） |
| `Order.Update`（改价/加菜/改名） | `PosEventService.ProcessUpdateAsync` 提交后 | Amount / DishName / 新增行 |
| 管理端报损 `POST /api/Admin/voids` | `AdminOutboxService.VoidAsync` 提交后 | VoidQty / VoidAmount |
| 跨日关闭 / 恢复 | `AdminOutboxService.CrossDayClose` / `CrossDayResume` | DetailCount / OutputQty / DoneCount |
| 划单 / 撤销（跨日行） | `LineCommandService.ApplyBumpAsync` / `ApplyUndoAsync` 提交后 | OutputQty / TimeoutQty / ProducedSeconds / DoneCount |

> **不必挂**：`SetVoidReason`（只改原因，L3 无原因字段）、`Item.Rename`（只改当前行名；历史 Item 维度名快照按聚合时刻取，可接受）、`SoldOut*`、`Order.Rush/Hold/Release`。**漏挂兜底**：T4 每日对账（次日 06:30 前修正）。测试口径：任意改数后**下一拍（≤60s）** L3 行等于全量重算值（边界 B22）。

### 4.6 「当日实时算 vs 历史读 L3」的分界与一致性

| 维度 | 当日（`StatDate == today`） | 历史（`StatDate < today`） |
|---|---|---|
| 数据源 | `ReportStatBuilder` 对今日 `OrderDetail` **现算**（`ReportStatBuilder.Build`，**不写库**；与 T0 的滚动行是同一输入、同一函数） | `DailyStoreStat` / `DailyDimStat`（缺行 → T2 先补算） |
| 落库 | 否 | 是（T1 终值；T0 滚动） |
| 口径 | Builder（唯一） | Builder（同一个）→ 一致 |
| 时点 | 请求/快照生成时刻 | 最近一次聚合时刻（`CreatedAt`） |
| B-03 `overview` | **读今日滚动行**（它只读 L3，已合并不改）→ 与报表页今日值可能差 ≤ 1 个 T0 周期（300s） | 读 L3 行 |

**一致性不变量（进单测）**：对同一 `D`，在明细不变的前提下：`Build(live) == 读 DailyStoreStat/DailyDimStat(T1 写入结果)` **逐字段相等**（含空数据：无明细时 live 的 store stat 全 0、无 dim 行，而 L3 无行 → 查询层视为同一零结果）。跨日窗口：`window = Σ_{D∈window} slice(D)`，`slice(today)` 用 live、其余读 L3；**合并是纯加法**（`AvgElapsedSeconds/P50/P90` 例外：窗口的平均用 `ΣSumElapsed/ΣElapsedCount`、分位数按 §3.1 直方图规则，**不把日平均再平均**）。

### 4.7 性能 / 体积（验收基线）

| 项 | 量 | 说明 |
|---|---|---|
| T0 今日滚动（每 5 min） | 读 ≤ 1,500 明细行 + 写 ≈ 300 维度行 | SQLite 单事务 < 50ms；写锁持有极短（WAL） |
| T1 收口（每日 1 次/日） | 同上 | 06:30 维护窗口（不在出餐时段） |
| T3 脏日重算 | 每脏日 < 50ms | 拍周期 60s 内完成 |
| 单日 L3 行数 | 1（`DailyStoreStat`）+ 10 维度 × 平均 ≤30 桶 ≈ ≤ 300（`DailyDimStat`） | 一年 ≈ 11 万行 → < 15 MB（仍远小于 PRD 估算的阈值） |
| 报表端点（命中 L3 + 快照） | Summary: ≤ 3 条 L3 查询（窗口 store 行 / MealPeriod 行 / Item 行 / Hour 行 / 对比窗口 + 今日 live 2 条明细查询）；缓存命中 < 5ms | 全部走 `UX_DailyStoreStat_Date` / `UX_DailyDimStat` / `IX_DailyDimStat_Dim` |
| 明细端点 | `COUNT`+`SUM` 1 条 + 分页 1 条（+ 关键词时同条 SQL） | 命中 `IX_OrderDetail_Biz_{Cancel|Remind|Timeout|Void}`，90 天内 ≤ 13.5 万行 |

---

## 5. 窗口与对比口径（`ReportWindowResolver`，pure）

### 5.1 `range` token 与窗口解析

入参：`range`（缺省 `today`，大小写不敏感）、`date`（`yyyy-MM-dd`，锚点，缺省 = `today`）。

| token | 含义 | 解析后的**营业日窗口** `Dates`（升序） | `Mode` |
|---|---|---|---|
| `today` | 今日（或 `date` 指定单日） | `[anchor]` | `SingleDay` |
| `prev` | 上一营业日（相对 `anchor`） | `[max{ D < anchor : DailyStoreStat(D) 有行 或 D==anchor−1 且 D 有明细 }]`；**无更早有数据的日** → `[anchor − 1 天]`（结果 `HasData=false`） | `SingleDay` |
| `5d` / `7d` / `30d` | 最近 N 个营业日 | `[anchor]` ∪ 往前最近 `N−1` 个「有 `DailyStoreStat` 行的营业日」（不足取全部） | `Range`（若最终只有 1 日 → `SingleDay`） |
| `3m` | 最近 3 个营业月 | 连续日历 `[DateOnly(anchor.Year, anchor.Month, 1).AddMonths(−2) .. anchor]`（= `AdminOverviewService.ResolveWindow` 现有规则，≤ 92 日） | `Range` |
| `custom` | 自定义 | `from..to` 连续日历（必填）；校验：`from ≤ to`、`to ≤ today`、`from` 与 `to` 同一「年-月」（`CrossMonthNotAllowed`）、跨度 `to−from+1 ≤ 31`、任意窗口 `≤ 92`（`DateRangeTooLarge`） | `from==to ? SingleDay : Range` |

**`anchor` 规则**：`date` 缺省 = `today`；给了就用 `date`（`today/5d/7d/30d/3m/prev` 都以它为锚）。`date` 非法 → `400 InvalidDate`；`date > today` → `400 DateInFuture`。
**命名**：卡片/响应字段 `FromDate` / `ToDate`（`Dates` 的首/尾）；`Today` = 当前营业日；`PrevBusinessDate` = `Dates[0]` 之前最近的「有 L3 行的营业日」（无 → `null`，前端「昨日」按钮禁用）。`NextBusinessDate` 不出（页面无「明日」）。

> **为什么「有 L3 行」= 营业日**：PRD 03 §2.13.1a「判定依据：该营业日存在 `DailyStoreStat` 记录（无营业则无记录）」+ 闭店日无行。T0 今天有明细后写今日行 → `today` 自然在序列里；无明细的今天仍算窗口内的 1 天（显 `--`）。**注意**：`5d/7d/30d` 窗口的 `FromDate..ToDate` 之间可能夹着闭店日（无行、贡献 0）——这是预期的（窗口按日期集合读取：`WHERE StatDate IN (...)`；为省查询可用 `StatDate BETWEEN FromDate AND ToDate` 再按集合过滤）。

### 5.2 营业日序列与闭店日（唯一口径）

```
营业日序列 = { D : DailyStoreStat(StoreId, D) 存在 } ∪ { today }
闭店日     = D < today 且无 DailyStoreStat 行 → 不在序列（不参与「最近 N 日」计数、不参与「前 7 个营业日」）
```
「前 7 个营业日（相对 D）」= 序列中严格小于 `D` 的最近 7 个日期（降序取 7；不足取全部）。
「上一个等长营业日区间（相对窗口 `Dates`，N = `Dates.Count`）」= 序列中严格小于 `FromDate` 的最近 N 个日期（升序；不足 N 个 → `NotComparable`，§5.3）。

### 5.3 对比口径（两套公式，按 `Mode` 切换）

**基线窗口**：
- `SingleDay`（`D`）：`BaselineDates` = 前 7 个营业日（≥ 1 个才可对比）；`BaselineFrom/To` = 其首/尾。
- `Range`（`Dates`，N = `Dates.Count`）：`BaselineDates` = 上一个等长营业日区间（N 个）；**不足 N 个 → `Comparable=false` `NoBaseline`**；`BaselineFrom/To` = 其首/尾。

**分母（`CompareDivisor`）**：
- `SingleDay`：`EffectiveDays`（默认）→ `k = COUNT(D ∈ BaselineDates : 该切片 OrderCount>0 或 DetailCount>0)`；`FixedSeven` → `7`。**`k == 0` → `NoBaseline`**（`FixedSeven` 且 `k==0` 同样 `NoBaseline`）。`EffectiveDays` 的 `CompareDivisor = k`，`FixedSeven` 的 `= 7`。
- `Range`：**`CompareDivisor = 1`**（比合计，不除）。

**指标（`Metrics[]` 固定 7 项，顺序固定）**：

| `Metric` | `Current` | `Baseline`（`SingleDay`） | `Baseline`（`Range`） |
|---|---|---|---|
| `OutputQty` | 窗口 `Σ OutputQty` | `Σ_{BaselineDates} / CompareDivisor` | `Σ_{BaselineDates}` |
| `CancelledQty` | 窗口 `Σ CancelledQty` | 同上 | 同上 |
| `RemindQty` | 窗口 `Σ RemindQty` | 同上 | 同上 |
| `TimeoutQty` | 窗口 `Σ TimeoutQty` | 同上 | 同上 |
| `VoidQty` | 窗口 `Σ VoidQty` | 同上 | 同上 |
| `CancelledAmount` | `CancelledAmountCount>0 ? Σ CancelledAmount : null` | `Σ_{BaselineDates} CancelledAmountCount>0 ? Σ CancelledAmount / CompareDivisor : null` | `... >0 ? Σ CancelledAmount : null` |
| `AvgProducedSeconds` | `ElapsedCount>0 ? round(ΣSum/ΣCount) : null` | `Σ_{BaselineDates} ElapsedCount>0 ? round(ΣSum/ΣCount) : null`（**不除天数**，加权平均） | 同左 |

- `Delta = Current − Baseline`（`Currency`/秒/份，原值不取整）；`DeltaPercent = (Current!=null && Baseline>0) ? Round4(Delta / Baseline) : null`。四项需「二者皆非空」才有 `Delta`；`Baseline == 0` → `Delta = Current − 0`（= Current）但 `DeltaPercent = null`（同 overview `BuildMetric` 口径）。
- `Comparable`：`SingleDay` → `!isNewStore && k > 0`；`Range` → `!isNewStore && 基准日数 == N`。`Comparable=false` 时：`Metrics[].Baseline/Delta/DeltaPercent` 全 `null`，`NotComparableReason` = `NewStore` | `NoBaseline`。
- **新店**：`isNewStore := (to − FirstBusinessDate).Days < 2`（`FirstBusinessDate` 为 `null` → 不判新店；与 `AdminOverviewService` 完全同口径）。即开业第 1、2 个营业日 → `NewStore`；第 3 个营业日起照常对比（`EffectiveDays` 分母）。

**同餐别基准同源（硬规则）**：`mealPeriod` 非空时，`Current` 与 `Baseline` 都取**该餐别的切片**（`DailyDimStat(Dimension='MealPeriod', DimKey=meal)` 行；今日用 Builder 产出的同维度行）；**禁止**用全店数按比例折算。`mealPeriod` 为空 → 取 `DailyStoreStat` 行。

### 5.4 切片取数（窗口内每日）

```
Slice(D, meal) =
  D == today  → ReportStatBuilder.Build(today).StoreStat            (meal == null)
                ReportStatBuilder.Build(today).DimStats[MealPeriod, meal]  (meal != null；无该桶 → 零切片)
  D <  today  → DailyStoreStat(D)（缺行且有个别明细 → T2 补算；无明细 → 零切片）
                DailyDimStat(D, 'MealPeriod', meal)（无 → 零切片）
```
零切片 = 全 0（`OrderCount=0, DetailCount=0, ...`，`P50/P90=null, ElapsedCount=0`）。`HasData = Σ_{D∈Dates} slice(D).DetailCount > 0`。
`Kpis.*` = 窗口切片的「可加字段」直接相加；`AvgProducedSeconds = ElapsedCount>0 ? round(ΣSumElapsed/ΣElapsedCount) : null`；`TimeoutRate/CancelledRate/VoidRate` 用相加后的分子/分母重算（4 位）；`P50/P90`：`Mode=SingleDay` → 该日 L3 值（`meal==null` 取 store 行；`meal!=null` 取 `MealPeriod` 行 `P50ElapsedSeconds`/`P90ElapsedSeconds`）；`Mode=Range` 且 `meal==null` → §3.1 直方图重算（Approx）；`Mode=Range` 且 `meal!=null` → `null`；`SkipDoneRate = DoneCount>0 ? Round4(SkipDoneCount/DoneCount) : null`。

---

## 6. 聚合报表端点契约：`GET /api/Admin/Reports/Summary`

**鉴权**：`.RequireAdminPermission(AdminPermission.ViewReports)`（无会话 `401 AUTH_REQUIRED`，无权限 `403 FORBIDDEN` `MissingPermission:VIEW_REPORTS`）。**幂等读**；无请求体。

### 6.1 请求参数（query）

| 参数 | 类型 | 必填 | 缺省 | 校验 / 归一化 | 失败 Reason |
|---|---|:-:|---|---|---|
| `range` | string | 否 | `today` | `today`\|`prev`\|`5d`\|`7d`\|`30d`\|`3m`\|`custom`（trim + 小写；空 = `today`） | `InvalidRange` |
| `date` | yyyy-MM-dd | 否 | 当前营业日 | `DateOnly.TryParseExact("yyyy-MM-dd")`；`> today` → 拒 | `InvalidDate` / `DateInFuture` |
| `from` | yyyy-MM-dd | `custom` 时必填 | — | 仅 `range=custom` 允许（否则 `DateRangeNotAllowed`） | `InvalidFrom` |
| `to` | yyyy-MM-dd | `custom` 时必填 | — | 同上；`from > to` → 拒；与 `from` 不同「年-月」→ 拒；跨度 > 31 → 拒；任意窗口 > 92 天 → 拒 | `InvalidTo` / `InvalidDateRange` / `CrossMonthNotAllowed` / `DateRangeTooLarge` |
| `mealPeriod` | string | 否 | （全部） | 空 = 全部；否则 `Breakfast`\|`Lunch`\|`Dinner`\|`LateNight`\|`Closed`（大小写不敏感） | `InvalidMealPeriod` |

> `range=custom` 时 `date` 忽略。所有错误 `HTTP 400` + `ApiError{ ErrorCode:"VALIDATION_FAILED", ErrorMessage:"载荷校验失败", Reason:"<上表>" }`（`ApiOutcome.Fail` 既有信封）。

### 6.2 响应（`200 OK`，`application/json; charset=utf-8`，PascalCase）

```json
{
  "ErrorCode": "OK",
  "Range": "7d",
  "Mode": "Range",
  "FromDate": "2026-10-15",
  "ToDate": "2026-10-21",
  "MealPeriod": null,
  "HasData": true,
  "Today": "2026-10-21",
  "PrevBusinessDate": "2026-10-14",
  "CalcVersion": 1,
  "DataUpdatedAt": "2026-10-21T12:03:20+08:00",
  "Kpis": {
    "OrderCount": 412,
    "DetailCount": 2146,
    "TotalQty": 2400.0,
    "OutputQty": 2038.0,
    "CancelledQty": 8.0,
    "CancelledCount": 6,
    "RemindQty": 6.0,
    "RemindCount": 9,
    "TimeoutQty": 5.0,
    "TimeoutCount": 3,
    "VoidQty": 2.0,
    "VoidCount": 1,
    "GiftQty": 3.0,
    "GiftCount": 2,
    "GuestCount": 860,
    "TableCount": 48,
    "CancelledAmount": 256.0,
    "VoidAmount": 88.0,
    "AvgProducedSeconds": 1080,
    "P50ElapsedSeconds": 900,
    "P90ElapsedSeconds": 1560,
    "MaxElapsedSeconds": 2700,
    "TimeoutRate": 0.0025,
    "CancelledRate": 0.0033,
    "VoidRate": 0.001,
    "SkipDoneCount": 0,
    "DoneCount": 2033,
    "SkipDoneRate": 0.0
  },
  "Comparison": {
    "Mode": "Range",
    "DivisorMode": "EffectiveDays",
    "CompareDivisor": 1,
    "BaselineFrom": "2026-10-08",
    "BaselineTo": "2026-10-14",
    "Comparable": true,
    "NotComparableReason": null,
    "Metrics": [
      { "Metric": "OutputQty", "Current": 2038.0, "Baseline": 1820.0, "Delta": 218.0, "DeltaPercent": 0.1198 },
      { "Metric": "CancelledQty", "Current": 8.0, "Baseline": 12.0, "Delta": -4.0, "DeltaPercent": -0.3333 },
      { "Metric": "RemindQty", "Current": 6.0, "Baseline": 5.0, "Delta": 1.0, "DeltaPercent": 0.2 },
      { "Metric": "TimeoutQty", "Current": 5.0, "Baseline": 4.0, "Delta": 1.0, "DeltaPercent": 0.25 },
      { "Metric": "VoidQty", "Current": 2.0, "Baseline": 3.0, "Delta": -1.0, "DeltaPercent": -0.3333 },
      { "Metric": "CancelledAmount", "Current": 256.0, "Baseline": 300.0, "Delta": -44.0, "DeltaPercent": -0.1467 },
      { "Metric": "AvgProducedSeconds", "Current": 1080, "Baseline": 1020, "Delta": 60, "DeltaPercent": 0.0588 }
    ]
  },
  "Loss": {
    "CancelledQty": 8.0, "CancelledCount": 6, "CancelledAmount": 256.0,
    "VoidQty": 2.0, "VoidCount": 1, "VoidAmount": 88.0,
    "TotalQty": 10.0, "TotalCount": 7, "TotalAmount": 344.0,
    "AmountMissing": false
  },
  "Rankings": {
    "Cancelled": { "Total": 8.0, "Items": [
      { "Rank": 1, "DishItemId": "0f9b1c2d-…", "DishName": "宫保鸡丁", "Qty": 3.0, "Share": 0.375 }
    ] },
    "Remind":  { "Total": 6.0, "Items": [] },
    "Timeout": { "Total": 5.0, "Items": [] },
    "Hot":     { "Total": 2038.0, "Items": [
      { "Rank": 1, "DishItemId": "7c2a…", "DishName": "宫保鸡丁", "Qty": 138.0, "Share": 0.0677 }
    ] }
  },
  "HourDistribution": [
    { "Hour": 11, "OrderCount": 40, "DetailCount": 210, "TotalQty": 250.0, "OutputQty": 220.0,
      "CancelledQty": 1.0, "RemindQty": 0.0, "TimeoutQty": 2.0, "VoidQty": 0.0 }
  ],
  "MealPeriodComparison": [
    { "MealPeriod": "Breakfast", "OrderCount": 38, "DetailCount": 190, "TotalQty": 210.0, "OutputQty": 180.0,
      "CancelledQty": 1.0, "RemindQty": 0.0, "TimeoutQty": 0.0, "VoidQty": 0.0,
      "OutputShare": 0.0883, "BaselineOutputQty": 170.0, "OutputDeltaPercent": 0.0588 }
  ]
}
```

> 示例中的 `HourDistribution` / `MealPeriodComparison` 仅示意字段（真实恒为 24 条 / 全部餐段条数），完整数组由实现按 §6.3 规则铺满。

### 6.3 字段表

| 字段 | 类型 | 说明 |
|---|---|---|
| `ErrorCode` / `Range` / `Mode` / `FromDate` / `ToDate` / `MealPeriod` / `HasData` | — | §5.1；`MealPeriod` 回显归一化后的枚举名或 `null` |
| `Today` / `PrevBusinessDate` | date / date? | 当前营业日；`FromDate` 之前最近的营业日（无 → `null`） |
| `CalcVersion` | int | Builder 当前版本（= `ReportCalcVersion.Current`） |
| `DataUpdatedAt` | datetimeoffset | 快照生成时刻（秒级，带偏移）——页脚「数据更新时间」 |
| `Kpis.*` | 见 §6.2 | §3.1 窗口合并值；**`HasData=false` 时各数值为 0、金额与均值 `null`；前端以 `HasData` 判 `--`** |
| `Comparison` | 对象 | §5.3；`Metrics` 恒 7 条（固定顺序） |
| `Loss` | 对象 | `TotalQty = CancelledQty + VoidQty`；`TotalCount = CancelledCount + VoidCount`；`AmountMissing = (CancelledQty>0 && CancelledAmountCount==0) \|\| (VoidQty>0 && VoidAmountCount==0)`；`TotalAmount = AmountMissing ? null : (CancelledAmount != null \|\| VoidAmount != null ? (CancelledAmount ?? 0)+(VoidAmount ?? 0) : null)`；`CancelledAmount = CancelledAmountCount>0 ? Σ : null`；`VoidAmount` 同 |
| `Rankings.{Cancelled,Remind,Timeout,Hot}` | 对象 | `Total` = **分母**（窗口切片 `CancelledQty` / `RemindQty` / `TimeoutQty` / `OutputQty`，即全店该类总份数，**不是** TOP10 之和）；`Items` = 该维度分桶按对应指标（`CancelledQty` / `RemindQty` / `TimeoutQty` / `OutputQty`）**> 0** 过滤 → 降序（同值按 `DishItemId` 升序 ordinal）→ 取前 10；`Rank` 1..N；`Share = Total>0 ? Round4(Qty/Total) : null`；不足 10 条有多少给多少；无数据 `Items: []`。数据源：`Dimension=Item`（`meal==null`）或 `Dimension=ItemMealPeriod` 且 `DimKey` 后缀 = 该餐别（`meal!=null`）；`DimKey` 按 `#` 拆 → `DishItemId`（前半）+ 餐别；`DishName = DimNameSnapshot`（空 → `DishName` 回退不适用时给 `null`） |
| `HourDistribution[]` | 24 条 | `Hour` 0..23 升序**铺满 24 条**（无数据小时全 0）；`meal==null` 读 `Dimension=Hour` 各 `HH` 桶；`meal!=null` 读 `Dimension=HourMealPeriod`（`DimKey = "{HH}#{meal}"`） |
| `MealPeriodComparison[]` | 数组 | **不受 `mealPeriod` 筛选影响**（恒返回窗口内 `Dimension=MealPeriod` 出现的全部 `DimKey`，顺序固定 `Breakfast, Lunch, Dinner, LateNight, Closed, Unspecified`，不存在的餐段不出）；`OutputShare = OutputQty / Σ窗口 OutputQty（全餐段，含 Unspecified）`（分母 0 → `null`）；`BaselineOutputQty` / `OutputDeltaPercent` 用 §5.3 的同一对比口径（单日 ÷ 分母、区间合计；不可比 → `null`） |

### 6.4 端点行为（写死）

- 快照：整份响应由 `ReportSnapshotStore.GetOrBuildSummaryAsync(...)` 生成并缓存（§8）；`DataUpdatedAt` = slot 生成时刻。
- 无数据：`HasData=false`，`Kpis` 全 0/null，`Rankings.*.Items=[]`，`HourDistribution` 24 条零，`MealPeriodComparison=[]`，`Comparison.Comparable=false` `NoBaseline`（新店 `NewStore`）→ 前端卡片 `--`、榜单「暂无数据」、对比「数据不足，暂无对比」。
- `range=custom` 单日（`from==to`）→ `Mode=SingleDay`，走单日对比公式。
- 读时补齐可能让首访慢（≤ 1 天聚合 ≈ 数十毫秒 × 缺失日数）；**只补窗口内且 `D<today` 的缺失日**。

---

## 7. 明细报表端点契约：`GET /api/Admin/Reports/Details`

**鉴权**：`.RequireAdminPermission(AdminPermission.ViewReports)`。

### 7.1 请求参数（query）

| 参数 | 类型 | 必填 | 缺省 | 校验 / 归一化 | 失败 Reason |
|---|---|:-:|---|---|---|
| `type` | string | **是** | — | `Cancel`\|`Remind`\|`Timeout`\|`Void`\|`All`（大小写不敏感；空/缺 → 拒） | `InvalidType` |
| `range` | string | 否 | （见下） | 与 Summary 同 token（`today`\|`prev`\|`5d`\|`7d`\|`30d`\|`3m`\|`custom`）；**与 `from`/`to` 互斥**（同时给 → `DateRangeNotAllowed`） | `InvalidRange` / `DateRangeNotAllowed` |
| `date` | yyyy-MM-dd | 否 | 今天 | 仅 `range` 非 `custom` 时生效（同 Summary） | `InvalidDate` / `DateInFuture` |
| `from` | yyyy-MM-dd | 否 | 当前营业日 | `range` 缺省时允许；`from ≤ to`；`to ≤ today`；跨度 ≤ 92 天（不强制同月——明细是下钻页，允许跨月；> 92 天 → 拒） | `InvalidFrom` / `InvalidDateRange` / `DateInFuture` / `DateRangeTooLarge` |
| `to` | yyyy-MM-dd | 否 | `from` | 同上 | `InvalidTo` |
| `mealPeriod` | string | 否 | （全部） | `Breakfast`\|`Lunch`\|`Dinner`\|`LateNight`\|`Closed`（数值列为空的行只经「全部」可见） | `InvalidMealPeriod` |
| `keyword` | string | 否 | — | `Trim()`；长度 `> 64` → 拒；匹配 `DishName` / `TableNo` / `WaiterName`（`%kw%`，`ESCAPE '\'`）；`LIKE` 通配符按字面量转义（`\` `%` `_`） | `KeywordTooLong` |
| `page` | int | 否 | 1 | 非数字 → 模型绑定 400；数字 `< 1` → **夹到 1** | — |
| `pageSize` | int | 否 | 50 | 非数字 → 400；数字 `< 1` → 夹到 50；`> 200` → **夹到 200** | — |
| `export` | string | 否 | — | 仅 `csv`（大小写不敏感）；其它 → 拒 | `InvalidExport` |
| `lang` | string | 否 | `zh-CN` | 仅 `export=csv` 的列头用；`zh-CN`\|`en-US`\|`zh-TW`；其它 → 拒（JSON 请求忽略此参数） | `InvalidLang` |

> 窗口解析复用 `ReportWindowResolver`（与 Summary 同一函数）：`range=today&date=…` / `range=prev` / `range=7d`… / `from+to`。`5d/7d/30d/3m` 与 Summary 得到的 `FromDate/ToDate` **完全一致**（B-06 的「最近7日」= B-05 的「最近7日」）。

### 7.2 响应（JSON，`export` 缺省）

```json
{
  "ErrorCode": "OK",
  "Type": "Cancel",
  "FromDate": "2026-07-01",
  "ToDate": "2026-07-21",
  "MealPeriod": null,
  "Keyword": null,
  "Page": 1,
  "PageSize": 50,
  "Total": 128,
  "DataUpdatedAt": "2026-10-21T12:03:20+08:00",
  "Coverage": {
    "MainFrom": "2026-07-01", "MainTo": "2026-07-21",
    "ArchiveFrom": null, "ArchiveTo": null,
    "Partial": false, "UncoveredFrom": null, "UncoveredTo": null, "Notice": null
  },
  "Summary": { "Count": 128, "Qty": 142.0, "Amount": 568.88, "AmountCount": 120 },
  "Rows": [
    {
      "Seq": 1, "DetailId": "…", "OrderId": "…", "PosOrderNo": "T20260701001", "LineNo": 1,
      "BusinessDate": "2026-07-01", "TableNo": "A05", "WaiterName": "张服务", "DishName": "宫保鸡丁",
      "IsGift": false, "Qty": 1.0, "UnitPrice": 58.0, "Amount": 58.0,
      "OrderCreateTime": "2026-07-01T11:15:02+08:00", "MealPeriod": "Lunch", "Stage": "Done",
      "ProducedAt": "2026-07-01T11:16:40+08:00", "ProducedSeconds": 98,
      "TotalTimeoutSeconds": 900, "IsTimeout": false, "TimeoutSeconds": null,
      "CancelledQty": 1.0, "CancelAt": "2026-07-01T11:16:40+08:00",
      "CancelBy": "PosEvent:Item.Remove", "CancelReason": "客人反馈不好吃",
      "RemindCount": 0, "RemindAt": null, "RemindBy": null,
      "VoidQty": 0.0, "VoidReasonCode": null, "VoidRemark": null, "VoidAt": null, "VoidBy": null,
      "ElapsedSeconds": 98, "Source": "Main"
    }
  ]
}
```

**`Total`** = 筛选条件下总行数（`COUNT(*)`，与 `page` 无关）。**`Rows`** = 当前页（`Total=0` 或 `page` 超末页 → `[]`，仍 200）。**`Seq`** = `(Page−1)×PageSize + i + 1`（服务端生成，跨页连续；与 `pageSize` 夹取后的值一致）。**`Summary`** = 全量筛选的 `COUNT/SUM`（**不是当前页之和**）；口径见 §7.4。**`Source`** = `Main`（本期恒 `Main`；归档实现后为 `Archive`）。**`Amount`/`UnitPrice`/`CancelAt`/`RemindAt`/`VoidAt`/`ProducedAt`/`TimeoutSeconds`/`VoidReasonCode`/`RemindBy`/`CancelBy`/`VoidBy`** 缺失为 `null`（**不写 0 占位**）。

### 7.3 五类：过滤谓词、排序、专属列（`ORDER BY` 与索引命中）

| `type` | 过滤谓词（`d`=`OrderDetail`，`o`=`OrderHeader`；`d.IsDeleted=0`） | 主排序（`ORDER BY`） | 命中索引 | 专属列（除 §7.2 公共列外） |
|---|---|---|---|---|
| `Cancel` | `d.CancelledQty > 0`（SQLite：`CAST(d.CancelledQty AS REAL) > 0`）**且** `d.CancelAt IS NOT NULL` | `d.BusinessDate DESC, d.CancelAt DESC, d.DetailId ASC` | `IX_OrderDetail_Biz_Cancel (BusinessDate, CancelAt)` | `CancelledQty`, `CancelAt`, `CancelBy`, `CancelReason`, `ElapsedSeconds = (CancelAt − OrderCreateTime).TotalSeconds`（≥0，整秒；`OrderCreateTime` 空 → `null`） |
| `Remind` | `d.RemindAt IS NOT NULL AND d.RemindCount > 0` | `d.BusinessDate DESC, d.RemindAt DESC, d.DetailId ASC` | `IX_OrderDetail_Biz_Remind (BusinessDate, RemindAt)` | `RemindCount`, `RemindAt`, `RemindBy`, `ElapsedSeconds = (RemindAt − OrderCreateTime).TotalSeconds` |
| `Timeout` | `d.TimeoutSeconds IS NOT NULL AND d.IsTimeout = 1` | `d.BusinessDate DESC, d.TimeoutSeconds DESC, d.DetailId ASC` | `IX_OrderDetail_Biz_Timeout (BusinessDate, TimeoutSeconds)` | `ProducedAt`, `ProducedSeconds`, `TotalTimeoutSeconds`, `TimeoutSeconds`, `ElapsedSeconds = TimeoutSeconds`（超时秒数） |
| `Void` | `d.VoidQty > 0`（`CAST(... AS REAL) > 0`）**且** `d.VoidAt IS NOT NULL` | `d.BusinessDate DESC, d.VoidAt DESC, d.DetailId ASC` | `IX_OrderDetail_Biz_Void (BusinessDate, VoidAt)` | `VoidQty`, `VoidReasonCode`, `VoidRemark`, `VoidAt`, `VoidBy`, `ElapsedSeconds = ProducedSeconds`（出品耗时，未出品 `null`） |
| `All` | 无额外谓词（**通用 = 窗口内全部明细行**） | `d.BusinessDate DESC, o.OrderCreateTime DESC, o.PosOrderNo ASC, d.LineNo ASC, d.DetailId ASC` | `IX_OrderDetail_Biz` + `UX_OrderHeader_Store_PosNo` | 全字段（§7.2 全部）；`ElapsedSeconds = ProducedSeconds` |

- **公共 WHERE**：`d.BusinessDate >= @from AND d.BusinessDate <= @to`（**必带** → 命中 `IX_OrderDetail_Biz*`）+ `d.IsDeleted = 0` + `o.OrderId = d.OrderId`（`INNER JOIN OrderHeader o ON o.OrderId = d.OrderId`，取 `o.PosOrderNo`, `o.OrderCreateTime`）+ 可选 `d.MealPeriod = @meal`（按枚举名字符串）+ 可选 keyword。
- **SQLite decimal 陷阱**（沿用已合并 `AdminOutboxService.GetVoidsAsync` 坑）：`decimal` 列在 SQLite 是 TEXT → 数值比较/`> 0` 一律 `CAST(x AS REAL)`；Dapper 读出的 decimal 列先按 `string`/`double` 读再 `decimal.Parse`/转换（同 `SoldOutAdminService` 既有写法）。
- **不排序 `DateTimeOffset` 列**（`OrderCreateTime`/`CancelAt` 等）跨引擎一致性问题：排序键只用 `BusinessDate`（`DateOnly`→TEXT）、`CancelAt`/`RemindAt`/`VoidAt`（同格式 ISO 文本，秒级统一 → 文本序 = 时间序，**前提是 `TruncateToSeconds` 已统一**，既有写入均如此）、`TimeoutSeconds`（INT）、`PosOrderNo`/`LineNo`/`DetailId`；`All` 的 `o.OrderCreateTime` 为 TEXT ISO（同格式）排序可用但**跨引擎文本序**在 SQL Server 是 `datetimeoffset` 真类型 → 两引擎同结果（等值/大小比较一致）；若实现嫌险：`All` 排序改 `d.BusinessDate DESC, o.PosOrderNo ASC, d.LineNo ASC, d.DetailId ASC`（推荐，**全列文本/整型**，跨引擎逐字一致）。
- **禁 N+1**：单条 SQL（`JOIN` + `COUNT/SUM` 分两条），无循环查询。
- **`keyword` 匹配**：`(d.DishName LIKE @kw ESCAPE '\' OR d.TableNo LIKE @kw ESCAPE '\' OR d.WaiterName LIKE @kw ESCAPE '\')`；`@kw = "%" + EscapeLike(trimmed) + "%"`；在 `BusinessDate` 区间内再过滤（≤13.5 万行/90 天，可接受，PRD §13.6.7 明示）。

### 7.4 `Summary` 口径（按 type；**全量筛选**，缓存键不含 `page/pageSize`）

| `type` | `Count` | `Qty` | `Amount` | `AmountCount` |
|---|---|---|---|---|
| `Cancel` | `COUNT(*)`（= `Total`） | `Σ d.CancelledQty` | `Σ d.Amount`（`Amount IS NOT NULL` 的行；无样本 → `null`） | `COUNT(d.Amount IS NOT NULL)` |
| `Remind` | `COUNT(*)` | `Σ d.Qty` | 同上 | 同上 |
| `Timeout` | `COUNT(*)` | `Σ (d.Qty − d.CancelledQty)` | 同上 | 同上 |
| `Void` | `COUNT(*)` | `Σ d.VoidQty` | 同上 | 同上 |
| `All` | `COUNT(*)` | `Σ d.Qty` | 同上 | 同上 |

`Amount = AmountCount > 0 ? Σ : null`（**缺失 ≠ 0**，D13）；`AmountCount < Count` 表示部分行缺金额（前端可在页脚加脚注「部分行无金额数据」）。

### 7.5 `export=csv` 行为

- 触发：`export=csv`（大小写不敏感）；**忽略 `page`/`pageSize`**（全量导出）；排序与过滤与 JSON 完全一致；不受快照缓存约束（直接流式查，`DataUpdatedAt` 取生成时刻 → 写入响应头 `X-Kds-DataUpdatedAt: <ISO>`）。
- 响应头：`200 OK`；`Content-Type: text/csv; charset=utf-8`；`Content-Disposition: attachment; filename="report-{Type}-{FromDate}_{ToDate}.csv"`（文件名 ASCII，例 `report-Cancel-2026-07-01_2026-07-21.csv`）；`Cache-Control: no-store`。
- 编码：**UTF-8 带 BOM**（`EF BB BF`，Excel 直接打开不乱码）；行结束 `\r\n`；字段含 `,`/`"`/`\r`/`\n` 或首尾空格 → 双引号包裹且内部 `"` 双写；**不做任何数字格式化**（de-DE 千分位等一律不做），decimal 用 `InvariantCulture` 原值（`58.00` → `58.00`? → 统一 `G29`/`0.############`：**去掉末尾多余 0**，如 `58.0`→`58`，`20.88`→`20.88`）；时间列：`BusinessDate` 用 `yyyy-MM-dd`，其余时间用 `yyyy-MM-dd HH:mm:ss`（本地时区，不带偏移）；`null` → 空单元格（**不写 `—`、不写 0**）。
- `Seq`：从 1 连续到 `Total`（全量导出即 1..Total）。**不含合计行**（合计只在页面页脚；CSV 只含数据行 + 1 行表头）。
- 列头（`lang` 指定，缺省 `zh-CN`；从 §12 语言包 key 取；下面给列顺序）：

| type | 列头（zh-CN，`;` 分隔表示列顺序） |
|---|---|
| `Cancel` | 序号, 日期, 单号, 台号, 服务员, 菜品, 数量, 单价, 小计, 下单时间, 退菜时间, 退菜人, 退菜原因, 等待时长(秒) |
| `Remind` | 序号, 日期, 单号, 台号, 服务员, 菜品, 数量, 单价, 小计, 下单时间, 催单时间, 催单人, 催单次数, 已等待(秒) |
| `Timeout` | 序号, 日期, 单号, 台号, 服务员, 菜品, 数量, 单价, 小计, 下单时间, 制作完成时间, 出品耗时(秒), 超时阈值(秒), 超时秒数 |
| `Void` | 序号, 日期, 单号, 台号, 服务员, 菜品, 数量, 报损份数, 单价, 小计, 下单时间, 报损时间, 报损人, 报损原因, 备注 |
| `All` | 序号, 日期, 单号, 台号, 服务员, 菜品, 数量, 单价, 小计, 下单时间, 工序, 退菜份数, 退菜原因, 催单次数, 超时秒数, 报损份数, 报损原因 |

- 列 → JSON 字段映射（固定，实施逐列照抄）：`序号=Seq` · `日期=BusinessDate` · `单号=PosOrderNo` · `台号=TableNo` · `服务员=WaiterName` · `菜品=DishName` · `数量`（**Cancel 取 `CancelledQty`（退菜份数），其余 type 取 `Qty`**）· `单价=UnitPrice` · `小计=Amount` · `下单时间=OrderCreateTime`（`yyyy-MM-dd HH:mm:ss`）· `退菜时间=CancelAt` · `退菜人=CancelBy` · `退菜原因=CancelReason` · `等待时长(秒)=ElapsedSeconds` · `催单时间=RemindAt` · `催单人=RemindBy` · `催单次数=RemindCount` · `制作完成时间=ProducedAt` · `出品耗时(秒)=ProducedSeconds` · `超时阈值(秒)=TotalTimeoutSeconds` · `超时秒数=TimeoutSeconds` · `报损份数=VoidQty` · `报损时间=VoidAt` · `报损人=VoidBy` · `报损原因`（见下）· `备注=VoidRemark` · `工序=Stage`。
  - **`报损原因` 列两处形态不同（写死）**：JSON 响应 `VoidReasonCode` 回**数字码**（`int?`；`null` = 待归因），前端用既有 `void.reason.*` key 本地化；CSV 的「报损原因」列回**本地化文案**（按 `lang` 取 `void.reason.*` 的值；未知码回数字字符串；`null` → 空单元格）。`VoidRemark` 恒为独立一列（Void 表的「备注」）。
- 导出权限：同端点（`ViewReports`）。导出无大小上限（窗口 ≤ 92 天）；超时由请求 `CancellationToken` 控制。

### 7.6 跨归档 `Coverage`（本期只留抽象，见 §9）

- `RetentionStartDate = today − StoreConfig.OrderRetentionDays`（默认 90）。
- `ReportDetailPlanner.Plan(from, to, retentionStart)`：全在主库 → `[Main(from..to)]`；`from < RetentionStartDate` → 主库段 `[max(from, RetentionStartDate)..to]` + 归档段 `[from..RetentionStartDate−1]`（按 `ArchiveVolume.VolumeMonth` 切月）。
- 本期归档数据源未实现：若存在归档段 → **夹取**到主库段 + `Coverage{ MainFrom=max(from,RetentionStartDate), MainTo=to, ArchiveFrom=null, ArchiveTo=null, Partial=true, UncoveredFrom=from, UncoveredTo=RetentionStartDate−1, Notice="ArchiveUnavailable" }`；**仍然 200**，`Rows/Total/Summary` 只含主库段；前端 `Coverage.Partial=true` **必须**渲染黄条提示（`adm.report.archivePending`，§11）。
- 阶段⑥接入 `ArchiveReportDetailSource` 后：`ArchiveFrom/ArchiveTo` 填实际覆盖，`Partial=false`，`Notice=null`；卷缺失/损坏 → `Partial=true` + `Notice="ArchiveVolumeMissing"|"ArchiveVolumeCorrupted"`（**不得**静默返回空 — PRD §13.6.4 ⑥）。
- 跨段 `Summary` = 各段 `Summary` 相加（`Amount` 任一段无样本 → 该段 `null`；合计算 `AmountCount`=0 则 `null`）；跨段排序合并（本期不触发）。`Source` 在 `Rows` 上逐行标注（`Main`/`Archive`）。

### 7.7 错误汇总（`Details`）

`InvalidType` / `InvalidRange` / `DateRangeNotAllowed` / `InvalidDate` / `DateInFuture` / `InvalidFrom` / `InvalidTo` / `InvalidDateRange` / `DateRangeTooLarge` / `InvalidMealPeriod` / `KeywordTooLong` / `InvalidExport` / `InvalidLang` → 全部 `400 VALIDATION_FAILED`（`Reason` 见 §7.1 表）。**无 404/409 场景**（空结果 = 200 + `Total=0` + `Rows=[]` + `Summary{Count=0,Qty=0,Amount=null,AmountCount=0}`）。

---

## 8. 报表快照契约（`ReportSnapshotStore`，`IMemoryCache`）

### 8.1 结构

```
slot key   = rpt:{storeId}:{from:yyyyMMdd}:{to:yyyyMMdd}:{meal}        // meal = 枚举名 或 All
slot value = ReportSnapshotSlot { string SlotKey; DateTimeOffset DataUpdatedAt; DateTimeOffset ExpiresAt; }
summary key= {slotKey}:sum                                              // 聚合报表整份 SummaryDto
detail key = {slotKey}:det:{type}:{kwNorm}:{page}:{pageSize}           // 明细 JSON 页
summary key= {slotKey}:det:{type}:{kwNorm}:sum                          // 明细 Summary（全量筛选）
（kwNorm = keyword.Trim().ToLowerInvariant()，空 → "-"；页码/页大小用夹取后的最终值）
```
- **TTL = 5 分钟**（`AbsoluteExpirationRelativeToNow = 5min`，自**生成时刻**起，不滑动）。所有子键的过期时间 = slot 的剩余寿命（子键写入时用 `AbsoluteExpiration = slot.ExpiresAt`）。
- **首次访问同步生成**：`GetOrBuildSummaryAsync(...)` 在 slot 不存在/过期时：`DateTimeOffset gen = TruncateToSeconds(now)` → 建 slot（`DataUpdatedAt=gen`, `ExpiresAt=gen+5min`）→ 计算 Summary → 写入 `{slotKey}:sum`。**同一 slot 下** `Details` 首次请求只建明细子键，`DataUpdatedAt` 一律取 **slot 的**（不是子键生成时刻）→ 「卡片 10:00、明细 10:05」不可能出现。
- **单飞**：slot 与每个子键的缓存值是 `Lazy<Task<T>>`（`GetOrCreate` 存 `Lazy`，调用 `.Value`）；工厂抛异常 → 立即 `cache.Remove(key)` 并向上抛（不缓存失败）。并发首访只算一次。
- **`DataUpdatedAt` 语义** = *本快照（这一份页面数据）的同步生成时刻*（不是数据变更时刻、不是 DB 写入时刻）；前端页脚「数据更新时间 = HH:mm:ss」= `DataUpdatedAt`。含义：用户看到的数据最多滞后 5 分钟（PRD §13.6.8 ⑥）。
- **失效触发**：只有 ① TTL 到期（5 分钟）② 进程重启（内存清空）③ 测试可调 `ReportSnapshotStore.Invalidate(storeId)`。**不落库、不手动失效**；`CompareDivisorMode`/`MealPeriods` 变更最迟 5 分钟后生效（可接受）。前端：打开页面立即请求一次 + `setInterval(5*60*1000)`（B-03 已有同款写法，`admin.html:3497`）。
- **导出 `export=csv` 不走快照**（全量、流式、不计 TTL）；响应头带当次生成时刻 `X-Kds-DataUpdatedAt`（页面 CSV 提示可显示它）。
- **StoreId 来源**：`MasterSnapshot.Store.StoreId` 回退 `StoreConfig.StoreId`（同 `AdminOverviewService` 既有取法）。

### 8.2 与 B-03 的关系（不改已合并实现）

`/api/Admin/overview` 不加缓存、不改 DTO（`UpdatedAt` 仍 = now）。报表页与概览的数字口径相同（同一 Builder），差异只有时点（overview 读 L3 滚动行 ≤ 5 分钟延迟；报表今日实时）。**可在 UI 文案区分**（概览「数据更新于」，报表「数据更新时间」用 `DataUpdatedAt`）。

---

## 9. 归档卷切换接口预留（`ReportDataSource` 抽象）

**本期只留抽象**（归档子系统属阶段⑥）：

```csharp
namespace Kds.Api.Reporting;

/// <summary>明细查询的数据源段（主库 / 某个归档卷）。</summary>
public sealed record ReportDetailSegment(string Kind, DateOnly From, DateOnly To, string? VolumeMonth = null);

/// <summary>按日区间规划查询段（唯一分段逻辑，Summary/Details 共用）。</summary>
public sealed class ReportDetailPlanner
{
    /// <param name="retentionStart">today − StoreConfig.OrderRetentionDays（主库明细最早保留日）</param>
    public static IReadOnlyList<ReportDetailSegment> Plan(DateOnly from, DateOnly to, DateOnly retentionStart);
    // 全在主库 → [Main(from..to)]
    // from < retentionStart → [Archive(按月切, from..retentionStart-1)... , Main(max(from,retentionStart)..to)]
}

/// <summary>明细数据源抽象：本期只实现主库（Main）；归档卷实现留阶段⑥。</summary>
public interface IReportDetailDataSource
{
    string Kind { get; }                                   // "Main" | "Archive"
    bool IsAvailable { get; }                              // 本期 Main=true；Archive 实现未注册 → 无该实例
    Task<int> CountAsync(ReportDetailQuery q, CancellationToken ct);
    Task<ReportDetailSummaryRow> SumAsync(ReportDetailQuery q, CancellationToken ct);   // Count/Qty/Amount/AmountCount
    Task<IReadOnlyList<ReportDetailRow>> PageAsync(ReportDetailQuery q, CancellationToken ct); // 已含 SQL 排序与分页
    IAsyncEnumerable<ReportDetailRow> StreamAsync(ReportDetailQuery q, CancellationToken ct);  // CSV 全量
}
```

- 本期：`MainReportDetailSource : IReportDetailDataSource`（`Kind="Main"`，`IsAvailable=true`）——本卡 §7 的 SQL 全在这里。`AdminReportService` 调 `ReportDetailPlanner.Plan(...)` → 有 `Archive` 段且容器里没有可用的 `Archive` 数据源 → 按 §7.6 夹取 + `Coverage.Partial/Notice="ArchiveUnavailable"`。
- 阶段⑥接入：新增 `ArchiveReportDetailSource`（`Kind="Archive"`）；卷的 `Status ∈ {Writing, Sealed, Uploaded}` 可查，`Corrupted` → 该段 `Notice="ArchiveVolumeCorrupted"`；`Deleted`/缺失 → `Notice="ArchiveVolumeMissing"`；跨段分页：分段取数后内存合并（每段 `PageAsync` 取 `skip..skip+size` 窗口，按统一排序键归并），`Count/Sum` 为各段之和；**同页上限**：归档段同时 ATTACH ≤ 3 卷（PRD §14.1.6）。
- 约束：`ReportDetailQuery` 只含 `Type/From/To/MealPeriod/Keyword/Page/PageSize/Skip`（不含 `export`）；`StreamAsync` 不做 `ORDER BY` 变更。

---

## 10. 权限、端点注册与错误

| 端点 | 方法 | 策略（`AdminEndpointPolicy`） | 备注 |
|---|---|---|---|
| `/api/Admin/Reports/Summary` | GET | `.RequireAdminPermission(AdminPermission.ViewReports)` | 安全方法，无需 `X-Kds-Request` 头 |
| `/api/Admin/Reports/Details` | GET | 同上 | 同上；`export=csv` 同策略 |
| `/api/Admin/overview`（既有） | GET | **不动**（C9 / Q4） | 现无元数据 = 不校验会话/权限 |
| `/api/Admin/Reports/Daily`、`/Reports/Dashboard`、`/Reports/Range` | — | **不注册** | C7：PRD 08 的 Daily/Dashboard 由 Summary + overview 吸收 |

注册：`KdsApiHost` 加 `builder.Services.AddMemoryCache()` 及 §4.1 的 DI；`KdsEndpoints.MapKdsApi` 末尾调 `app.MapAdminReportEndpoints()`（新文件 `src/Kds.Api/Endpoints/AdminReportEndpoints.cs`，照 `SoldOutAdminEndpoints` 风格：只有 `Success/Failure` 两个私有助手，校验全在 `AdminReportService`）。
`ErrorCodeHttpStatus.Map` / `ErrorCode` 枚举 **不改**（D15：全部 `VALIDATION_FAILED` 400）。

---

## 11. UI 契约（B-04 / B-05 / B-06 三页所需数据形状；页面由 coder 落地）

> 通用硬规则（§13.6.8 ①⑨）：**界面文案一律「日 / 月」，禁止出现「营业日」「营业月」字样**（按钮、卡片标题、表头、页脚、提示全部）；后台按营业日筛选（`from/to/date` 都是营业日）。数值格式：份数整数不带小数（`2,038`）、小数最多 1 位；比率 `x.x%`（`TimeoutRate×100`，1 位）；时长 `MM 分`（秒÷60 取 0 位，`AvgProducedSeconds/P50/P90`）；金额 `¥1,842.00`（`null` → `—`）；无数据 → `--`（KPI 卡）/ `暂无数据`（榜单、图表）。

### 11.1 导航与视图

- `admin.html` `NAV`：新增分组 `报表`（`adm.nav.report` 已存在）→ items：`{id:'reports', label:'报表', i18n:'adm.report.daily'}`、`{id:'reportDetail', label:'明细', i18n:'adm.report.detail'}`；`NAV_PERM`：`reports:'VIEW_REPORTS'`、`reportDetail:'VIEW_REPORTS'`；`VIEWS` 新增 `reports:viewReports`、`reportDetail:viewReportDetail`。
- **B-04 与 B-05 = 同一个 `reports` 视图**（C6）——由时间控件 token 决定 `Mode`：选 `今日/昨日/单日` → 单日形态（B-04）；选 `最近5日/…/区间` → 区间形态（B-05）。

### 11.2 `reports` 视图（B-04 日报 + B-05 区间）

**状态**：`S.rp = { range:'today', date:'', from:'', to:'', meal:'', data:null, state:'idle', error:'' }`；请求 URL 由 `range` + `date`（单日锚点）或 `from/to`（`custom`） + `mealPeriod` 拼 `GET /api/Admin/Reports/Summary`；**`S.rp.data` 一次装下整页**（卡片/榜单/损耗/时段/餐段全来自这一份响应 → 页面内天然同快照）。

**头部与筛选控件（逐字）**：

| 控件 | 文案（key） | 值 / 行为 |
|---|---|---|
| 页面标题 | `报表`（`adm.report.title`，新增） | — |
| 时间按钮组（单选互斥） | `昨日`、`今天`、`最近5日`、`最近7日`、`最近30日`、`最近3月`、`选择日期` | `range=prev`、`today`、`5d`、`7d`、`30d`、`3m`、`custom`；**默认选中 `今天`**；`昨日` 无 `PrevBusinessDate` → 置灰 |
| 选择日期 | 单日控件（`<input type="date">`）→ `range=custom&from=d&to=d`；区间控件（`type=date` 两枚，限同一月份）→ `range=custom&from=&to=` | 默认最大 = `Today`；前端先校验（同月 / ≤31 / ≤92 天 / 不早于 `RetentionStart` 可查范围不拦，由 `Coverage` 提示）→ 非法 toast `adm.report.crossMonth` / `adm.report.rangeTooLarge`；API 400 时 toast `adm.report.rangeInvalid` |
| 餐别下拉 | `全部`（= 空）/ `早餐` / `午餐` / `晚餐` / `夜宵`（`Breakfast/Lunch/Dinner/LateNight`） | 默认 `全部`（§13.6.8 ③）；切换重拉（留当前时间窗口） |
| 导出按钮 | `导出 CSV`（`adm.report.exportCsv` 已存在） | **前端本地导出**：把 `S.rp.data` 拼 CSV（`csvDownload('KDS_报表_'+from+'_'+to+'.csv', rows)`，既有函数 `admin.html:683`）；列：`区块, 指标, 数值, 基准, 变化率`（KPI 区）+ 四榜（`榜单, 排名, 菜品, 份数, 占比`）+ 损耗 + 时段 + 餐段；文件末注 `数据更新时间,{DataUpdatedAt}`；**不新增服务端导出端点**（Q8） |
| 数据更新时间 | `数据更新时间` + `HH:mm:ss`（`DataUpdatedAt` 本地时间） | 页脚/头部右侧；每 5 分钟自动重拉 + 页面可见性恢复时重拉（同 B-03 `setInterval`） |
| 区间回显 | 头部副标题 `{FromDate} ~ {ToDate}`（单日只显示 `{FromDate}`） | — |

**区块与数据绑定**：

| 区块 | 标题 key | 绑定字段 | 渲染规则 |
|---|---|---|---|
| ① KPI 卡（6 张，PRD §13.6.7 ② 的 KPI） | `adm.report.kpi.outputQty` 出品数 ← `Kpis.OutputQty`（副行 `Comparison.Metrics[OutputQty]`）· `adm.report.kpi.cancelledQty` 退单数 ← `Kpis.CancelledQty`（副行：`CancelledRate` 百分比 + 对比 `CancelledQty`）· `adm.report.kpi.remindQty` 催单数 ← `Kpis.RemindQty`（副行 `{RemindCount} 次` + 对比）· `adm.report.kpi.timeoutQty` 超时数 ← `Kpis.TimeoutQty`（副行 `TimeoutRate` + 对比）· `adm.report.kpi.cancelledAmount` 退菜金额 ← `Kpis.CancelledAmount`（`null` → `—`；对比 `CancelledAmount`）· `adm.report.kpi.voidQty` 报损数 ← `Kpis.VoidQty`（副行 `VoidAmount` 或 `—`；对比） | `HasData=false` → 主值 `--`、副行空；`Comparison.Comparable=false` → 副行 `数据不足，暂无对比`（`adm.report.compare.insufficient`）；否则副行 `较7日均值`/`较上周期`（`Comparison.Mode` 选 key：`adm.report.compare.day` / `adm.report.compare.period`）+ `↑/↓ {DeltaPercent 绝对值×100 1位}%`（**份数类用 `DeltaPercent`；`AvgProducedSeconds` 用 `Delta` 秒 → 折算分钟 1 位**；`DeltaPercent=null` → 只显示 `—`） |
| ② 核心指标行（小字 KPI，线框第二行） | `adm.report.sec.kpi` | `Kpis.OrderCount` 订单 · `Kpis.DetailCount` 明细 · `Kpis.OutputQty` 出品（份）· `Kpis.CancelledQty` 退单 · `Kpis.VoidQty` 报损 · `Kpis.AvgProducedSeconds` 平均出品（`MM 分`，`null` → `--`）· `Kpis.P50ElapsedSeconds` P50 · `Kpis.P90ElapsedSeconds` P90 · `Kpis.TimeoutRate` 超时率 · `Kpis.SkipDoneRate` 越级完成（`null`/0 → `--`/`0.0%`） | 口径注释：`平均出品 = 总出品时长（起菜→制作完成）`（`adm.report.kpi.avgNote`，线框 §4.3 要点） |
| ③ 损耗总览 | `adm.report.sec.loss` | `Loss.CancelledQty/CancelledAmount`（退菜）· `Loss.VoidQty/VoidAmount`（报损）· `Loss.TotalQty/TotalAmount`（合计）· `Loss.AmountMissing` | 三格一行：「退菜 {qty} 份 / ¥{amt}」「报损 {qty} 份 / ¥{amt}」「合计 {qty} 份 / ¥{amt}」；金额 `null` → `—`；`AmountMissing=true` → 底部脚注 `adm.report.amountMissing`（「部分行无金额数据」）+ `adm.report.amountFromPos`（「金额数据来自 POS」） |
| ④ 四张排行榜（4 卡，2×2 或横排） | `adm.report.sec.rank.cancel` 退单菜品 TOP10 ← `Rankings.Cancelled` · `adm.report.sec.rank.remind` 催单菜品 TOP10 ← `Rankings.Remind` · `adm.report.sec.rank.timeout` 易超时菜品 TOP10 ← `Rankings.Timeout` · `adm.report.sec.rank.hot` 热销菜品 TOP10 ← `Rankings.Hot` | 每行：`Rank` · `DishName` · `{Qty} 份` · `{Share×100 1 位}%`（`adm.report.rank.share`）；`Share = Qty / Total`（**分母 = 卡片 `Total` 字段，不由前端用 TOP10 之和重算**）；`Items.length === 0` → 「暂无数据」占位（`adm.report.empty`），不显示空框；不足 10 条 → 有几条画几条；`HasData=false` → 四卡全「暂无数据」 |
| ⑤ 时段分布（柱状，24 小时） | `adm.report.sec.hour` | `HourDistribution[]`（`Hour` 0..23，`OutputQty` 柱高、`TotalQty`/`CancelledQty`/`TimeoutQty` 可做 tooltip） | 只画有数据的小时区间（首末非零小时之间）；全 0 → 「暂无数据」；**餐别选中时**本卡数据已按餐别过滤（`HourMealPeriod`），标题旁 hint 显示当前餐别 |
| ⑥ 餐段对比（柱状） | `adm.report.sec.meal` | `MealPeriodComparison[]`：`MealPeriod`（key `adm.report.meal.*`）、`OutputQty`、`BaselineOutputQty`（灰柱/「上期」）、`OutputDeltaPercent`（↑↓） | **餐别 ≠ 全部时隐藏本卡**（只选一个餐段时「餐段对比」无意义；`mealPeriod` 筛选不影响该数组内容）；`BaselineOutputQty=null` → 只画当前柱 + 「数据不足，暂无对比」；全空 → 「暂无数据」 |
| 空态 | — | `HasData=false` | 六区块全空态：KPI `--`、榜单/图表「暂无数据」、对比「数据不足，暂无对比」 |
| 加载/错误 | `adm.report.loading` / `adm.report.loadFailed` + `adm.report.retry` | `state=loading/error` | 错误条 + 重试按钮（同 B-03 模式） |

**空数据判定**：KPI 主值是否 `--` 一律看 `HasData`，**不看数值是否为 0**。

### 11.3 `reportDetail` 视图（B-06 明细 5 类）

**状态**：`S.rd = { type:'Cancel', range:'7d', date:'', from:'', to:'', meal:'', keyword:'', page:1, pageSize:50, data:null, state:'idle', error:'' }`。切 `type` 重置 `page=1`；`keyword` 输入防抖 300ms 后重拉（重置 `page=1`）。

**头部与筛选控件（逐字）**：

| 控件 | 文案 / key | 值 |
|---|---|---|
| 5 个 Tab（互斥） | `退菜` `催单` `超时` `报损` `通用`（`adm.report.tab.cancel/remind/timeout/void/all`） | `type=Cancel/Remind/Timeout/Void/All`；默认 `Cancel` |
| 时间 | 同 §11.2 的时间按钮组（默认 `最近7日`）→ `range=7d`；`选择日期` → `range=custom&from=&to=`（明细允许跨月，≤92 天） | 默认 `range=7d` |
| 餐别下拉 | 同 §11.2 | 默认 `全部` |
| 关键字 | 占位 `菜品 / 台号 / 服务员`（`adm.report.detail.keywordPlaceholder`），≤64 字 | `keyword=`；超长前后端都拦（toast `adm.report.keywordTooLong`） |
| 导出按钮 | `导出`（`adm.report.detail.export`） | `window.open`/`<a>` 指向 `…/Details?{当前 type, range/from/to, mealPeriod, keyword}&export=csv`（**全量、非当前页**；浏览器下载，无需 JS 解析） |
| 页码与每页 | `每页`（`adm.report.detail.page`）50/100/200 下拉 + `‹ 1 2 3 … n ›` | `page`/`pageSize`（>200 夹 200 由服务端兜底；前端选项只到 200） |
| 数据更新时间 | `数据更新时间 HH:mm:ss` ← `DataUpdatedAt`（**表格底部 + 页面底部都显示**，PRD §13.6.8 ⑥） | 同上刷新规则 |
| 跨归档提示 | `adm.report.archivePending` | `Coverage.Partial=true` 时黄条：「更早的数据需归档卷支持，当前版本暂不可查（已显示 {MainFrom} 起）」；`Notice=ArchiveVolumeMissing/Corrupted` 对应 key |

**表格列（按 type；列头用 §12 key）**：

| type | 列（从左到右） |
|---|---|
| `Cancel` | 序号 · 日期 · 单号 · 台号 · 服务员 · 菜品 · 数量（`CancelledQty`）· 单价 · 小计 · 下单时间（`HH:mm:ss`）· 退菜时间 · 退菜人 · 退菜原因 · 等待时长（秒→`x 分`） |
| `Remind` | 序号 · 日期 · 单号 · 台号 · 服务员 · 菜品 · 数量（`Qty`）· 单价 · 小计 · 下单时间 · 催单时间 · 催单人 · 催单次数 · 已等待（秒） |
| `Timeout` | 序号 · 日期 · 单号 · 台号 · 服务员 · 菜品 · 数量（`Qty−CancelledQty`… **展示用 `Qty`**，口径见 §7.4）· 单价 · 小计 · 下单时间 · 制作完成时间 · 出品耗时（`ProducedSeconds`）· 超时阈值 · 超时秒数（`TimeoutSeconds`） |
| `Void` | 序号 · 日期 · 单号 · 台号 · 服务员 · 菜品 · 数量（`Qty`）· **报损份数**（`VoidQty`）· 单价 · 小计 · 下单时间 · **报损时间**（`VoidAt`）· **报损人**（`VoidBy`）· **报损原因**（`VoidReasonCode` → `void.reason.*` 语言包；`null` → `adm.void.pendingReason`「待归因」）· 备注（`VoidRemark`） |
| `All` | 序号 · 日期 · 单号 · 台号 · 服务员 · 菜品 · 数量 · 单价 · 小计 · 下单时间 · 工序（`Stage`）· 退菜份数 · 催单次数 · 超时秒数 · 报损份数 · 报损原因 |

- **序号**：直接渲染 `Row.Seq`（服务端跨页连续，**前端不得用 `index+1`**）。
- **页脚合计**：`合计：{Summary.Count} 条 / {Summary.Qty} 份 / ¥{Summary.Amount}`（`Amount=null` → `—`；`AmountCount < Count` → 脚注 `adm.report.amountMissing`）；**来自 `Summary` 字段，不累加当前页**；翻页 `Summary` 不变。
- **操作人合成值**：`CancelBy`/`RemindBy`/`VoidBy` 以 `PosEvent:` 开头 → 显示 `POS 推送`（`adm.report.detail.operatorPos`），管理端账号名原样显示（C14）。
- **金额**：`UnitPrice`/`Amount` 为 `null` → 显示 `—`（**不显示 0**，D13）。
- **空态**：`Total=0` → 表格区「暂无明细」（`adm.report.detail.noRows`），页脚 `合计：0 条 / 0 份 / —`。
- **`Coverage`**：`Partial=true` 必须黄条（见上）；`Notice=null` 且 `Partial=false` 不显示。
- **跳页**：`page > 末页`（服务端回 `Rows=[]`）→ 前端回到第 1 页或显示空页（建议：响应 `Total` 重算末页并重拉一次，避免空白页）。
- **餐别**：`mealPeriod` 参数原样传；`Closed` 不提供在下拉（无 UI 入口）。

---

## 12. 多语言 key（`docs/Design/lang/{zh-CN,en-US,zh-TW}.json`，三语同步；`admin.html` 的 `ADM_I18N_EXTRA` 其余 3 语同步）

> 规则沿用 `SoldOutLanguagePackTests`：三语 key 集全等、无重复、非空、≤200 字、占位符逐 key 一致（`{n}` / `{date}`）。**已有的复用（不改值）**：`adm.report.exportCsv`、`adm.report.daily`、`adm.report.range`、`adm.report.detail`、`adm.report.noCompare`、`adm.report.col.orderCount`、`adm.report.col.timeoutRate`、`adm.report.col.cancelRate`、`adm.report.col.timeoutCount`、`adm.report.col.voidQty`、`adm.report.col.cancelQty`、`adm.nav.report`、`void.reason.*`（9 键，沿用）、`adm.void.pendingReason`、`adm.void.col.voidAt`、`adm.void.col.voidBy`、`adm.void.col.voidQty`、`adm.void.col.reason`。**改值（2 个既有键，C8）**：`adm.report.col.businessDate` → 「日期 / Date / 日期」；`adm.report.newStoreHint` → 「数据不足，暂无对比 / Not enough data to compare yet / 資料不足，暫無對比」。**保留不用不删**：`adm.report.dim.*`（5 键）、`adm.report.col.avgWait/itemQty/p90Wait/voidAmount/cancelQty`（`cancelQty` 复用）。

**新增 key（三语逐字，共 104 个）**：

| key | zh-CN | en-US | zh-TW |
|---|---|---|---|
| `adm.report.title` | 报表 | Reports | 報表 |
| `adm.report.range.prev` | 昨日 | Previous day | 昨日 |
| `adm.report.range.today` | 今天 | Today | 今天 |
| `adm.report.range.5d` | 最近5日 | Last 5 days | 最近5日 |
| `adm.report.range.7d` | 最近7日 | Last 7 days | 最近7日 |
| `adm.report.range.30d` | 最近30日 | Last 30 days | 最近30日 |
| `adm.report.range.3m` | 最近3月 | Last 3 months | 最近3月 |
| `adm.report.range.custom` | 选择日期 | Pick dates | 選擇日期 |
| `adm.report.filter.meal` | 餐别 | Meal | 餐別 |
| `adm.report.meal.all` | 全部 | All | 全部 |
| `adm.report.meal.breakfast` | 早餐 | Breakfast | 早餐 |
| `adm.report.meal.lunch` | 午餐 | Lunch | 午餐 |
| `adm.report.meal.dinner` | 晚餐 | Dinner | 晚餐 |
| `adm.report.meal.lateNight` | 夜宵 | Late night | 夜宵 |
| `adm.report.meal.closed` | 非营业时段 | Closed hours | 非營業時段 |
| `adm.report.meal.unspecified` | 未分类 | Unspecified | 未分類 |
| `adm.report.dataUpdatedAt` | 数据更新时间 | Data updated at | 資料更新時間 |
| `adm.report.refresh` | 刷新 | Refresh | 重新整理 |
| `adm.report.loading` | 加载中… | Loading… | 載入中… |
| `adm.report.loadFailed` | 报表加载失败 | Failed to load report | 報表載入失敗 |
| `adm.report.retry` | 重试 | Retry | 重試 |
| `adm.report.rangeInvalid` | 日期区间不合法 | Invalid date range | 日期區間不合法 |
| `adm.report.rangeTooLarge` | 日期跨度过大（最多 92 天） | Date range too large (max 92 days) | 日期跨度過大（最多 92 天） |
| `adm.report.crossMonth` | 自定义区间需在同一月份内 | Custom range must stay within one month | 自訂區間需在同一月份內 |
| `adm.report.dateInFuture` | 不能选择未来日期 | Future dates are not allowed | 不能選擇未來日期 |
| `adm.report.keywordTooLong` | 搜索关键字过长 | Search keyword too long | 搜尋關鍵字過長 |
| `adm.report.sec.kpi` | 核心指标 | Key metrics | 核心指標 |
| `adm.report.sec.loss` | 损耗总览 | Loss overview | 損耗總覽 |
| `adm.report.sec.rank.cancel` | 退单菜品 TOP10 | Most cancelled dishes (Top 10) | 退單菜品 TOP10 |
| `adm.report.sec.rank.remind` | 催单菜品 TOP10 | Most reminded dishes (Top 10) | 催單菜品 TOP10 |
| `adm.report.sec.rank.timeout` | 易超时菜品 TOP10 | Most timed-out dishes (Top 10) | 易逾時菜品 TOP10 |
| `adm.report.sec.rank.hot` | 热销菜品 TOP10 | Best sellers (Top 10) | 熱銷菜品 TOP10 |
| `adm.report.sec.hour` | 时段分布 | Hourly distribution | 時段分佈 |
| `adm.report.sec.meal` | 餐段对比 | Meal-period comparison | 餐段對比 |
| `adm.report.kpi.outputQty` | 出品数 | Produced | 出品數 |
| `adm.report.kpi.cancelledQty` | 退单数 | Cancelled | 退單數 |
| `adm.report.kpi.remindQty` | 催单数 | Reminded | 催單數 |
| `adm.report.kpi.timeoutQty` | 超时数 | Timed out | 逾時數 |
| `adm.report.kpi.cancelledAmount` | 退菜金额 | Cancelled amount | 退菜金額 |
| `adm.report.kpi.voidQty` | 报损数 | Voided | 報損數 |
| `adm.report.kpi.avgProduced` | 平均出品 | Avg. produced | 平均出品 |
| `adm.report.kpi.p50` | P50 出品 | P50 produced | P50 出品 |
| `adm.report.kpi.p90` | P90 出品 | P90 produced | P90 出品 |
| `adm.report.kpi.orders` | 订单 | Orders | 訂單 |
| `adm.report.kpi.details` | 明细 | Lines | 明細 |
| `adm.report.kpi.skipDoneRate` | 越级完成率 | Skip-complete rate | 越級完成率 |
| `adm.report.kpi.avgNote` | 平均出品 = 总出品时长（起菜→制作完成） | Avg. produced = fire → production complete | 平均出品 = 總出品時長（起菜→製作完成） |
| `adm.report.kpi.remindTimes` | {n} 次 | {n} times | {n} 次 |
| `adm.report.kpi.minutes` | {n} 分 | {n} min | {n} 分 |
| `adm.report.loss.cancel` | 退菜 | Cancelled | 退菜 |
| `adm.report.loss.void` | 报损 | Voided | 報損 |
| `adm.report.loss.total` | 合计 | Total | 合計 |
| `adm.report.loss.qtyUnit` | {n} 份 | {n} portions | {n} 份 |
| `adm.report.rank.share` | 占比 | Share | 佔比 |
| `adm.report.rank.qtyUnit` | {n} 份 | {n} portions | {n} 份 |
| `adm.report.compare.day` | 较7日均值 | vs 7-day average | 較7日均值 |
| `adm.report.compare.period` | 较上周期 | vs previous period | 較上週期 |
| `adm.report.compare.insufficient` | 数据不足，暂无对比 | Not enough data to compare yet | 資料不足，暫無對比 |
| `adm.report.empty` | 暂无数据 | No data | 暫無資料 |
| `adm.report.amountFromPos` | 金额数据来自 POS，以 POS 账单为准 | Amounts come from POS; the POS bill prevails | 金額資料來自 POS，以 POS 帳單為準 |
| `adm.report.amountMissing` | 部分行无金额数据 | Some rows have no amount | 部分列無金額資料 |
| `adm.report.archivePending` | 更早的数据需归档卷支持，当前版本暂不可查 | Earlier data requires archive volumes (not available in this version) | 更早的資料需歸檔卷支援，目前版本暫不可查 |
| `adm.report.archiveVolumeMissing` | 该月归档数据缺失 | Archive volume for this month is missing | 該月歸檔資料缺失 |
| `adm.report.archiveVolumeCorrupted` | 该月归档数据损坏 | Archive volume for this month is corrupted | 該月歸檔資料損壞 |
| `adm.report.tab.cancel` | 退菜 | Cancelled | 退菜 |
| `adm.report.tab.remind` | 催单 | Reminded | 催單 |
| `adm.report.tab.timeout` | 超时 | Timed out | 逾時 |
| `adm.report.tab.void` | 报损 | Voided | 報損 |
| `adm.report.tab.all` | 通用 | All lines | 通用 |
| `adm.report.detail.col.seq` | 序号 | # | 序號 |
| `adm.report.detail.col.date` | 日期 | Date | 日期 |
| `adm.report.detail.col.orderNo` | 单号 | Order no. | 單號 |
| `adm.report.detail.col.table` | 台号 | Table | 枱號 |
| `adm.report.detail.col.waiter` | 服务员 | Waiter | 服務員 |
| `adm.report.detail.col.dish` | 菜品 | Dish | 菜品 |
| `adm.report.detail.col.qty` | 数量 | Qty | 數量 |
| `adm.report.detail.col.unitPrice` | 单价 | Unit price | 單價 |
| `adm.report.detail.col.amount` | 小计 | Amount | 小計 |
| `adm.report.detail.col.orderTime` | 下单时间 | Ordered at | 下單時間 |
| `adm.report.detail.col.cancelTime` | 退菜时间 | Cancelled at | 退菜時間 |
| `adm.report.detail.col.cancelBy` | 退菜人 | Cancelled by | 退菜人 |
| `adm.report.detail.col.cancelReason` | 退菜原因 | Cancel reason | 退菜原因 |
| `adm.report.detail.col.waitSeconds` | 等待时长(秒) | Waited (s) | 等待時長(秒) |
| `adm.report.detail.col.remindTime` | 催单时间 | Reminded at | 催單時間 |
| `adm.report.detail.col.remindBy` | 催单人 | Reminded by | 催單人 |
| `adm.report.detail.col.remindCount` | 催单次数 | Remind count | 催單次數 |
| `adm.report.detail.col.producedAt` | 制作完成时间 | Produced at | 製作完成時間 |
| `adm.report.detail.col.producedSeconds` | 出品耗时(秒) | Produced in (s) | 出品耗時(秒) |
| `adm.report.detail.col.timeoutThreshold` | 超时阈值(秒) | Timeout limit (s) | 逾時閾值(秒) |
| `adm.report.detail.col.timeoutSeconds` | 超时秒数 | Overdue (s) | 逾時秒數 |
| `adm.report.detail.col.voidQty` | 报损份数 | Voided qty | 報損份數 |
| `adm.report.detail.col.voidTime` | 报损时间 | Voided at | 報損時間 |
| `adm.report.detail.col.voidBy` | 报损人 | Voided by | 報損人 |
| `adm.report.detail.col.voidReason` | 报损原因 | Void reason | 報損原因 |
| `adm.report.detail.col.voidRemark` | 备注 | Note | 備註 |
| `adm.report.detail.col.stage` | 工序 | Stage | 工序 |
| `adm.report.detail.total` | 合计 | Total | 合計 |
| `adm.report.detail.totalLine` | 合计：{count} 条 / {qty} 份 / {amount} | Total: {count} lines / {qty} portions / {amount} | 合計：{count} 條 / {qty} 份 / {amount} |
| `adm.report.detail.pageSize` | 每页 | Per page | 每頁 |
| `adm.report.detail.operatorPos` | POS 推送 | POS push | POS 推送 |
| `adm.report.detail.keywordPlaceholder` | 菜品 / 台号 / 服务员 | Dish / table / waiter | 菜品 / 枱號 / 服務員 |
| `adm.report.detail.export` | 导出 | Export | 匯出 |
| `adm.report.detail.noRows` | 暂无明细 | No detail rows | 暫無明細 |
| `adm.report.detail.fromTo` | {from} ~ {to} | {from} ~ {to} | {from} ~ {to} |

> 注：上表共 104 行（含新增 `title` 等），自检测试按「表内 zh-CN 逐字相等 + 三语 key 集全等 + 占位符 `{n}`/`{count}`/`{qty}`/`{amount}`/`{from}`/`{to}` 一致」；`admin.html` 的 `ADM_I18N_EXTRA` 需补 `de/ru/ar` 三语（可先回退 zh）。**新增测试** `tests/Kds.Api.Tests/ReportLanguagePackTests.cs`。

---

## 13. 边界用例表（实施卡 & tester 用；★ = 最容易实现跑偏的点）

| # | 场景 | 输入 / 前置 | 期望 | 层 |
|---|---|---|---|---|
| B1 | ★ 今日实时 vs T+1 一致 | 造 1 天明细（3 行）→ `Summary?range=today`；再 `AggregateAsync(today)` 读 L3 | `Kpis` 与 L3 行**逐字段相等**；`HasData=true` | Api |
| B2 | 当日无数据 | 今日无明细，`Summary?range=today` | `HasData=false`；`Kpis` 全 0/金额 null；`Rankings.*.Items=[]`；`HourDistribution` 24 条零；`MealPeriodComparison=[]`；`Comparison.Comparable=false` `NoBaseline`（非新店时） | Api |
| B3 | ★ 新店 < 3 天 | `FirstBusinessDate = today`（第 1 天）→ `Summary?range=today` | `Comparison.Comparable=false`、`NotComparableReason="NewStore"`；`Metrics[].Baseline/Delta/DeltaPercent=null`；前端「数据不足，暂无对比」 | Api |
| B4 | 新店第 3 天起可比 | `FirstBusinessDate = today − 2`；前 2 日各有 1 行 L3 | `Comparable=true`；`DivisorMode=EffectiveDays` → `CompareDivisor=2`；`Baseline = 前 2 日合计 / 2`；`FixedSeven` → `CompareDivisor=7`、`Baseline = 合计/7` | Api |
| B5 | ★ `EffectiveDays` vs `FixedSeven` | 前 7 日中仅 3 天有行 → 同窗口两次（配置切换） | `EffectiveDays`：`CompareDivisor=3`、`Baseline=Σ/3`；`FixedSeven`：`CompareDivisor=7`、`Baseline=Σ/7`；`DeltaPercent` 按各自 baseline | Api |
| B6 | ★ 单日 vs 区间公式不混 | `range=today` 与 `range=7d` | 单日：`CompareDivisor≥1`、`Mode=SingleDay`、Baseline = 前 7 日均值；区间：`CompareDivisor=1`、`Mode=Range`、Baseline = 上一等长区间**合计**（不除） | Api |
| B7 | 区间基准不足 | 新店第 4 天；`range=7d`（窗口 4 天，需 7 天基准） | `Comparable=false` `NotComparableReason="NoBaseline"` | Api |
| B8 | 闭店日不计入序列 | 序列：D−9,D−8,**D−7 无行**,D−6..D−1 有行；`range=7d` | 窗口 = `[D−6..D]`（**7 个营业日**，D−7 闭店不计）；`FromDate=D−6` | Api |
| B9 | ★ 占比分母 = 全店非 TOP10 之和 | 12 个品项退菜（各 1 份）→ `Rankings.Cancelled` | `Items.length=10`、`Rank` 1..10；`Total=12`；每项 `Share=1/12≈0.0833`（**ΣShare ≠ 1**，= 10/12）；`DishItemId` 同值按 ordinal 定序 | Api |
| B10 | ★ 部分退菜金额不折算 | 行 `Qty=3, Amount=90, CancelledQty=1` | `CancelledQty=1`、`CancelledAmount=90`（整行）；`Details?type=Cancel` 该行 `Qty=3, CancelledQty=1, Amount=90`；注释「不折算」（C12） | Api |
| B11 | ★ 金额缺失 → null 而非 0 | 退菜行 `Amount=null`；`CancelledQty=1` | `Kpis.CancelledAmount=null`；`Loss.CancelledAmount=null`、`AmountMissing=true`、`TotalAmount=null`；`Details Summary.Amount=null, AmountCount=0`；UI `—`、CSV 空单元格 | Api |
| B12 | 金额为真 0 | 退菜行 `Amount=0` | `CancelledAmount=0`（非 null）；`AmountCount=1`；`AmountMissing=false`；UI `¥0.00`（**不当缺失**） | Api |
| B13 | ★ 三阶段菜不重复计出品 | 菜品 `StagePath=Prep,Cook,Expo`，Prep→Cook→Expo 各划一次 | `OutputQty` 只计 **1 份**（`ProducedAt` 在进 Expo 时写）；`OperationLog` 有 3 条 StageComplete 不参与 | Api |
| B14 | 部分划单不产出 | 行 `Qty=3`，划 1 份（剩 2）→ 当日 `OutputQty` | `0`（`ProducedAt` 未写）；`TotalQty=3`；`DoneCount=0` | Api |
| B15 | 部分退菜后出品 | 行 `Qty=3`，先退 1（`CancelledQty=1`）再划完 2 | `ProducedAt` 写；`OutputQty=2`；`CancelledQty=1`；`DoneCount=1` | Api |
| B16 | ★ 超时按份数 | 行 `Qty=2, IsTimeout=1, ProducedSeconds=1200, TotalTimeoutSeconds=900` | `TimeoutQty=2`、`TimeoutCount=1`、`TimeoutRate = 2/OutputQty`；`Details?type=Timeout` 该行 `TimeoutSeconds = 300` | Api |
| B17 | 催单份数 vs 次数 | 行 `Qty=3`，`Order.Remind Count=2` 推 2 次 | `RemindCount=4`（两次 × Count=2… 按 `RemindCount += count`）；`RemindQty=3`（每行只计一次）；`Details?type=Remind` 该行 `RemindCount` 回显累计值 | Api |
| B18 | 报损与退菜分开 | 行 `VoidQty=1`（报损）与另一行 `CancelledQty=1` | `VoidQty=1`、`CancelledQty=1`；`Loss.TotalQty=2`；`Loss.TotalCount=2`；`VoidAmount`/`CancelledAmount` 各自取 Amount | Api |
| B19 | 赠菜 | 行 `Qty=2, GiftQty=2` | `GiftCount=1`、`GiftQty=2`；`TotalQty` 含 2；`OutputQty` 含（已出品时）2；`GiftCount` **不是** `GiftQty` | Api |
| B20 | ★ 排行榜不足 10 条 | 仅 3 个品项有退菜 | `Items.length=3`；无占位行、无 null 元素；`Total` 仍 = 全部 | Api |
| B21 | 排行榜无数据 | `CancelledQty=0` 全店 | `Rankings.Cancelled = {Total:0, Items:[]}`；`Share` 不出现（无元素） | Api |
| B22 | ★ 迟到改数修正（T3） | D−1 已聚合；对 D−1 的明细推 `Item.Remove`（1 份）→ 等 1 拍 | `ReportDirtyTracker` 收到 `D−1`；下一拍 L3 `CancelledQty` +1、`CancelledAmount` 同步；`Summary?date=D−1` 反射新值；`OperationLog`/`Outbox` 不受影响 | Api |
| B23 | 当日改数无需脏标 | `today` 的明细退菜 | L3 今日滚动行下一 T0 拍更新/`Summary?range=today` 实时即见；`tracker` 不登记 today | Api |
| B24 | ★ T2 读时补齐 | 造 `D−1` 明细但不聚合（清 `DailyStoreStat`/`DailyDimStat`）→ `Summary?range=today&date=D` 或 `range=prev` | 返回前自动聚合 `D−1`；L3 出现 1 store 行 + dim 行；`HasData=true`；再查不再重算（`CreatedAt` 不变） | Api |
| B25 | 闭店日不写行 | 某日无明细 → 等 T1 拍 | `DailyStoreStat` 无该日行；`DailyDimStat` 无该日行；「前 7 个营业日」跳过它 | Api |
| B26 | T1 钟点 | `startHour=6`，`now=06:29` → 不聚合；`06:30` → 聚合 `today−1` | 06:29 无行；06:30 出现行（`CreatedAt=06:30:xx`）；`06:30` 二次拍不重写（行已存在且 `CalcVersion==Current`） | Api |
| B27 | ★ 聚合幂等 | 同日 `AggregateAsync` 连跑 3 次；两拍并发 `Task.WhenAll` | store 行始终 1 行、`Uid` 不变、字段相等（`CreatedAt`=最后时刻）；dim 行数/内容相等；无重复键异常 | Api |
| B28 | 全量重算无残值 | 先聚合（有 3 个 `Item` 桶）→ 改明细（删/退掉 1 个品项的全部行）→ 再聚合 | 该品项 `Item` 桶消失（先删后插）；`Σ(MealPeriod)==store` 仍成立 | Api |
| B29 | 跨日窗口合并 | 窗口含 D−1（L3）与 today（实时） | `Kpis` = 两者相加；`AvgProducedSeconds` = `ΣSum/ΣCount`（**不是日均的日均**）；`P50/P90`：`SingleDay`→日值，`Range`→直方图重算 | Api |
| B30 | ★ 区间 P50/P90 直方图 | 两日 `ElapsedBuckets` 已知 → `range=7d` | 累加 12 桶后按 §3.1 规则取「命中桶上界」；`mealPeriod=Lunch` 的 `Range` → `P50ElapsedSeconds=null`、`P90ElapsedSeconds=null` | Api |
| B31 | 餐段基准同源 | 某日 午餐退菜 8 份；前 7 日仅午餐退菜 21 份、晚餐 100 份 → `Summary?range=today&date=d&mealPeriod=Lunch` | `Kpis.CancelledQty=8`；`Baseline=21/CompareDivisor`（**不含晚餐**）；`MealPeriodComparison` 仍返回全部餐段 | Api |
| B32 | `Unspecified` 餐段 | 明细 `MealPeriod=null`（未配置餐段） | `MealPeriod` 维度出现 `Unspecified` 桶；`Σ(MealPeriod 行)==store`；`mealPeriod` 筛选传值不接受 `Unspecified`（400） | Api |
| B33 | ★ 餐别筛选下榜单/时段 | 同一天午/晚各不同菜品 → `Summary?...&mealPeriod=Lunch` | `Rankings.Hot` 只含午餐品项（读 `ItemMealPeriod` `… #Lunch`）；`HourDistribution` 只含午餐小时（`HourMealPeriod`）；`MealPeriodComparison` 不受影响 | Api |
| B34 | 时区/小时桶 | `OrderCreateTime = 23:50`（本地） | `Hour` 桶 = `23`（按 `OrderCreateTime` 本地小时，**不是出餐小时**）；即使 `BusinessDate` 属次营业日也按营业日归属 | Api |
| B35 | 明细 `Summary` 全量不随页变 | `Total=128` → `page=1` 与 `page=3` | 两页 `Summary` 逐字段相等；`Total=128`；`Rows[0].Seq=1` vs `101` | Api |
| B36 | ★ 序号跨页连续 | `pageSize=50, page=2` | `Rows[0].Seq=51`（= (2−1)×50+1）；末页不足 50 条仍从正确 `Seq` 起 | Api |
| B37 | `page/pageSize` 夹取 | `page=0`、`pageSize=500`、`pageSize=0`、`page=99`（超末页） | `page=0` → 夹 1（200，`Page=1`）；`pageSize=500` → 夹 200（响应 `PageSize=200`）；`pageSize=0` → 夹 50（响应 `PageSize=50`）；`page=99` → `Rows=[]`、`Total` 仍真值、200 | Api |
| B38 | ★ 非法参数 | `type=`、`type=foo`、`from=2026/07/01`、`from>to`、`to=明天`、`keyword` 65 字、`mealPeriod=brunch`、`export=pdf`、`from`+`range=7d` 同给、`range=foo` | 逐个 `400 VALIDATION_FAILED` + 对应 `Reason`（§7.1） | Api |
| B39 | 跨月自定义区间 | `Summary?range=custom&from=2026-07-20&to=2026-08-15` | `400 CrossMonthNotAllowed`；明细端点同参数**允许**（明细不强制同月，≤92 天 → 200） | Api |
| B40 | 自定义跨度上限 | `from=today−31, to=today`（32 天）→ `Summary`；`from=today−92` → `Details` | Summary `400 DateRangeTooLarge`（>31）；Details 92 天 200、93 天 `400 DateRangeTooLarge` | Api |
| B41 | ★ 跨归档卷查询（预留） | `StoreConfig.OrderRetentionDays=90`；`from=today−120, to=today`；无归档实现 | 200；`Coverage{Partial:true, Notice:"ArchiveUnavailable", MainFrom=today−90, UncoveredFrom=today−120, UncoveredTo=today−91}`；`Rows/Total/Summary` 只含主库段；`Details` 该 `from` 无 `400` | Api |
| B42 | 主库段内无覆盖 | `from=today−200, to=today−150`（全早于保留期）且无归档 | 200；`Coverage{Partial:true, MainFrom:null, MainTo:null, Notice:"ArchiveUnavailable", UncoveredFrom/To=请求区间}`；`Rows=[]`、`Total=0`、`Summary{Count:0,Qty:0,Amount:null,AmountCount:0}` | Api |
| B43 | ★ 快照同页同 `DataUpdatedAt` | 同一 (store, from, to, meal) 下：`Summary` 1 次 + `Details` 翻 3 页 + 改 `keyword` | 4 次响应 `DataUpdatedAt` **完全相同**；`Summary` 页脚的 `Summary` 字段三页相等；5 分钟后再请求 → `DataUpdatedAt` 变大（新 slot） | Api |
| B44 | ★ 快照不跨筛选串 | 同窗口：`mealPeriod=Lunch` 与 `mealPeriod=` 两次 `Summary` | 两个 slot（key 含 meal）；`DataUpdatedAt` 可不同；数据互不污染 | Api |
| B45 | 快照 TTL 到期 | 注入 `TimeProvider` 推 5 分钟 + 1 秒（或 `IMemoryCache` 可注入时钟）→ 再请求 | 重新生成（`DataUpdatedAt` 新值）；旧明细子键因 `AbsoluteExpiration` 同到期不再命中 | Api |
| B46 | ★ 读端点鉴权 | 无 Cookie `Summary`/`Details`；Operator 角色（无 `VIEW_REPORTS`）；Viewer 角色 | 无 Cookie → `401 AUTH_REQUIRED`；Operator → `403 FORBIDDEN` `MissingPermission:VIEW_REPORTS`；Viewer → 200（三端点） | Api |
| B47 | 并发首访单飞 | 20 个并发请求同一新窗口 `Summary` | 聚合/计算只发生 1 次（计数器断言）；20 个响应 `DataUpdatedAt` 相同 | Api |
| B48 | ★ SQLite decimal 文本陷阱 | SQLite 下造行：`CancelledQty=0.5`、`VoidQty=1`、`CancelledQty=0`（文本 "0"） | `type=Cancel` 不含 `CancelledQty=0` 的行（`CAST(... AS REAL) > 0`）；`type=Void` 正确含/排；`Amount` 解析成 decimal 正确 | Api |
| B49 | keyword 通配符转义 | 菜名 `100%_辣` → `keyword=100%` | 按字面量匹配（`ESCAPE '\'`），不把 `%`/`_` 当通配；`keyword` 命中 `DishName`/`TableNo`/`WaiterName` 任一 | Api |
| B50 | `export=csv` 全量 | `Total=128, pageSize=50` → `export=csv` | 200；`text/csv; charset=utf-8`；BOM 开头；表头 14 列（Cancel）；数据 128 行（**不是 50**）；`Seq` 1..128；`Content-Disposition` 文件名含 `Cancel` 与日期；金额 `null` → 空单元格；`X-Kds-DataUpdatedAt` 头 | Api |
| B51 | 明细空结果 | `type=Timeout` 无超时行 | 200；`Total=0`、`Rows=[]`、`Summary{Count:0,Qty:0,Amount:null,AmountCount:0}`；`export=csv` 只有表头 1 行 | Api |
| B52 | 报损原因/备注 | 报损行 `VoidReasonCode=99, VoidRemark="客人不要了"`；另一行 `null` | JSON `VoidReasonCode=99` / `null`（前端 `99→其他`、`null→待归因`）；CSV 报损原因列 `其他` / 空；备注列原样 | Api |
| B53 | 合成操作人展示 | `CancelBy="PosEvent:Item.Remove"`；管理端报损 `VoidBy="admin"` | JSON 原样；UI：`POS 推送` / `admin`；`export=csv` 写原值 | Api + UI |
| B54 | ★ 三语 key 自检 | `ReportLanguagePackTests` | 三语 key 集全等、无重复、非空、≤200 字、占位符一致、§12 表 zh-CN 逐字相等；`adm.report.col.businessDate` 值 = `日期`（不再含「营业日」）；UI 渲染文案 grep 无「营业日/营业月」 | Api |
| B55 | 维度不变量 | 任意造数 → 聚合 | `Σ(MealPeriod) == store`（逐字段）；`Σ(Hour) == store`；`Σ(ItemMealPeriod(meal)) == MealPeriod(meal)`（除无 DishItemId 行）；`DimKey` 长度 ≤120、`Dimension` ≤32 | Api |
| B56 | 今日滚动行供 B-03 | 当日有明细 → 等 T0 一拍 → `GET /api/Admin/overview?range=today` | `HasData=true`；`VoidCount/CancelledCount/TimeoutCount` 非 0 且与 `Summary?range=today` 相等（同 Builder）；`StationLoad` 非空（有 StageLog 时） | Api |
| B57 | 越级完成率 | `SkippedStages="Cook"` 且 `WorkflowStage=Done` 的行 | `SkipDoneCount=1`；`DoneCount` 含该行；`SkipDoneRate=Round4(1/DoneCount)`；V1 正常数据 `SkipDoneCount=0`、`SkipDoneRate=0.0` | Api |
| B58 | `range=prev` 语义 | 今天 10-21；序列最近为 10-18（10-19、10-20 闭店） | `Summary?range=prev` → `FromDate=ToDate=2026-10-18`；`Today=2026-10-21`；`PrevBusinessDate=10-17`（相对 10-18 的上一营业日） | Api |
| B59 | `range=3m` 边界 | 锚点 2026-01-15 | `FromDate=2025-11-01`，`ToDate=2026-01-15`（当前营业月 + 前 2 月，连续日历） | Api |
| B60 | 新店首日 `range=prev` | `FirstBusinessDate=today`，序列无更早行 | `FromDate=ToDate=today−1`；`HasData=false`；`PrevBusinessDate=null`；UI `昨日` 置灰 | Api |

---

## 14. 对已合并代码的最小修正清单（只补缺，不推翻）

| 文件 | 改什么 | 关联 |
|---|---|---|
| `src/Kds.Api/Reporting/*`（新，9 文件） | `ReportStatBuilder`（pure）/ `ReportAggregator` / `ReportAggregationHostedService` / `ReportDirtyTracker` / `ReportWindowResolver`（pure）/ `ReportSnapshotStore` / `ReportDetailSource`（抽象+Main+Planner）/ `ReportCalcVersion` | §4 / §5 / §8 / §9 |
| `src/Kds.Api/Services/AdminReportService.cs`（新） | 3 端点业务：参数校验（`Reason` 集）、窗口解析、L3 + 今日实时合并、对比计算、榜单/时段/餐段组装、明细页/Summary/CSV、`Coverage` | §6 / §7 |
| `src/Kds.Api/Contracts/ReportContracts.cs`（新） | `ReportSummaryDto` / `ReportKpisDto` / `ReportComparisonDto` / `ReportMetricDeltaDto` / `ReportLossDto` / `ReportRankingDto` / `ReportRankingItemDto` / `ReportHourPointDto` / `ReportMealPeriodPointDto` / `ReportDetailPageDto` / `ReportDetailRowDto` / `ReportDetailSummaryDto` / `ReportCoverageDto` | §6.2 / §7.2 |
| `src/Kds.Api/Endpoints/AdminReportEndpoints.cs`（新） | `MapAdminReportEndpoints()`：`GET /api/Admin/Reports/Summary`、`GET /api/Admin/Reports/Details`（含 `export=csv` 分支），均 `.RequireAdminPermission(AdminPermission.ViewReports)`；`KdsEndpoints.MapKdsApi` 调用 | §10 |
| `src/Kds.Api/KdsApiHost.cs` | `AddMemoryCache()`；注册 §4.1 的 DI；`AddHostedService<ReportAggregationHostedService>` | §4.1 |
| `src/Kds.Api/appsettings.json` | `Kds:Reports:{ScanSeconds:60,RollingSeconds:300,BackfillDaysPerTick:5}` | §4.1 |
| `src/Kds.Infrastructure/Persistence/Entities/DailyStoreStat.cs` / `DailyDimStat.cs` + 两个 `Configuration` | +7 属性 + `HasDefaultValue(0)`（P50 无默认） | §3.3 |
| `src/Kds.Infrastructure/Persistence/Migrations/Sqlite/<ts>_AddReportStatColumns.cs`（+ Designer + Snapshot） | 7 × `AddColumn`（`dotnet ef migrations add` 生成） | §3.3 |
| `docs/Prd/KDS-DDL-SQLite.sql` / `KDS-DDL-SqlServer.sql` | 两表 `CREATE TABLE` 加 7 列（§3.3 增量） | §3.3 |
| `src/Kds.Api/Services/PosEventService.cs` / `LineCommandService.cs` / `AdminOutboxService.cs` | **只加 hook**：写提交后 `dirtyTracker.Mark(detail.BusinessDate, today)`（§4.5 8 个挂点；不改任何业务逻辑/校验/出站） | §4.5 |
| `docs/Design/lang/{zh-CN,en-US,zh-TW}.json` | §12 新增 key + 2 个既有键改值 | §12 |
| `docs/ProtoType/admin.html` | `reports` / `reportDetail` 两视图 + 导航 + `ADM_I18N_EXTRA` 补 3 语 | §11 |
| `tests/Kds.Api.Tests/` | 新：`ReportStatBuilderTests`（§3.1/§3.2 逐字段 + 不变量）、`ReportWindowResolverTests`（§5 全 token）、`ReportAggregationTests`（T0–T5 / 幂等 / 脏日 / 读时补齐 / T1 钟点）、`ReportSummaryApiTests`（§6 + B1–B21、B29–B34、B56–B60）、`ReportDetailApiTests`（§7 + B35–B42、B48–B53）、`ReportSnapshotTests`（§8 + B43–B45、B47）、`ReportLanguagePackTests`（B54）；`AdminAccessGateTests` 计数 +2（新 2 读端点 policy 断言） | §13 |

**不动清单（红线核对）**

| 红线 / 约束 | 核对 |
|---|---|
| 不推翻已合并 | `AdminOverviewService` / `OverviewContracts` / `KdsEndpoints` 里 `/api/Admin/overview` 的注册 **0 改动**；`SoldOut*` / `OrderDetail` 字段 / 索引 / `AdminPermission` 0 改动；既有 `DailyStoreStat`/`DailyDimStat` 列类型与默认值 0 改动（只加新列） |
| 热路径不查库 | 报表全在管理端读路径；屏端推送/划单路径 0 新查询（只多 1 次内存 `Mark` 调用） |
| 聚合器唯一口径 | 今日实时 / T+1 / T0 滚动 / 回填 **只调 `ReportStatBuilder.Build`**；`AdminReportService` 内不出现第二套累加逻辑（除窗口加法） |
| KDS 不做金额计算 | 只 `Σ Amount` / `Σ UnitPrice`?（不用 `UnitPrice` 做乘法）；`Amount=null` → `null`；无折扣/税费/折算（C12） |
| 营业日是唯一基准 | 所有窗口/对比/L3 全部 `BusinessDate`/`StatDate`；无自然日统计；UI 文案 §12 无「营业日/营业月」（B54） |
| 读走 Dapper + 命中索引 | 明细 2 条 SQL（`COUNT/SUM` + 分页）走 `IX_OrderDetail_Biz*`；汇总读 L3 走 `UX_DailyStoreStat_Date` / `UX_DailyDimStat`；**无全表扫**（`T4` 的 `GROUP BY BusinessDate` 走 `IX_OrderDetail_Biz` 索引扫描、仅维护窗口每日一次）；**禁 N+1** |
| 禁 `OrderBy(DateTimeOffset)`（SQLite） | 排序键全为 `DateOnly` / 统一格式 ISO 文本 / int / string；`All` 推荐 `BusinessDate DESC, PosOrderNo ASC, LineNo ASC, DetailId ASC` |
| 幂等 | 聚合 upsert + 删插同事务；端点纯读 |
| 契约号段只增不改 | 不加 `ErrorCode`；不加 schema 字段；`Dimension` 只加 2 个取值；`DailyDimStat` 新列可空/默认 0（向后兼容） |
| 日志零反查 | 聚合器/端点不打含业务字段的日志；如需审计写 `OperationLog(Action=ReportAggregate)` **不写**（聚合是后台任务，写 1 行 `EventLog`? 不做） |
| 归档本期不实现 | 只加 `IReportDetailDataSource` + `ReportDetailPlanner` + `Coverage`；无 ATTACH、无 `ArchiveVolume` 读写 |
| 测试隔离 | 全部用 `KdsApiTestHost` 临时 SQLite + `TimeProvider` 注入；**不连真实库** |

---

## 15. 文档联动（PM 排卡；本卡未改这些文件）+ 建议拆卡 + 验收清单

### 15.1 文档联动

| 文件 | 改什么 |
|---|---|
| `docs/Prd/KDS-00-版本记录.md` | 追加一行：报表子系统落地（聚合器 T0–T5、`Reports/Summary` + `Details` 端点、`DailyStoreStat`/`DailyDimStat` 增量 7 列、维度 8→10、对比/快照口径） |
| `docs/Prd/KDS-08-接口契约.md` | §10 表：`Reports/Daily` → 替换为 `GET /api/Admin/Reports/Summary?...`（去掉 `dim`）；`Reports/Dashboard` 标「由 B-03 `/api/Admin/overview` 承担」；`Reports/Details` 补 `range`/`date`/`lang` 参数；§10.6 错误码表加一行「报表端点：`VALIDATION_FAILED` + `Reason` 枚举」；§10「权限门禁范围」注：报表 3 端点挂 `VIEW_REPORTS`（overview 维持不锁，Q4） |
| `docs/Prd/KDS-07-数据库与数据字典.md` | §9.22：`OutputQty` 口径改为 `ProducedAt IS NOT NULL`（C10）、+`DoneCount`/`CancelledAmountCount`/`VoidAmountCount`、`CreatedAt`=最近重算时刻、`UndoCount` 等不产出注、`ElapsedBuckets` JSON 数组精确格式（§3.1）；§9.23：维度 8→10（+`ItemMealPeriod`/`HourMealPeriod`）、+`DoneCount`/`CancelledAmountCount`/`VoidAmountCount`/`P50ElapsedSeconds`、`Station` 来源 `OrderDetailStageLog`（C16 局限） |
| `docs/Prd/KDS-10-终端与NFR.md` | §13.6.3：时钟改「营业日结束后 +30 分钟（§2.13.4）」并注明 `StatAggregateHour` 不用（C1）；§13.6.7：明细「下单时间」来源改 `OrderHeader.OrderCreateTime`（C11）；`RemindQty` 口径（C13）；C12/C14 注 |
| `docs/Prd/KDS-UI清单与原型说明.md` | §4.3 线框第三张榜「易报损菜品」→「易超时菜品」；B-04/B-05 合并为同一页 7 个时间按钮（C6）；§4.4 报损列注 `VoidBy` 合成值显示「POS 推送」（C14） |
| `docs/Prd/KDS-DDL-SQLite.sql` / `KDS-DDL-SqlServer.sql` | 7 列增量（§3.3） |
| `docs/Design/2026-10-24-语言包key清单.md` | §12 key 登记（三语同步） |
| `docs/ProtoType/admin.html` | 两视图 + 导航 + 3 语补全 |

### 15.2 建议拆卡（供 PM 参考；一次只干一件事；依赖按编号）

| # | 卡 | 范围 | 依赖 | 测试归属 |
|:-:|---|---|---|---|
| 1 | L3 增量列 + 迁移 + DDL | §3.3：7 列（实体/Configuration/迁移/两份 DDL） | — | Infrastructure / Api（迁移可跑） |
| 2 | 聚合器核心（pure） | §3.1/§3.2/§4.2：`ReportStatBuilder` + 输入/输出记录 + `ReportCalcVersion` + `ReportStatBuilderTests`（逐字段、不变量 B55、三阶段菜 B13、部分退 B15、空数据 B2） | — | Api（纯单测） |
| 3 | 窗口与对比（pure） | §5：`ReportWindowResolver`（token 全表、营业日序列、闭店日、`prev`、`3m`、`custom` 校验、对比分母/新店/NoBaseline）+ `ReportWindowResolverTests`（B3–B9、B58–B60） | — | Api（纯单测） |
| 4 | 聚合落库 + 调度 | §4.1/§4.3/§4.4：`ReportAggregator`（T2 读时补齐可先出）+ `ReportAggregationHostedService`（T0/T1/T4/T5）+ `ReportDirtyTracker` + DI/appsettings + `ReportAggregationTests`（B22–B28、B56） | 1,2 | Api |
| 5 | 脏日 hook 挂点 | §4.5：8 个写路径 `Mark`（只加 hook）+ 测试（B22、B23） | 4 | Api |
| 6 | 聚合报表端点 Summary | §6 + §5.4 组装 + `ReportContracts` 汇总部分 + `AdminReportService`（Summary）+ `AdminReportEndpoints`（只 Summary）+ `ReportSummaryApiTests`（B1、B10–B12、B16–B21、B29–B34、B56–B60） | 2,3,4 | Api |
| 7 | 明细端点 Details + CSV | §7：`ReportDetailSource`（抽象 + `MainReportDetailSource` + `ReportDetailPlanner`）+ `AdminReportService`（Details/CSV）+ 端点 `Details` + `ReportDetailApiTests`（B35–B42、B48–B53） | 6（共用 contracts/校验/窗口） | Api |
| 8 | 快照 | §8：`ReportSnapshotStore`（slot / 单飞 / TTL / 子键）+ `AddMemoryCache()` + 把 Summary/Details 接上 + `ReportSnapshotTests`（B43–B45、B47） | 6,7 | Api |
| 9 | 语言包 + 自检 | §12：三语 json + 2 键改值 + `ReportLanguagePackTests`（B54） | — | Api |
| 10 | 前端（B-04/B-05 报表页 + B-06 明细页） | §11：`admin.html` 两视图 + 导航 + 筛选/榜单/损耗/图表/分页/导出/黄条 + `ADM_I18N_EXTRA` 3 语 | 6,7,8,9 | 走查 + `node --check` |
| 11 | 验证卡（tester） | §13 全表 60 条 + §15.3 验收 | 4–10 | — |

> 建议顺序：1 → 2/3 并行 → 4 → 5/6 并行 → 7 → 8 → 9/10 并行 → 11。卡 2/3 是 pure，零依赖可先合；卡 8 若排期紧可先不上（快照省的不多），但 **B43 同页同 `DataUpdatedAt` 是 PRD 硬要求**，不建议砍。

### 15.3 验证 / 验收清单

| # | 项 | 怎么验 |
|:-:|---|---|
| V1 | 构建零警告 | `dotnet build Kds.sln -c Release` |
| V2 | 全量测试绿（原始输出附卡） | `dotnet test Kds.sln -c Release`（既有 Api 420 / Core 1378 等不回归） |
| V3 | DDL 增量对齐 | 两份 DDL 与 EF 迁移列名/类型/默认值逐一对齐；`HasPendingModelChanges()==false`；N 列增量 = 7 |
| V4 | 聚合器逐字段 | `ReportStatBuilderTests` 逐字段断言 §3.1 表 + §3.2 不变量 + 空数据 |
| V5 | 实时 = L3 | B1：同日 `Summary` 与 `AggregateAsync` 后 L3 行逐字段相等 |
| V6 | 触发全路径 | curl/测试：T0（B-03 今日真数）、T1（06:30 前后）、T2（删行后直查）、T3（B22）、T4（伪造 `UpdatedAt` 更新→次日对账重算）、T5（清表后回填） |
| V7 | 对比口径 | B3–B9、B31：单日日均 / 区间合计 / EffectiveDays / FixedSeven / 新店 / NoBaseline / 餐段同源 |
| V8 | 明细与导出 | B35–B42、B48–B53：翻页 Summary 不变、Seq 连续、夹取、400 Reason 集、CSV 全量 + BOM + 空金额、跨归档 Coverage |
| V9 | 快照 | B43–B45、B47：同页同 `DataUpdatedAt`、TTL 过期、并发单飞 |
| V10 | 前端走查 | `reports`：7 时间按钮（`昨日` 置灰条件）、餐别切换（四榜/时段变化、餐段卡隐藏）、金额缺失 `—`、空数据 `--`/暂无数据、导出 CSV 内容、黄条（归档）、三语切换无「营业日」；`reportDetail`：5 Tab、关键字、翻页 Seq、页脚合计不变、`导出`全量、待归因/`POS 推送` 显示 |

---

## 16. 未决问题（需 PM / 用户拍板；未拍板前按「本方案默认」实施）

| # | 问题 | 本方案默认 | 需谁拍 |
|:-:|---|---|---|
| **Q1** | PRD 10 §13.6.3「每日 03:00 聚合」与 PRD 03 §2.13.4「营业日结束后 +30 分钟」不一致；`StoreConfig.StatAggregateHour`（3）是否废弃 | 按 §2.13.4（+30min）；`StatAggregateHour` 不参与触发、保留列 | PM |
| **Q2** | `DailyDimStat` 维度 8 → 10（新增 `ItemMealPeriod` / `HourMealPeriod`）是否批准？不批准则：`mealPeriod` 筛选下四榜与时段分布只能返回空并隐藏（前端提示「暂不支持按餐别筛选榜单」） | 批准（2 个新维度名，零结构改动；`Dimension` 列宽 32 够） | PM / 用户 |
| **Q3** | UI 线框第三张榜「易报损菜品」是否要做（PRD §13.6.8 ⑤ 四榜没有它） | 不做；四榜 = 退单/催单/易超时/热销；线框改字 | PM |
| **Q4** | `GET /api/Admin/overview` 是否补挂 `RequireAdminPermission(ViewReports)`（当前无元数据 = 公开读） | 本方案不补（卡面只要求新端点）；补挂需同步改 `AdminOverviewTests` 的 host 登录（+ 若 `Kds.App` SetupWindow 探活依赖它，需加白名单） | PM |
| **Q5** | PRD 07 §9.22 `OutputQty` 口径（OperationLog 累加）与实现冲突（C10） | 按 `ProducedAt IS NOT NULL` 的 Σ(`Qty−CancelledQty`)；PRD 07/10 补注 | PM |
| **Q6** | 退菜人/催单人/报损人对 POS 发起的行没有真实操作人（schema 无字段，C14） | 原样回传合成值，UI 显示「POS 推送」；要真人 → 另立 POS 契约 CR 给 `Item.Remove`/`Order.Remind` 加 `Operator`（需改 inbound schema + POS 适配） | 用户 / PM |
| **Q7** | `UndoCount/UndoRate` 等 5 个 L3 字段本期不产出（C17）；要不要加 `IX_OperationLog_Biz_Action (BusinessDate, Action)` 后补算 `UndoCount` | 本期不产出（无报表消费）；补 = 后续小卡（索引 + 聚合器 1 条计数查询） | PM |
| **Q8** | B-04/B-05 的 `[导出CSV]` 是前端本地拼（用已加载快照）还是服务端端点（`Summary?export=csv`） | 前端本地（0 后端；数据与页面同快照）；要服务端导出另开增量 | PM / 用户 |
| **Q9** | `DailyStoreStat.CreatedAt` 语义从「生成时间」改为「最近重算时刻」（T4 依赖）是否接受 | 接受（写入 §7 §9.22 注释；无既有读者） | PM |
| **Q10** | 明细 `keyword` 是否也要匹配 `PosOrderNo`（PRD 只列 DishName/TableNo/WaiterName；线框有「单号」列，店长常按单号搜） | 本期按 PRD 三列；搜单号 → 后续加（`o.PosOrderNo LIKE`） | 用户 |
| **Q11** | `range=custom` 是否强制「同一营业月」（PRD §13.6.8 ① 自定义约束）在 **Summary** 上由服务端拒绝，而明细端点放宽到 ≤92 天 | 按本方案（Summary 同月、Details ≤92 天） | PM |
| **Q12** | 快照 TTL 5 分钟与 B-03 `/overview`（无缓存，`UpdatedAt=now`）不同步：同一页面来回切换概览/报表会出现 `数据更新于` 不一致 | 报表页用 `DataUpdatedAt`，概览不动；若要统一 → 给 overview 也套 `ReportSnapshotStore`（另卡） | PM |

---

## 17. 变更记录

| 日期 | 变更 |
|---|---|
| 2026-12-27 | 初版（卡 t_8345c8a9）：现状/冲突裁决 C1–C17 + 决策 D1–D17 + L3 字段逐项口径（§3.1）+ 维度 8→10（§3.2）+ DDL 增量 7 列（§3.3）+ 聚合器 T0–T5 / 幂等 / 脏日 / 分界（§4）+ 窗口与对比（§5）+ `Reports/Summary` 契约（§6）+ `Details` 契约与 CSV（§7）+ 快照（§8）+ 归档抽象（§9）+ 权限（§10）+ UI 契约（§11）+ 三语 key（§12）+ 边界用例 60 条（§13）+ 最小修正清单/不动清单（§14）+ 文档联动/拆卡 11 张/验收（§15）+ 未决 Q1–Q12（§16） |
