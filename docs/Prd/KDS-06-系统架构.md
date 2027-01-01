# 第五部分：系统架构

## 5. 节点角色与部署形态

| 角色 | 做什么 |
|------|--------|
| **Master 服务** | **Windows 服务宿主**（v7.12）：持 SQLite/SQL Server + 业务逻辑 + Kestrel + MQTT + 内存投影；**无界面**，管理端 / 向导 / REST API 全由它提供 |
| **Worker（客户端）** | 只跑 UI，连 Master WebSocket；**不碰数据库** |
| **Browser** | Win7 / 安卓浏览器直接访问 Master（BS 终端） |

- 同一时间**只能有一个 Master**（高可用由备份与快速重装承担）；
- 所有状态变更由 Master 统一管理；终端仅做展示与提交操作，**不直接操作数据库**。
- **部署形态（v7.12 定稿）**：Master = **Windows 服务 + Kestrel 固定端口**（默认 `:5000`）；客户端 = **WPF 壳 + WebView2** 或系统浏览器，访问**同一服务、同一套 REST API**（无第二套接口）。原「桌面应用内嵌 Kestrel」形态已废止，详见 10 号文件 **§13.8.1**。

**终端形态：**

| 终端 | 技术 | 说明 |
|------|------|------|
| **Master 服务**（Windows 服务 `KdsMaster`） | 服务宿主 + Kestrel 固定端口 | SQLite/SQL Server + 业务逻辑 + 内存投影；无界面、登录前即可运行 |
| Win10 客户端（本机作业屏 / Worker） | WPF 壳 + WebView2 | 连 Master：Kestrel + SQLite 都在服务侧，壳只管界面 |
| Android / iOS | MAUI 或浏览器 BS | SignalR + 本地缓存（V1 以浏览器为主） |
| Win7 | Edge 109 浏览器 | kiosk 访问 Master |

**MAUI / 移动端性能要点**（若启用）：CollectionView 虚拟化、delta 推送局部更新、全局 DispatcherTimer、MessagePack、本地 SQLite 离线缓存、Android `KeepScreenOn`。

### 5.1 配置归属：**业务配置全部在 Master；显示偏好在终端本地**（v7.7）

> 一句话：**扮演角色的配置（角色 / 档口 / 可见工序 / 划单权限 / 合并规则）存在 Master 的 `TerminalConfig` 里，由管理端维护；"看得舒服"的 9 项显示偏好存在终端本地（`localStorage` / 本机文件）。** 终端只额外保存身份和一份只读缓存。
> 注意区分：**屏幕级**配置允许各屏不同（这是特性）；**门店级**规则（流转开关等）才要求全店一致。

**四类数据，四个落点（不要混）**

| 类别 | 例子 | 权威存放 | 终端是否可改 |
|------|------|----------|--------------|
| **① 屏幕配置（业务）** | 角色（`Role`）、绑定档口（`StationIds`）、**显示桌台范围（`TableIds`，v7.9）**、**可见工序（`VisibleStages`）**、`BaseGroupMode`、`DefaultView`、`EnableOperate`、`Merge_*` 合并条件、**每工序配菜开关（`Merge_Topping_Prep/Cook/Expo`）**、**每工序合菜覆盖（`MergeRuleByStageJson`）**、`CurrentLang`、`PageSize`、`EnableVoice`、`DeviceKey` | **Master `TerminalConfig`**（仅管理端维护） | ❌ 只读 |
| **② 显示偏好（v7.7）** | `DishColumns` / `DishRows` / `OrderColumns` / `OrderRows`（行列数）、`FontScale`（字号）、`Theme`（主题）、`DisplayStyle`、`TableCardDishNameLines`（桌台卡菜名行数）、`ShowGiftBadge`（赠菜徽标） | **终端本地**（浏览器 `localStorage` / Win 客户端本机文件），**不进 Master、不进 `ConfigVersion`** | ✅ 可改（本地即时生效） |
| **③ 运行时状态** | 当前模式（`ActiveView`）、展开/收起、滚动位置、卡内分页 | **终端本地**（持久化） | ✅ 可改 |
| **④ 身份凭据** | `TerminalId`、`DeviceKey` | Master 生成并签发；终端**本地保存副本**用于自动登录 | ❌ 不可改（只能重绑） |

**先分清三层语义（很多误解都出在这里）**

| 层 | 是什么 | 例子 | 谁的配置 |
|----|--------|------|----------|
| **门店级** | 全店统一的后厨业务规则 | `EnableWorkflowState`、`FlowMode`、**总超时阈值**（`DefaultTotalTimeoutSeconds` / `WarnRatio`）、营业日、默认语言 | `StoreConfig`（一个门店一份，**必须全店一致**） |
| **屏幕级** | 单块屏的取数与展示方式 | 角色 `Role`、绑定档口、`BaseGroupMode`、`DefaultView`、`EnableOperate`、7 项合并条件、`CurrentLang`、分页 | `TerminalConfig`（**一屏一份，允许各屏不同**） |
| **档口级** | 品项路由的业务分组（**只有"哪些品项"，没有角色**） | 反选三字段（`IncludeTypeIds` / `ExcludeItemIds` / `IncludeItemIds`） | `Station`（**逻辑路由单位，不是物理位置**） |
| **终端本地级**（v7.7） | 纯观感偏好，与出餐/账务/权限无关 | 行列数、字号、主题、显示样式、桌台卡菜名行数、赠菜徽标（9 项） | `localStorage` / 本机文件（**一机一份，换屏即丢**） |

> **超时阈值只有两级（门店默认 + 菜品特例）**，见 §4.4.2；**档口不参与超时判定**（`Station.StageTimeoutSeconds` 已于 v6.55 废弃）。

