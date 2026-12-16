# 阶段 8 形态落地：Windows 服务宿主 + WPF/WebView2 壳

> **卡**：t_bf111d28（architect 架构方案卡）· **基线**：`2a71c45`（分支 `wt/t_bf111d28`）
> **产出**：本文件（`docs/Design/v2-windows-service-wpf-shell.md`）。**本卡只出方案**，不改 `src/`、`docs/Prd/`、`schema/`、DDL、`docs/ProtoType/`；实施由后续卡按本文执行。
> **真值顺序**（冲突时按此裁决）：用户拍板（服务端 Windows 服务 + 作业屏/管理端 WPF 壳 + WebView2，HTML 内核零重写）→ PRD v7.12 §13.8 / §13.8.1 / §13.9（`docs/Prd/KDS-10-终端与NFR.md`）→ 本方案 §2 决策 → 现有代码。
> **说明**：PRD v7.12 起「V2 服务化」已改判为 **V1 唯一实现口径**（原文「V2 最终交付形态」是历史叫法，落地口径不变）。

---

## 0. 方案摘要

1. **服务端**：`Kds.Api` 保持**同一 exe 双模式**（SCM 拉起 = 服务；控制台拉起 = 开发模式）。`KdsApiHost` 已接 `UseWindowsService(ServiceName="KdsMaster")`，本阶段补齐：**路径 profile**（服务默认 `%ProgramData%\Kds\{data,backup,logs,config}`，开发保持 exe 目录不变）、**文件日志落盘 + 崩溃日志 + EventLog 兜底**、**异常退出与优雅停机**、**静态内核随发布**（`prototype/` + `/admin`→`/admin.html` 302）、**服务注册/升级脚本**。
2. **壳**：新建单项目 **`src/Kds.App`**（WPF + WebView2），**一个 exe 三模式**：`--mode screen`（作业屏，默认）/ `admin`（管理端）/ `setup`（屏配置向导）。**只加载 Master 的 HTTP 地址**（`<MasterBase>/app.html` 或 `/admin.html`，默认 `http://localhost:5000`），**不做本地文件/内置服务**。
3. **多屏**：一台机 N 块屏 = **N 个 `Kds.App.exe --mode screen --profile screen-N` 进程**；profile 存 `%LOCALAPPDATA%\Kds\App\screens\<name>.json`，**每 profile 独立 WebView2 UserDataFolder**（localStorage 不串屏）；`--monitor <序号|设备名>` 选屏；屏配置向导写 profile + 当前用户 Startup 快捷方式。
4. **自启顺序**：服务 `StartType=Auto`（登录前就绪）；作业屏走 **Startup 文件夹每屏一个 `.lnk`**（登录后启动）；壳启动先探活重试，服务未就绪显示原生等待层，服务已加载后断线由**现有 `app.html` 的 SignalR 自动重连 + 轮询兜底**自行恢复，壳不重写同步逻辑。
5. **不动清单**：`app.html` / `admin.html` / `css/` / `js/` 零改动；Kestrel `:5000`、SignalR `/hub/KdsHub`、轮询 `Poll`、全部 REST 端点、`Kds.Core`、`Kds.Workflow`、`Kds.Infrastructure`（含迁移）、26 个事件 schema、DDL **全部零改**。`Kds.Api` 只改宿主层（配置/日志/静态托管/启动入口）。

---

## 1. 现状盘点（基线 `2a71c45`，均已核对源码）

| # | 现状 | 证据 |
|---|---|---|
| 1 | 已引 Windows 服务包 `Microsoft.Extensions.Hosting.WindowsServices 10.0.0`（传递依赖含 `Microsoft.Extensions.Logging.EventLog`） | `src/Kds.Api/Kds.Api.csproj` |
| 2 | 已接 `builder.Host.UseWindowsService(host => host.ServiceName = "KdsMaster")`；`Kds:UseWindowsService` 默认 `true`；控制台下 `UseWindowsService()` 为 no-op | `src/Kds.Api/KdsApiHost.cs:74-78`、`KdsApiOptions.cs:40,122`、`appsettings.json` |
| 3 | 启动顺序「建库/迁移/种子/投影 → `app.RunAsync()`」已成立；初始化失败无 try/catch、无崩溃日志；`ShutdownTimeout` 未显式配置 | `src/Kds.Api/Program.cs:17-47` |
| 4 | **无任何文件日志 provider**：日志只有默认 Console/Debug/EventSource（服务模式由宿主追加 EventLog）；无 JSON 行格式、按天滚动、100MB 分卷、保留/压缩/清理 | `Kds.Api` 源码 grep 无 File/Serilog sink；`appsettings.json` 只有 `Logging:LogLevel` |
| 5 | **所有路径基于 `AppContext.BaseDirectory`**：`appsettings.json` 的 `Kds:DatabasePath="data/kds.db"` 解析到 exe 目录；未落 `%ProgramData%\Kds`，也未区分服务/控制台 profile | `Program.cs:7-13`、`KdsApiOptions.cs:127,145-158`、`PrototypeStaticSite.cs:102-114` |
| 6 | 原型静态托管只认 `docs/ProtoType`（从 exe 目录向上探），**`dotnet publish` 输出里没有该目录** → 生产 `/app.html` 会 404 | `PrototypeStaticSite.cs:44-60,102-120` |
| 7 | 无 `/admin` 路由；只有静态文件 `/admin.html`（PRD §13.8.1 ② 写的是 `http://<主机>:5000/admin`） | 全仓 `Map*` 无 `/admin`；`KdsEndpoints.cs` |
| 8 | **无 `Kds.App` 项目**（PRD 13 §15 只有清单）；无任何服务注册/安装/升级脚本；无 `sc.exe failure` 恢复策略 | 仓库目录树 |
| 9 | `app.html` 已支持 `?api=&terminal=&operator=&deviceKey=&poll=`（空 `api` = 同源）；已实现 `withAutomaticReconnect()` + 用尽后 `scheduleHubRestart(15000)` + 8s 轮询兜底 + 失败重试按钮；`admin.html` 已同源优先、`file://` 回落 `http://localhost:5000` | `docs/ProtoType/app.html:2110-2128,2637-2860`、`admin.html:1718-1726` |
| 10 | 鉴权/绑定端点（Auth/Bind）与 `/api/Admin/Health`、`Backup`、`Restore` 尚未实现；`GET /api/Admin/terminals` 可用（返回 `{ErrorCode,Total,Items:[{Uid,TerminalCode,TerminalName,...}]}`）；Hub 对配置了 `DeviceKey` 的终端校验 query `deviceKey` | `KdsEndpoints.cs:110`、`AdminContracts.cs:10-30`、`KdsHubAccess.cs:82-88` |

**结论**：服务宿主「骨架」已在（包 + `UseWindowsService` + 服务名），真正缺口是 **路径 profile、日志落盘、崩溃/停机、静态内核发布、壳项目、部署脚本** 六件事。

---

## 2. 关键决策（选了什么 + 为什么不选另一个）

