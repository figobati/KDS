# POS ↔ KDS 对接沟通确认清单

> 沟通对象：KDS 产品/研发 PM  
> 提出方：POS 研发  
> 日期：2026-12-16  
> 依据：`POS-对接契约.md`（对接文档 v1，2026-12 修订版）+ `schema/`（schema v1.0，对应文档 v6.81）  
> 状态：活跃（POS 方案设计阶段，待 KDS 侧逐项回复）

---

## 一、背景与目的

POS 已按最新契约与 schema 完成一期对接方案设计。一期范围确定为**最小闭环**：

- POS → KDS：送单时推送 `Order.Create`（仅已送单菜品，`DishStatusID=1`）；
- KDS → POS：接收 `Item.Complete` 回执，落地到 POS 现有划单体系；
- 加菜/改单/退菜按契约逐步补齐（`Order.Update`、`Item.Remove`、`Item.Cancelled`）。

设计过程中发现 **schema 与契约文档存在若干不一致**，以及若干**需要 KDS 产品/研发明确的业务口径**。请 KDS 侧按本文逐项回复，以便双方定稿、安排联调。

---

## 二、已对齐、无需再议的事项（仅同步）

以下内容双方已明确，POS 按此实现：

| 项 | POS 口径 |
|---|---|
| `StoreId` | 传 JSON string（POS 门店 ID，如 `"1813"`），与 KDS 部署配置 `Kds:StoreId` 完全一致 |
| 无桌台订单（快餐/奶茶/零售等） | `Tables` 传空数组 `[]`；不传 `TableId` 空串方案 |
| `PosOrderNo` | 使用 POS 订单唯一 ID（`OrderInfo.UID`），全生命周期不变 |
| `LineNo` | POS 为每条订单明细分配稳定的递增整数（从 1 起、不重用），加菜使用新 `LineNo`；POS 本地维护 `LineNo ↔ 明细` 映射 |
| `GiftQty` / `IsGift` | `GiftQty` 传整行赠菜份数；`IsGift` 按 `GiftQty > 0` 派生；`0 ≤ GiftQty ≤ Qty` |
| `ItemCode` 与 `DishItemId` | 按契约优先 `ItemCode` 匹配基础资料，`DishItemId` 视 POS 菜品 UID 格式决定是否携带 |
| 时间格式 | 统一 ISO 8601 带偏移 `+08:00`（POS 入库时间为 `T` 分隔无偏移，推送前补偏移） |
| 幂等 | 入站以 `EventId` 幂等；POS 出站回执接收端按 `X-Idempotency-Key`（或 body `IdempotencyKey`）去重 |
| 校验方向 | 入站严格（POS 不多发字段）；出站宽松（POS 忽略未知字段） |
| 送单范围 | 未送单草稿菜不推 KDS；仅推 `DishStatusID=1` 的已送单菜品 |
| 工序阶段 | 一期 POS 不展示/不处理多工序，仅认**最终阶段**（默认 `Expo`，可由 POS 配置）；非最终阶段回执仅记日志忽略 |
| 多终端 | 各收银终端各自推送各自操作；KDS 回执统一推到主 POS（`IsAppHost` 本机配置），主 POS 写库后各终端共享 SQL Server 数据可见 |
| `Item.Complete` 落地 | 写 POS 划单体系（`OrderZhuoTaiDish.IsHuaCai/HuaCaiNum` + `OrderHuaDanPart`）；快餐已结算订单已迁 `His*` 表，回执仅改 `HisOrderZhuoTaiDish` 对应字段 |

---

## 三、需 KDS 侧确认的问题

> 优先级说明：**P0 = 阻塞一期开发/联调**；**P1 = 影响业务口径，需尽快明确**；**P2 = 联调与部署配合**。  
> 表中「建议/我方倾向」为 POS 拟定方案，如无异议请回复「同意」，有调整请给出明确口径。

### A. 契约文档与 Schema 冲突（请确认以哪个为准，并修正文档/schema）

