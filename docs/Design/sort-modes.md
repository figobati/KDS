# 作业屏「排序方式」可配置（桌台排序号 / 桌台号 / 桌台名 / 区域 / 等待时长 / 菜品名）— 架构方案

> **卡**：t_5b36684a（architect 架构方案卡）· **分支** `wt/t_5b36684a`（基线 `main eee3386`，`t_cf8d030f` 排序补齐已合并）
> **产出**：本文件。**本卡只出方案 + 契约 + 边界用例**；不改 `src/`、`docs/Prd/`（含两份 DDL）、`docs/Prd/schema/`、`docs/ProtoType/`、`docs/Design/lang/*.json`；不拆卡不建卡（PM 拆）；PRD / 文档联动只列清单（§8）。
> **输入真值顺序**：卡面「要你产出」→ 本方案 §1 现状（基线 `main eee3386` 实测行号）→ 已合并实现 `t_cf8d030f` → PRD 04 §3.1.1 / §3.2.3 / §3.2.4 / KDS-07 §9.2 / KDS-08 §10.5。
> **范围**：① 排序值域（表级 5 值 + 菜品名 1 值）；② 两种卡（桌台卡 / 菜品合并卡）的**可执行比较器**；③ 记忆字段与窄写端点扩展；④ `DetailRowDto.TableName` 本地化泄漏修正（**前置必做**）；⑤ 顶栏排序控件（两颗按钮 → 单一下拉）+ 六语文案；⑥ 边界用例清单 + E2E 断言改动清单。
> **不做**：升降序开关（D4）；管理端终端卡设排序（D6）；拆份（Single）/ 综合屏（§2.2）；卡内菜行排序（D8）；服务端下推排序（D2）；新增表 / 列 / 端点 / 错误码（§4.6 / §5.3）。

---

## 0. 方案摘要

1. **排序仍然只在屏端做**（`docs/ProtoType/app.html` 客户端比较器，现状即如此）：服务端**不做**排序逻辑、`ActiveItems` 不加排序参数、`CardSummaryDto` 不加字段；服务端只负责**存取 + 归一化 + 下发**两个屏级枚举字段。`DetailRowDto` 现有字段（`TableNo` / `TableName` / `AreaName` / `TableSortOrder` / `DishName` / `WaitSeconds` / `IsCrossDay`）**一个不加**就够用。
2. **值域两套**：`TableView_SortMode` = `TableOrder`（默认）/ `TableCode` / `TableName` / `Area` / `WaitDuration`；`ItemView_SortMode` = 同上 5 值 + `DishName`（仅合并卡）。旧值兼容：`TableOrder` 语义不变（= 桌台排序号）；`ItemView_SortMode` 的旧值 `TableFirst` **归一为 `TableOrder`**（旧别名，读端 + 写端都认）。读端遇未知值**静默回落** `TableOrder`。
3. **`ItemView_SortMode` 语义扩为「菜品模式 · 合并形态排序（合并卡顺序 + 右栏明细顺序同一口径）」**：菜品模式顶栏与桌台模式共用同一个排序下拉；右栏原来那两颗本地态按钮（「按桌台号 / 按等待时长」）**删除**，明细顺序跟随 `ItemView_SortMode` 的「表级投影」（`DishName` 时回落 `TableOrder`）。理由：合并卡与右栏明细都是「这道菜分布在哪些桌」的同一批行，一套排序一套记忆，顺带把 PRD 04 §3.2.3 写的「屏幕记忆 `ItemView_SortMode`」（现状未落地）补齐。
4. **不新增端点**：扩现有 `PUT /api/Terminal/{terminalId}/SortMode` 的 body，`TableView_SortMode` / `ItemView_SortMode` **各自可选、至少带一个**；两列一起改 = 一次 `ConfigVersion + 1`、一次推送。`GET …/Config`、`ConfigChanged`、`TerminalConfigResponse` 尾 +`ItemView_SortMode`（`TableView_SortMode` 已在）。V1 **只在屏端设**，管理端终端卡不加控件、不加管理端窄写端点。
5. **前置 bug（必做，否则「按桌台名」排的是 JSON 文本）**：`SnapshotLoader.LoadOrderLines` 把 `LineState.TableName` 填成了 `DiningTable.TableName` 的**原始本地化 JSON 串**（`{"zh-CN":"一号桌"}`，POS `DiningTable.Sync` 存的就是这个格式），`DisplayQueryService.ToDto` 又优先取它 → 投影重载后 `DetailRowDto.TableName` 是 JSON 原文。必须改成已解析展示名（与 `TableState.TableName` / 实时推送路径 `PosEventService` 同口径，§5.1）。
6. **UI**：顶栏 `.wk-tsort` 的两颗按钮（「按桌台号 / 按等待时长」，其中「按桌台号」实际排的是桌台排序号 **名不符实**）改成**原生 `<select>`**（`.wk-tsort` 容器保留，`data-sel="tsort"`），选项 5/6 个，中文原文 key + `APP_I18N_EXTRA` 六语；桌台视图与菜品（合并）视图显示，单菜 / 综合屏不显示。**不加**升序/降序开关（D4）。
7. **不变量钉死**：层级优先级 = **跨日层（置顶） > 堂食层 > 外卖/无桌台层（最后）**；层内才按所选排序；空桌（无可见行）不出卡；卡片排序永远在筛选/搜索**之后**、分页**之前**（即 `sorted → filtered → pageSlice`）。

---

## 1. 现状盘点（基线 `main eee3386` 实测）

| # | 现状（出处，行号为 `main eee3386`） | 与本改造的关系 |
|---|---|---|
| 1 | 排序**全部在屏端**：`docs/ProtoType/app.html` `source()`（L644–666）桌台卡排序；`dishCards()`（L538–568）合并卡排序；`mergeLinesOf()`（L1525–1533）右栏明细排序；`cmpSortOrder()`（L667–673）；`secOf()`（L521）。服务端 `DisplayQueryService` / `DisplayAssembler` **没有任何 `OrderBy`**（已核对） | 排序逻辑全部在 §3；服务端零排序代码（D2） |
| 2 | 桌台卡现状：`S.tsort`（L587 `'table'` 默认 / `'wait'`）；比较器 = 跨日 ↓ →（wait）`secOf(wait)` ↓ → `cmpSortOrder(sortOrder)` ↑（null 最后）→ `String(no).localeCompare` | 保留默认行为（TableOrder / WaitDuration 逐字节等价），扩为 5 值（§3.2） |
| 3 | 合并卡现状：`minSort`（L545 初始化 / L561–562 取组内最小非空 `sortOrder`）→ 最长等待 ↓；跨日恒置顶（L565–567） | 抽成「锚桌法」6 值（§3.3） |
| 4 | 右栏明细现状：`S.dsort`（L584 `'table'` 默认 / `'wait'`，**纯内存不记忆**），比较器 `cmpSortOrder → 等待↓`（L1530–1531） | 改由 `ItemView_SortMode` 驱动（D5 / §3.5） |
| 5 | 顶栏排序控件：`app.html` L2451–2459 `S.view==='table'` 时渲染 `.wk-tsort` 内两颗 `.mrd-sortb`（`data-act="tsort"` `data-v="table"/"wait"`，文案「按桌台号 / 按等待时长」）；动作 L2821–2835；写回 `pushTableSortMode` L3627–3660；`normTableSortMode`/`applyTableSortMode` L3468–3474；`/Config` 读 L3516/L3522–3523；`ConfigChanged` L3582/L3585 | 控件改下拉（§6）；注意现状文案「按桌台号」= 实际按 `TableSortOrder`，**名不符实**，本次拆成 `TableOrder`（按桌台排序号）与 `TableCode`（按桌台号）两个选项 |
| 6 | 右栏排序控件：`app.html` L1585–1589 `mergeDetailHTML()` 里 `.mrd-sort` 两颗按钮（`data-act="msort"`）；动作 L2820 `else if(a==='msort'){S.dsort=...;paintMerge()}` | D5：删除该控件，右栏跟随 `ItemView_SortMode` |
| 7 | 屏端数据装配：`rebuild()`（L4090–4155）从 `DetailRowDto` 建 `TABLES[]`（L4120–4137：`no`/`orderType`/`orderId`/`tableId`/`sortOrder`/`wait`/`crossDay`…）与 `DISH_LINES[]`（L4140–4151：`tb`/`idx`/`type`/`sort`/`sortOrder`/`d`/`w`…）——**卡片上没带 `TableName` / `AreaName` / 原始 `TableNo`** | 必须补挂（§5.5-1）；注意 `no` 是**显示号**（可能带 `#2` 去重后缀，L4118–4119），排序必须用**原始桌台号** `TableNo` |
| 8 | `DetailRowDto`（`TerminalContracts.cs` L97–135）已有 `TableNo`/`TableName`/`AreaName`/`TableSortOrder`（L135 尾）/`DishName`/`WaitSeconds`/`IsCrossDay`/`CrossDayDays`/`LineNo` | **不加字段**（§5.1）；仅修 `TableName` 的解析 bug |
| 9 | `SnapshotLoader.LoadOrderLines`（L236–254）：`AreaName: relation?.AreaNameSnapshot ?? table?.AreaName`（纯串，OK）、`TableNo: detail.TableNo ?? relation?.TableCodeSnapshot ?? table?.TableCode`、**`TableName: table?.TableName`（原始本地化 JSON！）**；`TableState` 投影（L126–132）用的是 `ResolveName(table.TableName ?? table.TableCode, store.MainLang)`；实时推送路径 `PosEventService`（L6045–6057）用的是 `tableState?.TableName`（已解析） → **两条路径不一致** | §5.1 修正（依赖项） |
| 10 | `DisplayQueryService.ToDto`（L244–250）：`tableName = line.TableName; if(TryGetTable) tableName ??= table.TableName;` → `line.TableName` 非空（JSON 原文）时**永不回落**到已解析名 | 修 `LoadOrderLines` 一处即可同时修好两条路径 |
| 11 | `DetailRowDto.TableName` 在屏端**目前未被使用**（全仓 grep：`app.html` 无 `TableName`/`AreaName` 引用） | 所以该 bug 至今没暴露；「按桌台名 / 按区域」一上就暴露 → 必须本卡前置修 |
| 12 | `TerminalConfig` 实体（`Entities/TerminalConfig.cs` L27–30）：`ItemView_SortMode`（`nvarchar(32)`，配置默认 `TableFirst`，`TerminalConfigConfiguration.cs` L35）、`SingleView_SortMode`（默认 `WaitDuration`，L36）、`TableView_SortMode`（默认 `TableOrder`，L38）；`AdminCommandService` 新建终端（L98–101）显式赋 `ItemView_SortMode="TableFirst"` / `SingleView_SortMode="WaitDuration"` / `TableView_SortMode="TableOrder"` | 列宽 32 够用（最长 `WaitDuration` 12 / `TableName` 9 / `DishName` 8）；**零 DDL**（§4.6） |
| 13 | `TerminalState`（`SnapshotModels.cs` L125–153）尾 `TableViewSortMode`；`SnapshotLoader.ProjectTerminal`（L367–413）只认 `WaitDuration` 其余归一 `TableOrder`（L411–413）；**没有** `ItemViewSortMode` | 扩 TableView 归一 5 值 + 新增 `ItemViewSortMode`（§4.4） |
| 14 | `TerminalConfigResponse`（`TerminalContracts.cs` L29–43）尾 `TableView_SortMode`；`ConfigChangedDto`（`PollContracts.cs` L69–78）尾 `TableView_SortMode`；构造点：`TerminalConfigService.cs` L59–63、`AdminCommandService.OkConfig`（L1527–1555）、`PushConfigChangedAsync`（L1463–1492） | 尾 +`ItemView_SortMode`（3 个构造点 + 1 个 DTO） |
| 15 | 窄写端点：`KdsEndpoints.cs` L93–110 `PUT /api/Terminal/{terminalId:guid}/SortMode` → `AdminCommandService.UpdateTerminalSortModeFromScreenAsync`（L592–637）：快照存在（401 `TerminalNotFound`）→ 启用（403）→ `X-Kds-DeviceKey`（401 `DeviceKeyMismatch`，未配置放行）→ 字段必填（400 `SortModeRequired`）→ `TryNormalizeTableViewSortMode`（L643–662，只认 2 值，否则 400 `SortModeInvalid`）→ `ApplyTerminalSortModeAsync`（L667–698，同值幂等；变化写列 + `ConfigVersion+1` → 重载投影 → 只推本终端组；`UpdatedBy="Terminal"`；不写 `OperationLog`） | 扩值为两字段（§4.3）；`SortModeRequired` / `SortModeInvalid` 原样复用 |
| 16 | 整块管理端 PUT `UpdateTerminalAsync`（L162–213）：只写绑定/范围/`EnableOperate`/`IsEnabled`/`CardRows`，**不碰**任何 SortMode 列 | 契约保持；补 ItemView 断言（§5.6） |
| 17 | 六语：`app.html` `APP_I18N_EXTRA`（L61 起）已有 `'按桌台号'` / `'按等待时长'`（L90–91）；`js/i18n.js` 已有 `"排序"` 词条；**没有** `按桌台排序号` / `按桌台名` / `按区域` / `按菜品名` | 新增 4 条（§6.2） |
| 18 | E2E：`tests/web/e2e/board-sort.spec.ts`（S1 桌台卡：`.wk-tsort [data-act="tsort"][data-v="wait"]` 点击 + `aria-pressed`；S2 合并卡：`mergeCardOrder` + 右栏 `.wk-detail [data-act="msort"]`）；`helpers/pos.ts` `syncTable(request, tableCode, areaName='一楼大厅', sortOrder=90)`，TableName 固定 `{ 'zh-CN': '测试桌 ' + code }` | 断言改动清单 §6.5；`syncTable` 需增可选 `tableName` 参数（§6.5） |
| 19 | 管理端：`AdminTerminalDto` 无任何 SortMode 字段；无 `PUT /api/Admin/terminals/{uid}/SortMode`；`admin.html` 终端卡无排序控件 | V1 不动（D6） |

