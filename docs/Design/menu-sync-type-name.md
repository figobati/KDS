# Menu.Sync 品类名契约缺口裁决：`Payload.Types[]` + `DishType` 改名 upsert

> 架构裁决 · t_24cd05b0 · 2026-12-31
> 基线 main `b6d331f`（分支 `wt/t_24cd05b0`）
> 受影响文档：`docs/POS-对接契约.md` §3.4、`docs/Prd/schema/inbound.schema.json#/$defs/MenuSync`、PRD 08 §10.3 / §10.6 / §10.8.5、PRD 07 §9.6、PRD 00 版本行（PM 同步，见 §8）
> 约定：**只增不改**——不动 `MenuSync` 现有字段与语义；不做 DDL / 迁移；不改领域模型（D12：KDS 定标准、POS 适配）；不新增 HTTP 错误码。
> 本卡只交设计：未改 `src/` / `schema/` / `PRD`（由 PM 同步、coder 落实现，改动点见 §5）。

---

## 1. 方案摘要（5 行）

1. **选方案 A**：`Menu.Sync.Payload` 增可选数组 `Types: [{ TypeCode, TypeName }]`（品类名 upsert 表，一行 = 一个 `TypeCode`）。**不采用方案 B**（`Items[].TypeName`），也不做 A+B 双源——一个品类名只允许一个权威来源。
2. `TypeName` 与 `ItemName` 同口径 = **LocalizedText 对象**；KDS 原样落 `DishType.TypeName`（raw JSON），展示仍走既有 `ResolveName(TypeName, MainLang)` 回退链 → 多语言 / 缺语言回退全部白拿。**整对象替换，不按键合并**。
3. **向后兼容**：`Types` 缺省 / `[]` / 条目 `TypeName` 全空白 → 视为「未提供」：新建品类回落「该 TypeCode 首条品项名」（**与今天逐字节一致**）；已存在品类**保留原名**（不写库、不碰 `UpdatedAt`）。缺 `Types` 永不报错，不新增错误码。
4. `PosEventService.ProcessMenuSyncAsync` 三处改动（§5）：① 循环前把 `Types` 解析成 `TypeCode → LocalizedText raw` 字典（重复项「后者有效名覆盖」）；② 新建 `DishType` 时 `TypeName` 优先取字典、缺则回落 `itemName`；③ **新增 else-if 已存在分支**：报文名与现值 raw 不等 → 覆盖 `TypeName` + `UpdatedAt/UpdatedBy`（`Uid` 不动 → 档口 `IncludeTypeIds` 不失效；存量那 7 个错名（「兵团42度」等）**下一次带 `Types` 的 sync 自动修回**，无需数据迁移）。
5. **附带裁决（问题 3）**：`DishType.DefaultStagePath` **不写默认值**（NULL 就是「POS/管理端未下发」，路由侧 `RouteResolver` 已兜底 `Prep,Cook,Expo`）；「阶段未下发」的真实成因是**管理端 DTO 没下发 StagePath**（`admin.html` 的 `admMapDishes` 写死 `stages:[]`），不是 `Menu.Sync` 缺 `StagePath` → **另开卡**，本卡不动（§3 D7）。

---

## 2. 现场复现链（代码事实，逐跳）

| # | 跳 | 代码事实 |
|:-:|---|---|
| 1 | 报文只有 `TypeCode` | `docs/Prd/schema/inbound.schema.json` `$defs/MenuSync`（L511–608）：`Payload` 仅 `SyncMode` + `Items`；`Items[]` 的 `TypeCode` 在 L559–563（"品项类型编码，用于档口反选"），**无 `TypeName`、无 `Types`**；`Payload.additionalProperties=false` → POS 今天哪怕想多带也会被 400。 |
| 2 | 建品类只能拿菜名 | `PosEventService.ProcessMenuSyncAsync`（`src/Kds.Api/Services/PosEventService.cs:3377`）：全量读本店 `DishTypes` 建 `typeByCode`（L3407–3428）；循环里 `TypeCode` 未命中 → 新建 `DishType{ TypeName = itemName }`（L3484–3505，`itemName` = 该 TypeCode 第一项的 `ItemName` 原文）；**已存在的 `dishType` 只被读 `Uid`（L3504），`TypeName` 从不更新**。 |
| 3 | 名字一路透传到管理端 | `SnapshotLoader.LoadAsync` 读 `DishTypes`（L52–56）→ `dishTypeNames[uid] = ResolveName(TypeName, store.MainLang)`（L114–118）→ `AdminQueryService.GetDishes`（L86–110）填 `AdminDishDto.DishTypeName`（`AdminContracts.cs:66–77`）→ `admin.html` `admMapDishes`（L4987–4994）`tname = d.DishTypeName \|\| '品类N'`。**种子 5 个品类带名字才显示「汤品/小食/…」；7 个新建品类名 = 首条菜名（「兵团42度」「橙汁」…）。** |
| 4 | 名字权威在 POS，KDS 改不了 | PRD 08:776：「品项 / 品类：只读 + 启停 + 作业配置写入 —— **不改编码、名称**、价格、售卖模式（POS 权威）」。→ 错名只能靠下一次 `Menu.Sync` 覆盖，不能靠管理端编辑或手工改库。 |
| 5 | 「阶段未下发」与 `Menu.Sync` 无关 | `admin.html` `admMapDishes`（L4991–4994）把**每个品项**的 `stages` 写死成 `[]`、品类 `stages` 也写死 `[]`（注释原文「工序路径 / 类别超时接口未下发」）——因为 `AdminDishDto`（`AdminContracts.cs:66–77`）**根本没有 StagePath 字段**。→ 即使种子 `HT`（`DefaultStagePath="Prep,Cook,Expo"`）的品项也显示「阶段未下发」。 |
| 6 | 路由不依赖 `DefaultStagePath` 非空 | `RouteResolver.FallbackStagePath = "Prep,Cook,Expo"`（`src/Kds.Core/Routing/RouteResolver.cs:30`）；`StagePath(item) = StagePathParser.Normalize(item?.StagePath ?? FallbackStagePath)`（L103–104，§3.6 C3 只读 `DishType.DefaultStagePath`）。`Menu.Sync` 新建 `DishType` 时 `DefaultStagePath` 留 NULL（L3488–3500 未赋值）→ **路由照常走默认三步**。 |
| 7 | 194 品项无档口是另一条链，且已有出口 | 新品类 `Uid` 不在任何 `Station.IncludeTypeIds` → `StationMatcher` 不命中；`RoutingSelfCheckService`（L177–178）的 `STAGE_NO_STATION` 文案就是「有 1 个品项没有匹配任何档口…请检查档口可接的菜品类型或指定品项」；`RoutingQueryService` 异常码 `NO_STATION`（L110 / L716）同源。降级口径见 `docs/Design/stage-no-station-degradation.md`（t_e315ca67）。 |