| # | 决策 | 选型 | 理由 / 被否决方案 |
|---|---|---|---|
| **D1** | 宿主形态 | **同一 `Kds.Api.exe` 双运行 profile**（SCM 拉起 = Service；`dotnet run`/双击 = Console），不另建 `Kds.Service.exe` 包装器 | 现有 `UseWindowsService()` 在非 SCM 下 no-op，天然共存；否决独立包装 exe（多一个产物、两份依赖/配置、升级两处，收益为零）。 |
| **D2** | 路径根 | 新增 **`Kds:RuntimeProfile` = `Auto`（默认）\|`Service`\|`Console`** 与 **`Kds:DataRoot`**：<br>· `Service`（`Auto` 且由 SCM 拉起）：`DataRoot = %ProgramData%\Kds`，子目录 `data\ backup\ logs\ config\`<br>· `Console`：`DataRoot = <exe 目录>`（= 现状，开发零破坏） | `Program Files` 不可写、升级会覆盖；PRD §13.8.1 ③-3/不变量 3 明确 `%ProgramData%\Kds\{data,backup,logs}` 且「路径从配置读」。服务进程工作目录是 `System32`，所有相对路径必须锚到 `DataRoot` 而不是 CWD/exe 目录。 |
| **D3** | 站点配置层 | 新增 `%ProgramData%\Kds\config\kds.json`（**升级保留**）；优先级：内置默认 → `<exe>\appsettings.json`（随包覆盖）→ `kds.json` → `KDS_*` 环境变量 → 命令行 | 「覆盖 exe + 重启服务」的升级方式不能把门店配置写进随包 `appsettings.json`（一覆盖就丢）。`Kds:DataRoot` / `Kds:RuntimeProfile` / `Kds:SiteConfigPath` 只在引导配置（appsettings/环境变量/命令行）生效，防自指。 |
| **D4** | 服务默认值随 profile 分叉 | `Service` profile：`SeedDemoOrders=false`、文件日志开、EventLog 开；`Console` profile：`SeedDemoOrders=true`、文件日志关、EventLog 关（**appsettings.json 删除 `SeedDemoOrders` 行**，由 profile 派生默认，站点/环境变量可显式覆盖） | 生产服务不能预置演示订单；开发 `dotnet run` 开箱有菜可划不变；测试构造 `KdsApiOptions`（非 `FromConfiguration`）默认 `Console`，不受影响。 |
| **D5** | 日志 | **不换 ILogger 抽象**；新增 `KdsFileLoggerProvider`（有界 `Channel` + 单写线程，非阻塞）+ 启动期同步 `CrashLogger`；按 PRD §13.9.1 六类目录/命名/JSON 行/滚动/保留/压缩/清理；EventLog 复用宿主服务模式默认 provider（source = `KdsMaster`，不重复注册） | 否决 Serilog：PRD 要的「六类目录 + 按本地日滚动 + 100MB 分卷 + 7 天 zip + 30 天/2048MB 清理 + crash 90 天 + 磁盘保护」它也要全部自写，还多一个第三方依赖；自研 provider 约 300 行且可控。 |
| **D6** | 异常退出 / 优雅停机 | `Program` 全包 try/catch + `AppDomain.UnhandledException` + `TaskScheduler.UnobservedTaskException` → 同步写 crash 日志 + 非零退出码；`HostOptions.ShutdownTimeout=15s`（显式）；SCM 恢复策略 `restart/5s/15s/30s`；停机顺序交给 Generic Host（Kestrel 停收 → HostedService 取消 → 释放 → 刷日志） | Outbox 投递是 at-least-once（`IdempotencyKey` 保证重投安全，`OutboxPump` 先投递后落 `Sent`），停机不强行「刷完全部批次」，避免拖过 SCM 30s 等待被硬杀；崩溃交给 SCM 自动重启。 |
| **D7** | 壳项目结构 | **一个项目 `src/Kds.App`、一个 exe、三模式**（`--mode screen`(默认) \| `admin` \| `setup`）；WPF `net10.0-windows10.0.17763.0`、`UseWPF=true`、PerMonitorV2 DPI、self-contained `win-x64`、`Microsoft.Web.WebView2`；**不引用 Kds.Api/Kds.Infrastructure/Core/Workflow** | 共享 WebView2 初始化、探活重试、选屏、单实例、profile、日志；一个产物一套升级。否决双 exe：共享代码要拆库或复制、两份启动项/升级步骤。模式行为用显式分支隔离（管理端不做任何 kiosk 拦截），并有独立验收项。 |
| **D8** | 页面加载方式 | **只走 HTTP 同源加载 Master**：`<ServerBaseUrl>/app.html`、`<ServerBaseUrl>/admin.html`；`ServerBaseUrl` 默认 `http://localhost:5000`，可改为局域网 Master 地址；不给页面传 `api` 参数 | PRD §13.8.1 ②「页面与服务同源」、⑤「不做双宿主并存/第二套接口」；`file://` 下 `location.origin` 为 `null`、SignalR/相对 `/api` 全坏、还要 CORS。否决「本地文件 + 客户端内置服务」。 |
| **D9** | 探活与重连职责 | 壳只管：**首载前等待**（原生覆盖层探 `GET <base>/app.html`，失败重试）、`NavigationCompleted` 失败重试、`ProcessFailed` 重建 WebView2。页面**加载成功后**的断线/服务重启，**完全复用 `app.html` 现有 SignalR 自动重连 + 15s 重启 Hub + 轮询兜底**，壳不主动刷新 | 已有客户端逻辑是审过的（断线期间漏的增量由 `Poll?sinceRevision` 补；整页刷新会丢当前工序/选中态并引发风暴）；壳再写一套只会双重重连。 |
| **D10** | 多屏 | **每屏一个进程**：`--mode screen --profile <name>`；profile 存 `%LOCALAPPDATA%\Kds\App\screens\<name>.json`；选屏 `--monitor <N>`（1 基，主屏第 1，其余按 `(left,top,deviceName)` 稳定排序）或 `--monitor \\.\DISPLAYn`（优先，设备名稳定）；**每 profile 独立 WebView2 UserDataFolder**（`%LOCALAPPDATA%\Kds\App\webview2\<name>`）；单实例用 `Local\Kds.App.Screen.<name>` 互斥量 | 一屏一进程：单屏 WebView2 崩溃不连坐、单屏可独立重启/升级；独立 UserDataFolder 防多屏共享 `localStorage` 把显示偏好/终端身份串了（最容易踩）。显示器枚举用 Win32 `EnumDisplayMonitors`，不引 WinForms。 |
| **D11** | 固定屏（Kiosk） | screen 模式默认：无边框全屏占目标显示器 `rcMonitor`（物理像素 `SetWindowPos`）、`Topmost`、无关闭按钮；`HwndSource` 钩子吞 `WM_SYSCOMMAND/SC_CLOSE`、`WM_CLOSE`、`Alt+F4`；WebView2 关加速键/右键菜单/DevTools；**Windows 注销/关机（`SessionEnding`）必须放行关闭**；退出靠 `Ctrl+Alt+Shift+Q` + 确认框 | 只拦 `PreviewKeyDown` 拦不住 `Alt+F4`（系统命令走 `WM_SYSCOMMAND`）；不放行 `SessionEnding` 会让关机卡住。防误触不是安全沙箱：`Win+L`/`Ctrl+Alt+Del`/`Win+D` 不在拦截范围（文档写明）。 |
| **D12** | 开机自启 | 作业屏：**当前用户 Startup 文件夹**每屏一个 `KDS 作业屏 - <profile>.lnk`（由 setup 向导创建，目标 `Kds.App.exe --mode screen --profile <name>`）；管理端只在开始菜单放快捷方式、**不**自启 | 服务在 Session 0 无法拉起/显示 UI（`CreateProcessAsUser` 需额外特权，PRD §13.8.1 ⑥ 已明确不做）；否决 HKCU Run（隐藏、现场难排查）；Startup 快捷方式可见、可检查、支持参数、按用户隔离。服务自启（SCM）+ 壳登录后自启 = 自然顺序。 |
| **D13** | 终端身份与 DeviceKey 透传 | 壳把 profile 里的 `TerminalId` / 解 DPAPI 后的 `DeviceKey` / `operator` / `poll` 作为 **query 参数** 拼到 `app.html` 上（HTML 现有契约，零改动）；`DeviceKeyProtected` 用 DPAPI `CurrentUser` 加密存 profile | `app.html` 已支持这些参数且 `deviceKey` 不落 localStorage；PRD §13.11.2 要求 Win 客户端凭据用 DPAPI 文件保存，比 localhost 的 localStorage 更稳。业务配置（角色/档口/合并）仍全在 Master `TerminalConfig`，profile 只放设备/连接身份。 |
| **D14** | 静态内核部署 | `Kds.Api.csproj` 把 `docs/ProtoType/**` 以 `Link="prototype\..."` **`CopyToPublishDirectory=PreserveNewest`**（不进 bin）；`PrototypeStaticSite` 解析顺序：`Kds:StaticRoot` → `<baseDir>\prototype`（若含 `app.html`）→ 现有向上探 `docs/ProtoType`；`/admin` 与 `/admin/` 302 → `/admin.html`（保留 query；仅宿主层，不改 HTML/端点表） | 生产包必须自带页面；开发期继续走向上探测零改动。`/admin` 别名是 PRD §13.8.1 ② 的 URL 口径，补在静态托管层最简单。 |
| **D15** | 与 `dotnet run` 共存 | 开发：不设任何新配置 → `Auto` 解析为 `Console` → 行为与今天完全一致（exe 目录 `data\kds.db`、控制台日志、演示订单）；本机已装服务占 `:5000` 时用 `KDS_Kds__Port=5080` 另起；要本地演练服务路径用 `KDS_Kds__RuntimeProfile=Service` + `KDS_Kds__DataRoot=<临时目录>`（不注册服务也能测） | 不破坏开发体验；服务/开发切换只靠环境变量/配置，不改代码分支，不给业务层加 `if (isService)`。 |

---

## 3. 接口契约（可直接贴进实现卡）

### 3.1 服务配置与路径契约

#### 3.1.1 新增/调整的配置键（`appsettings.json` / `%ProgramData%\Kds\config\kds.json` / `KDS_*` 环境变量）

