# 打印子系统架构方案（软字体渲染器 + 模板树 + 字体按语言绑定 + 单语/双语可配）

> **卡**：t_6b09eae0（architect 架构方案卡）· **基线**：`f6ee144`（分支 `wt/t_6b09eae0`）
> **产出**：本文件。**本卡只出方案 + 契约**，不改 `src/`、`docs/Prd/`、`schema/`、DDL、`docs/ProtoType/`、语言包 json；实施由 PM 拆卡后按本文执行。
> **输入真值顺序**（冲突时按此裁决）：用户新增需求（卡面「背景」：① 模板选字体、按语言绑定；② 单语/双语可配、默认单语）→ 本方案 §2 决策 → PRD v7.15 §16（`KDS-12-打印子系统.md`）+ v7.0 定稿 → 现有 4 表 DDL / 实体 → 现有代码。
> **代码现状**：`src/Kds.Printing/` 尚未建立；4 张表（`PrinterConfig` / `PrintRule` / `PrintTemplate` / `PrintJob`）的 DDL + EF 实体 + Configuration 已建，API 端点（`/api/Print/*`、`/api/Admin/Print/*`）未实现。`Kds.Core` 已有 `PrintTaskHint` 占位与端口 `IPrintTaskSink`（`core-engine-design.md` §2.6 / §6.3）。
> **范围**：V1 = 网络打印机（TCP 9100，Master 直出）+ `Image` 软字体位图渲染 + 三类模板 + 单/双语 + 字体按语言绑定 + 队列/重试/备打/补打/自检 + 模板预览；`EscPos` 语义子集同时给出（仅单语 + 内置字库）。USB/蓝牙本地代理按 PRD §16.10 留 V1.1，但**端点与队列归属键 V1 一次做全**（`ExecutorTerminalId` 语义已进契约）。
> **范围更新（2026-12-29 / t_4d2691e0）**：**USB / 蓝牙本地打印已提前进 V1**，由 `Kds.App` 作业屏壳（WPF+WebView2）内的**打印执行器**承担（TerminalDirect，本地送字节 = Windows 打印队列 RAW）；E1–E4 与队列语义零改动。设计、契约、UI 口径、文档清单与边界用例见 **`docs/Design/terminal-direct-printing.md`**；本文「留 V1.1」的表述与该文档冲突时以该文档为准。

---

## 0. 方案摘要

1. **渲染器选 `SkiaSharp` 3.x（MIT，仅引 `SkiaSharp.NativeAssets.Win32` x64）**：纯托管 API + 自带 CPU 光栅与字形整形，不碰 Windows GDI、不引浏览器内核；字体不随安装包分发——`FontCatalog` 是**编译期常量清单**（宋体/黑体/微软雅黑/隶书/Arial/Times New Roman），从 `%WINDIR%\Fonts` 或门店目录 `%ProgramData%\Kds\fonts\` 加载 TTF/TTC，随包只带 OFL 开源兜底（Noto Sans SC / TC / Latin）。两条硬约定写死：**同物理行多字号底边（baseline）对齐**、**所有宽度 `Round3` 收敛后再比较**。
2. **模板 = 模板树 JSON，存 `PrintTemplate.BodyJson`**（`BodyHtml` 更名，`Lang` 列**删除**——模板语言无关，对齐 PRD §16.5 方案 C）。节点集封闭 11 种（`Column/Row/Text/Var/Divider/Spacer/Repeat/TableHeader/TableRow/TasteLine/ItemNameBlock`）；13 档字号 ↔ `WidthFactor/HeightFactor` ↔ 位图字高 `24 × hFactor` dots ↔ EscPos `GS ! n` 一张表；折行**统一在 dots 里算**（`1 GBK 半角列 = 12 dots`，58/76/80mm = 384/480/576 dots = 32/40/48 列），复用 §16.4.2 列宽基线表。
3. **字体按语言绑定 = `PrintTemplate.FontBindingsJson`**（`{"zh-CN":"SimHei","zh-TW":"NotoSansTC","en-US":"Arial"}`，`"*"` 可作通配）；**一次渲染中每个字符单独选字**：先试该语言绑定字体，缺字形沿 `Fallback` 链（绑定字体 → 模板兜底 → 随包 Noto）逐字回退。**zh-TW 禁绑 SC 字体**（§11.6），保存时校验 `FONT_LANG_UNSUPPORTED`。
4. **模板语言无关（PRD §16.5 方案 C）：模板只留类型 `LangMode`（`Single` 默认 / `Dual`）+ `DualLayout`（`SecondLine` 默认 / `Parenthesis`），不带具体语言；具体语言在打印机绑定层（`PrintRule`）选——单语模板绑 1 个（`PrimaryLang`，默认 `StoreConfig.MainLang` 门店后厨语言），双语模板绑主+副 2 个（`PrimaryLang` + `SecondaryLang`）**；**双语 = 主语言大字号 + 副语言小字号（主字号 × 0.75，Image 模式；18/36/54 dots）**，二套字体各自渲染各自文字；菜名/桌台/档口/做法走 `LocalizedText`（已存，不新增数据）；**副语言缺译或与主语言文本相同 → 抑制副语言行**（不重复、不留空行，记 `Warnings`）。
5. **双输出模式裁决单点在「任务生成时」**：`PrintJob.RenderMode` 存**生效值**、`RenderModeSource` 存裁决原因。**EscPos 生效条件写死**：打印机 `RenderMode=EscPos` ∧ 模板字体绑定全为 `Builtin` ∧ 模板 `LangMode=Single` ∧ 生效主语言（`PrintRule.PrimaryLang ?? StoreConfig.MainLang`）=`zh-CN` ∧ 无图形/条码节点 ∧ 全部字符可 GB18030 编码；任一不满足 → **强制 `Image`**（隶书/雅黑/宋体/黑体/Arial 等 Windows 字体、双语、多语言**一律位图**）。执行端不决策，只搬字节。
6. **完整链路**：划单（`StageComplete` / `StageCompleteBatch` / 离线 `ReportAction`）→ Core 产出 `PrintTaskHint[]` → `IPrintTaskSink.EnqueueAsync` **在划单写事务内**完成「路由 → 拆单/聚合 → 裁剪语义数据 → 冻结 `ContentSnapshot` → 幂等 INSERT `PrintJob`」→ 事务外异步「渲染 → 分块发送 → 回执」。渲染**只在 Master**；终端执行端新增 `GET /api/Print/Jobs/{jobId}/Payload` 取字节流。补打 `SourceJobId` 溯源 + `PrintIndex+1`；`Success/Cancelled` 保留 **60 天**。

---

## 1. 口径冲突与缺口盘点（本方案一次收口）

> 这 10 条是实施时**必定踩到**的既有文档不一致/缺口，先裁决，PM 按 §12 建文档卡落 PRD。

| # | 现状（出处） | 冲突 / 缺口 | 本方案裁决 |
|---|---|---|---|
| C1 | 07 §9.19：`PrintTemplate` 有 `Lang`（"适用语言，多语言模板各自一份"）+ `BodyHtml`（"受限 HTML/CSS"） | PRD §16.5 方案 C 定「模板语言无关、3 份、不按语言分份」；模板树不是 HTML | **删 `Lang` 列**；`BodyHtml` **更名 `BodyJson`**（存模板树 JSON）；索引 `IX_PrintTemplate_Kind (StoreId, TemplateKind)` 重建；新增过滤唯一索引 `UX_PrintTemplate_Default` |
| C2 | 07 §9.17：`PrinterConfig.PaperWidth` 值域 `Mm58 / Mm80`；无 `FallbackPrinterId` | PRD §16.5 补了 76mm；§16.7 有备打 `FallbackPrinterId` | `PaperWidth` 值域扩 **`Mm58 / Mm76 / Mm80`**（只增不改）；加列 `FallbackPrinterId` |
| C3 | 07 §9.20：`PrintJob` 无 `SourceJobId` / `LastPrinterId` / `ErrorCode` / 耗时；PRD §16.7 写「每次状态变更更新 `PrintCount`/`LastPrinterId`/`ErrorCode`/`FinishedAt`」 | 补打溯源表结构缺席；字段命名三处不一致 | 加列 `SourceJobId` / `LastPrinterId` / `ErrorCode` / `ElapsedMs` / `RenderModeSource` / `TableId` / `TableCodeSnapshot` / `ItemNameSnapshot`；`PrintCount` **并入既有 `RetryCount`**（不重复造列）；`FinishedAt` **并入 `CompletedAt`** |
| C4 | 07 §9.20 清理策略：`Success` 30 天 / `DeadLetter` 90 天 | PRD §16.7 + 卡面约束：**保留期 60 天**，`Failed/DeadLetter` 人工处置不自动删 | 以 **60 天** 为准：`Success`/`Cancelled` 创建满 60 天清理；`Failed`/`DeadLetter` 不自动删（PM 改 07 §9.20） |
| C5 | PRD §16.6「划单事务提交后**异步**生成任务」 vs 幂等键唯一索引 + 「划了必有一张单」 | 提交后到入队前 Master 崩溃 → 划单已生效但 PrintJob 永不存在（主动恢复只捞已有行） | **PrintJob 行与划单同写事务落库**（仅一次本地 INSERT，无渲染/无网络），渲染与发送异步；插入失败 = DB 不可用（划单本身也失败），**不存在"打印失败回滚划单"**（§未决 Q2 请 PM 改 12 号一句话） |
| C6 | `PrintRule.Stage` NOT NULL 枚举 `Prep/Cook/Expo`；二态门店（`EnableWorkflowState=false`）划单 `Stage=null`（08 §10.5.3） | 二态门店无法命中路由 | `PrintRule.Stage` 值域扩 **`*`**（仅二态门店使用，匹配 `Stage=null` 的划单）；唯一索引 `UX_PrintRule_Station_Stage` 不变 |
| C7 | `ClearPrintQueue` 记时间点（§16.6）无字段承载；约束「复用 4 表」 | 无落点 | 加 `PrinterConfig.QueueClearedAt`（**按打印机**记时间点，不动 `StoreConfig`、不建表） |
| C8 | `PrintJob` 详情要求「状态流转时间线」（§16.7） | 复用 4 表无法存历史事件 | V1 详情给 `CreatedAt/UpdatedAt/CompletedAt/LeaseUntil/RetryCount/ErrorCode` 时间戳 + 补打链；**完整时间线 V1.1**（需事件表，已列 §未决 Q4） |
| C9 | PRD §16.5 变量表有 `{{BarcodePosOrderNo}}` / `{{QrDetailId}}`；卡面范围未提条码 | V1 是否做条码 | **V1 不实现条码/二维码节点**（模板校验拒绝 `TemplateNodeUnsupported:Barcode/Qr`，见 Q5） |
| C10 | `PrintJob.PrinterId` NOT NULL，而 §16.3 说「无可用打印机 → 任务保持 Pending + 屏幕告警」 | 无打印机时没有可引用的 `PrinterId` | **保存 `PrintRule` 时校验**：`IsEnabled && Trigger != None` 必须 `TemplateId` + `PrinterId` 非空；运行时若历史行 `PrinterId` 为空 → 自动选（§16.3 去重规则）；仍选不到 → **不生成本次 PrintJob**，自检 `RULE_WITHOUT_PRINTER`（高）+ 管理端告警 |

---

## 2. 关键决策总表

| # | 决策 | 选型 | 为什么不选另一个 |
|---|---|---|---|
| **D1** | 位图渲染库 | **SkiaSharp 3.x**（MIT；仅 `SkiaSharp.NativeAssets.Win32` x64；版本锁死在 csproj，不浮动） | ① `System.Drawing.Common`（GDI+）——PRD §16 明令「不走 Windows GDI」，且 .NET 7+ 非 Windows 抛 `PlatformNotSupportedException`，字体验证/缩放受 GDI 影响不可控 → 否决；② `SixLabors.ImageSharp + SixLabors.Fonts`——**ImageSharp 为 Six Labors Split License（商用需付费授权）**，餐饮商业产品不接受该风险，且 Fonts 整形/回退能力弱于 Skia → 否决；③ FreeType P/Invoke（SharpFont/FreeTypeSharp）——要自己写整形、字形缓存、位图化，工期与缺陷面都不划算 → 否决；④ 无头浏览器 / HTML——PRD v7.0 已否决（重依赖）→ 不复议。Skia 的取舍：原生包 ~15 MB（随 Master 分发，一次性），换来确定性的字距度量、逐字 fallback（`SKTypeface` 按字符取字形）、CJK 混排能力 |
| **D2** | 字体来源与授权 | **不随包分发 Windows 字体**。`FontCatalog` 编译期常量表（见 §5.1）：`Builtin`（打印机内置字库，仅 EscPos）+ `SimSun/SimHei/MicrosoftYaHei/LiSu/KaiTi/Arial/TimesNewRoman`（系统字体探测 `%WINDIR%\Fonts\`，或门店自备放到 `%ProgramData%\Kds\fonts\`）+ `NotoSansSC/NotoSansTC/NotoSansLatin`（**随包**，SIL OFL 可再分发） | 把 `simsun.ttc/msyh.ttc/SIMLI.TTF` 打进安装包 = 违反微软字体授权；门店自备商用字体（如方正隶书）也有授权问题。所以：只**按路径加载**系统/门店文件；文件缺失 → 自检 `FONT_MISSING` + 自动回退含该语言字形的随包 Noto（**永远能出单、永远有字形**） |
| **D3** | 模板存储形态 | `PrintTemplate.BodyJson` = 模板树 JSON（§4.2，封闭节点集 11 种）；`Lang` 列删除；`TemplateKind` 仍 3 值；种子 3 条默认模板（`IsDefault=1`） | 保留 `BodyHtml` 名字存 JSON 是撒谎字段名，实现者必踩；保留 `Lang` 列会让"模板语言无关"被误读成"按语言分份"（PRD §16.5 已否）。是**列更名 + 删列**的最小迁移 |
| **D4** | 字体按语言绑定 | **`PrintTemplate.FontBindingsJson`**（模板级）：`{"zh-CN":"SimHei","zh-TW":"NotoSansTC","en-US":"Arial"}`；缺省 `{}` ⇒ 各语言取 `FontCatalog.DefaultForLang(lang)`；`"*"` 键可作所有语言通配（显式语言键优先于 `"*"`）；**不建新表**（约束：复用 4 表） | ① 门店级 `StoreConfig` 字体配置——用户需求是「**模板**支持选字体」，不同票样可以不同字体（跟盘单隶书、汇总单黑体）→ 否决；② 建 `FontCatalog` 表——字体清单是**代码内建的封闭集合**（每个 FontId 必须对应一个受支持的文件/字形覆盖声明），进库就要处理"管理员乱填一个不存在的 FontId"→ 否决（门店自备字体走 `%ProgramData%\Kds\fonts\` 约定文件名/别名，仍由 Catalog 声明） |
| **D5** | 单语/双语类型与语言落点 | **模板语言无关（PRD §16.5 方案 C）**：模板只留**类型** `LangMode`（`Single` 默认 / `Dual`）+ `DualLayout`（`SecondLine` 默认 / `Parenthesis`），**不带具体语言**；具体语言在**打印机绑定层 `PrintRule`** 选：`PrimaryLang`（可空 ⇒ `StoreConfig.MainLang`）、`SecondaryLang`（`LangMode=Dual` 必填且 ≠ `PrimaryLang`） | 用户拍板（v7.16）：模板不带语言属性，**打印机绑模板时选语言**（单语模板绑 1 个、双语模板绑主+副 2 个）；多语 = 双语。语言放模板会让「模板语言无关」落空——同一套双语模板结构无法复用于不同语言组合（中英 / 中繁得改模板）；`PrintRule` 本就是「模板 + 打印机」的绑定层（`TemplateId` + `PrinterId`），语言随绑定选正是其语义 |
| **D6** | 副语言字号 | **`DualSecondaryScale = 0.75`**，作用于主文本字号：`SecFontPx = Round(24 × hFactor × 0.75)`（size 0→18、size 1/3→36、size 6→54 dots）。**13 档枚举不变**，副语言不是新档位而是派生缩放；主 1× 时副语言 ≠ 主（仍小一圈） | 用 13 档枚举做"小字号"做不到——最小档 0 就是主文本字号，无非把它降到 0.75×；EscPos 本来就不支持双语（D7），无需借内置 Font B。精度写死到整数 dots，避免半像素模糊 |
| **D7** | 双输出模式裁决点 | **任务生成时单点裁决**（`PrintJobFactory`）→ `PrintJob.RenderMode`（生效值）+ `PrintJob.RenderModeSource`（`Printer`/`ForcedByFont`/`ForcedByLang`/`ForcedByEncoding`/`ForcedByGraphics`）；**执行端与渲染器不再判断** | 放执行端 = 两处判据漂移、漏改一处就打出乱码；写进 `PrintJob` 后是**审计事实**：补打沿用同值（除非 `ReRender=true` 重裁），自检可聚合 `RENDER_MODE_DOWNGRADED` |
| **D8** | 渲染在哪执行 | **只在 Master**（`src/Kds.Printing`）；终端执行端只搬字节（`GET /api/Print/Jobs/{jobId}/Payload` 取已渲染字节流 → 写端口 → 回执） | ① 终端放一份 SkiaSharp = 多端版本/字体不一致，且 Worker「只跑 UI、不碰数据库」红线（AGENTS.md 架构要点）；② WebView 端更做不到；③ 字节流 ≤ 30 KB，LAN 传输可忽略。MasterDirect（网络机）在 Master 进程内直接渲染+发送，不走 HTTP |
| **D9** | 队列清空时间点 | `PrinterConfig.QueueClearedAt`（按打印机）；claim 时 `CreatedAt < QueueClearedAt` 的 Pending 任务**不删**，就地置 `Cancelled` + `ErrorCode=QUEUE_CLEARED` | 不直接删队列（§16.6：避免与在途任务竞态）；放 `PrinterConfig` 而非 `StoreConfig` 是"清哪台机"的产品语义（一台堵了清它，不是清全店） |
| **D10** | 入队时机 | **同写事务 INSERT**（D5/C5）：`IPrintTaskSink.EnqueueAsync` 在 `IUnitOfWork` 事务内调用；只做内存路由 + 一次批量读 + INSERT，**零渲染零网络** | 提交后异步入队有崩溃丢单窗口；且"入队"与"渲染/出纸"分离后，**打印失败只在状态机里发生，永远不回滚划单**（§16.6 的"不阻塞/不回滚"承诺逐条成立） |
| **D11** | 划单触发的数据结构 | Core 产出 `PrintTaskHint`（§9.3，`Kind: Print|Cancel`）；路由/模板聚合/快照全部在 Infrastructure 的 `PrintJobFactory`（**Core 不知道模板与打印机**） | Core 保持「零 IO、不读配置」（core-engine-design E1）；把 PrintRule/PrintTemplate 判断塞进 Core 会破坏分层 |
| **D12** | 补打 | `POST /api/Admin/Print/Jobs/{jobId}/Reprint`（权限 `REPRINT`）+ 屏端 `POST /api/Terminal/{terminalId}/Print/Reprint`（`EnableReprint=1`）；默认 `ReRender=false` ⇒ **复制原 `ContentSnapshot`** 重新渲染（字节级一致）；`ReRender=true` ⇒ 用当前数据 + 当前模板新建快照；新任务 `PrintIndex = MAX(PrintIndex)+1`、`SourceJobId = 被补打任务 Uid` | 补打不重算 = 与已跟盘那张一致（PRD §11.4 ② 凭证层固定）；`ReRender` 给"品项改名后要打新的"一个显式出口，不默默改行为 |
| **D13** | 打印记录保留 | `Success` / `Cancelled`：`CreatedAt` 满 **60 天** 由后台清理任务删除；`Failed` / `DeadLetter`：**不自动删**，人工补打或处置 | 卡面约束 + §16.7；与 07 §9.20 的 30/90 天冲突按 C4 裁决 |
| **D14** | 凭据 | 打印子系统**无账号口令字段**（V1 打印机仅 TCP 9100/本地端口，不支持带认证网关）；`PrinterHost`/`PrinterPort` 是网络地址不是凭据；回执/快照/日志不写 POS `ApiKey`、不写 `DeviceKey` | 约束「不落明文凭据」；若未来支持凭证网关，凭据只进 OS 凭据存储，不进 `PrinterConfig` / `ContentSnapshot` |

---

## 3. 软字体渲染器

### 3.1 组件与数据流

```
ContentSnapshot(JSON) ──► SnapshotReader ──► ResolvedDocument { Page, Lang, Fonts, Meta, Items, Totals }
                                              │
   PrintTemplate.BodyJson ──► TemplateParser ─► TemplateTree（校验：节点/变量/字号）
                                              ▼
               FontCatalog/FontResolver ──► LayoutEngine（dots 坐标；折行/对齐/底边对齐）
                                              │
              ┌───────────────────────────────┴────────────────────────────┐
              ▼ RenderMode=Image                                           ▼ RenderMode=EscPos
        BitmapRenderer：SKBitmap(Gray8, w×h) → 1bpp 打包（MSB first, 1=黑点）   EscPosRenderer：语义块 → ESC/POS 指令字节
              │  → GsV0Encoder：分带（≤256 行/带）生成 `GS v 0` 指令流            │  GB18030 编码
              └───────────────────────────────┬────────────────────────────┘
                                              ▼
                               PrintPayload { ContentType, WidthDots, TotalRows, SuggestedChunkBytes, Bytes }
                                              ▼
                    MasterDirect：Tcp9100Sender → 打印机        TerminalDirect：GET /Payload → 终端写端口