> **档口是路由单位，不是"房间"**：品项靠反选规则落到档口，**屏幕（带角色）绑定档口**，屏幕按自己的可见工序拉取品项（§2.1 / §2.2）。**档口没有角色**——所以同一个档口可以被切配屏、制作屏、传菜屏同时绑定，这正是"一档口跨多工序"的门店能跑起来的原因（v7.7）。
> 因此**同一档口挂两块屏，这两块屏的视图、合并条件、语言完全可以不同**——这是特性，不是不一致。例如：一块用桌台模式、一块用菜品模式（合并形态）；一块中文、一块英文。

**那为什么屏幕级配置还是要放在 Master？**

| 理由 | 说明 |
|------|------|
| **不随硬件走** | 硬件会坏、浏览器会清缓存。配置只存本机 → 换屏 / 重装后"不知道自己是谁、该收哪些菜"，后厨直接停摆 |
| **集中管理** | 20 块屏要配 20 次、改 20 次；存在 Master 才能在管理端一次改完并下发 |
| **远程排障** | 现场说"我这屏不对"，要能远程看到"这块屏的实际配置是什么"，而不是跑到后厨点屏幕 |
| **版本化下发** | 变更必须递增 `ConfigVersion` 并推 `ConfigChanged`，需要一个**唯一权威版本源**；多份本机配置无法协商"谁是最新" |
| **与既有架构一致** | §5 已定：终端不直接操作数据库，所有状态由 Master 统一管理 |

> ⚠️ **不要用"多屏一致"当理由**：屏幕级配置本来就允许各屏不同。真正要求一致的只有**门店级**规则（`StoreConfig`），那部分才是"全店一套"。

> **这五条只对「① 业务配置」成立（v7.7 边界）**：显示偏好 9 项**故意不满足**上面任何一条——它不决定"收哪些菜"（换屏重配最多是"字号又变回中档"），不需要集中管理（师傅自己调更快），排障价值低（看不看得到字号不影响出餐），也不必版本化（改了不影响数据）。**判断标准一句话**：*这项配置改错了会不会导致漏单 / 重复出品 / 越权划单？* 会 → Master；不会 → 可以放终端本地。

**禁止的做法（明确写死）**

- ❌ 把**业务配置**（角色 / 绑定档口 / `VisibleStages` / `EnableOperate` / 合并条件 / 语言）存进浏览器 `localStorage` 或本机配置文件——会退化成"每块屏一套私配置"，运维无法收敛；**✅ 唯一例外是 9 项显示偏好**（§5.1.1），除此之外 `localStorage` 只准存运行时状态与身份副本；
- ❌ 单机部署时"因为 Master 在这台机器上"就把配置写进本机文件——**即使 Master 与屏同机，业务配置仍走 `TerminalConfig` 表**，保持模型统一；
- ❌ 终端自行决定 Role 或档口（例如"我看到这个档口没屏，就当切配屏"）；
- ❌ 把门店级规则（流转开关 / 自动流转 / 营业日）下放到屏幕级——那会导致同一门店不同屏的工序口径不一致。

**配置校验（管理端保存时拦截）**

| 校验 | 规则 | 违反后果 |
|------|------|----------|
| 品项的每个工序都有屏承接 | 每个品项 StagePath 内的每个工序，至少存在一块启用屏「可见该工序（`Role`/`VisibleStages`）且绑定其命中档口」；见 §2.11.2 `ROLE_NO_SCREEN` | 该工序静默跳过 → 漏单 |
| ~~角色与档口匹配~~ | **v7.7 取消**：档口无 `Role`，不存在"屏角色必须与档口一致"这条约束——一块屏可以绑定任意档口，角色只决定它看哪个工序 | — |
| 档口至少绑一屏 | 每个启用的 `Station` 至少被一块启用的终端绑定 | 该档口品项**无人接单**（漏单） |
| 屏幕至少绑一档口 | 非综合屏必须绑定 ≥1 个档口 | 屏幕永远无数据 |
| 合并条件与模式 | `BaseGroupMode` / 合并条件在 `ActiveView` 下的组合必须合法（如 `SingleView_SortMode` 仅在菜品模式 · 拆成单份形态生效、`ItemView_SortMode` 仅在合并形态生效） | 配了不生效，现场以为坏了 |
| **路由完整** | 保存后自动跑 §2.11.2 自检；`STATION_NO_SCREEN` / `MULTI_STATION_SAME_STAGE` 为**致命**，必须阻断或有明确风险确认。**〔v7.23〕路由自检自动运行**：启动后一次（`Remark="startup"`）+ 配置投影 `ConfigRevision` 变化后去抖 1.5s 合并一次（`Remark="config"`），写 `OperationLog(Action="RoutingSelfCheck", OperatorName="System", Result∈{Success,Rejected}, AfterState="E:{e};W:{w};I:{i}")`（`(E,W,I)` 与上次相同不写新行；写库失败 / 启动期 DB 不可用只告警，**不阻塞启动、不影响配置保存响应**）；`GET /api/Admin/Overview` 的 `Alerts[]` 第 6 型 `RoutingSelfCheckErrors`（Count = 最近一次路由快照 `Level=Error` 条数，未建快照为 0，**不**在概览请求里触发重建）供管理端概览角标 | 静默漏单 / 重复出品 |
| **桌台范围覆盖（v7.9）** | 启用桌台必须至少被一块**启用屏**覆盖（该屏 `TableIds` 为空 = 覆盖全部）；违反见 §2.11.2 `TABLE_NO_SCREEN` | 该桌台订单在全店任何屏都不出现（**静默漏单**） |
| **桌台范围与联台组卡（v7.9）** | `Merge_LinkedTable = 1` 且 `TableIds` 非空 → **强提示 + 二次确认**（不阻断）：告知"联台订单只显示本屏范围内桌台的菜，卡上计数为本屏口径" | 师傅按卡上菜漏了另一桌（认知错误，非数据丢失） |
| **桌台范围与外卖（v7.9）** | `TableIds` 非空 → 提示"未挂桌台的订单（外卖 / 自提）将不在本屏显示" | 外卖单"莫名消失"，现场误判为系统故障 |
| **分屏完整性（V1.1）** | `PaneLayout != Single` 时：栏档口 ⊆ 终端档口、**栏间不重叠**、**并集覆盖全部终端档口**、栏数匹配 | 重复显示 / 静默漏档口 |