---

## 3. 关键决策

### D1（问题 1）字段形态：**选 A（`Payload.Types[]`）**，否决 B、否决 A+B

| 维度 | A：`Payload.Types: [{TypeCode, TypeName}]` | B：`Items[].TypeName` |
|---|---|---|
| 一份品类名出现几次 | **1 次** | N 次（今天 12 个品类 / 209 品项 → 最多 194 份副本） |
| 改名语义 | 改一行，整类生效 | **同一 TypeCode 的 194 行可以带不同名字** → 谁为准？只能规定「第一条非空」，于是**改名后旧品项仍带旧名 → 永远改不干净**（Incremental 只推变更项时必现）★ |
| 顺序依赖 | 无（按 TypeCode 对齐） | 有（"第一条"取决于 POS 数组顺序；两次 Full 快照顺序不同 → 名字抖动） |
| 空品类（0 品项）/ 改名时无品项 | 能表达 | 表达不了 |
| 报文体积 | +12 行 × ~60B ≈ 1 KB | 194 行 × 多语言，最大 ~200 KB |
| 本地化 | 一处 LocalizedText，键集完整 | 每行各带一份，键集可能不齐 → 同一品类在不同品项上解析出不同语言 |
| 与既有契约同构 | 与 `DiningTable.Sync.Tables[]` / `Station.Sync.Stations[]` 同形（「一类一表」） | 把类型表塞进品项行，形状新造 |
| POS 侧改动量 | 加一个字段（数组），`BaseDishType` 本来就有 TypeCode + 名称 | 每行加一个字段（同样一处改动，但语义更脏） |

**为什么不选 B**：改名语义是决定性的——B 无法在「Incremental 只推变更行 / 两次快照顺序不同」下得到确定、干净的名字。
**为什么不 A+B 都收**：双源必须再定义优先级，等于为兼容一个还没写出来的 POS 版本，给 194 行每行永久增加一个可冲突字段。KDS 定标准（D12）——**只认 A**；B 形态（`Items[].TypeName`）**不进 schema → 发了就是 400 `VALIDATION_FAILED`**（`additionalProperties:false` 现状即如此，不是新增限制）。

### D2 `TypeName` 是 **LocalizedText 对象**（同 `ItemName`），**整对象替换**

- schema：`"$ref": "common.schema.json#/$defs/LocalizedText"`（对象、键只允许 `zh-CN` / `en-US` / `zh-TW`、`minProperties:1`、值 string ≤500）。
- 最小可用形态：`{"zh-CN":"汤品"}`；完整：`{"zh-CN":"汤品","en-US":"Soups"}`。
- 落库：`LocalizedTextRaw(...)`（`PosEventService.cs:6161`）→ 紧凑 JSON、不转义中文、**保留入报文的键序**，与 `ItemName` / `DishType.TypeName` 存储格式完全同口径（PRD 07 §9.16）。
- 展示：`ResolveName(TypeName, MainLang)`（`RoutingSnapshotBuilder.cs:252–266` / `SnapshotLoader.cs:114–118`）：主语言有值取主语言 → 否则取对象里第一个非空值 → 否则回落原串。→ **LocalizedText 多语言、缺语言回退是现成的，本卡不需要新解析逻辑**。
- **整对象替换，不按键合并**：POS 是品类名权威（快照语义）。若新报文只带 `{"zh-CN":"汤类"}`，旧 `en-US` 译名随之丢弃——否则删掉的译名永远留在库里。要双语必须每次带全（与 `ItemName` 现值同口径）。

### D3 upsert 键 = `(StoreId, TypeCode)`；**`Uid` 永不变**

- 与今天一致：`typeByCode` 是 `DishType` 的 `(StoreId, TypeCode)` 查询结果（L3407–3428；表上有唯一索引 `UX_DishType_Code (StoreId, TypeCode)`）。
- 改名只改 `TypeName`（+`UpdatedAt/UpdatedBy`），**不换 `Uid`** → `Station.IncludeTypeIds` / `ExcludeItemIds` / `IncludeItemIds`、`TerminalConfig` 等所有引用 `DishType.Uid` 的配置**全部不失效**（这是问题 2 的答案：**改名不影响档口绑定**）。
- 不裁剪 `TypeCode`、不忽略大小写（`StringComparer.Ordinal`，与 `Items[].TypeCode` 现值同口径）→ `"03"` 与 `" 03"`、`"HT"` 与 `"ht"` 是不同品类（见 B15）。

### D4 `Types` 只作用于「已存在的品类」或「本次 `Items[]` 引用到的品类」；**不新建孤儿品类**

- `Types[]` 里出现、但本店既没有该 `DishType`、本次 `Items[]` 也没有任何项引用该 `TypeCode` → **忽略**（不建行、不报错、不告警）。
- 为什么：① 品类的生命周期今天完全跟着 `Items` 走（只在该分支建行，L3484–3505）；单独靠 `Types` 建行会凭空多出无品项品类（`DishType` 没有品类软删，行会永久残留）；② 管理端品类导航由品项派生（`admMapDishes` 按 `DishTypeId` 分组）→ 空品类本来就不可见，建了也看不到；③ 存量行一旦存在就永不消失（本卡不加品类软删），所以「空一次再回填」不会丢名字。
- 注意：**已存在**的品类即使本次 `Items[]` 没有引用它，`Types[]` 里的名字**照样生效**（改名不必等有一条品项命中）——这与上一条不矛盾：只更新，不新建。

### D5 名字的「有效 / 未提供」判据 + 重复项规则

- **有效** ⟺ `TypeName` 里**至少一个语言值 `Trim()` 非空**。全空白（`{"zh-CN":"  "}` / `{"zh-CN":""}`）→ 视为「未提供」。
- `Types[]` 内**同 `TypeCode` 重复**：按数组顺序应用，**后一条有效名覆盖前一条**；后一条为空/空白**不覆盖**（保留前一条已解析到的名字）。→ 结果 = 数组里**最后一个有效名**。
- 已存在品类收到「未提供」→ **保留原名**（不写库、不碰 `UpdatedAt`、**不得**顺手用 `itemName` 去改它——`itemName` 回落只对**新建**生效）★。
- 新建品类：`Types` 有有效名 → 用它；否则 `itemName`（该 `TypeCode` 在本次 `Items[]` 里第一项的 `ItemName` 原文，= 现状）。

