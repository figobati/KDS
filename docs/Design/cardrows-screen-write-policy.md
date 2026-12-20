# CardRows（每卡行数）屏端写入策略裁决：作业屏自写窄端点 + deviceKey 鉴权

> **卡**：t_73418886（architect 架构方案卡）· **基线**：`b16b219`（分支 `kds/t_73418886-cardrows-vs`）
> **产出**：本文件。**本卡只出方案**，不改 `src/`、`docs/Prd/`、`schema/`、DDL、`docs/ProtoType/`；实施由 PM 拆卡后按本文执行。
> **上游事实**：后端卡 `t_00bd1a97` 已提交（commit `eb5e132`，分支 `wt/t_00bd1a97`）：`TerminalConfig.CardRows INTEGER NOT NULL DEFAULT 0` + 迁移 `20261220154403_AddCardRows` + 管理端窄写端点 `PUT /api/Admin/terminals/{uid}/CardRows` + `AdminTerminalRequest.CardRows`（可空，省略保持原值）+ `GET /api/Terminal/{id}/Config` 下发 `CardRows` + `ConfigChanged` 载荷含 `CardRows` + `TerminalCardRowsTests`（512 行）。前端卡 `t_fafcbaab`（app.html + admin.html，未提交）因「屏端无管理端会话写不进 CardRows」escalate 到本卡。
> **真值顺序**（冲突时按此裁决）：用户拍板需求（「每个作业屏可独立设置桌台卡片的行数」+ 澄清「作业屏设置页 + 管理端终端设置页都读/写本屏 CardRows」）→ 本方案 §2 决策 → `docs/Design/screen-window-controls-config.md`（上一同族配置方案）→ `docs/Design/admin-access-gate.md` → PRD §13.11 / §10.5 / §10.8 → 现有代码。

---

## 0. 方案摘要

1. **裁决：走路径 1「屏端可写」**——新增作业屏侧窄写端点 **`PUT /api/Terminal/{terminalId:guid}/CardRows`**，与既有管理端 `PUT /api/Admin/terminals/{uid:guid}/CardRows` 并存；**屏端写入不依赖管理端会话/Cookie**。凭据 = 终端 `deviceKey`（请求头 `X-Kds-DeviceKey`），校验口径**逐字对齐**现有 `/hub/KdsHub` 接入闸门（`KdsHubAccess`）：该终端 `TerminalConfig.DeviceKey` 配置了非空值 → 头必带且必须一致（否则 401 `UNAUTHORIZED` `Reason=DeviceKeyMismatch`）；未配置 → 放行（与现有 `/api/Terminal/*` 读端点同口径，强校验归 §13.11.2 屏会话专项卡）。**无会话屏端写 = 允许**，不返回鉴权错误。
2. **单一写路径**：屏端与管理端共用同一段写逻辑（校验 `0..4` → 值变化才 `ConfigVersion+1` → `ReloadProjectionAsync` → 只推本终端组 `ConfigChanged`）；仅 `UpdatedBy` 不同（屏端 `"Terminal"` / 管理端 `"Admin"`）。**后端 t_00bd1a97 已落的迁移/字段/管理端端点/Config/ConfigChanged 全部保留，零回滚**。
3. **app.html 语义收紧**：设置页改「每卡行数」→ 调 `PUT /api/Terminal/{terminalId}/CardRows`（`KDS_API.deviceKey` 非空时带 `X-Kds-DeviceKey`；**不带** `X-Kds-Request`、**不依赖** Cookie）；**以服务端响应为准**：成功 → 应用响应里的 `CardRows`/`ConfigVersion`；**失败 → 控件回滚到最后一次服务端确认值 + toast「保存失败：…」**，废除现在「本屏已生效、写回服务端失败仅提示」的本地分叉口径。
4. **否决路径 2（屏端只读）**：与澄清口径「app.html + admin.html 都读/写本屏 CardRows」直接冲突；操作员站在屏前调行数是纯显示工效动作，逼去管理端登录绕路。
5. **否决路径 3（改终端 localStorage）**：违反 AGENTS 红线 6「终端不把配置存 localStorage」与 v2 设计 D15「业务配置全在 Master」；管理端 `admin.html` 写不到别机的 localStorage（澄清第 2 条落空）；且要回滚 `eb5e132` 的 15 个文件 + 已提交迁移（需 DropColumn 下行迁移）+ 512 行测试，代价最大。

---

## 1. 现状盘点（基线 `b16b219` + `eb5e132`，均已核对）