```

**工程落点**：`src/Kds.Printing/`（PRD §15/13 已规划的项目名，**目前目录不存在，由实现卡新建**），引用 `Kds.Core` + `SkiaSharp`；`Kds.Api` 引用 `Kds.Printing`。建议文件划分（coder 可调整命名，但职责不得合并）：

| 文件/类 | 职责 |
|---|---|
| `Fonts/FontCatalog.cs` | 编译期字体常量表 + 默认绑定 + 语言覆盖声明（§5.1） |
| `Fonts/FontResolver.cs` | 解析字体路径（系统/门店/随包）、TTC 索引、`SKTypeface` 缓存（进程级只读 `ConcurrentDictionary<FontId, SKTypeface>`）、逐字回退链 |
| `Templates/TemplateParser.cs` | `BodyJson` → `TemplateTree`；节点/变量/字号/条码拒绝校验；`TemplateValidationError` 列表 |
| `Layout/TextWidthMeasurer.cs` | `Measure(text, runStyle)`（单位 dots，`Round3`）；字符宽度：Image 用 Skia 前进宽度，EscPos 用 GBK 列宽×12 |
| `Layout/LineBreaker.cs` | 折行（§3.7）：预算比较、英文词不拆、避头尾、续行缩进、不截断 |
| `Layout/LayoutEngine.cs` | 遍历模板树产出 `LayoutPage { Rows[] { Runs[] {Text, FontId, FontPx, ScaleX, X, BaselineY, …} } }`；**底边对齐在 Row 级统一算 baseline** |
| `Rendering/BitmapRenderer.cs` | `LayoutPage` → `SKBitmap`（Gray8，抗锯齿灰度）→ Floyd–Steinberg → 1bpp |
| `Rendering/GsV0Encoder.cs` | 1bpp → `GS v 0` 分带字节流（`1D 76 30 00 xL xH yL yH data`） |
| `Rendering/EscPosRenderer.cs` | 模板树语义子集 → 指令字节（§7.3） |
| `Snapshot/SnapshotReader.cs` / `PrintSnapshotBuilder.cs` | 快照读写；快照裁剪（§9.3） |
| `Queue/PrintJobFactory.cs` | 路由 + 聚合 + 幂等 INSERT + `RenderMode` 裁决 |
| `Queue/PrintDispatcher.cs` | MasterDirect 后台循环、租约回收、重试/备打、60 天清理（`IHostedService`） |
| `Delivery/Tcp9100Sender.cs` | TCP 9100 连接、分块写、超时（连接 3s / 单块 5s / 整单 30s） |

### 3.2 SkiaSharp 使用要点（锁死，避免"跑偏"）

| 项 | 约定 |
|---|---|
| 包引用 | `SkiaSharp` 3.x + `SkiaSharp.NativeAssets.Win32`（仅 x64）；**版本写死在 `Directory.Packages.props` / csproj，不浮动**；golden 图测试绑定该版本 |
| 字体对象 | `SKTypeface.FromFile(path, ttcIndex)`；加载失败返回 null → 走回退链并记 `Warnings` |
| 字号 | `SKFont.Size = FontPx = 24 × heightFactor`（D6 副语言 ×0.75 后取整）；`SKFont.Hinting = Normal`、`SKFont.Subpixel = false`、`SKFont.Edging = Antialias`、`SKFont.EmbeddedBitmaps = false`（软字体不走内嵌点阵） |
| 宽度缩放（`WidthFactor > 1`） | 不靠"拉伸位图"：`Measure = MeasureNormal × WidthFactor`；绘制时 `canvas.Scale(WidthFactor, 1)` 后再 `DrawText`（字形与前进宽度一起横拉，与 EscPos 双倍宽同义） |
| 位图 | 逻辑宽 = `WidthDots`（384/480/576，均 8 的倍数 → 行字节 = 48/60/72，**无需补位**）；高度 = 所有 Row 高度之和（动态）；先画 `SKBitmap(Info(Gray8))` |
| 抗锯齿→1bpp | 灰度 → **Floyd–Steinberg 误差扩散**（固定从左到右扫描，确定性）→ 阈值 128；行内位序 **MSB first，bit=1 为黑点** |
| 分带 | 每带 ≤ 256 行（避免单个 `GS v 0` 头 `yL/yH` 过大及蓝牙单包过长）：对每条带各发一个 `GS v 0` 指令；整单末尾 `ESC d 4`（走纸 4 行） |
| 编码（EscPos） | `Encoding.RegisterProvider(CodePagesEncodingProvider.Instance)`；`Encoding.GetEncoding("GB18030")`；**禁 UTF-8** |
| 预览 | 与打印**同一 `LayoutEngine + BitmapRenderer`**；预览产物 = PNG（`SKImage.Encode`），不写 `PrintJob` |
| 并发 | `FontResolver` 缓存 `SKTypeface`（只读、线程安全）；渲染过程**无静态可变状态**（`SKFont`/`SKCanvas`/`SKBitmap` 每次 new，`using` 释放） |

### 3.3 两条硬约定（写死，进单测）

**H1 · 多字号混排底边对齐（baseline alignment）**

同一物理行（`Row`/`TableRow`/组件内联，如"菜名 size 6 + 数量 size 0"同排，或 `Parenthesis` 副语言小字号内联在 main run 之后）内，所有 run **共用同一条基线 `baselineY`**：

```
对每个 run：  m = font.Metrics（Skia：Ascent ≤ 0，Descent ≥ 0）
              run.Ascent  = ceil(-m.Ascent)      // 正数
              run.Descent = ceil(m.Descent)      // 正数
Row：         Row.Ascent  = max(run.Ascent)
              Row.Descent = max(run.Descent)
              Row.Height  = Row.Ascent + Row.Descent + LineGapDots(默认 2)
              baselineY   = Row.Top + Row.Ascent          // ← 全行唯一基线
绘制：        canvas.DrawText(run.Text, run.X, baselineY, run.Font)
```
- **禁止以行顶/行底对齐**：按顶对齐会让大字号 run 与同行小字号 run 底部错开（PRD §16.5 硬约定①）。
- `Size=0` 与 `Size=6` 同排时：行高由 `max(Ascent)+max(Descent)` 撑开，小字号 run 底边与大字号字脚齐平。
- 验收单测：同一行 `{size 6 "黑胡椒牛肉粒", size 0 " 份"}` → 断言两 run 的 `BaselineY` 相等且 `Row.Height = maxAscent+maxDescent+2`。

**H2 · 浮点宽度收敛（width convergence）**

```
static decimal Round3(double dots) => Math.Round((decimal)dots, 3, MidpointRounding.AwayFromZero);
```
1. `Measure(text, style)` 返回 **`decimal`（已 Round3）**——返回值即收敛值，调用方不得再拿 `double` 比。
2. 多段求和：**先各自 Round3 再相加，最后再 Round3 一次**（`Σ Round3(aᵢ)` 后 `Round3`）。
3. 折行判定、列对齐、居中偏移、右对齐偏移**全部用收敛值与预算做精确比较**：`fits ⟺ Round3(Measure(prefix)) <= budgetDots`；**禁止 `Math.Abs(a-b) < eps` 或 `double` 直接比较**。
4. 边界必须按 `<=` 判定为"放得下"（刚好满宽不折行）；预算本身是整数 dots（128/240/…）。
5. 居中/右对齐：`x = Round3((budget - width) / 2)` / `x = Round3(budget - width)`；绘制前 `x` 向整数 dots 取整规则：**`(int)Math.Floor(Round3(x) + 0.5m)`**（统一向远离零四舍五入到整数像素）。
6. 验收单测：构造字体宽度使 `Measure(菜名) = 240.0004`（某字体真实值即可）→ `Round3 = 240.000 ≤ 240` → 不折；`240.001` → 折行。

### 3.4 13 档字号 ↔ dots ↔ EscPos 指令

| 枚举值 | 含义 | WidthFactor `wx` | HeightFactor `hy` | 位图字高 `24×hy` (dots) | 位图 FontPx | EscPos `GS ! n` (`(wx-1)<<4 \| (hy-1)`) |
|:--:|---|:--:|:--:|:--:|:--:|:--:|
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

- 副语言派生字号：`SecFontPx = (int)Math.Round(24 × hy × 0.75, MidpointRounding.AwayFromZero)`（size 0→18、3→36、6→54）。
- 票样③（`ItemSlip`）：桌台 `Size 3`、菜名 `Size 6`、数量 `Size 1`（模板可改）。
- 说明：`wx=1` 时 CJK 字宽 24 dots = 2 个 12-dot 列，与 §16.4.2 的"中文占 2 列"对齐；Latin 在 24px Arial 下前进宽度约 11~14 dots ≈ 1 列，版面折算自然成立。

### 3.5 纸张与列宽基线（复用 §16.4.2，补 76mm 与 80mm）

| 纸张 | 列数 `Columns`（GBK 半角） | 位图宽 `WidthDots` | `ColDot = WidthDots / Columns` |
|---|---:|---:|---:|
| `Mm58` | 32 | 384 | **12** |
| `Mm76` | 40 | 480 | **12** |
| `Mm80` | 48 | 576 | **12** |

- **统一计量单位 = dots**；换算 `1 列 = 12 dots`；`PrintTemplate` 列宽口径（列）→ 预算（dots）= `列 × 12`。
- 页边距 `PageMarginDots = 0`（热敏可打印宽 = 位图宽）；缩进 `IndentCols × 12` dots。
- **固定列宽（列）**：

| 模板 / 列 | 58mm | 76mm | 80mm | 对齐 |
|---|---:|---:|---:|---|
| `OrderSummary` 菜品（主文本） | 20 | 28 | 32 | 左 |
| `OrderSummary` 单位 | 4 | 4 | 4 | 居中 |
| `OrderSummary` 数量 | 6 | 6 | 6 | 右 |
| `OrderSummary` 列间隔合计 `G` | 2 | 2 | 6 | — |
| `ItemSummary` 桌台（`TasteLayout=Column`） | 8 | 12 | 12 | 左 |
| `ItemSummary` 做法（`TasteLayout=Column`） | 10 | 14 | 16 | 左 |
| `ItemSummary` 桌台（`OwnLine`/`Inline`：桌台列吃下做法列） | 18 | 26 | 28 | 左 |
| `ItemSummary` 单位 / 数量 | 4 / 6 | 4 / 6 | 4 / 6 | 居中 / 右 |
| `ItemSummary` 列间隔合计 `G` | 4 | 4 | 10 | — |

- **列间隔分配写死**：`gaps = 列数 − 1`；`base = G / gaps`（整除），余数 `r = G % gaps` **全部加到最后一个间隔**（即 `gap[i] = base + (i == gaps-1 ? r : 0)`）。`OrderSummary` 58mm：`[1,1]`；80mm：`[3,3]`；`ItemSummary(Column)` 58mm：`[1,1,2]`。
- 每列渲染宽度 = `(列宽 + 其前间隔) × 12`（首列无前间隔）；对齐在列盒内进行（左/居中/右）。

### 3.6 折行算法（`LineBreaker`，三模板共用）

```
输入：text、runStyle（字体/字号/对齐）、budgetDots（主文本列宽×12 或整行宽）
1. 先按字体回退链切成 FontRun（§5.3）；Measure(run) 用 Round3。
2. 若 Round3(Measure(text)) <= budgetDots → 单行返回（不折）。
3. Tokenize(text)：
   - 连续 ASCII 字母/数字/常见连写符号 [A-Za-z0-9._%+\-/#:@&'] 作为一个「词」token（不拆开）；
   - 其余每个 Unicode 码位一个 token（CJK 字、全角标点、空格各 1 token）。
4. 贪心装行：cur = ""；遍历 token u：
   a. fits = Round3(Measure(cur + u)) <= budgetDots
   b. fits → cur += u；continue
   c. 不 fits：
      - 若 u 是「避头标点」（，。、；：？！）》」』】）…%.,;:?!)]}）且 cur 非空：
          将 cur 最后一个 token 移到下一行起点（若 cur 仅 1 token 则忽略此步）；
          flush(cur)；cur = 移出的 token + u
      - 若 cur 为空（单个 token 宽于预算，如超长英文词/超宽单字）：
          若 u 是「词」token → 按码位硬拆：逐码位装到预算（仍放不下 1 个码位 → 该码位独占一行原样输出，**不缩放不截断**）；
          否则 u 独占一行，flush。
      - 否则 flush(cur)（行尾空格丢弃）；cur = 去掉前导空格后的 u（若 u 是单个空格则丢弃）