### D6 改名的写库细节（幂等）

- 比较用 `StringComparison.Ordinal` 比**落库 raw 串**：相等 → **不写库、不动 `UpdatedAt/UpdatedBy`**（sync 重放/重复推送零写，避免 `UpdatedAt` 抖动）。
- 不等 → `TypeName = raw`、`UpdatedAt = writtenAt`、`UpdatedBy = "PosEvent:Menu.Sync"`；`CreatedAt/CreatedBy` 不动。
- 已知无害副作用：POS 若只换了 JSON **键序**（内容等价）→ raw 不等 → 会多写一次库（结果语义等价）。
- 不触碰 `DishType` 的 `IsDeleted` / `SortOrder` / `ParentTypeId` / `DefaultStagePath` / `Default*` 列（本卡范围只到 `TypeName`）。
- 不写额外 `OperationLog`、不加告警；可选一行 `LogInformation`（有改名时打条数），非必须。

### D7（问题 3）`DefaultStagePath`：**不写默认值**；「阶段未下发」是管理端 DTO 缺口，另案

- **不写**：`Menu.Sync` 新建 `DishType` 时 `DefaultStagePath` 保持 `NULL`。
  - 路由不需要它非空：`RouteResolver.StagePath` 已经 `?? FallbackStagePath`（L30 / L103–104），`RoutingSnapshotBuilder` / `RoutingQueryService` 的 `StagePath` 追溯同源。
  - 写库默认值 = **伪造配置**：NULL 表示「未下发/未配置」，写死 `"Prep,Cook,Expo"` 之后就再也分不清「POS 配的」还是「系统兜的」，管理端工序 chip 会把 7 个品类都显示成「继承类别 Prep>Cook>Expo」（假绿），将来「POS 下发覆盖 KDS 配置」也失去判据。
  - 若未来要默认值，正确位置是**读端兜底**（已有）+ 管理端显示「未配置（默认三步）」的来源标记，而不是往主数据里写常量。
- **「阶段未下发」不是本卡造成的**：`admMapDishes`（`admin.html:4991–4994`）对**每个**品项 `stages:[]` 写死，`AdminDishDto` 也没有 `StagePath` → 种子品类同样显示「阶段未下发」（§2 跳 5）。→ **另开卡**（建议字段：`AdminDishDto.StagePath`（工序列表或 `"Prep,Cook,Expo"`）+ `StagePathSource ∈ {Item, Type, Default}`；见 §9 Q3）。
- **不把 `StagePath` 塞进 `Types[]`**：PRD 08:776 明确「工序路径与超时阈值是 **KDS 侧作业口径**，`Menu.Sync` 只提供初始值」——`Items[].StagePath` 已存在（写 `Workflow(Scope=Item)`，L3543–3571），品类级由管理端 `PUT /api/Admin/DishTypes/{typeUid}/StagePath` 写 `Workflow(Scope=Type)`；品类默认 `DefaultStagePath` 维持「POS 不下发」现状，本卡不新增 `Types[].DefaultStagePath`（§9 Q4）。

### D8 新品类未绑档口（194 品项无档口）：本卡不自动绑，另案

- `Menu.Sync` **不自动**把新品类加进任何档口的 `IncludeTypeIds`：那等于替门店配生产规则（D1 反选是门店口径），且 KDS 不知道新品类该去哪个档口。
- 本卡不改：`STAGE_NO_STATION` 已经在路由自检里（`RoutingSelfCheckService:177`）并会随 `docs/Design/stage-no-station-degradation.md` 自动跑；`RoutingQueryService` 的 `AbnormalNoStation`（L110 / L716）也可查。
- 待 PM 拍板是否另开「新品类自动并入某默认档口 / 管理端『品类未挂档口』提示」卡（§9 Q2）。

---

## 4. 接口契约（可直接贴进实现卡）

### 4.1 `inbound.schema.json` → `$defs/MenuSync.properties.Payload.properties` 新增（放在 `SyncMode` 之后、`Items` 之前；只增不改）

```json
"Types": {
  "type": "array",
  "description": "品类（品项类型）名称表【可选，只增字段】。按 TypeCode 对齐 Items[].TypeCode；KDS 以本表覆盖 DishType.TypeName（按 (StoreId,TypeCode) upsert，Uid 不变）。缺省 / 空数组 = 未下发品类名 → KDS 回落现状：新建品类取该 TypeCode 第一条品项名，已存在品类保留原名。数组内同 TypeCode 重复按顺序后者有效名覆盖前者（空/全空白不覆盖）。未命中本店已有品类且未被 Items 引用的 TypeCode 忽略（不建品类）",
  "items": {
    "type": "object",
    "required": ["TypeCode", "TypeName"],
    "additionalProperties": false,
    "properties": {
      "TypeCode": {
        "type": "string",
        "minLength": 1,
        "maxLength": 64,
        "description": "品项类型编码，与 Items[].TypeCode 同取值域（POS BaseDishType.TypeCode）；逐字符匹配（Ordinal，不裁剪空白、不忽略大小写）"
      },
      "TypeName": {
        "$ref": "common.schema.json#/$defs/LocalizedText"
      }
    }
  }
}
```

> 说明：**不加 `minItems`**（`Types: []` 合法 = 未提供）；**不加 `maxItems`**（与 `Items` 一致）；`LocalizedText` 自带 `minProperties:1` / 键集 enum / 值 ≤500，**无需改 `common.schema.json`**；`Payload.required` 仍是 `["Items"]`（`Types` 不强制）。
> `Types[]` 不要加 `IsDeleted` / `ParentTypeCode` / `SortOrder` / `DefaultStagePath`（本卡不加，见 §9 Q4）。
> 校验器确认：`JsonSchemaValidator` 支持 `minLength`（L246）/ `pattern`（L258）/ `minProperties`（L328）/ `minItems`（L391），`$ref` 解析后继续校验同级关键字（L149–155）→ 上述片段现存引擎即可校验，**无需改校验器**。`npx ajv-cli compile -s schema/inbound.schema.json -r schema/common.schema.json` 门禁照跑（`Kds.Api.csproj:33` 直接链接 `docs/Prd/schema/inbound.schema.json`，改 schema 即生效）。