**首次接入与重装（终端如何拿到自己的配置）**

```
① 终端启动：读本地保存的 TerminalId + DeviceKey
   有 → 直连 /hub/KdsHub?terminalId=…&deviceKey=…，拉 Config
   无 → 进入【绑定模式】：输入 Master 地址 + 终端编码（TerminalCode）
        → POST /api/Terminal/Bind（校验 TerminalCode + 管理员口令）
        → Master 返回 TerminalId + DeviceKey → 终端本地保存 → 进入正常流程

② 换屏 / 清缓存后重新绑定：用同一个 TerminalCode 重绑，配置自动恢复
   （配置挂在 TerminalConfig 记录上，不随硬件走）
```

**加载、缓存与失效**

| 环节 | 规则 |
|------|------|
| 启动 | 先读本地缓存（**只读、仅用于首屏渲染**），同时拉最新 `Config`；版本不同则以服务端为准覆盖 |
| 断网 | 用缓存配置继续展示（**只读、禁提交**），符合 §13.2 |
| 配置变更 | 管理端保存 → `ConfigVersion + 1` → 推送 `ConfigChanged`（带新版本）→ 终端重载配置并按需全量刷新数据 |
| 版本对账 | 终端在心跳中上报 `AppliedConfigVersion`；落后则 Master 主动补推 `ConfigChanged` |
| 禁用屏 | `TerminalConfig.IsEnabled = 0` → 拒绝连接（`UNAUTHORIZED` / `TERMINAL_DISABLED`），屏幕上显示"本终端已被停用，请联系管理员" |

> **唯一允许放终端的"配置性"数据（v7.7 更新）**：① **9 项显示偏好**（§5.1.1）——只影响观感；② UI 语言包文本（纯静态资源，随程序发布）与缓存副本。**行为参数（角色、档口、可见工序、视图默认值、合并条件、超时阈值、语言）一律不在终端立法。**

#### 5.1.1 屏上配置分级与权限（v7.5 引入 → v7.7 改口径）

> **一句话**：**业务配置只在 Master 配，屏上只改"看得舒服"的东西，而且只在本地生效、不回写 Master。**

| 级别 | 内容 | 入口 | 存储 | 权限 |
|------|------|------|------|------|
| **业务配置**（屏上只读） | `Role`、`StationIds`、**`TableIds`（v7.9）**、`VisibleStages`、`EnableOperate`、`PageSize`、`Merge_*`、`Merge_Topping_*`、`MergeRuleByStageJson`、`CurrentLang` | **仅 Master 管理端** | `TerminalConfig` | 屏上**不提供修改入口**（不是置灰，是不渲染） |
| **显示偏好**（屏上可改，**v7.7 起本地**） | 行列数（`DishColumns` / `DishRows` / `OrderColumns` / `OrderRows`）、字号档（`FontScale`）、主题（`Theme`）、显示样式（`DisplayStyle`）、桌台卡菜名行数（`TableCardDishNameLines`）、赠菜徽标（`ShowGiftBadge`） | 屏上设置页 / **首页顶栏主题切换** | **终端本地（`localStorage` / 本机文件）** | 设置页**需管理员 PIN**；主题切换**常驻顶栏、无 PIN** |

- **存储路径唯一（v7.7）**：屏上改动 → **直接写本地**（`localStorage` / 本机文件）→ **即时生效**。**不调 Master、不写 `TerminalConfig`、不递增 `ConfigVersion`、不推 `ConfigChanged`**。
- **`PUT /api/Terminal/{terminalId}/Config` 已停用**：v7.5 的白名单写入路径**整体下线**（白名单清空），任何字段提交返回 `FORBIDDEN_FIELD`；端点号段保留，V2 若重新引入"屏上可写回字段"再启用（08 §10.5）。
- **`localStorage` 只准存 9 项显示偏好 + 运行时状态 + 身份副本**：`Role` / `StationIds` / **`TableIds`（v7.9）** / `VisibleStages` / `EnableOperate` / `Merge_*` / `CurrentLang` / `DeviceKey` **禁止**落本地（越界 = 实现缺陷，评审直接打回）。
- **白名单外的字段一律拒绝**（`FORBIDDEN_FIELD`）：若仍按旧逻辑向 Master 提交业务字段（`Role` / `StationIds` / `VisibleStages` / `EnableOperate`），**必须报错而不是静默忽略**——静默忽略会让现场以为"改了没保存"。
- **为什么主题不进设置页**：换主题是"看不动了就换一眼"，加一层 PIN 等于把人挡在门外；而主题不改变任何业务行为，无权限风险。主题切换**即时写本地**，客户端 300ms 防抖合并（避免连点刷存储）。
- **为什么显示偏好不再写回 Master（v7.7 推翻 v7.5）**：v7.5 的理由是"换屏/清缓存后偏好不丢 + 远程能看到屏长什么样"。实测代价大于收益：① 屏上改字号要绕一圈 Master 才生效，现场最容易投诉"改了没反应"；② 9 个字段在 `TerminalConfig` 里占列、参与配置快照与版本递增，为纯观感服务；③ 换屏后重调一次是可接受的人工成本。**取舍已记录在 07 附录 9A.5（含代价）**。
- **点卡行为固定、不设配置项**：点卡片/行 = **单击即划单**（04 §3.5.2），**不引入 `CardClickAction` 一类的"点击行为"配置**（决策 8）。理由：两种行为共存时，师傅永远不知道自己这一点会划菜还是弹窗，且弹明细已有【明细】按钮与卡内分页承担。原草案中该项**不落库、不进配置表**。