| 编号 | 优先级 | 问题 | 现状与冲突点 | POS 建议 / 请 KDS 回复 |
|---|---|---|---|---|
| A1 | **P0** | **出站回执请求体结构以哪份为准？** | 契约 §4 示例为 `{"EventType","IdempotencyKey","Payload"}`；但 `outbound.schema.json` 的 `Base` 为 `allOf: [Envelope]`，要求 `EventId/PosSource/StoreId/Timestamp/ProtocolVersion` 全必填，且继承 `Envelope.additionalProperties:false`。按 schema 校验契约示例会失败。 | 请确认 KDS 实际发出的 JSON 是「契约 §4 简版」还是「完整 Envelope + IdempotencyKey」。POS 接收端将按**宽松解析**（只取 `EventType/Payload/IdempotencyKey`，忽略其余字段）。请同步修正 `outbound.schema.json` 的 `Base` 定义，使与真实报文一致。 |
| A2 | **P0** | `Item.Complete` 示例 `StationId: null` 与 schema 冲突 | 契约 §7.2 示例第 220 行 `"StationId": null`；schema 中 `StationId` 引用 `Guid`（不允许 null）。 | 请确认 KDS 实际是否可能发 `null`；建议 KDS **省略字段而非传 null**（或 schema 允许 null）。POS 侧将兼容「缺省/空/null」均视为无档口。 |
| A3 | **P1**（二期用到） | `NotifyState` 号段语义有两套定义 | 契约 §5：`0 无通知 / 10 起菜中 / 20 已起菜 / 30 等叫 / 40 催菜 / 50 加急 / 60 赠菜 / 70 沽清申请`；`common.schema.json` 描述：`0 未知 / 10 待叫起 / 20 已起菜 / 30 等叫 / 40 已出品 / 50 已退菜 / 60 已报损 / 70 已清理`。另 `EVENT-INVENTORY.md` 称曾计划写 `enum`，但 schema 强调不写 enum。 | 请给出**最终唯一号段表**（注意号段只增不改），并同步契约 §5 与 `common.schema.json` 描述。一期不推 `Item.Notify`，但请先定稿避免二期返工。 |
| A4 | **P1** | `Order.Split.Moves.ToTableId` 是否允许空串？ | `TableRef.TableId` 已放宽为 `GuidOrEmptyOrBlank`（允许 `""`），但 `Order.Split.Moves.ToTableId` 仍引用 `GuidOrEmpty`（只允许空 GUID，不允许 `""`）。 | 请确认无桌台/空桌台拆单时 `Moves[].ToTableId` 规矩：建议统一放宽为 `GuidOrEmptyOrBlank`；如不放宽，POS 将统一填空 GUID `00000000-0000-0000-0000-000000000000`。 |
| A5 | **P1** | `Item.SoldOut`：`Status=Active` 时 `SoldOutType` 必填——schema 未强制 | 仅文字描述「`Status = Active` 时 `SoldOutType` 必填」，schema 未写条件约束。 | 请确认该约束由 KDS **业务层**校验并返回 `VALIDATION_FAILED` 还是缺省容忍？建议在 schema 中补条件约束或在契约写明业务层兜底行为。 |
| A6 | **P2** | schema 文件头描述事件数笔误 | `inbound.schema.json` description 写「16 个入站事件」，实际 `oneOf` 17 项；`outbound.schema.json` 写「8 个出站事件」，实际 9 项（`EVENT-INVENTORY.md` 为 17 + 9 = 26）。 | 请确认无遗漏/重复事件，并修正两处 description 笔误。 |

---

### B. 业务口径与接口约定（POS 需要 KDS 明确答复）