> **已实测（临时移植到工作树，验完已还原，不进交付物）**：按 §4.1 片段临时加进 `inbound.schema.json` → 临时探针 5/5 通过：`Types:[{TypeCode:"03",TypeName:{"zh-CN":"招牌热菜"}}]` → `200 OK`（且**未改**的 `ProcessMenuSyncAsync` 仍把 03 命名「兵团42度」= 回落 `itemName`，证明「schema 接受 + 现状行为不变」）；`Types: []` → `200`；`Items[].TypeName` → `400 VALIDATION_FAILED`；`Types[].TypeName:{"ja-JP":…}` → `400`；`Types[].SortOrder` → `400`。既有 `tests/Kds.Api.Tests/PosMasterDataSyncTests` **13/13 绿**（`dotnet test tests/Kds.Api.Tests -c Release`，含 `Menu_sync_*` 全部）。
   探针名 `ZzTempMenuSyncTypesSchemaProbe`（已删）；`git checkout -- docs/Prd/schema/inbound.schema.json` 已还原。
### 4.2 完整报文示例（POS → KDS）

```json
{
  "EventId": "9c1d2e3f-4a5b-4c6d-8e7f-0a1b2c3d4e5f",
  "EventType": "Menu.Sync",
  "PosSource": "SelfPos01",
  "StoreId": "123",
  "Timestamp": "2026-12-31T16:40:00+08:00",
  "ProtocolVersion": "1.0",
  "Payload": {
    "SyncMode": "Full",
    "Types": [
      { "TypeCode": "HT", "TypeName": { "zh-CN": "热菜", "en-US": "Hot dishes" } },
      { "TypeCode": "03", "TypeName": { "zh-CN": "招牌热菜" } },
      { "TypeCode": "TP", "TypeName": { "zh-CN": "汤品", "en-US": "Soups" } }
    ],
    "Items": [
      { "ItemCode": "d_kungpao", "ItemName": { "zh-CN": "宫保鸡丁", "en-US": "Kung Pao Chicken" }, "TypeCode": "HT" },
      { "ItemCode": "p_03_001", "ItemName": { "zh-CN": "兵团42度" }, "TypeCode": "03" }
    ]
  }
}
```

### 4.3 `docs/POS-对接契约.md` §3.4 文案

表格改两列（`Menu.Sync` 行补可选字段，其余三行不动）：

```markdown
| 事件 | 说明 | Payload 必填字段 | 可选字段 |
|---|---|---|---|
| `Menu.Sync` | 品项/类别同步 | `Items` | `SyncMode`、**`Types`** |
```

表格下方（紧接 `SyncMode` 口径段之后）追加：

```markdown
**`Menu.Sync.Payload.Types`（品类名称表，只增字段）**：`Types: [{ "TypeCode": "...", "TypeName": { "zh-CN": "汤品", "en-US": "Soups" } }]`
- `TypeCode` 与 `Items[].TypeCode` 同一取值域（POS `BaseDishType.TypeCode`），**逐字符一致**（不裁剪空白、不忽略大小写）；`TypeName` 为 LocalizedText 对象（键只能 `zh-CN` / `en-US` / `zh-TW`，至少一个键，值 ≤500 字符）。
- KDS 以本表覆盖 `DishType.TypeName`（按 `(StoreId, TypeCode)` upsert，**`DishType.Uid` 不变** → 档口 `IncludeTypeIds` 等引用不失效）；`TypeName` 整对象替换（不做按键合并）。
- 数组内同 `TypeCode` 重复：**后者有效名覆盖前者**；`TypeName` 全空白视为未提供（不覆盖）。
- **可选 / 向后兼容**：缺省、`Types: []`、或某 `TypeCode` 不在表里 → 该品类视为未下发名称：**新建品类回落该 TypeCode 第一条品项名**（现有行为），**已存在品类保留原名**（不报错、不新增错误码）。
- `Types[]` 里本店不存在且本次 `Items[]` 未引用的 `TypeCode` 被忽略（不新建品类）；已存在品类即使本次 `Items[]` 未引用也照样改名。
- **不在 `Items[]` 里加 `TypeName`**：入站 schema 严格（`additionalProperties:false`），多发的字段整条 400 `VALIDATION_FAILED`。
```

### 4.4 PRD 08 三处（PM 同步）

1. §10.3 入站事件表 `Menu.Sync` 行（L59）说明列补：`（含 Items[] 的 StagePath/StageStandardSeconds；Payload.Types[] 可选携带品类名称表，缺省回落该 TypeCode 首条品项名）`。
2. §10.8.5 的 `DishTypeName` 字段说明（v7.21 已加）后补一句：`DishTypeName 取 DishType.TypeName（LocalizedText 主语言解析）；POS Menu.Sync 的 Payload.Types[].TypeName 覆盖该值（按 TypeCode upsert，Uid 不变）`。
3. §10.6 错误码表**不新增行**；可在 `VALIDATION_FAILED` 说明补：「`Menu.Sync` 的 `Types[]` 含未定义字段 / 语言码非 `zh-CN` / `en-US` / `zh-TW` / 值超 500 字符 → `VALIDATION_FAILED`」。

### 4.5 PRD 07 §9.6（L856 `TypeName` 行说明列）补一句

`来源：POS Menu.Sync Payload.Types[].TypeName（按 (StoreId, TypeCode) upsert，改名不改 Uid）；POS 未下发时回落该 TypeCode 第一条品项名（仅新建时一次）；管理端不改名称（08 §10.5 只读口径）。`

### 4.6 给 V6 侧（PM_小九）：**「POS 侧要加什么字段」**（可直接转发）

**要加的只有 2 个字段：`Menu.Sync.Payload.Types[].TypeCode` + `Types[].TypeName`。**

```json
"Payload": {
  "SyncMode": "Full",
  "Types": [
    { "TypeCode": "03", "TypeName": { "zh-CN": "招牌热菜" } },
    { "TypeCode": "HT", "TypeName": { "zh-CN": "热菜", "en-US": "Hot dishes" } }
  ],
  "Items": [
    { "ItemCode": "p_03_001", "ItemName": { "zh-CN": "兵团42度" }, "TypeCode": "03" }
  ]
}
```

| 字段 | 类型 | 必填 | 约束 | 取值 |
|---|---|---|---|---|
| `Payload.Types` | array | 否（**强烈建议加**） | 可为空数组；无上限 | 一项 = 一个 POS `BaseDishType`；`Full` 与 `Incremental` 都可带，**建议每次都带全量品类表**（约 12 行 ~1 KB） |
| `Types[].TypeCode` | string | 是 | 1–64 字符 | **与 `Items[].TypeCode` 逐字相同**（直接取 `BaseDishType.TypeCode`，不要带空格，不要改大小写） |
| `Types[].TypeName` | object（LocalizedText） | 是 | 键**只能** `zh-CN` / `en-US` / `zh-TW`；至少 1 个键；每个值 string ≤500 字符；至少一个值非空白 | `BaseDishType` 的名称；最小 `{"zh-CN":"汤品"}`；要英文屏就带 `en-US`；**整对象替换**（只带 `zh-CN` 会把旧 `en-US` 冲掉，要双语每次带全） |

