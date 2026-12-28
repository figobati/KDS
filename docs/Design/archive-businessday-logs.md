# 归档卷 / 营业日 / 日志 子系统架构方案（§13.6.4 归档 MOVE + §2.14 跨日未完成 + §13.9 日志与诊断包）

> **卡**：t_b1130510（architect 架构方案卡）· **分支** `wt/t_b1130510`（基于 `main 182c9ac`）
> **产出**：本文件。**本卡只出方案 + 接口契约 + 边界用例**，不改 `src/`、`docs/Prd/`、两份 DDL、`schema/`、原型、语言包 json；实施由 PM 拆卡后按本文执行。
> **输入真值顺序**（冲突时按此裁决）：卡面「已落地（不要重做、不要推翻）」→ 本方案 §1 口径裁决 → PRD `KDS-10 §13.6.4 / §13.9.1 / §13.9.4 / §13.10.3`、`KDS-07 §8.2 / §9.12 / §9.13 / §9.24`、`KDS-11 §14.1.3–§14.1.6 / §14.2.4`、`KDS-03 §2.13 / §2.14`、`KDS-08 §10.5.1 / §10.6 / §10.8.6` → 已合并代码（见下）。
> **代码现状（已核对 2026-12-29 / main `182c9ac`）**：
> - **配置齐、实现零**：`StoreConfig` 已含 `BusinessDayStartHour / FirstBusinessDate / CrossDayHandleMode / CrossDayAutoCloseDays / CrossDayPromptOnSwitch / OrderRetentionDays / OrderHeaderRetentionDays / AutoCleanupEnabled / ArchiveEnabled / LocalHistoryMode / LocalBufferDaysAfterUpload / LogRetentionDays / LogMaxTotalMb / LogCompressAfterDays / CrashLogRetentionDays / LogLevel / SlowQueryThresholdMs / DbLogWarnMb / MaintenanceWindowStartMinute`；`ArchiveVolume` 表 + EF 实体 + `UX_ArchiveVolume_Month` 已建（19 列）；**无 `IArchiveStore`、无 MOVE、无封卷、无归档查询、无 `ArchiveVolume` 读写**（`grep IArchiveStore` 0 命中）。
> - **营业日基准**：`BusinessDateOf(now, BusinessDayStartHour)` 以私有静态方法**复制**在 `ReportAggregationHostedService` / `SoldOutExpiryHostedService` / `AdminOutboxService` / `ReportDirtyTracker` 等 4+ 处；`ReportWindowResolver` / `ReportAggregator` / `AdminOverviewService` 已用营业日。
> - **跨日**：`POST /api/Admin/crossday/close` → `AdminOutboxService.CrossDayCloseAsync`（`src/Kds.Api/Services/AdminOutboxService.cs:952`）已 merge：隐式批量选 `WorkflowStage ∈ {Prep,Cook,Expo} AND BusinessDate < 今日` → 置 `Closed + StageStatus=Completed + NotifyState=Closed + ClosedAt + ClosedReason='CrossDayAutoClose'`、累加 `CancelledQty`、写 `OperationLog(Action='CrossDayClose')`、入队 `Item.Cancelled`（`IsFullCancel=true`, `Source=CrossDayAutoClose`）。**缺口**：不写 `IsCrossDay/CrossDayDays`、不写 `OperationLog.FromStage/Stage`、`ClosedReason` 无手工/自动之分；无扫描标记、无 `List`/`Resume`、无三策略、无营业日切换任务、无定时宿主。
> - **`OrderDetail` 跨日列已建、零写入**：`IsCrossDay / CrossDayDays / ClosedAt / ClosedReason`（DDL 542–545 行，索引 `IX_OrderDetail_CrossDay (IsCrossDay, BusinessDate)` 已建）；`WorkflowStageTransitions` 已有 `CrossDayClose`/`CrossDayRecover` 迁移；`StageGuards.RejectIfTerminal` 已对 `Closed` 返回 `DETAIL_CLOSED`；`PosEventService` 3 处已对 `Closed` 返回 `DETAIL_CLOSED`（`:1195/:1389/:4302`）。
> - **展示 DTO 缺字段**：`DetailRowDto`（`TerminalContracts.cs:70`）**无** `IsCrossDay/CrossDayDays`（PRD 08 §10.5.1 标「必填」）；`LineSnapshot`（`Core/Domain/LineSnapshot.cs`）**无** 这两列；`SnapshotLoader` 不读。
> - **报表**：`ReportDetailPlanner.Plan(from,to,retentionStart)` 按自然月切 `Archive` 段；`AdminReportService` 目前**只查主库段**（`DetailsPlan` 只装 `mainSegment`），有归档段且无可用 `Archive` 数据源 → 夹取 + `Coverage{Partial=true, Notice="ArchiveUnavailable"}`；`archiveAvailable=true` 分支只是占位（`BuildCoverage` 直接返回覆盖完整，**并未真查卷**）；`ReportStatBuilder` 的 `CrossDayOpenCount/CrossDayClosedCount` 恒 0（C17），`ReportDetailFact` 无 `IsCrossDay/ClosedReason`；`ReportCalcVersion.Current = 1`。
> - **日志**：`KdsFileLogger`（`src/Kds.Api/Hosting/KdsFileLogger.cs`）已含 `KdsLogMaintenance.RunOnce`（压缩→过期删→总容量上限，**按文件名日期**）与 `KdsLogMaintenanceService`（启动首跑 + 每 6h，**只读 `KdsApiOptions`(`Kds:Logging:*`)**，未接 `StoreConfig`、未按维护窗口；`FileLogEnabled=false` 时不注册）。`KdsLogFormatter.SensitiveKeyPattern` 已匹配 `password|pwd|token|secret|apikey|connectionstring|devicekey|authorization`。**无** `GET /api/Admin/Logs`、**无** `Diagnostics/Package`、**无** `Db/Status`。
> - **健康检查**：`GET /api/Admin/Health/SelfCheck`（`VoiceEndpoints.cs:186`，`RequireAdminSession`）只产 `Category="Voice"` 一个类；模型 `HealthSelfCheckResponse{CheckedAt, Categories[{Category,Errors,Warnings,Items[{Code,Level,Category,Detail}]}]}` 可扩展。
> - **权限**：`AdminPermission` 11 项在；`ViewReports`（Owner/Manager/Viewer）、`VoidSoldOutRecover`（Owner/Manager）、`DiagnosticsExport`（Owner/Manager）、`DbAdmin`（Owner）；`AdminEndpointPolicy` 中间件已全局接管 `/api/Admin/*` 的 CSRF（非 GET）与权限。
> - **无** `GET/PUT /api/Admin/StoreConfig`（配置写端点，见 Q4）；**无** `POST /api/Admin/Backup|Restore`（另阶段，范围外）。
> **范围**：归档卷存储层（`IArchiveStore` 双实现）+ MOVE/封卷/巡检 + 归档只读查询路由（3 端点 + 报表明细接入）+ 营业日切换与统一维护宿主 + 跨营业日未完成（扫描/三策略/List/Close/Resume/报表计数）+ 日志查询/文件日志保留接 StoreConfig/诊断包/Db 状态 + 健康检查扩展。**不做**：`Backup/Restore`、云端上传 §14.2（V2，留契约位）、路由自检 §2.11、补录卷（V1 结论见 §6.5）、`PUT /api/Admin/StoreConfig`（见 Q4）。

---

## 0. 方案摘要

1. **归档卷 = 与主库同结构的三表子集 SQLite 文件（或 SQL Server 同实例独立库 `KdsArchive_yyyy_MM`）**：路径 `{主库目录}/archive/{yyyy}/{yyyy-MM}/orders-{yyyy-MM}.db`（相对数据根存 `ArchiveVolume.FilePath`，不写绝对路径）；卷库 **`journal_mode=DELETE`**（不用 WAL，避免只读打开依赖 `-shm` 与残留 `-wal`）；卷内 `ArchiveMeta` 单行（PRD 7 列）+ `OrderHeader/OrderDetail/OperationLog` 三表（主库 DDL 原样复制，只保留主键）；封卷时一次性建 4 个 `IX_Archive_*` 索引。
2. **`IArchiveStore` 定稿** = PRD §8.2 骨架（`OpenOrCreateAsync / MoveBatchAsync / SealAsync / DeleteBatchAsync / QueryAsync<T>`）+ 3 个加法方法（`CountBatchAsync / VerifyAsync / OpenReadSessionAsync`）；两套实现 `SqliteArchiveStore` / `SqlServerArchiveStore`；业务层只认接口。**MOVE 写路径不 ATTACH**：直接从主库读出该批行 → 写卷连接一个短事务（`INSERT OR IGNORE`）→ 校验行数 → 主库 EF `ExecuteDelete` 一个短事务 → 更新水位；**不依赖跨库原子**（SQLite 与 SQL Server 同一流程，SQL Server 实现内部可把「写卷+校验+删主库」放同一事务，仍推进水位）。
3. **两段保留**：**Phase A（明细 90 天）**：`BusinessDate < 今日 − OrderRetentionDays` 的**整单终态**订单（全部明细 `WorkflowStage ∈ {Done,Cancelled,Void,Closed}`）200 单/批按 `BusinessDate ASC, OrderId ASC`（不跨月混批）→ 卷内 `OrderHeader`（首次写入）+ `OrderDetail` + 该批的 `OperationLog` → 校验头/明细行数 → 删主库 `OrderDetail` → 水位 `LastMovedBusinessDate`。**Phase B（订单头 365 天）**：`BusinessDate < 今日 − OrderHeaderRetentionDays` 且明细已全不在主库 → 打开对应月卷**只读**校验头已在卷内 → 删主库 `OrderHeader`（不写已封卷）。迟到行（落在已封月）不迁、留主库，归档段查询 `UNION` 主库残留（补录卷 V1 不做）。
4. **封卷六步**（维护窗口内发现 `Status=Writing 且 VolumeMonth < 当前营业月`）：① 确认该月无待迁移批次 ② `CREATE INDEX IF NOT EXISTS` 4 个 `IX_Archive_*` ③ `ANALYZE` ④ `PRAGMA integrity_check`（SQL Server `DBCC CHECKDB` 等价）⑤ `Checksum = SHA256(规范序列化)`（算法定稿 §6.3）⑥ `ArchiveMeta` UPSERT + `ArchiveVolume{Status=Sealed, SealedAt, RowCount, SizeBytes, Checksum}`；全程幂等，崩溃重跑。`SchemaVersion` 起点 1；查询按固定投影列集读，旧卷缺列→`null`，`SchemaVersion > 当前` → 显式报错。
5. **统一维护宿主 `MaintenanceHostedService`**（`BackgroundService`，拍周期 60s，`EmitOnceAsync(now)` 可测模式，承接 `ReportAggregationHostedService`/`SoldOutExpiryHostedService`）：窗口 = `[营业日边界 + max(1, MaintenanceWindowStartMinute) 分钟, 下一营业日边界 − 60 分钟)`；**第一相（开窗即跑）**＝营业日切换（写 `OperationLog(Action='BusinessDaySwitch')` 标记 → 跨日扫描标记 `IsCrossDay/CrossDayDays` → 三策略 `MarkOnly/AutoClose/Prompt` → 日志文件保留）；**第二相（门禁 `边界 + 60min`）**＝归档 MOVE → 封卷 → Phase B 头清理 → SQLite `wal_checkpoint(TRUNCATE)/optimize` → 维护记录；每批前检查「本营业日已有在制明细 → 停本拍、`RetrySeconds`(300s) 后重试至截止」。**不重复做**报表聚合（`ReportAggregationHostedService` 原样）。
6. **营业日切换**：权威时点 = `BusinessDateOf(now, BusinessDayStartHour)` 跨过边界；`effectiveToday = max(BusinessDateOf(now), 最近 BusinessDaySwitch 标记)`（`BusinessDayStartHour` 调小不回退）；`FirstBusinessDate` 不参与推进；每营业日只写一次标记（存在性判据走新索引 `IX_OperationLog_Biz_Action`），重启不重复；切换只做跨日/提示/归档触发，**不做**聚合。
7. **跨营业日未完成（§2.14）**：扫描 = `BusinessDate < 今日 AND WorkflowStage ∉ 终态集`（含 `Pending`）→ 写 `IsCrossDay=1, CrossDayDays = 今日 − BusinessDate`；被完成/退菜/报损/恢复时清零（写路径挂点 §9.1）。三策略：`MarkOnly` 只标记；`AutoClose`（`CrossDayAutoCloseDays>0` 且 `CrossDayDays ≥ 阈值`）复用 `CrossDayCloseAsync` 核心自动置 `Closed`（`ClosedReason=CrossDayAutoClose`）；`Prompt` 只标记，清单即 `CrossDay/List?mode=Open`（不另建待办表）。`ClosedReason ∈ {CrossDayAutoClose, CrossDayManual}`；`Resume` 从最近一条 `CrossDayClose` 的 `OperationLog.FromStage/Qty` 还原阶段 + `StageStatus=Waiting` + `IsCrossDay=0/CrossDayDays=0` + 回扣 `CancelledQty`，**不发 POS 回执**。`DETAIL_CLOSED`（已清理，需恢复）与 `DETAIL_CANCELLED`（已退菜）语义已分。报表 `CrossDayOpenCount/CrossDayClosedCount` **本期产出**（`CalcVersion 1→2` + T5 回填）。
8. **归档只读查询**：新增 `ArchiveReportDetailSource`（`Kind=Archive`）并改 `AdminReportService` 真正按段路由与跨段合并（Count/Sum 各段相加、Page 各段取 `skip..skip+size` 内存归并、Stream 逐卷流式）；`Coverage.Notice`：可用→`null`；卷行缺失/`Deleted`→`ArchiveVolumeMissing`；`Corrupted`→`ArchiveVolumeCorrupted`；`ArchiveEnabled=false` 或无归档源→保持既有 `ArchiveUnavailable`（不推翻既有测试）；**归档段 > 3 卷 → `400 VALIDATION_FAILED Reason=ArchiveVolumesExceeded`**；查询必须带 `BusinessDate` 区间或 `PosOrderNo`（禁止全卷扫描）。新增 `GET /api/Admin/Archive/List`、`GET /api/Admin/Archive/Query?posOrderNo=`、`POST /api/Admin/Archive/Export`（`ViewReports`；POST 带 CSRF）。只读连接 `Mode=ReadOnly`、最多同时 3 条、用完即关、**不在主库 EF 连接上 ATTACH**。
9. **日志与诊断**：`GET /api/Admin/Logs`（`kind=Operation|Event`，日期区间必带/默认今日，`pageSize` 1..200 默认 50，`DiagnosticsExport` 权限，管理端按需查询、不涉热路径）；文件日志清理**复用** `KdsLogMaintenance.RunOnce`，参数改由 `StoreConfig`（`LogRetentionDays` 运行期 `max(7,…)`、`LogMaxTotalMb`、`LogCompressAfterDays`、`CrashLogRetentionDays`），调度并入维护宿主，取消 6h 周期；`GET /api/Admin/Diagnostics/Package` 流式 ZIP（≤50MB，含最近 3 天日志/健康快照/脱敏配置快照/库元数据/manifest，**打包时二次脱敏**）；`GET /api/Admin/Db/Status` **本期做**（只读，引擎/版本/文件大小/页数/碎片/WAL/LDF 使用率/恢复模式/最后备份时间，`DiagnosticsExport`）。`Health/SelfCheck` 增 `Archive/Database/Logs/CrossDay` 四类。
10. **数据层零新表零新列**：只加 **3 个 ErrorCode**（`ARCHIVE_VOLUME_MISSING` / `ARCHIVE_VOLUME_CORRUPTED` / `ARCHIVE_SCHEMA_UNSUPPORTED`，只增不改）+ **2 个索引**（`IX_OperationLog_Biz_Action (BusinessDate, Action)`、`IX_EventLog_Time (ReceivedAt)`，两份 DDL + EF 迁移 `AddArchiveLogIndexes`；索引基线 72 → 74 需 PM 同步文档）+ **2 个契约可选字段**（`ReportDetailRowDto` 不加；`DetailRowDto` 末尾加 `IsCrossDay`/`CrossDayDays` 默认值、`LineSnapshot` 同）+ 卷内 `ArchiveMeta`。

---

## 1. 现状核对与口径冲突裁决（本方案一次收口）

| # | 现状（出处） | 冲突 / 缺口 | 本方案裁决 |
|---|---|---|---|
| **C1** | 卡面写「文件日志没有保留天数清理/压缩/总大小上限执行」；实际 `KdsLogMaintenance.RunOnce` + `KdsLogMaintenanceService` **已存在**（`KdsFileLogger.cs:772/1021`），但参数来自 `KdsApiOptions`（`Kds:Logging:*`），调度为「启动首跑 + 每 6h」 | 卡面与代码不一致；且 6h 定时会落在营业中（违反 §13.9.1「营业中不清理」）；`StoreConfig.LogRetentionDays` 等 4 字段空转 | **复用不重写**：`KdsLogMaintenance.RunOnce` 原样保留；参数改由 `StoreConfig` 派生（DB 无行/字段非正 → 回落 `KdsApiOptions`）；调度改为维护窗口内每营业日一次；`KdsLogMaintenanceService` 只保留「启动后首跑一次」（FileLogEnabled 时） |
| **C2** | PRD 10 §13.6.2：`OrderHeader`（终态 L2）主库保留 **1 年**；PRD 10 §13.6.4 ③ MOVE 事务 T2 同批 `DELETE OrderDetail + DELETE OrderHeader` | 同一订单的明细 90 天迁卷、订单头 1 年迁卷，两处口径打架 | **两段保留**：Phase A（90 天）迁明细并把 `OrderHeader` 复制进卷（卷自包含）、主库只删明细；Phase B（365 天）校验头已在对应月卷内再删主库头。`OrderHeaderRetentionDays` 生效（§5.6，Q3） |
| **C3** | PRD 10 §13.6.4 ③ 选批写「所有明细 `StageStatus ∈ {Completed, Cancelled, Skipped}`」；`StageStatus` 枚举只有 `Waiting/Doing/Completed/Skipped`，**无 Cancelled** | 按字面无法实现 | 按「**整单终态**」：该订单**全部**明细 `WorkflowStage ∈ {Done, Cancelled, Void, Closed}`（与 `AdminOutboxService.IsTerminalStage` 同集）；`StageStatus` 不参与选批 |
| **C4** | PRD 10 §13.6.4 ① 卷目录列 `-wal/-shm` 写入期文件；⑦ 查询用 `ATTACH 'file:…?mode=ro'`；SQLite 只读打开 WAL 库需 `-shm` 可写（否则 SQLITE_READONLY / 需 `immutable=1`） | 卷库若用 WAL：只读挂载可能失败、崩溃可能残留 `-wal` 导致卷不自包含 | **卷库固定 `PRAGMA journal_mode=DELETE` + `synchronous=FULL`**（建卷时设置并持久化到文件头）；主库仍 WAL。卷写事务仅 200 单/批（<500ms），回滚日志足够。不再出现 `-wal/-shm` |
| **C5** | 维护时点三处口径：§2.13.4（聚合 +30、归档 +60、不晚于下一营业日前 60 分钟）· §13.9.4（统一维护边界后 + `MaintenanceWindowStartMinute` 默认 30）· 既有 `ReportAggregationHostedService.CloseGateDelay = 30min` | 窗口起点/终点三处不一致 | **统一窗口**：起点 = 边界 + `max(1, MaintenanceWindowStartMinute)`（默认 30）；**归档门禁** `now ≥ 边界 + 60min`（§2.13.4）；**截止** = 下一营业日边界 − 60min；起点 ≥ 截止则本营业日整体跳过。报表 T1 聚合维持既有 +30min 不改（不重复做） |
| **C6** | §13.9.4「若检测到窗口内有活动订单，跳过并顺延」；若按「当天有任何非终态明细」判，24h 营业/早餐 06:00 起的门店永远跳过 | 「营业中不跑」判据会饿死归档 | 判据 =「**当前营业日存在在制明细**（`BusinessDate = 今日 AND WorkflowStage ∈ {Pending,Prep,Cook,Expo}`）」：**每批前**检查，命中 → 停本拍、`RetrySeconds`(默认 300s) 后重试至窗口截止；轻阶段（跨日标记、日志清理）不拦；不改「营业中绝不跑重阶段」红线 |
| **C7** | PRD 08 写 `POST /api/Admin/CrossDay/Close`；已 merge 路由是小写 `/api/Admin/crossday/close`（`AdminOutboxEndpoints.cs:106`） | 路径大小写不一致 | ASP.NET Core 路由**大小写不敏感**，`/api/Admin/CrossDay/Close` 命中的就是既有端点 → **不新增路由、不改路径**；`Close` 复用既有请求/响应 DTO |
| **C8** | `CrossDayCloseAsync` 现不写 `OperationLog.FromStage/Stage`、不写 `IsCrossDay/CrossDayDays`、`ClosedReason` 恒 `CrossDayAutoClose`（手工关闭也写 AutoClose） | `Resume` 无从知道「回原阶段」；报表/清单分不清自动/手工 | **最小改既有方法**：写 `Stage = FromStage = 关闭前 WorkflowStage`、`IsCrossDay=1`、`CrossDayDays=今日−BusinessDate`、`ClosedReason` 入参（`CrossDayManual` 管理端 / `CrossDayAutoClose` 自动策略）；`Resume` 从最近一条 `Action='CrossDayClose'` 的 `FromStage`/`Qty` 还原；无 `FromStage` 的旧行按 `StagePathSnapshot` 首阶段兜底，仍无 → 400 |
| **C9** | §2.14.1 跨日判定 `WorkflowStage ∉ {Done,Cancelled,Void,Closed}`（**含 Pending**）；既有隐式批量只选 `Prep/Cook/Expo` | 扫描与清理集合不一致 | 扫描集合 = 清理候选集合 = `IsDeleted=0 AND BusinessDate < 今日 AND WorkflowStage NOT IN ('Done','Cancelled','Void','Closed')`（含 `Pending`，实际几乎不出现） |
| **C10** | `DetailRowDto` / `LineSnapshot` 无 `IsCrossDay/CrossDayDays`（PRD 08 §10.5.1 标必填）；`OrderDetail` 列已建但全仓零写入 | 屏端无法显示「跨日 N 天」红标/置顶 | 最小加字段清单 §9.7：`LineSnapshot` 尾部加 `bool IsCrossDay = false, int CrossDayDays = 0`；`SnapshotLoader` 填；`DisplayQueryService.ToDto` 填；`DetailRowDto` 尾部同加（带默认值，不破坏既有构造/测试）；置顶由展示层按 `IsCrossDay` 排序（前端卡） |
| **C11** | 报表 `CrossDayOpenCount/CrossDayClosedCount` 恒 0（reporting.md C17）；`ReportDetailFact` 无 `IsCrossDay/ClosedReason`（有 `WorkflowStage`） | 跨日指标无数据 | 本期**产出**（§9.8）：`ReportDetailFact` 加 `bool IsCrossDay = false, string? ClosedReason = null`；`ReportStatBuilder` 算两值；`ReportCalcVersion.Current 1→2` 触发 T5 回填。`UndoCount/UndoRate` 仍按 reporting C17 恒 0（operation-history 方案另管，Q10） |
| **C12** | `OperationLog` 无 `(BusinessDate, Action)` 索引（现有 `IX_OperationLog_Biz (TerminalId, BusinessDate, CreatedAt)` 前导列是 TerminalId）；`EventLog` 只有 `IX_EventLog_Type_Time (EventType, ReceivedAt)`，不带 `EventType` 的日期区间查询会全表扫 | 切换标记查重、跨日计数、`Logs` 查询都要全表扫（踩红线 7 的同类问题） | 两份 DDL 各加 2 索引：`IX_OperationLog_Biz_Action (BusinessDate, Action)`、`IX_EventLog_Time (ReceivedAt)`；EF 迁移 `AddArchiveLogIndexes`；索引基线 **72 → 74**（Q2 请 PM 同步 docs） |
| **C13** | `ArchiveVolume.Checksum` 列宽 nvarchar(128)/TEXT，PRD §9.24 写 nvarchar(64)；PRD §13.6.4 ⑤ 写 `SHA256(...)` | 长度口径 | 列宽不动；写 **64 字符小写 hex**（SHA-256 无前缀），读时长度须 = 64 否则按 `Corrupted` 处理（`ARCHIVE_CHECKSUM_FAILED`） |
| **C14** | 迟到行（业务日落在已封月的新写入/补推行）与 `UX_ArchiveVolume_Month (StoreId, VolumeMonth)` 唯一 + `VolumeMonth nvarchar(7)` 长度限制：无法同月登记第二卷（补录卷） | 迟到行无处写、直接丢/永久留主库都不可接受 | **V1 不做补录卷**；迟到行**留主库不删**（MOVE 跳过已封月）；归档段查询 `UNION` 主库残留（同 `BusinessDate` 区间，走 `IX_OrderDetail_Biz*`），数据不不可见；selfcheck Warn `ARCHIVE_LATE_ROWS:{n}`；V1.1 是否上补录卷留 Q7 |
| **C15** | `LogRetentionDays` 下限 7：`KdsApiOptions.ReadInt(minimum:7)` 只夹取 appsettings；`StoreConfig` 侧**无写端点、无校验**（`GET/PUT /api/Admin/StoreConfig` 未实现） | 「<7 拒绝保存」没有落点 | 运行期：读 `StoreConfig.LogRetentionDays` 时 `Math.Max(7, v)` 夹取，若被夹取写 selfcheck Warn `LOG_RETENTION_DAYS_CLAMPED`；**保存期拒绝**规格写进 §10.2 契约，等 `PUT /api/Admin/StoreConfig` 卡实现（Q4）；用例 B33 标 `PENDING-CONFIG-ENDPOINT` |
| **C16** | `GET /api/Admin/Diagnostics/Package` 需脱敏；`Config/Snapshot/Export`（PRD 08）也需脱敏 | 两处脱敏清单可能各写一套 | 统一清单 §10.5；`KdsLogFormatter.IsSensitiveKey` 复用（键名正则）+ 打包时对日志文本逐行再做一次值替换；**诊断包不含**连接串/密码/PIN/Token 原值 |
| **C17** | `ArchiveVolume.Engine` 默认 `Sqlite`；PRD 07 §8.2 SQL Server 卷 = 独立归档库 `KdsArchive_2026_10` | SQLite 的 `FilePath` 存什么、SQL Server 的卷登记怎么写 | SQLite：`FileName=orders-2026-10.db`，`FilePath=archive/2026/2026-10/orders-2026-10.db`（**相对数据根**，兼容 `DataRoot`/`Kds:ArchivePath` 迁移）；SQL Server：`Engine=SqlServer`，`FileName=KdsArchive_2026_10`，`FilePath=KdsArchive_2026_10`（库名） |
| **C18** | `KdsFileLoggerOptions`（`RetentionDays/CompressAfterDays/MaxTotalMb/CrashRetentionDays`）与 `StoreConfig` 同名字段双份 | 两份配置谁说了算 | **StoreConfig 为准**（库内行存在且字段 >0），`KdsApiOptions`/`Kds:Logging:*` 为兜底（库未就绪、初始化前首跑）；`KdsFileLoggerOptions.FromStoreConfig(storeConfig, apiOptions, clock)` 新工厂 |
| **C19** | `ReportDetailPlanner` 用 `BusinessDate` 的自然月切段（`yyyy-MM`），PRD §2.13.5 卷月份 = `BusinessDate` 的月份 | 看似冲突、实为一致 | 确认：**同一口径**（营业月的月份即 `BusinessDate` 的 month）；`VolumeMonth` 字符串直接取 `segment.VolumeMonth`，不再换算 |
| **C20** | 营业日由配置现算（无存储的「当前营业日」）；`BusinessDayStartHour` 改小（6→4）会让 05:00 时 `BusinessDateOf` 从「昨天」变成「今天→回退」 | 同一营业日重复触发切换/回退 | 切换任务单调化：`effectiveToday = max(BusinessDateOf(now, startHour), 最近一次 BusinessDaySwitch 标记的 BusinessDate)`（§8.1）；历史 `BusinessDate` 永不重算（PRD §2.13.2 规则 2） |