5. flush(cur)；输出 rows[]。
6. 续行缩进：除第 1 行外，每行左边加 `IndentCols × 12` dots（默认 `IndentCols=2` → 24 dots）；
   但 `Align=Center` 的块（标题、ItemSlip 菜名/桌台）**续行不缩进、逐行居中**。
7. 任何分支都**不得截断文本**（PRD §16.4.2 D「不截断」）；预算不足时唯一的兜底是"单字符独占一行"。
```
- `OrderSummary`「名称放不下」规则（§16.4.2 A）：`TableRow` 先测 `Round3(Measure(DishName 首行)) <= 菜品列预算`；放得下 → 菜名|单位|数量 单行；放不下 → **菜名整段独占一整行（按整行宽折行，左对齐、续行缩进 2 列），单位/数量另起一行按原列盒右/居中**。
- 做法 `TasteLayout`：`OwnLine` → `TasteLine(IndentCols=2, Prefix="-")`，内容为空不出行；`Column` → 进做法列盒（空则留空列）；`Inline` → 全角括号 `( )`？**用全角括号 `（{Taste}）`** 内联在菜名之后（跟随菜名一起折行）。

### 3.7 确定性 & 测试

- **Golden 图测试**（`tests/Kds.Printing.Tests/Golden/`）：固定快照 + 固定 SkiaSharp 版本 → 断言 1bpp 字节的 SHA-256（不比较"看起来一样"）。升级 SkiaSharp = 重新生成 golden 并在 PR 说明差异。
- 单测覆盖：H1 baseline、H2 Round3 边界（240.000 / 240.001）、列宽/列间隔公式、折行（英文词/避头尾/超长单词/居中）、13 档尺寸、`GS v 0` 头编码与分带、EscPos `GS ! n` 映射、字体回退链、双语抑制。
- 行覆盖目标：`Kds.Printing` ≥ 70%（AGENTS.md 核心模块口径，打印列为核心链路）。

---

## 4. 模板树

### 4.1 `PrintTemplate` 表变更（复用 4 表，只增/改名/删列）

| 变更 | 列 | 类型 | 默认 | 说明 |
|---|---|---|---|---|
| 更名 | `BodyHtml` → **`BodyJson`** | TEXT / nvarchar(max) | NOT NULL | 模板树 JSON（§4.2）；`Version` 每次保存 +1 |
| 删除 | `Lang` | — | — | 模板语言无关（§16.5 方案 C）；索引重建 |
| 新增 | **`FontBindingsJson`** | TEXT / nvarchar(max) | NOT NULL `'{}'` | 字体按语言绑定（§5.2） |
| 新增 | **`LangMode`** | TEXT nvarchar(8) | NOT NULL `'Single'` | `Single`（默认）/ `Dual`；**模板语言无关，只定单语/双语类型** |
| 新增 | **`DualLayout`** | TEXT nvarchar(16) | NOT NULL `'SecondLine'` | `SecondLine`（默认）/ `Parenthesis` |
| 索引 | 删 `IX_PrintTemplate_Kind (StoreId, TemplateKind, Lang)` → 建 `IX_PrintTemplate_Kind (StoreId, TemplateKind)` | | | |
| 索引 | 新增 `UX_PrintTemplate_Default (StoreId, TemplateKind) WHERE IsDefault = 1 AND IsDeleted = 0` | | | 每类模板最多一个默认（两种引擎均支持过滤唯一索引） |

### 4.2 模板树 JSON（SchemaVersion 1，封闭节点集）

```json
{
  "SchemaVersion": 1,
  "Root": { "Type": "Column", "Props": {}, "Children": [ /* nodes */ ] }
}
```

**通用 Props（所有节点可选，缺省值见表）**

| Prop | 类型 | 缺省 | 说明 |
|---|---|---|---|
| `Size` | int 0–12 | 0 | 13 档字号（§3.4） |
| `Align` | `Left`/`Center`/`Right` | `Left`（`Column.Root` 子节点默认继承左对齐） | 对齐 |
| `IndentCols` | int 0–10 | 0 | 左缩进列数（×12 dots） |
| `SuppressWhenEmpty` | bool | `true` | 解析结果为空串时不输出该行（不留空行） |
| `Dual` | bool | **自动**（见 §6.3） | 是否参与双语副行；只对含 `LocalizedText` 取值的节点有效，显式 `false` 可关闭 |

**节点类型（11 种，V1 只认这些；其它 `Type` → 校验错误 `TemplateNodeUnknown:{type}`）**

| Type | 专有 Props | 渲染语义 |
|---|---|---|
| `Column` | `GapDots`（int，默认 0） | 纵向堆叠子节点 |
| `Row` | — | 横向并排子节点（内联，共用 baseline）；子节点 `Text/Var/ItemNameBlock` |
| `Text` | `Key`（语言包 key，必填）、`Args`（`{占位符名: 变量名 或 字面量}`） | 静态文本取自语言包；`{name}` 占位用 `Args` 填（变量值按当前语言解析） |
| `Var` | `Name`（变量表 §4.3，必填）、`Format`（`DateTime` 可选格式，默认 `yyyy-MM-dd HH:mm:ss`） | 输出变量值 |
| `Divider` | `Char`（默认 `"- "`） | 重复 `Char` 铺满整行（列数 `Columns`；`"- "` × Columns/2） |
| `Spacer` | `Lines`（int ≥1，默认 1） | 空行（按 size 0 行高） |
| `Repeat` | `Collection`：`Items` / `TableRows`；`Child`：子模板（必填） | 循环：`Items` = 本轮聚合明细集合；`TableRows` = `ItemSummary` 按桌台展开行 |
| `TableHeader` | `Columns`：`["Dish"\|"Table"\|"Taste"\|"Unit"\|"Qty"]` 的排列（`Dish` 与 `Table` 互斥） | 表头行：各列标题取 `print.header.*`；列宽取 §3.5 对应模板；下方自动跟随一个 `Divider` |
| `TableRow` | `Columns`（同 `TableHeader`）；`WrapRule`：`Auto`（默认，§3.6 A 规则）/`Never` | 明细行：`Dish` 列走 A 规则；`Unit` 居中、`Qty` 右对齐；`TasteLayout=Column` 时做法进 `Taste` 列 |
| `TasteLine` | `IndentCols`（默认 2）、`Prefix`（默认 `"-"`） | 做法续行（`OwnLine` 用）：`Prefix + Taste`；空则不出行 |
| `ItemNameBlock` | `Variant`：`Dish` / `Table` / `DishWithTaste`；`TasteInline`（bool，默认 `Variant=DishWithTaste` 时 true） | 大字号块（`ItemSlip` 用）：`DishWithTaste` = `{DishName}（{Taste}）`（全角括号，Taste 空则无括号）；`Table` = 桌台显示名；居中折行不缩进 |
| `Barcode` / `Qr` | （保留 V1.1） | **V1 校验拒绝**：`TemplateNodeUnsupported:Barcode` / `:Qr`（C9/Q5） |

**三类模板种子树（`IsDefault=1` 三条，`Version=1`）**

`OrderSummary`（票样①）：
```json
{ "SchemaVersion": 1, "Root": { "Type": "Column", "Children": [
  { "Type": "Text", "Props": { "Key": "print.title.orderSummary", "Size": 1, "Align": "Center" } },
  { "Type": "Text", "Props": { "Key": "print.label.table", "Args": { "table": "TableNo" }, "Align": "Center" } },
  { "Type": "Divider", "Props": {} },
  { "Type": "Text", "Props": { "Key": "print.label.orderNo", "Args": { "no": "PosOrderNo" }, "Align": "Left" } },
  { "Type": "TableHeader", "Props": { "Columns": ["Dish", "Unit", "Qty"] } },
  { "Type": "Repeat", "Props": { "Collection": "Items" }, "Child": { "Type": "Column", "Children": [
      { "Type": "TableRow", "Props": { "Columns": ["Dish", "Unit", "Qty"], "WrapRule": "Auto" } },
      { "Type": "TasteLine", "Props": { "IndentCols": 2, "Prefix": "-" } }
  ] } },
  { "Type": "Divider", "Props": {} },
  { "Type": "Text", "Props": { "Key": "print.label.itemCount", "Args": { "n": "ItemCount" }, "Align": "Center" } },
  { "Type": "Text", "Props": { "Key": "print.label.printTime", "Args": { "time": "PrintTime" }, "Align": "Center" } }
] } }
```
> `TasteLine` 仅在 `TasteLayout=OwnLine` 时生效；`Column` 时由 `TableRow` 的 `Taste` 列承载；`Inline` 时由 `TableRow` 把做法内联进 `Dish` 列（同一棵树，`TasteLayout` 是表字段不是树字段——保证「改排法不改树」）。

`ItemSummary`（票样②）：
```json
{ "SchemaVersion": 1, "Root": { "Type": "Column", "Children": [
  { "Type": "Text", "Props": { "Key": "print.title.itemSummary", "Size": 1, "Align": "Center" } },
  { "Type": "Text", "Props": { "Key": "print.label.dishTotal", "Args": { "dish": "DishName", "qty": "TotalQty" }, "Align": "Center" } },
  { "Type": "Divider", "Props": {} },
  { "Type": "TableHeader", "Props": { "Columns": ["Table", "Taste", "Unit", "Qty"] } },
  { "Type": "Repeat", "Props": { "Collection": "TableRows" }, "Child": { "Type": "Column", "Children": [
      { "Type": "TableRow", "Props": { "Columns": ["Table", "Taste", "Unit", "Qty"] } },
      { "Type": "TasteLine", "Props": { "IndentCols": 2, "Prefix": "-" } }
  ] } },
  { "Type": "Divider", "Props": {} },
  { "Type": "Text", "Props": { "Key": "print.label.itemCount", "Args": { "n": "ItemCount" }, "Align": "Center" } },
  { "Type": "Text", "Props": { "Key": "print.label.printTime", "Args": { "time": "PrintTime" }, "Align": "Center" } }
] } }
```
> `TasteLayout=OwnLine/Inline` 时：`TableHeader`/`TableRow` 的 `Taste` 列被合并进 `Table` 列（列宽按 §3.5 的「桌台=18/26/28」），做法走 `TasteLine` 或内联进 `Table` 单元格——渲染器按 `TasteLayout` 自动降列，树不动。

`ItemSlip`（票样③）：
```json
{ "SchemaVersion": 1, "Root": { "Type": "Column", "Children": [
  { "Type": "Text", "Props": { "Key": "print.title.itemSlip", "Args": { "station": "StationName" }, "Align": "Center" } },
  { "Type": "Text", "Props": { "Key": "print.label.printTime", "Args": { "time": "PrintTime" }, "Align": "Left" } },
  { "Type": "Text", "Props": { "Key": "print.label.operator", "Args": { "name": "OperatorName" }, "Align": "Left" } },
  { "Type": "Text", "Props": { "Key": "print.label.orderNo", "Args": { "no": "PosOrderNo" }, "Align": "Left" } },
  { "Type": "Spacer", "Props": { "Lines": 1 } },
  { "Type": "ItemNameBlock", "Props": { "Variant": "Table", "Size": 3, "Align": "Center" } },
  { "Type": "ItemNameBlock", "Props": { "Variant": "DishWithTaste", "Size": 6, "Align": "Center" } },
  { "Type": "Spacer", "Props": { "Lines": 1 } },
  { "Type": "Text", "Props": { "Key": "print.label.qty", "Args": { "qty": "Qty", "unit": "Unit" }, "Size": 1, "Align": "Center" } },
  { "Type": "Var", "Props": { "Name": "ComboLabel", "Size": 0, "Align": "Center", "SuppressWhenEmpty": true } }
] } }
```

### 4.3 变量表（快照 `Meta` / `Items[]` / `Totals` 的取值）

| 变量名 | 来源 | 类型 | 空值行为 |
|---|---|---|---|
| `StoreName` | `StoreConfig.StoreName` | 文本 | `""` |
| `StationName` | `Station.Name` LocalizedText（触发档口） | 本地化 | 回退 `""` |
| `StageName` | 语言包 `status.stage.{Stage}` | 本地化 | `""` |
| `TableNo` / `TableNos` | 桌台显示名（`TableName LocalizedText → TableCode`；联台 `A05+A06`） | 本地化 | 回退 `TableCode` |
| `PosOrderNo` / `OrderSeq` | `OrderHeader` | 文本 / int | — |
| `DishName` | `OrderDetail.DishName`（LocalizedText） | 本地化 | 回退 `MergeBaseName` |
| `Qty` / `Unit` / `Spec` / `Remark` | `OrderDetail`；`Unit` 空 ⇒ 语言包 `print.unit.default` | 数值 / 文本 | 空则 `""` |
| `Taste` / `Method` | `OrderDetail.Taste` / `Method`（LocalizedText 或纯文本） | 本地化 | 空 ⇒ 不输出 |
| `DishNameWithTaste` | `{DishName}（{Taste}）`，Taste 空则仅 `DishName` | 本地化 | — |
| `ComboLabel` | `{ComboName} {ComboSeq}/{ComboItemTotal}`；`ComboNo` 空 ⇒ `""` | 本地化 | 空 ⇒ 不出行 |
| `TotalQty` | `ItemSummary`：该品项本次总份数；`ItemSlip/OrderSummary`：本行 `Qty` | 数值 | — |
| `ItemCount` | `OrderSummary` = 本次涉及明细行数；`ItemSummary` = 涉及品项数（恒 1） | int | — |
| `OperatorName` | `hint.OperatorName` → `TerminalConfig.StaffName` → 终端名 | 文本 | — |
| `OrderCreateTime` / `PrintTime` / `WaitDuration` | 快照生成时刻 / 明细下单时刻 | 时间 | — |
| `Flags` | 退菜/赠菜/加急/催菜 标记串（空则 `""`） | 文本 | 空 ⇒ 不出行 |
| `PrintIndex` | `PrintJob.PrintIndex` | int | — |

> 变量清单在保存模板时由 `TemplateParser` 静态扫描 `Var.Name` + `Text.Args` 的值，写入 `PrintTemplate.Variables`（JSON 数组，供校验/查询）；未知变量 → 400 `VALIDATION_FAILED` `Reason=TemplateVariableUnknown:{name}`。

### 4.4 保存校验（`POST/PUT /api/Admin/Print/Templates` 同步执行）

1. `BodyJson` 可解析、`SchemaVersion=1`、节点类型 ∈ 11 种、Props 取值合法（`Size` 0–12、`Align` 枚举、`Columns` 合法且 `Dish`/`Table` 互斥）。
2. 变量 ∈ §4.3；`Text.Key` 以 `print.` 开头且在语言包（基准 `zh-CN`）存在（否则 `Reason=TemplateKeyUnknown:{key}`——对齐 §11.7 语言包自检）。
3. 列宽超限校验（§16.7 编辑器要求）：树中每个 `TableRow/TableHeader` 的 `Columns` 必须在**该 `TemplateKind` 的允许列集**内（`OrderSummary`: Dish/Unit/Qty；`ItemSummary`: Table/Taste/Unit/Qty；`ItemSlip`: 不允许表格节点）→ 否则 `Reason=TemplateColumnNotAllowed:{col}`。
4. `TemplateKind` ∈ 3 值；`TasteLayout` ∈ 3 值；`LangMode` ∈ `Single/Dual`；`DualLayout` ∈ `SecondLine/Parenthesis`。
5. ~~语言校验已移出模板保存~~（模板语言无关，设计 D5）：模板只校验 `LangMode` ∈ `Single/Dual`、`DualLayout` ∈ `SecondLine/Parenthesis`（见第 4 条）；`PrimaryLang`/`SecondaryLang` 不在模板上，其校验在**规则保存**（§9.7 A5）：模板 `LangMode=Dual` 时 `PrintRule.SecondaryLang` 必填（`SecondaryLangRequired`）且 ≠ 生效主语言（`SecondaryLangSameAsPrimary`；生效主语言 = `PrintRule.PrimaryLang ?? StoreConfig.MainLang`）；语言码必须是已支持 BCP-47（`zh-CN`/`zh-TW`/`en-US`，V1.1 再扩 `ja-JP`/`ko-KR`，其它 `LangNotSupported:{code}`）。
6. `FontBindingsJson`：key ∈ `{"*"} ∪ 已支持语言`；value ∈ `FontCatalog` 的 `FontId`（`FontUnknown:{id}`）；**语言覆盖校验**：`FontCatalog[id].Langs` 必须包含 key 语言（`"*"` 不校验）→ 否则 `Reason=FontLangUnsupported:{fontId}:{lang}`（**zh-TW 禁绑 SC 字体，§11.6 硬约束**）。
7. 字体文件不在本机 → **不拒绝**，响应 `Warnings: ["FontUnavailable:{fontId}"]`（运行期回退 + 自检告警，见 §5.4）。
8. `IsDefault=true` 时：同 `TemplateKind` 其它行 `IsDefault` 由服务端在**同一事务**置 0（避免撞过滤唯一索引）。
9. 成功后 `Version = Version + 1`、`UpdatedAt/By` 更新；`PUT` 幂等语义不做（每次改版都 +1，因为快照引用版本）。

---

## 5. 字体按语言绑定

### 5.1 `FontCatalog`（编译期常量，不建表）

| FontId | 显示名 | 文件名（探测路径） | 字族/覆盖 `Langs` | 来源 | 默认语言绑定 |
|---|---|---|---|---|---|
| `Builtin` | 打印机内置字库 | （无文件；打印机固件） | `zh-CN`（GB18030 子集） | 设备 | EscPos 专用 |
| `SimSun` | 宋体 | `simsun.ttc`（index 0） | `zh-CN` | Windows 系统字体（不分发） | — |
| `SimHei` | 黑体 | `simhei.ttf` | `zh-CN` | 同上 | **`zh-CN` 默认** |
| `MicrosoftYaHei` | 微软雅黑 | `msyh.ttc`（index 0） | `zh-CN` | 同上 | — |
| `LiSu` | 隶书 | `SIMLI.TTF` | `zh-CN` | 同上（Win10 中文版可能属"可选字体"→ 缺失走回退） | — |
| `KaiTi` | 楷体 | `simkai.ttf` | `zh-CN` | 同上 | — |
| `Arial` | Arial | `arial.ttf` | `en-US`（Latin） | 同上 | **`en-US` 默认** |
| `TimesNewRoman` | Times New Roman | `times.ttf` | `en-US`（Latin） | 同上 | — |
| `NotoSansSC` | 思源黑体 SC（随包） | `NotoSansSC-Regular.otf` | `zh-CN` | **随包**（SIL OFL 1.1） | 兜底 |
| `NotoSansTC` | 思源黑体 TC（随包） | `NotoSansTC-Regular.otf` | `zh-TW` | **随包**（SIL OFL 1.1） | **`zh-TW` 默认** + 兜底 |
| `NotoSansLatin` | Noto Sans（随包） | `NotoSans-Regular.ttf` | `en-US` | **随包**（SIL OFL 1.1） | 兜底 |

- **探测顺序**（`FontResolver` 首次需要时一次解析并缓存，进程内只读）：
  1. `%ProgramData%\Kds\fonts\<FileName>`（门店自备/商用授权字体，按上表文件名放即可覆盖）；
  2. `%WINDIR%\Fonts\<FileName>`（Windows 系统字体；`simsun.ttc` / `msyh.ttc` 取 TTC index 0 = SC 子族）；
  3. 随包目录 `<AppDir>/Resources/Fonts/<FileName>`（Noto 系列必在）。
- 三处都没有 → 该 `FontId` **`Available=false`**：保存模板仍允许（只是警告），渲染时按回退链跳过它并在快照 `Warnings` 里记 `FontUnavailable:{FontId}`。
- **默认绑定函数** `FontCatalog.DefaultForLang(lang)`：`zh-CN → SimHei`、`zh-TW → NotoSansTC`、`en-US → Arial`、其它 → `NotoSansLatin`（V1 只允许上述 3 个语言码）。
- **回退链** `FontResolver.ResolveChain(lang, binding)`：
  `[ binding[lang] ?? binding["*"] ?? DefaultForLang(lang) ] → [ NotoFor(lang) ] → [ NotoSansSC, NotoSansLatin ]`
  去重保序；`Builtin` 不进 Image 模式链（Image 只用 TTF/OTF）。
- **混排切分**（§5.3）与 **`DefaultForLang`** 保证任何输入都有字形（PRD §11.1 底线：绝不空白）。

### 5.2 绑定格式（`PrintTemplate.FontBindingsJson`）

```json
{ "zh-CN": "LiSu", "zh-TW": "NotoSansTC", "en-US": "Arial" }
```
- 键：BCP-47 语言码或 `"*"`（通配，优先级最低）。
- 值：`FontCatalog` 的 `FontId`（大小写敏感，PascalCase）。
- 生效顺序：`binding[当前语言]` → `binding["*"]` → `DefaultForLang(当前语言)`。**`FontBindingsJson = "{}"` 即全部走默认**（新模板的缺省值）。
- 「**双语 = 两套字体各自渲染各自的文字**」的落地：主语言文本 run 用 `ResolveChain(生效主语言, binding)` 的首字体（生效主语言 = `PrintRule.PrimaryLang ?? StoreConfig.MainLang`）；副语言行/段用 `ResolveChain(PrintRule.SecondaryLang, binding)` 的首字体（如 `zh-CN:SimHei + en-US:Arial` → 主行黑体、副行 Arial）；同一个字符串内若混有非该语言字符（如英文菜名里夹 `VIP`），按 §5.3 逐字回退到链上第一个有该字形的字体。
- `Builtin` 只能出现在 EscPos 场景；若模板 `LangMode=Dual` 或生效主语言（`PrintRule.PrimaryLang ?? StoreConfig.MainLang`）≠ `zh-CN`，模板绑定里出现 `Builtin` 不报错但 EscPos 裁决会因其它条件不满足而降级 Image（§7.2）。

### 5.3 逐字字体回退（混排切分规则）

```
SplitRuns(text, fontChain, style):
  runs = []
  for cp in text (按 Unicode 码位，组合符并入前一码位):
      for f in fontChain:
          if HasGlyph(f, cp):  // Skia：SKFont.ContainsGlyph(cp)（或 SKTypeface.GetGlyph(cp) != 0，以锁定版本 API 为准）
              append cp to last run if last.fontId == f.Id else start new run(f); break
      else:  // 全链无字形（极少：emoji/异体字）
             用链尾字体绘制「替代字形」（同码位的 U+FFFD 或字体自带 fallback 结果），
             并记 Warnings: "GlyphMissing:U+XXXX"