| # | 事实 | 证据 |
|---|---|---|
| 1 | 后端 `CardRows` 已全链落：`TerminalConfig.CardRows`（int，0=自动 / 1~4=固定，默认 0）；EF 映射 + SQLite 迁移 `20261220154403_AddCardRows`（仅 `AddColumn`）；`SeedData` 与 `CreateTerminalAsync` 默认 0 | `src/Kds.Infrastructure/Persistence/Entities/TerminalConfig.cs`、`Migrations/Sqlite/20261220154403_AddCardRows.cs`、`Seed/SeedData.cs`（`wt/t_00bd1a97`，commit `eb5e132`） |
| 2 | `TerminalState`/`SnapshotLoader` 投影含 `CardRows`；`GET /api/Terminal/{id}/Config` 返回 `TerminalConfigResponse{ErrorCode,TerminalId,ConfigVersion,IsEnabled,EnableScreenWindowControls,CardRows}`；`ConfigChangedDto{TerminalId,ConfigVersion,EnableScreenWindowControls,CardRows}` 只推 `terminal:{uid:N}` 组 | `src/Kds.Api/Snapshot/SnapshotModels.cs`、`Services/TerminalConfigService.cs`、`Contracts/TerminalContracts.cs`、`Contracts/PollContracts.cs`、`Services/AdminCommandService.cs#PushConfigChangedAsync`（`eb5e132`） |
| 3 | 管理端窄写端点 `PUT /api/Admin/terminals/{uid:guid}/CardRows` 已落：body `AdminTerminalCardRowsRequest{int? CardRows}`；`RequireAdminPermission(AdminPermission.ConfigEdit)`（Cookie `Kds.AdminSession` + `X-Kds-Request: 1`）；校验 `CardRowsRequired` / `CardRowsOutOfRange` / `TerminalNotFound:{uid}`；幂等（同值不写库/不递增/不重载/不推送）；写路径 `ConfigVersion += 1` → `ReloadProjectionAsync` → `PushConfigChangedAsync` → 返回 `AdminWriteResponse<AdminTerminalDto>` | `src/Kds.Api/Endpoints/AdminCommandEndpoints.cs`、`Services/AdminCommandService.cs#UpdateTerminalCardRowsAsync`、`Contracts/AdminContracts.cs`（`eb5e132`） |
| 4 | 管理端整块端点 `POST/PUT /api/Admin/terminals`：`AdminTerminalRequest.CardRows` 可空——**省略保持原值**（不重置）、显式给出则校验 `0..4`；`AdminTerminalDto.CardRows` 只读字段 | `eb5e132` diff：`AdminCommandService.cs` L100/L190/L1179/L1271 |
| 5 | 管理端鉴权中间件**只管 `/api/Auth/*` 与 `/api/Admin/*`**（按端点 `AdminEndpointPolicy` 元数据生效）；`/api/Terminal/*` 完全不经过它 | `src/Kds.Api/Auth/AdminAuthMiddleware.cs:16-40`、`KdsApiHost.cs:194` |
| 6 | 屏端 REST 通道**无任何鉴权**：`ActiveItems`/`Poll`/`Config`/`Completed`/`Bump`/`Undo` 都不校验 `deviceKey`（`Config` 注释明写「deviceKey 不在本端点校验，强校验归鉴权专项卡」） | `src/Kds.Api/Endpoints/KdsEndpoints.cs:40-120`、`Services/TerminalConfigService.cs` 注释 |
| 7 | **Hub 通道已有 `deviceKey` 口径**：`/hub/KdsHub?terminalId=&deviceKey=`，接入前（WebSocket 升级之前）校验——终端不存在 401 `UNAUTHORIZED` `TerminalNotFound`；停用 403 `TERMINAL_DISABLED`；`DeviceKey` 非空且连不匹配 → 401 `UNAUTHORIZED` `DeviceKeyMismatch`（`string.Equals(..., StringComparison.Ordinal)`）；`DeviceKey` 为空/空白 → 放行 | `src/Kds.Api/Realtime/KdsHubAccess.cs:55-95`、`Realtime/KdsHub.cs:60-80` |
| 8 | 作业屏页 `app.html`：`KDS_API.deviceKey` 来自 URL query（壳 `ScreenUrl.BuildScreenUrl` 从 `ScreenProfile.DeviceKeyProtected` 解密后拼入，**不落 localStorage**）；`KDS_API.terminal` 来自 query 或 localStorage；Hub 连接 URL 带 `&deviceKey=`；`uiConfig` 现为 `{configVersion, enableScreenWindowControls}`，无 `cardRows`（t_fafcbaab 工作区已加） | `docs/ProtoType/app.html:2195-2210, 2283, 2938-2944`、`src/Kds.App/Core/ScreenUrl.cs:19-49`、`src/Kds.App/App.xaml.cs:158-167` |
| 9 | 前端卡 t_fafcbaab 未提交工作区现状：`pushCardRows(n)` POST 到 `PUT /api/Admin/terminals/{terminalId}/CardRows` + `credentials:'same-origin'` + `X-Kds-Request: 1`，**依赖管理端 Cookie**；失败时「本屏已生效，写回服务端失败：…」仅 toast；成功读 `body.Item.CardRows` | `D:\work\KDS\.worktrees\t_fafcbaab` `git diff docs/ProtoType/app.html`（`pushCardRows` / `set:cardRowN` 分支） |
| 10 | 管理端网页 `admin.html` 已接 `PUT /api/Admin/terminals/{uid}/CardRows` 写法（窄写开关同一套 `admSendJson`）；管理端不是 Hub 客户端（收不到 `ConfigChanged`），状态以响应 `Item` 回填 | `docs/ProtoType/admin.html`（t_fafcbaab 工作区 diff） |
| 11 | 错误码闭集：`UNAUTHORIZED`(401) / `TERMINAL_DISABLED`(403) / `VALIDATION_FAILED`(400) 均在 `Kds.Core.Domain.Enums.ErrorCode` 且被现有屏端端点使用；`AUTH_REQUIRED`/`FORBIDDEN` 是管理端会话专用码 | `src/Kds.Core/Domain/Enums/ErrorCode.cs`、`Kds.Api/Contracts/ApiContracts.cs` |
| 12 | 红线：AGENTS「红线 6 终端不直连数据库、不把配置存 localStorage」「D15 业务配置全在 Master，终端只持只读缓存」「配置全在 Master `TerminalConfig`」；PRD §13.11.2「屏会话/无感登录（屏账号 `Operator` + PIN + 长期令牌）」**尚未落地**（admin-access-gate D12 明确不在其切片） | `AGENTS.md`、`docs/Design/v2-windows-service-wpf-shell.md` D15、`docs/Design/admin-access-gate.md` D12 / §13.11.2 |

**结论**：缺的只有「屏端写本屏 CardRows 的入口」。传输面（`/api/Terminal/{id}/…`）与鉴权素材（`deviceKey` 在 Hub 已用、`KDS_API.deviceKey` 页面已有）都现成；**不需要新表、新列、新迁移、新会话体系、新推送通道**。

---

## 2. 关键决策（选了什么 + 为什么不选另一个）

