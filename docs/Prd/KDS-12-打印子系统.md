# 第十一部分：打印子系统（可选旁路）

## 16. 打印子系统

> **定位**：打印是**可完全关闭的旁路能力**——无纸化门店不配打印机即可，不影响任何主流程；有纸化门店按档口开。**打印失败绝不回滚划单**。

### 16.1 边界：V1 只出三类"划单单据"

> **V1 范围已锁定（依据门店实际票样）**：KDS **只出划单相关单据**，不出下单小票、不出结账单。是否打印由后台按档口 / 阶段配置，**默认关闭**。

| 单据类型 | V1 | 谁产生 | 说明 |
|----------|:--:|--------|------|
| 下单 / 加菜小票 | ❌ | POS | KDS 不做（重复出单） |
| 结账 / 预结单 | ❌ | POS | 财务边界 |
| **① 整桌划菜汇总单** | ✅ | KDS | 一次划单涉及**同一订单**的多道菜 → 一单一张 |
| **② 划菜汇总单（按品项）** | ✅ | KDS | 一次划单涉及**同一品项跨多个桌台** → 每品项一张 |
| **③ 划菜单（后厨档口 / 跟盘单）** | ✅ | KDS | **每道菜一张**，大字突出菜名，跟盘走 |

> 退菜单（红字作废）与催菜单属 V1.1 扩展，不在本次三张票样范围内；但**表结构与模板机制已预留**（`PrintRule.Trigger = OnItemCancel` / `OnRemind`）。

### 16.2 架构：路由层 / 通道层 / 队列层

```
┌─────────────── 路由层（打什么、从哪台出）───────────────┐
│  PrintRule：(Stage × Station) → 模板 + 触发时机 + 打印机  │
└──────────────────────────┬──────────────────────────────┘
                           ▼ 生成 PrintJob（幂等，冻结内容快照）
┌─────────────── 通道层（谁执行物理打印）────────────────┐
│  MasterDirect   ：网络打印机（ESC/POS over TCP 9100）       │
│                    → Master 统一出单，**天然串行化**         │
│  TerminalDirect ：USB / 蓝牙打印机（Windows 系统打印队列，  │
│                    RAW 字节）→ Kds.App 作业屏壳内执行器出单  │
└──────────────────────────┬──────────────────────────────┘
                           ▼
┌─────────────── 队列层（每个执行终端独立队列）──────────┐
│  PrintJob 落库（Status + RetryCount + 内容快照）          │
│  执行端轮询/订阅自己的队列 → 打印 → 回执更新状态           │
└────────────────────────────────────────────────────────┘
```

**三种连接方式的取舍（这是你问的技术前提）**

| 连接方式 | 交给谁执行 | 优点 | 限制 |
|----------|-----------|------|------|
| **网络打印机**（Ethernet/WiFi，ESC/POS over TCP 9100） | **Master** | 单队列串行化、状态集中监控、断网可排队 | 打印机需在后厨网内；Master 需能路由到该 IP |
| **USB 打印机** | **`Kds.App` 作业屏壳**（WPF+WebView2）内的打印执行器（本机） | 就近出纸、便宜 | 只能由插着它的那台终端打；该终端关机/离线时任务滞留 `Pending` |
| **蓝牙打印机** | **`Kds.App` 作业屏壳**内的打印执行器（本机） | 无线、位置灵活 | **有距离限制**；需在终端 Windows 里配对并装成打印队列；**纯浏览器终端不支持**（`Kds.App` 壳是唯一本地打印形态） |

> ⚠️ **浏览器终端的硬限制**：纯 BS 终端（Win7 / 安卓浏览器）不能驱 USB 或蓝牙打印机。若门店用这类终端出单，必须二选一：① 该单据改由**网络打印机**经 Master 出；② 在该机位安装 **`Kds.App` 作业屏壳（WPF+WebView2）**——它是本地打印的唯一形态（进程内打印执行器直驱 Windows 系统打印队列，RAW 字节）。Win7 只能 Edge 109 → 只能走网络机。这一点必须在上门实施前确认，否则现场无法交付。

### 16.3 打印机绑定：**关联档口还是关联屏？——两者都不是二选一**

**结论：路由按"档口"，执行按"通道"，打印机既可以绑档口也可以绑屏。**

| 层 | 绑定对象 | 为什么 |
|----|----------|--------|
| **路由**（哪些单从这台机出） | **档口（`Station`）+ 阶段** | 单据的产出对象是"工序"而不是"显示器"。绑档口才能保证**同一道菜同一阶段只出一次单** |
| **执行**（谁驱动它） | 网络机 → **Master**；本地机 → **指定终端** | 由物理连接方式决定，不由业务决定 |

**为什么不能只绑"屏"**：同一档口常挂多块屏（广播模式）。若打印机绑屏，同一道菜会被每块屏各打一张 → **重复出单**，而后厨无法分辨"这是第二份菜还是重复单据"。所以路由必须收敛在档口。

**那"每块屏个性化打印"怎么实现？** 通过给不同终端各配一台 `TerminalDirect` 打印机：想打的那块屏配、不想打的不配。**个性化落在"有没有打印机"，而不是"同一条路由被多台机重复执行"。**

**去重规则（必须写死）**：一个 `PrintJob` 只由一个执行者消费，选定顺序：

```
1. 该 (Stage, Station) 存在启用的 MasterDirect 打印机 → Master 执行（唯一，天然不重复）
2. 否则存在启用的 TerminalDirect 打印机 →
   选「同档口绑定终端中 PrintPriority 最高（平手按执行终端 Uid 升序，再按打印机 Uid 升序）」的那一台
   （执行终端在线状态不参与生成时选择；离线则任务滞留 Pending，由自检 PRINTER_NO_EXECUTOR 告警 + 人工补打/改绑恢复）
3. 否则 → 任务保持 Pending，屏幕告警"打印机离线"，支持人工补打
```

> 明确**不做**"多台同时出同一张单"（除非门店显式配置"双联打印"，这属于 V2 的 `PrintRule.Copies`）。

> **同一 `PrintJob` 永不克隆给第二台终端**：任务生成时一次性写死 `ExecutorTerminalId`，执行终端离线也不漂移、不回退到另一台。

### 16.4 触发时机与模板类型

**触发时机（`PrintRule.Trigger`，档口级可配）**

| 取值 | 时机 | 典型用途 |
|------|------|----------|
| `OnStageEnter` | 品项进入该阶段 | 切配工单、打荷单 |
| **`OnStageComplete`** | **该阶段划单完成** | **跟盘单（中餐主场景）** |
| `OnOrderDone` | 整单完成 | 整桌核对单 |
| `OnItemCancel` | 退菜 / 作废 | 红字作废单 |
| `OnRemind` | 催菜 / 加急 | 加急标单 |
| `None` | 不打 | 无纸化 / 该档口不出单 |

**模板类型（`PrintTemplate.TemplateKind`）—— 对应门店真实票样**

| 类型 | 名称 | 聚合粒度 | 一次划单出几张 | 票样 |
|------|------|----------|----------------|------|
| **`OrderSummary`** | 整桌划菜汇总单 | **1 个订单**（+桌台） | 1 张 | 票样① |
| **`ItemSummary`** | 划菜汇总单（按品项） | **1 个品项**（跨桌台聚合） | 每品项 1 张 | 票样② |
| **`ItemSlip`** | 划菜单（后厨档口 / 跟盘单） | **1 条明细** | 每道菜 1 张 | 票样③ |

> **聚合粒度是模板属性，不是触发点属性**。同样是"整桌划"：用 `OrderSummary` 出 1 张、用 `ItemSlip` 出 N 张（N = 菜数）、用 `ItemSummary` 出 M 张（M = 品项数）。这决定了**批量划单时的拆单逻辑**：

