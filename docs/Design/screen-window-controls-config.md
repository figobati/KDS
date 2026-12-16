# 作业屏窗口控制可配置化（屏级独立开关 + 调试模式快捷键）

> **卡**：t_6a60701f（architect 架构方案卡）· **基线**：`9c006f5`（分支 `wt/t_6a60701f`）
> **产出**：本文件。**本卡只出方案**，不改 `src/`、`docs/Prd/`、`schema/`、DDL、`docs/ProtoType/`；实施由 PM 拆卡后按本文执行。
> **口径修订（用户拍板，本版）**：配置粒度 = **屏级独立**（每个终端 / 每块作业屏单独配），**不是**门店级统一。场景：后厨固定屏不可关、前台/传菜屏可关。配置挂在 `TerminalConfig`（终端表）加列；管理端在 **B-08 终端管理**页对每个终端加开关；作业屏按自己绑定的 `terminalId` 读自己的配置。
> **真值顺序**（冲突时按此裁决）：用户拍板需求（题面「背景」+ 上述粒度修订）→ 本方案 §2 决策 → PRD v7.x 既有口径（08 §10.5 / §10.8、07 §9.2、UI 清单 §4.6 B-08）→ 现有代码。
> **现状基线**：`t_55d62664`（commit `df6167d`）已落地顶栏最小化/关闭按钮与 `postMessage('minimize' | 'close')` → `Kds.App` 互操作；本方案把「**无条件显示**」改为「**按屏配置 + 按宿主/模式显隐**」，并补 `--windowed` 调试快捷键。

---

## 0. 方案摘要

1. **配置存 `TerminalConfig` 新列 `EnableScreenWindowControls`（bit，默认 0/关）**：每块屏（= 一个终端 `TerminalConfig` 行，`Uid` 即 `TerminalId`）独立配置。不选 `StoreConfig`（门店级统一满足不了「后厨屏固定不可关 / 前台屏可关」）；不选 `ScreenProfile`（客户端本地设备/连接身份文件，管理端不可达，D15）。
2. **写入口 = `PUT /api/Admin/terminals/{uid}/WindowControls`（新窄端点，只改这一列）**：复用既有终端写路径的 `ConfigVersion + 1` → `ReloadProjectionAsync` → 推 `ConfigChanged`；**不改**现有 `POST/PUT /api/Admin/terminals` 的整块请求契约（编辑终端其它字段不会把开关重置）。管理端在 **B-08 终端管理** 每张终端卡片页脚加一个开关，拨动即保存。
3. **下发走 PRD 既有「配置通道」而非 Revision**：作业屏启动 / 重连 / 全量刷新时拉 `GET /api/Terminal/{terminalId}/Config`（读取**自己这个终端**的新字段）；配置变更时 Master 经现有 `/hub/KdsHub` **只向该终端组**推 `ConfigChanged`（带该终端新 `ConfigVersion`）。**不动 `Revision` / `RevisionJournal` / `Poll` / `ActiveItems` 语义**，不新造传输层。
4. **显隐由 `app.html` 判断，壳只注入宿主身份**：`app.html` 顶层状态 `window.KDS_CHROME.windowControls`（默认 `false`）决定顶栏是否**条件渲染**两个按钮；有效值 = `壳注入的 __KDS_HOST__ 存在 && Windowed !== true && 本终端 EnableScreenWindowControls === true`。壳启动用 WebView2 `AddScriptToExecuteOnDocumentCreatedAsync` 注入 `window.__KDS_HOST__ = { App:'Kds.App', Windowed: false|true }`（初始与重建都要注入）。
5. **`--windowed` 调试模式用全局热键**（不注册常驻按钮）：`Ctrl+Alt+Shift+M` 最小化、`Ctrl+Alt+Shift+X` 关闭窗口；仅在 `Kiosk == false`（`--windowed` 或 profile `Kiosk=false`）时 `RegisterHotKey` 注册，kiosk 模式不注册；**快捷键开关与 `EnableScreenWindowControls` 无关**（调试能力恒定可用）。
6. **kiosk 行为零破坏**：默认关（迁移后所有存量屏 = 关）时，无按钮、无边框全屏、`Alt+F4` / `WM_SYSCOMMAND/SC_CLOSE` 拦截、`Ctrl+Alt+Shift+Q` 确认退出、`SessionEnding` 放行**逐字节不变**；某屏开启后只是该屏多两个按钮，复用 `t_55d62664` 既有 `WebMessageReceived` 路径。

---

## 1. 现状盘点（基线 `9c006f5`，均已核对源码）

| # | 现状 | 证据 |
|---|---|---|
| 1 | `app.html` 顶栏 `topbar()` **无条件**输出 `.wk-win-btn` 最小化/关闭按钮；点击 `postMessage('minimize'/'close')`（浏览器无宿主判空 try/catch 空转） | `docs/ProtoType/app.html:707-731, 1756-1762`、`docs/ProtoType/css/app.css:31-38` |
| 2 | `Kds.App` `ScreenWindow` 订阅 `WebMessageReceived`：`minimize` →（kiosk 先临时加 `WS_EX_APPWINDOW`）最小化；`close` → `CloseFromWeb`（停 WebView2 后 `ShutdownApp`）。`AdminWindow` 同样处理（管理端普通窗口 `Close()`） | `src/Kds.App/Views/ScreenWindow.xaml.cs:222-344`、`AdminWindow.xaml.cs:111-146`、`Core/WebMessageCommand.cs` |
| 3 | `ScreenWindow` 的 kiosk 行为：无边框全屏 `SetWindowPos` rcMonitor、`Topmost`、`ShowInTaskbar=false`；`WndProc` 吞 `WM_CLOSE` / `WM_SYSCOMMAND/SC_CLOSE`；`OnClosing` 守卫；`PreviewKeyDown` 吞 `Alt+F4`；`RegisterHotKey Ctrl+Alt+Shift+Q` → `RequestUnlockExit`（确认框）；`SessionEnding` / `WM_QUERYENDSESSION` 放行 | `ScreenWindow.xaml.cs:64-120, 650-770` |
| 4 | `--windowed` 由 `App.xaml.cs` 折算：`windowed = options.Windowed || !profile.Kiosk`，`ScreenLaunchOptions.Kiosk = !windowed`；`ApplyWindowStyle()` 在 `Kiosk=false` 时走普通窗口（`SingleBorderWindow`、`ShowInTaskbar=true`、`MinWidth=1024`） | `src/Kds.App/App.xaml.cs:211-226`、`ScreenWindow.xaml.cs:92-118` |
| 5 | `ScreenProfile`（`%LOCALAPPDATA%\Kds\App\screens\<name>.json`）只放**设备/连接身份**（SchemaVersion/Profile/ServerBaseUrl/Monitor*/Fullscreen/Kiosk/TerminalId/DeviceKeyProtected/Operator/PollMilliseconds）；设计 D15 明确「业务配置全在 Master」 | `src/Kds.App/Core/ScreenProfile.cs`、`docs/Design/v2-windows-service-wpf-shell.md` D13/D15 |
| 6 | `TerminalConfig` 屏级配置表（`Uid` = 语义 `TerminalId`，`StoreId + TerminalCode` 唯一）；已有 `EnableVoice` / `EnableCall` / `EnableOperate` / `IsEnabled` 等屏级布尔列；`MasterSnapshot.Terminals` 为 `TerminalState` 只读快照，`SnapshotLoader.ProjectTerminal` 投影；`AdminQueryService.GetTerminals` 产出 `AdminTerminalDto`（读内存投影 0 查库） | `src/Kds.Infrastructure/Persistence/Entities/TerminalConfig.cs`、`Configurations/TerminalConfigConfiguration.cs:70-78`、`src/Kds.Api/Snapshot/SnapshotModels.cs:70-110`、`SnapshotLoader.cs:277-310`、`Services/AdminQueryService.cs:15-40` |
| 7 | 管理端终端 CRUD 已实现：`POST /api/Admin/terminals`、`PUT /api/Admin/terminals/{uid}`（**整块覆盖**并 `ConfigVersion + 1`）、`DELETE`（软删停用）；`AdminCommandService.UpdateTerminalAsync` 写库后 `ReloadProjectionAsync`（`snapshot.Load` + `journal.Reset`）；**当前不推任何 `ConfigChanged`**；`POST` 新建时终端默认字段硬编码（无窗口开关列） | `src/Kds.Api/Endpoints/AdminCommandEndpoints.cs:22-52`、`Services/AdminCommandService.cs:56-232, 919-924` |
| 8 | `AdminTerminalRequest`（整块请求）字段：TerminalCode/TerminalName/TerminalType/Role/VisibleStages/StationIds/TableIds/TableAreaIds/EnableOperate/IsEnabled；`AdminTerminalDto` 为对应只读视图 + ConfigVersion + IsOnline | `src/Kds.Api/Contracts/AdminContracts.cs:17-30, 55-100` |
| 9 | `Revision` 是**订单明细投影版本**：`RevisionJournal` 环缓冲条目绑定 `LineState Before/After` + `Action`（`LineCompleted`/`LineReverted`）；`journal.Reset` 后旧 `sinceRevision` 一律 `RequiredFullSync` | `src/Kds.Api/Realtime/RevisionJournal.cs`、`TerminalSyncService.cs` |
| 10 | `app.html` 数据层已有：`refresh()`（拉 `ActiveItems` 全量）、`pollOnce()`（`Poll?sinceRevision` 兜底）、SignalR `/hub/KdsHub?terminalId=&deviceKey=` 连接（`LineCompleted` / `LineReverted`、`onreconnected` → `pollOnce()`、自动重连 + 15s 重启）；**尚无任何 `GET /Config` 调用与 `ConfigChanged` 订阅**；`KDS_API.terminal` 来自 URL query `terminal=`（壳从 profile 的 `TerminalId` 拼入） | `docs/ProtoType/app.html:2120-2140, 2387-2430, 2648-2855`、`src/Kds.App/Core/ScreenUrl.cs` |
| 11 | PRD 契约已有：`GET /api/Terminal/{terminalId}/Config`（终端配置，含 `ConfigVersion`）、Hub 方法 `ConfigChanged`（终端配置变更，带新 `ConfigVersion`）；但 `src/Kds.Api` 尚未实现这两条 | `docs/Prd/KDS-08-接口契约.md:219, 277`、`Endpoints/KdsEndpoints.cs` |
| 12 | `admin.html` 终端管理页（B-08）已有每终端卡片（`viewTerminals` / `drawerTerm`，`sw()` 开关组件可复用）；`admFetchJson` 只读 GET、尚无写请求 helper；`admMapTerminals` 把 DTO 映射为前端结构（缺字段留空）；`ADM_I18N_EXTRA` 六语扩展词条机制已存在 | `docs/ProtoType/admin.html:323-334, 441-474, 847-880, 1728-1755, 1812-1841` |
| 13 | PRD 07 §9.2 `TerminalConfig` 已有屏级布尔字段（`EnableVoice` / `EnableCall` / `EnableOperate`…），附录 9A.3 记「59 个业务字段 + 5 审计列」；`TableAreaIds` 增量先例：两份 DDL 加列 + 07 §9.2 行 + EF 迁移 | `docs/Prd/KDS-07-数据库与数据字典.md:593-690, 1860`、`KDS-DDL-SQLite.sql:176-196`、`KDS-DDL-SqlServer.sql:150-170` |

