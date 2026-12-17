# 作业屏 → 管理端：权限门禁 + 登录 + 留痕（架构方案）

> **卡**：t_fbeea93e（architect 架构方案卡）· **基线**：`06ff1df`（分支 `wt/t_fbeea93e`）
> **产出**：本文件。**本卡只出方案**，不改 `src/`、`docs/Prd/`、DDL、`schema/`、`docs/ProtoType/`；实施由 PM 拆卡后按本文执行。
> **需求（用户已拍板）**：① 从作业屏跳转到管理端时**判断权限**；② 权限不足**提供登录窗口**；③ 登录成功才能进入管理端；④ 登录/访问**都要留痕**。
> **切片边界**：只做「作业屏 → 管理端的门禁 + 管理端账号登录 + 留痕」。§13.11 其余（屏账号 PIN/无感登录 §13.11.2、POS 员工同步 §13.11.11、双会话约束、改密即踢下线、在线会话页 B-15、初始化向导 §13.12）**不在本卡**。
> **真值顺序**（冲突时按此裁决）：用户拍板 4 条 → 本方案 §2 决策 → PRD §13.11 / §10.6 / §10.8.1 / §9.15 / 07 §9.15d–f → 现有代码。
> **基线实测**：`dotnet build Kds.sln -c Release` 0 警告 0 错误；`dotnet test Kds.sln -c Release` 全绿 **1239**（Core 962 / Workflow 37 / App 20 / Infrastructure 27 / Api 193）。

---

## 0. 方案摘要