```
一次划单请求（单条 / 选中多条 / 整桌划）涉及明细集合 S
  ├─ 模板 ItemSlip     → 对 S 中每条明细各生成 1 个 PrintJob
  ├─ 模板 OrderSummary → 按 OrderId 分组，每组 1 个 PrintJob
  └─ 模板 ItemSummary  → 按 品项聚合键（§2.3.3 MergeKey）分组，每组 1 个 PrintJob
```

> 三类模板都要支持**多语言**（方案见 §16.5「多语言模板」）：模板**语言无关**，静态文本走语言包 key；品项名/口味等变量值在上游已解析为单语言字符串（§11.2），模板不参与翻译。

### 16.4.1 三张票样的字段与版式（以门店实票为基线）

**票样① 整桌划菜汇总单（`OrderSummary`）**

```
          整桌划菜汇总单
       桌台: 思乐vip19
- - - - - - - - - - - - - - - -
订单号: 202610211110400001
菜品                    单位   数量
- - - - - - - - - - - - - - - -
黑胡椒牛肉粒              份     1
-加一点辣椒炒                      ← 做法/备注缩进一行（续行）
莴苣炒蛋                  份     1
鲜麻青椒牛油锅底附毛肚鸭肠黄   份     1   ← 超长自动折行
- - - - - - - - - - - - - - - -
              合计品项: 3 个
     打印时间: 2026-10-21 11:12:38
```

| 要点 | 规格 |
|------|------|
| 标题 | 居中、字号略大 |
| 桌台行 | `桌台: {TableName}`（**优先桌台名**，无则用 `TableCode`） |
| 订单号行 | 左对齐，`订单号: {PosOrderNo}` |
| 表头 | `菜品 / 单位 / 数量` 三列；数量右对齐 |
| 菜名 | 超宽**自动折行**（不是截断）；做法/口味以 `-{Taste}` 缩进**续行**显示，不占独立列 |
| 合计 | `合计品项: {N} 个` 居中；**N = 本次划单涉及明细行数**（不是份数之和） |
| 尾部 | `打印时间: {PrintTime}` 居中 |

**票样② 划菜汇总单 · 按品项（`ItemSummary`）**

```
            划菜汇总单
          品项: 黄焖鸡 (5)          ← 品项名 + 总份数
- - - - - - - - - - - - - - - -
桌台        做法        单位    数量
- - - - - - - - - - - - - - - -
A88         微辣        份       3
C1          不辣        份       2
- - - - - - - - - - - - - - - -
              合计品项: 1 个
     打印时间: 2026-10-21 11:21:41
```

> 上例为「做法独立成列」的排法（票样原样，该品项恰好无做法所以列为空）。**做法还有"独立成行"的排法**，见 §16.4.2——中餐菜名普遍较长，成行排法更容易读。

| 要点 | 规格 |
|------|------|
| 标题行 | `品项: {DishName} ({总份数})` —— 总份数 = 该品项本次划单的 `Qty` 之和；**标题超宽时居中折行**，不截断 |
| 四列 | `桌台 / 做法 / 单位 / 数量`；做法为空时**保留空列**（对齐不乱）——或改用 §16.4.2 的成行排法 |
| 按桌台展开 | 每个涉及桌台一行（同一桌台多条明细时按 `Qty` 合并） |
| 合计 | `合计品项: N 个`；**N = 涉及品项数**（本模板恒为 1，但保留字段以便模板复用） |

**票样③ 划菜单 · 后厨档口 / 跟盘单（`ItemSlip`）**

```
        划菜单(后厨档口)
2026-10-21 11:14:42
送单人: kkn
订单号: 2026102111105500002

      鸟语花香桌              ← 大字号（桌台名）
  黑胡椒牛肉粒(加一点辣椒炒)     ← 最大字号（菜名 + 做法内联）
                          ← 空行留白
         数量:1份            ← 中字号
```

| 要点 | 规格 |
|------|------|
| 抬头 | `划菜单({档口名})` 居中，小字号 |
| 元信息 | 时间 / `送单人: {OperatorName}` / `订单号`，左对齐小字号 |
| **桌台名** | **大字号居中**（约 2× 正文） |
| **菜名** | **最大字号居中**（约 2.5~3× 正文），做法以**全角括号内联**：`{DishName}({Taste})` |
| 数量 | `数量:{Qty}{Unit}` 居中，中字号 |
| 留白 | 菜名与数量之间保留空行，便于对盘时快速扫读 |
| 折行 | 长菜名按宽度折行，**居中逐行** |

> **为什么票样③ 必须大字号**：这张单是**跟着盘子走**的，传菜员在嘈杂后厨要一眼看清"这盘菜是哪桌的、点了什么"。小字号排版在这一场景下不可用——这也是为什么**推荐 `Bitmap` 软字体渲染模式**（字号自由，见 §16.5）。

### 16.4.2 版式与折行规则（三类模板共用，必须按此实现）

> **问题的根源**：中餐菜名、做法普遍较长（`鲜麻青椒牛油锅底附毛肚鸭肠黄喉`、`黑胡椒牛肉粒(加一点辣椒炒)`）。如果强行按"菜名 | 做法 | 单位 | 数量"四列排，58mm 纸只有 32 字符宽，菜名会被压到 8~10 字，**几乎必然挤成一团**。所以必须有明确的折行规则，而不是让渲染器自己挤。

**A. 主文本列放不下时：名称独占一行，其余列另起一行**

```
【正常】菜名放得下                       【超宽】菜名放不下
--------------------------------      --------------------------------
菜品              单位   数量          莴苣炒蛋                份     2
莴苣炒蛋           份     2            --------------------------------
                                      鲜麻青椒牛油锅底附毛肚鸭肠黄喉
                                                  份      1        ← 其余列另起一行
```

**折行判定算法（实现口径）**

```
1. 按纸张宽度算「可用字符宽」：58mm → 32；76mm → 40；80mm → 48（GBK 半角口径，中文占 2）
2. 预留固定列宽：单位 4、数量 6、列间隔 2（80mm 为 6）→ 主文本可用宽：58mm = 32 − 4 − 6 − 2 = 20；76mm = 40 − 4 − 6 − 2 = 28；80mm = 48 − 4 − 6 − 6 = 32（见 C 表）
3. 对每条明细：
   if 显示宽度(菜名) ≤ 主文本可用宽:
        单行排列：菜名 | 单位 | 数量（数量右对齐）
   else:
        菜名独占一行（整行左对齐，不截断）
        次行排列：单位 | 数量（按列对齐到原表头位置）
4. 做法（Taste/Method）按 B 节规则处理，不占主文本列
```

**B. 做法的三种排法（`PrintTemplate.TasteLayout`，模板级可配）**

| 取值 | 排法 | 示例 | 推荐场景 |
|------|------|------|----------|
| **`OwnLine`（默认）** | **独立成行**，缩进 2 空格 + `-` 前缀 | `黑胡椒牛肉粒`<br>`  -加一点辣椒炒` | **汇总类单据**（票样①②）：菜名与做法都长时最清晰，不会把列挤乱 |
| `Column` | 独立一列（票样② 原样） | `A88 | 微辣 | 份 | 3` | 做法普遍很短的门店；做法为空时该列为空 |
| `Inline` | 全角括号内联在菜名后 | `黑胡椒牛肉粒(加一点辣椒炒)` | **跟盘单**（票样③）：单菜单张，不需要列对齐，内联最省空间 |

> **默认 `OwnLine`**：门店票样②里做法列是空的（那品项本身没有做法），一旦有做法且菜名也长，`Column` 排法就会挤；`OwnLine` 在长短混合时最稳。

**C. 列宽基线（58mm / 76mm / 80mm；v7.16 补 76mm，设计 §3.5）**