**结论**：按钮本身和互操作都在；缺的是「**屏级**开关数据 + 单终端写入口 + 单终端下发 + 页面按条件渲染 + 壳注入宿主模式 + windowed 热键」六件事。配置不走 `Revision`，走 PRD 既有的 `ConfigVersion`/`ConfigChanged`/`/Config` 配置通道。

---

## 2. 关键决策（选了什么 + 为什么不选另一个）

| # | 决策 | 选型 | 理由 / 被否决方案 |
|---|---|---|---|
| **D1** | 配置粒度与落点 | **屏级独立，挂 `TerminalConfig` 加一列（`Uid` 即 `TerminalId`，一行一屏）** | 用户拍板「配置粒度必须是屏级独立」（后厨固定屏不可关、前台/传菜屏可关）。① `StoreConfig` 是门店单行表，只能全店统一 → **否决**；② `ScreenProfile` 是客户端本地文件（设备/连接身份，D15），管理端 `admin.html` 跑在 Master 侧无法写它、换机即丢、也不参与 `ConfigVersion` → **否决**；③ `TerminalConfig` 是 PRD 定的屏级业务配置表，管理端终端页天然读写它，`TerminalState` 已有屏级布尔字段先例。 |
| **D2** | 字段名 / 类型 / 默认 | **`EnableScreenWindowControls`：`bit`（SQLite `INTEGER`），`NOT NULL DEFAULT 0`（默认关）** | 命名强制：布尔 `Enable` 前缀、PascalCase、线上 JSON 同名字段。默认 0 = 所有存量/新建屏保持 kiosk 固定屏；迁移零回填零行为变化。「开」只对需要可关窗口的屏（前台/传菜）由管理员逐个打开。 |
| **D3** | 管理端写哪个端点 | **新增窄端点 `PUT /api/Admin/terminals/{uid}/WindowControls`**，body 只含 `EnableScreenWindowControls`；单列写库 + `ConfigVersion + 1` + `ReloadProjectionAsync` + 只推该终端的 `ConfigChanged`。**不改**现有 `POST/PUT /api/Admin/terminals` 请求/响应字段 | ① 现有 `PUT /api/Admin/terminals/{uid}` 是**整块覆盖**且 `AdminTerminalDto.TerminalName` 是已解析单语文本（回写会把 `LocalizedText` JSON 压成单语），拿它做「拨一下开关」的保存会误伤其它列（名称/档口/合并等）→ **否决**；② 现有 PUT 的 `AdminTerminalRequest` 若加布尔字段（缺省 false），其它调用方按旧契约提交会把已开启的屏悄悄关掉 → **否决**；③ 窄端点只碰一列，幂等、无整块覆盖副作用，`ConfigVersion`/`ReloadProjectionAsync` 复用 `AdminCommandService` 既有机制；PRD §10.8 已有同类子资源端点先例（`POST /api/Admin/DiningTables/ScreenScope` 只写 `TableIds`）。新建终端由 `CreateTerminalAsync` 硬编码 `EnableScreenWindowControls = false`（默认关），建好后在终端卡片上拨开关。 |
| **D4** | 配置下发到作业屏 | **PRD 既有配置通道**：`GET /api/Terminal/{terminalId}/Config`（读 `MasterSnapshot.TerminalState`，0 查库，取**该 terminalId 自己**的字段）+ 既有 SignalR Hub 新增**服务端→客户端**方法 `ConfigChanged`（只推该终端组，带该终端新 `ConfigVersion`）；**不走 Revision** | ① `Revision` 是订单明细投影版本，`RevisionJournal` 条目结构绑定 `LineState Before/After` + `LineCompleted/LineReverted`，配置变更硬塞会污染增量窗口、让所有屏误判「有行变化」甚至触发 `RequiredFullSync`，**否决**；② 只启动拉一次（重启生效）体验差（管理员拨开关要逐屏重启），**否决**；③ Hub 通道（`/hub/KdsHub`、按 `terminal:{uid:N}` 分组、`deviceKey` 鉴权、`withAutomaticReconnect`）已是现成传输层，`ConfigChanged` 是 PRD §10.5 已列方法名，**不新造传输层**；④ 断线/漏推兜底：每次全量 `refresh()` 与 `onreconnected` 都重拉 `/Config`（写库走 `ReloadProjectionAsync` 会 `journal.Reset`，下一次 Poll 必然 `RequiredFullSync` → `refresh()`，再兜一次）。 |
| **D5** | `app.html` 怎么拿到配置 | **页面 JS 拉自己终端的 `/Config` + 订阅 `ConfigChanged`**；壳**不注入业务配置**，只注入宿主身份/模式 `window.__KDS_HOST__` | ① 业务配置归 Master 归页面（设计 D9「壳只管宿主，页面管业务/同步」），壳再加一套拉配置/轮询会造第二份真源，**否决**；② URL query 传 `windowed=1` 会进地址栏/日志/Referer 脱敏面、要改 `ScreenUrl` 契约，**否决**；③ WebView2 `AddScriptToExecuteOnDocumentCreatedAsync` 在文档脚本执行前注入 `window.__KDS_HOST__`，不落 URL、跨导航/重建自动生效（每次创建 WebView2 重新注册）。 |
| **D6** | 按钮怎么显隐 | **`app.html` 条件渲染**：`topbar()` 只在 `window.KDS_CHROME.windowControls === true` 时输出两个按钮；该状态初始 `false`，由数据层按 `__KDS_HOST__` + 本终端配置计算后置位并触发重绘 | 否决「无条件渲染 + CSS class 隐藏」：DOM 里留死按钮、首屏易闪一下、还要和 `.wk-auth .wk-panel-toggle{display:none}` 等既有规则打架；条件渲染默认安全（配置未到前 = 无按钮，与默认关一致）。有效值三条件缺一不可：`宿主存在 && Windowed !== true && 本终端 EnableScreenWindowControls === true`（浏览器打开永远不显示按钮，避免两个点不动的死按钮）。 |
| **D7** | 调试模式快捷键定义与实现 | **`Ctrl+Alt+Shift+M` 最小化 / `Ctrl+Alt+Shift+X` 关闭窗口**；实现走现有 **`RegisterHotKey` + `WndProc(WM_HOTKEY)`**，仅在 `_options.Kiosk == false` 注册 | ① 修饰键与 kiosk 解锁 `Ctrl+Alt+Shift+Q` 同一套（三修饰键），不与 `Alt+F4`（窗口化下系统原生关闭）冲突，也不占常用单/双修饰键；② 否决 `PreviewKeyDown`：WebView2 是独立子 HWND，页面聚焦时键盘事件被 WebView2 吃掉，WPF 窗口 `PreviewKeyDown` 收不到（既有 `Q` 也是靠全局热键 + `WM_HOTKEY` 兜底），且现有代码就是 `RegisterHotKey` 模式，一致最稳；③ 只在 windowed 注册：生产 kiosk 不注册这两枚热键，不占系统热键表、无全局副作用；④ 否决「页面 `keydown` → `postMessage`」：快捷键属宿主行为，页面输入框聚焦/页面未加载/认证页时容易失效，且把壳能力塞进页面。 |
| **D8** | windowed 下按钮是否显示 / 快捷键是否受配置门控 | **按钮永远不显示**（即使该终端开关 = 开）；**快捷键恒可用**（不受开关影响） | 题面需求 3：`--windowed` 用快捷键而不是常驻按钮。`__KDS_HOST__.Windowed === true` 直接短路按钮；快捷键是调试宿主能力，与业务开关解耦（避免调试时还要先去管理端打开开关）。 |
| **D9** | kiosk 默认行为 | **不动**：关闭守卫/`Alt+F4`/`SC_CLOSE`/`Ctrl+Alt+Shift+Q`/`SessionEnding` 原样；某屏开关开启时仅该屏多两个按钮，复用 `t_55d62664` 既有 `MinimizeFromWeb`（含 kiosk `WS_EX_APPWINDOW` 最小化找回 hack）与 `CloseFromWeb` | 约束「kiosk 默认行为不因新增配置破坏」。默认关的存量库行为与今天逐字节一致；开关是管理员按屏显式打开的。 |
| **D10** | 管理端 UI 放哪 | **`admin.html` B-08 终端管理页**：每张终端卡片页脚（`详情`/`配置版本`/`编辑` 同行）加一个「窗口按钮」开关（复用现有 `sw()` 开关组件），拨动即调 `PUT /api/Admin/terminals/{uid}/WindowControls` 保存，成功用返回的 `Item` 回填 `winControls` 与 `cfgVer`；失败回滚 + toast | 题面「管理端在『终端』管理页对每个终端加开关」。放在卡片页脚（而非仅编辑抽屉）可一眼看出哪块屏可关；不放进编辑器里的本地草稿保存链路（那套是原型本地状态），走独立即时保存端点。不选 B-23 系统设置/门店设置（门店级页面表达不了屏级独立）。 |
| **D11** | 文档/DDL 联动 | 需同步：两份 DDL（`TerminalConfig` 加列）、07 §9.2 行 + 附录 9A.3/9A.8 计数（59→60 业务字段）、08 §10.5 `Config` 字段 + §10.8 新端点 + Hub `ConfigChanged` 载荷、UI 清单 B-08 说明、00 号版本记录一行 | 本卡为架构卡不改 PRD/DDL；由 PM 决定建文档卡或并入实现卡（§3.1/§3.2 已给可照抄原文）。 |