---

## 2. 口径裁决与关键决策

### 2.1 口径裁决（冲突一次收口）

| # | 问题 | 裁决 |
|---|---|---|
| C1 | 排序在客户端还是服务端做？ | **客户端**（D2）。现状即客户端（屏端比较器），服务端 `DisplayAssembler` 不排序；改服务端要做排序参数透传 + 每屏缓存 + 增量推送重排，代价大、收益零（卡片本就按 `Details` 客户端聚合） |
| C2 | 「按桌台号」现在名不符实 | 拆成两个选项：`TableOrder` = **按桌台排序号**（`DiningTable.SortOrder`，管理端「桌台管理」配的先后；文案改「按桌台排序号」）；`TableCode` = **按桌台号**（`TableCode`，自然序，`A2 < A10`、`ka2 < ka10`）。旧默认 `TableOrder` 语义**不变** |
| C3 | 跨日卡 vs 外卖卡谁优先（既有实现：跨日先判 → 优先于外卖最终层） | **层级优先：跨日层 > 堂食层 > 外卖层**。跨日外卖卡在跨日层（业务告警级别最高）；外卖置底只约束「非跨日」卡。与现状 `crossDay → sortOrder(null 最后)` 一致 |
| C4 | 「排完后」与筛选 / 搜索 / 分页的关系 | 顺序固定：**排序（`source()` / `dishCards()`）→ 筛选与搜索（`filtered()`）→ 切页（`pageSlice`）**。筛选是过滤器不改顺序；排序切换后 `S.pg = 1` |
| C5 | 加字段到卡片对象会污染搜索串（`filtered()` L688 用 `JSON.stringify(x)`） | 新增的排序专用字段命名 `tname` / `area`（+ 原始 `tableNo`），并在 `filtered()` 的搜索串里**只剔除这 3 个新增字段**（其余字段口径不变，避免动到既有搜索命中面）。`dishCards()` 的搜索本来就只看菜名 + `tb`，不受影响 |
| C6 | `ItemView_SortMode` 旧语义（PRD 07：合并形态**明细**排序 `TableFirst`/`WaitDuration`）与新需求（合并**卡**顺序）冲突？ | **合并**：字段语义 = 菜品模式·合并形态排序，**合并卡 + 右栏明细同口径**（D5）。旧值 `TableFirst` = 桌台优先 = `TableSortOrder` 升序 → 归一为 `TableOrder`；`WaitDuration` 原义保留。旧默认 `TableFirst`（库默认值）读端归一为 `TableOrder`，**不改 DDL 默认值**（不引迁移） |
| C7 | 右栏还要不要自己的排序切换？ | **不要**（D5）。删除 `.mrd-sort` 两颗按钮；右栏明细 = `ItemView_SortMode` 的表级投影；`DishName` 模式下右栏回落 `TableOrder`（同一道菜的明细行比菜名无意义） |
| C8 | `SingleView_SortMode` / 拆份 / 综合屏 | **本期不做**（§2.2）。字段、值域（`WaitDuration` / `TableOrder`）、默认全部不动，也不下发到 `/Config` |
| C9 | `DetailRowDto.TableName` 是 JSON 原文（§1 #9/#10） | 判定为**必须前置修的真 bug**（D7 / §5.1）。不是「顺手优化」：不修则「按桌台名 / 按区域/按菜品名」里前两个会按 `{"zh-CN":"..."}` 的字节排 |
| C10 | 同一桌两张卡（同 `TableNo` 不同 `OrderId`，显示号带 `#2`）怎么排 | 排序键用**原始 `TableNo`**（不是带 `#2` 的显示号）；全键相等时最终兜底 `orderId` 字符串升序（全序、与输入顺序无关） |

### 2.2 作用对象（本期范围）

| 对象 | 是否纳入 | 说明 |
|---|---|---|
| 桌台模式 · **卡片顺序** | ✅ 纳入 | `source()`（`TABLES.concat(TAKEOUT)`），`S.tsort`，5 值 |
| 桌台模式 · **卡内菜行** | ❌ 不改 | 保持 `跨日 → LineNo → 菜名`（`rebuild()` L4111）。理由：卡内是同一桌的菜，表级排序键恒等、比了无意义；`LineNo` 升序 = 下单顺序 = PRD 04 §3.1.1「二级排序：同卡内按下单时间升序」；等待时长在行上已有独立显示 |
| 菜品模式（合并）· **合并卡顺序** | ✅ 纳入 | `dishCards()`，`S.isort`，6 值（多桌卡按「锚桌」比，§3.3） |
| 菜品模式（合并）· **右栏明细** | ✅ 纳入（跟随 `ItemView_SortMode`） | `mergeLinesOf()`（L1525–1533）；`DishName` 回落 `TableOrder`；删除 `.mrd-sort` 独立控件 |
| 菜品模式 · 拆成单份（Single） | ❌ 本期不做 | `SINGLES`（`source()` L646）保持现状；`SingleView_SortMode` 字段与值域不动（Q5） |
| 综合屏（Combo） | ❌ 本期不做 | `COMBOS` 保持现状 |
| 管理端终端卡 | ❌ 本期不做（V1 只屏端） | D6 / Q3 |

### 2.3 关键决策总表

| # | 决策 | 选型 | 为什么不选另一个 |
|---|---|---|---|
| **D1** | 值域 | 表级 5 值 `TableOrder`/`TableCode`/`TableName`/`Area`/`WaitDuration`；`ItemView_SortMode` 另加 `DishName`。全部 PascalCase 英文码、去空白大小写不敏感归一 | 中文枚举不可做配置值 / 日志；数字枚举不可读。与 `VoiceConflictPolicy`、`VoiceOutput` 同风格 |
| **D2** | 排序落点 | 客户端（`app.html`），服务端零排序逻辑 | 服务端排序要改 `ActiveItems` 契约 + 快照缓存 + 推送重排 + `CardSummaryDto` 加字段，且屏端已按 `Details` 自己聚合卡片，纯重复 |
| **D3** | 默认值 | `TableOrder`（`TableView_SortMode` 与 `ItemView_SortMode` 读端归一后均为 `TableOrder`）；默认行为与 `t_cf8d030f` **逐字节等价** | 保持现状零回归；「按等待时长」仍可选 |
| **D4** | 升序/降序开关 | **不加**（V1）。每个选项的方向已固定且符合直觉：`TableOrder`/`TableCode`/`TableName`/`Area`/`DishName` 升序；`WaitDuration` 固定倒序（最久优先） | 加了就把值域翻倍（5→10、6→12）、UI 多一个控件、`PUT` 多一个字段；后厨要的是「换维度」，不是「反着排」；真要再加 `Desc` 后缀值即可扩展（列宽 32 够） |
| **D5** | `ItemView_SortMode` 覆盖范围 | 合并卡 + 右栏明细同口径；`TableFirst` → `TableOrder` 旧别名；删除右栏独立两颗按钮 | 否决「只给合并卡加新字段、右栏保持独立」：多一个字段/多一套记忆/PRD 04 §3.2.3 写的「记忆 `ItemView_SortMode`」永远落不了地；否决「右栏继续只认 `table/wait`」：顶栏选「按区域」时右栏还是旧顺序，现场必然报 bug |
| **D6** | 管理端能不能设 | **V1 只屏端**。不改 `AdminTerminalDto` / `admin.html` / 不加 `PUT /api/Admin/terminals/{uid}/SortMode`；整块 `PUT /api/Admin/terminals/{uid}` 继续不碰两列 | 排序是「师傅站位上的即时偏好」，与 `CardRows` / `VoiceConflictPolicy` 同类；管理端多一个写面 = 多一套鉴权/幂等/推送/测试；运维需要远程设「统一排序」时再开（Q3 已列） |
| **D7** | `DetailRowDto.TableName` | 修为已解析展示名（`ResolveName(table.TableName ?? table.TableCode, store.MainLang)`），与 `TableState` / 实时推送路径一致 | 不修 → 排序按 JSON 原文；屏端虽然现在不显示 `TableName`，但一旦「按桌台名」上线即错 |
| **D8** | 卡内菜行 | 不变（跨日 → `LineNo` → 菜名） | 见 §2.2 |
| **D9** | 全序与兜底 | 每个比较器最后都有确定性兜底（见 §3），不依赖 `Array.prototype.sort` 稳定性与输入顺序 | 刷新 / 增量后顺序漂移是现场最烦的「卡乱跳」 |
| **D10** | 端点 | 扩 `PUT /api/Terminal/{terminalId}/SortMode`（两字段各自可选、至少一个）；不新开端点 | 同屏同写面同鉴权链；KDS-08 只有这一行端点要改 |
| **D11** | `ItemView_SortMode` 的库默认值 | 保持 `Configurations` 里 `HasDefaultValue("TableFirst")` **不改**（零迁移）；读端归一；新建终端 `AdminCommandService` L98 改显式 `"TableOrder"`（可选建议，非必须） | 改 EF 默认值要迁移 + DDL 同步 + `SchemaContractTests` 对账，收益仅「库里好看」 |

---

## 3. 排序规则契约（可直接抄进实现卡）

> 以下函数是**唯一的排序规则真值**；所有符号名建议照抄（`app.html` 内联脚本，ES5 风格 `var`/`function`，与文件现有风格一致）。

### 3.1 基础比较原语