**POS 侧严禁**（会被 400 `VALIDATION_FAILED` 整条拒收，schema 严格 `additionalProperties:false`）：
- ❌ 往 `Items[]` 里加 `TypeName`（本契约不认；类别名只走 `Payload.Types[]`）；
- ❌ `Types[]` 里加 `SortOrder` / `ParentTypeCode` / `IsDeleted` / `DefaultStagePath` 等未定义字段；
- ❌ `Types[].TypeName` 用 `zh-CN` / `en-US` / `zh-TW` 以外的语言键（如 `ja-JP`），或直接发纯字符串（必须对象）；
- ❌ 指望靠 `Types[]` 建「本店没有品项引用」的品类（KDS 会忽略，不建行）。

**POS 侧可以放心**：不加 `Types` 也不会报错（老行为不变：新品类名 = 该类型第一条菜名）；重复 `TypeCode` 后者有效名覆盖前者；改名只改显示名，`DishType.Uid` 不变，KDS 档口/屏端配置不受影响；下一条 `Menu.Sync` 即生效（KDS 同步后立即重载投影）。
**顺手提醒**：`ItemName` 与 `TypeName` 同为 LocalizedText，键集限制相同（现有 `ItemName` 已受此约束）。

---

## 5. `PosEventService.ProcessMenuSyncAsync` 改动点（不写代码）

### 5.1 改动清单（按执行顺序）

| # | 位置（`src/Kds.Api/Services/PosEventService.cs`） | 改动 | 说明 |
|:-:|---|---|---|
| 1 | L3397–3398 之后（`var items = payload.GetProperty("Items");` 之后、三张表全量读之前） | 新增 `var typeNames = ReadTypeNames(payload);` | 返回 `Dictionary<string,string>(StringComparer.Ordinal)`：`TypeCode → TypeName 落库 raw`。必须在 `Items` 循环之前（新建分支要用）。 |
| 2 | 新私有方法（放 `ProcessMenuSyncAsync` 附近，与 `OptionalString` / `LocalizedTextRaw` 同区） | 新增 `ReadTypeNames(JsonElement payload)` + `IsBlankLocalized(string raw)` | 见 §5.2 伪代码。`payload.TryGetProperty("Types", out var types) && types.ValueKind == JsonValueKind.Array` 才处理；否则空字典。 |
| 3 | L3484–3505 的 `if (!typeByCode.TryGetValue(typeCode, out var dishType))` 新建块内 L3493 | `TypeName = itemName` → `TypeName = typeNames.TryGetValue(typeCode, out var given) ? given : itemName` | 其余字段（`Uid=Guid.NewGuid()`、`TypeCode`、`SortOrder=0`、`DefaultStagePath` 不赋值、`CreatedAt/By`、`UpdatedAt/By`、`IsDeleted` 默认）**一个不动**。 |
| 4 | 紧接该 `if` 块之后（L3502 与 L3504 之间） | **新增 `else if`**：`else if (typeNames.TryGetValue(typeCode, out var renamed) && !string.Equals(dishType.TypeName, renamed, StringComparison.Ordinal)) { dishType.TypeName = renamed; dishType.UpdatedAt = writtenAt; dishType.UpdatedBy = updatedBy; }` | 改名分支；只在 **raw 不等**时写。**不碰** `Uid`（→ `dish.DishTypeId = dishType.Uid` L3504 不变）、不碰 `IsDeleted` / `SortOrder` / `ParentTypeId` / `DefaultStagePath`。 |
| 5 | L3375–3376 方法 XML 注释 | 补一句：`Payload.Types[]`（可选）按 `TypeCode` 覆盖 `DishType.TypeName`，缺省回落首条品项名（新建时）；改名不改 `Uid` | 文档与实现同源。 |
| 6 | （可选）L3624 日志 | 有改名时加一条 `LogInformation`（如 `Menu.Sync 品类名更新 {Count} 个`） | 非必须，便于联调排障；不加 `OperationLog`、不加告警。 |

**不改（防跑偏）**：`FinalizeSyncAsync`（已含 `SnapshotLoader.LoadAsync` + `snapshot.Load` → `DishTypeNames` 投影立刻刷新）；`Full` 模式软删（只软删 `DishItem`，**不软删 `DishType`**，`Types` 不参与软删、也不复活任何品类）；`typeByCode` 缓存写法；`Items` 循环任何其它分支；入站 schema 校验入口（`ValidateMenuSync` 读的就是 `docs/Prd/schema/inbound.schema.json`，`Kds.Api.csproj:33` 直接链接 → 改 schema 即生效，无需改校验器）。

### 5.2 伪代码骨架（给 coder，不是交付代码）

```csharp
// 改动点 1：循环前
var typeNames = ReadTypeNames(payload);   // TypeCode -> TypeName raw（仅「有效名」，后有效覆盖先有效）

// 改动点 2
private static Dictionary<string, string> ReadTypeNames(JsonElement payload)
{
    var map = new Dictionary<string, string>(StringComparer.Ordinal);
    if (!payload.TryGetProperty("Types", out var types) || types.ValueKind != JsonValueKind.Array)
        return map;                                  // 老 POS：无 Types → 空字典 → 全部走现状回落

    foreach (var type in types.EnumerateArray())
    {
        var code = OptionalString(type, "TypeCode");
        if (string.IsNullOrWhiteSpace(code)) continue;            // 防御；schema 已 minLength 1
        var raw = LocalizedTextRaw(type.GetProperty("TypeName"));
        if (IsBlankLocalized(raw)) continue;                      // 全空白 = 未提供，不覆盖前条
        map[code] = raw;                                          // 同 TypeCode 后有效覆盖前有效
    }
    return map;
}

private static bool IsBlankLocalized(string raw)
{
    var s = raw.Trim();
    if (s.Length == 0) return true;
    if (!s.StartsWith('{')) return false;                         // 非对象串（现状不出现）：非空白即有效
    using var doc = JsonDocument.Parse(s);
    foreach (var p in doc.RootElement.EnumerateObject())
        if (p.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.Value.GetString()))
            return false;
    return true;
}

// 改动点 3 + 4：item 循环内（原 L3484–3505）
if (OptionalString(item, "TypeCode") is { Length: > 0 } typeCode)
{
    if (!typeByCode.TryGetValue(typeCode, out var dishType))
    {
        var initialName = typeNames.TryGetValue(typeCode, out var given) ? given : itemName;   // 回落=现状
        dishType = new DishType { Uid = Guid.NewGuid(), StoreId = storeId, TypeCode = typeCode,
                                  TypeName = initialName, SortOrder = 0, /* DefaultStagePath 仍不赋值 */
                                  CreatedAt = writtenAt, CreatedBy = updatedBy, UpdatedAt = writtenAt, UpdatedBy = updatedBy };
        db.DishTypes.Add(dishType);
        typeByCode[typeCode] = dishType;
    }
    else if (typeNames.TryGetValue(typeCode, out var renamed)
             && !string.Equals(dishType.TypeName, renamed, StringComparison.Ordinal))
    {
        dishType.TypeName = renamed;                 // 仅改名字；Uid / IsDeleted / DefaultStagePath 不动
        dishType.UpdatedAt = writtenAt;
        dishType.UpdatedBy = updatedBy;
    }

    dish.DishTypeId = dishType.Uid;                  // 原 L3504，不变
}
```