---

## 2. 关键决策总表

| # | 决策 | 选型 | 为什么不选另一个 |
|---|---|---|---|
| **D1** | 卷内结构与主库关系 | 卷内 `OrderHeader`/`OrderDetail`/`OperationLog` = **主库 DDL 原样复制**（列名/类型/可空全同），只保留各表 PRIMARY KEY（`OrderId`/`DetailId`/`Uid`），**不复制主库 72 索引**；封卷时建 4 个 `IX_Archive_*` | 自定义窄表：查询/校验/兼容都要另写映射；把主库索引也复制：卷写入变慢且无意义（卷只按 4 种查询路径访问） |
| **D2** | 卷库日志模式 | **`journal_mode=DELETE` + `synchronous=FULL`**（建卷时设定） | WAL：`mode=ro` 只读打开需 `-shm` 可写、易残留 `-wal` 破坏「卷自包含」；`MEMORY`：崩溃即丢 |
| **D3** | MOVE 是否 ATTACH | **不 ATTACH**：主库读（EF/Dapper）→ 卷独立连接写入（单事务）→ 校验 → 主库 EF `ExecuteDelete`（单事务）→ 水位。**ATTACH/只读连接只用于查询** | PRD 示例的 `ATTACH a` 跨库写法在 WAL 主库下不原子、且要在主库连接上加锁；两段式 + 主键幂等达到同样语义且两引擎同构（SQL Server 也可直接三部分名写入，但流程一致更好维护） |
| **D4** | 水位语义 | `ArchiveVolume.LastMovedBusinessDate` = 卷内**已完整迁出主库**的最大 `BusinessDate`（单调 `max`）；选批 `BusinessDate >= 水位`；水位**只用于审计与跳过已处理区间，不是正确性前提**（正确性 = 主库已无该行） | 用时间戳做断点：跨零点/补推会漏批；把水位当唯一正确性依据：删主库后崩溃未更新水位就永远卡住 → 本设计里重跑自然幂等 |
| **D5** | 批大小与排序 | `Kds:Archive:BatchSize`（默认 **200 单**），`ORDER BY BusinessDate ASC, OrderId ASC`，**单批不跨月**（首单月份定卷） | 跨月混批：一个事务写两个月卷，校验/水位/封卷都复杂化 |
| **D6** | 封卷触发 | 维护宿主第二相扫 `ArchiveVolume WHERE Status='Writing' AND VolumeMonth < 当前营业月`（= 月末已过且新营业月已开）→ `SealAsync`；另有「封卷后崩溃」幂等重跑判据 | 月底最后一秒定时：月末营业日可能跨零点（如 11-01 05:59 仍属 10 月营业月），「月已过」判据天然正确 |
| **D7** | Checksum 算法 | 规范文本行 + SHA-256 hex（§6.3 定稿：`H|`/`D|` 前缀、列序固定、decimal 去尾零、时间秒级 ISO、`|`/`\` 转义、`\n` 分隔） | 对文件字节求哈希：`VACUUM`/页布局差异会让哈希漂；只哈 JSON：列序/空值/尾零不统一 |
| **D8** | SchemaVersion | 起点 **1**；`ArchiveMeta.SchemaVersion` 写封卷时主库版本号；读取时 `SchemaVersion <= Current` 按**固定投影列集**读（卷内没有的列 → `null`），`> Current` → `ARCHIVE_SCHEMA_UNSUPPORTED` | 版本号不写：升级后旧卷结构未知；严格全列匹配：任何加列都让旧卷不可读 |
| **D9** | 补录卷 | **V1 不做**；迟到行留主库 + 归档段 `UNION` 主库残留（C14） | 做补录卷要改 `UX_ArchiveVolume_Month` 或 `VolumeMonth` 长度（DDL 迁移）且查询要合并 N 个文件，收益小（迟到行极少） |
| **D10** | `ArchiveEnabled=false` | MOVE/封卷/巡检/归档查询全关；**不清理** `OrderDetail/OrderHeader`（PRD §13.6.5）；`Archive/List` 返 `ArchiveEnabled:false, Items:[]`；`Archive/Query` 查主库未命中 → 404 `ORDER_NOT_FOUND Reason=ArchiveDisabled`；`Archive/Export` → 400 `VALIDATION_FAILED Reason=ArchiveDisabled`；报表 `Coverage` 维持既有 `ArchiveUnavailable`；selfcheck `Info:ArchiveDisabled` | 关闭时仍删明细：数据直接丢；关闭时报表改 Notice：推翻既有测试口径 |
| **D11** | 归档段查询的多源 | 归档段 = **卷 ∪ 主库残留**（同 `BusinessDate` 区间、主库仅取未迁走的行）；卷行 `Source=Archive`，主库残留行 `Source=Main` | 只查卷：迟到行不可见；只查主库：90 天外明细已删 |
| **D12** | 跨卷上限 | 一次请求（明细查询归档段 / Archive Query / Export）最多 **3 个卷月**；> 3 → `400 VALIDATION_FAILED Reason=ArchiveVolumesExceeded`；Query 未指定月份/区间时默认只查最近 3 个卷并在响应 `SearchedVolumes[]` 回显 | 无限挂卷：文件句柄/内存不可控（PRD §14.1.6）；静默截断：用户以为「没有这单」 |
| **D13** | 只读连接生命周期 | `ArchiveQuerySession.OpenReadAsync(months)` 每卷一条 `SqliteConnection(Mode=ReadOnly)`（等价 `file:…?mode=ro`），最多 3 条，会话结束 `DisposeAsync` 立即关闭；**禁止**在主库 `KdsDbContext` 连接上 `ATTACH` | 主库连接上 ATTACH：连接池跨请求残留挂载、`-shm` 残留；长期持有句柄：封卷/VACUUM/删除失败 |
| **D14** | 营业日切换落点 | 不新建状态表：标记 = `OperationLog(Action='BusinessDaySwitch', BusinessDate=新营业日, OperatorName='System', Result='Success')`；内存只保留 `MaintenanceState`（本拍结果/最近错误，重启即清）；每营业日最多一次（存在性判据走 `IX_OperationLog_Biz_Action`） | 新建 `RuntimeState` 单行表：再加表加迁移；纯内存标记：重启同一天重复跑（Prompt 重复弹） |
| **D15** | 跨日三策略执行 | 全在维护窗口第一相（开窗时）：先 `MarkOnly` 必做标记；`AutoClose` 且 `CrossDayAutoCloseDays > 0` → 标记后按 `CrossDayDays ≥ 阈值` 自动关；`Prompt` → 只标记，清单 = `CrossDay/List?mode=Open` | 在 boundary+0 就自动关：新营业日刚开、POS 回执队列可能未就绪；另建待办表：清单本就是同一条 SQL |
| **D16** | Resume 语义 | 回 `FromStage` + `StageStatus=Waiting` + `IsCrossDay=0/CrossDayDays=0` + `ClosedAt/ClosedReason=null` + `CancelledQty -= 关闭份数` + `NotifyState=Fired`（若无 `LastFireAt` 则 `Placed`）+ `Version+1`；写 `OperationLog(Action='CrossDayResume')`；**不发 POS 回执** | 发补偿回执：POS 契约无「撤销退菜」事件（只能新增事件=改契约）；不回扣 `CancelledQty`：剩余份数错误 |
| **D17** | CrossDay 权限 | `List` = `RequireAdminSession()`（读，同 `/Voids`/`/CallLogs`）；`Close`/`Resume` = `RequireAdminPermission(VoidSoldOutRecover)`（写，同既有 close） | 全挂权限点：Viewer 本就无 P04 以外权限，读端点保持与既有读端点一致 |
| **D18** | 日志查询权限 | `GET /api/Admin/Logs` 与 `Diagnostics/Package`、`Db/Status` 均 `RequireAdminPermission(DiagnosticsExport)`（Owner/Manager 可看，Viewer 不可） | `ViewReports`：Viewer 可看日志（含操作人/事件）过宽；`DbAdmin`：Manager 拿不到状态排障不便 |
| **D19** | 日志查询是否触库 | 是（Dapper 读主库 `OperationLog`/`EventLog`），但**只走管理端 GET、与作业热路径零关系**；必带日期区间（默认今日）且区间 ≤ 31 天（`BusinessDate`/`ReceivedAt`），分页 `1..200` 默认 50；`EventLog` 默认不返回 `Payload`（`includePayload=true` 时截 8KB） | 全表查：30 天 EventLog 数万行+`Payload` JSON；内存索引：日志是持久数据 |
| **D20** | 诊断包 | 同步流式 `application/zip`（`MemoryStream` 上限 50MB，超限截断并在 manifest 标注）；日志取最近 **3 个自然日**（单文件截前 10MB）；含 `logs/`、`health.json`、`config-snapshot.json`、`db-meta.json`、`manifest.txt` | 后台异步包 + 下载链接：多一套状态；无上限打包：现场日志 2GB 打爆内存 |
| **D21** | `GET /api/Admin/Db/Status` | **本期做**（只读，`DiagnosticsExport`）：SQLite `PRAGMA page_count/page_size/freelist_count/journal_mode/auto_vacuum` + 文件大小 + WAL 大小；SQL Server `SERVERPROPERTY` + `sys.database_files` + `sys.databases.log_reuse_wait_desc/recovery_model_desc`；`LastBackupAt` = 备份目录最新文件时间；**只读、绝不 SHRINK/VACUUM** | 不做：`Diagnostics/Package` 的 `db-meta.json` 需同源数据，且 §13.10.3 自检页要用 |
| **D22** | 数据层增量 | **0 新表、0 新列**；2 索引（C12）；3 个新 `ErrorCode`（只增不改）；`ReportDetailFact` +2 字段；`LineSnapshot`/`DetailRowDto` 尾部 +2 默认字段；`ReportCalcVersion 1→2` | 新表（维护状态/补录卷登记）：不必要；改既有列：推翻已合并实现 |
| **D23** | 归档 MOVE 编写路径 | 卷写入/删除/查询用原生 SQL（EF 不映射卷库，属 `IArchiveStore` 内部例外，已在 §11.3 记明）；主库删除走 EF `ExecuteDeleteAsync`（写路径 EF 纪律） | 卷库映射进 `KdsDbContext`：两个 provider 模型混在一起；主库删除手写 SQL：违反「写路径 EF」 |
| **D24** | 定时宿主形态 | 新 `MaintenanceHostedService`（`BackgroundService`，每 60s 拍，`EmitOnceAsync(now)` 可测）+ `MaintenanceService`（scoped 编排）；`Sales` 无新增 Cron 库 | 改动 `ReportAggregationHostedService`：它已稳定且职责单一，不混入归档 |

---

## 3. 数据层：0 表 / 0 列 / 2 索引 + 卷内结构

### 3.1 主库 DDL 增量（两份 DDL 同步）

**SQLite（`docs/Prd/KDS-DDL-SQLite.sql`）**：
```sql
-- 归档/营业日/日志子系统（t_b1130510 §13.6.4 / §2.14 / §13.9）
CREATE INDEX IX_OperationLog_Biz_Action ON OperationLog (BusinessDate, Action);
CREATE INDEX IX_EventLog_Time ON EventLog (ReceivedAt);
```

**SQL Server（`docs/Prd/KDS-DDL-SqlServer.sql`）**：
```sql
CREATE INDEX IX_OperationLog_Biz_Action ON OperationLog (BusinessDate, Action);
CREATE INDEX IX_EventLog_Time ON EventLog (ReceivedAt);
```
（`BusinessDate date` / `Action nvarchar(32)`、`ReceivedAt datetimeoffset` 均已存在；SQL Server 索引名全局不重名要求在此两表前缀下无冲突。）

**EF Core 迁移**（`src/Kds.Infrastructure/Persistence/Migrations/Sqlite/`，新文件 `2026MMDD_AddArchiveLogIndexes.cs`）：
```csharp
migrationBuilder.CreateIndex(name: "IX_OperationLog_Biz_Action", table: "OperationLog", columns: new[] { "BusinessDate", "Action" });
migrationBuilder.CreateIndex(name: "IX_EventLog_Time", table: "EventLog", column: "ReceivedAt");
```
> 索引基线：72 → **74**（07 §9.12 注与 README / 10 号 / 性能设计的「72」口径需 PM 同步，Q2）。`KdsDbContextModelSnapshot` 随之更新；`Model_HasNoPendingChanges` 必须通过。

### 3.2 归档卷文件结构（SQLite 卷；SQL Server 卷同构建在独立库）

**SQLite 卷**（`data/archive/{yyyy}/{yyyy-MM}/orders-{yyyy-MM}.db`，建卷时执行）：
```sql
PRAGMA journal_mode=DELETE;
PRAGMA synchronous=FULL;

CREATE TABLE IF NOT EXISTS ArchiveMeta (
    VolumeMonth    TEXT    NOT NULL,       -- '2026-10'
    SchemaVersion  INTEGER NOT NULL,       -- 主库 schema 版本，V1 起点 = 1
    SealedAt       TEXT,                   -- ISO-8601 秒级带时区；NULL = 仍在写
    RowCountOrder  INTEGER,                -- 封卷时回填
    RowCountDetail INTEGER,                -- 封卷时回填
    Checksum       TEXT,                   -- 封卷时 SHA-256 小写 hex（64 字符）
    KdsVersion     TEXT                    -- 生成该卷的程序版本（AssemblyInformationalVersion）
);

CREATE TABLE IF NOT EXISTS OrderHeader (  -- 列定义 = 主库 OrderHeader 原样（25 列）；仅 PRIMARY KEY
    OrderId TEXT NOT NULL PRIMARY KEY, ...（其余列名/类型/可空与主库 DDL 逐列相同）
);
CREATE TABLE IF NOT EXISTS OrderDetail (  -- 列定义 = 主库 OrderDetail 原样（90 列）；仅 PRIMARY KEY
    DetailId TEXT NOT NULL PRIMARY KEY, ...（与主库 DDL 逐列相同）
);
CREATE TABLE IF NOT EXISTS OperationLog ( -- 列定义 = 主库 OperationLog 原样（27 列）；仅 PRIMARY KEY
    Uid TEXT NOT NULL PRIMARY KEY, ...（与主库 DDL 逐列相同）
);
```
> 卷内**不建**主库的 72 个业务索引与 `UX_*` 唯一约束（避免写入期维护成本与无关冲突）；只靠 PRIMARY KEY 支撑 `INSERT OR IGNORE` 幂等。
> 三表 DDL 的生成方式：**从 `docs/Prd/KDS-DDL-SQLite.sql` 的 `CREATE TABLE` 段照抄列定义**（实现卡可写一次性脚本抽取，勿手敲列名防漂移）；卷建表语句集中放在 `SqliteArchiveStore.SchemaSql` 常量里，测试用 `PRAGMA table_info` 与主库逐列比对（B1）。

**封卷时建的索引（幂等，`IF NOT EXISTS`）**：
```sql
CREATE INDEX IF NOT EXISTS IX_Archive_Order_Time   ON OrderHeader (BusinessDate, CompletedAt);
CREATE INDEX IF NOT EXISTS IX_Archive_Order_No     ON OrderHeader (PosOrderNo);
CREATE INDEX IF NOT EXISTS IX_Archive_Detail_Order ON OrderDetail (OrderId);
CREATE INDEX IF NOT EXISTS IX_Archive_Detail_Time  ON OrderDetail (BusinessDate, DetailId);
ANALYZE;
```

**SQL Server 卷**（`KdsArchive_{yyyy}_{MM}`，如 `KdsArchive_2026_10`）：同 4 表（`ArchiveMeta` + 三表），`CREATE DATABASE [KdsArchive_2026_10]` 后执行对应 `sql` 变体（类型按 §8.1 映射），封卷索引同名；`ArchiveVolume.FileName = FilePath = KdsArchive_2026_10`，`Engine='SqlServer'`；只读查询用 `ApplicationIntent=ReadOnly` 连接串 + 三部分名 `KdsArchive_2026_10.dbo.OrderHeader`（§11.3）。

### 3.3 `ArchiveVolume`（主库）读写口径总表（19 列，无新增列）

| 列 | 何时写 | 值 / 规则 |
|---|---|---|
| `Uid` | 建行 | `Guid.NewGuid()` |
| `StoreId` | 建行 | `StoreConfig.StoreId` |
| `VolumeMonth` | 建行 | `yyyy-MM`（= 该批 `BusinessDate` 的月份） |
| `Engine` | 建行 | `Sqlite` / `SqlServer`（主库 provider） |
| `FileName` | 建行 | SQLite `orders-{yyyy-MM}.db`；SQL Server 库名 |
| `FilePath` | 建行 | SQLite 相对数据根 `archive/{yyyy}/{yyyy-MM}/orders-{yyyy-MM}.db`；SQL Server 库名 |
| `Status` | 建行=`Writing`；封卷=`Sealed`；验收失败/巡检失败=`Corrupted`；恢复后=`Sealed`；V2 上传=`Uploaded`/删除=`Deleted` | 只走状态机（§4.4），非法迁移拒绝并记日志 |
| `BusinessDateFrom` / `BusinessDateTo` | 每批后（单调 min/max） | 该卷已迁入行の最小/最大 `BusinessDate`；封卷时以卷内 `MIN/MAX(BusinessDate)` 校准 |
| `LastMovedBusinessDate` | 每批删主库成功后（单调 max） | 水位（D4） |
| `RowCount` | 每批后累计 +1（明细行数）；封卷时以卷内 `COUNT(*)` 为准 | PRD §9.24：卷内订单明细行数 |
| `SizeBytes` | **仅封卷时**（VACUUM 后） | 卷文件字节数（SQL Server 卷 = `sys.database_files.size*8KB`） |
| `Checksum` | **仅封卷时** | 64 字符小写 hex（§6.3） |
| `SealedAt` | 仅封卷 | 秒级 `DateTimeOffset`（Master 时钟） |
| `HqUploadedAt` / `HqRecordCount` | **本期恒 null**（V2） | 留空 |
| `DeletedAt` | 本期恒 null（V2） | 留空 |
| `CreatedAt` | 建行 | 秒级 |
| `UpdatedAt` | 任何修改 | 秒级 |

**建行时机**：Phase A 首个 200 单批次进入某 `VolumeMonth` 时，`OpenOrCreateAsync(month)` 内 `INSERT` 建行（`Status=Writing`）+ 建卷文件/库；**不预先建空卷**（无数据的月份没有 `ArchiveVolume` 行）。建行与建文件在同一维护拍内：先建行（EF，记 `Uid`），再建文件；若建文件失败 → 行保留 `Writing`、下次重试（幂等 `IF NOT EXISTS`）。

### 3.4 Dapper / EF 分工

| 路径 | 技术 | 说明 |
|---|---|---|
| 主库 `ArchiveVolume` 读写、`OrderDetail`/`OrderHeader` 批量删除、跨日标记/关闭/恢复 | **EF Core 10**（`ExecuteDeleteAsync`/`ExecuteUpdateAsync`/`SaveChangesAsync`） | 写路径纪律；`ExecuteUpdate` 返回影响行数做并发闸 |
| 主库只读查询：`Logs`、`CrossDay/List`、`Archive/List` 元数据、`Db/Status`（SQLite pragma / SQL Server 系统视图） | **Dapper** 原文 SQL（或 EF 简单查询） | 报表/日志/元数据读；全部参数化；分页子句按 provider 选（`LIMIT/OFFSET` vs `OFFSET…FETCH`） |
| 卷写入/删除/校验/封卷/查询 | **`IArchiveStore` 实现内部原生 SQL**（`SqliteConnection` / `SqlConnection`） | 卷库不在 `KdsDbContext` 模型内，属显式例外（D23）；SQLite 卷连接 `Pooling=False` 防句柄滞留 |

---

## 4. 归档卷存储层

### 4.1 路径与配置键

| 项 | 规则 |
|---|---|
| 主库文件路径 | `KdsApiOptions.ConnectionString` 的 `Data Source`（SQLite）；SQL Server 无卷文件 |
| 卷根 | `KdsApiOptions.ArchiveRootPath`（新，配置键 `Kds:ArchivePath`）；缺省 = `Path.Combine(Path.GetDirectoryName(主库文件), "archive")` → 即 PRD `{AppDir}/data/archive/` |
| 卷相对路径 | `{yyyy}/{yyyy-MM}/orders-{yyyy-MM}.db`（`ArchiveVolume.FilePath` 存 `archive/{yyyy}/{yyyy-MM}/orders-{yyyy-MM}.db`，不写绝对路径） |
| 运行配置键（全部走 `IConfiguration`，缺省写死） | `Kds:Archive:BatchSize`=200 · `Kds:Archive:MaxBatchesPerTick`=50 · `Kds:Archive:VacuumOnSeal`=true · `Kds:Maintenance:ScanSeconds`=60 · `Kds:Maintenance:RetrySeconds`=300 · `Kds:Maintenance:MaxStepSeconds`=600 |
| `OrderHeaderRetentionDays` 兜底 | 缺省/≤0 → 365；`OrderRetentionDays` 缺省/≤0 → 90（与 `ReportAggregationHostedService.DefaultRetentionDays` 一致） |

### 4.2 `IArchiveStore` 接口定稿（PRD §8.2 骨架 + 3 个加法方法）

> 位置：`src/Kds.Infrastructure/Archive/`（或 `Kds.Core/Ports/IArchiveStore.cs` + 实现在 `Kds.Infrastructure/Archive/`；推荐**接口放 `Kds.Core/Ports`**，实现在 Infrastructure，业务层只引接口——PRD 07 §8.2 未定位置，本方案定为 `Kds.Core/Ports/IArchiveStore.cs`）。

```csharp
namespace Kds.Core.Ports;

/// <summary>归档卷存储抽象（PRD 07 §8.2；Sqlite / SqlServer 两套实现，业务层不感知引擎）。</summary>
public interface IArchiveStore
{
    /// <summary>卷引擎标识：<c>Sqlite</c> / <c>SqlServer</c>（写 ArchiveVolume.Engine）。</summary>
    string Engine { get; }