#### 5.1.2 终端注册、配置下发与换人（v7.5）

| 环节 | 规则 |
|------|------|
| **DeviceKey 归属** | 由 **Master 分配**（`POST /api/Auth/ScreenLogin` 成功后写入 `TerminalConfig.DeviceKey` 并返回），终端只持副本用于自动登录 |
| **配置认领** | 屏登录后凭 `DeviceKey` 拉自己的 `Config`；**角色 / 档口 / 可见工序 / 能否划单一律在 Master 侧按该终端记录配**，屏只认领 |
| **无自助注册** | ❌ 不做"屏自己注册并声明自己是切配屏"的入口——角色由 Master 指定，终端不得自封（见上文禁止做法） |
| **换人（v7.5 定案）** | `POST /api/Auth/Handover`：只换 `OperatorName` + PIN 校验，**不重新登录、不重绑 `DeviceKey`**；屏幕不中断、不闪回登录页，进行中的卡与选中态保持 |
| **配置变更生效** | 业务配置改后 `ConfigVersion + 1` + 推 `ConfigChanged`；**但进行中订单仍按 `OrderDetail.StagePathSnapshot` 走**（快照原则，07 §9.4）——改工序配置**不影响**已在屏上的菜 |

#### 5.1.3 管理端配置页面 ↔ 配置项映射（v7.9，补 4 个缺口）

> **背景**：v7.9 之前有 4 类配置**在数据模型里存在、在管理端却没有入口**——而作业屏原型（`prototype/v2/app.html` 设置面板）反而已经把这些交互做出来了。本节把"谁能配"补成一张**可核对**的表，并写死一条原则：**管理端页面复用作业屏设置面板的交互设计，不重新发明控件**（UI 规格与线框见 04 §3.11、UI 清单 §4）。

**四个缺口与落点（写死）**

| # | 缺口 | 数据落点 | 管理端页面 | 复用作业屏哪块设计 |
|:-:|---|---|---|---|
| 1 | **每工序合菜开关 / 配菜开关** | `Merge_*`（7 项）+ `Merge_Topping_Prep/Cook/Expo` + `MergeRuleByStageJson`（全部在 `TerminalConfig`） | **B-08 终端与屏幕管理 › 编辑终端 ›「显示范围与工序设置」**（不新开页面） | 作业屏设置页的「待切配 / 待制作 / 待传菜」三页签：每页**一个配菜开关** + **一组合菜条件开关**（04 §3.11.1） |
| 2 | **桌台管理**（资料补录 + 屏绑桌台范围） | `DiningTable`（补录 / 展示属性 / 启停）+ `TerminalConfig.TableIds`（范围） | **B-10 桌台管理**（页 ID 已存在，v7.9 补规格） | 「显示的桌台」inline-picker：搜索 + 勾选 + 清空，v7.9 **加全选**；另加"桌台 → 屏"倒排视图（04 §3.11.3） |
| 3 | **菜品流程工序**（`StagePath`） | `Workflow(Scope=Type)` / `Workflow(Scope=Item)` / `DishType.DefaultStagePath` | **B-09 菜品管理 ›「流程工序」页签** | 「菜品流程工序」：左侧类别导航（带计数）+ 类别批量勾选 + 单品行覆盖（04 §3.11.4） |
| 4 | **超时三级（类别 / 菜品两级补入口）** | `DishType.DefaultTotalTimeoutSeconds`（第②级）+ `DishItem.TotalTimeoutSeconds`（第①级）；第③级门店默认 `StoreConfig.DefaultTotalTimeoutSeconds` **已有入口**（B-23 系统设置） | **B-09 菜品管理 ›「超时设置」页签** | 「菜品超时设置」：类别时间 + 单品行"**留空 = 继承类别**"、"未设置 = 继承门店默认"（04 §3.11.4） |

**为什么 3 + 4 合成一个「菜品管理」页**：两者都是**菜品主数据属性**——同一个菜品要回答"走几道工序、每道留多少时间"，分成两页会让同一个菜品在两个地方各配一半；合页后同屏可对照（工序越多，总超时越要留够），也避免"改了工序忘了改超时"。

**三条实现边界（写死）**

| 边界 | 规则 | 原因 |
|---|---|---|
| 「显示的桌台」**移出**屏上设置页 | v7.9 起 `TableIds` 是业务配置，**屏上不渲染该分区**（不是置灰） | §5.1.1 判据：改错会漏单 → 只能 Master 配；且屏上 `PUT /Terminal/{id}/Config` 已停用，留着也只是"按了没反应" |
| 同一字段两处可编辑 → **以最后一次保存为准** | 终端页「显示范围」与桌台页「倒排视图」都写 `TableIds`（**同一列、唯一真值**）；保存成功后刷新对方视图 + 跑 §2.11.2 自检 | 两个视角都要能改（一个从"屏"出发、一个从"桌台"出发），但不能做成两套数据/双向同步 |
| 菜品管理页写的是 **KDS 作业口径**，只影响之后新下的单 | 工序 / 超时写入后不影响进行中明细（`OrderDetail.StagePathSnapshot` / `TotalTimeoutSeconds` 快照，07 §9.4） | 改配置不得把已在屏上的菜改道 / 改时（05 §4.4.1） |

