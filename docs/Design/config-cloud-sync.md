# KDS 云端结构设计：总部 → 门店 → 线下三级 + 下发通道（架构方案）

> **卡**：t_9d2718d7（architect 架构方案卡）· **基线**：`9b85990`（分支 `wt/t_9d2718d7`）
> **产出**：本文件 + `docs/Design/cloud-sync/`（云端增量表 DDL / OpenAPI / JSON Schema / 字段目录 / 样例），**交「云端系统设置模块」PM 实现云端侧**。**本卡只出方案与契约：V1 不改 `src/`、`docs/Prd/`、DDL、`schema/`、`docs/ProtoType/`**。
> **需求（用户已拍板）**：总部 → 门店，门店的云从云上下发到线下；参考形态 = 总部云端「KDS 设备管理」页（多门店设备列表：设备名称 / 工作模式 / 状态 / 操作系统 / 系统版本 / 门店编号 / 机构编码 / 门店名称 + 查看/编辑/复制/解绑）。
> **追加口径（用户 mid-run 补充，覆盖卡面部分方向）**：
>   1. 云端**门店表 / 设备台账表等基础表现成**（云端系统设置模块已有）——**不设计**；
>   2. 只设计 **KDS 配置同步所需增量表/契约**：**门店级配置、屏幕级配置、下发记录**（关联云端现有门店表）；
>   3. 交付物增加 **云端 DDL 脚本（SQL 建表）** + **下发接口契约（OpenAPI / JSON Schema）**；
>   4. 配置字段以 **KDS 系统字段维度**为准（`StoreConfig` 业务字段 + `TerminalConfig` 业务字段）。
> **真值顺序**（冲突时按此裁决）：用户拍板（含追加口径）→ 本方案 §2 决策 → PRD（06 §5.3 / 07 附录 9A / 11 §14 / 10 §13.11 / 08 §10.6·§10.8）→ 现有代码。
> **交付物清单**（全部在仓库内，可独立交给云端 PM）：

| 文件 | 给谁 | 内容 |
|---|---|---|
| `docs/Design/config-cloud-sync.md` | PM / 双方 | 本文：拓扑 / 通道 / 合并冲突 / 设备台账 / 权限 / 边界用例 / 未决 |
| `docs/Design/cloud-sync/cloud-kds-config-ddl.sql` | 云端 DBA/后端 | 5 张云端增量表（SQL Server 2016+，幂等可重跑，不建门店表/设备表） |
| `docs/Design/cloud-sync/openapi.json` | 云端后端 | OpenAPI 3.1.0：`/api/v1/config/sync`、`/report`、`/ack` + `capabilities` 扩展 |
| `docs/Design/cloud-sync/config-sync.schema.json` | 双方契约测试 | JSON Schema 2020-12，24 个 `$defs`（入站严格 / 出站宽松），已用 `ajv-cli --spec=draft2020` 编译通过 |
| `docs/Design/cloud-sync/field-catalog.json` | 云端前端/后端 | KDS 系统字段目录：StoreConfig 79 + TerminalConfig 60 字段（类型/默认值/Scope/是否可同步/是否可继承模板） |
| `docs/Design/cloud-sync/examples/*.json` | 云端后端 | 5 个样例（sync 请求/响应、report 请求/响应、ack 请求），已逐条过 ajv 校验（含 2 条负数用例确认严格入站生效） |

---

## 0. 方案摘要

1. **拓扑 = 一朵云、多租户**：总部云是唯一云端部署件；「门店云」= 总部云内按 `StoreCode` 隔离的**门店租户视图**（店长登录的门店控制台），**不是**独立部署的门店服务。线下 = 门店 Master + 屏；屏只认 Master（06 §5.3 不变）。**云端永远不是运行时依赖**：断云门店照常营业（同类红线：POS 不可达绝不影响营业）。
2. **三级权威副本**：L1 总部云（门店主数据 / 全局默认模板 / Cloud 合规字段 / 凭据签发 / 跨店只读）→ L2 门店云（本店配置的**云端权威副本** + 字段级「覆盖/继承」标记 + 设备台账视图）→ L3 线下 Master（**运行时生效点 + 离线权威兜底**）。字段归谁以 07 附录 9A 逐字段判定为准。
3. **下发通道 = 门店 Master 主动拉取（轮询）**：`POST /api/v1/config/sync`（默认 60s + 抖动；长轮询可选 ≤50s）；云端**绝不**反向拨入门店。上行复用既有 `OutboxMessage(TargetKind=Hq, EventType=Config.Report)` → `POST /api/v1/config/report`（响应体即 `ConfigConflict` 仲裁回执）；`POST /api/v1/config/ack` 回执应用结果。**不新开端口、不引 Broker、不新建本地表/队列**（PRD 06 §5.3.2/§5.3.3）。
4. **`HqUpload*` 字段：卡面写 13 个、实测 11 个（D4 有对账）**。全部**沿用不改名**；新增 2 个本地字段（`HqConfigPullIntervalSeconds` / `HqConfigLongPollSeconds`）+ 2 个本地版本/序号列（`StoreConfig.StoreConfigVersion` / `LocalChangeSeq`）——均为 V2 落地时加，**本卡不落 DDL/代码**。
5. **合并 = 总部全局模板 + 门店显式覆盖（字段级）**：云端 `KdsConfigTemplate`（27 个可继承字段，NULL = 模板未设）＋ 门店覆盖 `OverrideMaskJson`（`mask=true` 用门店列值，`false`/缺省 = 继承模板，模板也空 = KDS 默认）。门店改字段 A、总部改模板 B → A 保持门店值、B 自动继承。**屏幕级（`KdsTerminalConfig`，40 字段）无模板继承**：逐字段 LWW（对齐 9A.3「0 云端权威 + 按需快照」）。
6. **冲突 = 字段级仲裁 + 同店乱序靠 `LocalChangeSeq` + 快照靠 `BaseConfigVersion` 单调**：同基线双改按**云端接收时间** LWW（绝不用门店时钟）；`Accepted / Rejected / Overwritten / Conflicts` 四类分开列、留痕可见（PRD 06 §5.3.4 硬规则 3）。
7. **离线补偿 = 先 flush 再 pull；增量优先、断层/首接/每日对账走全量快照**：`Changes[]` 字段级 diff 应用；`FullSnapshot` 只覆盖云端管理字段（不碰 Local / 部署环境 / `DeviceKey`）；本地仍有 Pending 上报的字段**不被 pull 覆盖**（不推进版本、下轮重取）；`DailyCheck` 用摘要 `CloudDigest` 自愈。
8. **设备台账沿用云端现有表（不建表）**：唯一定位键 `(StoreCode, TerminalCode)`；**`DeviceKey` / `HqStoreToken` 明文永不进云端**；设备状态/OS/版本随每次 sync 上行快照；「解绑」= 台账解绑 + 下发 `TerminalConfig.IsEnabled=false` + Master 本地轮换 `DeviceKey`（是否踢屏见未决 U6）。
9. **权限 = 复用 §13.11.5 的 11 项权限点 P01–P11，不新增第 12 项**，加**作用域**（总部 / 门店）：`HqAdmin`/`HqViewer` + 门店 `Owner`/`Manager`/`Viewer`（云端自有账号，不入门店 DDL）；云端永不代理屏操作与本地 DB 运维。
10. **云端增量表 5 张**（SQL Server）：核心 3 张 `KdsStoreConfig`（门店级，45 字段列）/ `KdsTerminalConfig`（屏幕级，40 字段列）/ `KdsConfigPush`（下发记录 = 变更日志）+ 必要附属 2 张 `KdsConfigTemplate`（全局默认模板）/ `KdsConfigReport`（上行上报 + 幂等去重 + 冲突留痕）。

---

## 1. 现状盘点（基线 `9b85990`，均已核对源码/文档）

