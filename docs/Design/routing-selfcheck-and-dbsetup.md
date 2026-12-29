# 路由自检 / 打印自检 / 语言包自检 统一健康检查 + DB 初始化向导（connection.json + Kds.DbSetup）架构方案

> **卡**：t_4a9f0a31（architect 架构方案卡）· **分支** `wt/t_4a9f0a31`（基线 `main 23bb602`）
> **产出**：本文件。**本卡只出方案 + 接口契约 + 边界用例**，不改 `src/`、`docs/Prd/`、两份 DDL、`schema/`、`docs/ProtoType/`、语言包 JSON；实施由 PM 拆卡后按本文执行。
> **输入真值顺序**（冲突时按此裁决）：卡面「已落地（不要重做、不要推翻）」→ 本方案 §1 口径裁决 → PRD `KDS-03 §2.11`、`KDS-08 §10.5/§10.6/§10.8`、`KDS-09 §11.7`、`KDS-10 §13.10/§16.7`、`KDS-12 §16.7`、`KDS-实施检查表 §5`、`KDS-UI清单 §4.12/§4.13/§5.1` → 已合并代码（见下）。
> **代码现状（已核对 2026-12-29 / main `23bb602`）**：
> - **路由**：`Kds.Core/Engine/StationMatcher.cs`（`BelongsTo` / `Match` / `ResolveCurrentStation`，D1 唯一口径）、`Kds.Core/Engine/RowVisibility.cs`（三维可见性）、`Kds.Core/Engine/EffectiveStages.cs`（`EffectiveStages.Resolve`）、`Kds.Core/Reference/ScreenScope.cs`、`Kds.Core/StagePathParser.cs`（`Resolve` 已实现 `Workflow(Item) > Workflow(Type) > DishType.DefaultStagePath > 默认` 的签名，但入口未接 Workflow，见 C3）、`Kds.Core/Reference/StagePathSnapshot.cs`。`SnapshotLoader` 已建 `ServedStages`（enabled 屏 × `VisibleStages` × `StationIds`），`MasterSnapshot.IsServed` 即该集合。**零 `Routing` 端点**（`grep Routing` 仅 `Microsoft.AspNetCore.Routing`）。
> - **统一健康检查**：`GET /api/Admin/Health/SelfCheck`（`VoiceEndpoints.cs:203`，`RequireAdminSession`）现有 5 类 `Voice / Archive / Logs / Database / CrossDay`，模型 `HealthSelfCheckResponse{CheckedAt, Categories[{Category, Errors, Warnings, Items[{Code, Level, Category, Detail}]}]}`；每类独立 try-catch（失败出 1 条 Error 不拖垮响应）。`DiagnosticsPackageService.BuildHealthAsync`（`Diagnostics/DiagnosticsPackageService.cs:261`）**自建一份**同名 5 类，与端点同构但两份实现（C11）。`Health/SelfCheck/Report` 未实现。
> - **打印**：`src/Kds.Printing/`（`Templates/` `Layout/` `Rendering/` `Queue/PrintJobFactory.cs` `Rules/` `Snapshot/` `Fonts/`）+ `PrintTaskSink` 已 merge（入队侧）；`PrintRule/PrintTemplate/PrinterConfig/PrintJob` 四表 + 种子 3 模板已建；`PrintRuleSaveValidator` 在。**`/api/Admin/Print/*` 端点未实现**（`grep "/api/Admin/Print"` 0 命中）→ 打印自检服务按 `PrintJob` 表 + 既有实体 + `Kds.Printing` 渲染器实现，**不依赖**尚未实现的打印端点（试打端点边界见 §6.4）。
> - **语言包**：`docs/Design/lang/{zh-CN,zh-TW,en-US}.json` 各 1099 键、无空值、无 >200 字符长值（2026-12-29 实测）；`Kds.Api.csproj` 已把 3 份随输出复制到 `lang/`；`AdminReportService` 内有一份私有语言包目录探测（`FindDirectory`，C12），无共享服务；`ScreenLangPack` 表 + 实体已建；**零运行期语言包自检**。
> - **配置/连接**：`KdsApiOptions.FromConfiguration`（`Configuration/KdsApiOptions.cs`）只认 `appsettings.json` + 站点 `<DataRoot>\config\kds.json` + `KDS_*` 环境变量 + 命令行；`Kds:Provider=SqlServer` 且无 `ConnectionStrings:Kds` 时 `BuildDefaultConnectionString` 直接抛（`KdsApiOptions.cs:287-292`）。`KdsRuntimeProfile`：Service 数据根 `%ProgramData%\Kds`，Console 数据根 = exe 目录；两者均导出 `DataRoot`。**无任何代码读/写 `connection.json`**，无 DPAPI LocalMachine、无 ACL、无 `POST /api/Admin/Setup/*`（`grep "Setup/" src` 0 命中）。
> - **DPAPI**：`src/Kds.App/Core/DeviceKeyProtection.cs` 是 **CurrentUser**（`CryptProtectUiForbidden`，无 `LOCAL_MACHINE`），本卡 DB 密码要 **LocalMachine**，作用域不同不可复用（参考 Win32 写法，另建共享实现）。
> - **诊断**：`DiagnosticsRedaction`（正则 + 已知值脱敏）、`DiagnosticsPackageService` 已排除 `connection.json`。
> - **Kds.App**：WPF+WebView2 壳，**不引用** Core/Workflow/Infrastructure/Api（`Kds.App.csproj`）。**无 `Kds.DbSetup` 工程**（`Kds.sln` 无）。
> - **权限**：`AdminPermission` 11 项（`ConfigEdit` / `DbAdmin` / `DiagnosticsExport` / `ViewReports` / …）；`AdminAuthMiddleware` 全局接管 `/api/Admin/*`（缺 `AdminEndpointPolicy` 不校验）。
> **范围**：① 路由自检 10 项 + 品项可见性追溯 + 路由矩阵/总表 + CSV 导出；② 打印自检 7 项（含 print-subsystem 已设计扩展项）+ 语言包自检 9 项并入统一 Health 模型（5 → 8 类）；③ `connection.json`（DPAPI LocalMachine + ACL + 优先级链 + 降级）+ `Kds.DbSetup.exe`（五步 + 12 项检测 + 自动建库/迁移/种子 + 服务启停）+ `POST /api/Admin/Setup/TestDb`；④ `Health/SelfCheck/Report`（CSV）与 `ConfigSnapshot` 导出。**不做**：`POST /api/Admin/Backup|Restore`（B-20/B-21 另阶段）、云端上报 §14.2（V2）、装店 SOP 文档本体、管理端“首次初始化向导 B-02”网页（§13.12，另卡）、ConfigSnapshot **导入**（结论见 §9）、SQLite↔SQL Server 数据迁移向导（§11.10）。

---

## 0. 方案摘要