    /// <summary>打开或创建某月卷（幂等；建目录/建卷文件或归档库 + 卷内 4 表 + 建 ArchiveMeta 空行）。</summary>
    Task<ArchiveVolumeInfo> OpenOrCreateAsync(string volumeMonth, CancellationToken ct);

    /// <summary>幂等写卷（单事务）：把该批 OrderHeader / OrderDetail / OperationLog 写入卷（已存在则忽略），返回实际/已存在行数。</summary>
    Task<MoveBatchResult> MoveBatchAsync(MoveBatchRequest req, CancellationToken ct);

    /// <summary>卷内该批 OrderId 的行数（校验用；头/明细分别计）。</summary>
    Task<ArchiveCounts> CountBatchAsync(string volumeMonth, IReadOnlyList<Guid> orderIds, CancellationToken ct);

    /// <summary>删除主库存量（后置；由调用方用 EF 执行时可不调用本方法——本方法留给 SQL Server 实现内部合并事务用）。</summary>
    Task<int> DeleteBatchAsync(MoveBatchRequest req, CancellationToken ct);

    /// <summary>封卷六步（幂等）：建索引 → ANALYZE → integrity_check → Checksum → ArchiveMeta → 返回结果（调用方写 ArchiveVolume.Status）。</summary>
    Task<SealResult> SealAsync(ArchiveVolumeDescriptor vol, CancellationToken ct);

    /// <summary>完整性校验（封卷后巡检 / 手册重校验）：重算 Checksum 与 integrity_check，与 ArchiveMeta 比对。</summary>
    Task<ArchiveVerifyResult> VerifyAsync(ArchiveVolumeDescriptor vol, CancellationToken ct);

    /// <summary>只读查询会话（≤ 3 卷；用完 DisposeAsync 关闭全部连接）。<paramref name="months"/> 为空或 >3 抛 ArgumentException。</summary>
    Task<ArchiveQuerySession> OpenReadSessionAsync(IReadOnlyList<string> months, CancellationToken ct);

    /// <summary>单卷只读查询（PRD 骨架方法；等价 OpenReadSessionAsync([month]) 的便捷重载，内部走同一实现）。</summary>
    IAsyncEnumerable<T> QueryAsync<T>(ArchiveQueryRequest request, CancellationToken ct);
}

public sealed record ArchiveVolumeDescriptor(string VolumeMonth, string StoreId, string? FilePath, string Engine);
public sealed record MoveBatchRequest(string VolumeMonth, string StoreId, IReadOnlyList<Guid> OrderIds, DateOnly BatchMinBusinessDate, DateOnly BatchMaxBusinessDate, DateTimeOffset Now);
public sealed record MoveBatchResult(string VolumeMonth, int HeaderRowsInserted, int HeaderRowsAlreadyPresent, int DetailRowsInserted, int DetailRowsAlreadyPresent, int OperationLogRowsInserted);
public sealed record ArchiveCounts(int HeaderCount, int DetailCount);
public sealed record SealResult(string VolumeMonth, int RowCountOrder, int RowCountDetail, long SizeBytes, string Checksum, DateTimeOffset SealedAt);
public sealed record ArchiveVerifyResult(bool Ok, string? FailureCode, string? Detail);   // FailureCode: IntegrityCheckFailed / ChecksumMismatch / SchemaTooNew / MetaMissing
public sealed record ArchiveQueryRequest(string VolumeMonth, DateOnly FromBusinessDate, DateOnly ToBusinessDate, string? PosOrderNo, int? LineNo, int Limit);
```

**`ArchiveQuerySession`（只读）**：
```csharp
public sealed class ArchiveQuerySession : IAsyncDisposable
{
    public IReadOnlyList<string> Months { get; }                           // 已挂载卷（≤3）
    public Task<IReadOnlyList<T>> QueryAsync<T>(void-unused…);             // 具体方法见下（实现卡定型签名）
    // 必需方法（本方案契约）：
    // Task<ArchiveCounts> CountByBusinessDateAsync(DateOnly from, DateOnly to, DetailFilter f, CancellationToken ct)
    // Task<IReadOnlyList<ArchiveOrderRow>> QueryOrdersAsync(ArchiveQueryRequest req, CancellationToken ct)  // 按 PosOrderNo 或 BusinessDate 区间，LIMIT
    // Task<IReadOnlyList<ArchiveDetailRow>> QueryDetailsAsync(ArchiveDetailQuery q, CancellationToken ct)  // 报表明细投影 + 分页/流式
    public ValueTask DisposeAsync();                                       // 关闭全部连接（DETACH 等价）
}
```

**实现约束（两套实现共同）**：
- `OpenOrCreateAsync` 幂等：卷存在（文件/库）→ 只保证 `ArchiveMeta` 空行存在（`INSERT OR IGNORE` / `IF NOT EXISTS`），不重建表；`ArchiveVolumeInfo{VolumeMonth, FilePath, Engine, Created}`。
- `MoveBatchAsync` 幂等：主键冲突即忽略（SQLite `INSERT OR IGNORE`；SQL Server `INSERT … SELECT … WHERE NOT EXISTS` 或 `MERGE`）；同批重跑两次卷内行数不变。
- 一切时间/日期/GUID 写入格式与主库一致（秒级 ISO-8601 带偏移 / `yyyy-MM-dd` / `Guid.ToString("D")` 小写）。

### 4.3 `SqliteArchiveStore` 实现要点

| 项 | 规则 |
|---|---|
| 连接 | `new SqliteConnection($"Data Source={volumeFile};Pooling=False")`（**不复用主库连接**、不进池）；每操作短开短关 |
| 建卷 | `Directory.CreateDirectory(dir)` → 打开（文件不存在则创建）→ `PRAGMA journal_mode=DELETE; PRAGMA synchronous=FULL;` → 建 4 表/索引（§3.2）→ `ArchiveMeta` 插入空行（`SchemaVersion=ArchiveSchemaVersion.Current`, `SealedAt=NULL`） |
| 写批 | 单事务 `BEGIN IMMEDIATE`（`SqliteTransaction`）：`INSERT OR IGNORE INTO OrderHeader (...) VALUES (...)`（逐行参数化；仅首次出现在卷中的订单头，可用 `SELECT OrderId FROM OrderHeader` 判存在减少无效写，但 `INSERT OR IGNORE` 已幂等）→ `INSERT OR IGNORE INTO OrderDetail` → `INSERT OR IGNORE INTO OperationLog`（仅该批明细/订单关联日志，主库此时仍存在，见 §5.3）→ `COMMIT`；批内行数 ≤ 200 单 × ~5 明细 ≈ 1000 行，单事务 < 500ms |
| 校验 | 写后（同连接、新读）：`SELECT COUNT(*) FROM OrderHeader WHERE OrderId IN (@ids)`、`SELECT COUNT(*) FROM OrderDetail WHERE OrderId IN (@ids)` 与主库该批计数比对（§5.3 步 4）；**SQLite 参数上限（默认 999/32766）**：200 逐项 IN 列表安全，若调大批 `BatchSize > 999` 则分批 IN 或改用临时表（实现卡注意） |
| 删主库 | **不在本类**：由 `ArchiveMoveService` 用 `KdsDbContext.OrderDetails.Where(...).ExecuteDeleteAsync()`（单事务一条 SQL）+ 影响行数校验；`DeleteBatchAsync` 仅 SQL Server 实现有实义（合并事务），SQLite 实现抛 `NotSupportedException` 或返回 0（接口契约要求可由编排层绕过） |
| 封卷 | `SealAsync`（§6.2）：4 个 `CREATE INDEX IF NOT EXISTS` → `ANALYZE` → `PRAGMA integrity_check`（返回单行 `ok`）→ 算 Checksum（全量扫描 `OrderHeader`/`OrderDetail`，按主键排序流式读）→ `UPDATE/INSERT ArchiveMeta`（`SealedAt`, `RowCountOrder`, `RowCountDetail`, `Checksum`, `KdsVersion`）→ 可选 `VACUUM`（`Kds:Archive:VacuumOnSeal`，之后 `FileInfo.Length` 为 `SizeBytes`）→ 关闭连接 |
| 只读 | `Mode=ReadOnly`（`SqliteConnectionStringBuilder{ Mode = SqliteOpenMode.ReadOnly }`，文件必须存在否则抛 `SqliteException` → 调方转 `ARCHIVE_VOLUME_MISSING`）；`OpenReadSessionAsync` 每卷一条连接，最多 3 条 |
| 错误分类 | 包装成 `ArchiveStoreException{Code, InnerException}`：`VolumeMissing` / `Corrupted`（`SqliteException` 19/26/11 等） / `SchemaTooNew` / `WriteFailed`（IO/磁盘满） |

### 4.4 卷五态状态机（`Writing / Sealed / Uploaded / Corrupted / Deleted`）

纯函数 `ArchiveVolumeStateMachine.CanTransition(string from, string to)`（`src/Kds.Core/Domain/ArchiveVolumeState.cs`，单测覆盖下表每一格）：

| From \ To | Writing | Sealed | Uploaded | Corrupted | Deleted |
|---|:-:|:-:|:-:|:-:|:-:|
| **Writing** | 否(no-op) | ✅ 封卷成功 | ❌ | ✅ 写失败/校验失败 | ❌ |
| **Sealed** | ❌ | 否(no-op) | ✅（V2 上传成功） | ✅ 巡检/重校验失败 | ❌ |
| **Uploaded** | ❌ | ❌ | 否 | ❌ | ✅（V2 `MoveAndDeleteAfterUpload` 到期） |
| **Corrupted** | ❌ | ✅ 从备份恢复并重校验通过 | ❌ | 否 | ❌ |
| **Deleted** | ❌ | ❌ | ❌ | ❌ | 否 |

- 非法迁移：`CanTransition=false` 时**拒绝**（不写库）并 `LogWarning("archive volume illegal transition {from}->{to} month={m}")`；API/任务层返回 `409 VALIDATION_FAILED Reason=InvalidVolumeTransition`。
- 同一门店同时只允许 **1 个 `Writing` 卷**：`OpenOrCreateAsync` 前检查 `ArchiveVolume WHERE StoreId=@s AND Status='Writing' AND VolumeMonth<>@m` → 存在则先封卷该月（若月份 < 当前月）或拒绝开新卷（月份相同才是唯一）。
- 状态常量集中在 `ArchiveVolumeStatuses`（`Writing/Sealed/Uploaded/Corrupted/Deleted`），禁止散写字符串。

### 4.5 `ArchiveEnabled=false` 时的行为

| 场景 | 行为 |
|---|---|
| MOVE / 封卷 / 巡检 | 全跳过（维护宿主写维护记录 `ArchiveSkipped:Disabled`）；不建 `ArchiveVolume` 行、不建卷文件 |
| Phase B 头清理 / 明细保留清理 | **跳过**（PRD §13.6.5：关闭归档时禁止清理明细；`OrderHeader` 同样不删） |
| `GET /api/Admin/Archive/List` | `200 { ErrorCode:"OK", ArchiveEnabled:false, Items:[], Total:0 }` |
| `GET /api/Admin/Archive/Query` | 仍查主库（90 天内可查）；未命中 → `404 ORDER_NOT_FOUND Reason=ArchiveDisabled` |
| `POST /api/Admin/Archive/Export` | `400 VALIDATION_FAILED Reason=ArchiveDisabled` |
| 报表明细归档段 | 无可用归档源 → 维持既有 `Coverage{Partial=true, UncoveredFrom/To, Notice="ArchiveUnavailable"}`（**不推翻既有 B41/B42 测试**） |
| `Health/SelfCheck` | `Category="Archive"`：`Info` 条目 `ArchiveDisabled`；（`ArchiveEnabled=true` 时见 §10.6） |
| 关闭→打开 | 重新开启后：MOVE 从水位继续；已封月迟到行仍留主库；无数据丢失 |

### 4.6 卷自检项（`Health/SelfCheck` `Category="Archive"`）

| Code | Level | 判据 |
|---|---|---|
| `ArchiveDisabled` | Info | `ArchiveEnabled=false` |
| `ArchiveVolumeMissingFile:{month}` | Error | `ArchiveVolume` 行存在（`Status ∈ Writing/Sealed/Uploaded`）但 SQLite 卷文件不在 / SQL Server 库不存在 |
| `ArchiveVolumeCorrupted:{month}` | Error | `Status=Corrupted`（或 `OpenReadSession` 抛 `Corrupted`） |
| `ArchiveVolumeStuckWriting:{month}` | Warn | `Status=Writing` 且 `VolumeMonth < 当前营业月` 且 `SealedAt IS NULL`（下次维护会重封；持续 > 1 天即警告） |
| `ArchiveLateRows:{n}` | Warn | 主库存在 `BusinessDate < 今日 − OrderRetentionDays` 且月份卷已 `Sealed` 的明细未迁出（C14） |
| `ArchiveChecksumFailed:{month}` | Error | 最近一次 `VerifyAsync` 返回 `ChecksumMismatch` / `IntegrityCheckFailed` |
| `ArchiveWriteFailed:{reason}` | Warn | 最近维护拍 `ARCHIVE_WRITE_FAILED` / `ARCHIVE_ROW_MISMATCH`（内存 `MaintenanceState` 保留最近错误，重启清） |

---

## 5. MOVE 任务（主库 → 归档卷）

### 5.1 选批条件（Phase A：明细）

记号：`today = max(BusinessDateOf(now, BusinessDayStartHour), 最近 BusinessDaySwitch 标记)`；`cutoff = today.AddDays(-OrderRetentionDays)`（`OrderRetentionDays` ≤0 取 90）；`watermarkM = ArchiveVolume(VolumeMonth=M).LastMovedBusinessDate`。

```
候选订单（按 BusinessDate ASC, OrderId ASC）：
  OrderHeader o（IsDeleted = 0）
  AND o.BusinessDate <  cutoff
  AND o.BusinessDate >= watermarkM（水位移 null → 不设下界）
  AND o.BusinessDate BETWEEN M月首日 AND M月末日（单批不跨月：M = 首个候选的月份）
  AND 该订单至少 1 条明细（EXISTS OrderDetail）
  AND NOT EXISTS (OrderDetail 中该订单尚有 WorkflowStage NOT IN ('Done','Cancelled','Void','Closed') 的行)
  AND M 月卷状态 ≠ Sealed/Uploaded/Deleted（**已封月 = 迟到行，跳过不迁**，C14）
LIMIT BatchSize（默认 200 单）
```
- 所有明细含 `IsDeleted=1` 的行：选批时一并 DELETE（`WHERE OrderId IN (...)` 不限 `IsDeleted`），保证订单头计数无孤儿；卷内按原样写入（含 `IsDeleted=1` 行——历史保真）。
- 实现：EF 只读查询（`OrderHeaders.Where(...).OrderBy(BusinessDate).ThenBy(OrderId).Take(batch)`）+ 一条 `OrderDetail` 聚合子查询判终态（`GroupBy(OrderId).Any(nonTerminal)`）——**禁 N+1**（先取 200 个 OrderId 的明细一次加载）。
- 同批「终态」判据在删除前**复核一次**（读明细后再次检查，防批次期间新改动；若期间有非终态 → 该单**剔出本批**（不写卷不删），下一轮再试）。

### 5.2 批大小 / 事务边界 / 幂等键

| 项 | 规则 |
|---|---|
| 批大小 | 200 单（`Kds:Archive:BatchSize`；调大需注意 SQLite `IN` 参数上限，见 §4.3）；每拍最多 `MaxBatchesPerTick`（50）批或到窗口截止（先到为准） |
| 单批流程 | ① 复核终态 → ② 读主库该批 `OrderHeader`（整行）+ `OrderDetail`（整行）+ `OperationLog`（`OrderId IN ids OR DetailId IN detailIds`，主库仍在保留期时）→ ③ `IArchiveStore.MoveBatchAsync`（卷单事务写入 `INSERT OR IGNORE`；**若该月卷已 Sealed → 本批放弃**）→ ④ `CountBatchAsync` 校验：`卷内 OrderDetail 该批计数 == 主库该批 OrderDetail 计数` 且 `卷内 OrderHeader 该批计数 >= 主库该批 OrderHeader 计数` → ⑤ 主库 EF 单事务 `db.OrderDetails.Where(d => ids.Contains(d.OrderId)).ExecuteDeleteAsync()`；**影响行数必须 == 主库该批明细数**：不等（并发改动/漏行）→ 该批不推进水位、记 `ARCHIVE_ROW_MISMATCH` 告警、下一拍重试（`ExecuteDelete` 单条语句原子执行；重复执行幂等）→ ⑥ 更新 `ArchiveVolume`（水位/From/To/RowCount/UpdatedAt，EF `SaveChanges`）→ ⑦ 下一批 |
| 幂等键 | **无独立幂等表**：卷侧主键幂等（`INSERT OR IGNORE`，`OrderId`/`DetailId`/`Uid`）；主库侧 `DELETE WHERE OrderId IN (...)` 幂等；**批次身份 = `(VolumeMonth, MinOrderIdOrdinal, MaxOrderIdOrdinal)`** 只用于日志/维护记录（`OperationLog.AfterState`） |
| 失败处置 | 行数不等 → 放弃该批（不删主库、不推进水位）+ 告警 `ARCHIVE_ROW_MISMATCH`（`LogWarning` + selfcheck `ArchiveWriteFailed`）+ 本拍停止循环（防连环失败）；写卷异常（磁盘满/IO）→ `ARCHIVE_WRITE_FAILED` + 本拍停止，主库不动，清空间后下一拍自动续跑；删除主库异常 → 回滚（EF 事务内无提交即无改动），下一拍重试（卷已写 → `INSERT OR IGNORE` 幂等） |
| 水位推进 | ⑥ 中：`LastMovedBusinessDate = max(old, batchMaxBusinessDate)`；`BusinessDateFrom = min(old, batchMin)`；`BusinessDateTo = max(old, batchMax)`；`RowCount += batchDetailRows` |
| 日志/维护记录 | 每个维护拍结束写 1 行 `OperationLog(Action='Maintenance', OperatorName='System', BusinessDate=today, AfterState="Archive:Moved{n}Orders/{m}Details;Batches:{k};Seal:{sealed}" )`（走新索引；不逐批写，防日志膨胀）；告警走 `LogWarning` + 维护记录 `Remark` |

### 5.3 执行时机与宿主调度

- **时机**（C5）：统一维护宿主 `MaintenanceHostedService`（新增 `src/Kds.Api/Maintenance/MaintenanceHostedService.cs`，注册照 `ReportAggregationHostedService`：`AddSingleton` + `AddHostedService`），每 `Kds:Maintenance:ScanSeconds`（60s）一拍，`EmitOnceAsync(now)` 可直调（测试确定性）。
- **窗口**：`boundary = BusinessDayStart(today, BusinessDayStartHour, now.Offset)`；`windowOpen = boundary + max(1, MaintenanceWindowStartMinute)分钟`（默认 +30min）；`archiveGate = boundary + 60min`（§2.13.4）；`deadline = nextBoundary − 60min`（`nextBoundary = boundary + 24h`）。`now < windowOpen || now >= deadline` → 本拍跳过重阶段（轻阶段同规则，不跨营业时段）。
- **每拍步骤**（详见 §8.2）：
  1. `BusinessDaySwitch`（若本营业日无标记）→ 写标记 + 跨日扫描 + 三策略 + 日志维护；
  2. 归档：`now >= archiveGate` 且 `ArchiveEnabled` 且（本营业日无在制明细）→ `ArchiveMoveService.MoveAllAsync(now)`（Phase A 循环）→ `ArchiveSealService.SealPendingAsync(now)` → `ArchiveHeaderSweepService.SweepAsync(now)`（Phase B）；
  3. SQLite 维护：`PRAGMA wal_checkpoint(TRUNCATE)` + `PRAGMA optimize`；SQL Server：`DB_RECOVERY_MODE_CHANGED` / `DB_LOG_GROWING` 检查（只告警不改，PRD §13.9.2）；
  4. 写维护记录 `OperationLog(Action='Maintenance')`。
- **在制明细闸**（C6）：每批前 `db.OrderDetails.AnyAsync(d => !d.IsDeleted && d.BusinessDate == today && (d.WorkflowStage == Prep || Cook || Expo || Pending))` → 命中即停本拍，`RetrySeconds`（300s）后再试；轻阶段（跨日标记/日志维护）不拦。
- **单项超时**：每步 10 分钟（`Kds:Maintenance:MaxStepSeconds`=600）超时记 Warning 并继续下一步（PRD §13.9.4）。
- **「不重复做」**：报表 T+1 聚合仍由 `ReportAggregationHostedService` 负责（+30min），维护宿主**不调** `ReportAggregator`。

### 5.4 SQL Server 差异（`SqlServerArchiveStore`）

| 项 | SQLite | SQL Server |
|---|---|---|
| 卷载体 | `.db` 文件 | 同实例独立库 `KdsArchive_{yyyy}_{MM}`（`CREATE DATABASE` 需 `CREATE DATABASE` 权限；无权限 → `ARCHIVE_WRITE_FAILED` + selfcheck Warn `ArchiveCreateDatabaseDenied`） |
| 写卷 SQL | `INSERT OR IGNORE INTO …` | `INSERT INTO [KdsArchive_2026_10].dbo.OrderHeader (…) SELECT … WHERE NOT EXISTS (SELECT 1 FROM … WHERE OrderId=@id)`（逐行参数化或表值参数；**不用 `MERGE`** 以免触发已知并发坑） |
| 事务边界 | 两段（卷事务 + 主库事务）+ 水位 | 接口同、内部**可**把「写卷 + 校验 + 删主库 `DELETE FROM [KdsDb].dbo.OrderDetail WHERE OrderId IN (…)`」放同一连接同一事务（同实例跨库原子，PRD §8.2），**仍推进水位**（审计/断点一致） |
| 封卷 | `PRAGMA integrity_check` + `ANALYZE` + `VACUUM` | `DBCC CHECKDB(N'KdsArchive_2026_10') WITH NO_INFOMSGS` + `UPDATE STATISTICS`（无 VACUUM；`SizeBytes` = `SUM(size)*8*1024` from `sys.database_files`） |
| 只读 | `Mode=ReadOnly` | 只读账号连接串（`ApplicationIntent=ReadOnly`）+ 三部分名 `[KdsArchive_2026_10].dbo.OrderDetail`；文档化要求：归档库对运行账号授予 `db_datareader` 即可，不授写 |
| 日期/布尔/十进制 | 文本/0-1/REAL 强转 | 原生 `date`/`bit`/`decimal`；Dapper 读仍统一按字符串解析（§11.3） |
| 索引/查询 | `LIMIT @PageSize OFFSET @Skip` | `OFFSET @Skip ROWS FETCH NEXT @PageSize ROWS ONLY` |

> 本期测试基线（无 SQL Server 实例）只跑 SQLite 实现；SQL Server 实现须以「同 SQL 契约测试」覆盖（§11.4，tester 可选本地实例或 mock 编译期保证）。

### 5.5 Phase B：订单头 365 天迁卷清理（`OrderHeaderRetentionDays`）

```
候选：OrderHeader o（IsDeleted=0） AND o.BusinessDate < today − OrderHeaderRetentionDays（默认 365）
      AND NOT EXISTS (SELECT 1 FROM OrderDetail d WHERE d.OrderId=o.OrderId)   -- 明细已全部迁走
LIMIT 500 / 拍
步骤：① 目标卷 M = o.BusinessDate 的 yyyy-MM；ArchiveVolume(M) 必须存在且 Status ∈ {Writing, Sealed, Uploaded}
      ② 打开卷只读：SELECT 1 FROM OrderHeader WHERE OrderId IN (ids) 计数 == 候选数（**不写已封卷**）
      ③ 全部在卷内 → 主库 EF `db.OrderHeaders.Where(h => ids.Contains(h.OrderId)).ExecuteDeleteAsync()` → 影响行数 == 候选数
      ④ 任一不在卷内 → 跳过该批 + selfcheck Warn `ArchiveHeaderMissingInVolume:{n}`（不删，防丢）