| # | 现状 | 证据 |
|---|---|---|
| 1 | **云端配置中心（V2 预留）已有口径**：云端 = 配置 SSOT，Master = 同步副本 + 运行时生效点，终端永不直连云；`ConfigPush` / `ConfigReport` / `ConfigConflict` 三种消息**形状已定**；5 个预留错误码（`CONFIG_VERSION_STALE` / `CONFIG_FIELD_NOT_AUTHORITATIVE` / `CONFIG_SCOPE_VIOLATION` / `CONFIG_LOCKED_BY_CLOUD` / `CONFIG_PUSH_APPLY_FAILED`）；引导例外 3 字段（`HqEndpoint` / `HqStoreToken` / `HqUploadEnabled`） | `docs/Prd/KDS-06-系统架构.md` §5.3.1–§5.3.7（211–349 行） |
| 2 | **字段级权威真值已有**：07 附录 9A 逐字段分「纯本地 / 云端权威 / 共享」+ 9A.5 显示偏好 9 项下放终端本地 + 9A.7 易错字段 11 处 | `docs/Prd/KDS-07-数据库与数据字典.md` 1758–2037 行 |
| 3 | **9A 计数实测**（脚本从 9A.2/9A.3/9A.4 逐行提取）：`StoreConfig` 80 行 = 79 业务 + 审计 1 行（**云端权威 17** / 共享 30 / 纯本地 32 + `StoreId`「本地配置」1）；`TerminalConfig` 61 行 = 60 业务 + 审计（共享 40 / 纯本地 20 业务 + 审计）；`Station` 共享 7 / 纯本地 4 / 不进表 1 | 同表；提取脚本见 §1.2 注 |
| 4 | **`HqUpload*` 实测 11 个**（不是卡面写的 13）：`StoreConfig` 实体 / 07 §9.1 / 两份 DDL 三处一致：`HqUploadEnabled`(bit,0)、`HqUploadScope`(nvarchar32,StatOnly)、`HqEndpoint`(nvarchar500,NULL)、`HqStoreToken`(nvarchar500,NULL)、`HqApiVersion`(int,1)、`HqBatchSize`(int,500)、`HqTimeoutSeconds`(int,30)、`HqCompress`(bit,1)、`HqRetryMaxCount`(int,10)、`HqUploadIntervalMinutes`(int,5)、`HqInsecureTransportAllowed`(bit,0) | `src/Kds.Infrastructure/Persistence/Entities/StoreConfig.cs:67-77`；`Configurations/StoreConfigConfiguration.cs:75-85`；`KDS-07` §9.1；`KDS-DDL-SqlServer.sql:74-84` |
| 5 | **上云通道零实现**：`StoreConfig` 的 11 个 `Hq*` 属性除实体/配置/迁移外，`src/` 内 **0 处引用**；`OutboxMessage.EventType` 的 `Config.Report` 仅在 07 §9.14 标注「V2 预留，本期不产生该行」，代码无产生处 | `grep -rn "Hq[A-Z]" src --include=*.cs` 仅命中实体/配置/迁移；`KDS-07` 1117 行 |
| 6 | **门店内配置下发已实现**（本卡只扩展「云 ↔ Master」一跳）：`GET /api/Terminal/{terminalId}/Config`（读内存快照 0 查库）+ Hub `ConfigChanged`（按 `terminal:{uid:N}` 组推）+ `TerminalConfig.ConfigVersion` / `AppliedConfigVersion` | `src/Kds.Api/Services/TerminalConfigService.cs`、`AdminCommandService.PushConfigChangedAsync`；`KDS-08` 276–280 行；journal t_713dd079 |
| 7 | **在线状态口径**：`TerminalPresenceService` = 「SignalR 连接存在即在线，断开即离线，不设心跳、0 查库」；`KdsHub` 鉴权 = `terminalId` 存在且启用 + `DeviceKey` 非空时必须相等（为空放行）；`LastHeartbeatAt` / `LastAppliedRevision` 不落库 | `src/Kds.Api/Realtime/TerminalPresenceService.cs`、`KdsHub.cs`；`KDS-07` §9.2 注 |
| 8 | **终端无 OS/版本遥测**：`TerminalConfig` 无 `OsName`/`OsVersion`/`ClientVersion` 列，Hub 连接 query 只有 `terminalId`/`lang`/`deviceKey` → 设备管理页的「操作系统 / 系统版本」两列**当前没有数据来源** | `KdsHub.cs:47-78`；`KDS-07` §9.2 |
| 9 | **云上报通道约定已有**：HTTPS + `Authorization: Bearer *** + `X-Store-Id` + `X-Api-Version` + `X-Batch-Id` + gzip（>32KB 强制）+ 30s 超时；`capabilities` 能力协商；11 个错误码决策表；10 个配置项；3 个运维接口已进 08 §10.5 `GET /api/Admin/Hq/Stats|Test|Resend` | `KDS-11` §14.2.1–§14.2.8；`KDS-08` §10.5 第 312–314 行 |
| 10 | **权限矩阵已落地**：`Kds.Core/Auth/AdminPermissionMatrix`（P01–P11、Owner/Manager/Viewer/Operator）+ 管理端 `UserAccount`/`UserSession` + Cookie `Kds.AdminSession`；文档口径 §13.11.5 | `KDS-10` §13.11.5；journal t_6ec04f83 |
| 11 | **凭据加密先例**：`DeviceKeyProtected` 走 DPAPI `CurrentUser`（profile）；SQL 连接信息走 `%ProgramData%\Kds\connection.json`（DPAPI，§13.10.5）；配置快照导出剔除 `DeviceKey`/`HqStoreToken` | `docs/Design/v2-windows-service-wpf-shell.md` D13/233 行；`KDS-07` §9.1 `HqStoreToken` 行；`KDS-09` §11.7.6 |
| 12 | **云端设备管理页 / 机构编码在本仓 0 命中**：`grep -rn "设备管理\|机构编码\|OrgCode" docs --include=*.md --include=*.html` 无结果 → 设备台账 / 门店主数据属于**云端系统设置模块既有资产**（追加口径 1），本方案不设计其表结构 | 本仓 grep；用户追加口径 |

### 1.1 本方案「不设计」与「设计」的边界（追加口径落地）

| 类别 | 归属 | 本方案是否设计 | 说明 |
|---|---|---|---|
| 门店主数据（门店表：StoreCode / StoreName / OrgCode / 门店状态…） | 云端系统设置模块**已有** | ❌ 只约定关联键 `StoreCode`（逻辑外键，不建物理 FK） | DDL 不建门店表；`KdsStoreConfig.StoreCode` 指过去 |
| 设备台账（设备表：设备名称 / 工作模式 / 状态 / OS / 版本 / 解绑…） | 云端系统设置模块**已有** | ❌ 不建表；只定「KDS 侧写契约」：`(StoreCode, TerminalCode)` 唯一键 + 每次 sync 的设备快照字段映射（§6） | 解绑动作对 KDS 的影响写成字段级下发（§6.3） |
| 云端账号 / 审计表 | 云端系统设置模块**已有**（或云端自有） | ❌ 不建表；只定角色/作用域/权限矩阵（§7） | 云端账号不入门店 29 表 DDL |
| KDS 配置同步增量表 | **本方案** | ✅ 5 张（核心 3 + 附属 2） | `KdsStoreConfig` / `KdsTerminalConfig` / `KdsConfigPush` / `KdsConfigTemplate` / `KdsConfigReport` |
| 下发接口契约 | **本方案** | ✅ OpenAPI + JSON Schema + 字段目录 + 样例 | §8 + `docs/Design/cloud-sync/` |
| 门店 Master 侧改动（V2 才做） | KDS 实现卡（本卡不动） | 只在 §3.4 列清单，不落代码/DDL | 4 个本地列 + 2 个配置项 + Outbox 消息类型 + 拉取循环 |

### 1.2 口径对账（发现的 3 处不一致，交 PM 处置）

| # | 不一致 | 处置（本方案按哪个走） | 建议 |
|---|---|---|---|
| A | 卡面写「`HqUpload*` **13** 字段」，实测 **11 个**（实体/9A/两份 DDL 三处一致）。多出的 2 个大概率是业务表回执列被算进来了：`OrderHeader.HqUploadedAt`（及 `DailyStoreStat`/`DailyDimStat`/`ArchiveVolume` 同名列）与 `ArchiveVolume.HqRecordCount` —— 它们是**回执列**，不是通道配置 | 本方案按实测 **11 个**逐字段处置（D4） | PM 修正卡面/后续卡描述 |
| B | `07` 9A.2 小结文字写「云端权威 **18 个**（门店身份 2 + 账务/权限红线 2 + 安全基线 9 + 合规与云端凭据 5）」，但逐行表实测只有 **17 个**（`StoreCode` 1 个算「门店身份」，`StoreId` 在表里是「本地配置」不是云端权威） | 本方案按**逐行表 17 个**（`StoreCode` + 2 + 9 + 5），DDL 用「云端权威 15 列（去掉 `StoreCode` 主键与 `HqStoreToken` 凭据）」 | PM 修 9A.2 小结「18 → 17」并补 `StoreId` 归类说明 |
| C | 卡面 PM 配置分层与 07 9A 现状有 2 处冲突：① 卡面把 `StationIds`/`TableIds` 列进「门店权威（双向同步）」，9A.3/9A.7 判**纯本地**（本店物理拓扑，GUID/店名跨店不可解释）；② 卡面把 `CardSize`/`DishSortMode`/视图排序/声音开关列为「屏幕本地权威（云只读）」，而现状这些字段**仍在 `TerminalConfig`（共享、按需快照）**；真正在终端本地的只有 9 项显示偏好（`DishColumns`/`DishRows`/`OrderColumns`/`OrderRows`/`FontScale`/`Theme`/`DisplayStyle`/`TableCardDishNameLines`/`ShowGiftBadge`，9A.5） | 本方案**按 07 附录 9A 现状**：`StationIds`/`TableIds`/`TableAreaIds` 不上云；`CardSize`/`DishSortMode`/`Snd*` 等随 `TerminalConfig` 共享（按需快照）；9 项显示偏好云端不碰 | 见未决 U4/U5；若用户坚持要同步 `StationIds`/`TableIds`，需先推翻 9A（并接受云端存门店 GUID 的失效代价） |

---

## 2. 关键决策（选了什么 + 为什么不选另一个）

| # | 决策 | 选型 | 理由 / 被否决方案 |
|---|---|---|---|
| **D1** | 云端拓扑 | **一朵云、多租户**：总部云 = 唯一云端部署件；「门店云」= 总部云内按 `StoreCode` 隔离的**门店租户视图**（店长控制台），**不是**独立部署的门店服务。若大客户要求私有化：**同一制品**部署到客户自有云（可选形态，不另设计第二套） | ① **离线可用性**：云端离线不影响营业的保障在 Master 本地库（L3），与门店云是否独立部署**无关**——独立部署买不到任何离线收益；② **总部统一版本**：一店一套云 = N 份版本漂移（门店云升级谁去？），多租户一份制品一次发版；③ **部署成本**：N 店 = 1 套容器/库（多租户），独立服务 = N 套安装/监控/备份/证书。**否决「独立门店服务」**。④ 与 PRD 06 §5.3 一致（云端 = SSOT、一个云端）。数据隔离靠 `StoreCode` 作用域 + 云端账号 `StoreScope` 授权（§7），不做物理分库（V2 起量后按租户分库属部署优化，不改契约） |
| **D2** | 三级职责与权威副本 | 见 §3.2 矩阵：L1 管门店主数据/全局模板/Cloud 字段/凭据/跨店只读；L2 持本店配置**云端权威副本**（字段级覆盖/继承）+ 设备台账视图；L3 Master 是**运行时生效点 + 离线权威兜底**；屏只认 Master | 对齐 06 §5.3.1 三行定位表。关键补充：**L3 离线时对「Shared 字段」仍是可写权威（本地立即生效），联网后上报仲裁**；**Cloud 字段离线只读最后副本**（9A.2 口径，断网也不放开） |
| **D3** | 下发通道 | **门店 Master 主动拉取（HTTP 轮询）**：`POST /api/v1/config/sync`，默认 **60s** + ±20% 抖动；可选**长轮询**（`WaitSeconds` ≤ 50s，云端 `capabilities.SupportsLongPoll=true` 才生效）。**云端永不反向拨入门店**。不引 WebSocket / MQTT / 服务端推送 | ① 门店 NAT/断网/服务器不可达是常态：只允许 Master 出站（与 §14 上报同向）就不存在「云端连不上门店」这类故障；② PRD 06 §5.3.2 明确「走 §14.2.1 既有通道，不新开端口、不引专用 MQTT Broker」；③ 配置是**低频**变更（分钟级可接受），轮询成本 = 每店 60s 一次 ~2KB 空响应；④ 推送/长连接要引入在线状态、重连风暴、心跳与幂等四套语义，与「Outbox 幂等 + 退避 + 死信」既有模型重复；⑤ 长轮询作为可选项留给「总部改完希望 5 秒到屏」的客户，仍走同一端点、同一出站模型 |
| **D4** | `HqUpload*` 字段处置 | **11 个全部沿用不改名**；**新增 2 个本地配置字段**（`HqConfigPullIntervalSeconds` / `HqConfigLongPollSeconds`）+ **2 个本地同步状态列**（`StoreConfigVersion` / `LocalChangeSeq`）；`HqStoreToken` 增加加密存储格式（`dpapi:` 前缀）。逐字段见 §4.3 | ① 沿用旧名：改名 = 加列 + 迁移 + 改 07/9A/DDL 四处，零收益（配置字段名不是对外契约）；② `HqUploadIntervalMinutes` 是**订单增量上报**间隔（§14.2.6），语义≠配置拉取间隔 → 另设字段而不是混用（混用会让「想快拉配置」的门店把订单上报也调快）；③ 为什么不借 V2 重置成 `HqCloud*`：同上，见未决 U7 |
| **D5** | 配置版本模型 | **门店级单一单调版本 `StoreConfigVersion`**（云端权威，每次云端接受任一字段写入 +1，覆盖 StoreConfig + TerminalConfig 全部同步字段）；**本地新增 `StoreConfig.StoreConfigVersion`** 保存「已对齐版本」（0 = 从未同步）。**不与 `TerminalConfig.ConfigVersion` / `AppliedConfigVersion` 混用**（那两个是 Master↔屏握手版本） | 沿用 PRD 06 §5.3.7 待拍板 #3 的建议命名 `StoreConfigVersion`，避免同名混淆。否决「每屏独立云端版本」：增量拉取/变更日志/对账共用一个门店级水位最简单，屏幕级只需在 `KdsTerminalConfig.LastChangeStoreConfigVersion` 记「该屏最后变更发生在哪个版本」 |
| **D6** | 合并规则（模板 vs 覆盖） | **总部全局默认模板（`KdsConfigTemplate`）+ 门店字段级显式覆盖（`OverrideMaskJson`）**。生效值 = `mask[F]=true ? 门店列值 : (模板列值 ?? KDS 默认值)`。**仅门店级 `StoreConfig` 的 27 个「可继承 Shared 字段」有模板继承**；`TerminalConfig`（40 字段）无模板继承（逐字段 LWW） | ① 「门店改 A + 总部改 B」天然互不影响（字段级）；② 「显式覆盖 vs 继承默认」需要**独立标记**而不能只看值是否相等——否则门店覆盖成与模板相同的值时，总部再改模板会把门店一起带走（违背门店意图）；③ 为什么模板只覆盖门店级：9A.3 明确屏幕级 0 云端权威、屏级模板「属 V2 可选，本期不设计」；④ 不是模板的 Shared 字段：`StoreName`（门店身份名，换牌自助改）、`PosRoleMapJson`（POS 角色名各店不同）、`HqUploadEnabled`（接入引导开关）——恒由门店列直接存值。⑤ **被否决**：云端按门店整行快照合并（整行覆盖会抹掉另一侧改动，PRD 06 §5.3.2 已点名禁止）；被否决：EAV 字段行表（见 D12 备选对比） |
| **D7** | 冲突仲裁 | **字段级版本单调 + 同基线按云端接收时间 LWW**：① 增量上报（StoreConfig）：`LocalChangeSeq` 判同店乱序 → 旧的 `Overwritten`；否则**接受**（本次到达即最新，LWW = 云端接收时间）。若该字段云端最后变更版本 > 报文 `BaseConfigVersion` → 同基线双改 → 仍接受（Local 赢）并记 `Conflicts(Local, LwwReceiveTime)`；② 快照上报（TerminalConfig）：云端该字段最后变更版本 > 报文 `BaseConfigVersion` → 拒绝（`Overwritten`，Cloud 赢 `VersionMonotonic`）；③ Local 字段 → `CONFIG_SCOPE_VIOLATION`；Cloud 字段 → `CONFIG_FIELD_NOT_AUTHORITATIVE`；④ 四类结果分开列、全部留痕（`KdsConfigReport` 行 + `HasConflict` 索引，云端【配置冲突】页可查） | ① 绝不用门店时钟（PRD 06 §5.3.4 硬规则 1：门店时钟漂移 + 断网补传会让未来时间戳永久获胜）；② **只有报文体级 `BaseConfigVersion` + 载荷 `LocalChangeSeq` 两个数字**，云端/门店都不用维护逐字段基线版本——实现最简、可对账；③ 快照上报不能用 LWW（它是全量覆盖，必须单调），否则「门店拿旧值快照回写」会把云端刚改的值抹掉；④ **如实写代价**：离线门店编辑同一字段（哪怕编辑发生得更早）联网后到达更晚 → 本地赢（PRD 09A 口径「不涉及业务/合规的共享字段直接取门店最后值」），合规/安全字段是 Cloud 权威，不存在被门店覆盖的可能 |
| **D8** | 离线补偿与一致性 | **先 flush 再 pull**；pull 收到 `Changes[]` 逐字段 **CAS 应用**（本地值 == `NewValue` → 幂等跳过；== `OldValue` → 应用；都不等 → **不覆盖**，入列待上报并 Deferred，本轮不推进版本、不发 Ack，下轮重取）；**本地仍有 Pending 上报的字段不被 pull 应用**（同 Deferred）；`FullSnapshot` 只覆盖云端管理面字段；**每 `DailyCheck` 带 `LocalDigest` 对账**（版本号相同但摘要不同 → 云端回 `FullSnapshot` 自愈） | ① 先 flush 再 pull 才能保证本地离线改动不先被云端旧值覆盖；② CAS 兜住「本地已改但上报丢了（崩溃/异常）」的窗口，绝不静默丢更新；③ Deferred 不推进版本 → 下一轮复用同一 `BaseConfigVersion` 重取，最终收敛（配合 D7 的 report 回执）；④ 摘要对账兜住「30–60s 合并窗口内重启导致漏报」的尾巴（不新建本地队列表的前提下的自愈手段） |
| **D9** | 设备唯一标识与绑定 | 云端唯一键 = **`(StoreCode, TerminalCode)`**；**`DeviceKey` / `TerminalId(Uid)` 永不出店**；云端「绑定/解绑」= **台账归属**操作，**不是**设备鉴权绑定（鉴权链是 Master ↔ 屏：`TerminalCode + 管理员口令 → POST /api/Terminal/Bind → TerminalId + DeviceKey`，06 §5.1 既有流程） | 对齐 9A.7 裁决「`DeviceKey` 纯本地、`TerminalId` 纯本地；唯一定位用 (`StoreCode`, `TerminalCode`)」。云端绑定若涉及 `DeviceKey`，等于把设备密钥交给云（远程排障并不需要它）；解绑若依赖云端持有 `DeviceKey` 则从根上违反「敏感字段不出店」 |
| **D10** | 设备状态上报 | 状态/属性**随每次 `config/sync` 请求的 `Devices[]` 上行**（不新开接口、不设心跳）；云端用**接收时间**记 `LastSeenAt`；在线 = `Online=true` 且 `LastSeenAt` 在阈值内（默认 300s = max(3×拉取间隔, 180s)）；Master 失联超阈值 → 该店全部设备显示「离线（门店失联）」 | 复用既有拉取节奏 = 零额外连接；在线判定源在 Master（`TerminalPresenceService`，SignalR 连接存在即在线），云端只做「快照 + 新鲜度」；**不采信门店本地时间戳**（D7 同一原则） |
| **D11** | 解绑语义 | 云端解绑 = 现有设备台账置 `Unbound`（留 `UnboundAt`/操作人/审计）+ 生成一条 `TerminalConfig.IsEnabled=false` 的字段级下发（`Origin=DeviceUnbind`）；Master 应用时：`IsEnabled=0` + **本地轮换 `DeviceKey`**（新随机值不回传云端/不下发屏）+ 撤销该终端屏会话（§13.11.4 既有规则）；本地 `TerminalConfig` 行保留（不删）。重新启用 = 云端再发 `IsEnabled=true`，但屏必须本地重新 `POST /api/Terminal/Bind` 取新 `DeviceKey` 才能连 | ① 只解绑台账不停屏 = 假解绑（旧屏还连着划单）；② 清空 `DeviceKey` 会**放开**鉴权（`KdsHub` 对空 `DeviceKey` 放行）→ 必须轮换为随机值而不是清空（★ 实现易跑偏）；③ 本地行不删 = 历史 `OperationLog`/`OrderDetail` 对终端的引用不悬空，数据归属仍是原门店 `StoreId`；④ 门店离线时解绑**非实时**（等下次 sync）——如实记录，需立即停用请门店本地 Owner 操作 |
| **D12** | 云端增量表布局（宽表 vs 字段行） | **宽表**：`KdsStoreConfig`（每店一行，45 个 KDS 同名字段列）、`KdsTerminalConfig`（每屏一行，40 列）、`KdsConfigTemplate`（27 列）——列名/类型与 KDS 字段逐一对应；覆盖标记与逐字段元信息用 `OverrideMaskJson` / `FieldMetaJson` 两个 JSON 列 | ①「配置字段以 KDS 系统字段维度为准」直接落成同名列，云端设置模块做表单/查询/对账最直接；② 若用 EAV（字段行表）：类型全丢到 `nvarchar`，79+60 行/店查询与表单绑定都要靠目录翻译，SQL Server JSON/报表更难写；③ 若用 JSON 单列：无法建默认值/约束，也不便分字段审计；④ 代价如实写：KDS 新增配置字段 = 云端 `ALTER TABLE ADD`（7.x 实测约每两周 1 列，量级可接受；`field-catalog.json` 带 `CatalogVersion` 可对账） |
| **D13** | 凭据存储 | `HqStoreToken`：**云端只存 `TokenHash`（SHA-256 hex），不存明文**（签发时一次性展示，实施人员到店填入）；**本地加密存**（DPAPI `CurrentUser`，值格式 `dpapi:<Base64>`，与 `DeviceKeyProtected`/`connection.json` 同一套）；**绝不在任何配置下发/上报/快照/导出中出现**；引导例外扩为 **4 个字段**（`HqEndpoint` / `HqStoreToken` / `HqUploadEnabled` / `HqInsecureTransportAllowed`），首接本地可写，握手成功后云端回 `BootstrapLocked[]` 锁定 | ① 云端存明文 = 拖库即全部门店失守；② 明文进配置管道 = 把凭据交给管道（06 §5.3.1 铁律 3）；③ 引导例外补 `HqInsecureTransportAllowed`（见未决 U3：否则内网 HTTP 首接时该字段「本地只读」死锁） |
| **D14** | 权限模型 | **复用 §13.11.5 的 P01–P11 权限点，不新增第 12 项**；新增概念只有**作用域**（`Hq` 总部 / `Store` 本店）：云端账号 `HqAdmin`/`HqViewer`/`StoreOwner`/`StoreManager`/`StoreViewer`（云端自有账号表，不入门店 DDL，不与门店本地 `UserAccount` 互通）；云端恒拒绝 P01/P02/P03/P05/P06/P07/P10 | ① 权限点稳定（11 项已被 `AdminPermissionMatrix` 实现与测试锁死），语义复用；② 云端不代理屏操作（06 §5.3.6 明确不做）与本地 DB 运维（云端无能力也不该有）；③ 门店本地账号（含屏账号 Operator）仍只在本地，云端账号是另一套身份（见未决 U8） |
| **D15** | 不做什么（边界，防蔓延） | 不做：云端 **设备表/门店表 DDL**；云端直连屏（06 §5.3.6）；云端反向推送到门店；云端新建/删除 `TerminalConfig`/`Station` 行（行只能门店本地建）；同步 `Local` 字段（含 `DeviceKey`/`StationIds`/`TableIds`/`TableAreaIds`/`TerminalCode`/`StoreId`/Hq 批次类 5 字段）；Station 共享字段同步（本版只 StoreConfig + TerminalConfig，见 U9）；跨店批量改值 UI（模板不等同于批量改值，见 U2）；`Manual` FlowMode 等业务语义；云端账号 SSO；`HqStoreToken` 自动轮换下发（见 U7） | 每条都对应 PRD 06 §5.3.6 / 9A 的既有「不做」或其直接推论；一条卡一件事 |

---

## 3. 云端结构：拓扑、职责与权威副本

### 3.1 三级拓扑

```
┌────────────────────── L1 总部云（一朵云 · 唯一云端部署件 · 多租户）──────────────────────┐
│  租户 / 机构(OrgCode，仅存云端) · 门店主数据(StoreCode/StoreName)【云端已有表，本方案不建】       │
│  总部全局默认模板 KdsConfigTemplate · Cloud 权威字段 · 门店凭据签发(只存哈希) · 跨店只读 · 审计       │
│                                                                                          │
│  ┌───────── L2 门店云 = 租户视图（按 StoreCode 隔离；同一套服务/同一套库，不是独立部署件）──────────┐ │
│  │  KdsStoreConfig（门店级，45 字段 + 覆盖/继承）   KdsTerminalConfig（屏幕级，40 字段）            │ │
│  │  KdsConfigPush（下发记录 = 变更日志）  KdsConfigReport（上行 / 幂等 / 冲突留痕）                   │ │
│  │  【云端已有】门店表 · 设备台账表（本方案只定关联键与写入契约，不建表）                              │ │
│  └──────────────────────────────────────────────────────────────────────────────────────────┘ │
└──────────────────────────────────────────────────────────────────────────────────────────────┘
      ▲ 仅出站（Master 主动）HTTPS + Bearer HqStoreToken + X-Store-Id + X-Api-Version + X-Batch-Id
      │   POST /api/v1/config/sync（轮询拉取 + 设备快照）   POST /api/v1/config/report   POST /api/v1/config/ack
      │   云端绝不反向拨入门店