| 模板 | 列 | 58mm（32 列） | 76mm（40 列） | 80mm（48 列） | 对齐 |
|------|----|:--:|:--:|:--:|------|
| `OrderSummary` | 菜品 | **20**（弹性，超宽走 A 规则） | **28** | **32** | 左 |
| | 单位 | 4 | 4 | 4 | 居中 |
| | 数量 | 6 | 6 | 6 | **右对齐** |
| | 列间隔合计 `G` | 2 | 2 | 6 | — |
| `ItemSummary` | 桌台（`TasteLayout=Column`） | 8 | 12 | 12 | 左 |
| | 做法（`TasteLayout=Column` 时占位；`OwnLine` 时并入次行） | 10 | 14 | 16 | 左 |
| | 桌台（`TasteLayout=OwnLine`/`Inline`：桌台列吃下做法列） | 18 | 26 | 28 | 左 |
| | 单位 / 数量 | 4 / 6 | 4 / 6 | 4 / 6 | 居中 / **右对齐** |
| | 列间隔合计 `G` | 4 | 4 | 10 | — |

> **列间隔分配写死**（设计 §3.5）：`gaps = 列数 − 1`，`base = G / gaps`（整除），余数 `r = G % gaps` **全部加到最后一个间隔**（`gap[i] = base + (i == gaps−1 ? r : 0)`）。例：`OrderSummary` 58mm `[1,1]`、80mm `[3,3]`；`ItemSummary(Column)` 58mm `[1,1,2]`。每列渲染宽度 = `(列宽 + 其前间隔) × 12`（首列无前间隔）；统一计量单位 = dots（`1 列 = 12 dots`；58/76/80mm = 384/480/576 dots = 32/40/48 列）。

**D. 其他一律遵守的排版约定**

| 项 | 规则 |
|----|------|
| **不截断** | 任何名称、做法、备注都**折行而不是省略号截断**（单据是给人核对用的，截断等于信息丢失） |
| **对齐** | 数量列**恒右对齐**（便于一眼比对份数）；单位列居中；文本列左对齐 |
| **续行缩进** | 折行后的续行缩进 2 空格，与首行区隔 |
| **明细间隔** | 默认不加空行（省纸）；`OrderSummary` 在"菜名换行"的明细之间加 1 空格行，避免上下两条粘在一起 |
| **标题** | 居中；超宽居中折行 |
| **分隔线** | 用 `- ` 重复（虚线感），宽度 = 纸宽；不用实线字符（部分字库缺字） |
| **空值** | 做法/备注为空时**不输出该行**（`OwnLine` 模式）或**保留空列**（`Column` 模式），不留空行 |

**E. 长文本样例（验收用）**

```
            整桌划菜汇总单
         桌台: 思乐vip19
- - - - - - - - - - - - - - - -
订单号: 202610211110400001
菜品                    单位   数量
- - - - - - - - - - - - - - - -
黑胡椒牛肉粒              份     1
  -加一点辣椒炒
莴苣炒蛋                  份     1
鲜麻青椒牛油锅底附毛肚鸭肠黄喉
                          份     1
- - - - - - - - - - - - - - - -
              合计品项: 3 个
     打印时间: 2026-10-21 11:12:38
```

> 上例三处都验证了规则：① 做法 `OwnLine` 续行缩进；② 超长菜名独占一行、单位/数量另起一行；③ 全部内容无截断。


### 16.5 单据排版方案（软字体 + 模板树）

**推荐：一套模板定义，两种渲染模式（`RenderMode`）**

| 模式（`RenderMode`） | 产物 | 适用 | 优点 | 代价 |
|------|------|------|------|------|
| **`Image`（软字体位图，同义原 `Bitmap`）** | 单色位图 `GS v 0` 分带指令流（每带 ≤256 行 + 末尾 `ESC d 4` 走纸） | 多语言混排 / 双语 / 复杂排版 / Windows 字体 | **所见即所得**，不依赖打印机字库，纯 C# 渲染（SkiaSharp 3.x） | 传输量大（58mm 单张约 10~30KB）；打印慢 |
| **`EscPos`** | ESC/POS 指令流（GB18030 语义子集） | 仅纯中文单语 + 内置字库 + 纯文本的门店 | 传输小、速度快 | 排版受限；中文需 GB18030；**多语言 / 双语 / 任意 TTF 一律被裁决降级 `Image`** |

> **渲染模式裁决（任务生成时单点执行）**：`PrintJob.RenderMode` 存**生效值**、`RenderModeSource` 存裁决原因（`Printer` / `ForcedByFont` / `ForcedByLang` / `ForcedByEncoding` / `ForcedByGraphics`）；执行端只搬字节、不再判断。

**被否决的备选：无头浏览器 HTML 渲染**

> 原方案（§16.5 初稿）是「HTML+CSS 模板 → 无头浏览器渲染成位图」。过程：模板写成受限 HTML/CSS → 渲染时启动一个无头浏览器内核（Chromium / WebView2，无界面）→ 内核加载 HTML 做布局（layout）+ 光栅化（rasterize）→ 截取单色位图 → `GS v 0` 输出。
> **否决理由**：无头浏览器是重依赖——随 Master 带一个数百 MB 的内核、常驻内存、启动慢，工控机（4 核 8G）高峰密集出单时渲染吞吐扛不住；打印小票的排版需求远低于 Web 页面，用浏览器内核是「杀鸡用牛刀」。

**定稿：软字体 + 模板树渲染（`Bitmap` 模式）**

```
模板 = 结构化模板树（节点 + 样式，非 HTML）
        │
        ├─ RenderMode = Image   → 纯 C# 渲染器（SkiaSharp 3.x，不走 Windows GDI、不嵌浏览器内核）
        │                         遍历模板树，用软字体（随包 Noto OFL + 按路径加载系统/门店 TTF/OTF）画单色位图
        │                         → GS v 0 输出（不依赖无头浏览器、不依赖打印机字库）
        └─ RenderMode = EscPos  → 模板树里的语义块映射为指令
                                  （标题/大字号/居中/分隔线/表格/条码）
                                  只支持"语义子集"，复杂排版提示降级
```

**为什么这么选**：

1. **工控机友好**：纯 C# 绘制，无浏览器内核依赖，内存/CPU 占用小、启动快，高峰密集出单不成为瓶颈；
2. **多语言**：软字体渲染（随包 Noto SC/TC/Latin，按路径加载系统/门店 TTF/OTF），不依赖打印机字库，中/英/繁混排不乱码；
3. **排版可控**：字体度量（`SoftFontMetrics`）、折行（`TextWidthSplitter`）、对齐全部自实现，行为确定、可单测；
4. **兼容性兜底**：老机型只吃 ESC/POS 时降级到语义子集，保证"能出一张能看的单"；
5. **预览即真实**：预览渲染器与打印渲染器**共用同一套「模板树 → 位图」逻辑**，所见即所打（预览细节见 §16.7）。

> **代价（如实记录）**：模板表达力弱于 HTML/CSS（不支持浮动/渐变等 Web 特性，但打印小票本就不需要）；模板需结构化（模板树），不能直接写 HTML/CSS。

**模板树（`PrintTemplate.BodyJson`，SchemaVersion 1，封闭节点集）**