1. **认证 = 账号 + 口令（PBKDF2-HMAC-SHA256，.NET 内置 `Rfc2898DeriveBytes.Pbkdf2`，默认 210,000 次）**，每账号 16 字节随机盐；`PasswordHash` 存自描述文本 `pbkdf2-sha256$<Base64(32B)>`，盐/迭代数落 `UserAccount.PasswordSalt` / `PasswordIterations` 现有列（**不加列**）。不引 Argon2id 第三方库（理由见 D1）。
2. **管理端会话 = `UserSession` 行（`SessionType="Admin"`）+ `httpOnly` 会话 Cookie `Kds.AdminSession`**（`SameSite=Lax`、`Path=/`、不设 Max-Age → 浏览器关闭即失效，对齐 PRD §13.11.1「每次浏览器新开需登录」）。服务端只存 `TokenHash`（SHA-256 hex）；**绝对上限 12 小时（`ExpiresAt`）+ 闲置 30 分钟（`LastSeenAt`，取 `StoreConfig.AdminSessionIdleMinutes`）**，滑动续期节流 30s。**不用 Bearer/localStorage**（理由见 D2）。
3. **权限判据 = 服务端算出的 `CanAccessAdmin`，不是客户端「有没有 cookie」**：`AccountType=="Admin" && Role∈{Owner,Manager,Viewer} && IsEnabled && !IsDeleted`；11 项权限矩阵在 `Kds.Core` 落成纯函数（`P01 SCREEN_BUMP` … `P11 DIAGNOSTICS_EXPORT`），`GET /api/Auth/Me` 返回 `CanAccessAdmin` + `Permissions[]`。客户端只按这个布尔分支。
4. **作业屏【管理端】入口改造**：`app.html` 里现在的 `<a href="admin.html">` 改为按钮 → 先 `GET /api/Auth/Me`：`CanAccessAdmin=true` 直接跳；否则**在作业屏上弹「管理端登录」模态窗**（账号 + 密码 + 记住账号）→ `POST /api/Auth/Login` 成功 → 跳 `admin.html`。取消则留在作业屏（不把 kiosk 甩到管理端登录页）。`admin.html` 自己也有**首屏门禁**（`/api/Auth/Me` → 401 出 B-01 登录页），直接开 `admin.html` 也绕不过去。
5. **接口级强制（本卡范围）**：新增认证/会话端点 + `/api/Admin/*` **全部非 GET 写端点**要求有效管理端会话 + 对应权限（`CONFIG_EDIT` / `VOID_SOLD_OUT_RECOVER` 等）+ CSRF 头 `X-Kds-Request: 1`。**读端点（GET /api/Admin/*）本卡保持现状不锁**（唯一未鉴权消费方 `Kds.App` 装机向导 `SetupWindow` 探活用 `GET /api/Admin/terminals`；锁读要跟向导改造一起做，见 D5 与未决 U3）。
6. **留痕 = `LoginLog` 加 1 列 `EventType`（`Login` | `AdminAccess`，默认 `Login`）**：登录成功/失败/锁定每次一行（`EventType=Login`）；每次进入管理端一行（`EventType=AdminAccess`，由 `admin.html` 过闸后调 `POST /api/Auth/AdminAccess`）。**不用 `OperationLog`**（语义是订单行操作/撤销审计，列与索引都挂在撤销查询上）。**不落明文口令**（无口令列、口令不进日志/异常/响应）。
7. **防枚举**：账号不存在 / 口令错 / 停用 / Operator 账号（口令对）/ 未设口令 / 锁定 —— 对外**一律** `401 AUTH_FAILED` + 同一文案「账号或密码错误」，差异只写内部 `LoginLog.FailReason`；锁定计数 5 次 / 15 分钟取 `StoreConfig.LoginLockoutCount/LoginLockoutMinutes`（0 = 不锁），客户端第 5 次起本地倒计时（仅提示，服务端才权威）。
8. **不回归**：测试宿主 `KdsApiTestHost` 预置一条 Owner 会话（直接写 `UserSession` 行，不跑 PBKDF2）+ `HttpClient` 默认头 `X-Kds-Request: 1` → 既有 193 条 Api 测试**一行不改**全绿；未知路由 `GET /api/Admin/does-not-exist` 仍 404（鉴权只对带策略标注的端点生效）。

---

## 1. 现状盘点（基线 `06ff1df`，均已核对源码）

| # | 现状 | 证据 |
|---|---|---|
| 1 | **三表已建**：`UserAccount`（含 `PasswordHash/PasswordSalt/PasswordIterations/MustChangePassword/FailedLoginCount/LockedUntil/LastLoginAt/AccountType/Role/IsEnabled/IsDeleted/Source/ExternalId…`）、`LoginLog`（`UserName/UserId/Success/FailReason/IpAddress/UserAgent/SessionId/OccurredAt`）、`UserSession`（`TokenHash/SessionType/TerminalId/DeviceKey/ExpiresAt/LastSeenAt/RevokedAt/RevokedReason/RotationCount/IpAddress/UserAgent/CreatedAt`） | `src/Kds.Infrastructure/Persistence/Entities/UserAccount.cs`、`LoginLog.cs`、`UserSession.cs`；`Configurations/*.cs`；`docs/Prd/KDS-DDL-SQLite.sql:783-854` |
| 2 | **种子账号**：`admin`（`AccountType=Admin`、`Role=Owner`、`PasswordHash=null`、`MustChangePassword=true`、`IsEnabled=true`）、`operator`（`AccountType=Operator`、`Role=null`、`PasswordHash=null`）；种子**不写任何口令哈希** | `src/Kds.Infrastructure/Seed/SeedData.cs:593-658` |
| 3 | `StoreConfig` 已有 `AdminSessionIdleMinutes(30)` / `LoginLockoutCount(5)` / `LoginLockoutMinutes(15)` / `PasswordMinLength(8)` / `PasswordRequireComplex(1)` / `AllowScreenPinLogin(1)` / `ScreenSessionDays(30)`；**但 `MasterSnapshot.StoreState` 投影里没有这几列**（只有撤销/超时/流转等） | `src/Kds.Infrastructure/Persistence/Entities/StoreConfig.cs:55-62`；`src/Kds.Api/Snapshot/SnapshotModels.cs:25-63` |
| 4 | **服务层全无**：无 `/api/Auth/*` 端点、无认证中间件、无 Cookie、无权限检查、无 `LoginLog` 写入、无 `LoginLogs` 查询端点；`LoginLog` / `UserSession` 在生产代码里 0 引用（仅 `PosEventService` 的 `Staff.Sync` 写 `UserAccount` 并撤销 `UserSessions`，`RevokedReason="StaffSync:Inactive"`） | `src/Kds.Api/Endpoints/*.cs`、`KdsApiHost.cs:107-152`；`Services/PosEventService.cs:3490-3645` |
| 5 | **错误码枚举缺认证三码**：`Kds.Core.Domain.Enums.ErrorCode` 现有 36 个码，**没有** `AUTH_REQUIRED` / `AUTH_FAILED` / `FORBIDDEN`；`ErrorCodeHttpStatus.Map` 默认 `_ => 409`。而 `docs/Prd/schema/common.schema.json#/$defs/ErrorCode` 的闭集**已含** `AUTH_REQUIRED` / `AUTH_FAILED` / `FORBIDDEN` | `src/Kds.Core/Domain/Enums/ErrorCode.cs`；`src/Kds.Api/Contracts/ApiContracts.cs:32-47`；`docs/Prd/schema/common.schema.json:245-272` |
| 6 | **作业屏入口**：`docs/ProtoType/app.html:1504` 顶栏右侧 `<a class="btn sm" href="admin.html…">管理端</a>` —— 一个裸链接，**零权限判断**；原型里「屏账号登录」页（`S.page==='login'`）是工号+PIN 的 A-01，纯前端假登录 | `docs/ProtoType/app.html:1503-1505, 1529-1560, 1712-1725` |
| 7 | **管理端假登录**：`admin.html` `S.authed` **默认 `true`**，`S.me='admin'`；`act('login')` 在本地 `DATA.accounts` 里比对（`pw.length<6||pw==='0000'` 即失败），**不发任何请求**；`act('logout')` 只改本地状态；启动 IIFE（`?view=terminals` 深链）直接 `S.authed=true`；`gotoView` 也默认 `authed=true` | `docs/ProtoType/admin.html:288-301, 432-437, 1298-1320, 1924-1939` |
| 8 | 管理端真实请求已有：`admFetchJson(path)` / `admSendJson(method,path,payload)`（`ADM_API` 前缀、8s 超时、`body.ErrorCode!=='OK'` 抛错），当前只用于 GET 配置/概览与 `PUT …/WindowControls`；**均不带 Cookie 语义头 / CSRF 头** | `docs/ProtoType/admin.html:1762-1793` |
| 9 | **唯一未鉴权的 `/api/Admin/*` 外部消费方**：`Kds.App` 装机向导 `SetupWindow.FetchTerminalsAsync` → `GET /api/Admin/terminals`（「测试连接」+ 终端下拉）；`AdminWindow` 探活用 `GET /admin.html`（静态页，非 API）；`WebProbe` 无 API 调用 | `src/Kds.App/Views/SetupWindow.xaml.cs:364-388`；`src/Kds.App/Core/ScreenUrl.cs:54-60` |
| 10 | **测试面**：15 个测试文件、157 处直调 `/api/Admin/*`（全部经 `KdsApiTestHost.Client` / `host.PostAsync` / `host.PutAsync`；只有 `HostProfileTests` 自建 `HttpClient` 且只打静态页）；`KdsApiTestHost` 的 `Client = new HttpClient { BaseAddress = … }`（默认 `HttpClientHandler` 带内部 CookieContainer） | `tests/Kds.Api.Tests/KdsApiTestHost.cs:86-135`；`grep -rn "api/Admin" tests/Kds.Api.Tests` |
| 11 | **PRD 规格已齐**：§13.11.1 三类访问者 / §13.11.5 三级角色+权限表 / §13.11.6 两个登录页 / §13.11.7 令牌技术约束（管理会话 = httpOnly+SameSite=Lax Cookie、写操作要求 `X-Kds-Request: 1`）/ §13.11.8 口令策略 / §10.8.1 端点清单（Login / Logout / Me / ChangePassword）；`GET /api/Admin/LoginLogs` 在 §10.8.2 | `docs/Prd/KDS-10-终端与NFR.md:1029-1220`；`docs/Prd/KDS-08-接口契约.md:589-615` |
| 12 | 原型 `docs/Prd/prototype/v2/app.html` 的登录页有「5 次失败 → 锁定态 + 15 分钟倒计时」交互范式（**仅前端计数**，无后端） | `docs/Prd/prototype/v2/app.html:1820-1890` |

**结论**：三张表把「账号 / 口令哈希 / 会话 / 登录日志」的字段都备齐了；缺的是 ① 口令哈希与验证、② 会话签发/校验/撤销、③ 权限矩阵、④ 认证端点 + 写端点强制、⑤ 两处前端门禁、⑥ 留痕写入与查询。**现有表结构够用，只给 `LoginLog` 加 1 列 `EventType`（区分登录记录与访问记录），不新造表。**

---

## 2. 关键决策（选了什么 + 为什么不选另一个）

| # | 决策 | 选型 | 理由 / 被否决方案 |
|---|---|---|---|
| **D1** | 口令哈希算法 | **PBKDF2-HMAC-SHA256**，`Rfc2898DeriveBytes.Pbkdf2(UTF8(password), salt16, iterations, SHA256, 32)`；默认迭代 **210,000**（PRD 下限 ≥100,000）；每账号 16B 随机盐（`RandomNumberGenerator.GetBytes(16)`）；比对用 `CryptographicOperations.FixedTimeEquals` | ① 前端/后端都在 .NET 10 内建库，**零第三方依赖**（仓内现只多一个 Dapper）；Argon2id 要引 `Konscious`/`Isopoh` 等包，连锁到 `.csproj`/依赖审计/离线装机（门店 LAN、可能无外网 NuGet 源）。② PRD §13.11.8 的写法是「PBKDF2-HMAC-SHA256（≥10 万次）**或** Argon2id」，两者都合规格。③ 抗 GPU 上 Argon2id 更优，但威胁模型是**局域网内厨房端点**、账号数 <100、5 次即锁 15 分钟 → PBKDF2 210k 足够，且日后要换 Argon2id 有字段可升（见下）。**否决 Argon2id 作为本切片默认**；若要 600k 只改 `PasswordHasher.DefaultIterations` 一个常量（存量哈希存了 `PasswordIterations`，验证按存储值算，不需迁移）。 |
| **D1a** | 哈希/盐/迭代数怎么落 | `PasswordHash` = **`pbkdf2-sha256$<Base64(32B)>`**（自描述前缀，58 字符 ≤256）；`PasswordSalt` = `Base64(16B)`（24 字符 ≤64）；`PasswordIterations` = int（210000）。三者任一为空 → 视为**未设口令**（不可登录，`FailReason=MustChangePassword`） | 不加列（约束：复用已有表结构）。前缀让「日后换算法/换迭代」能逐账号识别（无前缀则当 PBKDF2-SHA256 兼容旧值）；未知前缀 → 记录 `LogWarning` 并按口令错误处理（不抛 500）。盐/迭代数仍放各自列，与 PRD §9.15d 字段说明逐字对应。 |
| **D2** | 管理端会话载体 | **`httpOnly` 会话 Cookie `Kds.AdminSession`**（`Path=/; HttpOnly; SameSite=Lax`，**不设 Expires/Max-Age**，不设 `Secure`——V1 局域网 HTTP）；服务端只存 `UserSession.TokenHash = SHA256(UTF8(token))` 小写 hex（64）；token = 32 随机字节 Base64Url（43 字符） | ① PRD §13.11.7 写死管理会话载体 = `httpOnly+SameSite=Lax` Cookie、令牌不可被 JS 读取。② **作业屏 → 管理端是跨页面跳转**：Cookie 同源自动携带，跳过去即「已登录」，不需要在 URL/query 里传令牌（Bearer+localStorage 方案要处理令牌传递 = 泄漏面，否决）。③ 会话 Cookie（无 Max-Age）= 关浏览器即失效，正好对齐 §13.11.1「每次浏览器新开需登录」。④ `Secure` 不能开：Kestrel 明文 `:5000`，设了浏览器不回传。⑤ 不设 `__Host-` 前缀（同样要求 Secure）。 |
| **D3** | 会话存储与超时 | `UserSession`：`SessionType="Admin"`、`TerminalId=null`、`DeviceKey=null`、`ExpiresAt=CreatedAt+12h`（绝对上限，PRD §13.11.7 写死 12h）、`LastSeenAt`（每次通过校验且距今 ≥30s 才回写，滑动续期）、`RevokedAt/RevokedReason`、`IpAddress/UserAgent`、`RotationCount=0` | ① 会话落库而非内存 → 重启 Master 不掉登录态、撤销可审计；`UX_UserSession_TokenHash` 唯一索引 = 按哈希点查（1 次）。② 闲置超时取 `StoreConfig.AdminSessionIdleMinutes`（DB 单行查询，登录/校验低频路径，**不在红线 1 的热路径**）；**不回写 `ExpiresAt`**（绝对上限不滑动）。③ 每次请求校验 = 2 次点查（会话 by TokenHash + 账号 by PK）；角色/启停**实时读账号行**（管理员改角色/停用立即生效，不靠会话里的旧角色）。④ `LastSeenAt` 节流 30s 写一次 —— 管理端 QPS 极低，且每 30s 至多 1 条 UPDATE；不做行级锁。⑤ **否决**「把账号/会话塞进 `MasterSnapshot`」：账号是低频变更数据，不是热路径投影，加进快照会多一处重载点/一致性面。 |
| **D4** | 权限判据与检查点 | **唯一入口判据 = `CanAccessAdmin(account)`**：`AccountType=="Admin" && Role∈{Owner,Manager,Viewer} && IsEnabled && !IsDeleted`。**`Owner/Manager/Viewer` 三级都能进管理端**（Viewer 只读），**`Operator`（屏账号）与未登录 → 不进**。矩阵 11 项码见 §3.10 | ① 「作业屏点管理端点管理端 → 检查什么」的答案 = **当前请求有没有有效管理端会话 + 该账号 `CanAccessAdmin`**；服务端在 `/api/Auth/Me` 算，客户端只看 `CanAccessAdmin` 布尔。这不是「看屏上 OperatorName」——PRD §13.11.9 写死「`OperatorName` 只作标注，不得据此做权限判断」。② 不选「Role==Owner 才准进」：PRD 权限表只让 Viewer 看报表，但**让 Viewer 进管理端只读**才符合「只看报表与看板」的定位（若挡在门外，Viewer 没地方看）。③ 屏会话（§13.11.2，未落地）将来落地后**也不是**管理端入口凭据（PRD 管理端不做无感、两种会话载体不同）→ 本设计天然不冲突。 |
| **D5** | 服务端接口级强制范围 | **本卡强制**：① 新增 4 个认证端点；② `/api/Admin/*` **所有非 GET 写端点**（现有 17 个：terminals 3 + WindowControls 1 + stations 3 + tables 3 + dishes 3 + voids/soldouts/unable-to-cook/crossday-close 4；外加新增的 `GET /api/Admin/LoginLogs` 也强制，因为它是审计数据）。**本卡不锁**：其余 `GET /api/Admin/*`（terminals/stations/tables/dishes/overview） | ① 写端点不锁 = 「登录」只是页面摆设，`curl -X POST` 就能改配置（安全演戏）→ 必须锁。② 读端点的唯一未鉴权消费方是 **`Kds.App` 装机向导 `SetupWindow` 的「测试连接 + 终端下拉」**（`GET /api/Admin/terminals`，装机时**还没有任何口令**，无法登录）——锁读端点会打断装机向导，必须和「向导 Web 化 / `GET /api/Admin/Setup/*` 落地」一起做（未决 U3）。③ 测试面可控：既有写端点测试全走 `KdsApiTestHost.Client`，宿主预置会话 + 默认头即可（D11）。④ 静态页 `/app.html`、`/admin.html` 本身**不加服务端登录拦截**（HTML 壳不含数据；挡它会让 `AdminWindow`/`SetupWindow` 探活 302 变 200 失效，且 `ServeStaticFiles=false` 路径受影响）。 |
| **D6** | 留痕写入哪个表 | **`LoginLog` 加 1 列 `EventType`（`nvarchar(16)` / `TEXT`，`NOT NULL DEFAULT 'Login'`）**：`Login` = 登录尝试（成功/失败/锁定），`AdminAccess` = 进入管理端（过闸/被拒）。**否决 `OperationLog`**、**否决「不加列只记登录」** | ① `OperationLog` 的 `Action` 是闭集订单动作（`StageComplete/StageUndo/.../ConfigChange`），列与索引（`OrderId/DetailId/VersionAt/IsUndoable/BatchUid/BusinessDate`、`IX_OperationLog_Undo/Biz`）全挂在撤销与订单审计上 → 塞访问记录会污染撤销查询面且语义错位。② 不加列（只靠登录成功行 + `UserSession`）也能答「谁什么时候登过」，但**答不了**：同一会话内「从作业屏跳进管理端/新开标签页再进」的每次访问、以及「已登录但被拒进管理端」的尝试 → 不满足「访问也要留痕」。③ `LoginLog` 已有 `UserName/UserId/IpAddress/UserAgent/SessionId/OccurredAt`，正是访问记录所需字段；加 1 列默认值即可复用既有 2 个索引（按 `UserName`/`OccurredAt` 过滤照常走），**表数 29 / 索引 72 不变**。④ `RevokedReason`/`FailReason` 是 `nvarchar(32)` 字符串列，扩充闭集值**不改表**。 |
| **D7** | 登录窗口放哪 | **两处，共用一个 `POST /api/Auth/Login`**：① `app.html` 点【管理端】且无有效管理会话 → **作业屏内模态登录窗**（账号/密码/记住账号/取消）；② 直接打开 `admin.html` → **B-01 管理端登录页**（现有 `.adm-login` 版式，去掉假登录）。登录成功：弹窗场景 → `location.href='admin.html'`；B-01 场景 → 原地进入请求的视图（无则 `overview`） | ① 用户原话「权限不足**提供登录窗口**」→ 作业屏上弹窗最贴合，且**取消后仍留在作业屏**（kiosk 屏点错一下不会离开作业屏）。② **不复用 `app.html` 的 A-01 屏登录页**（`S.page==='login'`）：那是「工号 + PIN」的屏登录语义、未接 API，混用会让人以为 PIN 能进管理端（PRD §13.11.6 两个版本是分开的）。③ `admin.html` 必须有自己的门禁页 —— 直接输 URL 是最容易被绕过验收的入口。④ 同一浏览器同源共享 Cookie：在作业屏弹窗登录成功后，`admin.html` 首屏 `/api/Auth/Me` 直接 200，**不会二次登录**。 |
| **D8** | CSRF 防护 | ① Cookie `SameSite=Lax`（跨站 POST 表单不带 Cookie）；② `/api/Auth/*` 与 `/api/Admin/*` 的**所有非 GET** 必须带 `X-Kds-Request: 1`（值必须恰为 `1`），缺失/不符 → `403 FORBIDDEN` `Reason="MissingCsrfHeader"`；③ 现有开发 CORS `AllowAnyOrigin+AllowAnyHeader+AllowAnyMethod` **不带 `AllowCredentials`** → 浏览器里跨源 `credentials:'include'` 请求被拒（`ACAO: *` 与凭据不共存），别站页面拿不到管理端响应 | ① PRD §13.11.7 写死「写操作要求 `X-Kds-Request: 1` 头」。② 自定义头的价值：跨站表单/`<img>`/`<script>` 设不了自定义头，要走预检 → 被 CORS 挡。③ `RequireHeader` 对 `POST /api/Auth/Login` 也要求（防登录 CSRF：把受害者登录进攻击者账号）—— 代价是 curl/测试也要带这个头（本文全部示例已带）。④ **不改 CORS 策略**（不加 `AllowCredentials`、不收紧 origin）——动了会影响 `?api=` 跨机作业屏与既有测试。 |
| **D9** | 失败提示与锁定 | 对外**统一**：`401 AUTH_FAILED` + `ErrorMessage="账号或密码错误"` + `Reason=null`，**不区分**账号不存在/口令错/停用/Operator/未设口令/锁定（不返回锁定剩余时间）。内部 `LoginLog.FailReason` = `NoSuchUser` / `BadPassword` / `Disabled` / `NotAdmin`（新增）/ `MustChangePassword` / `LockedOut`。锁定：`FailedLoginCount` 达 `StoreConfig.LoginLockoutCount`（默认 5，**0 = 不锁**）→ `LockedUntil = now + LoginLockoutMinutes` 且 `FailedLoginCount=0`；锁定期内再试 → `LockedOut`（**不验口令**、不改计数）；锁到期后自动恢复。客户端本地计数满 5 次 → 15 分钟倒计时禁用提交（仅提示，不改服务端状态） | 防账号枚举（PRD §13.11.6「失败提示：统一」）。**否决**「返回 `LockedOut` 专用错误」：攻击者对任意用户名试 5 次，第 6 次若回「已锁定」即可判定该账号存在（慢速枚举）。客户端倒计时只是复刻 PRD 原型交互，**服务端才是权威**（刷新页面绕过倒计时也照样被锁）。计数只在口令错时 +1（停用/Operator/未设口令不算失败 → 不因配置问题把账号锁死）。 |
| **D10** | 错误码 | `Kds.Core.Domain.Enums.ErrorCode` **只增三个**：`AuthRequired`→`AUTH_REQUIRED`(401)、`AuthFailed`→`AUTH_FAILED`(401)、`Forbidden`→`FORBIDDEN`(403)；`ErrorCodeHttpStatus.Map` 显式补 3 行（默认 `_ => 409` 不会自动落到 401/403）；`ErrorCodeText.Describe` 补中文 | 码名与 `docs/Prd/schema/common.schema.json#/$defs/ErrorCode` **闭集已有**的 `AUTH_REQUIRED`/`AUTH_FAILED`/`FORBIDDEN` 逐字一致（不改 schema）。现有 `UNAUTHORIZED` 已被终端 `deviceKey`/`TerminalNotFound` 占用，不复用（语义不同、屏端与端点的错误口径会串）。枚举只增不改（红线 3）。 |
| **D11** | 怎么做到 1239 不回归 | `KdsApiTestHost.StartAsync` 在 `InitializeAsync` 之后**直接写一条 Owner `UserSession` 行**（不跑 PBKDF2，测试耗时零增加）→ 把 token 加进 `Client` 的 `CookieContainer`；`Client.DefaultRequestHeaders.Add("X-Kds-Request","1")`。新增 `CreateAnonymousClient()`（无 Cookie、无默认头、独立 CookieContainer）给认证测试用；新增 `SeedAccountAsync(...)` 用真 `PasswordHasher` 建账号 | ① 不用「配置开关关闭鉴权」：默认关闭 = 安全戏；本方案**不设开关**。② 193 条既有测试都经 `host.Client`/`host.PostAsync`/`host.PutAsync` → 宿主一处适配即可；写端点测试（Owner 会话）放行后仍走到业务校验，断言不变。③ 不预置登录调用是为了避免 193 次 PBKDF2（210k × ~100ms ≈ 20s+）拖慢套件；真登录只在新增认证测试里跑。④ 未知路由不加标注 → 404 不变（`Unknown_route_is_still_404…` 继续过）。 |
| **D12** | 不做什么（边界） | 不做：屏账号登录/PIN/无感设备令牌（§13.11.2）、`DeviceLogin`/`ScreenLogin`/`Handover`/`ChangePassword`（§10.8.1）、在线会话页/踢下线（B-15）、账号管理 CRUD（B-14）、初始化向导（§13.12）、日报/报表端点鉴权、`OperationLog` 访问记录、页内逐次翻页访问日志、HTTPS/`Secure` Cookie、登录时透明重算升级哈希 | 一条卡一件事：上面的每一项都要新端点/新页面/新测试，且大多依赖本切片先落「会话 + 权限矩阵」这一层公共底座。改密/踢下线等属 §13.11 其余（卡面已明示不在本卡）。 |

---

## 3. 接口契约（可直接贴进实现卡）

### 3.1 通用约定

| 项 | 规定 |
|---|---|
| Cookie 名 | `Kds.AdminSession`；`Set-Cookie: Kds.AdminSession=<token>; Path=/; HttpOnly; SameSite=Lax`（**无 Max-Age/Expires**）。登出：同名同属性 + `Max-Age=0` |
| CSRF 头 | `X-Kds-Request: 1` —— `/api/Auth/*` 与 `/api/Admin/*` 的**所有非 GET/HEAD/OPTIONS** 必带；缺失或值 ≠ `1` → `403 FORBIDDEN` `Reason="MissingCsrfHeader"` |
| 请求/响应 JSON | PascalCase（既有 `ConfigureHttpJsonOptions`）；成功响应必带 `"ErrorCode":"OK"`（既有约定）；失败为 `ApiError` 信封 `{ErrorCode, ErrorMessage, Reason}` |
| 新错误码 | `AUTH_REQUIRED` 401（未登录/会话失效）；`AUTH_FAILED` 401（账号或密码错误，对外唯一文案）；`FORBIDDEN` 403（无权限/无 CSRF 头） |
| 401 `Reason` 闭集 | `NotAuthenticated`（无 Cookie / token 查无）、`SessionExpired`（闲置或绝对到期）、`SessionRevoked`（`RevokedAt` 非空）、`AccountDisabled`（账号停用/软删/不存在） |
| 403 `Reason` 闭集 | `MissingCsrfHeader`、`NotAdmin`（账号非管理端可访问）、`MissingPermission:{WIRE_CODE}`（如 `MissingPermission:CONFIG_EDIT`） |
| 校验失败 | `400 VALIDATION_FAILED`（沿用框架绑定与既有口径），`Reason` 见各端点 |
| 时间 | `OccurredAt/LastLoginAt/LastSeenAt/CreatedAt/ExpiresAt/RevokedAt/LockedUntil` 一律 `clock.GetLocalNow()` **截断到秒**（复用既有 `TruncateToSeconds` 写法，对齐 AGENTS「写库统一秒级精度」） |
| 存储列名 | 既有实体/DDL 列名原样（`UserAccount`：`PasswordHash`/`PasswordSalt`/`PasswordIterations`/`FailedLoginCount`/`LockedUntil`/`LastLoginAt`/`MustChangePassword`/`IsEnabled`/`IsDeleted`；`UserSession`：`TokenHash`/`SessionType`/`ExpiresAt`/`LastSeenAt`/`RevokedAt`/`RevokedReason`/`IpAddress`/`UserAgent`/`CreatedAt`；`LoginLog`：`UserName`/`UserId`/`Success`/`FailReason`/`IpAddress`/`UserAgent`/`SessionId`/`OccurredAt` + 新增 `EventType`） |
| 日志/异常 | **任何日志、异常消息、`LoginLog`、响应体不得出现明文 `Password`**（`LoginLog` 无口令列；请求体不进文件日志） |

`LoginLog.FailReason` 闭集（`nvarchar(32)`，只增）：既有 `BadPassword` / `NoSuchUser` / `Disabled` / `LockedOut` / `MustChangePassword` + **新增 `NotAdmin`**。
`UserSession.RevokedReason` 闭集（`nvarchar(32)`，只增）：`Logout` / `IdleTimeout`（新增）/ `Expired`（新增）/ `Disabled`（新增）/ 既有 `StaffSync:Inactive`（保持原值）。
`LoginLog.EventType` 闭集：`Login`（默认）| `AdminAccess`。

### 3.2 `POST /api/Auth/Login`（管理端账号登录）

请求（必须带 `X-Kds-Request: 1`）：

```json
{ "UserName": "admin", "Password": "…" }
```

- 入参校验（先于任何账号查询）：`UserName` trim 后必填且 ≤64（空 → 400 `VALIDATION_FAILED` `Reason=UserNameRequired`，超长 → `Reason=UserNameTooLong`）；`Password` 原样（**不 trim**）必填、1..128（空 → `Reason=PasswordRequired`，超长 → `Reason=PasswordTooLong`）。
- 账号查找：`StoreId == 当前店 && !IsDeleted && UserName.ToLower() == 输入.ToLower()`（**必须 `ToLower()` 两侧比较**：SQLite 默认 `BINARY` 区分大小写、SQL Server 默认 CI 不区分 —— 不归一就会在 SQLite 下把 `ADMIN` 判成不存在。账号表极小，不走索引可接受）。命中多行（历史脏数据）→ 取 `CreatedAt` 最早一条并 `LogWarning`。

成功（200）+ `Set-Cookie`：

```json
{
  "ErrorCode": "OK",
  "User": {
    "Uid": "…", "UserName": "admin", "DisplayName": "管理员",
    "AccountType": "Admin", "Role": "Owner",
    "MustChangePassword": true,
    "CanAccessAdmin": true,
    "Permissions": ["SCREEN_BUMP","SCREEN_UNDO_OWN","SCREEN_HANDOVER","VIEW_REPORTS","UNDO_OTHERS","VOID_SOLD_OUT_RECOVER","REPRINT","CONFIG_EDIT","ACCOUNT_MANAGE","DB_ADMIN","DIAGNOSTICS_EXPORT"],
    "CanOperate": true, "CanManageUndo": true, "CanConfig": true
  },
  "Session": { "ExpiresAt": "2026-12-18T03:12:00+08:00", "IdleTimeoutMinutes": 30 }
}
```

- `CanOperate` = 有 `SCREEN_BUMP`；`CanManageUndo` = 有 `UNDO_OTHERS`；`CanConfig` = 有 `CONFIG_EDIT`（PRD §10.8.1 `Me` 列的三个权限位，由 `Permissions` 派生，给旧口径兼容）。

**判定顺序（每一条失败都必须写且只写 1 行 `LoginLog(EventType=Login, Success=false)` 并返回同一个 401）**：

| 步 | 条件 | 内部 `FailReason` | 计数/锁定副作用 |
|:-:|---|---|---|
| 1 | 账号查无 | `NoSuchUser` | 无（`UserId=null`） |
| 2 | `PasswordHash/PasswordSalt/PasswordIterations` 任一为空 | `MustChangePassword` | 无（未设口令不算撞库） |
| 3 | `LockedUntil > now` | `LockedOut` | 无（**不验口令**） |
| 4 | 口令校验失败（含未知哈希前缀） | `BadPassword` | ① 若 `LockedUntil` 非空且已过期 → 清空；② `FailedLoginCount += 1`；③ 若 `StoreConfig.LoginLockoutCount > 0 && FailedLoginCount >= LoginLockoutCount` → `LockedUntil = now + LoginLockoutMinutes` 且 `FailedLoginCount = 0`；④ `LastLoginAt` 不动 |
| 5 | 口令对但 `!IsEnabled` | `Disabled` | 无 |
| 6 | 口令对但 `AccountType != "Admin"`（如 `Operator`） | `NotAdmin` | 无 |
| 7 | 其余 = 成功 | — | `FailedLoginCount=0`、`LockedUntil=null`、`LastLoginAt=now` |

失败响应（**7 种失败逐字节相同**）：`401` `{ "ErrorCode": "AUTH_FAILED", "ErrorMessage": "账号或密码错误" }`（`Reason` 字段省略/null），**不带 `Set-Cookie`**。

成功副作用（单事务 `SaveChangesAsync`）：

1. `UserAccount`：`FailedLoginCount=0`、`LockedUntil=null`、`LastLoginAt=now`（**不动 `UpdatedAt/UpdatedBy`** —— 它们是管理端编辑审计列）；
2. `UserSession` 新增：`Uid=Guid.NewGuid()`、`StoreId`、`UserId`、`TokenHash=SHA256(UTF8(token))` hex、`SessionType="Admin"`、`TerminalId=null`、`DeviceKey=null`、`ExpiresAt=now+12h`、`LastSeenAt=now`、`RevokedAt=null`、`RotationCount=0`、`IpAddress`（`RemoteIpAddress`，IPv4-mapped 先 `MapToIPv4()`，截 45，可空）、`UserAgent`（请求头截 300，可空）、`CreatedAt=now`；
3. `LoginLog` 新增：`Uid=Guid.NewGuid()`、`StoreId`、`EventType="Login"`、`UserName=输入 trim 后原文`、`UserId=account.Uid`、`Success=true`、`FailReason=null`、`IpAddress`、`UserAgent`、`SessionId=session.Uid.ToString("N")`、`OccurredAt=now`；
4. 响应头 `Set-Cookie: Kds.AdminSession=<token>; Path=/; HttpOnly; SameSite=Lax`。

> 实现位置建议：`src/Kds.Api/Auth/AuthService.cs`（scoped：注入 `KdsDbContext`、`MasterSnapshot`、`TimeProvider`）+ 纯逻辑放 `Kds.Core/Auth/`（§3.9/§3.10）。
> 并发注：两个请求同时错口令可能少计 1 次（读改写竞态）——后果只是多给一次机会，不放大风险；要严格可改 `ExecuteUpdateAsync` 原子自增，**不作为验收项**。

### 3.3 `POST /api/Auth/Logout`

- 必须带 `X-Kds-Request: 1`；Cookie 可带可不带（**幂等**）：
  - 带有效 Admin 会话 → `RevokedAt=now`、`RevokedReason="Logout"` → 200；
  - 无 Cookie / 无效 / 已撤销 → 不报错 → 200。
- 响应：`200 { "ErrorCode": "OK" }` + `Set-Cookie: Kds.AdminSession=; Path=/; HttpOnly; SameSite=Lax; Max-Age=0`。
- **不写 `LoginLog`**（退出已由 `UserSession.RevokedAt/RevokedReason=Logout` 留痕）。

### 3.4 `GET /api/Auth/Me`

- 无 CSRF 头要求（GET）；无写副作用。
- 有有效 Admin 会话 → `200 { "ErrorCode":"OK", "User": {同 §3.2 User}, "Session": { "ExpiresAt": "…", "IdleTimeoutMinutes": 30 } }`。
- 否则 → `401 AUTH_REQUIRED` + `Reason`（§3.1 闭集）。对外 `ErrorMessage` 统一为「未登录或登录已过期」，**不泄露**账号是否存在/是否被停用（差异只在机器可读的 `Reason`）。

### 3.5 `POST /api/Auth/AdminAccess`（进入管理端留痕）

- 必须带 `X-Kds-Request: 1`；无请求体要求（空 body 或 `{}` 均可）。
- 无有效 Admin 会话 → `401 AUTH_REQUIRED`（**不写行**：无身份可归因）。
- 会话有效但 `!CanAccessAdmin` → 写 `LoginLog(EventType="AdminAccess", Success=false, FailReason="NotAdmin")` + `403 FORBIDDEN Reason="NotAdmin"`。
- 成功 → 写 `LoginLog`：`EventType="AdminAccess"`、`Success=true`、`FailReason=null`、`UserName=account.UserName`、`UserId=account.Uid`、`SessionId=session.Uid.ToString("N")`、`IpAddress`、`UserAgent`、`OccurredAt=now` → `200 { "ErrorCode": "OK" }`。
- 语义：**一次「进入管理端」= 一行**。由 `admin.html` 过闸后的首屏调用一次（刷新/新开标签页各算一次）；页内切视图（SPA 不重载）不记。

### 3.6 `GET /api/Admin/LoginLogs`（留痕查询，Owner）

- 需要有效 Admin 会话 + `ACCOUNT_MANAGE`（Owner）→ Manager/Viewer `403 FORBIDDEN MissingPermission:ACCOUNT_MANAGE`；无会话 `401 AUTH_REQUIRED`。
- 查询参数（全部可选）：
  - `from` / `to`：`yyyy-MM-dd`（按本地日：`from`→当日 00:00:00，`to`→**次日** 00:00:00 排他）或完整 ISO 8601 `datetimeoffset`；非法 → 400 `InvalidFrom` / `InvalidTo`；`from >= to` → 400 `InvalidDateRange`；
  - `userName`：trim 后**不区分大小写包含**匹配（`%%` 通配符转义，按 `UserName` 列）； ≤64；
  - `success`：`true` | `false`；其它 → 400 `InvalidSuccess`；
  - `eventType`：`Login` | `AdminAccess`；其它 → 400 `InvalidEventType`；
  - `page`：≥1，默认 1（<1 → 400 `InvalidPage`）；`pageSize`：1..200，默认 50（>200 截到 200，<1 → 400 `InvalidPageSize`）。
- 排序：`OccurredAt` DESC，`Uid` 兜底；响应：

```json
{ "ErrorCode": "OK", "Total": 12, "Page": 1, "PageSize": 50,
  "Items": [ { "Uid": "…", "EventType": "Login", "UserName": "admin", "UserId": "…",
               "Success": true, "FailReason": null, "IpAddress": "192.168.1.20",
               "UserAgent": "Mozilla/5.0 …", "SessionId": "…",
               "OccurredAt": "2026-12-17T18:40:12+08:00" } ] }
```

### 3.7 中间件与端点标注（`src/Kds.Api/Auth/`）

**管道顺序**（`KdsApiHost.Build`，必须在 `UseCors` 之后、端点之前）：

```
app.Use(MapApiExceptionsAsync);
app.UseWebSockets();
app.UseKdsHubAccess();
if (options.AllowAnyOriginCors) app.UseCors(DevCorsPolicy);
app.UseMiddleware<AdminAuthMiddleware>();      // ← 新增
app.MapPrototypeSite(options);
app.MapKdsApi();
app.MapAdminOutboxEndpoints();
app.MapAuthEndpoints();                        // ← 新增（或并入 MapKdsApi）
app.MapHub<KdsHub>(KdsHub.Path);
```

> `WebApplication` 未显式调 `UseRouting` 时会把 `UseRouting` 插在管道**最前** → 中间件里 `context.GetEndpoint()` 可拿到端点元数据。若实施中显式为原因改了路由顺序，须保证 `UseRouting` 在 `AdminAuthMiddleware` 之前。

**端点策略标注**（扩展方法，挂在既有 `MapPost`/`MapPut`/`MapDelete`/`MapGet` 之后，不改 handler 体）：

```csharp
// src/Kds.Api/Auth/AdminEndpointPolicy.cs
public sealed record AdminEndpointPolicy(AdminPermission? Permission, bool SessionRequired);

public static class AdminEndpointPolicyExtensions
{
    /// <summary>需要有效管理端会话 + 该权限（403 MissingPermission:{WIRE}）。</summary>
    public static TBuilder RequireAdminPermission<TBuilder>(this TBuilder builder, AdminPermission permission)
        where TBuilder : IEndpointConventionBuilder
        => builder.WithMetadata(new AdminEndpointPolicy(permission, SessionRequired: true));

    /// <summary>只需有效管理端会话（/api/Auth/Me、/api/Auth/AdminAccess）。</summary>
    public static TBuilder RequireAdminSession<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
        => builder.WithMetadata(new AdminEndpointPolicy(null, SessionRequired: true));
}
```

**`AdminAuthMiddleware` 判定顺序**（只处理 `/api/Auth/` 与 `/api/Admin/` 前缀，其余原样放行）：

1. 解析会话：读 Cookie `Kds.AdminSession` → token → `SHA256` hex → 查 `UserSession`（`TokenHash` 唯一索引）→ 校验（见下表）→ 得 `AdminSessionContext(UserAccount Account, UserSession Session)` 或 null；`HttpContext.Items[AdminSessionContext.ItemKey] = ctx`（Login/Logout/AdminAccess 的 handler 从这里取）。
2. 端点带 `SessionRequired` 且 `ctx == null` → `401 AUTH_REQUIRED`（`Reason` 取解析结果）。
3. 非 GET/HEAD/OPTIONS 且缺/错 `X-Kds-Request: 1` → `403 FORBIDDEN Reason="MissingCsrfHeader"`。
4. 端点带 `Permission`：
   - `!AdminPermissionMatrix.CanAccessAdmin(account)` → `403 FORBIDDEN Reason="NotAdmin"`；
   - `!AdminPermissionMatrix.Has(account.Role, permission)` → `403 FORBIDDEN Reason="MissingPermission:{wireCode}"`。
5. 放行 `next()`。

> **端点不带标注 = 不校验**（`GET /api/Admin/does-not-exist`、未迁移的读端点都靠这条保持现状）。加一条守卫测试：`EndpointDataSource` 里所有 `/api/Admin/*` 与 `/api/Auth/*` 的**非 GET** 端点都带 `AdminEndpointPolicy` 元数据（防新端点默认裸奔）。

**会话校验顺序与结果**（`AuthService.ResolveSessionAsync`）：

| 步 | 条件 | 结果 |
|:-:|---|---|
| 1 | 无 Cookie / token 空 | `null`（`NotAuthenticated`） |
| 2 | `TokenHash` 查无行 或 `SessionType != "Admin"` | `null`（`NotAuthenticated`） |
| 3 | `RevokedAt != null` | `null`（`SessionRevoked`） |
| 4 | `ExpiresAt != null && now >= ExpiresAt` | 写 `RevokedAt=now, RevokedReason="Expired"` → `null`（`SessionExpired`） |
| 5 | `now - LastSeenAt > AdminSessionIdleMinutes`（取 `StoreConfig.AdminSessionIdleMinutes`，缺省 30） | 写 `RevokedAt=now, RevokedReason="IdleTimeout"` → `null`（`SessionExpired`） |
| 6 | 账号查无 / `IsDeleted` / `!IsEnabled` | 写 `RevokedAt=now, RevokedReason="Disabled"` → `null`（`AccountDisabled`） |
| 7 | 通过 | 若 `now - LastSeenAt >= 30s` → UPDATE `LastSeenAt=now`；返回 ctx |

> `SessionExpired` 与 `SessionRevoked` 对外都用同一 `ErrorMessage`「未登录或登录已过期」，`Reason` 给客户端区分是否提示「登录已过期」。

**写端点 → 权限标注对照表**（既有 17 个 + 新增 1 个）：

| 端点 | 方法 | 标注 |
|---|---|---|
| `/api/Admin/terminals`、`/api/Admin/terminals/{uid}`、`/api/Admin/terminals/{uid}`(DELETE) | POST/PUT/DELETE | `CONFIG_EDIT` |
| `/api/Admin/terminals/{uid}/WindowControls` | PUT | `CONFIG_EDIT` |
| `/api/Admin/stations`、`/api/Admin/stations/{uid}`(PUT/DELETE) | POST/PUT/DELETE | `CONFIG_EDIT` |
| `/api/Admin/tables`、`/api/Admin/tables/{uid}`(PUT/DELETE) | POST/PUT/DELETE | `CONFIG_EDIT` |
| `/api/Admin/dishes`、`/api/Admin/dishes/{uid}`(PUT/DELETE) | POST/PUT/DELETE | `CONFIG_EDIT` |
| `/api/Admin/voids`、`/api/Admin/soldouts`、`/api/Admin/unable-to-cook`、`/api/Admin/crossday/close` | POST | `VOID_SOLD_OUT_RECOVER` |
| `/api/Admin/LoginLogs`（新增） | GET | `ACCOUNT_MANAGE` |
| `/api/Auth/Me`、`/api/Auth/AdminAccess` | GET/POST | `RequireAdminSession`（任一管理端角色） |
| `/api/Auth/Login` | POST | 无（仅 CSRF 头） |
| `/api/Auth/Logout` | POST | 无（仅 CSRF 头，会话可选） |

### 3.8 数据层：`LoginLog.EventType`（唯一结构改动）

- **列定义**（放 `StoreId` 之后、`UserName` 之前）：

`docs/Prd/KDS-DDL-SQLite.sql`：
```sql
    EventType                       TEXT    NOT NULL DEFAULT 'Login',    -- Login / AdminAccess（§13.11 留痕：登录尝试 / 进入管理端）
```
`docs/Prd/KDS-DDL-SqlServer.sql`：
```sql
    EventType                       nvarchar(16) NOT NULL CONSTRAINT DF_LoginLog_EventType DEFAULT 'Login',
```
> 只加 1 列：**表数 29、索引 72 不变、不建新索引**（既有 `IX_LoginLog_User_Time (StoreId, UserName, OccurredAt)`、`IX_LoginLog_Fail (StoreId, Success, OccurredAt)` 照旧支撑 `LoginLogs` 查询）。

- EF：`src/Kds.Infrastructure/Persistence/Entities/LoginLog.cs` 增 `public string EventType { get; set; } = null!;`；`Configurations/LoginLogConfiguration.cs` 增 `builder.Property(x => x.EventType).IsRequired().HasMaxLength(16).HasDefaultValue("Login");`；迁移 `<yyyyMMddHHmmss>_AddLoginLogEventType`（`AddColumn<string>(name:"EventType", table:"LoginLog", type:"TEXT", nullable:false, defaultValue:"Login")`）+ `.Designer.cs` + `KdsDbContextModelSnapshot.cs`（`dotnet ef migrations add` 生成，不动其它表）。
- `SeedData` 不写 `LoginLog`（种子无登录记录）；`StoreIdentityReconciler` 的 25 表清单已含 `LoginLog`（无需改）。

### 3.9 口令哈希 / 令牌（`src/Kds.Core/Auth/`，纯函数、无 IO）

```csharp
namespace Kds.Core.Auth;

/// <summary>口令哈希：PBKDF2-HMAC-SHA256 + 每账号独立盐；PasswordHash 自描述前缀便于日后升算法。</summary>
public static class PasswordHasher
{
    public const string Scheme = "pbkdf2-sha256";
    public const int DefaultIterations = 210_000;          // PRD 下限 100,000；OWASP PBKDF2-SHA256 推荐更高，可在不改结构的前提下提升
    public const int SaltSize = 16;
    public const int HashSize = 32;

    /// <summary>生成哈希三元组（直接落 UserAccount.PasswordHash / PasswordSalt / PasswordIterations）。</summary>
    public static (string Hash, string Salt, int Iterations) Hash(string password);

    /// <summary>按存储的盐与迭代数验证（结构不合法或未知前缀 → false，不抛异常）。</summary>
    public static bool Verify(string password, string? storedHash, string? storedSalt, int? storedIterations);
}

/// <summary>会话令牌：32 字节随机 → Base64Url；服务端只存 SHA-256 小写 hex。</summary>
public static class SessionTokens
{
    public const int TokenBytes = 32;
    public static string CreateToken();                    // RandomNumberGenerator.GetBytes(32) → Base64Url，无填充（43 字符）
    public static string HashToken(string token);          // Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant()（64 字符）
}
```

- 存储格式：`PasswordHash = "pbkdf2-sha256$" + Convert.ToBase64String(derived32)`（58 字符）；`PasswordSalt = Convert.ToBase64String(salt16)`（24 字符）；`PasswordIterations = 210000`。
- 验证：拆分 `$` → scheme 非 `pbkdf2-sha256` 或格式错 → `false`；`iterations` 取 `storedIterations ?? DefaultIterations`（但 `iterations <= 0` → `false`）；`derived = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(salt), iterations, HashAlgorithmName.SHA256, 32)`；`CryptographicOperations.FixedTimeEquals(derived, Convert.FromBase64String(hashB64))`。
- 口令按 UTF-8 字节参与（不做 Unicode 归一化；文档写明）。
- **本卡不做**登录时透明重算升级（首次写入即当前默认迭代）；`Verify` 已按存储迭代数算，日后调高 `DefaultIterations` 后已有账号仍可登录（需要时另卡加 rehash）。

### 3.10 权限矩阵（`src/Kds.Core/Auth/AdminPermissions.cs`，纯函数、单测）

```csharp
namespace Kds.Core.Auth;

/// <summary>11 项权限点（PRD §13.11.5 权限表；首行「作业屏划单 / 撤销自己的操作」拆为两项 → P01..P11）。</summary>
public enum AdminPermission
{
    ScreenBump,            // P01 作业屏划单
    ScreenUndoOwn,         // P02 撤销自己的操作
    ScreenHandover,        // P03 屏上换人
    ViewReports,           // P04 查报表 / 看板
    UndoOthers,            // P05 撤销他人操作
    VoidSoldOutRecover,    // P06 报损 / 沽清申请 / 恢复已清理
    Reprint,               // P07 补打单据
    ConfigEdit,            // P08 改档口 / 屏绑定 / 菜单 / 模板
    AccountManage,         // P09 账号管理 / 在线会话（含登录日志查看）
    DbAdmin,               // P10 数据库设置 / 备份还原
    DiagnosticsExport,     // P11 导出诊断包
}

public static class AdminRoles { public const string Owner = "Owner"; public const string Manager = "Manager"; public const string Viewer = "Viewer"; public const string Operator = "Operator"; }

public static class AdminPermissionMatrix
{
    /// <summary>枚举 → 线上码（UPPER_SNAKE：ScreenBump → SCREEN_BUMP …）。</summary>
    public static string ToWireCode(AdminPermission permission);
    /// <summary>该角色是否拥有该权限（未知角色/空 → false）。</summary>
    public static bool Has(string? role, AdminPermission permission);
    /// <summary>该角色的全部权限点（固定顺序 P01..P11；未知角色 → 空）。</summary>
    public static IReadOnlyList<AdminPermission> ForRole(string? role);
    /// <summary>该角色权限点的线上码列表。</summary>
    public static IReadOnlyList<string> WireCodesFor(string? role);
    /// <summary>能否进入管理端（AccountType=Admin 且 Role ∈ Owner/Manager/Viewer 且启用且未删）。</summary>
    public static bool CanAccessAdmin(string? accountType, string? role, bool isEnabled, bool isDeleted);
}
```

**矩阵真值**（逐格对齐 PRD §13.11.5 表；`Operator` 仅作对照——屏账号不进管理端，`/api/Auth/Me` 只对 Admin 账号返回权限位）：

| 码 | 线上码 | 权限点（PRD §13.11.5 行） | Owner | Manager | Viewer | Operator（屏账号，对照） |
|:--:|---|---|:-:|:-:|:-:|:-:|
| P01 | `SCREEN_BUMP` | 作业屏划单 | ✅ | ✅ | ❌ | ✅ |
| P02 | `SCREEN_UNDO_OWN` | 撤销**自己**的操作 | ✅ | ✅ | ❌ | ✅ |
| P03 | `SCREEN_HANDOVER` | 屏上换人 | ✅ | ✅ | ❌ | ✅ |
| P04 | `VIEW_REPORTS` | 查报表 / 看板 | ✅ | ✅ | ✅ | ❌ |
| P05 | `UNDO_OTHERS` | 撤销**他人**操作 | ✅ | ✅ | ❌ | ❌ |
| P06 | `VOID_SOLD_OUT_RECOVER` | 报损 / 沽清申请 / 恢复已清理 | ✅ | ✅ | ❌ | ❌ |
| P07 | `REPRINT` | 补打单据 | ✅ | ✅ | ❌ | ❌ |
| P08 | `CONFIG_EDIT` | 改档口 / 屏绑定 / 菜单 / 模板 | ✅ | ❌ | ❌ | ❌ |
| P09 | `ACCOUNT_MANAGE` | 账号管理 / 在线会话 | ✅ | ❌ | ❌ | ❌ |
| P10 | `DB_ADMIN` | 数据库设置 / 备份还原 | ✅ | ❌ | ❌ | ❌ |
| P11 | `DIAGNOSTICS_EXPORT` | 导出诊断包 | ✅ | ✅ | ❌ | ❌ |

**管理端页面/操作 → 权限**（`admin.html` 门禁 + 隐藏；本卡客户端隐藏为 UX，服务端写端点强制见 §3.7）：

| 页面 / 操作（`admin.html` view） | 读 | 写 |
|---|---|---|
| `overview` 概览看板（B-03） | `VIEW_REPORTS`（三角色） | — |
| `completed` 已完成查询 | `VIEW_REPORTS`（三角色） | —（撤销他人操作 = `UNDO_OTHERS`，后续卡接端点） |
| `terminals` / `stations` / `tables` / `dishes` / `routing` 配置页 | 需登录（本卡 GET 不锁） | `CONFIG_EDIT`（Owner）—— 非 Owner **隐藏导航项** |
| `accounts` 账号管理 / `loginlogs` 登录日志 | `ACCOUNT_MANAGE`（Owner） | `ACCOUNT_MANAGE` |
| 数据库设置 / 备份还原 / 导出诊断包 / 补打（后续卡页面） | `DB_ADMIN` / `DIAGNOSTICS_EXPORT` / `REPRINT` | 同左 |

### 3.11 `docs/ProtoType/app.html` 契约（作业屏入口 + 管理端登录弹窗）

| 项 | 规定 |
|---|---|
| 入口按钮 | `renderBoardContent`（~L1503-1505）`tools` 里的 `<a class="btn sm" href="admin.html…">管理端</a>` 改成 `<button class="btn sm" type="button" data-act="openAdmin">管理端</button>`（**不再用裸链接**，由脚本先判权限） |
| 点击分发 | 既有点击监听（~L1739 `else if` 链）加 `else if(a==='openAdmin'){ if(window.KDS_ADMIN) window.KDS_ADMIN.open(); }`（实现放数据层 IIFE，模板层只转调） |
| 判定流程 | `KDS_ADMIN.open()`：① 若 `KDS_API.base` 非空（`?api=` 跨源部署）→ 直接 `location.href = KDS_API.base + '/admin.html…'`（跨源不共享 Cookie，交给管理端门禁页）；② 否则 `fetch('/api/Auth/Me', {credentials:'same-origin', headers:{Accept:'application/json'}, cache:'no-store'})`：`ok && ErrorCode==='OK' && User.CanAccessAdmin===true` → `location.href='admin.html…'`（沿用现有 `?lang=` 后缀规则）；其余（401 / `CanAccessAdmin=false` / 网络错误）→ 打开登录弹窗 |
| 登录弹窗 | 追加到 `document.body` 的模态层（不随 `renderBoard()` 重建）；状态 `ADMIN_LOGIN={open,user,pass,err,busy,fails,lockUntil,timer}`；元素：遮罩 + 卡片「管理端登录」/副标题「使用管理端账号登录」/`账号`(autocomplete=username，预填 `localStorage['kds.v3.admin.rememberUser']`)/`密码`(type=password)/`☑ 记住账号`/错误行/`[取消] [登录]`；Enter 提交、Esc 取消；打开时清空密码 |
| 提交 | 校验非空 → `POST /api/Auth/Login` body `{UserName, Password}`，头 `Accept:application/json`、`Content-Type:application/json`、`X-Kds-Request: 1`，`credentials:'same-origin'` |
| 结果 | `200` → 记住账号则 `localStorage.setItem('kds.v3.admin.rememberUser', user)`，否则 `removeItem`；`location.href = 'admin.html…'`（**不先关弹窗再跳**，避免中间帧留在作业屏）；`401 AUTH_FAILED` → `fails++`、清空密码、`err='账号或密码错误'`；`fails>=5` → `lockUntil=Date.now()+15*60*1000`，每秒刷新倒计时文案 `账号或密码错误，请 mm:ss 后再试`，提交/输入禁用，到期清零；网络错 → `err='无法连接服务，请稍后重试'` |
| 取消/关闭 | 关闭弹窗、清 `pass`，**留在作业屏不导航** |
| 样式与文案 | 样式加在 app.html 底部 `<!-- KDS-CLIENT-LAYER:START -->` 的 `<style>` 块（已有 `.kds-live`/`.kds-boot` 先例，只用 tokens 变量双主题自适应）；**不改 `css/app.css`**；新文案进 `KDS_I18N` 六语（管理端 / 管理端登录 / 账号 / 密码 / 记住账号 / 登录 / 取消 / 账号或密码错误 / 无法连接服务 / 倒计时文案） |
| 不动 | `S.page==='login'` 的 A-01 屏登录页、向导、设置页、顶栏窗口按钮、数据接入层（Hub/Poll/Bump/Undo/Config）**全部不动** |
| 调试探针 | `window.KDS_ADMIN = { open, close, state() }`（可选，便于验收） |

### 3.12 `docs/ProtoType/admin.html` 契约（首屏门禁 + 真登录 + 401 处理 + 角色隐藏）

| 项 | 规定 |
|---|---|
| 状态 | `S.authed` 默认改 `false`；新增 `S.authChecking=true`（首帧）、`S.me=''`（不再默认 `'admin'`）、`S.disp=''`、`S.role=''`、`S.perms=[]`、`S.mustChange=false`、`S.pendingView=null`、`S.login={user:'',pass:'',err:'',remember:…,busy:false,fails:0,lockUntil:0}` |
| 首屏 | 启动 IIFE：读 URL `lang`/`view`/`init`（`view` 存 `S.pendingView`，**不置 `authed`**）→ `render()`（`authChecking` 态）→ `admGate()`。**未过闸前不得渲染管理端导航/内容，也不得 `admLoad()`** |
| 校验态 | `render()` 的 `!auth` 分支三态：`wizard`（原样）/ `authChecking` → 极简卡片「正在校验登录状态…」/ 否则 `viewLogin()` |
| 门禁 | `admGate()`：`admFetchJson('/api/Auth/Me')` → `User.CanAccessAdmin===true` → `admOnAuthed(User, Session)`；401/其它 → `authChecking=false; authed=false; view='login'`（`AUTH_REQUIRED` 不带错误、网络错 `S.login.err='无法连接服务'`）→ `render()` |
| 过闸 | `admOnAuthed(user, session)`：写 `S.me/S.disp/S.role/S.perms/S.mustChange`、`S.authed=true`、`S.view = S.pendingView \|\| 'overview'` → `render()` → **`POST /api/Auth/AdminAccess`（fire-and-forget，失败静默，不影响使用）** → `admLoad()` + `admLoadOverview()` |
| 真登录 | `act('login')`：只校验非空 → `POST /api/Auth/Login {UserName, Password}`（带 `credentials:'same-origin'` + `X-Kds-Request: 1`）→ 200 `admOnAuthed(res.User,res.Session)`；401 `AUTH_FAILED` → `S.login.err='账号或密码错误'` + `fails++`/5 次倒计时（同 §3.11）、清空 `pass`；网络错 → `无法连接服务`。**删除**原型里 `DATA.accounts` 本地比对与 `pw.length<6 \|\| pw==='0000'` 规则 |
| 退出 | `act('logout')`：`POST /api/Auth/Logout`（带 CSRF 头，忽略失败）→ 清 `S.authed/S.me/S.perms` 与密码 → `S.view='login'` → `setUrl({view:'login',init:null})` → `render()` |
| 401 处理 | `admFetchJson`/`admSendJson`：`credentials:'same-origin'`；非 GET 加 `X-Kds-Request: 1`；**HTTP 401 且 `ErrorCode==='AUTH_REQUIRED'`** → `admOnSessionLost()`（`authed=false; authChecking=false; view='login'; S.login.err='登录已过期，请重新登录'; render()`）并抛 `err.SessionLost=true`，调用方（`admLoad`/`admLoadOverview`/`term:winControls` 等）**不得**把该错误渲染成「连不上服务端」红条 |
| 角色隐藏 | 过闸后按 `S.perms` 过滤 `NAV`：`overview`/`completed`→`VIEW_REPORTS`；`terminals`/`stations`/`tables`/`dishes`/`routing`→`CONFIG_EDIT`；`accounts`→`ACCOUNT_MANAGE`；可选 `loginlogs`→`ACCOUNT_MANAGE`（P2，见 §6）。顶部徽标 `acctRole(S.role) + ' · ' + S.disp`；无 `CONFIG_EDIT` 时页面内的写控件本就不渲染（页面已隐藏） |
| 记住账号 | `localStorage['kds.v3.admin.rememberUser']` 只存用户名；`S.login.user` 预填；**绝不存密码** |
| MustChangePassword | 回传标志 `S.mustChange`；为 true 时顶部提示条「首次登录请尽快修改密码」，**本卡不阻断进入、不弹改密页**（改密卡；见未决 U6） |
| 文案 | 新字符串进 `ADM_I18N_EXTRA` 六语（校验中 / 账号或密码错误 / 登录已过期，请重新登录 / 无法连接服务 / 登录日志 / 首次登录请尽快修改密码 等） |
| 不动 | `viewWizard`、`DATA` 静态样例结构、各配置页渲染与 `sw()`、`admOverview` 图表、`ADM_API` 解析、`theme`/`lang` 切换机制 |

---

## 4. 边界用例表（≥6，★ = 最容易实现跑偏的点）

| # | 输入 / 场景 | 期望输出 / 行为 | 备注 |
|---|---|---|---|
| 1 ★ | 无 Cookie `GET /api/Auth/Me`；`POST /api/Auth/Login` 不带 `X-Kds-Request` | 前者 `401 AUTH_REQUIRED`（`Reason=NotAuthenticated`）；后者 `403 FORBIDDEN`（`MissingCsrfHeader`）且**不查账号、不写 `LoginLog`** | 顺序：会话校验 → CSRF → 权限；Login 无会话要求但要有 CSRF 头 |
| 2 ★ | 正确账号口令（先给 `admin` 写入合法哈希）+ 带头 POST Login | `200` + `User` 含 `Role`/`Permissions[]`/`CanAccessAdmin:true` + `Session`；`Set-Cookie` 含 `HttpOnly`、`SameSite=Lax`、`Path=/`、**无 `Max-Age`/`Expires`**；`UserSession` 1 行（`SessionType=Admin`、`ExpiresAt=CreatedAt+12h`、`TokenHash`=SHA256 hex 且 ≠ 明文 token）；`LoginLog` 1 行（`EventType=Login`、`Success=true`、`SessionId=会话 Uid N 格式`、`IpAddress`/`UserAgent` 有值）；`LastLoginAt` 更新 | 同一次登录**只**写 1 行 LoginLog（不算 AdminAccess；AdminAccess 由 admin.html 首屏另写） |
| 3 ★ | **防枚举**：口令错 / 账号不存在 / 停用账号（口令对）/ `Operator` 账号（口令对）/ 未设口令（`PasswordHash=null`）/ 锁定期内 | 响应体**逐字节相同**（`401`、`ErrorCode=AUTH_FAILED`、`ErrorMessage="账号或密码错误"`、无 `Reason`、无 `Set-Cookie`）；差异只在 `LoginLog.FailReason` = `BadPassword` / `NoSuchUser` / `Disabled` / `NotAdmin` / `MustChangePassword` / `LockedOut` | `NotAdmin` 仅在「口令正确 + 非 Admin 账号」时记；`NoSuchUser` 时 `UserId=null` |
| 4 ★ | 锁定：连续 5 次错口令（`LoginLockoutCount=5`、`LoginLockoutMinutes=15`） | 每次均 `401` 统一文案；第 5 次后 `FailedLoginCount=0`、`LockedUntil≈now+15min`；第 6 次（锁定期内，即使给**正确**口令）→ `401`、`FailReason=LockedOut`、**口令校验未执行**、`FailedLoginCount` 不变；改库让 `LockedUntil` 过期后正确口令 → `200` 且 `FailedLoginCount=0/LockedUntil=null`；`LoginLockoutCount=0` → 永不锁 | 计数单位：只对 `BadPassword` 累加；停用/Operator/未设口令不累加 |
| 5 ★ | 大小写/空白：存量 `admin`，输入 `ADMIN` / `" admin "` | trim 后不区分大小写命中 → 登录成功；`LoginLog.UserName` = 输入 trim 后原文；SQLite 下不得因 `BINARY` 排序报「不存在」（实现必须 `ToLower()` 两侧比较） | 未回归点：EF `x.UserName == name` 在 SQLite 区分大小写 |
| 6 ★ | 会话两维超时：`LastSeenAt` 距今 > `AdminSessionIdleMinutes`；或 `ExpiresAt` 已过 | 下一次任意受保护请求 → `401 AUTH_REQUIRED`（`Reason=SessionExpired`），且 `UserSession.RevokedAt` 被写入、`RevokedReason=IdleTimeout` / `Expired`；持续活动（每 <30min 一请求）可一直用到 `CreatedAt+12h`，之后 `Expired` | 绝对上限不滑动；`LastSeenAt` 回写有 30s 节流；已撤销的会话再次请求 → `SessionRevoked` |
| 7 ★ | 写端点门禁（无会话 / 有会话无 CSRF 头 / Viewer / Manager / Owner） | `POST /api/Admin/terminals`：无会话 → `401 AUTH_REQUIRED`（**不落库**）；Owner 会话无 `X-Kds-Request` → `403 FORBIDDEN MissingCsrfHeader`（不落库）；Viewer → `403 MissingPermission:CONFIG_EDIT`；Manager → 同上；Owner → 放行到业务校验。`POST /api/Admin/voids`：Manager → 放行（不返 403）；Viewer → `403 MissingPermission:VOID_SOLD_OUT_RECOVER` | 403 均为 `ApiError` 信封；校验失败原因以 `Reason` 区分 |
| 8 ★ | 作业屏点【管理端】：无会话 / 有会话（`CanAccessAdmin=true`）/ 有会话但账号被停用或改为非 Admin / 断网 | 无会话 → `GET /api/Auth/Me` 401 → **不导航**，弹「管理端登录」窗；取消 → 留在作业屏；登录成功 → `location.href='admin.html…'`；已有有效会话 → 不弹窗直接跳；`CanAccessAdmin=false` → 走登录窗（不得进入）；断网 → 弹窗 + 「无法连接服务」 | 作业屏弹窗登录成功**不再**二次调用 AdminAccess（由 admin.html 首屏记） |
| 9 ★ | `admin.html` 首屏门禁：未登录直接开 `admin.html` / `?view=terminals` 深链 / 已登录刷新 / 会话中途过期 | 未登录 → `authChecking` 过渡 → B-01 登录页，**全过程不渲染导航/内容、不调 `/api/Admin/terminals` 与 `/api/Admin/overview`**；带 `?view=terminals` 未登录 → 仍出登录页（不得由 URL 置 `authed=true`），登录成功后落到 `terminals`；已登录刷新 → 直接进（不再登录）；请求中会话过期（401 `AUTH_REQUIRED`）→ 回登录页 + 「登录已过期，请重新登录」，**不**出现「连不上服务端」红条 | 原型 `?view=` 置 `authed=true` 的旧逻辑必须删 |
| 10 ★ | 留痕：登录 → 进管理端 → 刷新；`POST /api/Auth/AdminAccess` 断网 | 每次 admin.html 过闸后 `LoginLog` 增 1 行 `EventType=AdminAccess, Success=true, SessionId=当前会话, UserName/UserId=当前账号`；刷新后再增 1 行；AdminAccess 请求失败时管理端照常可用（只少一条记录，不弹错）；无会话调 AdminAccess → `401` 且**不写行** | 页内切视图不记；访问记录与登录记录同表可查 |
| 11 ★ | 会话撤销立即生效：直接改库 `UserSession.RevokedAt=now` / `UserAccount.IsEnabled=0` / `IsDeleted=1` | 下一请求即 `401`（`SessionRevoked` / `AccountDisabled`），并（后两者）把 `RevokedReason` 写 `Disabled`；无需等超时；`Staff.Sync` 已有的 `RevokedReason="StaffSync:Inactive"` 同样立即拒绝 | 角色/启停实时读账号行（不缓存角色） |
| 12 | Logout：带会话 + CSRF 头；无会话；无 CSRF 头 | 带会话 → `200`、`RevokedAt` 非空、`RevokedReason=Logout`、`Set-Cookie` 清空（`Max-Age=0`）、旧 Cookie 再调 Me → 401；无会话 → 仍 `200`；无 CSRF 头 → `403 MissingCsrfHeader` | 退出不写 LoginLog |
| 13 | `GET /api/Admin/LoginLogs`：Owner 带各种参数；Manager/Viewer；无会话；非法参数 | Owner → 过滤/倒序/分页正确（`from=2026-12-17` 含当日 00:00 起、`to` 当日排他到次日 00:00）；Manager/Viewer → `403 MissingPermission:ACCOUNT_MANAGE`；无会话 → `401`；`from=abc`→400 `InvalidFrom`、`from>to`→400 `InvalidDateRange`、`success=1`→400 `InvalidSuccess`、`eventType=Foo`→400 `InvalidEventType`、`pageSize=0`→400 `InvalidPageSize`、`pageSize=500`→按 200 返回 | 新端点也受 §3.7 管道约束（GET 不需 CSRF 头） |
| 14 | 入参/编码边界：`UserName=""`；`Password=""`；`UserName` 65 字符；`Password` 129 字符；坏 JSON；`PasswordHash` 未知前缀（`argon2id$…`） | 前四条 → `400 VALIDATION_FAILED`（`UserNameRequired`/`PasswordRequired`/`UserNameTooLong`/`PasswordTooLong`），**不查库不写 LoginLog**；坏 JSON → 400（沿用 `MapApiExceptionsAsync`）；未知前缀 → `401 AUTH_FAILED` + `FailReason=BadPassword` + `LogWarning`（**不 500**） | 口令不 trim、不入日志 |
| 15 | **不回归**：既有 193 条 Api 测试；`GET /api/Admin/does-not-exist`；`/api/Terminal/*`、`/api/Pos/*`、Hub | 宿主预置 Owner 会话 + 默认 `X-Kds-Request` → 既有测试不改一行全绿；未知路由仍 404（中间件只对带策略标注的端点生效，不对未知路由返 401）；终端/POS/Hub 端点鉴权语义不变（无 Cookie 也能调） | 守卫测试：所有注册的 `/api/Admin/*`、`/api/Auth/*` 非 GET 端点都带 `AdminEndpointPolicy` 元数据 |
| 16 | 留痕/日志不含明文口令 | 响应体、`LoginLog` 全表、文件日志、异常消息中 grep 不到本次输入的 `Password`；`LoginLog` 无口令列 | 验收脚本：故意用独特口令 `Zq9!Vault` 登录失败一次后 grep 库与日志 |
| 17 | 跨源/`?api=`：`app.html?api=http://other:5000` 点【管理端】 | 直接跳 `http://other:5000/admin.html`（不在跨源上发 `Me`/`Login`，Cookie 不共享）→ 由那台 Master 的管理端门禁页处理 | 并发：同一账号两处同时登录 → 两个独立 `UserSession` 行都有效；同 token 并发请求各自通过 |
| 18 | 迁移：旧库（无 `EventType` 列）升级后首启；新库首装 | `LoginLog` 列存在、存量行值 `'Login'`；表数 29 / 索引 72 不变；其它表零改动；种子 `admin`/`operator` 仍 `PasswordHash=null`（不预置弱口令） | 迁移只 `AddColumn` |

---

## 5. 影响面与不动清单

### 5.1 改动文件清单（实施参考）

| 层 | 文件 | 改动 |
|---|---|---|
| 数据/DDL | `docs/Prd/KDS-DDL-SQLite.sql`、`docs/Prd/KDS-DDL-SqlServer.sql`、`docs/Prd/KDS-07-数据库与数据字典.md` | `LoginLog` 加 `EventType` 1 列（§3.8）；07 §9.15e 行 + `FailReason` 闭集 +`NotAdmin`；§9.15f `RevokedReason` 闭集 +`IdleTimeout`/`Expired`/`Disabled` |
| EF | `src/Kds.Infrastructure/Persistence/Entities/LoginLog.cs`、`Configurations/LoginLogConfiguration.cs`、`Migrations/Sqlite/*_AddLoginLogEventType*`、`KdsDbContextModelSnapshot.cs` | §3.8 |
| 核心（纯函数） | 新 `src/Kds.Core/Auth/PasswordHasher.cs`、`SessionTokens.cs`、`AdminPermissions.cs`；`src/Kds.Core/Domain/Enums/ErrorCode.cs`（`AuthRequired`/`AuthFailed`/`Forbidden` 只增） | §3.9 / §3.10 / D10 |
| 契约 | `src/Kds.Api/Contracts/ApiContracts.cs`（`ErrorCodeHttpStatus.Map` 补 3 行、`ErrorCodeText.Describe` 补 3 条）；新 `src/Kds.Api/Contracts/AuthContracts.cs`（`AuthLoginRequest`、`AuthUserDto`、`AuthSessionDto`、`AuthResponse`、`AuthLogoutResponse`、`AdminAccessResponse`、`LoginLogItemDto`、`LoginLogListResponse`） | §3.2–§3.6 |
| 服务/中间件 | 新 `src/Kds.Api/Auth/AuthService.cs`（登录/登出/校验/AdminAccess/查询）、`src/Kds.Api/Auth/AdminAuthMiddleware.cs`、`src/Kds.Api/Auth/AdminEndpointPolicy.cs`、`src/Kds.Api/Auth/AuthConstants.cs`（Cookie 名、CSRF 头名/值、12h、30s 节流、`AdminSessionIdleMinutes` 缺省 30） | §3.7 |
| 端点 | 新 `src/Kds.Api/Endpoints/AuthEndpoints.cs`（`MapAuthEndpoints`：`/api/Auth/Login`、`/api/Auth/Logout`、`/api/Auth/Me`、`/api/Auth/AdminAccess`、`/api/Admin/LoginLogs`）；`AdminCommandEndpoints.cs` / `KdsEndpoints.cs` / `AdminOutboxEndpoints.cs` 给 17 个写端点挂 `.RequireAdminPermission(...)`（**只加标注，handler 体不动**）；`KdsApiHost.cs`（`AddScoped<AuthService>()`、`app.UseMiddleware<AdminAuthMiddleware>()`、`MapAuthEndpoints()`） | §3.7 |
| 作业屏页 | `docs/ProtoType/app.html`（保持 CRLF） | §3.11：入口按钮、`KDS_ADMIN`、登录弹窗、`KDS_I18N` 六语、底部 `<style>` 块新增弹窗样式 |
| 管理端页 | `docs/ProtoType/admin.html`（保持 CRLF） | §3.12：门禁、校验态、真登录、真退出、401 处理、角色隐藏导航、`ADM_I18N_EXTRA` 六语；可选 `loginlogs` 页（P2） |
| 测试 | `tests/Kds.Api.Tests/KdsApiTestHost.cs`（预置 Owner 会话 + 默认头 + `CreateAnonymousClient()` + `SeedAccountAsync()`）；新 `tests/Kds.Api.Tests/AuthLoginTests.cs`（§4 用例 1–7、11–14、16）、`LoginLogsQueryTests.cs`（用例 13）、`AdminAccessGateTests.cs`（用例 4、7、11、15 守卫）；`tests/Kds.Core.Tests/PasswordHasherTests.cs`、`AdminPermissionMatrixTests.cs` | 新增测试不改既有断言 |
| 文档联动 | 见 §5.3 | — |

### 5.2 不动清单（红线核对）

| 组件 | 是否改 | 说明 |
|---|---|---|
| `UserAccount` / `UserSession` 表结构与实体 | **不改** | 字段全够（D1/D3）；`PasswordHash/Salt/Iterations`、`FailedLoginCount/LockedUntil/LastLoginAt`、`TokenHash/ExpiresAt/LastSeenAt/RevokedAt/RevokedReason` 原样用 |
| 新表 / 新索引 | **不加** | 表数 29、索引 72 不变（D6/§3.8） |
| `OperationLog` | **不改** | 访问/登录留痕不进此表（D6） |
| `/api/Terminal/*`（`ActiveItems` / `Poll` / `Config` / `Completed` / `Bump` / `Undo`） | **不改** | 作业屏划单**不加账号级权限**：终端级 `deviceKey` + `EnableOperate` + `VisibleStages` 已有机制不动；PRD §13.11.9 写死 `OperatorName` 只作标注不做权限判断；屏会话/账号级划单权限归 §13.11.2 卡 |
| `/api/Pos/*` 入站、`/api/Admin/voids`、`/api/Admin/soldouts`、`/api/Admin/unable-to-cook`、`/api/Admin/crossday/close` 业务逻辑 | **不改** | 只加 `.RequireAdminPermission(VOID_SOLD_OUT_RECOVER)` 标注；handler / Outbox 载荷 / 错误码零改 |
| `/api/Admin/*` 的 **GET** 读端点（terminals/stations/tables/dishes/overview） | **本卡不加鉴权** | 见 D5 + 未决 U3（SetupWindow 探活依赖）；后续卡随向导一起锁 |
| SignalR Hub（`/hub/KdsHub`、`KdsHubAccessMiddleware`、分组、`LineCompleted`/`LineReverted`/`ConfigChanged`） | **不改** | 终端的 `terminalId` + `deviceKey` 鉴权语义不变 |
| `Kds.Workflow`、`Kds.Core` 既有策略/状态机 | **不改** | 只新增 `Kds.Core/Auth/*` 与 `ErrorCode` 只增 3 个成员 |
| `Kds.App`（`ScreenWindow` / `AdminWindow` / `SetupWindow` / `CliParser` / `ScreenProfile`） | **不改** | `SetupWindow` 的 `GET /api/Admin/terminals` 因读端点未锁而继续可用；`AdminWindow` 打开的 `admin.html` 自带门禁页（首屏是登录页，探活只看 HTTP 200）；kiosk 内点【管理端】仍在本 WebView 内导航（未决 U5） |
| `PrototypeStaticSite` 静态托管（`/app.html`、`/admin.html`、`/admin` 302） | **不改** | 静态壳不含数据；门禁在页面 + API（D5） |
| 开发 CORS 策略 `KdsDevCors`（`AllowAnyOrigin`，无 `AllowCredentials`） | **不改** | 跨源拿不到 Cookie（D8） |
| 26 个事件 schema（`docs/Prd/schema/*`） | **不改** | `common.schema.json` 的 `ErrorCode` 闭集**已含**三码，无需改 |
| `StoreConfig` / `StoreState` 投影 | **不改** | 会话闲置/锁定时长直接读 `StoreConfig`（DB 单行，登录/校验低频路径，不在红线 1 热路径） |
| 种子 `SeedData` | **不改** | 仍不写任何口令哈希；`admin`/`operator` 保持 `PasswordHash=null`（未决 U1 决定初始口令由哪张卡落） |

### 5.3 文档联动（PM 排卡）

| 文档 | 需补内容 |
|---|---|
| `KDS-07-数据库与数据字典.md` | §9.15e 加 `EventType` 行（§3.8 原文）；`FailReason` 闭集 +`NotAdmin`（只增）；§9.15f `RevokedReason` 闭集 +`IdleTimeout`/`Expired`/`Disabled`（只增）；附录 9A 列数按 07 现口径 +1 |
| `KDS-08-接口契约.md` | §10.6 错误码表加 `AUTH_REQUIRED`(401) / `AUTH_FAILED`(401) / `FORBIDDEN`(403) 三行；§10.8.1 加 `POST /api/Auth/AdminAccess`（进入管理端留痕）+ 注明 Login/Logout/Me 的 Cookie 名、会话时长、CSRF 头、统一错误；§10.8.2 `LoginLogs` 补参数/响应/权限（Owner）；文末端点计数 `95 端点 / 98 方法` → `96 / 99`（+AdminAccess） |
| `KDS-10-终端与NFR.md` | §13.11.3 / §13.11.6 / §13.11.7 补：Cookie 名 `Kds.AdminSession`（会话 Cookie）、`X-Kds-Request: 1` 覆盖范围（`/api/Auth/*` + `/api/Admin/*` 非 GET）、留痕 `LoginLog.EventType`（`Login`/`AdminAccess`）；§13.11.5 权限表脚注：11 项拆分口径（P01..P11） |
| `KDS-00-版本记录.md` | 追加一行（按 00 号文件规则只在 00 追加） |
| 两份 DDL | `LoginLog.EventType`（§3.8 原文） |
| `KDS-UI清单与原型说明.md` | B-01 登录页说明补「后端 `POST /api/Auth/Login` + 统一错误 + 5 次锁定」；作业屏顶栏「管理端」入口补「需管理端登录（弹窗）」 |

### 5.4 建议拆卡（供 PM 参考）

| 卡 | 内容 | 依赖 |
|---|---|---|
| A 数据 + 核心 | `LoginLog.EventType`（DDL×2 / 07 / EF 迁移）+ `ErrorCode` 三码 + `Kds.Core/Auth/*`（口令哈希 / 令牌 / 权限矩阵）+ Core 单测 + 文档联动 | — |
| B 服务端 | `AuthContracts` + `AuthService` + `AdminAuthMiddleware` + `AuthEndpoints` + 17 写端点标注 + `KdsApiHost` 装配 + `KdsApiTestHost` 预适配 + Api 测试（§4 用例） | A |
| C 前端 | `app.html` 入口 + 登录弹窗；`admin.html` 门禁/真登录/真退出/401/角色隐藏 | B（契约可并行） |
| D 可选 | `admin.html` 「登录日志」页（`GET /api/Admin/LoginLogs`，Owner 可见） | B/C |

---

## 6. 验证 / 验收清单（实施卡 & tester 用）

1. **构建/测试**：`dotnet build Kds.sln -c Release` 0 警告 0 错误；`dotnet test Kds.sln -c Release` 全绿并附原始输出；既有 1239 条不回归（Core 962 / Workflow 37 / App 20 / Infrastructure 27 / Api 193）+ 新增测试数报出。
2. **数据层**：隔离 SQLite 从旧库迁移 → `PRAGMA table_info(LoginLog)` 含 `EventType`、存量行值 `'Login'`；表数 29 / 索引 72 不变；新库种子 `admin`/`operator` 仍 `PasswordHash IS NULL`。
3. **API 契约（curl 序列，带 `-c/-b` cookie jar）**：
   - `GET /api/Auth/Me`（无 cookie）→ 401 `AUTH_REQUIRED`；
   - `POST /api/Auth/Login`（无 `X-Kds-Request`）→ 403 `FORBIDDEN` / `MissingCsrfHeader`；
   - 写入合法哈希后 `POST /api/Auth/Login`（带 `X-Kds-Request: 1`）→ 200 + `Set-Cookie: Kds.AdminSession=…; HttpOnly; SameSite=Lax`（无 Max-Age/Expires）；
   - 错口令 ×5 → 5 次响应体完全相同；`UserAccount.LockedUntil` 已写、`FailedLoginCount=0`；第 6 次（带正确口令）仍 401、`LoginLog.FailReason=LockedOut`；
   - `GET /api/Auth/Me`（带 cookie）→ 200 含 `Permissions`；`POST /api/Auth/Logout` → 200 且再 Me → 401；
   - `POST /api/Admin/terminals`（无 cookie）→ 401；带 cookie 无 CSRF 头 → 403 `MissingCsrfHeader`；Viewer 会话 → 403 `MissingPermission:CONFIG_EDIT`；Manager 会话 `POST /api/Admin/voids` → 非 403；Owner → 200/业务错；
   - `GET /api/Admin/LoginLogs`（Owner）→ 有 `Login`/`AdminAccess` 行，字段齐全、无口令；Manager → 403。
4. **前端（浏览器实测，1440 宽 + 六语抽检）**：
   - 作业屏点【管理端】→ 弹「管理端登录」窗；错口令 → 统一提示、5 次后倒计时；正确 → 跳 `admin.html` 并直接进（不再登录）；取消 → 留在作业屏；
   - 直接开 `admin.html`（清 cookie）→ 先校验态再 B-01 登录页；`?view=terminals` 未登录 → 登录页，登录后落到终端管理；F5 → 直接进（不重登）；
   - 管理端【退出】→ 回登录页且 `Set-Cookie` 清空；手改 `UserSession.RevokedAt` 后点任意页 → 回登录页「登录已过期，请重新登录」而非红色「连不上服务端」条；
   - 以 `Manager`/`Viewer` 登录 → 导航只显示其权限内页面（配置/账号项隐藏）；顶栏显示 `角色 · 显示名`；
   - 页面 JS 0 报错；既有的概览图表 / 终端窗口按钮开关保存 / 语言切换 / 双主题不受影响。
5. **留痕核对（直查库）**：`LoginLog` 中登录成功/失败/锁定/进入管理端各有对应 `EventType`+`FailReason`+`SessionId`+`IpAddress`+`UserAgent`；`UserSession` 会话行 `SessionType=Admin`、`ExpiresAt-CreatedAt=12h`；`grep -r "<测试口令>" <DataRoot>/logs <DataRoot>/data` 无命中。
6. **回归**：`GET /api/Admin/does-not-exist` 仍 404；`/api/Terminal/{id}/ActiveItems|Poll|Bump|Undo`、`/api/Pos/events`、`/hub/KdsHub` 无 cookie 行为不变；`Kds.App` 的 `SetupWindow` 测试连接（`GET /api/Admin/terminals`）与 `AdminWindow` 探活（`/admin.html`）仍 200。

---

## 7. 未决问题（需 PM 或用户拍板）

| # | 问题 | 备选 | 建议 |
|---|---|---|---|
| **U1** | **初始口令从哪来**：种子 `admin` 的 `PasswordHash=null`（且 `MustChangePassword=true`）→ 本卡做完后**装完没有任何账号能登录**（登录一律统一 401、`FailReason=MustChangePassword`）。§13.12 向导第 5 步与 `Kds.DbSetup.exe` 重置管理员均不在本卡 | (a) 并入 §13.12 向导最小子集（`POST /api/Admin/Setup/Init` 只写首个 Owner 口令）；(b) 本机运维脚本写库（调 `PasswordHasher`，**不进 HTTP 面**）；(c) 本卡内加未鉴权「首次设口令」端点 | 建议 **(b)** 作为本卡配套（不新增未鉴权 HTTP 面；脚本/测试同一 `PasswordHasher`）；(a) 留给向导卡。**若选 (c) 需明确仅在「不存在已设口令的启用 Owner」时可用并限本机**，风险高、不推荐。**此项不决，本卡在真机上无法演示登录** |
| **U2** | 「11 项权限矩阵」口径：版本记录与卡面写 11 项，PRD §13.11.5 实表 **10 行**（首行「作业屏划单 / 撤销自己的操作」并列） | (a) 按本方案把首行拆两项 = P01..P11（10 行→11 项）；(b) 保持 10 行、码只到 P10 | 建议 **(a)**，并在 00/10 号文件注明拆分口径（本方案 §3.10 已给表）；请 PM 确认 |
| **U3** | 读端点（`GET /api/Admin/terminals`、`stations`、`tables`、`dishes`、`overview`）何时加会话校验 | (a) 本卡不加（本方案），紧接一张卡随 `Kds.App` `SetupWindow` 改造（改走 `/api/Admin/Setup/*` 或 Web 向导）一起锁；(b) 本卡一并锁（需同时改 `Kds.App/Views/SetupWindow.xaml.cs` 并新增 Setup 探活通道） | 建议 **(a)**：本卡写端点已强制，读泄漏面=配置/概览；把「锁读 + 向导探活」作为一张独立卡，避免把 `Kds.App` 拖进本切片 |
| **U4** | 管理端是否要「登录日志」页面（`GET /api/Admin/LoginLogs` 的 UI） | (a) 本卡不做页面（只做端点 + 留痕，验收直查库/curl）；(b) 打包一个简单 `loginlogs` 页（Owner 可见，表格：时间/事件/账号/结果/原因/IP/SessionId） | 建议 **(a)** 本卡只做端点（文档/API 可验收）；(b) 作为拆卡 D（可选）——PRD UI 清单无对应 B 屏号 |
| **U5** | `Kds.App` 作业屏壳（kiosk）里点【管理端】：现状是在同一 WebView 内导航，作业屏会变成管理端页面；若将来改为唤起独立 `AdminWindow`，两者 WebView2 数据目录不同（`webview2\<profile>` vs `webview2\admin`）→ **Cookie 不共享，需在管理端窗里再登录一次** | (a) 本卡不动（保持同 WebView 内导航）；(b) 壳专项卡改为唤起 `AdminWindow`/外部浏览器 | 建议 **(a)** 本卡不动、记录为已知边界；由壳专项卡决定 |
| **U6** | `MustChangePassword=true` 是否阻断进入管理端（本卡只回传标志）；`ChangePassword` 端点（§10.8.1）也不在本卡 | (a) 本卡不阻断（仅提示条 + 回传标志），改密/踢下线归改密卡；(b) 阻断（登录成功但只许跳改密页 → 需要 `ChangePassword` 一并做） | 建议 **(a)**：保持切片边界；若 PM 认为「首登强制」必须闭环，则需再合一张「`ChangePassword` + 强制改密页」卡 |
| **U7** | 管理端会话 Cookie 生命周期确认：会话 Cookie（关浏览器即失效，对齐 §13.11.1「每次浏览器新开需登录」）vs 12h 持久 Cookie（关浏览器再开免登） | (a) 会话 Cookie（本方案）；(b) 持久 Cookie `Max-Age=43200` | 建议 **(a)**；改 (b) 只改 `Set-Cookie` 一处 + §3.1 文字。注意 WebView2/Chrome「继续上次会话」可能恢复会话 Cookie，服务端 30min 闲置 + 12h 绝对上限兜底不受影响 |
| **U8** | 是否给「关闭鉴权」的配置开关（开发/演示用） | (a) 不设（本方案，默认强制）；(b) `Kds:Auth:Enforce` 默认 true，dev 可关 | 建议 **(a)**：默认关闭的安全开关迟早被带到生产；测试用宿主预置会话（D11）解决 |

---

## 8. 变更记录

- `2026-12-17` architect（卡 t_fbeea93e）建立本方案，基线 `06ff1df`；未改 `src/`、`docs/Prd/`、`schema/`、DDL、`docs/ProtoType/`。基线实测 1239 测试全绿（Core 962 / Workflow 37 / App 20 / Infrastructure 27 / Api 193）。