```
- 迟到行（month 卷已封）：其明细在 Phase A 被跳过 → 仍留在主库 → Phase B 因「明细还在」也不会删头 → 一致。
- 实现卡：`ArchiveHeaderSweepService`（可在归档卡内一并写，见 §13 卡 2）。

### 5.6 迟到行（业务日落在已封月）

| 项 | 规则 |
|---|---|
| 判定 | `OrderDetail.BusinessDate < today − OrderRetentionDays` 且其月份 `ArchiveVolume.Status ∈ {Sealed, Uploaded}`（或该月卷不存在但月份 < 当前月且已有后续月卷） |
| 处理 | Phase A 选批天然排除（条件 `M 月卷状态 ≠ Sealed`）；Phase B 排除（明细仍在）；**不删不迁**；留在主库 |
| 可见性 | 归档段查询 = 卷 ∪ 主库残留（D11），按 `BusinessDate` 区间同时查主库（走 `IX_OrderDetail_Biz*`）→ 迟到行 `Source=Main` |
| 告警 | selfcheck Warn `ArchiveLateRows:{n}`（`COUNT` 一次走 `OrderDetail.BusinessDate < cutoff` 的索引扫描） |
| V1.1 演进 | 补录卷 `orders-2026-10-patch1.db` 需登记第二卷（要拆 `UX_ArchiveVolume_Month` 或加 `VolumeSequence` 列）→ 本阶段不做（Q7） |

### 5.7 崩溃恢复七类故障场景（判据 + 恢复）

| # | 场景 | 现场判据 | 恢复路径（重启/下一拍） | 结果 |
|---|---|---|---|---|
| **S1** | 写卷 T1 已提交、删主库前崩溃 | 卷内已有该批行；主库仍有同批行 | 下拍重选同批 → `INSERT OR IGNORE`（0 新增）→ 校验通过 → 删主库 → 水位推进 | 无重复无丢失 |
| **S2** | 写卷事务中途崩溃 | 卷连接回滚日志自动回滚；卷内该批计数 = 0（或部分已提交？不可能，单事务） | 下拍重写整批 | 同上 |
| **S3** | 删主库事务中途崩溃 | 主库事务回滚；主库行仍在；卷已有行 | 同 S1 | 同上 |
| **S4** | 删主库已提交、水位未更新 | 主库无该批行；`ArchiveVolume.LastMovedBusinessDate` 落后 | 下拍候选 = 主库剩下的（可能 0）→ 循环结束；水位停在旧值（`>=` 过滤下不影响正确性，仅审计值偏低，D4）；下次有批量时自然推进到新 max | 正确；水位可滞后 |
| **S5** | 封卷中途崩溃（建索引/ANALYZE 后、ArchiveMeta 前） | `ArchiveVolume.Status=Writing` 且 `VolumeMonth < 当前营业月`；`ArchiveMeta.SealedAt IS NULL` | 下拍 `SealPendingAsync` 重跑：`CREATE INDEX IF NOT EXISTS`（已有跳过）→ ANALYZE → integrity_check → Checksum → ArchiveMeta UPDATE → Status=Sealed | 幂等重做 |
| **S6** | ArchiveMeta 已写、主库 `Status=Sealed` 未写 | 卷内 `ArchiveMeta.SealedAt` 非空；`ArchiveVolume.Status=Writing` | 同 S5 重跑（Checksum 重算与已写一致；`UPDATE ArchiveMeta` 覆盖幂等）→ Status=Sealed | 幂等 |
| **S7** | 卷文件被误删 / 卷损坏 / 写失败 | ① 行在文件不在（`File.Exists=false` / `SqliteConnection` 抛 `SQLITE_CANTOPEN`）② `PRAGMA integrity_check != ok` 或 Checksum 不匹配 ③ 写时 IO 异常/磁盘满 | ① 不改 Status（保持行）；selfcheck Error `ArchiveVolumeMissingFile:{m}`；查询报 `ARCHIVE_VOLUME_MISSING`；不静默重开空卷（**禁止**：会生成空卷覆盖语义）② 置 `Corrupted`（`Writing/Sealed → Corrupted`）+ selfcheck Error + 查询报 `ARCHIVE_VOLUME_CORRUPTED`；人工从备份恢复后 `Corrupted → Sealed` 重校验 ③ 放弃本批（不删主库）+ `ARCHIVE_WRITE_FAILED` + 停本拍 + 清空间后续跑 | 显式错误、不丢数据 |

> 补充判据（进单元测试）：**幂等性**——「同批 `MoveBatchAsync` 调两次 → 卷内 `COUNT(*)` 不变」；**不静默**——卷缺失时明细查询返回 `Coverage.Notice="ArchiveVolumeMissing"` + `Rows=[]`，绝不 200 空列表当作「没这单」。

---

## 6. 封卷

### 6.1 触发

维护宿主第二相（`now >= archiveGate`）扫 `ArchiveVolume WHERE Status='Writing'`：
- `VolumeMonth < 当前营业月（effectiveToday 的 yyyy-MM）` → 进入封卷（该月所有可迁批次已在上一步 Phase A 跑完；如仍有跨月条件未满足的订单——均为迟到行/非终态，按 C14 留主库，不阻塞封卷）；
- `VolumeMonth == 当前营业月` → 不封（当月仍在写）。
- 也可被 `ArchiveMoveService` 在月末同拍「Phase A 跑完 → 当月不再有候选 → `VolumeMonth < 当前营业月`」自然触发，不额外建定时器。

### 6.2 封卷六步（`SealAsync`；全程幂等，崩溃重跑）

| 步 | 动作 | 幂等要点 |
|---|---|---|
| 1 | **确认无待迁移**（当日该月 Phase A 无候选：`无候选` 即跑完；`Batch` 被在制闸/窗口止 → 本轮不封卷，留到下一拍/下一窗口） | — |
| 2 | **建索引**：4 条 `CREATE INDEX IF NOT EXISTS IX_Archive_*`（§3.2） | `IF NOT EXISTS` 幂等 |
| 3 | **ANALYZE**（更新统计信息） | 幂等 |
| 4 | **完整性校验**：SQLite `PRAGMA integrity_check` 必须返回单结果 `ok`；SQL Server `DBCC CHECKDB(...) WITH NO_INFOMSGS` 无错误行；失败 → `Status=Corrupted` + 返 `SealResult` 失败/抛 `ArchiveStoreException(Corrupted)` | 幂等 |
| 5 | **Checksum**（§6.3）→ 写 `ArchiveMeta`（UPSERT 单行：`SealedAt`, `RowCountOrder`, `RowCountDetail`, `Checksum`, `KdsVersion`, `SchemaVersion`, `VolumeMonth`） | `UPDATE` 覆盖幂等 |
| 6 | **`ArchiveVolume` 更新**：`Status=Sealed`、`SealedAt`、`RowCount`(=RowCountDetail)、`SizeBytes`（VACUUM 后 `FileInfo.Length` / SQL Server 文件字节）、`Checksum`、`BusinessDateFrom/To`（卷内 `MIN/MAX(BusinessDate)`）、`UpdatedAt`；写维护记录 `Sealed:{m}` | EF `SaveChanges`；状态机校验 `Writing→Sealed` |

> 可选第 7 步 `VACUUM`（`Kds:Archive:VacuumOnSeal`，默认 `true`）：`VACUUM` 在 `integrity_check` 之后、`ArchiveMeta` 之前做（VACUUM 后文件大小变化需重算 `SizeBytes`）；失败不阻塞封卷（记 Warning）。
> 封卷后任何写入尝试：`IArchiveStore` 只读/写入方法见 `Status != Writing` 即抛 `ArchiveStoreException(Sealed)` + 记日志（PRD 测试要点 7）。

### 6.3 Checksum 算法（定稿）

- 对象：卷内 **`OrderHeader` 全表 + `OrderDetail` 全表**（不含 `ArchiveMeta` 自身、不含 `OperationLog`；PRD §13.6.4 ⑤ 原句）。
- 规范化：
  - 排序：`OrderHeader` 按 `OrderId` 的 `"D"` 小写文本序（ordinal）；`OrderDetail` 按 `DetailId` 同样。
  - 行前缀：`H|` / `D|`；字段按**列序**以 `|` 连接；列序 = 主库 DDL 列序（= 实体属性声明序）：`OrderHeader` 25 列（`OrderId, StoreId, PosOrderNo, OrderType, GuestCount, TableUids, PosSource, IsSharedTable, IsHeld, OrderCreateTime, ReceivedAt, CompletedAt, BusinessDate, MealPeriod, Remark, NoticeName, NoticeAt, OrderStatus, Version, HqUploadedAt, CreatedAt, CreatedBy, UpdatedAt, UpdatedBy, IsDeleted`）；`OrderDetail` = `src/Kds.Infrastructure/Persistence/Entities/OrderDetail.cs` 属性声明序（90 列；实现写 `ArchiveChecksum.OrderDetailColumns` 常量数组，测试断言其长度 == 实体属性数）。
  - 值规范化：`null` → 空串；`bool` → `1`/`0`；`decimal` → `value.ToString("0.############################", InvariantCulture)`（去尾零）；`DateOnly` → `yyyy-MM-dd`；`DateTimeOffset` → `yyyy-MM-ddTHH:mm:sszzz`（秒级——写库统一秒级，若发现有毫秒值先截断）；`Guid` → `ToString("D")`（小写）；字符串 → 转义 `\`→`\\`、`|`→`\|`、`\n`→`\n`、`\r`→`\r`（其他原样）。
  - 行分隔 `\n`，末尾也带 `\n`（保证单行可辨识）；整体 UTF-8（无 BOM）流式喂 `SHA256`；输出 **64 字符小写 hex**（无 `sha256:` 前缀）。
- 读取侧同一函数：`ArchiveChecksum.Compute(IAsyncEnumerable<...>)` 由 `Sqlite` / `SqlServer` 两实现共用（都把行投影成 `ArchiveHeaderCanonical` / `ArchiveDetailCanonical` 字符串元组再喂同一服务）；**不直接哈希文件字节**（VACUUM/页布局会变）。
- 校验：封卷前 `ArchiveMeta.Checksum` 与本次计算相同（重跑幂等）；巡检/重校验 `VerifyAsync` 重算对比，不等 → `Corrupted` + `ARCHIVE_CHECKSUM_FAILED`。
- 测试向量（实现卡必须落 1 条固定样例）：2 头 3 明细的固定卷 → 断言 hex 长度 64、两次计算相等、改 1 字段值 → 哈希变；空卷（0 行）→ SHA-256 of 空串 `e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855`。

### 6.4 `SchemaVersion` 兼容口径

| 项 | 规则 |
|---|---|
| 常量 | `ArchiveSchemaVersion.Current = 1`（`Kds.Core/Domain/ArchiveSchemaVersion.cs`）；与主库 EF schema 里程碑对应（本阶段无新列 → 仍 1；将来加列时随迁移递增） |
| 写 | 建卷时 `ArchiveMeta.SchemaVersion = Current`；卷内表结构 = 当时的完整列集 |
| 读 | `ArchiveOpenCheck`：`meta.SchemaVersion > Current` → 抛 `SchemaTooNew` → 归档端点返回 `409 ARCHIVE_SCHEMA_UNSUPPORTED`、报表段 `Notice="ArchiveVolumeCorrupted"`（无法兼容读，按损坏显式提示，不静默空）；`<= Current` → 按**固定投影列集**读（§7.1 投影）；卷内表缺某列（旧版本造成的差集）→ 该列读为 `null`（不报错），并记 `LogDebug` |
| 封卷后升级 | 旧卷不重写、不迁移；新卷用新版本；查询按卷各自版本投影（投影 SQL 由 `ArchiveColumnProjection.For(schemaVersion)` 提供，V1 只有 1 一套投影） |
| 测试 | 手工把卷 `ArchiveMeta.SchemaVersion` 改成 `99` → 查询报 `ARCHIVE_SCHEMA_UNSUPPORTED`；改成 `0`/缺失 → `ArchiveMeta` 缺失按 `Corrupted` |

### 6.5 补录卷（`-patch1.db`）V1 结论

**V1 不做补录卷。** 理由：① `UX_ArchiveVolume_Month (StoreId, VolumeMonth)` 唯一 + `VolumeMonth nvarchar(7)` 已定，要登记第二卷必须改 DDL（拆唯一/加序号列/改长度）；② 补录行占体量极小（迟到行），留在主库 + 归档段 `UNION` 主库残留已满足「数据可查、不丢」；③ 封卷后「不可写」是硬约束（PRD §13.6.4 ②），补录卷只能走新文件，查询需合并 N 个文件（PRD 原话「复杂到没人维护」）。→ 留 Q7 决定 V1.1 是否做。

### 6.6 封卷后巡检

- 维护宿主每日（每营业日第一相）抽 1 卷（最近 `Sealed` 且 `SealedAt` 最早未被本次周期验过的，循环轮转；内存记录游标，重启从最旧开始）跑 `VerifyAsync`：`integrity_check` + 重算 Checksum 对比 `ArchiveVolume.Checksum` 与 `ArchiveMeta.Checksum`；失败 → `Sealed → Corrupted` + selfcheck `ArchiveChecksumFailed:{m}` + 维护记录。
- 手动重校验：`POST /api/Admin/Archive/Verify` 不在 PRD 08 登记 → 本阶段不新增端点（管理端「重校验」动作 V1 由巡检 + 诊断包体现；Q8 备注）。

---

## 7. 归档只读查询路由

### 7.1 `ReportDetailSource` 归档段接入（`AdminReportService` 改造）

**现状**（§1）：`AdminReportService` 注入 `IEnumerable<IReportDetailDataSource> detailDataSources`；`DetailsPlan` 只装 `mainSegment`；`archiveAvailable=true` 时 `BuildCoverage` 直接返「覆盖完整」但**不查归档段**。接入后必须真路由 + 真合并。

**DI（`KdsApiHost`）**：
```csharp
builder.Services.AddScoped<MainReportDetailSource>();
builder.Services.AddScoped<ArchiveReportDetailSource>();
builder.Services.AddScoped<IReportDetailDataSource>(sp => sp.GetRequiredService<MainReportDetailSource>());
builder.Services.AddScoped<IReportDetailDataSource>(sp => sp.GetRequiredService<ArchiveReportDetailSource>());
```
（`ArchiveReportDetailSource.Kind = "Archive"`；`IsAvailable => config.ArchiveEnabled`（每次调用读 StoreConfig，不缓存）；`ArchiveEnabled=false` 时 `IsAvailable=false` → 走既有 `ArchiveUnavailable` 分支，B41/B42 不变。）

**`DetailsPlan` 改造（最小）**：加 `IReadOnlyList<ReportDetailSegment> Segments`、`ReportDetailSegment? ArchiveSegment`（或 `IReadOnlyList<ReportDetailSegment> ArchiveSegments`）；`mainSegment` 语义保留。

**执行路由（`GetDetailsAsync` / `ExportDetailsCsvAsync`）**：

| 步骤 | 规则 |
|---|---|
| ① 分段 | `segments = ReportDetailPlanner.Plan(from, to, retentionStart)`（不改规划器）；归档段数 `K = segments.Count(s => s.Kind == Archive)` |
| ② 跨卷上限 | `archiveAvailable && K > 3` → `400 VALIDATION_FAILED Reason=ArchiveVolumesExceeded`（不夹取、不静默；纯主库请求不受影响）；`!archiveAvailable && K>3` → 仍按既有夹取 `ArchiveUnavailable`（不推翻既有 B40/B41） |
| ③ 卷状态判定 | 对每个归档段 `s`（`VolumeMonth=s.VolumeMonth`）读 `ArchiveVolume`（**一次查询取全请求涉及的月份行**，禁 N+1）：行不存在或 `Status=Deleted` → 段状态 `Missing`；`Status=Corrupted` → `Corrupted`；`Status ∈ {Writing, Sealed, Uploaded}` → `Ok`（再按需在打开会话时校验文件存在，文件丢失 → `Missing`，打不开/`SchemaTooNew` → `Corrupted`） |
| ④ 覆盖与 Notice | 任一段 `Missing` → `Coverage{Partial=true, ArchiveFrom/To=可查段范围, UncoveredFrom/To=缺失段, Notice="ArchiveVolumeMissing"}`；`Corrupted` → 同结构 `Notice="ArchiveVolumeCorrupted"`；全部 `Ok` → `Partial=false, Notice=null, ArchiveFrom=第一段.From, ArchiveTo=最后一段.To`；**Notice 优先级**：`ArchiveVolumeCorrupted > ArchiveVolumeMissing > ArchiveUnavailable`（同请求同时存在取更重，单值） |
| ⑤ Count/Sum | 主库段：`MainReportDetailSource.CountAsync/SumAsync`（既有）；每个归档段：`ArchiveReportDetailSource.CountAsync/SumAsync`（卷 + 主库残留 UNION，见下）；合计 = 各段相加（`Amount` 任一段 `AmountCount=0` → 该段 null；合计 `AmountCount=0` → null；既有 §7.4 口径）；**有 `Missing/Corrupted` 段时：只对可查段计算并返回，Notice 显式告知** |
| ⑥ Page | 各段 `PageAsync` 取 **`skip..skip+size` 窗口**（即每段 `LIMIT size OFFSET skip` 后的行，再按统一排序键归并）。等价的精确做法：每段取前 `skip+size` 行（`LIMIT @Take`，`Take = skip + size`，**不偏移**）→ 内存合并排序 → 取 `[skip, skip+size)`。因跨段排序键与段内排序键一致（下方「排序键」），结果与整体排序分页完全等价；内存 ≤ 3 × (skip+size) 行（`pageSize ≤ 200`，`skip` 通常 < 5000 → ≤ ~1.5 万行，可接受；`skip > 10000` → 400 `VALIDATION_FAILED Reason=PageTooDeep`（新增 Reason，仅当含归档段时）） |
| ⑦ Stream（CSV） | 主库段 `StreamAsync` 与各归档段 `StreamAsync` 逐段顺序产出（归档段在前、主库段在后，与 `Plan` 升序一致）；排序键按段内同序即可（CSV 不分页，按段顺序即可读；`Seq` 全局 1..N 连续）；上限：归档段 > 3 卷已拦 |
| ⑧ `Source` | 卷行 `ReportDetailRowDto.Source="Archive"`；主库残留行与主库段 `"Main"`（`ToDetailRowDto` 已带 `source` 参数） |
| ⑨ 排序键（跨段统一） | 与 `MainReportDetailSource.OrderByClause` 完全相同：`Cancel: BusinessDate DESC, CancelAt DESC, DetailId ASC`；`Remind: … RemindAt DESC …`；`Timeout: … TimeoutSeconds DESC …`；`Void: … VoidAt DESC …`；`All: BusinessDate DESC, PosOrderNo ASC, LineNo ASC, DetailId ASC`。归档卷内 SQL 用同一 `ORDER BY`（`BusinessDate` 文本/TEXT 与主库同格式；**不按无索引列排序**）；内存合并用同一比较器 |
| ⑩ 无归档段 | 纯主库请求路径**完全不变**（性能/行为零变化） |

**`ArchiveReportDetailSource` 查询形状**（每段）：
- 卷内 SQL = 主库 `MainReportDetailSource` 的 `SelectColumns/FromClause/BuildFilter/OrderByClause` **同一条 SQL**，仅把表名换成卷连接里的 `OrderDetail d INNER JOIN OrderHeader o`（卷内无 `StoreId` 过滤——卷本身单店；`d.IsDeleted = 0` 照旧）；参数 `FromDate/ToDate` 按 `yyyy-MM-dd` 文本（Dapper 不直接绑 `DateOnly`，与既有同口径）；SQLite 下 decimal 比较 `CAST(... AS REAL)` 照抄。
- 卷读连接：`IArchiveStore.OpenReadSessionAsync(months)`；每段一个会话/一个连接（≤3），`await using` 作用域内完成 Count/Sum/Page 后立即 `DisposeAsync`；**不缓存连接**、**不跨请求持有**。
- **主库残留 UNION（D11）**：同一段的明细 = 卷内行 + 主库中 `BusinessDate BETWEEN 段From AND 段To` 的行（主库段只到 `retentionStart`，但迟到行 `BusinessDate < retentionStart` 仍留主库 → 这段主库可用同一 `MainReportDetailSource` 查询，把 `q.From/To` 设为该段日期即可）。合并：`Count/Sum = 卷 + 主库残留`；`Page` 对「卷 + 主库残留」两路取 `Take=skip+size` 后归并（≤ 2×(skip+size) 行）；`Source` 分别 `Archive`/`Main`。**仅当该段卷状态为 `Ok` 时才做残留 UNION**（卷缺失/损坏 → 整段报 `Missing/Corrupted`，不拿残留充数——残留只是迟到行，不代表整月数据）。
- 卷内 `OperationLog` 不参与报表明细查询（卷 `OperationLog` 仅存档/审计用，V2 上传）。

**`Coverage` 字段映射表**：

| 情形 | mainFrom/To | archiveFrom/To | Partial | UncoveredFrom/To | Notice |
|---|---|---|---|---|---|
| 纯主库 | from/to | null | false | null | null |
| 无归档源（未启用/无实现） | main 段（可空） | null | true | 归档段起止 | `ArchiveUnavailable` |
| 归档段全 Ok | main 段（可空） | 第一..最后归档段 | false | null | null |
| 某段卷缺失/Deleted | main 段（可空） | 可查归档段（有→起止；全缺→null） | true | 缺失段起止（多段连续取 min..max） | `ArchiveVolumeMissing` |
| 某段卷损坏/文件丢/打不开/SchemaTooNew | 同上 | 同上 | true | 同上 | `ArchiveVolumeCorrupted` |
| 归档段 > 3 卷（ArchiveEnabled 且源可用） | — | — | — | — | **400 `VALIDATION_FAILED` `Reason=ArchiveVolumesExceeded`** |

> 既有 `AdminReportService` 里 `BuildCoverage` 的 `archiveAvailable=true` 分支要改成按上表（不是直接返回完整覆盖）；既有 B41/B42（无归档源）行为保持不变（回归必须通过）。

### 7.2 `GET /api/Admin/Archive/List`

| 项 | 契约 |
|---|---|
| 权限 | `.RequireAdminPermission(AdminPermission.ViewReports)`；GET 无需 CSRF |
| 查询参数 | `year?`（`yyyy`，过滤 `VolumeMonth` 前缀）、`status?`（`Writing|Sealed|Uploaded|Corrupted|Deleted`，非法 → `400 VALIDATION_FAILED Reason=InvalidStatus`）、`page?`（默认 1，≥1，否则 `400 InvalidPage`）、`pageSize?`（1..200 默认 50；>200 夹 200；<1 → `400 InvalidPageSize`） |
| 排序 | `VolumeMonth DESC`（同月唯一）；`Total` = 过滤后总行数 |
| 响应 | 见下 JSON（PascalCase；时间秒级 ISO-8601 带偏移；`SizeBytes` 为字节；`FilePath` 为相对路径/库名） |
| 错误 | `401 AUTH_REQUIRED` / `403 FORBIDDEN`（中间件）；参数错误 `400 VALIDATION_FAILED` + `Reason ∈ {InvalidYear, InvalidStatus, InvalidPage, InvalidPageSize}` |

```json
{
  "ErrorCode": "OK",
  "ArchiveEnabled": true,
  "Total": 2,
  "Page": 1,
  "PageSize": 50,
  "Items": [
    {
      "VolumeMonth": "2026-09",
      "BusinessDateFrom": "2026-09-01",
      "BusinessDateTo": "2026-09-30",
      "FileName": "orders-2026-09.db",
      "FilePath": "archive/2026/2026-09/orders-2026-09.db",
      "Engine": "Sqlite",
      "RowCount": 45231,
      "SizeBytes": 28311552,
      "Checksum": "3f2a…64位hex",
      "Status": "Sealed",
      "LastMovedBusinessDate": "2026-09-30",
      "SealedAt": "2026-10-30T07:00:12+08:00",
      "HqUploadedAt": null,
      "HqRecordCount": null,
      "DeletedAt": null,
      "FileExists": true,
      "Queryable": true,
      "CreatedAt": "2026-07-01T07:00:03+08:00",
      "UpdatedAt": "2026-10-30T07:00:12+08:00"
    }
  ]
}
```
- `FileExists`：SQLite `File.Exists(卷绝对路径)`；SQL Server `DB_ID(@db) IS NOT NULL`（每行一次探测在 200 行内可接受；只在 List 返回，不是热路径）；`Queryable = Status ∈ {Writing, Sealed, Uploaded} && FileExists`。
- 不返回 `Uid`（内部主键，管理端按 `VolumeMonth` 定位）。

### 7.3 `GET /api/Admin/Archive/Query`

| 项 | 契约 |
|---|---|
| 权限 | `.RequireAdminPermission(AdminPermission.ViewReports)` |
| 查询参数 | `posOrderNo`（**必填**，trim ≤ 64；空/缺 → `400 VALIDATION_FAILED Reason=PosOrderNoRequired`；>64 → `Reason=PosOrderNoTooLong`）；`month?`（`yyyy-MM`，非法 → `Reason=InvalidMonth`）；`from?`/`to?`（`yyyy-MM-dd`，营业日，`from<=to`；非法 → `InvalidFrom`/`InvalidTo`/`InvalidDateRange`）；`lineNo?`（int，可选过滤行）；`page?`（默认 1）；`pageSize?`（1..200 默认 50） |
| 定位顺序 | ① **先查主库**（`OrderHeader.PosOrderNo = @no` 且 `OrderStatus <> Archived`，含任何业务日；命中即返回 `Source="Main"`，不查卷）② 未命中且 `ArchiveEnabled=false` → `404 ORDER_NOT_FOUND Reason=ArchiveDisabled` ③ 未命中且有归档：候选卷月 = `month`；否则 `from..to` 覆盖的月份；否则 **最近 3 个 `Status ∈ {Writing,Sealed,Uploaded}` 的 `VolumeMonth`（DESC）**；候选 > 3 → `400 VALIDATION_FAILED Reason=ArchiveVolumesExceeded` ④ 依次只读打开候选卷查 `OrderHeader WHERE PosOrderNo=@no`（命中 `IX_Archive_Order_No`），再取该单 `OrderDetail`（命中 `IX_Archive_Detail_Order`）；每次挂载 ≤3 卷、用完即关 |
| 响应 | 见下（`SearchedVolumes` 显式回显查了哪些卷；**卷缺失/损坏 → 409 而非 200 空**） |
| 错误码 | `409 ARCHIVE_VOLUME_MISSING`（候选卷行不存在/文件丢；`Reason=Volume:{month}`）；`409 ARCHIVE_VOLUME_CORRUPTED`（`Status=Corrupted`/打不开/校验失败；`Reason=Volume:{month}`）；`409 ARCHIVE_SCHEMA_UNSUPPORTED`（`SchemaVersion > Current`）；`404 ORDER_NOT_FOUND`（主库+候选卷均无；`Reason=PosOrderNo:{no}`；`NotFoundScope="Main+Archive[2026-07,2026-08,2026-09]"` 放 `Reason` 尾部或 `SearchedVolumes` 仍回显于响应体？→ **404 时也返 JSON 信封 `{ErrorCode, ErrorMessage, Reason, HttpStatus}`，不返 `SearchedVolumes`**，改为在 `Reason` 写 `PosOrderNo:{no};Volumes:{list}`） |
| 权限/CSRF | GET；`401/403` 中间件 |

```json
// 200 命中（归档）
{
  "ErrorCode": "OK",
  "Source": "Archive",
  "VolumeMonth": "2026-07",
  "SearchedVolumes": ["2026-09", "2026-08", "2026-07"],
  "BusinessDate": "2026-07-18",
  "Orders": [
    {
      "OrderId": "guid", "PosOrderNo": "P20260718-0031", "OrderType": "DineIn",
      "GuestCount": 4, "TableUids": "[guid]", "OrderCreateTime": "2026-07-18T18:12:03+08:00",
      "CompletedAt": "2026-07-18T18:44:10+08:00", "BusinessDate": "2026-07-18",
      "MealPeriod": "Dinner", "OrderStatus": "Completed", "Version": 9,
      "Remark": null, "NoticeName": null, "NoticeAt": null,
      "TotalLines": 5, "TotalQty": 6.000,
      "Lines": [
        {
          "DetailId": "guid", "LineNo": 1, "DishItemId": "guid|null", "DishName": "宫保鸡丁",
          "Spec": null, "Taste": null, "Method": null, "Qty": 2.000, "CompletedQty": 2.000,
          "CancelledQty": 0.000, "VoidQty": 0.000, "Unit": "份", "QtyStepSnapshot": 1.000,
          "WorkflowStage": "Done", "StageStatus": "Completed", "IsGift": false, "GiftQty": 0.000,
          "IsRush": false, "IsRemind": false, "IsRemindCount": 0, "IsTimeout": false,
          "ProducedAt": "2026-07-18T18:30:11+08:00", "ProducedSeconds": 1089,
          "CancelAt": null, "CancelReason": null, "VoidAt": null, "VoidReasonCode": null,
          "BusinessDate": "2026-07-18", "MealPeriod": "Dinner"
        }
      ]
    }
  ]
}
```
> 字段来源：`OrderHeader` 取 `OrderCreateTime/CompletedAt/BusinessDate/MealPeriod/OrderStatus/Version/Remark/NoticeName/NoticeAt/GuestCount/TableUids`；`OrderDetail` 取列名的全部（`IsDeleted=1` 的行也返回，带 `IsDeleted` 字段——归档保真）；`Line` 里再补 `IsDeleted`。`page/pageSize` 作用于 `Lines`（跨订单汇总分页；`Total` = 命中订单的全部明细数；单笔订单通常 5~20 行远小于 50）。

### 7.4 `POST /api/Admin/Archive/Export`

| 项 | 契约 |
|---|---|
| 权限 | `.RequireAdminPermission(AdminPermission.ViewReports)`；**POST → 需 `X-Kds-Request: 1`（中间件强制）** |
| 请求体 | `{ "From": "2026-09-01", "To": "2026-09-30", "Format": "csv" | "ndjson", "Type": "Details" | "Orders" }`（`Type` 缺省 `Details`；`Format` 必填，非法 → `400 VALIDATION_FAILED Reason=InvalidFormat`；日期非法/逆序 → `InvalidFrom/InvalidTo/InvalidDateRange`；`From > 今日` → `InvalidFrom`；`ArchiveEnabled=false` → `400 VALIDATION_FAILED Reason=ArchiveDisabled`） |
| 约束 | 区间自然月数 ≤ 3（>3 → `400 VALIDATION_FAILED Reason=ArchiveVolumesExceeded`）；只导出**归档卷**（区间内全部为归档段：`To < today − OrderRetentionDays`；若 `To` 落在主库保留期 → `400 VALIDATION_FAILED Reason=RangeNotArchived`（财务核对走报表 `Details?export=csv`））；区间内任一月份卷缺失 → `409 ARCHIVE_VOLUME_MISSING`；损坏 → `409 ARCHIVE_VOLUME_CORRUPTED`；同步流式，不落文件、不建后台任务 |
| 响应（成功） | `200 OK`，`Content-Type: text/csv; charset=utf-8`（带 UTF-8 BOM，同报表 CSV）或 `application/x-ndjson; charset=utf-8`；`Content-Disposition: attachment; filename="archive-{From}_{To}.{csv|ndjson}"`；头 `X-Kds-RowCount`（总明细行，先 Count 一次后写头）、`Cache-Control: no-store`；**不套 `{ErrorCode}` 信封**（文件流；失败在开流前判完，失败走 JSON 错误信封） |
| CSV 列（`Type=Details`） | `OrderId,PosOrderNo,LineNo,DetailId,DishName,Spec,Taste,Method,Qty,CompletedQty,CancelledQty,VoidQty,Unit,WorkflowStage,StageStatus,BusinessDate,MealPeriod,OrderCreateTime,ProducedAt,CancelAt,VoidAt,TableNo`（`TableNo` 取自明细快照；时间 ISO 秒级；数值原样） |
| CSV 列（`Type=Orders`） | `OrderId,PosOrderNo,OrderType,GuestCount,OrderCreateTime,CompletedAt,BusinessDate,MealPeriod,OrderStatus,Remark,LineCount,TotalQty` |
| NDJSON 行 | `{ "OrderHeader": {…25列…}, "Lines": [ {…明细列…} ] }`（每订单一行 JSON，UTF-8 无 BOM，`\n` 结尾） |
| 排序 | `Details`：`BusinessDate ASC, PosOrderNo ASC, LineNo ASC, DetailId ASC`（段内 SQL）；`Orders`：`BusinessDate ASC, PosOrderNo ASC` |

### 7.5 只读挂载安全要求（定稿）

1. 只读连接串：SQLite `Mode=ReadOnly`（`SqliteConnectionStringBuilder`），SQL Server `ApplicationIntent=ReadOnly`；**任何查询路径不得以读写模式打开卷**（写入只发生在 MOVE/封卷，由 `ArchiveMoveService`/`SealService` 持写连接）。
2. 严禁把用户输入拼进卷 SQL；所有过滤参数化；`posOrderNo` 走 `=`（不走 `LIKE`）；报表明细 `Keyword` 用 `LIKE … ESCAPE '\'`（与主库同）。
3. 每会话最多 3 卷、每卷 1 连接；`await using` 作用域内完成查询并 `DisposeAsync`；**不在主库 `KdsDbContext` 连接上 `ATTACH`**（D13）；连接 `Pooling=False`（SQLite 卷）。
4. 必带索引条件：报表明细卷内查询必带 `d.BusinessDate BETWEEN @From AND @To`（`IX_Archive_Detail_Time`）；Archive/Query 必带 `PosOrderNo =`（`IX_Archive_Order_No`）；**无日期区间/无单号的卷查询一律拒绝**（`400 VALIDATION_FAILED Reason=QueryConditionRequired`）——禁止全卷扫描（PRD §13.6.4 ⑦）。
5. 写权限隔离：只读连接上执行任何 DDL/DML → SQLite 自然报 `attempt to write a readonly database`（`SqliteException` 8）；不要在代码里 try/catch 重试写。