**保存语义（三页一致）**

| 页面 | 保存后动作 |
|---|---|
| B-08 终端（含桌台范围、合菜 / 配菜开关） | `ConfigVersion + 1` → 推 `ConfigChanged` → 该屏重载配置；**桌台范围变化触发数据全量重载**（行集合变了，不是纯配置） |
| B-10 桌台管理 | 写 `DiningTable` 或批量写各屏 `TableIds`（单事务，08 §10.8.5 `ScreenScope`）→ 受影响屏逐块 `ConfigVersion + 1`；保存后跑自检，`TABLE_NO_SCREEN` 列出未覆盖桌台 |
| B-09 菜品管理 | 写 `Workflow` / `DishType` / `DishItem` → 重算路由缓存（§2.11.4）→ 跑自检；**不递增任何 `ConfigVersion`**（不是屏配置） |

### 5.2 屏幕数据的三个来源（v7.5）

> 屏幕上的每一块内容都必须能回答"它从哪来"。只有三个来源，**不允许出现第四个**（尤其不允许"点开再查"）。

| # | 来源 | 承载内容 | 通道 | 频次 | 是否查库 |
|:-:|---|---|---|:-:|:-:|
| **①** | **预筛选推送** | 本屏 `VisibleStages` 内的**待处理明细行**（含 `IsTimeout`/`IsWarn` 实时判定、按工序各一份的 `MergeKey`、`CardKey`、`IsAdded`、`LastBump*`、`Toppings[]`） | `ActiveItems` 全量 + `Poll` 增量 + Hub 广播 | 启动/重连全量，其余增量 | **否**（热路径 0 查询，红线 1） |
| **②** | **卡片摘要** | `CardSummary`：剩余 / 总 / 已完成 / 人数 / 开台时刻 / 整单备注 | 随 ① 与 `Poll` 的 `UpsertCards` 下发 | 同 ① | **否**（Master 内存投影） |
| **③** | **已完成查询** | 「已完成」视图（含退菜直入行）、「只看本机完成」筛选、回看 | `GET /api/Terminal/{terminalId}/Completed`（分页） | 切 Tab / 翻页时 | **是**，但走 **Dapper 读路径**（唯一允许的非热路径读） |

**派生不进通道（v7.20 改写）**：筛选计数、卡内排序、用餐时长秒显示由客户端本地派生（每秒自增、零推送）；**预警 / 超时判定归服务端**——Master 在 `ActiveItems` / `Poll` / 推送每次响应时按请求时刻用 `TimeoutPolicy.Evaluate` 现算并下发 `IsTimeout` / `IsWarn`（08 §10.5.1），客户端 `toneOf(row)` 只信这两个字段，不自行按写死比例推算（屏端按 8s 轮询 / 推送刷新，到点即变色）。

**两条"不做"（写死，防止实现走偏）**

| 不做 | 理由 |
|------|------|
| ❌ 卡片明细弹窗不发请求 | 弹窗所需字段必须已在 ① 的行里（02 §2.3.6 零请求）；一旦做成接口，300 行 × 20 屏的点击会变成 QPS 尖峰 |
| ❌ 搜索不做服务端接口 | 拼音索引随配置**会话级下发**（`Menu/SearchIndex`），客户端本地匹配：离线可用、零 QPS、算法只有一份 |

### 5.3 云端配置中心（V2 预留，v7.6）

> **本节只定架构形状与契约形状，不实现**。云端配置中心本体、同步通道服务、仲裁服务**全部是 V2 工作**；本期交付的是「位置留足 + 口径写死」，避免 V2 开工时再回头改领域模型（D12）。
> **字段级真值在 07 [附录 9A](KDS-07-数据库与数据字典.md)**（谁归本地、谁归云端、谁共享，逐字段带理由）。本节讲**机制**，附录讲**归属**。

#### 5.3.1 定位与三条铁律

| 角色 | 是什么 | 不是什么 |
|---|---|---|
| **云端**（V2） | 配置 **SSOT**：所有门店配置的持久存储 + 编辑入口 + 跨店视图 | ❌ 不是运行时依赖：云端掉线**不影响任何门店作业** |
| **门店 Master** | 配置的**同步副本 + 运行时生效点**：屏幕里跑的、引擎用的，永远是 Master 本地库里的值 | ❌ 不是第二权威：共享字段与云端冲突时按 §5.3.4 仲裁，不是"谁先到谁算" |
| **终端**（屏） | 只持只读缓存 + 身份（§5.1 不变） | ❌ 永远不与云端直接通信（见 §5.3.6） |

**三条铁律（违反即返工）**

1. **断网可改、可营业**：除 `Local` 字段（本就不上云）与 `Cloud` 权威字段（本地只读）外，门店断网时**照常能改共享配置**，改的是本地副本，联网后异步上报。**绝不出现"连不上云端所以改不了配置"。**
2. **热路径 0 查库不变**（红线 1）：配置下发是**低频握手**（启动 / 重连 / `ConfigChanged`），**不进推屏链路**；同步进程与事件分片队列**不共享线程池**。
3. **敏感字段不出店**：`DeviceKey`、`HqStoreToken`、口令/PIN 哈希、`StaffName` 一律不参与任何方向的同步（与 §11.7.6「配置快照导出剔除 `DeviceKey`」同一条红线）。上报 payload 由**白名单生成**，不是"顺手把整行序列化"。

#### 5.3.2 同步协议形状（只定形状）

**共同约定**：走 §14.2.1 既有通道（HTTPS + `Bearer StoreToken` + `X-Batch-Id` 幂等头），**不新开端口、不引专用 MQTT Broker**；JSON 强制 PascalCase；时间 ISO 8601 带时区（§1.5）。