---

## 3. 接口契约（可直接贴进实现卡）

### 3.1 数据模型：`TerminalConfig.EnableScreenWindowControls`

#### 3.1.1 字段定义（07 §9.2 新增行，原文可照抄）

| 字段 | 类型 | 可空 | 默认 | 说明 |
|------|------|:----:|------|------|
| `EnableScreenWindowControls` | bit | 否 | 0 | **该屏顶栏是否显示「最小化 / 关闭」窗口按钮**（**屏级独立**：后厨固定屏保持 0，前台/传菜屏可按需置 1；默认 0 = kiosk 固定屏）。仅对 `Kds.App` 作业屏壳生效（浏览器直接打开 `app.html` 不显示）；`--windowed` 调试模式恒不显示（用快捷键）。改动递增 `ConfigVersion` 并推 `ConfigChanged` |

#### 3.1.2 两份 DDL（逐字对齐，`TerminalConfig` 表内 `EnableCall` 之后、`DeviceKey` 之前）

`docs/Prd/KDS-DDL-SQLite.sql`：

```sql
    -- 窗口控制（屏级独立；默认关 = kiosk 固定屏）
    EnableScreenWindowControls      INTEGER NOT NULL DEFAULT 0,
```

`docs/Prd/KDS-DDL-SqlServer.sql`：

```sql
    EnableScreenWindowControls      bit              NOT NULL CONSTRAINT DF_TerminalConfig_Eswc DEFAULT 0,
```

> 只加 1 列：**表数 29、索引数 73 不变、不建索引**（值在 Master 内存快照里读，红线 1）。

#### 3.1.3 EF Core 映射 + 迁移

| 文件 | 改动 |
|---|---|
| `src/Kds.Infrastructure/Persistence/Entities/TerminalConfig.cs` | 新增 `public bool EnableScreenWindowControls { get; set; }`（放在 `EnableCall` 附近，与列顺序一致） |
| `src/Kds.Infrastructure/Persistence/Configurations/TerminalConfigConfiguration.cs` | `builder.Property(x => x.EnableScreenWindowControls).HasDefaultValue(false);` |
| `src/Kds.Infrastructure/Persistence/Migrations/Sqlite/<yyyyMMddHHmmss>_AddEnableScreenWindowControls.cs`（+ `.Designer.cs`、更新 `KdsDbContextModelSnapshot.cs`） | 仅 `AddColumn<bool>(name:"EnableScreenWindowControls", table:"TerminalConfig", type:"INTEGER", nullable:false, defaultValue:false)`（或 `dotnet ef migrations add` 等价产物）；**不动其他表/索引** |
| `src/Kds.Infrastructure/Seed/SeedData.cs` | `SeedTerminalConfigsAsync` 新建 5 块种子屏时显式写 `EnableScreenWindowControls = false`（默认关） |
| `src/Kds.Api/Services/AdminCommandService.cs` | `CreateTerminalAsync` 新建 `TerminalConfig` 时显式写 `EnableScreenWindowControls = false` |

#### 3.1.4 快照投影