| # | 决策 | 选型 | 理由 / 被否决方案 |
|---|---|---|---|
| **D1** | 三条路径裁决 | **路径 1：屏端可写**——新增 `PUT /api/Terminal/{terminalId}/CardRows`，与管理端窄写端点并存；**屏端不要求管理端会话** | ① 澄清口径「作业屏设置页 + 管理端终端设置页**都读/写**本屏 CardRows」——路径 2（屏端只读）直接违背，且操作员调卡片行数是站屏前的显示工效动作，逼去管理端登录再找终端是反向体验 → **否决路径 2**。② 路径 3（localStorage）撞 AGENTS 红线 6「终端不把配置存 localStorage」与 D15「业务配置全在 Master」；管理端 `admin.html` 在另一台机器上写不到屏的 localStorage → 澄清第 2 条落空；还要回滚 `eb5e132` 15 个文件 + 已提交迁移（补 DropColumn 迁移）+ 512 行测试 → **否决路径 3**。③ 路径 1 只改 `TerminalConfig` 的**一列纯显示值**（`0..4`），路径里带 `terminalId` 天然限定本屏，写入面极小；且后端卡已把该列做全，路径 1 是增量最小、可逆（不想要时删一个端点即可，迁移/字段不受影响）。 |
| **D2** | 屏端写鉴权口径 | **`X-Kds-DeviceKey` 请求头**；校验逻辑复用 Hub 现行口径：`string.IsNullOrWhiteSpace(terminal.DeviceKey)` → 放行；否则必须 `Ordinal` 相等，缺失/不符 → `401 UNAUTHORIZED` `Reason="DeviceKeyMismatch"` | ① 不选「管理端 Cookie + `X-Kds-Request`」：无会话屏写不进去正是本次缺口；把一块屏的显示行数提升成管理员权限，无人值守 kiosk 每次调行数要登管理端 → **否决**（若用户坚持要管理员权限，直接走路径 2 还更一致）。② 不新造屏端令牌/会话：PRD §13.11.2 屏会话（屏账号 `Operator` + PIN + 长期令牌）未落地，本卡不抢跑鉴权专项的凭据体系；等 §13.11.2 落地后屏端端点统一换屏会话凭据，**本文契约的形状（路径/请求/响应/错误码）不变，只换凭据载体**。③ 不选「复用 Config 下发通道（Hub 入站方法）」：Hub 是**服务端→客户端**单向推送，加 Hub 入站方法违背 `screen-window-controls-config.md` D3「不新增 Hub 入站方法」的既有口径，且 Hub 的错误信封/测试面与 REST 不统一 → **否决**。④ `deviceKey` 是屏已在用的终端绑定密钥（Hub 用了同一把、壳从 `ScreenProfile.DeviceKeyProtected` 解密拼 URL、`app.html` 已有 `KDS_API.deviceKey`），无需新增任何配置项。⑤ 不要求 `X-Kds-Request`：该头是 Cookie 会话的 CSRF 防线（PRD §13.11.7），本端点不用 Cookie（非环境凭据），自定义头 `X-Kds-DeviceKey` 本身跨站表单也设不了 → 无 CSRF 面。 |
| **D3** | 端点路径与命名 | **`PUT /api/Terminal/{terminalId:guid}/CardRows`**，body `{ "CardRows": 2 }`，成功响应**复用 `TerminalConfigResponse`**（与 `GET .../Config` 同形同义） | ① 与 `PUT /api/Admin/terminals/{uid:guid}/CardRows` **同形**（单列子资源窄写），命名/动词一致；② REST 风格与同组 `/api/Terminal/{id}/Bump`、`/Undo` 一致（POST 动作用动词，单列配置用 PUT 子资源）；③ **不改** `GET /api/Terminal/{id}/Config`（只读）；不把它扩成 `PUT /Config` 整块写——整块写会多一个「改哪些字段」的并发/误伤面，也违背窄写先例（window-controls D3 否决整块覆盖的理由同源）；④ **不改**任何已有请求/响应形状（`TerminalConfigResponse` 已是 `CardRows` 版本）。 |
| **D4** | 响应契约 | 成功 200 直接回 `TerminalConfigResponse{ErrorCode:"OK", TerminalId, ConfigVersion, IsEnabled, EnableScreenWindowControls, CardRows}`（**不是** `AdminWriteResponse` 的 `Item` 信封） | 屏端一次 PUT 往返即可拿到新 `ConfigVersion` 与新 `CardRows`，前端无需再 `GET /Config`；字段名与 `GET /Config` 完全相同 → `app.html` 的 `loadUiConfig` 与写后应用共用同一套解析/归一化逻辑（`normCardRows`）。 |
| **D5** | 错误码 | **不新增 `ErrorCode` 枚举值**。沿用 `UNAUTHORIZED`(401) / `TERMINAL_DISABLED`(403) / `VALIDATION_FAILED`(400)；`Reason` 复用管理端同名串 `CardRowsRequired` / `CardRowsOutOfRange`，终端侧沿用 `TerminalNotFound` / `DeviceKeyMismatch` | 错误码只增不改（红线 3）；理由串是 `Reason` 不是枚举。`TerminalNotFound`/`DeviceKeyMismatch`/`TERMINAL_DISABLED` 已在 `KdsHubAccess` 与 `GET /Config` 使用，逐字一致，屏端可统一处理（401 → 重新绑定/提示；403 → 停用）。 |
| **D6** | 校验顺序 | `terminalId` 查快照（401 TerminalNotFound）→ `IsEnabled`（403 TERMINAL_DISABLED）→ `deviceKey`（401 DeviceKeyMismatch）→ body 必填/范围（400）→ 写库 | 与 `KdsHubAccess`（先终端/停用/再 deviceKey）和 `GET /Config` 口径一致；不合法终端不发任何写；body 类型错（`"2"`）由框架 JSON 绑定先行 400（与现有端点同口径，**不得静默转成 0**）。 |
| **D7** | 写路径复用 | 屏端与管理端**共用同一段写逻辑**：抽出共享私有方法（如 `ApplyTerminalCardRowsAsync(Guid uid, int cardRows, string updatedBy, DateTimeOffset now, CancellationToken ct)`），两个入口各自做各自的鉴权/校验后调用 | 「值变化才 `ConfigVersion+1` / `ReloadProjectionAsync` / `PushConfigChangedAsync` / 幂等」只允许有一份实现；`updatedBy` 屏端 `"Terminal"`、管理端 `"Admin"`（`UpdatedBy` 是自由文本列，本行即该屏，不需要再带终端码/人名）。 |
| **D8** | 并发冲突口径 | **沿用现有 `WindowControls` 口径，不引入新锁**：单列 last-writer-wins；推送取自**刷新后快照**的当前值；`app.html` 应用 `ConfigChanged` 时加一条 `payload.ConfigVersion >= uiConfig.configVersion` 的版本护栏（滞后推送忽略） | ① `CardRows` 是单标量列，两笔写各自只赋值这一列 + `ConfigVersion+1`，不会互相抹掉别的列；② 现有管理端写端点已是 EF 实体读改写（非 `ExecuteUpdate` 原子自增），本卡不为一个显示偏好单独上乐观锁/行锁（window-controls 边界 20 已定同口径）；③ 极端交错时可能 1 拍旧值，下一次全量 `refresh()` 重拉 `/Config` 收敛；④ 版本护栏挡住「后到的旧推送」。 |
| **D9** | app.html 失败语义 | **服务端是唯一真源**：成功 → 应用响应值；**失败 → 控件回滚到 `uiConfig.cardRows`（最后一次服务端确认值）+ toast**；取消「本屏已生效、写回失败仅提示」这种本地分叉 | 本卡要闭合的缺口正是「仅本屏 local 生效、刷新后被 `/Config` 覆盖回服务端值」——留着本地分叉就是留着那个 bug。`S.set.cardRowN` 与 `SET_KEY` 里那份 `cardRowN` 仅作**服务端值的 UI 投影 / 首屏占位**（`/Config` 到达即被 `applyCardRows` 覆盖），写失败不得把它当兜底真值。 |
| **D10** | 管理端 / 其它面 | `admin.html` **不动**（继续走 `PUT /api/Admin/terminals/{uid}/CardRows`：管理端会话 + `X-Kds-Request: 1` + `CONFIG_EDIT`）；`Kds.App` 壳、`ScreenProfile`、`ScreenUrl`、Hub、`AdminAuthMiddleware`、CORS 全部**不动** | 管理端端点与页面已能用（t_fafcbaab 已实现）；屏端写不经过壳（`deviceKey` 早已在 URL 里）。 |
| **D11** | 文档联动 | PM 排卡时同步：PRD 08 §10.5 端点表加 `PUT /api/Terminal/{terminalId}/CardRows`（只改本屏 CardRows；deviceKey 口径；幂等；`ConfigVersion+1` + 推 `ConfigChanged`）+ `GET .../Config` 响应示例加 `CardRows`；07 §9.2 加 `CardRows` 行（若 t_00bd1a97 未补）；UI 清单 app.html 设置页 CardRows 说明；00 号文件追加一行 | 架构卡不改 PRD（只出原文，见 §3）。 |