1. **路由自检 10 项 = PRD 03 §2.11.2 原样 10 项**（含 v7.9 `TABLE_NO_SCREEN` 与 V1.1 分屏 `PANE_STATION_OVERLAP` / `PANE_COVERAGE_GAP`），级别按 **致命/高 → `Error`，中 → `Warn`，低 → `Info`** 映射进统一模型（`Error|Warn|Info`）。**不做** `ROLE_MISMATCH`（v7.7 已删）、“逐屏桌台反向检查”（v7.9 明确不加）、“同档口多屏告警”（广播模式正常态）、V1.1 分屏栏数校验（保存期校验，V1 `PaneLayout` 恒 `Single` → 两项恒通过）。
2. **唯一路由解析器（禁止两套口径）**：在 `Kds.Core` 新增纯函数 `Kds.Core/Routing/RouteResolver.cs`（`ResolveItem` / `ResolveStationHit` / `ResolveStage` / `BuildMatrixCell`），**内部只调用**已落地的 `StationMatcher.BelongsTo/Match`、`EffectiveStages.Resolve`、`StagePathParser.Normalize`、`RowVisibility` 语义，**不新写判定**。`Trace` / `Matrix` / `SelfCheck` / 配置保存后的前端自检**四处全部调它**；打印/语言包不复用它。
3. **路由缓存 `RoutingSnapshot`（Master 内存，管理员按需读，非热路径）**：来源 = `MasterSnapshot`（屏/档口/品项/桌台，0 查库）+ 每次重建 2 条批量读（`DishType`、`TerminalPane`），按 `MasterSnapshot.ConfigRevision`（新增，只在 `Load` 时 +1，不在 `UpdateLine`）**懒重建 + 单飞**；2000 品项 × 50 档口 × 50 屏纯内存 ≤ 500ms（SLA），查询只读缓存 ≤ 5ms，**0 次 DB 查询**。自检/矩阵/追溯共用同一份缓存。
4. **`GET /api/Admin/Routing/SelfCheck`** 返回**逐问题实例**明细（`Items[{Code,Level,Category,Message,Impact{ItemCount,ScreenCount,TableCount},Refs[]}]`），每 Code 最多 50 条 + `TotalCount` + `Truncated`；**统一 Health 里每 Code 只出 1 条汇总项**（`Detail` = 说人话的摘要：数量 + 前 20 个对象名 + “等 N 项”），使健康页每类最多 10 / 7 / 9 行。权限：`RequireAdminSession`（只读）。
5. **`GET /api/Admin/Routing/Trace?itemCode=|itemUid=`** 按 PRD 03 §2.11.1 输出（`StagePath` / `Stages[{Stage, MatchedStations[{…, MatchedBy}], ExcludedStations[], ReceivingScreens[{…, TableScope}], Warnings[]}]`），`MatchedBy ∈ {TypeInclude, ItemInclude}`、排除原因 `TypeIncludeExclude`、`TableScope = "All"` 或桌号逗号串（+ 结构化 `TableScopeTables[]` / `TableScopeAreas[]` 兼容 v7.11 区域列）。未知 `itemCode` → **新增 `ITEM_NOT_FOUND` 404**；单次只查 1 个品项（`ItemCodeRequired` / `ItemKeyAmbiguous`）。
6. **`GET /api/Admin/Routing/Matrix`** 四态 `Active / Skipped / None / ActiveNoScreen` 按 PRD 03 §2.11.4 伪码（`Served` = 存在启用屏绑定该档口且该屏有效可见工序含该阶段），`onlyAbnormal` = 无档口 / 同工序多档口 / ActiveNoScreen / Skipped / 沽清；默认排序「异常严重度 → 品类 → 品项名」，`sort=code` 可切；分页默认 50（1..200）。**`Matrix/Export`** 流式 CSV（UTF-8 BOM + CRLF + 每 100 行 flush），列 = 品项编码/名称/品类/工序路径/异常 + 每档口一列（`● ◐ ○ ●!`）；**上限 2000 品项、50 档口**，超限 `400 VALIDATION_FAILED`（`ExportTooLarge` / `StationCountExceeded`），不一次性拼串、不 OOM。
7. **打印自检 7 项（§16.7）**：`PRINTER_UNREACHABLE`(E) / `PRINTER_NO_EXECUTOR`(E) / `RULE_WITHOUT_PRINTER`(E) / `TEMPLATE_RENDER_FAIL`(E) / `ENCODING_MISMATCH`(W) / `QUEUE_BACKLOG`(W, >50) / `DEAD_LETTER`(W, >0)；连通性只做 **TCP connect + close（1.5s 超时、并发 4、整批 10s 截止、结果缓存 30s）**，**绝不打纸**；`POST /api/Admin/Print/Printers/{id}/Test` 仅用户点击触发，自检**永不调用**。print-subsystem 已设计的 6 个扩展项（`RULE_WITHOUT_TEMPLATE` / `TEMPLATE_NODE_UNSUPPORTED` / `FONT_MISSING` / `FONT_LANG_UNSUPPORTED` / `RENDER_MODE_DOWNGRADED` / `SECONDARY_LANG_MISSING`）并入同一 `Printing` 类（不新增品类）。Category 名定 **`Printing`**（PRD 09 §11.7.4 与卡面；print-subsystem.md §9.6 的 `Print` 以本方案为准，C6）。
8. **语言包自检 9 项（§11.7.2）**：`I18N_BASE_MISSING_KEY`(E) / `I18N_TARGET_MISSING_KEY`(W) / `I18N_EXTRA_KEY`(W) / `I18N_EMPTY_VALUE`(W) / `I18N_PLACEHOLDER_MISMATCH`(E) / `I18N_PACK_PARSE_FAIL`(E) / `I18N_LANG_NOT_WHITELISTED`(W) / `I18N_OVERRIDE_INVALID`(W) / `I18N_VALUE_TOO_LONG`(I)。**基准语言固定 `zh-CN`**（不随 `StoreConfig.MainLang` 变）；三份包由新的单例 `LanguagePackCatalog` 读（`<exe>\lang\` → 向上探 `docs/Design/lang`，首读缓存，失效可重载）；**不抛异常**；每 (Code, Lang) 截断 20 条 + `TotalCount`；启动跑一次写 `OperationLog(Action="I18nSelfCheck")`，绝不阻塞启动；占位符不匹配的 key 运行期强制回退基准。**不新增“同值未译”第 10 项**（PRD 11.7.2 九项无此项，C8）。
9. **统一 Health：类别 5 → 8，顺序固定** `Voice, Archive, Logs, Database, CrossDay, Routing, Printing, I18n`（新 3 类追加在尾部，既有数组断言只改尾部）。抽 **`HealthSelfCheckAggregator`** 作为唯一实现，`/api/Admin/Health/SelfCheck` 与 `DiagnosticsPackageService.health.json` 共用（消除现有两份自建，C11）；每类独立 try-catch。`HealthSelfCheckItemDto` 尾部**加可选 `Action`（默认 null）** 供前端「去修复」跳转（additive，不破既有构造）。**`Health/SelfCheck/Report` 本期做 CSV**（`format=csv`，UTF-8 BOM、流式），**PDF 不做**（`format=pdf` → `400 VALIDATION_FAILED Reason=InvalidFormat`）。
10. **G1/G2/G3 与 ConfigSnapshot**：**G1 本期做**（`SelfCheckGateTests`：语言包 9 项严格 0 Error/0 Warn + 打印 3 种子模板样例渲染 0 Error）；**G2 本期做**（仓库内 `docs/Design/reference/ConfigSnapshot.reference.json` 参考快照跑路由自检 0 Error 的测试）；**G3 留给装店 SOP**（本方案只交付能力：Health 页 + CSV 报告 + 签收）；`ConfigSnapshot` **只做导出**（`GET /api/Admin/Config/Snapshot/Export`，剔除 `DeviceKey` / 口令 / `HqStoreToken`），**导入本期不做**（冲突策略/覆盖回滚风险，非 G3 必需）。
11. **`connection.json`**：位置统一 `<DataRoot>\connection.json`（Service = `%ProgramData%\Kds\connection.json`；Console = `<exe>\connection.json`；可 `Kds:ConnectionFile` 覆盖，测试用）。密码 **DPAPI `LocalMachine`**（`CRYPTPROTECT_LOCAL_MACHINE|CRYPTPROTECT_UI_FORBIDDEN` + 固定 entropy，Base64 存 `passwordProtected`）；ACL = `Administrators:F` + `SYSTEM:F` + `NT SERVICE\KdsMaster:R`（继承关闭）。**优先级链：`KDS_DB_CONNECTION` 环境变量（= SQL Server 连接串，出现即强制 `SqlServer` + 忽略文件）> `connection.json` > `appsettings`/`kds.json` 的 `ConnectionStrings:Kds` + `Kds:Provider` > 默认 SQLite `<DataRoot>\data\kds.db`**。**降级矩阵**：文件缺失/坏 JSON/解密失败/不可读 → **Console 宽松**（记 Error 日志 + 回落到 SQLite 默认 + `Health.Database` 出 `DbConnectionFileInvalid` Error）／**Service 严格**（拒绝启动：CrashLogger + EventLog + 退出码 1，中文提示“请运行 Kds.DbSetup.exe 重新配置”）；`Provider=SqlServer` 却无任何连接串时两种 profile 都拒绝启动（现状保留）。**运行期只读，改配置必须停服 + 重启生效**（不挂 FileWatcher）。
12. **`Kds.DbSetup.exe`**：新工程 `src/Kds.DbSetup`（**WPF**，`net10.0-windows10.0.17763.0`，WinExe，x64，self-contained 单文件，`requireAdministrator`），**只引用 `Kds.Infrastructure`**（不引 `Kds.Api`/`Kds.App`）；**检测/建库/连接文件三份代码只写一份**在 `src/Kds.Infrastructure/Setup/`（`DbProbeService` 12 项 / `DbBootstrapService` 6 步 / `ConnectionFileStore` + `DbConnectionProtection`），`Kds.Api` 的 `POST /api/Admin/Setup/TestDb` 与 DbSetup 共用 `DbProbeService`。五步状态机 `SelectProvider → Params → Detect → InitMode → Execute → Done|Failed`，仅 **Step5 成功**才写 `connection.json`，Step5 不可回退；失败**绝不 DROP**，重跑逐项幂等；执行前停 `KdsMaster`、成功后启；**12 项检测超时 3s、Error 阻断(1/2/3/5/7)、Warn 不阻断需勾选(4/8/9/10/11/12)**；自动建库六步固定序（建库→SIMPLE→日志上限→RCSI→迁移→种子），建完反向复检期望 `SIMPLE + RCSI=1` 并落 `<DataRoot>\logs\setup\db-setup-*.log`。**零新表零新列**（本阶段不加 DDL / EF 迁移）。

---

## 1. 现状核对与口径裁决（本方案一次收口）

| # | 现状（出处） | 冲突 / 缺口 | 本方案裁决 |
|---|---|---|---|
| **C1** | PRD 03 §2.11.2 用「致命 / 高 / 中 / 低」4 级；统一健康模型是 `Error / Warn / Info` 3 级（`HealthSelfCheckItemDto.Level`，已落地） | 4 级 → 3 级映射未定 | **致命→`Error`、高→`Error`、中→`Warn`、低→`Info`**；门禁口径不变（G3「Error = 0；Warn 登记签收」）。每项 Code 级别写死见 §3.3 |
| **C2** | PRD 03 §2.11.2 表把 `STAGE_NO_STATION` 写「致命」；`KDS-实施检查表 §5.A` 写「高」 | 两份文档级别不一致 | 以 03 §2.11.2 为准 → `Error`（实施检查表文案卡由 PM 同步，本卡不改 PRD） |
| **C3** | 入口解析 `StagePath` 实际只读 `DishType.DefaultStagePath ?? "Prep,Cook,Expo"`（`PosEventService.cs:5869`），**不读 `Workflow` 表**；而 `StagePathParser.Resolve` 签名含 `Workflow(Item) > Workflow(Type) > DishType.DefaultStagePath` 三级，且 `SeedData` 给 5 个品类种了 `Workflow(Scope=Type, StagePath='Prep,Cook,Expo')`；既有用例 `OrderDoneReceiptTests` 只改 `DishType.DefaultStagePath='Prep'` 并期望生效 | 若自检/矩阵按 PRD 全优先级（`Workflow(Type)` 顶在 `DishType.DefaultStagePath` 上）算，会与**运行时实际**不一致（种子 `Workflow(Type)` 恒 `Prep,Cook,Expo` 会把改过的 `DishType.DefaultStagePath` 顶掉）；若自检只按入口口径，又与 PRD §9.11 字面不一致 | **本期同源 = 入口实际口径**：`EffectiveStagePath(item) = StagePathParser.Normalize(DishType.DefaultStagePath ?? "Prep,Cook,Expo")`（`Workflow` 不参与）。由 `RouteResolver` 统一产出 `StagePathSource="DishTypeDefault"`。**`Workflow(Item)/(Type)` 接线是既有缺口**（同源修复点 = `RouteResolver` + `PosEventService:5869` 共用同一纯函数；接线时自检自动跟随）。请 PM 另卡处理，不阻塞本卡 |
| **C4** | PRD 03 §2.11.2 `MULTI_STATION_SAME_STAGE` 写「同一品项命中 >1 个档口，且这些档口被**同一工序的屏**同时覆盖（综合屏除外）」；「被同一工序的屏」可读作「同一块屏」或「同一工序的屏集合」 | 两种读法在“两块不同屏各绑一个档口、可见同一工序”时结论相反（多屏广播模式下该场景确实重复出品） | **按集合读法（更严，覆盖 PRD 2.11 开头结论「同阶段多档口 → 重复出品」）**：对 `st ∈ StagePath(i)`，取 `S_st = { s ∈ MatchedStations(i) \| ∃ 启用屏 t：t.Type ≠ Composite ∧ st ∈ EffectiveStages(t) ∧ s ∈ StationIds(t) }`，若 `\|S_st\| ≥ 2` → 报 `MULTI_STATION_SAME_STAGE`（`Refs` 给 `st` + 参与档口）。综合屏（`TerminalType.Composite`）**不参与** `S_st` 计算。同档口多屏（`\|S_st\|=1`）**永不上报**（广播正常态） |
| **C5** | `ROLE_NO_SCREEN` 在 v7.7 后半句定为「某品项在某工序没有任何**可见该工序、且绑定其命中档口**的启用屏」；同时 PRD 2.11.2 表头仍叫 `ROLE_NO_SCREEN`（历史名） | 名字与判定不符 | **保 Code 不变（只增不改）**，判定用 v7.7 新口径：对启用品项 i、`st ∈ StagePath(i)`：`∃ s ∈ MatchedStations(i), ∃ 启用屏 t：st ∈ EffectiveStages(t) ∧ s ∈ StationIds(t)` 不成立 → 该工序无屏。**不因 `StationIds` 空而误报**（空档口屏由 `SCREEN_NO_STATION` 管） |
| **C6** | `print-subsystem.md §9.6 / A12` 写 `Category:"Print"`；PRD 09 §11.7.4 与卡面写 `Printing` | 类别名不一致 | **统一 `Category = "Printing"`**（PRD 09 + 卡面）；`/api/Admin/Print/SelfCheck` 的响应 `Category` 同样填 `Printing`。print-subsystem.md 由 PM 后续同步 |
| **C7** | 打印子系统**端点未实现**（`/api/Admin/Print/*` 0 命中），但 `PrintRule/PrintTemplate/PrinterConfig/PrintJob` 表、实体、`Kds.Printing` 渲染器、`PrintTaskSink` 已在 | 打印自检是否等端点卡 | **不等**：`PrintSelfCheckService` 只读 4 张表 + 调 `Kds.Printing` 渲染器（内置样例数据）+ TCP 探测；不依赖任何 `/api/Admin/Print/*` 端点。`POST /api/Admin/Print/Printers/{id}/Test` 的存在性与行为归打印端点实现卡，自检不调用 |
| **C8** | 卡面列语言包检查项时提到「同值未译」；PRD 09 §11.7.2 九项表**没有**这一项 | 是否加第 10 项 | **不加**：`zh-TW`/`en-US` 值与 `zh-CN` 相同（`KDS`、`OK`、`%`）是正常值，做成检查必然误报。如 PM 要坚持，作为 `Info` 扩展（`I18N_SAME_AS_BASE`）留 Q1，不挤占 9 项 |
| **C9** | PRD 09 §11.7.2 第 1 项「基准语言缺 key：basePack 缺某 key（被其他语言引用）→ Error」与第 3 项「多余 key：targetPack 有、basePack 没有 → Warn」**同一条件（key ∉ base 且 key ∈ target）**、级别不同 | 9 项无法同时成立 | **按“是否多语言共识”切分**：`key ∉ base` 时——若 ≥2 个 target 包都有该 key → `I18N_BASE_MISSING_KEY`(Error，Lang=`zh-CN`)；若仅 1 个 target 包有 → `I18N_EXTRA_KEY`(Warn，Lang=该 target)。确定性、无重叠 |
| **C10** | PRD 09 §11.7.1 伪代码 `basePack = LoadLang(StoreConfig.MainLang)`（基准随主语言漂移）；§11.7.2/§11.7.4 与 `TemplateVocabulary.BaseLang` 都是 `zh-CN` | 基准语言二义 | **基准固定 `zh-CN`**（语言包 base = `zh-CN.json`；`StoreConfig.MainLang` 只影响归集/展示名，不影响 key 基准）。`TemplateVocabulary.BaseLang` 同值 |
| **C11** | `Health/SelfCheck` 与 `DiagnosticsPackageService.BuildHealthAsync` **各建一份** 5 类；新增 3 类会产生两处漂移 | 双份实现 | 抽 `Kds.Api/Health/HealthSelfCheckAggregator`（scoped，注入各 `*SelfCheckService`）为**唯一**实现；两端点都调它。`DiagnosticsApiTests` 现有「health.json 与 live 同构」断言天然保住口径 |
| **C12** | `AdminReportService` 内有私有 `LanguagePackDirectory.FindDirectory()`（`<exe>\lang` → 向上探 8 层 `docs/Design/lang`） | 语言包目录探测要第二份 | 抽共享单例 **`Kds.Infrastructure/I18n/LanguagePackCatalog`**（同一探测顺序 + 读文件 + 缓存 + 重载），`AdminReportService` 与 `I18nSelfCheckService` 共用（C12 改造只换内部调用，不改行为） |
| **C13** | `TerminalConfig` v7.11 已加 `TableAreaIds`（`RowVisibility` 并集语义）；PRD 03 §2.11.1/§2.11.5 只写 `TableIds` | 追溯 `TableScope` 与 `TABLE_NO_SCREEN` 是否含区域列 | **含**：`TABLE_NO_SCREEN` 的“被覆盖”= `t.TableIds` 空且 `t.TableAreaIds` 空（全店） ∨ `table.Uid ∈ t.TableIds` ∨ `Normalize(table.AreaName) ∈ t.TableAreaIds`（序数忽略大小写，与 `RowVisibility` 同口径）；`Trace.TableScope` 同时输出桌号串与区域数组（§4.3） |
| **C14** | `MasterSnapshot.Revision` 每次 `UpdateLine` 也 +1（行级数据变化）；路由/矩阵只依赖**配置** | 用 `Revision` 判路由缓存失效会被订单刷爆 | `MasterSnapshot` 新增 `ConfigRevision`（只在 `Load` 时 +1）；`RoutingCache` 以它做失效判据，**懒重建**（只在 `Routing/*` 请求或 `Health/SelfCheck` 时） |
| **C15** | PRD 03 §2.11.2 执行时机①「保存配置后自动跑一次 → 有致命或高危项则**阻止保存或强提示**」；现有写端点统一返回 `AdminWriteResponse<T>{ErrorCode,Item}` 且被大量既有测试断言 | 服务端硬阻断会破既有写端点契约 | **选“强提示”**：服务端写端点**不阻断**；前端保存成功后立即 `GET /api/Admin/Routing/SelfCheck`，有 `Error` 项弹强提示（列出问题 + 【去修复】），不自动回滚已保存配置。硬阻断留后续（需改各写响应 DTO） |
| **C16** | `KdsApiOptions` 在 `Provider=SqlServer` 无连接串时抛 `InvalidOperationException`（`BuildDefaultConnectionString`）；测试直接 `new KdsApiOptions{ConnectionString=...}` 绕过 | 加 `connection.json` 解析后要保证测试构造路径不变 | `FromConfiguration` 内新增连接解析（`ConnectionFileResolver`），**不改变** `new KdsApiOptions` 测试路径；`KdsApiOptions` 尾部**加可选字段**（`ConnectionSource` / `ConnectionFileStatus` / `ConnectionFilePath`，带默认值） |
| **C17** | PRD 10 §13.10.2 自动建库脚本写死日志逻辑名 `NAME = N'Kds_S001_log'`；实际逻辑名可能不是 `<db>_log`（重名/自定义） | 硬编码逻辑名会 `MODIFY FILE` 失败 | 先查 `SELECT name FROM sys.master_files WHERE database_id = DB_ID(@db) AND type = 1` 取真实逻辑名，再 `ALTER DATABASE [db] MODIFY FILE (NAME = N'<logical>', MAXSIZE = 4096MB, FILEGROWTH = 512MB)`（实现用 `QUOTENAME` 拼接，库名先过 `^[A-Za-z_][A-Za-z0-9_]{0,63}$` 校验） |
| **C18** | PRD 10 §13.10.3 第 5 项判据 `HAS_PERMS_BY_NAME(NULL,NULL,'CREATE ANY DATABASE')=1` 或 `IS_SRVROLEMEMBER('dbcreator')=1`；部分实例给的是 `CREATE ANY DATABASE` 服务器权限而非 `dbcreator` 角色；第 7 项「库内权限」`db_owner` | 判据取并集 | 第 5 项 = `CAST(IS_SRVROLEMEMBER('dbcreator') AS int)=1 OR CAST(HAS_PERMS_BY_NAME(NULL,NULL,'CREATE ANY DATABASE') AS int)=1`（用 `sysadmin` 兜底也算有：`IS_SRVROLEMEMBER('sysadmin')=1` 同样通过）。第 7 项 = 目标库内 `IS_MEMBER('db_owner')=1 OR HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','CREATE TABLE')=1` |

---

## 2. 关键决策总表

| # | 决策 | 选型 | 为什么不选另一个 |
|---|---|---|---|
| **D1** | 路由判定的唯一实现 | `Kds.Core/Routing/RouteResolver.cs`（纯函数，0 IO，不抛异常）：`MatchStations(rule, item) → StationMatch(StationId, MatchedBy)`、`ResolveStage(stage, matched, screens, tableScope)`、`ResolveItem(item, stagePath, stations, screens)`、`BuildCell(item, station, servedStages)`。内部直接调 `StationMatcher.BelongsTo` / `EffectiveStages.Resolve` / `StagePathParser.Normalize` | 在 `Kds.Api` 另写一份「扫描版判定」：Trace/Matrix/SelfCheck 三处日期一长必漂移（PRD §2.11.4 明文禁止）；把判定塞进 Api 则 Core 测试测不到 |
| **D2** | 路由自检数据源 | **Master 内存 `RoutingSnapshot` 缓存**（`MasterSnapshot` + 2 条批量读：`DishType`、`TerminalPane`），按 `ConfigRevision` 懒重建、单飞（`SemaphoreSlim(1,1)`）；查询 0 查库 | 每次请求直查库全量扫（2000×50×50）：慢、抢写锁、踩“查库”噪音；在 `BumpPolicy` 热路径里算：违反红线 1 |
| **D3** | 路由自检「级别」粒度与聚合 | 专用端点出**逐实例**明细（每 Code ≤ 50 条）；统一 Health 每 Code **只出 1 条汇总**（`Detail` 说人话） | Health 出 2000 条：前端卡死、与既有 5 类「每类 1~5 行」的形态不一致 |
| **D4** | 段/级别映射 | 致命/高→`Error`；中→`Warn`；低→`Info`（C1） | 新增第 4 级 `Fatal`：改统一模型会破现有 `Level ∈ {Error,Warn,Info}` 断言与前端 |
| **D5** | 追溯未知品项错误码 | **新增 `ITEM_NOT_FOUND`（404，`Reason=ItemNotFound:{code}`）**；入参缺失/歧义用 `400 VALIDATION_FAILED`（`Reason=ItemKeyRequired` / `ItemKeyAmbiguous` / `ItemCodeTooLong`） | 复用 `DETAIL_NOT_FOUND`/`ORDER_NOT_FOUND`：语义不对，前端无法分流；只用 `VALIDATION_FAILED`：404 语义丢失 |
| **D6** | 矩阵四态里「工序」维度 | `Served = { st ∈ StagePath(i) \| ∃ 启用屏 t：station ∈ t.StationIds ∧ st ∈ EffectiveStages(t) }`；`Hit ∧ Served=Path → Active`；`Hit ∧ ∅⊂Served⊊Path → Skipped`；`Hit ∧ Served=∅ → ActiveNoScreen`；`!Hit → None` | 把综合屏也当承接：综合屏不产出工序动作，会把 `ActiveNoScreen` 误判成 `Active`（PRD 2.11 表「综合屏除外」同理；综合屏参与 `Served` 仅当其可见工序已由引擎判定——**本方案取“任何启用屏（含综合屏）”——但综合屏默认可见全集**，见 §5.1 注） |
| **D7** | 矩阵/导出上限与流式 | 导出上限 **2000 品项 / 50 档口**（超 → 400）；响应 `text/csv; charset=utf-8` + BOM + CRLF，**逐行写 `Response.Body` 每 100 行 `FlushAsync`**，不建整串、不建中间大表 | 一次性 `StringBuilder` 拼 2000×50：单请求 ~2MB 且峰值内存翻倍；无上限：客户导错筛选一次 OOM |
| **D8** | 打印自检连通性探测 | 只做 **TCP connect + close**（`Socket.ConnectAsync` + 1.5s 超时 + 立即 Dispose），禁发任何字节；并发 4，整批 10s 截止；结果按打印机缓存 **30s**（`Kds:Printing:ProbeCacheSeconds`），打印机配置写时失效 | 调 `POST /Printers/{id}/Test` 或发 ESC/POS 初始化：会真出纸（半夜自检吐纸）；不设截止：50 台离线打印机 × 3s 串行 150s 拖死健康页 |
| **D9** | 打印自检试打边界 | 自检**永不**调用 `POST /api/Admin/Print/Printers/{id}/Test`；该端点仅管理端按钮触发，写 `PrintJob(Trigger="Test")` 真打印，归打印端点卡；自检 `Detail` 里可提示「可点【试打】」 | 自检里带试打：每次打开健康页吐纸、且需要 `ConfigEdit` 写库副作用（GET 不应有写副作用） |
| **D10** | 打印自检 `TEMPLATE_RENDER_FAIL` 的数据 | 用**内置样例数据**（与 print-subsystem §G1 同一套样例）在内存跑 `LayoutEngine`/`BitmapRenderer`（不写盘、不发送），只对「`IsDefault=true` 或被启用 `PrintRule` 引用的」模板渲染 | 只查 `BodyJson` 是否合法 JSON：渲染期才暴露的字体/宽度/折行异常漏检（正是 G1 要抓的） |
| **D11** | 语言包读取 | 单例 `LanguagePackCatalog`（首次读 + 内存缓存 + 显式 `Reload()`），探测顺序 `<exe>\lang\{lang}.json` → 向上 8 层 `docs/Design/lang\{lang}.json` | 每次自检读 3 文件：IO 抖动、且与 `AdminReportService` 的探测两套 |
| **D12** | 语言包自检失败策略 | 任何异常都被捕获记 `I18N_PACK_PARSE_FAIL`(Error)，**绝不抛出**；`base` 包加载失败 → 只报该 Error，跳过后续 8 项（不连环误报） | 抛异常：`Health/SelfCheck` 需要外层兜底，且启动阶段可能挂进程（PRD 11.7.3 禁止） |
| **D13** | Health 类别顺序 | 固定 8 类：`Voice, Archive, Logs, Database, CrossDay, Routing, Printing, I18n`（常量数组 `HealthSelfCheckAggregator.CategoryOrder`） | 把 Routing 插到中间：既有 4 处数组断言（`CrossDayTests` 等）无谓 churn，且前端按顺序分组渲染一次定型 |
| **D14** | Health 条目 DTO | `HealthSelfCheckItemDto` 尾部加 `string? Action = null`（闭集见 §8.5），其余 4 字段不动 | 新 DTO 类型：破坏既有 ~30 处断言/构造；不放 `Action`：前端只能按 `Code` 硬编码 26 个映射 |
| **D15** | `Health/SelfCheck/Report` 格式 | **CSV 本期做**；PDF **不做**（`format=pdf` → 400）；报告导出写 `OperationLog(Action="SelfCheckReport")` | PDF：要 CJK 字体渲染/许可证（SkiaSharp 已有但 PDF 排版是新工作量），签收用 CSV 打印同样有效；PRD §11.7.6 写「CSV/PDF」— 给 PM 记偏差（Q3） |
| **D16** | `ConfigSnapshot` 导入 | **本期不做导入**；只做导出（§9.2） | 导入 = 覆盖配置 + 冲突确认 + 失败回滚 + 与 POS 主数据/在线屏交互，风险高且非 G3 必需；G2 用仓库内固定参考快照文件即可 |
| **D17** | `connection.json` 文件位置 | `<DataRoot>\connection.json`（Service=`%ProgramData%\Kds\connection.json`；Console=`<exe>\connection.json`）；`Kds:ConnectionFile` 可覆盖（绝对路径） | Console 写死 exe 目录而 Service 写 ProgramData：两处拼接逻辑、测试要写 exe 目录（不可写/脏仓库）；`DataRoot` 已是双 profile 统一锚（`KdsRuntimeProfile`） |
| **D18** | 优先级链（连接解析） | `KDS_DB_CONNECTION` env（=SQL Server 连接串，出现即 `Provider=SqlServer` 且忽略 connection.json）> `connection.json`（`provider`/`sqlitePath` 生效）> `appsettings`/`kds.json` 的 `ConnectionStrings:Kds` + `Kds:Provider` > 默认 SQLite `<DataRoot>\data\kds.db` | “环境变量只覆盖连接串、provider 仍读 appsettings”：`appsettings` 恒有 `Provider=Sqlite` 会把 SQL Server 串喂给 Sqlite provider（必炸）；让 env 同时定 provider 最不易错，也符合 PRD 13.10.5「自动化部署/Docker secret」场景（SQLite 本就不需要 secret） |
| **D19** | 坏/缺失连接文件的降级 | **Console 宽松**（记 Error 日志 + 回落 SQLite 默认 + Health `Database` 出 `DbConnectionFileInvalid`）；**Service 严格**（拒绝启动：CrashLog + EventLog + 退出码 1，中文可读提示） | 两个 profile 一样宽松：Service 静默回落到空 SQLite → 整店“配置丢了却像正常启动”，门店数据全看不见，比启动失败更难排查；一样严格：开发机一次手改坏 JSON 就起不来，破坏开发体验 |
| **D20** | 配置生效时机 | 启动读一次；**不挂 FileWatcher、不热重载**；改配置必须停 `KdsMaster` → 改 `connection.json` → 启服 | 热重载：内存投影/Outbox/分片队列与库切换竞态（PRD 13.10.6 明文禁止运行期换库） |
| **D21** | 检测/建库代码落点 | `src/Kds.Infrastructure/Setup/`：`DbProbeService`（12 项）/ `DbBootstrapService`（6 步）/ `ConnectionFileStore`+`DbConnectionProtection`（DPAPI）/ `SqlServerConnectionFactory`；`Kds.Api` 与 `Kds.DbSetup` 都只引 `Kds.Infrastructure` | 检测代码放 `Kds.Api` 再让 DbSetup 引它：DbSetup 会拖入 Kestrel/SignalR 整个宿主（~50MB + 端口/配置副作用）；放 `Kds.DbSetup` 再让 Api 引：Web 宿主引 GUI exe |
| **D22** | DbSetup 技术栈 | **WPF**（`net10.0-windows10.0.17763.0`，WinExe，x64，self-contained，`requireAdministrator`），原生控件、轻量单列样式（800×600） | WinForms：与 Kds.App 两套 UI 技术栈、xaml/样式不能共享、DLL 体积相近；Console+Web：实施人员要开浏览器/端口，与“双击 exe”定位不符；引 WebView2：多了运行时依赖（Win7/旧机风险） |
| **D23** | `POST /api/Admin/Setup/TestDb` 鉴权 | **未初始化时允许匿名**（`RequireAdminSessionOrUninitialized`），已初始化后必须管理端会话 + `DB_ADMIN`；POST 仍需 `X-Kds-Request: 1`；请求体含密码，**不进日志、不落库、不入诊断包** | 一律 `RequireAdminSession`：B-02 网页首次初始化向导在**没有账号**时调不了（PRD §13.12 向导是登录前唯一入口）；一律匿名：运行期变成无认证的 DB 探测面（可被用来扫内网/爆破账号） |
| **D24** | 自动建库失败处理 | 中途失败**停在该步、绝不 DROP**；返回失败步骤 + 可读原因；重跑每步先判存在（幂等）；仅当用户显式勾选“重来（删除刚建的库）”且**该库是本向导本次新建且尚无业务表**时才允许 `DROP`（默认不勾） | 失败即 DROP：客户已有数据店误点“自动建库”会删库（PRD 13.10.4 明令禁止）；不提供任何重来手段：建到一半的库只能找 DBA |

---

## 3. 路由自检（PRD 03 §2.11.2，10 项）

### 3.1 统一模型与级别映射

- 结果条目沿用 `HealthSelfCheckItemDto`（`Code / Level / Category / Detail` + 本方案新增可选 `Action`），`Category = "Routing"`。
- 级别：PRD 03 的「致命/高」→ `Error`；「中」→ `Warn`；「低」→ `Info`（C1）。
- 专用端点 `GET /api/Admin/Routing/SelfCheck` 返回**更细的** `RoutingSelfCheckResponse`（§3.7）；统一 `Health/SelfCheck` 的 `Routing` 类只放**汇总项**（每个失败的 Code 1 条）。

### 3.2 判定前定义（集合与函数；实现直接照抄，禁止另立口径）

```
（全部来自 RoutingSnapshot，命中 Rule 的对象以 * 标记）

EnabledScreens   = { t ∈ TerminalConfig | !t.IsDeleted ∧ t.IsEnabled }
EnabledStations  = { s ∈ Station | !s.IsDeleted ∧ s.IsEnabled }
ActiveItems      = { i ∈ DishItem | !i.IsDeleted ∧ i.IsEnabled }
ActiveTables     = { tb ∈ DiningTable | !tb.IsDeleted ∧ tb.IsEnabled }
AllNonDeletedTables = { tb ∈ DiningTable | !tb.IsDeleted }

ScreenStations(t) = ParseGuidSet(t.StationIds)                 // 空集合 = 未绑任何档口
SeesStage(t)      = EffectiveStages.Resolve(t.Type, t.Role, t.VisibleStages)
IsComposite(t)    = (t.Type == TerminalType.Composite)

ServedPairs       = { (s.StationId, st) | ∃ t ∈ EnabledScreens: s.StationId ∈ ScreenStations(t) ∧ st ∈ SeesStage(t) }
                    // == SnapshotLoader.BuildServedStages（同一口径；MasterSnapshot.IsServed 同源）

Matched(i)        = StationMatcher.Match(EnabledStations, i.Identity)   // 与运行时同函数
MatchedBy(i, s)   = if s.IncludeTypeIds ∋ i.DishTypeId ∧ s.ExcludeItemIds ∌ i.Uid → "TypeInclude"
                    else if s.IncludeItemIds ∋ i.Uid → "ItemInclude"
                    else → null（不命中）
ExcludedBy(i, s)  = if s.IncludeTypeIds ∋ i.DishTypeId ∧ s.ExcludeItemIds ∋ i.Uid → "TypeIncludeExclude"
                    else null

StagePath(i)      = StagePathParser.Normalize(DishType(i.DishTypeId)?.DefaultStagePath ?? "Prep,Cook,Expo")  // C3

TablesCovered(tb) = ∃ t ∈ EnabledScreens:
                       (ScreenTables(t).Count == 0 ∧ ScreenAreas(t).Count == 0)          // 不限桌台 = 全店
                    ∨ (tb.Uid ∈ ScreenTables(t))
                    ∨ (tb.AreaName ≠ null ∧ Normalize(tb.AreaName) ∈ Normalize(ScreenAreas(t)))  // 序数忽略大小写

StageScreens(st, station) = { t ∈ EnabledScreens | station ∈ ScreenStations(t) ∧ st ∈ SeesStage(t) }
NonCompositeScreens       = { t ∈ EnabledScreens | !IsComposite(t) }
```

> `ScreenTables(t)` = `t.TableIds` 解析出的 Guid 集合；`ScreenAreas(t)` = `t.TableAreaIds`（去空白、忽略空串）。

### 3.3 十项逐项口径表

> 文案列给**面向门店的简体中文模板**（`Message`/`Detail` 用；三语 key 见附录 A，实现卡落三份语言包且键集一致；**不出现技术字段名/错误码/PRD 引用**）。占位 `{n}` / `{names}`（前 20 个名字用「、」以外的分隔——项目多语言铁律**不用顿号当分隔符**，统一用半角逗号 `,` 或空格连接；已知偏差：`Detail` 动态句本期仅中文，见 §8.5 与附录 A 末注）。

| # | Code | 级别（PRD→模型） | 判定式（内存扫描，直接可翻） | 影响面统计 `Impact` | 可读文案模板（zh-CN） | Action |
|---|---|---|---|---|---|---|
| 1 | `STATION_NO_SCREEN` | 致命 → **Error** | `∃ s ∈ EnabledStations`：`¬∃ st ∈ {Prep,Cook,Expo}` 使 `(s.Uid, st) ∈ ServedPairs` | `StationCount = |{s}|`；`ScreenCount = 0`；`ItemCount` = 命中该档口的启用品项数（`Matched(i) ∋ s`，信息性） | `有 {n} 个档口没有配置任何屏幕：{names}。这些档口的菜不会出现在任何屏幕上，请给档口绑定屏幕。` | `Config.Station` |
| 2 | `STAGE_NO_STATION` | 致命 → **Error** | `∃ i ∈ ActiveItems`：`Matched(i)` 为空 | `ItemCount = |{i}|` | `有 {n} 个品项没有匹配任何档口：{names}。这些菜不会出现在任何屏幕上，请检查档口可接的菜品类型或指定品项。` | `Config.Station` |
| 3 | `ROLE_NO_SCREEN` | 高 → **Error** | `∃ i ∈ ActiveItems, ∃ st ∈ StagePath(i)`：`¬∃ s ∈ Matched(i): StageScreens(st, s.Uid) ≠ ∅`（**同时要求 Matched(i) ≠ ∅**；空命中归 #2） | `ItemCount = |{(i)}|`；`ScreenCount` = 0；pair 数 = Σ 缺失工序 | `有 {n} 个品项的部分工序没有屏幕承接，这些工序会被直接跳过：{names}（涉及工序：{stages}）。请给对应档口增加能看到该工序的屏幕。` | `Config.Terminal` |
| 4 | `MULTI_STATION_SAME_STAGE` | 高 → **Error** | `∃ i ∈ ActiveItems, ∃ st ∈ StagePath(i)`：`S_st = { s ∈ Matched(i) \| ∃ t ∈ NonCompositeScreens: s.Uid ∈ ScreenStations(t) ∧ st ∈ SeesStage(t) }`，`|S_st| ≥ 2` | `ItemCount`、`StationCount = |S_st|`、`ScreenCount` = 覆盖这些档口的非综合屏数 | `有 {n} 个品项在同一道工序会被多个档口同时看到，会出现重复制作：{names}（工序：{stages}，档口：{stations}）。请调整档口规则或屏幕绑定，只让一个档口承接。` | `Config.Station` |
| 5 | `SCREEN_NO_STATION` | 中 → **Warn** | `∃ t ∈ EnabledScreens`：`IsComposite(t) == false ∧ ScreenStations(t) == ∅` | `ScreenCount = |{t}|` | `有 {n} 块屏幕没有绑定任何档口：{names}。这些屏幕不会显示菜单，请绑定档口或停用。` | `Config.Terminal` |
| 6 | `SCREEN_DISABLED_BUT_BOUND` | 中 → **Warn** | `∃ t ∉ EnabledScreens ∧ !t.IsDeleted`：`ScreenStations(t) ∩ EnabledStations ≠ ∅` 且 `∃ s ∈ ScreenStations(t) ∩ EnabledStations` 使 `¬∃ st:(s.Uid, st) ∈ ServedPairs`（= 该档口无其他可用屏） | `ScreenCount = |{t}|`；`StationCount` = 受影响档口数 | `有 {n} 块已停用的屏幕还绑着档口：{names}。其中 {stations} 因此没有可用屏幕，请重新绑定或启用屏幕。` | `Config.Terminal` |
| 7 | `AUTO_CREATED_TABLE` | 低 → **Info** | `∃ tb ∈ AllNonDeletedTables`：`tb.IsAutoCreated == true` | `TableCount = |{tb}|` | `有 {n} 张桌台是系统自动创建的，信息不完整：{names}。请补全桌台名称和区域，便于屏幕显示。` | `Config.Table` |
| 8 | `TABLE_NO_SCREEN`（v7.9） | 中 → **Warn** | `∃ tb ∈ ActiveTables`：`¬TablesCovered(tb)` | `TableCount = |{tb}|`；`ScreenCount = 0` | `有 {n} 张桌台的订单不会出现在任何屏幕上：{names}。请把桌台加入至少一块屏幕的桌台范围，或清空屏幕的桌台范围表示全店可见。` | `Config.Table` |
| 9 | `PANE_STATION_OVERLAP`（V1.1） | 高 → **Error** | 对每个 `t ∈ EnabledScreens ∧ t.PaneLayout ≠ "Single"`：`panes = TerminalPane(t)（!IsDeleted，按 PaneIndex）`；`∃ p1 ≠ p2：ParseGuidSet(p1.StationIds) ∩ ParseGuidSet(p2.StationIds) ≠ ∅` | `ScreenCount = |{t}|`；`StationCount` = 重叠档口数 | `有 {n} 块分屏屏幕的多个分区绑定了同一个档口：{names}。同一道菜会在多个分区重复显示，请调整分区档口。` | `Config.Terminal` |
| 10 | `PANE_COVERAGE_GAP`（V1.1） | 致命 → **Error** | 对每个 `t ∈ EnabledScreens ∧ t.PaneLayout ≠ "Single"`：`∪ ParseGuidSet(p.StationIds) ⊉ ScreenStations(t)`（未被任何分区覆盖的终端档口） | `ScreenCount = |{t}|`；`StationCount` = 缺覆盖档口数 | `有 {n} 块分屏屏幕的分区没有覆盖全部档口：{names}。没有被分区覆盖的档口的菜不会显示，请补全分区。` | `Config.Terminal` |

> **V1 语义**：`TerminalConfig.PaneLayout` 恒 `Single` 且无配置入口、`TerminalPane` 业务行数恒 0（PRD 07 §9.21）→ 第 9/10 项在 V1 **必为通过（0 个问题实例）**，但代码要实现并单测（直改 DB 造 `Split2` + `TerminalPane` 行验证）。
> **`ROLE_NO_SCREEN` 与 `STAGE_NO_STATION` 的互斥**：空命中只报 #2；非空命中但有阶段无屏才报 #3。
> **`SCREEN_DISABLED_BUT_BOUND` 与 `STATION_NO_SCREEN` 的关系**：同一门店可能同时出现两条（#1 统计档口，#6 指出“是谁停用导致”），这是 PRD 表的设计（"等价于 STATION_NO_SCREEN"），不互斥。

### 3.4 明确不做（写死，防实现自行加项）

| 不做 | 理由 |
|---|---|
| `ROLE_MISMATCH` | v7.7 已删（档口无 `Role`，无对象可校验；PRD 03 §2.11.2 注） |
| 「某屏绑了桌台但该桌台无承接屏」的**逐屏反向**检查 | v7.9 明确不加（与广播模式冲突）；只做全店级 `TABLE_NO_SCREEN` |
| 「同一品项出现在同档口多块屏」告警 | 广播模式**正常态**（PRD §2.11 开头表）；报了天天误报 |
| 分屏栏数不匹配 / 栏档口 ⊄ 终端档口 / 非菜品模式 | V1.1 保存期校验（PRD 06 §5.1 校验、04 §3.7）；V1 无入口；不新增第 11 项；V1.1 实现时在 `PUT /api/Admin/terminals` 保存校验里做（`400 VALIDATION_FAILED`） |
| 「品项停用但被档口规则命中」 | 不是漏单（`IsEnabled=false` 品项不出单）；`ActiveItems` 已排除停用品项 |
| 无 `MatchedStationIds` 的「空档口列表属性」 | 运行时 `MatchedStationIds` 由同一 `StationMatcher.Match` 派生，静态扫描即等价 |

### 3.5 数据源、缓存与计算时机

| 项 | 口径 |
|---|---|
| 权威数据源 | **Master 内存**：`MasterSnapshot`（`Terminals` / `Stations`（含 `StationRule`）/ `Dishes` / `Tables` / `Store`）+ 重建时 2 条批量读：`DishType`（`Uid, TypeName, DefaultStagePath`，`!IsDeleted`）与 `TerminalPane`（`!IsDeleted`，V1 恒 0 行）。**不查 `OrderDetail` / `OrderHeader` / `PrintJob`** |
| 是否热路径 | **否**。只在管理端 `GET /api/Admin/Routing/*` 与 `GET /api/Admin/Health/SelfCheck` 时读缓存；屏推送/划单路径**不调用**（红线 1 不触） |
| 缓存对象 | `RoutingCache` 单例：`RoutingSnapshot{ ConfigRevision, BuiltAt, Items(含 StagePath、Matched、MatchedBy、Active), Stations, Screens, Tables, Panes, SelfCheck(10 项结果，逐实例+汇总), MatrixRows(按默认排序预排好的行) }` |
| 失效/重建 | `MasterSnapshot.ConfigRevision`（新增，仅 `Load` +1；`UpdateLine` 不动）≠ 缓存值 → 下次请求触发；单飞锁；重建 = 读 `MasterSnapshot` + 2 条 EF 查询 + 内存计算；**启动后首次访问即建**（不在启动期阻塞） |
| 耗时 SLA | 重建（2000 品项 × 50 档口 × 50 屏 × 3 工序）：**≤ 500ms**（纯内存，无 IO 循环；单测造 2000×50×50 数据断言 < 1000ms 宽松阈值）；缓存命中查询 **≤ 5ms**；`Routing/SelfCheck` 整体 ≤ 1s（含重建） |
| 规模上限（防误配炸内存） | `MaxItems = 5000` / `MaxStations = 200` / `MaxScreens = 500` / `MaxTables = 5000`：超限 → 截断扫描并在结果追加 `ROUTING_SCALE_EXCEEDED`（`Warn`, `Detail="品项/档口/屏幕数量超过自检上限，结果只覆盖前 N 项"`）；不抛 |
| 定时跑 | PRD「每日定时跑一次」：**不落表、不另起定时器**。健康页打开时实时算（读缓存）；另在 `MaintenanceHostedService` 的 P7 维护记录 `AfterState` 里追加 `Routing:E{n}/W{n}`（实现卡可选，1 行；若不改维护宿主，健康页实时算已覆盖口径） |
| 写路径钩子 | **不逐路径埋点**：`AdminCommandService` / `PosEventService`（Menu.Sync / Station.Sync / DiningTable.Sync）/ `CrossDay*` 结束都走 `MasterSnapshot.Load` → `ConfigRevision` 自动变。保存后「自动跑一次」由**前端**调 `Routing/SelfCheck`（C15） |

### 3.6 同源纯函数落点（禁止两套口径）

| 层 | 落点（新文件，实现卡建） | 职责 | 复用现有 |
|---|---|---|---|
| `Kds.Core` | `Routing/RouteResolver.cs` | `MatchStations` / `MatchedBy` / `BuildReceivingScreens(stage, itemStations, screens)` / `ResolveItemTrace` / `BuildMatrixCell` / `EvaluateSelfCheck(routeModel) → RoutingFinding[]`。**纯函数、0 IO、不抛异常**（与 `StationMatcher` / `RowVisibility` 同风格） | `StationMatcher.BelongsTo`、`EffectiveStages.Resolve`、`StagePathParser.Normalize`、`ScreenScope`、`EffectiveStageSet` |
| `Kds.Core` | `Routing/RouteModels.cs` | 输入模型（`RouteScreen` / `RouteStation` / `RouteItem` / `RouteTable` / `RoutePane`）与输出模型（`RouteMatch` / `RouteCellState` / `RoutingFinding` / `TraceResult` / `MatrixCell`） | `StationRule`、`ItemIdentity`、`Stage` |
| `Kds.Api` | `Routing/RoutingSnapshotBuilder.cs` | 把 `MasterSnapshot` + `DishType` + `TerminalPane` 装成 `RouteModel`（**唯一**组装点） | `SnapshotLoader` 同款批量读 |
| `Kds.Api` | `Routing/RoutingCache.cs` | 缓存 / 懒重建 / 单飞 / 过滤与分页投影 | — |
| `Kds.Api` | `Routing/RoutingSelfCheckService.cs` | 调 `RouteResolver.EvaluateSelfCheck` → 逐实例明细 + 汇总（给 Health） | — |
| `Kds.Api` | `Routing/RoutingQueryService.cs` | `Trace` / `Matrix` / `MatrixCsv` | — |

> **禁止**：`Trace`、`Matrix`、`SelfCheck`、`ScreenScope` 写端点摘要里各写一份「命中/可见」判定；`Kds.Api` 里出现 `BelongsTo` 的复制实现或自定义 `IncludeTypeIds.Contains(...)`。代码评审按此查。

### 3.7 `GET /api/Admin/Routing/SelfCheck` 契约

- **方法/路径**：`GET /api/Admin/Routing/SelfCheck`（`RequireAdminSession`；只读；不写 `OperationLog`）。
- **无参数**（全量扫描）。
- **响应 200**（`ApiResponse` 信封 `{ErrorCode, Item}` 还是直出？**沿用统一健康检查的直出风格**：`Health/SelfCheck` 是直出 JSON 无 `ErrorCode`（见 E2E 踩坑记录），但管理端其它 GET 多数走 `Success(...)`。**本方案定：`Routing/SelfCheck` 走 `Success(new RoutingSelfCheckResponse(...))` 信封 `{ErrorCode:"OK", Item:{…}}`**，与 `SoldOuts/Approvals` 等管理 GET 一致；前端实现卡按此解析。若 PM 要统一成直出请改 Q4）：

```json
{
  "ErrorCode": "OK",
  "Item": {
    "CheckedAt": "2026-12-29T10:15:00+08:00",
    "DurationMs": 12,
    "CacheRevision": 17,
    "Scale": { "Items": 312, "Stations": 9, "Screens": 6, "Tables": 48, "Panes": 0, "Truncated": false },
    "Summary": { "Errors": 2, "Warnings": 2, "Infos": 1,
                 "ByCode": [ { "Code": "STATION_NO_SCREEN", "Level": "Error", "Count": 1 },
                             { "Code": "ROLE_NO_SCREEN", "Level": "Error", "Count": 1 },
                             { "Code": "AUTO_CREATED_TABLE", "Level": "Info", "Count": 1 } ] },
    "Items": [
      {
        "Code": "STATION_NO_SCREEN", "Level": "Error", "Category": "Routing",
        "Message": "有 1 个档口没有配置任何屏幕：热菜制作2。这些档口的菜不会出现在任何屏幕上，请给档口绑定屏幕。",
        "Impact": { "ItemCount": 41, "ScreenCount": 0, "TableCount": 0 },
        "Refs": [ { "Kind": "Station", "Uid": "…", "Name": "热菜制作2" } ],
        "DetailTotal": 1, "Truncated": false
      },
      {
        "Code": "MULTI_STATION_SAME_STAGE", "Level": "Error", "Category": "Routing",
        "Message": "有 1 个品项在同一道工序会被多个档口同时看到，会出现重复制作：宫保鸡丁（工序：Cook，档口：热菜制作1, 热菜制作2）。请调整档口规则或屏幕绑定，只让一个档口承接。",
        "Impact": { "ItemCount": 1, "ScreenCount": 1, "TableCount": 0 },
        "Refs": [ { "Kind": "Item", "Uid": "…", "Name": "宫保鸡丁" },
                  { "Kind": "Stage", "Uid": null, "Name": "Cook" },
                  { "Kind": "Station", "Uid": "…", "Name": "热菜制作1" },
                  { "Kind": "Station", "Uid": "…", "Name": "热菜制作2" } ],
        "DetailTotal": 1, "Truncated": false
      }
    ]
  }
}
```

- **字段说明**：
  - `Summary.ByCode[]`：**每个失败检查项 1 条**（`Count` = 未截断的实例总数）；无问题的检查项**不出现**（前端按 10 项固定清单补「通过」行，清单 key 见附录 A）。
  - `Items[]`：逐实例；**每个 Code 最多 50 条**（`Kds:Routing:SelfCheckMaxItemsPerCode`，默认 50，1..200）；超出 → `Truncated=true`、`DetailTotal` = 总数；`Message` 只描述窗口内的 50 条，末尾追加 `（共 {DetailTotal} 条，已显示前 50 条）`。
  - `Level` 只用 `Error|Warn|Info`；`Category` 恒 `"Routing"`。
  - `Refs[]`：`Kind ∈ {Item, Station, Screen, Table, Stage, Pane}`；`Uid` 可空（`Stage` 无 Uid）。
  - `Action`（给 Health 项用，见 §8.5）：`Config.Station|Config.Terminal|Config.Table|Config.Dish`。
- **权限**：`RequireAdminSession`（任何已登录管理端角色/只读 Viewer 均可看；不需要 `CONFIG_EDIT`）。
- **错误**：无参数错误；内部异常由端点 try/catch → `500 INTERNAL_ERROR`（不应发生，`RouteResolver` 不抛）；缓存重建异常 → `500 INTERNAL_ERROR` + 日志。
- **无分页参数**（截断替代分页；全量明细对门店规模 ≤ 50×10 = 500 条上限）。

---

## 4. 品项可见性追溯（PRD 03 §2.11.1）

### 4.1 契约

`GET /api/Admin/Routing/Trace?itemCode={code}` 或 `?itemUid={guid}`（二选一；`RequireAdminSession`）。

| 参数 | 类型 | 必填 | 规则 / 错误 |
|---|---|---|---|
| `itemCode` | string | 二选一 | Trim；长度 1..64；按 `DishItem.ItemCode`（`!IsDeleted`）精确匹配（区分大小写，序数比较——POS 编码口径）；为空/全空白 → 视为未提供 |
| `itemUid` | guid | 二选一 | `DishItem.Uid`（`!IsDeleted`） |
| 入参错误 | — | — | 两者都缺 → `400 VALIDATION_FAILED` `Reason=ItemKeyRequired`；两者都给 → `400 VALIDATION_FAILED` `Reason=ItemKeyAmbiguous`；`itemCode` 长度 > 64 → `400 VALIDATION_FAILED` `Reason=ItemCodeTooLong`；`itemUid` 非 GUID → 路由层 `400`（框架）映射为 `VALIDATION_FAILED` `Reason=InvalidItemUid` |
| 未知品项 | — | — | `404 ITEM_NOT_FOUND`（新增码，§附录 B）`Reason=ItemNotFound:{itemCode 或 uid}`，`ErrorMessage="品项不存在：{code}"` |
| 单次上限 | — | — | 只查 1 个品项；`ReceivingScreens` 最多列 **200** 块（超出截断 + `Warnings += "SCREEN_LIST_TRUNCATED"`）；`MatchedStations` 最多 200 |

### 4.2 输出结构（`Success(Item)` 信封）

```json
{
  "ErrorCode": "OK",
  "Item": {
    "ItemUid": "…", "ItemCode": "FOOD001", "DishName": "宫保鸡丁",
    "DishTypeId": "…", "DishTypeName": "热菜",
    "IsEnabled": true, "IsSoldOut": false,
    "StagePath": ["Prep", "Cook", "Expo"],
    "StagePathSource": "DishTypeDefault",
    "Warnings": [],
    "Stages": [
      {
        "Stage": "Prep",
        "MatchedStations": [
          { "StationId": "…", "StationCode": "ST-HTC01", "StationName": "热菜切配1", "SortOrder": 1, "MatchedBy": "TypeInclude" }
        ],
        "ExcludedStations": [
          { "StationId": "…", "StationName": "凉菜档", "Reason": "TypeIncludeExclude" }
        ],
        "ReceivingScreens": [
          { "TerminalId": "…", "TerminalCode": "SCR-PREP-01", "TerminalName": "切配屏1",
            "Role": "Prep", "Type": "Station", "Online": true, "EnableOperate": true,
            "TableScope": "All", "TableScopeTables": [], "TableScopeAreas": [] }
        ],
        "Warnings": []
      },
      {
        "Stage": "Cook",
        "MatchedStations": [
          { "StationId": "…", "StationCode": "ST-HTC02", "StationName": "热菜制作1", "SortOrder": 2, "MatchedBy": "TypeInclude" },
          { "StationId": "…", "StationCode": "ST-HTC03", "StationName": "热菜制作2", "SortOrder": 3, "MatchedBy": "ItemInclude" }
        ],
        "ExcludedStations": [],
        "ReceivingScreens": [
          { "TerminalId": "…", "TerminalCode": "SCR-COOK-01", "TerminalName": "制作屏1", "Role": "Cook",
            "Type": "Station", "Online": true, "EnableOperate": true,
            "TableScope": "A05,A06", "TableScopeTables": ["A05", "A06"], "TableScopeAreas": [] },
          { "TerminalId": "…", "TerminalCode": "SCR-COOK-02", "TerminalName": "制作屏2", "Role": "Cook",
            "Type": "Station", "Online": false, "EnableOperate": true,
            "TableScope": "All", "TableScopeTables": [], "TableScopeAreas": [] }
        ],
        "Warnings": ["MULTI_STATION_SAME_STAGE"]
      }
    ],
    "CheckedAt": "2026-12-29T10:15:00+08:00",
    "CacheRevision": 17
  }
}
```

### 4.3 输出口径（与引擎同源，逐字段）

| 字段 | 来源 / 口径 |
|---|---|
| `DishName` / `DishTypeName` | `MasterSnapshot` 已解析的 `DishState.Name` / `DishType.TypeName`（`LocalizedText` 主语言） |
| `StagePath` | `RouteResolver` 的 `StagePath(i)`（C3，`DishTypeDefault`）；`StagePathSource` 闭集当前仅 `"DishTypeDefault"`（留 `"WorkflowItem"` / `"WorkflowType"` 给 C3 接线后） |
| `MatchedStations[]` | 该阶段可承接的命中档口 = `Matched(i)` ∩ `{ s \| StageScreens(stage, s) ≠ ∅ }`（**已过滤“本阶段无屏”的档口**——与引擎 `StationMatcher.ResolveCurrentStation` 的候选过滤语义一致：`ResolveCurrentStation` 只在 `served.IsServed(s, stage)` 的命中档口里选主档口）；按 `(SortOrder, StationId)` 升序。`MatchedBy`：`TypeInclude`（类型命中且未被品项黑名单排除）/ `ItemInclude`（类型未命中、品项白名单命中）——用 `StationMatcher.BelongsTo` 拆两半得出，**不另写归属判定** |
| `ExcludedStations[]` | 仅列「类型命中但被 `ExcludeItemIds` 排除」的启用档口（`Reason="TypeIncludeExclude"`），用于回答“为什么凉菜档没收到”；最多 20 条 |
| `ReceivingScreens[]` | `{ t ∈ EnabledScreens \| IsComposite(t) 或 (ScreenStations(t) ∩ Matched(i) ≠ ∅) } ∧ stage ∈ SeesStage(t)`：即**该阶段会收到本品项的所有启用屏**（综合屏 `StationIds` 空也可收，PRD §3.5）。按 `(TerminalName, TerminalId)` 升序。`Online` 取 `TerminalPresenceService`（最近心跳在 `StoreConfig.HeartbeatThresholdSeconds` 内，缺省阈值同现状）；`Role` 取 `t.Role`（可空）；`EnableOperate` = `t.EnableOperate` |
| `TableScope` | v7.9 追溯输出：`ScreenTables(t)==∅ ∧ ScreenAreas(t)==∅` → `"All"`；否则 = `TableCode`（按 `DiningTable.SortOrder`）逗号拼接；若 `ScreenAreas(t)` 非空追加 `区域:{AreaName}` 片段（同样逗号分隔）。`TableScopeTables[]` = 桌号数组，`TableScopeAreas[]` = 区域名数组（结构化，前端用这个不要拆串） |
| `Warnings`（stage 级） | `STAGE_NO_STATION`（`Matched(i)==∅`，每个阶段都带）、`ROLE_NO_SCREEN`（该阶段 `ReceivingScreens==∅`）、`MULTI_STATION_SAME_STAGE`（按 C4 在该阶段 `|S_st| ≥ 2`） |
| `Warnings`（item 级） | `ITEM_DISABLED`（`IsEnabled=false`：`Stages[]` 仍按配置展开，但 `MatchedStations` 照算——**停用品项仍可追溯配置**）、`ITEM_SOLD_OUT`、`SCREEN_LIST_TRUNCATED` |
| `CacheRevision` | `RoutingSnapshot.ConfigRevision`（客户端可判断是否最新） |
| 停用档口/停用屏 | **不参与** `MatchedStations` / `ReceivingScreens`（与运行时一致：停用档口不命中、停用屏不接收）；停用屏可在 `Warnings` 里不出项（`SCREEN_DISABLED_BUT_BOUND` 归自检） |

### 4.4 规则来源 `MatchedBy` 三值说明（写进实现卡注释）

| 值 | 含义 | 出现在 |
|---|---|---|
| `TypeInclude` | `IncludeTypeIds ∋ item.DishTypeId` 且 `ExcludeItemIds ∌ item.Uid` → 命中 | `MatchedStations[].MatchedBy` |
| `ItemInclude` | 品类未命中（或未配类型）且 `IncludeItemIds ∋ item.Uid` → 命中 | `MatchedStations[].MatchedBy` |
| `TypeIncludeExclude` | 品类命中但被 `ExcludeItemIds` 排除 → **未命中**（黑名单优先） | `ExcludedStations[].Reason`（不是 `MatchedBy`） |

---

## 5. 路由矩阵与总表（PRD 03 §2.11.4）

### 5.1 四态算法（唯一真源，`RouteResolver.BuildMatrixCell`）

```
对每个 (启用品项 i, 启用档口 s):
    Hit    = s ∈ Matched(i)                                  // StationMatcher.Match
    Path   = StagePath(i)                                    // C3
    Served = { st ∈ Path | ∃ 启用屏 t: s.Uid ∈ ScreenStations(t) ∧ st ∈ SeesStage(t) }
    if !Hit                              → State = "None"            (○)
    else if Served == Path               → State = "Active"          (●)
    else if Served 非空 且 Served ⊊ Path → State = "Skipped"         (◐)   + MissingStages = Path \ Served
    else                                 → State = "ActiveNoScreen"  (●!)  + MissingStages = Path
```

> **注（综合屏与 `Served`）**：`SeesStage` 对综合屏默认全集（`EffectiveStages.Resolve` 空 `VisibleStages`/`Role` + `Composite` → 全集），且综合屏通常 `StationIds` 绑定若干档口 → 综合屏参与 `Served`。**这是引擎现状**（`SnapshotLoader.BuildServedStages` 同样把综合屏的 `VisibleStages × StationIds` 计入 `ServedStages`），矩阵与自检/运行时保持同一口径。`MULTI_STATION_SAME_STAGE` 里的「综合屏除外」仅作用于 §3.3 #4 的重复出品判定（综合屏不产生产出动作）。
>
> **「命中但部分工序无屏」(`Skipped`)** 与自检 `ROLE_NO_SCREEN` 同源：只要该档口至少有一个 `Path` 内阶段无屏 → 该 cell 为 `Skipped`。整行若所有命中档口都 `ActiveNoScreen` → 行异常含 `ACTIVE_NO_SCREEN`。

### 5.2 筛选 / 排序 / 分页

`GET /api/Admin/Routing/Matrix`

| 参数 | 类型 | 默认 | 规则 / 错误（全部 `400 VALIDATION_FAILED` + Reason） |
|---|---|---|---|
| `keyword` | string | — | Trim，长度 ≤ 64（超 → `KeywordTooLong`）；对 `ItemName` / `ItemCode` 不区分大小写包含匹配 |
| `typeIds` | string（逗号分隔 GUID） | — | ≤ 50 个；非法 GUID → `InvalidTypeIds`；匹配 `DishItem.DishTypeId ∈ typeIds`（**精确匹配，不展开子品类**，前端要子类自行拼上） |
| `stationIds` | string（逗号分隔 GUID） | — | ≤ 50 个；非法 → `InvalidStationIds`；**只影响输出列**（`Stations[]` 与 `Cells[]` 只含这些档口），**不改四态语义**（`Skipped` 仍按完整 `StagePath` 算） |
| `role` | string | — | `Prep|Cook|Expo`（大小写不敏感；其它 → `InvalidRole`）；**只筛列**：保留“存在启用屏且该屏 `SeesStage(role)` 且绑定该档口”的档口列；**不改四态** |
| `onlyAbnormal` | bool | `false` | 见下 |
| `includeDisabled` | bool | `false` | `true` 时含 `IsEnabled=false` 的品项（四态照算；`Abnormal` 追加 `ITEM_DISABLED`） |
| `sort` | string | `default` | `default` = 异常严重度降序（有 Error 级异常 > 仅 Warn/Info > 正常）→ `DishType.SortOrder` → `DishName` → `ItemCode`；`code` = `ItemCode` 升序；其它 → `InvalidSort` |
| `page` | int | `1` | `< 1` → `InvalidPage` |
| `pageSize` | int | `50` | 1..200，超 200 夹到 200（与 `LoginLogs`/`Logs` 同规则，不报错；`<1` → `InvalidPageSize`） |

**`onlyAbnormal=true` 口径**（行级，任一命中即保留）：
1. `STAGE_NO_STATION`：`Matched(i) == ∅`（异常码 `NO_STATION`）
2. `MULTI_STATION_SAME_STAGE`（按 C4，异常码 `MULTI_STATION_SAME_STAGE`）
3. 至少一个 cell 为 `ActiveNoScreen`（异常码 `ACTIVE_NO_SCREEN`）
4. 至少一个 cell 为 `Skipped`（异常码 `SKIPPED_STAGE`）
5. `IsSoldOut == true`（异常码 `SOLD_OUT`；PRD 筛选维度明列「沽清品项」）
6. `includeDisabled && !IsEnabled`（异常码 `ITEM_DISABLED`）

**行级异常严重度**（排序用）：`Error` 级异常（`NO_STATION` / `MULTI_STATION_SAME_STAGE` / `ACTIVE_NO_SCREEN`？→ 见下）> `Warn` 级（`SKIPPED_STAGE` / `SOLD_OUT`）> 无异常。**约定**：`ACTIVE_NO_SCREEN` 在矩阵里按 **Error**（PRD ●!「等价于漏单」；自检侧对应 `STATION_NO_SCREEN` 是 Error）、`SKIPPED_STAGE` 按 **Warn**、`SOLD_OUT` 按 **Info**。排序键：`MaxSeverity(Error=3,Warn=2,Info=1,None=0)` → 异常码个数降序 → 品类 → 品名 → 编码。

### 5.3 `GET /api/Admin/Routing/Matrix` 响应（`Success(Item)` 信封）

```json
{
  "ErrorCode": "OK",
  "Item": {
    "Total": 312, "Page": 1, "PageSize": 50,
    "CalculatedAt": "2026-12-29T10:15:00+08:00", "CacheRevision": 17,
    "Stations": [
      { "StationId": "…", "StationCode": "ST-HTC02", "StationName": "热菜制作1", "SortOrder": 2 }
    ],
    "Rows": [
      {
        "ItemUid": "…", "ItemCode": "FOOD001", "ItemName": "宫保鸡丁",
        "DishTypeId": "…", "DishTypeName": "热菜", "IsEnabled": true, "IsSoldOut": false,
        "StagePath": ["Prep", "Cook", "Expo"],
        "Cells": [
          { "StationId": "…", "State": "Active", "MatchedBy": "TypeInclude",
            "ServedStages": ["Prep", "Cook", "Expo"], "MissingStages": [] },
          { "StationId": "…", "State": "Skipped", "MatchedBy": "ItemInclude",
            "ServedStages": ["Cook"], "MissingStages": ["Prep", "Expo"] },
          { "StationId": "…", "State": "None", "MatchedBy": null,
            "ServedStages": [], "MissingStages": [] }
        ],
        "Abnormal": [ "MULTI_STATION_SAME_STAGE" ],
        "MaxSeverity": "Error"
      }
    ]
  }
}
```

- `Abnormal[]` 用矩阵异常码闭集：`NO_STATION` / `MULTI_STATION_SAME_STAGE` / `ACTIVE_NO_SCREEN` / `SKIPPED_STAGE` / `SOLD_OUT` / `ITEM_DISABLED`。
- `Total` = **筛选后**（`onlyAbnormal`/`keyword`/`typeIds` 作用后）总行数；`Stations[]` = 当前筛选后的列清单（`stationIds`/`role`）。
- 空结果：`Total=0, Rows=[]`，200（不是 404）。
- 权限：`RequireAdminSession`。

### 5.4 `GET /api/Admin/Routing/Matrix/Export`（CSV 流式）

- 查询参数：与 `Matrix` 相同**除 `page`/`pageSize`/`sort` 外**（`sort` 仍可传，默认 `default`）。
- 权限：`RequireAdminSession`；响应**不套 `{ErrorCode}` 信封**（CSV 下载，与 `Reports/Details?export=csv` 同风格）。
- 成功响应头：
  - `Content-Type: text/csv; charset=utf-8`
  - `Content-Disposition: attachment; filename="routing-matrix-{yyyyMMdd-HHmmss}.csv"`
  - `X-Kds-RowCount: {rows}`
  - `X-Kds-StationCount: {stations}`
  - `Cache-Control: no-store`
- **最大行数**：品项数（筛选后）> **2000** → `400 VALIDATION_FAILED` `Reason=ExportTooLarge`（先 `HEAD` 判定，不写响应体）；档口列数 > **50** → `400 VALIDATION_FAILED` `Reason=StationCountExceeded`。（校验在写响应头前完成；已开始流式后异常直接断流并记日志，不再改状态码。）
- 编码：**UTF-8 带 BOM**（`\uFEFF`）+ **CRLF**（与既有报表 CSV 一致）；所有字段按 RFC 4180 引号转义（含逗号/引号/换行 → 双引号包裹、内引号翻倍）。
- 列（固定顺序）：

```
品项编码,品项名称,品类,工序路径,是否沽清,异常说明,<档口1名>,<档口2名>,...,<档口N名>
```

| 列 | 值 |
|---|---|
| 品项编码 / 品项名称 / 品类 | `ItemCode` / `ItemName` / `DishTypeName` |
| 工序路径 | `Prep>Cook>Expo`（`>` 连接；空/未配 → `Prep>Cook>Expo`） |
| 是否沽清 | `是` / `否` |
| 异常说明 | `Abnormal[]` 的中文短语（`同一工序命中多个档口` / `没有匹配任何档口` / `命中但档口没有可用屏幕` / `部分工序没有屏幕承接` / `已沽清`），多条用 ` ; ` 连接；无异常留空 |
| 档口列 | `●` = `Active`；`◐` = `Skipped`；`○` = `None`；`●!` = `ActiveNoScreen` |
| 末两行（表尾图例，前缀 `#`） | `#图例,● 命中且生效,◐ 命中但部分工序被跳过,○ 未命中,●! 命中但该档口没有任何可用屏幕` 与 `#导出时间,{ISO 8601 带时区},自检通过标准,Error=0` |

- **流式实现要求**：遍历缓存里已排好序的行（不复制整表）；用 `StreamWriter(response.Body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true))`，每写 100 行 `await FlushAsync()`；禁止 `string.Join` / `StringBuilder` 拼全表；单请求内存 = O(列数)。
- 异常：`RoutingCache` 重建失败 → `500 INTERNAL_ERROR`（JSON，非 CSV）。

---

## 6. 打印自检（PRD 10 §16.7 / KDS-12 §16.7，7 项）

### 6.1 七项逐项口径

> `Category = "Printing"`（C6）。数据源全部只读：`PrinterConfig` / `PrintRule` / `PrintTemplate` / `PrintJob` / `TerminalConfig`（`EnablePrint` + `MasterSnapshot` 在线态）。**无写副作用**。

| # | Code | 级别（PRD→模型） | 判定式 | 数据源 / 探测 | 可读文案模板（zh-CN） | Action |
|---|---|---|---|---|---|---|
| 1 | `PRINTER_UNREACHABLE` | 高 → **Error** | `∃ p ∈ PrinterConfig(!IsDeleted ∧ IsEnabled ∧ ConnectionType=="Network")`：TCP 连接 `(p.PrinterHost, p.PrinterPort ?? 9100)` 失败 / 超时 | 逐台 `Socket.ConnectAsync`（**1.5s 超时**，`Kds:Printing:ProbeTimeoutMs`，并发 4，整批截止 10s），连上立即 `Dispose`（**不发任何字节**）；结果按 `PrinterId` 缓存 30s（`Kds:Printing:ProbeCacheSeconds`），打印机写操作/改配置后失效 | `有 {n} 台打印机连不上：{names}。请检查打印机是否开机、网线和地址端口是否正确。` | `Print.Printer` |
| 2 | `PRINTER_NO_EXECUTOR` | 高 → **Error** | `∃ p ∈ PrinterConfig(!IsDeleted ∧ IsEnabled ∧ ConnectionType!="Network")`：`p.ExecutorTerminalId` 为空，或该终端不存在/`IsDeleted`/`!IsEnabled`/`!EnablePrint`，或**离线**（最近心跳超 `StoreConfig.HeartbeatThresholdSeconds`） | `PrinterConfig` + `MasterSnapshot.Terminals` + `TerminalPresenceService`（`LastHeartbeatAt` 内存态） | `有 {n} 台本地打印机没有可用的执行屏幕：{names}。请给打印机指定一台开着且允许打印的屏幕。` | `Print.Printer` |
| 3 | `RULE_WITHOUT_PRINTER` | 高 → **Error** | `∃ r ∈ PrintRule(!IsDeleted ∧ IsEnabled ∧ Trigger ≠ "None")`：`r.PrinterId` 为空 / 指向不存在或已停用或已删打印机；且其 `FallbackPrinterId`（若有）同样不可用（不存在/停用/删除） | `PrintRule` + `PrinterConfig`（一次批量读，内存字典，禁 N+1） | `有 {n} 条打印规则没有可用的打印机：{names}。这些规则命中时不会出单，请给规则选择一台启用的打印机。` | `Print.Rule` |
| 4 | `TEMPLATE_RENDER_FAIL` | 高 → **Error** | 对 `T ∈ PrintTemplate(!IsDeleted ∧ (T.IsDefault ∨ ∃ 启用 PrintRule 引用 T.TemplateId))`：用**内置样例数据**跑一次 `Kds.Printing` 布局 + 位图渲染，抛异常 / 列宽溢出 / 产出 0 字节 → Error（逐模板） | `Kds.Printing.Layout.LayoutEngine` + `Rendering.BitmapRenderer` + `FontResolver`（纯内存，不写盘、不发送、不落 `PrintJob`）；样例数据 = `PrintTestData` 同款（与 G1 共用） | `有 {n} 个打印模板渲染失败：{names}。打印这些模板会空白或报错，请检查模板内容或重新套用默认模板。` | `Print.Template` |
| 5 | `ENCODING_MISMATCH` | 中 → **Warn** | `∃ p ∈ PrinterConfig(!IsDeleted ∧ IsEnabled ∧ RenderMode=="EscPos")`：`p.Encoding` 不是 `GB18030`/`GBK`/`GB2312`（如 `UTF-8`）**且** ∃ 启用 `PrintRule` 绑定 `p` 且生效主语言（`r.PrimaryLang ?? StoreConfig.MainLang`）∈ `{zh-CN, zh-TW}` | `PrinterConfig` + `PrintRule` + `StoreConfig.MainLang` | `有 {n} 台打印机设置了不支持中文的编码：{names}。用该模式打印中文会乱码，请把编码改成 GB18030 或改用图片模式。` | `Print.Printer` |
| 6 | `QUEUE_BACKLOG` | 中 → **Warn** | `∃ p`（启用打印机）：`COUNT(PrintJob WHERE PrinterId=p.Uid ∧ Status=='Pending') > 50`（阈值 `Kds:Printing:QueueBacklogThreshold`，默认 50） | 1 条 `SELECT PrinterId, COUNT(*) FROM PrintJob WHERE Status='Pending' GROUP BY PrinterId`（走 `IX_PrintJob_Printer (PrinterId, Status)`；非热路径） | `有 {n} 台打印机的待打印任务积压超过 50 条：{names}。单据会延迟打印，请检查打印机是否卡纸或缺纸。` | `Print.Jobs` |
| 7 | `DEAD_LETTER` | 中 → **Warn** | `COUNT(PrintJob WHERE Status=='DeadLetter') > 0` | 同表 `IX_PrintJob_Status (Status, CreatedAt)`；取最近 20 条 `Uid` 进 `Refs` | `有 {n} 条打印任务已彻底失败，需要人工处理：{names}。请在打印记录里补打或关闭它们。` | `Print.Jobs` |

> **`PrinterConfig.ConnectionType` 取值**：`Network` / `Usb` / `Bluetooth`（PRD §16.7）。V1 只实现 `Network` 直连；`Usb`/`Bluetooth` 走 #2 执行终端判定（V1.1 本地代理）。`Trigger` 闭集：`OnStageComplete / OnOrderDone / OnItemCancel / OnRemind / OnStageEnter / Test / None`（`PrintJobFactory` 常量）。
> **`TEMPLATE_RENDER_FAIL` 不覆盖“字体文件缺失”**：缺字体走扩展项 `FONT_MISSING`（下列），渲染本身仍成功（回退 Noto）。

### 6.2 扩展项（`print-subsystem.md §5.4 / §9.6` 已设计；并入同一 `Printing` 类，不新增品类/不改 7 项计数）

| Code | 级别 | 判定式 | 文案（zh-CN） |
|---|---|---|---|
| `RULE_WITHOUT_TEMPLATE` | Error | 启用 `PrintRule`（`Trigger≠None`）`TemplateId` 为空 / 指向不存在或已删模板 | `有 {n} 条打印规则没有选择模板：{names}。这些规则命中时不会出单，请给规则选择模板。` |
| `TEMPLATE_NODE_UNSUPPORTED` | Error | 模板 `BodyJson` 含 V1 不支持节点（`Barcode` / `Qr`）或 `SchemaVersion != 1` | `有 {n} 个打印模板使用了当前版本不支持的内容：{names}。请改回支持的模板元素。` |
| `FONT_MISSING` | Error | 启用模板的 `FontBindingsJson`（或默认绑定）中的 `FontId` 在本机 `FontResolver` 不存在（系统字体缺失/门店字体未放） | `有 {n} 个打印模板使用的字体在本机找不到：{names}。已自动改用备用字体，建议安装字体或改选字体。` |
| `FONT_LANG_UNSUPPORTED` | Warn | 存量绑定：`FontCatalog` 的 `Langs` 不含绑定语言（新保存已在 `PrintRuleSaveValidator`/模板保存校验拦截） | `有 {n} 个打印模板给某种语言绑定了不支持的字体：{names}。该语言可能显示异常，请改选适合该语言的字体。` |
| `RENDER_MODE_DOWNGRADED` | Warn | 打印机 `RenderMode=EscPos` 但近 24h 有 `PrintJob` 被强制 `Image`（`RenderModeSource != "Printer"`） | `有 {n} 台打印机的图片模式与设置不一致：{names}。当前按图片模式出单，如不需要可在打印机设置里改回。` |
| `SECONDARY_LANG_MISSING` | Info | 近 24h `PrintJob.ContentSnapshot` 的 `Warnings` 含 `SecondaryMissing` 计数 > 0 | `近 24 小时有 {n} 张单据缺少第二语言译文。已自动不打印第二行，不影响出单。` |

> 健康页与统一响应里这 6 项与 7 项**同列表**（不分两段）；G3 门禁「打印自检 7 项」以 §6.1 为主，扩展项同样要求 `Error = 0`。

### 6.3 数据源汇总与性能

- 读：`PrinterConfig`（1 次全量）、`PrintRule`（1 次全量）、`PrintTemplate`（1 次全量）、`PrintJob`（2 条聚合：按 `PrinterId` 统计 `Pending`；`DeadLetter` 计数 + 最近 20 条）、`TerminalConfig`（来自 `MasterSnapshot`，0 查库）、`StoreConfig`（`HeartbeatThresholdSeconds`，来自 `MasterSnapshot.Store` 或 1 次读）。
- 探测：仅 `Network` 打印机的 TCP 连接（并发 4、单 1.5s、整批 10s 截止、30s 缓存）；**不做** 9100 端口以外的探测（SQL Browser 等无关）。
- 耗时 SLA：无网络探测时 ≤ 200ms（含模板样例渲染 ≤ 3 个模板 × 5ms/次）；最坏（全部打印机超时 + 达到 10s 截止）≤ 10.5s；`Health/SelfCheck` 整体带上打印探测，管理端请求超时设 30s（前端）。
- 性能/锁：只读查询、无写事务；不在屏推送/划单路径（非热路径）。

### 6.4 试打边界（写死）

| 项 | 规则 |
|---|---|
| 自检是否触发真实打印 | **否**。`PrintSelfCheckService` 与 `Health/SelfCheck` **永不**调用 `POST /api/Admin/Print/Printers/{id}/Test`、永不 `Socket.Send` 任何字节、永不创建 `PrintJob` |
| `POST /api/Admin/Print/Printers/{id}/Test` | 归打印端点实现卡（目前未实现）；仅管理端按钮/打印配置页用户点击触发；会写 `PrintJob(Trigger="Test")` 并出纸；权限 `ConfigEdit` + CSRF；失败返回 `409 PRINTER_UNREACHABLE`（print-subsystem §9.8） |
| 自检能不能“顺手试打” | **不能**（GET 无写副作用、半夜自检吐纸事故） |
| 自检发现的不可达，怎么修 | 文案提示「请检查电源/网线/地址端口」，并在 `Action="Print.Printer"` 跳打印配置页，用户自行点【试打】 |

### 6.5 `GET /api/Admin/Print/SelfCheck` 契约

- 权限 `RequireAdminSession`；无参数；`?probe=false` 可跳过网络探测（默认 `true`；诊断包打包时可传 `probe=true` 截止同 10s）。
- 响应（`Success(Item)`）：结构同 §3.7，字段换成本类：`Summary.ByCode[]`（13 个可能 Code 中失败的那些）、`Items[]`（逐实例，每 Code ≤ 50 条，截断规则同 §3.7）、`CheckedAt`、`DurationMs`、`Summary{Errors,Warnings,Infos}`、`Scale{Printers, Rules, Templates, PendingJobs, DeadLetterJobs}`。
- 统一 `Health/SelfCheck` 的 `Printing` 类：取本服务结果**按 Code 汇总**（1 条/失败 Code，`Detail` 说人话摘要，`Action` 填上表值）。

---

## 7. 语言包自检（PRD 09 §11.7.2，9 项）

### 7.1 九项逐项口径

> 基准包固定 `zh-CN.json`（C10）；目标包 `zh-TW.json`、`en-US.json`；白名单 `TemplateVocabulary.SupportedLangs = [zh-CN, zh-TW, en-US]`。`keys(P)` = JSON 顶层键集合。占位符正则（PRD §11.7.5，逐字）：`\{(?<name>[A-Za-z0-9_]+|\d+)(:[^}]*)?\}`，比较**名称集合**（忽略顺序与格式后缀）。

| # | Code | 级别 | 判定式 | 文案模板（zh-CN） | 报告字段 |
|---|---|---|---|---|---|
| 1 | `I18N_BASE_MISSING_KEY` | **Error** | `k ∉ keys(base)` 且 `k` 存在于 **≥2** 个目标包（C9） | `基准语言（简体中文）缺少 {n} 条词条，其他语言却有：{keys}` | `Lang="zh-CN"`, `Keys[]`(截 20), `TotalCount` |
| 2 | `I18N_TARGET_MISSING_KEY` | **Warn** | `∀ t`：`k ∈ keys(base)` 且 `k ∉ keys(t)` | `{langName} 缺少 {n} 条词条：{keys}。这些文字会显示成简体中文。` | `Lang=t`, `Keys[]`, `TotalCount` |
| 3 | `I18N_EXTRA_KEY` | **Warn** | `∀ t`：`k ∈ keys(t)` 且 `k ∉ keys(base)` 且 不存在其他目标包含 `k`（C9） | `{langName} 多出 {n} 条词条：{keys}。可能是拼写错误或已经不用了。` | `Lang=t`, `Keys[]`, `TotalCount` |
| 4 | `I18N_EMPTY_VALUE` | **Warn** | `∀ p ∈ {base} ∪ targets`：`k ∈ keys(p)` 且 `string.IsNullOrWhiteSpace(p[k])` | `{langName} 有 {n} 条词条的内容是空的：{keys}。相当于没翻译，屏幕上会显示成其他语言。` | `Lang=p`, `Keys[]`, `TotalCount` |
| 5 | `I18N_PLACEHOLDER_MISMATCH` | **Error** | `∀ t`：`k ∈ keys(base) ∩ keys(t)` 且 `Placeholders(base[k]) ≠ Placeholders(t[k])` | `{langName} 有 {n} 条词条的变量占位不一致：{keys}。运行时可能显示错位或报错，已自动改用简体中文显示。` | `Lang=t`, `Keys[]`, `TotalCount` |
| 6 | `I18N_PACK_PARSE_FAIL` | **Error** | 文件不存在 / JSON 解析失败 / 重复键 / 值非字符串 / `key` 为空 或 值不是字符串（顶层非对象）；对 `base` 与 targets；对 `ScreenLangPack.PackJson` 同样适用（解析失败） | `语言包文件解析失败：{files}。请重新安装或修正语言包文件。` | `Lang`, `Keys[]`（文件/覆盖 Uid）, `TotalCount` |
| 7 | `I18N_LANG_NOT_WHITELISTED` | **Warn** | `langDir` 下文件名 stem（`*.json`）∉ 白名单；或 `ScreenLangPack.Lang` ∉ 白名单；或 `StoreConfig.DefaultLang`/`MainLang`、`TerminalConfig.CurrentLang` ∉ 白名单 | `发现未约定使用的语言代码：{names}。这些语言不会被加载，请检查配置或文件命名。` | `Lang`(非法码), `Keys[]`（来源描述，如 `ScreenLangPack:{uid}`） |
| 8 | `I18N_OVERRIDE_INVALID` | **Warn** | `∀ o ∈ ScreenLangPack(!IsDeleted)`：`o.PackJson` 可解析但 `∃ k ∈ keys(o.PackJson)` 且 `k ∉ keys(base)` | `门店语言覆盖有 {n} 条词条在内置语言包里不存在：{keys}。这些覆盖不会生效。` | `Lang=o.Lang`, `Keys[]`, `TotalCount` |
| 9 | `I18N_VALUE_TOO_LONG` | **Info** | `∀ p ∈ {base} ∪ targets`：`value.Length > 200`（`string.Length`，UTF-16 码元） | `{langName} 有 {n} 条词条文字过长（超过 200 字）：{keys}。可能撑破按钮或版面。` | `Lang=p`, `Keys[]`, `TotalCount` |

**判定细节（实现必须照此）**：

- **`base` 自身解析失败**（#6）：只报 `I18N_PACK_PARSE_FAIL`（`Lang="zh-CN"`），**跳过 #1/#2/#3/#4/#5/#9 对 base 的比对**（`base` 视为空 map 会让 #2/#3 爆 1099 条噪声）；仍执行 #6 对目标包、#7、#8。
- **重复键检测**：`System.Text.Json` 默认后者覆盖前者、不报错——必须用 `Utf8JsonReader`（或 `JsonDocument` 后枚举属性去重）显式检出同名 key → `I18N_PACK_PARSE_FAIL`（`Reason=DuplicateKey:{key}`）。值非 `String`（number/object/array/bool/null）→ `I18N_PACK_PARSE_FAIL`（`Reason=NonStringValue:{key}`）。
- **#1 与 #3 互斥**（C9）；**#2 与 #3 对同一 key 不会同时出现**（一个 `∉ keys(t)`，一个 `∈ keys(t)`）。
- **截断**：每个 `(Code, Lang)` 的 `Keys[]` 最多 **20** 条（PRD §11.7.5-3）+ `TotalCount` 为真实总数 + `Truncated = TotalCount > 20`。`Items[]` 最多 50 条（Code × Lang 组合最多 9×3=27 条，天然低于 50）。
- **级别汇总**：`I18N_VALUE_TOO_LONG` 为 `Info`，不计入 `Errors` / `Warnings`。

### 7.2 读取三份语言包：`LanguagePackCatalog`（共享单例）

- 落点：`src/Kds.Infrastructure/I18n/LanguagePackCatalog.cs`（单例，`IReadOnlyDictionary<string, string> GetPack(string lang)` / `IReadOnlyDictionary<string, string?> LoadAll()` / `Reload()`），复用 `AdminReportService.FindDirectory` 的探测顺序（C12）：
  1. `Path.Combine(AppContext.BaseDirectory, "lang")`（`Kds.Api.csproj` 已把三份复制到 `lang/`）
  2. 从 `AppContext.BaseDirectory` 与 `Directory.GetCurrentDirectory()` 各向上最多 8 层找 `docs/Design/lang/zh-CN.json`
  3. 都找不到 → 返回空目录标记（自检报 `I18N_PACK_PARSE_FAIL`（`Reason=PackDirectoryNotFound`），不抛）
- 可选覆盖：`Kds:I18n:PackDir`（配置键，绝对/相对 exe 目录）——测试把三份包指向临时目录（制造缺 key/占位符错位）时用；不改仓库语言包。
- 缓存：首次访问读盘并缓存；`Reload()` 供测试/后续热更新；**不在每次请求读盘**。
- 读取失败（IO 异常/权限）→ 捕获，记录 `I18N_PACK_PARSE_FAIL`（Error），不抛。
- 语言展示名（文案里的 `{langName}`）：`zh-CN`→`简体中文`，`zh-TW`→`繁體中文`，`en-US`→`English`（代码常量，不走语言包——自检自身不能依赖被检查的语言包）。

### 7.3 结果留存与 `OperationLog` 口径

| 时机 | 行为 |
|---|---|
| Master 启动（`InitializeAsync` 末尾）+ 终端加载语言包后 | 跑一次自检（`I18nSelfCheckService.RunAsync(recordLog: true)`）；**只告警不阻塞**；结果存内存 `I18nSelfCheckCache`（最近一次报告，供 `/api/Admin/I18n/SelfCheck` 快速返回）；写 **1 行** `OperationLog` |
| 手动 / 定时 | `GET /api/Admin/I18n/SelfCheck` 实时重算（读缓存包，纯内存 < 10ms），**不写** `OperationLog`（GET 无写副作用）；`GET /api/Admin/Health/SelfCheck` 同 |
| 终端 `ConfigChanged` 后 | 终端的语言自检在**前端/终端**做（本卡不改前端；数据来自同一个 `/api/Admin/I18n/SelfCheck` 响应即可），不涉及后端写 |

`OperationLog` 行（`OperationLog` 实体字段：`Uid/StoreId/TerminalId/OperatorName/Action/Result/Remark/AfterState/BusinessDate/OccurredAt/CreatedAt`）：

| 字段 | 值 |
|---|---|
| `Action` | `"I18nSelfCheck"` |
| `OperatorName` | `"System"` |
| `Result` | `Errors>0` → `"Rejected"`；否则 `Warnings>0` → `"Warn"`；否则 `"Success"`（与 `Maintenance` 记录同风格；`Result` 是字符串列无枚举约束） |
| `AfterState` | `"E:{errors};W:{warnings};I:{infos};L:{langs}"`（≤ 200 字符；不写 key 原文避免刷日志） |
| `Remark` | `"startup"`（仅启动自动跑写；手动不写） |
| `BusinessDate` | `BusinessDay` 当日（启动时 `StoreConfig.BusinessDayStartHour` 现算；表无 SM 时 `null` 可接受） |
| `TerminalId` | `null` |

- 运行期行为（PRD §11.7.3）：**占位符不匹配的 key 强制回退基准语言**（`LanguagePackCatalog.GetString(lang, key)` 先查目标包、命中占位符不匹配列表则回退 `base` → key 原文）；缺 key 走既有回退链；屏上不显示警告，仅管理端可见。
- **CI/开发严格模式**：`I18nSelfCheckService.Evaluate(...)` 是纯函数，G1 测试直接调用断言 `Errors==0 && Warnings==0`（§9）。

### 7.4 `GET /api/Admin/I18n/SelfCheck` 契约

- 权限 `RequireAdminSession`；无参数。
- 响应（`Success(Item)`）：

```json
{
  "ErrorCode": "OK",
  "Item": {
    "CheckedAt": "2026-12-29T10:15:00+08:00",
    "DurationMs": 4,
    "BaseLang": "zh-CN",
    "Langs": ["zh-CN", "zh-TW", "en-US"],
    "KeyCounts": { "zh-CN": 1099, "zh-TW": 1099, "en-US": 1099 },
    "Summary": { "Errors": 0, "Warnings": 12, "Infos": 0 },
    "Items": [
      {
        "Code": "I18N_TARGET_MISSING_KEY", "Level": "Warn", "Category": "I18n",
        "Lang": "en-US", "Message": "English 缺少 12 条词条：screen.cook.newOrder, common.reprint, …。这些文字会显示成简体中文。",
        "Keys": ["screen.cook.newOrder", "common.reprint"],
        "TotalCount": 12, "Truncated": true
      }
    ],
    "LastRunAt": "2026-12-29T09:00:00+08:00", "LastRunResult": "Warn"
  }
}
```

- `Keys[]` 最多 20 个（按 key 字典序稳定取前 20）；`Truncated = TotalCount > 20`。
- 语言包目录找不到时：`Items` 只含 1 条 `I18N_PACK_PARSE_FAIL`（Error，`Detail`：“内置语言包目录不存在”），其余为空，200（不是 500）。

---

## 8. 统一健康检查出口（5 → 8 类）

### 8.1 类别清单与顺序（固定）

`HealthSelfCheckAggregator.CategoryOrder`（常量数组，**只增不改顺序**）：

```
1 Voice   2 Archive   3 Logs   4 Database   5 CrossDay   6 Routing   7 Printing   8 I18n
```

- 每类结构不变：`HealthSelfCheckCategoryDto{ Category, Errors, Warnings, Items[] }`；`Errors/Warnings` 仍为 `Items` 中 `Level == "Error"` / `"Warn"` 的条数（既有断言 `Errors == items.Count(...)` 继续成立）。
- 新增 3 类由 `HealthSelfCheckAggregator` 调 `RoutingSelfCheckService` / `PrintSelfCheckService` / `I18nSelfCheckService` 得到，**每类自己 try-catch**（异常 → 该类 `Items` = 1 条 `{Code:"<X>SelfCheckFailed", Level:"Error", Category, Detail:"自检执行失败：{message}"}`，不拖垮整体；与现有 5 类同模式）。
- 统一 `Health/SelfCheck` 的每类条目 = **每失败 Code 1 条汇总项**（`Detail` = 该 Code 的汇总中文文案；`Code` = 稳定 Code；`Level`；`Category`；`Action` 可选）。`I18n` 类额外允许同一 Code 每 Lang 1 条（最多 3 条/Code，例如 `I18N_TARGET_MISSING_KEY` 对 `zh-TW` 与 `en-US` 各 1 条，`Detail` 前缀带上语言名）——因为告警是分语言的（PRD 11.7.4 示例即 `Lang` 维度）。
- `Database` 类**追加** 1 条（来自连接解析）：`DbConnectionFileInvalid`（Error，`Detail` 说人话，如「数据库连接配置已损坏，当前使用的是临时本地数据库，请联系实施人员重新配置。」；仅 Console 降级时出现；Service 降级则进程已退出无此页）。`Action="Setup.DbSetup"`。
- 返回值 `HealthSelfCheckResponse{CheckedAt, Categories}` 形状不变（`CheckedAt` = `TimeProvider` 本地时间带时区，秒级 ISO 8601）。

### 8.2 唯一实现：`HealthSelfCheckAggregator`

- 新文件 `src/Kds.Api/Health/HealthSelfCheckAggregator.cs`（scoped）+ `Health/HealthCategoryNames.cs`（8 个常量）。
- 构造注入：`VoiceSelfCheckService`、`ArchiveSelfCheckService`、`MaintenanceSelfCheckService`、`CrossDayScanService`、`RoutingSelfCheckService`、`PrintSelfCheckService`、`I18nSelfCheckService`（后三者新）。
- `Task<HealthSelfCheckResponse> BuildAsync(CancellationToken)`：按 `CategoryOrder` 逐个 try-catch 产出 `HealthSelfCheckCategoryDto`。
- **两处调用**：`VoiceEndpoints` 的 `GET /api/Admin/Health/SelfCheck`（响应直出 `HealthSelfCheckResponse`，**不加 `ErrorCode` 信封**——保持现状，前端 E2E 已按直出解析）；`DiagnosticsPackageService.BuildHealthAsync`（`health.json` 与之**完全同构**，替换其现有私有 5 类拼装）。`GET /api/Admin/Health/SelfCheck/Report` 第三处调用。
- 既有 5 类实现**不动**（`VoiceSelfCheckService` 等的 Code/Level/Detail 原样），只把拼装搬到聚合器。

### 8.3 既有测试断言同步要求（实现卡必须逐条改，不许“删了断言了事”）

| 测试文件 / 位置 | 现断言 | 改为 |
|---|---|---|
| `tests/Kds.Api.Tests/CrossDayTests.cs:949` | `new[] { "Voice","Archive","Logs","Database","CrossDay" }` 全等 | 追加 `"Routing","Printing","I18n"`（8 项全等） |
| `tests/Kds.Api.Tests/DiagnosticsApiTests.cs:606` | `foreach (expected in {Archive,CrossDay,Logs,Database}) Assert.Contains` | 期望集扩到 8 类（或断言 `CategoryOrder` 全等） |
| `tests/Kds.Api.Tests/DiagnosticsApiTests.cs:127-135` | `health.json` 与 live `Health/SelfCheck` 类别数组相等 | 仍成立（同源聚合器）；若 `Printing` 探测结果 30s 缓存导致两次 `Items` 细节不同，只比 `Category` 名数组 + 每类 `Errors/Warnings` 不变式（**不**逐条 Detail 比） |
| `tests/Kds.Api.Tests/MaintenanceTests.cs` | 按 `Category=="Logs"` / `"Database"` 取类（已非全等） | 无需改；新增断言 `Routing/Printing/I18n` 存在可不加（归新测试类） |
| `tests/Kds.Api.Tests/VoiceTemplateAdminTests.cs:1141-1176` | 按类取 `Voice` | 无需改（若出现全等断言则同 CrossDay 处理） |
| `tests/Kds.Api.Tests/ArchiveSelfCheckServiceTests.cs` | `Contains(category=="Voice"/"Archive")` | 无需改 |
| `tests/Kds.Api.Tests/AdminAccessGateTests.cs` | 写端点计数（当前 30）与路径清单 | **新增只读端点不增加写计数**；若加 `POST /api/Admin/Setup/TestDb`（POST 但未初始化可匿名）需显式加入例外清单并在测试注释写明（D23）；`GET Routing/*` / `Health/SelfCheck/Report` / `Config/Snapshot/Export` 的 `AdminEndpointPolicy` 需在策略断言表补行 |
| `tests/web/e2e/*`（健康页现有断言） | 诊断页 5 类卡片 | 前端卡改 8 类分组；本阶段前端不改 → 现有 E2E **允许继续 5 类断言直到前端卡**？**不行**：后端加 3 类后若 E2E 断言「恰好 5 类」会红。核对现有 E2E：`admin-archive-logs.spec.ts` D4 只断言 5 类卡片存在（非全等）→ 不破；如为全等，前端卡同步改（实现卡跑 `npm test --prefix tests/web` 确认） |

### 8.4 `GET /api/Admin/Health/SelfCheck/Report`（结论：**本期做 CSV，不做 PDF**）

- 路径：`GET /api/Admin/Health/SelfCheck/Report?format=csv`（`format` 缺省 `csv`，大小写不敏感；`pdf` 或其它 → `400 VALIDATION_FAILED` `Reason=InvalidFormat`，`ErrorMessage="当前版本支持导出 CSV 报告"`）。
- 权限：`RequireAdminSession`（现场 G3 由店长/实施账号导出签收；需 `DiagnosticsExport` 还是任一管理端？**定 `RequireAdminSession`**——与健康页同权限，签收不需要高权限；Q5 可改）。
- 行为：调 `HealthSelfCheckAggregator.BuildAsync`（live 计算，含打印探测 ≤ 10.5s）→ 流式 CSV：
  - 响应头：`Content-Type: text/csv; charset=utf-8`、`Content-Disposition: attachment; filename="selfcheck-report-{yyyyMMdd-HHmmss}.csv"`、`X-Kds-ErrorCount`、`X-Kds-WarnCount`、`X-Kds-ItemCount`、`Cache-Control: no-store`。
  - UTF-8 BOM + CRLF；列：`类别,级别,检查项说明,问题说明`（`Category, Level, Detail, Code` → 顺序：`类别,级别,代码,说明`；**代码列保留**（给实施排查）但门店签字看说明列）。
  - 头部 4 行元信息注释（`#` 前缀）：`#KDS 自检报告`、`#导出时间,{ISO}`、`#门店,{StoreName}`、`#汇总,Error={e},Warn={w},Info={i}`。
  - 末行：`#签收,门店负责人：____________,日期：____________`（给打印后手签）。
  - 流式：逐条写、每 100 行 flush；≤500 行（8 类上限）内存 O(1)。
- 写 `OperationLog(Action="SelfCheckReport", OperatorName=当前登录账号, Result="Success", AfterState="E:{e};W:{w}", Remark="format:csv")`（1 行；`GET` 但导出是留痕动作，与 `DiagnosticsExport` 一致——**特例**，需在实现卡注释说明）。
- 不落表（无 `SelfCheckReport` 表，§12）。
- 前端健康页「导出报告CSV」按钮 = 该端点；「导出PDF」按钮本期隐藏（前端卡处理）。

### 8.5 前端健康页字段需求（只说字段，不改前端；留前端卡）

| 需求 | 字段 |
|---|---|
| 总览 | `Categories` 各项 `Errors` / `Warnings` / `Items.length` 求和；`CheckedAt` 显示「上次自检」 |
| 按类别分组折叠（固定顺序 8 类） | 前端按 `CategoryOrder` 常量 + 附录 A 的中文类别名渲染；缺失的类别不显示（但后端恒返 8 类） |
| 每条问题 | `Level`（配色+徽标，不只靠颜色）、`Detail`（人话）、`Action`（可选）→ 按钮【去修复】映射到管理端路由：`Config.Station→档口配置`、`Config.Terminal→屏幕配置`、`Config.Table→桌台管理`、`Config.Dish→品项管理`、`Print.Printer/Print.Rule/Print.Template/Print.Jobs→打印配置对应 Tab`、`Setup.DbSetup→提示“运行 Kds.DbSetup.exe”`（不跳路由） |
| 问题清单按检查项固定行 | 每类可显示「N 项检查」中未通过项；通过项折叠为「其余 X 项通过」（前端用附录 A 的 10/7+6/9 清单 key 补全） |
| 立即自检 | 重新 `GET /api/Admin/Health/SelfCheck` |
| 导出报告 | `GET /api/Admin/Health/SelfCheck/Report?format=csv` 下载 |
| 路由下钻 | 跳 `B-19 路由矩阵`（`GET /api/Admin/Routing/Matrix`）与 `Trace` |

---

## 9. 发布门禁 G1 / G2 / G3 与 ConfigSnapshot

### 9.1 结论

| 门禁 | 何时 / 谁 | 本期做不做 | 落点 |
|---|---|---|---|
| **G1 构建门禁** | 每次 `dotnet test`（CI） | **本期做** | 新增 `tests/Kds.Api.Tests/SelfCheckGateTests.cs`（或 `tests/Kds.Printing.Tests/SelfCheckGateTests.cs` + Api 侧语言包）：① 语言包 9 项严格：`Errors==0 && Warnings==0`（PRD 11.7.3 严格模式；当前三份包 1099 键、0 空值、无 >200 长值（已实测）；若占位符/多余键/空白报 Warn → **实现卡修语言包 JSON**（允许，属于实现卡范围））；断言用 `I18nSelfCheckService.Evaluate(realCatalog)`；② 打印模板渲染：3 个种子模板 × 58/76/80 × `Single` × 默认字体样例渲染 0 异常 0 溢出（复用 `Kds.Printing.Tests` 现有渲染夹具，加一个汇总用例调用 `PrintSelfCheckService` 的模板渲染部分）；③ 契约用例集（既有测试已覆盖，不新增） |
| **G2 发布门禁** | 打发布包前 | **本期做（轻量）** | 仓库新增 `docs/Design/reference/ConfigSnapshot.reference.json`（**参考门店快照**，由种子库导出 + 脱敏；实现卡生成并入库）+ `SelfCheckGateTests` 里一个用例：读该快照 → 组装 `RouteModel`（不连 DB）→ `RouteResolver.EvaluateSelfCheck` → 断言 `Errors==0`（参考配置本身必须无致命/高危；`Info` 的 `AUTO_CREATED_TABLE` 允许存在）。**不引 CI 新步骤**（`dotnet test` 即跑） |
| **G3 现场门禁** | 装店完成、营业前 | **本期不做新机制**（已有能力：Health 页 + CSV 报告 + 签收列）；装店 SOP 由 `KDS-实施检查表.md` 承载 | `Health/SelfCheck` 8 类 + `Report` CSV + 签收行；G3 要求「Error=0，Warn 签收」由实施单勾选（文档本体不动） |

### 9.2 `ConfigSnapshot.json` 导出契约（**导出本期做；导入本期不做**）

- 路径：`GET /api/Admin/Config/Snapshot/Export`（`RequireAdminSession`；只读）。
- 响应：`Content-Type: application/json; charset=utf-8`、`Content-Disposition: attachment; filename="ConfigSnapshot-{StoreId}-{yyyyMMdd-HHmmss}.json"`、`Cache-Control: no-store`；**不套 `{ErrorCode}` 信封**；UTF-8 无 BOM、PascalCase、时间 ISO 8601 带时区（秒级）。
- 内容（PRD 09 §11.7.6；**剔除敏感**）：

```json
{
  "SnapshotVersion": "1.0",
  "StoreId": "S001",
  "ExportedAt": "2026-12-29T10:30:00+08:00",
  "StoreConfig": { /* StoreConfig 全列，敏感列剔除 */ },
  "Stations": [ { "StationId": "…", "StationCode": "ST-HTC01", "Name": "…", "SortOrder": 1, "IncludeTypeIds": "…", "ExcludeItemIds": null, "IncludeItemIds": null, "IsEnabled": true } ],
  "TerminalConfigs": [ { "TerminalId": "…", "TerminalCode": "…", "TerminalName": "…", "TerminalType": "Station", "Role": "Cook", "VisibleStages": "Cook", "StationIds": "…", "TableIds": null, "TableAreaIds": null, "IsEnabled": true, "EnableOperate": true, "PaneLayout": "Single" } ],
  "TerminalPanes": [],
  "PrintRules": [ /* 全列，无敏感 */ ],
  "PrintTemplates": [ /* 全列，含 BodyJson/FontBindingsJson；不含任何密钥 */ ],
  "Workflows": [ /* 全列，无敏感 */ ],
  "DishTypes": [ /* Uid/TypeCode/TypeName/ParentTypeId/SortOrder/DefaultStagePath/… */ ],
  "DishItems": [ /* Uid/ItemCode/ItemName/DishTypeId/SaleMode/QtyStep/Unit/IsEnabled/IsSoldOut/SortOrder/… */ ],
  "DiningTables": [ /* Uid/TableCode/TableName/AreaName/SortOrder/IsEnabled/IsAutoCreated/ExternalTableId */ ],
  "ScreenLangPacks": [ /* Uid/TerminalId/Lang/PackJson/Version（覆盖包本身无密钥） */ ]
}
```

- **必剔除**（导出前显式删列，不靠正则）：`TerminalConfig.DeviceKey`、`StoreConfig.HqStoreToken`、`StoreConfig.HqEndpoint` 的 userinfo、`StoreConfig.PosRoleMapJson` 不剔（非敏感）——其余口令字段不存在于配置表；**不导出** 订单/明细/日志/打印任务/账号/会话/语音模板（PRD 表「不包含」）；**不导出** `connection.json`/连接串/密码。
- **敏感兜底**：导出后用 `DiagnosticsRedaction.RedactJson`（实现卡复用 `DiagnosticsRedaction` 的键名规则）再扫一遍，键名命中 `password|pwd|token|secret|apikey|connectionstring|devicekey|authorization` → `"***"`。
- 不写 `OperationLog`（只读导出；诊断包写入已有）。
- **导入**：`POST /api/Admin/Config/Snapshot/Import` 本期**不实现**（返回 404，路由不注册）；原因：需要冲突确认 UI、逐表覆盖事务、与 POS 主数据（`MenuRevision`/`StoreId`）交互、失败回滚，且 G2/G3 均不需要；留 V1.1 契约位（PRD 08 行保留，实现卡注释说明）。

---

## 10. `connection.json` 与连接配置解析

### 10.1 位置

| profile | DataRoot | `connection.json` 路径 |
|---|---|---|
| Service（`KdsMaster` Windows 服务） | `%ProgramData%\Kds` | `%ProgramData%\Kds\connection.json` |
| Console（开发 / 命令行） | `<exe 目录>` | `<exe 目录>\connection.json` |
| 显式覆盖 | — | `Kds:ConnectionFile`（配置键，绝对路径或相对 exe 目录）优先（测试 / 异机部署） |

统一公式：`ConnectionFilePath = 配置了 Kds:ConnectionFile ? Resolve(exeDir, 值) : Path.Combine(paths.DataRoot, "connection.json")`（`KdsRuntimePaths` 已有 `DataRoot`，`KdsApiOptions` 增 `ConnectionFilePath` 属性）。

### 10.2 JSON schema（全字段，PRD 10 §13.10.5）

```json
{
  "schemaVersion": 1,
  "provider": "SqlServer",
  "server": "192.168.1.10\\SQLEXPRESS",
  "database": "Kds_S001",
  "authMode": "SqlLogin",
  "user": "kds_user",
  "passwordProtected": "AQAAANCMnd8BFdERjHoAwE...",
  "encrypt": true,
  "trustServerCertificate": false,
  "configuredAt": "2026-10-21T09:12:33+08:00",
  "configuredBy": "SETUP-TOOL",
  "sqlitePath": null
}
```

| 字段 | 类型 | 必填 | 说明 / 校验 |
|---|---|---|---|
| `schemaVersion` | int | 是 | 当前只认 `1`；其它 → 文件视为无效（`Invalid`） |
| `provider` | string | 是 | `SqlServer` / `Sqlite`（大小写不敏感；其它 → 无效） |
| `server` | string | SqlServer 必填 | `主机\实例名` / `主机,端口` / `IP,端口`；长度 ≤ 256；空白 → 无效 |
| `database` | string | SqlServer 必填 | 库名；`^[A-Za-z_][A-Za-z0-9_]{0,63}$`（防注入，C17）；不满足 → 无效 |
| `authMode` | string | SqlServer 必填 | `SqlLogin` / `Windows`；其它 → 无效 |
| `user` | string | `authMode=SqlLogin` 时必填 | ≤ 128 |
| `passwordProtected` | string | `authMode=SqlLogin` 时必填（除非密码为空——空密码允许，字段为 `""`/null） | DPAPI **LocalMachine** 加密后的 Base64；解密失败 → `DecryptFailed` |
| `encrypt` | bool | 否（缺省 `true`） | 映射 SQL Server `Encrypt=True/False`（PRD §13.10.2 高级勾选） |
| `trustServerCertificate` | bool | 否（缺省 `false`） | 映射 `TrustServerCertificate=True/False` |
| `configuredAt` | string | 写时必填 | ISO 8601 带时区（秒级）；读不校验格式 |
| `configuredBy` | string | 写时必填 | `SETUP-TOOL`（DbSetup）/ `API`（若未来端点写；本期不会写）/ 自定义；≤ 64 |
| `sqlitePath` | string? | 否 | 见 §10.7 |

- 反序列化：`JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = Skip, AllowTrailingCommas = true }`；**未知字段忽略**（向前兼容）；`provider=Sqlite` 时 `server/database/authMode/user/passwordProtected` 忽略。
- 写：`JsonSerializerOptions { WriteIndented = true }`；**不写注释**（PRD 示例里的 `//` 注释只是说明）；写临时文件 `connection.json.tmp` → `File.Move(..., overwrite:true)` 原子替换（避免半写坏文件）。