```js
/* 规范化：NFKC + 去首尾空白；null/undefined → '' */
function normTxt(s){ return String(s==null?'':s).normalize('NFKC').trim(); }

/* ① 桌台排序号升序：null / '' / 非数字 恒排最后 */
function cmpSortOrder(a,b){
  var an = a==null || a==='' || !isFinite(Number(a));
  var bn = b==null || b==='' || !isFinite(Number(b));
  if(an&&bn) return 0;
  if(an) return 1;
  if(bn) return -1;
  return Number(a)-Number(b);
}

/* ② 自然序（桌台号）：数字段按数值比，非数字段按小写码元比；
      数值相等再比原始数字串（长度 → 码元）保证全序（'A5' < 'A05'）。
      例：'A2' < 'A10'，'ka2' < 'ka10'，'p95a' < 'p95m' < 'p95x' */
function natTokens(s){
  var t = normTxt(s).toLowerCase().match(/\d+|\D+/g);
  return t || [];
}
function cmpNatural(a,b){
  var A=natTokens(a), B=natTokens(b), n=Math.min(A.length,B.length);
  for(var i=0;i<n;i++){
    var x=A[i], y=B[i];
    if(x===y) continue;
    var xd=/^\d/.test(x), yd=/^\d/.test(y);
    if(xd&&yd){
      var xn=x.replace(/^0+/,''), yn=y.replace(/^0+/,'');
      if(xn.length!==yn.length) return xn.length-yn.length;
      if(xn!==yn) return xn<yn?-1:1;
      if(x.length!==y.length) return x.length-y.length;   // '5' < '05'
      return x<y?-1:1;
    }
    return x<y?-1:1;                                       // 小写码元序（确定性）
  }
  return A.length-B.length;
}

/* ③ 文本序（桌台名 / 区域名 / 菜品名）：ICU 中文拼音序 + 数字自然；
      空串恒排最后；Collator 判等再用码元序兜成全序 */
var TXT_COLL = (typeof Intl!=='undefined' && Intl.Collator)
  ? new Intl.Collator('zh-Hans-CN', {numeric:true, sensitivity:'base'}) : null;
function cmpTxt(a,b){
  var x=normTxt(a), y=normTxt(b);
  if(x===''||y===''){ if(x===''&&y==='') return 0; return x===''?1:-1; }
  if(TXT_COLL){ var r=TXT_COLL.compare(x,y); if(r) return r<0?-1:1; }
  return x<y?-1:(x>y?1:0);
}

/* ④ 等待秒数倒序（secOf 沿用现有 L521；'100:00' vs '25:00' 必须按秒比） */
function cmpWaitDesc(a,b){ return secOf(b)-secOf(a); }

/* ⑤ 码元序（最终兜底：orderId / mergeKey / 显示单号） */
function cmpOrd(a,b){ var x=String(a==null?'':a), y=String(b==null?'':b); return x<y?-1:(x>y?1:0); }

/* ⑥ 空值判定 */
function isEmpty(v){ return v==null || v===''; }
```

**原语选型说明**
- 桌台号 / 单号用**码元序**（不用 `localeCompare`）：`localeCompare` 不传 locale 时结果依宿主 ICU/系统语言，`A2` 与 `a2` 大小写、全半角依环境而变；本方案要求「同一份数据在 Chromium / WebView2 / 语言切换后顺序一致」。
- 桌台名 / 区域名 / 菜品名用 `Intl.Collator('zh-Hans-CN',{numeric:true,sensitivity:'base'})`：中文按拼音（干锅花菜 `gan` < 宫保鸡丁 `gong`）、数字自然（`2号包间` < `10号包间`）、大小写与重音不敏感；同分再码元兜底 → 仍是全序。若 `Intl` 不可用（理论不会），回退码元序（仍确定性）。
- **菜品名取服务端 `DetailRowDto.DishName`（门店主语言名）**，不取屏端翻译层文本 → 切屏语言（zh/en/de…）**不改变** `DishName` 排序。

### 3.2 桌台模式 · 桌台卡比较器

卡片对象新增字段（在本节约定名，§5.5 给出赋值来源）：

| 字段 | 类型 | 来源 |
|---|---|---|
| `tableNo` | string | 原始 `DetailRowDto.TableNo`（外卖 = `''`） |
| `tableName` | string | `normTxt(first.TableName) \|\| tableNo`（无名 / 主数据缺失回落桌台号） |
| `areaName` | string | `normTxt(first.AreaName)`（可空） |
| `no`（已有） | string | 显示号（外卖 `外卖#xxxx`；重桌加 `#2`），**只用于显示与最终兜底，不用于主排序** |
| `orderType`（已有） | `'dine' \| 'take'` | `take = !first.TableNo` |
| `sortOrder`（已有） | number \| null | `DetailRowDto.TableSortOrder` |
| `wait`（已有） | `'MM:SS'` | 卡内最长等待 |
| `crossDay`（已有） | bool | 卡内任一行 `IsCrossDay` |
| `orderId` | string | `first.OrderId` |

**层级（任何 mode 都先过）**：`跨日层(0) < 堂食层(1) < 外卖层(2)`；同层内才按 mode 比。

| mode | 堂食卡（同层，依次比） | 外卖卡（同层，依次比） |
|---|---|---|
| `TableOrder`（默认） | ① `cmpSortOrder(sortOrder)`↑ ② `cmpNatural(tableNo)`↑ ③ `cmpWaitDesc(wait)` ④ `cmpOrd(orderId)`↑ | ① `cmpNatural(no)`↑ ② `cmpWaitDesc(wait)` ③ `cmpOrd(orderId)`↑ |
| `TableCode` | ① `cmpNatural(tableNo)`↑ ② `cmpSortOrder(sortOrder)`↑ ③ `cmpWaitDesc(wait)` ④ `cmpOrd(orderId)`↑ | 同左（外卖按显示单号自然序） |
| `TableName` | ① `cmpTxt(tableName)`↑ ② `cmpNatural(tableNo)`↑ ③ `cmpSortOrder(sortOrder)`↑ ④ `cmpWaitDesc(wait)` ⑤ `cmpOrd(orderId)`↑ | 同左 |
| `Area` | ① `cmpTxt(areaName)`↑（空 → `cmpTxt` 已保证排最后）② `cmpNatural(tableNo)`↑ ③ `cmpSortOrder`↑ ④ `cmpWaitDesc(wait)` ⑤ `cmpOrd(orderId)`↑ | 同左 |
| `WaitDuration` | ① `cmpWaitDesc(wait)` ② `cmpSortOrder(sortOrder)`↑ ③ `cmpNatural(tableNo)`↑ ④ `cmpOrd(orderId)`↑ | ① `cmpWaitDesc(wait)` ② `cmpNatural(no)`↑ ③ `cmpOrd(orderId)`↑ |

> **与 `t_cf8d030f` 现状等价性核对**：`TableOrder` 现状 = 跨日 → `cmpSortOrder` → `String(no).localeCompare`；新 = 跨日 → 堂食/外卖层 → `cmpSortOrder` → `cmpNatural(tableNo)` → wait↓ → orderId。对现有 E2E 数据（`p95x/p95m/p95a`、排序号 1/3/5，无重桌、无外卖）**结果完全一致**；差异只在「同表重桌（`#2`）时不再靠带后缀的显示号、且加了 `orderId` 确定性兜底」。
> `WaitDuration` 现状 = 跨日 → wait↓ → `cmpSortOrder` → `no`；新 = 跨日 → 层 → wait↓ → `cmpSortOrder` → `cmpNatural(tableNo)` → orderId —— 同表数据下一致。

**实现骨架（直接照写）**：

```js
function tierOf(c){ return c.orderType==='take' ? 2 : 1; }

function cmpTableCard(a,b,mode){
  var t = ((b.crossDay?1:0)-(a.crossDay?1:0)) || (tierOf(a)-tierOf(b));
  if(t) return t;
  var r;
  if(a.orderType==='take'){                      /* 外卖层内 */
    if(mode==='WaitDuration'){ r=cmpWaitDesc(secOf(a.wait),secOf(b.wait)); if(r) return r; r=cmpNatural(a.no,b.no); if(r) return r; }
    else { r=cmpNatural(a.no,b.no); if(r) return r; r=cmpWaitDesc(secOf(a.wait),secOf(b.wait)); if(r) return r; }
    return cmpOrd(a.orderId,b.orderId);
  }
  /* 堂食层内 */
  if(mode==='TableCode'){ r=cmpNatural(a.tableNo,b.tableNo); if(r) return r; r=cmpSortOrder(a.sortOrder,b.sortOrder); if(r) return r; r=cmpWaitDesc(secOf(a.wait),secOf(b.wait)); return r||cmpOrd(a.orderId,b.orderId); }
  if(mode==='TableName'){ r=cmpTxt(a.tableName,b.tableName); if(r) return r; r=cmpNatural(a.tableNo,b.tableNo); if(r) return r; r=cmpSortOrder(a.sortOrder,b.sortOrder); if(r) return r; r=cmpWaitDesc(secOf(a.wait),secOf(b.wait)); return r||cmpOrd(a.orderId,b.orderId); }
  if(mode==='Area'){ r=cmpTxt(a.areaName,b.areaName); if(r) return r; r=cmpNatural(a.tableNo,b.tableNo); if(r) return r; r=cmpSortOrder(a.sortOrder,b.sortOrder); if(r) return r; r=cmpWaitDesc(secOf(a.wait),secOf(b.wait)); return r||cmpOrd(a.orderId,b.orderId); }
  if(mode==='WaitDuration'){ r=cmpWaitDesc(secOf(a.wait),secOf(b.wait)); if(r) return r; r=cmpSortOrder(a.sortOrder,b.sortOrder); if(r) return r; r=cmpNatural(a.tableNo,b.tableNo); return r||cmpOrd(a.orderId,b.orderId); }
  /* 默认 TableOrder（任何未知 mode 也落这里） */
  r=cmpSortOrder(a.sortOrder,b.sortOrder); if(r) return r;
  r=cmpNatural(a.tableNo,b.tableNo); if(r) return r;
  r=cmpWaitDesc(secOf(a.wait),secOf(b.wait)); return r||cmpOrd(a.orderId,b.orderId);
}
```

### 3.3 菜品模式（合并）· 合并卡比较器（锚桌法，写死）

**锚桌（anchor）定义**：对一张合并卡 `C`，取卡内**堂食行**（`type!=='take'` 且 `tableNo` 非空）中、按该 mode 的「桌台行键序」最小的那**一行**作为 `anchor(C)`：
- 行级桌台键（与 §3.2 同源，去掉 `wait`/`crossDay`）：

| mode | 行级桌台键（依次） |
|---|---|
| `TableOrder` / `WaitDuration` | ① `cmpSortOrder(row.sortOrder)`↑ ② `cmpNatural(row.tableNo)`↑ ③ `cmpOrd(row.orderId)`↑ |
| `TableCode` | ① `cmpNatural(row.tableNo)`↑ ② `cmpSortOrder(row.sortOrder)`↑ ③ `cmpOrd(row.orderId)`↑ |
| `TableName` | ① `cmpTxt(row.tableName)`↑ ② `cmpNatural(row.tableNo)`↑ ③ `cmpSortOrder`↑ ④ `cmpOrd(row.orderId)`↑ |
| `Area` | ① `cmpTxt(row.areaName)`↑（空最后）② `cmpNatural(row.tableNo)`↑ ③ `cmpSortOrder`↑ ④ `cmpOrd(row.orderId)`↑ |

- 卡内**没有任何堂食行**（纯外卖 / 无桌台卡）→ 无锚桌，记 `takeOnly=true`，卡内最小显示单号 `minNo`（`cmpNatural` 最小）。
- 卡内**同时有堂食行和外卖行**（`Merge_DineInTakeaway` 开时）→ **视为堂食卡**，锚桌只从堂食行取。

**卡级比较器**（`hasDine = 卡内存在堂食行 ⇔ anchor !== null`；层 = 跨日层 → 堂食层(`hasDine`) → 外卖层(纯外卖)；跨日判定 = 卡内任一行 `IsCrossDay`）：

| mode | 含堂食行的卡（同层，依次比） | 纯外卖卡（同层，依次比） |
|---|---|---|
| `TableOrder`（默认） | ① 锚桌按 `TableOrder` 行键 ② 卡内最长等待 `cmpWaitDesc(maxWait)` ③ `cmpOrd(mergeKey)`↑ | ① `cmpNatural(minNo)`↑ ② `cmpWaitDesc(maxWait)` ③ `cmpOrd(mergeKey)`↑ |
| `TableCode` | ① 锚桌按 `TableCode` 行键 ② `maxWait`↓ ③ `mergeKey`↑ | 同左 |
| `TableName` | ① 锚桌按 `TableName` 行键 ② `maxWait`↓ ③ `mergeKey`↑ | 同左 |
| `Area` | ① 锚桌按 `Area` 行键 ② `maxWait`↓ ③ `mergeKey`↑ | 同左 |
| `WaitDuration` | ① `cmpWaitDesc(maxWait)` ② 锚桌按 `TableOrder` 行键 ③ `mergeKey`↑ | ① `cmpWaitDesc(maxWait)` ② `cmpNatural(minNo)`↑ ③ `mergeKey`↑ |
| `DishName`（唯一主键=菜名） | ① `cmpTxt(dishName)`↑ ② 锚桌按 `TableOrder` 行键 ③ `maxWait`↓ ④ `mergeKey`↑ | ① `cmpTxt(dishName)`↑ ② `cmpNatural(minNo)`↑ ③ `cmpWaitDesc(maxWait)` ④ `mergeKey`↑ |

**合并卡对象字段（本节约定名，`dishCards()` 里现算）**：