---

## 3. 接口契约（可直接贴进实现卡）

### 3.1 端到端时序

```
app.html 设置页「每卡行数」选择 N
  └─ PUT /api/Terminal/{terminalId}/CardRows  (X-Kds-DeviceKey: <KDS_API.deviceKey，非空时>)
        └─ 快照校验：终端存在 → 启用 → deviceKey（配置了才校验）
        └─ body 校验：CardRows 必填、0..4
        └─ 共享写路径 ApplyTerminalCardRowsAsync(uid, N, "Terminal", now, ct)
              ├─ 同值 → 直接返回当前状态（不写库/不递增/不重载/不推送）
              └─ 值变化 → UPDATE TerminalConfig(CardRows, ConfigVersion+1, UpdatedAt, UpdatedBy)
                        → ReloadProjectionAsync（SnapshotLoader.Load → snapshot.Load → journal.Reset）
                        → PushConfigChangedAsync(uid) 只推 Group(terminal:{uid:N})
        └─ 200 TerminalConfigResponse（读刷新后快照）
  └─ 成功：uiConfig.cardRows = 响应 CardRows；uiConfig.configVersion = 响应 ConfigVersion；重绘
     失败：控件回滚到 uiConfig.cardRows（最后服务端确认值）+ toast「保存失败：<Reason>」
（同屏其它标签页 / 另一台屏读到本屏：走既有 ConfigChanged → 仅当 TerminalId 等于本屏时应用）
```

### 3.2 请求

```http
PUT /api/Terminal/2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a/CardRows HTTP/1.1
Content-Type: application/json
Accept: application/json
X-Kds-DeviceKey: <该终端 TerminalConfig.DeviceKey 的明文；仅当该终端配置了非空 DeviceKey 时必须带>
```

```json
{ "CardRows": 2 }
```

- `Content-Type: application/json` 必须；JSON **PascalCase**（既有 `ConfigureHttpJsonOptions`）。
- **不带** `X-Kds-Request`，**不读** Cookie（`credentials: 'omit'` 亦可）；该端点**不挂** `RequireAdminPermission` / `AdminEndpointPolicy`（它不在 `/api/Admin/*` 下，`AdminAuthMiddleware` 不会介入）。
- `X-Kds-DeviceKey` **不落 URL、不落日志、不进响应/异常消息**（日志只记 `terminalId`，与 `KdsHubAccess` 同格式）；`Url` 里的 `deviceKey` 已由 `ScreenUrl.Redact` 脱敏，不在本卡范围。

C# 契约（`src/Kds.Api/Contracts/TerminalContracts.cs`）：

```csharp
/// <summary><c>PUT /api/Terminal/{terminalId}/CardRows</c> 请求：作业屏写本屏「每卡行数」，只改这一列。</summary>
/// <remarks>
/// 字段缺失 / <see langword="null"/> → <c>VALIDATION_FAILED</c>（<c>CardRowsRequired</c>），不得把缺失当 <see langword="0"/>；
/// 越界（不在 <c>0..4</c>）→ <c>VALIDATION_FAILED</c>（<c>CardRowsOutOfRange</c>）。
/// </remarks>
public sealed class TerminalCardRowsRequest
{
    /// <summary>每卡行数（必填，int：<c>0</c> = 自动按卡片高度算，<c>1~4</c> = 固定行数）。</summary>
    public int? CardRows { get; init; }
}
```

> 形状与 `AdminTerminalCardRowsRequest` 逐字段相同；实现可让两者共用一个类型（放中性文件）或各自保留，**JSON 形状与 `Reason` 串不得变**。

### 3.3 成功响应 `200`（= 既有 `TerminalConfigResponse`，字段与 `GET /api/Terminal/{id}/Config` 完全一致）

```json
{
  "ErrorCode": "OK",
  "TerminalId": "2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a",
  "ConfigVersion": 8,
  "IsEnabled": true,
  "EnableScreenWindowControls": false,
  "CardRows": 2
}
```

- `ConfigVersion`：值变化时为「写前版本 + 1」；同值幂等时为当前版本（不变）。`IsEnabled` 恒 `true`（停用已被 403 拦掉）。`EnableScreenWindowControls` 为原值（本端点不碰）。

### 3.4 错误表（闭集，不新增 `ErrorCode`）

| # | 情形 | HTTP | `ErrorCode` | `Reason` | 副作用 |
|---|---|---|---|---|---|
| 1 | `terminalId` 不在快照（未知 / 已软删） | 401 | `UNAUTHORIZED` | `TerminalNotFound` | 无（与 `GET /Config`、`KdsHubAccess` 同口径） |
| 2 | 终端已停用（`IsEnabled=false`） | 403 | `TERMINAL_DISABLED` | `null` | 无 |
| 3 | 该终端 `DeviceKey` 非空（去空白后非空），而 `X-Kds-DeviceKey` 缺失 / 空白 / 值不等 | 401 | `UNAUTHORIZED` | `DeviceKeyMismatch` | 无（**头比较用 `StringComparison.Ordinal`**，空白 `DeviceKey` 视为未配置） |
| 4 | body 缺 `CardRows` / 显式 `null` | 400 | `VALIDATION_FAILED` | `CardRowsRequired` | 无（不得当 0） |
| 5 | `CardRows` 不在 `0..4`（`-1` / `5` / `99` …） | 400 | `VALIDATION_FAILED` | `CardRowsOutOfRange` | 无 |
| 6 | `CardRows` 不是整数（`"2"` / `2.5` / `true`） | 400 | 框架 JSON 绑定失败（与现有端点同口径） | — | 无（不得静默转换） |
| 7 | 快照有、库行已不存在/软删（极端竞态） | 401 | `UNAUTHORIZED` | `TerminalNotFound` | 无 |
| 8 | 写库约束失败（`TrySaveAsync` false） | 400 | `VALIDATION_FAILED` | `ConstraintViolation:TerminalUid={uid:D}` | 无（与管理端同口径） |
| 9 | 值变化写入成功 | 200 | `OK` | — | 见 §3.5 |
| 10 | 同值重复 PUT（幂等） | 200 | `OK` | — | **不写库、不 `ConfigVersion+1`、不 `ReloadProjectionAsync`、不推送** |