```
- 度量（`TextWidthMeasurer`）= 对 `SplitRuns` 后的每个 run 分别测量后求和（每段 `Round3` 后再求和）。
- 同一 run 内字体不变 ⇒ 字距自然；跨 run 处不额外加间距（与字形排版一致，不"对齐到格子"）。

### 5.4 字体相关自检（并入 `/api/Admin/Print/SelfCheck`，PRD §11.7.4 统一出口）

| Code | 级别 | 触发 | 处置 |
|---|---|---|---|
| `FONT_MISSING` | 高 | 某模板绑定的 `FontId` 本机 `Available=false`（如装了英文版 Win10 无 `SIMLI.TTF`、新机未放门店字体） | 运行期已自动回退 Noto；管理端补字体文件或改绑定 |
| `FONT_LANG_UNSUPPORTED` | 中 | 存量/历史绑定：字体 `Langs` 不含绑定语言（新保存已被 §4.4-6 拦截，仅兜历史行） | 改绑定为正确字族（zh-TW → NotoSansTC） |
| `RENDER_MODE_DOWNGRADED` | 中 | 打印机 `RenderMode=EscPos` 但绑定字体/双语导致近 24h 有任务被强制 `Image`（`RenderModeSource != Printer`） | 接受降级或改打印机为 `Image`；提示"该模板无法 EscPos 打印" |
| `TEMPLATE_NODE_UNSUPPORTED` | 高 | 模板树含 V1 未实现节点（`Barcode`/`Qr`） | 删除节点或升级 V1.1 |

---

## 6. 单语 / 双语可配

### 6.1 配置维度与默认

| 项 | 落点 | 默认 | 规则 |
|---|---|---|---|
| 单/双开关 | `PrintTemplate.LangMode`（只定类型，不含具体语言） | **`Single`（单语，默认）** | `Dual` 才输出副语言 |
| 主语言 | `PrintRule.PrimaryLang`（打印机绑模板时选语言） | `NULL` ⇒ 生效值 = `StoreConfig.MainLang`（门店后厨语言） | 绑定层可显式覆盖；单语模板绑 1 个 |
| 副语言 | `PrintRule.SecondaryLang`（打印机绑模板时选语言） | `NULL` | 模板 `LangMode=Dual` 时必填且 ≠ 生效主语言；单语时忽略 |
| 副语言排法 | `PrintTemplate.DualLayout` | `SecondLine`（第二行） | `SecondLine` / `Parenthesis`（括号内） |
| 副语言字号 | 派生常量 `DualSecondaryScale = 0.75` | — | `SecFontPx = Round(24 × hy × 0.75)`（§3.4） |

> 为什么副语言必须显式填而不自动取 `StoreConfig.DefaultLang`：多数门店 `DefaultLang = MainLang = zh-CN`，自动取等于"双语=同一语言打两遍"；且 `DefaultLang` 是"缺 key 兜底"语义，不是"第二语言"。故 Dual 必填（见未决 Q7）。

### 6.2 文本解析（不新增数据，全部读已存 `LocalizedText`）

对快照中每个 `LocalizedText` 字段（菜名/做法/桌台名/档口名/套餐名）分别按两个语言解析：

| 层 | 解析链（按序取第一个非空） |
|---|---|
| 主语言文本 | `json[生效主语言]`（生效主语言 = `PrintRule.PrimaryLang ?? StoreConfig.MainLang`）→ `json[StoreConfig.MainLang]` → `json[StoreConfig.DefaultLang]` → `json` 按 key 字典序第一个非空 → `""`（§9.16 规则 5：纯字符串输入视作单语言值直接使用） |
| 副语言文本 | `json[PrintRule.SecondaryLang]` → 若命中上述主语言链的结果（即无独立译文）→ **视为缺失** |

- **副语言缺失抑制**（写死）：某字段副语言解析结果缺失，**或**与主语言解析结果逐字符相同（`string.Equals(ordinal)`）→ 该字段不出副语言文本；若整行/整块的所有副语言字段都缺失 → **整行不输出**，不输出空行、不输出 `()`；快照 `Warnings` 记一次 `SecondaryMissing:{PrintRule.SecondaryLang}`（同一 job 去重，只记一次）。
- **静态文本**（`Text.Key`）：主语言用生效主语言（`PrintRule.PrimaryLang ?? StoreConfig.MainLang`）语言包（回退链 `生效主语言 → StoreConfig.MainLang → zh-CN → key 原文`）；`SecondLine` 重渲染整行时用 `PrintRule.SecondaryLang` 语言包（回退链 `PrintRule.SecondaryLang → StoreConfig.MainLang → zh-CN → key 原文`），`Args` 用副语言解析的变量值；若副语言语言包缺该 key → 用基准语言文本（绝不空白/key 名）。
- **`Title` 与表头等纯静态行**：`Dual` 不作用于它们（只主语言输出一次）。

### 6.3 双语排版（哪些节点、怎么排）

**参与双语的节点**（`Dual` 自动判定）：解析结果中含至少一个 `LocalizedText` 变量值的节点 = `Text`（`Args` 引用了本地化变量）、`Var`（变量类型为本地化：`TableNo/TableNos/DishName/Taste/StationName/DishNameWithTaste/ComboLabel`）、`ItemNameBlock`、`TableRow`（其 `Dish`/`Table`/`Taste` 单元格）、`TableHeader`（不参与，纯静态）。其余节点显式 `Dual=false` 或天然不参与。

**排法 1：`SecondLine`（默认）**
- 非表格节点：主语言行下方另起一行，文本 = **用副语言重渲染同一节点**（语言包 key 取副语言 + `Args` 取副语言解析值）；对齐跟随主节点 `Align`；字号 = `SecFontPx`（主字号 × 0.75）；字体 = `PrintRule.SecondaryLang` 绑定字体；居中块续行不缩进；左对齐块续行缩进 = 与主行首字符对齐（`IndentCols`）。
- `TableRow`（表格行）：主行照常；副行 = **只输出可本地化的单元格副文本**，列位与主行对应列盒对齐、各自字体/字号方案一致（`Dish` 列副文本左对齐折行、`Table` 列同理、`Taste` 列同理）；`Unit`/`Qty` 无本地化内容不重复。`Dish` 列副文本放不下时按 §3.6 折行。
- `OrderSummary` 的 `TasteLine`：主行下再跟一行副语言做法（同缩进、小字号），空则跳过。

**排法 2：`Parenthesis`**
- 仅作用于 `ItemNameBlock` 与 `Row` 内联文本节点：主文本 run 之后同一行追加 **`（副语言文本）`**（全角括号包裹，全角括号用主语言字体绘制，括号内文本用副语言字体 + 0.75×字号，与主文本**底边对齐**（H1））；超出宽度时整段按 §3.6 折行，续行缩进同主块。
- **表格节点限制**：`TableRow`/`TableHeader` 内始终用 `SecondLine`（列盒宽度不够内联）——文档化：`DualLayout=Parenthesis` 对表格行自动降级为 `SecondLine`，不报错。
- 副语言缺失抑制规则同 §6.2（没有副语言文本就不出现空的 `（）`）。

**主语言字号与副语言字号示例（`ItemSlip`，`Size 6` 菜名）**：主 字高 72 dots（`FontPx=72`）、副 54 dots（`72 × 0.75`）；主字体 `SimHei`、副字体 `Arial`；副行居中放在菜名行下方、数量行上方。

### 6.4 快照中的双语冻结

`ContentSnapshot.Lang = { "Mode":"Dual", "Primary":"zh-CN", "Secondary":"en-US", "DualLayout":"SecondLine", "QuietSecondary":false }`；`ContentSnapshot.Fonts = { "Primary":"SimHei", "Secondary":"Arial", "PrimaryChain":[...], "SecondaryChain":[...] }`；`Meta/Items` 中每个本地化字段**两种语言的值都冻结进快照**（`{"zh-CN":"…","en-US":"…"}`）——补打不重读库、不重解析，且 POS 事后改名不影响已补打单据。

---

## 7. 双输出模式（`Image` vs `EscPos`）

### 7.1 两个模式的产物

| 模式 | 产物 | 渲染 | 适用 |
|---|---|---|---|
| `Image`（默认） | `GS v 0` 单色位图指令流（分带，每带 ≤256 行） | `BitmapRenderer`（§3） | **所有场景**；Windows 字体、多语言、双语、条码/图形必须走 |
| `EscPos` | ESC/POS 指令字节流（GB18030） | `EscPosRenderer`（§7.3，语义子集） | 仅**纯中文单语 + 内置字库 + 纯文本**门店的提速选项 |

### 7.2 裁决规则（任务生成时单点执行，写 `PrintJob.RenderMode` + `RenderModeSource`）

```
effective = Printer.RenderMode  (Image | EscPos)
source    = "Printer"
if effective == "EscPos":
    if Template 任一字体的生效绑定 != "Builtin":        source = "ForcedByFont";     effective = "Image"
    elif Template.LangMode == "Dual":                     source = "ForcedByLang";     effective = "Image"
    elif Template 含 Barcode/Qr/图片节点:                  source = "ForcedByGraphics"; effective = "Image"
    elif 生效主语言 != "zh-CN":                            source = "ForcedByLang";     effective = "Image"
    elif 快照任一字面文本含 GB18030 无法编码的字符:         source = "ForcedByEncoding"; effective = "Image"
```
- **字体验收写死**：模板 `FontBindingsJson` 里出现任何非 `Builtin` 的 `FontId`（宋体/黑体/微软雅黑/隶书/楷体/Arial/Times/Noto 全是）⇒ 只要该语言**可能被渲染**（生效主语言 `PrintRule.PrimaryLang ?? StoreConfig.MainLang`，或模板 `Dual` 时的 `PrintRule.SecondaryLang`）就强制 `Image`。反过来说：想让一台 `EscPos` 打印机真的走原生指令，模板必须显式写 `FontBindingsJson = {"*":"Builtin"}` 且 `LangMode=Single`、规则生效主语言 `zh-CN`（`PrintRule.PrimaryLang` 空或 `zh-CN`）。
- 默认模板（`FontBindingsJson="{}"` 走 `DefaultForLang`=SimHei/Arial）在 `EscPos` 打印机上**一律 `ForcedByFont → Image`**——这是有意的安全默认（"默认就位图，看得见字体效果"）。
- 裁决结果写进 `PrintJob`，执行端不重算；`Reprint(ReRender=false)` 沿用原 `RenderMode`；`ReRender=true` 用当前打印机配置与当前模板重裁。
- 预览（`/Preview`）：按「传入或默认打印机」的 `RenderMode` 跑同一裁决，返回 `RenderMode` + `RenderModeSource` + PNG（预览始终出位图 PNG，即使 `effective=EscPos` 也以位图近似展示？——**不**：预览按 `effective` 分两路；`EscPos` 模式下预览用 `EscPosRenderer` 生成指令并**以位图近似渲染语义**仅 V1.1 做，V1 预览固定走 `Image` 渲染并返回 `EffectiveRenderMode` 提示"实际打印为指令模式，版式可能略有差异"）。
- `Printer.Config.RenderMode=EscPos` 但模板强制 Image → `SelfCheck` 记 `RENDER_MODE_DOWNGRADED`（中）。

### 7.3 `EscPos` 语义子集（`EscPosRenderer`，只支持以下映射；超出 → 已被 §7.2 拦成 Image）

| 模板语义 | 指令 | 备注 |
|---|---|---|
| 初始化 | `ESC @`（`1B 40`） | 每个任务开头一次 |
| 对齐 `Left/Center/Right` | `ESC a 0/1/2` | 每个 run 前设置 |
| 字号 `Size 0–12` | `GS ! n`（`1D 21 n`），`n = ((wx-1)<<4) \| (hy-1)` | 全 13 档 `wx,hy ∈ 1..5` 均合法 |
| 文本 | GB18030 字节 | **禁止 UTF-8**；编码失败字符已在裁决期拦下 |
| 折行 | 同 §3.6，单位列（1 列 = 12 dots，宽字符 2 列） | 由 `LineBreaker` 预算 = `列宽×12` |
| `Divider` | 字面 `"- "` 重复到 `Columns/2` 次 | 不占 `GS !` |
| 切纸/走纸 | 末尾 `ESC d 4`（`1B 64 04`） | 不带切刀指令（V1 型号清单不含切刀语义；V1.1 按 Model 配） |
| 不支持 | 位图/Logo、条码/二维码、多语言、双语、任意 TTF | 已在 §7.2 强制 Image |

---

## 8. 队列与执行

### 8.1 `PrintJob` 状态机与字段

```
                 ┌───────────── lease 回收 / retry 退避到期 ─────────────┐
                 ▼                                                        │