### 10.3 DPAPI `LocalMachine`（与 `DeviceKeyProtection` 不同，另建）

- 落点：`src/Kds.Infrastructure/Setup/DbConnectionProtection.cs`（静态类，Windows 专用 Win32 P/Invoke `crypt32.dll` `CryptProtectData` / `CryptUnprotectData`，写法参照 `Kds.App/Core/DeviceKeyProtection.cs`）。
- 参数：
  - `dwFlags = CRYPTPROTECT_LOCAL_MACHINE (0x4) | CRYPTPROTECT_UI_FORBIDDEN (0x1)` → 同一台机器任何账号/服务账号可解（服务运行账号与 DbSetup 管理员账号不同，这是选 LocalMachine 的原因）；**拷贝到别的机器解不开**。
  - `szDescription = "Kds.DbConnection"`；`pOptionalEntropy` = 固定 16 字节常量（如 `"Kds.DbConn.v1\0\0"` 的 UTF-8），加密解密两侧同一常量。
  - 明文 = DB 登录密码（UTF-8）；输出 Blob → Base64 字符串存入 `passwordProtected`；空密码 → `""`。
- API：`string Protect(string plaintext)`（失败抛 `InvalidOperationException`，DbSetup 捕获显示）；`bool TryUnprotect(string? base64, out string plaintext, out string? error)`（失败不抛，`error` 带 Win32 错误码 + 人话）。
- 安全边界（写进文档/注释）：LocalMachine DPAPI 只防“配置文件拷走/被 Git 提交后直接可用”，**不防本机高权限进程**；本机防线是 ACL（§10.4）。
- 非 Windows 平台：方法直接返回失败（`PlatformNotSupportedException` 包装为 error）；测试只在 Windows 跑（CI/本机 Win11）。