模板 = 结构化模板树 JSON（**语言无关**，不再按语言各存一份；`Lang` 列已删）。节点类型 **11 种**：`Column` / `Row` / `Text` / `Var` / `Divider` / `Spacer` / `Repeat` / `TableHeader` / `TableRow` / `TasteLine` / `ItemNameBlock`；通用 Props：`Size`（0–12）/ `Align`（`Left`/`Center`/`Right`）/ `IndentCols`（0–10）/ `SuppressWhenEmpty`（默认 true）/ `Dual`（参与双语，默认自动）。`Text.Key` 取语言包 `print.*`，`Var.Name` 取下方变量表。保存校验（`POST/PUT /api/Admin/Print/Templates` 同步执行）：节点/Props 合法性、变量 ∈ 变量表、`Text.Key` 在基准语言包存在、列宽 ∈ 该模板类允许列集、语言码 ∈ `zh-CN`/`zh-TW`/`en-US`、`FontBindingsJson` 的 FontId 存在且字族覆盖该语言（**zh-TW 禁绑 SC 字体**）、`Barcode`/`Qr` 节点拒绝（V1 不做，Q5）。校验失败 → `400 VALIDATION_FAILED` + `Reason`；成功后 `Version + 1`。

**字号枚举（`EscPos` 语义子集 + `Image` 软字体共用，13 档 ↔ dots ↔ 指令）**

| 枚举值 | 含义 | 宽度因子 `wx` | 高度因子 `hy` | 位图字高 `24×hy`（dots） | `FontPx` | EscPos `GS ! n` |
|:------:|------|:--------:|:--------:|:--------:|:--------:|:--------:|
| 0 | 正常 | 1 | 1 | 24 | 24 | `0x00` |
| 1 | 两倍高 | 1 | 2 | 48 | 48 | `0x01` |
| 2 | 两倍宽 | 2 | 1 | 24 | 24 | `0x10` |
| 3 | 两倍大 | 2 | 2 | 48 | 48 | `0x11` |
| 4 | 三倍高 | 1 | 3 | 72 | 72 | `0x02` |
| 5 | 三倍宽 | 3 | 1 | 24 | 24 | `0x20` |
| 6 | 三倍大 | 3 | 3 | 72 | 72 | `0x22` |
| 7 | 四倍高 | 1 | 4 | 96 | 96 | `0x03` |
| 8 | 四倍宽 | 4 | 1 | 24 | 24 | `0x30` |
| 9 | 四倍大 | 4 | 4 | 96 | 96 | `0x33` |
| 10 | 五倍高 | 1 | 5 | 120 | 120 | `0x04` |
| 11 | 五倍宽 | 5 | 1 | 24 | 24 | `0x40` |
| 12 | 五倍大 | 5 | 5 | 120 | 120 | `0x44` |

> 票样③ 跟盘单的「菜名最大字号」对应 `size=6`（三倍大），「桌台名大字号」对应 `size=3`（两倍大）。
> 渲染实现口径（设计 §3.2/§3.4）：`FontPx = 24 × hy`，水平缩放 `HorizontalScale = wx / hy`（CJK 字宽恒 `24 × wx` dots，两模式同档同宽）；EscPos `n = ((wx−1) << 4) | (hy−1)`。**副语言派生字号** `SecFontPx = Round(24 × hy × 0.75)`（size 0→18、1/3→36、6→54 dots）。

**软字体渲染两条硬约定（来自老系统 previewDanJu.js 实战）**：

1. **多字号混排底边对齐（H1）**：同一物理行内不同字号的字符，**底边（baseline）对齐**——真实热敏机逐段打印时各段字符基底对齐；渲染器缩放锚点必须取底边（不是顶边），否则大字号段会顶部对齐、底部错开。
2. **浮点宽度收敛（H2）**：软字体宽度是浮点数，折行判定「刚好满宽」会因浮点误差误判；宽度计算统一收敛到 3 位小数再比较。

> 实现口径（写死并进单测）：`Round3(x) = Math.Round((decimal)x, 3, MidpointRounding.AwayFromZero)`，宽度返回值即收敛值；折行判定 `fits ⟺ Round3(Measure(prefix)) <= budgetDots`（**禁止容差比较**）；同行 `BaselineY = Row.Top + max(run.Ascent)`，`Row.Height = maxAscent + maxDescent + 2`。

**多语言模板（方案 C：模板语言无关，静态文本走语言包）**

> 语言会持续扩展（不止 zh-CN / en-US / zh-TW，未来日 / 泰等），因此**不做「按语言各存一份模板」**（会随语言数量爆炸）。模板永远只有 3 份（3 类票样），**不绑定语言**。