| 编号 | 优先级 | 问题 | 请 KDS 明确的内容 |
|---|---|---|---|
| B1 | **P0** | **`PosSource` 与 `StoreId` 的现场取值口径** | ① `StoreId`：POS 用门店系统门店 ID（如 `"1813"`）是否就是 KDS 侧 `Kds:StoreId` 的约定值？② `PosSource`：POS 计划用「终端标识」（如 `SelfPos01` / 终端 SN），KDS 是否只做展示/日志、不要求固定格式？同一门店多终端推同一个单时，是否允许不同 `PosSource`？ |
| B2 | **P0** | **快餐/奶茶/零售/自助场景的 `OrderType` 取值规则** | 契约仅 `DineIn / Takeaway / Pickup`。POS 一期涉及快餐、奶茶、零售、PayKC、自助（Buffet）。请确认：① 快餐/奶茶/零售无桌台订单统一传 `Takeaway` 是否可接受？还是应传 `Pickup`？② 自助（Buffet）是否传 `DineIn` + 实际桌台？③ 是否还有按支付/取餐方式细分 `Takeaway` 与 `Pickup` 的业务规则？ |
| B3 | **P0** | **无桌台订单的 `Tables` 与 `TableCode` 展示要求** | 已确认 `Tables: []` 与 `[{TableId:"",TableCode:""}]` 等价。请确认：① KDS 对 `Tables: []` 的订单展示（列表/筛选/取餐号）是否有特殊要求？② 是否希望 POS 把「快餐/渠道名/取餐号」放进 `TableCode` 或 `Remark`？③ POS 计划统一传 `Tables: []`，请确认。 |
| B4 | **P0** | **菜单/基础资料由谁维护？`Menu.Sync` 与订单的关系** | 契约 §3.4 的 `Menu.Sync / DiningTable.Sync / Station.Sync / Staff.Sync` 方向为 POS → KDS。请确认：① 一期 KDS 菜品/桌台是否由 KDS 管理端自行配置，POS 只需在推单时用 `ItemCode`（或 `DishItemId`）匹配即可？② `ItemCode` 双方约定用什么编码（POS 菜品编码/自增 ID/GUID）？③ 若 KDS 要求先 `Menu.Sync`，是否可放到二期？一期是否允许仅按 `ItemCode` 匹配或由 KDS 预先配好测试菜品？ |
| B5 | **P0** | **`Item.Complete` 的「最终阶段」与多工序处理** | POS 一期不做多工序展示，只认最终阶段（拟默认 `Expo`，可配置）。请确认：① KDS 一期回执的 `Stage` 是固定 `Expo`，还是会按菜品工序配置发 `Prep/Cook/Expo` 多头回执？② 若会发多阶段，POS 只处理最终阶段（或 `IsFullComplete=true && RemainingQty=0`）是否可接受？③ 最终阶段值应由双方约定为固定值，还是 POS 可配置接受任意阶段？ |
| B6 | **P0** | **部分完成的处理方式与能力声明字段缺失** | ① 契约测试 #22 提到 POS 声明 `SupportsPartialComplete=false`、测试 #23 提到 `SupportsItemUndo=false`，但契约正文与 schema 中**没有找到该能力声明字段/握手方式**。请明确：能力声明放在哪（部署配置 / 握手接口 / 报文字段），KDS 如何读取？② POS 一期回执落地方式：收到 `Item.Complete` 后把 `CompletedQty`（本次份数）累加到 `HuaCaiNum`，`IsFullComplete=true` 时置 `IsHuaCai=1`。请确认 KDS 对「支持部分完成」与「不支持部分完成」的 POS 分别会怎么发回执（是否都逐次发 `IsFullComplete=false`，直到整行完成才发 `true`）？③ `Item.Undo`（撤销划单）一期 POS 计划不做，是否按 `SupportsItemUndo=false` 由 KDS 管理端置灰撤销入口？请确认该声明如何配置。 |
| B7 | **P0** | **加菜/改单/退菜的事件选择** | POS 计划：① 首次送单发 `Order.Create`（含已送单全部明细）；② 后续加菜发 `Order.Update`（带新 `LineNo`，无桌台时不带 `SourceTableId` 或带空 GUID，因为 schema `SourceTableId` 是 `GuidOrEmpty`，不接受空串）；③ 改数量/备注/规格发 `Order.Update`；④ 退菜按份发 `Item.Remove`，不走 `Order.Update` 降 Qty。请确认 KDS 是否接受该事件选择，以及改单、退菜时 `Order.Update` 与 `Item.Remove` 的先后/互斥要求。 |
| B8 | **P1** | **快餐已结算订单的回执落地** | 快餐收银完成后订单从 `Order*` 迁移到 `HisOrder*`。请确认：① KDS 在订单结算后仍可能发 `Item.Complete` / `Item.Cancelled` / `Order.Done`，POS 按 `PosOrderNo` 匹配到已结算订单并仅更新 `HisOrderZhuoTaiDish` 字段（`IsHuaCai/HuaCaiNum`），是否满足 KDS 闭环要求？② 快餐结算后 `Order.Done` 到达是否需要 POS 做任何回传/确认？ |
| B9 | **P1** | **非一期出站事件如何响应** | POS 一期只处理 `Item.Complete`。KDS 若推送 `Item.Cancelled / Order.Done / Item.Void / Heartbeat / Item.SoldOutRequest / Item.UnableToCook / Item.Undo / Error`，POS 会返回 HTTP 2xx 并记录忽略日志（不崩溃、忽略未知 EventType，符合 schema 变更规则）。请确认：① KDS 是否接受该处理方式（不会因 POS 未业务落地而判失败/重推）？② 二期再逐个接入是否可行？③ KDS 是否对一期有必须响应的事件（如 `Heartbeat` 是否必需，频率/超时是多少）？ |
| B10 | **P1** | **划单回执是否要求 POS 回写状态给 KDS** | POS 收到 `Item.Complete` 写入本地划单（`OrderHuaDanPart` + `HuaCaiNum/IsHuaCai`）后，是否需要再向 KDS 发任何确认/回执事件（如 `Item.Notify`）？还是 HTTP 2xx 即闭环结束、无需逆向上报？请确认 KDS 侧是否存在「划单完成后又推 `Item.Undo` / 重复回执」的场景及幂等口径。 |
| B11 | **P1** | **多终端回执与主 POS 地址配置** | POS 方案：各终端各自向 KDS 推事件，但 KDS 回执只推送到主 POS（局域网可达地址）。请确认：① KDS 的 `PosReceipts:EndpointUrl` 是单地址还是支持多地址列表？② KDS 能否主动访问主 POS 局域网 IP:端口（网络要求/是否同网段）？③ 主 POS 换机/宕机时，`EndpointUrl` 修改的配置流程与生效方式是什么？是否有固定转发代理方案？ |
| B12 | **P1** | **回执投递可靠性、重试与鉴权** | 请明确：① `PosReceipts:ApiKey` 的生成/轮换规则，POS 接收端是否强制校验 `X-Api-Key`？② KDS 重试次数/间隔/死信保留多久，死信后如何人工补发？③ `IdempotencyKey` 幂等去重窗口多长？④ 重试时 `IdempotencyKey` 是否保持不变？⑤ POS 返回非 2xx 的测试/模拟方式（联调时如何验证重试链路）？ |
| B13 | **P1** | **`Order.Create` 重发与 `Order.Update` 的边界** | 契约描述「同 `PosOrderNo` 且未归档 → 合并/更新而非新建」。请确认：① POS 若因超时重试重发同一 `Order.Create`（同 `EventId`）或对已存在订单再发 `Order.Create`，KDS 期望的合并语义是什么？② 加菜到底是发 `Order.Update`（新 `LineNo`）还是重发 `Order.Create`？POS 计划前者，请确认。③ `Order.Update` 的 `Lines` 是只传新增/变更行还是整单全量行？schema 未明确，请确认。 |
| B14 | **P1** | **`Order.Split` 与换桌/并台/拆台的映射** | 一期 POS 入口含快餐类，中餐桌台操作是否纳入一期仍待定。请确认：① 换桌、并台、拆单是否都发 `Order.Split`？② 并台后原订单 `PosOrderNo` 归并规则是什么（KDS 以哪个 `PosOrderNo` 为准）？③ `Tables` 是目标订单的完整桌台列表还是增量？④ `Moves` 是否可省略？ |
| B15 | **P2** | **`Order.Close/归档与 Order.Done`** | 请确认 KDS 对订单归档时机（`Order.Done` 后？营业日结束？）、归档后重发/迟到事件的处理（`ORDER_NOT_FOUND`？），以及快餐订单结账后 KDS 是否仍需保留订单展示。 |
| B16 | **P2** | **`Order.Create` 的 `Lines` 必填与可选字段边界** | POS 一期拟只传必要字段（`LineNo/DishName/Qty` + `ItemCode/Spec/Taste/Unit/IsGift/GiftQty` 等已有值）。请确认 `DishItemId` 缺失、`Spec/Taste` 为空时 KDS 是否正常展示；套餐明细是否按普通 `DishLine` 平铺并带 `IsComboItem/ComboNo/ComboName/ComboSeq/ComboItemTotal`，以及 POS 套餐子项 `LineNo` 的分配要求（是否与主菜共享编号或独立递增）。 |