┌────────────────────── L3 线下 · 门店局域网（门店可断云，照常营业）──────────────────────────────┐
│  门店 Master（Kestrel + 本地库 SQLite/SQL Server）= 运行时生效点 + 离线权威兜底                       │
│    StoreConfig / TerminalConfig（本地权威副本）→ MasterSnapshot（内存投影，0 查库）                    │
│      → GET /api/Terminal/{id}/Config + Hub ConfigChanged（既有通道，本方案不改）                     │
│  屏（WPF+WebView2 / 浏览器）：只认 Master，永不直连云；9 项显示偏好存终端本地（9A.5）                    │
└──────────────────────────────────────────────────────────────────────────────────────────────┘
```

### 3.2 三级职责与数据归属（**权威副本**在哪一级）

| 数据 | 权威副本 | 其它级持有什么 | 同步方向 | 断云可用性 |
|---|---|---|---|---|
| **门店主数据**（`StoreCode` / `OrgCode` / 门店启停） | **L1 总部云**（云端现有门店表） | L2 引用；L3 `StoreConfig.StoreCode` 副本 | 云端维护 → 随配置下发 | L3 用本地副本，照常营业；`StoreCode` 云端权威本地只读（9A.2） |
| **`StoreName`** | **云端副本**（Shared，双向） | L3 `StoreConfig.StoreName` | 双向（LWW） | 本地可改、联网上报（换牌自助改名，9A.2） |
| **总部全局默认模板**（27 字段） | **L1（仅云端）** | L3 不持模板，只持**生效值** | 云端模板变更 → 按店展开为字段变更下发（只影响未覆盖门店） | 不需要（离线用本地生效值） |
| **门店级业务配置**（`StoreConfig` Shared 30 字段） | **云端权威副本（生效值 + 覆盖标记）**；**L3 是运行时生效点 + 离线可写** | L3 本地列（运行时值） | 双向：上 `ConfigReport`（实时增量）/ 下 `Changes`（字段级） | ✅ 本地改立即生效（9A.2 共享） |
| **云端权威字段**（`StoreConfig` Cloud 17 个，去掉 `StoreCode` 主键与 `HqStoreToken` 凭据 → 云端表 15 列） | **L1（仅云端）** | L3 只读副本（引导例外 4 字段首接可写） | 单向下发；本地越权提交 → `CONFIG_FIELD_NOT_AUTHORITATIVE` | 只读最后副本、**断网也不可改**（9A.1） |
| **屏幕级业务配置**（`TerminalConfig` Shared 40 字段） | **L3 Master 是运行时权威**（现场事实）；**云端 = 台账副本**（按需快照 + 可远程改） | 云端 `KdsTerminalConfig` 行（按 `TerminalCode`） | 上行按需快照（每日 + 手动）；下行字段级变更（实时走 sync） | ✅ 本地内网全功能 |
| **屏本地 9 项显示偏好**（9A.5） | **屏本地**（localStorage / 本机文件） | **哪里都不存**（Master/云都不存） | 不同步、不递增版本 | ✅ |
| **部署环境**（`StoreId` / `TerminalCode` / `DeviceKey` / `TerminalConfig.ConfigVersion` / `HqStoreToken` 明文 / 实时参数） | **L3 唯一**（本机） | 云端**永不持有**（`HqStoreToken` 云端只持哈希） | 不上云 | ✅ |
| **设备台账**（名称 / 工作模式 / 状态 / OS / 版本 / 解绑） | **云端现有设备表（L1/L2）** | L3 `TerminalConfig` 是运行时事实；云端的名称/工作模式/状态/OS/版本是**快照** | 每次 sync 上行 `Devices[]`；云端解绑 → 下发字段变更 | L3 不依赖台账 |
| **订单 / 统计 / 操作日志 / 审计** | **L3 唯一运行时源** | 云端只收 §14 上报（本方案不改） | 单向上报（既有） | ✅ |
| **配置冲突/驳回留痕** | **云端 `KdsConfigReport`（审计主副本）** | L3 `LoginLog`? 否 —— L3 记文件日志 + 健康检查告警（不新增本地表） | 云端页可查；上报回执带结果 | ✅ |

### 3.3 云端增量数据模型（5 张表，DDL 见 `docs/Design/cloud-sync/cloud-kds-config-ddl.sql`）

> 只建 KDS 配置同步所需增量表；**不建**门店表 / 设备台账表（云端已有）；对它们的关联只落 `StoreCode` 逻辑外键，**不建物理 FK**（对齐 KDS「DDL 不建物理 FK」约定）。SQL Server 2016+（依据 PRD 07 §8 第 6 条「总部汇总库为 SQL Server」；若云端实际是别的引擎，同结构换方言即可，见未决 U1）。

| 表 | 粒度 / 主键 | 关键列 | 作用 |
|---|---|---|---|
| **`KdsStoreConfig`**（门店级配置，核心） | 1 行/店；PK `StoreCode` | `TemplateId`、`StoreConfigVersion`（云端权威版本）、`CloudDigest`（生效值 SHA-256）、`OverrideMaskJson`（`{"字段":true}` 显式覆盖标记）、`FieldMetaJson`（逐字段 `FieldVersion/LastLocalChangeSeq/UpdatedBy/UpdatedAt`）+ **45 个 KDS 同名字段列**（见下） | 门店级配置云端权威副本；合并/仲裁的读写面 |
| **`KdsTerminalConfig`**（屏幕级配置，核心） | 1 行/(店,屏)；PK `(StoreCode, TerminalCode)` | `LastChangeStoreConfigVersion`、`SnapshotAt`（最近收到快照的云端接收时间）、`FieldMetaJson` + **40 个 `TerminalConfig` Shared 同名字段列** | 屏幕级配置台账副本；无模板继承，逐字段 LWW |
| **`KdsConfigPush`**（下发记录，核心） | 1 行/(店,版本)；PK `PushId`；UQ `(StoreCode, ConfigVersion)` | `BaseConfigVersion`、`Origin`、`TriggeredBy`、`ChangeCount`、`ChangesJson`、`Status`（`Pending`/`Delivered`/`Applied`/`PartialFailed`）、`DeliveredAt`/`DeliveredBaseVersion`、`AckAt`/`AckedConfigVersion`、`FailedFieldsJson` | **既是下发记录也是变更日志**：Master 拉取 `ConfigVersion > BaseConfigVersion` 的行使增量；回执状态机；保留 90 天或 1000 条/店（更旧 → 走全量快照） |
| **`KdsConfigTemplate`**（全局默认模板，附属） | 1 行/模板；PK `TemplateId`；过滤唯一索引 `UX_KdsConfigTemplate_Default (IsDefault) WHERE IsDefault=1` | `TemplateName`、`IsDefault`、`TemplateVersion` + **27 个可继承字段列（全 NULL：NULL = 模板未设默认值）** | 合并规则真值（D6）。**若云端已有自己的模板/策略存储，可复用并把本表当映射**（见 U10） |
| **`KdsConfigReport`**（上行记录，附属） | 1 行/报文；PK `ReportMessageId`（= `X-Batch-Id`） | `BaseConfigVersion`、`LocalChangeSeq`、`Snapshot`、`ReportedAt`、`ReceivedAt`（**LWW 唯一依据**）、`ChangeCount`、`ChangesJson`、`AcceptedCount`、`RejectedJson`、`OverwrittenJson`、`ConflictsJson`、`HasConflict`、`ResultantConfigVersion` | 幂等去重（重复 `MessageId` 回放首次结果）+ 仲裁结果 + **冲突留痕（云端【配置冲突】页按 `HasConflict=1` 查）** |

**列口径（脚本从 07 附录 9A ∩ `KDS-DDL-SqlServer.sql` 提取，零手抄）**：

| 表 | 字段列数 | 口径 |
|---|---|---|
| `KdsStoreConfig` | **45** | `StoreConfig` 的 Shared 30 + Cloud 17 − `StoreCode`（已是 PK） − `HqStoreToken`（凭据，云端只存哈希不进配置表）= 45。其中 27 个可继承列可空（NULL + mask 表示继承/清空），其余（`StoreName`/`PosRoleMapJson`/`HqUploadEnabled` + 15 个 Cloud 列）恒有值 |
| `KdsConfigTemplate` | **27** | `StoreConfig` 可继承 Shared 字段 = Shared 30 − `StoreName`（门店身份）− `PosRoleMapJson`（POS 角色映射因店而异）− `HqUploadEnabled`（接入引导开关） |
| `KdsTerminalConfig` | **40** | `TerminalConfig` 的 Shared 40（`TerminalConfig` 云端权威 0 个） |

**设备台账不建表**：`KdsConfigPush.Origin='DeviceUnbind'` + `ChangesJson` 里的 `TerminalConfig.IsEnabled` 变更承载「解绑对 KDS 的影响」；设备名称/工作模式/状态/OS/版本由云端设置模块写进**它现有的设备台账表**（字段映射见 §6.2）。

### 3.4 门店 Master 侧增量（**V2 落地清单，本卡不落代码/DDL**）

| 项 | 内容 | 说明 |
|---|---|---|
| `StoreConfig` 新列 ×4 | `StoreConfigVersion int NOT NULL DEFAULT 0`（已对齐的云端版本）、`LocalChangeSeq bigint NOT NULL DEFAULT 0`（本地改动序号，单调）、`HqConfigPullIntervalSeconds int NOT NULL DEFAULT 60`、`HqConfigLongPollSeconds int NOT NULL DEFAULT 0` | 全为**纯本地**（无云端权威字段）；落地时同步 9A.2 计数（79 → 83 业务字段）与两份 DDL + EF 迁移。**不在本卡落** |
| `OutboxMessage` | 复用既有表：`TargetKind=Hq`、`EventType=Config.Report`（已在 07 §9.14 预留）、`IdempotencyKey` 格式 `Config:{StoreCode}:{Table}:{RecordKey}:{Field}:{LocalChangeSeq}` | **不新建表/队列**（06 §5.3.3）。合并窗口 30–60s：同字段多次改动只保留最后一次值再入队 |
| 拉取后台服务 | 启动后 15–30s 抖动首拉；此后按 `HqConfigPullIntervalSeconds` ±20% 抖动；触发：`AfterReport`（report 成功回执后）、`Reconnect`、`DailyCheck` | 独立后台任务，**不进推屏链路、不共享事件分片队列线程池**（06 §5.3.1 铁律 2） |
| 应用写路径 | 按字段列落库（不整行 UPDATE）→ 同一事务更新 `StoreConfigVersion` → 既有 `ReloadProjectionAsync` → 被改的终端逐台 `PushConfigChangedAsync`（沿用 t_6a60701f 既有能力） | 管理端屏配置下发通道**零改动** |
| 本地写入口 | `PUT /api/Admin/StoreConfig` 等写路径只接受 Shared 字段；Cloud 字段置灰 + 越权 `CONFIG_FIELD_NOT_AUTHORITATIVE`；保存成功记录 `LocalChangeSeq++` 并把 Shared 字段改动写入 report 合并缓冲 | 对齐 9A.2「云端权威 本地只读」 |
| 健康检查 | 新增 `HQ_CONFIG_SYNC_DISABLED_BY_CONFIG`(Info)、`HQ_CONFIG_PULL_FAILED`(Warn，连续失败 ≥3)、`HQ_TOKEN_INVALID`(Error)、`CONFIG_PUSH_APPLY_FAILED`(Warn，有失败字段)、`HQ_CONFIG_DIGEST_MISMATCH`(Warn，对账后仍不一致) | 预警可见、不静默 |

---

## 4. 下发通道（云 → 门店 Master）

### 4.1 时序（拉取 + 上报 + 回执）

```
门店 Master                                        云端（系统设置模块）
    │                                                   │
    │ 本地保存 Shared 字段 → LocalChangeSeq++           │
    │ 合并窗口 30–60s → Outbox(Hq, Config.Report)       │
    │── POST /api/v1/config/report ────────────────────▶│ 幂等(MessageId) + 字段级仲裁（D7）
    │◀─ ConfigConflictResult (Accepted/Rejected/…/Conflicts) ─│ 接受则 StoreConfigVersion++ 并写 KdsConfigPush(StoreReport)
    │ 处理回执（败方待下轮 pull 收敛）→ 触发 AfterReport 拉取 │
    │                                                   │
    │── POST /api/v1/config/sync {BaseConfigVersion} ──▶│ 比对版本 / 合并变更 / 写设备快照 / 置 Delivered
    │◀─ SyncResponse {Changes[] | Snapshot | UpToDate} ─│
    │ 逐字段 CAS 应用（事务）→ StoreConfigVersion=新版   │
    │── POST /api/v1/config/ack {ConfigVersion, FailedFields} ▶│ 置 Applied / PartialFailed
    │                                                   │
    │（每 60s）sync；每日一次 DailyCheck 带 LocalDigest  │