| 文件 | 改动 |
|---|---|
| `src/Kds.Api/Snapshot/SnapshotModels.cs` | `TerminalState` 末尾新增 `bool EnableScreenWindowControls`（放在 `DisplayViewMode DefaultView` 之后、`string? DeviceKey = null` 之前；**不给默认值**，全仓唯一构造点 `SnapshotLoader.cs:287` 由编译器强制核对） |
| `src/Kds.Api/Snapshot/SnapshotLoader.cs` | `ProjectTerminal` 末尾映射 `terminal.EnableScreenWindowControls` |

> 全仓 `new TerminalState(` 只有 `SnapshotLoader.cs:287` 一处（已 grep 核对）；不会波及测试构造点。`StoreConfig` / `StoreState` **零改动**（本方案不涉及门店级字段）。

### 3.2 管理端写端点：`PUT /api/Admin/terminals/{uid}/WindowControls`

> 路径段风格与现有 `/api/Admin/terminals/{uid}` 一致（ASP.NET 路由大小写不敏感）；沿用 `Success(payload)` 200 + `Failure(error)` 错误信封（`ErrorCodeHttpStatus`）；JSON 强制 PascalCase；现有管理端端点无鉴权，本端点同口径（鉴权统一由鉴权专项卡处理）。

- 请求：`PUT /api/Admin/terminals/{uid:guid}/WindowControls`，`Content-Type: application/json`：

```json
{ "EnableScreenWindowControls": true }
```

- C# 契约（`src/Kds.Api/Contracts/AdminContracts.cs`）：

```csharp
/// <summary><c>PUT /api/Admin/terminals/{uid}/WindowControls</c> 请求：只改该屏的窗口按钮开关，不触碰终端其它字段。</summary>
public sealed class AdminTerminalWindowControlsRequest
{
    /// <summary>该屏顶栏是否显示「最小化 / 关闭」窗口按钮（必填，bool；默认关 = kiosk 固定屏）。</summary>
    public bool? EnableScreenWindowControls { get; init; }
}
```

- `AdminTerminalDto` 扩展（`AdminQueryService.GetTerminals` 唯一构造点同步补字段；DTO 字段只增不改）：

```csharp
public sealed record AdminTerminalDto(
    Guid Uid,
    string TerminalCode,
    string TerminalName,
    string TerminalType,
    string? Role,
    IReadOnlyList<string> VisibleStages,
    IReadOnlyList<Guid> StationIds,
    IReadOnlyList<Guid> TableIds,
    IReadOnlyList<string> TableAreaIds,
    bool EnableOperate,
    bool IsEnabled,
    bool EnableScreenWindowControls,   // 新增：屏级窗口按钮开关（§9.2）
    int ConfigVersion,
    bool IsOnline);
```

- 校验与错误（闭集错误码，不新增码；与现有 `AdminCommandService` 失败口径一致）：

| 情形 | HTTP | 响应体 |
|---|---|---|
| 字段缺失 / `null` | 400 | `VALIDATION_FAILED`，`Reason: "EnableScreenWindowControlsRequired"` |
| 类型错误（如 `"true"` 字符串） | 400 | 框架 JSON 绑定失败，与现有端点同口径；**不得静默当 false** |
| 终端不存在或已软删（`IsDeleted`） | 400 | `VALIDATION_FAILED`，`Reason: "TerminalNotFound:{uid}"`（与 `UpdateTerminalAsync` 同口径） |
| 成功 | 200 | `{ "ErrorCode": "OK", "Item": { "Uid": "guid", "TerminalCode": "SCR-EXPO-01", "TerminalName": "传菜屏1", "TerminalType": "Station", "Role": "Expo", "VisibleStages": ["Expo"], "StationIds": ["guid"], "TableIds": [], "TableAreaIds": [], "EnableOperate": true, "IsEnabled": true, "EnableScreenWindowControls": true, "ConfigVersion": 5, "IsOnline": true } }` |

- 成功副作用（**仅当值发生变化**；先过必填校验）：

  1. 写 `TerminalConfig` 行：`EnableScreenWindowControls = 新值`，`ConfigVersion += 1`，`UpdatedAt = TruncateToSeconds(now)`，`UpdatedBy = "Admin"`（与 `AdminCommandService` 现有列写法一致），`TrySaveAsync` 落库；
  2. 走既有 `ReloadProjectionAsync(now, ct)`（`SnapshotLoader.LoadAsync` → `snapshot.Load` → `journal.Reset`）——与 terminals/stations/tables/dishes 写路径**同一机制**；
  3. 推送 `ConfigChanged` **仅给该终端**的 SignalR 组（见 §3.4）；推送异常只 `LogWarning` 不使写入失败（客户端下一次全量 `refresh()` 会重拉 `/Config` 兜底）；
  4. 返回 `AdminWriteResponse<AdminTerminalDto>`（Item 取刷新后的快照 `OkTerminal(uid)`，含新 `ConfigVersion` 与 `EnableScreenWindowControls`）。

- **值未变化**（同值重复 PUT）：200 返回当前 `AdminTerminalDto`；**不写库、不递增 `ConfigVersion`、不重载投影、不推送**（幂等，避免重复点击造成全店屏 `journal.Reset`）。
- 实现位置：`AdminCommandService.UpdateTerminalWindowControlsAsync(Guid uid, AdminTerminalWindowControlsRequest request, DateTimeOffset now, CancellationToken ct)`；构造函数新增注入 `IHubContext<KdsHub> hub`（可选再注入 `ILogger<AdminCommandService>` 记推送失败）；端点注册在 `AdminCommandEndpoints.MapAdminCommandEndpoints`（与 terminals CRUD 同文件）。
- **现有 `UpdateTerminalAsync` 同步补推一次 `ConfigChanged`**（它在任意字段变更时已 `ConfigVersion += 1`）：重载后调用同一 `PushConfigChangedAsync(uid, ct)` 帮助方法；不改变任何请求/响应字段。`CreateTerminalAsync` / `DisableTerminalAsync` 不推送（新建无连接屏；停用后该屏下次请求即被拒）。
- 现有 `POST /api/Admin/terminals`、`PUT /api/Admin/terminals/{uid}`、`DELETE .../{uid}` 的请求/响应字段与行为**不变**；`UpdateTerminalAsync` 加载实体只更新既有字段，**不会碰 `EnableScreenWindowControls`**（新建后设的值在后续整块编辑中保持不变）。

### 3.3 作业屏配置端点：`GET /api/Terminal/{terminalId}/Config`

- 路径：`GET /api/Terminal/{terminalId:guid}/Config`（PRD 08 §10.5 既有路径；本卡只落地下列字段，PRD 其余字段后续卡增量补，字段只增不改）。
- 读内存快照：`snapshot.TryGetTerminal(terminalId, out var terminal)` → 返回**该 terminalId 自己**的 `EnableScreenWindowControls` / `ConfigVersion` / `IsEnabled`，**0 查库**。
- 鉴权/错误口径与 `ActiveItems` / `Poll` 完全一致：

| 情形 | HTTP | 响应体 |
|---|---|---|
| 终端不存在 | 401 | `UNAUTHORIZED`，`Reason: "TerminalNotFound"`（与 `TerminalSyncService.Poll` 同口径） |
| 终端已停用 | 403 | `TERMINAL_DISABLED` |
| 成功 | 200 | 见下 |

- 200 响应（PascalCase，字段与 `AdminTerminalDto` 同名同义）：

```json
{
  "ErrorCode": "OK",
  "TerminalId": "2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a",
  "ConfigVersion": 3,
  "IsEnabled": true,
  "EnableScreenWindowControls": false
}
```

- 注：`deviceKey` 不在本端点校验（与 `ActiveItems`/`Poll` 现状一致，强校验归鉴权专项卡）。作业屏只应拿自己的 `terminalId`（来自 URL `terminal=`，由 `ScreenUrl` 从 profile 的 `TerminalId` 拼入）请求，天然不会读到别屏配置。
- C# 契约（`src/Kds.Api/Contracts/TerminalContracts.cs`）：