### 10.4 ACL（文件权限）

- `connection.json` 写入后（DbSetup，管理员权限）设置：
  - **关闭继承**（`SetAccessRuleProtection(isProtected: true, preserveInheritance: false)`）
  - 允许：`BUILTIN\Administrators` = FullControl；`NT AUTHORITY\SYSTEM` = FullControl；`NT SERVICE\KdsMaster` = Read（服务默认虚拟账号；服务改用其它账号时需额外授予，见 §11.9）
  - 拒绝其他所有（`Users`/`Authenticated Users` 不授予）
- 等价 `icacls`（文档/运维参考）：
  ```
  icacls "%ProgramData%\Kds\connection.json" /inheritance:r /grant:r "BUILTIN\Administrators:(F)" "NT AUTHORITY\SYSTEM:(F)" "NT SERVICE\KdsMaster:(R)"
  ```
- 读侧：Service 以运行账号打开文件，权限不足 → 捕获 `UnauthorizedAccessException` → 按“不可读”处理（Service 拒绝启动，Console 降级）；错误文案指向“请以管理员运行 Kds.DbSetup.exe 重新保存数据库配置”。
- 目录：`<DataRoot>` 本身的 ACL 由安装脚本负责（`v2-windows-service-wpf-shell §` 已定），本方案不改目录 ACL。