| 字段 | 含义 |
|---|---|
| `anchor` | 锚桌行（卡内堂食行中按 §3.3 行级桌台键最小者）；**无堂食行 = `null`** |
| `maxWait` | 卡内所有行的最大等待秒数（现有 `g.w` 口径） |
| `minNo` | 卡内所有行的显示单号 `tb` 中 `cmpNatural` 最小者（纯外卖卡排序用） |
| `dishName` | 卡头显示的菜名 = `DISH[d] \|\| d`（= `DetailRowDto.DishName`，主语言名；同一 MergeKey 内恒同） |
| `crossDay` | 卡内任一行 `IsCrossDay` |
| `mergeKey` | `g.key`（现有 `mergeKeyOf(l)`） |
| `lines` | 卡内行数组（现有 `g.lines`；每行带 `tableNo`/`tableName`/`areaName`/`sortOrder`/`orderId`/`type`/`w`/`tb`/`idx`） |

- `dishName` 释义见下。
- `maxWait` = 卡内所有行的最大等待秒数（现有 `g.w` 口径，L562 `if(secOf(l.w)>secOf(g.w))g.w=l.w`）。
- `mergeKey` 取 `g.key`（现有 `mergeKeyOf(l)`）。
- 现状（`t_cf8d030f`）= `TableOrder` 行：现状是 `minSort`→`maxWait`；新是「锚桌（= `minSort` 的桌台那一行，再比 `tableNo`→`orderId`）→ `maxWait` → `mergeKey`」。对现有 E2E（S2：KungPao 锚 p95x(1) vs 干锅花菜 锚 p95m(3)）结果一致；差异仅在「两张卡锚桌排序号相同」时才看 `tableNo`（更合理、仍是全序）。

**实现骨架**：

```js
/* 锚桌 = 卡内堂食行按 rowKey(mode) 最小者；无堂食行 → null */
function anchorKeyOf(g, mode){
  var anchor=null;
  g.lines.forEach(function(l){
    if(l.type==='take' || !l.tableNo) return;
    if(anchor===null || cmpRowTable(l, anchor, mode) < 0) anchor=l;
  });
  return anchor;
}
/* 行级桌台键：照 §3.3 表；DishName / WaitDuration 模式都按 TableOrder 的「锚桌」定义 */
function cmpRowTable(a,b,mode){ /* 同 §3.2 堂食卡但去掉 wait、crossDay —— 4 个分支照抄 */ }

function cmpDishCard(a,b,mode){
  var t = ((b.crossDay?1:0)-(a.crossDay?1:0)) || ((a.anchor?1:2)-(b.anchor?1:2));
  if(t) return t;                                   /* 跨日层 → 堂食层(有锚桌) → 外卖层(无锚桌) */
  var r, anchorMode = (mode==='DishName'||mode==='WaitDuration') ? 'TableOrder' : mode;
  /* ① DishName 的主键：菜名（任何层都先比它） */
  if(mode==='DishName'){ r=cmpTxt(a.dishName,b.dishName); if(r) return r; }
  /* ② WaitDuration 的主键：卡内最长等待倒序（任何层都先比它） */
  if(mode==='WaitDuration'){ r=cmpWaitDesc(a.maxWait,b.maxWait); if(r) return r; }
  /* ③ 锚桌（有堂食行的卡）/ 最小显示单号（纯外卖卡） */
  if(a.anchor){ r=cmpRowTable(a.anchor,b.anchor,anchorMode); if(r) return r; }
  else { r=cmpNatural(a.minNo,b.minNo); if(r) return r; }
  /* ④ 其余二级/三级：其余表级 mode 补 maxWait；DishName 补 maxWait；WaitDuration 已在 ② */
  if(mode!=='WaitDuration'){ r=cmpWaitDesc(a.maxWait,b.maxWait); if(r) return r; }
  /* ⑤ 全序兜底 */
  return cmpOrd(a.mergeKey,b.mergeKey);
}
```
> 逐 mode 核对（与 §3.3 表一致）：
> - `TableOrder`/`TableCode`/`TableName`/`Area`：锚桌（该 mode 行键）→ `maxWait↓` → `mergeKey`；
> - `WaitDuration`：`maxWait↓` → 锚桌（`TableOrder` 行键）/ 纯外卖 `minNo` → `mergeKey`；
> - `DishName`：`dishName` → 锚桌（`TableOrder` 行键）/ 纯外卖 `minNo` → `maxWait↓` → `mergeKey`。

### 3.4 右栏明细（`mergeLinesOf`）比较器（表级投影）

对选中卡的行列表（每条 = 一个桌台 + 一条明细）：

| `ItemView_SortMode` | 右栏行排序（依次） |
|---|---|
| `TableOrder`（默认，含 `DishName` 回落） | ① `cmpSortOrder(sortOrder)`↑（null/外卖恒最后）② `cmpWaitDesc(secOf(w))` ③ `cmpNatural(tb)`↑ ④ `cmpOrd(lineId)`↑ |
| `TableCode` | ① 外卖层后置 ② `cmpNatural(tableNo)`↑ ③ `cmpSortOrder`↑ ④ `cmpWaitDesc(secOf(w))` ⑤ `cmpOrd(lineId)`↑ |
| `TableName` | ① 外卖层后置 ② `cmpTxt(tableName)`↑ ③ `cmpNatural(tableNo)`↑ ④ `cmpSortOrder`↑ ⑤ `cmpWaitDesc` ⑥ `cmpOrd(lineId)`↑ |
| `Area` | ① 外卖层后置 ② `cmpTxt(areaName)`↑ ③ `cmpNatural(tableNo)`↑ ④ `cmpSortOrder`↑ ⑤ `cmpWaitDesc` ⑥ `cmpOrd(lineId)`↑ |
| `WaitDuration` | ① 外卖层后置 ② `cmpWaitDesc(secOf(w))` ③ `cmpSortOrder`↑ ④ `cmpNatural(tableNo)`↑ ⑤ `cmpOrd(lineId)`↑ |
| `DishName` | **回落 `TableOrder`**（同一道菜的行比菜名无意义） |

- 现状右栏默认 = `cmpSortOrder → 等待↓`（L1530–1531）→ 与 `TableOrder` 行一致（新增 `tableNo`、`lineId` 兜底）。
- `lineId` = 现有 `l.tb + '#' + l.idx`（L518），全序兜底；`tb` 是显示号（外卖 `外卖#xxxx`）、`tableNo` 是原始桌台号。

**实现骨架（照写；`mode = S.isort === 'DishName' ? 'TableOrder' : S.isort`）**：

```js
function cmpRailRow(a,b,mode){
  var r, at = (a.type==='take' || !a.tableNo) ? 1 : 0, bt = (b.type==='take' || !b.tableNo) ? 1 : 0;
  if(at!==bt) return at-bt;                       /* 外卖/无桌台行恒最后（右栏不区分跨日层，跨日仅行内徽标） */
  if(at===1){                                     /* 外卖行：单号自然序（或等待倒序） */
    if(mode==='WaitDuration'){ r=cmpWaitDesc(secOf(a.w),secOf(b.w)); if(r) return r; r=cmpNatural(a.tb,b.tb); if(r) return r; }
    else { r=cmpNatural(a.tb,b.tb); if(r) return r; r=cmpWaitDesc(secOf(a.w),secOf(b.w)); if(r) return r; }
    return cmpOrd(a.tb+'#'+a.idx, b.tb+'#'+b.idx);
  }
  if(mode==='TableCode'){ r=cmpNatural(a.tableNo,b.tableNo); if(r) return r; r=cmpSortOrder(a.sortOrder,b.sortOrder); if(r) return r; r=cmpWaitDesc(secOf(a.w),secOf(b.w)); return r||cmpOrd(a.tb+'#'+a.idx,b.tb+'#'+b.idx); }
  if(mode==='TableName'){ r=cmpTxt(a.tableName,b.tableName); if(r) return r; r=cmpNatural(a.tableNo,b.tableNo); if(r) return r; r=cmpSortOrder(a.sortOrder,b.sortOrder); if(r) return r; r=cmpWaitDesc(secOf(a.w),secOf(b.w)); return r||cmpOrd(a.tb+'#'+a.idx,b.tb+'#'+b.idx); }
  if(mode==='Area'){ r=cmpTxt(a.areaName,b.areaName); if(r) return r; r=cmpNatural(a.tableNo,b.tableNo); if(r) return r; r=cmpSortOrder(a.sortOrder,b.sortOrder); if(r) return r; r=cmpWaitDesc(secOf(a.w),secOf(b.w)); return r||cmpOrd(a.tb+'#'+a.idx,b.tb+'#'+b.idx); }
  if(mode==='WaitDuration'){ r=cmpWaitDesc(secOf(a.w),secOf(b.w)); if(r) return r; r=cmpSortOrder(a.sortOrder,b.sortOrder); if(r) return r; r=cmpNatural(a.tableNo,b.tableNo); return r||cmpOrd(a.tb+'#'+a.idx,b.tb+'#'+b.idx); }
  /* 默认 TableOrder（含 DishName 回落） */
  r=cmpSortOrder(a.sortOrder,b.sortOrder); if(r) return r;
  r=cmpWaitDesc(secOf(a.w),secOf(b.w)); if(r) return r;
  r=cmpNatural(a.tableNo,b.tableNo); return r||cmpOrd(a.tb+'#'+a.idx,b.tb+'#'+b.idx);
}
```

### 3.5 不变量（所有模式、所有卡型恒定）

1. **跨日卡永远置顶**（`crossDay` 真 → 第 0 层），跨日卡内部按所选 mode 比。
2. **外卖 / 无桌台卡永远排最后**（第 2 层），但**跨日外卖卡留在第 0 层**（C3）。
3. **空桌（无可见行）不出卡**：桌台卡在 `filtered()` 里由 `cardRowsOf(t).length>0` 过滤（现状 L684 不动）；合并卡只由行生成，天然无空卡。
4. **排序不动数据**：不改 `S.marks`、不改勾选集合（`S.pick` / `S.tpick` 随重排按 id 保留，`dropMergePick` / `dropTablePick` 照常收口）。
5. **切换排序后回第 1 页**（`S.pg=1` / `S.dpg=1`），`S.sel` 按 key/no 保留。
6. 全序：任何两卡比较结果恒确定（不依赖输入顺序），刷新 / 增量后同数据同顺序。

---

## 4. 值域与记忆字段契约

### 4.1 字段值域（三列，均为已有 `nvarchar(32)` TEXT 列）

| 列 | 归属 | 规范化值域（写库必为规范值） | 默认 | 旧值兼容 | 是否下发 `/Config` |
|---|---|---|---|---|---|
| `TableView_SortMode` | 桌台模式卡片顺序 | `TableOrder` \| `TableCode` \| `TableName` \| `Area` \| `WaitDuration` | `TableOrder` | 旧 `TableOrder`/`WaitDuration` 语义不变；旧脏值（非这 5 个）→ 读端回落 `TableOrder` | ✅（已在） |
| `ItemView_SortMode` | 菜品模式（合并）· 合并卡顺序 + 右栏明细 | `TableOrder` \| `TableCode` \| `TableName` \| `Area` \| `WaitDuration` \| `DishName` | `TableOrder`（读端归一后；库默认值 `TableFirst` 不改） | **`TableFirst` → 读/写都归一为 `TableOrder`**（旧别名）；旧 `WaitDuration` 语义不变；旧脏值 → 回落 `TableOrder` | ✅（本期新增下发） |
| `SingleView_SortMode` | 菜品模式（拆份）· 本期不生效 | 不动：`WaitDuration` \| `TableOrder` | `WaitDuration` | 不动 | ❌（不下发、不校验写） |

### 4.2 归一化与校验规则（写端 vs 读端，两套、互不替代）

| 场景 | 规则 |
|---|---|
| **写端**（`PUT …/SortMode`） | 对传入的字符串 `Trim()` 后**不区分大小写**与规范值逐一比较 → 命中则写出规范写法（如 `" tablecode "` → `TableCode`）；**不命中 → 400 `VALIDATION_FAILED` / `Reason=SortModeInvalid`**（不回退、不静默）。`ItemView_SortMode` 额外接受 `TableFirst`（→ `TableOrder`）。`TableView_SortMode` **不接受** `DishName`、**不接受** `TableFirst`（→ `SortModeInvalid`） |
| **读端**（`SnapshotLoader.ProjectTerminal`，进 `TerminalState`） | 同一套归一表；**任何不命中（含空串、NULL）→ 回落默认 `TableOrder`**（不报错、不污染启动）。`ItemView_SortMode` 的 `TableFirst` → `TableOrder` |
| **屏端**（`app.html` `normTableSort` / `normItemSort`） | 与读端同口径（防旧服务端 / 手拼 `/Config`）；未知 → `TableOrder`。旧两值态兼容：屏端旧缓存里的 `'table'`/`'wait'` 不再存在（排序态只来自 `/Config`，不落 `localStorage`） |