```csharp
/// <summary><c>GET /api/Terminal/{terminalId}/Config</c> 响应（本卡最小子集：窗口控制开关；PRD §10.5 其余 Config 字段后续卡增量补）。</summary>
public sealed record TerminalConfigResponse(
    string ErrorCode,
    Guid TerminalId,
    int ConfigVersion,
    bool IsEnabled,
    bool EnableScreenWindowControls);
```

- 实现位置建议：新增 `Kds.Api/Services/TerminalConfigService`（单例，构造注入 `MasterSnapshot`，无 DB，`KdsApiHost` 注册 `AddSingleton<TerminalConfigService>()`）或并入现有轻量服务；端点注册在 `KdsEndpoints.MapTerminalEndpoints`。

### 3.4 Hub 推送契约：`ConfigChanged`

- 复用现有 SignalR Hub：路径 `/hub/KdsHub`、分组 `KdsHub.GroupFor(terminalId)`（`terminal:{uid:N}`）、鉴权与连接逻辑**零改**。
- 新增**服务端→客户端**方法 `ConfigChanged`，**只推变更的那个终端组**（不向 `Clients.All` 广播、不推其它屏）：

```json
{
  "TerminalId": "2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a",
  "ConfigVersion": 4,
  "EnableScreenWindowControls": true
}
```

- C# 契约：

```csharp
/// <summary>Hub 服务端推送 <c>ConfigChanged</c> 载荷（PRD 08 §10.5：终端配置变更，带新 ConfigVersion）。</summary>
public sealed record ConfigChangedDto(
    Guid TerminalId,
    int ConfigVersion,
    bool EnableScreenWindowControls);
```

- 推送方式（`AdminCommandService` 私有帮助方法，与 `TerminalSyncService.PublishAsync` 逐组发送同风格）：

```csharp
private async Task PushConfigChangedAsync(Guid terminalId, CancellationToken cancellationToken)
{
    if (!snapshot.TryGetTerminal(terminalId, out var terminal) || !terminal.IsEnabled)
    {
        return;
    }

    try
    {
        await hub.Clients.Group(KdsHub.GroupFor(terminal.Uid))
            .SendAsync("ConfigChanged", new ConfigChangedDto(terminal.Uid, terminal.ConfigVersion, terminal.EnableScreenWindowControls), cancellationToken)
            .ConfigureAwait(false);
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "推送 ConfigChanged 失败：terminalId={TerminalId}", terminalId);
    }
}
```

- **不新增 Hub 入站方法**，不改 `OnConnectedAsync/OnDisconnectedAsync`。
- 触发点：`UpdateTerminalWindowControlsAsync`（值变化时）与 `UpdateTerminalAsync`（成功路径）各调一次（在 `ReloadProjectionAsync` 之后）。
- 既有副作用说明：`ReloadProjectionAsync` 的 `journal.Reset` 会让所有屏下一次 Poll 得到 `RequiredFullSync`（与所有管理端写操作相同，非本方案新增）；各屏按自己的 `/Config` 结果更新，不会因为别屏开关变化而显示按钮。

### 3.5 壳 → 页面注入契约：`window.__KDS_HOST__`

- `ScreenWindow` 每次创建/重建 `CoreWebView2` 后、`Navigate` 目标页**之前**（初始 `InitializeWebViewAsync` 与 `RebuildWebViewAsync` 两条路径都要），调用：

```csharp
await core.AddScriptToExecuteOnDocumentCreatedAsync(
    "window.__KDS_HOST__ = Object.freeze({ App: 'Kds.App', Windowed: " +
    (_options.Kiosk ? "false" : "true") + " });");
```

- 取值：`Windowed = !_options.Kiosk`。`_options.Kiosk=false` 即 `--windowed` 或 profile `Kiosk=false`（见 `App.xaml.cs` 折算）；kiosk 作业屏为 `false`。
- `AdminWindow` **不注入**；浏览器直接打开 `app.html` 时 `window.__KDS_HOST__` 为 `undefined`。
- 注入时机必须在 `Navigate` 之前完成（`ConfigureCoreWebView` 现为同步方法 → 改成 `Task` 并在 `InitializeWebViewAsync` / `RebuildWebViewAsync` 里 `await` 后再导航；若注入注册失败只 `ShellLog.Warn`，页面按「无宿主」处理=不显示按钮，安全降级）。

### 3.6 `app.html` 页面契约

#### 3.6.1 顶栏条件渲染（原型层）

在原型全局区（`topbar()` 之前，与 `S` 等全局状态同处）初始化：

```js
/* 顶栏窗口控件的唯一显隐旗标（数据层负责按 __KDS_HOST__ + 本终端的服务端配置计算） */
window.KDS_CHROME = window.KDS_CHROME || { windowControls: false };
```

`topbar()` 里把 `t_55d62664` 无条件的两枚按钮改成条件输出（位置/class/`data-act`/图标**全部不变**）：

```js
${(window.KDS_CHROME && window.KDS_CHROME.windowControls) ? `
    <button class="wk-win-btn wk-min-btn" data-act="minimize" title="最小化窗口" aria-label="最小化窗口">${kdsIcon('minimize')}</button>
    <button class="wk-win-btn wk-close-btn" data-act="close" title="关闭窗口" aria-label="关闭窗口">${kdsIcon('close')}</button>` : ''}
```

- 点击处理保持现状：`minimize` / `close` → `window.chrome?.webview?.postMessage('minimize' | 'close')`。
- `css/app.css` 的 `.wk-win-btn` 样式与 ≤1100 断点 **不改**（按钮存在时布局已验过；不存在时无占位）。

#### 3.6.2 数据层读取与更新（`app.html` 底部 IIFE 内）

| 契约项 | 规定 |
|---|---|
| 宿主识别 | `var KDS_HOST = (window.__KDS_HOST__ && window.__KDS_HOST__.App === 'Kds.App') ? window.__KDS_HOST__ : null;` |
| 有效判定 | `function windowControlsAllowed(serverEnabled) { return !!(KDS_HOST && KDS_HOST.Windowed !== true && serverEnabled === true); }` |
| 服务端读取 | `loadUiConfig()`：`fetch(fullUrl(terminalPath('/Config')), { headers:{Accept:'application/json'}, cache:'no-store' })`；`response.ok && body.ErrorCode === 'OK'` → `uiConfig = { configVersion: Number(body.ConfigVersion), enableScreenWindowControls: body.EnableScreenWindowControls === true }` → `applyWindowControls()`。失败静默（不弹 toast/splash、不阻断菜品加载），保留上一次值（初始 `false`）。 |
| 应用状态 | `applyWindowControls()`：`var next = windowControlsAllowed(uiConfig.enableScreenWindowControls); if (window.KDS_CHROME.windowControls === next) return; window.KDS_CHROME.windowControls = next;` 变化后若 `.wk-top` 存在且当前焦点不在输入控件（`document.activeElement` 不是 `INPUT/TEXTAREA/SELECT`）则调 `render()` 立即重绘；否则只置旗标，下一次 `render()` 生效（避免打断登录页/PIN/搜索输入）。 |
| 拉取时机 | ① 页面启动（与 `refresh({first:true,force:true})` 并行/随后调用一次 `loadUiConfig()`）；② `refresh()` 每次全量（含 `RequiredFullSync` 触发的全量）内并行调用 `loadUiConfig()`；③ Hub `onreconnected` 回调里调用 `loadUiConfig()`；④ Hub `conn.on('ConfigChanged', ...)` 直接应用载荷：校验 `payload.TerminalId` 等于本页 `KDS_API.terminal`（不等则忽略），`serverEnabled = !!payload.EnableScreenWindowControls`（字段 PascalCase）→ `applyWindowControls()`，无需再发请求。 |
| 初始态 | `window.KDS_CHROME.windowControls` 初始 `false` → 首屏不渲染按钮、无闪动；配置拉到且满足三条件后再出现。 |
| 调试探针 | 可在 `window.KDS_CLIENT` 暴露 `uiConfig` / `windowControls`（诊断用，可选）。 |