### 10.5 组合根优先级链（唯一真值）

`KdsApiOptions.FromConfiguration` 内新增 `ConnectionResolver.Resolve(configuration, paths, env)`，返回 `{ Provider, ConnectionString, Source, FileStatus, FilePath }`：

| 优先级 | 来源 | 判定 | `Provider` | `ConnectionString` | `Source` |
|---|---|---|---|---|---|
| **1** | 环境变量 `KDS_DB_CONNECTION`（非空白） | 值即 ADO.NET SQL Server 连接串 | **强制 `SqlServer`**（忽略 `Kds:Provider` / `connection.json`） | 原值 | `Environment` |
| **2** | `connection.json`（存在且解析/解密成功且字段合法） | 见 §10.2 | 文件 `provider` | `SqlServer`：`Server=…;Database=…;` + (`User Id=…;Password=…;` 或 `Integrated Security=True;`) + `Encrypt=…;TrustServerCertificate=…;MultipleActiveResultSets=False;`（`Microsoft.Data.SqlClient.SqlConnectionStringBuilder` 构造，**不手拼字符串**）；`Sqlite`：`Data Source=<sqlitePath 解析结果>` | `ConnectionFile` |
| **3** | `appsettings.json` / `<DataRoot>\config\kds.json` 的 `ConnectionStrings:Kds` 或 `Kds:ConnectionString` + `Kds:Provider` | 现状逻辑（`KdsApiOptions.cs:197-201`） | 配置 `Kds:Provider`（缺省 `Sqlite`） | 配置值 / 按 provider 默认构造 | `Config` |
| **4** | 默认 | 无任何显式配置 | `Sqlite` | `Data Source=<DataRoot>\data\kds.db`（自动建目录） | `Default` |

- 环境变量前缀：`KdsApiHost.EnvironmentVariablePrefix = "KDS_"`——`KDS_DB_CONNECTION` 是**无下划线前缀的独立变量名**（PRD 13.10.5 原文），不参与 `Kds:*` 映射；`Configuration["KDS_DB_CONNECTION"]` 能直接读到（`AddEnvironmentVariables("KDS_")` 会把它作为 `DB_CONNECTION` 键？——实现**不依赖**配置层，直接 `Environment.GetEnvironmentVariable("KDS_DB_CONNECTION")` 读取，测试可注入 `Func<string,string?>`）。
- 冲突提示：`KDS_DB_CONNECTION` 存在但 `connection.json` 也指向不同 server/database → 启动日志 **Warn** 一行「环境变量连接串覆盖了配置文件（server=…;database=…）」（不打印密码/用户名）。
- `connection.json` 存在且 `provider=Sqlite`：覆盖 `appsettings` 的 `Kds:Provider`（允许 DbSetup 把门店从 SqlServer 切回 SQLite；§11.10 说明不含数据迁移）。
- 测试构造（`new KdsApiOptions{...}`）**不经过** `FromConfiguration` → 现有 ~700 个 Api 测试零影响（C16）。

### 10.6 缺失 / 损坏 / 解密失败时的行为矩阵（写死）

| 情形 | `FileStatus` | Console profile | Service profile |
|---|---|---|---|
| 文件不存在 | `None` | 走优先级 3/4（默认 SQLite）→ 正常启动；`Source=Default`/`Config` | 同 Console 走向 3/4；若最终 `Provider=SqlServer` 而无连接串 → **拒绝启动**（现状抛异常；文案改为中文可读：「尚未配置数据库连接。请运行 Kds.DbSetup.exe 完成数据库设置。」；CrashLog + EventLog + 退出码 1） |
| 文件存在但 JSON 非法 / 未知 `schemaVersion` / 字段缺失或非法（`database` 名不合法等） | `Invalid` | **降级**：记 Error 日志（带人话 + 文件路径）→ 忽略文件 → 走优先级 3/4（默认 SQLite）→ 正常启动 | **拒绝启动**：CrashLog + EventLog，退出码 1；日志/事件日志消息：「数据库配置文件（connection.json）损坏：{原因}。请以管理员身份运行 Kds.DbSetup.exe 重新配置。」 |
| Base64 非法 / DPAPI 解密失败（换机/换账户/被篡改） | `DecryptFailed` | **降级**同 `Invalid` | **拒绝启动**，消息：「数据库连接密码无法解密（配置文件可能来自其他电脑或被修改）。请以管理员身份运行 Kds.DbSetup.exe 重新配置。」 |
| 文件不可读（ACL 拒绝） | `Unreadable` | 降级同 `Invalid` | 拒绝启动，消息：「无法读取数据库配置文件（权限不足）。请以管理员身份运行 Kds.DbSetup.exe 重新保存。」 |
| 文件有效但数据库连不上（网络/账号/库不存在） | `Ok` | **不降级**（配置本身有效）：启动时 `InitializeAsync` 迁移失败 → 抛 → CrashLog + 退出码 1（现状）；不自动回落 SQLite（防止“表面能跑、其实连的是另一份库”） | 同左（**不在启动时静默切 SQLite**） |
| 环境变量 `KDS_DB_CONNECTION` 存在（无论文件如何） | 文件状态不参与 | 用 env；正常启动/连不上按上两行 | 同左 |

- **Console 降级不写、不删 `connection.json`**（只读），下次启动仍会尝试读它；健康检查 `Database` 类出 `DbConnectionFileInvalid`（Error）提醒开发者/实施；启动日志 Warn 一行「已忽略损坏的 connection.json，使用临时 SQLite 默认库」。
- 降级后的 `Process` 仍监听 :5000，但**数据是新的空 SQLite** → 文档/SOP 强调 Service 不做降级（D19）。
- `KdsApiOptions` 新增只读状态（供 `DbStatusService` / `Database` 自检 / 启动日志）：`ConnectionSource`（`Environment|ConnectionFile|Config|Default`）、`ConnectionFileStatus`（`None|Ok|Invalid|DecryptFailed|Unreadable`）、`ConnectionFilePath`、`ConnectionError`（脱敏后原因）。

### 10.7 `sqlitePath` 语义

| 取值 | 语义 |
|---|---|
| `null` / 空 | 缺省 `<DataRoot>\data\kds.db`（现状路径；`DataRoot` 由 profile 决定） |
| 相对路径（如 `data\\kds.db`） | 相对 `<DataRoot>` 解析（`KdsRuntimeProfile.ResolveAgainst(DataRoot, value)`） |
| 绝对路径（如 `D:\KdsData\kds.db`） | 原样规范化；父目录不存在时启动时自动创建（现状 `BuildDefaultConnectionString` 行为：Console 自动建目录；Service 同样） |
| `provider=SqlServer` 时 | 必须为 `null` 或被忽略（不报错，读时忽略；DbSetup 写 SQL Server 时写 `null`） |
| `sqlitePath` 指向不存在文件 | 正常：SQLite 首次启动自动建库 + 迁移 + 种子（PRD 13.10.1）；是否自动创建**由启动流程决定**（`KdsDatabaseInitializer` 现状） |
| 归档/日志/备份根 | 不随 `sqlitePath` 变（仍按 `Kds:ArchivePath` / `<DataRoot>\logs` / `backup`；`ArchiveRootPath` 缺省取主库目录，SQLite 下跟随 `sqlitePath` 所在目录——现状 `ResolveSqliteDatabaseDirectory` 已这样） |

### 10.8 改配置需停服 / 生效时机

- 运行期（`KdsMaster` 运行中）：只读（`GET /api/Admin/Db/Status` 可看当前连接摘要，密码掩码；`POST /api/Admin/Setup/TestDb` 只能测**入参**连接，不改当前连接）。**无**运行时修改端点。
- 修改入口：`Kds.DbSetup.exe`（停服 → 写 `connection.json` → 启服，§11.9）。
- 宿主**不**监听文件、**不**热重载；写入后必须重启 `KdsMaster` 才生效（D20）。服务重启由 DbSetup 自动做；手工改文件后需 `sc stop KdsMaster && sc start KdsMaster`（或重启服务）。
- 无法停服时（业务中）：DbSetup 检测 `KdsMaster` 为 `Running` 时提示「当前正在营业，修改数据库连接需要先停止服务（屏幕会短暂断开），确认继续？」；用户取消则退出，不写任何东西。

### 10.9 脱敏与日志

- 任何日志/`OperationLog`/`DiagnosticsPackage`/`ConfigSnapshot`：**绝不出现** `passwordProtected`、明文密码、完整连接串；连接字符串一律经 `DiagnosticsRedaction.RedactText`（`Password=`/`Pwd=`/`User Id=` → `***`）。
- `DiagnosticsPackageService` 已知排除 `connection.json`（现状）——保持；`health.json` 里可包含 `ConnectionSource` / `ConnectionFileStatus` / `provider` / `server` / `database`（非敏感）？**本方案定**：健康检查/诊断包里只给 `Provider` + `Source` + `FileStatus`（不含 server/database/用户名，避免内网拓扑外泄）——`DbConnectionFileInvalid` 的 `Detail` 不含连接串。
- 启动日志可打印：`provider`、`source`、`server`、`database`、`authMode`（不含 user/password）；`configuredBy`/`configuredAt` 可打印。

### 10.10 `KdsApiOptions` 增补（additive，带默认值，不破测试）

| 成员 | 类型 | 默认 | 说明 |
|---|---|---|---|
| `ConnectionSource` | `string` | `"Default"` | `Environment` / `ConnectionFile` / `Config` / `Default` |
| `ConnectionFileStatus` | `string` | `"None"` | `None` / `Ok` / `Invalid` / `DecryptFailed` / `Unreadable` |
| `ConnectionFilePath` | `string?` | `null` | 解析后的绝对路径（日志/状态用） |
| `ConnectionFileError` | `string?` | `null` | 脱敏原因（仅 `FileStatus != Ok`） |
| `ConnectionFile` | `string?`（配置键 `Kds:ConnectionFile`） | `null` | 覆盖路径 |
| `I18nPackDir` | `string?`（`Kds:I18n:PackDir`） | `null` | 语言包目录覆盖（测试用） |
| `ProbeTimeoutMs` | int（`Kds:Setup:ProbeTimeoutMs`） | `3000` | 12 项检测单次超时 |
| `PrintProbeTimeoutMs` | int（`Kds:Printing:ProbeTimeoutMs`） | `1500` | TCP 连通性单次超时 |
| `PrintProbeCacheSeconds` | int（`Kds:Printing:ProbeCacheSeconds`） | `30` | 连通性结果缓存 |
| `PrintQueueBacklogThreshold` | int（`Kds:Printing:QueueBacklogThreshold`） | `50` | 队列积压阈值 |
| `RoutingSelfCheckMaxItemsPerCode` | int（`Kds:Routing:SelfCheckMaxItemsPerCode`） | `50` | 逐实例截断 |

---

## 11. `Kds.DbSetup.exe` 向导（PRD 10 §13.10.2–13.10.6）

### 11.1 工程形状与共享层（检测代码只有一份）

| 工程 / 目录 | 内容 | 引用 |
|---|---|---|
| `src/Kds.DbSetup/Kds.DbSetup.csproj`（**新**） | WPF（`OutputType=WinExe`，`TargetFramework=net10.0-windows10.0.17763.0`，`UseWPF=true`，`PlatformTarget=x64`，`RuntimeIdentifier=win-x64`，`SelfContained=true`，`PublishSingleFile=true`，`InvariantGlobalization=false`，`TreatWarningsAsErrors=true`，`app.manifest` 含 `requireAdministrator`）；`App.xaml` + `MainWindow.xaml`（800×600 单列 + 步骤条）+ `Steps/`（5 个 UserControl）+ `ViewModels/`（MVVM 轻量，不强引 MVVM 框架）；AssemblyName `Kds.DbSetup` → 产物 `Kds.DbSetup.exe` | **只引** `Kds.Infrastructure`（传递 `Kds.Core`/`Kds.Printing`）；**不引** `Kds.Api`、`Kds.App` |
| `src/Kds.Infrastructure/Setup/`（**新**，共享层 = 唯一实现） | `ConnectionFile.cs`（模型 + `ConnectionFileStore`：路径解析/读/写/ACL/状态）、`DbConnectionProtection.cs`（DPAPI LocalMachine）、`DbConnectionStringFactory.cs`（按 `ConnectionFile` 或参数构造 `SqlConnectionStringBuilder` / SQLite 连接串）、`DbProbeService.cs`（12 项，`ProbeAsync(DbProbeRequest, ct) → DbProbeReport`）、`DbProbeModels.cs`、`DbBootstrapService.cs`（自动建库 6 步 + 使用已有库分支 + 反向复检 + 进度回调）、`SetupServiceControl.cs`（`KdsMaster` 服务查询/停/启；Windows 专用，非 Windows 返回未安装）、`DdlSql` 常量（建库 SQL 模板） | 被 `Kds.Api`（`POST /api/Admin/Setup/TestDb`、`ConnectionResolver`）与 `Kds.DbSetup` 共用 |
| `src/Kds.Api/Setup/` | `ConnectionResolver.cs`（§10.5 优先级链，`FromConfiguration` 调）、`SetupEndpoints.cs`（`POST /api/Admin/Setup/TestDb`） | 引 `Kds.Infrastructure/Setup` |
| `tests/Kds.Infrastructure.Tests/` | `DbProbeServiceTests`（12 项逐项 Error/Warn，用本机 SQL Server 跑真实探测 + 不可达端口模拟 1/2）、`DbConnectionProtectionTests`（加密/解密/跨机/篡改/空密码/非法 Base64）、`ConnectionFileStoreTests`（读写/原子替换/ACL 断言/坏 JSON/未知 schemaVersion）、`DbBootstrapServiceTests`（对本机 temp 库建库幂等/失败不 DROP/复检 SIMPLE+RCSI）；SQL Server 用 `SqlServerFactAttribute`（现有模式，不可达则 Skip） | — |
| `tests/Kds.Api.Tests/` | `ConnectionResolutionTests`（优先级链、降级矩阵、Service 拒绝启动可测的 `KdsApiOptions.FromConfiguration` 抛/不抛）、`SetupTestDbEndpointTests`（匿名未初始化 / 初始化后 401/403、12 项形状、密码不进日志）、`RoutingSelfCheckTests` / `RoutingTraceTests` / `RoutingMatrixTests` / `PrintSelfCheckTests` / `I18nSelfCheckTests` / `HealthSelfCheckAggregatorTests` / `SelfCheckGateTests` | — |

> **为什么 DbSetup 不引 `Kds.Api`**：`Kds.Api` 是 Web 宿主（Kestrel/SignalR/静态站点/配置加载），引进来 DbSetup 会被迫带上一份 `appsettings.json` 和 Kestrel 依赖，且 `KdsApiHost.Build` 会自动建/迁库（DbSetup 第 2~3 步只想**检测**不写库）。共享层放 `Kds.Infrastructure`（已含 EF + 两 provider + 迁移）最薄。

### 11.2 五步流程的状态机（可重入 / 回退）

```
States: SelectProvider → ConnectionParams → Detect → InitMode → Execute → Done
                                                       ↘ Failed（可从 Execute/Failed 回 ConnectionParams 或 Exit）
```

| 状态 | 界面（PRD 13.10.2 五步） | 进入条件 | 下一步守卫 | 回退 |
|---|---|---|---|---|
| **S1** 选择数据库类型 | 单选：SQLite（推荐：零配置、零运维、POS 挂了也能做菜）/ SQL Server（使用客户已有实例 / 独立实例） | 启动即入 | 选中 → S2 | 无（起始） |
| **S2** 连接参数 | SQL Server：服务器 / 认证方式（Windows 身份验证 · SQL Server 身份验证）/ 用户名 / 密码（密码框 + 「记住密码（加密保存）」复选框，PRD 13.10.2）/ 数据库名 / 高级（☐ 加密连接 ☐ 信任服务器证书（仅测试环境））/ [测试连接]；SQLite：只读显示数据目录与库路径（缺省 `<DataRoot>\data\kds.db`）+ [更改路径]（选文件夹/文件，存 `sqlitePath`） | 来自 S1 | 本地必填校验通过（Server/DB/User/Password，DB 名正则）→ S3 并自动跑检测；[测试连接] 等价进入 S3 | ← S1（改类型清空参数与检测结果） |
| **S3** 检测结果（12 项） | 逐项 ✓ / ✗ / ⚠ 列表（C-02 样式：图标 + 标题 + 实测值 + 可操作提示）+ [重试] / [下一步] | 检测完成 | **无 `Error`**；有 `Warn` 时需勾选「我已知晓以上提示（将在实施单签收）」→ S4；`Error` 存在时 [下一步] 禁用（提示“请先解决上面的错误”） | ← S2（改参数后回来必重跑检测） |
| **S4** 初始化方式 | SQL Server：单选 ● 自动建库（需建库权限）+ 4 个复选（☑ 恢复模式 SIMPLE ☑ 日志上限 4096MB / 增长 512MB ☑ 开启 READ_COMMITTED_SNAPSHOT ☑ 建库后执行迁移与种子数据）／○ 使用已有库（仅检测 + 迁移 + 种子）；SQLite：仅「自动建库（建库 + 迁移 + 种子）」 | S3 通过 | 选好 → [执行] 弹确认框（“将停止 KdsMaster 服务并修改数据库配置…”）→ 停服 → S5 | ← S3（返回看结果） |
| **S5** 执行 | 进度列表（6 行：创建数据库 / 设置恢复模式 / 设置日志上限 / 开启 RCSI / 执行迁移 / 写入种子数据）+ 每行状态（等待/执行中/✓/跳过/✗）+ 底部结果区 | 停服成功 | 全部成功 → 写 `connection.json` + ACL → 启服 → Done；任一失败 → Failed | **不可回退**（[重试] 从失败步幂等重跑；[返回第 2 步] 回 S2 保留已建库不删） |
| **Done** | 复检结果（期望 SIMPLE + RCSI=1）+ [完成，启动 Master]（若服务曾停则启动）/ [再次检测] / [退出] | 成功 | — | — |
| **Failed** | 失败步骤 + 可读原因 + [重试] / [返回第 2 步] / [退出]；日志路径显示 | 失败 | — | 同上 |

**可重入 / 回退规则**：

- **只有 S5 成功才写 `connection.json`**（S1–S4 全程不落盘）；中途退出 = 无痕。
- 应用崩溃/断电：无状态文件；重开从 S1 开始；已建的半成品库在重跑时逐项幂等（§11.4），**不删库**。
- 回到 S2 修改参数：清空检测结果与 S4 选择；若已有 S5 建好的库再次执行，走「使用已有库」口径（检测 6 变“已存在”）。
- S5 执行中 [取消]：仅在当前步骤结束后生效（不中断正在跑的 SQL/迁移），取消后不进 Done（停在 Failed/Cancelled 态，显示已完成步骤），**不删库**。
- 切换 Provider（S1）：清空 S2/S3/S4；`connection.json` 不动（直到 S5 成功）。

### 11.3 12 项检测逐项口径（PRD 10 §13.10.3，严格按表）

统一约束：每项**独立 try-catch**（一项抛异常只标该项 ✗ Error，不让整页失败）；每项单次探测超时 **3s**（`Kds:Setup:ProbeTimeoutMs`，连接串 `Connect Timeout=3`）；`DbProbeReport{ TestedAt, Checks[{ No, Code, Level("Ok"|"Error"|"Warn"|"Info"), Title, Measured, Message, Detail? }], Summary{ErrorCount, WarnCount} }`。错误分类冻结：**Error = 1/2/3/5/7 阻断；Warn = 4/8/9/10/11/12 不阻断**（PRD 原表）。