| 键 | 类型/取值 | 缺省 | 说明 |
|---|---|---|---|
| `Kds:RuntimeProfile` | `Auto` \| `Service` \| `Console` | `Auto` | `Auto` = 由 SCM 拉起（`WindowsServiceHelpers.IsWindowsService()`）则 `Service`，否则 `Console`。**只在引导配置生效** |
| `Kds:DataRoot` | 绝对/相对路径 | Service：`%ProgramData%\Kds`；Console：`<exe 目录>` | 相对路径按 `<exe 目录>` 解析；**只在引导配置生效** |
| `Kds:SiteConfigPath` | 路径 | `<DataRoot>\config\kds.json` | 可选文件；不存在静默跳过；**只在引导配置生效** |
| `Kds:DatabasePath` | 绝对/相对 | `data/kds.db` | **相对路径按 `DataRoot` 解析**（Console 下 `DataRoot=<exe 目录>`，与现状一致）；绝对路径原样；`ConnectionStrings:Kds` / `Kds:ConnectionString` 仍最高优先 |
| `Kds:LogsPath` | 绝对/相对 | `<DataRoot>\logs` | 文件日志根；相对按 `DataRoot` |
| `Kds:BackupPath` | 绝对/相对 | `<DataRoot>\backup` | 备份根（本阶段留给备份卡用，契约先定） |
| `Kds:StaticRoot` | 绝对/相对 | 空 = 自动（<br>`<exe 目录>\prototype` 若含 `app.html`，否则向上探 `docs/ProtoType`） | **相对路径按 `<exe 目录>` 解析**（页面随二进制走） |
| `Kds:SeedDemoOrders` | bool | Service=`false`；Console=`true` | `appsettings.json` 删除该行；站点/环境变量可覆盖 |
| `Kds:UseWindowsService` | bool | `true` | 既有键保留：`true` 时注册 `UseWindowsService`（非 SCM 下 no-op）；测试直构造传 `false` |
| `Kds:ShutdownTimeoutSeconds` | int 1..120 | `15` | 映射 `HostOptions.ShutdownTimeout`；必须 < SCM 默认 30s |
| `Kds:Logging:FileEnabled` | bool | Service=`true`；Console=`false` | 文件日志开关 |
| `Kds:Logging:EventLogEnabled` | bool | Service=`true`；Console=`false` | EventLog 开关（服务模式下宿主已有默认 EventLog provider，仅按此键决定是否移除） |
| `Kds:Logging:FileSizeLimitMb` | int | `100` | 单文件上限（超限加 `-1`、`-2`… 序号） |
| `Kds:Logging:RetentionDays` | int（最小 7） | `30` | 普通日志保留天数（按**文件名日期**判定） |
| `Kds:Logging:CompressAfterDays` | int | `7` | 超过 N 天压缩 `logs\archive\*.zip` 后删原文件 |
| `Kds:Logging:MaxTotalMb` | int | `2048` | logs 目录总容量上限，超限从最老日志开始删 |
| `Kds:Logging:CrashRetentionDays` | int | `90` | `crash\` 单独保留策略 |

> **注意**：`Kds:Logging:*` 是 KDS 自己的文件日志保留策略；日志**级别**仍由根 `Logging:LogLevel`（ASP.NET 标准配置）控制，不另造第二套级别配置。

#### 3.1.2 profile 路径派生表（必须逐项一致）

| 用途 | `Service` profile | `Console` profile |
|---|---|---|
| 根 | `C:\ProgramData\Kds` | `<exe 目录>`（如 `src\Kds.Api\bin\Debug\net10.0`） |
| 数据库缺省 | `C:\ProgramData\Kds\data\kds.db` | `<exe 目录>\data\kds.db`（= 现状） |
| 备份 | `C:\ProgramData\Kds\backup` | `<exe 目录>\backup` |
| 日志 | `C:\ProgramData\Kds\logs` | `<exe 目录>\logs`（默认不写） |
| 站点配置 | `C:\ProgramData\Kds\config\kds.json` | `<exe 目录>\config\kds.json` |
| 静态内核 | `<exe 目录>\prototype`（发布）或向上探 `docs\ProtoType`（开发） | 同左 |

#### 3.1.3 配置装载顺序（`Program` 一次构建、宿主角落一致）

1. 引导配置：`<exe 目录>\appsettings.json` → `KDS_*` 环境变量 → 命令行参数；由此解析 `RuntimeProfile` / `DataRoot` / `SiteConfigPath`。
2. 若 `SiteConfigPath` 文件存在，装载之。
3. 最终有效配置（后者覆盖前者）：**内置默认 → `appsettings.json` → `<DataRoot>\config\kds.json` → `KDS_*` 环境变量 → 命令行**。
4. `KdsApiHost.Build(KdsApiOptions options, IConfiguration? configuration = null)`：`Program` 传入第 3 步的有效配置，宿主在默认配置源之后 `AddConfiguration(configuration)`；**现有 `Build(options)` 单参重载保留**（测试不受影响）。
5. `Kds:StoreId`、`Kds:Port`、`Kds:Provider`、`Kds:ConnectionString`、`PosReceipts:*` 等全部沿用同一装载链（含 `KDS_` 前缀）。

#### 3.1.4 站点配置模板（部署时写入 `%ProgramData%\Kds\config\kds.json`）

```json
{
  "Kds": {
    "StoreId": "<POS 门店编号，如 123>",
    "Provider": "Sqlite",
    "Port": 5000,
    "SeedDemoOrders": false,
    "ServeStaticFiles": true,
    "StaticRoot": ""
  }
}
```

> 不写 `DataRoot` / `RuntimeProfile` / `SiteConfigPath`（引导键，写在站点文件里无效）。SQL Server 连接信息走 PRD §13.10.5 的 `%ProgramData%\Kds\connection.json`（后续卡），不写进本文件。

#### 3.1.5 服务生命周期契约

- **启动**：配置 → 装配宿主（含日志 provider）→ `InitializeAsync`（建库/迁移/种子/投影）→ 记录 `ApplicationStarted`（带实际监听地址，`KdsApiHost.GetAddresses`）→ `RunAsync()`。
- **失败**：任一步抛出 → `CrashLogger.Write(phase, ex)` 同步追加 `crash\kds-crash-yyyyMMdd.log` → EventLog（若可用）→ 非零退出码（`1`）；不吞异常、不留半启动进程。
- **优雅停机**（`sc.exe stop`）：`ApplicationStopping` 记日志 → Kestrel 停收新请求（SignalR 断开，屏端自动重连）→ `OutboxPumpService` / `HeartbeatHostedService` 收到 `stoppingToken` 取消 → `ApplicationStopped` 记日志 → 日志 provider Dispose 冲刷（上限 2s）→ 退出码 `0`；在 `ShutdownTimeoutSeconds` 内必须结束。
- **崩溃恢复**：`sc.exe failure KdsMaster reset= 86400 actions= restart/5000/restart/15000/restart/30000`；非零退出 SCM 5s 后重启。
- **进程级兜底**：`AppDomain.CurrentDomain.UnhandledException`、`TaskScheduler.UnobservedTaskException` 写 crash 日志（后者 `SetObserved()`）；后台 `BackgroundService` 单轮异常各自捕获（`OutboxPumpService` / `HeartbeatHostedService` 已如此），不得把宿主带下去。

### 3.2 日志落盘契约（PRD §13.9.1）

**目录与文件**（`<LogsRoot>` = `Kds:LogsPath`）：

| 类别 | 相对路径 | 触发来源 | 保留 |
|---|---|---|---|
| `app` | `app\kds-app-yyyyMMdd.log` | 未匹配其它类别的全部 `Kds.*` / `Microsoft.*` 日志 | `RetentionDays`（30，≥7） |
| `crash` | `crash\kds-crash-yyyyMMdd.log` | 启动失败、未处理异常、进程退出前致命错误（**同步直写，不走 Channel**） | `CrashRetentionDays`（90） |
| `http` | `http\kds-http-yyyyMMdd.log` | 保留：类别前缀 `Kds.Api.Http`（本阶段可不接；目录预建） | 30 |
| `print` | `print\kds-print-yyyyMMdd.log` | 保留：类别前缀 `Kds.Printing` | 30 |
| `db` | `db\kds-db-yyyyMMdd.log` | 保留：类别前缀 `Kds.Infrastructure.Sql`（慢查询 > `SlowQueryThresholdMs`） | 30 |
| `archive` | `archive\kds-<cat>-yyyyMMdd.zip` | 超过 `CompressAfterDays`（7）的日志压缩归档 | 随总容量/保留清理 |

- **命名**：`kds-<cat>-yyyyMMdd.log`，日期取**本地时区**（`TimeZoneInfo.Local`），**不取 UTC**；单文件超过 `FileSizeLimitMb`（100MB）时当前日期续号 `kds-app-yyyyMMdd-1.log`、`-2.log`…；跨日不重启进程，按**每条日志的时间戳**决定写哪个文件。
- **编码/换行**：UTF-8 无 BOM，`\n` 换行，单行一条 JSON，不 pretty-print。
- **行格式**（字段名与值固定）：

```json
{"ts":"2026-12-16T12:03:15.123+08:00","lvl":"Info","cat":"Kds.Api.Services.LineCommandService","msg":"...","traceId":"...","ex":"..."}
```

| 字段 | 必填 | 说明 |
|---|---|---|
| `ts` | 是 | ISO 8601 本地时间带偏移，毫秒精度（`yyyy-MM-ddTHH:mm:ss.fffzzz`） |
| `lvl` | 是 | `Trace` \| `Debug` \| `Info` \| `Warn` \| `Error` \| `Critical`（PRD 例用 `Info`/`Warn`，缩写固定） |
| `cat` | 是 | `ILogger` 类别全名 |
| `msg` | 是 | 渲染后的消息（不输出未展开的 `{Placeholder}`） |
| `traceId` | 否 | 有 `TraceId` 作用域/活动时写；无则省略（不写 `null`） |
| `ex` | 否 | 异常 `ToString()`，**截断到 8 KB**；`AggregateException` 展开 |
| `attrs` | 否 | 结构化状态键值对象（仅非敏感字段）；无则省略 |

- **写入模型**：`ILoggerProvider` 把 `LogRecord` 非阻塞写入有界 `Channel`（容量 8192）；后台单线程写文件；队列满时丢弃并计数（每写满 N 次补记一条 `Warn`「file log dropped N entries」）；**任何日志路径异常（目录不可写、磁盘满、IO 失败）都不得向业务调用方抛出**。`Dispose` 最多等 2s 冲刷。
- **级别**：沿用根 `Logging:LogLevel`（`appsettings.json` 现状：Default=Information、Microsoft.AspNetCore=Warning、EF DbCommand=Warning）；Debug 临时开启走配置，PRD 的「24h 自动回落」属后续日志卡，本阶段不实现自动回落（见 §7 U8）。
- **脱敏红线**：不记录密码、Token、`DeviceKey`、`HqStoreToken`、连接串、POS 报文正文；`attrs` 中键名匹配 `(?i)(password|pwd|token|secret|apikey|connectionstring|devicekey|authorization)` 的值一律替换为 `***`。
- **EventLog**：服务模式写 Windows `Application` 日志，source=`KdsMaster`（由 `UseWindowsService(ServiceName=KdsMaster)` 设定；宿主默认在 Windows 服务模式下注册 EventLog provider，实现时确认只存在一个该 source 的 provider，若默认未注册才显式 `AddEventLog`，**不重复注册**）；安装脚本预先创建同名 source（避免服务账户无权限建源）。
- **CrashLogger 独立于 `Kds:Logging:FileEnabled`**：无论 profile 或开关如何，启动期致命错误/未处理异常都同步写 `crash\`（Service → `%ProgramData%\Kds\logs\crash`，Console → `<exe>\logs\crash`）；失败则退 EventLog，再失败静默，绝不二次抛出。
- **清理**（后台维护任务，进程启动后执行一次 + 每 6h 一次，按**文件名日期**不按 mtime）：
  1. 超 `CompressAfterDays` 且未压缩的普通日志 → `Zip` 到 `archive\`，成功后删原文件；
  2. 超 `RetentionDays` 的普通日志/归档、超 `CrashRetentionDays` 的 crash 日志 → 整文件删除；
  3. 目录总大小超 `MaxTotalMb` → 按最老文件名起删（**永不删数据库/备份**）；
  4. 可用磁盘 < 5% → 仅写 `Error`/`Critical`（`Warn` 及以下丢弃）。
- **本阶段落地范围**：`app` + `crash` 两类实际写入；`http/print/db/archive` 目录预建并支持类别路由，对应业务日志由各自功能卡接入。

**源码落点（建议）**：`src/Kds.Api/Hosting/KdsFileLogger.cs`（Provider/Options/Writer/Sink）、`src/Kds.Api/Hosting/CrashLogger.cs`、`src/Kds.Api/Hosting/KdsRuntimeProfile.cs`（profile + 路径派生）。装配在 `KdsApiHost.Build`（`builder.Logging.AddProvider(...)`，仅 `FileEnabled` 为真时）；测试宿主（Console/FileEnabled=false）不产生文件。

### 3.3 `Kds.App.exe` 命令行契约

```
Kds.App.exe [--mode screen|admin|setup] [--profile <name>] [--monitor <N|deviceName>]
            [--server <http(s)://host:port>] [--terminal <guid>] [--windowed] [--devtools]
```

| 参数 | 取值 | 缺省 | 语义 |
|---|---|---|---|
| `--mode` | `screen` \| `admin` \| `setup` | `screen` | screen=作业屏 kiosk；admin=管理端普通窗口；setup=屏配置向导（原生 WPF） |
| `--profile` | `[a-z0-9][a-z0-9-]{0,31}` | `screen-1`（screen 模式） | 屏 profile 名；文件 `screens\<profile>.json`；admin/setup 不需要（setup 可带以预填） |
| `--monitor` | `1..N`（1 基）或 `\\.\DISPLAYn` | 取 profile | 仅 screen：覆盖 profile 的选屏；设备名优先、序号按 §3.4 排序 |
| `--server` | 绝对 `http://` 或 `https://`，无路径/query/fragment/userinfo | 取 profile，否则 `http://localhost:5000` | 仅本次运行覆盖，不写回 profile |
| `--terminal` | GUID | 取 profile | 仅本次运行覆盖 TerminalId |
| `--windowed` | flag | 关 | 仅 screen：不全屏、不 Topmost、不拦 Alt+F4（调试/远程桌面用） |
| `--devtools` | flag | 关 | 打开 WebView2 DevTools 与浏览器加速键（排障用） |

**退出码**：

| 码 | 含义 |
|---|---|
| `0` | 正常退出（admin 窗口关闭；screen 经解锁确认退出；单实例唤起已有窗口后退出） |
| `1` | 未预期的致命错误（未处理异常、配置读取失败等；写 shell 日志 + 错误框） |
| `2` | 命令行参数非法（未知 mode、profile 名不合法、server URL 非法、monitor 格式非法）；stderr/错误框说明 |
| `3` | WebView2 Runtime 缺失或初始化失败（错误框给安装指引；不静默闪退） |

**模式细则**：

- **screen**：
  - 窗口：`WindowStyle=None`、`ResizeMode=NoResize`、无边框、标题栏/关闭按钮不存在；用 Win32 `SetWindowPos` 把窗口放到目标显示器 `rcMonitor`（物理像素，不使用 work area/Taskbar 让位）；`Topmost=true`；`ShowInTaskbar=false`。
  - 拦截：`HwndSource.AddHook` 吞 `WM_SYSCOMMAND` 的 `SC_CLOSE`、吞 `WM_CLOSE`；`Window.PreviewKeyDown` 吞 `Alt+F4`；`Closing` 事件在 `_exitRequested==false` 时 `Cancel=true`。`Application.SessionEnding`（注销/关机）与 `WM_QUERYENDSESSION` → 置 `_exitRequested=true` 放行。
  - WebView2：`AreDefaultContextMenusEnabled=false`、`AreDevToolsEnabled=--devtools`、`AreBrowserAcceleratorKeysEnabled=--devtools`、`IsZoomControlEnabled=false`、`IsStatusBarEnabled=false`、`IsBuiltInErrorPageEnabled=false`；`NavigationStarting` 仅允许 `ServerBaseUrl` 同源（`http`/`https` 与 `about:blank`），其它取消并记日志；`NewWindowRequested` 一律 `Handled=true`（同源则当前窗口导航，外链丢弃）。
  - 等待层：原生 WPF 覆盖层（不依赖 WebView）显示「正在连接 KDS 服务 `<ServerBaseUrl>`…」+ 最近一次错误；用 `HttpClient`（超时 2s）`GET <ServerBaseUrl>/app.html`，**2xx 才导航**；重试间隔 1s × 10 次后 3s，无限重试；用户可点「打开配置向导」（启动 `--mode setup`）。`NavigationCompleted.IsSuccess=false` → 回等待层并显示 HTTP/WebView2 错误；HTTP 404 时提示「服务未启用页面托管（检查 Kds:ServeStaticFiles 与 prototype 目录）」。
  - 加载成功后不再主动刷新页面；仅 `CoreWebView2.ProcessFailed` 时重建 WebView2 并重新导航（1s 后；60s 内超过 3 次退避 5s）。
  - 解锁：`Ctrl+Alt+Shift+Q`（全局于窗口）→ 模态确认框「退出作业屏？[确认退出] [取消]」→ 确认则 `_exitRequested=true` 关闭，退出码 0。取消/未触发时不显示任何常驻退出入口。
  - 单实例：`Local\Kds.App.Screen.<profile>` 互斥量已存在 → 触发 `Local\Kds.App.Screen.<profile>.Activate` 事件（已有实例置前/恢复焦点）→ 退出码 0。
  - 显示器丢失/变化：`WM_DISPLAYCHANGE` → 重新解析目标屏；目标不存在时隐藏 WebView、在**主屏**显示原生覆盖层「显示器 `<目标>` 未连接，等待恢复…」并持续重试；目标恢复后移回并重新导航（若 WebView 已加载则仅重新定位窗口，不刷新页面）。
- **admin**：普通 WPF 窗口（默认 1440×900，最小 1024×720，居中）；标题 `KDS 管理端 — <ServerBaseUrl>`；允许关闭/最大化/F5；不做 kiosk 拦截；加载 `<ServerBaseUrl>/admin.html`；同样走等待层重试；单实例 `Local\Kds.App.Admin`（第二实例唤起已有窗口后退出 0）。
- **setup**：原生 WPF 向导窗口（不加载 WebView2），见 §3.7。

### 3.4 屏 profile 契约

**路径**：`%LOCALAPPDATA%\Kds\App\screens\<profile>.json`（每用户；向导以将来登录作业屏的 Windows 用户运行）。
**编码**：UTF-8 无 BOM，JSON PascalCase，2 空格缩进；写入用临时文件 + `File.Move(temp, target, overwrite:true)` 原子替换。

```json
{
  "SchemaVersion": 1,
  "Profile": "screen-1",
  "ServerBaseUrl": "http://localhost:5000",
  "MonitorDeviceName": "\\\\.\\DISPLAY1",
  "MonitorIndex": 1,
  "Fullscreen": true,
  "Kiosk": true,
  "TerminalId": "2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a",
  "DeviceKeyProtected": "",
  "Operator": "",
  "PollMilliseconds": null
}
```

| 字段 | 类型 | 必填 | 校验/缺省 |
|---|---|:--:|---|
| `SchemaVersion` | int | 是 | 必须 = `1`；未知版本拒绝加载（走损坏流程） |
| `Profile` | string | 是 | 与文件名一致，`[a-z0-9][a-z0-9-]{0,31}` |
| `ServerBaseUrl` | string | 是 | 绝对 `http`/`https`，无路径/query/fragment/userinfo；末尾 `/` 去掉；缺省 `http://localhost:5000` |
| `MonitorDeviceName` | string | 否 | 形如 `\\.\DISPLAY1`；非空时优先于 `MonitorIndex` |
| `MonitorIndex` | int | 否 | 1 基；仅 `MonitorDeviceName` 为空时使用；缺省 1（主屏） |
| `Fullscreen` | bool | 否 | 缺省 `true`（仅 screen） |
| `Kiosk` | bool | 否 | 缺省 `true`（仅 screen）；`false` 等价 `--windowed` 的窗口行为（仍加载 app.html） |
| `TerminalId` | string | 否 | 空则不出现在 URL；非空必须为 GUID 格式（ `Guid.TryParse`） |
| `DeviceKeyProtected` | string | 否 | DPAPI `CurrentUser` 加密后的 Base64；运行期 `ProtectedData.Unprotect`；解密失败按空处理并记 shell 日志（不崩） |
| `Operator` | string | 否 | 空则不传 |
| `PollMilliseconds` | int? | 否 | `null` 或 1500..60000（超出按 1500/60000 夹取）；映射 `?poll=` |

**profile 损坏/缺失**：

- 缺失（screen 模式）：直接进入 `setup` 向导（窗口化）并预填 `--profile`；向导保存后按「保存并启动」进入 screen。
- JSON 语法错误 / 字段非法：原生错误框（显示文件路径与原因）+ 按钮「打开配置向导」「重试」「退出」；不静默把屏跑错配置。

**显示器枚举与排序**（`EnumDisplayMonitors` + `GetMonitorInfo`）：

1. 顺序：**主屏（`MONITORINFOF_PRIMARY`）为第 1**；其余按 `(rcMonitor.left, rcMonitor.top, szDevice ordinal)` 升序编号 2..N。
2. `--monitor` 解析：若形如 `\\.\DISPLAYn`（不区分大小写）→ 精确匹配 `szDevice`；若是纯整数 → 取排序后第 N 个（越界视为「不存在」）。
3. 运行时解析优先级：`--monitor` → profile `MonitorDeviceName` → profile `MonitorIndex` → 主屏。
4. 显式目标不存在 → 不静默降级到主屏继续跑，而是主屏显示等待覆盖层（见 §3.3 screen 显示器丢失处理）；仅在「profile 完全没指定」时才用主屏。

### 3.5 URL 契约（壳 ↔ 页面）

| 模式 | URL | 说明 |
|---|---|---|
| screen | `<ServerBaseUrl>/app.html` + `?` + 按序拼接的非空参数 | 参数顺序固定：`terminal`、`deviceKey`、`operator`、`poll` |
| admin | `<ServerBaseUrl>/admin.html` | 不带参数 |
| 探活 | `GET <ServerBaseUrl>/app.html`（不带 query） | 2xx 即认为可加载 |

- 追加参数：`terminal=<Uri.EscapeDataString(TerminalId)>`、`deviceKey=<Uri.EscapeDataString(明文)>`、`operator=<Uri.EscapeDataString(Operator)>`、`poll=<毫秒>`；不传空值；**不传 `api`**（HTTP 加载即同源，`app.html` 的 `KDS_API.base=''` 走同源请求）。
- 日志/错误框/对话框里 URL 的 `deviceKey` 值必须打码为 `***`。
- `ServerBaseUrl` 非法（非 http/https、含路径/凭据）在 setup 向导与 CLI 解析处均拒绝。

### 3.6 服务注册与操作系统契约

**服务标识**：

| 项 | 值 |
|---|---|
| 服务名 | `KdsMaster`（`KdsApiHost.ServiceName`） |
| 显示名 | `KDS Master` |
| 描述 | `KDS 厨房显示系统 Master 服务` |
| 可执行文件 | `<InstallRoot>\service\Kds.Api.exe` |
| 启动类型 | `auto`（PRD §13.8.1：随系统启动、登录前即可运行） |
| 恢复策略 | `reset= 86400 actions= restart/5000/restart/15000/restart/30000`；`failureflag 1` |
| 监听 | Kestrel `0.0.0.0:<Kds:Port>`（默认 `5000`，HTTP；不引 IIS / 不做 URLACL） |
| 运行账户（推荐基线，待实测 U2） | 虚拟账户 `NT SERVICE\KdsMaster`；目录 ACL：`icacls "%ProgramData%\Kds" /grant "NT SERVICE\KdsMaster:(OI)(CI)F" /T`；`<InstallRoot>` 给 `Users:(OI)(CI)RX` |
| EventLog source | `KdsMaster`（安装时预建，`Application` 日志） |
| 防火墙 | 入站 TCP `5000` 放行（`profile=domain,private`），规则名 `KDS Master (TCP 5000)` |

**安装（管理员，PowerShell 示例；`sc.exe` 的 `=` 后必须有空格）**：

```powershell
$root = 'C:\Program Files\Kds'
New-Item -ItemType Directory -Force "$root\tools" | Out-Null
New-Item -ItemType Directory -Force 'C:\ProgramData\Kds\data','C:\ProgramData\Kds\backup','C:\ProgramData\Kds\logs','C:\ProgramData\Kds\config' | Out-Null
New-EventLog -LogName Application -Source KdsMaster -ErrorAction SilentlyContinue
netsh advfirewall firewall add rule name="KDS Master (TCP 5000)" dir=in action=allow protocol=TCP localport=5000 profile=domain,private | Out-Null
# 先建服务（虚拟账户随服务创建才可被 icacls 解析），再授目录 ACL，最后启动
sc.exe create KdsMaster binPath= '"C:\Program Files\Kds\service\Kds.Api.exe"' obj= 'NT SERVICE\KdsMaster' start= auto DisplayName= 'KDS Master'
sc.exe description KdsMaster 'KDS 厨房显示系统 Master 服务'
icacls 'C:\ProgramData\Kds' /grant 'NT SERVICE\KdsMaster:(OI)(CI)F' /T | Out-Null
sc.exe failure KdsMaster reset= 86400 actions= restart/5000/restart/15000/restart/30000
sc.exe failureflag KdsMaster 1
sc.exe start KdsMaster
```

> 顺序要点：`NT SERVICE\KdsMaster` 虚拟账户必须先 `sc create`（服务存在）再 `icacls`，否则账户名无法解析。`sc.exe` 对虚拟账户不接受时退回默认账户（省略 `obj=`，即 LocalSystem）并在实测记录里写明原因与最小权限等价措施；最终三选一结论属 PRD §13.8.1 ③-3 的验收项（见 §7 U2）。

**停止/启动/卸载**：

```powershell
sc.exe stop KdsMaster        # 轮询 sc query 至 STOPPED，最多 30s；超时视为失败，不 taskkill
sc.exe start KdsMaster       # 轮询 RUNNING + HTTP 探活（GET /app.html 200），最多 60s
sc.exe delete KdsMaster      # 卸载服务（先 stop）
```

**端口预检**：安装/启动前检查 `:5000` 是否被占（`Get-NetTCPConnection -LocalPort 5000 -State Listen`）；被占则报占用 PID/进程名并中止，不静默改端口。改端口只能改站点配置 `Kds:Port` 后重启服务。

### 3.7 屏配置向导（`--mode setup`）契约

| 项 | 契约 |
|---|---|
| 承载 | 原生 WPF 窗口（无 WebView2、无管理员权限要求、不写 `%ProgramData%`/数据库） |
| 字段 1 配置名 | `Profile`，默认取下一个空闲 `screen-N`；校验 `[a-z0-9][a-z0-9-]{0,31}` |
| 字段 2 Master 地址 | `ServerBaseUrl`，默认 `http://localhost:5000`；校验按 §3.5 |
| 字段 3 显示器 | 下拉列出 §3.4 排序后的显示器：`1 · 主屏 · \\.\DISPLAY1 · 1920×1080`；带「刷新」按钮；保存为 `MonitorDeviceName` + `MonitorIndex` |
| 字段 4 作业屏终端 | 「读取终端列表」→ `GET <ServerBaseUrl>/api/Admin/terminals`（3s 超时）；成功显示 `TerminalCode · TerminalName`（值 = `Uid`）；失败则允许手工粘贴 GUID。不要求登录（当前 API 未鉴权，见 §7 U4） |
| 字段 5 DeviceKey | 可选 PasswordBox；说明「该终端在 Master 配了 DeviceKey 时必填」；保存前 `ProtectedData.Protect(CurrentUser)` |
| 字段 6 开机自启 | 复选框，默认勾选；勾选=创建/更新 Startup `.lnk`，取消=删除同名快捷方式 |
| 按钮 | 「测试连接」（`GET <base>/app.html` 200 且 `GET /api/Admin/terminals` 返回 `ErrorCode=="OK"`，显示终端数/错误）、「保存并启动」（写 profile → 写/删快捷方式 → 以 `--mode screen --profile <name>` 启动新进程 → 关闭向导）、「取消」 |
| 快捷方式 | `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\KDS 作业屏 - <profile>.lnk`；目标 = `Kds.App.exe`，参数 = `--mode screen --profile <profile>`，工作目录 = `Kds.App.exe` 所在目录；用 `IShellLinkW`（或 WScript.Shell COM）创建，**不用 `.bat`/`.cmd`**（登录闪黑框） |
| 输出 | profile 原子落盘；Startup 快捷方式；不写任何业务配置（业务配置在 Master `TerminalConfig`） |

### 3.8 目录布局与发布契约

**发布产物（`dotnet publish src/Kds.Api -c Release -r win-x64 --self-contained true -o artifacts/service`、`dotnet publish src/Kds.App -c Release -r win-x64 --self-contained true -o artifacts/client`）**：

```
<InstallRoot>\                         （默认 C:\Program Files\Kds）
├─ service\
│   ├─ Kds.Api.exe + *.dll + appsettings.json
│   ├─ schema\{inbound.schema.json, common.schema.json}
│   └─ prototype\{app.html, admin.html, index.html, css\, js\, wireframe\}   ← 来自 docs/ProtoType，publish 时复制
├─ client\
│   ├─ Kds.App.exe + *.dll + WebView2Loader.dll
│   └─ （无业务页面、无服务端文件、无数据库依赖）
└─ tools\
    ├─ install-service.ps1 / uninstall-service.ps1 / upgrade.ps1
    └─ MicrosoftEdgeWebView2RuntimeInstallerX64.exe（可选，离线介质）

%ProgramData%\Kds\                     （Service profile 数据根）
├─ data\kds.db  （+ .db-wal / .db-shm）
├─ backup\
├─ logs\{app\, http\, print\, db\, crash\, archive\}
├─ config\kds.json                     （站点配置，升级保留）
└─ connection.json                     （PRD §13.10.5，后续卡）

%LOCALAPPDATA%\Kds\App\               （壳，每用户）
├─ screens\<profile>.json              （屏 profile）
├─ webview2\<profile>\                 （每 profile 独立 WebView2 UserDataFolder）
└─ logs\kds-shell-yyyyMMdd.log         （壳自身启动/错误日志，保留 7 天）
```

**发布相关工程约定**：

- `Kds.Api.csproj` 增加 `<Content Include="..\..\docs\ProtoType\**\*" Link="prototype\%(RecursiveDir)%(Filename)%(Extension)" CopyToPublishDirectory="PreserveNewest" />`（不设 `CopyToOutputDirectory`，开发期仍走向上探测）。
- `Kds.App.csproj`：`TargetFramework=net10.0-windows10.0.17763.0`、`UseWPF=true`、`Nullable=enable`、`ImplicitUsings=enable`、`TreatWarningsAsErrors=true`、`ApplicationManifest` 声明 Win10 `supportedOS` + `PerMonitorV2` DPI；`PackageReference Microsoft.Web.WebView2`（实施时锁 1.0.x 最新稳定版）；**不引** Kds.Api/Infrastructure/Core/Workflow，不引 WinForms。
- `Kds.sln` 用 `dotnet sln add --solution-folder src` 挂 `Kds.App`；新增测试项目按需（建议 `tests/Kds.App.Tests`，纯逻辑单测：CLI 解析/profile 校验/URL 拼接/显示器排序/日志脱敏）。

### 3.9 升级契约

**升级步骤（`tools\upgrade.ps1 -Package <新包目录>`，管理员）**：

1. 预检：新包目录存在 `service\Kds.Api.exe`、`client\Kds.App.exe`；端口/磁盘检查；记录当前版本清单（`<InstallRoot>\VERSION.txt`，内容 `git commit + 构建时间`）。
2. 停服务：`sc.exe stop KdsMaster` → 轮询至 `STOPPED`（≤30s）；失败则**中止升级**（不动文件）。
3. 备份：把 `%ProgramData%\Kds\data\` 整目录复制到 `%ProgramData%\Kds\backup\pre-upgrade-yyyyMMdd-HHmmss\`（停写状态下复制，含 `-wal`/`-shm`）；保留最近 5 份。
4. 结束运行中的壳：`Get-Process Kds.App -ErrorAction SilentlyContinue | Stop-Process`（先记下将重启的 profile 列表 = `%LOCALAPPDATA%\Kds\App\screens\*.json` 的 `Profile`）；**不覆盖** `%LOCALAPPDATA%\Kds\App\` 与 `%ProgramData%\Kds\config\kds.json`。
5. 替换二进制：`service\` 覆盖（`appsettings.json` 属随包文件：先把现场旧文件备份为 `appsettings.json.bak-<时间戳>`，再以新包版本覆盖；**现场差异一律放 `%ProgramData%\Kds\config\kds.json`，不靠改 appsettings.json**）；`client\` 覆盖；更新 `VERSION.txt`。
6. 启服务：`sc.exe start KdsMaster` → 轮询 `RUNNING` + `GET http://127.0.0.1:<Port>/app.html` 200（≤60s）。
7. 重启作业屏：对每个存在的 profile 启动 `Kds.App.exe --mode screen --profile <name>`（shell 自身等待层会处理服务尚未完全 ready 的窗口）；管理端不自动重启。
8. 失败回滚：若第 6 步超时/失败 → `sc.exe stop` → 还原第 3 步 DB 备份与上一版 `service\`（包内保留 `service.prev\`）→ 启旧服务 → 记录升级失败日志；回滚后须由人工确认是否继续排查。

**说明**：升级期间各屏约中断数秒（服务重启 + 壳重启），应安排非营业时段；PRD §13.10.1 的「迁移前自动备份/迁移失败自动回滚」由 `KdsDatabaseInitializer` 后续卡补，本流程用第 3 步停服备份兜底。

### 3.10 门店装机步骤（实施人员视角）

| 步 | 动作 | 验证 |
|:--:|---|---|
| 0 | 前置：Win10 1809+/Win11 x64（Master 建议 Win10 LTSC 4C8G/SSD/千兆）、管理员账号、`:5000` 空闲、显卡驱动正常；安装 WebView2 Evergreen Runtime（离线介质或检查已装） | `Get-ItemProperty 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'` 有版本号 |
| 1 | 解压安装包到 `<InstallRoot>`（默认 `C:\Program Files\Kds`） | `service\Kds.Api.exe`、`client\Kds.App.exe`、`service\prototype\app.html` 存在 |
| 2 | 写 `%ProgramData%\Kds\config\kds.json`（`StoreId` = POS 门店编号、`Port`、`SeedDemoOrders=false` 等，见 §3.1.4）；SQLite 默认零操作 | 文件存在且 JSON 合法 |
| 3 | **服务注册**：运行 `tools\install-service.ps1`（目录/ACL/EventLog/防火墙/`sc create`/failure/start） | `sc.exe query KdsMaster` = `RUNNING`；`curl http://127.0.0.1:5000/app.html` = 200；`C:\ProgramData\Kds\data\kds.db` 生成；`C:\ProgramData\Kds\logs\app\kds-app-<日期>.log` 有 JSON 行 |
| 4 | **首次初始化**：按 PRD §13.8.1 ③-1 用浏览器打开向导页完成（Web 向导属另一卡）；本阶段先确认管理端能用浏览器打开 `<Master>:5000/admin.html` | 浏览器能进管理端；后续前端向导卡验收 |
| 5 | 客户端部署：把 `client\` 放到作业屏 PC 的 `<InstallRoot>\client`（Master 同机也可装）；创建开始菜单快捷方式「KDS 管理端」(`--mode admin`)、「KDS 屏配置向导」(`--mode setup`) | 双击能起窗口；管理端能加载登录页（服务端页面未托管时提示明确原因） |
| 6 | **屏配置向导**：以**将来登录该屏的 Windows 用户**运行 `Kds.App.exe --mode setup`，选显示器、填 Master 地址、选终端、勾选开机自启 → 保存并启动 | `%LOCALAPPDATA%\Kds\App\screens\screen-N.json` 生成；Startup 文件夹出现 `KDS 作业屏 - screen-N.lnk`；屏全屏显示作业屏进登录/正常界面 |
| 7 | 多屏：重复步 6，每块屏一个 profile（不同 `Monitor` + 不同终端）；重启机器验证：服务先起、登录后各屏自动亮 | 每屏一个 `Kds.App.exe` 进程；各屏终端/显示偏好互不串 |
| 8 | 留档：填实施检查表（地址：`hostname` + IPv4 + `:5000`、`StoreId`、服务账户实测结论、日志/备份路径） | 现场签收 |

> Windows 用户注意：Startup 快捷方式在**运行向导的那个用户**名下；若装机用管理员账号跑向导、日常用 kiosk 账号登录，快捷方式不会生效——必须切换到作业屏账号运行向导（或手工把快捷方式复制到该用户 Startup）。

---

## 4. 边界用例表（★ = 最容易实现跑偏）

| # | 场景 / 输入 | 期望行为 | 易跑偏点 |
|:--:|---|---|---|
| E1 ★ | **SCM 拉起服务**（工作目录 = `C:\Windows\System32`） | `RuntimeProfile` 解析为 `Service`；DB=`%ProgramData%\Kds\data\kds.db`、日志=`%ProgramData%\Kds\logs\app\...`；`prototype` 从 exe 目录找到；不依赖 CWD | 用 CWD 或相对路径拼路径 → 写到 System32 或写不进去；`AppContext.BaseDirectory` 仍可作 exe 目录 |
| E2 ★ | **`dotnet run` 开发（控制台）** | `Auto` → `Console`：DB 仍在 `<exe>\data\kds.db`、控制台日志、演示订单默认开、不建 ProgramData、不注册服务依赖；现有测试全绿 | 把开发路径或默认种子改成服务值 → 破坏开发体验/既有测试 |
| E3 ★ | 服务首启，`%ProgramData%\Kds` 不存在或服务账户无写权限 | 有权限：自动建 `data/backup/logs/config` 并正常启动；无权限：数据库/日志初始化失败 → 同步 crash 日志 → EventLog → 退出码 1 → SCM 5s 后重启 | 异常被吞导致 SCM 认为服务正常但 `/app.html` 不通；日志 provider 自己抛异常把启动带崩 |
| E4 | `:5000` 被其它进程占用 | Kestrel 绑定失败 → 明确日志「端口占用」+ EventLog + 非零退出；安装脚本预检给占用 PID；不静默换端口 | `sc start` 后状态 RUNNING 但实际未监听（Kestrel 绑定失败时机晚）；不预检导致反复重启死循环 |
| E5 | `sc.exe stop KdsMaster`（优雅停机） | 15s 内停止：先停收请求（SignalR 断），再取消后台服务，写 stopped 日志，退出码 0；正在进行的一批 Outbox 若未落 `Sent`，重启后按 `IdempotencyKey` 重投 | 强行 flush 拖过 30s 被 SCM 硬杀；或忽略 stoppingToken 导致停不下来 |
| E6 | 进程被 `taskkill /F` / 未处理异常崩溃 | crash 日志有记录（若来得及）；SCM 按 failure 策略 5s 后重启；DB WAL 自行恢复；重启后 `/app.html` 200 | `AppDomain.UnhandledException` 只写日志还让进程「看似正常退出码 0」；或 crash 写路径也在 ProgramData 不可写时连环抛 |
| E7 ★ | 未处理异常/启动失败发生**在日志 provider 装配之前** | 走 `CrashLogger` 独立路径（不依赖 DI/ILogger）：Service → `%ProgramData%\Kds\logs\crash\kds-crash-yyyyMMdd.log`，Console → `<exe>\logs\crash\...`；写失败退 EventLog；再失败静默 | 依赖 `ILogger` 才写崩溃 → 启动早期崩溃永远查不到原因 |
| E8 ★ | 日志目录不可写 / 磁盘满 / 目录被删 | 所有日志调用不抛异常；丢弃并计数，后续轮次重试重建目录；磁盘 <5% 只留 Error/Critical | FileStream 写失败冒泡打崩请求；或每写一条都 `Directory.CreateDirectory` 造成性能抖动 |
| E9 ★ | 跨本地午夜 / 单文件到 100MB | 跨日不重启进程，新日志写 `kds-app-<新日期>.log`；单文件到 100MB 写 `kds-app-<日期>-1.log`，再满 `-2`；日期按本地时区；按文件名日期做清理（不看 mtime） | 用 UTC 日期或进程启动日期算文件名；用 mtime 判过期（拷贝后全乱） |
| E10 | 日志含敏感字段（`deviceKey`/token/连接串） | 日志与 UI 错误文案中均为 `***`；POS 报文正文不入日志 | 直接把完整 URL/配置对象序列化进日志 |
| E11 ★ | 服务未起，先启动作业屏壳 | 显示原生等待层（非白屏），每 1s→3s 探 `GET /app.html`；服务起来后自动导航进 `app.html`；**不崩溃、不弹崩溃框** | 直接 `Navigate` 失败后 WinForms/WPF 错误页/白屏；或反复重建窗口闪烁 |
| E12 | 页面加载成功后，**服务重启/断网 30s** | 页面顶部状态芯片转离线/重连中（`app.html` 现有逻辑）；服务恢复后 SignalR 自动重连 + `Poll?sinceRevision` 补齐漏掉的增量；壳**不**整页刷新；行数与 Revision 最终一致 | 壳做定时 `Reload` → 丢当前工序/选中态；或壳自己另连 Hub 双份连接 |
| E13 ★ | 服务恢复但页面曾停在「连接失败」splash（首载后立刻断） | 页面周期 `pollOnce → refresh` 自动恢复（`revision<0` 时退回全量），成功后 `refresh()` / `applyIncrement()` 的 `hideSplash()` 移除 splash；壳无需介入 | 只在 shell 层重试导航，忽略页面自身的 splash 恢复路径 |
| E14 ★ | 多屏同机：`screen-1` 在 DISPLAY1、`screen-2` 在 DISPLAY2，同一终端误配则另说 | 两个进程各自全屏在对应显示器；各自 `UserDataFolder` 独立 → localStorage（显示偏好/主题/语言/terminal）不串；单实例按 profile 不互踢 | 共享默认 WebView2 用户数据目录 → 两屏显示偏好/终端互相覆盖；或用全局单实例把第二块屏挡掉 |
| E15 ★ | `--monitor 3` 但机上有 2 块屏 / 指定 `\\.\DISPLAY2` 被拔掉 | 不崩溃、不静默跑到主屏冒充；主屏显示等待覆盖层说明目标显示器未连接；`WM_DISPLAYCHANGE` 后目标出现自动就位；重新插回恢复全屏 | 越界索引直接 `IndexOutOfRange`；或 fallback 到主屏导致两块屏同一终端重复显示 |
| E16 ★ | Kiosk 下 `Alt+F4` / 点任务栏关闭 / `WM_CLOSE` | 全部被吞，窗口不关、页面不丢状态 | 只处理 `PreviewKeyDown`（Alt+F4 走 `WM_SYSCOMMAND` 收不到）；或拦了 `WM_CLOSE` 导致系统关机弹「程序阻止关机」 |
| E17 | Kiosk 下 Windows 注销/关机（`SessionEnding`） | 放行关闭，进程退出，不阻止系统会话结束 | 一律 Cancel 关窗 → 关机卡死/被强杀 |
| E18 | 管理员按 `Ctrl+Alt+Shift+Q` 解锁 | 弹确认框；确认 → 退出码 0；取消 → 回全屏；不常驻可见退出按钮 | 无退出通道，现场只能任务管理器强杀；或有明显关闭按钮违反固定屏要求 |
| E19 | screen 模式下重复启动同一 profile | 第二实例检测到 `Local\Kds.App.Screen.<profile>` 互斥量 → 唤醒已有实例置前 → 退出码 0；不产生第二个窗口 | 两个进程抢同一 UserDataFolder 导致 WebView2 初始化失败或数据竞争 |
| E20 | 同一机器不同 profile 同时用同一个 TerminalId | 允许启动（服务器按 terminalId 分组成员，同终端两屏行为由业务定义）；不阻止；向导提示可能重复 | 壳自己发明终端唯一性校验，与 Master 口径冲突 |
| E21 | WebView2 Runtime 未安装 | 启动时 `GetAvailableBrowserVersionString` 失败 → 原生错误框（说明需安装 WebView2 Runtime，给出离线安装包位置）→ 退出码 3 | 直接让 WebView2 抛未处理异常闪退，现场无从排查 |
| E22 | profile JSON 损坏 / 缺字段 / `SchemaVersion` 非 1 | 原生错误框显示路径与原因 + 「打开配置向导 / 重试 / 退出」；不按默认值硬跑；启动日志记录 | 反序列化异常未捕获直接崩；或默默用默认配置把屏绑到错误终端 |
| E23 ★ | profile 不存在（首次开机快捷方式已建，但配置未完成） | 自动进入 `setup` 向导窗口（不黑屏不全屏）；保存后正常启动 screen | 直接全屏加载失败白屏，现场无处点 |
| E24 | `--server` 输入非法（`localhost:5000` 无协议 / 带路径 / 带账号密码 / 尾部斜杠） | 无协议/带路径/带凭据 → CLI 退出码 2 并给明确提示；仅尾部斜杠 → 规范化去掉后可用 | 用字符串拼接 URL 导致 `//app.html` 或 `http://host:5000/path/app.html` |
| E25 | 页面 URL 中 `terminal`/`operator` 含特殊字符或 `DeviceKey` 含 `&`/`=`/`+` | 全部 `Uri.EscapeDataString` 后拼 query；日志中 `deviceKey` 打码 | 手拼 query 不转义 → 参数截断/设备键错；把明文 deviceKey 写进错误日志 |
| E26 | 加载的页面跳转到外部地址 / 目标 `_blank` | `NavigationStarting` 非同一 origin 直接取消并记日志；`NewWindowRequested` 全部 `Handled=true`（同源当前窗口导航） | 屏被点到外部链接后离开 KDS 页面无法返回（kiosk 无地址栏） |
| E27 | `/app.html` 404（`ServeStaticFiles=false` 或发布漏 `prototype`） | 探活收到 404 → 不导航；等待层显示明确原因：「页面未托管：检查 Kds:ServeStaticFiles 与 service\prototype\app.html」 | 无限显示「正在连接」；或发布脚本漏拷页面直到现场才发现 |
| E28 | `/admin` 浏览器访问 | 302 → `/admin.html`（保留 query，如 `?theme=a&lang=en`）；`ServeStaticFiles=false` 时不注册该路由 | 只改壳加载 `/admin.html`，忘了 PRD 的 `/admin` 地址；或重定向丢 query |
| E29 | 升级时正在营业、屏已加载 | 升级脚本停止服务（屏转离线提示）→ 停壳进程 → 替换 → 起服务 → 重启壳；屏恢复后数据完整；升级前 DB 备份存在 `backup\pre-upgrade-*`；服务起不来自动回滚旧版 + 备份 DB | 直接覆盖正在运行的 exe 失败；或覆盖 `appsettings.json`/`kds.json` 丢门店配置；不备份 DB |
| E30 | 升级包漏了 `prototype` 或 `schema` | 发布校验失败（发布脚本/升级脚本预检必需文件清单），不进入替换步骤 | 服务能起但 `/app.html` 404 或入站校验器加载 schema 失败 |
| E31 | 机器重启（未登录 Windows） | 服务在登录前已 `RUNNING`（SCM Auto）；PDA/浏览器/局域网可访问；屏壳在用户登录后才出现（Startup） | 把壳当服务自启（Session 0 无桌面）；或要求未登录亮屏却未配置 Windows 自动登录（见 §7 U7） |
| E32 | 时区/语言切换、夏令时 | 日志文件名/ts 用本地时区；文件名不出现非法字符；无夏令时地区不受影响 | 用 `DateTime.Now.ToString("yyyyMMdd")` 混 UTC provider；或把时区写死 `+08:00` |
| E33 | 同机同时装服务 + 开发 `dotnet run` | 默认端口冲突：开发用 `KDS_Kds__Port=5080` 另起（Console profile，不碰 `%ProgramData%`）；或先 `sc stop` | 两个宿主写同一个 `kds.db`（SQLite 写锁/数据错乱）——Console 与 Service 默认 DB 路径不同，但若显式配同一路径须改端口/停一个 |
| E34 | 服务账户是 `NT SERVICE\KdsMaster` 但 `%ProgramData%\Kds` 未授予 ACL | 服务启动失败（DB/日志创建 `UnauthorizedAccessException`）→ crash 日志（若 crash 目录可写）→ EventLog → 退出；安装脚本必须已做 ACL，否则重装/修复 | 用 LocalSystem 跑通就以为 ACL 没问题，换最小权限账户即失败（PRD ③-3 实测要求） |
| E35 | 管理员把 `Kds:StaticRoot` 配成相对路径 | 按 `<exe 目录>` 解析（不是 CWD、不是 DataRoot）；找不到即按静态托管未找到处理，服务照常跑 | 按 DataRoot 解析导致找不到页面 |

---

## 5. 实施拆分建议（**仅依赖与文件边界，供 PM 拆卡，不在此建卡**）

| 建议卡 | 范围 | 文件边界 | 依赖 |
|---|---|---|---|
| **A. 服务宿主落地** | RuntimeProfile/路径派生、站点配置层、文件日志 Provider + CrashLogger + 保留清理、`/admin` 302、`prototype` 发布、Program 崩溃/停机处理、`Kds:SeedDemoOrders` 默认调整、新增单测 | `src/Kds.Api/Program.cs`、`KdsApiHost.cs`、`Configuration/KdsApiOptions.cs`、`Hosting/PrototypeStaticSite.cs`、`Hosting/KdsFileLogger.cs`（新）、`Hosting/CrashLogger.cs`（新）、`Hosting/KdsRuntimeProfile.cs`（新）、`Kds.Api.csproj`、`tests/Kds.Api.Tests/*HostProfile*` | 无（可先做） |
| **B. WPF/WebView2 壳 `Kds.App`** | 新项目 + 三模式 + CLI/profile/选屏/单实例/kiosk/等待层/导航守卫/向导/WP 快捷方式/壳日志；纯逻辑单测 | `src/Kds.App/**`（新）、`tests/Kds.App.Tests/**`（新）、`Kds.sln` | 依赖 A 的 URL/静态托管约定；可并行开发 |
| **C. 部署与升级脚本** | `install-service.ps1` / `uninstall-service.ps1` / `upgrade.ps1`、`kds.json` 模板、发布校验、门店装机/升级文档、Windows 原生实测记录（含服务账户三选一） | `deploy/windows/**`（新）、`docs/`（实施手册） | A + B |
| **D. 宿主健壮性补卡（可选）** | PRD §13.10.1 迁移前自动备份/失败回滚（现有 initializer 未实现）、HTTP/慢查询类别日志接入、诊断包 | `Kds.Infrastructure/Persistence/KdsDatabaseInitializer.cs` 等 | A |

> 验收门禁（每个卡都过）：`dotnet build Kds.sln -c Release` 0 警告 0 错误；`dotnet test Kds.sln -c Release` 既有全绿 + 新测；不得改 HTML 内核 / API 端点 / schema / DDL / `Kds.Core` / `Kds.Workflow` / `Kds.Infrastructure`（D 除外）。

**新增/修改单测建议（A 卡）**：

1. `RuntimeProfile_Auto_NotService_ResolvesConsole` / `Auto_IsService_ResolvesService`（用可注入判断或显式 profile，不真装服务）。
2. `DatabasePath_Relative_ResolvesAgainstDataRoot`（Service/Console 各一）、`DatabasePath_Absolute_Preserved`。
3. `StaticRoot_ResolvesPrototypeUnderBaseDir`、`StaticRoot_DevProbeStillFindsDocsProtoType`。
4. `Admin_RedirectsToAdminHtml_PreservesQuery`、`Admin_NotMappedWhenStaticDisabled`。
5. `FileLogger_WritesSingleLineJson_WithRequiredFields`、`FileLogger_RotatesByLocalDate`、`FileLogger_RollsBySizeSuffix`、`FileLogger_CleansByFilenameDate_NotMtime`、`FileLogger_NeverThrows_WhenDirectoryUnwritable`、`FileLogger_RedactsSensitiveAttrs`、`CrashLogger_WritesToCrashCategory`。
6. `KdsApp`（B 卡）：`Cli_ParsesModesAndDefaults`、`ServerUrl_NormalizationAndRejection`、`Profile_ValidatesSchemaAndFields`、`MonitorOrder_PrimaryFirstThenCoordinateOrder`、`ScreenUrl_BuildsEncodedQueryWithoutDeviceKeyLeak`。

**Windows 原生实测清单（tester，注意 WPF/WebView2 无法在 WSL 跑）**：

1. 发布两份产物；不注册服务先以 Console profile 跑 `Kds.Api.exe`，确认 DB/日志行为与旧版一致（默认不写日志文件、DB 在 exe 目录）。
2. 注册服务（LocalSystem 与虚拟账户各跑一次）→ `sc query` RUNNING → `curl /app.html` 200、`/admin` 302、`/admin.html` 200 → 数据在 `C:\ProgramData\Kds\data\kds.db`、日志有 JSON 行 → `taskkill /F` 后 5s 内自动重启 → `sc stop` 15s 内 STOPPED 且日志有 stopped。
3. 壳：单屏 kiosk、Alt+F4 无效、解锁热键可退出、`SessionEnding` 可关机；**先起壳后起服务** 显示等待层并自动进入；**服务重启** 页面自动恢复（`window.KDS_CLIENT.hub()` / Revision 核对）；两块显示器各一 profile 同时运行、各自全屏、各自显示偏好不串；同 profile 重复启动只置前。
4. 向导：以作业屏 Windows 用户运行，写 profile + Startup 快捷方式；注销重登后自动启动全屏；再次进入向导可修改并更新快捷方式。
5. 升级脚本：停服 → 备份 → 替换 → 启服 → 壳重启；人为让新服务失败验证自动回滚。
6. `dotnet test Kds.sln -c Release` 原始输出留档。

---

## 6. 影响面与不动清单

| 组件/文件 | 是否改 | 说明 |
|---|:--:|---|
| `docs/ProtoType/app.html`、`admin.html` | **0 改动** | HTML 内核零重写；壳只加载与传参 |
| `docs/ProtoType/css/**`、`js/**`（含 `signalr.min.js`、`i18n.js`） | **0 改动** | 仅随发布复制到 `service\prototype\` |
| `docs/Prd/schema/*.json`（26 事件）、`KDS-DDL-*.sql` | **0 改动** | 不改契约、不改表；无新增/修改迁移 |
| `Kds.Core`、`Kds.Workflow` | **0 改动** | 业务判定零改（本阶段不碰） |
| `Kds.Infrastructure` | **0 改动** | 持久化/实体/迁移/种子零改（迁移前备份属 D 卡） |
| Kestrel 固定端口 `:5000` / `IPAddress.Any` 绑定 | **0 改动** | 复用现有 `ConfigureKestrel` |
| 全部 REST 端点（`/api/Terminal/*`、`/api/Admin/*`、`/api/Pos/Events`）与 DTO | **0 改动** | 不新增、不改错误码；`/admin` 是静态托管重定向，不进 API 端点表 |
| SignalR `/hub/KdsHub` 及 Hub 接入闸门（`terminalId`/`deviceKey`） | **0 改动** | 壳通过 query 透传，协议不变 |
| 轮询 `GET /api/Terminal/{id}/Poll?sinceRevision=` 与 `app.html` 的 `withAutomaticReconnect` + 兜底 | **0 改动** | 断线恢复完全复用现有页面逻辑 |
| `Kds.Api/Endpoints/*`、`Services/*`、`Contracts/*`、`Snapshot/*`、`Realtime/*` | **0 改动** | 业务/服务层不动；只改宿主层文件（见下表） |
| `Kds.Api/Program.cs` | **改（宿主层）** | 配置装载/站点配置层、构建后崩溃兜底、启动/停机日志；无业务分支 |
| `Kds.Api/KdsApiHost.cs` | **改（宿主层）** | 接 `ShutdownTimeout`、日志 provider 装配、静态托管/`/admin` 注册（既有 `UseWindowsService` 调用保留） |
| `Kds.Api/Configuration/KdsApiOptions.cs` | **改（宿主层）** | 新增 RuntimeProfile/DataRoot/Logs/Backup/SiteConfig/Shutdown/Logging 选项；路径按 profile 派生；`SeedDemoOrders` 默认随 profile |
| `Kds.Api/Hosting/PrototypeStaticSite.cs` | **改（宿主层）** | 增加 `<baseDir>\prototype` 候选；`/admin`→`/admin.html` 302；不改 HTML/端点 |
| `Kds.Api/Hosting/KdsFileLogger.cs`、`CrashLogger.cs`、`KdsRuntimeProfile.cs` | **新增（宿主层）** | 日志/崩溃/路径；不引第三方包 |
| `Kds.Api/Kds.Api.csproj` | **改（构建）** | 发布时复制 `docs/ProtoType/**` → `prototype/`（不进 bin） |
| `Kds.Api/appsettings.json` | **改（配置默认）** | 删 `Kds:SeedDemoOrders`（默认随 profile）；其余键保持；新增键按缺省不写或写默认均可 |
| `src/Kds.App/**`（新项目） | **新增** | WPF+WebView2 壳：单 exe 三模式；**不引用** Core/Workflow/Infrastructure/Api，不连 DB、不写 `%ProgramData%` |
| `Kds.sln` | **改** | 挂入 `Kds.App`（及测试项目） |
| `deploy/windows/**`、`docs/` 部署手册 | **新增** | 脚本 + 模板 + 实操文档（C 卡） |
| `PRD` / `AGENTS.md` | **不改（PM 决定）** | 本卡只出设计；PRD 口径问题列在 §7，由 PM 决定是否改 00 号文件/§13.8 |

**关键不变量对照（PRD §13.8.1 ④，逐条落点）**：

1. 业务状态不驻留 UI → 壳只存 profile（连接/设备身份/kiosk），业务状态/配置全在 Master；✅
2. UI 不直连 DB、不直写数据目录 → Kds.App 无 DB 依赖、不写 `%ProgramData%`；✅
3. 路径从配置读 → `Kds:DataRoot`/`LogsPath`/`BackupPath`/`SiteConfigPath`/`StaticRoot`，服务下默认 `%ProgramData%\Kds`，不写死 `AppDomain.BaseDirectory` 作为数据路径；✅
4. 初始化判定留在服务端 → 壳不做「是否已初始化」判断，页面/服务决定；✅
5. 运维动作先有端点再有按钮 → 壳不造运维接口；备份/恢复/健康检查仍走服务端点（后续卡）；✅

---

## 7. 未决问题（需 PM / 用户拍板）

| # | 问题 | 本方案建议（未拍板前先按此做） | 影响 |
|:--:|---|---|---|
| **U1** | PRD §13.8 第 2 条写「数据库文件**随应用目录**」，与 §13.8.1 ③-3 / §13.9 的 `%ProgramData%\Kds\data` 冲突 | 按 `%ProgramData%\Kds\{data,backup,logs,config}`；请 PM 把 §13.8 第 2 条措辞改为「数据库文件位于 `%ProgramData%\Kds\data`（随服务数据目录，不随安装目录）」并记一行变更记录 | 验收口径打架；路径单测/部署检查表 |
| **U2** | 服务运行账户三选一（PRD §13.8.1 ③-3：LocalSystem / NetworkService / 专用账户 / 虚拟账户；须实测 + 最小权限清单） | 推荐 `NT SERVICE\KdsMaster` + `%ProgramData%\Kds` ACL；若样机实测发现网络打印 TCP 9100 / SQL Server Windows 认证 / 共享访问受阻，退回 LocalSystem 并记录最小权限替代 | 安装脚本默认值、实施检查表；需一台 Windows 样机实测（C 卡） |
| **U3** | 管理端 URL 口径：PRD 写 `http://<host>:5000/admin`，现有只有 `/admin.html` | 在 `PrototypeStaticSite` 增加 `/admin`、`/admin/` → 302 `/admin.html`（保留 query），不动 HTML、不动 API 端点表；壳直接加载 `/admin.html` | 浏览器/文档地址统一；PRD 与实现一致性 |
| **U4** | 鉴权/绑定端点（`POST /api/Auth/DeviceLogin`、`/api/Terminal/Bind`、`DeviceKey` 下发）尚未实现；屏配置向导选终端只能依赖**未鉴权的** `GET /api/Admin/terminals` 或手工 GUID；DeviceKey 只能人工填 | 本阶段向导按「读终端列表 + 可选手工 DeviceKey」交付；鉴权卡落地后由向导补登录/绑定流程（不改 profile 契约） | 向导可用性；若要求本阶段就带登录则依赖鉴权卡，需 PM 排期 |
| **U5** | WebView2 Runtime 安装包是否随部署介质提供离线安装器（Win10 LTSC 镜像可能未预装；离线安装器约 130MB） | 默认随实施介质提供 `MicrosoftEdgeWebView2RuntimeInstallerX64.exe`，安装脚本检测缺失即装；若现场有外网可改在线引导 | 部署包体积、装机步骤 |
| **U6** | 升级时是否允许脚本**强制结束运行中的作业屏进程并自动重启**（约 2–10 秒黑屏），还是必须人工确认/安排停业窗口 | 允许脚本自动停壳→替换→重启壳（log 记录每个 profile）；文档要求非营业时段执行 | 升级流程自动化程度；现场体验 |
| **U7** | 是否有「**未登录 Windows 也要亮屏**」的要求？（当前：服务登录前就绪；屏壳随用户登录自启；若要无人登录即亮屏需 Windows 自动登录/kiosk 账号，属 OS 层配置） | 按「用户登录后亮屏」交付；如确需未登录亮屏，另立实施项配置 Windows 自动登录（不把 UI 塞进服务 Session 0） | 装机方案、安全面（自动登录账户权限） |
| **U8** | 日志范围：本阶段是否必须把 `http`/`print`/`db` 三类业务日志与「诊断包」「Debug 24h 自动回落」一并验收，还是 `app`+`crash` 先落地、其余随对应功能卡 | 本阶段 `app`+`crash` 落盘 + 目录/路由/保留清理机制就绪；`http/print/db` 实际写入与诊断包归后续日志卡 | 阶段 8 验收清单；日志子卡拆分 |

---

*方案结束。实施按 §3 契约、§4 边界用例表、§5 拆分建议执行；如有 PRD 新拍板，以更新后的 §7 结论为准。*