```

### 4.2 选型理由（D3）与被否决项

| 方案 | 结论 | 理由 |
|---|---|---|
| **Master 主动轮询（POST /config/sync）** | ✅ **选它** | 只出站 → NAT/断网/服务器不可达都不是问题；复用既有 HTTPS/Bearer/幂等/退避；配置低频；实现最简 |
| 长轮询（`WaitSeconds` ≤50s） | 🔶 可选（默认关 `HqConfigLongPollSeconds=0`） | 同一端点、同一出站模型；把「总部改完 5 秒到屏」做到；代价是云端要挂住连接（并发连接数 = 门店数），V2 后按需开 |
| 云端 WebSocket 推送 | ❌ | 要门店可被拨入（NAT/防火墙）→ 现实是常态不可达；要维护在线表/重连风暴/心跳/幂等四套语义；PRD 06 §5.3.2 明确不引专用 Broker |
| 云端 MQTT 推送 | ❌ | 同上，且多一个要运维的 Broker（06 §5.3.2 点名「不引专用 MQTT Broker」） |
| 云端定时反向 HTTP 调门店 | ❌ | 门店无公网入口；即使有也不该暴露管理面到公网 |

### 4.3 `HqUpload*` 逐字段处置（11 个实测字段）

| # | 字段（`StoreConfig`） | 类型 / 默认 | 9A 类别 | 处置 | 在本方案里的角色 |
|--:|---|---|---|---|---|
| 1 | `HqUploadEnabled` | bit / 0 | 共享 + **引导例外** | **沿用** | **总开关**：0 = 纯本地，**0 次外连**（既不上报也不 `config/sync`；对齐验收 M13-2）；首次本地可写，握手后 `BootstrapLocked` 锁定 |
| 2 | `HqUploadScope` | nvarchar(32) / `StatOnly` | 云端权威 | **沿用** | 上报档位（合规）；与配置同步无关；云端权威本地只读 |
| 3 | `HqEndpoint` | nvarchar(500) / NULL | 云端权威 + **引导例外** | **沿用** | 云端基址：上报 `/api/v1/ingest/*` 与配置 `/api/v1/config/*` **共用同一基址**（不新字段） |
| 4 | `HqStoreToken` | nvarchar(500) / NULL | 云端权威 + **引导例外** | **沿用**（补加密格式） | 门店密钥（Bearer）；云端只存 `TokenHash`；本地存 `dpapi:<Base64>`；**绝不上报/不导出/不下发** |
| 5 | `HqApiVersion` | int / 1 | 云端权威 | **沿用** | 契约主版本（`X-Api-Version`），上报与配置同步共用；`capabilities.ApiVersions` 不含 1 → 停止同步 + 告警 |
| 6 | `HqBatchSize` | int / 500 | 纯本地 | **沿用（仅上报）** | 上报每批记录数；配置同步载荷极小（< 64KB）不涉及批量；不进入云端表 |
| 7 | `HqTimeoutSeconds` | int / 30 | 纯本地 | **沿用** | 单请求超时：上报与 `config/sync` 共用；长轮询时客户端超时 = `HqTimeoutSeconds + WaitSeconds` |
| 8 | `HqCompress` | bit / 1 | 纯本地 | **沿用** | gzip：上报请求/响应；配置同步响应 > 32KB 时同样压缩（沿用同一协商） |
| 9 | `HqRetryMaxCount` | int / 10 | 纯本地 | **沿用** | 上报 Outbox 重试上限；配置拉取失败退避次数上限复用（不再加字段） |
| 10 | `HqUploadIntervalMinutes` | int / 5 | 纯本地 | **沿用（不改语义）** | 订单增量上报间隔（§14.2.6）；**不**用作配置拉取间隔 |
| 11 | `HqInsecureTransportAllowed` | bit / 0 | 云端权威（**本方案建议并入引导例外**，U3） | **沿用** | 允许内网 HTTP；开启即健康告警 `INSECURE_TRANSPORT` |
| **N1** | `HqConfigPullIntervalSeconds` | int / **60** | 纯本地（新增，V2） | **新增** | 配置拉取轮询间隔（15–3600；0 = 禁用拉取，仅上报） |
| **N2** | `HqConfigLongPollSeconds` | int / **0** | 纯本地（新增，V2） | **新增** | 长轮询等待秒（0–50；0 = 纯短轮询；云端 `SupportsLongPoll=false` 时忽略） |
| **N3** | `StoreConfig.StoreConfigVersion` | int / 0 | 纯本地（新增，V2） | **新增** | 本地已对齐的云端门店级版本（**避免与 `TerminalConfig.ConfigVersion` 同名混用**） |
| **N4** | `StoreConfig.LocalChangeSeq` | bigint / 0 | 纯本地（新增，V2） | **新增** | 本地改动序号（同店乱序判重；不参与跨端时间比较） |

> **废弃**：无（11 个全部在职）。`HqUpload*` 整块在 07 9A.7 的「混合三类」裁决与上表一致：凭据/合规/安全基线 5 个云端权威、批次/超时/压缩/间隔/重试 5 个纯本地、接入开关 1 个共享+引导例外。

### 4.4 断线重连、离线缓存、补偿同步

| 场景 | 规则 |
|---|---|
| **离线营业** | Master 本地库就是运行时权威 → 断云 100% 正常营业（划单/屏推送/打印与云端无关）。配置拉取失败**只是后台重试**，绝不影响任何订单路径（不进事件队列/不共享线程池） |
| **离线改配置** | Shared 字段：本地管理端照常改、立即生效、`LocalChangeSeq++`、进 report 合并缓冲（同字段只留最后值）；Cloud 字段本地只读（断网也不放开）；Local 字段不上报 |
| **缓存** | 不需要额外「云端配置缓存」：本地库即缓存（持续运行中始终是最新生效值）；云端不可达时不提供任何「云端只读快照」界面 |
| **重连顺序** | **先 flush 再 pull**：网络恢复 → 先发 Outbox 中 Pending 的 `Config.Report` → 收到回执后立即 `sync(AfterReport)`；若 report 未成功，`sync` 仍可执行，但本地 Pending 字段在应用时被 Deferred（不覆盖） |
| **增量拉取** | `BaseConfigVersion < 云端版本` 且变更日志未截断 → `Changes[]`（自 `Base+1` 起按版本序合并，**同字段后者覆盖前者**，`OldValue` 取最早、`NewValue`/`ChangedAt`/`ChangedBy`/`Origin`/`FieldVersion` 取最后一次） |
| **全量快照** | 触发：`BaseConfigVersion == 0`（首接/换库）、`Base < 云端最早保留版本`（变更日志截断）、`Base > 云端版本`（防御）、`DailyCheck` 摘要不一致；返回 `Snapshot` = 云端管理面（Shared+Cloud）全量生效值；Master **只应用云端管理字段**，本地 Local/部署环境/引导字段未锁定项/本地 Pending 字段全部保留；`Snapshot` 缺某 TerminalCode 不等于删除本地终端 |
| **每日自愈对账** | 每日一次 `PullReason=DailyCheck` 带 `LocalDigest`；云端比对 `CloudDigest`：相同 → `UpToDate=true`；不同 → 回 `FullSnapshot=true`（同时记 `HQ_CONFIG_DIGEST_MISMATCH` 告警）；摘要规范化口径见 §8.5 |
| **失败与退避** | 单次失败不立即重试（等下一周期）；连续失败 ≥3 → 健康项 `HQ_CONFIG_PULL_FAILED`(Warn)；连续失败时指数退避封顶 10 分钟（仍不阻塞营业）；401 → 停止同步 + `HQ_TOKEN_INVALID`(Error)，本地继续营业；403 `STORE_DISABLED` → 停止同步 + 告警（报 `STORE_DISABLED`）；`429` 遵守 `Retry-After`；`5xx`/超时按普通失败 |
| **不静默降级** | `capabilities` 无 `ConfigSync` 或 `Supported=false` → 记 `HQ_CAPABILITY_DOWNGRADED`(Warn) 并停用配置同步（只上报），**不悄悄当成功** |

### 4.5 调度与频率

| 项 | 规则 |
|---|---|
| 拉取（短轮询） | 启动：服务就绪后 **15–30s 随机抖动**首拉（避免全连锁同时开机打爆云端）；周期：`HqConfigPullIntervalSeconds`（默认 60s，±20% 抖动） |
| 事件触发 | `AfterReport`（report 成功回执后立刻）、`Reconnect`（失败后首次成功）、`DailyCheck`（每日一次，建议本地时间 04:00–05:00 非营业时段 + 抖动） |
| 长轮询（可选） | `HqConfigLongPollSeconds > 0` 且云端 `SupportsLongPoll=true`：请求带 `WaitSeconds`；云端有 ≥1 变更或超时即返回；客户端超时 = `HqTimeoutSeconds + WaitSeconds` |
| 设备快照 | 每次 sync 都带全量 `Devices[]`（一店 ≤ 20 屏，实测 < 4KB）；不另设心跳接口 |
| 并发 | 单线程串行（与 §14.2.6 上报一致）；拉取与上报**互不阻塞**（两个独立的 Outbox/调度循环，但共用同一 HTTP 连接池） |

---

## 5. 配置合并与冲突

### 5.1 云端合并模型（只有门店级有模板继承）

```
KdsConfigTemplate（总部全局默认模板，27 个可继承字段；列 NULL = 模板未设）
        │  继承（mask[F] 缺省/false）
        ▼
KdsStoreConfig（每店一行；可继承列 + OverrideMaskJson）
   生效值 F = mask[F]=true ? 门店列值（可为 NULL=显式清空）
                          : (模板列值 ?? KDS schema 默认值)
   —— 其余列（StoreName / PosRoleMapJson / HqUploadEnabled / 15 个 Cloud 列）恒取门店列值
```

- **「显式覆盖 vs 继承默认」的标记 = `OverrideMaskJson` 的布尔位**（不是「值是否等于模板值」）。`mask[F]=true` 时即使值与模板相同也仍是覆盖（总部后续改模板不会带走它）。「恢复继承」= 云端把 `mask[F]` 置 false 且列置 NULL（同时为该店生成字段变更，下发到 Master）。
- **合并发生在云端**（`KdsStoreConfig` 存云端权威生效值）；Master 只存**生效值副本**，不存模板、不做合并（离线也没模板可用——用本地生效值）。
- **模板变更的展开**：总部改模板字段 F → 对每个 `mask[F]=false` 的门店，生成 `Origin=HqTemplate` 字段变更（`KdsConfigPush` 按店 +1 版本）；`mask[F]=true` 的门店**不变**、不产生变更（只在其门店详情显示「已覆盖，模板新值 = X」）。门店数多时为异步批量展开（事务分批），失败可重试（无状态，幂等按 `(StoreCode, ConfigVersion)`）。
- **`KdsTerminalConfig`（屏幕级，40 个 Shared 字段）**：无模板、无覆盖标记；云与门店都能改 → 逐字段 LWW（云端接收时间）+ 快照上报时 `VersionMonotonic`（D7）。云端的字段修改（含解绑 `IsEnabled=false`）走同一 `KdsConfigPush` 变更集。

### 5.2 场景表（合并在各处的结果）

| # | 门店侧 | 总部/云端侧 | 合并结果 | 下发 / 留痕 |
|--:|---|---|---|---|
| 1 | 门店显式覆盖 A（`mask[A]=true`） | 总部改模板 B（门店未覆盖 B） | A = 门店值；B = 新模板值 | B 下发 `Changes`（`Origin=HqTemplate`）；A 不变 |
| 2 | 门店显式覆盖 A | 总部改模板 A | A 仍 = 门店值（不跟随） | 无下发；门店详情显示「已覆盖（模板新值 = X）」 |
| 3 | 门店要回默认（云端点「恢复继承」） | — | `mask[A]=false`，列置 NULL → A = 模板值 ?? 默认 | 下发 `Changes`（`Origin=StoreCloud`）到该店 |
| 4 | 总部清空模板字段 B（列置 NULL） | — | 继承 B 的门店回 KDS 默认值 | 对这些店下发 `Origin=HqTemplate`；已覆盖门店不变 |
| 5 | 门店本地改 A（离线） | 云端改 B | 各自独立；联网后 A 上报被接受，B 待 pull 应用 | 无冲突 |
| 6 | 门店本地改 A（离线） | 云端也改 A（门店离线期间） | 复网后「先 flush 再 pull」：report 到达更晚 → **Local 赢**（LWW 云端接收时间）；云端值保留在 `Conflicts.CloudValue` | `Conflicts(Local, LwwReceiveTime)` + `KdsConfigReport.HasConflict=1` + 门店收到 `Notices[REPORT_CONFLICT]` |
| 7 | 门店本地改 A（在线） | 总部先改 A、门店基于旧版本再改 | 同 #6（同基线双改，LWW） | 同上 |
| 8 | 门店本地改 A（在线） | 门店的 report 先到被接受；总部后改 A | 云端后写 → 云端赢；下次 pull 把 A 改回云端值 | pull `Changes` + 云端 `KdsConfigReport` 无冲突（不同到达序）；门店管理端可见变更来源 |
| 9 | 门店本地改 `Cloud` 字段（越权/异常） | — | 本地拒绝 `CONFIG_FIELD_NOT_AUTHORITATIVE`；混入 report 也被云端 `Rejected` + 回 `CloudValue` | 下轮 pull 把本地拉回云端值 |
| 10 | 云端下发 `Local` 字段（异常） | — | 丢弃 + `Warning CONFIG_SCOPE_VIOLATION`（不进 `FailedFields`，不阻版本） | 云端 `Warning` 日志 |
| 11 | 同店 report 乱序（Outbox 重试导致旧报文后到） | — | 旧字段 `Overwritten(CONFIG_VERSION_STALE)` | `Overwritten[]`；终端不改值 |
| 12 | 快照上报：云端该终端字段在门店本轮拉取后被改过 | — | 该字段 `Overwritten`（Cloud 赢 `VersionMonotonic`），门店下轮 pull 拉回云端值 | `Conflicts(Cloud, VersionMonotonic)` |
| 13 | 快照里出现本地不存在的 `TerminalCode` | 云端台账有该屏字段 | `CONFIG_TARGET_NOT_FOUND`（进 `FailedFields`）；**不自动建终端行** | 云端门店详情见失败字段 |

### 5.3 版本语义（四个"版本"别混）

| 名字 | 归属 | 含义 | 谁递增 |
|---|---|---|---|
| `KdsStoreConfig.StoreConfigVersion` / 本地 `StoreConfig.StoreConfigVersion` | 云端权威 / 本地已对齐 | **门店级**配置版本（覆盖 StoreConfig + TerminalConfig 全部同步字段） | 云端每次接受任一字段写入 +1；Master 应用后跟到同值 |
| `KdsConfigPush.ConfigVersion` | 云端 | 某一次变更集产出的门店级版本（= 该次递增后的 `StoreConfigVersion`） | 随变更集 |
| `LocalChangeSeq` | 本地 `StoreConfig.LocalChangeSeq` | 本地改动序号（同店单调；只在同一门店内有意义） | 本地保存一次 +1 |
| `TerminalConfig.ConfigVersion` / `AppliedConfigVersion` | 门店本地（Master↔屏） | 屏级握手版本（**既有**，本方案不动） | 既有写路径/屏上报 |

### 5.4 首接与会话边界

- **首次接入引导**：本地先填 4 个引导字段（`HqEndpoint` / `HqStoreToken` / `HqUploadEnabled=1` / `HqInsecureTransportAllowed`）→ `capabilities` 握手成功 → 云端 `BootstrapLocked[]` 把这 4 个字段锁成本地只读（V2 代码实现）。
- **首接初始化（云端无该店 `KdsStoreConfig` 行）**：第一次 sync 时云端以**门店当前生效值**建行——27 个可继承字段一律 **`mask=true`（视为门店显式覆盖）**，避免首接就被模板/默认值抹掉现场配置；之后由总部/门店管理员主动「恢复继承」。`TemplateId` 指向默认模板（若已有）。云端在首接响应里告知 `StoreConfigVersion`（首接通常为 1）并回 `FullSnapshot=true`（`Base=0`）让两侧对齐。
- **换库/重装 Master**：本地 `StoreConfigVersion=0` → 走 `FullSnapshot`；`DeviceKey` 随新终端绑定重新生成；云端台账按 `(StoreCode, TerminalCode)` 认领为同一块屏（`TerminalId` 变了也不影响云端身份）。
- **`HqUploadEnabled=0`**：0 外连（不上报、不拉取、不协商）；本地配置仍按纯本地模式工作。

---

## 6. 设备台账（沿用云端现有设备表；KDS 只定写入契约）

### 6.1 唯一标识

- **云端键 = `(StoreCode, TerminalCode)`**（与 `KdsTerminalConfig` 联合主键同键、与云端现有设备台账表对齐）。
- **不用** `DeviceKey`（永不出店，9A.7）；**不用** `TerminalConfig.Uid`（本店 GUID，换 Master/重建库即变，9A.7 裁决）。
- `TerminalCode` 由门店本地 Master 建终端时确定（管理端 B-08 / 初始化向导），一次确定后不随硬件变（换屏重绑沿用同一 `TerminalCode`，06 §5.1「换屏重绑同码恢复配置」）。

### 6.2 设备管理页列 ← 来源映射

| 页面列 | 字段 | 来源 | 刷新时机 |
|---|---|---|---|
| 设备名称 | `TerminalName`（设备快照内） | Master `TerminalConfig.TerminalName` | 每次 sync |
| 工作模式 | `WorkMode` | Master 派生：`TerminalType=Composite` → `Composite`；否则按 `Role`/`VisibleStages` → `Prep`/`Cook`/`Expo`（多工序逗号连接） | 每次 sync。**语义见未决 U1** |
| 状态 | `Status` | 云端按「门店上报的 `Online` 且 `LastSeenAt` 在阈值内」→ 在线；否则离线；另有 待激活 / 已停用 / 已解绑（云端台账状态机，原有） | 每次 sync + 新鲜度超时 |
| 操作系统 | `OsName` | 终端遥测 → Master 内存 `TerminalPresence` → sync 的 `Devices[]` | 每次 sync（**依赖终端遥测，当前无数据源，见 U11**） |
| 系统版本 | `OsVersion` | 同上（另有 `ClientVersion` = KDS 客户端/壳版本，用于「总部统一版本」跟踪） | 同上 |
| 门店编号 | `StoreCode` | 云端门店主数据（已有表） | 静态 |
| 机构编码 | `OrgCode` | 云端门店主数据（已有表；**KDS 不存该字段**，未决 U2） | 静态 |
| 门店名称 | `StoreName` | 云端门店主数据（Shared，双向 LWW：换牌自助改名） | 门店上报 / 云端改 |

**操作语义**：

| 按钮 | 语义（KDS 侧契约） |
|---|---|
| 查看 | 展示设备快照 + 该屏 `KdsTerminalConfig` 当前生效字段（云端只读视图） |
| 编辑 | 编辑云端台账属性（备注等，属云端既有表）+ 可编辑 `KdsTerminalConfig` 的共享字段（如 `TerminalName`/`Role`/`VisibleStages`/`Merge_*`/`IsEnabled`）→ 生成字段级下发（`Origin=StoreCloud`/`HqDirect`）走 `config/sync` 到 Master |
| 复制 | 以一台设备为模板在云端预登记一台新设备（复用 `TerminalCode` 新值 + 名称/工作模式），状态「待激活」；**不复制** `DeviceKey`/运行时数据；到店后在 Master 建终端用同 `TerminalCode` → 首次 sync 上报即认领 |
| 解绑 | 见 §6.3 |

### 6.3 绑定 / 解绑流程

**绑定（云端台账层面；与 `DeviceKey` 握手是两个不同层面）**

```
[路径 A · 云端预登记（复制 / 新建）] 云端台账新建 (StoreCode, TerminalCode)=Pending(待激活)
        到店：Master 管理端建终端同 TerminalCode（或初始化向导）→ 首次 sync 上报 Devices[]
        → 云端按 (StoreCode, TerminalCode) 认领 → Bound
[路径 B · 先线下（离线优先，推荐默认）] 门店先在 Master 建终端并营业（TerminalConfig + DeviceKey 本地生成）
        → 首次 sync 上报 Devices[] → 云端自动建账为 Bound（BoundSource=Reported）
        （如云端已有该 TerminalCode 的 Pending 记录 → 转为认领 Bound(Claimed)）
```

- **设备鉴权握手（`DeviceKey`）只发生在门店内网**：屏 ↔ Master：`POST /api/Terminal/Bind {TerminalCode, 管理员口令} → {TerminalId, DeviceKey}`（06 §5.1 / 08 §10.5 既有）。云端**不参与**、也拿不到 `DeviceKey`。
- 云端管理端「新增设备」若允许填 `TerminalCode`，必须校验同店唯一（与云端设备表唯一键一致）；不允许云端创建一个本地不存在的 `KdsTerminalConfig` 行（云端不能凭空造终端，D15）。

**解绑（D11，用户可感知的行为）**

```
云端「解绑」：
  ① 现有设备台账：Status=Unbound、UnboundAt=now、操作人留痕（不物理删除记录）
  ② 若 KDS 同步开启：生成 TerminalConfig.IsEnabled=false 字段变更（Origin=DeviceUnbind）→ KdsConfigPush（该店版本 +1）
  ③ Master 下次 sync 应用（同一事务）：
       IsEnabled = 0        → KdsHub 拒绝连接（既有「本终端已被停用」）
       DeviceKey 轮换        → 生成新随机值写入本地列（不回传云端、不下发屏）
       撤销该终端屏会话      → UserSession.RevokedAt/RevokedReason（§13.11.4 既有规则）
       ReloadProjectionAsync → 推 ConfigChanged 给该终端组
  ④ 本地 TerminalConfig 行保留（不删）；ConfigVersion 照常递增
```

- **重新绑定/启用**：云端把台账置回 Bound 并下发 `IsEnabled=true`（`Origin=DeviceEnable`）；但屏必须本地重新 `POST /api/Terminal/Bind` 拿新 `DeviceKey`（旧屏持有旧密钥 → 连不上）。
- **数据归属**：解绑**不迁移**任何历史数据（订单 / 明细 / `OperationLog` / 统计都挂 `StoreId`，永属原门店）；云端台账记录保留可查（`Unbound` 筛选）；解绑≠删除；`TerminalCode` 可再次认领同一块屏。
- **门店离线时解绑**：云端台账立即 `Unbound`，但停用指令只能等门店下次 sync（**非实时**，如实告知；要立刻停屏由门店本地 Owner 操作 `PUT /api/Admin/terminals/{uid}` 停用）。云端「下发记录」页该条显示 `Pending（待门店拉取）`。

### 6.4 在线状态

| 状态 | 判定（云端） | 展示 |
|---|---|---|
| 在线 | 最近一次 sync 中该 `TerminalCode` 的 `Online=true` **且** 云端 `LastSeenAt` 距今 ≤ 阈值（默认 300s） | 绿点 / 在线 |
| 离线（终端离线） | `Online=false`（Master 可达云端，但该屏与 Master 无 SignalR 连接） | 灰 / 离线 |
| 离线（门店失联） | 该店的 sync 间隔 > 阈值（`LastSyncAt` 过期）→ 该店**全部**设备视为离线，标记 `门店失联` | 灰 / 离线·门店失联 |
| 待激活 | 云端预登记 `Pending`，尚未被门店上报认领 | 黄 / 待激活 |
| 已停用 / 已解绑 | 云端台账状态 | 红 / 已停用（已解绑） |

- **在线判定源在 Master**（`TerminalPresenceService`：SignalR 连接存在即在线，不设心跳、0 查库）；云端只是「快照 + 新鲜度」。**不采信门店时钟**（`LastSeenAt` = 云端接收时间）。

---

## 7. 权限（对齐 §13.11.5 三级角色 + 11 项权限矩阵）

### 7.1 账号与作用域（云端自有账号，不入门店 DDL）

| 云端角色 | 作用域 | 说明 | 对应 §13.11.5 |
|---|---|---|---|
| `HqAdmin`（总部管理员） | `Hq`（跨店） | 门店主数据、全局模板、Cloud 字段、门店凭据签发、设备台账（跨店）、云端账号、审计 | 新增总部角色（云端概念；**未决 U8** 是否写进 PRD） |
| `HqViewer`（总部只读） | `Hq`（跨店） | 只看跨店配置/设备/报表，无任何写 | 新增总部只读角色 |
| `StoreOwner`（店长） | `Store`（本店） | 本店共享配置（覆盖/恢复继承）、本店设备台账（编辑/解绑）、本店云端账号 | = §13.11.5 `Owner`（作用域收窄到本店） |
| `StoreManager`（值班经理） | `Store`（本店） | 只读配置 + 报表；**不能**改配置/解绑设备 | = `Manager` |
| `StoreViewer`（老板看数） | `Store`（本店） | 只读（报表/看板/配置只读） | = `Viewer` |
| `Operator`（屏账号） | — | **不能登录云端**（只属于门店本地 §13.11.5） | = `Operator` |

> 云端账号与门店本地 `UserAccount` **不互通**（两套身份：门店本地 = 局域网管理端/屏账号；云端 = 总部与店长控制台账号）。若后续要打通，走 `UserAccount.ExternalId` 先例另开卡（U8）。

### 7.2 权限矩阵（**复用 P01–P11，不加第 12 项**；「云端」= 云端控制台内的权限，门店本地权限不变）

| 权限点（§13.11.5） | HqAdmin | HqViewer | StoreOwner | StoreManager | StoreViewer | 说明 |
|---|:---:|:---:|:---:|:---:|:---:|---|
| P01 `SCREEN_BUMP` 屏划单 | ❌ | ❌ | ❌ | ❌ | ❌ | 云端不代理屏操作（06 §5.3.6） |
| P02 `SCREEN_UNDO_OWN` 撤自己的 | ❌ | ❌ | ❌ | ❌ | ❌ | 同上 |
| P03 `SCREEN_HANDOVER` 屏上换人 | ❌ | ❌ | ❌ | ❌ | ❌ | 同上 |
| P04 `VIEW_REPORTS` 看报表/看板 | ✅ 跨店 | ✅ 跨店 | ✅ 本店 | ✅ 本店 | ✅ 本店 | 云端只读聚合面（数据来自 §14 上云） |
| P05 `UNDO_OTHERS` 撤他人操作 | ❌ | ❌ | ❌ | ❌ | ❌ | 云端不代理业务操作 |
| P06 `VOID_SOLD_OUT_RECOVER` 报损/沽清/恢复 | ❌ | ❌ | ❌ | ❌ | ❌ | 同上 |
| P07 `REPRINT` 补打 | ❌ | ❌ | ❌ | ❌ | ❌ | 同上 |
| **P08 `CONFIG_EDIT` 改配置/模板/屏绑定** | ✅ **Hq 作用域**：全局模板 + Cloud 字段 + 单店 Shared 字段（远程协助，留痕）+ 门店主数据 + 设备台账（跨店：编辑/复制/解绑/预登记） | ❌ | ✅ **本店作用域**：本店 Shared 字段（覆盖/恢复继承）+ 本店设备台账（编辑/解绑） | ❌ | ❌ | 作用域决定可写范围；**任何角色都不能改 `Local` 字段上云** |
| P09 `ACCOUNT_MANAGE` 账号/会话 | ✅ 云端全部账号（总部+各店） | ❌ | ✅ 本店云端账号（不含总部账号） | ❌ | ❌ | 门店本地 `Operator` 账号不在云端管 |
| P10 `DB_ADMIN` 数据库设置/备份还原 | ❌ | ❌ | ❌ | ❌ | ❌ | 本机资源操作，**云端永不代理**（06 §5.3.6） |
| P11 `DIAGNOSTICS_EXPORT` 导出诊断 | ✅ 跨店汇总（白名单脱敏：无 `DeviceKey`/`HqStoreToken`/口令哈希/`StaffName`） | ❌ | ✅ 本店 | ✅ 本店 | ❌ | 对齐 §13.11.5 Viewer 无 P11 |

### 7.3 边界红线（写死）

1. **云端拿不到**：`DeviceKey`、`HqStoreToken` 明文、口令/PIN 哈希、`StaffName`、门店本地账号表、订单明细以外的本机数据（白名单原则，06 §5.3.1 铁律 3）。
2. **总部管理员不能替门店改 `Local` 字段**（`StationIds`/`TableIds`/`TableAreaIds`/`DeviceKey`/`TerminalCode`/`StoreId`/本机调优参数…），也**不能关停门店营业**（云端无 kill switch：配置字段里没有任何一个能让 Master 停止接单；解绑只停某一块屏）。
3. **门店店长不能改 `Cloud` 字段**（`AllowKitchenCancel`/`EnableManageUndo`/会话与口令策略 9 项/`HqUploadScope`/`HqEndpoint`/`HqApiVersion`/`HqInsecureTransportAllowed`）与 `StoreCode`；越权 → `CONFIG_FIELD_NOT_AUTHORITATIVE`。
4. **跨店只读**：`StoreOwner` 看不到别的店；`HqViewer`/`HqAdmin` 看跨店只读聚合（不提供跨店明细里的 PII/凭据）。
5. **云端审计**：所有云端写操作（模板/Cloud 字段/门店 Shared 字段/设备绑定/解绑/门店主数据/云端账号）写云端审计（Who/At/StoreCode/Table/Field/RecordKey/Old/New/Origin/Ip），并与 `KdsConfigPush.TriggeredBy` / `KdsConfigReport` 互相对得上。

---

## 8. 接口契约（给云端实现；OpenAPI 见 `docs/Design/cloud-sync/openapi.json`）

> OpenAPI 3.1.0；schema 通过 `$ref` 指向 `./config-sync.schema.json#/$defs/...`。**入站（Master→云端）严格 `additionalProperties:false`，出站（云端→Master）宽松 `additionalProperties:true`**（对齐 KDS 约定）。所有 JSON 字段 PascalCase；时间 ISO 8601 带时区；云端按**接收时间**判定先后。

### 8.1 通用约定（沿用 `KDS-11` §14.2.1）

| 项 | 规定 |
|---|---|
| 基址 | `StoreConfig.HqEndpoint`（如 `https://hq.example.com/kds`）；上报与配置同步**同基址** |
| 认证 | `Authorization: Bearer <HqStoreToken>` + `X-Store-Id: {StoreId}`（必须与 token 所属门店一致，否则 `403 STORE_SCOPE_FORBIDDEN`）；`X-Api-Version: 1` |
| 幂等 | 所有 POST 带 `X-Batch-Id`（GUID）。`/config/report` 必须 `== MessageId`（重复回放首次结果，不重复仲裁；同 MessageId 但 body 不同 → `409 BATCH_CONFLICT`）。`/config/sync`、`/config/ack` 幂等 |
| 压缩/超时 | `Content-Encoding: gzip`（`HqCompress=1`，>32KB 强制）；超时 `HqTimeoutSeconds`（默认 30s；长轮询 = 30 + `WaitSeconds`） |
| 时间 | 全部 `ISO 8601` 带时区；云端时间以云端时钟为准（`ServerTime` 下发给 Master 校准） |
| 错误信封 | `{ "ErrorCode": "...", "ErrorMessage": "...", "Reason": "..." }`；成功响应体亦带 `"ErrorCode":"OK"`（允许） |
| 错误码（本契约新增，均为预留命名，V2 进 08 §10.6） | `STORE_SCOPE_FORBIDDEN`(403)、`CONFIG_TARGET_NOT_FOUND`、`CONFIG_FIELD_UNKNOWN`、`CONFIG_DIGEST_MISMATCH`（后三个用于 `Rejected`/`Overwritten`/`FailedFields` 的 `Reason`，不作 HTTP 错误码）；PRD 06 §5.3.2 已预留：`CONFIG_VERSION_STALE` / `CONFIG_FIELD_NOT_AUTHORITATIVE` / `CONFIG_SCOPE_VIOLATION` / `CONFIG_LOCKED_BY_CLOUD` / `CONFIG_PUSH_APPLY_FAILED`；沿用 §14.2.5：`UNAUTHORIZED`(401) / `STORE_DISABLED`(403) / `VALIDATION_FAILED`(400) / `RATE_LIMITED`(429) / `SERVER_ERROR`(500/503) |

### 8.2 `POST /api/v1/config/sync`（Master 拉取 + 设备快照；核心）

**请求**（严格，`SyncRequest`）：

```json
{
  "StoreCode": "SZ001",
  "BaseConfigVersion": 11,
  "LocalDigest": "9f2c…64hex…（仅 DailyCheck 带，其余可省略/null）",
  "PullReason": "Interval",
  "AppliedConfigVersion": 11,
  "Devices": [
    { "TerminalCode": "TERM-001", "TerminalName": "切配屏1", "WorkMode": "Prep",
      "Online": true, "OsName": "Windows 11", "OsVersion": "10.0.22631",
      "ClientVersion": "1.4.2", "TerminalConfigVersion": 7 }
  ],
  "WaitSeconds": 0
}
```

**响应**（宽松，`SyncResponse`；下例为增量）：

```json
{
  "ErrorCode": "OK",
  "ServerTime": "2026-12-19T10:00:00+08:00",
  "StoreCode": "SZ001",
  "StoreConfigVersion": 12,
  "UpToDate": false,
  "FullSnapshot": false,
  "CloudDigest": "3a7c…64hex…",
  "Changes": [
    { "Table": "StoreConfig", "RecordKey": "SZ001", "Field": "DefaultTotalTimeoutSeconds",
      "OldValue": 1200, "NewValue": 900, "ChangedAt": "2026-12-19T09:58:12+08:00",
      "ChangedBy": "hq-ops", "Origin": "HqTemplate", "FieldVersion": 4 },
    { "Table": "TerminalConfig", "RecordKey": "TERM-002", "Field": "IsEnabled",
      "OldValue": true, "NewValue": false, "ChangedAt": "2026-12-19T09:59:01+08:00",
      "ChangedBy": "hq-ops", "Origin": "DeviceUnbind", "FieldVersion": 2 }
  ],
  "Snapshot": null,
  "RemovedTerminals": [],
  "BootstrapLocked": ["HqEndpoint", "HqStoreToken", "HqUploadEnabled", "HqInsecureTransportAllowed"],
  "Notices": []
}
```

**云端处理口径（实现清单）**：

1. 鉴权 + `X-Store-Id` 匹配 + 门店启用 + `ConfigSync.Supported`；写设备快照（`Devices[]`，按 `(StoreCode, TerminalCode)` upsert 进现有设备台账；`LastSeenAt=now`）。
2. `BaseConfigVersion == 当前版本`：`DailyCheck` 或带了 `LocalDigest` 且 `== CloudDigest` → `{UpToDate:true, Changes:[], FullSnapshot:false}`；`LocalDigest != CloudDigest` → `FullSnapshot=true` + `Notices[FULL_SNAPSHOT_REQUIRED]`。`BaseConfigVersion == 0` → `FullSnapshot=true`。`Base` 落后于变更日志最早保留版本 → `FullSnapshot=true`。`Base > 当前版本`（异常）→ `FullSnapshot=true`。
3. 增量：取 `KdsConfigPush` 中 `ConfigVersion > Base` 的所有行，按版本序、按 `(Table, RecordKey, Field)` 合并（`OldValue` 取最早）→ `Changes[]`；把 `DeliveredAt/DeliveredBaseVersion/Status(Delivered)` 回填到这些行（状态机 `Pending → Delivered → Applied|PartialFailed`，`Delivered` 不覆盖 `Applied`）。
4. `FullSnapshot`：`Snapshot.StoreConfig` = 45 个同步字段生效值；`Snapshot.Terminals[]` = 本店 `KdsTerminalConfig` 各行 40 字段生效值（**不含**云端未知/本地已删终端）。
5. 空 `Changes` 且 `UpToDate=false`（如仅设备快照变化）→ 允许 `Changes: []`。
6. 响应体不含 `HqStoreToken`、不含 `Local` 字段、不含部署环境。

### 8.3 `POST /api/v1/config/report`（上报 + 仲裁回执）

**请求**（严格，`ConfigReport`；`Snapshot=false` = StoreConfig 实时增量；`Snapshot=true` = TerminalConfig 按需快照全量共享字段）：

```json
{
  "MessageId": "6f1c2a7e-3b4d-4c5e-8f9a-0b1c2d3e4f5a",
  "StoreCode": "SZ001",
  "BaseConfigVersion": 11,
  "LocalChangeSeq": 37,
  "Snapshot": false,
  "ReportedAt": "2026-12-19T10:05:00+08:00",
  "Changes": [
    { "Table": "StoreConfig", "RecordKey": "SZ001", "Field": "LogLevel",
      "OldValue": "Information", "NewValue": "Debug",
      "ChangedAt": "2026-12-19T10:04:51+08:00", "ChangedBy": "admin-01" }
  ]
}
```

**响应**（`ConfigConflictResult`，四类分开列）：

```json
{
  "ErrorCode": "OK",
  "MessageId": "0b6a2c1e-9d8f-4a7b-8c6d-5e4f3a2b1c0d",
  "ReportMessageId": "6f1c2a7e-3b4d-4c5e-8f9a-0b1c2d3e4f5a",
  "StoreCode": "SZ001",
  "StoreConfigVersion": 13,
  "Accepted":  [ { "Table": "StoreConfig", "RecordKey": "SZ001", "Field": "LogLevel", "FieldVersion": 3 } ],
  "Rejected":  [ { "Table": "StoreConfig", "RecordKey": "SZ001", "Field": "PasswordMinLength",
                   "Reason": "CONFIG_FIELD_NOT_AUTHORITATIVE", "CloudValue": 8, "LocalValue": 6 } ],
  "Overwritten": [],
  "Conflicts": [ { "Table": "StoreConfig", "RecordKey": "SZ001", "Field": "DefaultTotalTimeoutSeconds",
                   "CloudValue": 900, "LocalValue": 1200, "Winner": "Local",
                   "ResolutionBasis": "LwwReceiveTime", "ResolvedAt": "2026-12-19T10:05:00+08:00" } ],
  "ReceivedAt": "2026-12-19T10:05:00+08:00"
}
```

**云端处理口径（仲裁算法，实现清单）**：

```
逐字段 F = (Table, RecordKey, Field)：
 1. F 不在 field-catalog（Syncable=true）：
      Scope=Local → Rejected{Reason=CONFIG_SCOPE_VIOLATION}
      Scope=Cloud → Rejected{Reason=CONFIG_FIELD_NOT_AUTHORITATIVE, CloudValue=当前值}
      未知字段名 → Rejected{Reason=CONFIG_FIELD_UNKNOWN}
 2. Snapshot=false（增量）：
      LocalChangeSeq <= 该字段 LastLocalChangeSeq → Overwritten{CONFIG_VERSION_STALE, CloudValue}
      否则 ACCEPT：
        若 该字段云端最后变更版本 > 报文 BaseConfigVersion → Conflicts{CloudValue, LocalValue, Winner=Local, ResolutionBasis=LwwReceiveTime}（仍接受）
 3. Snapshot=true（终端快照）：
      Table≠TerminalConfig → Rejected{CONFIG_SCOPE_VIOLATION}
      (StoreCode, TerminalCode) 在 KdsTerminalConfig 无行 → Rejected{CONFIG_TARGET_NOT_FOUND}（不新建/不删除行）
      云端该字段最后变更版本 > 报文 BaseConfigVersion → Overwritten{CONFIG_VERSION_STALE, CloudValue} + Conflicts{Winner=Cloud, VersionMonotonic}
      否则 ACCEPT
 4. 任一字段 ACCEPT：该字段 FieldVersion+1、更新列（StoreConfig 的 27 个可继承字段同时 mask[F]=true）、
     整条报文所有 ACCEPT 字段合入同一个新 StoreConfigVersion（+1），写一行 KdsConfigPush(Origin=StoreReport, Status=Pending)；
     同一事务内写 KdsConfigReport（含 Rejected/Overwritten/Conflicts JSON，HasConflict = Conflicts 非空）
 5. 重复 MessageId：直接回放 KdsConfigReport 的行内容（不重复仲裁、不再 +1 版本）
```

### 8.4 `POST /api/v1/config/ack`（应用回执）

```json
{ "StoreCode": "SZ001", "ConfigVersion": 12, "AppliedAt": "2026-12-19T10:00:03+08:00",
  "FailedFields": [] }
```

响应 `{ "ErrorCode": "OK", "StoreCode": "SZ001", "ConfigVersion": 12, "RecordedAt": "…" }`。
云端把 `KdsConfigPush(StoreCode, ConfigVersion)` 置 `Applied`（`FailedFields` 空）或 `PartialFailed`（非空，写 `FailedFieldsJson`，门店详情标「下发失败字段」）。幂等（同版本重复 Ack 以最后一次为准）。**有 Deferred 字段时 Master 不 Ack 该版本**（见 §9 用例 3）。

### 8.5 `GET /api/v1/ingest/capabilities` 扩展 + 摘要口径

响应新增 `ConfigSync` 块（`CapabilitiesConfigSync`）：

```json
"ConfigSync": {
  "Supported": true, "MinPullIntervalSeconds": 15, "MaxPullIntervalSeconds": 3600,
  "MaxChangesPerPush": 500, "MaxDevicesPerSync": 500, "ChangeLogRetentionDays": 90,
  "SupportsLongPoll": false, "LongPollMaxSeconds": 0,
  "SupportsFieldOverrides": true, "SupportsTerminalSnapshot": true
}
```

**`LocalDigest` / `CloudDigest` 规范化口径（两侧必须一致，否则摘要永远不等）**：取云端管理面生效值 → 集合 `{(Table, RecordKey, Field) → Value}`（`StoreConfig` 一行，`RecordKey=StoreCode`；`TerminalConfig` 每行，`RecordKey=TerminalCode`）→ 按 `Table`、`RecordKey`、`Field` 的**序数（ASCII）排序** → 逐项 `"Table|RecordKey|Field|" + canonicalJson(Value)` 用 `\n` 连接（`canonicalJson`：无空白、UTF-8、对象键排序、数字用 `InvariantCulture`、`bool` 为 `true/false`、`null` 为 `null`、字符串按 JSON 转义）→ UTF-8 字节的 SHA-256 → 小写 hex。字段集合 = `field-catalog.json` 中 `Syncable=true` 的字段 + 云端存在的所有 `KdsTerminalConfig` 行（缺失行不补默认值）。

### 8.6 样例与校验（已实测）

`docs/Design/cloud-sync/examples/` 5 个样例已用 `npx ajv-cli`（draft 2020-12）逐条校验：`sync-request`/`sync-response`/`report-request`/`report-response`/`ack-request` 全部 **valid**；负数用例：`ConfigReport` 多一个未声明字段 → `must NOT have additional properties`（严格入站生效）；`BaseConfigVersion=-1` → `must be >= 0`。schema 编译：`npx ajv-cli compile -s config-sync.schema.json --spec=draft2020 --strict=false` → `schema … is valid`。

---

## 9. 边界用例表（★ = 最容易实现跑偏的点）

| # | 输入 / 场景 | 期望输出 | 验收点 |
|--:|---|---|---|
| 1 | ★ 门店断外网 3 小时，本地改共享字段 A 生效；云端期间也改 A | 复网先 flush 再 pull：report 到达更晚 → **Local 赢**（LWW 云端接收时间）；云端 `KdsConfigReport.Conflicts` 记 `{CloudValue, LocalValue, Winner=Local, LwwReceiveTime}`、`HasConflict=1`；门店收到 `Notices[REPORT_CONFLICT]` | 两处冲突可见，不静默 |
| 2 | ★ 断网期间总部改 Cloud 字段（`PasswordMinLength`） | 复网 pull 应用新值；离线期间本地管理端该字段置灰、API 报 `CONFIG_FIELD_NOT_AUTHORITATIVE`；若异常混入 report → `Rejected` + 回 `CloudValue` | 本地只读 + 拒绝可报错 |
| 3 | ★ sync 返回字段 A 的 `Changes`，但本地 A 仍有未回执的 Pending 上报 | A **不被覆盖**（Deferred）；其余字段照常应用；**本轮不推进 `StoreConfigVersion`、不发 Ack**（下轮带同一 `BaseConfigVersion` 重取）；report 回执到达后收敛（ACCEPT → 本地值==云端值幂等跳过；REJECT/OVERWRITE → 本地改回云端值） | 不丢本地更新、不死循环 |
| 4 | ★ 本地当前 A 既不等于 `OldValue` 也不等于 `NewValue`（如崩溃丢 report） | 不覆盖；把本地值入列待上报、A 记 Deferred；本轮不推进版本；下轮 report 仲裁收敛 | CAS 兜底，不静默丢 |
| 5 | ★ `BaseConfigVersion=0`（首接/换库）或落后超过变更日志保留（如停业 45 天） | `FullSnapshot=true` + `Snapshot`；Master 只应用云端管理字段（Shared+Cloud），保留 Local / 部署环境 / `DeviceKey` / 引导字段未锁定项 / 本地 Pending 字段 | 不把 Local/凭据带进云端、不抹本地 |
| 6 | ★ 云端下发的 `TerminalConfig` 字段指向本地不存在的 `TerminalCode`（或本地已软删） | 该字段进 `FailedFields`（`CONFIG_TARGET_NOT_FOUND`），**不自动新建终端行**、不复活软删行；其余字段照常应用；Ack 带 `FailedFields` → 云端 `PartialFailed` + 门店详情可见 | 云端不能凭空造终端 |
| 7 | ★ 云端（异常）下发 `Local` 字段（`DeviceKey`/`StationIds`/`TableIds`/`TableAreaIds`/`TerminalCode`/Hq 批次类） | 丢弃 + `Warning CONFIG_SCOPE_VIOLATION`；**不进 `FailedFields`、不阻版本推进** | 三处一致的 Scope 守卫 |
| 8 | 云端下发门店旧版本不认识的字段（云端已升级、门店程序旧） | 进 `FailedFields`（`CONFIG_FIELD_UNKNOWN`），其余照常；云端见「需升级门店版本」提示 | 前向兼容 + 可见 |
| 9 | 门店显式覆盖 A；总部改模板 A | A 仍为门店值；无下发；云端显示「已覆盖（模板新值 X）」 | 显式覆盖标记独立于值相等 |
| 10 | 门店未覆盖 B；总部改模板 B | B 自动继承新模板值 → 下发该店（`Origin=HqTemplate`），`ConfigVersion+1` | 继承者跟随 |
| 11 | 门店点「恢复继承」 | `mask[A]=false` + 列 NULL → 生效值 = 模板值 ?? KDS 默认 → 下发 `Origin=StoreCloud` | 可逆 |
| 12 | 总部把模板字段清空（NULL） | 继承该字段的店回 KDS 默认并下发；已覆盖店不变 | — |
| 13 | 同店 Outbox 乱序：旧 report 后到 | 旧报文字段 `Overwritten(CONFIG_VERSION_STALE)`，值不变 | `LocalChangeSeq` 判旧 |
| 14 | 终端快照上报：云端该终端字段在门店本轮拉取之后被改过 | 该字段 `Overwritten`（Cloud 赢 `VersionMonotonic`）+ `Conflicts(Winner=Cloud)`；门店下轮 pull 拉回云端值 | 快照不能用 LWW |
| 15 | 首次接入（云端无该店行，门店已有非默认配置） | 云端按门店当前生效值建行，27 个可继承字段 **`mask=true`**（覆盖），之后可手动恢复继承；回 `BootstrapLocked[]` | 首接不得抹掉现场配置 |
| 16 | `HqUploadEnabled=0` | **0 次外连**（不上报、不 sync、不协商） | 对齐 M13-2 |
| 17 | 云端不可达（DNS 失败 / 502 / 超时 30s） | 营业 0 阻塞；本周期失败不立即重试；连续 ≥3 → `HQ_CONFIG_PULL_FAILED`(Warn)；退避封顶 10 分钟 | 离线营业红线 |
| 18 | 云端返回 401（token 失效/轮换过） | 停止同步 + `HQ_TOKEN_INVALID`(Error)；本地继续营业；管理端提示重填 token | 不静默 |
| 19 | 云端 `capabilities` 无 `ConfigSync` 或 `Supported=false` | 停用配置同步（只上报）+ `HQ_CAPABILITY_DOWNGRADED`(Warn) | 不静默降级 |
| 20 | ★ 设备在线状态：Master 在拉取（门店在线）但某屏已与 Master 断连 | 该设备 `Online=false` → 状态「离线（终端离线）」；Master 失联 > 300s → 该店全部设备「离线（门店失联）」 | 在线源在 Master、新鲜度在云端 |
| 21 | 云端预登记 `Pending` 设备（`(StoreCode, TerminalCode)`），门店本地建同 `TerminalCode` 后 sync | 认领为 `Bound`（`BoundSource=Claimed`），不产生额外下发行 | 不重复建账 |
| 22 | 门店本地新建终端，云端未登记 | 首次 sync 自动建账 `Bound`（`BoundSource=Reported`） | 离线优先默认路径 |
| 23 | ★ 云端解绑，门店离线 | 台账立即 `Unbound`；下发行 `Pending（待门店拉取）`；复网 sync 后：`IsEnabled=0` + `DeviceKey` 轮换（非清空！）+ 撤销该屏会话 + 推 `ConfigChanged`；本地行保留 | 离线非实时要可见；空 DeviceKey 会放开鉴权 |
| 24 | 解绑后重新启用 | 云端置回 Bound + 下发 `IsEnabled=true`；屏必须本地重新 `POST /api/Terminal/Bind` 取新 `DeviceKey` 才能连（旧密钥失效） | 密钥轮换生效 |
| 25 | 解绑后数据归属 | 订单/明细/`OperationLog`/统计仍属原 `StoreId`，不迁移；云端台账保留 `Unbound` 记录可查 | 不删数据 |
| 26 | 并发：本地管理端改 A 的同时 sync 返回含 A 的 change | 本地写路径与 apply 串行化（本地事务）；CAS 不匹配 → 走用例 4；不出现「半应用」（一次事务内按字段落库 + 版本 + 重载投影 + 推 `ConfigChanged`） | 单写者事务 |
| 27 | `BaseConfigVersion > 云端版本`（异常/恢复旧库） | 云端 `FullSnapshot=true`（防御）；Master 正常应用（不回退本地版本号以下） | 不静默卡死 |
| 28 | 同一 `StoreCode` 两个实例同时 sync（测试库接了生产云 / 误克隆） | 云端按最新 report LWW；同 `StoreCode` 出现不同实例标识（V2 可选 `InstanceId`）→ `Notices[DUPLICATE_STORE_INSTANCE]`（Warning）；本方案只告警不阻断 | 见 U12 |
| 29 | 时间格式/精度 | 请求/响应时间一律 ISO 8601 带时区；本地写库秒级截断；**`ReceivedAt` 用云端时钟**，`ReportedAt`/`ChangedAt` 只留痕 | 对齐 AGENTS 时间口径 |
| 30 | 同字段多次断网改动（A: 1→2→3） | report 合并只发最后值（3）；`LocalChangeSeq` 记最后一次；云端只接受一次（版本 +1） | 不攒千条报文 |

---

## 10. 影响面 / 文档联动 / 不动清单

### 10.1 V2 落地时需同步的文档（**本卡不改 PRD/DDL/schema**，由 PM 决定建文档卡）

| 位置 | 改什么 |
|---|---|
| `KDS-00-版本记录.md` | 追加一行（云端结构设计 + 4 个本地列 + 引导例外 4 字段 + 模板口径） |
| `KDS-06` §5.3 | 补「拉取模型（D3）」「StoreConfigVersion 命名定稿（§5.3.7 #3）」「引导例外第 4 字段 `HqInsecureTransportAllowed`」；§5.3.6 明确「全局默认模板 ≠ 跨店批量改配置」（U2） |
| `KDS-07` 附录 9A | 9A.2 修正云端权威 18 → **17**（§1.2 B）；新增本地 4 列（纯本地）；9A.8 计数（79 → 83 业务）；`HqStoreToken` 存储格式 `dpapi:` 注 |
| `KDS-07` §9.1 / 两份 DDL | `StoreConfig` 加 `StoreConfigVersion` / `LocalChangeSeq` / `HqConfigPullIntervalSeconds` / `HqConfigLongPollSeconds` 4 列（V2 实现卡） |
| `KDS-08` §10.6 / §10.8 | 预留错误码进表（`STORE_SCOPE_FORBIDDEN` / `CONFIG_TARGET_NOT_FOUND` / `CONFIG_FIELD_UNKNOWN` / `CONFIG_DIGEST_MISMATCH`）；云端契约指到 `docs/Design/cloud-sync/` |
| `KDS-10` §13.11.5 | 若拍板写进 PRD：新增总部角色 `HqAdmin`/`HqViewer` 与「作用域」概念（U8） |
| `KDS-11` §14.2 | `capabilities` 增 `ConfigSync` 块；`/api/v1/config/*` 三点列入契约 |

### 10.2 交付给云端「系统设置模块」PM 的落地清单

1. 执行 `docs/Design/cloud-sync/cloud-kds-config-ddl.sql`（5 张表，幂等；**不建**门店表/设备表）。
2. 按 `openapi.json` 实现 4 个端点（`capabilities` 扩展 + `config/sync` + `config/report` + `config/ack`），用 `config-sync.schema.json` 做请求校验与契约测试（`additionalProperties:false` 入站 / 宽松出站）。
3. 云端账号与授权：`HqAdmin`/`HqViewer`/`StoreOwner`/`StoreManager`/`StoreViewer` + `StoreScope`（§7）；审计接入云端既有审计。
4. 设备台账：把 `sync` 请求的 `Devices[]` 写入**现有设备台账表**（列映射 §6.2）；解绑动作按 §6.3 生成 `DeviceUnbind` 字段变更并更新台账状态。
5. 云端页面：门店级配置（模板值/覆盖值/恢复继承）、屏幕级配置、下发记录（`KdsConfigPush`：待拉取/已送达/已应用/部分失败 + 失败字段）、配置冲突（`KdsConfigReport WHERE HasConflict=1`）。
6. 凭据：`HqStoreToken` 签发（一次性展示）+ 只存 `TokenHash`（SHA-256 hex）；校验用哈希比对。

### 10.3 不动清单

- ❌ 不改 `src/**`、`docs/Prd/**`、`docs/Prd/KDS-DDL-*.sql`、`docs/Prd/schema/**`、`docs/ProtoType/**`（本卡只出方案/契约）。
- ❌ 不改既有 **Master ↔ 屏** 通道（`/api/Terminal/{id}/Config`、`ConfigChanged`、`ConfigVersion`/`AppliedConfigVersion`）。
- ❌ 不改 §14 上报契约（`/api/v1/ingest/batch`、`/capabilities` 既有字段、错误码表），只**扩展** `capabilities.ConfigSync`。
- ❌ 不设计云端门店表 / 设备表 DDL（云端已有）；不设计云端账号表 DDL。

---

## 11. 未决问题（需 PM / 用户拍板；不阻塞按本方案出卡）

| # | 问题 | 影响 | 建议 |
|--:|---|---|---|
| **U1** | 云端设置模块现有的**门店表 / 设备台账表**真实表名、主键与门店编码列名（是否就叫 `StoreCode`/`TerminalCode`）、设备表是否已有「解绑」状态字段与唯一键 | DDL 与 `Kds*` 表的逻辑外键/唯一键对接；本方案按 `(StoreCode, TerminalCode)` 假定 | 云端 PM 确认后，本方案 DDL 只需改注释（不建物理 FK）；若设备表唯一键不是 `(StoreCode, TerminalCode)` 需补唯一约束 |
| **U2** | 截图「**工作模式**」列的语义：是「切配/制作/传菜/综合」（`TerminalType`+`Role` 派生，本方案默认）还是客户端形态（`Kds.App` WPF / 浏览器 / MAUI Worker）？ | `DeviceSnapshot.WorkMode` 取值域 | 建议按前者（`Composite`/`Prep`/`Cook`/`Expo`）；若为后者，Master 另报 `ClientKind` 字段 |
| **U3** | `KDS-06` §5.3.2 引导例外只有 3 个字段（`HqEndpoint`/`HqStoreToken`/`HqUploadEnabled`）；**内网明文 HTTP 首接**需要 `HqInsecureTransportAllowed=1`，而 9A.2 判它「云端权威（本地只读）」→ 新店在首接前改不了 | 内网/VPN 明文部署的新店接不进来 | 把 `HqInsecureTransportAllowed` 并入引导例外（**第 4 个引导字段**），握手后随 `BootstrapLocked[]` 锁定；改 06 §5.3.2 + 9A.2 一句 |
| **U4** | PM 卡面配置分层把 `StationIds`/`TableIds` 列入「门店权威（双向同步）」，与 07 9A.3/9A.7 判「纯本地」冲突 | 若同步：云端存本店 GUID/桌台名，换 Master / 重建库即失效且跨店不可解释 | 按 9A **不上云**（本方案）；若用户坚持要「云端看到屏绑了哪些档口/桌台」，走**带编码快照的只读报表**（9A.7 已给路径），不同步本列 |
| **U5** | PM 卡面把 `CardSize`/`DishSortMode`/视图排序/声音开关列为「屏幕本地权威（云只读）」，与现状（仍在 `TerminalConfig`，共享、按需快照）冲突；另外 UI 清单 Q1 也挂着这批字段「屏上能否改」的开放问题 | 字段归属与云端是否可改 | 按现状：随 `TerminalConfig` 共享（云端只读展示 + 可远程改）；9 项显示偏好才是终端本地。若要下放，另开卡改 9A/DDL |
| **U6** | 「解绑」是否要**踢屏**：本方案默认 = 台账解绑 + 下发停用（`IsEnabled=false`）+ 轮换 `DeviceKey`（D11）；用户可能只想「台账解绑」不踢正在工作的屏 | 设备管理页交互与现场风险 | 默认按 D11（解绑=停用，安全优先）；若只要台账解绑，去掉下发字段变更那一半（方案里已分离为两步） |
| **U7** | `HqStoreToken` 轮换/重签的交付方式：本方案 = 云端重签（只存新哈希、一次性展示）+ 现场重填；**不**走配置管道自动下发（违反「凭据不出店/不进配置管道」） | 运维成本 | V2 先只支持「云端重签 + 现场重填」；后续可选一次性 enrollment code（见 `TOKEN_ROTATION_PENDING` Notice 预留） |
| **U8** | 云端账号是否写进 PRD §13.11.5（新增 `HqAdmin`/`HqViewer` + 作用域）？云端账号与门店本地 `UserAccount` 是否要打通（SSO/绑定） | 权限矩阵文档口径 | 建议：云端账号作为「云端系统设置模块」自有概念，本方案 §7 写清矩阵；**不**打通本地账号（另开卡） |
| **U9** | `Station` 共享字段（7 个，按需快照）本版**不纳入**同步（只做 `StoreConfig` + `TerminalConfig`，对齐追加口径 4）；9A.4 列为「按需快照」 | 云端看档口反选规则 | 建议 V2.1 再加 `KdsStationConfig` 表（同模板），本期不做 |
| **U10** | 云端系统设置模块是否**已有**「全局默认模板/策略」机制可复用？若有，`KdsConfigTemplate` 可只做映射表或直接复用 | 多一张表的归属 | 默认按本方案建 `KdsConfigTemplate`；云端有现成机制则映射/替换，合并算法不变 |
| **U11** | 设备管理页「操作系统 / 系统版本」两列**当前无数据源**（终端不报 OS/版本）：需要终端在 SignalR 连接或心跳带上 `osName/osVersion/appVersion`（小改，另开卡）→ Master 内存 `TerminalPresence` 记录 → sync 上报 | 两列显示为空 | V2 首期同步落地（一并给「总部统一版本」看板用）；落地前两列可空 |
| **U12** | 同店多实例（测试库接生产云 / 误克隆 Master）只告警不阻断；`InstanceId` 字段本方案未定义 | 误配风险 | 建议 V2 在 `Devices[]` 外层加 `InstanceId`（启动随机 GUID，仅内存）→ 云端 `DUPLICATE_STORE_INSTANCE` 告警；本期预留 |
| **U13** | 冲突处理的运营流程（PRD 06 §5.3.7 #5 已留位置：7 天未处理升级到区域负责人）与云端【配置冲突】页面归属 | 运营闭环 | 沿用 PRD 建议；页面归云端设置模块，不在本卡设计 UI |

---

## 12. PM 验收清单（本方案是否可交付）

- [x] 拓扑选型 + 理由（一朵云多租户 / 门店云=租户视图 vs 独立门店服务；离线/版本/成本三条都答了）—— §2 D1、§3.1
- [x] 三级职责边界 + 每份数据的**权威副本**—— §3.2 矩阵
- [x] 下发通道选型 + 理由（轮询 vs WebSocket/长轮询；NAT/断网常态）—— §2 D3、§4.1–§4.2
- [x] `HqUpload*` **逐字段**处置（实测 11 个；对账卡面 13 的差异；新增/沿用/不废弃）—— §1.2 A、§4.3
- [x] 断线重连 / 离线缓存 / 补偿同步（增量 vs 全量、先 flush 再 pull、CAS、Deferred、DailyCheck 摘要）—— §2 D8、§4.4
- [x] 合并规则（总部模板 vs 门店覆盖：改 A / 改 B、显式覆盖标记、恢复继承）—— §2 D6、§5.1–§5.2
- [x] 冲突：`ConfigVersion` 乐观锁 + LWW 落地、谁赢、审计留痕—— §2 D7、§5.3、§8.3
- [x] 设备台账：建台账（沿用云端现有表）/ 绑定（`DeviceKey` 握手只在内网）/ 解绑（D11）/ 离线状态上报（随 sync）—— §6
- [x] 设备唯一标识：`(StoreCode, TerminalCode)`，不是 `DeviceKey` 也不是本地 `Uid`；解绑后数据归属—— §6.1、§6.3
- [x] 权限：总部管理员 vs 店长边界，对齐 §13.11.5 三级角色 + 11 项矩阵（不新增权限点，加作用域）—— §7
- [x] 约束：复用 `ConfigVersion` + `ConfigChanged`（Master→屏不动）；离线可营业；不落明文凭据—— §3.4、§4.4、§2 D13
- [x] 边界用例 ≥6 条（**30 条**，★ 标注 9 条）—— §9
- [x] 追加口径：不设计云端门店表/设备表；只设计 门店级配置 / 屏幕级配置 / 下发记录 增量表 + 契约；DDL + OpenAPI/JSON Schema —— §3.3、§8、`docs/Design/cloud-sync/`
- [x] 交付物可机检：DDL 括号/BEGIN-END 平衡、列与 `field-catalog.json` 一一对齐（脚本核对 0 缺 0 多）；JSON 全部 `ajv` 编译/校验通过 —— §8.6、§10.1