> **为什么不把未知值当 `SortModeInvalid` 直接拒在启动**：读端在 `SnapshotLoader`（启动 / 重载投影）路径，脏库值不能挡启动；现有 `TableViewSortMode` 归一逻辑（L411–413）即「只认合法值，其余回落 `TableOrder`」，本次沿用同一口径。

### 4.3 端点契约：`PUT /api/Terminal/{terminalId}/SortMode`（扩值域，不新开）

```
PUT /api/Terminal/{terminalId:guid}/SortMode
Header: Content-Type: application/json
        X-Kds-DeviceKey: <可选；终端配了 DeviceKey 时必带>

Body（两个字段各自可选，至少带一个非空值）:
{
  "TableView_SortMode": "TableOrder|TableCode|TableName|Area|WaitDuration",          // 可选
  "ItemView_SortMode":  "TableOrder|TableCode|TableName|Area|WaitDuration|DishName|TableFirst"  // 可选；TableFirst = 旧别名→TableOrder
}
```

**判定顺序（严格照此，不得调换）**：

| 序 | 条件 | 结果 |
|---|---|---|
| 1 | 快照无该终端 | 401 `UNAUTHORIZED` `Reason=TerminalNotFound` |
| 2 | 终端已停用 | 403 `TERMINAL_DISABLED` |
| 3 | 终端配了 `DeviceKey` 且请求头缺失/不等（`Ordinal`） | 401 `UNAUTHORIZED` `Reason=DeviceKeyMismatch` |
| 4 | **两字段都缺失 / `null` / 空白** | 400 `VALIDATION_FAILED` `Reason=SortModeRequired` |
| 5 | `TableView_SortMode` 非空且不在 5 值内（含 `DishName` / `TableFirst`） | 400 `VALIDATION_FAILED` `Reason=SortModeInvalid` |
| 6 | `ItemView_SortMode` 非空且不在 6 值 + `TableFirst` 内 | 400 `VALIDATION_FAILED` `Reason=SortModeInvalid` |
| 7 | 校验全过 | 写库（见下）→ 200 `TerminalConfigResponse`（与 `GET …/Config` 同形） |

- **「空白 = 未提供」**：`{"TableView_SortMode":"   "}` 与 `{"TableView_SortMode":null}` 都视为未提供该列（不改）。单发时落到序 4（`SortModeRequired`），与现有测试断言一致。
- **原子性**：序 5/6 在写库前完成；任一非法 → **两列都不写、不递增、不重载、不推送**。
- **幂等**：把「库现值」与「请求值」都先归一化再比 —— 都相等 → 200 返回当前配置（**不写库、不递增 `ConfigVersion`、不重载投影、不推送**；库里若还是旧串 `TableFirst` 也**不回写**）。任一列不同 → 只写**变化的那列**（另一列不动）+ `ConfigVersion + 1` 一次（**不是每列 +1**）→ `UpdatedAt`(秒截断) + `UpdatedBy="Terminal"` → `ReloadProjectionAsync` → `PushConfigChangedAsync`（只推本终端组 `terminal:{uid:N}`）。不写 `OperationLog`。
- **响应尾字段**：`TerminalConfigResponse` 新增 `ItemView_SortMode`（§4.4）。
- **样式与 `CardRows` 一致**（`KdsEndpoints.cs` L74–92 同构：匿名可调、`X-Kds-DeviceKey`、失败走 `Failure(outcome.Error!)`）。

**实现要点（`AdminCommandService`）**
- `TerminalSortModeRequest` 增 `public string? ItemView_SortMode { get; init; }`。
- `TryNormalizeTableViewSortMode` 改为查 5 值表；新增 `TryNormalizeItemViewSortMode`（6 值 + `TableFirst` 别名）。
- `UpdateTerminalSortModeFromScreenAsync`：解析两字段为 `string? tableMode` / `string? itemMode`（`null` = 不改）；两者都 `null` → `SortModeRequired`；任一 `Try...` 失败 → `SortModeInvalid`；然后调 `ApplyTerminalSortModeAsync(terminalId, tableMode, itemMode, "Terminal", now, ct)`。
- `ApplyTerminalSortModeAsync(Guid uid, string? tableMode, string? itemMode, string updatedBy, DateTimeOffset now, CancellationToken ct)`：取实体 → 逐列与**归一侧的库值**比 → 全同 → `Unchanged`；否则赋变化列 + `ConfigVersion += 1` + `UpdatedAt`/`UpdatedBy` → `TrySaveAsync` → `ReloadProjectionAsync` → `PushConfigChangedAsync`。

### 4.4 下发面（字段级）

| DTO / 模型 | 位置 | 改动 |
|---|---|---|
| `TerminalConfigResponse` | `TerminalContracts.cs` L29–43 | 尾 + `string ItemView_SortMode = "TableOrder"`（紧接 `TableView_SortMode` 之后） |
| `TerminalSortModeRequest` | `TerminalContracts.cs` L51–56 | + `string? ItemView_SortMode { get; init; }` |
| `ConfigChangedDto` | `PollContracts.cs` L69–78 | 尾 + `string ItemView_SortMode = "TableOrder"` |
| `TerminalState` | `SnapshotModels.cs` L125–153 | 尾 + `string ItemViewSortMode = "TableOrder"` |
| `SnapshotLoader.ProjectTerminal` | L367–413 | `TableViewSortMode` 归一扩 5 值；+ `ItemViewSortMode` 归一（`TableFirst`→`TableOrder`） |
| 构造点（3 处） | `TerminalConfigService.cs` L59–63；`AdminCommandService.OkConfig` L1527–1555；`PushConfigChangedAsync` L1463–1492 | 各补第 19/20 个实参（`terminal.TableViewSortMode`, `terminal.ItemViewSortMode`） |
| `AdminTerminalDto` / `GET /api/Admin/terminals` | `AdminContracts.cs` L17–40 | **不动**（D6） |

`GET /api/Terminal/{terminalId}/Config` 响应示例（尾段）：

```json
{
  "ErrorCode": "OK", "TerminalId": "…", "ConfigVersion": 7, "IsEnabled": true,
  "EnableScreenWindowControls": false, "CardRows": 0, "EnableOperate": false,
  "SoldOutMode": "PosConfirm", "SupportsUnableToCook": true, "SupportsSoldOut": true,
  "EnableCall": true, "EnableVoice": true, "CurrentLang": "zh-CN", "CallRepeatCount": 1,
  "VoiceOutput": "Screen", "VoiceTerminalId": null, "VoiceConflictPolicy": "Queue",
  "TableView_SortMode": "TableCode",
  "ItemView_SortMode": "DishName"
}
```

`ConfigChanged` 载荷尾：`{ …, "VoiceConflictPolicy":"Queue", "TableView_SortMode":"TableCode", "ItemView_SortMode":"DishName" }`。

### 4.5 屏端读 / 写流程（`app.html`）

```js
/* 归一（与读端同表） */
var TABLE_SORTS = ['TableOrder','TableCode','TableName','Area','WaitDuration'];
var ITEM_SORTS  = TABLE_SORTS.concat(['DishName']);
function normSort(v, list){
  var s = String(v==null?'':v).trim().toLowerCase();
  if(!s) return 'TableOrder';
  if(s==='tablefirst') return 'TableOrder';           /* 旧别名只对 Item 有意义；对 Table 传进来也会落 TableOrder */
  for(var i=0;i<list.length;i++) if(list[i].toLowerCase()===s) return list[i];
  return 'TableOrder';
}
function normTableSort(v){ return normSort(v, TABLE_SORTS); }
function normItemSort(v){  return normSort(v, ITEM_SORTS);  }
```

- 状态：`S.tsort`（规范值，默认 `'TableOrder'`）、`S.isort`（规范值，默认 `'TableOrder'`）；**删除** `S.dsort`。
- `uiConfig`：`tableViewSortMode`、`itemViewSortMode`；`loadUiConfig()` 从 `body.TableView_SortMode` / `body.ItemView_SortMode`（字段缺失 = 保留当前值，兼容旧服务端）；`onConfigChanged` 同。
- 切换：`onSortPick(view, value)` → 归一 → 若与当前值相同直接 return（**不发请求**）→ 乐观设置 `S.tsort`/`S.isort` + `S.pg=1` + `renderBoard()` → `pushSortMode(view, value)`；成功以响应回值为准并刷新 `uiConfig`；**任何失败（HTTP 非 200 / `ErrorCode!=='OK'` / `TerminalId` 不匹配 / 网络异常）→ 回滚 `S.tsort`/`S.isort` 到 `uiConfig` 最后确认值 + `S.pg=1` + `renderBoard()` + toast `'保存失败：' + reason`**（与现有 `pushTableSortMode` L3630–3660 同形）。
- 请求体只带**变更的那一列**：`{ TableView_SortMode: v }` 或 `{ ItemView_SortMode: v }`。

### 4.6 数据库 / 持久化

- **零 DDL、零迁移、零新列**：三列均为 `nvarchar(32)`（SQLite `TEXT`），最长规范值 `WaitDuration`（12）；`TerminalConfigConfiguration` 的三个 `HasDefaultValue` **不动**。
- 唯一可选：`AdminCommandService` 新建终端 L98 `ItemView_SortMode = "TableFirst"` 改 `"TableOrder"`（新行直接落规范值；不改也不影响，读端归一）。建议改（一行），不改也通过全部用例。
- 存量行 `ItemView_SortMode = 'TableFirst'`：读端归一为 `TableOrder`，库内保持旧串直到第一次真实写入（且幂等比较按归一侧，**不会**因为「用户选了按桌台排序号」而回写——见 §4.3 幂等）。

---

## 5. 数据 / 契约影响

### 5.1 `DetailRowDto`：**不加字段**，但修 1 个 bug（前置必做）

**够用性核对（每一项对应一个排序选项）**：

| 选项 | 需要的字段 | `DetailRowDto` 现状 | 够用？ |
|---|---|---|---|
| `TableOrder` | 桌台排序号 | `TableSortOrder`（int?，`t_cf8d030f` 已加；堂食 = `DiningTable.SortOrder`，外卖 = `null`） | ✅ |
| `TableCode` | 桌台号 | `TableNo`（string?；外卖/无桌台 = `null`；缺主数据回落 `detail.TableNo` / 关联快照） | ✅ |
| `TableName` | 桌台名 | `TableName`（string?） | ⚠ 值有 bug（下） |
| `Area` | 区域名 | `AreaName`（string?，`relation?.AreaNameSnapshot ?? table?.AreaName`，纯串） | ✅ |
| `WaitDuration` | 等待秒数 | `WaitSeconds`（int）+ 屏端 `secOf` | ✅ |
| `DishName` | 菜品名 | `DishName`（string；主语言名） | ✅ |
| 层级 | 跨日 / 外卖 | `IsCrossDay`、`TableNo==null`/`TableId==Guid.Empty` | ✅ |

**Bug（必须本卡前置修，否则「按桌台名」排错）**

- 证据链：`PosEventService`（`DiningTable.Sync` 处理，L3733–3735）把 `TableName` 以 `LocalizedTextRaw(...)` 原样落库 → 形如 `{"zh-CN":"测试桌 p95x"}`（E2E 夹具 `tests/web/e2e/helpers/pos.ts` L62 即此格式）。`SnapshotLoader.LoadOrderLines`（L238）`TableName: table?.TableName` → `LineState.TableName` 是 **JSON 原文**。`DisplayQueryService.ToDto`（L245–250）先取 `line.TableName`，非空就不再回落 `TableState.TableName`（已解析名）→ 投影加载路径下 `DetailRowDto.TableName` = JSON 原文。而实时推送路径 `PosEventService`（L6056）用 `tableState?.TableName`（已解析）→ **同一行两条路径 `TableName` 不一致**。
- 修法（二选一，推荐 ①）：
  - ① `SnapshotLoader.LoadOrderLines`：`TableName: table is null ? null : ResolveName(table.TableName ?? table.TableCode, store.MainLang)` —— 与 `TableState` 投影（L130）与实时推送路径同口径；`DisplayQueryService` 不用改。
  - ② `DisplayQueryService.ToDto`：`if (snapshot.TryGetTable(snapshotLine.TableId, out var t)) tableName = t.TableName;`（整段覆盖）—— 但 `LineState.TableName` 仍留着脏值给别的消费者埋雷，不推荐。