---

## 8. 营业日切换任务

### 8.1 权威时点与判定

- 新建纯函数 `Kds.Core.BusinessDay`（`src/Kds.Core/BusinessDay.cs`）：`DateOnly BusinessDateOf(DateTimeOffset at, int startHour)`（实现同既有私有方法：`local.Hour < startHour ? date.AddDays(-1) : date`，左闭右开）、`DateTimeOffset StartOf(DateOnly businessDate, int startHour, TimeSpan offset)`、`DateOnly AddDays` 等；新代码只用它，既有 4 处私有副本**不强改**（避免动已合并文件；后续可收敛）。
- **切换判定**（每拍）：`today = BusinessDayOf(now)`；`lastSwitch = max(OperationLog WHERE Action='BusinessDaySwitch' AND Result='Success')`（走新索引 `IX_OperationLog_Biz_Action`，倒序取 1 条）；`effectiveToday = max(today, lastSwitch ?? today)`（C20 单调）。`lastSwitch == today` → 本营业日已切换，不重复做。`lastSwitch == null`（首次运行/全新库）→ 写 `init` 标记（`AfterState="init:{today}"`），仍做扫描标记（幂等），不触发 `CrossDayPrompt` 的「上一营业日」提示（无上一营业日概念）。`today < FirstBusinessDate` → 记 `LogWarning` 仍按 `today` 推进（`FirstBusinessDate` 仅报表新店判定，不参与推进；仅当 `FirstBusinessDate` 为未来日期时提示配置可疑）。
- **`BusinessDayStartHour` 变更**：历史 `BusinessDate` 不重算（PRD §2.13.2 规则 2）；新单按新边界；`effectiveToday = max(...)` 保证不回退、不重复切换；下一营业日边界按新值计算（`StartOf(today, newHour)`）。变更后的首个窗口按新 `startHour` 重算 `boundary`。
- **时区**：`now` 取 `TimeProvider.GetLocalNow()`（Master 本机时区，= 门店时区）；窗口计算一律用 `now.Offset`；存盘秒级 ISO 8601 带偏移。

### 8.2 统一维护任务阶段表（`MaintenanceHostedService` + `MaintenanceService`）

`boundary = StartOf(effectiveToday, startHour, now.Offset)`；`windowOpen = boundary + max(1, MaintenanceWindowStartMinute) min`；`archiveGate = boundary + 60 min`；`deadline = boundary + 24h − 60 min`。每拍（60s）依序执行，任一阶段异常只 `LogWarning` 不抛（沿用 `ReportAggregationHostedService` 口径）；跨拍幂等。

| 相 | 门禁 | 动作 | 幂等 / 判据 | 归属 |
|---|---|---|---|---|
| **P0 营业日切换** | `windowOpen <= now < deadline` 且 `lastSwitch < effectiveToday` | ① 写 `OperationLog(Action='BusinessDaySwitch', BusinessDate=effectiveToday, OperatorName='System', AfterState="prev:{lastSwitch??-};mode:{CrossDayHandleMode}")`（**先写标记再干活**：标记存在即表示本日已处理；若后续步骤崩，下一拍不再进 P0 —— 所以 P0 内的跨日标记必须**幂等可单独重放**：加一条 `Maintenance` 阶段重试 `if now>=windowOpen && 有未标记的跨日行`，见 ②）② 跨日扫描（§9.1）③ 三策略（§9.2） | 标记存在性走 `IX_OperationLog_Biz_Action`；扫描/关闭条件更新幂等 | 卡 6 + 卡 7 |
| **P1 日志文件保留** | 同上 | `KdsLogDirectories.Ensure` → `KdsLogMaintenance.RunOnce(KdsFileLoggerOptions.FromStoreConfig(...), now)` | `KdsLogMaintenance` 本身幂等（按文件名日期） | 卡 6 |
| **P2 归档 MOVE（Phase A）** | `now >= archiveGate && now < deadline && ArchiveEnabled && !HasActiveDetails(today)` | `ArchiveMoveService.MoveAllAsync(now)`（§5.1–§5.2；批循环到无候选 / 50 批 / 有在制 / 到截止） | 主键幂等 + 水位 | 卡 2 |
| **P3 封卷** | 同 P2（MOVE 跑完后） | `ArchiveSealService.SealPendingAsync(now)`（§6） | 幂等 | 卡 3 |
| **P4 头清理（Phase B）** | 同 P2 | `ArchiveHeaderSweepService.SweepAsync(now)`（§5.5） | 校验后删，幂等 | 卡 2 |
| **P5 归档巡检** | 同 P2，且每营业日 1 卷 | `VerifyAsync` 最旧 `Sealed` 卷 1 个 | 幂等（`Corrupted` 后跳过已损坏） | 卡 3 |
| **P6 数据库维护** | 同 P2 | SQLite：`PRAGMA wal_checkpoint(TRUNCATE)`、`PRAGMA optimize`；SQL Server：`DB_RECOVERY_MODE_CHANGED` / `DB_LOG_GROWING` 检查（只告警） | 幂等 | 卡 6（最小） |
| **P7 维护记录** | 每拍若执行了任一阶段 | 写 1 行 `OperationLog(Action='Maintenance', BusinessDate=effectiveToday, OperatorName='System', AfterState="Switch:{0|1};CrossDay:{marked}/{closed};Archive:{movedOrders}/{sealed};Log:{compressed}/{deleted};Db:{checkpoint};ElapsedMs:{ms}", Result="Success"|"Rejected")`；失败 `Remark=错误码` | 每拍 1 行（≤ 1440 行/日，日志表 180 天保留，可控；与既有 `ItemSoldOutExpire` 每拍 0/1 行同量级） | 卡 6 |
| （明确不做）报表 T+1 聚合 | — | 由既有 `ReportAggregationHostedService` 负责（+30min 门禁），本宿主不碰 | — | — |

**窗口跳过**：`now < windowOpen` → 只做无（返回 Empty）；`now >= deadline` → 本营业日跳过重阶段（返回 Empty；P0 若尚未做过且已过截止 → **仍补做 P0**（仅写标记 + 轻量扫描/关闭，不碰归档）：跨日标记不能因窗口溢出而丢；在 `deadline` 之后 P0 直接执行（不进 P2+））。

**`MaintenanceState`（singleton 内存）**：`LastRunAt / LastSwitchBusinessDate / LastArchiveError / LastRunSummary / RetryAfter` —— 仅给 selfcheck/日志用，**事实真源在 DB**（OperationLog 标记 + ArchiveVolume + OrderDetail）。

### 8.3 切换要做的事（清单）

1. 写 `BusinessDaySwitch` 标记（`OperationLog`）。
2. 跨日扫描标记（`IsCrossDay=1`、`CrossDayDays=今日−BusinessDate`；§9.1）。
3. `CrossDayPromptOnSwitch=1` 时：不做推送（不新增 Hub 方法），由 `GET /api/Admin/CrossDay/List` 的 `SwitchPrompt` 字段提供（`Show = PromptOnSwitch && lastSwitch==today && OpenCount>0`）；管理端轮询/首次加载时按 `SwitchPrompt.BusinessDate` 只弹一次（前端 `sessionStorage` 去重）。
4. 三策略（§9.2）。
5. 触发归档/日志维护（由 P2+ 同拍接着执行，本阶段不自己跑）。
6. **不做**报表聚合（既有宿主 +30min 负责）。

### 8.4 切换在 Master 内存 / 库上的落点

| 落点 | 内容 |
|---|---|
| 库 | `OperationLog(BusinessDaySwitch / Maintenance / CrossDayClose / CrossDayResume / CrossDayScan?)`；`OrderDetail.IsCrossDay/CrossDayDays/ClosedAt/ClosedReason/WorkflowStage`；`ArchiveVolume.*` |
| 内存 | `MaintenanceState`（singleton，运行摘要/最近错误/重试时刻）；**不缓存「当前营业日」**——每次现算 `BusinessDayOf(now)`（改配置立即生效，无双份状态） |
| 内存投影 | `MasterSnapshot` 的 `LineState` 读取 `OrderDetail.IsCrossDay/CrossDayDays`（§9.7 最小改动），跨日标记写库后 `SnapshotLoader.LoadAsync` + `snapshot.Load`（同 `SoldOutExpiryHostedService` 收尾）→ 屏端下一次 Poll/推送即见红标；**不需要**新增推送方法（走既有 `Revision` 变更 + `Poll`/`ActiveItems` 刷新） |
| 配置 | `StoreConfig.{BusinessDayStartHour, FirstBusinessDate, CrossDayHandleMode, CrossDayAutoCloseDays, CrossDayPromptOnSwitch, MaintenanceWindowStartMinute, OrderRetentionDays, OrderHeaderRetentionDays, ArchiveEnabled, LogRetentionDays, LogMaxTotalMb, LogCompressAfterDays, CrashLogRetentionDays}` —— 每次维护拍读一次 `StoreConfig`（AsNoTracking），**不缓存**（改配置下一拍生效） |

### 8.5 幂等（重启不重复跑）

- 标记存在即跳过 P0 的「写标记」与提示（`SwitchPrompt` 依据 `lastSwitch==effectiveToday` + 行数，重启不变）。
- 即使 P0 中途崩溃（标记已写、扫描未做）：另设轻量补偿——每拍检查 `EXISTS(OrderDetail WHERE IsDeleted=0 AND BusinessDate < effectiveToday AND WorkflowStage NOT IN 终态 AND (IsCrossDay=0 OR CrossDayDays <> DATEDIFF))`（走 `IX_OrderDetail_CrossDay` 的前缀 `IsCrossDay=0` 或按 `BusinessDate < today` 扫描；量小）→ 有则补扫描（不重写标记，`AfterState` 记 `P0-retry`）。三策略同理：AutoClose 条件 `IsCrossDay=1 AND CrossDayDays>=阈值 AND WorkflowStage NOT IN 终态` → 每拍可重放（只关仍未终态的）。
- 归档侧幂等见 §5.7 / §6。

---

## 9. 跨营业日未完成（§2.14）

### 9.1 判定与字段写入 / 清零

**扫描（P0 内，`CrossDayScanService.MarkAsync(now)`）**：
```
候选 = OrderDetail（IsDeleted=0）
       AND BusinessDate < effectiveToday
       AND WorkflowStage NOT IN ('Done', 'Cancelled', 'Void', 'Closed')
       AND (IsCrossDay = 0 OR CrossDayDays <> DATEDIFF(effectiveToday, BusinessDate))
```
- 实现（禁 N+1、双引擎一致）：`SELECT DetailId, BusinessDate FROM OrderDetail WHERE ...`（Dapper 或 EF `Select`，**一次取全部候选**，按 `BusinessDate` 分组）→ 内存算 `days = effectiveToday.DayNumber − BusinessDate.DayNumber`（≥1）→ 对每个 `BusinessDate` 组执行一次 EF `ExecuteUpdateAsync(s => s.SetProperty(IsCrossDay, true).SetProperty(CrossDayDays, days).SetProperty(UpdatedAt, writtenAt))` where `WorkflowStage ∉ 终态 AND BusinessDate == d AND (IsCrossDay==false || CrossDayDays != days)` —— 每不同营业日 1 条 SQL（≤ 天数），无方言日期算术。
- 清零（**写路径挂点**，不靠定时）：`WorkflowStage` 进入终态或恢复时清零 `IsCrossDay=false, CrossDayDays=0`：
  | 路径 | 位置 | 改动 |
  |---|---|---|
  | 划单完成（Bump / StageComplete / StageCompleteBatch / 整单 Done） | `LineCommandService` 终态推进同一 `SaveChanges` 事务内 | 进入 `Done`（或进入 `Void`）时清 2 列（若原 `IsCrossDay` 为 true） |
  | POS 退菜（`Item.Remove` / `Order.Cancel`） | `PosEventService` 写 `Cancelled` 同事务 | 同上 |
  | 报损整行（`ItemVoid` 管理端） | `AdminOutboxService.VoidAsync` 置 `Void` 处 | 同上 |
  | 恢复（Resume） | `CrossDayResumeService` | 清 2 列（§9.6） |
  | 跨日关闭（Close） | `CrossDayCloseAsync` | **不清**（`IsCrossDay=1` 保留，`CrossDayDays` 冻结为关闭时值；清单「已清理」页可显示挂了几天）|
- 说明：清零是「该菜被正常划单完成或退菜后」（PRD §2.14.1），**只要到终态就清零**；迟到划单（跨日菜在 `MarkOnly` 下被正常做完）→ 触发清零 → 该菜不再算跨日（`CrossDayOpenCount` 只数仍挂着的）。

### 9.2 三策略（`StoreConfig.CrossDayHandleMode`，值闭集 `MarkOnly | AutoClose | Prompt`）

| 模式 | 窗口内行为 | 说明 |
|---|---|---|
| `MarkOnly`（默认） | 只标记（§9.1）；不自动关 | 屏端红标「跨日 N 天」+ 置顶（前端）；卡片可正常划单（`MarkOnly` 下 Bump 照常走 `StageGuards`：非终态即可） |
| `AutoClose` | 标记后：`CrossDayAutoCloseDays > 0` 时，对 `IsCrossDay=1 AND CrossDayDays >= CrossDayAutoCloseDays AND WorkflowStage ∉ 终态` 的明细调用**同一** `CrossDayCloseCoreAsync(reason: "CrossDayAutoClose", actor: "System")`（复用 `CrossDayCloseAsync` 核心：置 `Closed` + `CancelledQty += remaining` + `OperationLog(Action='CrossDayClose', Stage=FromStage, Qty=remaining, Remark='CrossDayAutoClose')` + Outbox `Item.Cancelled`，`Source=CrossDayAutoClose`）；`CrossDayAutoCloseDays = 0` → 不自动关（等价 `MarkOnly`） | 默认值 1：挂 1 天即关；关闭时间 = 维护窗口开窗时刻 |
| `Prompt` | 只标记；不自动关；「待处理清单」= `CrossDay/List?mode=Open`（无需另存待办）；管理端逐条 `Close`（手工，`ClosedReason=CrossDayManual`）或 `Resume`/不做 | 不建新表；`SwitchPrompt` 照弹 |
| 切换模式 | 每拍读 StoreConfig 现取：`AutoClose → MarkOnly` 后已关的不复活；`MarkOnly → AutoClose` 下一拍把达到阈值的挂单关掉（用 `CrossDayDays` 现算）；未知值 → 按 `MarkOnly` 处理 + `LogWarning` + selfcheck `CrossDayModeInvalid` | — |

### 9.3 `Closed` 状态语义

| 项 | 规则 |
|---|---|
| 写入 | `WorkflowStage=Closed`、`StageStatus=Completed`、`NotifyState=Closed(70)`、`ClosedAt=now`（秒级）、`ClosedReason ∈ {CrossDayAutoClose, CrossDayManual}`、`CancelledQty += remaining`、`IsCrossDay=1`、`CrossDayDays=今日−BusinessDate`、`Version+1`、`StatusUpdatedAt/UpdatedAt=now`、`UpdatedBy=actor` |
| 可见性 | 不在任何作业屏（`SnapshotLoader` 只加载 `WorkflowStage ∈ {Prep,Cook,Expo}` → 天然排除）；管理端 `CrossDay/List?mode=Closed` 可查；`Completed` 查表 `TerminalMark=Closed`（既有 `CompletedQueryService` 已支持） |
| 统计 | 不计入待制作/超时/产量；计入 `CrossDayClosedCount`（按 `BusinessDate`）；`CrossDayOpenCount` 只数仍挂着的（§9.8） |
| 错误码区分 | 已 `Closed` 收到 `StageComplete`/`StageCompleteBatch`/`StageUndo`/`StageRedo`/`Item.Remove`/管理端 `voids`/`unable-to-cook`/`soldout` → **`409 DETAIL_CLOSED`**（需恢复）；已退菜 `Cancelled` → **`409 DETAIL_CANCELLED`**；已报损整行 `Void` → `409 DETAIL_VOIDED`（既有 `AdminOutboxService.ValidateLineState` 口径） |
| 物理删除 | **禁止**（恢复是唯一出口，PRD §2.14.3） |
| 归档 | `Closed` 属终态 → 满足 Phase A 选批条件，随明细 90 天迁卷 |

**已 `Closed` 后再收事件（逐条落点核对）**：
| 入口 | 既有行为 | 需要改？ |
|---|---|---|
| `POST /api/Terminal/{id}/Bump` / `Action=StageComplete`（含批量） | `StageGuards.RejectIfTerminal` → `Closed => Reject(DetailClosed, "Closed")`（`StageGuards.cs:95`）→ 映射 `409 DETAIL_CLOSED` | ✅ 已满足（加回归用例 B24） |
| 入站 `Item.Remove`（POS 退菜） | `PosEventService:1195/1389/4302` 对 `Closed` 返回 `DETAIL_CLOSED` | ✅ 已满足（B24b） |
| 入站 `Order.Cancel`（整单取消） | 需确认是否也走 `:4302` 分支；**实现卡核对**：整单取消遇到 `Closed` 行应跳过该行（或整体返回 `DETAIL_CLOSED`？PRD 说「已 Closed 的明细再收到 StageComplete / Item.Remove → 拒绝」；整单取消按「逐行：Closed 行跳过、其余退」并返回 `Warnings:["DETAIL_CLOSED:LineNo:n"]` 更贴合业务，不因一道已清菜拒整单）——写进卡 7 的核对清单 | ⚠️ 核对 + 可能小改 |
| 入站 `Item.Remove` 部分退（`CancelledQty` 增量） | 同上 | 同上 |
| 管理端 `CrossDay/Close` 对已 Closed | 现有 `IsTerminalStage` 过滤 → 不重复处理 | ✅ |
| `Undo`（撤划单）对 `Closed` | `UndoPolicy` 状态校验不通过（`UNDO_STATE_ADVANCED`）→ 不可撤 | ✅ |
| 管理端 `voids`（报损）对 `Closed` | `AdminOutboxService.ValidateLineState` 返回 `DETAIL_CLOSED`（`:1504`） | ✅ |