| 点 | 规则 |
|----|------|
| **静态文本** | 存语言包 key（`print.orderSummary.title` / `print.table.label` / `print.header.dish` 等），归入 §11 语言包 `print.*` 命名空间 |
| **变量值** | 上游已解析单语言字符串（§11.2），模板不碰翻译 |
| **渲染选语言** | **主语言 = 模板 `PrimaryLang`（空 ⇒ `StoreConfig.MainLang` 门店后厨语言）**；按主语言语言包取 key + 变量值 → 软字体渲染（Q7；不再随屏 `CurrentLang` 选模板） |
| **单语 / 双语** | 模板级 `LangMode`（`Single` 默认 / `Dual`）；`Dual` 时 `SecondaryLang` **显式必填**且 ≠ 生效主语言；副语言按 `DualLayout` 排（`SecondLine` 默认 / `Parenthesis` 全角括号内联，表格节点自动降级 `SecondLine`）；副语言字号 = 主字号 × **0.75**（18/36/54 dots）；**副语言缺译或与主语言同值 → 抑制副行 / 不出空括号**，记 `Warnings: SecondaryMissing:{lang}`（同 job 去重） |
| **字体按语言绑定** | `PrintTemplate.FontBindingsJson`（`{"zh-CN":"SimHei","zh-TW":"NotoSansTC","en-US":"Arial"}`，`"*"` 可作通配，显式语言键优先）；缺省 `{}` ⇒ `FontCatalog.DefaultForLang`：**zh-CN → SimHei（黑体）、en-US → Arial、zh-TW → NotoSansTC**（Q8）；双语 = 两套字体各自渲染各自文字 |
| **字体目录与回退** | `FontCatalog` 编译期常量 11 项（`Builtin` 打印机内置字库 + `SimSun`/`SimHei`/`MicrosoftYaHei`/`LiSu`/`KaiTi`/`Arial`/`TimesNewRoman` 系统字体 + 随包 `NotoSansSC`/`NotoSansTC`/`NotoSansLatin`）；探测顺序「`%ProgramData%\Kds\fonts\` → `%WINDIR%\Fonts\` → `<AppDir>/Resources/Fonts/`（随包）」；**不随包分发 Windows 字体**（授权由门店覆盖）；字体文件缺失**不拒绝保存**，响应 `Warnings: ["FontUnavailable:{FontId}"]`，渲染按回退链（绑定 → 默认绑定 → 随包 Noto）**逐字回退**，永不出空白；`zh-TW` **禁绑 SC 字体**（保存拒绝 `FontLangUnsupported:{fontId}:{lang}`，§11.6） |
| **加语言** | 只在 `docs/Design/lang/` 加一份 json（如 `ja-JP.json`），模板与渲染逻辑**零改动** |
| **缺 key 回退** | 某语言缺 key → 回退基准 zh-CN → 告警（对齐 §11.7 语言包完整性自检，**绝不打空白/key**） |
| **软字体字形** | 随包 Noto 按需增量补字形（加日文补假名、加泰文补泰字形），字体文件可扩展；SC/TC 不互顶替（§11.6） |
| **EscPos 边界** | GB18030 罩不住日/泰等字形 → **多语言门店锁死 `Image` 软字体模式**，EscPos 仅纯中文单语 + `Builtin` 绑定 + 无图形门店（见下方裁决） |

**模板变量（占位符规范）**

| 变量 | 含义 |
|------|------|
| `{{StoreName}}` / `{{StationName}}` / `{{StageName}}` | 门店 / 档口 / 阶段 |
| `{{TableNo}}` / `{{TableNos}}` | 桌号（联台用 `TableNos` 显示 `A05+A06`） |
| `{{PosOrderNo}}` / `{{OrderSeq}}` | 订单号 / 当日序号 |
| `{{DishName}}` / `{{Qty}}` / `{{Unit}}` / `{{Spec}}` / `{{Taste}}` / `{{Method}}` | 品项信息（`Unit` 默认"份"） |
| `{{DishNameWithTaste}}` | **菜名(做法) 内联**，如 `黑胡椒牛肉粒(加一点辣椒炒)`（票样③ 用） |
| `{{ComboLabel}}` | **套餐标注**：`{ComboName} {ComboSeq}/{ComboItemTotal}`，如 `双人商务餐 2/4`；`ComboNo` 为空时输出空串（不发空行，§2.12.6） |
| `{{TotalQty}}` | 该品项本次划单的**总份数**（票样② 的 `黄焖鸡 (5)`） |
| `{{ItemCount}}` | **合计品项数**（票样①② 尾部"N 个"） |
| `{{OperatorName}}` | **送单人 / 操作员**（票样③ 用；取 `TerminalConfig.StaffName`，为空回退终端名） |
| `{{Remark}}` | 明细备注 |
| `{{OrderCreateTime}}` / `{{PrintTime}}` / `{{WaitDuration}}` | 时间与等待时长 |
| `{{Flags}}` | 退菜 / 赠菜 / 加急 / 催菜 等标记 |
| `{{PrintIndex}}` | **第 N 次打印**（补打必须显示） |
| `{{BarcodePosOrderNo}}` / `{{QrDetailId}}` | 条码 / 二维码（**V1 不做**：`Barcode`/`Qr` 节点在模板校验期被拒绝 `TemplateNodeUnsupported`，V1.1 再加，Q5） |
| `{{Items}}` | 仅 `OrderSummary` / `ItemSummary`：行项目集合，配合循环块（列：桌台/做法/单位/数量） |

**三类模板与变量的对应关系**

| 模板 | 必用变量 | 说明 |
|------|----------|------|
| `OrderSummary` | `TableName`、`PosOrderNo`、`Items`、`ItemCount`、`PrintTime` | 菜品/单位/数量三列 + 续行做法 |
| `ItemSummary` | `DishName`、`TotalQty`、`Items`（栏位变为 桌台/做法/单位/数量）、`ItemCount`、`PrintTime` | 跨桌台聚合 |
| `ItemSlip` | `TableName`、`DishNameWithTaste`、`Qty`、`Unit`、`PosOrderNo`、`OperatorName`、`PrintTime`、**`ComboLabel`（是套餐子项时必打，§2.12.6）** | 大字号；菜名与数量之间留白 |

> 渲染前**冻结内容快照**写入 `PrintJob.ContentSnapshot`：补打时用快照，避免品项改名后单据与盘子对不上。
> **桌台名显示优先级**（三张票样一致）：`DiningTable.TableName` → `DiningTable.TableCode` → `OrderTableRel.TableCodeSnapshot`（桌台已停用时）。

**纸张与编码基线**

| 项 | 58mm | 76mm | 80mm |
|----|------|------|------|
| 字符宽（GBK 半角） | 32 | 40 | 48 |
| 位图宽（dots） | 384 | 480 | 576 |
| 位图行字节（无补位） | 48 | 60 | 72 |
| 编码 | `GB18030`（ESC/POS 中文必须，UTF-8 会乱码） | 同 | 同 |
| 字体 | `Image` 走 `FontCatalog` 软字体（回退链兜底随包 Noto）；`EscPos` 只能用打印机内置字库（`Builtin`） | 同 | 同 |

**渲染模式裁决（`RenderMode` / `RenderModeSource`，任务生成时单点执行，设计 §7.2）**

```
effective = Printer.RenderMode  (Image | EscPos);   source = "Printer"
if effective == "EscPos":
    模板生效字体绑定 ≠ "Builtin"     → source = "ForcedByFont";     effective = "Image"
    elif LangMode == "Dual"          → source = "ForcedByLang";     effective = "Image"
    elif 模板含 Barcode/Qr/图形节点   → source = "ForcedByGraphics"; effective = "Image"
    elif 生效主语言 != "zh-CN"       → source = "ForcedByLang";     effective = "Image"
    elif 快照任一字面文本 GB18030 不可编码 → source = "ForcedByEncoding"; effective = "Image"
```

- 默认模板 `FontBindingsJson = "{}"` 走 `DefaultForLang`（SimHei / Arial）→ 在 `EscPos` 打印机上**一律 `ForcedByFont → Image`**（有意安全默认）；只有显式 `{"*":"Builtin"}` + `Single` + `zh-CN` + 无图形且全部字符可 GB18030 才真走 `EscPos`。
- 裁决结果写 `PrintJob.RenderMode` + `RenderModeSource`（审计事实）；补打 `ReRender=false` 沿用原值、`ReRender=true` 重裁；`EscPos` 打印机被降级计入自检 `RENDER_MODE_DOWNGRADED`。
- **EscPos 语义子集**：`ESC @` 初始化 → 每 run `ESC a`（对齐）+ `GS ! n`（13 档）→ GB18030 文本 + 每行 `LF` → 末尾 `ESC d 4` 走纸；`Divider` 用 `"- "` 重复 `Columns/2` 次；表格用半角空格补位到列盒；不支持位图 / 条码 / 多语言 / 双语 / 任意 TTF（已在裁决期拦成 `Image`）。
- **预览（`POST /api/Admin/Print/Preview`）**：与打印共用同一 `LayoutEngine`，V1 固定走 `Image` 位图出 PNG（不写 `PrintJob`、不改任何表），返回 `RenderMode` / `RenderModeSource` / `WidthDots` / `HeightDots` / `Warnings`。

### 16.6 队列与可靠性

**每个执行终端一条独立队列，全部落库。**

`PrintJob` 状态机：

```
Pending ──claim──► Printing ──ok──► Success
   │                   │
   │                   └──fail──► Failed ──retry──► Pending（RetryCount+1）
   │                                     └─超过上限──► DeadLetter（人工补打）
   └──cancel（退单/已重打/超时）──► Cancelled