- 回归断言（加进 `DisplayTableSortOrderTests` 或新文件）：`DiningTable.Sync` 带 `{"zh-CN":"测试桌 p95x"}` → `ActiveItems.Details[*].TableName == "测试桌 p95x"`（不含 `{` / `"`）；`TableName` 为 `null` 的桌台 → 回落 `TableCode`；无桌台主数据的明细 → `TableName == null`（屏端再回落 `TableNo`）。
- 注意口径：`TableName` 是**门店主语言名**（`store.MainLang`），不是屏端当前语言名（与 `DishName` 一致）；屏端切语言不改排序（§3.1 说明）。

### 5.2 `CardSummaryDto`：不动

屏端卡片是客户端按 `Details` 聚合出来的（`rebuild()` L4090），`CardSummaryDto` 屏端**未被使用**（`app.html` 无 `CardSummaries` 引用）。排序只用 `Details`。若将来服务端排序再议（D2 已否决）。

### 5.3 错误码 / `Reason`（全部复用，**不新增**）

| 场景 | 错误码 | `Reason` | 出处 |
|---|---|---|---|
| 两字段都没给 / 全空 | 400 `VALIDATION_FAILED` | `SortModeRequired` | 已有（`t_cf8d030f`） |
| 任一字段取值非法 | 400 `VALIDATION_FAILED` | `SortModeInvalid` | 已有（**不改字面**，既有单测按 `Equal("SortModeInvalid")` 断言） |
| 终端不存在 | 401 `UNAUTHORIZED` | `TerminalNotFound` | 已有 |
| 终端停用 | 403 `TERMINAL_DISABLED` | — | 已有 |
| deviceKey 不匹配 | 401 `UNAUTHORIZED` | `DeviceKeyMismatch` | 已有 |
| 写库唯一约束（理论不发生） | 400 `VALIDATION_FAILED` | `ConstraintViolation:TerminalUid={uid}` | 已有 |

### 5.4 后端改动清单（给 PM 拆 coder 卡）

| # | 文件 | 改动 | 量级 |
|---|---|---|---|
| B1 | `src/Kds.Core/Reference/SortModes.cs`（新） | `TableViewSortModes` / `ItemViewSortModes` 常量组 + `TryNormalizeTableView(raw, out)`、`TryNormalizeItemView(raw, out)`、`NormalizeTableView(raw)`、`NormalizeItemView(raw)`、`IsValidTableView`、`IsValidItemView`（`ItemView` 接受 `TableFirst` 别名并归一 `TableOrder`；`Normalize*` 未知回落 `TableOrder`） | 小 |
| B2 | `SnapshotLoader.cs` L236–254 | 修 `LineState.TableName`（§5.1 ①） | 1 行 |
| B3 | `SnapshotLoader.cs` L367–413 `ProjectTerminal` | `TableViewSortMode = SortModes.NormalizeTableView(terminal.TableView_SortMode)`；+ `ItemViewSortMode = SortModes.NormalizeItemView(terminal.ItemView_SortMode)` | 小 |
| B4 | `SnapshotModels.cs` L125–153 `TerminalState` | 尾 + `string ItemViewSortMode = "TableOrder"` | 1 行 |
| B5 | `TerminalContracts.cs` | `TerminalConfigResponse` 尾 + `ItemView_SortMode`；`TerminalSortModeRequest` + `ItemView_SortMode`；注释同步值域 | 小 |
| B6 | `PollContracts.cs` L69–78 | `ConfigChangedDto` 尾 + `ItemView_SortMode` | 1 行 |
| B7 | `TerminalConfigService.cs` L59–63 / `AdminCommandService.cs` L1463–1492（push）/ L1527–1555（OkConfig） | 构造补 2 个字段 | 小 |
| B8 | `AdminCommandService.cs` L577–698 | 两字段校验 + 归一 + 原子写（§4.3 实现要点）；`ApplyTerminalSortModeAsync` 改签名为两列 + 幂等按归一侧比 | 中 |
| B9 | `AdminCommandService.cs` L98 | `ItemView_SortMode = "TableOrder"`（可选） | 1 行 |
| B10 | `KdsEndpoints.cs` L93–110 | **不动**（请求类型变了，路由与鉴权不变） | 0 |

**无**：DDL / EF 迁移 / 新表 / 新列 / 新端点 / 新错误码 / `AdminTerminalDto` / `AdminQueryService` / `DisplayQueryService` / `DisplayAssembler`。

### 5.5 前端改动清单（`docs/ProtoType/app.html` + `css/app.css`；文件为 CRLF，按字节改）

| # | 位置 | 改动 |
|---|---|---|
| F1 | `rebuild()`（L4090–4155） | 分组取首行后：`tableNo: String(first.TableNo \|\| '')`、`tableName: normTxt(first.TableName) \|\| String(first.TableNo \|\| '')`、`areaName: normTxt(first.AreaName)`、`orderId: String(first.OrderId \|\| '')` 写入 `TABLES.push({…})`；`DISH_LINES.push({…})` 增 `tableNo`（原始桌台号）、`tableName`、`areaName`、`orderId`；`SINGLES` / `COMBOS` 不动 |
| F2 | 原型演示数据（L462–497） | `TAKEOUT` 条目补 `tableNo:''`、`tableName:''`、`areaName:''`、`orderId`；`TABLES` 演示条目（L420 起）补 `tableNo: tb.no`、`tableName: tb.name\|\|tb.no`、`areaName: tb.area\|\|''`、`orderId: 'demo-'+tb.no`（离线演示不至于 `undefined`） |
| F3 | 新增比较器区（建议紧跟 `cmpSortOrder` L667 之后） | §3.1 原语 + §3.2 `cmpTableCard` + §3.3 锚桌 `cmpRowTable`/`anchorKeyOf`/`cmpDishCard` + §3.4 `cmpRailRow` |
| F4 | `source()` L644–666 | 桌台卡 `sort(function(a,b){return cmpTableCard(a,b,S.tsort)})` |
| F5 | `dishCards()` L538–568 | 组内累计 `lines`（已有 `g.lines`）、`maxWait`、`minNo`、`dishName`；末尾 `sort(function(a,b){return cmpDishCard(a,b,S.isort)})`；保留 `minSort`（§3.3 计算锚桌仍要 `sortOrder`）并可保留 `g.minSort` 供别处；不再直接用 `minSort` 当唯一主键 |
| F6 | `mergeLinesOf()` L1525–1533 | `list.sort(function(a,b){return cmpRailRow(a,b,S.isort)})`；`S.dsort` 删除 |
| F7 | `filtered()` L675–695 | 搜索串剔除新增排序字段：`JSON.stringify(x,function(k,v){return (k==='tname'||k==='area'||k==='tableNo'||k==='tableName'||k==='areaName'||k==='orderId')?undefined:v})` —— 保留 `no`/菜名/既有字段命中面（注意：只剔除新增字段；`sortOrder` 等旧字段保持原样不动） |
| F8 | 状态 `S` L585–587 | `tsort:'TableOrder'`；+ `isort:'TableOrder'`；删 `dsort`（`S.dsort` 引用全清） |
| F9 | 顶栏控件（L2451–2459） | 改成 `<select>`（§6.1）；显示条件 `S.view==='table' \|\| S.view==='merge'` |
| F10 | change 监听（L2980–2982 一带，`[data-sel]`） | 增 `if(el.dataset.sel==='tsort'){ pickSort(el.value); return; }`；`pickSort` 按当前视图决定写 `S.tsort` 还是 `S.isort` |
| F11 | 旧 `tsort` 动作（L2821–2835）与 `msort` 动作（L2820） | 删除（不再有按钮）；避免残留死代码 |
| F12 | 右栏 `.mrd-sort`（L1585–1589） | 删除整个 `sort` 片段与模板引用（`mergeDetailHTML` 的 `${sort}`） |
| F13 | 归一/配置（L3419–3421 `uiConfig`、L3468–3474、L3494–3525 `loadUiConfig`、L3572–3589 `onConfigChanged`） | 按 §4.5：`uiConfig.tableViewSortMode` / `itemViewSortMode`；`normTableSort`/`normItemSort`；`applySortMode(view)`；两个字段都读 |
| F14 | `pushTableSortMode`（L3627–3660） | 改 `pushSortMode(view, value)`：请求体只带对应一列；成功以回值刷新 `uiConfig`；失败回滚 + toast（同现形） |
| F15 | `APP_I18N_EXTRA`（L61 起） | +4 条六语（§6.2）；保留 `'按桌台号'` / `'按等待时长'` |
| F16 | `css/app.css` L294–296 | `.wk-tsort` 保留；新增 `.wk-sort-sel`（参照 `.lg-lang-sel`：高 28–30px、`border:1px solid var(--border)`、`border-radius:var(--r)`、`font-size:var(--fs-sm)`、`background:var(--surface)`、`color:var(--text)`；聚焦 / 激活态 `border-color:var(--brand)`） |

### 5.6 服务端单测（新增 / 改）

| # | 用例 | 断言 |
|---|---|---|
| U1 | `GET /Config` 默认 | `TableView_SortMode=="TableOrder"` 且 `ItemView_SortMode=="TableOrder"`；库里 `ItemView_SortMode=="TableFirst"` 的种子行 → 下发仍是 `"TableOrder"` |
| U2 | `PUT {TableView_SortMode:"TableCode"}` | 200；响应 `TableCode`；库列 `TableCode`；`ConfigVersion+1`；`ConfigChanged` 只推本组且含 `TableView_SortMode:"TableCode"` 与 `ItemView_SortMode`（当前值） |
| U3 | `PUT {ItemView_SortMode:"DishName"}` | 200；库列 `DishName`；`TableView_SortMode` 不变 |
| U4 | `PUT {ItemView_SortMode:"TableFirst"}` | 200；归一落库 `TableOrder`；响应 `ItemView_SortMode=="TableOrder"` |
| U5 | `PUT` 两字段同发 | 一次 `ConfigVersion+1`（**不是 +2**）；两列都写；一次 `ConfigChanged` |
| U6 | 非法值 | `{TableView_SortMode:"DishName"}` → 400 `SortModeInvalid`；`{TableView_SortMode:"TableFirst"}` → 400 `SortModeInvalid`；`{ItemView_SortMode:"Bogus"}` → 400 `SortModeInvalid`；`{TableView_SortMode:"TableCode", ItemView_SortMode:"Bogus"}` → 400 且**两列都没写**、`ConfigVersion` 不变 |
| U7 | 空白 / null | `{}` / `{"TableView_SortMode":null}` / `{"TableView_SortMode":"   "}` → 400 `SortModeRequired`（既有用例保持绿）；`{"TableView_SortMode":"TableCode","ItemView_SortMode":"  "}` → 200 只改 TableView |
| U8 | 幂等 | 同值再 PUT（含库内旧串 `TableFirst` + 请求 `TableOrder`）→ 200、`ConfigVersion` 不变、快照 `Revision` 不变、无推送 |
| U9 | 大小写 / 空白归一 | `"  tablecode "` → `TableCode`；`"dishname"` → `DishName` |
| U10 | 整块 `PUT /api/Admin/terminals/{uid}` | 保留 `TableView_SortMode` 与 `ItemView_SortMode`（既有 `Full_terminal_put_keeps_screen_written_sort_mode` 扩一条 ItemView 断言） |
| U11 | `DetailRowDto.TableName` 已解析 | POS `DiningTable.Sync` 带 `{"zh-CN":"测试桌 p95x"}` → 重载投影 → `ActiveItems.Details[*].TableName=="测试桌 p95x"`（不含 `{`）；`TableName=null` → 回落 `TableCode`；无桌台行 → `null` |
| U12 | `TerminalState` 读端归一 | 直接把库列改成脏值（`'xyz'` / `''`）→ 重载投影 → `TableViewSortMode` / `ItemViewSortMode` 均 `TableOrder`（DB 不报错不挡启动） |