Pending ──claim──► Printing ──Result:Success──► Success                   │
   │                 │                                                     │
   │                 └──Result:Failed──► Failed ──(RetryCount<5, 退避到期)──┘
   │                                       │
   │                                       └──(RetryCount>=5)──► DeadLetter
   ├──Undo/Void/清空队列(claim 时判定)──► Cancelled
   └──(无操作) 保留 60 天后清理（仅 Success/Cancelled）
```
- `RetryCount` 记录累计失败次数（含租约过期回收），上限 **5**。
- **重试退避**（不新增列，claim 时按 `UpdatedAt + Backoff(RetryCount) <= now` 判定）：`[5s, 15s, 45s, 120s, 300s]`。
- 优先级 `Priority` 生成时写死：`OnItemCancel → 100`；`OnStageComplete → 80`；`OnRemind → 60`；`OnStageEnter → 50`；`OnOrderDone → 40`；`Test → 10`。同级按 `CreatedAt ASC, Uid ASC`。
- 串行化键 `BusyKey`：`Network` 打印机 = `"NET:{PrinterHost}:{PrinterPort}"`（同 IP 多行配置共享一个队列）；`Usb`/`Bluetooth` = `"DEV:{PrinterUid}"`。同一 `BusyKey` 同一时刻最多 1 条 `Printing`。
- 领单 SQL 语义（两引擎均一条条件 UPDATE 定胜负，不依赖方言）：

```sql
-- 候选（LIMIT 在代码里做，索引 IX_PrintJob_Queue）
SELECT Uid FROM PrintJob
 WHERE StoreId = @store AND Status = 'Pending' AND ExecutorTerminalId IS NULL   -- 终端领取时 = @terminalId
   AND @now >= UpdatedAt + @backoffRetryCount
   AND (QueueClearedAt IS NULL OR CreatedAt >= @queueClearedAt)   -- 由 PrinterConfig 内存投影提供
 ORDER BY Priority DESC, CreatedAt ASC
-- 单条原子领单：affected == 1 即领到，否则跳过重试
UPDATE PrintJob SET Status='Printing', LeaseUntil=@now+120s, UpdatedAt=@now
 WHERE Uid=@uid AND Status='Pending'
```
- **租约**：`LeaseUntil = now + 120s`（回执成功/失败即清空）；后台 sweep（每 15s）把 `Status='Printing' AND LeaseUntil < now` 回收：`RetryCount+1`、`Status = (RetryCount+1 >= 5 ? 'DeadLetter' : 'Failed')`、`ErrorCode='LEASE_EXPIRED'`、`LeaseUntil=null`、`UpdatedAt=now`。
- **清空队列**：`POST /api/Admin/Print/Printers/{uid}/ClearQueue` 写 `QueueClearedAt = now`（秒级）；**不删、不改任何既有任务**；之后任何 claim 遇到 `CreatedAt < QueueClearedAt` 的 `Pending` → 就地 `UPDATE ... SET Status='Cancelled', ErrorCode='QUEUE_CLEARED', UpdatedAt=@now WHERE Uid=@uid AND Status='Pending'`，不入结果（该任务占位字节继续下一候选）。`CreatedAt >= QueueClearedAt` 的正常出单。
- **备打切换**（§16.6）：`Failed` 且 **首次失败时间**（`UpdatedAt - 首次?` 无字段：判定 `RetryCount >= 1` 且 `UpdatedAt <= now - 60s`）已超 60s 且 `Printer.FallbackPrinterId` 非空且备打 `IsEnabled && Available` → 置 `LastPrinterId = FallbackPrinterId`（`PrinterId` 不动，保留路由原值）、`Status='Pending'`、`UpdatedAt=now`；渲染时若 `LastPrinterId != null && LastPrinterId != PrinterId` 在页首注入 `print.banner.fallback` 行（不进快照正文，由 `PageComposer` 注入）；`Success` 时写 `LastPrinterId = 实际打印机（LastPrinterId ?? PrinterId）`。**备打也失败** → 走正常 RetryCount 直到 `DeadLetter`。备打循环配置保存时拦截（A→B→A 拒绝 `FallbackCycle`）。
- **主动恢复**：Master 启动时执行同一 sweep（回收 `Printing` 过期租约 + `Failed` 退避到期 → `Pending`）；`Pending` 原样保留（自动继续消费）。
- **回执字段**：`Success` → `Status=Success, CompletedAt=now, ErrorCode=null, ErrorMessage=null, ElapsedMs, LastPrinterId, LeaseUntil=null`；`Failed` → `Status=Failed, ErrorCode(回执码，白名单枚举), ErrorMessage(≤500 截断), RetryCount+1, LeaseUntil=null, ElapsedMs`。
- **60 天清理**（`PrintRetentionService`，每日 03:30 本地时间 + 启动时补跑）：`DELETE FROM PrintJob WHERE Status IN ('Success','Cancelled') AND CreatedAt < @now-60d`（分批 ≤500/批，避免长事务）。
- **离线**：Master 是门店唯一服务端（LAN `:5000`），打印子系统**不依赖任何外网/云**；字体本机加载、语言包内嵌、网络打印机在门店 LAN 内；门店断外网照常出单（对齐 PRD 红线）。终端 ↔ Master 断连期间（V1.1 本地队列）由执行端本地排队，恢复后按 `JobId` 幂等对账（V1 此路径只覆盖"网络机经 Master"，不引入终端本地队列）。

---

## 9. 接口契约

### 9.1 端到端链路（划单 → 路由 → 队列 → 执行）

```
[屏 A 划单]  POST /api/Terminal/{terminalId}/Action { Action:StageComplete | StageCompleteBatch, ... }
   │  (或离线补发 POST /ReportAction；同一路径)
   ▼
[Core] TransitionDecision { …, Prints = PrintTaskHint[] }   ← 纯内存，无 IO（E1）
   ▼  （同一写事务内）
[IPrintTaskSink.EnqueueAsync(hints)]
   ├─ 一次批量读：PrintRule / PrintTemplate / PrinterConfig / OrderDetail / DishItem / DiningTable / Station（禁 N+1）
   ├─ 路由：(Station, Stage, Trigger) → 命中 PrintRule(IsEnabled, !IsDeleted) → Template + Printer
   ├─ 聚合：ItemSlip 按 hint；OrderSummary 按 OrderId；ItemSummary 按 MergeKey
   ├─ 裁剪快照：本地化文本双语言解析、字体绑定、LangMode、RenderMode 裁决、Warnings → ContentSnapshot(JSON)
   └─ 幂等 INSERT PrintJob(Pending, PrintIndex=1, ExecutorTerminalId=Printer 通道, RenderMode, RenderModeSource)
   ▼  （事务提交后）
划单响应返回（不等待打印；打印失败不回滚划单）
   ▼
[MasterDirect]（ExecutorTerminalId IS NULL，由 PrintDispatcher 内部 claim）
   渲染(ContentSnapshot → LayoutEngine → Bitmap/EscPos) → Tcp9100Sender → 更新 Status
[TerminalDirect]（ExecutorTerminalId = 指定终端）
   终端轮询 GET /api/Print/Jobs?terminalId=&max=10  → claim
        GET /api/Print/Jobs/{jobId}/Payload        → 已渲染字节流（分块提示）
        写 USB/蓝牙端口（本机）
        POST /api/Print/Jobs/{jobId}/Result        → Success/Failed + ErrorCode + ElapsedMs
```

**触发点一览（哪个业务动作产出哪类 hint）**

| 业务动作 | hint | 规则匹配 | 说明 |
|---|---|---|---|
| `StageComplete`（单行，可部分份数） | `Kind=Print, Trigger=OnStageComplete, Stage=实际阶段或"*", StationId=阶段主档口, Qty=本次份数` | `PrintRule(StationId, Stage, Trigger=OnStageComplete)` | 聚合由模板决定；`PrintIndex=1` 只自动打一次（幂等键 `DetailId+Stage+Trigger`） |
| `StageCompleteBatch`（整桌/多选） | 每个成功行 1 条 hint（同一 Stage） | 同上 | 模板 `OrderSummary` → 按 `OrderId` 聚成 1 张；`ItemSummary` → 按 `MergeKey` 聚；`ItemSlip` → 每行 1 张（§16.4 拆单规则） |
| `StageUndo` | `Kind=Cancel`（对应被撤销行的幂等键） | — | `Pending/Failed` → `Cancelled` + `ErrorCode=SOURCE_REVOKED`；已 `Success` 不动（可选 `OnItemCancel` 作废单由规则触发） |
| `OrderDone`（整单完成） | `Kind=Print, Trigger=OnOrderDone, OrderId` | `PrintRule(*, Stage, Trigger=OnOrderDone)` | 整桌核对单 |
| 催菜（`ItemNotify` 催菜 / 加急） | `Kind=Print, Trigger=OnRemind` | `PrintRule(…, Trigger=OnRemind)` | 加急标单 |
| POS 退菜 `Item.Void` | `Kind=Cancel`（旧键）+ `Kind=Print, Trigger=OnItemCancel` | `PrintRule(…, Trigger=OnItemCancel)` | 未打印任务作废；已打印可选作废单（`PrintRule` 配 `OnItemCancel`） |
| `ItemNotify(NotifyState=等叫/起菜…)` | 不产生打印（V1） | — | `OnStageEnter` 的 `Trigger` 值保留给 V1.1（进该阶段即打） |
| 绑定/规则无匹配 / `Trigger=None` | 无 hint → 无 job | — | 静默不出单（无纸化门店） |

**`PrintTaskHint`（`Kds.Core.Ports`，Core 产出，Infrastructure 消费）**

```csharp
public enum PrintHintKind { Print = 0, Cancel = 1 }

public sealed record PrintTaskHint
{
    public required PrintHintKind Kind { get; init; }
    public required Guid OrderId { get; init; }
    public Guid? DetailId { get; init; }                       // Cancel 必填；Print 视模板可空
    public Guid? StationId { get; init; }                      // 完成阶段主档口（可由 Core 算出；空则用 MatchedStationIds）
    public IReadOnlyList<Guid> MatchedStationIds { get; init; } = [];  // 兜底路由（按 Guid 升序稳定遍历）
    public string Stage { get; init; } = "*";                  // "Prep" | "Cook" | "Expo" | "*"（二态）
    public required string Trigger { get; init; }              // OnStageComplete | OnOrderDone | OnItemCancel | OnRemind
    public decimal Qty { get; init; }                          // 本次划单份数（Cancel 忽略）
    public string? OperatorName { get; init; }                 // 送单人（TerminalConfig.StaffName 兜底由 Factory 做）
    public DateTimeOffset OccurredAt { get; init; }
    public Guid? BatchUid { get; init; }
}
```
> `Core` 只认识 `Stage/Trigger` 字符串与 Guid，**不引用 `PrintTemplate`/`PrinterConfig`**；`IPrintTaskSink.EnqueueAsync(hints, ct)` 在 `IUnitOfWork` 事务内被 `StageCompleteHandler` 调用（core-engine-design §6.3 接口不变，仅补 hint 字段）。

### 9.2 幂等键与拆单

| 模板 | 聚合键 | `IdempotencyKey`（≤160） | `PrintIndex`（自动） |
|---|---|---|---|
| `ItemSlip` | 单条明细 | `IS:{DetailId:N}:{Stage}:{Trigger}` | 1 |
| `ItemSummary` | `MergeKey`（§2.3.3，7 项合并条件） | `IM:{sha1hex16(MergeKey)}:{Stage}:{Trigger}` | 1 |
| `OrderSummary` | `OrderId` | `OS:{OrderId:N}:{Stage}:{Trigger}` | 1 |
| 手动补打 | 被补打任务的 `IdempotencyKey` | 同原键 | `MAX(PrintIndex)+1`（同一事务内算） |
| 测试页 | — | `TEST:{PrinterUid:N}:{yyyyMMddHHmmss}` | 1 |

- 唯一索引 `UX_PrintJob_Idempotency (IdempotencyKey, PrintIndex)`：自动打印重复 INSERT 命中唯一冲突 → **静默跳过（幂等）**，不报错（同一划单请求重发/双击只出一张）。
- `Stage="*"`（二态门店）进键；`Trigger` 用字符串。
- **部分划单**：同 `(DetailId, Stage, Trigger)` 第二次部分划单命中同一键 → 不再自动打印（按 §16.6 "只自动打一次"；与 v6.28 "打印取本次份数"的张力见未决 Q1）。`Qty` 快照取触发当次的 `hint.Qty`。

### 9.3 快照 `ContentSnapshot`（冻结内容 + 模板副本 + 语言 + 字体）

```json
{
  "SchemaVersion": 1,
  "TemplateKind": "ItemSlip",
  "Template": { "Uid": "…", "Version": 3, "TasteLayout": "OwnLine",
                "LangMode": "Single",
                "DualLayout": "SecondLine", "FontBindingsJson": { "zh-CN": "SimHei" },
                "BodyJson": { "SchemaVersion": 1, "Root": { "Type": "Column", "Children": [] } } },
  "PaperWidth": "Mm58",
  "Page": { "Columns": 32, "WidthDots": 384, "ColDot": 12 },
  "Lang": { "Mode": "Single", "Primary": "zh-CN", "Secondary": null, "DualLayout": "SecondLine" },
  "Fonts": { "Primary": "SimHei", "Secondary": null,
             "PrimaryChain": ["SimHei", "NotoSansSC", "NotoSansLatin"],
             "SecondaryChain": [] },
  "RenderMode": "Image", "RenderModeSource": "Printer",
  "Meta": {
    "StoreName": "…", "StationName": { "zh-CN": "热菜", "en-US": "Hot Wok" },
    "TableNo": { "zh-CN": "思乐vip19", "en-US": "SiLe VIP19" },
    "PosOrderNo": "2026102111105500002", "OrderSeq": 12,
    "OperatorName": "kkn", "PrintTime": "2026-12-26T11:14:42+08:00",
    "OrderCreateTime": "2026-12-26T11:09:37+08:00", "WaitDurationSeconds": 305,
    "PrintIndex": 1, "Flags": "加急"
  },
  "Items": [ {
    "DetailId": "…", "LineNo": 1,
    "DishName": { "zh-CN": "黑胡椒牛肉粒", "en-US": "Black Pepper Beef" },
    "Taste": { "zh-CN": "加一点辣椒炒" }, "Method": null,
    "Qty": 1, "Unit": "份", "Spec": null, "Remark": null, "ComboLabel": null,
    "TableNo": { "zh-CN": "鸟语花香桌" }, "Flags": ""
  } ],
  "Totals": { "ItemCount": 1, "TotalQty": 1 },
  "Warnings": []
}
```
- `Template` 整树**复制进快照**（不靠 `TemplateId + Version` 回查）：模板行是原地改版（`Version+1`），旧版本内容不留存 → 只有复制树才能保证补打逐字节一致；`Template.Uid/Version` 仅作溯源。模板语言无关（D5）：`Template` 副本只含模板字段（`LangMode`/`DualLayout`/`FontBindingsJson`/`BodyJson`），**不含 `PrimaryLang`/`SecondaryLang`**；具体语言在 `PrintRule` 选定后以生效值冻结进 `Lang.Primary` / `Lang.Secondary`。
- 本地化字段在快照里保留**全部已有语言键**（原样冻结，`LocalizedText` 对象），渲染选语言在渲染期按 `Lang.Mode/Primary/Secondary` 进行（保证 `ReRender=false` 补打时若模板语言设置未变 → 字节一致；`Template` 副本里 `LangMode` 也是冻结值）。
- 快照**不放**任何凭据（无 `DeviceKey`/`ApiKey`/账号）；`OperatorName` 只存 `StaffName`/终端名。
- 裁剪规则（禁 N+1，红线 7）：`PrintJobFactory` 先按 hint 集合一次 Dapper 查询取全量明细/品项/桌台/档口/订单，再内存分组组装；循环体内不查库。

### 9.4 数据模型增量（只动既有 4 表；两份 DDL 同步）

**SQLite（`KDS-DDL-SQLite.sql`）**
```sql
-- PrinterConfig（+2 列；PaperWidth 值域扩 Mm76：不改列定义，仅文档/校验）
ALTER TABLE PrinterConfig ADD COLUMN FallbackPrinterId TEXT NULL;
ALTER TABLE PrinterConfig ADD COLUMN QueueClearedAt    TEXT NULL;