| # | 检测项 | Code | 级别 | SQL / 探测（3s 超时） | 结果判定（Ok / Warn / Error） | 可读提示（`Message`，zh-CN） |
|:-:|---|---|:--:|---|---|---|
| 1 | 网络可达 | `NET_REACHABLE` | **Error** | 解析 `server`：命名实例（含 `\`）→ 先 `SqlConnection` 直连（走 SQL Browser Udp 1434）；`host,port`/默认 1433 → `TcpClient.ConnectAsync(host, port)` 超时 3s；记耗时 ms | 连上 → Ok（`实测 {host}:{port}（{ms}ms）`）；超时/拒绝 → Error | 失败：「无法连接 {server}（超时 3 秒）。请确认：① 数据库服务已启动 ② 防火墙放行 1433 端口 ③ 命名实例需开启 SQL Browser 服务」（技术细节放 `Detail`） |
| 2 | 登录成功 | `LOGIN_OK` | **Error** | 用给定参数（`SqlConnection`，`Connect Timeout=3`，`Encrypt`/`TrustServerCertificate` 按勾选）`Open()` 后 `Close()` | 成功 → Ok（`账号 {user}` 或 `Windows 身份验证`）；`SqlException` 号 18456/18452/4060/40615 → Error（区分“账号或密码错误 / 账号被禁用 / 仅允许 Windows 认证：取 `SqlException.Message` 关键字映射）；连接超时 → Error | 「登录失败：账号或密码错误 / 账号被禁用 / 该服务器仅允许 Windows 认证。请检查用户名、密码和认证方式」 |
| 3 | 实例版本 | `INSTANCE_VERSION` | **Error** | `SELECT CAST(SERVERPROPERTY('ProductVersion') AS varchar(64)), SERVERPROPERTY('ProductMajorVersion')` | 主版本 < 11（< 2012）→ **Error**；≥ 11 → Ok（显示 `SQL Server {年份}（{版本}）`） | 失败：「实例版本 {v}（SQL Server 2008 或更早），本系统最低要求 SQL Server 2012。建议门店改用 SQLite，或升级数据库实例。」 |
| 4 | 实例版本上限提示 | `INSTANCE_VERSION_SOFT` | **Warn** | 同 #3 的 `ProductMajorVersion` | 主版本 ∈ {11, 12}（2012/2014）→ Warn；≥ 13（2016+）→ Ok（无提示） | 「实例为 SQL Server 2012/2014，可以运行但不推荐（建议 2016 或更新）。」 |
| 5 | 建库权限 | `CREATE_DB_PERMISSION` | **Error**（仅「自动建库」模式阻断；「使用已有库」不阻断→ 该模式降级为 Info） | `SELECT CAST(IS_SRVROLEMEMBER('dbcreator') AS int), CAST(IS_SRVROLEMEMBER('sysadmin') AS int), CAST(HAS_PERMS_BY_NAME(NULL,NULL,'CREATE ANY DATABASE') AS int)` | 任一为 1 → Ok；全 0 → Error（自动建库模式）/ Info（已有库模式） | 失败：「当前账号没有新建数据库的权限。可以改用【使用已有库】，或请数据库管理员授予建库权限。」 |
| 6 | 目标库是否已存在 | `DB_EXISTS` | Info（信息项） | `SELECT CAST(DB_ID(@db) AS int)` | 存在 → Info（`库已存在：将执行迁移，不改恢复模式`）；不存在 → Info（`库不存在：可自动新建`） | 已存在：「数据库 {db} 已存在。下一步只会执行结构升级，不会删除已有数据。」 |
| 7 | 库内权限（使用已有库时） | `DB_OWNER_PERMISSION` | **Error**（仅库已存在/使用已有库时检查） | 目标库 `USE [db]`：`SELECT CAST(IS_MEMBER('db_owner') AS int), CAST(HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','CREATE TABLE') AS int)` | 库不存在 → Ok（跳过，提示“新库，建库后自动授权”）；存在且任一 1 → Ok；全 0 → Error | 失败：「当前账号对数据库 {db} 的权限不足，结构升级会失败。请授予该账号此库的完整管理权限（db_owner）。」 |
| 8 | 磁盘空间 | `DISK_SPACE` | **Warn** | `SELECT ... FROM sys.master_files` 取数据文件所在卷盘符（`DB_DEFAULT_DATA_PATH`：`SERVERPROPERTY('InstanceDefaultDataPath')`）→ `DriveInfo.AvailableFreeSpace` | 剩余 < 2GB → Warn（`{盘} 剩余 {x}GB（建议 ≥ 2GB）`）；≥ 2GB → Ok | 「数据目录所在磁盘 {drive} 剩余 {size} GB，建议至少保留 2GB（数据会持续增长）。」 |
| 9 | 排序规则 | `COLLATION` | **Warn** | `SELECT CONVERT(nvarchar(128), DATABASEPROPERTYEX(@db,'Collation'))`（库存在）；不存在 → `SELECT CONVERT(nvarchar(128), SERVERPROPERTY('Collation'))`；另 `SELECT 1 FROM sys.fn_helpcollations() WHERE name='Chinese_PRC_CI_AS'` | 库存在：展示实际 collation → Info/Warn（非 `Chinese_PRC_CI_AS` → Warn「当前排序规则 {c} 与推荐值不同（不影响基础功能，核对后继续）」）；库不存在：实例支持 `Chinese_PRC_CI_AS` → Ok，不支持 → Warn（建库将回退实例默认排序规则——**实现：建库 CREATE 语句去掉 COLLATE 用实例默认，并在结果显式说明**） | 「数据库排序规则：{c}（推荐 Chinese_PRC_CI_AS，不一致不影响使用，仅作核对）。」 |
| 10 | 加密/TLS | `TLS_ENCRYPT` | **Warn** | 用 `Encrypt=True;TrustServerCertificate=true` 尝试 `Open()`；失败（服务器不支持加密/证书不被信任） → 再用 `Encrypt=False` 连 | 加密成功 → Ok（`已加密连接`）；仅明文可连 → Warn（「服务器不支持加密连接，将以明文连接（内网可接受；跨网段请升级服务器证书）」）；都失败 → 不阻断（错误由 #2 报） | 「服务器不支持加密连接或证书不受信任，将改用不加密方式连接（门店内网可接受；跨网段请升级数据库服务器证书）。」 |
| 11 | RCSI 现状 | `RCSI_STATE` | **Warn** | 库存在：`SELECT CAST(is_read_committed_snapshot_on AS int) FROM sys.databases WHERE name=@db`；库不存在 → Ok（新库将开启） | 存在且 0 → Warn（+ 一键开启按钮：`ALTER DATABASE [db] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE`，执行前提示需短暂独占）；=1 → Ok；不存在 → Ok | 「该数据库未开启“读已提交快照”，报表查询可能卡住划单。建议开启（开启时会短暂独占数据库，约几秒）。」+【一键开启】 |
| 12 | 恢复模式现状 | `RECOVERY_MODE` | **Warn** | 库存在：`SELECT recovery_model_desc FROM sys.databases WHERE name=@db`；不存在 → Ok（新库将设 SIMPLE） | 存在且 `FULL` → Warn（+ 需勾选确认「确认改为简单模式」）：`ALTER DATABASE [db] SET RECOVERY SIMPLE`；`SIMPLE` → Ok；不存在 → Ok | 「该数据库是完整恢复模式（FULL）。若没有配置日志备份，日志文件会一直变大。建议改成简单模式（SIMPLE）或确认已配置日志备份。」+ ☑ 确认改为简单模式 |

> **一键开启 RCSI（#11）与改 SIMPLE（#12）属于“写”动作**：只在 `Kds.DbSetup.exe` 里提供；`POST /api/Admin/Setup/TestDb`（运行中只读检测页）**只读**，返回这两项现状 + 提示，不提供执行（§13.10.6 表）。执行前二次确认 + 提示“会短暂独占数据库（几秒），屏幕可能短暂断开”。
> **检测顺序**：1 → 2（1 失败则 3~12 中需连接的项直接标“未检测（登录失败）”，不逐个超时拖 30s）；3,4 → 6 → 5,7,9,11,12 → 8 → 10。总耗时上限：连接失败 ≤ 3s；正常 ≤ 2s。

### 11.4 自动建库六步（顺序 / 幂等 / 失败不删库 / 建完自检）

与 PRD 10 §13.10.4 一一对应；实现落 `DbBootstrapService.RunAsync(BootstrapRequest{ DbProbeRequest, InitMode, Options, ProgressCallback }, ct)`。SQL 一律用参数化查询，库名/逻辑名经 `QUOTENAME` 转义（先过正则 `^[A-Za-z_][A-Za-z0-9_]{0,63}$`）；`CREATE DATABASE` 不能参数化 → 用「校验后 + `QUOTENAME`」拼接。

| 步 | 名称 | 幂等判据（先判存在，满足则 `Skipped`） | SQL（`@db` = 库名） | 失败行为 |
|:-:|---|---|---|---|
| ① | 创建数据库 | `SELECT DB_ID(@db)` 非空 → 跳过（不报“已存在”错） | `CREATE DATABASE [db] COLLATE Chinese_PRC_CI_AS`（若 #9 探测到实例无该 collation → 去掉 `COLLATE` 用实例默认并在结果标注）；建完 `ALTER DATABASE [db] SET RECOVERY SIMPLE` 前不写数据；**默认 `AUTO_CLOSE OFF`** | 停；不 DROP；Error = `CREATE_DB_FAILED` + SqlException.Message；进度停在该步 |
| ② | 恢复模式设为 SIMPLE | `SELECT recovery_model FROM sys.databases WHERE name=@db` = 1 → 跳过 | `ALTER DATABASE [db] SET RECOVERY SIMPLE` | 同上，记录；不 DROP |
| ③ | 日志文件上限 4096MB / 增长 512MB | 查 `SELECT name, max_size, growth FROM sys.master_files WHERE database_id=DB_ID(@db) AND type=1`（`max_size` 单位 8KB 页；`-1`=无限制；`growth` 单位 8KB 页）：`max_size = 4096*128(=524288)` 且 `growth = 512*128(=65536)` → 跳过；否则 | `SELECT name FROM sys.master_files WHERE database_id=DB_ID(@db) AND type=1` 取**真实逻辑名**（C17）→ `ALTER DATABASE [db] MODIFY FILE (NAME = N'<logical>', MAXSIZE = 4096MB, FILEGROWTH = 512MB)` | 同上 |
| ④ | 开启 READ_COMMITTED_SNAPSHOT | `SELECT is_read_committed_snapshot_on FROM sys.databases WHERE name=@db` = 1 → 跳过 | `ALTER DATABASE [db] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE`（新建库无用户，无影响；已有库先弹确认“需短暂独占”） | 同上；`ROLLBACK IMMEDIATE` 失败（锁/超时 30s）→ 明确提示“请确认没有其他连接后重试” |
| ⑤ | 执行迁移（EF Core） | `__EFMigrationsHistory` 已含目标迁移 → `Migrate()` 为空操作（幂等） | 用目标连接串构造 `KdsDbContext`（`DatabaseProvider=SqlServer`）→ `db.Database.MigrateAsync(ct)`（与 `KdsDatabaseInitializer` 同一入口；**不绕过** EF 迁移） | 停；**不 DROP**；提示「结构升级失败：{msg}。数据库已创建但未完成初始化，可修复后重试（不会删除已有数据）。」 |
| ⑥ | 写入种子数据 | 种子按业务键判存在（`KdsDatabaseInitializer.InitializeAsync` 内 `SeedData` + `PrintTemplateSeeds` 幂等） | 调 `KdsDatabaseInitializer(db, storeId: 默认/向导取值).InitializeAsync(ct)`（与宿主首启同一段代码；**不写订单**：`SeedDemoOrders=false`） | 同上 |
| ⑦ | **建完立刻自检**（反向确认） | — | 复跑 #11/#12：`is_read_committed_snapshot_on=1` + `recovery_model=SIMPLE`；失败 → 结果标 Warn「复检未通过：{项}」并写日志 | 不算失败（库可用），但结果区显示 |

- **顺序固定**：① → ② → ③ → ④ → ⑤ → ⑥（②③④ 必须在 ⑤ 之前，PRD 13.10.4 表；避免迁移期高并发写把日志涨满）。
- **进度回报**：`IProgress<SetupProgress>`，每步 4 个事件 `{ StepNo, Code, Name, State: Running|Success|Skipped|Failed, Message?, ElapsedMs? }`；WPF 用 `Progress<T>` 回 UI 线程逐行更新（状态转圈/✓/跳过/✗）。
- **失败不删库**：任何一步失败**绝不**执行 `DROP DATABASE`、不删文件；保留半成品；提示可重试（幂等）。
- **可选“重来（仅空库）”**：仅当 ① 是**本次向导新建**且库内**无任何业务表**（`SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES` = 0）且用户显式勾选“删除新建的库并重来”时，才执行 `ALTER DATABASE [db] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [db]`（默认不提供/不勾，D24）；库有表一律禁用该选项。
- **建完自检存档**：`DbBootstrapService` 写日志文件 `<DataRoot>\logs\setup\db-setup-{yyyyMMdd-HHmmss}.log`（`DataRoot` 不可写时回落 exe 目录 `setup-logs\`；再回落 `%TEMP%`），内容 = 12 项检测结果 + 6 步执行结果 + 复检结果 + 时间戳/操作账号/机器名（**不写密码**）；Done 页显示该路径（PRD“截图存档”= 此文件留档 + 实施单附图，不实现截屏 API）。
- **`connection.json` 写入时机**：⑥ 成功 + 复检完成后写（临时文件 → 原子替换 → 设 ACL）；随后启服。写入失败（ACL/IO）→ Failed 态，提示路径与权限要求（库已建好，重试只重写文件）。

### 11.5 「使用已有库」分支

- 适用：DBA 已建库 / 库已在别处存在 / 无建库权限。
- 流程：S3 检测（6=已存在 Info；7=库内权限 Error 阻断；11/12 Warn 可一键开 RCSI / 勾选改 SIMPLE）→ S4 选「使用已有库」→ S5 只执行 ⑤（迁移）+ ⑥（种子）+ ⑦（复检）；**不改恢复模式、不改 RCSI、不改日志上限**（除非用户在 #11/#12 显式点了按钮/勾选）→ 写 `connection.json` → 启服。
- 与自动建库的差别（写进 UI 文案）：「只升级表结构，不改数据库设置；不会创建或删除数据库」。

### 11.6 `POST /api/Admin/Setup/TestDb` 契约（管理端运行中只读检测）

- 路径：`POST /api/Admin/Setup/TestDb`（与 `DbSetup.exe` 共用 `DbProbeService`；**只读**：不建库、不改配置、不写 `connection.json`、不写库）。
- 鉴权（D23）：`AdminEndpointPolicy` 新形态 **`RequireAdminSessionOrUninitialized`**：
  - 系统**未初始化**（`UserAccount` 表无 `Owner` 记录，或 `StoreConfig` 无行）→ 允许匿名（B-02 网页向导登录前唯一入口）；
  - 已初始化 → 必须有效管理端会话 + `AdminPermission.DbAdmin`（Owner）；
  - 所有情况都要 `X-Kds-Request: 1`（CSRF 中间件对非 GET `/api/Admin/*` 统一要求；匿名时缺失 → `403 FORBIDDEN Reason=MissingCsrfHeader`）。
  - 限频：同一来源 IP **10 次/分钟**（`IMemoryCache` 计数器），超限 `429`? 项目无 429 先例 → 用 `400 VALIDATION_FAILED Reason=RateLimited`（或 403）；**采用 403 `FORBIDDEN Reason=RateLimited`**（实现可简化为不做限频，留注释；Q6）。
- 请求体（PascalCase；字段全部必填或按模式）：

```json
{
  "Provider": "SqlServer",
  "Server": "192.168.1.10\\SQLEXPRESS",
  "Database": "Kds_S001",
  "AuthMode": "SqlLogin",
  "User": "kds_user",
  "Password": "plain-text-only-in-memory",
  "Encrypt": true,
  "TrustServerCertificate": false,
  "SqlitePath": null
}
```

  - 校验错误 → `400 VALIDATION_FAILED` + `Reason`：`ProviderInvalid` / `ServerRequired` / `DatabaseRequired` / `DatabaseNameInvalid`（正则）/ `AuthModeInvalid` / `UserRequired`（SqlLogin）/ `PasswordRequired`（SqlLogin 且 `RememberPassword=true`；本端点不落密码，空密码须显式 `"Password":""` → 以 `PasswordNull` 区分？统一：`Password` 为 null → `PasswordRequired`；`""` 允许）/ `SqlitePathInvalid`；长度上限同 §10.2。
  - `Provider=Sqlite`：只返回 1 条检查 `SQLITE_PATH_WRITABLE`（Ok/Warn/Error：目录可写？磁盘 ≥2GB?）+ `SQLITE_DB_EXISTS`（Info：存在则“将升级结构”）——**不跑 SQL 探测**。
- 响应 200（`Success(Item)`）：

```json
{
  "ErrorCode": "OK",
  "Item": {
    "TestedAt": "2026-12-29T10:40:00+08:00",
    "DurationMs": 1450,
    "Summary": { "ErrorCount": 1, "WarnCount": 2, "OkCount": 8 },
    "Checks": [
      { "No": 1, "Code": "NET_REACHABLE", "Level": "Ok", "Title": "网络可达", "Measured": "192.168.1.10:1433（12ms）", "Message": "连接正常" },
      { "No": 5, "Code": "CREATE_DB_PERMISSION", "Level": "Error", "Title": "建库权限", "Measured": "无", "Message": "当前账号没有新建数据库的权限。可以改用【使用已有库】，或请数据库管理员授予建库权限。" }
    ]
  }
}
```

- 不写库、不落 `OperationLog`（运行中只读；日志只记 1 行 Info：来源、Provider、ErrorCount，**不含密码/连接串/用户名**）；密码字符串在方法结束前不驻留（`string` 不可避免，但**不缓存、不进异常消息**——捕获 `SqlException` 时只取 `Number`/`Class`/脱敏后的 `Message`，`DiagnosticsRedaction.RedactText` 兜底）。
- 运行中只读检测页（管理端 B-12 或数据库页，前端卡）：调用本端点 + `GET /api/Admin/Db/Status`；**不提供**修改连接/建库/迁移（§13.10.6 表）。

### 11.7 管理端 vs 独立工具分工（PRD 10 §13.10.6，原样执行）

| 能力 | 管理端 Web 页（运行中） | `Kds.DbSetup.exe`（停服） |
|---|:---:|:---:|
| 查看当前连接信息（密码掩码） | ✅ `GET /api/Admin/Db/Status`（补 `ConnectionSummary{Provider,Source,Server,Database,AuthMode,ConfiguredAt,ConfiguredBy,PasswordMasked:"***"}`） | ✅ |
| 检测连接与健康项（12 项） | ✅ **只读**：`POST /api/Admin/Setup/TestDb`（入参连接，测完即弃） | ✅ 用入参 + 可写（RCSI/SIMPLE 按钮） |
| 修改连接参数 | ❌ | ✅ 写 `connection.json` |
| 自动建库 / 迁移 | ❌ | ✅ |
| 备份 / 还原 | ✅（另阶段 B-20/B-21） | ✅（另阶段） |
| 切换 SQLite ↔ SQL Server | ❌ | ✅（**只切配置**；数据迁移见 §11.10） |
| 重置管理员密码 | ❌ | ✅（PRD §13.11.8 的“重置管理员”，**本卡不做**，留占位） |

### 11.8 管理员权限 / 离线 / 服务启停协同

- **管理员权限**：`app.manifest` `requestedExecutionLevel level="requireAdministrator"`（UAC 提权）。原因：停/启 `KdsMaster` 服务、写 `%ProgramData%\Kds`（ACL）、`LocalMachine` DPAPI、建库（若用 Windows 认证且当前管理员有权限）。非管理员启动 → UAC 自动弹；被拒 → 进程直接退出（不显示半残界面）。
- **离线运行**：**self-contained win-x64 单文件**（`PublishSingleFile=true`、`SelfContained=true`、`IncludeNativeLibrariesForSelfExtract=true`）→ 不依赖目标机装 .NET；不访问互联网（除与门店 SQL Server 局域网通信）；WPF 运行时随包（体积 ⚠ 约 130~160MB，实施包内可接受；`deploy/windows` 发布脚本增加 `dotnet publish src/Kds.DbSetup -c Release -o deploy/windows/tools`）。Win10 1809+（与 Kds.App 同 TFM）。
- **与 `KdsMaster` 服务协同**：`SetupServiceControl`（`System.ServiceProcess.ServiceController`）：
  1. 查服务 `KdsMaster` 状态：未安装 → 跳过停/启，界面提示「未检测到 KdsMaster 服务（可能是开发/控制台运行），配置保存后请手动重启」。
  2. `Running` → 弹确认（营业影响提示）→ `Stop()` → 轮询 `WaitForStatus(Stopped, 30s)`；超时/失败 → 中止执行（不写 `connection.json`），提示「服务停止超时，请先在服务管理器停止 KdsMaster 后重试」。
  3. 执行 S5（建库/迁移/种子）→ 写 `connection.json` + ACL → `Start()` → `WaitForStatus(Running, 30s)`；失败 → 提示「数据库已配置成功，但服务启动失败，请查看服务日志（`%ProgramData%\Kds\logs\app`）」+ 显示服务状态。
  4. 服务原本就是 `Stopped` → 不自动启动（尊重手动停服），Done 页提示「服务当前是停止状态，完成后请自行启动」？**决策**：若原本 Stopped（不是本工具停的），执行完**仍不启**（避免营业时间外误启）；若原本 Running（本工具停的）→ 必须启回（失败要显式报）。Done 页给 [启动 KdsMaster 服务] 按钮（可手动点）。
  5. 若 `KdsMaster` 未安装但检测到 `http://127.0.0.1:5000` 有响应（Console/开发实例占用端口/旧库文件锁）→ 警告「检测到 Kds 正在运行，请先关闭后再修改数据库配置」并阻断执行。
- 并发保护：`Mutex("Global\\Kds.DbSetup")` 单实例运行（防双击两个向导同时写）。

### 11.9 不在本期（留占位）

| 项 | 结论 |
|---|---|
| SQLite ↔ SQL Server **数据迁移**向导 | 本期不做（`§13.10.6` 表里的“含数据迁移向导”留 V1.1）；DbSetup 切换 provider 只改 `connection.json`，并在切换时强警告「切换数据库类型不会搬运原有数据；如需保留数据，请先在原库备份/导出，完成后在新库重跑向导」；表结构由 S5 在新库建 |
| 「重置管理员」 | 本期不做（PRD §13.11.8；留 V1.1，DbSetup 菜单占位不显示） |
| B-02 管理端首次初始化向导网页（语言/门店/营业日/管理员） | 另阶段（本方案只保证 `Setup/TestDb` 未初始化可匿名调用 + `Setup/Status` 已有契约；**`Setup/Init`/`Setup/Complete`/`Setup/Status` 不在本卡**） |
| 备份/还原 | 另阶段（B-20/B-21） |

---

## 12. 双引擎 + 迁移（结论：**零新表、零新列、零迁移**）

| 层 | 本阶段改动 | DDL / 迁移 |
|---|---|---|
| 新表 | **无**（`SelfCheckReport` 不落库：结果只存内存最近一次 + `OperationLog` 摘要 + CSV 导出） | — |
| 新列 | **无**（`HealthSelfCheckItemDto.Action` 是 **DTO**，不是表列；`connection.json` 是文件；`KdsApiOptions` 是内存对象） | — |
| 索引 | **无**（自检查询用既有 `IX_PrintJob_Printer (PrinterId, Status)` / `IX_PrintJob_Status (Status, CreatedAt)`；路由走内存；不新增索引） | — |
| EF 迁移 | **无**（不加迁移，不碰 `KdsDbContext` 模型；`HasPendingModelChanges` 不受影响） | — |
| `ErrorCode` | 新增 **1 个**：`ITEM_NOT_FOUND`（404，仅增不改；`ApiContracts` 文案 + `ErrorCode` 枚举 + Core 测试） | — |
| `OperationLog` | 复用既有表（新增 `Action` 字符串值 `I18nSelfCheck` / `SelfCheckReport`，无枚举约束，无 DDL） | — |
| 语言包 JSON | 新增 key 由实现卡追加三份（`zh-CN/zh-TW/en-US` 键集一致；当前 1099 → 预计 +45~60，最终数以语言包卡核账为准） | — |

> 若后续（V1.1）要落 `SelfCheckReport` 历史表，才需要双引擎 DDL + EF 迁移；本期明确不做（PRD 未要求落库，健康页实时算即可）。

---

## 13. 边界用例（编号列表，tester 直接可用）

> 约定：`Api` = 在现有 `KdsApiTestHost` 上起真宿主（临时 SQLite）；`Infra` = `Kds.Infrastructure.Tests`（可注 `SqlServerFact`）；`DbSetup` = 直接调 `DbProbeService`/`DbBootstrapService`/`ConnectionFileStore`（不经 UI）；`Web` = 前端卡 E2E。级别列写期望的 `Level` / HTTP。**每条断言业务结果（返回值/状态/DB 写入），禁止空断言**。

### A. 路由自检 10 项（§2.11.2）

| # | 场景 | 步骤 / 造数 | 期望 |
|---|---|---|---|
| B1 | 空配置（全店无屏无档口无品项） | 清空 Station/TerminalConfig/DishItem（留 StoreConfig）→ `GET Routing/SelfCheck` | 200；`Summary.Errors==0 && Warnings==0 && Infos==0`；`Items=[]`；`Scale.Items==0`；不抛 |
| B2 | 全店无屏 + 有启用档口 + 启用品项 | 1 档口（类型命中品项）无任何屏；1 屏都没有 | `STATION_NO_SCREEN` Error（`Impact.StationCount=1`）；`ROLE_NO_SCREEN` Error（该品项 3 个阶段都无屏）；`TABLE_NO_SCREEN` Warn（启用桌台未覆盖）；**不含** `ROLE_MISMATCH`（码不存在） |
| B3 | 单品项命中 1 档口 1 屏 | 1 品项（直配 1 类型）→ 1 档口 `IncludeTypeIds` 含该类型 → 1 块 Cook 屏绑该档口、`VisibleStages=Cook` | 10 项全通过；`Items=[]`；`Errors==0` |
| B4 | `STAGE_NO_STATION`（品项无任何命中档口） | 品项类型不在任何启用档口规则内、也不在 `IncludeItemIds` | 仅 `STAGE_NO_STATION` Error（`Impact.ItemCount=1`）；**不**同时报 `ROLE_NO_SCREEN`（C5 互斥） |
| B5 | 停用档口不参与 | 上例档口 `IsEnabled=false` | `STATION_NO_SCREEN` 不报（停用档口不扫）；品项命中为空 → `STAGE_NO_STATION` Error |
| B6 | 档口反选三字段：黑名单优先 | 档口 `IncludeTypeIds` 含类型 T 且 `ExcludeItemIds` 含品项 i；另档口 `IncludeTypeIds` 空且 `IncludeItemIds` 含 i | 第一档口**不命中**（`MatchedBy=null`、`ExcludedStations.Reason=TypeIncludeExclude`）；第二档口命中 `MatchedBy=ItemInclude`；若都无屏兜底 → 对应项报出 |
| B7 | `ROLE_NO_SCREEN` 工序级 | 品项 StagePath=Prep,Cook,Expo；档口命中；只有一块屏 `VisibleStages=Prep` 绑该档口 | `ROLE_NO_SCREEN` Error（缺 Cook/Expo）；`Trace.Warnings` 含 `ROLE_NO_SCREEN` |
| B8 | 屏 `VisibleStages` 空按 `Role` 推导 | 屏 `Role=Cook`、`VisibleStages=null` | 有效可见工序 = {Cook}（与 `EffectiveStages.Resolve` 同）；只有 Cook 有屏 |
| B9 | 综合屏 `VisibleStages` 空 = 全集 | 屏 `Type=Composite`、`Role=null`、`VisibleStages=null`、`StationIds=档口` | 3 个阶段都算有屏承接（`Served` 含 3 阶段）→ `ROLE_NO_SCREEN` 不报 |
| B10 | `MULTI_STATION_SAME_STAGE`：同屏双档口 | 品项命中 2 档口（一 `TypeInclude` 一 `ItemInclude`）；1 块非综合 Cook 屏 `StationIds` 绑 2 档口 `VisibleStages=Cook` | `MULTI_STATION_SAME_STAGE` Error；`Refs` 含品项 + `Cook` + 两档口；`Impact.StationCount=2` |
| B11 | `MULTI_STATION_SAME_STAGE`：**两块不同屏**同工序各绑一档口 | 2 块非综合屏（均 `VisibleStages=Cook`），各绑 1 个命中档口 | **仍报 Error**（C4 集合读法）；若把其中一屏改 `VisibleStages=Prep`（品项路径无 Prep 则……改品项 StagePath 仅 Cook 验证不报）→ 不报 |
| B12 | 综合屏不触发重复出品 | 上例两档口由 1 块 `Type=Composite` 屏同时绑定可见 Cook；无其他非综合屏 | **不报** `MULTI_STATION_SAME_STAGE`（综合屏除外） |
| B13 | 同档口多屏 = 正常（不上报） | 品项命中 1 档口；该档口绑 2 块 Cook 屏 | 不报任何重复/多屏项；`ROLE_NO_SCREEN` 不报；`Errors==0` |
| B14 | `SCREEN_NO_STATION`（非综合屏无档口） | 启用 `Type=Station` 屏 `StationIds=null` | `SCREEN_NO_STATION` Warn（`Impact.ScreenCount=1`）；综合屏 `StationIds=null` → **不报** |
| B15 | `SCREEN_DISABLED_BUT_BOUND` | 屏 A `IsEnabled=false` 绑档口 s；档口 s 无其他启用屏；另有一屏 B `IsEnabled=false` 绑档口 t，而档口 t 另有启用屏 C | 报屏 A（并指出 s）；**不报**屏 B（t 有其他屏） |
| B16 | `TABLE_NO_SCREEN`：TableIds 空 = 全店 | 启用桌台 tb；所有启用屏 `TableIds=null && TableAreaIds=null` | 不报 `TABLE_NO_SCREEN` |
| B17 | `TABLE_NO_SCREEN`：TableIds 非空但不含 tb | 屏 `TableIds` 只含另一桌 | 报 `TABLE_NO_SCREEN` Warn（`Impact.TableCount=1`，`Refs=[tb]`） |
| B18 | `TABLE_NO_SCREEN`：停用桌台不报 | 桌台 `IsEnabled=false` 且未覆盖 | 不报 |
| B19 | `TABLE_NO_SCREEN`：区域列覆盖（v7.11） | 屏 `TableIds=null`、`TableAreaIds="大厅"`；桌台 `AreaName=" 大厅 "`（前后空白） | 不报（Trim + 序数忽略大小写，同 `RowVisibility`） |
| B20 | 停用屏不算覆盖 | 唯一覆盖 tb 的屏 `IsEnabled=false` | 报 `TABLE_NO_SCREEN`（+ `SCREEN_DISABLED_BUT_BOUND` 若其绑了档口） |
| B21 | `AUTO_CREATED_TABLE` | 1 张 `IsAutoCreated=true` 桌台（启用） | `AUTO_CREATED_TABLE` Info（`Impact.TableCount=1`）；`Warnings==0`（Info 不算 Warn）；补录接口置 0 后消失 |
| B22 | 分屏 `PANE_STATION_OVERLAP`（V1.1 口径） | 直改 DB：屏 `PaneLayout="Split2"`；2 条 `TerminalPane` 均含同一档口 s | `PANE_STATION_OVERLAP` Error（`Impact.StationCount=1`） |
| B23 | 分屏 `PANE_COVERAGE_GAP` | `PaneLayout="Split3"`；终端 `StationIds={s1,s2,s3}`；3 分区只覆盖 s1,s2 | `PANE_COVERAGE_GAP` Error（`Impact.StationCount=1`，Refs=s3） |
| B24 | V1 默认 `PaneLayout=Single` → 两项恒通过 | 种子库（无 pane 行） | 9/10 两项不出现在 `ByCode`；不出 Error |
| B25 | 停用品项不参与自检 | 品项 `IsEnabled=false` 且无任何档口命中 | `STAGE_NO_STATION` 不报（`ActiveItems` 排除）；`Trace` 仍可查（`Warnings` 含 `ITEM_DISABLED`） |
| B26 | 截断与规模上限 | 造 120 条 `STATION_NO_SCREEN` 档口（或调小 `Kds:Routing:SelfCheckMaxItemsPerCode=5`）→ `GET Routing/SelfCheck` | `ByCode.Count=120`；`Items` 该 Code 只 5 条；`Truncated=true`、`DetailTotal=120`；`Message` 含“共 120 条”；统一 `Health` 该类只 1 条且 `Detail` 含数量 |
| B27 | 缓存失效（ConfigRevision） | 连续两次 `GET Routing/SelfCheck`（`CacheRevision` 相同）→ `PUT /api/Admin/terminals/{uid}` 改 `StationIds` → 再查 | 第二次 `CacheRevision` 变大、结果反映新配置；中间 `Order.Create`（`UpdateLine` 不 Load）不导致误判——如 `Load` 也会 +1，允许重建但结果不变 |

### B. 品项可见性追溯（§2.11.1）

| # | 场景 | 步骤 | 期望 |
|---|---|---|---|
| B28 | 正常追溯 | 品项命中 2 档口（TypeInclude + ItemInclude），Cook 屏 2 块（一块 `TableIds` 两桌、一块空） | 200；`StagePath=["Prep","Cook","Expo"]`（或按配置）；`Cook.MatchedStations` 含 2 条且 `MatchedBy` 分别 `TypeInclude`/`ItemInclude`；`Cook.ReceivingScreens[0].TableScope="A05,A06"`、`TableScopeTables=["A05","A06"]`；另一块 `TableScope="All"`；`Cook.Warnings` 含 `MULTI_STATION_SAME_STAGE` |
| B29 | 追溯排除原因 | 档口类型命中但 `ExcludeItemIds` 含品项 | `MatchedStations` 不含该档口；`ExcludedStations` 含其 `Reason="TypeIncludeExclude"` |
| B30 | 追溯接收屏已过滤无屏档口 | 档口 `s` 在 `PrepH` 无任何屏 | 该阶段 `MatchedStations` **不含 s**（§4.3 口径）；`ExcludedStations` 也不含（不是反选排除）；`Warnings` 含 `ROLE_NO_SCREEN` |
| B31 | 未知 `itemCode` | `?itemCode=NOT-EXIST` | `404 ITEM_NOT_FOUND`；`Reason` 含 `ItemNotFound:NOT-EXIST`；`ErrorMessage` 中文 |
| B32 | 入参错误 | 无参 / 两者都给 / `itemCode` 65 字符 | 依次 `400 VALIDATION_FAILED` `Reason=ItemKeyRequired` / `ItemKeyAmbiguous` / `ItemCodeTooLong` |
| B33 | `itemUid` 方式 | `?itemUid={uid}` | 200 同 `itemCode`；软删品项 → 404 |
| B34 | 停用品项追溯 | `IsEnabled=false` 品项 | 200；`Warnings` 含 `ITEM_DISABLED`；`MatchedStations` 照算 |
| B35 | 与引擎同源（关键） | 同一品项：`Trace.MatchedStations`（每阶段）与 `StationMatcher.ResolveCurrentStation(matched, stage, snapshot)` 结果对照 | 每阶段 `MatchedStations` 首条（SortOrder 最小）== `ResolveCurrentStation(...).StationId`（或同为 null）；禁止两套口径的机器化证明 |
| B36 | 未登录 | 匿名 `GET Routing/Trace` | 401 `AUTH_REQUIRED` |

### C. 路由矩阵与总表（§2.11.4）

| # | 场景 | 步骤 | 期望 |
|---|---|---|---|
| B37 | 四态互斥（构造 1 品项 × 4 档口） | 档口 A：命中且 3 阶段有屏 → `Active`；档口 B：命中但只有 Cook 屏 → `Skipped`（`MissingStages=["Prep","Expo"]`）；档口 C：命中无任何屏 → `ActiveNoScreen`；档口 D：未命中 → `None` | `Cells` 四态各一；`Abnormal` 含 `MULTI_STATION_SAME_STAGE`（若同阶段屏覆盖>1）与 `ACTIVE_NO_SCREEN`/`SKIPPED_STAGE`；`MaxSeverity="Error"` |
| B38 | `onlyAbnormal` 口径 | 3 行：正常 / 仅沽清 / 仅 `Skipped` | `onlyAbnormal=true` 返 2 行（沽清 + Skipped）；`Abnormal` 分别含 `SOLD_OUT` / `SKIPPED_STAGE`；正常行不返 |
| B39 | 筛选组合 | `keyword`、`typeIds`（2 个 GUID）、`stationIds`（只留 1 档口列）、`role=Cook` | `Total` = 筛选后行数；`Stations[]` 只含目标列；**四态不变**（`stationIds` 过滤输出列不改 `Skipped` 判定） |
| B40 | 分页与排序 | 造 120 品项；`page=2&pageSize=50`；`sort=code`；默认排序 | 第 2 页 50 行；默认首行 = 异常最严重（Error）；`sort=code` 按 `ItemCode` 升序；`pageSize=500` 夹到 200 |
| B41 | 非法参数 | `page=0` / `pageSize=0` / `role=Fry` / `typeIds=x` / `keyword` 65 字 | 400 `VALIDATION_FAILED` + 对应 `Reason`（`InvalidPage` / `InvalidPageSize` / `InvalidRole` / `InvalidTypeIds` / `KeywordTooLong`） |
| B42 | 空结果 | 无匹配 keyword | 200 `Total=0, Rows=[]`（非 404） |
| B43 | CSV 导出内容 | 上 B37 数据 → `GET Matrix/Export` | 200 `text/csv; charset=utf-8`；BOM 开头；CRLF；文件名 `routing-matrix-*.csv`；表头含品项编码…异常说明…4 个档口名；行内 `● ◐ ○ ●!` 正确；末两行 `#` 图例；`X-Kds-RowCount` = 行数 |
| B44 | 导出超上限 | 造 2001 品项（或注入上限 2000？用真数据快速建 2001 行品项）→ `Export` | `400 VALIDATION_FAILED Reason=ExportTooLarge`；**不返回 CSV**；`Matrix` 分页仍可用 |
| B45 | 档口超 50 | 51 个档口 → `Export` | `400 VALIDATION_FAILED Reason=StationCountExceeded` |
| B46 | 流式（内存） | 导出 2000 行 × 50 档口：断言响应头先于全部内容写出（实现层单测：`FlushAsync` 次数 ≥ 20 或流式写入器被调用），不构造整表字符串（代码评审 + 单测检查） | 通过标准：`MatrixCsv` 实现里无 `StringBuilder` 全表拼接；单测可用自定义 `Stream` 记录 write 调用次数 > 行数/100 |

### D. 打印自检 7 项（§16.7）

| # | 场景 | 步骤 | 期望 |
|---|---|---|---|
| B47 | 全通过基线 | 种子库（3 模板、无打印机/无规则）→ `GET Print/SelfCheck` | 7 项全通过（无规则/无打印机 → 不报 `RULE_WITHOUT_PRINTER` 因无启用规则）；`Errors==0`；`Scale.Printers==0` |
| B48 | `RULE_WITHOUT_PRINTER` | 启用 `PrintRule`（`Trigger=OnStageComplete`，`PrinterId` 指向已停用打印机） | Error；`Refs` 含规则 Uid；`Detail` 含档口/工序名 |
| B49 | `PRINTER_UNREACHABLE`（不通） | 启用网络打印机 `PrinterHost=127.0.0.1, PrinterPort=1`（不可达端口） | Error；`DurationMs` ≤ 3000；文案含主机端口与检查提示 |
| B50 | 可达打印机 | 测试内起 `TcpListener(127.0.0.1:0)`，打印指向该端口 | `PRINTER_UNREACHABLE` 不报（Ok）；`TcpListener` 收到连接后**未收到任何字节**（断言 0 byte read → 自检绝不打纸） |
| B51 | 连通性缓存 | 连续两次自检（间隔 < 30s）→ 第一次探测后关掉 listener，第二次 | 第二次仍 Ok（缓存）；30s 后或打印机配置写后 → 失败（Error）；用 `Kds:Printing:ProbeCacheSeconds=0` 可关缓存 |
| B52 | `PRINTER_NO_EXECUTOR` | 打印机 `ConnectionType=Usb`，`ExecutorTerminalId=null`；再做 `ExecutorTerminalId` 指向停用终端/`EnablePrint=false` 终端/离线终端（无心跳） | 3 种都 Error；指向启用且在线且 `EnablePrint=true` 的终端 → 不报 |
| B53 | `TEMPLATE_RENDER_FAIL` | 把某启用规则引用的模板 `BodyJson` 改成非法结构（如 `{"SchemaVersion":1,"Root":{"Type":"Nope"}}`） | Error（模板名进 `Refs`）；正常 3 种子模板不报 |
| B54 | `TEMPLATE_NODE_UNSUPPORTED`（扩展） | 模板 `BodyJson` 含 `Barcode` 节点 | Error；`TEMPLATE_RENDER_FAIL` 不重复报/或同报（以实现为准，断言至少 `TEMPLATE_NODE_UNSUPPORTED` 出现） |
| B55 | `FONT_MISSING`（扩展） | 模板 `FontBindingsJson={"zh-CN":"LiSu"}` 且测试环境无 `SIMLI.TTF`（注入 FontResolver 不可用） | Error；渲染仍成功（回退 Noto） |
| B56 | `ENCODING_MISMATCH` | 启用打印机 `RenderMode=EscPos, Encoding=UTF8`；启用规则绑定它、`PrimaryLang=null`、`StoreMainLang=zh-CN` | Warn；把 `RenderMode=Image` 或 `Encoding=GB18030` 或主语言 `en-US` → 不报 |
| B57 | `QUEUE_BACKLOG` | 某打印机 51 条 `PrintJob(Status=Pending)` | Warn（`Refs` 含打印机）；50 条 → 不报（> 50 才报）；阈值配置 `Kds:Printing:QueueBacklogThreshold` 生效 |
| B58 | `DEAD_LETTER` | 1 条 `PrintJob(Status=DeadLetter)` | Warn；`Detail` 含数量；补打/关闭后消失 |
| B59 | 自检不写库 | 调 `GET Print/SelfCheck` 前后 `PrintJob` 行数 / `OperationLog` 行数 | 不变（0 写） |

### E. 语言包自检 9 项（§11.7.2）

> 测试用 `Kds:I18n:PackDir` 指向临时目录（复制三份真实包，再定向破坏某一份）。

| # | 场景 | 步骤 | 期望 |
|---|---|---|---|
| B60 | 真实三份包 | 默认目录 `GET I18n/SelfCheck` | 200；`KeyCounts={1099,1099,1099}`；`Summary.Errors==0`；`Warnings==0`（若真实包有 Warn 实现卡修包）；`Items=[]` |
| B61 | 目标包缺 key | 临时 `en-US` 删 1 个 key | `I18N_TARGET_MISSING_KEY` Warn（`Lang=en-US`，`Keys=[该 key]`，`TotalCount=1`）；`Errors==0`；`zh-TW` 不受影响 |
| B62 | 多余 key | 临时 `zh-TW` 加 1 个 base 没有的 key（en-US 也没有） | `I18N_EXTRA_KEY` Warn（`Lang=zh-TW`） |
| B63 | 基准缺 key（多语言共识） | 临时 `zh-CN` 删 1 个 key，但 `zh-TW` 与 `en-US` 都有 | `I18N_BASE_MISSING_KEY` **Error**（`Lang=zh-CN`）；**不**同时报 `I18N_EXTRA_KEY`（C9） |
| B64 | 空值/纯空格 | 临时某包某 key 值 = `"   "` | `I18N_EMPTY_VALUE` Warn |
| B65 | 占位符不匹配 | 临时 `en-US` 把 `"共 {0} 份"` 的译文去掉 `{0}`（或改成 `{count}`） | `I18N_PLACEHOLDER_MISMATCH` **Error**（`Lang=en-US`）；`Summary.Errors>=1`；同文件反向改回 → 消失 |
| B66 | JSON 坏 / 重复键 / 非字符串值 | ① `en-US.json` 截断成非法 JSON；② 文件里同一 key 出现两次；③ 某 key 值为 `123` | 三种均 `I18N_PACK_PARSE_FAIL` Error（`Lang=en-US`）；服务不抛（`Health/SelfCheck` 仍 200，该类 `Errors>=1`） |
| B67 | 基准包坏 | 破坏 `zh-CN.json` | 仅 1 条 `I18N_PACK_PARSE_FAIL`（`Lang=zh-CN`）；**不**出现 1099 条 `TARGET_MISSING`/`EXTRA` 噪声；仍检查 #7/#8 |
| B68 | 语言码不在白名单 | 临时目录加 `ja-JP.json`；另 `ScreenLangPack` 插 `Lang=ja-JP`；另 `TerminalConfig.CurrentLang=zh-Hans` | `I18N_LANG_NOT_WHITELISTED` Warn（`Refs` 含来源）；`zh-CN` 等正常 |
| B69 | `ScreenLangPack` 覆盖无效 | 插 `ScreenLangPack{PackJson={"not.a.key":"x"}}` | `I18N_OVERRIDE_INVALID` Warn（`Keys=["not.a.key"]`）；覆盖合法 key → 不报 |
| B70 | `ScreenLangPack` JSON 坏 | `PackJson="{bad"` | `I18N_PACK_PARSE_FAIL` Error（`Lang=pack.Lang`，`Refs` 含 pack Uid） |
| B71 | 值过长 | 临时某值 201 字符 | `I18N_VALUE_TOO_LONG` **Info**；`Errors==0 && Warnings==0`；`Summary.Infos>=1` |
| B72 | 截断 20 条 + 总数 | 临时 `en-US` 删 35 个 key | `Keys.Length==20`；`TotalCount==35`；`Truncated==true`；`Message` 含“共 35 条”/“…”；统一 Health 该类 1 条 `Detail` 含数量 |
| B73 | 启动写 `OperationLog` | 宿主 `StartAsync` 后查 `OperationLog` | 恰 1 行 `Action="I18nSelfCheck"`、`OperatorName="System"`、`AfterState` 形如 `E:0;W:0;I:0;L:3`；不因 Warn 阻止启动（启动成功） |
| B74 | 占位符不匹配强回退 | 临时 `en-US` 某 key 占位符错位 → 调 `LanguagePackCatalog.GetString("en-US", key)` | 返回 `zh-CN` 文本（不是错位译文）；`GET I18n/SelfCheck` 有 Error |
| B75 | 失败不抛 / 目录不存在 | `Kds:I18n:PackDir` 指向不存在目录 | 200；1 条 `I18N_PACK_PARSE_FAIL`（目录不存在）；服务不崩 |

### F. 统一健康检查（5 → 8 类）

| # | 场景 | 步骤 | 期望 |
|---|---|---|---|
| B76 | 8 类顺序固定 | 种子库 `GET /api/Admin/Health/SelfCheck` | `Categories.Select(Category)` 严格等于 `[Voice,Archive,Logs,Database,CrossDay,Routing,Printing,I18n]`；每条 `Errors == Count(Level=="Error")`、`Warnings == Count(Level=="Warn")`、`item.Category == category.Category` |
| B77 | 单类异常不拖垮 | 注入让 `I18nSelfCheckService`（或 Routing 缓存构建）抛异常（测试替身/设 `PackDir` 非法触发 IO 异常） | 其余 7 类正常；故障类 1 条 `{X}SelfCheckFailed` Error；HTTP 200 |
| B78 | 诊断包同构 | `GET Diagnostics/Package` 解压 `health.json` 与 live 对比 | 8 类名数组相同；每类 `Errors/Warnings` 与 live 一致（打印探测缓存窗内）；不因新增类失败 |
| B79 | Database 类新增连接异常项 | Console profile 写坏 `connection.json` → 启动（降级）→ `Health/SelfCheck` | `Database` 类含 `DbConnectionFileInvalid` Error 且 `Action="Setup.DbSetup"`；进程正常运行 |
| B80 | Health 项 `Action` | 造 1 个 `STATION_NO_SCREEN` | Routing 类对应项 `Action=="Config.Station"`；既有 5 类旧项 `Action==null`（不破旧构造/序列化） |
| B81 | CSV 报告 | `GET Health/SelfCheck/Report?format=csv` | 200；`text/csv; charset=utf-8`；BOM；`#KDS 自检报告` 头 4 行 + 8 类条目 + `#签收` 末行；`X-Kds-ErrorCount`/`X-Kds-WarnCount` 与响应一致；写 1 行 `OperationLog(Action="SelfCheckReport")` |
| B82 | 报告非法格式 | `?format=pdf` | 400 `VALIDATION_FAILED Reason=InvalidFormat`；不写 `OperationLog` |
| B83 | 权限 | 匿名 / Viewer / Owner 调 Health、Report、Routing 四端点、Print/I18n SelfCheck | 匿名 401；Viewer/Owner 200（只读端点均 `RequireAdminSession`） |

### G. 连接配置与 `connection.json`

| # | 场景 | 步骤 | 期望 |
|---|---|---|---|
| B84 | 文件不存在 | Console profile，无 `connection.json`、无 env | 启动成功；`Source=Default`、`FileStatus=None`；走默认 SQLite `<DataRoot>\data\kds.db`；服务 Profile 同（`Provider=Sqlite`） |
| B85 | 坏 JSON | 写 `{bad` 到 `connection.json`；Console 启动 | 启动成功（降级 SQLite 默认）；日志 Error 含路径；`KdsApiOptions.ConnectionFileStatus=="Invalid"`；Health `Database` 含 `DbConnectionFileInvalid`；文件**未被改写/删除** |
| B86 | 坏 JSON（Service） | `Kds:RuntimeProfile=Service` 或无控制台 + 坏文件 | `FromConfiguration` 抛 `InvalidOperationException`（中文提示“重新配置”）；`Program` 走 CrashLogger + 退出码 1；不落任何新库/不改文件 |
| B87 | 未知 `schemaVersion` | `schemaVersion=2` | 同坏文件（Invalid / 降级 / 拒绝） |
| B88 | 字段非法 | `provider=Oracle`；`database="a;drop"`；`authMode=Kerberos`；SqlLogin 无 user | 均判定 Invalid（Console 降级 / Service 拒绝）；`ConnectionFileError` 指明哪条 |
| B89 | DPAPI 解密失败（换机/篡改） | `passwordProtected="AAAA"`（非法 Base64）或随机 Base64 | `DecryptFailed`；Console 降级 + Health 项；Service 拒绝启动，提示含“无法解密…请运行 Kds.DbSetup.exe” |
| B90 | DPAPI 往返 | `DbConnectionProtection.Protect("p@ss")` → `TryUnprotect` | 明文一致；空串 → `""`；`TryUnprotect(null)` → true+空；篡改 1 字节 → false + error（含 Win32 码）；两次 Protect 密文不同（DPAPI 随机）但都能解 |
| B91 | ACL | 用 `ConnectionFileStore.Write` 写后读 `FileSecurity.GetAccessRules` | 继承已关闭；含 `Administrators:F`、`SYSTEM:F`、`NT SERVICE\KdsMaster:R`；不含 `Users`/`Authenticated Users`；**当前读文件账号**可读 |
| B92 | Console 读到 Service 文件 | Console profile `DataRoot`=`%ProgramData%\Kds`（显式 `Kds:DataRoot`）但当前用户非 Admin/KdsMaster | 打开文件 `UnauthorizedAccessException` → `FileStatus=Unreadable` → Console 降级（不崩）；Service profile 同情形拒绝启动 |
| B93 | 环境变量优先 | 写有效 `connection.json`（指向 dbA）+ 设 `KDS_DB_CONNECTION="Server=x;Database=y;..."` | `Source=Environment`、`Provider=SqlServer`；`ConnectionString` == env 原值；日志 Warn 一行“环境变量覆盖配置文件”；`connection.json` 未改 |
| B94 | 环境变量只设 provider 无关 | env 设置但 `Kds:Provider=Sqlite` 显式在 appsettings | 仍 `Provider=SqlServer`（D18）；断言 `KdsApiOptions.DatabaseProvider=="SqlServer"` |
| B95 | 优先级 3/4 | 无 env、无文件：appsettings `ConnectionStrings:Kds` 有值 → `Source=Config`；都没有 → `Source=Default`、`Provider=Sqlite`、连接串含 `<DataRoot>\data\kds.db` |
| B96 | `connection.json` 为 Sqlite | 文件 `provider=Sqlite, sqlitePath="custom\\k.db"`（相对） | `Source=ConnectionFile`；连接串 `Data Source=<DataRoot>\custom\k.db`；`sqlitePath=null` → 默认 `<DataRoot>\data\kds.db`；绝对路径原样 |
| B97 | Provider=SqlServer 无串 | 无 env、无文件、`Kds:Provider=SqlServer` | `FromConfiguration` 抛（现状保留），消息含中文“尚未配置数据库连接…Kds.DbSetup.exe”；Console/Service 都拒绝启动 |
| B98 | 文件有效但库连不上 | 文件指向不存在 SQL Server | 不降级为 SQLite；`InitializeAsync` 失败 → `Program` CrashLog + 退出码 1；`FileStatus=Ok` |
| B99 | `Kds:ConnectionFile` 覆盖 | 配 `Kds:ConnectionFile=<temp>\c.json` | 读的是该文件；`ConnectionFilePath` 为该绝对路径；默认 `<DataRoot>\connection.json` 被忽略 |
| B100 | 原子写 | 模拟写中断（先写 `.tmp` 后失败不 Move） | 原 `connection.json` 内容不变；无半截文件（`.tmp` 残留可忽略/清理） |

### H. `Kds.DbSetup` 12 项检测 / 自动建库 / 权限 / 服务

| # | 场景 | 步骤 | 期望 |
|---|---|---|---|
| B101 | 12 项逐项 Error/Warn（本机 SQL Server） | `SqlServerFact`：对本机实例逐项造条件调用 `DbProbeService` | #1 不可达 → Error（`NET_REACHABLE`）；#2 错密码 → Error；#3 若本机 <2012 不可造则单测映射表（版本号→级别）；#4 主版本 11/12 → Warn；#5 无 dbcreator/无 CREATE ANY DATABASE 且非 sysadmin → Error（自动建库模式）；#6 存在 → Info；#7 库内无权限 → Error；#8 <2GB → Warn（注入盘容量）；#9 collation 不同 → Warn；#10 无加密 → Warn；#11 RCSI=0 → Warn；#12 FULL → Warn。**Error 阻断集合恰 = {1,2,3,5,7}** |
| B102 | 登录失败短路 | 错密码调 `ProbeAsync` | 总耗时 < 5s；#1 Ok（或 Error）；#2 Error；#3~#12 标“未检测（登录失败）”（不逐项等 3s 超时） |
| B103 | 自动建库六步成功 + 复检 | 对本机新库名 `KdsSetupTest_*` 跑 `DbBootstrapService(RunMode=AutoCreate)` | 6 步依次 Success（非 Skipped）；新库 `recovery_model_desc="SIMPLE"`、`is_read_committed_snapshot_on=1`、日志 `max_size=524288/ growth=65536`、`__EFMigrationsHistory` 与种子（`StoreConfig` 1 行、5 语音模板、3 打印模板）；日志文件落 `setup/db-setup-*.log` 且**不含密码**；测试尾部 DROP 该库 |
| B104 | 幂等重跑 | 上例再跑一次 | ①~④ 全 `Skipped`；⑤ 无迁移；⑥ 无新增种子行；复检通过；不报错 |
| B105 | 中途失败不删库 | 在步骤③前注入失败（如改逻辑名查询抛/连接断开替身）；或选一个只读目标 | 停在③ `Failed`；库**仍存在**（`DB_ID` 非空）；无 `DROP DATABASE` 出现在执行 SQL 列表；再次运行 → ①跳过、②跳过、③重试成功 |
| B106 | 使用已有库（RCSI=0 / FULL） | 手造库（`RCSI=0`，`RECOVERY=FULL`）→ `RunMode=UseExisting` | 只跑 ⑤⑥（不改恢复模式、不改 RCSI）；结果是 `Skipped` 的 ①~④；检测 #11/#12 报 Warn；若用户显式调 `EnableRcsi`/`SetSimple` → 执行后 `is_read_committed_snapshot_on=1`/`SIMPLE` 且返回执行记录 |
| B107 | Windows 认证 vs SqlLogin | 分别用 `AuthMode=Windows`（本机 `Integrated Security=true`）与 `SqlLogin` 造 `connection.json` 并连库 | 两者连接串分别含 `Integrated Security=True` / `User Id=…;Password=…`（解密后）；`DbConnectionStringFactory` 单测断言 builder 输出；SqlLogin 且 `passwordProtected` 为空串 → 允许空密码 |
| B108 | 重建库保护（D24） | 目标库存在且有 1 张业务表时尝试“重来” | 该选项禁用/拒绝；仅空库（0 业务表）且显式勾选才 `DROP`；默认从不 DROP |
| B109 | 服务协同：Running → 停 → 改 → 启 | 注入假 `IServiceControl`（记录调用序）：服务 Running | 序列 = `Stop → WaitStopped → (bootstrap) → WriteConnectionFile/ACL → Start → WaitRunning`；Stop 超时 → 中止且不写文件；原本 Stopped → 不自动 Start（Done 页给按钮）；未安装服务 → 跳过并在结果标注 |
| B110 | 5000 端口占用提示 | 假 `TcpListener(127.0.0.1:5000)` 在听且服务未安装 | DbSetup 执行前阻断并提示“检测到 Kds 正在运行”；关掉后可继续 |
| B111 | 单实例互斥 | 同时启动两个 DbSetup（或测试里占 `Global\\Kds.DbSetup`） | 第二个提示已有实例在运行并退出 |
| B112 | 写 `connection.json` 时机 | 在 S1~S4 中途退出 / 在 S5 失败 | 文件**不存在/未变**；仅 S5 成功 + 复检后存在，且 ACL 已设；`configuredBy="SETUP-TOOL"`、`configuredAt` 秒级带时区 |

### I. `POST /api/Admin/Setup/TestDb` / 权限 / 发布门禁

| # | 场景 | 步骤 | 期望 |
|---|---|---|---|
| B113 | 未初始化匿名可调 | 新库无 Owner 账号 → 匿名 `POST Setup/TestDb`（带 `X-Kds-Request: 1`） | 200 + 12 项形状（SQLite 入参 2 项）；不写库 |
| B114 | 未初始化缺 CSRF | 匿名、无 `X-Kds-Request` | `403 FORBIDDEN Reason=MissingCsrfHeader` |
| B115 | 已初始化匿名 / Viewer | 有 Owner 后匿名调 → 401；Viewer 会话调 → 403 `MissingPermission:DB_ADMIN`；Owner 会话调 → 200 | 三种符合 |
| B116 | 入参校验 | 缺 Server/Database、`Database="1bad name"`、`AuthMode=X`、`Provider=X` | 400 `VALIDATION_FAILED` + 对应 `Reason`（§11.6） |
| B117 | 密码不落日志/不回显 | 传 `Password="S3cret!"`，断言应用日志/`OperationLog`/响应体 | 日志与响应**不含** `S3cret!`；响应 `Checks` 无密码字段 |
| B118 | 运行时只读 | 调 `TestDb` 前后对比当前库 `KdsStoreConfig` / `connection.json` / 文件 mtime | 均不变 |
| B119 | G1 门禁（语言包严格） | `SelfCheckGateTests`：`I18nSelfCheckService.Evaluate(LanguagePackCatalog)` | `Errors==0 && Warnings==0`（真实三份包） |
| B120 | G2 门禁（参考快照路由自检） | `SelfCheckGateTests`：读 `docs/Design/reference/ConfigSnapshot.reference.json` → 组装 `RouteModel` → `EvaluateSelfCheck` | `Errors==0`；`AUTO_CREATED_TABLE` 可为 Info；快照内无 `DeviceKey`/`HqStoreToken`/`password`（JSON 扫描断言） |
| B121 | `ConfigSnapshot/Export` | 种子库 + 设置 `DeviceKey`/`HqStoreToken` → `GET Config/Snapshot/Export` | 200 `application/json`；`TerminalConfigs[].DeviceKey` **不存在**（键名断言）；响应文本不含 `DeviceKey` 值、不含 `HqStoreToken` 值；含 `SnapshotVersion/StoreId/ExportedAt/Stations/TerminalConfigs/PrintRules/PrintTemplates/Workflows/DishTypes/DishItems/DiningTables`；`Cache-Control: no-store`；匿名 401 |
| B122 | `ConfigSnapshot/Import` 未实现 | `POST /api/Admin/Config/Snapshot/Import` | 404（路由未注册） |

---

## 14. 建议拆卡清单（8~12 张 coder 卡，含依赖与并行安全）

> 粒度 = 一张卡能独立自测（有卡面「测试案例」段 + 原始测试输出）；依赖用 `parents` 表达。**同文件冲突热点**标注 `⚠`（`VoiceEndpoints.cs` / `KdsApiHost.cs` / `AdminAccessGateTests.cs` / 语言包 JSON：尽量让改这些文件的卡按顺序串行，其余并行）。

| 卡 | 标题 | 主要文件（新/改） | depends on | 并行安全 | 测试重点 |
|---|---|---|---|---|---|
| **1** | `Kds.Core` 路由解析器 `RouteResolver` + 模型（纯函数） | 新 `src/Kds.Core/Routing/{RouteResolver,RouteModels}.cs`；`tests/Kds.Core.Tests/RouteResolverTests.cs` | — | ✅ 与 2~12 全并行（只碰 Kds.Core 新目录 + Core 测试） | B1–B25/B37 的纯函数层（十项判定式、四态、MatchedBy、C4/C5 集合读法、C3 StagePath）；不连 DB |
| **2** | `RoutingCache` + `RoutingSnapshotBuilder` + `RoutingSelfCheckService` + `GET Routing/SelfCheck` | 新 `src/Kds.Api/Routing/{RoutingSnapshotBuilder,RoutingCache,RoutingSelfCheckService}.cs`、`Endpoints/RoutingEndpoints.cs`、`Contracts/RoutingContracts.cs`；改 `MasterSnapshot.cs`(`ConfigRevision`)、`KdsApiHost.cs`(⚠ 注册+Map)、`ErrorCode`(若此卡不带 Trace) ；新 `tests/Kds.Api.Tests/RoutingSelfCheckTests.cs` | 1 | ⚠ 与 3 串行（同 `RoutingCache` 目录/同 `KdsApiHost`）或 2 先 3 后 | B1–B27；缓存失效 B27；截断 B26；权限 B83 |
| **3** | `RoutingQueryService` + `Trace` + `Matrix` + `Matrix/Export` + `ITEM_NOT_FOUND` | 新 `src/Kds.Api/Routing/RoutingQueryService.cs`、`Endpoints/RoutingEndpoints.cs`(⚠ 与 2 同文件，2 先合)、`Contracts/RoutingContracts.cs`；改 `ApiContracts.cs`/`ErrorCode`(新增 `ITEM_NOT_FOUND` + 文案)；新 `tests/Kds.Api.Tests/RoutingTraceTests.cs`、`RoutingMatrixTests.cs` | 2 | ⚠ 串行在 2 之后 | B28–B46；同源 B35；流式 B46；错误码 Core 测试 |
| **4** | 健康检查聚合器重构 + 类别 5→8（只接 Voice/Archive/Logs/Database/CrossDay，新 3 类用占位空服务？**不**：本卡加空类不划算）→ 改为：**聚合器抽取**（5 类行为不变，端点与诊断包同源） | 新 `src/Kds.Api/Health/{HealthSelfCheckAggregator,HealthCategoryNames}.cs`；改 `VoiceEndpoints.cs`(⚠)、`DiagnosticsPackageService.cs`；改 `tests` 中 `CrossDayTests.cs:949`、`DiagnosticsApiTests.cs` 断言；新 `HealthSelfCheckAggregatorTests` | —（不依赖 1~3；与 2/3 并行安全，只要 2/3 尚未改 `VoiceEndpoints`——**约定 2/3 不改 `VoiceEndpoints.cs`**，新端点走独立 `RoutingEndpoints.cs`） | ✅ 并行；⚠ `VoiceEndpoints.cs` 由本卡独占 | 仅既有 5 类；诊断包同构；回归全量 |
| **5** | 打印自检 `PrintSelfCheckService` + `GET Print/SelfCheck` | 新 `src/Kds.Api/Printing/{PrintSelfCheckService,PrinterProbeCache}.cs`、`Contracts/PrintSelfCheckContracts.cs`；改 `KdsApiHost.cs`(⚠)；新 `tests/Kds.Api.Tests/PrintSelfCheckTests.cs`（含 TcpListener B50） | 4（用聚合器接入时的注册位）？**可并入 7**；本卡只出服务+独立端点，接 Health 由卡 7 做 | ✅ 与 2/3/6 并行（不改 `VoiceEndpoints`） | B47–B59；TCP 缓存 B51；无写 B59 |
| **6** | `LanguagePackCatalog` 抽取 + `I18nSelfCheckService` + `GET I18n/SelfCheck` + 启动写 `OperationLog` | 新 `src/Kds.Infrastructure/I18n/LanguagePackCatalog.cs`、`src/Kds.Api/I18n/{I18nSelfCheckService,I18nSelfCheckCache}.cs`、`Contracts/I18nSelfCheckContracts.cs`；改 `AdminReportService.cs`(改用 catalog，行为不变，⚠ 有 18 个报表测试须不回归)、`KdsApiOptions.cs`(`I18nPackDir`)、`KdsApiHost.cs`(⚠ 启动钩子)；新 `tests/Kds.Api.Tests/I18nSelfCheckTests.cs`、`tests/Kds.Infrastructure.Tests/LanguagePackCatalogTests.cs` | — | ✅ 与 2/3/5 并行；⚠ `AdminReportService` 改动须跑 `ReportDetailApiTests`/`ReportLanguagePackTests` | B60–B75；真实包 0 Error 0 Warn（B60） |
| **7** | 统一健康检查接 3 新类 + `Health/SelfCheck/Report`(CSV) + `Action` 字段 + 断言终态 | 改 `src/Kds.Api/Health/HealthSelfCheckAggregator.cs`(⚠ 依赖 2/5/6 的服务)、`VoiceEndpoints.cs`(⚠ Report 端点或新文件 `HealthEndpoints.cs`)、`Contracts/VoiceContracts.cs`(`Action` 可选)；改 `tests` 全部类别断言；新 `HealthReportTests`/`HealthSelfCheckAggregatorTests` 扩 | 2, 5, 6（+4 已合） | ⚠ 串行在 2/5/6 后 | B76–B83；8 类终态断言；B81/B82 |
| **8** | 连接解析：`ConnectionFileStore` + `DbConnectionProtection` + `ConnectionResolver` + `KdsApiOptions` 增补 + 降级矩阵 | 新 `src/Kds.Infrastructure/Setup/{ConnectionFile,DbConnectionProtection,DbConnectionStringFactory,ConnectionResolver}.cs`；改 `KdsApiOptions.cs`、`Program.cs`(提示文案)、`KdsApiHost.cs`(⚠ 注册)、`DbStatusService.cs`(可选 ConnectionSummary)；新 `tests/Kds.Infrastructure.Tests/{DbConnectionProtectionTests,ConnectionFileStoreTests}.cs`、`tests/Kds.Api.Tests/ConnectionResolutionTests.cs` | — | ✅ 与 1/2/3/4/5/6 并行（除 `KdsApiHost` 一行注册、`KdsApiOptions` 增字段——⚠ 与 6 的 `KdsApiOptions` 小改可同卡合并或串行） | B84–B100；DPAPI 往返 B90；ACL B91；优先级 B93–B99 |
| **9** | `DbProbeService` 12 项 + `Post /api/Admin/Setup/TestDb` + 鉴权变体 | 新 `src/Kds.Infrastructure/Setup/{DbProbeService,DbProbeModels}.cs`；新 `src/Kds.Api/Setup/SetupEndpoints.cs`；改 `Auth/AdminEndpointPolicy.cs`（`RequireAdminSessionOrUninitialized`）；改 `KdsApiHost.cs`(⚠ Map)；改 `tests/.../AdminAccessGateTests.cs`(⚠ 例外清单)；新 `DbProbeServiceTests`、`SetupTestDbEndpointTests` | 8（连接模型）+ 4（Health 若加 Database 项——可后置到 7） | ⚠ 与 10 串行（同 `Kds.Infrastructure/Setup/DbProbeModels` 或并行不同文件；`AdminAccessGateTests` 与 7/8 串行） | B101–B102/B113–B118；Error 集合恰 {1,2,3,5,7} |
| **10** | `DbBootstrapService` 自动建库六步 + 已有库分支 + 复检 + `SetupServiceControl` | 新 `src/Kds.Infrastructure/Setup/{DbBootstrapService,SetupServiceControl}.cs`；新 `tests/Kds.Infrastructure.Tests/DbBootstrapServiceTests.cs`（SqlServerFact） | 9 | ⚠ 在 9 后 | B103–B108/B109（服务协同用注入替身） |
| **11** | `Kds.DbSetup` WPF 工程（五步状态机 + 12 项 UI + 计划/执行页 + ACL/服务协同 + 单实例 + 发布脚本） | 新 `src/Kds.DbSetup/**`、`Kds.sln` 加工程、`deploy/windows` 发布命令、`app.manifest`、`tests/Kds.App.Tests`? 不——用 `Kds.DbSetup` ViewModel 单测入 `tests/Kds.App.Tests` 或新测试工程（**约定**：ViewModel 纯逻辑放 `Kds.DbSetup` 并加 `tests/Kds.App.Tests` 引用或新建 `tests/Kds.DbSetup.Tests`；建议 `tests/Kds.DbSetup.Tests`） | 10（服务调用）+ 8（写 connection.json） | 独立（新工程/新目录；`Kds.sln` 冲突风险 ⚠ 与其它加测试工程的卡串行） | S1–S5 状态机转移、守卫（Error 阻断 / Warn 勾选）、取消、重试幂等提示、单实例；**不**需要真 UI 自动化（XAML 编译 + ViewModel 单测） |
| **12** | 语言包三语新增 key（`adm.health/routing/print/i18n/setup.*`）+ G1/G2 门禁测试 + 参考快照 | 改 `docs/Design/lang/{zh-CN,zh-TW,en-US}.json`、新 `docs/Design/reference/ConfigSnapshot.reference.json`、新 `tests/Kds.Api.Tests/SelfCheckGateTests.cs`（或放 `Kds.Printing.Tests` + Api 拆分）、前端卡另开（健康页 8 类/路由矩阵/连接检测页） | 6（i18n 服务）、5（打印自检）、7（聚合器）、8（快照导出） | ⚠ 语言包 JSON 独占（避免与其它卡并行改语言包） | B119/B120/B121；三语键集一致；既有 `ReportLanguagePackTests`/`VoiceLanguagePackTests`/`SoldOutLanguagePackTests` 不回归 |

> **前端卡（不在本清单，PM 另建）**：B-18 健康页 8 类分组 + 导出 CSV + 【去修复】；B-19 路由矩阵/Trace 页；B-12 打印自检 Tab；连接只读检测页；全部走三语键集。本清单 12 张后端卡 + 1 张前端卡 ≈ 13 张；若压到 10 张：卡 4 并入卡 7、卡 9+10 合并、卡 12 的语言包部分并入卡 7。**并行安全最大集 = {1, 4, 5, 6, 8}**（其余按依赖串行）；`⚠` 文件（`VoiceEndpoints.cs` / `KdsApiHost.cs` / `AdminAccessGateTests.cs` / 语言包 JSON / `KdsApiOptions.cs`）建议合并后统一收口。

---

## 15. 未决问题（需 PM / 用户拍板，不阻塞开工，按默认值先做）

| # | 问题 | 本方案默认（未拍板即按此实现） | 影响 |
|---|---|---|---|
| **Q1** | 语言包是否要加 PRD 九项之外的 `I18N_SAME_AS_BASE`（同值未译）Info？ | **不加**（C8；`KDS`/`OK` 等正常同值会误报） | 加则多 1 项 + 文案；G1 严格模式会因此多 Info（不阻断） |
| **Q2** | `Routing/SelfCheck`、`Print/SelfCheck`、`I18n/SelfCheck` 返回是否套 `{ErrorCode, Item}` 信封？ | **套**（`Success(...)`）；`Health/SelfCheck` 维持直出（既有） | 三处风格不统一；前端按各自契约解析（已写清） |
| **Q3** | `Health/SelfCheck/Report` 只做 CSV、PDF 不做（PRD §11.7.6 写 CSV/PDF） | **只 CSV**（`format=pdf` → 400 `InvalidFormat`）；请 PM 在 PRD 记一笔或排 V1.1 | 若用户坚持 PDF → 需 CJK 字体嵌入 PDF 的新卡（SkiaSharp 已有但 PDF 文档模型另写） |
| **Q4** | PRD 08 §10.5 写 `GET /api/Admin/Routing/Matrix?role=`；`role` 是筛列还是筛状态 | **只筛列**（四态语义不变，§5.2） | 若要求“只看该工序的命中”，需明确 `Skipped` 是否按子集重算（会与 `Active` 语义打架） |
| **Q5** | `Health/SelfCheck/Report` 权限：`RequireAdminSession`（本方案）还是 `DiagnosticsExport`（Owner/Manager）？ | **`RequireAdminSession`**（签收要店长能导） | 改 `DiagnosticsExport` 则 Viewer 无法导出 |
| **Q6** | `Setup/TestDb` 匿名（未初始化）是否需要额外限频/仅本机来源？ | **不限频**（D23 留注释）；仅未初始化开放 | 若要求限频/限回环，卡 9 加 5 行 |
| **Q7** | `Workflow(Item)/(Type)` 工序路径接线（C3 既有缺口）是否本阶段一并修？ | **不修**（另卡；自检同源用入口实际口径 `DishType.DefaultStagePath`） | 修的话要同步 `OrderDoneReceiptTests` 等夹具（`Workflow(Type)` 种子顶掉 `DishType.DefaultStagePath`）；修了自检自动跟随 |
| **Q8** | 停用品项是否进矩阵默认视图？ | **不进**（`ActiveItems`；`includeDisabled=true` 才显示，异常含 `ITEM_DISABLED`） | 若要求默认显示停用品项：会出大量 `STAGE_NO_STATION` 噪声，不推荐 |
| **Q9** | `ConfigSnapshot` 导入是否 V1.1 做？ | **本期不做**（D16） | G2 用参考快照文件；导入需求出现另开卡 |
| **Q10** | DbSetup 服务原本 `Stopped` 时执行完是否自动 `Start`？ | **不自动启**（Done 页给按钮；原本 `Running` 被本工具停的必须启回） | 若希望“一键到底”改为自动 Start（一行条件） |
| **Q11** | 打印自检 6 个扩展项（`FONT_MISSING` 等，print-subsystem.md 已设计）是否本期进 Health？ | **进**（同一 `Printing` 类，与 7 项并列；G3 要求 Error=0） | 不进则只做 7 项；进则卡 5 多 ~80 行（已有渲染器/字体解析器） |
| **Q12** | `Database` 类是否新增 `DbConnectionFileInvalid`（连接文件坏导致 Console 降级）？ | **新增**（1 条 Error，§8.1） | 不进则降级只在日志可见，管理端页看不到 |

---

## 附录 A　新增语言包 key 清单（三语键集一致；实现卡落 `docs/Design/lang/{zh-CN,zh-TW,en-US}.json`）

> 键名英文标识符按项目惯例（`adm.*` 管理端）；**值为门店人员看得懂的中文**（不带技术字段名/错误码/PRD 引用）；三语键集必须一致（`ReportLanguagePackTests` 类断言）。下表只列 zh-CN 值；zh-TW/en-US 由语言包卡补并保证键集一致；最终数量以语言包卡核账为准（当前 1099 键）。

**健康检查类别与检查项名称（`adm.health.*`，10 + 7 + 6 + 9 = 32 条 + 类别名 8 条）**

| Key | zh-CN |
|---|---|
| `adm.health.title` | 健康检查 |
| `adm.health.cat.Voice` / `Archive` / `Logs` / `Database` / `CrossDay` / `Routing` / `Printing` / `I18n` | 语音播报 / 归档 / 日志 / 数据库 / 跨日未完成 / 路由 / 打印 / 语言包 |
| `adm.health.route.STATION_NO_SCREEN` | 档口没有绑定屏幕 |
| `adm.health.route.STAGE_NO_STATION` | 品项没有匹配任何档口 |
| `adm.health.route.ROLE_NO_SCREEN` | 品项某工序没有屏幕 |
| `adm.health.route.MULTI_STATION_SAME_STAGE` | 同一工序命中多个档口 |
| `adm.health.route.SCREEN_NO_STATION` | 屏幕没有绑定档口 |
| `adm.health.route.SCREEN_DISABLED_BUT_BOUND` | 停用屏幕仍绑定档口 |
| `adm.health.route.AUTO_CREATED_TABLE` | 自动创建的桌台未补录 |
| `adm.health.route.TABLE_NO_SCREEN` | 桌台没有任何屏幕覆盖 |
| `adm.health.route.PANE_STATION_OVERLAP` | 分屏重复绑定档口 |
| `adm.health.route.PANE_COVERAGE_GAP` | 分屏有档口未覆盖 |
| `adm.health.print.PRINTER_UNREACHABLE` | 打印机连不上 |
| `adm.health.print.PRINTER_NO_EXECUTOR` | 本地打印机没有执行屏幕 |
| `adm.health.print.RULE_WITHOUT_PRINTER` | 打印规则没有可用打印机 |
| `adm.health.print.TEMPLATE_RENDER_FAIL` | 打印模板渲染失败 |
| `adm.health.print.ENCODING_MISMATCH` | 打印机编码不支持中文 |
| `adm.health.print.QUEUE_BACKLOG` | 打印任务积压 |
| `adm.health.print.DEAD_LETTER` | 打印任务彻底失败 |
| `adm.health.print.RULE_WITHOUT_TEMPLATE` | 打印规则没有选择模板 |
| `adm.health.print.TEMPLATE_NODE_UNSUPPORTED` | 模板使用了不支持的内容 |
| `adm.health.print.FONT_MISSING` | 打印模板字体缺失 |
| `adm.health.print.FONT_LANG_UNSUPPORTED` | 模板语言与字体不匹配 |
| `adm.health.print.RENDER_MODE_DOWNGRADED` | 打印机输出模式已降级 |
| `adm.health.print.SECONDARY_LANG_MISSING` | 单据缺少第二语言译文 |
| `adm.health.i18n.I18N_BASE_MISSING_KEY` | 基准语言缺少词条 |
| `adm.health.i18n.I18N_TARGET_MISSING_KEY` | 其他语言缺少词条 |
| `adm.health.i18n.I18N_EXTRA_KEY` | 其他语言多出词条 |
| `adm.health.i18n.I18N_EMPTY_VALUE` | 词条内容为空 |
| `adm.health.i18n.I18N_PLACEHOLDER_MISMATCH` | 词条变量占位不一致 |
| `adm.health.i18n.I18N_PACK_PARSE_FAIL` | 语言包文件无法读取 |
| `adm.health.i18n.I18N_LANG_NOT_WHITELISTED` | 语言代码不在支持范围 |
| `adm.health.i18n.I18N_OVERRIDE_INVALID` | 门店语言覆盖无效 |
| `adm.health.i18n.I18N_VALUE_TOO_LONG` | 词条文字过长 |
| `adm.health.db.DbConnectionFileInvalid` | 数据库连接配置文件损坏 |
| `adm.health.action.fix` | 去修复 |
| `adm.health.action.recheck` | 立即自检 |
| `adm.health.action.exportCsv` | 导出报告 |
| `adm.health.empty` | 全部检查通过 |
| `adm.health.report.signedBy` | 门店负责人签字 |
| `adm.health.report.exportedAt` | 导出时间 |

**路由矩阵 / 追溯（`adm.routing.*`，~20 条）**：`adm.routing.title`「路由可见性追溯」、`adm.routing.matrix.title`「路由总表」、`adm.routing.search`「搜索菜名或编码」、`adm.routing.filter.type`「品类」、`adm.routing.filter.station`「档口」、`adm.routing.filter.role`「工序」、`adm.routing.filter.onlyAbnormal`「只看异常」、`adm.routing.export`「导出表格」、`adm.routing.state.Active`「命中且生效」、`Skipped`「命中但部分工序被跳过」、`None`「未命中」、`ActiveNoScreen`「命中但档口没有可用屏幕」、`adm.routing.abnormal.NO_STATION`「没有匹配任何档口」、`MULTI_STATION_SAME_STAGE`「同一工序命中多个档口」、`ACTIVE_NO_SCREEN`「命中但档口没有可用屏幕」、`SKIPPED_STAGE`「部分工序没有屏幕承接」、`SOLD_OUT`「已沽清」、`ITEM_DISABLED`「品项已停用」、`adm.routing.trace.title`「看看这道菜显示在哪几块屏」、`adm.routing.trace.tableScopeAll`「全店」、`adm.routing.empty`「没有符合条件的品项，换个条件再试」。

**初始化 / DbSetup 连接检测（`adm.setup.*`，~25 条）**：`adm.setup.title`「数据库设置」、`adm.setup.step1`「选择数据库类型」、`adm.setup.step2`「填写连接信息」、`adm.setup.step3`「检查结果」、`adm.setup.step4`「选择初始化方式」、`adm.setup.step5`「开始设置」、`adm.setup.provider.sqlite`「本地数据库（推荐，不用配置）」、`adm.setup.provider.sqlserver`「SQL Server 数据库」、`adm.setup.field.server`「服务器地址」、`adm.setup.field.auth`「登录方式」、`adm.setup.auth.windows`「Windows 身份验证」、`adm.setup.auth.sql`「账号密码验证」、`adm.setup.field.user`「用户名」、`adm.setup.field.password`「密码」、`adm.setup.field.database`「数据库名」、`adm.setup.field.encrypt`「加密连接」、`adm.setup.field.trustCert`「信任服务器证书（仅测试用）」、`adm.setup.field.sqlitePath`「数据库文件位置」、`adm.setup.rememberPassword`「记住密码（加密保存）」、`adm.setup.test`「测试连接」、`adm.setup.next`「下一步」、`adm.setup.back`「上一步」、`adm.setup.retry`「重试」、`adm.setup.ackWarn`「我已知晓以上提示」、`adm.setup.mode.auto`「自动建库」、`adm.setup.mode.existing`「使用已有库」、`adm.setup.recheck`「重新检查」、`adm.setup.done.startMaster`「完成，启动服务」、`adm.setup.stopConfirm`「修改数据库连接需要先停止服务，屏幕会短暂断开，确定继续吗？」、`adm.setup.copyToClipboard`「复制日志路径」。

> 上表共约 **32+8+6+20+25 ≈ 90 条**；实现卡由语言包卡按实际文案增补（三语）。**不要**在 `adm.health.*` 的「检查项名称」里混入 `Detail` 的动态文案（动态句子由后端 `Detail` 直接给中文？——**门店界面**三语需求：`Detail` 是后端生成的句子，**本方案约定**：`HealthSelfCheckItemDto.Detail` 只做**兜底中文**；前端渲染时优先用 `adm.health.<类>.<Code>` 的标题 + 自己拼数量（`Detail` 的 `N` 可由结构化字段取？——当前模型只有 `Detail` 字符串）。**取舍**：为不改统一模型，本期 `Detail` 由后端给中文自然句（含数量与名称）；三语化 `Detail` 留 V1.1（需加 `Args`/模板 key 字段）。**记录为已知偏差（已知偏差-1）**：`Detail` 句子当前只有中文，管理端界面语言 en-US/zh-TW 时 `Detail` 仍中文（标题 key 已三语）。这是为了不破既有 `HealthSelfCheckItemDto` 4 字段模型与 5 类既有 `Detail` 行为。

---

## 附录 B　新增/复用错误码、配置键与状态枚举

**错误码（`ErrorCode` 只增不改）**

| 码 | HTTP | 用途 | `Reason` |
|---|---|---|---|
| `ITEM_NOT_FOUND`（**新增**） | 404 | `Routing/Trace` 品项不存在 | `ItemNotFound:{code或uid}` |
| `VALIDATION_FAILED`（复用） | 400 | Matrix/Trace 参数、`Report` format、`TestDb` 入参、导出超限 | `ItemKeyRequired` / `ItemKeyAmbiguous` / `ItemCodeTooLong` / `InvalidItemUid` / `KeywordTooLong` / `InvalidTypeIds` / `InvalidStationIds` / `InvalidRole` / `InvalidSort` / `InvalidPage` / `InvalidPageSize` / `ExportTooLarge` / `StationCountExceeded` / `InvalidFormat` / `ProviderInvalid` / `ServerRequired` / `DatabaseRequired` / `DatabaseNameInvalid` / `AuthModeInvalid` / `UserRequired` / `PasswordRequired` / `SqlitePathInvalid` |
| `AUTH_REQUIRED` / `FORBIDDEN`（复用） | 401/403 | 只读端点会话、`Setup/TestDb` 初始化后 `DB_ADMIN`、CSRF | `NotAuthenticated` / `MissingPermission:DB_ADMIN` / `MissingCsrfHeader` / `RateLimited`(可选) |
| `INTERNAL_ERROR`（复用） | 500 | 自检内部异常/缓存重建失败 | — |

**配置键（新增，全部有默认值）**：`Kds:ConnectionFile`、`Kds:I18n:PackDir`、`Kds:Setup:ProbeTimeoutMs`(3000)、`Kds:Printing:ProbeTimeoutMs`(1500)、`Kds:Printing:ProbeCacheSeconds`(30)、`Kds:Printing:QueueBacklogThreshold`(50)、`Kds:Routing:SelfCheckMaxItemsPerCode`(50)；环境变量 `KDS_DB_CONNECTION`（无前缀映射，直接读）。

**状态/枚举（字符串闭集，写进代码常量类）**

- 路由四态：`Active` / `Skipped` / `None` / `ActiveNoScreen`
- `MatchedBy`：`TypeInclude` / `ItemInclude`；`ExcludedStations.Reason`：`TypeIncludeExclude`
- `StagePathSource`：`DishTypeDefault`（未来 `WorkflowItem` / `WorkflowType`）
- 矩阵异常码：`NO_STATION` / `MULTI_STATION_SAME_STAGE` / `ACTIVE_NO_SCREEN` / `SKIPPED_STAGE` / `SOLD_OUT` / `ITEM_DISABLED`
- 自检 `Action`：`Config.Station` / `Config.Terminal` / `Config.Table` / `Config.Dish` / `Print.Printer` / `Print.Rule` / `Print.Template` / `Print.Jobs` / `Setup.DbSetup`
- `connection.json` 状态：`None` / `Ok` / `Invalid` / `DecryptFailed` / `Unreadable`；来源：`Environment` / `ConnectionFile` / `Config` / `Default`
- 12 项检测 `Level`：`Ok` / `Error` / `Warn` / `Info`（`Info` 只用于 #6）；`No` 1..12 固定
- `OperationLog.Action` 新增值：`I18nSelfCheck`、`SelfCheckReport`

---

## 附录 C　涉及文件清单（实现卡对照）

**新增（`src/`）**：`src/Kds.Core/Routing/{RouteResolver,RouteModels}.cs`；`src/Kds.Infrastructure/I18n/LanguagePackCatalog.cs`；`src/Kds.Infrastructure/Setup/{ConnectionFile,DbConnectionProtection,DbConnectionStringFactory,ConnectionResolver,DbProbeService,DbProbeModels,DbBootstrapService,SetupServiceControl}.cs`；`src/Kds.Api/Routing/{RoutingSnapshotBuilder,RoutingCache,RoutingSelfCheckService,RoutingQueryService}.cs`；`src/Kds.Api/Printing/{PrintSelfCheckService,PrinterProbeCache}.cs`；`src/Kds.Api/I18n/{I18nSelfCheckService,I18nSelfCheckCache}.cs`；`src/Kds.Api/Health/{HealthSelfCheckAggregator,HealthCategoryNames}.cs`；`src/Kds.Api/Setup/SetupEndpoints.cs`；`src/Kds.Api/Contracts/{RoutingContracts,PrintSelfCheckContracts,I18nSelfCheckContracts}.cs`；`src/Kds.Api/Endpoints/{RoutingEndpoints,HealthEndpoints}.cs`；`src/Kds.DbSetup/**`（新工程）。

**改动（`src/`，尽量小）**：`src/Kds.Api/Snapshot/MasterSnapshot.cs`（`ConfigRevision`）；`src/Kds.Api/Configuration/KdsApiOptions.cs`（连接解析 + 配置键 + 状态字段）；`src/Kds.Api/Program.cs`（拒绝启动中文提示）；`src/Kds.Api/KdsApiHost.cs`（DI 注册 + `MapRoutingEndpoints/MapSetupEndpoints`）；`src/Kds.Api/Endpoints/VoiceEndpoints.cs`（Health 端点改调聚合器；`Action` 字段）；`src/Kds.Api/Diagnostics/DiagnosticsPackageService.cs`（改调聚合器）；`src/Kds.Api/Services/AdminReportService.cs`（改用 `LanguagePackCatalog`）；`src/Kds.Api/Auth/AdminEndpointPolicy.cs`（`RequireAdminSessionOrUninitialized`）；`src/Kds.Api/Contracts/VoiceContracts.cs`（`HealthSelfCheckItemDto.Action` 可选）；`src/Kds.Core/Domain/Enums/ErrorCode.cs` + `src/Kds.Api/Contracts/ApiContracts.cs`（`ITEM_NOT_FOUND`）；`src/Kds.Api/Services/DbStatusService.cs`（`ConnectionSummary`）；`src/Kds.Api/Services/Maintenance/MaintenanceSelfCheckService.cs`（`DbConnectionFileInvalid`）；`Kds.sln`（新工程）；`deploy/windows`（DbSetup 发布命令）。

**测试**：`tests/Kds.Core.Tests/RouteResolverTests.cs`；`tests/Kds.Api.Tests/{RoutingSelfCheckTests,RoutingTraceTests,RoutingMatrixTests,PrintSelfCheckTests,I18nSelfCheckTests,HealthSelfCheckAggregatorTests,HealthReportTests,ConnectionResolutionTests,SetupTestDbEndpointTests,SelfCheckGateTests}.cs`；`tests/Kds.Infrastructure.Tests/{LanguagePackCatalogTests,DbConnectionProtectionTests,ConnectionFileStoreTests,DbProbeServiceTests,DbBootstrapServiceTests}.cs`；`tests/Kds.DbSetup.Tests`（ViewModel 状态机）；**同步改** `CrossDayTests.cs:949`、`DiagnosticsApiTests.cs:606`、`AdminAccessGateTests.cs`（只读端点策略 + 写计数例外）。

**文档（非本卡，实施卡时按需）**：`docs/Design/reference/ConfigSnapshot.reference.json`（G2）；语言包三份；PRD 侧 PM 同步项见 §1（C2/C6/C7 等）。

---

**方案完**