---

## 6. UI 契约

### 6.1 顶栏排序控件（两颗按钮 → 单一下拉）

- **位置**：`renderBoardContent` 的 `tools` 区（`app.html` L2451–2462），位置不变（搜索 chip 左边、`管理端` 按钮左边）。
- **形态**：原生 `<select>`（与登录页语言下拉 `lg-lang-sel` 同款原生控件；可键盘、可触屏、E2E 直接 `selectOption`）。**不显示可见文字标签**（顶栏寸土寸金，选项文案自解释），`aria-label="排序"`。

```html
<div class="wk-tsort">
  <select class="wk-sort-sel" data-sel="tsort" aria-label="排序">
    <!-- 每项：value = 规范值，文本 = appTr(中文原文) -->
    <option value="TableOrder">按桌台排序号</option>   <!-- TableView 默认；且两视图都有 -->
    <option value="TableCode">按桌台号</option>
    <option value="TableName">按桌台名</option>
    <option value="Area">按区域</option>
    <option value="WaitDuration">按等待时长</option>
    <!-- 仅 S.view==='merge' 追加： -->
    <option value="DishName">按菜品名</option>
  </select>
</div>
```

- **显示条件**：`S.view==='table'` → 选项为表级 5 值、`selected = S.tsort`；`S.view==='merge'` → 选项为 6 值、`selected = S.isort`；`S.view==='single' | 'combo'` → **不渲染** `.wk-tsort`。
- 选项文本必须走 `appTr('按桌台排序号')` 等（即便 DOM 翻译层也会翻，显式 `appTr` 保证 `<option>` 在重绘 / 切语言时都正确）；**不要**加 `data-i18n-skip`（那是语言选择器专用）。
- 选项顺序固定为：`TableOrder`（默认首位）→ `TableCode` → `TableName` → `Area` → `WaitDuration` →（merge）`DishName`。
- **为什么不用一排按钮**：6 个按钮在 1366 宽 + 搜索 chip + 管理端按钮的顶栏放不下（会被 `.wk-tools` 挤掉/换行）；下拉扩展新排序只加一行 `<option>`，顶栏零增长。
- **为什么保留 `.wk-tsort` 容器类名**：E2E 与样式锚点最小改动（`page.locator('.wk-tsort select')`）。

### 6.2 六语文案（`APP_I18N_EXTRA` 新增 4 条；已有 2 条保留）

| 中文原文（key） | yue（繁體） | en | de | ru | ar | 状态 |
|---|---|---|---|---|---|---|
| `按桌台排序号` | `按桌位排序號` | `By table order` | `Nach Tischreihenfolge` | `По порядку столов` | `حسب ترتيب الطاولة` | **新增**（`TableOrder`） |
| `按桌台号` | `按檯號` | `By table` | `Nach Tisch` | `По столу` | `حسب الطاولة` | 已有（L90），**语义改归 `TableCode`** |
| `按桌台名` | `按桌位名稱` | `By table name` | `Nach Tischname` | `По названию стола` | `حسب اسم الطاولة` | **新增**（`TableName`） |
| `按区域` | `按區域` | `By area` | `Nach Bereich` | `По зоне` | `حسب المنطقة` | **新增**（`Area`） |
| `按等待时长` | `按等候時間` | `By wait` | `Nach Wartezeit` | `По ожиданию` | `حسب الانتظار` | 已有（L91），语义不变（`WaitDuration`） |
| `按菜品名` | `按菜品名` | `By dish name` | `Nach Gericht` | `По названию блюда` | `حسب اسم الطبق` | **新增**（`DishName`，仅 merge） |
| `排序` | （`js/i18n.js` 已有 `"排序"` 词条） | Sort | Sortierung | Порядок | الترتيب | 已有，`aria-label` 直接用 |

> `docs/Design/lang/{zh-CN,zh-TW,en-US}.json`（管理端三语语言包，有门禁计数）**不动**：这批 key 只出现在屏端 `app.html` 的 `APP_I18N_EXTRA`（屏端六语内联词典），与三语语言包不是一套。如 PM 要求进 `KDS-09` 语言包 key 清单另议（§8-8）。

### 6.3 交互

- 选新值 → 立即重排（乐观）→ 回第 1 页 → `PUT`；失败 → 回滚 + toast `保存失败：<reason>`。
- 选中值不变（点同一项）→ 不发请求（`<select>` 不会触发 change，天然满足）。
- 配置推送（`ConfigChanged`，如另一处改了本屏排序）→ 同步 `S.tsort`/`S.isort` + 重绘（如与当前值不同）。
- 刷新 / 重开：`/Config` 的 `TableView_SortMode` / `ItemView_SortMode` 落到 `S.tsort`/`S.isort` → 顺序与下拉选中项都恢复。
- 语言切换：下拉选项文本随 `appTr` 翻；排序结果不变（`DishName` 用服务端主语言名，§3.1）。
- 视图切换（桌台 ↔ 菜品）：两个字段各自记忆、互不覆盖；切到菜品用 `S.isort`。

### 6.4 右栏

- 删除 `.mrd-sort`（`排序` 标签 + 两颗 `mrd-sortb`）。
- 右栏标题里的桌号/菜品信息不变；明细行顺序 = §3.4 比较器（随 `ItemView_SortMode` 即时重排，`paintMerge()` 会重画右栏）。
- 空态 / 勾选 / 批量按钮全部不变。

### 6.5 E2E 断言改动清单（`tests/web/e2e/board-sort.spec.ts`）

| 现状（`t_cf8d030f`） | 改成 |
|---|---|
| `afterEach` 只 `putSortMode(request,'TableOrder')` | 改 `putSortMode(request, { TableView_SortMode:'TableOrder', ItemView_SortMode:'TableOrder' })`（一次 PUT 两字段；防污染后续 spec） |
| `putSortMode(request, mode)` 发 `{TableView_SortMode: mode}` | 发 `{TableView_SortMode?, ItemView_SortMode?}`（可选字段） |
| `const waitBtn = page.locator('.wk-tsort [data-act="tsort"][data-v="wait"]')` / `tableBtn` / `aria-pressed` 断言 | `const sel = page.locator('.wk-tsort select')`；`await expect(sel).toHaveValue('TableOrder')`；`await sel.selectOption('WaitDuration')`；`await expect(sel).toHaveValue('WaitDuration')`；回切 `selectOption('TableOrder')` |
| S1 默认顺序 `[z,x,m,a]` 断言（TableOrder） | **保留不动**（默认行为等价） |
| S1 切「按等待时长」→ `[z,a,x,m]`、写回 `WaitDuration`、reload 保持 | **保留**（改为 `selectOption('WaitDuration')` 触发 + `toHaveValue` 断言） |
| S1 新增：`selectOption('TableCode')` | 断言顺序 `[T.z, T.a, T.m, T.x]`（跨日 z 置顶 → `p95a < p95m < p95x` 自然序，与排序号顺序相反）且 `GET /Config.TableView_SortMode == 'TableCode'` |
| S1 没有涉及 `TableName` / `Area` | 新增：`syncTable` 改传不同 `tableName` / `areaName`（见下条），`selectOption('TableName')` / `selectOption('Area')` 各断言一次顺序 |
| `helpers/pos.ts` `syncTable(request, tableCode, areaName='一楼大厅', sortOrder=90)`（TableName 固定 `测试桌 ${code}`） | 增可选第 5 参 `tableName = '测试桌 ' + tableCode`（向后兼容既有调用）；或 E2E 走管理端 `PUT /api/Admin/DiningTables/{uid}` 改区域 / 名称 |
| S2 合并卡顺序断言（`mergeCardOrder`） | 保留默认 `TableOrder` 断言（`[宫保鸡丁, 干锅花菜]`）；新增 `selectOption('DishName')` → `[干锅花菜, 宫保鸡丁]`（拼音 `gan < gong`）+ `GET /Config.ItemView_SortMode == 'DishName'`；`selectOption('WaitDuration')` → 按最长等待降序 |
| S2 右栏 `page.locator('.wk-detail [data-act="msort"][data-v="wait"]').click()` / `data-v="table"` | **删除**（控件已移除）；改成：在菜品视图用 `sel.selectOption('WaitDuration')` 后右栏行顺序 `[T.a, T.x]`；`selectOption('TableOrder')` 后 `[T.x, T.a]`（原「右栏切换」用例的语义保留，只是入口在顶栏） |
| 无 | 新增：写失败回滚（`page.route('**/SortMode', r => r.fulfill({status:400, contentType:'application/json', body:'{"ErrorCode":"VALIDATION_FAILED","Reason":"SortModeInvalid"}'}))` → 选 `TableCode` 后：`toHaveValue('TableOrder')` 回滚 + toast 含 `保存失败` + 卡顺序仍为 `TableOrder` 顺序） |
| 无 | 新增：切排序后搜索 / 筛选仍生效（`setSearch` 命中集合不变、顺序按新排序）；排序切换回第 1 页（多页数据可选） |

> 其它 spec 不含 `.wk-tsort` / `msort` 引用（已 grep 确认：只有 `board-sort.spec.ts`）。

---

## 7. 边界用例清单（给 coder 写测试用；★ = 最容易实现跑偏）