**① 下发：`ConfigPush`（云端 → Master）**

```jsonc
{
  "MessageId": "guid",
  "StoreCode": "SZ001",
  "ConfigVersion": 12,          // 门店级配置版本（权威源在云端，每次云端接受写入 +1）
  "BaseConfigVersion": 11,      // 本 diff 基于哪个版本；本地比对不上就走全量
  "Origin": "Cloud",
  "OccurredAt": "2026-11-27T10:00:00+08:00",
  "FullSnapshot": false,        // true = 忽略 Changes，整体替换（新店首装 / 版本断层）
  "Changes": [                  // 字段级 diff，不是整对象覆盖
    { "Table": "StoreConfig", "RecordKey": "SZ001",
      "Field": "DefaultTotalTimeoutSeconds", "NewValue": 900, "OldValue": 1200,
      "ChangedBy": "hq-ops", "ChangedAt": "2026-11-27T09:58:12+08:00" }
  ]
}
```

- **按字段落库**：`Changes[]` 只写命中的列，不整行 `UPDATE`——否则云端下发的旧快照会把门店同时改的其它字段一起抹掉。
- 本地应用后回 `Ack`（含 `AppliedConfigVersion` 与失败字段清单）；**应用不上就报错，不许静默放过**（静默失败会让"云端显示已下发、现场还是老值"）。

**② 上报：`ConfigReport`（Master → 云端）**

```jsonc
{
  "MessageId": "guid",
  "StoreCode": "SZ001",
  "Origin": "Local",
  "ConfigVersion": 11,          // 本地当前对齐的**云端**版本
  "LocalChangeSeq": 37,         // 本地改动序号（仅本地排序/去重，不与云端比较）
  "ReportedAt": "2026-11-27T10:05:00+08:00",
  "Changes": [
    { "Table": "StoreConfig", "RecordKey": "SZ001",
      "Field": "LogLevel", "NewValue": "Debug", "OldValue": "Information",
      "ChangedAt": "2026-11-27T10:04:51+08:00", "ChangedBy": "admin-01" }
  ]
}
```

- **合并再上报**：断网期间的多次改动，按 `(Table, RecordKey, Field)` **只保留最后一次值**再入队——否则断网三天，一店能攒出上千条 report。
- `LocalChangeSeq` 不是版本号，**不参与云端仲裁**，只用于本地 Outbox 排序与去重。

**③ 仲裁回执：`ConfigConflict`（云端 → Master，对一次 report 的回应）**

```jsonc
{
  "MessageId": "guid",
  "StoreCode": "SZ001",
  "ReportMessageId": "被处理的那条 ConfigReport.MessageId",
  "ConfigVersion": 13,          // 仲裁后的云端版本
  "Accepted":     [ { "Table": "StoreConfig", "Field": "LogLevel" } ],
  "Rejected":     [ { "Table": "StoreConfig", "Field": "PasswordMinLength",
                      "Reason": "CONFIG_FIELD_NOT_AUTHORITATIVE", "CloudValue": 8, "LocalValue": 6 } ],
  "Overwritten":  [ { "Table": "StoreConfig", "Field": "DefaultTotalTimeoutSeconds",
                      "Reason": "CONFIG_VERSION_STALE", "CloudValue": 900, "LocalValue": 1200 } ],
  "Conflicts":    [ { "Table": "TerminalConfig", "RecordKey": "T02", "Field": "Theme",
                      "CloudValue": "B", "LocalValue": "A", "Resolution": "LocalWins",
                      "ResolutionBasis": "LwwReceiveTime" } ]
}
```

- **四类结果必须分开列**：被拒（无权限）/ 被覆盖（版本过期）/ 冲突已裁决 / 接受。混成一个 `Success=false` 会让现场无从判断"到底要不要重填"。
- 冲突结果落管理端【配置冲突】列表（V2 页面），**必须有人看得见**——静默覆盖门店刚调好的值是本节最容易出的生产事故。

**④ 错误码（形状预留，V2 才进 08 §10.6）**：`CONFIG_VERSION_STALE` / `CONFIG_FIELD_NOT_AUTHORITATIVE` / `CONFIG_SCOPE_VIOLATION` / `CONFIG_LOCKED_BY_CLOUD` / `CONFIG_PUSH_APPLY_FAILED`。**本期不实现、不写进接口契约**。

**⑤ 引导例外（Bootstrap，必须写死）**

`HqEndpoint` / `HqStoreToken` / `HqUploadEnabled` 虽是云端权威/共享，但**存在鸡生蛋**：门店还没接入云端时，云端根本够不到它。因此：

- 首次接入的三个字段**必须允许本地填写并保存**（初始化向导 + 管理端配置页）；
- 首次握手成功（`capabilities` 通过，§14.2.2）后，云端可下发锁定标记 `LockedByCloud`，此后本地只读；
- **禁止**把"接入参数"设成绝对云端权威——那会让新店永远接不进来。

#### 5.3.3 离线队列：配置上报 = `OutboxMessage` 的一个消息类型

> **不新建队列、不新建表**。v6.40 已经为总部上报设计好幂等 / 断点 / 重试 / 死信闭环（§9.14 / §9.14.1），配置上报只是**多一个消息类型**。