> 注意：`window.chrome?.webview` 只说明「有宿主」，**不能**区分 kiosk / windowed——模式必须读 `window.__KDS_HOST__.Windowed`；缺省（无 `__KDS_HOST__`）= 不显示按钮。服务端配置是**本终端**的，页面只请求 `KDS_API.terminal` 对应的 `/Config`。

### 3.7 `Kds.App` 调试模式快捷键契约（仅 windowed）

| 项 | 规定 |
|---|---|
| 生效条件 | `!_options.Kiosk`（即 `--windowed` 或 profile `Kiosk=false` 的窗口化作业屏）；kiosk 模式**不注册**；**与 `EnableScreenWindowControls` 无关**（调试能力恒可用） |
| 快捷键 | 最小化 `Ctrl+Alt+Shift+M`；关闭窗口 `Ctrl+Alt+Shift+X`（修饰键 `ModControl \| ModAlt \| ModShift \| ModNoRepeat`，与既有 `Ctrl+Alt+Shift+Q` 同套） |
| 实现 | `OnSourceInitialized` 中在现有 Q 注册之后按条件追加 `RegisterHotKey(_hwnd, HotkeyIdMinimize, ...)` / `RegisterHotKey(_hwnd, HotkeyIdClose, ...)`；`WndProc` 的 `WM_HOTKEY` 分支按 id 分派；`OnClosed` 注销已注册的两枚（以及既有 Q） |
| 常量 | `ScreenWindow` 增 `HotkeyIdMinimize = 0x4B52`、`HotkeyIdClose = 0x4B53`（与现有 `HotkeyId = 0x4B51` 同段）；`NativeMethods` 增 `VkM = 0x4D`、`VkX = 0x58`（与现有 `VkQ = 0x51` 同处） |
| 动作 | Minimize：`WindowState = WindowState.Minimized`（windowed 下 `ShowInTaskbar=true`，不需要 kiosk 的 `WS_EX_APPWINDOW` hack）；Close：`Close()` 走正常关闭路径（windowed 下 `OnClosing` 不取消 → `OnClosed` 释放 WebView2 + `ShutdownApp(ExitCodes.Ok)`） |
| 失败处理 | 注册失败 `ShellLog.Warn` 记 Win32 错误码（与 Q 现有日志同格式），不阻断启动；调试快捷键无 PreviewKeyDown 回退（WebView2 聚焦时本就不生效，不做假兜底） |
| 既有键不变 | `Ctrl+Alt+Shift+Q` 在两种模式下仍注册且走 `RequestUnlockExit` 确认框；`Alt+F4` 在 windowed 下系统原生关闭（`OnPreviewKeyDown` 仅 kiosk 拦截） |

### 3.8 管理端 UI（`docs/ProtoType/admin.html` · B-08 终端管理页）

- **映射**：`admMapTerminals` 每条终端新增 `winControls: !!t.EnableScreenWindowControls`（接口未下发时旧数据为 `false`，与默认关一致）。
- **终端卡片页脚**（`viewTerminals` 里 `.adm-term-ft`，建议放在「配置版本」标签前一行）：新增一个开关项，复用现有 `sw()` 开关组件：

```html
<span class="lbl">窗口按钮</span>${sw(!!t.winControls,'term:winControls',`data-id="${t.id}"`)}
```

  - 开关带 `aria-pressed`/`title`（提示文案：「该屏顶栏显示最小化 / 关闭按钮（默认关 = 固定屏）」）；
  - `drawerTerm` 编辑抽屉可加同款只读展示或同 `data-act` 开关（可选；若加必须与卡片共用同一 `term:winControls` 处理与同一保存端点，不另起草稿状态）。**必做项只有卡片页脚开关**。
- **状态**：`S.termWinSaving = {}`（终端 id → true，防重复点击）；保存期间该开关禁用。
- **保存请求（新 helper `admSendJson(method, path, body)`）**：与 `admFetchJson` 同口径（`ADM_API` 前缀、8s 超时、`Accept: application/json`、非 2xx 或 `body.ErrorCode !== 'OK'` 抛错并带 `ErrorCode`/`Reason`），额外加 `method`、`Content-Type: application/json`、`body: JSON.stringify(payload)`。
- **`act('term:winControls')` 行为**：

  1. 取当前终端 `t`；若 `S.termWinSaving[t.id]` 为真直接返回；
  2. 目标值 `next = !t.winControls`；置 saving 并 `render()` 禁用态；
  3. `admSendJson('PUT', '/api/Admin/terminals/' + encodeURIComponent(t.id) + '/WindowControls', { EnableScreenWindowControls: next })`；
  4. 成功：`t.winControls = !!res.Item.EnableScreenWindowControls; t.cfgVer = res.Item.ConfigVersion;`（`Item` 即刷新后的 `AdminTerminalDto`），`toast('「' + t.name + '」窗口按钮已' + (t.winControls ? '开启' : '关闭'), 'ok')`；
  5. 失败：不改 `t.winControls`（开关回弹/保持原值），`toast('保存失败：' + 原因, 'bad')`；
  6. `finally`：清 saving 并 `render()`。
- **文案**：新增词条进 `ADM_I18N_EXTRA` 六语（`窗口按钮` / 开关 title 提示 / 开启·关闭 toast / 保存失败），`zh` 之外五语给出对应翻译；`KDSApplyLang` 沿用现有机制。
- **样式**：复用现有 `sw()` / `.lbl` / `.adm-term-ft` / toast 样式与 tokens 双主题，**不新增 CSS 文件**。
- **顶部提示条**（可选微调）：`ADM_BANNER` 的「只读展示：写入端点未实现」一句可改为「仅终端窗口按钮开关已实现写入，其余配置仍只读」；不改则保持现状（不阻塞验收）。
- 管理端壳 `AdminWindow` 不涉及：`admin.html` header 无 `.wk-win-btn`。

---

## 4. 边界用例表（≥6，★ = 最容易实现跑偏）