---

### C. 联调与交付配合（请 KDS 侧提供）

| 编号 | 优先级 | 事项 | 需要 KDS 提供/确认 |
|---|---|---|---|
| C1 | **P0** | 测试环境信息 | KDS 测试环境地址（host:port）、测试 `Kds:StoreId`、`PosReceipts:ApiKey`、网络可达方式（VPN/内网/公网） |
| C2 | **P0** | 测试基础数据 | 测试门店/菜品/桌台/档口是否由 KDS 预先配置？提供测试菜品 `ItemCode`/名称对照表；若一期走 `Menu.Sync`，提供同步联调方式 |
| C3 | **P0** | 回执联调方式 | POS 接收地址如何填（POS 局域网 IP:端口是否支持）？KDS 是否有模拟回执推送工具或接口可手工触发 `Item.Complete`？ |
| C4 | **P1** | 契约测试与样例数据 | `schema/README.md` 提到 24 条契约测试与 `fixtures/`，当前仓库未看到 `fixtures` 目录。请提供合法/非法样例报文与契约测试数据包，作为双方验收依据 |
| C5 | **P1** | 验收与上线范围确认 | 一期验收是否仅覆盖「送单 → KDS 展示 → KDS 划单 → POS 划单落库」最小闭环？二期（改单/退菜/沽清/通知/基础资料同步等）的排期与范围请同步 |
| C6 | **P2** | 对接人与沟通机制 | 双方技术对接人、问题响应群、联调时间窗口、契约变更通知机制（新增必填字段需提前一版本公告） |