```

| 机制 | 规则 |
|------|------|
| 幂等键 | 按模板聚合键定（§16.4 拆单）：`ItemSlip` = `IS:{DetailId:N}:{Stage}:{Trigger}`；`ItemSummary` = `IM:{sha1hex16(MergeKey)}:{Stage}:{Trigger}`；`OrderSummary` = `OS:{OrderId:N}:{Stage}:{Trigger}`；测试页 `TEST:{PrinterUid:N}:{yyyyMMddHHmmss}`。唯一索引 `UX_PrintJob_Idempotency (IdempotencyKey, PrintIndex)` 命中即**静默跳过**（同一划单请求重发 / 双击只出一张）。二态门店 `Stage="*"` 进键。同一菜同一阶段同一触发**只自动打一次**；**部分划单只首次自动打印**，后续可手动补打（Q1，补打 `PrintIndex+1`、`ReRender=true` 取当前份数） |
| 投递语义 | **至少一次**（宁可重复不可漏打），重复由"第 N 次打印"标识 + 打印记录核对 |
| 执行端拉取 | `GET /api/Print/Jobs?terminalId=&max=10` 领取任务（**原子 claim**：单条条件 `UPDATE ... WHERE Status='Pending'` 定胜负 + 租约 `LeaseUntil = now + 120s`，超时后台 sweep 15s 内回收；`max` 默认 10、范围 1–20；`BusyKey` 已占用打印机过滤，同打印机串行；`Kds.App` 本地执行器固定 `max=1`（一次一单、空闲 1500ms）） |
| 回执 | `POST /api/Print/Jobs/{jobId}/Result`（`Success` / `Failed` + **任务级 `ErrorCode` 白名单** + `ErrorMessage` ≤500 截断 + 耗时）；对已 `Success` 重复回执幂等（`200 Idempotent:true`），对 `DeadLetter`/`Cancelled` → `409 PRINT_JOB_STATE_INVALID` `Reason=StatusNotPrintable` |
| 重试 | `RetryCount` 累计失败次数（含租约过期回收），上限 **5**；退避按 `UpdatedAt + Backoff(RetryCount) <= now` 判定：`[5s, 15s, 45s, 120s, 300s]`；达上限 → `DeadLetter`（不再重试，人工补打） |
| 串行化 | **同一台打印机同一时刻只允许一个任务**；串行化键 `BusyKey`：`Network` = `NET:{PrinterHost}:{PrinterPort}`（同一 IP 的多条配置共享队列，避免并发写 Socket 乱序）；`Usb`/`Bluetooth` = `DEV:{PrinterUid}` |
| 优先级 | `Priority` 生成时写死：`OnItemCancel` 100 > `OnStageComplete` 80 > `OnRemind` 60 > `OnStageEnter` 50 > `OnOrderDone` 40 > `Test` 10（补打 90）；同级 `CreatedAt ASC, Uid ASC` |
| 断网 | `Network` 机不可用则挂起；**V1 无终端本地队列**：终端离线时本地机（`Usb`/`Bluetooth`）任务滞留 Master `Pending`（自检 `PRINTER_NO_EXECUTOR` / `QUEUE_BACKLOG` 告警），恢复后自动续打；网络恢复后与 Master 按 `JobId` 幂等对账 |
| 不阻塞 | **任务行与划单同写事务落库（仅一次本地 INSERT，零渲染零网络）**，渲染与出单异步；打印失败只在状态机里发生、**绝不回滚划单**（Q2 / 设计 C5；DB 不可用时划单本身也失败，不存在"打印失败回滚划单"） |
| 快照 | 任务生成时冻结渲染内容 + 模板副本 + 语言 + 字体绑定（全部已有语言键原样冻结）；**补打 `ReRender=false` 逐字复制原快照**（不读库不重解析、字节级一致）；`ReRender=true` 才按当前订单/品项/模板重建 |
| 清空队列 | `ClearPrintQueue` 写 `PrinterConfig.QueueClearedAt`（**按打印机记时间点**，设计 C7），**不删任务**；claim 时 `CreatedAt < QueueClearedAt` 的 `Pending` 就地置 `Cancelled` + `ErrorCode=QUEUE_CLEARED`（`CreatedAt == T` 视为不早于清空点照常出单；在途 `Printing` 不受影响、允许完成回执） |
| 备打切换 | 主打印机失败 + 超 60s + 配置了 `FallbackPrinterId` 且备打 `IsEnabled` 可用 → 切备打：`LastPrinterId = FallbackPrinterId`（`PrinterId` 恒为路由目标不动）、`Status` 回 `Pending`，页首注入 `print.banner.fallback`（`{printer}`=备打名）；成功后 `LastPrinterId` 记实际执行者；备打也失败继续重试至 `DeadLetter`；备打成环保存期拒绝（`FallbackCycle`） |
| 分块发送 | `GS v 0` 位图等大字节载荷（10~30KB）**分块发送**（`SuggestedChunkBytes`：`Network→4096`、`Usb→1024`、`Bluetooth→512`），连接 3s / 单块 5s / 整单 30s 三级超时 |
| 保留期 | **60 天**（Q3）：`Success` / `Cancelled` 创建满 60 天由后台清理任务删除（`PrintRetentionService`，每日 03:30 本地 + 启动补跑，分批 ≤500）；`Failed` / `DeadLetter` **不自动删**（人工补打或处置） |
| 主动恢复 | Master 启动时执行同一 sweep（回收 `Printing` 过期租约 + `Failed` 退避到期 → `Pending`）；`Pending` 原样保留（自动继续消费） |

### 16.7 管理端：配置、记录、预览、自检

| 页面 | 内容 |
|------|------|
| **打印机配置** | 新增/编辑打印机（`CONFIG_EDIT`）：`PrinterName`（`Network` = 显示名；**`Usb`/`Bluetooth` = Windows 打印队列名**，标签改「Windows 打印队列名」+ 提示「与『打印机和扫描仪』中的队列名完全一致（大小写不敏感）；测试页可验证」）、型号、`ConnectionType`（`Network` / `Usb` / `Bluetooth`，单选三值，缺省 `Network`，切换时清空另一组字段）、IP+端口（网络，缺省 9100）或执行终端（本地；`Usb`/`Bluetooth` 必填，下拉只列启用终端并显示在线 🟢/🔴 与 ⚠ 未开启本地打印标记，`Network` 置灰）、`PaperWidth`（**58/76/80mm**）、`Encoding`（V1 恒 `GB18030`）、`RenderMode`（`Image` / `EscPos`）、`IsEnabled`、`FallbackPrinterId`（备打，可选，禁自环/成环；**V1 备打限同 `ConnectionType`**，跨类型拒绝 `FallbackConnectionTypeMismatch`）；列表带在线状态 `IsOnline`（网络机 30s TCP 探测 / 本地机取执行终端在线）与待打数 `PendingCount`；**清空队列**（`POST .../ClearQueue` → 写 `QueueClearedAt`，不删任务，返回受影响 `Pending` 数）；**测试页**（`POST .../Test` → 网络机 3s TCP 探测 + 测试任务 `Trigger=Test` + 中文样张立即出单；**本地机 `Reachable=true` 只表示任务已入队**，UI 用返回的 `PrintJobId` 轮询 A10（500ms、≤15s 看结果：`Success` = 已出纸 / `Failed`·`DeadLetter` 展示 `ErrorCode` + `ErrorMessage` / 15s 仍 `Pending` 提示执行终端未领取 / `Printing` 超 90s 提示打印超时））；删除被规则 / 备打引用或有在途任务 → `409 PRINT_CONFIG_IN_USE` |
| **打印规则** | 按（阶段 × 档口）配（`CONFIG_EDIT`）：是否打印、模板、触发时机、执行打印机、份数（V1 只接受 1）；二态门店（`EnableWorkflowState=false`）`Stage` 下拉只出现 `*`（三态门店只出现 `Prep/Cook/Expo`，混用拒绝 `StageModeMismatch`）；`Trigger=None` 时模板/打印机必须为空；软删行占唯一索引 → 撞软删行提示 `RuleAlreadyExistsSoftDeleted:{uid}`（先恢复，V1 不复活）；`(StationId, Stage)` 冲突 `RuleAlreadyExists` |
| **模板管理** | 模板列表（`OrderSummary` / `ItemSummary` / `ItemSlip`，**语言无关、不按语言分份**）+ **模板树编辑**（`BodyJson`，11 节点）+ 变量插入 + **语言模式**（`LangMode` 单/双）+ **主/副语言**（`PrimaryLang` 空=门店 `MainLang`；`Dual` 时 `SecondaryLang` 必填且 ≠ 主语言）+ **副语言排法**（`SecondLine` / `Parenthesis`，表格行自动降级）+ **字体绑定**（每语言一个 `FontId` 下拉 + `"*"` 通配，选项来自 `GET /api/Admin/Print/Fonts`，`Available=false` 灰显「未安装」）+ **实时预览**（`POST /Preview` 出 PNG，与打印共用同一渲染器；预览可临时覆盖语言模式/语言/纸宽）+ 保存响应顶层 `Warnings`（`FontUnavailable:{FontId}`）+ `Version` 每次 +1、每类默认模板互斥 |
| **打印记录（可反查）** | 见下方「打印记录闭环」：列表筛选（时间 / 桌台 `TableCodeSnapshot` / 品项 `ItemNameSnapshot` / 目标打印机 / 实际执行打印机 `LastPrinterId` / 执行终端 / 状态 / `PrintIndex` / 触发）；**详情**（`GET .../Jobs/{jobId}`）含 `ContentSnapshot` 全文、`RenderMode` + `RenderModeSource`、`ErrorCode` / `ErrorMessage` / `ElapsedMs` / `RetryCount`、时间戳（`CreatedAt`/`UpdatedAt`/`CompletedAt`/`LeaseUntil`）与**补打链 `ReprintChain { RootJobId, Jobs[] }`**（一次查询取根+全部后代，禁 N+1）；**完整状态流转时间线 V1.1**（需事件表，Q4） |
| **补打** | 记录行 → 补打（`POST /api/Admin/Print/Jobs/{jobId}/Reprint`，权限 `REPRINT`；请求体 `{ ReRender }` 缺省 false）：`PrintIndex = MAX+1`（同 `IdempotencyKey`）、`SourceJobId = 被补打任务`、`Priority = 90`；`ReRender=false` 逐字复制原快照（字节级一致），`ReRender=true` 用当前数据 + 模板重建并重裁渲染模式；仅终态 `Success/Failed/DeadLetter/Cancelled` 可补打（`Pending/Printing` → `409 PRINT_JOB_STATE_INVALID` `Reason=StatusNotPrintable`）；屏端补打另有 `POST /api/Terminal/{terminalId}/Print/Reprint`（`EnableReprint=1`，`deviceKey` 鉴权，不经管理端会话） |
| **自检（14 项）** | `GET /api/Admin/Print/SelfCheck` 逐实例条目复用统一结果模型 `{ Code, Level, Category:"Printing", Message, Refs[], DetailTotal, Truncated }`（`Success(Item)` 信封，含 `CheckedAt` / `DurationMs` / `Scale` / `Summary{Errors,Warnings,Infos,ByCode[]}`，每 Code ≤ 50 条，`?probe=false` 跳过网络探测；契约见 08 §10.5.7 A12），见下方「自检项」表；含 `TEMPLATE_RENDER_FAIL` 用默认样例实跑渲染、`SECONDARY_LANG_MISSING` 近 24h 快照 `Warnings` 计数 |

**打印记录闭环（`PrintJob` 即记录，可反查）**

> `PrintJob` 表同时承担「执行队列」与「打印记录」两个职责——**入队即落记录，全程状态可反查**。

| 环节 | 规则 |
|------|------|
| **入队落记录** | 与划单同事务生成 `PrintJob` 时写入：内容快照 `ContentSnapshot`、目标打印机 `PrinterId`、触发来源（`DetailId` + `Stage` + `Trigger`）、`PrintIndex`、`RenderMode` + `RenderModeSource`、`TableId` / `TableCodeSnapshot` / `ItemNameSnapshot`、`CreatedAt` |
| **状态多次更新** | 状态机：`Pending` → `Printing` → `Success` / `Failed` / `DeadLetter` / `Cancelled`；每次状态变更更新 `RetryCount`（原 `PrintCount` 并入，不重复造列）、`LastPrinterId`（实际执行打印机）、`ErrorCode`、`ElapsedMs`、`CompletedAt`（原 `FinishedAt` 并入）、`LeaseUntil`、`UpdatedAt` |
| **主动恢复** | Master 启动时执行同一 sweep：回收 `Printing` 过期租约、`Failed` 退避到期 → `Pending`；`Pending` 原样继续消费，兜住打印中断 |
| **补打可溯源** | 补打生成新 `PrintJob`（同 `IdempotencyKey` 下 `PrintIndex = MAX+1`），`ReRender=false` 沿用原 `ContentSnapshot`（**不重新渲染**，字节级一致），`ReRender=true` 按当前数据/模板重渲；新旧记录通过 `SourceJobId` 关联，详情 `ReprintChain` 给根 + 全部后代（父任务过期被清时容错：`RootJobId` 取链上最早存在者） |
| **保留期** | 打印记录保留期 **60 天**（Q3）：`Success` / `Cancelled` 60 天后清理，`Failed` / `DeadLetter` 保留至人工处置（不自动删） |
| **反查入口** | 列表按 时间 / 桌号 / 品项 / 目标打印机 / 实际执行打印机 / 执行终端 / 状态 / `PrintIndex` / 触发 筛选；详情含内容快照、错误信息、耗时、时间戳字段（`CreatedAt`/`UpdatedAt`/`CompletedAt`/`LeaseUntil`）、补打链；**完整状态流转时间线列为 V1.1**（需事件表，与「复用 4 表」约束冲突，Q4） |

**模板自定义编辑器（V1.1）**

> 参考老系统 `Setup/Print` 可视化设计器，但**砍掉自由拖拽**，收窄为「固定骨架 + 字段/样式自定义」。

- **固定骨架**：3 类票样 = 3 个固定模板，结构写死（票样①三列 / ②四列 / ③大字跟盘单），用户不改结构
- **可改的**：字段显隐、字号、对齐、是否打印做法、折行排法（`OwnLine` / `Column` / `Inline`）、静态文本的语言包 key 绑定
- **布局简化**：字段选择（勾选）→ 预览（软字体位图，所见即所得）→ 属性面板
- **行宽超限实时校验**：对应 §16.4.2 折行判定，超限红字阻断保存
- **语言切换**：编辑器顶部语言 tab，切换只改预览解析语言；**加语言不进编辑器**（走语言包，§16.5 方案 C）
- **不做**：自由拖拽、分组/表格元素、字段使用统计、导入导出（后两项视需求进 V2）

**自检项（与 §2.11 路由自检同级，建议同一"健康检查"页）**

| 检查项 | 严重度 | 触发 / 后果 |
|--------|:------:|------|
| `PRINTER_UNREACHABLE` 打印机 TCP 不通 | 高 | 启用网络机近 60s 无成功探测；出不了单 |
| `PRINTER_NO_EXECUTOR` 本地机未指定执行终端 / 终端不存在 / 终端停用 / **终端未开本地打印（`EnablePrint=false`）** / 离线（SignalR） | 高 | 该机位不出单；文案按失败原因区分（未指定 / 已停用 / 未开启本地打印 / 离线） |
| `RULE_WITHOUT_PRINTER` 档口开了打印但无可用打印机 | 高 | 静默不出单 |
| `RULE_WITHOUT_TEMPLATE` 启用规则缺模板 | 高 | 静默不出单 |
| `TEMPLATE_RENDER_FAIL` 模板渲染异常 | 高 | 用默认样例实跑渲染失败；打空白/报错 |
| `TEMPLATE_NODE_UNSUPPORTED` 模板含 V1 未实现节点（`Barcode`/`Qr`） | 高 | 存量数据校验告警 |
| `FONT_MISSING` 模板绑定字体本机缺失（`Available=false`） | 高 | 运行期已回退 Noto；管理端补字体文件或改绑定 |
| `FONT_LANG_UNSUPPORTED` 历史绑定字族不覆盖语言（如 zh-TW 绑 SC 字体） | 中 | 改绑定为正确字族（zh-TW → NotoSansTC） |
| `RENDER_MODE_DOWNGRADED` `EscPos` 打印机近 24h 有任务被强制 `Image`（`RenderModeSource != Printer`） | 中 | 接受降级或改打印机为 `Image` |
| `ENCODING_MISMATCH` 中文进 UTF-8 模式（`Encoding != GB18030`） | 中 | 乱码 |
| `QUEUE_BACKLOG` 任一打印机 `Pending > 50` | 中 | 出单延迟 |
| `DEAD_LETTER` 存在终态失败任务 | 中 | 需人工补打 |
| `SECONDARY_LANG_MISSING` 近 24h 任务快照 `Warnings` 含 `SecondaryMissing` | 低 | 副语言缺译（已抑制副行，不重复不出空括号） |
| **`EXECUTOR_WITHOUT_PRINTER`** 屏幕已开启本地打印（`IsEnabled && EnablePrint`）但没有任何启用的 `Usb/Bluetooth` 打印机以它为执行终端 | 低 | 屏幕白占本地打印配置；管理端终端打印分区显示 ⚠「未绑定任何本地打印机」 |

> 共 **14 项**（v7.16 由 7 项扩至 13 项：补 `RULE_WITHOUT_TEMPLATE`、`TEMPLATE_NODE_UNSUPPORTED`、`FONT_MISSING`、`FONT_LANG_UNSUPPORTED`、`RENDER_MODE_DOWNGRADED`、`SECONDARY_LANG_MISSING`；v7.17 TerminalDirect 新增 `EXECUTOR_WITHOUT_PRINTER`(低)，`PRINTER_NO_EXECUTOR` 判据补 `EnablePrint`）。统一结果模型 `{ Code, Level, Category:"Printing", Message, Refs[], DetailTotal, Truncated }`（`Refs[].Kind` ∈ `Printer` / `Rule` / `Template` / `Job` / `Terminal`），并入 §11.7.4 健康检查统一出口；`GET /api/Admin/Print/SelfCheck` 输出全部 14 项。

### 16.8 配置项（落在 `TerminalConfig` / `Station` / 新表）

| 配置 | 位置 | 说明 |
|------|------|------|
| `EnablePrint` | `TerminalConfig` | 该终端**是否允许本地执行打印任务**：只有 `Kds.App` 作业屏壳（WPF+WebView2）是唯一本地执行形态，**纯浏览器终端恒为 false**（不能驱 USB/蓝牙，只能出网络机经 Master）；缺省 `false`，由 `PUT /api/Admin/terminals/{uid}/Print` 窄写；E1 门禁：未开 → `403 TERMINAL_NOT_ALLOWED Reason=EnablePrintDisabled` |
| `EnableReprint` | `TerminalConfig` | 是否允许在该屏**补打**（综合屏默认 false；只门禁 E4，与 `EnablePrint` 独立；由 `PUT /api/Admin/terminals/{uid}/Print` 窄写） |
| `PrintTrigger` / `PrintTemplateId` | `PrintRule`（按阶段×档口） | 打不打、用哪个模板 |
| `PrinterId` | `PrintRule` | 该规则由哪台打印机执行（`Trigger != None && IsEnabled` 时必填） |
| `PrintRule.Stage` | `PrintRule` | `Prep`/`Cook`/`Expo`（三态门店）或 `*`（二态门店 `EnableWorkflowState=false`，匹配 `Stage=NULL` 的划单；混用拒绝 `StageModeMismatch`） |
| `FallbackPrinterId` / `QueueClearedAt` | `PrinterConfig` | 备打打印机 / 清空队列时间点（按打印机；§16.6）；**V1 备打限同 `ConnectionType`**（本地↔本地、网络↔网络；跨类型 A2 拒绝 `FallbackConnectionTypeMismatch`，D15） |
| `PrinterConfig.PrinterName` | `PrinterConfig` | 打印机名称；**`Usb`/`Bluetooth` 本地机 = Windows 打印队列名**（不另设列；执行器直接用 E1 返回的 `PrinterName` 作为队列名） |
| `PaperWidth` | `PrinterConfig` | `Mm58` / `Mm76` / `Mm80`（v7.16 补 76mm） |
| `RenderMode` | `PrinterConfig` | `Image`（默认）/ `EscPos`；生效值由任务生成时裁决写 `PrintJob.RenderMode` |
| **`FontBindingsJson`** | `PrintTemplate` | **字体按语言绑定**（JSON：`{"zh-CN":"SimHei","zh-TW":"NotoSansTC","en-US":"Arial"}`，`"*"` 通配；缺省 `{}` 走 `DefaultForLang`：zh-CN SimHei / en-US Arial / zh-TW NotoSansTC） |
| **`LangMode`** | `PrintTemplate` | 单/双语：`Single`（默认）/ `Dual` |
| **`PrimaryLang`** | `PrintTemplate` | 主语言；空 ⇒ `StoreConfig.MainLang` |
| **`SecondaryLang`** | `PrintTemplate` | 副语言；`Dual` 时显式必填且 ≠ 生效主语言 |
| **`DualLayout`** | `PrintTemplate` | 副语言排法：`SecondLine`（默认）/ `Parenthesis`（表格节点自动降级 `SecondLine`） |
| `PrintPriority` | `TerminalConfig` | 同档口多台本地机时的执行优先级（0–100，缺省 0）；**仅规则未绑定打印机时生效**，平手按 `ExecutorTerminalId` 升序（再按打印机 `Uid`）；由 `PUT /api/Admin/terminals/{uid}/Print` 窄写 |

### 16.9 边界与风险

| 风险 | 缓解 |
|------|------|
| 与 POS 下单小票重复 | 定位收窄（只做完成单 / 退菜单 / 催菜单），实施前确认门店现有打单流程 |
| 打印机型号碎片化 | **V1 锁定 ESC/POS over TCP 9100 + 指定热敏型号清单**；非清单型号不承诺 |
| 纯浏览器终端不能驱 USB/蓝牙 | 该机位装 `Kds.App` 作业屏壳（本地打印唯一形态），或改网络机经 Master；Win7 只能 Edge 109 → 只能网络机 |
| 本地机「在线」≠ 队列存在 | `IsOnline` 对本地机只表示执行终端在线（SignalR）；缓解：测试页轮询 A10 看 `Success`/`Failed` + 任务记录 + 自检 `PRINTER_NO_EXECUTOR` |
| Windows 打印队列 RAW 的异步语义 | `WritePrinter` 返回 ≠ 已出纸；缓解：等作业完成（轮询 spooler 状态位映射 `PAPER_OUT`/`PRINTER_OFFLINE`/`IO_ERROR`）+ 单笔预算 + 超时 `WRITE_TIMEOUT` |
| 终端中断可能重出一张 | at-least-once 语义；缓解：`RetryCount` / `PrintIndex` 在任务记录可辨 + 补打链 + 自检告警 |
| 中文乱码 | 强制 `GB18030`；模板自检做"中文样张"试打 |
| 西文扩展字符 | `€` 等符号部分机型需 `ESC t n` 切 codepage 或特殊字节映射；编码探测不盲用默认，按机型确认 |
| 重复出单（以为加菜） | 幂等键 + "第 N 次打印" + 打印记录可查 |
| 漏打（菜没单跟盘） | 至少一次投递 + 屏幕告警 + 补打入口 + `DEAD_LETTER` 每日巡检 |
| 打印拖慢出餐 | 异步队列、不阻塞划单；打印失败不回滚 |

### 16.10 版本切分建议

| 版本 | 范围 | 估时 |
|------|------|------|
| **V1 最小** | 网络打印机（TCP 9100，Master 直出）+ `OnStageComplete` + 单菜/多菜两模板 + `Bitmap` 软字体渲染 + 记录/补打/自检 + 预览 + **TerminalDirect：`Kds.App` 作业屏壳本地 USB / 蓝牙打印**（Windows 打印队列 RAW，含 `EnablePrint`/`EnableReprint`/`PrintPriority` 配置、测试页轮询 A10、自检 14 项） | 8~11 人日 |
| V1.1 | **模板自定义编辑器（简化版：固定骨架 + 字段/样式，多语言走语言包 key）** + `EscPos` 原生指令模式（速度优化） | +10~14 人日 |
| V2 | 份数/双联、标签打印（TSPL）、模板导入/导出 | +8~12 人日 |

> **建议**：V1 = **网络机（MasterDirect）+ 本地 USB/蓝牙（TerminalDirect，`Kds.App` 壳）** + 软字体渲染（Bitmap）——同时解决"多语言不乱码"和"门店个性化排版"；本地机只在装有 `Kds.App` 作业屏壳的机位启用，纯浏览器机位仍走网络机。

---