校验顺序：1 → 2 → 3 →（框架绑定 6）→ 4 → 5 → 7 → 8。响应体一律 `ApiError` 信封 `{ErrorCode, ErrorMessage, Reason}`（沿用 `Failure(error)`）。

### 3.5 成功副作用（仅当值发生变化）

1. `TerminalConfig` 行：`CardRows = 新值`、`ConfigVersion += 1`、`UpdatedAt = TruncateToSeconds(now)`、`UpdatedBy = "Terminal"`（管理端仍 `"Admin"`）；`TrySaveAsync` 落库。
2. `ReloadProjectionAsync(now, ct)`（既有机制：`SnapshotLoader.LoadAsync` → `snapshot.Load` → `journal.Reset`）。
3. `PushConfigChangedAsync(uid, ct)` → 载荷（与 t_00bd1a97 已落一致，**只推 `KdsHub.GroupFor(uid)`**）：

```json
{ "TerminalId": "2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a", "ConfigVersion": 8, "EnableScreenWindowControls": false, "CardRows": 2 }
```

   推送异常只 `LogWarning`，不使写入失败（下次全量 `refresh()` 重拉 `/Config` 兜底）。
4. 返回刷新后快照的 `TerminalConfigResponse`（`OkConfig(uid)` 读 `MasterSnapshot`，0 查库）。

**实现位置（建议，coder 可等价调整，但必须满足「单一写路径」）**：
- `AdminCommandService`：把现有 `UpdateTerminalCardRowsAsync` 的校验后写入段抽成私有 `ApplyTerminalCardRowsAsync(Guid uid, int cardRows, string updatedBy, DateTimeOffset now, CancellationToken ct)`；新增屏端入口 `UpdateTerminalCardRowsFromScreenAsync(Guid terminalId, TerminalCardRowsRequest request, string? deviceKeyHeader, DateTimeOffset now, CancellationToken ct)`（先按 §3.4 顺序查 `snapshot` 做 1/2/3，再做 4/5，然后调共享方法；返回 `ApiOutcome<TerminalConfigResponse>`）。
- `KdsEndpoints.MapTerminalEndpoints`：注册 `app.MapPut("/api/Terminal/{terminalId:guid}/CardRows", ...)`，从 `HttpRequest` 读头 `X-Kds-DeviceKey`（缺失 = `null`），返回 `Success/Failure` 信封映射。**不挂任何 `AdminEndpointPolicy`。**

### 3.6 Hub 推送契约（不变）

`ConfigChanged` 载荷 = `{TerminalId, ConfigVersion, EnableScreenWindowControls, CardRows}`（t_00bd1a97 已落）；只推本终端组；不新增 Hub 入站方法；不改连接/分组/鉴权。

### 3.7 `app.html` 页面契约（相对 t_fafcbaab 未提交工作区的改动）

| 项 | 规定 |
|---|---|
| `pushCardRows(n)` 请求 | `PUT fullUrl(terminalPath('/CardRows'))`（即 `/api/Terminal/{KDS_API.terminal}/CardRows`）；`credentials: 'omit'`；`cache: 'no-store'`；头 `{ Accept: 'application/json', 'Content-Type': 'application/json' }` + 当 `KDS_API.deviceKey` 非空时加 `'X-Kds-DeviceKey': KDS_API.deviceKey`；**去掉** `X-Kds-Request` 头；body `{ CardRows: normCardRows(n) }` |
| 成功判定 | `response.ok && body && body.ErrorCode === 'OK'`（**响应顶层**就是 `TerminalId/ConfigVersion/IsEnabled/EnableScreenWindowControls/CardRows`，**不是** `body.Item.*`）；防御性校验：`body.TerminalId === KDS_API.terminal`（不等按失败处理） |
| 成功应用 | `uiConfig.cardRows = normCardRows(body.CardRows); uiConfig.configVersion = Number(body.ConfigVersion); applyCardRows(uiConfig.cardRows); return { ok:true, cardRows: uiConfig.cardRows }` |
| 失败处理 | `applyCardRows(uiConfig.cardRows)`（**回滚**到服务端最后确认值并重绘）→ 返回 `{ ok:false, status, reason }`；调用方 `showToast('保存失败：' + reason, 'bad')`（或等价），**不得**保留本地新值 |
| 设置页 `set:cardRowN` 处理 | 调 `setCardRows(值)` → 成功 `showToast('每卡行数已保存','ok')`；失败回滚 + `showToast('保存失败：…','bad')`。允许乐观先行（先 `S.set.cardRowN=…; render()`）但**失败必须回滚并重绘**；删除文案「本屏已生效，写回服务端失败：…」 |
| `loadUiConfig` | 保持读 `body.CardRows` → `uiConfig.cardRows` → `applyCardRows`（t_fafcbaab 已写对，不改） |
| `onConfigChanged(payload)` | ① `payload.TerminalId !== KDS_API.terminal` → 忽略；② **`Number(payload.ConfigVersion) < uiConfig.configVersion` → 忽略（滞后推送）**；③ `>=` → 更新 `configVersion`、`EnableScreenWindowControls`、`CardRows` → `applyWindowControls()` + `applyCardRows()` |
| 本地存储定位 | `S.set.cardRowN` 是服务端值的 UI 投影；`SET_KEY` 里的 `cardRowN` 仅作首屏占位，`/Config` 到达即以服务端为准；**写失败不得写/保留它作为真值**；不新增任何 localStorage 键 |
| 宿主条件 | **不**按 `__KDS_HOST__` 门控（CardRows 不是壳能力；plain browser 带 `terminal`+`deviceKey` 打开同样可写） |
| 其它 | 不新增 i18n 键（沿用 t_fafcbaab 已加）；不动 `syncCardRows` / 渲染算法 / 卡片分页；`window.KDS_CLIENT.chrome().uiConfig` 增 `cardRows`（t_fafcbaab 已加） |

### 3.8 `admin.html`（不改）