| 项 | 取值 | 说明 |
|---|---|---|
| `TargetKind` | `Hq` | 与订单/统计上报共用同一发送器与积压阈值（5,000） |
| `EventType` | `Config.Report` | 已在 07 §9.14 标注 **V2 预留**，本期不产生该行 |
| `IdempotencyKey` | `Config:{StoreCode}:{ConfigVersion}:{PayloadHash}` | 同版本同内容重复投递 → 云端直接返回上次结果，不重复仲裁 |
| 触发 | ① 配置保存成功（合并窗口内）；② 联网恢复；③ 每日一次心跳式对账 | 合并窗口建议 30~60s，避免管理端连改 10 项发 10 条 |
| 重试 | 复用 §9.14.1 指数退避（1s→5min，上限 10 次），超限 `DeadLetter` | 配置上报进死信**必须告警**（否则云端看到的是过期配置） |

**一个必须接住的坑：Outbox 会乱序到达**

Outbox 是"逐条重试 + 指数退避"，先入队的 report 可能后到（前一条一直在重试）。若云端按到达顺序直接写库，**旧值会覆盖新值**。对策两条，缺一不可：

1. **本地合并**：同一字段多次改动只保留最后一次（见 §5.3.2 ②），从源头减少乱序概率；
2. **云端单调**：按 `(Table, RecordKey, Field)` 记录"已接受的最大 `ChangedAt`（本地变动时刻）+ 最大 `ConfigVersion`"，收到更旧的**单字段**直接回 `Overwritten`，**不因为一条旧 report 把整批新值挡掉**（字段级粒度，不是报文级）。

#### 5.3.4 冲突仲裁：字段级权威 + 版本单调

| 字段类别（07 附录 9A） | 谁可写 | 同时改同一字段时谁赢 | 本地表现 / 提示 |
|---|---|---|---|
| **纯本地 `Local`** | 仅本地 | 不参与：两端都不接收这类字段 | 云端 payload 含此类字段 → 丢弃 + 记 `Warning`（`CONFIG_SCOPE_VIOLATION`）；上报时不采集 |
| **云端权威 `Cloud`** | 仅云端 | 云端恒赢 | 管理端置灰不可编辑；越权提交 → `CONFIG_FIELD_NOT_AUTHORITATIVE`（**报错不静默忽略**）；**断网时本地读最后副本、不可改**（连锁锁死的字段断网也不放开，这条要写在实施检查表里，免得现场以为是 bug） |
| **共享 `Shared`** | 双方 | **同字段双改 → 按云端接收时间 LWW**，胜者落库 | 败方收到 `ConfigConflict.Conflicts[]`（含双值），本地以云端值为准，**原值保留在冲突记录**（人工可回滚）；**不涉及业务/合规的白名单字段（07 9A.5）不弹提示**，直接取门店最后值 |

**三条硬规则**

1. **时钟不可信**：LWW 用**云端接收时间**判定先后，**绝不用门店本地时钟**。原因：门店时钟漂移 + 断网补传会让"未来时间戳"永久获胜，一次坏时钟能把一家店的配置锁死在错的顺序上。
2. **版本单调是字段级的**：`ConfigVersion` 是门店级单调计数器（云端权威），但**拒绝过期写入必须落到字段粒度**——只拒"该字段已有更新写入"，不拒整条报文（否则一条重试中的旧报文会挡住后来所有新改动）。
3. **拒绝必须可见**：任何 `Rejected` / `Overwritten` / `Conflicts` 都要落管理端列表并留痕（谁改的、双值、何时）。**不允许静默覆盖**——门店改了配置却"自己变回去"，是最难查的一类投诉。

#### 5.3.5 字段权威标记的落点（三方案 + 推荐 + 权衡）

> **先澄清一个不可行的写法**：任务草案里"在 07 号配置表加一列 `ConfigScope`（`Local`/`Cloud`/`Shared`）"——`StoreConfig` 是**一店一行**、`TerminalConfig` 是**一屏一行**，一个行级列的值对这一行所有字段都相同，**无法表达字段级权威**。等价可行的落点只有下面三种。

| 方案 | 形态 | 优点 | 代价 / 风险 | 结论 |
|---|---|---|---|---|
| **A. 文档真值 + 代码常量表**（本期采用） | 07 附录 9A 为唯一真值；代码里一份 `ConfigFieldScope`（编译期字典 `(Table, Field) → (ConfigScope, SyncTiming)`），配单测「附录 ↔ 常量表一一对应」 | 0 DDL、0 迁移、0 运行时开销；改权威=改代码+文档，评审可见（`git diff` 就是审计） | 改权威要发版，不能热更；漏加新字段要等单测红 | ✅ **V1 就按 A**，也是 V2 的默认读取源 |
| **B. 独立元数据表** | 新表 `ConfigFieldMeta (TableName, FieldName, ConfigScope, SyncTiming, ConflictPolicy, LockedByCloud, UpdatedAt)`，随库发布种子数据 | 可**按店差异化授权**（这家店允许改超时、那家店锁死）；云端下发"授权策略"不必发版 | +1 张表 + 种子数据迁移 + 一层间接；元数据与代码不一致时会出现"文档说共享、程序按本地"的分裂 | 🟡 **V2 需要"单店差异化锁定"时再做**（推荐此时从 A 升级到 B，A → B 是纯新增） |
| **C. 行内 JSON 覆盖** | `StoreConfig.ConfigScopeJson` = `{"DefaultTotalTimeoutSeconds":"Cloud",…}` | 不改表结构、单店可覆盖 | JSON 无法索引/约束，拼错一个字段名就静默失效；与"命名强制 PascalCase + 强类型实体"的工程铁律相冲 | ❌ 不推荐 |

**推荐路径**：**A（本期定稿）→ 需要按店锁定时升 B**。两方案共用同一份真值（07 附录 9A），升级只换"读取位置"，不动任何业务代码路径。

> **一致性守护**：附录 9A §9A.8 给了字段对账口径，新增配置字段（含 v7.x 后续卡）必须同步附录，否则云端同步会撞上"未分类字段"——这类字段默认按 `Local` 处理（**保守原则：不确定就不上云**），并记 `Warning` 等人工归类。