---

## 四、POS 侧拟定的一期实现口径（供 KDS 确认）

1. **推送时机**：送单成功后将本次已送单菜品（`DishStatusID=1`）发往 KDS；首次送单发 `Order.Create`，后续加菜/改单发 `Order.Update`（新行用新 `LineNo`）；未送单草稿不推。
2. **事件格式**：入站严格按 `inbound.schema.json` 序列化，不额外塞字段；未知可选字段不传；时间统一 `+08:00`。
3. **接收处理**：POS 启动 HTTP 回执端点（`POST /kds/receipts`），校验 `X-Api-Key`（若配置）、按 `X-Idempotency-Key` 去重、宽松解析报文，处理后可重复投递幂等。
4. **回执落地**：`Item.Complete` → 累加 `HuaCaiNum`、整行完成置 `IsHuaCai=1` 并写 `OrderHuaDanPart`；快餐已结算订单只更新 `HisOrderZhuoTaiDish`；仅处理最终阶段（默认 `Expo`，可配），其它阶段记日志忽略。
5. **阶段划分**：一期仅做最小闭环与 `Order.Update` / `Item.Remove` / `Item.Cancelled`；基础资料同步（`Menu/Table/Station/Staff.Sync`）、沽清（`Item.SoldOut` / `Item.SoldOutRequest`）、通知（`Item.Notify` / `Hold` / `Release`）、报损（`Item.Void`）、`Item.Undo`、`Order.Split` 等按二期评估排期。
6. **可靠性**：POS 出站事件带持久化 Outbox，失败重试（同 `EventId` 重试，保证 KDS 幂等）；POS 接收失败返回非 2xx 由 KDS 按契约重试。