> 顺序细节：`typeNames` 在循环前就解析完，所以「新建分支」与「else-if 分支」用的是同一份表；同一次 sync 里 `Types` 给了名而该 `TypeCode` 首次出现在第 7 个品项上 → 建时就用报文名，不会先建错名再改。
> 注意 `OptionalString`（L6155）对非 string 返回 null；`LocalizedTextRaw`（L6161）对 object 重新序列化（紧凑、不转义中文、保键序）→ 与 `ItemName` 落库完全同口径。

### 5.3 投影/展示路径（无需改动，确认即可）

`ProcessMenuSyncAsync` → `FinalizeSyncAsync`（L5250–5319）→ `SnapshotLoader.LoadAsync`（`!IsDeleted` 的 `DishTypes` L52–56、`DishTypeNames[uid]=ResolveName(TypeName, MainLang)` L114–118）→ `snapshot.Load` → `GET /api/Admin/dishes` 的 `DishTypeName`（`AdminQueryService.cs:86–110`）与路由追溯/自检里的品类名（`RoutingSnapshotBuilder.cs:82`）**立刻变为新名**。→ 联调验收：一次带 `Types` 的 sync 之后，管理端「菜品管理」左侧 7 个类别名立即从「兵团42度/橙汁/…」变成 POS 品类名，**无需重启**。

---

## 6. 向后兼容断言（可逐条写成测试）

| # | 断言 | 对谁承诺 |
|:-:|---|---|
| C1 | `Payload` **无 `Types`** → `200 OK`、`ErrorCode="OK"`；新建 `DishType.TypeName` 逐一等于「该 TypeCode 在该次 `Items[]` 里第一项的 `ItemName` raw」（与改造前**逐字节一致**） | 老 POS |
| C2 | 无 `Types` 时，**已存在** `DishType` 的 `TypeName` / `UpdatedAt` / `UpdatedBy` 一个都不变（种子 `HT` 仍为「热菜」；此前被错命名的 `03` 仍是「兵团42度」） | 老 POS |
| C3 | `Payload.Types: []` 与缺 `Types` **行为完全等价**（不报错、不写库） | 保守 POS |
| C4 | 合法 `Types` → `200 OK`，`PosEventResponse` 字段集/语义不变（本卡不改响应结构） | 所有 POS |
| C5 | `Items[]` 里带 `TypeName` → `400 VALIDATION_FAILED`（`Items.items.additionalProperties=false` 现状不变） | 防止 B 形态混入 |
| C6 | `Types[]` 项缺 `TypeCode` 或 `TypeName`、或带未定义字段、或 `TypeName` 不是对象 / 语言码不在三语键集 / 值 >500 字符 → `400 VALIDATION_FAILED`（**全部来自 schema，不新增错误码**） | 契约边界 |
| C7 | 同 `EventId` 重投 → 原样返回首次结果（`BeginEventAsync` 现状），不重复改名 | 幂等 |
| C8 | 既有 `tests/Kds.Api.Tests/PosMasterDataSyncTests` 不改断言即绿（`Menu_sync_upserts_items_creates_type_and_workflow_...` 的 `NEWTYPE` 名若补断言 = 「新品酸菜鱼」的 LocalizedText raw） | 回归 |

---

## 7. 边界用例表（★ = 最容易实现跑偏）