继续 `PUT /api/Admin/terminals/{uid}/CardRows`（`admSendJson` + `X-Kds-Request: 1` + 管理端 Cookie + `CONFIG_EDIT`），响应读 `body.Item.CardRows` / `body.Item.ConfigVersion`。管理端不是 Hub 客户端，保持「响应 `Item` 回填」现状（屏端改了之后，管理端下次进入终端页 GET 刷新到新值即可，不要求实时推送）。

---

## 4. 边界用例表（≥6，★ = 最容易实现跑偏）

| # | 输入 / 场景 | 期望输出 / 行为 | 备注 |
|---|---|---|---|
| 1 ★ | **无会话屏端写**：kiosk 直开 `app.html`（无 `Kds.AdminSession` Cookie）、该终端 `DeviceKey=null` → `PUT /api/Terminal/{A}/CardRows {"CardRows":2}` | **200**，`CardRows=2`、`ConfigVersion` 旧+1；**不返回任何 401/403 鉴权错误**；`GET /api/Terminal/{A}/Config` 返回 2；刷新页面后设置页仍为「2」而非被覆盖回旧值 | 本卡要闭合的缺口；「无会话屏端写 = 允许」 |
| 2 ★ | 该终端 `DeviceKey="k3y"`：① 请求不带 `X-Kds-DeviceKey`；② 带错值 `k3X`；③ 带空白 `"   "` | 三种都 **401 `UNAUTHORIZED` `Reason="DeviceKeyMismatch"`**；库/快照/`ConfigVersion` 不变、无 `ConfigChanged`；日志只记 `terminalId` 不记头值 | 空白的头按缺失；`Ordinal` 比较（大小写敏感） |
| 3 | 该终端 `DeviceKey="k3y"`：带正确 `X-Kds-DeviceKey: k3y` | 200；正常写入 | 壳注入 URL 的 `deviceKey=` → `KDS_API.deviceKey` → 头 |
| 4 | 该终端 `DeviceKey` 为 `null` / `""` / `"  "`：请求带或不带头（任意值） | 一律放行（不校验头） | 与 `KdsHubAccess` `IsNullOrWhiteSpace` 判断一致；**不得**因终端未配 DeviceKey 而拒绝 |
| 5 | 未知 `terminalId`；已停用（`IsEnabled=false`）终端（即使 deviceKey 正确） | 分别 **401 `UNAUTHORIZED` `Reason="TerminalNotFound"`** / **403 `TERMINAL_DISABLED`**；无副作用；与 `GET /Config`、Hub 同口径 | 顺序：存在性 → 停用 → deviceKey |
| 6 ★ | body：缺 `CardRows`；`{"CardRows":null}`；`{"CardRows":-1}`；`{"CardRows":5}`；`{"CardRows":99}`；`{"CardRows":"2"}`；`{"CardRows":2.5}`；`{"CardRows":0}`；`{"CardRows":4}` | 缺/null → 400 `VALIDATION_FAILED` `CardRowsRequired`；-1/5/99 → 400 `VALIDATION_FAILED` `CardRowsOutOfRange`；`"2"`/2.5 → 400 绑定失败；**0 与 4 → 200**（闭区间两端合法）；均无副作用 | 不得把缺失当 0；不得静默转类型 |
| 7 ★ | **多屏隔离**：同店 A、B 两屏；`PUT /api/Terminal/{A}/CardRows {"CardRows":3}` | 仅 A：`CardRows=3`、`ConfigVersion`+1；**B 的 `CardRows` / `ConfigVersion` / 行内容零变化**；`GET B/Config` 不变；Hub 只有 `terminal:{A:N}` 组收到 `ConfigChanged`（B 组收不到，B 屏 UI 不动）；`GET /api/Admin/terminals` 中仅 A 的 `CardRows=3` | 写本屏只能影响本屏（路径里的 `terminalId` 即写目标，**不接受 body 里再带 TerminalId**） |
| 8 ★ | **版本与推送**：A `CardRows` 0→2（`ConfigVersion` 原 v） | `ConfigVersion` 变 `v+1`；`ConfigChanged` 载荷 `{TerminalId:A, ConfigVersion:v+1, EnableScreenWindowControls:<A 原值不变>, CardRows:2}`，且**只**发 `KdsHub.GroupFor(A)`（不发 `Clients.All`）；`EnableScreenWindowControls` 不被本端点改动；推送异常（Hub 抛错）→ 只 `LogWarning`，HTTP 仍 200 | 对齐 `EnableScreenWindowControls` 现有模式 |
| 9 ★ | **幂等**：A 已是 2，再 `PUT {"CardRows":2}` | 200 返回当前状态（`CardRows=2`、`ConfigVersion` 不变）；**不写库、不递增、不 `ReloadProjectionAsync`（无 `journal.Reset`）、不推送 `ConfigChanged`** | 防重复点击引发的全店屏全量 `refresh()` |
| 10 ★ | **管理端与屏端并发写**：admin `PUT /api/Admin/terminals/{A}/CardRows {"CardRows":4}` 与屏端 `PUT /api/Terminal/{A}/CardRows {"CardRows":2}` 同时到达 | 两笔各自 200（各自返回提交时的状态，`ConfigVersion` 可能同为 `v+1`——**非严格乐观锁，沿用 `WindowControls` 现状**）；最终库与快照 = 最后提交值（`4` 或 `2`）；`EnableScreenWindowControls` 等其它列不变；`UpdatedBy` = 最后提交者（`"Admin"` / `"Terminal"`）；推送值取自刷新后快照当前值（两次推送通常都是最终值）；极端交错时前端可能短暂显示 1 拍旧值，下一次 `refresh()` / 后续 `ConfigChanged` 收敛 | 不引入行锁/乐观锁；见未决 U4 的护栏 |
| 11 ★ | 屏端设 A=3 后，管理端用**整块** `PUT /api/Admin/terminals/{A}`（body **省略** `CardRows`，只改名称） | A 的 `CardRows` **保持 3**（`eb5e132` 已实现「省略保持原值」）；`ConfigVersion`+1 并推 `ConfigChanged{CardRows:3}`；若整块 body 显式带 `"CardRows":1` → 变 1；带 `"CardRows":9` → 400 `CardRowsOutOfRange` | 窄写 + 可选字段的直接收益；不得因整块编辑重置屏端设的值 |
| 12 | 屏端写成功后：刷新 / 关掉重开 / 新开标签页（带同一 `terminal`+`deviceKey`） | `GET /Config` 返回 `CardRows` 新值 → 页面按新值渲染；回退到「自动」（写 `0`）同样生效；不会回到旧值（`GET /Config` 永不覆盖回旧值） | 「刷新后被覆盖回服务端值」的缺口闭合 |
| 13 ★ | 屏端 PUT 失败：断网 / 500 / 401 `DeviceKeyMismatch` / 403 `TERMINAL_DISABLED` | 设置页控件**回滚**到 `uiConfig.cardRows`（最后服务端确认值）+ 重绘 + `showToast('保存失败：<Reason>','bad')`；**不**以本地新值作为后续渲染依据；刷新后显示服务端值 | 本地分叉 = 原缺口复现；禁止「本屏已生效，写回失败」文案 |
| 14 | plain browser（无 `__KDS_HOST__`，URL 带 `terminal` + `deviceKey`）打开 app.html 调 CardRows | 同样可写成功（不按宿主门控）；浏览器里没有 `deviceKey`（终端也没配）→ 200；终端配了 `DeviceKey` 而 URL 没带 → 401 `DeviceKeyMismatch` → 回滚 + toast | CardRows 不是壳能力 |
| 15 | 收到 `ConfigChanged`：① `TerminalId` ≠ 本屏；② `ConfigVersion`（`3`）< 本屏已应用版本（`5`） | ① 忽略（防串屏，既有）；② **忽略**（滞后推送，防止旧值盖新值）；`ConfigVersion >= 本地` → 应用 `CardRows`/`EnableScreenWindowControls` | 版本护栏；等版本照常应用（`>=`） |
| 16 | 屏端写成功时同屏另一标签页已打开；以及操作员正在搜索框/PIN 输入 | 另一标签页经 `ConfigChanged` 同步新行数（不整页刷新）；正在输入时只更新旗标不立即重绘（沿用 window-controls 边界 16） | 不打断输入 |
| 17 | 已登录管理端（同源有 Cookie）的浏览器里在 app.html 改 CardRows | **仍走** `/api/Terminal/{id}/CardRows`，不带 `X-Kds-Request` 不失败、带 Cookie 也无影响（`AdminAuthMiddleware` 不介入 `/api/Terminal/*`）；结果与无会话一致 | 一条路径，不做「有 Cookie 走 Admin 端点」的分支 |
| 18 | 升级/新装：存量终端 `CardRows=0`；新建终端默认 0 | 所有屏设置页显示「自动」，渲染现状不变；未做任何写操作时 `ConfigVersion` 不变、无推送 | 默认 0 零行为变化 |
| 19 | 屏端写成功后，管理端 `GET /api/Admin/terminals` | 该终端 `CardRows` 为新值、`ConfigVersion` 为 `v+1`；`AdminTerminalDto` 字段只增不改 | 管理端与屏端读同一快照 |