---

## 五、KDS PM 回复区（请逐项填写）

| 编号 | KDS 结论（同意 / 调整 / 待定） | 说明 / 最终口径 | 回复人 | 日期 |
|---|---|---|---|---|
| A1 | 同意，已修正 | KDS 实际发**简版** `{EventType, IdempotencyKey, Payload}`（PascalCase，3 字段）。已改 `outbound.schema.json` Base：去掉 `allOf[Envelope]`，改 `required:[EventType,IdempotencyKey,Payload]` + `additionalProperties:true`。POS 宽松解析正确。 | PM | 2026-12-16 |
| A2 | 同意，已修正 | KDS 无档口时确会发 `StationId:null`（`PosReceipts.ItemComplete` 的 `Guid? stationId`）。已改 schema：`StationId` 允许 `null`（oneOf Guid/null）。KDS 保持发 null 不省略，POS 兼容「缺省/空/null」均视为无档口。 | PM | 2026-12-16 |
| A3 | 以 schema/PRD 为准，已修正 | **权威号段**（PRD §2.16 / `common.schema.json`）：`0 未知 / 10 待叫起 / 20 已起菜 / 30 等叫 / 40 已出品 / 50 已退菜 / 60 已报损 / 70 已清理`（只增不改，未知忽略+告警）。契约 §5 原来写的「催菜/加急/赠菜/沽清」是**错的**，已改。 | PM | 2026-12-16 |
| A4 | 同意，已放宽 | 统一放宽为 `GuidOrEmptyOrBlank`。schema 已改；代码 `ParseMoves` 空串→`Guid.Empty` 已派卡（t_2845f774），合并后无桌台拆单传 `ToTableId:""` 即可。 | PM | 2026-12-16 |
| A5 | 缺省容忍，不补条件 | KDS 业务层现状：`SoldOutType` 缺失**默认 `UntilManual`**（不报错），仅校验非法值（非 UntilManual/UntilTime/LimitedQty 才 VALIDATION_FAILED）。schema 不写条件约束，业务层已兜底。 | PM | 2026-12-16 |
| A6 | 笔误，已修正 | 确认无遗漏：入站 17 + 出站 9 = 26。已修正两处 description。 | PM | 2026-12-16 |
| B1 | 同意 | ① `StoreId` = 门店唯一标识，POS 门店 ID（如 `"1813"`）即 `Kds:StoreId` 约定值，逐字符一致。② `PosSource` 仅日志/展示，不要求格式；同店多终端推同一单**允许不同 PosSource**（不参与业务键）。 | PM | 2026-12-16 |
| B2 | 明确口径 | ① 快餐/奶茶/零售无桌台 → 统一 `Takeaway`。② 自助 Buffet → `DineIn` + 实际桌台/座位。③ `Pickup` = 自提（线上下单到店取），与 `Takeaway`（外带）按取餐方式区分。 | PM | 2026-12-16 |
| B3 | 同意，统一空数组 | ① `Tables:[]` 正常展示（无桌台单，按取餐号排序/筛选）。② 请 POS 把**取餐号**放 `Remark`（或 `TableCode`），KDS 用其展示/叫号。③ 统一传 `Tables:[]` 可接受。 | PM | 2026-12-16 |
| B4 | 一期 KDS 自配，Menu.Sync 二期 | ① 一期 KDS 管理端自配菜品/桌台/档口，POS 推单用 `ItemCode` 匹配即可。② `ItemCode` 用 **POS 菜品编码**（字符串）。③ `Menu.Sync` 放二期；一期按 `ItemCode` 匹配 + KDS 预配测试菜品。 | PM | 2026-12-16 |
| B5 | KDS 按工序发多阶段，POS 认 IsFullComplete | ① KDS 按菜品工序配置**分阶段发** `Item.Complete`（Prep/Cook/Expo 各一次）。② POS 只处理最终阶段可接受，判定用 `IsFullComplete=true && RemainingQty=0`（不要单看 Stage）。③ 最终阶段值 POS 可配置（默认 Expo）；KDS 发的 Stage 即菜品配置工序。 | PM | 2026-12-16 |
| B6 | 能力声明在 KDS 管理端配置（非契约字段） | ① `SupportsPartialComplete`/`SupportsItemUndo` 不进契约/握手，是 **KDS 管理端对 POS 的能力配置**。② KDS 一律**逐次发** `Item.Complete`：部分完成发 `IsFullComplete=false`，整行完成发 `true`；POS 按 `CompletedQty` 累加、`IsFullComplete=true` 置 `IsHuaCai=1`。③ 一期 `Item.Undo` 由 KDS 管理端关闭（撤销入口置灰），POS 不做即可，收到也忽略。 | PM | 2026-12-16 |
| B7 | 接受 POS 方案 | ① `Order.Create` 首单 + `Order.Update` 加菜/改单 + `Item.Remove` 退菜，OK。② `SourceTableId` 无桌台填空 GUID `00000000-...`（schema 是 `GuidOrEmpty`，不接受空串——如需空串另开卡放宽）。③ `Order.Update` 与 `Item.Remove` 不互斥，可独立发。 | PM | 2026-12-16 |
| B8 | 满足闭环 | ① 满足：POS 按 `PosOrderNo` 匹配已结算订单，仅更新 `His*` 表对应字段。② `Order.Done` 到达**无需回传/确认**，HTTP 2xx 即闭环。 | PM | 2026-12-16 |
| B9 | 接受，一期可忽略 | ① KDS 接受 POS 返回 2xx 忽略未知 EventType（2xx 即投递成功，不会因 POS 未业务落地而重推）。② 二期逐个接入可行。③ `Heartbeat` 一期**非必需**，KDS 可配置关闭/降频。 | PM | 2026-12-16 |
| B10 | HTTP 2xx 即闭环 | POS 收到 `Item.Complete` 写本地划单后 **2xx 即闭环，无需逆向上报**。KDS 存在 `Item.Undo`（撤销划单）场景会推送，POS 一期不做撤销则忽略即可。 | PM | 2026-12-16 |
| B11 | 单地址 + 同网段 + 重启生效 | ① `PosReceipts:EndpointUrl` 一期**单地址**。② KDS 主动访问主 POS 局域网 IP:端口，需同网段/VPN 可达。③ 改配置后**重启 KDS 生效**；主 POS 换机时改 `EndpointUrl` 重启。 | PM | 2026-12-16 |
| B12 | 明确重试/幂等 | ① `ApiKey` 部署配置（appsettings），KDS 配了才发 `X-Api-Key`；POS 配了才校验。② 指数退避重试，超限转死信（Outbox 保留，可人工补发）。③ 幂等去重窗口建议 POS 侧 ≥24h。④ 重试时 `IdempotencyKey` **不变**。⑤ 联调验重试：POS 返回 500，观察 KDS 退避重试 + 幂等键不变。 | PM | 2026-12-16 |
| B13 | 幂等 + 增量 Lines | ① 同 `EventId` 重发 → 返回首次结果（幂等）；**不同 EventId** 对已存在 `PosOrderNo` 再发 `Order.Create` → 合并/更新（不新建）。② 加菜发 `Order.Update` + 新 `LineNo` ✅。③ `Order.Update` 的 `Lines` 传**新增/变更行**即可（全量也行，KDS 按 LineNo 幂等 upsert）。 | PM | 2026-12-16 |
| B14 | Split 全量真值 | ① 换桌/并台/拆单都发 `Order.Split`。② 并台后 `PosOrderNo` 以 POS 保留的主单号为准（KDS 跟随）。③ `Tables` = 目标订单**完整桌台列表**（全量真值，非增量）。④ `Moves` 可省略（无拆单明细时）。 | PM | 2026-12-16 |
| B15 | Order.Done 后归档 | KDS 归档时机：整单到终态（`Order.Done`）后归档；营业日结束统一清理。归档后迟到事件 → `ORDER_NOT_FOUND`。快餐结账后 KDS **保留订单展示**（不随 POS 归档而清）。 | PM | 2026-12-16 |
| B16 | 空字段正常展示 | `DishItemId` 缺失、`Spec/Taste` 为空 → KDS 正常展示（只不显示对应项）。套餐按普通 `DishLine` **平铺** + 带 `IsComboItem/ComboNo/ComboName/ComboSeq/ComboItemTotal`；子项 `LineNo` 与主菜**共享递增编号**（双方约定一致即可，KDS 只按 LineNo 定位行）。 | PM | 2026-12-16 |
| C1 | 待提供 | KDS 测试环境地址/网络需部署后提供。当前开发环境：`http://localhost:5000`、`Kds:StoreId=123`（内网联调需同网段）。 | PM | 2026-12-16 |
| C2 | KDS 提供 | 一期 KDS 管理端预配测试门店/菜品/桌台/档口，并提供测试菜品 `ItemCode` 对照表（联调前发）。 | PM | 2026-12-16 |
| C3 | POS 填局域网地址 | POS 接收地址填主 POS 局域网 IP:端口；KDS 无独立模拟工具，用**管理端划单**即可手工触发 `Item.Complete` 回执。 | PM | 2026-12-16 |
| C4 | 提供 fixtures | `fixtures/` 尚未入库，我安排补一份合法/非法样例报文 + 契约测试数据包，随仓库发。 | PM | 2026-12-16 |
| C5 | 确认范围 | 一期验收 = 「送单 → KDS 展示 → KDS 划单 → POS 划单落库」最小闭环。二期（改单/退菜/沽清/通知/基础资料同步）排期后续同步。 | PM | 2026-12-16 |
| C6 | 待定 | 对接人、响应群、联调时间窗、契约变更通知机制（新增必填字段提前一版本公告）——待双方定。 | PM | 2026-12-16 |
---