### 9.4 `GET /api/Admin/CrossDay/List?mode=Open|Closed`

| 项 | 契约 |
|---|---|
| 权限 | `.RequireAdminSession()`（读；与 `/api/Admin/Voids` 一致） |
| 参数 | `mode`（缺省 `Open`；`Open`/`Closed` 大小写不敏感；其他 → `400 VALIDATION_FAILED Reason=InvalidMode`）；`page?`（默认 1，<1 → `400 InvalidPage`）；`pageSize?`（1..200 默认 50，>200 夹 200，<1 → `400 InvalidPageSize`） |
| 查询 | `today = max(BusinessDayOf(now), lastSwitch)`；`Open`：`IsDeleted=0 AND BusinessDate < today AND WorkflowStage NOT IN ('Done','Cancelled','Void','Closed')`，排序 `BusinessDate ASC, CrossDayDays_real DESC, PosOrderNo ASC, LineNo ASC`（挂得最久优先；`CrossDayDays_real = today − BusinessDate` 实时算）；`Closed`：`IsDeleted=0 AND WorkflowStage='Closed'`，排序 `ClosedAt DESC, BusinessDate ASC, PosOrderNo ASC, LineNo ASC`；JOIN `OrderHeader` 取 `PosOrderNo`（一次 SQL，Dapper，走 `IX_OrderDetail_CrossDay` / `IX_OrderDetail_Biz*`，禁 N+1） |
| 计数 | `OpenCount/ClosedCount` 各自 `COUNT(*)`（不受 `mode` 影响，便于页签角标）；`SwitchPrompt` 见下 |
| 响应 | 见下 JSON（`ErrorCode` 恒 `OK`；时间秒级；`CrossDayDays`：Open 行=实时 `today − BusinessDate`；Closed 行=库内冻结值） |

```json
{
  "ErrorCode": "OK",
  "BusinessDate": "2026-10-22",
  "Mode": "Open",
  "Total": 2,
  "Page": 1,
  "PageSize": 50,
  "OpenCount": 2,
  "ClosedCount": 1,
  "SwitchPrompt": { "BusinessDate": "2026-10-22", "OpenCount": 2, "Show": true },
  "Items": [
    {
      "DetailId": "guid", "OrderId": "guid", "PosOrderNo": "P20261020-0012",
      "TableNo": "A05", "LineNo": 3, "DishName": "慢炖牛腩",
      "Qty": 2.000, "CompletedQty": 0.000, "CancelledQty": 0.000, "RemainingQty": 2.000,
      "WorkflowStage": "Cook", "StageStatus": "Waiting",
      "BusinessDate": "2026-10-20", "IsCrossDay": true, "CrossDayDays": 2,
      "ClosedAt": null, "ClosedReason": null, "ClosedBy": null,
      "Version": 4
    }
  ]
}
```
- `SwitchPrompt`：`Show = StoreConfig.CrossDayPromptOnSwitch && (lastSwitch == effectiveToday) && OpenCount > 0`；`BusinessDate = effectiveToday`；`OpenCount = OpenCount`；`PromptOnSwitch` 关闭时 `Show=false`。前端按 `BusinessDate` 去重（同一天只弹一次）；服务端无「已读」状态。
- `ClosedBy`：取最近一条 `OperationLog(Action='CrossDayClose', DetailId=@id)` 的 `OperatorName`（Closed 模式一次 SQL 子查询/批量 `IN`，非 N+1）；`Closed` 行 `StageStatus` 返回 `Completed`。
- 排序键里 `CrossDayDays` 用**实时值**（不 SELECT 库列），保证 `MarkOnly` 长时间不切换时列表天数仍准确。

### 9.5 `POST /api/Admin/CrossDay/Close`（复用既有 `CrossDayCloseAsync`，行为补齐）

- 路径/权限/请求/响应**不变**：`POST /api/Admin/crossday/close`（= `/CrossDay/Close`，大小写不敏感，C7）；`RequireAdminPermission(VoidSoldOutRecover)`；请求 `{ DetailIds?: [guid], ClosedBy?: string }`；响应 `{ ErrorCode, ClosedCount, ClosedDetailIds, OutboxUids }`（既有 `AdminCrossDayCloseResponse`）。
- 既有复用点（**保留不动**）：`PosReceipts.ItemCancelled`（`IsFullCancel=true`、`Reason=跨日未完成自动清理`、`Source=CrossDayAutoClose`）、`Ok`/`Fail`、写 `OperationLog(Action='CrossDayClose')`、`dirtyTracker.Mark(detail.BusinessDate, today)`、`ReloadProjectionAsync`。
- 缺口（**卡 7 必改，逐条**）：
  1. 隐式批量候选由 `WorkflowStage ∈ {Prep,Cook,Expo}` 改为 `NOT IN ('Done','Cancelled','Void','Closed')`（含 `Pending`，C9）；显式 `DetailIds` 校验不变（`IsTerminalStage` 检查 → `DetailNotActive`）。
  2. 写 `OperationLog.Stage = FromStage = 关闭前 detail.WorkflowStage`（`WorkflowStage?` 枚举）；`BusinessDate = detail.BusinessDate`（一致化现有 header/detail 混用）；`Qty = remaining`。
  3. 写 `detail.IsCrossDay = true`、`detail.CrossDayDays = today.DayNumber − detail.BusinessDate.DayNumber`（≥1）。
  4. `ClosedReason` 参数化：`CrossDayCloseRequest` 增可选 `Reason?`（仅内部/自动策略用；管理端 HTTP 忽略，恒 `CrossDayManual`）；`ClosedReason = reason ?? "CrossDayManual"`；`OperationLog.Remark = ClosedReason`；`AfterState = "CrossDayClose:{DetailId:N}:{qty}:{ClosedReason}"`。
  5. `PosReceipts.ItemCancelled` 的 `reason` 文本保持 `"跨日未完成自动清理"`；`Source` 参数：手工关闭也传 `CrossDayAutoClose`？→ PRD §2.14.3 回执 `Reason=跨日未完成自动清理, IsFullCancel=true` 不区分手工/自动 → **保持 `CrossDayAutoClose` 不变**（出站契约零改动）。
  6. `Closed` 行若此前 `IsCrossDay=false`（旧数据）：一并置 `true`、`CrossDayDays` 按 `today − BusinessDate`。
- 幂等：重复调用 `ClosedCount=0`（候选已无）。

### 9.6 `POST /api/Admin/CrossDay/Resume`

| 项 | 契约 |
|---|---|
| 权限 | `.RequireAdminPermission(AdminPermission.VoidSoldOutRecover)`；**POST → CSRF `X-Kds-Request: 1`** |
| 请求 | `{ "DetailIds": ["guid", …]（必填，非空；空/缺 → 400 VALIDATION_FAILED Reason=DetailIdsRequired；去重后 > 500 → Reason=DetailIdsTooMany）, "ResumedBy": "张店长"（可选 ≤64，空 → 会话账号名 → 兜底 "Admin"） }` |
| 逐条处理 | ① 取明细（`IsDeleted=0`）；不存在 → `404 DETAIL_NOT_FOUND Reason=DetailId:{id}`（整单原子校验：任一失败全不处理）② `WorkflowStage != Closed` → `400 VALIDATION_FAILED Reason=DetailNotClosed:{detailId}`（与既有 `CrossDayClose` 的 `DetailNotActive` 风格一致）③ 取最近一条 `OperationLog(Action='CrossDayClose' AND DetailId=@id AND Result='Success' ORDER BY CreatedAt DESC)`（走既有 `IX_OperationLog_Order`/`IX_OperationLog_Terminal` 不匹配 → 按 `DetailId` 过滤量小；实现用一次 `IN (ids)` 查询全量取每明细最新一条，禁 N+1）→ `restoreStage = log.FromStage ?? log.Stage`；`closedQty = log.Qty ?? RemainingQty` ④ 还原：`WorkflowStage = restoreStage`（必须 ∈ {Prep,Cook,Expo}；若 `FromStage` 为空（旧数据）→ 取 `StagePathSnapshot` 首阶段（`StagePathParser` 既有）→ `Prep/Cook/Expo` 之一；仍不行 → `400 VALIDATION_FAILED Reason=CannotResolveStage:{detailId}`）、`StageStatus=Waiting`、`IsCrossDay=false`、`CrossDayDays=0`、`ClosedAt=null`、`ClosedReason=null`、`CancelledQty = max(0, CancelledQty − closedQty)`、`NotifyState = (LastFireAt != null ? Fired(20) : Placed(10))`、`StageBeginTime=null`、`StageCompleteTime=null`、`StageElapsedSeconds=null`、`StatusUpdatedAt=now`、`Version+1`、`UpdatedAt=now`、`UpdatedBy=actor` ⑤ 写 `OperationLog(Action='CrossDayResume', OperatorName=actor, OrderId, DetailId, Stage=FromStage=Closed, ToStage=restoreStage, Qty=closedQty, VersionAt=detail.Version, Result='Success', Remark=null, BusinessDate=detail.BusinessDate, AfterState="CrossDayResume:{DetailId:N}:{closedQty}:Closed->{restoreStage}")` ⑥ **不入 Outbox**（D16；POS 已收 `Item.Cancelled`） |
| 响应 | `{ "ErrorCode":"OK", "ResumedCount": n, "ResumedDetailIds": ["guid",…], "Items":[ { "DetailId", "OrderId", "PosOrderNo", "LineNo", "DishName", "Qty", "CompletedQty", "CancelledQty", "RemainingQty", "WorkflowStage", "StageStatus", "BusinessDate", "IsCrossDay", "CrossDayDays", "Version" } ] }`（`RemainingQty = Qty − CancelledQty − CompletedQty` 还原后） |
| 错误 | `400 VALIDATION_FAILED`（`DetailIdsRequired` / `DetailIdsTooMany` / `DetailNotClosed:{id}` / `CannotResolveStage:{id}` / `ResumedByTooLong`）；`404 DETAIL_NOT_FOUND`；`409` 并发写冲突（EF `DbUpdateException` → `INTERNAL_ERROR` `WriteConflict`，既有 `TrySaveAsync` 口径） |
| 幂等 | 二次调用同一 id：`DetailNotClosed` → 400（不重复回扣）；并发两请求：`Version` 乐观锁/单进程串行（`SaveChanges` 事务内校验 `WorkflowStage == Closed`） |
| 事务/收尾 | 单 `SaveChangesAsync`（全部明细 + OperationLog 同事务）；提交后 `dirtyTracker.Mark(businessDate, today)`（各受影响营业日）+ `ReloadProjectionAsync(now)`（屏端下一拍恢复显示） |

### 9.7 屏端 / 管理端展示所需最小加字段清单（C10）

| 文件 | 改动 |
|---|---|
| `src/Kds.Core/Domain/LineSnapshot.cs` | 记录体末尾加 `bool IsCrossDay = false, int CrossDayDays = 0`（带默认值，既有 `new LineSnapshot(...)` 构造与测试零改动） |
| `src/Kds.Api/Snapshot/SnapshotLoader.cs` | 从 `OrderDetail` 映射两列（`SnapshotLoader` 已读整实体 `detail` → 加两参） |
| `src/Kds.Api/Contracts/TerminalContracts.cs` `DetailRowDto` | 末尾加 `bool IsCrossDay = false, int CrossDayDays = 0`（默认值；JSON 始终序列化） |
| `src/Kds.Api/Services/DisplayQueryService.cs` `ToDto` | 传 `snapshotLine.IsCrossDay`, `snapshotLine.CrossDayDays` |
| `docs/ProtoType/app.html`（前端卡） | 红标 `跨日 N 天`（`IsCrossDay && CrossDayDays>0`）、卡片/行置顶排序（`IsCrossDay` 优先）、顶部提示条（存在跨日行时 `跨日未完成 N 道`）；`Completed` 查表 `TerminalMark=Closed` 已支持 |

> 不需要新增接口（`DetailRowDto` 随 `ActiveItems`/`Poll` 下发）；`CrossDayDays` 只对 `IsCrossDay=true` 有意义，其他行为 0；**置顶只是排序**（不改变 `MergeKey`/卡片分组键 D10 规则）。

### 9.8 报表 `CrossDayOpenCount` / `CrossDayClosedCount`（C11 结论：**本期产出**）

| 项 | 口径 |
|---|---|
| `CrossDayOpenCount` | 对 `StatDate = D`：`COUNT(r ∈ R : r.IsCrossDay = 1 AND r.WorkflowStage ∉ {Done, Cancelled, Void, Closed})`（D 日**日终仍挂着**的跨日菜条数；实时重算时 = 此刻仍挂着的；T+1 收口后冻结） |
| `CrossDayClosedCount` | `COUNT(r ∈ R : r.WorkflowStage = Closed)`（D 日被清理的，含 `CrossDayAutoClose` 与 `CrossDayManual`；PRD §2.14.3） |
| 落点 | `ReportDetailFact`（`ReportStatBuilder.cs:576`）尾部加 `bool IsCrossDay = false, string? ClosedReason = null`；`ReportAggregator` 的明细读 SQL 加 `d.IsCrossDay, d.ClosedReason` 两列并映射（1 条既有查询，不加查询数，禁 N+1）；`ReportStatBuilder.Build` 的 `Bucket` 累加两计数并写入 `DailyStoreStat`（列已存在）；`ReportAggregator` 既有 `Copy` 已搬 `CrossDayOpenCount/ClosedDayClosedCount` 两列（`:350-351`），无需改 |
| 版本 | `ReportCalcVersion.Current 1 → 2`（`ReportStatBuilder.CalcVersion` 同步 `2`）→ T5 回填重算历史 L3 行（保留 `Uid`/`HqUploadedAt`）；`ReportKpisDto` **不加字段**（PRD 未要求进 KPI 卡；日报名单末尾「日终未完成 N 道 / 已清理 M 道」走 `DailyStoreStat` 直读；若前端要放 Summary 再加，Q10） |
| 维度表 | `DailyDimStat` **不加**这两个计数（维度层无消费方；保持 D 层只存门店级） |
| 测试 | Builder 单测：跨日挂 1 天的行（IsCrossDay=1, Prep）→ OpenCount=1；Closed 行（ClosedReason=CrossDayManual）→ ClosedCount=1；已完成但曾跨日（IsCrossDay=0, Done）→ 两份都不计；`ReportAggregator` 集成：造数 → 聚合 → `DailyStoreStat` 两列值断言 |

---

## 10. 日志与诊断

### 10.1 `GET /api/Admin/Logs`（操作日志 / 事件日志查询）

| 项 | 契约 |
|---|---|
| 权限 | `.RequireAdminPermission(AdminPermission.DiagnosticsExport)`（Owner/Manager；Viewer 403 `FORBIDDEN Reason=MissingPermission:DIAGNOSTICS_EXPORT`）；GET 无需 CSRF |
| 是否触库/热路径 | 是库内查询（Dapper 读主库 `OperationLog`/`EventLog`）；**只走管理端 GET、与作业热路径无关**（不改划单/推送/快照任何路径；不缓存、不加内存索引） |
| 查询参数 | `kind`（必填：`Operation` \| `Event`；缺省 `Operation`；非法 → `400 VALIDATION_FAILED Reason=InvalidKind`）；`from?`/`to?`（`yyyy-MM-dd` **营业日**，缺省 = 今日（`BusinessDayOf(now)`）；`from<=to`；跨度 ≤ **31 天**，超 → `400 VALIDATION_FAILED Reason=DateRangeTooLarge`；非法 → `InvalidFrom/InvalidTo/InvalidDateRange`）；`action?`（仅 `Operation`；枚举名，非法 → `InvalidAction`；大小写不敏感）；`result?`（仅 `Operation`：`Success`\|`Rejected`；非法 → `InvalidResult`）；`eventType?`（仅 `Event`：`Order.Create` 等，字符串 ≤64；非法格式不校验枚举，返回空集）；`processStatus?`（仅 `Event`：`Pending`\|`Processed`\|`Failed`\|`Ignored`；非法 → `InvalidProcessStatus`）；`keyword?`（trim ≤64；`Operation` 匹配 `OperatorName`/`Remark`/`AfterState`/`PosOrderNo` 无法 JOIN——仅 `OperatorName`/`Remark`/`AfterState` `LIKE`；`Event` 匹配 `EventId` 前缀/`ErrorCode`/`TraceId`）；`traceId?`（≤64，两 kind 均可：精确 `=`）；`includePayload?`（仅 `Event`，bool 默认 false；true 时 `Payload` 截前 8KB）；`page?`（默认 1，<1 → `InvalidPage`）；`pageSize?`（1..200 默认 50，>200 夹 200，<1 → `InvalidPageSize`） |
| 排序 | `Operation`：`BusinessDate DESC, CreatedAt DESC, Uid ASC`；`Event`：`ReceivedAt DESC, Uid ASC`（时间列全库统一秒级 ISO 文本/`datetimeoffset`，排序安全；实现用 Dapper 参数化 + 分页子句按 provider 选） |
| 索引/性能 | `Operation` 按 `BusinessDate BETWEEN`（走新索引 `IX_OperationLog_Biz_Action` 前缀 `BusinessDate`）≥ 31 天内行数量级可控（日 1,500 明细 ≈ 数万操作？实际 `StageComplete` 日 ~1,500 条 + 少量其他 → 31 天 ~5 万行，`COUNT`+分页可接受；`pageSize` 上限 200 防拉爆）；`Event` 按 `ReceivedAt BETWEEN`（走新索引 `IX_EventLog_Time`）。**禁 N+1**：`COUNT(*)` + 分页两条 SQL |
| 响应 | `{ ErrorCode:"OK", Kind, FromDate, ToDate, Page, PageSize, Total, Items:[…] }`；`Operation` 行字段（`OperationLog` 现有列，无 `TraceId` 列 → 不返回；按 trace 串联走 `Event` kind）：`Uid, BusinessDate, CreatedAt, OccurredAt, TerminalId, OperatorName, Action, Result, OrderId, DetailId, Stage, FromStage, ToStage, Qty, VersionAt, Remark, AfterState, BeforeState`；`Event` 行字段：`Uid, EventId, EventType, PosSource, ProtocolVersion, SourceTimestamp, ReceivedAt, ProcessedAt, ProcessStatus, ErrorCode, ErrorMessage, TraceId, Payload(仅 includePayload=true，截 8KB，脱敏)` |
| 错误 | `400 VALIDATION_FAILED`（上述 `Reason`）；`401/403` 中间件；`500 INTERNAL_ERROR` |
| 审计 | 查询本身不写 `OperationLog`（避免日志膨胀；管理端查询属只读运维） |

### 10.2 文件日志保留执行（复用 `KdsLogMaintenance`，接 `StoreConfig`）

| 项 | 规则 |
|---|---|
| 谁跑 | 统一维护宿主 `MaintenanceHostedService` 的 **P1**（每拍在窗口内调用 `KdsLogMaintenance.RunOnce(options, now)`）；`KdsLogMaintenanceService` 改为**仅启动后首跑一次**（`FileLogEnabled=true` 时；因启动时 DB 可能未就绪 → 用 `KdsApiOptions` 派生的 options 兜底），取消 6h 循环（C1/C18） |
| 何时跑 | 每营业日 1 次即可（`RunOnce` 幂等，每拍调用无副作用；或加「本营业日已跑」内存标记降频，实现二选一，推荐每拍调但仅当本营业日首次） |
| 参数 | `KdsFileLoggerOptions.FromStoreConfig(storeConfig, apiOptions, clock)`：`RetentionDays = Math.Max(7, LogRetentionDays>0 ? LogRetentionDays : apiOptions.RetentionDays)`；`CompressAfterDays = LogCompressAfterDays>=0 ? LogCompressAfterDays : apiOptions.CompressAfterDays`（`0` = 不压缩；负 → 兜底）；`MaxTotalMb = LogMaxTotalMb>0 ? LogMaxTotalMb : apiOptions.MaxTotalMb`；`CrashRetentionDays = CrashLogRetentionDays>0 ? CrashLogRetentionDays : apiOptions.CrashRetentionDays`；`LogsRoot` 取 `apiOptions.LogsPath`/dataRoot 派生**不变**；`FileSizeLimitMb` 仍取 `apiOptions`（无 StoreConfig 字段） |
| 顺序（`RunOnce` 既有实现，不重写） | ① `CompressOldLogs`（`app/http/print/db` 中 `today − 文件日期 > CompressAfterDays` 的 `.log` → zip 进 `archive/` 后删原文件）→ ② `DeleteExpired`（普通类 `> RetentionDays`；`crash` 类 `> CrashRetentionDays`；`archive/*.zip` 按 `> RetentionDays`）→ ③ `EnforceTotalSize`（`logs` 全目录总字节 > `MaxTotalMb` → 按 `(日期 ASC, 路径)` 删到 ≤ 上限；**永不删 DB/备份**） |
| 判定依据 | **文件名中的日期**（`kds-<cat>-yyyyMMdd[-seq].log|zip`），不依赖 mtime（既有实现） |
| 幂等 | 压缩存在覆盖（`File.Exists(dest) → Delete` 再写 zip）、删除 `File.Exists` 判存在、容量计算基于现状 → 重复执行结果相同 |
| 删除/压缩边界 | `RetentionDays` 最小 7（运行期夹取 + selfcheck `LOG_RETENTION_DAYS_CLAMPED`；**保存期拒绝**在 `PUT /api/Admin/StoreConfig` 契约里：`LogRetentionDays < 7 → 400 VALIDATION_FAILED Reason=LogRetentionDaysTooSmall`，见 C15 / Q4）；`CompressAfterDays=0` → 不压缩（`CompressOldLogs` 已有 `<=0 return` 分支）；`MaxTotalMb` ≤0 → 兜底 2048 |
| 磁盘保护 | `KdsLogFileWriter.IsLowDisk` 既有（可用 <5% 只写 Error/Critical）；`RunOnce` 异常全部吞掉不抛（既有） |
| 日志目录 | `KdsLogDirectories.Categories = [app, http, print, db, crash, archive]` 既有；`KdsLogFormatter.SensitiveKeyPattern` 既有 |

### 10.3 `GET /api/Admin/Diagnostics/Package`

| 项 | 契约 |
|---|---|
| 权限 | `.RequireAdminPermission(AdminPermission.DiagnosticsExport)`；GET（浏览器下载） |
| 响应 | `200 OK`，`Content-Type: application/zip`，`Content-Disposition: attachment; filename="kds-diag-{yyyyMMdd-HHmm}.zip"`，`Cache-Control: no-store`；**不套 `{ErrorCode}` 信封**；生成在内存 `MemoryStream`（上限 **50 MB**，达到上限即停写并在 `manifest.txt` 标注 `TRUNCATED: size-limit`）；失败（异常/权限）走 JSON 错误信封 |
| ZIP 结构（PRD §13.9.1） | `logs/{cat}/kds-{cat}-{yyyyMMdd}[-seq].log`（**最近 3 个自然日**的文件，含 `archive/*.zip` 不取；单文件截前 **10 MB**，截断则 manifest 记 `truncated:{path}`）；`health.json`（`GET /api/Admin/Health/SelfCheck` 同构：`{CheckedAt, Categories[]}`，本次生成时现算）；`config-snapshot.json`（`StoreConfig` 全列 + `TerminalConfig` 全列 + `Station` 摘要，**脱敏后**，见 §10.4）；`db-meta.json`（§10.5 `Db/Status` 同构 + 各表 `COUNT(*)`：`OrderHeader/OrderDetail/OperationLog/EventLog/OutboxMessage/ArchiveVolume/DailyStoreStat/DailyDimStat`）；`manifest.txt`（`KdsVersion`、OS、`RuntimeProfile`、`Engine`、`Port`、导出时刻、终端清单 `TerminalCode/TerminalName/Type/IsEnabled`、`TRUNCATED` 标记、文件清单+大小+sha256 可选） |
| 大小与耗时 | 上限 50MB；日志最多取 3 天（若超 50MB 截断：先 skip 最大的日志文件页 ⇒ 仍保证 `health.json/config-snapshot.json/db-meta.json/manifest.txt` 必在）；同步生成（量级 MB 级 < 1s） |
| 脱敏执行（打包时） | ① 结构化：`config-snapshot.json` 对清单字段置 `"***"`（或省略键，二选一：**保留键值 `"***"`** 便于现场看字段存在）；② 文本：`logs/*.log` 逐行过 `KdsLogFormatter.IsSensitiveKey` 规则的**值替换**（对该行 JSON `attrs` 里命中敏感键的值与 `msg` 中出现的旧值做 `Replace→"***"`；`KdsFileLogger` 已做一次，这里防旧文件/漏网），并对 `config`/连接串形态（`Password=…`、`Bearer …`、`Data Source=…;Password=…`）做正则替换；③ `manifest.txt` 不含任何敏感值 |
| 审计 | 写 1 行 `OperationLog(Action='DiagnosticsExport', OperatorName=会话账号, Result='Success', AfterState="Diag:{bytes}bytes;Files:{n};Truncated:{bool}")`（不入 Outbox） |