| # | 输入 / 场景 | 期望输出 / 行为 | 备注 |
|---|---|---|---|
| 1 ★ | 存量库升级（迁移 `AddEnableScreenWindowControls`）后首启；新库首装 | `TerminalConfig` 列存在、存量行值 `0`、5 块种子屏 `false`、新建终端 `false`；所有作业屏顶栏**无**按钮；kiosk 行为与升级前一致 | 默认关 = 零行为变化；迁移不得重建其他表 |
| 2 ★ | **屏级独立**：同店终端 A（kiosk，后厨）保持关、终端 B（传菜屏）`PUT .../B/WindowControls {true}` | B 的 `ConfigVersion + 1`、只有 B 的 Hub 组收到 `ConfigChanged`；B 屏按钮出现（不整页刷新/不重拉 `ActiveItems`）；A 的 `EnableScreenWindowControls` 仍 `false`、A 屏无按钮；GET terminals 中 A=false / B=true | 核心场景；A 可能因 `journal.Reset` 做一次全量 `refresh()`，但配置仍 false → 不出按钮 |
| 3 | 同一终端值未变化（已是 `true` 再 PUT `true`） | 200 返回当前 `AdminTerminalDto`；`ConfigVersion` 不变；无 `ConfigChanged`；无 `ReloadProjectionAsync`/`journal.Reset` | 幂等，防重复点击风暴 |
| 4 ★ | `PUT .../WindowControls` 请求体缺字段 / `null` | 400 `VALIDATION_FAILED`，`Reason="EnableScreenWindowControlsRequired"`；库与快照不变 | 不得把缺失当 `false` |
| 5 | `PUT .../WindowControls` 字段类型错误（`"true"` 字符串） | 400（框架 JSON 绑定失败，同现有端点口径）；不改快照/不推送 | 不得静默转换 |
| 6 | `PUT .../WindowControls` 的 `uid` 不存在 / 已软删（`IsDeleted=true`） | 400 `VALIDATION_FAILED`，`Reason="TerminalNotFound:{uid}"`；无副作用 | 与 `PUT /api/Admin/terminals/{uid}` 同口径 |
| 7 ★ | 用现有 `PUT /api/Admin/terminals/{uid}`（整块覆盖）编辑一个开关已为 `true` 的终端（只改名称/档口） | 开关**保持 `true`**（`UpdateTerminalAsync` 不碰该列）；`ConfigVersion + 1`；推送 `ConfigChanged` 带当前 `EnableScreenWindowControls=true`；不会因旧请求契约把它重置成 `false` | 窄写端点 + 不改整块请求字段的直接收益 |
| 8 ★ | kiosk 屏，开关关（默认） | 顶栏无按钮；`Alt+F4` 被吞；`WM_CLOSE`/`SC_CLOSE` 被吞；`Ctrl+Alt+Shift+Q` 弹确认；最小化快捷键未注册（按 M/X 无反应） | 约束「kiosk 行为不变」 |
| 9 ★ | kiosk 屏，开关开 | 该屏顶栏出现两按钮；点最小化 → 进程最小化且任务栏/Alt+Tab 可见（`WS_EX_APPWINDOW`），恢复后回目标显示器全屏；点关闭 → 停 WebView2 后退出、无残留 `msedgewebview2` | 复用 `t_55d62664` 既有路径；见未决 U1（是否要确认框） |
| 10 ★ | `--windowed` 模式且该终端开关 = 开 | `__KDS_HOST__.Windowed=true` → **不渲染**按钮；`Ctrl+Alt+Shift+M` 最小化、`Ctrl+Alt+Shift+X` 关闭窗口；`Ctrl+Alt+Shift+Q` 仍弹解锁确认；`Alt+F4` 原生关闭 | 快捷键不因页面输入框聚焦失效（全局热键） |
| 11 | `--windowed` 模式且该终端开关 = 关 | 同样不渲染按钮；M/X 快捷键**照常可用**（快捷键与开关无关） | 调试能力不解耦会被配置卡住 |
| 12 | 浏览器直接打开 `/app.html`（无壳），该终端开关 = 开 | `window.__KDS_HOST__` 为 `undefined` → 不渲染按钮（无死按钮） | 有效值三条件缺一不可 |
| 13 ★ | 页面首帧 / `/Config` 未返回前 | `KDS_CHROME.windowControls=false` → 首屏无按钮、无闪动；配置返回且条件满足后才出现 | 不允许「先渲染再隐藏」 |
| 14 ★ | 启动时 `/Config` 失败（500/超时/断网），随后恢复 | 页面菜品照常加载（不弹 toast/splash、不空转）；按钮保持隐藏；下一次全量 `refresh()` / `onreconnected` 会重拉 `/Config` 并生效 | 配置失败不得影响主数据链路 |
| 15 ★ | Hub 断线期间管理端给本终端拨开关；重连后 | `onreconnected` 调 `loadUiConfig()`；若 `journal.Reset` 已使 Poll 返回 `RequiredFullSync` → `refresh()` 内也重拉 `/Config` → 按钮状态最终一致 | 两条兜底都保留（推送 + 全量重拉） |
| 16 | `ConfigChanged` 到达时操作员正在输入框（搜索/PIN） | 旗标更新但不立即 `render()`（不丢输入）；下一次 `render()` 生效 | 避免登录页/搜索被重绘清空 |
| 17 | `ConfigChanged` 载荷的 `TerminalId` 与本页 `KDS_API.terminal` 不一致（错投/旧连接） | 忽略该载荷（不应用） | 屏级配置防串屏；本方案只推本组，属防御性校验 |
| 18 | `GET /api/Terminal/{id}/Config`：未知 terminalId / 已停用终端 | 分别 401 `UNAUTHORIZED`(`TerminalNotFound`) / 403 `TERMINAL_DISABLED`，响应体为 `ApiError` 信封 | 与 ActiveItems/Poll 同口径 |
| 19 ★ | kiosk + 开关开时 WebView2 进程崩溃重建（`ProcessFailed` → `RebuildWebViewAsync`） | 重建前重新注册注入脚本（`__KDS_HOST__` 仍在），页面重载后拉 `/Config` → 按钮仍显示 | 最容易漏：只在首次初始化注入 |
| 20 | 管理端卡片连续快速点两次开关（ON→OFF 竞争） | 第二次请求在第一次完成前被 `S.termWinSaving` 禁用；若仍并发到达服务端则各自事务提交无撕裂，最终状态 = 最后提交值；按钮面按最后一次响应回填 | 单管理员场景可接受；不引入额外乐观锁 |

---

## 5. 影响面与不动清单

### 5.1 改动文件清单（实施参考）

| 层 | 文件 | 改动 |
|---|---|---|
| 数据/DDL | `docs/Prd/KDS-DDL-SQLite.sql`、`docs/Prd/KDS-DDL-SqlServer.sql`、`docs/Prd/KDS-07-数据库与数据字典.md` | `TerminalConfig` 加 1 列（§3.1）；07 §9.2 行 + 附录 9A.3/9A.8 计数同步（59→60 业务字段，按 07 附录口径；由 PM 排卡/并入实现卡） |
| EF | `src/Kds.Infrastructure/Persistence/Entities/TerminalConfig.cs`、`Configurations/TerminalConfigConfiguration.cs`、`Migrations/Sqlite/*AddEnableScreenWindowControls*`、`KdsDbContextModelSnapshot.cs`、`Seed/SeedData.cs` | §3.1.3 |
| 快照 | `src/Kds.Api/Snapshot/SnapshotModels.cs`、`SnapshotLoader.cs` | `TerminalState` + `ProjectTerminal` 加字段（`StoreState`/`StoreConfig` 不动） |
| 契约 | `src/Kds.Api/Contracts/AdminContracts.cs`（`AdminTerminalDto` 加字段、`AdminTerminalWindowControlsRequest`）、`TerminalContracts.cs`（`TerminalConfigResponse`）、`PollContracts.cs` 或新文件（`ConfigChangedDto`） | §3.2/§3.3/§3.4 |
| 服务 | `src/Kds.Api/Services/AdminQueryService.cs`（`GetTerminals` 补字段）、`AdminCommandService.cs`（`UpdateTerminalWindowControlsAsync` + `PushConfigChangedAsync` + 构造注入 `IHubContext<KdsHub>`/可选 `ILogger` + `CreateTerminalAsync` 置 false + `UpdateTerminalAsync` 补推送）、`TerminalConfigService.cs`（新，或并入现有轻量服务） | §3.2/§3.3/§3.4 |
| 端点 | `src/Kds.Api/Endpoints/AdminCommandEndpoints.cs`（`PUT /api/Admin/terminals/{uid}/WindowControls`）、`src/Kds.Api/Endpoints/KdsEndpoints.cs`（`GET /api/Terminal/{id}/Config`）、`src/Kds.Api/KdsApiHost.cs`（若新增服务 DI） | 路径/契约必须与 §3 一致 |
| 作业屏页 | `docs/ProtoType/app.html` | `KDS_CHROME` 全局 + `topbar()` 条件渲染 + 数据层 `loadUiConfig`/`applyWindowControls`/`ConfigChanged` 订阅/`refresh`+`onreconnected` 调用（§3.6）；`css/app.css` 不改 |
| 管理端页 | `docs/ProtoType/admin.html` | B-08 终端卡片页脚开关 + `admMapTerminals` 映射 + `admSendJson` helper + `term:winControls` 处理 + 六语文案（§3.8） |
| 壳 | `src/Kds.App/Platform/NativeMethods.cs`、`src/Kds.App/Views/ScreenWindow.xaml.cs` | `VkM`/`VkX`；注入 `__KDS_HOST__`（初始+重建、Navigate 前）；windowed 两枚热键注册/分派/注销（§3.5/§3.7） |
| 测试 | `tests/Kds.Api.Tests/`（新增 `TerminalWindowControlsTests` / `TerminalConfigEndpointTests` 或并入现有 Admin/Terminal 测试类）、`tests/Kds.App.Tests/`（既有 `WebMessageCommandTests` 不动） | 至少覆盖：默认 false（种子/新建/迁移）、端点改值/幂等/缺字段/未知终端、`AdminTerminalDto` 含新字段且 GET terminals 正确、`GET /Config` 401/403/200 按终端取值、整块 PUT 不重置该列、`ConfigChanged` 载荷字段名与只推本终端组（可经 Host 集成或服务单测） |