#### 5.3.6 边界（写死，防止范围蔓延）

**本期（v7.6）不做**

- ❌ 云端服务 / 云端库 / 云端表 / 云端 UI；❌ 同步通道与仲裁服务实现；❌ 不加任何 DDL 列或表；❌ 不产生 `Config.Report` 行；❌ 不进 08 接口契约（错误码只在 §5.3.2 预留命名）。

**V2 也明确不做（避免误解为"云端做大了"）**

| 不做 | 理由 |
|---|---|
| 云端**直接**给终端下配置 | 终端只认 Master（§5.1 / §5.1.2）。云端只与 Master 对话，再加一条云端→屏的链路就等于把终端鉴权和配置缓存模型全推翻 |
| 云端改配置**影响进行中订单** | 工序类配置改动不回溯已下单明细，走 `OrderDetail.StagePathSnapshot` 快照（§5.1.2 最后一行） |
| 云端**代门店执行**维护/清理/归档 | 这些是本地资源操作（07 附录 9A 已列纯本地），云端只能看状态、不能代跑 |
| 跨店**批量改配置**（一次改 50 家店的超时） | 属于 V2 之后的"配置模板/策略下发"，需要另一套"套用→差异确认→分批生效"设计；本期不设计，**但字段划分已为它留好位置**（模板只覆盖 `Shared`，`Cloud` 字段天然可批量） |
| 配置**版本回滚 UI** | V2 可评估；数据结构上 `ConfigVersion` 单调 + 冲突留痕已足够支撑，不需要额外快照表 |

#### 5.3.7 待拍板（V2 开工前必须定，不阻塞本期）

| # | 问题 | 影响 | 建议 |
|:-:|---|---|---|
| 1 | `Cloud` 权威字段在**断网时**是否允许临时改（本地方案 B：改本地、联网被拒） | 现场"改不了"的投诉量 | 建议**不允许**（本地只读），并在管理端显式提示"该字段由总部管理" |
| 2 | 门店被云端锁定（`LockedByCloud`）的范围：整店锁定 / 仅部分字段 | 门店自治边界 | 建议**字段级锁定**，不做整店锁定（整店锁死会让断网门店完全失去调整能力） |
| 3 | `ConfigVersion` 命名：门店级配置版本与 `TerminalConfig.ConfigVersion`（屏握手）同名 | 实现时极易混用（07 9A.3 已点名） | 建议门店级用 **`StoreConfigVersion`**；若坚持复用 `ConfigVersion`，必须在字段注释里写死"两者不是同一计数器" |
| 4 | 屏级/档口级（`TerminalConfig` / `Station`）是否纳入实时双向同步 | 上行流量与云端数据规模 | 建议**按需快照**（每日 1 次 + 排障时拉取）；20 屏 × N 档口实时双向无收益（单店全量约 40~60 KB/日，实时推只是浪费带宽） |
| 5 | 配置冲突由谁处理、多久必须处理完 | 运营流程 | 建议：进健康检查告警 + 7 天未处理升级到区域负责人；本期只留位置 |

---

## 6. 事件分片队列

- 按订单号哈希**分片**，**同订单串行、跨订单并行**；
- 查询与推送使用**独立线程池**，互不阻塞；
- 分片队列保证同订单事件的处理顺序，避免并发改单导致状态错乱；
- 队列积压时**优先保证状态变更事件**，日志类事件可降级丢弃（记 `Warning`）。

## 7. 传输层

### 7.1 抽象接口

```csharp
public interface IKdsEventPublisher
{
    Task<PublishResult> PublishAsync(KdsEventEnvelope envelope, CancellationToken ct = default);
    event Func<KdsEventEnvelope, Task> OnKdsCallback;
}

public class KdsEventEnvelope
{
    public Guid EventId { get; set; }
    public string EventType { get; set; } = string.Empty;
    public string PosSource { get; set; } = string.Empty;
    public string StoreId { get; set; } = string.Empty;
    public DateTimeOffset Timestamp { get; set; }
    public JsonElement Payload { get; set; }
    public string ProtocolVersion { get; set; } = "1.0";
}
```

### 7.2 配置切换

`Transport.Mode` = `Mqtt` / `SignalR`（默认 `SignalR`）。JSON 序列化**强制 PascalCase**。

### 7.3 广播语义（v7.5：**不改通道，改语义**）

> **结论**：实时通道**不换**（仍 SignalR 默认 / MQTT 可配）。可靠性本来就靠 `Revision` 单调 + 轮询兜底，换通道解决不了任何已知问题，只增加一个要运维的 Broker。真正要补的是**反向广播**。

| Hub 方法 | 时机 | 终端动作 |
|----------|------|----------|
| `LineReverted` | 单行撤销成功 | 把该行**恢复显示**回原阶段（不是移除），并按新 `Version` 更新 |
| `BatchReverted` | 整批（整桌划）撤销成功 | 按 `BatchUid` 把整批行**一次**恢复，**不逐条推**（避免 28 行 28 次重排） |

- **为什么必须广播"恢复"**：撤销是"刚划错了"的纠错。同档口其它屏若不恢复，师傅会以为划对了并把菜端走——等 15s 轮询才发现等于没有。
- **卡片摘要变化不单设通道方法**：既有 `OrderCreated` / `StageAdvanced` / `LineCompleted` 与 `Poll` 增量已隐含卡片变化，新增 `UpsertCards` 段承载即可（同一个变化不推两遍）。
- **撤销/重划的时序**：依赖连接内有序 + `Revision` 单调；跨屏并发撤销由服务端乐观锁与批次原子校验兜底（08 §10.7）。

---