-- PrintTemplate（更名 1 / 删 1 / 增 3 / 索引 3 处；模板语言无关，语言不落模板）
ALTER TABLE PrintTemplate RENAME COLUMN BodyHtml TO BodyJson;
DROP INDEX IF EXISTS IX_PrintTemplate_Kind;
ALTER TABLE PrintTemplate DROP COLUMN Lang;
ALTER TABLE PrintTemplate ADD COLUMN FontBindingsJson TEXT NOT NULL DEFAULT '{}';
ALTER TABLE PrintTemplate ADD COLUMN LangMode         TEXT NOT NULL DEFAULT 'Single';
ALTER TABLE PrintTemplate ADD COLUMN DualLayout       TEXT NOT NULL DEFAULT 'SecondLine';

-- PrintRule（+2 列：打印机绑模板时选语言，模板语言无关）
ALTER TABLE PrintRule ADD COLUMN PrimaryLang          TEXT NULL;
ALTER TABLE PrintRule ADD COLUMN SecondaryLang        TEXT NULL;
CREATE INDEX IX_PrintTemplate_Kind ON PrintTemplate (StoreId, TemplateKind);
CREATE UNIQUE INDEX UX_PrintTemplate_Default ON PrintTemplate (StoreId, TemplateKind)
    WHERE IsDefault = 1 AND IsDeleted = 0;

-- PrintJob（+8 列 / 索引 +2）
ALTER TABLE PrintJob ADD COLUMN SourceJobId         TEXT NULL;
ALTER TABLE PrintJob ADD COLUMN LastPrinterId       TEXT NULL;
ALTER TABLE PrintJob ADD COLUMN ErrorCode           TEXT NULL;
ALTER TABLE PrintJob ADD COLUMN ElapsedMs           INTEGER NULL;
ALTER TABLE PrintJob ADD COLUMN RenderModeSource    TEXT NOT NULL DEFAULT 'Printer';
ALTER TABLE PrintJob ADD COLUMN TableId             TEXT NULL;
ALTER TABLE PrintJob ADD COLUMN TableCodeSnapshot   TEXT NULL;
ALTER TABLE PrintJob ADD COLUMN ItemNameSnapshot    TEXT NULL;
CREATE INDEX IX_PrintJob_Source ON PrintJob (SourceJobId);
CREATE INDEX IX_PrintJob_Status ON PrintJob (Status, CreatedAt);
```
**SQL Server（`KDS-DDL-SqlServer.sql`）**
```sql
ALTER TABLE PrinterConfig ADD FallbackPrinterId uniqueidentifier NULL;
ALTER TABLE PrinterConfig ADD QueueClearedAt    datetimeoffset   NULL;

EXEC sp_rename 'PrintTemplate.BodyHtml', 'BodyJson', 'COLUMN';
DROP INDEX IX_PrintTemplate_Kind ON PrintTemplate;
ALTER TABLE PrintTemplate DROP COLUMN Lang;
ALTER TABLE PrintTemplate ADD FontBindingsJson nvarchar(max) NOT NULL CONSTRAINT DF_PrintTemplate_Fb DEFAULT N'{}';
ALTER TABLE PrintTemplate ADD LangMode         nvarchar(8)   NOT NULL CONSTRAINT DF_PrintTemplate_Lm DEFAULT N'Single';
ALTER TABLE PrintTemplate ADD DualLayout       nvarchar(16)  NOT NULL CONSTRAINT DF_PrintTemplate_Dl DEFAULT N'SecondLine';

ALTER TABLE PrintRule ADD PrimaryLang          nvarchar(16)  NULL;
ALTER TABLE PrintRule ADD SecondaryLang        nvarchar(16)  NULL;
CREATE INDEX IX_PrintTemplate_Kind ON PrintTemplate (StoreId, TemplateKind);
CREATE UNIQUE INDEX UX_PrintTemplate_Default ON PrintTemplate (StoreId, TemplateKind)
    WHERE IsDefault = 1 AND IsDeleted = 0;

ALTER TABLE PrintJob ADD SourceJobId       uniqueidentifier NULL;
ALTER TABLE PrintJob ADD LastPrinterId     uniqueidentifier NULL;
ALTER TABLE PrintJob ADD ErrorCode         nvarchar(32)     NULL;
ALTER TABLE PrintJob ADD ElapsedMs         int              NULL;
ALTER TABLE PrintJob ADD RenderModeSource  nvarchar(24)     NOT NULL CONSTRAINT DF_PrintJob_Rms DEFAULT N'Printer';
ALTER TABLE PrintJob ADD TableId           uniqueidentifier NULL;
ALTER TABLE PrintJob ADD TableCodeSnapshot nvarchar(64)     NULL;
ALTER TABLE PrintJob ADD ItemNameSnapshot  nvarchar(200)    NULL;
CREATE INDEX IX_PrintJob_Source ON PrintJob (SourceJobId);
CREATE INDEX IX_PrintJob_Status ON PrintJob (Status, CreatedAt);
```
- 索引净额：`−0`（删 1 建 1）+ 新建 3（`UX_PrintTemplate_Default`、`IX_PrintJob_Source`、`IX_PrintJob_Status`）→ **索引 72 → 75**（07 附录 9A.8 计数由 PM 文档卡同步）；表数仍 29，**无新表**。
- EF：实体 `PrinterConfig`/`PrintTemplate`/`PrintJob` 加属性 + `Configuration` 映射（`HasDefaultValue`）；一份迁移（SQLite 迁移仅 `RenameColumn`/`AddColumn`/`DropColumn`/`CreateIndex`，SQL Server 手写 sp_rename 脚本走迁移 SQL）；两份 DDL 同步。
- `PrintRule` +2 列（`PrimaryLang` / `SecondaryLang`，可空）；`Stage` 值域扩 `*`（校验层）。

### 9.5 执行端端点（终端鉴权 `deviceKey`，与 `/api/Terminal/*` 同源）

#### E1 `GET /api/Print/Jobs?terminalId={guid}&max={n}`（既有端点，落契约细节）

- 鉴权：`X-Kds-DeviceKey`（或 query `deviceKey`）校验 `TerminalConfig.Uid = terminalId && DeviceKey` 匹配 + `IsEnabled`；`EnablePrint=0` → `403 TERMINAL_NOT_ALLOWED` `Reason=EnablePrintDisabled`。
- 语义：**原子 claim**（§8.1 SQL），只领 `ExecutorTerminalId = terminalId` 的任务；过滤掉 `BusyKey` 已被占用的打印机（同终端一台机同时只一条 `Printing`）；`QueueClearedAt` 命中就地 `Cancelled`；`max` 默认 10、范围 1–20；领到的任务 `Status=Printing, LeaseUntil=now+120s`。
- 响应：
```json
{ "ErrorCode": "OK", "ServerNow": "2026-12-26T11:14:45+08:00",
  "Jobs": [ { "JobId": "…", "PrinterId": "…", "PrinterName": "档口A打印机",
              "PaperWidth": "Mm58", "RenderMode": "Image", "RenderModeSource": "Printer",
              "ContentType": "RasterGsv0", "TotalBytes": 18432,
              "SuggestedChunkBytes": 1024, "LeaseUntil": "2026-12-26T11:16:45+08:00",
              "PrintIndex": 1, "PayloadPath": "/api/Print/Jobs/{jobId}/Payload" } ] }
```
> 终端拿到空 `Jobs` 表示无任务（200，非 404）。`SuggestedChunkBytes`：`Network→4096`、`Usb→1024`、`Bluetooth→512`。

#### E2 `GET /api/Print/Jobs/{jobId}/Payload?terminalId={guid}`（**新增**）

- 鉴权：同上；并校验 `job.ExecutorTerminalId == terminalId && job.Status == 'Printing'`，否则 `409 PRINT_JOB_STATE_INVALID`（`Reason=NotClaimedByTerminal`）或 `404 PRINT_JOB_NOT_FOUND`；`LeaseUntil < now` → `409 PRINT_JOB_STATE_INVALID` `Reason=LeaseExpired`。
- 渲染：按快照 + `Job.RenderMode` 现场渲染（进程内 LRU 缓存 key=`JobUid:RetryCount:LastPrinterId`，重试不重渲）；`PageComposer` 注入页首页脚：`PrintIndex>1` 或 `Trigger=Test` 的补打标识行（`print.footer.reprint`）、`LastPrinterId != PrinterId` 的备打提示行（`print.banner.fallback`）。
- 响应：
```json
{ "ErrorCode": "OK", "JobId": "…", "RenderMode": "Image", "ContentType": "RasterGsv0",
  "WidthDots": 384, "TotalRows": 256, "TotalBytes": 18432, "SuggestedChunkBytes": 1024,
  "PayloadBase64": "…", "Warnings": [] }
```
- `ContentType`：`RasterGsv0`（含分带多个 `GS v 0` + 末尾 `ESC d 4`）｜`EscPosStream`。终端**按 `SuggestedChunkBytes` 分块写入端口**（蓝牙/串口尤其）。

#### E3 `POST /api/Print/Jobs/{jobId}/Result`（既有端点，落契约细节）

- 鉴权：`deviceKey`（终端）或内部调用（MasterDirect 不走 HTTP）；校验 `job.Status == 'Printing'`。
- 请求：
```json
{ "TerminalId": "…", "Success": true, "ErrorCode": null, "ErrorMessage": null,
  "ElapsedMs": 850 }
```
  - `Success=false` 时 `ErrorCode` 必填且 ∈ 白名单：`PRINTER_OFFLINE` / `PAPER_OUT` / `COVER_OPEN` / `BUSY` / `WRITE_TIMEOUT` / `IO_ERROR` / `UNKNOWN`（未知值归一为 `UNKNOWN`）；`ErrorMessage` ≤ 500 字符截断。
- 响应：`{ "ErrorCode": "OK", "JobId": "…", "Status": "Success", "FinishedAt": "…" }` 或 `{ "ErrorCode": "OK", "JobId": "…", "Status": "Failed", "RetryCount": 1, "NextRetryAt": "…" }`（`NextRetryAt` = `UpdatedAt + Backoff`，便于终端展示）。
- 幂等：对已 `Success` 的任务重复回执 → `200 { ErrorCode:"OK", Status:"Success", Idempotent:true }`，不改库；对已 `DeadLetter/Cancelled` → `409 PRINT_JOB_STATE_INVALID` `Reason=StatusNotPrintable`。

#### E4 `POST /api/Terminal/{terminalId}/Print/Reprint`（**新增**，屏端补打）

- 鉴权：`deviceKey`；校验 `TerminalConfig.IsEnabled && (EnableReprint == true)`；否则 `403 TERMINAL_NOT_ALLOWED` `Reason=EnableReprintDisabled`（综合屏默认 `0` → 不渲染补打入口）。
- 请求：`{ "JobId": "…", "ReRender": false }`（`ReRender` 缺省 false）。
- 语义：同 A8（补打），但**不经管理端会话**、不要求 `REPRINT` 权限点；`OperatorName` 取 `TerminalConfig.StaffName`；仅允许补打 `Status ∈ {Success, Failed, DeadLetter, Cancelled}` 的任务；返回 `AdminWriteResponse` 同构 `{ "ErrorCode":"OK", "Item": PrintJobDto }`。
- 错误：`404 PRINT_JOB_NOT_FOUND`；`409 PRINT_JOB_STATE_INVALID` `Reason=StatusNotPrintable`（仍在 `Pending/Printing` 队列中的任务不能补打）；`400 VALIDATION_FAILED`。

### 9.6 管理端端点（`/api/Admin/Print/*`；写需会话 + `X-Kds-Request: 1`；权限点见各条）

> 写端点权限点：打印机/规则/模板/清空队列 = `CONFIG_EDIT`；补打 = `REPRINT`；测试页 = `CONFIG_EDIT`；预览/查询/自检 = 有效管理端会话即可（读）。错误：未登录 `401 AUTH_REQUIRED`；缺权限 `403 FORBIDDEN` `Reason=MissingPermission:{WIRE_CODE}`；缺 CSRF 头 `403 FORBIDDEN` `Reason=MissingCsrfHeader`。写成功响应统一 `AdminWriteResponse<T>` = `{ "ErrorCode":"OK", "Item": T }`。

#### A1 `GET /api/Admin/Print/Printers` → 列表

```json
{ "ErrorCode": "OK", "Items": [ {
  "Uid": "…", "PrinterName": "热菜打印机", "Model": "XP-Q200", "ConnectionType": "Network",
  "PrinterHost": "192.168.1.50", "PrinterPort": 9100, "ExecutorTerminalId": null, "OwnerStationId": "…",
  "PaperWidth": "Mm58", "Encoding": "GB18030", "RenderMode": "Image",
  "FallbackPrinterId": null, "IsEnabled": true, "IsOnline": true, "QueueClearedAt": null,
  "LastSeenAt": "2026-12-26T11:00:00+08:00", "PendingCount": 0,
  "CreatedAt": "…", "UpdatedAt": "…" } ] }
```
`IsOnline`：`Network` = 最近 60s 内 TCP 探测成功（后台每 30s 探测，写内存、`LastSeenAt` 落库 ≤ 1 次/分钟）；`Usb/Bluetooth` = 执行终端在线（内存投影）。

#### A2 `POST /api/Admin/Print/Printers` / `PUT /api/Admin/Print/Printers/{uid}` / `DELETE .../{uid}`

```json
{ "PrinterName": "热菜打印机", "Model": "XP-Q200", "ConnectionType": "Network",
  "PrinterHost": "192.168.1.50", "PrinterPort": 9100, "ExecutorTerminalId": null,
  "OwnerStationId": "…", "PaperWidth": "Mm58", "RenderMode": "Image",
  "FallbackPrinterId": null, "IsEnabled": true }
```
校验（400 `VALIDATION_FAILED` + `Reason`）：
| 规则 | Reason |
|---|---|
| `PrinterName` 空/超 200 | `PrinterNameRequired` |
| `ConnectionType` ∉ 3 值 | `ConnectionTypeInvalid` |
| `Network`：`PrinterHost` 空或非法 IP/主机名（≤64） | `PrinterHostRequired` / `PrinterHostInvalid` |
| `Network`：`ExecutorTerminalId` 非空 | `ExecutorTerminalMustBeNull` |
| `Usb/Bluetooth`：`ExecutorTerminalId` 空或终端不存在/停用 | `ExecutorTerminalRequired` / `TerminalNotFound:{uid}` |
| `PrinterPort` 越界（1–65535） | `PrinterPortInvalid`（缺省 9100） |
| `PaperWidth` ∉ `Mm58/Mm76/Mm80` | `PaperWidthInvalid` |
| `RenderMode` ∉ `Image/EscPos` | `RenderModeInvalid` |
| `Encoding` 若传且 ≠ `GB18030` | `EncodingNotSupported`（服务端恒写 `GB18030`；V1 不接受其它编码） |
| `FallbackPrinterId` = 自身 / 不存在 / 成环（A→B→A） | `FallbackPrinterInvalid` / `PrinterNotFound:{uid}` / `FallbackCycle` |
| `OwnerStationId` 非空且档口不存在 | `StationNotFound:{uid}` |
- `DELETE`（软删 `IsDeleted=1, IsEnabled=0`）：被启用 `PrintRule.PrinterId` 引用 → `409 PRINT_CONFIG_IN_USE` `Reason=PrinterInUse:{ruleUid}`；被他机 `FallbackPrinterId` 引用 → `409` `Reason=PrinterIsFallbackOf:{printerUid}`；存在 `Pending/Printing` 任务 → 先 `ClearQueue` 或等待（`409 PRINT_CONFIG_IN_USE` `Reason=PrinterHasActiveJobs`）。
- 返回 `AdminWriteResponse<PrinterDto>`（A1 单条结构）。
- **注意**：`DELETE` 不删 `PrintJob`（历史记录保留 60 天）。

#### A3 `POST /api/Admin/Print/Printers/{uid}/Test`（既有端点）

- 语义：`uid` 存在且 `IsEnabled`；`Network` → 立即 TCP 探测（3s 超时）：不通 → `409 PRINTER_UNREACHABLE`；通 → 生成测试任务（`Trigger='Test'`, 快照 = 内置测试数据 + 中文样张 `print.test.sample`，`PaperWidth` 取打印机，`RenderMode` 按 §7.2 裁决）并由 Master 直发；`Usb/Bluetooth` → 生成测试任务进该终端队列（`Pending`），返回 `PrintJobId` 由终端出单。
- 响应：`{ "ErrorCode":"OK", "Reachable": true, "PrintJobId": "…", "RenderMode": "Image", "RenderModeSource": "ForcedByFont", "Warnings": ["FontUnavailable:LiSu"] }`。
- 测试页不写补打标识（`PrintIndex=1`）。

#### A4 `POST /api/Admin/Print/Printers/{uid}/ClearQueue`（**新增**）

- 请求 `{ "PrinterUid": null }` 不必传；body 可空 `{}` 或 `{ "Before": "ISO8601" }`（缺省 = 服务器 now 秒级）。
- 语义：`PrinterConfig.QueueClearedAt = Before`（校验 `Before <= now`，否则 `400 VALIDATION_FAILED Reason=BeforeInFuture`；同值幂等）；**不删任务**；`Cancelled` 在下次 claim 时惰性生效（§8.1）。若打印机当前有 `Printing` 任务（在途），不影响它（已发出的字节照常回执）。
- 响应：`AdminWriteResponse<{ PrinterUid, QueueClearedAt, AffectedPendingCount }>`（`AffectedPendingCount` 此刻 `Pending && CreatedAt < QueueClearedAt` 的条数，仅展示）。

#### A5 `GET/POST /api/Admin/Print/Rules`、`PUT/DELETE /api/Admin/Print/Rules/{uid}`（**新增**）

```json
{ "StationId": "…", "Stage": "Prep", "Trigger": "OnStageComplete",
  "TemplateId": "…", "PrinterId": "…",
  "PrimaryLang": "zh-CN", "SecondaryLang": "en-US", "IsEnabled": true }
```
- `PrimaryLang` / `SecondaryLang`（可空，设计 D5：模板语言无关，**语言在打印机绑定层选**）：`PrimaryLang` 空 ⇒ 生效主语言 = `StoreConfig.MainLang`；引用模板 `LangMode=Dual` ⇒ `SecondaryLang` 必填（`SecondaryLangRequired`）且 ≠ 生效主语言（`SecondaryLangSameAsPrimary`）；两者非空时必须是已支持 BCP-47（`zh-CN`/`zh-TW`/`en-US`，其它 `LangNotSupported:{code}`）；模板 `LangMode=Single` 时 `SecondaryLang` 忽略。
- `Stage` ∈ `Prep/Cook/Expo`（`EnableWorkflowState=true`）或 `*`（`false`，二态门店；混用 → `400 VALIDATION_FAILED Reason=StageModeMismatch`）。
- `Trigger` ∈ 6 值；`Trigger=None` 时 `TemplateId/PrinterId` 必须为空（`TriggerNoneMustBeEmpty`）。
- `Trigger != None && IsEnabled` ⇒ `TemplateId` + `PrinterId` 必填且存在未删启用（`TemplateRequired` / `TemplateNotFound:{uid}` / `PrinterRequired` / `PrinterNotFound:{uid}`），且模板的 `TemplateKind` 需与 `Trigger` 语义相容：`OnItemCancel` 建议 `ItemSlip`（不强制）；`OnOrderDone` 建议 `OrderSummary`（不强制）。
- 唯一键 `(StationId, Stage)` 冲突 → `409 VALIDATION_FAILED`→（HTTP 400）`Reason=RuleAlreadyExists`（同 `(StationId, Stage)` 含软删行：软删行允许复用，落库前把软删行物理 `UPDATE` 复活或直接拒绝？**裁决**：软删行仍占唯一索引 → `PUT` 改档口/阶段时若撞软删行 → `Reason=RuleAlreadyExistsSoftDeleted:{uid}`，提示先恢复；V1 不做复活）。
- `Copies` 仅接受 1（V2 才生效；>1 → `Reason=CopiesNotSupported`）。
- 返回 `AdminWriteResponse<RuleDto>`（含 `StationName`/`TemplateName`/`PrinterName` 展示字段）。

#### A6 `GET /api/Admin/Print/Templates`、`GET /api/Admin/Print/Templates/{uid}`、`POST/PUT/DELETE`

- 列表项（轻量）：`{ Uid, TemplateName, TemplateKind, TasteLayout, LangMode, DualLayout, FontBindingsJson, Version, IsDefault, UpdatedAt }`；详情多 `BodyJson` + `Variables[]` + `Warnings[]`。
- 写入 body：`{ TemplateName, TemplateKind, TasteLayout, LangMode?, DualLayout?, FontBindingsJson?, BodyJson, IsDefault }`（模板语言无关：不含 `PrimaryLang`/`SecondaryLang`，语言在规则保存时选）。
- 校验见 §4.4；成功 `Version+1`（新建为 1）；`IsDefault=true` 同事务清同类其它默认位。
- 响应 `{ "ErrorCode":"OK", "Item": TemplateDetailDto, "Warnings": ["FontUnavailable:LiSu"] }`（`Warnings` 顶层附加，便于编辑器提示）。
- `DELETE`：被启用 `PrintRule.TemplateId` 引用 → `409 PRINT_CONFIG_IN_USE` `Reason=TemplateInUse:{ruleUid}`。

#### A7 `GET /api/Admin/Print/Fonts`（**新增**）

```json
{ "ErrorCode": "OK", "Items": [
  { "FontId": "SimHei", "DisplayName": "黑体", "Langs": ["zh-CN"], "Source": "System",
    "Available": true, "ResolvedPath": "C:\\Windows\\Fonts\\simhei.ttf",
    "DefaultForLangs": ["zh-CN"], "IsBundled": false,
    "License": "Windows 系统字体（不随安装包分发，门店自备授权）" },
  { "FontId": "Builtin", "DisplayName": "打印机内置字库", "Langs": ["zh-CN"], "Source": "Device",
    "Available": true, "ResolvedPath": null, "DefaultForLangs": [], "IsBundled": false, "License": "打印机固件" }
] }
```
`Source` ∈ `System` / `StoreFonts`（`%ProgramData%\Kds\fonts` 命中）/ `Bundled` / `Device` / `Missing`；`Available=false` 的条目也列出（管理端字体下拉里灰显 + "未安装"提示）。

#### A8 `POST /api/Admin/Print/Preview`（既有端点，明确契约）

```json
{ "TemplateId": "…|null", "TemplateKind": "ItemSlip", "PaperWidth": "Mm58",
  "LangMode": "Dual", "PrimaryLang": "zh-CN", "SecondaryLang": "en-US", "DualLayout": "SecondLine",
  "Sample": "Default", "PrinterId": null }
```
- `TemplateId` 空 ⇒ 取该 `TemplateKind` 的默认模板（无则 400 `TemplateNotFoundForKind`）；`Sample` V1 只 `Default`（内置样例：中文长菜名 + 英文名 + 做法 + 套餐子项 + 联台桌名，供验收折行/双语）；**不写 `PrintJob`**。
- 响应：`{ "ErrorCode":"OK", "PngBase64": "…", "RenderMode":"Image", "RenderModeSource":"ForcedByFont", "WidthDots":384, "HeightDots":512, "Warnings":[] }`；预览恒走 Image 位图（§7.2 末条）。
- 真实预览用的语言/模式按请求参数临时覆盖（编辑器顶部语言 tab 切换只改请求参数，不改模板；模板本身语言无关，预览请求里的 `LangMode`/`PrimaryLang`/`SecondaryLang`/`DualLayout` 仅本次预览生效）。

#### A9 `GET /api/Admin/Print/Jobs`（既有端点，查询契约）

- 参数：`from`、`to`（`yyyy-MM-dd` 或 ISO 8601；`from` 含当日 00:00，`to` 含当日末已由既有约定处理）、`tableNo`（模糊，匹配 `TableCodeSnapshot`）、`dish`（模糊，匹配 `ItemNameSnapshot`）、`printerId`、`lastPrinterId`、`terminalId`、`status`（6 值可多选逗号）、`printIndex`、`trigger`、`page`（≥1 默认 1）、`pageSize`（1–200 默认 50）。
- 读路径 Dapper；排序 `CreatedAt DESC, Uid`；响应 `{ "ErrorCode":"OK", "Total": 123, "Page":1, "PageSize":50, "Items":[ PrintJobListItemDto ] }`。

#### A10 `GET /api/Admin/Print/Jobs/{jobId}`（**新增**，记录详情）

```json
{ "ErrorCode": "OK", "Item": {
  "Uid": "…", "Status": "Success", "Trigger": "OnStageComplete", "PrintIndex": 1,
  "StationId": "…", "Stage": "Prep", "OrderId": "…", "DetailId": "…",
  "TableCodeSnapshot": "A01", "ItemNameSnapshot": "黑胡椒牛肉粒",
  "PrinterId": "…", "LastPrinterId": "…", "ExecutorTerminalId": null,
  "TemplateId": "…", "TemplateVersion": 3, "RenderMode": "Image", "RenderModeSource": "Printer",
  "RetryCount": 0, "ErrorCode": null, "ErrorMessage": null, "ElapsedMs": 850,
  "SourceJobId": null, "CreatedAt": "…", "UpdatedAt": "…", "CompletedAt": "…",
  "ContentSnapshot": { /* §9.3 全文 */ },
  "ReprintChain": {
    "RootJobId": "…",
    "Jobs": [ { "Uid": "…", "PrintIndex": 1, "Status": "Success", "CreatedAt": "…", "ReRender": false } ]
  } } }