| # | 输入（`Payload.Types` / 现场） | 期望 | 备注 |
|:-:|---|---|---|
| B1 | 老 POS：无 `Types`，`Items` 含新 `TypeCode` 第一项 `ItemName={"zh-CN":"兵团42度"}` | 新建 `DishType.TypeName = {"zh-CN":"兵团42度"}`（= 现状）；`200 OK` | 现状回归 |
| B2 | 老 POS：无 `Types`，`HT` 已存在（「热菜」） | `HT.TypeName` 仍「热菜」，`UpdatedAt` 不动 | ★ 不得用 `itemName` 覆盖已有品类 |
| B3 | `Types:[{TypeCode:"03",TypeName:{"zh-CN":"招牌热菜"}}]`，`Items` 有 `TypeCode:"03"`，本店无 03 | 新建 03，`TypeName={"zh-CN":"招牌热菜"}`，`CreatedBy/UpdatedBy="PosEvent:Menu.Sync"` | 主路径 |
| B4 | 03 已存在（名「兵团42度」，`Uid=X`，被档口 `IncludeTypeIds` 引用），`Types:[{03,"招牌热菜"}]` | `TypeName`→「招牌热菜」；**`Uid` 仍 = X**；`UpdatedAt=writtenAt`、`UpdatedBy="PosEvent:Menu.Sync"`；档口 `IncludeTypeIds` 照旧命中；`GET /api/Admin/dishes` 的 `DishTypeName` 立刻变 | ★ 改名不改 Uid（问题 2） |
| B5 | 已存在 03（「招牌热菜」），`Types` 里 03 的 `TypeName={"zh-CN":"招牌热菜","en-US":"Signature Hot"}`（**键集变了**） | raw 不等 → 写库一次并更新 `UpdatedAt`；语义为新增英文名 | ★ 比较按 raw（Ordinal）；仅键序变化也会多写一次（无害） |
| B6 | 已存在 03，`Types:[{03,"招牌热菜"}]` 与现值 raw 完全一致 | **不写库**、`UpdatedAt/UpdatedBy` 不变 | 幂等零写 |
| B7 | `Types:[{03,"A"},{03,"B"}]`（都有效） | 03 → `"B"`（后者有效覆盖） | ★ 重复 TypeCode |
| B8 | `Types:[{03,"A"},{03,{"zh-CN":"  "}}]`（后条全空白） | 03 → `"A"`（空白不覆盖） | ★ |
| B9 | `Types:[{03,{"zh-CN":""}}]`，本店无 03，`Items` 有 03 第一项「兵团42度」 | 新建 03 → 回落 `itemName`（「兵团42度」）；不报错 | ★ 空白 = 未提供 |
| B10 | 已存在 03（「招牌热菜」），`Types:[{03,{"zh-CN":"  "}}]` | **保留「招牌热菜」**，不写库；**不得**改成 `itemName` | ★ 最易写成「空白→回落 itemName」 |
| B11 | `Types:[{TypeCode:"TP",TypeName:{"zh-CN":"汤品","en-US":"Soups"}}]`（全新） | `TypeName` 原样落库双语、不转义中文；zh-TW 屏按回退链显示「汤品」；en-US 屏显示「Soups」 | 多语言 |
| B12 | 已存在 03 曾是 `{"zh-CN":"汤类","en-US":"Soups"}`；新 `Types` 只给 `{"zh-CN":"汤类"}` | `TypeName` 整体替换为 `{"zh-CN":"汤类"}`（**`en-US` 被丢弃，不合并**） | ★ 决定 D2 |
| B13 | `Types` 含 `TypeCode:"04"`，但本店无 04 且本次 `Items` 无 04 | 不建 04 行、不报错；`DishTypes` 行数不变 | ★ 决定 D4 |
| B14 | `Types` 含 `TypeCode:"HT"`（已存在，为种子「热菜」），本次 `Items` 都是别的 TypeCode | `HT.TypeName` 仍按 `Types` 更新（改名不必等品项命中） | 与 B13 成对：只更新不新建 |
| B15 | `Types` 里 `TypeCode:"HT"`，`Items` 里写 `"ht"`（或 `" HT"`） | 二者**不匹配**（Ordinal）：`"ht"` 走新建（名字 = 该项 `ItemName`）、`HT` 按自己的类型名更新/不变 | ★ 不归一大小写/空白 |
| B16 | 跨分店：库里另有 `DishType{StoreId:"OTHER", TypeCode:"03", TypeName:"别家"}`；本次 sync `StoreId="123"` + `Types:[{03,"招牌热菜"}]` | 只改 `StoreId="123"` 的那行；`OTHER` 行一字不动；本店无 03 时**不为 OTHER 建/改** | ★ `typeByCode` 已按 `storeId` 过滤（L3407–3410）；`UX_DishType_Code(StoreId,TypeCode)` 允许跨店同码 |
| B17 | 跨店报文（信封 `StoreId` ≠ `StoreConfig.StoreId`） | `400 VALIDATION_FAILED`（`StoreIdMismatch`，L228–243 现状）——跨店 sync 根本进不来 | 现状 |
| B18 | `SyncMode:"Incremental"`，`Items` 只含 3 个变更品项，`Types` 含全部 12 个品类名 | 12 个已存在品类名全部按 `Types` 更新（`Types` **不受 `SyncMode` 影响**；不做「清单外品类清理」） | ★ Incremental 改名必现场景 |
| B19 | `SyncMode:"Full"`，`Items` 不含 TypeCode `07`，`Types` 也没有 `07` | 07 的 `DishType` **不软删**、名字保持最后值（本卡不加品类软删）；仅「清单外 `DishItem`」被软删 | ★ 不得顺手加品类软删 |
| B20 | 改名后（B4）再来一次老 POS 无 `Types` 的 sync | 名字**不回滚**成「兵团42度」（无 `Types` 就不写 `TypeName`） | ★ |
| B21 | `Types:[{TypeCode:"03"}]`（缺 `TypeName`）；`Types:[{TypeCode:"03",TypeName:"汤品"}]`（纯字符串）；`Types:[{TypeCode:"03",TypeName:{"ja-JP":"汁"}}]`；`TypeName` 值 >500 字符；`Types[].SortOrder:1` | 全部 `400 VALIDATION_FAILED`（schema），`EventLog` 记拒绝 | ★ 与 §4.6「严禁项」对齐 |
| B22 | `Items[]` 某项 `TypeCode` 缺省 / 空串 | 该品项不挂品类（现状），不参与品类名逻辑 | 现状 |
| B23 | 同一 `TypeCode` 的品类名，`Types` 给名，但该 `TypeCode` 只出现在 `Items[]` 第 N 项 | 第 N 项建品类时即用报文名（不先建菜名再改） | 循环前解析的直接结果 |
| B24 | `TypeName` 带首尾空白（`{"zh-CN":" 汤品 "}`） | 落库原样（不 trim）；「有效性」只看 Trim 后是否非空 | 不为它做归一 |
| B25 | 两个不同 `EventId` 的 `Menu.Sync` 并发，同 `TypeCode` 不同名 | 各自 upsert，结果 last-commit-wins；唯一索引冲突行为与今天一致（本卡不改锁/事务） | 现状 |
| B26 | 同一个 `EventId` 重放（B7 之后） | 返回首次响应；`DishType` 不再变化 | 幂等 |

---

## 8. 受影响 PRD / 文档章节（PM 同步清单）

| # | 文件 | 位置 | 改什么 |
|:-:|---|---|---|
| 1 | `docs/Prd/schema/inbound.schema.json` | `$defs/MenuSync.Payload.properties`（L528 附近） | 按 §4.1 新增 `Types`（只增）；跑 `npx ajv-cli compile` 两道门禁 |
| 2 | `docs/POS-对接契约.md` | §3.4（L94–108） | 按 §4.3 改表 + 追加 `Types` 说明段 |
| 3 | `docs/Prd/KDS-08-接口契约.md` | §10.3 `Menu.Sync` 行（L59） | 说明列补 `Payload.Types[]`（§4.4-1） |
| 4 | 同上 | §10.6 错误码表（L623+） | 不新增行；`VALIDATION_FAILED` 说明补 `Types[]` 违规（§4.4-3） |
| 5 | 同上 | §10.8.5 `DishTypeName` 说明（v7.21 已加） | 补一句来源（§4.4-2） |
| 6 | `docs/Prd/KDS-07-数据库与数据字典.md` | §9.6 `TypeName` 行（L856） | 补来源/回落一句（§4.5） |
| 7 | `docs/Prd/KDS-00-版本记录.md` | 版本行 | 追加一行（版本号由 PM 定） |
| 8 | `docs/POS-KDS对接沟通确认清单.md` | 回复区 / 新条目 | 把 §4.6 转给 V6 侧（PM_小九）；**硬约束：`Types[].TypeName` 语言键只允许 `zh-CN` / `en-US` / `zh-TW`、`Items[]` 不得带 `TypeName`** |