### 10.4 脱敏清单（统一，诊断包 / 配置快照 / 日志文本）

| 来源 | 字段 | 处理 |
|---|---|---|
| `StoreConfig` | `HqStoreToken` | `"***"`（整值替换） |
| `TerminalConfig` | `DeviceKey` | `"***"` |
| `UserAccount`（不进诊断包；配置快照不含账号） | `PasswordHash` / `PasswordSalt` / `PasswordIterations` | 不导出（不列入快照） |
| `UserSession`（不导出） | `TokenHash`、`DeviceKey` | 不导出 |
| `StoreConfig.MealPeriods`、`HqEndpoint` | 非敏感（保留原样；`HqEndpoint` 若含 `user:pass@` → 正则剥 userinfo） | 保留/剥 |
| 连接串（`connection.json` / `ConnectionStrings`） | `Password=`、`Pwd=`、`User Id=` 之后值 | **不导出连接串文件**；`db-meta.json` 只写 `Data Source` 文件名/库名（SQLite 路径、SQL Server `Database=`），不写密码；文本替换兜底 `(?i)(password\|pwd)=[^;]*` → `$1=***` |
| 日志文本 | `password/pwd/token/secret/apikey/connectionstring/devicekey/authorization`（`KdsLogFormatter.SensitiveKeyPattern`）+ `Bearer\s+\S+` | `***` |
| 备注 | `AdminPin`：**无该列**（屏账号 PIN 只存哈希，`UserAccount.PasswordHash`）；若未来加入 → 纳入清单 | — |

### 10.5 `GET /api/Admin/Db/Status`（结论：**本期做**）

| 项 | 契约 |
|---|---|
| 权限 | `.RequireAdminPermission(AdminPermission.DiagnosticsExport)`（只读；不挂 `DbAdmin`——`DbAdmin` 留给 `Backup/Restore` 写操作） |
| 响应 | `{ ErrorCode:"OK", CheckedAt, Engine:"Sqlite"|"SqlServer", ProviderVersion, DatabaseName, DataFilePath(相对/库名，不写敏感), FileSizeBytes, PageSizeBytes, PageCount, FreePageCount, FragmentationPercent, JournalMode("wal"|"delete"), WalSizeBytes?, AutoVacuum, RecoveryMode?, LdfSizeBytes?, LdfSpaceUsedPercent?, LogReuseWaitDesc?, LastBackupAt?, BackupFileCount }` |
| SQLite 取数 | `PRAGMA page_count` / `PRAGMA page_size` / `PRAGMA freelist_count` / `PRAGMA journal_mode` / `PRAGMA auto_vacuum` / `SELECT sqlite_version()`；`FileSizeBytes = new FileInfo(dbFile).Length`；`WalSizeBytes = FileInfo(dbFile+"-wal").Exists ? Length : 0`；`FragmentationPercent = Round2(100.0 * freelist_count / page_count)`（`>0` 才非 0）；`Ldf*`/`RecoveryMode`/`LogReuseWaitDesc` 仅 SQL Server 非 null |
| SQL Server 取数 | `SERVERPROPERTY('ProductVersion')`、`SELECT name,size FROM sys.database_files WHERE type=1/2`（`LdfSizeBytes = type=2 size*8*1024`、`FileSizeBytes = SUM(size for type=0)`）、`sys.dm_db_log_space_usage`→`LdfSpaceUsedPercent`、`sys.databases.{recovery_model_desc, log_reuse_wait_desc}`；`PageSizeBytes=8192`；`FragmentationPercent`/`PageCount`/`FreePageCount` 置 `null`（不扫 `sys.dm_db_index_physical_stats`，避免重 IO） |
| `LastBackupAt` | 扫描 `KdsApiOptions.BackupPath`（缺省 `<DataRoot>/backup`）目录下最新文件的 `LastWriteTimeUtc`（`*.db`/`*.bak`/`pre-migrate-*.db` 中最新）；无文件 → `null`；`BackupFileCount` = 该类文件数 |
| 限制 | 只读；**绝不**执行 `VACUUM`/`SHRINK`/`CHECKPOINT`（checkpoint 由维护宿主 P6 做）；SQLite 体积统计走 `PRAGMA`（不扫描表）；耗时 < 50ms |
| 错误 | `401/403`；`500 INTERNAL_ERROR`（DB 不可达时；`Engine` 判定失败） |

### 10.6 `GET /api/Admin/Health/SelfCheck` 扩展（统一模型，`RequireAdminSession` 不变）

在 `VoiceEndpoints.cs:186` 的 handler 里追加 4 个 Category（各服务注入；任一服务异常 catch → 该 Category 产 1 条 `Error` 不拖垮整响应）：

| Category | 条目（Code / Level 判据） |
|---|---|
| `Voice`（既有） | 不动 |
| `Archive` | 见 §4.6（`ArchiveDisabled` Info / `ArchiveVolumeMissingFile:{m}` Error / `ArchiveVolumeCorrupted:{m}` Error / `ArchiveVolumeStuckWriting:{m}` Warn / `ArchiveLateRows:{n}` Warn / `ArchiveChecksumFailed:{m}` Error / `ArchiveWriteFailed:{reason}` Warn / `ArchiveCreateDatabaseDenied` Warn） |
| `CrossDay` | `CrossDayModeInvalid` Warn（`CrossDayHandleMode` 非三值）；`CrossDayOpenItems:{n}` Info（当前挂着的跨日条数）；`CrossDayAutoCloseDaysZero` Info（AutoClose 模式但阈值为 0） |
| `Logs` | `LogRetentionDaysClamped:{v}->7` Warn；`LogDirSizeOverLimit:{mb}/{limit}` Warn（`logs` 总大小 > `LogMaxTotalMb` 且清理未生效）；`LogDirUnwritable` Error（写探针失败） |
| `Database` | `DbSizeOverWarn:{mb}/{DbSizeWarnMb}` Warn；`WalSizeOverWarn:{mb}` Warn（WAL > 200MB，PRD §13.9.3）；`DbLogOverWarn:{mb}/{DbLogWarnMb}` Warn（SQL Server LDF）；`DbRecoveryModeChanged:{actual}` Warn（≠ `StoreConfig.SqlServerRecoveryMode`）；`MaintenanceLastFailed:{code}` Warn（最近维护记录 `Result=Rejected`） |

### 10.7 日志写入红线（不推翻既有）

- 不记录密码/Token/`HqStoreToken`/连接串（`KdsFileLogger` 已做 `RedactMessage` + `attrs` 键脱敏）；异常堆栈截 8KB；`TraceId` 取 `Activity.Current`/scope（既有）。
- `LogLevel` 调 Debug 24h 自动回落（PRD §13.9.1）：本阶段**不新增**实现器（`KdsFileLogger` 现无级别过滤/回落；列 Q11 遗留，不在本卡范围强塞）。
- 维护记录/跨日操作写入 `OperationLog` 时**只写内存现成值**（红线 8：不查库拼展示字段）；`Remark`/`AfterState` ≤ 200 字符（`TruncateForLog` 既有）。

---

## 11. 双引擎 + 迁移

### 11.1 两份 DDL 增量

见 §3.1（两索引）。**新增表 0 个、新增列 0 个**；`ArchiveMeta` 只在卷文件/归档库内，不进主库 DDL。两份 DDL 顶部注释区追加一行说明（索引基线 72 → 74）。SQL Server 文档要求（写进 §8.2 / 实施检查表）：运行账号需对 `KdsArchive_*` 库有 `CREATE DATABASE`（或预建库）+ `db_owner`（封卷建索引/写表）；只读查询账号 `db_datareader`。

### 11.2 EF 迁移口径

- 新迁移 `AddArchiveLogIndexes`（SQLite provider 目录 `Migrations/Sqlite/`）：两个 `CreateIndex`（§3.1）；`Down` 对应 `DropIndex`；`KdsDbContextModelSnapshot` 更新；迁移须与两份 DDL 的索引名逐字一致（既有 `DDL_Indexes_Match_Migrations` 类测试的扩展点）。
- `ArchiveVolume` 表/实体/配置**不动**。
- 迁移前自动备份逻辑（`KdsDatabaseInitializer` 既有）自动生效；测试临时 SQLite 库跑迁移后 `PRAGMA index_list("OperationLog")` 应含 `IX_OperationLog_Biz_Action`、`PRAGMA index_list("EventLog")` 含 `IX_EventLog_Time`。

### 11.3 Dapper 读路径方言差异点（本阶段相关）

| 差异 | SQLite | SQL Server | 统一手法 |
|---|---|---|---|
| 分页 | `LIMIT @PageSize OFFSET @Skip` | `OFFSET @Skip ROWS FETCH NEXT @PageSize ROWS ONLY` | `db.Database.IsSqlite()` 选子句（既有 `MainReportDetailSource`/`GetVoidsAsync` 写法） |
| 日期参数 | `@FromDate` 传 `"yyyy-MM-dd"` 文本（Dapper 不直接绑 `DateOnly`） | 同传文本（`date` 列隐式转）或 `DateOnly`（既有代码统一传文本） | 统一 `date.ToString("yyyy-MM-dd", InvariantCulture)` |
| 时间排序 | 秒级 ISO-8601 带固定偏移文本，字典序 = 时序（AGENTS §1.5 统一格式） | 原生 `datetimeoffset` | 全库统一秒级写库；`ORDER BY` 允许在时间列（既有报表规则不按无索引 `DateTimeOffset` 列排序，本阶段 `Logs` 按 `BusinessDate`/`ReceivedAt` 均带索引） |
| 布尔 | `0/1` 整数，`CAST(... AS REAL)` 比较 decimal | `bit` / 原生 decimal | `IsCrossDay = 1` / Dapper 读全按字符串再解析（既有 `ParseBool`） |
| 日期差 | **不写 SQL 日期差**（`julianday` vs `DATEDIFF`） | 同 | `CrossDayDays` 在 C# 内存算（§9.1） |
| GUID | TEXT 小写 `D` 格式 | `uniqueidentifier` | Dapper 读全按字符串 `Guid.Parse`（`MainReportDetailSource` 既有） |
| 卷库读写 | `SqliteConnection` 原生 SQL（`INSERT OR IGNORE`、`PRAGMA`、`LIMIT`） | `SqlConnection` 三部分名（`INSERT … WHERE NOT EXISTS`、`DBCC`、`OFFSET…FETCH`） | 各自实现 `IArchiveStore`，不共享 SQL |
| 索引提示/锁 | `BEGIN IMMEDIATE`（写卷/写主库事务） | 默认 `READ COMMITTED`（RCSI 建议已开） | 卷事务 SQLite 用 `BeginTransaction()` 默认即 deferred→改为 `SqliteConnection.BeginTransaction(deferred: false)`（即 IMMEDIATE） |
| `operation` 聚合日期差 | 不用 | 不用 | 同上（内存算） |

### 11.4 双引擎契约测试（tester 兜底，PRD 07 §8.2 要求「同一 SQL 两引擎结果集相同」）

- 本阶段新增/改动的原生 SQL 只有 `Logs`（两条）、`CrossDay/List`（两条）、`Archive/List`（一条）、`Db/Status`（SQL Server 系统视图）。SQLite 必测；SQL Server 侧提供**同一 SQL 文本 + 方言参数化测试桩**（无实例时至少编译期/字符串比对；有实例则跑同一造数脚本比对结果集，行级相等）。
- 卷「写 → 校验 → 封卷 → 查」契约测试双实现共用同一测试用例集（`ArchiveStoreContractTests`，按 `IArchiveStore` 抽象；SQLite 跑全量；SQL Server 实例可用时同跑；无实例标 Skippable）。

---

## 12. 边界用例（给 tester 直接可用，编号 B1–B44）

> 测试工程归属：`tests/Kds.Api.Tests`（集成，真宿主/临时 SQLite）、`tests/Kds.Core.Tests`（纯函数：状态机/Checksum/BusinessDay/策略）；下表演示**期望**；「PENDING-CONFIG-ENDPOINT」= 需 `PUT /api/Admin/StoreConfig` 存在后才能跑（C15）。

| # | 场景 | 期望 |
|---|---|---|
| **B1** | 卷内结构对齐 | 建卷后 `ArchiveMeta` 行 `SchemaVersion=1/SealedAt NULL/Checksum NULL`；卷内 `OrderHeader`/`OrderDetail`/`OperationLog` 列名/类型与主库 DDL 逐列一致（`PRAGMA table_info` 比对）；卷 `PRAGMA journal_mode=delete`；无 `-wal/-shm` 文件 |
| **B2** | 跨月营业日归属 | `BusinessDayStartHour=6`：`2026-11-01 05:30` 完成（下单 10-31 23:50）的订单 `BusinessDate=2026-10-31` → 迁入 `2026-10` 卷（不是 11 月卷）；`2026-11-01 06:00` 下单 → `2026-11-01` → 11 月卷 |
| **B3** | MOVE 选批排除非终态 | 订单 5 条明细，1 条 `Cook/Waiting`，`BusinessDate < cutoff` → 整单不迁（主库行数不变，卷无该单）；该明细变 `Done` 后下一拍迁走 |
| **B4** | 订单头 365 天保留（Phase A/B） | `OrderRetentionDays=90, OrderHeaderRetentionDays=365`：第 91 天迁明细（卷内有头+明细，主库明细删、头仍在）；第 366 天头从主库删（卷内已有头，不写已封卷）；Phase B 找不到卷内头 → 不删 + Warn |
| **B5** | 水位断点续跑 | 造 3 天数据，`BatchSize=2` 单：首拍迁 2 单 → `LastMovedBusinessDate`=第 1 天；次拍从水位继续；中途改 `BatchSize` 重跑结果一致；水位 = 已完整迁出最大营业日（单调） |
| **B6** | 写卷后删主库前崩溃（S1） | 模拟：`MoveBatchAsync` 提交后抛异常（在删主库前）→ 主库行仍在、卷已有行；下一拍重跑 → 卷行数不变（幂等）、主库删全、水位推进 |
| **B7** | 删主库后水位未更新（S4） | 模拟删主库后异常 → 卷有行、主库无、水位旧；下一拍不重复删、不丢数据；后续批量把水位推进到新 max |
| **B8** | 写卷失败（模拟磁盘满/IO） | `MoveBatchAsync` 抛 `IOException` → 主库计数不变、无删除、水位不动、维护记录 `Result=Rejected Remark=ARCHIVE_WRITE_FAILED`、selfcheck `ArchiveWriteFailed`；恢复正常下一拍续跑成功 |
| **B9** | 行数校验不等 | 注入让卷内少写 1 行 → `CountBatchAsync` 不符 → 本批不删主库、告警 `ARCHIVE_ROW_MISMATCH`、本拍停止循环；下拍重跑补齐后成功 |
| **B10** | 同批重跑幂等 | 同批 `MoveBatchAsync` 调两次 → 卷内 `OrderHeader/OrderDetail/OperationLog` `COUNT(*)` 不变 |
| **B11** | 封卷六步 + 幂等 | 造 2 个月卷 → 维护拍：旧月卷建 4 索引、`ANALYZE`、`integrity_check=ok`、`ArchiveMeta{SealedAt,RowCountOrder,RowCountDetail,Checksum,KdsVersion}`、`ArchiveVolume{Status=Sealed,SealedAt,RowCount,SizeBytes,Checksum}`、`BusinessDateFrom/To` 回填；当月卷保持 `Writing`；再次执行 `SealPendingAsync` 无变化（幂等） |
| **B12** | 封卷中途崩溃重跑（S5/S6） | 手工把 `ArchiveVolume.Status` 改回 `Writing`（卷已建索引/meta）→ 维护拍重封：索引 `IF NOT EXISTS` 不报错、Checksum 与之前一致、最终 `Sealed` |
| **B13** | 封卷后禁止写入 | `Status=Sealed` 的月再调 `MoveBatchAsync`/`OpenOrCreateAsync` 写入路径 → 拒绝（`ArchiveStoreException(Sealed)`），卷内 `COUNT(*)` 不变，记日志；`OpenReadSessionAsync` 只读仍可用 |
| **B14** | 卷损坏后查询 | 把卷文件改坏（截断/改字节）→ `Archive/Query` → `409 ARCHIVE_VOLUME_CORRUPTED`；报表明细归档段 → `Coverage{Partial=true, Notice="ArchiveVolumeCorrupted"}` 且 `Rows` 只含可查段；**不得**返回 200 空列表当「无此单」；selfcheck `ArchiveVolumeCorrupted:{m}`；`VerifyAsync` 判 `IntegrityCheckFailed/ChecksumMismatch` |
| **B15** | 卷缺失后查询 | 删除卷文件（或 `Status=Deleted` 行）→ `Archive/Query` → `409 ARCHIVE_VOLUME_MISSING`；报表明细 → `Notice="ArchiveVolumeMissing"` + `UncoveredFrom/To`；`Archive/List` 行 `FileExists=false, Queryable=false`；selfcheck `ArchiveVolumeMissingFile:{m}` |
| **B16** | 卷 `SchemaVersion` 不兼容 | 把卷 `ArchiveMeta.SchemaVersion` 改 `99` → `Archive/Query` → `409 ARCHIVE_SCHEMA_UNSUPPORTED`；报表明细 → `Notice="ArchiveVolumeCorrupted"`；`SchemaVersion=1` 正常 |
| **B17** | ArchiveEnabled=false | 设 `ArchiveEnabled=false`：维护拍不建卷不迁不删（主库明细超 90 天仍保留）；`Archive/List` → `200 {ArchiveEnabled:false, Items:[], Total:0}`；`Archive/Query` 主库命中正常、未命中 → `404 ORDER_NOT_FOUND Reason=ArchiveDisabled`；`Archive/Export` → `400 Reason=ArchiveDisabled`；报表明细 → 既有 `ArchiveUnavailable`；selfcheck Info `ArchiveDisabled` |
| **B18** | 迟到行（业务日落已封月） | `2026-10` 卷 `Sealed` 后，POS 补推一单 `BusinessDate=2026-10-20`（超 90 天条件成立后）→ Phase A 跳过、主库保留；报表明细查 `10-01..10-31` → `Coverage` 完整（卷+主库残留），该行 `Source=Main`；selfcheck Warn `ArchiveLateRows:1`；Phase B 不删该单头 |
| **B19** | 跨月边界（天数边界） | `BusinessDate = today − OrderRetentionDays`（恰等于 cutoff）→ **不迁**（条件 `< cutoff`）；`cutoff − 1 天` → 迁；`OrderRetentionDays=0` → 兜底 90；`OrderHeaderRetentionDays=0` → 兜底 365；极大值（如 36500）→ 不迁任何行、无异常 |
| **B20** | 跨卷查询（3 个月） | 三个月卷各造 2 单 → 明细报表 `from=3 个月前..今天`（≤92 天、归档段 = 3 卷）→ `Coverage{Partial=false, ArchiveFrom..ArchiveTo}`；`Rows` 按统一排序键跨卷正确排序、`Seq` 连续、`Total/Summary` = 各段之和；`Source`: 卷行 `Archive`、主库段 `Main` |
| **B21** | 跨卷查询 >3 卷拒绝 | 请求归档段跨 4 个自然月（如 `from` 落在第 4 个月前月，`ArchiveEnabled=true` 且 `Archive` 源可用）→ `400 VALIDATION_FAILED Reason=ArchiveVolumesExceeded`；`Archive/Export` 范围跨 4 月 → 同错；`Archive/Query` 候选卷 >3 → 同错 |
| **B22** | 归档只读安全 | 尝试用 `ArchiveQuerySession` 执行 `INSERT/UPDATE` → `SqliteException`（readonly），不写成功；查询结束后卷连接全部释放（文件句柄可被 `VACUUM`/重命名）；主库连接上无任何 `ATTACH` 记录（`PRAGMA database_list` 仅 `main`） |
| **B23** | 禁止全卷扫描 | `Archive/Query` 缺 `posOrderNo` → `400 VALIDATION_FAILED Reason=PosOrderNoRequired`；报表明细归档段不带日期区间（不可能，Planner 必产日期）——构造内部调用 `QueryDetailsAsync` 无日期 → 拒绝；SQL 日志确认卷查询走 `IX_Archive_Detail_Time`/`IX_Archive_Order_No`（`EXPLAIN QUERY PLAN` 断言含 `USING INDEX`） |
| **B24** | `Closed` 后再收 `StageComplete` | 已 `Closed` 行 `POST /Bump`（单行/批量）→ `409 DETAIL_CLOSED`，行状态不变（`WorkflowStage=Closed`），不写 OperationLog Success |
| **B24b** | `Closed` 后再收 `Item.Remove` | 已 `Closed` 行入站 `Item.Remove` → 拒绝 `DETAIL_CLOSED`（`EventLog.ProcessStatus=Failed/ErrorCode=DETAIL_CLOSED` 对照既有口径），不累加 `CancelledQty`；已 `Cancelled` 行 → `DETAIL_CANCELLED`（两者不混） |
| **B25** | 跨日菜挂 1 天 / 3 天 | `MarkOnly`：第 1 次切换（D+1 窗口）→ `IsCrossDay=1, CrossDayDays=1`；D+3 窗口 → `CrossDayDays=3`；`CrossDay/List?mode=Open` 按 `BusinessDate ASC`（挂 3 天在前）排序、`CrossDayDays` 实时值；`SwitchPrompt{Show:true, OpenCount:2}` |
| **B26** | 跨日菜完成/退菜清零 | 跨日行（`IsCrossDay=1, CrossDayDays=2`）被 `Bump` 到 `Done` → `IsCrossDay=false, CrossDayDays=0`；POS 退菜到 `Cancelled` 同样清零；报表明细 `CrossDayOpenCount` 不再计它 |
| **B27** | `MarkOnly` → `AutoClose` 切换 | 先 `MarkOnly` 挂 2 天的行（`CrossDayDays=2`）；改配置 `AutoClose` + `CrossDayAutoCloseDays=1` → 下一拍自动置 `Closed`（`ClosedReason=CrossDayAutoClose`）+ Outbox `Item.Cancelled`（`Source=CrossDayAutoClose`, `IsFullCancel=true`）+ `OperationLog(CrossDayClose, Stage=FromStage=原工序, Qty=remaining)`；再改回 `MarkOnly` → 已关行不复活 |
| **B28** | `AutoClose` 阈值边界 | `CrossDayAutoCloseDays=0` → 不与自动关（行仍挂）；`=3` 且行挂 2 天 → 不关；挂 3 天 → 关；`CrossDayHandleMode=AutoClose` + 新单当天不关（`CrossDayDays=0` 不满足 `>=1`） |
| **B29** | `Prompt` 模式待办 | `Prompt`：跨日行只标记不自动关；`CrossDay/List?mode=Open` 返回该行（即待办）；`POST /CrossDay/Close` 手工关 → `ClosedReason=CrossDayManual`；`Closed` 清单可查；`SwitchPrompt` 照弹 |
| **B30** | 手工 `Close`（既有端点） | `POST /api/Admin/crossday/close`（也试 `/CrossDay/Close` 大小写）body `{DetailIds:[id]}` → 200 `{ClosedCount:1, ClosedDetailIds:[id], OutboxUids:[…]}`；行 `WorkflowStage=Closed, StageStatus=Completed, NotifyState=70, ClosedAt=now, ClosedReason=CrossDayManual, IsCrossDay=true, CrossDayDays=今日−BusinessDate, CancelledQty+=remaining`；`OperationLog(Action=CrossDayClose, Stage=FromStage=原工序)`；Outbox 行 `EventType=Item.Cancelled`、`IdempotencyKey=Item.Cancelled:{detailId}:{opUid}`、payload `IsFullCancel=true`；第二次调用 `ClosedCount=0` |
| **B31** | `Resume` 误清兜底 | 对 `Closed` 行 `POST /api/Admin/CrossDay/Resume {DetailIds:[id], ResumedBy:"店长"}` → 200 `ResumedCount=1`；行 `WorkflowStage=原工序(FromStage)、StageStatus=Waiting、IsCrossDay=false、CrossDayDays=0、ClosedAt=null、ClosedReason=null、CancelledQty 回扣 closedQty、NotifyState=Fired/Placed、Version+1`；`OperationLog(Action=CrossDayResume, FromStage=Closed, ToStage=原工序, Qty=closedQty)`；**无新 Outbox 行**；屏端 `ActiveItems` 下一拍重新出现该行；再调一次 → `400 VALIDATION_FAILED Reason=DetailNotClosed:{id}`（不二次回扣） |
| **B32** | `Resume` 参数与并发/异常 | 空 `DetailIds` → `400 Reason=DetailIdsRequired`；>500 → `DetailIdsTooMany`；不存在的 guid → `404 DETAIL_NOT_FOUND`（整批不处理，其他行无变更）；`DetailIds` 含 1 条 `Prep` 行 + 1 条 `Closed` 行 → `400 DetailNotClosed:{prepId}`（整批原子不处理）；旧数据（`CrossDayClose` 无 `FromStage`）→ 用 `StagePathSnapshot` 首阶段兜底恢复；`StagePathSnapshot` 空 → `400 CannotResolveStage:{id}` |
| **B33** | 日志保留天数边界（0/最小/极大） | StoreConfig `LogRetentionDays=6` → 运行期夹取为 7 且 selfcheck Warn `LOG_RETENTION_DAYS_CLAMPED:6->7`；`=7` → 正常保留 7 天；`=0/-5` → 兜底 `Kds:Logging:RetentionDays`（30）；`=9999` → 接受（不删未过期文件）；**PENDING-CONFIG-ENDPOINT**：`PUT /api/Admin/StoreConfig {LogRetentionDays:6}` → 将来 `400 VALIDATION_FAILED Reason=LogRetentionDaysTooSmall` |
| **B34** | 日志文件清理顺序与幂等 | 造 `logs/app/kds-app-20261001.log`（40 天前）、`20261005.log`（20 天前，>7 天未 >30）、`20261028.log`（今天）；`RetentionDays=30, CompressAfterDays=7`：40 天前 → 直接删（先压缩/压缩后删皆可，最终不在）；20 天前 → 压成 `archive/kds-app-20261005.zip` 且原 `.log` 删；今天 → 保持 `.log`；`crash` 类按 `CrashLogRetentionDays=90` 不删；`MaxTotalMb=1` 时按「最老日期先删」直到 ≤ 上限；连续 `RunOnce` 两次结果一致 |
| **B35** | 诊断包脱敏 | `StoreConfig.HqStoreToken="SECRET-T"`、`TerminalConfig.DeviceKey="DEV-KEY-1"`；造日志文件含 `{"msg":"token=SECRET-T","attrs":{"deviceKey":"DEV-KEY-1","password":"p"}}` → `GET /api/Admin/Diagnostics/Package` → zip 内 `config-snapshot.json` 两字段为 `***`、无 `SECRET-T`/`DEV-KEY-1` 任一原值（全 zip 字节搜索均不出现）；`logs/*.log` 内同样被替换为 `***`；`health.json` 为 `Health/SelfCheck` 同构；`db-meta.json` 含各表行数与库大小；`manifest.txt` 含版本/终端清单/导出时刻；无 `connection.json`/密码 |
| **B36** | 诊断包上限与权限 | 造 > 50MB 日志（或把大文件放入 3 天内）→ zip 仍 ≤ 50MB 且 `manifest.txt` 含 `TRUNCATED`；`health/config-snapshot/db-meta/manifest` 仍在；Viewer 调用 → `403 FORBIDDEN Reason=MissingPermission:DIAGNOSTICS_EXPORT`；未登录 → `401 AUTH_REQUIRED` |
| **B37** | `Logs` 查询契约 | `GET /api/Admin/Logs?kind=Operation&from=…&to=…&action=StageComplete&page=1&pageSize=50` → `Total`/`Items` 按 `BusinessDate DESC, CreatedAt DESC, Uid ASC`；`kind=Event&processStatus=Failed` 只返失败事件且默认不含 `Payload`（`includePayload=true` 时含且 ≤8KB）；跨度 32 天 → `400 Reason=DateRangeTooLarge`；`kind=Foo` → `InvalidKind`；`pageSize=500` → 夹 200；未登录/Viewer → 401/403；`TraceId` 过滤命中 1 条 |
| **B38** | `Db/Status` | SQLite：`Engine=Sqlite, PageSizeBytes=4096, PageCount>0, FileSizeBytes>0, WalSizeBytes≥0, JournalMode=wal, Ldf*=null, LastBackupAt=null`（无备份文件时）；权限 `DiagnosticsExport`；`GET` 不改库（执行前后 `page_count` 不变） |
| **B39** | 营业日切换幂等（重启不重复） | 同一营业日维护拍跑 3 次（或宿主重启）→ `OperationLog(Action='BusinessDaySwitch')` 该营业日仅 1 行；`CrossDayDays` 不重复累加；`SwitchPrompt.BusinessDate` 不变；`BusinessDayStartHour 6→4`（回退语义）→ `effectiveToday` 不回退、不重复写标记 |
| **B40** | 切换时点与窗口 | `BusinessDayStartHour=6, MaintenanceWindowStartMinute=30`：`06:15` 拍 → 无动作（未到 `windowOpen`）；`06:30` 拍 → P0/P1 跑、P2+ 不跑（未到 `archiveGate` 06:00+60=07:00）；`07:00` 拍 → P2+ 跑；`05:00`（`deadline`=次日 05:00）→ 不跑；有在制明细（`today` `Prep` 行）→ P2+ 跳过、`RetrySeconds` 后重试 |
| **B41** | 跨日扫描与报表计数 | 造 D 日 3 行：1 行挂到 D+1 仍 `Prep`（IsCrossDay=1）、1 行 D 日被手工关（Closed, CrossDayManual）、1 行 D 日 `Done`（IsCrossDay=0）→ 聚合 D：`CrossDayOpenCount=1, CrossDayClosedCount=1`；聚合 D+1（其 StatDate 属于 D 的 BusinessDate 仍为 D，D+1 无行）；`DailyDimStat` 无该两列值（不产出）|
| **B42** | 展示字段最小集 | `GET /api/Terminal/{id}/ActiveItems`：`IsCrossDay=true` 行输出 `IsCrossDay:true, CrossDayDays:2`；普通行 `IsCrossDay:false, CrossDayDays:0`；`DetailRowDto` JSON 字段存在（PascalCase）；`LineSnapshot` 默认值不破坏既有构造 |
| **B43** | `Closed` 不进屏 | `Closed` 行不出现在 `ActiveItems` / Poll 新增（快照仅 Prep/Cook/Expo）；`Completed` 查表含该行 `TerminalMark=Closed`；`CrossDay/List?mode=Closed` 可查 |
| **B44** | SQLite 与 SQL Server 结果集一致 | 同一造数（3 单 8 明细 5 日志）在 SQLite 与 SQL Server（或契约测试桩）跑：`Logs`、`CrossDay/List`、`Archive/List` 的 `Total` 与行字段逐字段相同；`IArchiveStore` 合同测试（写/校验/封卷/查询/Checksum）双实现结果集逐字段相同（SQL Server 无实例时标 Skip 并在卡上注明） |