## 六、本轮新增事项（v7.22 · Menu.Sync 品类名）

| 编号 | 问题 | KDS 结论 | 说明 / 最终口径 | 回复人 | 日期 |
|---|---|---|---|---|---|
| D1 | `Menu.Sync` 只下发 `Items[].TypeCode`、不下发品类名 → KDS 新品类名 = 该 `TypeCode` 首条品项名（兵团42度/橙汁/棒子鱼…） | 已定（方案 A / 顶层 `Types[]`） | `Menu.Sync.Payload.Types` 可选数组：`[{TypeCode(1..64), TypeName(LocalizedText)}]`；KDS 按 `(StoreId, TypeCode)` upsert 覆盖 `DishType.TypeName`（`DishType.Uid` 不变 → 档口 `IncludeTypeIds` 引用不失效）；`Types` 缺省 / 空 → 新建回落首条品项名、已存在保留原名；同 `TypeCode` 重复后者有效名覆盖；`TypeName` 整对象替换（键只允许 `zh-CN`/`en-US`/`zh-TW`）；**`Items[]` 不得带 `TypeName`、`Types[]` 无 `SortOrder`**（严格 schema → 400 `VALIDATION_FAILED`）；同码多行由 POS 按 TypeCode 去重（`PrintOrder ASC, UID ASC` 第一行）发一份。设计见 `docs/Design/menu-sync-type-name.md`。 | PM | 2026-12-31 |

---

## 附：参考文件

- `Docs/05-专项/KDS对接/POS-对接契约.md`
- `Docs/05-专项/KDS对接/schema/README.md`
- `Docs/05-专项/KDS对接/schema/EVENT-INVENTORY.md`
- `Docs/05-专项/KDS对接/schema/common.schema.json`
- `Docs/05-专项/KDS对接/schema/inbound.schema.json`
- `Docs/05-专项/KDS对接/schema/outbound.schema.json`