---

## 5. 影响面与不动清单

### 5.1 改动文件清单（实施卡参考）

| 层 | 文件 | 改动 |
|---|---|---|
| 契约 | `src/Kds.Api/Contracts/TerminalContracts.cs` | 新增 `TerminalCardRowsRequest`（§3.2）；`TerminalConfigResponse` 不改（`eb5e132` 已含 `CardRows`） |
| 服务 | `src/Kds.Api/Services/AdminCommandService.cs` | 抽出共享私有 `ApplyTerminalCardRowsAsync(uid, cardRows, updatedBy, now, ct)`，`UpdateTerminalCardRowsAsync`（管理端）改调它（`updatedBy="Admin"`）；新增屏端入口 `UpdateTerminalCardRowsFromScreenAsync(terminalId, request, deviceKeyHeader, now, ct)`（§3.4 顺序校验 + `updatedBy="Terminal"` + 返回 `TerminalConfigResponse`）。如需独立服务类可另起，但写逻辑只允许一份 |
| 端点 | `src/Kds.Api/Endpoints/KdsEndpoints.cs` | `MapTerminalEndpoints` 注册 `PUT /api/Terminal/{terminalId:guid}/CardRows`（读 `X-Kds-DeviceKey` 头；**不挂** `RequireAdminPermission`） |
| 测试 | `tests/Kds.Api.Tests/TerminalCardRowsTests.cs`（`eb5e132` 已建，增量补用例） | 屏端：无会话 200、deviceKey 四种（缺失/错/空白/正确）、未配 DeviceKey 放行、未知/停用、body 校验 7 种、幂等、多屏隔离、`ConfigChanged` 载荷含 `CardRows` 且只推本组、并发 last-writer-wins、整块 PUT 省略保持。`AdminAccessGateTests` 的端点守卫**不应**把该端点计入（它不是 `/api/Admin/*`） |
| 作业屏页 | `docs/ProtoType/app.html` | §3.7：`pushCardRows` URL/头/响应解析/失败回滚；`onConfigChanged` 版本护栏；删除「本屏已生效…」文案；HTML 保持 CRLF；不改 `css/app.css` |
| 文档 | `docs/Prd/KDS-08-接口契约.md`、`KDS-07-数据库与数据字典.md`、`KDS-UI清单与原型说明.md`、`KDS-00-版本记录.md` | §3 原文 + D11 联动（PM 排卡） |

### 5.2 不动清单（红线核对）

| 组件 | 是否改 | 说明 |
|---|---|---|
| `TerminalConfig.CardRows` 列 / EF 映射 / 迁移 `20261220154403_AddCardRows` / 种子默认 0 | **不改** | `eb5e132` 已落；本卡不新增列、不建索引、无新迁移 |
| `GET /api/Terminal/{id}/Config`（含 `CardRows`、不加 deviceKey 校验） | **不改** | 读端点口径不变；给读端点加 deviceKey 校验属鉴权专项（未决 U2） |
| `PUT /api/Admin/terminals/{uid}/CardRows`、`AdminTerminalCardRowsRequest`、`AdminTerminalDto`、`AdminTerminalRequest` 契约 | **不改** | 管理端已能用（`eb5e132`）；仅内部调共享写方法 |
| `ConfigChangedDto` / Hub 连接 / 分组 / 鉴权 / `LineCompleted` / `LineReverted` | **不改** | 只新增 REST 端点；不新增 Hub 入站方法、不改 `OnConnectedAsync` |
| `AdminAuthMiddleware` / `AdminEndpointPolicy` / `AuthConstants` / CORS | **不改** | 中间件只作用于 `/api/Auth/*`、`/api/Admin/*`；`/api/Terminal/*` 天然不经它 |
| `Kds.App` 壳：`ScreenUrl` / `ScreenProfile` / `ScreenWindow` / `App.xaml.cs` | **不改** | `deviceKey` 早已拼进作业屏 URL、`app.html` 已有 `KDS_API.deviceKey` |
| `admin.html` | **不改** | 管理端走既有 Admin 端点与管理端会话 |
| `docs/Prd/schema/`、26 个 POS 事件、`StoreConfig`、表数 / 索引数 | **不改** | 与 POS 事件无关；不新增表/索引 |
| `syncCardRows` / 固定行高倒推渲染 / 卡内分页 / 网格「列×行」 | **不改** | 本卡只裁决写入路径，渲染归 t_fafcbaab |