> 不需要改：`common.schema.json`（`LocalizedText` 复用）；DDL / 迁移（`DishType.TypeName` 已是 `nvarchar(MAX)` 非空）；`src/` 除 `PosEventService.cs` 外；`docs/ProtoType/admin.html`。

---

## 9. 未决问题（需 PM / 用户拍板）

| # | 问题 | 我的建议 |
|:-:|---|---|
| Q1 | 存量 7 个错名品类（「兵团42度」等）的修复：等 POS 加 `Types` 后自动覆盖，还是 PM 先出一次性修名脚本 / 手工 SQL？ | **不动库**：等 POS 带 `Types` 的 sync 自动修（本设计保证 Uid 不变、一次生效，无需清库/重建品类）；手工改库会让 `UpdatedBy` 失真，也会被下一次 sync 覆盖 |
| Q2 | 新品类未绑档口（194 品项无档口 → 划单直接 Done）：要不要另开卡做「新品类自动并入默认档口 / 管理端『品类未挂档口』提示」？ | 另开卡；本卡不替门店配生产规则。路由自检 `STAGE_NO_STATION` 已能看见（配合 `stage-no-station-degradation.md` 的自动跑卡 B t_2a438485） |
| Q3 | 管理端「阶段未下发」显示：另开卡给 `AdminDishDto` 加 `StagePath`（有效路径）+ `StagePathSource`（Item/Type/Default）并在 `admMapDishes` 用真实值？ | 建议另开卡；本卡已证明它**不是** Menu.Sync 契约缺口（种子品类同样显示） |
| Q4 | `Types[]` 要不要允许 `DefaultStagePath`（POS 下发品类默认工序）？ | V1 不要（PRD 08:776 工序属 KDS 口径）；`Items[].StagePath` 已存在可覆盖单品，品类级管理端有端点 |
| Q5 | 是否把「改名统计」放进 `PosEventResponse`（便于 POS 对账）？ | 不要（`PosEventResponse` 是共用结构，改动面大）；可选只打 `LogInformation` |
| Q6 | 是否要接受 `Items[].TypeName` 做兜底兼容（A+B 都收）？ | 不要（双源歧义，见 D1） |
| Q7 | V6 侧菜单类型名有哪些语言？若超出 `zh-CN` / `en-US` / `zh-TW`：要么 POS 只发这三语，要么另开卡放宽 `LocalizedText`（影响所有事件） | 需 PM_小九 确认；V1 按现有键集，POS 侧只发三语或只发 `zh-CN` |
| Q8 | 观察到但不属本卡的不一致：① PRD 08 §10.3 `Order.Create` 示例里 `Items[]` 带 `TypeName`（L94），但 schema 的 `OrderCreate` Items 不收该字段；② PRD 08 §10.5 列了 `GET /api/Admin/DishTypes`（L783）但 `AdminQueryService` 没有实现 | 各另开卡 / PM 定，本卡不动 |
| Q9 | 观察到：`SnapshotLoader` 读 `DishItems` / `DishTypes` 不带 `StoreId` 过滤（单店实例假设，L48–56）——真多店库会混投影 | 与本卡无关，记一笔；如要支持多店另案 |

---

## 10. 验收清单（给 tester 的最小证据集）

新增测试（建议新文件 `tests/Kds.Api.Tests/MenuSyncTypeNameTests.cs`，沿用 `PosMasterDataSyncTests` 的 `KdsApiTestHost` + `BuildEnvelope` 套路）：

1. **T1 老 POS 回归**：无 `Types` → 新建 `NEWTYPE` 的 `TypeName == {"zh-CN":"新品酸菜鱼"}`；种子 `HT` 的 `TypeName` / `UpdatedAt` 不变。（C1/C2）
2. **T2 带 `Types` 新建**：`Types:[{TypeCode:"03",TypeName:{"zh-CN":"招牌热菜"}}]` + 该项 → `DishTypes` 仅 1 行 03、`TypeName` 为报文名、`CreatedBy="PosEvent:Menu.Sync"`。（B3）
3. **T3 改名 + Uid 稳定 + 投影刷新**：先造 03 被错命名为「兵团42度」且被某档口 `IncludeTypeIds` 引用 → sync 带 `Types` → `Uid` 不变、`TypeName` 变、档口 `IncludeTypeIds` 仍含该 `Uid` → `GET /api/Admin/dishes` 的 `DishTypeName` 为「招牌热菜」。（B4，问题 2 的直接证据）
4. **T4 重复 / 空白**：B7 / B8 / B9 / B10 四条。
5. **T5 未引用 TypeCode**：B13（不建行）+ B14（已有品类仍改）。
6. **T6 `Types: []`** 等同未提供、不写库。（C3）
7. **T7 严格 schema（400 矩阵）**：`Items[].TypeName`、`Types[].SortOrder`、`Types[]` 缺 `TypeName`、`TypeName` 纯字符串、语言码 `ja-JP`、值 >500 → 全部 `400 VALIDATION_FAILED`。（B21）
8. **T8 Incremental 改名**：`SyncMode:"Incremental"` + 全量 `Types` → 既有品类改名生效。（B18）
9. **T9 Full 不删品类**：`Full` 清单外 TypeCode 的 `DishType` 行仍在、名字不变。（B19）
10. **T10 跨分店**：库里另种 `OTHER` 店的 `03`，sync 后 `OTHER` 行不变。（B16）
11. **T11 幂等**：同名再来一次 → `UpdatedAt` 不变（零写）；`EventId` 重放 → 响应逐字节一致。（B6 / B26 / C7）
12. **T12 多语言落库**：`{"zh-CN":"汤品","en-US":"Soups"}` 落库原文（含中文不转义）、`AdminDishDto.DishTypeName` 按 `StoreConfig.MainLang` 解析。（B11）

门禁：`dotnet build Kds.sln -c Release`（0 警告 0 错误）→ `dotnet test Kds.sln -c Release`（全绿，基线 3777 通过 + 新增）→ `npx ajv-cli compile -s schema/inbound.schema.json -r schema/common.schema.json`。

**端到端人工复核（给 PM）**：用一份带 `Types` 的 `Menu.Sync`（`Full`，含 12 个品类，其中 `03→招牌热菜`）打到 :5000 → 管理端「菜品管理」左侧 7 个类别名从「兵团42度/橙汁/…」变为 POS 品类名；`GET /api/Admin/dishes` 每个品项的 `DishTypeName` 为新名；档口列表的 `IncludeTypeIds` 不变（若之前手工绑过 03 的 `Uid`）。