```
`ReprintChain` 构建：`SourceJobId` 追溯到根 + 根的所有后代（一次查询 `WHERE SourceJobId = @root OR Uid = @root`，禁 N+1）。

#### A11 `POST /api/Admin/Print/Jobs/{jobId}/Reprint`（既有端点，补契约）

- 权限：`REPRINT`（P07）。
- 请求 `{ "ReRender": false }`（缺省 false；body 可空）。
- 校验：任务存在（`404 PRINT_JOB_NOT_FOUND`）；`Status ∈ {Success, Failed, DeadLetter, Cancelled}` 否则 `409 PRINT_JOB_STATE_INVALID` `Reason=StatusNotPrintable`；目标打印机（`LastPrinterId ?? PrinterId`）存在且启用，否则 `400 VALIDATION_FAILED Reason=PrinterUnavailable`。
- 生成：同事务 `PrintIndex = MAX(PrintIndex)+1`（按原 `IdempotencyKey`）、`SourceJobId = jobId`、`Priority = 90`（高于自动单、低于作废单）、`Status=Pending`、`IdempotencyKey` 沿用原值、`ExecutorTerminalId` 随打印机通道、`RenderMode/RenderModeSource`：`ReRender=false` 沿用原值、`ReRender=true` 重裁；`ContentSnapshot`：`ReRender=false` 逐字复制原快照（**不读库、不重解析**）；`ReRender=true` 用当前订单/品项/模板 + 当前 `PrintIndex` 重建快照（`Meta.PrintIndex = 新值`、`Warnings` 重算）。`CreatedAt=now`。
- 响应：`AdminWriteResponse<PrintJobDto>`（新任务，`PrintIndex=2`）。

#### A12 `GET /api/Admin/Print/SelfCheck`（既有端点，补检查项）

复用统一结果模型 `{ Code, Level, Category:"Print", Message, RefUid? }`：
`PRINTER_UNREACHABLE`(高)、`PRINTER_NO_EXECUTOR`(高)、`RULE_WITHOUT_PRINTER`(高)、`RULE_WITHOUT_TEMPLATE`(高)、`TEMPLATE_RENDER_FAIL`(高，用默认样例跑一次渲染)、`TEMPLATE_NODE_UNSUPPORTED`(高)、`FONT_MISSING`(高)、`FONT_LANG_UNSUPPORTED`(中)、`RENDER_MODE_DOWNGRADED`(中)、`ENCODING_MISMATCH`(中)、`QUEUE_BACKLOG`(中，任一打印机 `Pending>50`)、`DEAD_LETTER`(中)、`SECONDARY_LANG_MISSING`(低，近 24h 任务 `Warnings` 含 `SecondaryMissing` 计数)。另附 `Nozzle?` 不需要。

### 9.7 补打溯源（`SourceJobId` 链）

- 每条补打任务 `SourceJobId = 被补打任务的 Uid`；原自动任务 `SourceJobId = null`；`ReRender=true` 的补打同样挂 `SourceJobId`（`ReRender` 事实由快照差异体现，不再加列）。
- 链：`job1(null, idx1) ← job2(job1, idx2) ← job3(job2, idx3)`；`ReprintChain.RootJobId` 取追溯根；`PrintIndex` 全局单调（同 `IdempotencyKey` 下 `MAX+1`，事务内计算，唯一索引兜底）。
- 保留期 60 天按 `CreatedAt`：父任务到期被清而子任务未到期时，`SourceJobId` 指向不存在的行 → `ReprintChain` 容错（只列存在的任务，`RootJobId` 取链上最早存在者），不报错。

### 9.8 新增错误码（只增不改；PM 落 08 §10.6）

| 错误码 | HTTP | 含义 | 处理建议 |
|---|:--:|---|---|
| `PRINT_JOB_NOT_FOUND` | 404 | 打印任务不存在（或已过 60 天清理） | 刷新记录列表 |
| `PRINT_JOB_STATE_INVALID` | 409 | 任务状态不允许该操作（`Reason`：`NotClaimedByTerminal` / `LeaseExpired` / `StatusNotPrintable`） | 重新 claim 或刷新状态；补打仅限终态任务 |
| `PRINT_CONFIG_IN_USE` | 409 | 删除被引用（`Reason`：`PrinterInUse:{ruleUid}` / `TemplateInUse:{ruleUid}` / `PrinterIsFallbackOf:{printerUid}` / `PrinterHasActiveJobs`） | 先停用/改绑引用方 |
| `PRINTER_UNREACHABLE` | 409 | 测试页/连通性检查失败（TCP 连接超时/拒绝） | 检查 IP/端口/电源/网线；自检页复查 |

- 复用既有：`VALIDATION_FAILED`(400，配置/模板校验所有 `Reason`)、`TERMINAL_NOT_ALLOWED`(403，`Reason=EnablePrintDisabled` / `EnableReprintDisabled`)、`AUTH_REQUIRED` / `FORBIDDEN` / `TERMINAL_DISABLED` / `UNAUTHORIZED` / `INTERNAL_ERROR`。
- 任务级 `PrintJob.ErrorCode`（**不是** HTTP 错误码，独立域）：`PRINTER_OFFLINE`、`PAPER_OUT`、`COVER_OPEN`、`BUSY`、`WRITE_TIMEOUT`、`IO_ERROR`、`UNKNOWN`（终端回执）；`LEASE_EXPIRED`、`QUEUE_CLEARED`、`SOURCE_REVOKED`、`PRINTER_UNAVAILABLE`（系统内部）。

### 9.9 新增语言包 key（`print.*`，三语同步；数量变化由语言包卡核账）

| Key | zh-CN 基准值 |
|---|---|
| `print.title.orderSummary` | `整桌划菜汇总单` |
| `print.title.itemSummary` | `划菜汇总单` |
| `print.title.itemSlip` | `划菜单（{station}）` |
| `print.label.table` | `桌台：{table}` |
| `print.label.orderNo` | `订单号：{no}` |
| `print.label.printTime` | `打印时间：{time}` |
| `print.label.operator` | `送单人：{name}` |
| `print.label.qty` | `数量：{qty}{unit}` |
| `print.label.itemCount` | `合计品项：{n} 个` |
| `print.label.dishTotal` | `品项：{dish}（{qty}）` |
| `print.header.dish` | `菜品` |
| `print.header.table` | `桌台` |
| `print.header.taste` | `做法` |
| `print.header.unit` | `单位` |
| `print.header.qty` | `数量` |
| `print.unit.default` | `份` |
| `print.footer.reprint` | `** 第 {n} 次打印（补打）**` |
| `print.banner.fallback` | `** 备打：{printer} **` |
| `print.test.sample` | `中文样张：黑胡椒牛肉粒（加一点辣椒炒） 份 1` |

> 既有语言包里已存在 `print.print.*` / `print.ticket.*` 旧键（770 条基线中的 `print.*` 批次，命名含重复 `print.` 段）——本方案新增 key **不带 `print.print.` 双段**；旧键去留由 PM 语言包卡统一（不阻塞本方案实施；`Text.Key` 校验只要求 `print.` 前缀且存在于基准包）。`print.error.*` 复用既有（`print.print.error.*` 同义项由语言包卡对齐）。

---

## 10. 边界用例表（★ = 最容易实现跑偏）

| # | 场景 / 输入 | 期望结果 |
|---|---|---|
| B1 ★ | 模板绑定 `LiSu`（隸书）但本机 `%WINDIR%\Fonts` 无 `SIMLI.TTF` | 保存成功 + 响应 `Warnings:["FontUnavailable:LiSu"]`；渲染用回退链（`NotoSansSC`）出图，快照 `Warnings` 含 `FontUnavailable:LiSu`；自检 `FONT_MISSING`(高)；**不出空白、不抛异常** |
| B2 ★ | 同行混排 `Size 6` 菜名 + `Size 0` 数量（或 `Parenthesis` 副语言小字号内联主文本后） | 两 run `BaselineY` 完全相同（底边对齐，H1）；行高 = `maxAscent+maxDescent+2`；按顶对齐实现即判错 |
| B3 ★ | 折行边界：`Round3(Measure(菜名))` = `240.000`（菜品列 20 列×12 dots）| **不折行**（`<=` 判真）；`240.001` → 折行；任何实现若用 `double` 直接比较或 `a - b < 0.001` 容差 → 判错（H2） |
| B4 ★ | 模板 `FontBindingsJson={"zh-CN":"SimHei"}`（或默认 `{}` 走 SimHei），打印机 `RenderMode=EscPos` | 裁决 `RenderMode=Image, RenderModeSource=ForcedByFont`；**不得发 `GS !` 字符流**；自检 `RENDER_MODE_DOWNGRADED`；只有显式 `{"*":"Builtin"}` + `Single` + `zh-CN` 才可 `EscPos` |
| B5 ★ | 模板 `LangMode=Dual`、规则 `SecondaryLang=en-US`，某菜 `DishName={"zh-CN":"宫保鸡丁"}`（无英文，回退链最终取到主语言值） | 副语言行**抑制**（不输出、不输出 `()`、不输出空行）；快照 `Warnings=["SecondaryMissing:en-US"]`（同 job 去重）；若 `SecondaryLang` 键存在且值 = 主语言值同样抑制 |
| B6 ★ | `LangMode=Dual` + 打印机 `EscPos` | 裁决 `ForcedByLang → Image`（EscPos 永不双语）；副语言小字号 `SecFontPx = Round(24×hy×0.75)`（size 0 → 18 dots，整数像素） |
| B7 | 模板 `zh-TW` 绑定 `SimHei`（SC 字体） | 保存拒绝 `400 VALIDATION_FAILED Reason=FontLangUnsupported:SimHei:zh-TW`；历史行运行期回退 `NotoSansTC` + 自检 `FONT_LANG_UNSUPPORTED`（§11.6 SC/TC 不互顶替） |
| B8 | `TasteLayout=OwnLine` 且 `Taste` 为空 | 不输出做法行、不留空行；`Column` → 保留空列（列宽不变，后续列对齐不乱）；`Inline` → 菜名后不出现空 `（）` |
| B9 ★ | 超长菜名且无任何可拆点（如 30 个汉字的"鲜麻青椒牛油锅底附毛肚鸭肠黄喉…" / 40 字符无空格英文串） | 放得下的部分折行、禁止截断/省略号；单个 token 宽于预算 → 按码位硬拆；单码位仍超预算 → 独占一行原样输出（不缩放） |
| B10 | 重复提交同一 `StageComplete`（双击 / 离线补发重放 / 同请求重投） | 第二次 `INSERT` 命中 `UX_PrintJob_Idempotency` 静默跳过；`PrintJob` 只有 1 条，`PrintIndex=1`；接口仍 `200` 幂等 |
| B11 ★ | 两个终端执行端并发 `GET /api/Print/Jobs` 领同一条任务 | 条件 `UPDATE ... WHERE Status='Pending'` 只有 1 个 `affected=1`；另一终端返回空 `Jobs`（或跳过该条拿下一候选），**绝不重复打印同一 `PrintJob`** |
| B12 | 同一网络打印机被两条 `PrinterConfig` 配成同 `Host:Port` | `BusyKey` 相同（`NET:host:port`）→ 同一时刻只 1 条 `Printing`，两条队列串行交替，不并发写 Socket |
| B13 | 终端领到任务后崩溃：`Printing` + `LeaseUntil` 过期 | 后台 sweep 15s 内回收：`RetryCount+1`、`Failed`→退避到期→`Pending`；第 5 次失败后 `DeadLetter`（不再重试）；`ErrorCode=LEASE_EXPIRED` |
| B14 ★ | `QueueClearedAt=T`：任务 A `CreatedAt<T` 仍 `Pending`、任务 B `CreatedAt>T` | claim 遇到 A 就地 `Cancelled` + `ErrorCode=QUEUE_CLEARED`（不返回给执行端）、继续取 B 并正常打印；A 在记录里可查（不删行）；`T` 之后新建的任务不受影响；正在 `Printing` 的任务不受影响（允许其完成回执） |
| B15 ★ | 补打（`ReRender=false`）：原任务已 `Success`，期间菜名被 POS 改名 + 模板被改版 | 新任务 `PrintIndex=2`、`SourceJobId=原Uid`、`ContentSnapshot` 与原**逐字一致** → 渲染字节与原图一致（golden）；`ReRender=true` → 用新菜名/新模板建新快照、`PrintIndex=2`、`SourceJobId` 指向原任务；再补打一次 → `PrintIndex=3, SourceJobId=job2`，链 `RootJobId` 为原根 |
| B16 | 对 `Pending`/`Printing` 任务点补打 | `409 PRINT_JOB_STATE_INVALID Reason=StatusNotPrintable`；不生成新任务 |
| B17 | `StageUndo`（撤销划单）时该任务仍 `Pending` / 已 `Success` | 未打印：`Pending→Cancelled` + `ErrorCode=SOURCE_REVOKED`，不出纸；已打印：原任务保持 `Success`，若 `PrintRule` 配了 `OnItemCancel` 则新生成作废单（`PrintIndex=1`, `Trigger=OnItemCancel`），否则无动作 |
| B18 | 主打印机不可达、`FallbackPrinterId` 已配且可用，失败已持续 > 60s | 任务改用备打：`LastPrinterId=FallbackPrinterId`（`PrinterId` 不变），`Status` 回 `Pending` 重试；页首注入 `print.banner.fallback`（含备打名）；成功后 `LastPrinterId` 为实际执行者；备打也不可用 → 继续重试至 `DeadLetter` |
| B19 | 二态门店（`EnableWorkflowState=false`）划单 `Stage=null`，规则 `Stage="*"` | 命中 `Stage="*"` 规则出单；幂等键含 `Stage="*"`；若门店仍有 `Stage=Prep` 规则 → 不命中（`StageModeMismatch` 由保存期拦截，运行期不跨模式误配） |
| B20 | 整桌划 8 条明细，规则模板 `OrderSummary` | 1 个 `PrintJob`（按 `OrderId` 聚），快照 `Totals.ItemCount=8`（涉及明细行数，非份数之和）；`ItemSummary` → 按 `MergeKey` 聚成 M 张；`ItemSlip` → 8 张；`ItemSummary` 标题 `TotalQty`=该品项跨桌 `Qty` 之和，行按桌台展开并合 `Qty` |
| B21 | `PrintRule.Trigger=None` 或档口无规则 / 规则停用 | 不生成 `PrintJob`、不报错、不作废既有任务（幂等键不存在）；自检不报错 |
| B22 | 模板 `BodyJson` 含 `Barcode` 节点 | 保存拒绝 `400 VALIDATION_FAILED Reason=TemplateNodeUnsupported:Barcode`；自检存量数据 `TEMPLATE_NODE_UNSUPPORTED`(高) |
| B23 | 引用模板 `LangMode=Dual`，规则保存时 `SecondaryLang` 缺省 / 等于生效主语言 | `400 VALIDATION_FAILED Reason=SecondaryLangRequired` / `SecondaryLangSameAsPrimary`（生效主语言 = `PrintRule.PrimaryLang ?? StoreConfig.MainLang` 参与比较） |
| B24 | 预览（`POST /Preview`）| 不写 `PrintJob`、不增加 `PrintIndex`、不改任何表；返回 PNG + `RenderMode`；同一请求两次结果字节一致（确定性） |
| B25 | 幂等唯一冲突的边界：软删 `PrintRule` 后同 `(StationId, Stage)` 新建 | 软删行仍占 `UX_PrintRule_Station_Stage` → 拒绝 `Reason=RuleAlreadyExistsSoftDeleted:{uid}`（提示先恢复）；不产生第二行 |
| B26 | 清空队列与在途竞态：`ClearQueue` 与 claim 同一毫秒 | 时间点判定以 DB `CreatedAt`（秒级）与 `QueueClearedAt`（秒级）比较：`CreatedAt < T` 才取消；`CreatedAt == T` 视为不早于清空点（照常出单）；先 claim 到的任务（已 `Printing`）不受影响 |
| B27 | 双语 `TableRow`（`OrderSummary`）`DualLayout=Parenthesis` | 表格行内**自动降级 `SecondLine`**（不出现列内括号）；`ItemNameBlock` 仍按 `Parenthesis` 内联 `（Kung Pao Chicken）` 且底边对齐 |

---

## 11. 未决问题（需 PM / 用户拍板）

| # | 问题 | 本方案默认（可先按此实现） | 需谁决定 |
|---|---|---|---|
| **Q1** | 部分划单：同明细同阶段第二次部分划单是否再自动出单？§16.6「同一菜同一阶段同一触发只自动打一次」与 v6.28「打印取本次份数」有张力 | 按 §16.6：**只首次自动打印**；后续可手动补打（补打 `PrintIndex+1`、`ReRender=true` 可取当前份数） | PM 确认后改 PRD 12 号一句 |
| **Q2** | C5：`PrintJob` 入队改为**同写事务**（PRD §16.6 现写「事务提交后异步生成任务」） | 按 §2 D10/D5 实现；请 PM 把 §16.6 该句改为「任务行与划单同事务落库（仅 INSERT），渲染与出纸异步」 | PM |
| **Q3** | 保留期：07 §9.20「Success 30 天 / DeadLetter 90 天」vs 12 号「60 天」 | 以 **60 天** 为准（`Success/Cancelled` 自动清；`Failed/DeadLetter` 不自动删） | PM 改 07 |
| **Q4** | 打印记录「状态流转时间线」（§16.7）需事件表，与「复用 4 表」约束冲突 | V1 只给时间戳字段 + 补打链；完整时间线 V1.1（届时评估 `PrintJobEvent` 表或复用 `OperationLog` 口径） | PM |
| **Q5** | 条码/二维码（`Barcode`/`Qr` 节点、`{{BarcodePosOrderNo}}`/`{{QrDetailId}}`）V1 是否实现 | **V1 不做**，校验期拒绝；V1.1 加（`Code128` 自实现或引小库） | 用户/PM |
| **Q6** | 备打切换后 `PrintJob.PrinterId` 是否改为备打 | 不改：`PrinterId` 恒为路由目标，`LastPrinterId` 记实际执行者；列表/详情按两者都能筛 | PM 默认采纳即可 |
| **Q7** | 后厨主语言字段与副语言来源 | 主语言默认 `StoreConfig.MainLang`（已存在）；`Dual` 时 `PrintRule.SecondaryLang`（打印机绑定层）显式必填（不自动取 `DefaultLang`） | 用户确认「门店后厨语言」= `MainLang` 即成立；v7.16 起语言随绑定选（模板语言无关） |
| **Q8** | 默认字体偏好：`zh-CN` 默认 `SimHei`（黑体）还是 `SimSun`（宋体）？`en-US` 默认 `Arial` | 默认 `SimHei`（热敏小字号黑体笔画更粗、更易读）；`zh-TW` 默认 `NotoSansTC` | 用户确认（一行改常量） |
| **Q9** | Windows 字体（宋体/黑体/微软雅黑/隶书/楷体/Arial）直接从 `%WINDIR%\Fonts` 加载（授权由门店 Windows 许可覆盖）还是要求门店把字体放 `%ProgramData%\Kds\fonts\` | 两者都支持，探测顺序「门店目录 → 系统字体 → 随包 Noto」；**不随包分发 Windows 字体** | 用户/法务确认即可 |
| **Q10** | `PrintRule` 软删行占用唯一索引（B25） | V1 不做「复活」，撞软删行给明确 `Reason` 提示先恢复（恢复入口 = 管理端规则页「显示已删除」→ 恢复按钮，`PUT IsEnabled=true`） | PM 确认交互，或在实现卡里定 |

---

## 12. 文档联动清单（供 PM 建文档卡/实现卡；本卡未改）

| 目标 | 要改什么 |
|---|---|
| `docs/Prd/KDS-07-数据库与数据字典.md` | §9.18 `PrintRule.Stage` 扩 `*` + 校验口径、`PrintRule` 加 `PrimaryLang/SecondaryLang`（语言在绑定层选）；§9.19 `PrintTemplate` 删 `Lang`、`BodyHtml`→`BodyJson`、加 `FontBindingsJson/LangMode/DualLayout`（**模板语言无关，不带 `PrimaryLang/SecondaryLang`**）、索引 3 处；§9.20 `PrintJob` 加 8 列 + 索引 2 处 + 清理策略改 60 天；附录 9A.8 索引 72→75 / 列数对账 |
| `docs/Prd/KDS-DDL-SQLite.sql` + `KDS-DDL-SqlServer.sql` | §9.4 的 ALTER 全部落进两文件（新库建表直接写终态，迁移脚本另附） |
| `docs/Prd/KDS-08-接口契约.md` | §10.5 端点表：补 E2 `GET /api/Print/Jobs/{jobId}/Payload`、E4 `POST /api/Terminal/{terminalId}/Print/Reprint`、A3 测试页、A4 ClearQueue、A5 规则 CRUD、A6 模板 CRUD、A7 Fonts、A10 详情、A11 Reprint 请求体、A12 自检新项；§10.6 加 4 个错误码（§9.8）+ 任务级 `ErrorCode` 白名单；§10.8 计数更新（REST 端点/方法数由 PM 核） |
| `docs/Prd/KDS-12-打印子系统.md` | §16.4.2 列宽表补 76mm；§16.5 补「字体按语言绑定 / 单语双语 / 渲染模式裁决 / 13 档↔dots 表」或新增 §16.11；§16.6「异步生成任务」口径（Q2）、保留期（Q3）、`ClearPrintQueue` 落 `PrinterConfig.QueueClearedAt`；§16.7 自检加 4 项、补打端点、详情无时间线（Q4）；§16.8 配置项加模板 5 列 |
| `docs/Prd/KDS-09-多语言与国际化.md` | §11.1 表里「打印模板 `PrintTemplate.Lang` 每类每语言一份」改为「模板语言无关；单/双类型在 `PrintTemplate.LangMode/DualLayout`，具体语言绑定在 `PrintRule.PrimaryLang/SecondaryLang`；字体按语言绑定 `FontBindingsJson`」；§11.2 打印行改为「按任务生成时快照 + 模板 `LangMode` + 规则语言解析」；语言包 key 计数（新增 §9.9 的 19 条） |
| `docs/Design/lang/*.json`（三语） | 新增 §9.9 的 `print.*` key（`zh-CN` 基准 + `en-US` + `zh-TW`，占位符命名式 `{name}`），并与既有 `print.print.*`/`print.ticket.*` 旧键去重/对齐（PM 语言包卡） |
| `docs/Prd/KDS-UI清单与原型说明.md` + 原型 | 管理端 **打印配置**页：打印机 CRUD（含 76mm、`RenderMode`、备打、清空队列）；**打印规则**页（Stage `*` 仅二态可见；绑定时选主/副语言 `PrimaryLang`/`SecondaryLang`）；**模板管理**页加「语言模式（单/双）+ 副语言排法 + 字体绑定（每语言一个 FontId 下拉，来源 `GET /Fonts` 灰显未安装）+ 预览」（模板语言无关，语言 tab 只作预览参数）；打印记录详情加补打链 |
| `docs/Prd/KDS-13-项目结构与附录.md` | 解决方案结构：`src/Kds.Printing/`（新建，含 `Fonts/Templates/Layout/Rendering/Snapshot/Queue/Delivery`）+ `tests/Kds.Printing.Tests/`；`Kds.Api` 引用 `Kds.Printing`；NuGet：`SkiaSharp` 3.x + `SkiaSharp.NativeAssets.Win32` |
| 测试归属（core-engine-design §6.5 / PRD §15） | `tests/Kds.Printing.Tests`：golden 图 + 折行/对齐/字号/字体回退/双语/渲染模式裁决/快照幂等；`tests/Kds.Api.Tests`：端点契约（claim 并发、回执、补打、清空队列、模板校验、字体语言校验）；`Kds.AcceptanceTests`：G1 门禁「打印模板渲染自检」跑 3 种子模板 × 58/76/80 × 单/双 × 默认字体，0 Error |
| 门禁对账 | G1 构建门禁加：3 种子模板渲染自检；索引计数 72→75；07 §9.17–9.20 列数对账；语言包新增 key 三语一致 |

---

*（完）*