### 5.2 不动清单（红线核对）

| 组件 | 是否改 | 说明 |
|---|---|---|
| `StoreConfig` / `StoreState` / `GET/PUT /api/Admin/StoreConfig` | **不改** | 本期不做门店级开关（用户拍板屏级独立） |
| 现有 `POST/PUT/DELETE /api/Admin/terminals` 的请求/响应契约 | **不改** | `AdminTerminalRequest` 不加字段；整块编辑不碰新列；`AdminTerminalDto` 只增一个只读字段 |
| kiosk 拦截（`WndProc` `WM_CLOSE`/`WM_SYSCOMMAND`/`WM_QUERYENDSESSION`、`OnClosing`、`OnPreviewKeyDown` 吞 `Alt+F4`、`SessionEnding`） | **不改** | 仅 `WM_HOTKEY` 分支新增两个**只在 windowed 注册**的 id；kiosk 路径不变 |
| `Ctrl+Alt+Shift+Q` 解锁退出 | **不改** | 两种模式照旧注册 + 确认框 |
| `Revision` / `RevisionJournal` / `Poll` / `ActiveItems` / `Bump` / `Undo` / `TerminalSyncService` 增量语义 | **不改** | 配置不走订单投影版本；`ReloadProjectionAsync` 是既有管理端写路径机制 |
| SignalR Hub 连接、鉴权、分组、`LineCompleted`/`LineReverted` | **不改** | 只新增服务端→客户端事件 `ConfigChanged` |
| `ScreenProfile` 文件 schema（`SchemaVersion=1` 与字段集） | **不改** | 业务配置不进本地 profile（D15） |
| `WebMessageCommands` / `postMessage('minimize'/'close')` 协议 | **不改** | 页面点击处理保持现状 |
| `AdminWindow`、`SetupWindow`、`WebView2Bootstrap`、`CliParser`、`PrototypeStaticSite` | **不改** | 注入只在 `ScreenWindow` |
| 26 个事件 schema（入站 17/出站 9）、`docs/Prd/schema/` | **不改** | 本需求与 POS 事件无关 |
| 表数 / 索引数 / 热路径 | 不变 | 只加 1 列、不加索引；`GET Config` / `GET terminals` 读 `MasterSnapshot` 0 查库；窄端点写属管理端低频路径 |
| `AdminCommandService` 其他 CRUD 端点行为 | **不改** | 只加新方法 + 在既有 `UpdateTerminalAsync` 成功后补推 `ConfigChanged`（不改响应字段） |

### 5.3 文档联动（PM 排卡）

| 文档 | 需补内容 |
|---|---|
| `KDS-07-数据库与数据字典.md` | §9.2 `TerminalConfig` 新行（§3.1.1 原文）；附录 9A.3 业务字段计数 59→60、9A.8 对账行同步（按 07 附录现有计数口径） |
| `KDS-08-接口契约.md` | §10.5 `GET /api/Terminal/{terminalId}/Config` 返回示例加 `EnableScreenWindowControls`；§10.8 端点表加 `PUT /api/Admin/Terminals/{terminalId}/WindowControls`（只改窗口按钮开关；幂等；递增 `ConfigVersion` + 推 `ConfigChanged`）；Hub 方法表 `ConfigChanged` 载荷字段 |
| `KDS-UI清单与原型说明.md` | §4.6 B-08 终端管理加「窗口按钮开关（`EnableScreenWindowControls`，屏级）」说明 |
| `KDS-00-版本记录.md` | 追加一行变更记录（按 00 号文件规则只在 00 追加） |
| 两份 DDL | §3.1.2 原文 |

---

## 6. 验证 / 验收清单（实施卡 & tester 用）

1. **构建/测试**：`dotnet build Kds.sln -c Release` 0 警告 0 错误；`dotnet test Kds.sln -c Release` 全绿（附原始输出）。
2. **数据层**：隔离 SQLite 跑迁移（含从旧库升级）→ `PRAGMA table_info(TerminalConfig)` 含 `EnableScreenWindowControls`、存量行值 `0`；新库种子 5 屏全 `0`；新建终端默认 `0`。
3. **API 契约**：
   - `GET /api/Admin/terminals` 每条含 `EnableScreenWindowControls:false`；
   - `PUT /api/Admin/terminals/{B}/WindowControls {"EnableScreenWindowControls":true}` → 200 Item true 且 `ConfigVersion` +1；同值再 PUT → ConfigVersion 不变；
   - 缺字段 → 400 `EnableScreenWindowControlsRequired`；未知 uid → 400 `TerminalNotFound`；
   - `GET /api/Terminal/{B}/Config` → true 且 `ConfigVersion` 已 +1；`GET /api/Terminal/{A}/Config` → 仍 false；未知/停用终端 → 401/403；
   - 现有 `PUT /api/Admin/terminals/{B}` 整块编辑（只改名称）→ 开关仍 true。
4. **推送**：真宿主两屏（A kiosk、B 传菜屏，均已连 SignalR）验证只有 B 收到 `ConfigChanged`；B 页按钮在 1 个 RTT 内出现、无需刷新；A 页无按钮；断线重连后状态一致。
5. **Kds.App（Windows 原生）**：kiosk A 默认无按钮、拦截/退出不变；给 A 拨开 → 按钮出现、最小化可任务栏找回、恢复回全屏、关闭无残留进程；给 A 拨关 → 按钮消失；`--windowed` 无论开关真假都无按钮、M/X 热键生效、Q 确认不变；WebView2 重建后（Task Manager 结束 msedgewebview2 进程）kiosk A（开）按钮仍显示。
6. **浏览器**：Chrome 直开 `/app.html`，任意开关均无按钮、无 JS 报错；`admin.html` 终端卡片开关读写/六语/双主题正常，失败回滚可见。

---

## 7. 未决问题（需 PM 或用户拍板）

| # | 问题 | 备选 | 建议 |
|---|---|---|---|
| U1 | kiosk 某屏开启按钮后，「关闭」是否要二次确认？ | (a) 直接退出（沿用 `t_55d62664` 现状）；(b) 弹确认框（与 `Ctrl+Alt+Shift+Q` 一致） | 建议 **(a)**：按钮由管理员按屏显式开启、是显式动作；若担心误触，可改 (b)，实现只改 `CloseFromWeb` 入口增加 `Dialogs.Confirm` |
| U2 | 管理端开关是否要「开启」二次确认（从固定屏变为可关窗口，避免误点把后厨屏放开） | (a) 不确认、即时生效（本方案）；(b) 仅关闭→开启时弹一次确认 | 建议 **(a)** 先做简单；若现场担心误触再加 (b)（只改 `admin.html` `term:winControls` 分支，不动契约） |
| U3 | 调试快捷键组合 | (a) `Ctrl+Alt+Shift+M` / `Ctrl+Alt+Shift+X`（本方案）；(b) 其他组合 | 建议 **(a)**：与 `Ctrl+Alt+Shift+Q` 同套修饰键、无冲突；如需更换请拍板 |
| U4 | PRD/DDL 文档联动方式 | (a) PM 建独立文档卡；(b) 并入实现卡一起改 | 由 PM 按排期决定；§3.1/§3.2 已给出可照抄原文 |

---

## 8. 变更记录

- `2026-12-16` architect（卡 t_6a60701f）建立本方案，基线 `9c006f5`；未改 `src/`、`docs/Prd/`、`schema/`、DDL、`docs/ProtoType/`。
- `2026-12-16` 按用户拍板修订：配置粒度由门店级（`StoreConfig`）改为**屏级独立**（`TerminalConfig.EnableScreenWindowControls`）；写入口改为 `PUT /api/Admin/terminals/{uid}/WindowControls`；管理端落点改为 B-08 终端管理卡片页脚开关；下发改为只推本终端 `ConfigChanged` + 本终端 `/Config`。