---

## 6. 验证 / 验收清单（实施卡 & tester）

1. **构建/测试**：`dotnet build Kds.sln -c Release` 0 警告 0 错误；`dotnet test Kds.sln -c Release` 全绿（附原始输出）；`TerminalCardRowsTests` 新增用例覆盖 §4 第 1–9、11 行。
2. **契约实测（无 Cookie 的裸客户端）**：
   - 种子终端（`DeviceKey=null`）：`curl -X PUT …/api/Terminal/{A}/CardRows -H 'Content-Type: application/json' -d '{"CardRows":2}'` → 200，`CardRows=2`、`ConfigVersion` 旧+1；无 `Cookie`、无 `X-Kds-Request` 亦成功。
   - 同值再 PUT → 200 且 `ConfigVersion` 不变（DB 核对无 UPDATE）；`{"CardRows":null}` → 400 `CardRowsRequired`；`{"CardRows":5}` → 400 `CardRowsOutOfRange`；未知 guid → 401 `TerminalNotFound`；停用终端 → 403 `TERMINAL_DISABLED`。
   - DB 设 A 的 `DeviceKey='k3y'` → 无头 401 `DeviceKeyMismatch`；带头 `k3y` → 200；B 屏任何时刻不受影响。
3. **推送**：真宿主两屏（A、B 均已连 SignalR）→ 屏端改 A → 只有 A 收到 `ConfigChanged` 且载荷含 `CardRows`、`ConfigVersion`=新版本；B 无消息、UI 不动；`ConfigVersion` 同值时无推送。
4. **页面（真浏览器）**：清掉管理端 Cookie 开 `/app.html?terminal=<A>` → 设置页改「每卡行数」→ 网络面板见 `PUT /api/Terminal/<A>/CardRows`（无 `X-Kds-Request`、无 `Cookie` 必需）→ 200 → 行数渲染变化、toast「每卡行数已保存」→ F5 后仍为新值；断掉 API / 改用错 `deviceKey` → 控件回滚 + 「保存失败：…」toast，刷新后为服务端值；同屏双标签页改一处另一处同步；`ConfigChanged` 旧版本载荷被忽略。
5. **回归**：`admin.html` B-08 终端设置页 CardRows 读写照常（`PUT /api/Admin/terminals/{uid}/CardRows`，管理端会话+CSRF+`CONFIG_EDIT`）；整块 `PUT /api/Admin/terminals/{uid}` 省略 `CardRows` 不重置；`EnableScreenWindowControls` 开关/下发/推送不受影响；既有 Api 测试全绿。

---

## 7. 未决问题（需 PM 或用户拍板）

| # | 问题 | 备选 | 建议 |
|---|---|---|---|
| **U1** | 默认部署的终端 `DeviceKey=null` → 屏端写**无凭据**（局域网内知道 terminalId 即可改该屏这一列）。是否接受？ | (a) 接受：与现有 `/api/Terminal/{id}/Bump`、`/Undo`（同样无鉴权的写端点）同级；只影响本屏 1 列显示值，`0..4` 校验；强校验等 §13.11.2 屏会话统一收口。(b) 更严：终端未配 `DeviceKey` 时屏端写返回 403（需新增 `Reason="DeviceKeyNotConfigured"`），要求先在管理端配 `DeviceKey` 再允许屏端写（代价：开箱屏要先配 Key，装机向导本来就能填 DeviceKey） | 建议 **(a)**：最小改动、不破开箱体验；若现场安全评审要求，改 (b) 只需在 §3.4 校验顺序里 deviceKey 段后加一条分支 + 前端把「DeviceKeyNotConfigured」文案指向管理端，契约其余不变 |
| **U2** | 是否给 `GET /Config` / `ActiveItems` / `Poll` / `Completed` / `Bump` / `Undo` 也加 `X-Kds-DeviceKey` 校验？ | (a) 不在本卡，归鉴权专项 / §13.11.2 屏会话卡统一做；(b) 本卡顺手把 `GET /Config` 也加上 | 建议 **(a)**：动读端点会波及 `KDS_API` 所有 fetch 与既有测试，超出本卡范围；本卡只新增的写端点带校验，不影响存量 |
| **U3** | 屏端写失败（如 `DeviceKeyMismatch`）时，要不要自动弹出既有「管理端登录」模态（`KDS_ADMIN.open`）兜底？ | (a) 不弹，仅 toast 失败原因；(b) 401 时弹管理端登录，登录后用 Admin 端点再试一次 | 建议 **(a)**：屏端端点不依赖会话后无此必要；弹窗会把布局偏好动作变登录流程；(b) 还会引入两条写路径 |
| **U4** | 并发写（管理端 vs 屏端）是否要更强保证？ | (a) 本方案：last-writer-wins + 前端 `ConfigVersion >= 本地` 护栏；(b) 服务端单条 `ExecuteUpdate` 原子自增 + 条件写（`WHERE CardRows <> @new`） | 建议 **(a)**：沿用 `WindowControls` 已接受的口径；`CardRows` 单列标量无丢更新风险（仅版本号可能并列），若日后配置写变频繁再在配置写路径统一上 `ExecuteUpdate` |
| **U5** | `CardRows` 上界 4 是否产品定死？ | (a) 0..4 固定（当前 `IsValidCardRows`）；(b) 跟随卡片高度上限放大 | 建议 **(a)**：后端已写死 `0..4`、前端渲染只支持 1~4；放大需前后端同改，属另一需求 |
| **U6** | PRD 文档联动方式 | (a) PM 建独立文档卡；(b) 并入实现卡 | 由 PM 决定；§3 已给可照抄原文 |

---

## 8. 变更记录

- `2026-12-20` architect（卡 t_73418886）建立本方案，基线 `b16b219` + 后端卡 `eb5e132`；未改 `src/`、`docs/Prd/`、`schema/`、DDL、`docs/ProtoType/`。裁决：路径 1（屏端可写）+ `PUT /api/Terminal/{terminalId}/CardRows` + `X-Kds-DeviceKey` 鉴权（对齐 `KdsHubAccess`）；否决路径 2/3（理由见 §2 D1）。