| # | 场景 | 输入 / 构造 | 期望 |
|---|---|---|---|
| E01 | 同排序号不同桌号 | `p95a` 与 `p95m` 都 `SortOrder=3`，`TableOrder` 模式 | ② `cmpNatural(tableNo)` 兜底 → `p95a` 在前；切 `TableCode` 结果相同（同表同源） |
| E02 | `ka10` vs `ka2`、`A2` vs `A10` | 桌台号 `ka2`/`ka10`、`A2`/`A10`，`TableCode` 模式 | `ka2 < ka10`、`A2 < A10`（自然序，**不是**字典序 `'ka10' < 'ka2'`）；★ 用 `localeCompare` 会出反例，必须 `cmpNatural` |
| E03 | 桌台名相同 | 两桌 `TableName` 都是「包间」，桌号 `p95m` / `p95a`，`TableName` 模式 | 同名 → ② `cmpNatural(tableNo)` → `p95a` 在前 |
| E04 | 区域为空 | `p95a` 区域 `'一楼大厅'`、`p95m` 区域 `''`（或 `null`），`Area` 模式 | 有区域在前、空区域在后（`cmpTxt` 空最后）；★ 空串不能排最前 |
| E05 | 无桌台外卖单 | 外卖单（`TableId=Guid.Empty`，`TableNo=null`）+ 若干堂食，**每个 mode** 都试 | 外卖卡恒在最后一张；`TableCode`/`TableName`/`Area`/`TableOrder` 均不能把它顶到中间；`WaitDuration` 下外卖内部按等待倒序 |
| E06 | ★ 跨日 + 等待 / 跨日 + 外卖 | 跨日卡等待 1 分钟、非跨日卡等待 40 分钟（`WaitDuration` 模式）；跨日外卖卡 | 跨日卡仍第 1（层优先于层内键）；跨日外卖卡在**跨日层**不在最后（C3） |
| E07 | ★ 合菜卡跨多桌取「最靠前的桌台」 | 宫保鸡丁在 `p95a(5)` + `p95x(1)`；干锅花菜在 `p95m(3)`（E2E S2 数据） | `TableOrder` → 宫保鸡丁(锚 `p95x` 1) 在前；`TableCode` → 宫保鸡丁(锚 `p95a`) 在前；`TableName`→按锚桌名；`Area`→按锚桌区域；`WaitDuration`→按 `maxWait` 倒序；`DishName`→按菜名拼音 |
| E08 | 合菜卡同时含堂食 + 外卖行（`Merge_DineInTakeaway` 开） | 一行堂食 `p95x` + 一行外卖合为一张卡 | 视为**堂食卡**（不进外卖层），锚桌只取堂食行 |
| E09 | 纯外卖合菜卡 | 卡内全部行 `type='take'` | 外卖层（最后）；`TableCode` 等同层内按 `minNo` 自然序；`WaitDuration` 按 `maxWait` 倒序；`DishName` 按菜名 |
| E10 | ★ 排序切换后筛选 / 搜索仍生效 | 搜索词 `p95`（或筛「催菜」）→ 切 `TableCode` / `WaitDuration` | 命中集合不变、顺序按新排序；**且搜索词「一楼大厅」/「测试桌」不因此新增命中**（§5.5 F7 剔除新增排序字段） |
| E11 | 刷新 / 重开后记忆 | 切 `TableCode` → `page.reload()` | 下拉 `toHaveValue('TableCode')`、卡顺序为 `TableCode` 顺序；`/Config` 同值 |
| E12 | ★ 写失败回滚 | `PUT` 返回 400 `SortModeInvalid`（或 500 / 断网） | 下拉回退到原值、卡顺序回退、toast `保存失败：…`；`/Config` 不变 |
| E13 | 未知 / 脏值读端回落 | 库 `TableView_SortMode='xyz'`、`ItemView_SortMode=''` → 重载投影 | `/Config` 下发均 `TableOrder`；屏下拉显示「按桌台排序号」；启动不报错 |
| E14 | 旧值兼容 | 库 `ItemView_SortMode='TableFirst'` | `/Config` 下发 `TableOrder`；`PUT {ItemView_SortMode:'TableFirst'}` → 200 落 `TableOrder`；`PUT {TableView_SortMode:'TableFirst'}` → 400 `SortModeInvalid` |
| E15 | 同值幂等 | 再选当前值（屏端不发请求）；直接重发同值 PUT | 屏端无请求；服务端 200、`ConfigVersion` 不变、无推送、快照 `Revision` 不变；库内旧串 `TableFirst` 不因 `PUT TableOrder` 被改写 |
| E16 | 两字段并发 / 一次同改 | `PUT {TableView_SortMode:'Area', ItemView_SortMode:'DishName'}`；另屏同时改自己 | 一次 `ConfigVersion+1`（不是 +2）、一次推送；只推本终端组；另一屏不受影响 |
| E17 | 大小写 / 空白归一 | `"  tablecode "`、`"DishName  "` | 归一为 `TableCode` / `DishName` |
| E18 | 中文 / 混合文本序 | 菜名「干锅花菜」vs「宫保鸡丁」；区域「2号包间」vs「10号包间」vs「一楼大厅」 | 干锅花菜 < 宫保鸡丁（拼音 `gan` < `gong`）；`2号包间` < `10号包间`（`numeric:true`）；`一楼大厅` 按拼音 `yi` 排位 |
| E19 | 桌台名缺失 | `DetailRowDto.TableName=null`（无桌台主数据） | 屏端回落 `tableNo` 参与 `TableName` 排序；`TableName` 键永不空（不误排最后） |
| E20 | ★ 重桌（同 `TableNo` 两单） | 同一桌两张卡（显示号 `p95x` / `p95x#2`） | 排序用**原始 `tableNo`**（相同）→ 再 `sortOrder` 同 → `wait↓` → `orderId` 升序；不因 `#2` 后缀改变主键 |
| E21 | 空桌不出卡（回归） | 某桌本工序全划完 | 该桌卡消失（不上屏、不占位置） |
| E22 | ★ 右栏明细投影 | 菜品视图选卡 → `ItemView_SortMode` 依次切 6 值 | `TableOrder` 按排序号；`TableCode` 按桌台号自然序；`TableName`/`Area` 按对应文本序；`WaitDuration` 按等待倒序；`DishName` **回落 `TableOrder`**；右栏不再有 `.mrd-sort` |
| E23 | 分页与排序 | 多页数据下切排序 | 排序在分页前生效；切换后回到第 1 页（`S.pg=1`），第 1 页内容 = 新排序的前 N 张 |
| E24 | 屏语言切换 | 切 en / de 后再比较 `DishName` 顺序 | 顺序不变（菜品名取服务端主语言名）；下拉文案变英文 / 德文且无中文残留 |

---

## 8. 需 PM 同步的 PRD / 文档条目（**本卡不改 PRD**）

| # | 文件 | 位置 | 需同步内容 |
|---|---|---|---|
| 1 | `docs/Prd/KDS-04-屏幕视图与UI规格.md` | **§3.1.1**（L168–182） | 排序策略表改写：顶栏「排序方式」下拉 5 选项（`TableOrder` 按桌台排序号（默认）/ `TableCode` 按桌台号（自然序）/ `TableName` 按桌台名 / `Area` 按区域 / `WaitDuration` 按等待时长），每项含比法与兜底（§3.2 表）；层级「跨日 > 堂食 > 外卖」；记忆字段 `TableView_SortMode`；原「切换按钮【按等待时长排序】」段改写为下拉；删「为什么用排序号而不是桌号字符串」里「按桌台号 = 排序号」的隐含表述（`TableCode` 现在是自然序） |
| 2 | 同上 | **§3.2.3**（L328–343） | 右栏明细排序：改「跟随 `ItemView_SortMode`（表级投影，`DishName` 回落 `TableOrder`）」；删除「两种排序可来回切换…右栏两颗按钮」表述；保留「屏幕记忆上次选择（`TerminalConfig.ItemView_SortMode`）」（本次才真正落地） |
| 3 | 同上 | **§3.2.4** 或新增 §3.2.3-补 | 新增「合并卡顺序」规则：锚桌法（§3.3）+ 跨日/外卖层级 + 6 值表 |
| 4 | `docs/Prd/KDS-07-数据库与数据字典.md` | **§9.2**（L617–620） | `TableView_SortMode` 值域 5 值；`ItemView_SortMode` 值域 6 值 + 默认改记 `TableOrder`（说明 `TableFirst` 为旧别名，读端归一）；`SingleView_SortMode` 注「本期不生效」；`DetailRow.TableName` 说明补「已解析展示名（主语言）」 |
| 5 | `docs/Prd/KDS-08-接口契约.md` | **§10.5 端点表**（L284） | `PUT /api/Terminal/{terminalId}/SortMode` 行改写：body 两字段各自可选 + 至少一个；`TableView_SortMode` 值域 5 值；`ItemView_SortMode` 6 值 + `TableFirst` 别名；`SortModeRequired`（两字段皆空）/ `SortModeInvalid`（任一非法）；两字段同改一次 `ConfigVersion+1`；幂等按归一侧 |
| 6 | 同上 | **§10.5 Config 示例**（L382）+ **§10.5.8 ③ / ③-bis**（L606–608）+ **ConfigChanged 载荷** | `GET …/Config` 示例尾 +`"ItemView_SortMode"`；`ConfigChanged` 载荷尾 +`ItemView_SortMode`；③-bis 改写为「排序方式可配置（t_5b36684a）」并补两字段值域、`TableFirst` 别名、`ItemView_SortMode` 驱动合并卡 + 右栏；`DetailRow.TableName` 口径补注 |
| 7 | `docs/Prd/KDS-UI清单与原型说明.md` | **§3.2 A-02**（L652–688 表内「顶栏」行）+ **§3.3 A-03**（L734「排序」行、L765「排序」行、右栏规格表） | A-02 顶栏加「排序下拉（桌台视图 5 项）」；A-03 右栏「排序｜默认桌台排序号；可切『按等待时长』」改为「排序：由顶栏排序下拉统一驱动（合并卡 + 右栏同口径）」；A-04（拆份）排序行注「本期不做可配」 |
| 8 | `docs/Prd/KDS-09-多语言…`（如适用） | 语言包 key 清单 / `docs/Design/2026-10-24-语言包key清单.md` | 屏端 `APP_I18N_EXTRA` 新增 4 key（`按桌台排序号` / `按桌台名` / `按区域` / `按菜品名`）六语；**三语 `docs/Design/lang/*.json` 计数不变**（1307）——若 PM 决定同步进 key 清单，需注明「屏端内联六语，不进三语 json 门禁」 |
| 9 | `docs/Prd/KDS-00-版本记录.md` | 版本表 | 新增版本行（v7.19 或 v7.20，按 PM 排版）：排序方式可配置（值域、端点扩写、`ItemView_SortMode` 下发、`TableName` 修复） |
| 10 | `docs/Prd/KDS-03-…` §2.14（L453/L476） | 跨日置顶 | 若采纳「跨日层内按所选排序」口径（Q7），补一句「跨日置顶为层级，层内按当前排序方式」 |
| 11 | `docs/Design/voice-playback-conflict-policy.md` 等 | — | 无需改；§8-1..10 之外**无其它文档联动**（不复用 `SingleView_SortMode`、不动语音 / 打印文档） |

---

## 9. 未决问题（需 PM / 用户拍板；括号内为本方案推荐）

| # | 问题 | 推荐 | 影响面 |
|---|---|---|---|
| Q1 | 右栏明细是否随 `ItemView_SortMode` 统一（删除右栏独立两颗按钮）？ | **是**（D5）——一套排序一套记忆；PRD 04 §3.2.3 的「记忆 `ItemView_SortMode`」也才落地 | 若 PM 要保留右栏独立切换：要么新增第 4 个字段（不建议，违背「尽量复用」），要么右栏只内存不记忆（PRD 04 §3.2.3 那句得删） |
| Q2 | 要不要「升序 / 降序」开关？ | **不加**（D4） | 加则值域翻倍、UI 多一控件、PUT 多一字段；列宽 32 足够后加 `Desc` 后缀 |
| Q3 | 管理端终端卡是否也要能设（比如运维给某屏统一切「按桌台排序号」）？ | **V1 不设**（D6） | 要做需加 `PUT /api/Admin/terminals/{uid}/SortMode` + `AdminTerminalDto` + `admin.html` 终端卡控件 + 权限点 |
| Q4 | 文本序用 ICU 中文拼音 + 数字自然（`Intl.Collator('zh-Hans-CN',{numeric:true})`）是否符合门店预期？ | **采用** | 若用户只想要「纯编码字典序」则改 `cmpOrd`（一行），但中文名按 Unicode 码点排会很怪 |
| Q5 | 拆份（Single）与综合屏何时纳入（复用同 5 值写 `SingleView_SortMode`）？ | **下期** | 本期屏端单菜/综合屏不显示排序控件；`SingleView_SortMode` 字段与值域不动 |
| Q6 | 是否要新增路由自检 Warn（如 `SORT_MODE_INVALID`，读端遇到脏值时报）？ | **不加**（读端已静默回落，与 `TableViewSortMode` 现状一致） | 加则要进自检项清单 / 14→15 计数 / UI 清单 |
| Q7 | 跨日卡的层内排序：KDS-03 §2.14 写「置顶后其次按等待时长」，KDS-04 §3.1.1 / 本方案是「跨日层内按所选排序」 | **按所选排序**（与现状实现一致；KDS-03 那句同步成「跨日为层，层内按当前排序」） | 纯文档口径 |
| Q8 | 屏占位：下拉是否要可见文字标签（如「排序」）？ | **不加可见标签**（`aria-label="排序"`，选项自解释） | 若加，顶栏 1366 宽下需实测不挤掉搜索 chip（§6.1） |

---

## 附：本方案对「最容易写错」的 6 个点（给 coder / tester 的提醒）

1. **★ `TableName` 是 JSON 原文**（§5.1）——不先修 `SnapshotLoader.LoadOrderLines` 的 `TableName`，`TableName` / `Area` 排序在**投影加载路径**必错，且实时推送路径又是对的 → 表现为「刚下单那几秒是对的，重载投影后变了」。先写 U11 单测再改。
2. **★ `filtered()` 的 `JSON.stringify(x)` 搜索串**（C5 / F7）——把 `tableName`/`areaName` 直接挂到卡片对象上，搜索「一楼大厅」「测试桌」会突然命中整屏卡；必须剔除新增排序字段（且只剔除新增的那几个）。
3. **★ `no` vs `tableNo`**（C10 / E20）——`no` 是显示号：外卖 `外卖#xxxx`、重桌带 `#2`；排序主键必须用原始 `TableNo`，否则重桌顺序随 `#2` 漂移。
4. **★ 层级优先于层内键**（C3 / E06）——跨日 > 堂食 > 外卖是**先于** mode 的层判定；把「外卖最后」写成「mode 主键排完再补一条」会让跨日外卖 / 跨日+等待出错。
5. **★ 右栏明细 = 表级投影**（§3.4 / E22）——`DishName` 模式下 `mergeLinesOf` 必须回落 `TableOrder`，不能拿菜名去比行（恒等 → 顺序退化成输入顺序）。
6. **★ 幂等按归一侧比**（§4.3 / E15）——库内旧串 `TableFirst` + 请求 `TableOrder` 应视为「不变」（不写库、不 +1、不推送）；否则老库每块屏第一次点「按桌台排序号」都会平白多一跳 `ConfigVersion` 与一次推送。