> 追加建议（tester 自选）：B45 `ArchiveMigration` 两 DDL 索引逐名对齐（`IX_OperationLog_Biz_Action`/`IX_EventLog_Time` 存在且 `Model_HasNoPendingChanges` 通过）；B46 维护记录只写内存值（红线 8：不查库；可用 SQL 断言 `OperationLog` 一行写入不触发其他 SELECT）。

---

## 13. 建议拆卡清单（12 张；按依赖顺序）

| 卡 | 标题 | 依赖 | 涉及文件（主） | 独立自测 |
|---|---|---|---|---|
| **1** | 基础域模型 + 2 索引迁移 | — | `src/Kds.Core/BusinessDay.cs`、`src/Kds.Core/Domain/ArchiveVolumeState.cs`、`src/Kds.Core/Domain/ArchiveSchemaVersion.cs`、`src/Kds.Core/Archive/ArchiveChecksum.cs`、`src/Kds.Core/Ports/IArchiveStore.cs`（接口 + record）、`src/Kds.Infrastructure/Persistence/Migrations/Sqlite/2026MMDD_AddArchiveLogIndexes.cs`、`docs/Prd/KDS-DDL-SQLite.sql`、`docs/Prd/KDS-DDL-SqlServer.sql` | `Kds.Core.Tests`（状态机全格、BusinessDay 边界、Checksum 向量）+ `Kds.Infrastructure.Tests`（迁移后索引存在） |
| **2** | `SqliteArchiveStore`（建卷/写批/计数/封卷原语/校验）+ `ArchiveMoveService`（Phase A）+ `ArchiveHeaderSweepService`（Phase B）+ `ArchiveVolume` 登记写入 | 1 | `src/Kds.Infrastructure/Archive/{SqliteArchiveStore,ArchiveStoreException}.cs`、`src/Kds.Api/Archive/{ArchiveMoveService,ArchiveHeaderSweepService,ArchivePaths}.cs`、`src/Kds.Api/KdsApiHost.cs` | 集成：B1–B10、B17、B18、B19（用 `EmitOnce`/服务直调） |
| **3** | 封卷服务 + 巡检 + `VerifyAsync` + selfcheck `Archive` 类 | 2 | `src/Kds.Api/Archive/ArchiveSealService.cs`、`src/Kds.Api/Archive/ArchiveSelfCheckService.cs`、`src/Kds.Api/Endpoints/VoiceEndpoints.cs`（Health 追加类） | B11–B13、B14（Verify 部分）、B15（selfcheck 部分） |
| **4** | 归档只读查询会话 + 三端点（List/Query/Export） | 2 | `src/Kds.Infrastructure/Archive/SqliteArchiveStore.cs`（ReadSession）、`src/Kds.Api/Archive/{ArchiveQueryService,ArchiveExportService}.cs`、`src/Kds.Api/Endpoints/AdminArchiveEndpoints.cs`、`src/Kds.Api/Contracts/ArchiveContracts.cs`、`src/Kds.Core/Domain/Enums/ErrorCode.cs`（+3 码）、`src/Kds.Api/Contracts/ApiContracts.cs`（错误码文案/HTTP 映射） | B14–B16、B21（Query/Export 侧）、B22、B23、B38 权限对照 |
| **5** | 报表明细归档段接入（`ArchiveReportDetailSource` + `AdminReportService` 跨段合并/Coverage） | 4 | `src/Kds.Api/Reporting/ArchiveReportDetailSource.cs`、`src/Kds.Api/Reporting/ReportDetailSource.cs`（投影/Planner 不改）、`src/Kds.Api/Services/AdminReportService.cs`、`src/Kds.Api/KdsApiHost.cs` | B14/B15（Coverage 部分）、B20、B21（Details 侧）、既有 B41/B42 回归 |
| **6** | 统一维护宿主 + 营业日切换 + 日志保留接 StoreConfig + DB 维护步 + 维护记录 + selfcheck `Logs/Database` | 1（+ 可选 2/3 的占位委托） | `src/Kds.Api/Maintenance/{MaintenanceHostedService,MaintenanceService,MaintenanceState}.cs`、`src/Kds.Api/Hosting/KdsFileLogger.cs`（`FromStoreConfig` 工厂 + `KdsLogMaintenanceService` 改启动首跑）、`src/Kds.Api/KdsApiHost.cs`、`src/Kds.Api/Configuration/KdsApiOptions.cs`（`ArchivePath`） | B33、B34、B39、B40 |
| **7** | 跨日扫描/三策略/`Close` 补齐/`List`/`Resume`/清零挂点/`Closed` 事件拒绝核对/selfcheck `CrossDay` | 1, 6 | `src/Kds.Api/CrossDay/{CrossDayScanService,CrossDayResumeService,CrossDayQueryService}.cs`、`src/Kds.Api/Services/AdminOutboxService.cs`（`CrossDayCloseAsync` 补齐 + `Fail`/`CloseCore`）、`src/Kds.Api/Endpoints/AdminOutboxEndpoints.cs`（+List/Resume）、`src/Kds.Api/Contracts/{AdminContracts,CrossDayContracts}.cs`、`src/Kds.Api/Services/{LineCommandService,PosEventService}.cs`（清零挂点 + Order.Cancel 核对） | B24、B24b、B25–B32、B43 |
| **8** | 展示字段最小集（`LineSnapshot`/`DetailRowDto`/`SnapshotLoader`/`DisplayQueryService`） | 1 | `src/Kds.Core/Domain/LineSnapshot.cs`、`src/Kds.Api/Snapshot/SnapshotLoader.cs`、`src/Kds.Api/Contracts/TerminalContracts.cs`、`src/Kds.Api/Services/DisplayQueryService.cs` | B42、既有 ActiveItems/Poll 测试回归 |
| **9** | 报表跨日计数产出（`ReportDetailFact` + `ReportStatBuilder` + `ReportAggregator` + `CalcVersion 2`） | 1 | `src/Kds.Api/Reporting/{ReportStatBuilder,ReportAggregator}.cs` | B41 + 既有报表测试回归（CalcVersion 断言需同步） |
| **10** | `Logs` / `Diagnostics/Package` / `Db/Status` 三端点 + 脱敏 + selfcheck 汇总 | 1, 6（可选） | `src/Kds.Api/Diagnostics/{AdminLogsService,DiagnosticsPackageService,DbStatusService,DiagnosticsRedaction}.cs`、`src/Kds.Api/Endpoints/AdminDiagnosticsEndpoints.cs`、`src/Kds.Api/Contracts/DiagnosticsContracts.cs`、`src/Kds.Api/KdsApiHost.cs` | B35、B36、B37、B38 |
| **11** | SQL Server 实现（`SqlServerArchiveStore` + 归档库建库/只读/三部分名）+ 双引擎契约测试桩 | 2, 4 | `src/Kds.Infrastructure/Archive/SqlServerArchiveStore.cs`、`src/Kds.Infrastructure/Archive/ArchiveStoreContractTests.cs`（或 tests 下）、`src/Kds.Api/Archive/ArchiveMoveService.cs`（provider 选实现） | B44（无实例标 Skip；至少编译期 + 字符串/方言测试） |
| **12** | 管理端前端 + 语言包 + 前端 E2E（可选，PM 定是否本期） | 4, 7, 10 | `docs/ProtoType/{admin.html,app.html}`、`docs/Design/lang/*.json`、`tests/web/e2e/*.spec.ts` | 浏览器走查（归档列表/历史查询/导出按钮、跨日清单/恢复/提示条、红标与置顶、日志查询、诊断包下载、健康页新类别） |

**依赖主链**：1 →（2 → 3 / 4 → 5）·（1 → 6 → 7）· 1 → 8 · 1 → 9 · 1/6 → 10 · 2/4 → 11 ·（4/7/10）→ 12。
**可并行**：卡 1 合并后，卡 2/6/8/9 互不阻塞；卡 5 等 4；卡 7 等 6（或先用固定时钟直调 `CrossDayScanService` 不依赖宿主——卡 7 可提前到卡 6 之前）。

---

## 14. 未决问题（需 PM / 用户拍板）

| # | 问题 | 本方案默认 | 影响 |
|---|---|---|---|
| **Q1** | 新增 3 个 ErrorCode（`ARCHIVE_VOLUME_MISSING` / `ARCHIVE_VOLUME_CORRUPTED` / `ARCHIVE_SCHEMA_UNSUPPORTED`）需在 PRD 08 §10.6 补 3 行（只增不改）；是否接受新码，还是全部退化为 `VALIDATION_FAILED` + `Reason`（400/409 语义会变弱）？ | 新增 3 码（409） | 卡 4 契约；PRD 08 文案 |
| **Q2** | 索引基线 72 → **74**（`IX_OperationLog_Biz_Action`、`IX_EventLog_Time`）：需同步 README / 10 号 / 性能设计 / 07 §9.12 注；是否批准加索引？ | 批准，+2 | 文档口径 + 迁移测试 |
| **Q3** | `OrderHeaderRetentionDays=365` 的 Phase B（365 天删头、只读校验卷内已有）是否 V1 就做？若砍掉，则头随明细 90 天一起删（回到 PRD §13.6.4 ③ 单段、配置字段空转） | V1 做两段 | 卡 2 范围；B4/B19 |
| **Q4** | `GET/PUT /api/Admin/StoreConfig` 未实现：`LogRetentionDays<7` 的「拒绝保存」、`CrossDayHandleMode`/`ArchiveEnabled` 等配置没有写入口。是否另立配置写端点卡（含各字段上下限校验表）？ | 另立卡；本阶段只做运行期夹取 + 校验规格 | B33「PENDING-CONFIG-ENDPOINT」；验收配置项 |
| **Q5** | 跨日标记/三策略在维护窗口开窗（默认 boundary+30min）才跑；PRD §2.14.1 说「营业日切换后（维护窗口内）」。屏端在 06:00~06:30 之间看不到红标是否可接受？是否改为 boundary+0 只做轻量标记？ | 窗口内（按 PRD 字面） | 卡 6/7 调度；UI 体验 |
| **Q6** | `Archive/Query` / `Archive/Export` 未指定月份时的默认行为（查最近 3 卷 / 返回 `SearchedVolumes`）与 >3 卷 400 拒绝是否满足管理端/财务预期？ | 默认最近 3 卷 + 显式回显；>3 拒绝 | 卡 4/5 契约；B21 |
| **Q7** | 迟到行策略（V1 不补录卷、留主库 + 归档段 UNION 主库）；是否 V1.1 上补录卷（需改 `UX_ArchiveVolume_Month` 或加 `VolumeSequence` 列）？ | V1 不做（C14） | 卡 5 查询；DDL 预留 |
| **Q8** | 归档「手动重校验 / 封卷 / 删卷」动作：PRD §13.6.4 ⑧ 写管理端四动作，但 PRD 08 只登记 List/Query/Export 三端点；本方案只做自动巡检 + List 展示，不新增端点。是否本期要补 `POST /api/Admin/Archive/Verify`、`/Seal`？（删卷属 `MoveAndDeleteAfterUpload` V2 不做） | 不新增（留 V1.1） | 卡 4/12 UI 按钮 |
| **Q9** | 报表 `CrossDayOpenCount/CrossDayClosedCount` 是否同时进 `ReportKpisDto` / 管理端日报尾部展示？本方案只落 `DailyStoreStat`（列已存在），不改 `ReportKpisDto`（`UndoCount/UndoRate` 与 operation-history 方案共用同一文件，需协调 `CalcVersion` 谁先合） | 只落 L3；KPI 卡不加 | 卡 9 与 operation-history 卡冲突面；Q10（operation-history Q10） |
| **Q10** | `GET /api/Admin/Logs`、`Diagnostics/Package`、`Db/Status` 权限用 `DiagnosticsExport`（Owner+Manager、Viewer 不可）；`Archive/List|Query|Export` 用 `ViewReports`（Viewer 可读历史单）；是否符合权限表？ | 如上（D18） | 卡 4/10 中间件策略；权限测试 |
| **Q11** | `LogLevel` 调 Debug 24h 自动回落（PRD §13.9.1）本阶段不做（`KdsFileLogger` 无级别过滤）——是否接受列为遗留？ | 接受（遗留清单） | 文档 §10.7 |
| **Q12** | 封卷时 `VACUUM` 默认做（`Kds:Archive:VacuumOnSeal=true`）：单月卷 30MB 秒级；若门店磁盘/IO 敏感是否默认关？ | 默认开（可配） | 卡 3；封卷耗时 |
| **Q13** | 管理端前端（卡 12）是否本期同批拆？语言包 ~40 键三语（`adm.archive.*` / `adm.crossday.*` / `adm.logs.*` / `adm.diag.*`）需产品定文案 | 交 PM 决定是否本期 | 卡 12；PRD 09 语言包 |

---

## 附录 A：端点与权限汇总（本阶段新增 / 变更）

| 端点 | 方法 | 策略 | 新增/变更 | 卡 |
|---|---|---|---|---|
| `/api/Admin/Archive/List` | GET | `ViewReports` | 新增 | 4 |
| `/api/Admin/Archive/Query` | GET | `ViewReports` | 新增 | 4 |
| `/api/Admin/Archive/Export` | POST | `ViewReports`（+CSRF） | 新增 | 4 |
| `/api/Admin/CrossDay/List` | GET | `RequireAdminSession` | 新增 | 7 |
| `/api/Admin/CrossDay/Close` | POST | `VoidSoldOutRecover`（+CSRF） | **复用既有** `/api/Admin/crossday/close`（大小写不敏感），行为补齐 | 7 |
| `/api/Admin/CrossDay/Resume` | POST | `VoidSoldOutRecover`（+CSRF） | 新增 | 7 |
| `/api/Admin/Logs` | GET | `DiagnosticsExport` | 新增 | 10 |
| `/api/Admin/Diagnostics/Package` | GET | `DiagnosticsExport` | 新增 | 10 |
| `/api/Admin/Db/Status` | GET | `DiagnosticsExport` | 新增 | 10 |
| `/api/Admin/Health/SelfCheck` | GET | `RequireAdminSession` | 变更：追加 `Archive/CrossDay/Logs/Database` 4 类 | 3/6/7/10 |
| `/api/Admin/Reports/Details`（`export=csv`） | GET | `ViewReports` | 变更：归档段真查询 + `Coverage.Notice` 真实值 + 跨卷合并 + >3 卷 400 | 5 |
| `/api/Admin/overview` | GET | 不动 | 不动（读 L3，CrossDay 两列随 L3 行） | — |

## 附录 B：新增错误码 / Reason / Notice

| 类型 | 值 | HTTP | 说明 |
|---|---|---|---|
| ErrorCode（新） | `ARCHIVE_VOLUME_MISSING` | 409 | 归档卷行不存在 / 文件丢 / `Deleted`；`Reason=Volume:{month}` |
| ErrorCode（新） | `ARCHIVE_VOLUME_CORRUPTED` | 409 | `Status=Corrupted` / 打不开 / integrity/checksum 失败；`Reason=Volume:{month}` |
| ErrorCode（新） | `ARCHIVE_SCHEMA_UNSUPPORTED` | 409 | 卷 `SchemaVersion > Current` |
| Reason（`400 VALIDATION_FAILED`） | `ArchiveDisabled` · `ArchiveVolumesExceeded` · `PosOrderNoRequired` · `PosOrderNoTooLong` · `InvalidMonth` · `InvalidFrom` · `InvalidTo` · `InvalidDateRange` · `InvalidStatus` · `InvalidYear` · `InvalidFormat` · `RangeNotArchived` · `InvalidPage` · `InvalidPageSize` · `PageTooDeep` · `QueryConditionRequired` · `InvalidKind` · `InvalidAction` · `InvalidResult` · `InvalidProcessStatus` · `DateRangeTooLarge` · `InvalidMode` · `DetailIdsRequired` · `DetailIdsTooMany` · `DetailNotClosed:{id}` · `CannotResolveStage:{id}` · `ResumedByTooLong` · `LogRetentionDaysTooSmall`(未来配置端点) | 400 | 与既有 `VALIDATION_FAILED` + `Reason` 风格一致 |
| `Coverage.Notice` | `ArchiveUnavailable`（既有）· `ArchiveVolumeMissing`（既有占位，本期激活）· `ArchiveVolumeCorrupted`（既有占位，本期激活） | 200 | `ReportCoverageDto.Notice` 字符串，不改枚举 |
| 维护/告警码（日志 + selfcheck） | `ARCHIVE_ROW_MISMATCH` · `ARCHIVE_WRITE_FAILED` · `ARCHIVE_CHECKSUM_FAILED` · `ARCHIVE_LATE_ROWS` · `LOG_RETENTION_DAYS_CLAMPED` · `DB_RECOVERY_MODE_CHANGED` · `DB_LOG_GROWING` · `CrossDayModeInvalid` | — | 只进日志/selfcheck，不入 ErrorCode 表 |

## 附录 C：配置键汇总

| 键 | 缺省 | 说明 |
|---|---|---|
| `Kds:ArchivePath` | `<主库目录>/archive` | 卷根（`KdsApiOptions.ArchiveRootPath`） |
| `Kds:Archive:BatchSize` | 200 | 每批订单数 |
| `Kds:Archive:MaxBatchesPerTick` | 50 | 每拍最多批数 |
| `Kds:Archive:VacuumOnSeal` | true | 封卷 VACUUM |
| `Kds:Maintenance:ScanSeconds` | 60 | 维护宿主拍周期 |
| `Kds:Maintenance:RetrySeconds` | 300 | 在制闸/失败后重试间隔 |
| `Kds:Maintenance:MaxStepSeconds` | 600 | 单阶段超时（PRD §13.9.4） |
| `StoreConfig.*`（既有，本次接入生效） | — | `BusinessDayStartHour / FirstBusinessDate / CrossDayHandleMode / CrossDayAutoCloseDays / CrossDayPromptOnSwitch / OrderRetentionDays / OrderHeaderRetentionDays / ArchiveEnabled / LogRetentionDays / LogMaxTotalMb / LogCompressAfterDays / CrashLogRetentionDays / MaintenanceWindowStartMinute / AutoCleanupEnabled / DbSizeWarnMb / DbLogWarnMb / SqlServerRecoveryMode` |

## 附录 D：测试命令（AGENTS.md 测试先行）

```bash
dotnet build Kds.sln -c Release
dotnet test Kds.sln -c Release            # 后端 6 工程全量（默认 bin 目录，勿用 --artifacts-path）
dotnet test tests/Kds.Core.Tests -c Release --filter "FullyQualifiedName~Archive|FullyQualifiedName~BusinessDay"
dotnet test tests/Kds.Api.Tests -c Release --filter "FullyQualifiedName~Archive|FullyQualifiedName~CrossDay|FullyQualifiedName~Logs|FullyQualifiedName~Diagnostics|FullyQualifiedName~Maintenance"
npm test --prefix tests/web              # 若含卡 12 前端改动
```


