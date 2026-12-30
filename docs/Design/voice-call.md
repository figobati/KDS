# 语音叫号与 TTS 架构方案（叫号触发 + VoiceTemplate 模板渲染 + CallLog 记录 + 多语言播报）

> **卡**：t_3dfc198f（architect 架构方案卡）· **分支** `wt/t_3dfc198f`
> **产出**：本文件。**本卡只出方案 + 契约**，不改 `src/`、`docs/Prd/`、`schema/`、两份 DDL、`docs/Prd/prototype/`、语言包 json；实施由 PM 拆卡后按本文执行。
> **输入真值顺序**（冲突时按此裁决）：卡面「PRD 已定稿规格（不要推翻）」→ 本方案 §2 决策 → PRD v7.15 `KDS-04 §3.5.2–§3.5.5` / `KDS-07 §9.15a §9.15c §9.1 §9.2 §9.16` / `KDS-08 §10.5 §10.8.7` / `KDS-09 §11` → 已建 2 表 DDL + EF 实体/Configuration → 现有代码（`MasterSnapshot` / `LineCommandService` / `AdminEndpointPolicy` / `OperationLog`）。
> **代码现状（已核对）**：`VoiceTemplate` / `CallLog` 两表（DDL + 实体 + EF Configuration + `SeedData.SeedVoiceTemplatesAsync` 5 条 zh-CN 种子）已落地；`StoreConfig` 已有 `TtsProvider='Console' / CallCooldownSeconds=30 / CallQuietHours / CallAutoOnAllExpo=0 / TtsVolume=100 / TtsRate=0`；`TerminalConfig` 已有 `CurrentLang / EnableCall / EnableVoice / CallRepeatCount / SndCall`。**未落地**：`ITtsProvider` 及实现、渲染器/校验器、`POST /api/Terminal/{terminalId}/Call`、模板 CRUD/试播、`GET /api/Admin/CallLogs`、`Action=CallTable` 离线通道、`StageCompleteBatch` 本体（自动叫号挂点按「每条完成路径调用同一钩子」预留）。
> **范围**：V1 = 手动叫号 + 整桌自动叫号（`AllDone`）+ 模板渲染/校验/回退 + 5 场景模板 CRUD/试播/审计/回滚 + 多语言 + 冷却/静音/降级 + `Console`/`LocalSapi` 两个 TTS 实现。`Http`/门店自建回调仅留接口与开关不实现；`Timeout` / `Remind` / `SoldOut` **只做模板编辑与渲染，V1 不接触发点**（触发归 §4.4.3 超时提醒 / 催菜 / 沽清各自卡片）。

---

## 0. 方案摘要

1. **TTS 落点 = Master 进程（门店主机）一次播报，不向各屏分发语音**。`ITtsProvider` 契约按 PRD 草稿收口（`Kds.Core/Ports/Voice/`），实现放 `Kds.Infrastructure/Voice/`（**不新建项目**，§未决 Q5）：`ConsoleTtsProvider`（默认，只写日志 → `Skipped/NoTts`）、`LocalSapiTtsProvider`（**选 `System.Speech` 10.0.x / SAPI5**，离线出声）+ 预留 `Http`/`CustomWebhook` 只占开关名。**中文语音包口径**：不分发语音包，用 Windows 官方可选功能装 zh-CN SAPI 语音（`Microsoft Huihui Desktop`），启动/管理端自检列出已装语音与语言覆盖；缺语音 → `SpeakResult=Failed` + `ErrorMessage=TtsVoiceUnavailable:zh-CN`，业务不受影响。
2. **渲染器/校验器是 `Kds.Core/Voice/` 的纯函数（0 IO）**，被「叫号链路」「模板 Preview」「保存校验」三处共用一份真值：单遍扫描替换（替换值**不二次扫描**，防菜名注入）、8 变量白名单 + 场景矩阵 + 花括号配对（拒存）、`{DishNames}` 去重后最多 3 个 + `等 N 道`（**N = 去重后总数**，`tts.list.more` 语言包 key）、`{TableNos}` 用 `+` 连接、字数 = 样例渲染结果的文本元素数、预计秒数 = `Round(字数/5, 1)`、>60 字仅警告、>500 字拒存（DB 列上限）。**5 级回退链**按 PRD 顺序落在 `VoiceTemplateCache`（单例，保存即失效 + 30s TTL 兜底），**门店行 `IsEnabled=true` 即权威（含 `Body=""` → 停在此级不播报，不回落）**；「恢复内置默认」= 置 `IsEnabled=false`（PRD §9.15a 字段定义本义），保留 Body 可再启用/可回滚。
3. **叫号链路两阶段写 CallLog**：`POST /api/Terminal/{terminalId}/Call` 在进程内**按桌 64 条带锁**关键段里「1 次 `IX_CallLog_Cooldown` seek → 冷却命中返 200 `CALL_COOLDOWN`（不写行）→ 否则 INSERT `CallLog`（`SpeakResult=Skipped, SkipReason=NULL` = 待播）→ 释放锁 → 写 `VoiceCallQueue`（有界 Channel）」。后台单消费者 `VoiceDispatchService` 顺序播报（`CallRepeatCount` 1~5 次、单次 `SpeakTimeoutSeconds` 超时）→ **条件 UPDATE** 终值（`Success` / `Failed` + `ErrorMessage` / 不动静音跳过的行）。**API 立即返回**：TTS 失败/超时/进程崩溃都不阻塞、不回滚、不影响划单。`CallAutoOnAllExpo` 自动叫号在**划单提交后**的同一钩子 `CallService.TryAutoAllExpoAsync` 判定（该卡全部有效行 ∈ {Expo, Done} 且本次至少一行从 <Expo 推进），与手动叫号**共用同一把桌锁与同一冷却**。
4. **数据层只加 3 列**（两份 DDL 同步 + EF 迁移）：`VoiceTemplate.PreviousBody` / `PreviousIsEnabled`（1 步回滚，且「回滚的回滚」可逆，**不依赖 OperationLog**——SQL Server 侧 `BeforeState/AfterState` 仅 `nvarchar(200)`）；`CallLog.SkipReason`（区分静音/无 TTS/空模板/本屏语音关；`NULL` 兼作「待播未回填」标记）。审计走既有 `OperationLog`（`Action="ConfigChange"`，完整前后正文进 `Remark`，短摘要 ≤200 进 `BeforeState/AfterState`）。
5. **多语言**：播报语言 = 发起屏 `CurrentLang`（手动）/ `StoreConfig.DefaultLang`（自动）；变量值（菜名、桌台名）按**同一语言**走 §9.16 回退链解析；`EnableCall=0` → 按钮不渲染且端点 403；`EnableVoice=0` → 仅视觉反馈 + `Skipped/VoiceDisabled`；静音时段判定按 Master 本机时间 `[start, end)`，非法串整串忽略 + 自检 Error。**不新增 Hub 方法**（PRD 08 §10.5 计数不动），屏端视觉反馈来自 HTTP 响应 + 本地冷却倒计时。

---

## 1. 口径冲突与缺口盘点（本方案一次收口）

| # | 现状（出处） | 冲突 / 缺口 | 本方案裁决 |
|---|---|---|---|
| C1 | PRD 04 §3.5.3 草稿里有 `StoreConfig.CallTemplate`（JSON：`{"zh-CN":"…","en-US":"…"}`）+ 4 个变量；PRD 04 §3.5.4 + 07 §9.15a 已改成 `VoiceTemplate` 表 + 8 变量 + 5 级回退 | 同一节内两套模板载体并存，实现者必踩 | **以 `VoiceTemplate` 表为准**；`StoreConfig.CallTemplate` **不建列、不迁移**（07 §9.1 本就没有该列）。变量表以 §3.5.4 八变量为准 |
| C2 | 07 §9.15a 列了 `IsEnabled`「关闭则回退内置默认」与「空模板 = 不播报」 | 空 Body 是否回退？`IsEnabled=false` 与「删除」是否等价？ | `IsEnabled=true` 的行**权威**：`Body=""` → 停在本级、不播报、不回落；`IsEnabled=false` → 视为未配置、继续回退链。**「恢复内置默认」= 置 `IsEnabled=false`，不删行**（保留 Body，可再启用、可回滚） |
| C3 | 07 §9.15c `CallLog.SpeakResult` 说明里 `Skipped` 混合三种原因（静音 / 无 TTS / 空模板）；`ErrorMessage` 语义是「失败原因」 | 运营排查「为什么没出声」分不清 | 加列 `CallLog.SkipReason nvarchar(32) NULL`：`QuietHours` / `VoiceDisabled` / `TemplateEmpty` / `NoTts`；**`Skipped` + `SkipReason IS NULL` = 待播（TTS 未回填）** |
| C4 | 07 §9.15c 注「只增不改（除 TTS 结果更新）」+ 回调结果需要落回 | 若等 TTS 返回再插入：冷却锚点滞后 1~10s，连点会重复播报 | **两阶段**：INSERT（`Skipped`/`SkipReason=NULL`）+ 播完条件 UPDATE（`WHERE Uid=? AND SpeakResult='Skipped' AND SkipReason IS NULL`） |
| C5 | 04 §3.5.4「支持回滚到上一版」；07 §9.15a 只有 `Version`，无历史表；`OperationLog.BeforeState/AfterState` 在 SQL Server 侧上限 `nvarchar(200)` | 旧正文（≤500 字）无处可靠存放，回滚会截断 | `VoiceTemplate` 加 `PreviousBody nvarchar(500) NULL` + `PreviousIsEnabled bit NULL`；**回滚只回 1 步**（PRD 字面「回滚到上一版」），回滚本身也把当前值写入 `Previous*` → 可再回滚回去 |
| C6 | 04 §3.5.3「播报语言取该屏 `CurrentLang`」；07 §9.2 `TerminalConfig.EnableVoice`「是否开启语音播报（综合屏默认 false）」；07 §9.1 `StoreConfig.TtsProvider` 门店级 | 语音到底在哪台机器出声？多块屏 `EnableVoice=1` 会不会重复播？自动叫号「哪块屏」？ | 播报在 **Master 进程**（门店主机音箱）一次；`EnableVoice` = 「**由本屏发起的**叫号是否出声」；自动叫号是门店级规则：**不看任何屏的 `EnableVoice/EnableCall`**，语言取 `StoreConfig.DefaultLang` |
| C7 | 08 §10.5 只给 `POST /api/Terminal/{terminalId}/Call` 入参 `{TableId,OrderId,TableNo}` 与出参 `{CalledAt,RenderedText,CooldownSeconds}`；08 §10.8 只给 `GET /api/Admin/VoiceTemplates`、`PUT …/{kind}/{lang}`、`POST …/Preview` | 缺：`CallLogs` 分页契约、回滚/历史/恢复默认端点、`Call` 冷却与禁用的返回形状、模板列表形状 | §6 一次补齐（新增 4 个管理端点 + `Call` 响应含 `ErrorCode/Ignored/CooldownRemainingSeconds`），**不给 `PATCH`、不新增 Hub 方法** |
| C8 | 07 §9.1 `StoreConfig.CallQuietHours` 示例 `14:00-17:00`（单段、无跨夜、无非法口径） | 多段？跨午夜？写错了怎么办？ | 支持逗号分隔多段；`end<start` = 跨夜；`[start, end)` 左闭右开；**任一段非法 → 整串忽略（不静音）+ 自检 Error**（宁可吵到让人发现，不要整天哑） |
| C9 | `MasterSnapshot` 的 `StoreState` / `TerminalState` 没有 TTS/叫号字段；`LineState` 只有主语言菜名 | 叫号链路取配置/菜名会额外查库 | `StoreState` +7 字段、`TerminalState` +4 字段（§5.1）；菜名/桌台名按屏语言解析走 **≤2 次有界点查**（仅当模板用到变量时） |
| C10 | 08 §10.5 叫号响应无「冷却命中」表达；`ErrorCodeHttpStatus` 无 `CALL_COOLDOWN` | 屏端连点得到什么？ | 冷却命中 = **HTTP 200 + `ErrorCode="CALL_COOLDOWN"` + `Ignored=true` + `CooldownRemainingSeconds`**（对齐 `DUPLICATE_EVENT` 的 200 惯例）；`ErrorCodeHttpStatus` 白名单加 `CALL_COOLDOWN`→200 |

---

## 2. 关键决策总表

| # | 决策 | 选型 | 为什么不选另一个 |
|---|---|---|---|
| **D1** | 中文离线 TTS 引擎 | **`System.Speech` 10.0.x（SAPI5 桌面语音）**，`LocalSapiTtsProvider`；zh-CN 语音 = Windows 官方语音包自带的 **`Microsoft Huihui Desktop`**（`System.Speech` 实测枚举可见 `Name: Microsoft Huihui Desktop, Culture: zh-CN, Enabled: True`） | ① **`Windows.Media.SpeechSynthesis`（WinRT/OneCore）**：需把 `Kds.Api`/`Kds.Infrastructure` 的 TFM 从 `net10.0` 抬到 `net10.0-windows10.0.19041.0` + Windows SDK/CsWinRT 投影 → 构建链与测试宿主全要变，OneCore 语音与 SAPI 音色是两套库（`GetInstalledVoices` 找不到 OneCore 语音，自检/选声双口径）→ 否决；② **eSpeak NG**：GPLv3 传染 + 中文机械音质，商业分发不接 → 否决；③ **Piper / 本地 ONNX 模型**：随包 +50~150MB、中文自然度不稳定、需自带推理运行时 → 否决；④ **云端 TTS（讯飞/百度/Azure）**：断网即哑，违反「离线必须能叫号」→ 只作预留 (`HttpTts`)；⑤ `System.Speech` 的代价：只出 Windows 默认播放设备（见 D3）、语音包需管理员装一次（§3.3 给安装口径 + 自检） |
| **D2** | 语音包分发口径 | **不分发语音包**。随 Windows 语言/语音功能安装（设置 UI 或 `Add-WindowsCapability -Online -Name Language.Speech~~~zh-CN~0.0.1.0`，需管理员、可能需联网/镜像源）；`LocalSapiTtsProvider` 启动自检枚举 `GetInstalledVoices()` 列「语言 → 已装语音名」 | 把 SAPI 语音随包带 = 微软语音包无再分发授权；「没装语音就报错不吭声」= 现场查不出原因 → 自检 + `ErrorMessage=TtsVoiceUnavailable:{lang}` 把原因说清 |
| **D3** | `TtsRequest.OutputDevice` 口径 | **V1 是提示性字段**：`Console` 忽略；`LocalSapi` **恒出 Windows 默认播放设备**并记一次 `Information` 日志「OutputDeviceIgnored」；`Http`/自定义回调按原值透传。门店要指定音箱 = 在 Windows 里把该设备设为默认，或接门店广播系统（预留） | SAPI5 的 `SpeechSynthesizer` 没有「按设备播放」的公开 API（只能默认设备或写音频流，再自己接 WASAPI 枚举端点 → 引 COM/NAudio 级依赖，与「V1 轻量」冲突）。诚实写进契约，避免 coder 以为要硬做 |
| **D4** | 代码落点 | `Kds.Core/Ports/Voice/`（`ITtsProvider`/`TtsRequest`）+ `Kds.Core/Voice/`（渲染器、校验器、内置默认模板、变量矩阵、静音时段、字数/秒数——**纯函数 0 IO**）+ `Kds.Infrastructure/Voice/`（两个 Provider、Registry、模板缓存、有界队列 + `BackgroundService`、DI 扩展）+ `Kds.Api/Services/{CallService,VoiceTemplateAdminService}` + `Kds.Api/Endpoints/VoiceEndpoints.cs`。**不新建 `Kds.Voice` 项目**（§未决 Q5） | 新建项目要改 PRD §15 结构 + `Kds.sln` + `AGENTS.md`，收益只是目录对称；`Kds.Printing` 独立是因为 SkiaSharp 原生包 + 渲染器体量大，语音这层代码量约 1/5 且只依赖 `Kds.Core` 与 `System.Speech`（Windows-only，但包本身 `net10.0` 可编译） |
| **D5** | CallLog 两阶段写 | INSERT（`Skipped` + `SkipReason=NULL`）**同关键段内先落**（冷却锚点即时）→ 队列 → 后台条件 UPDATE 终值 | 先播后写：冷却窗口滞后、进程崩了一行都没有；同步等播：API 被 TTS 拖 1~10s，屏端视觉反馈「已叫号」变慢，违反「TTS 不阻塞」 |
| **D6** | 冷却并发竞态 | **进程内按 `TableId` 分 64 条带 `SemaphoreSlim`** 的关键段：锁内「查 `IX_CallLog_Cooldown` → 命中返回 → INSERT」；**单 Master 进程假设**（V1 架构本就是单 Master） | 不靠 DB 事务隔离：SQLite 无行锁、SQL Server 默认 READ COMMITTED 下两个并发读都看不到对方未提交行 → 仍会双写；不加唯一索引：冷却窗口是**滑动时间窗**，索引表达不了；`SELECT … WITH (UPDLOCK, HOLDLOCK)` 是 SQL Server 方言 → 违反「业务层不感知 DB 差异」 |
| **D7** | 自动叫号触发点 & 定义 | 划单**提交后**调 `CallService.TryAutoAllExpoAsync(orderId, tableId, terminalId, operatorName, now)`（`BumpAsync` / 将来 `StageCompleteBatch` / 离线 `ReportAction` 每条完成路径同一钩子）；判定 = 该卡（`OrderId × TableId`，D10）**全部有效行 ∈ {Expo, Done}** ∧ **本次至少一行从 <Expo 推进到 {Expo, Done}** ∧ `EnableWorkflowState=true` ∧ `CallAutoOnAllExpo=true` | ① 订单创建（`Pending→Expo`）不触发：默认关 + 防误报；② 报损/退菜/跨日清理导致的「都在 Expo」不触发（不是推进）；③ 撤销不触发；④ 放划单事务内：CallLog 是独立写，放事务内会把叫号失败耦合进划单回滚面（红线：TTS/叫号不影响业务） |
| **D8** | 自动叫号的语言/开关/归属 | 语言 = `StoreConfig.DefaultLang`；不看任何屏的 `EnableVoice/EnableCall`；`CallLog.TerminalId` = 完成最后一行的屏（仅归属，可空）；`OperatorName` = 该次划单操作人；`TemplateKind=AllDone`、`TriggerSource=AutoAllExpo`。与手动叫号**共用同一桌锁与同一冷却** | 用「最后那块屏的 `CurrentLang`」会让自动叫号的语言取决于**哪块屏凑巧划完最后一道**（切配屏英文、传菜屏中文 → 同店忽中忽英）；自动叫号是门店规则，语言取门店默认语言才确定 |
| **D9** | 校验错误的位置表达 | `PUT` 失败走既有信封 `VALIDATION_FAILED` + `Reason="<Code>@<Index>"`（如 `TemplateUnknownVariable@14`，`ErrorMessage` 含具体 token 与可用变量清单）+ 后续超界错误的 `Index` 逐条在 `Preview` 的 `Errors[]` 里给全；**编辑页实时错误/警告由 `POST …/Preview` 的 `Errors[]/Warnings[]`（带 `Index/Length`）返回** | 改失败信封加字段 = 破 08 §10.6 信封稳定性（既有 260 条 Api 测试与全部屏端都按三字段解析）；新增 `Validate` 端点 = 与 Preview 重复 |
| **D10** | 实时预览的实现 | **服务端单一真值**：编辑页 `POST /api/Admin/VoiceTemplates/Preview`（`Speak=false`，防抖 300ms）；前端**不实现**渲染规则 | JS 再写一份渲染器 = 两份规则必然漂移（`等 N 道`、分隔符、空值口径一改就不同步）；局域网 RTT <10ms，够「边打边变」 |
| **D11** | 字数 / 预计秒数口径 | 字数 = **样例渲染结果**的文本元素数（`StringInfo.LengthInTextElements`）；预计秒数 = `Math.Round(字数 / 5m, 1, AwayFromZero)`；**>60 字仅警告**（`TemplateLong`），`Body.Length > 500` **拒存**（DB 列上限） | 用模板原文长度：变量展开后可差 3~5 倍（`{DishNames}` 展开 3 道菜 20 字 vs 占位符 11 字符）；「字数/秒数」用户看的是耳朵听到的长度 |
| **D12** | 审计与回滚存储 | 审计写 `OperationLog`：`Action="ConfigChange"`、`Remark` = `VoiceTemplate:{Kind}/{Lang}` + 完整前后 JSON、`BeforeState/AfterState` = ≤200 字摘要、`DetailId/OrderId=null`、`OperatorName`=登录账号；回滚源 = `VoiceTemplate.Previous*`（**不读审计**） | 读审计回滚会被 SQL Server `nvarchar(200)` 截断（C5）；新建 `VoiceTemplateHistory` 表违反「复用已建表」；把完整正文塞 `BeforeState` 需改 29 张表共用列宽，影响面太大 |
| **D13** | 屏端视觉反馈 | 【叫号】点击 → **本地立即**显示 `已叫号 {TableNo}`（`scr.call.done`）+ 按钮进入 `CooldownSeconds` 倒计时置灰（防连点）；响应 `OK` 保持、`CALL_COOLDOWN` 用 `CooldownRemainingSeconds` 重置倒计时并提示 `scr.call.cooldown`；请求失败 → `scr.call.failed` + 允许重试。**不新增 Hub 方法** | 等服务端返回才显示 = 视觉反馈被网络/DB 拖慢；加 `VoiceCalled` Hub 方法 = 改 08 §10.5「11 个 Hub 方法」文档账，且其它屏看到并不改变行为 |
| **D14** | `EnableVoice=0` / `EnableCall=0` / `Console` 的语义 | `EnableCall=0`：按钮不渲染 + 端点 `403 TERMINAL_NOT_ALLOWED`（`Reason=EnableCallDisabled`）；`EnableVoice=0`：**照常写 CallLog**（`Skipped/VoiceDisabled`）只是不播；`TtsProvider=Console`：照常写 CallLog（`Skipped/NoTts`）、`TtsProvider="Console"` | `EnableCall=0` 时静默忽略请求 = 配置错了没人发现；`EnableVoice=0` 时连 CallLog 都不写 = 排查时「查无此行」与「跳过了」分不清 |
| **D15** | 预留 Provider 的落法 | `StoreConfig.TtsProvider` 值域 `Console` / `LocalSapi` / `Http` / `CustomWebhook`；运行时在 `TtsProviderRegistry` 找不到实现 → 当 `NoTts` 处理（`Skipped/NoTts`）+ 启动自检 `Warn: TTS_PROVIDER_NOT_IMPLEMENTED:{name}`；`Http` 的地址/密钥只走 `appsettings`/环境变量（`Kds:Voice:Http:EndpointUrl`、`KDS_VOICE_HTTP_KEY`），**不进 DB、不进日志** | 配置写错 Provider 名直接抛 = 一个错字让叫号全哑；把密钥放 DB = 违「不落明文凭据」 |
| **D16** | 字数写库/DTO 的类型细节 | `Body` 存渲染**前**模板原文（含 `{变量}`）；`CallLog.RenderedText` 存渲染**后**正文（≤500，超长截断记 Warning）；`Variables` 列 = 解析出的去重变量列表按出现顺序拼 `{A},{B}`（与 `SeedData` 现有种子格式一致） | 存渲染后正文当模板 = 模板不可复用；`Variables` 用 `,` 无括号会与旧种子格式不一致（已有 5 条种子是 `{TableNo},{TableNos},…` 带括号） |

---

## 3. ITtsProvider 契约落地

### 3.1 接口与数据类型（`src/Kds.Core/Ports/Voice/`，纯契约，零依赖）

```csharp
namespace Kds.Core.Ports.Voice;

/// <summary>TTS 提供者（PRD 04 §3.5.3 草稿收口）。Name 必须与 StoreConfig.TtsProvider 的值逐字相等。</summary>
public interface ITtsProvider
{
    /// <summary>线上名：<c>Console</c> / <c>LocalSapi</c>（预留：<c>Http</c> / <c>CustomWebhook</c>）。</summary>
    string Name { get; }

    /// <summary>播报一次。true = 已出声；false 或抛异常 = 未出声（调用方记 Failed）。实现必须尊重 ct。</summary>
    Task<bool> SpeakAsync(TtsRequest req, CancellationToken ct);
}

/// <summary>一次播报请求（字段与 PRD 草稿同名同默认值，只增 <see cref="CallLogUid"/> 便于日志串联）。</summary>
public sealed record TtsRequest(
    string Text,                 // 渲染后的播报文本（非空；空模板不会走到这里）
    string Lang,                 // BCP-47，手动叫号取发起屏 CurrentLang；自动叫号取 StoreConfig.DefaultLang
    int Volume = 100,            // 0~100，越界由实现夹紧
    int Rate = 0,                // -10~10，越界由实现夹紧（SAPI 原生就是这个区间）
    string? OutputDevice = null, // 提示性字段（D3）：LocalSapi 恒用 Windows 默认播放设备
    Guid? CallLogUid = null);    // 仅用于日志关联，不落库到 TtsRequest 相关表
```

**约定（写死，进单测）**：

| # | 约定 |
|---|---|
| T1 | `SpeakAsync` 返回 `false` 或抛任何异常 → 都视为 `Failed`；`ErrorMessage` = 异常 `Message`（截断 200 字）或 `"ProviderReturnedFalse"` |
| T2 | 实现**不得**修改 `TtsRequest`、不得再读 DB/配置（配置由调用方在构造 `TtsRequest` 时填好） |
| T3 | 实现必须响应 `ct`：取消后尽快返回（`LocalSapi` 调 `SpeakAsyncCancelAll()`），返回 `false` 或抛 `OperationCanceledException` |
| T4 | 超时由调用方（`VoiceDispatchService`）用 `CancellationTokenSource(SpeakTimeoutSeconds)` 控制，**实现不自带超时** |
| T5 | `ConsoleTtsProvider.SpeakAsync` 只写一次 `ILogger.LogInformation("[TTS/Console] …")` 并返回 `true`；**正常链路不会调到它**（`Console` 在派发前已被判成 `Skipped/NoTts`，见 §5.3 优先级） |

### 3.2 实现分层与各自范围（`src/Kds.Infrastructure/Voice/`）

| 实现 | `Name` | V1 | 范围（做什么 / 不做什么） |
|---|---|:--:|---|
| `ConsoleTtsProvider` | `Console` | ✅ **默认** | 只写日志（`lang/volume/rate/text/callLogUid`），**不出声**。`Console` 作为门店配置时**不进入派发**（`Skipped/NoTts`），保证「默认装完能跑通、不报错」 |
| `LocalSapiTtsProvider` | `LocalSapi` | ✅ 可选 | `System.Speech.Synthesis.SpeechSynthesizer`：① `Rate = clamp(req.Rate,-10,10)`；② `Volume = clamp(req.Volume,0,100)`；③ 选声：`GetInstalledVoices()` 取 `Enabled` 语音，先按 `VoiceInfo.Culture.Name == req.Lang` 精确匹配，再按语言前缀（`zh-*` / `en-*`）匹配，**都没有 → 抛 `InvalidOperationException("TtsVoiceUnavailable:{lang}")`**（不静默换音色去念外语）；④ `Speak(req.Text)` **纯文本**（不拼 SSML，防注入/转义坑），同步调用包在 `Task.Run` 里；⑤ `ct` 注册 → `SpeakAsyncCancelAll()`；⑥ **每次调用新建并 `Dispose` 合成器**（SAPI 状态无残留；首次初始化约 100ms 计入超时）；⑦ `OutputDevice` 忽略并记一次 `Information`（D3）。**不做**：设备选择、SSML、语速插值、非 Windows（`OperatingSystem.IsWindows()==false` → 抛 `PlatformNotSupportedException`，由单测跳过） |
| `HttpTtsProvider` | `Http` | 🔶 预留 | **只留名字与自检口径**：不注册实现；`TtsProviderRegistry` 查不到 → `Skipped/NoTts` + 自检 `Warn: TTS_PROVIDER_NOT_IMPLEMENTED:Http`。密钥口径：`KDS_VOICE_HTTP_KEY` 环境变量（或 OS 凭据存储），**不进 DB/日志/响应** |
| 门店自建回调 | `CustomWebhook` | 🔶 预留 | 同上；将来 = POST `{Text,Lang,Volume,Rate}` 到门店广播网关 |

**DI 注册（`Kds.Infrastructure/Voice/VoiceServiceCollectionExtensions.cs`，`AddKdsVoice()`）**

```csharp
services.AddSingleton<ITtsProvider, ConsoleTtsProvider>();
services.AddSingleton<ITtsProvider, LocalSapiTtsProvider>();   // 包 System.Speech 10.0.x；非 Windows 构造也不能抛，SpeakAsync 才判平台
services.AddSingleton<TtsProviderRegistry>();                   // IEnumerable<ITtsProvider> → Dictionary<string, ITtsProvider>（OrdinalIgnoreCase）
services.AddSingleton<VoiceTemplateCache>();                    // 模板缓存（§4.5）
services.AddSingleton<VoiceCallQueue>();                        // 有界 Channel（容量 VoiceOptions.QueueCapacity=64，满则 DropWrite + Warning）
services.AddSingleton<VoiceOptions>();                          // 绑定 appsettings "Kds:Voice"
services.AddSingleton<QuietHoursEvaluator>();                   // 纯函数也可 static
services.AddHostedService<VoiceDispatchService>();              // 单消费者后台播报（§5.4）
services.AddScoped<CallService>();                              // Kds.Api/Services
services.AddScoped<VoiceTemplateAdminService>();                // Kds.Api/Services
```

### 3.3 中文语音包口径（Win10 1809+ 离线可用）

| 项 | 口径 |
|---|---|
| 引擎 | `System.Speech` NuGet **10.0.x**（与 .NET 10 主版本一致；`lib/net10.0`，包内 `[SupportedOSPlatform("windows")]`，非 Windows 运行期抛，构建跨平台通过） |
| 中文语音 | Windows 官方 SAPI5 桌面语音 **`Microsoft Huihui Desktop`**（`Culture=zh-CN`），随「中文(简体)」语言/语音功能安装；**程序不分发语音文件** |
| 门店安装（二选一） | ① 设置 → 时间和语言 → 语音 → 管理语音 → 添加语音 → 中文(简体)；② 管理员 PowerShell：`Add-WindowsCapability -Online -Name Language.Speech~~~zh-CN~0.0.1.0`（需管理员；离线环境需 WSUS/镜像源） |
| 自检 | `GET /api/Admin/Voice/SelfCheck`（并入 `/api/Admin/Health/SelfCheck`，`Category="Voice"`）返回：`ActiveProvider`、`EffectiveProvider`、`InstalledVoices[]`（`Name/Culture/Enabled`）、`LangCoverage[]`（`zh-CN/en-US/zh-TW` 是否有可用语音）、`QuietHoursValid`、`CooldownSeconds`。缺失项给 `TtsVoiceUnavailable:{lang}`（`Warn`）——**不阻断启动**（PRD 红线：叫号失败不影响业务） |
| 选声规则 | 精确 `Culture.Name == Lang` → 语言前缀匹配（`zh-TW` 无专音色时可用 `zh-CN` 音色念繁体字面，可理解）→ 都没有则失败。`en-US` 在 Win10 1809+ 自带 `Microsoft Zira Desktop` |
| 失败表现 | `SpeakResult=Failed`，`ErrorMessage=TtsVoiceUnavailable:zh-CN`（或 `Timeout` / `PlatformNotSupported` / 异常首行），`SpeakResult` 之外的业务零影响 |

### 3.4 配置项落点（**不加列**：所需字段全部已存在）

| 配置 | 落点 | 默认 | 语义 |
|---|---|---|---|
| `TtsProvider` | `StoreConfig`（已建） | `Console` | `Console` / `LocalSapi` / `Http`（预留）/ `CustomWebhook`（预留）；未识别值 → `NoTts` + 自检 Warn |
| `TtsVolume` / `TtsRate` | `StoreConfig`（已建） | `100` / `0` | 门店级，所有播报共用；超界夹紧（Volume 0~100、Rate -10~10） |
| `CallCooldownSeconds` | `StoreConfig`（已建） | `30` | 同桌冷却秒；`0` = 不冷却（自担连点）；`<0` 视为 `0` |
| `CallQuietHours` | `StoreConfig`（已建） | `NULL` | `HH:mm-HH:mm` 逗号多段，§5.6 |
| `CallAutoOnAllExpo` | `StoreConfig`（已建） | `0` | 自动叫号总开关（`AllDone`） |
| `EnableCall` | `TerminalConfig`（已建） | `1` | 本屏【叫号】按钮与 `/Call` 端点开关 |
| `EnableVoice` | `TerminalConfig`（已建） | `1` | **本屏发起的**叫号是否出声（`Master` 模式旧义）；**`Screen` 模式语义改写见 `voice-screen-playback.md` C2 / D7**（本屏作为播报落点是否出声） |
| `CurrentLang` | `TerminalConfig`（已建） | `zh-CN` | **播报语言也是它**（模板语言 + 变量值语言） |
| `CallRepeatCount` | `TerminalConfig`（已建） | `1` | 本屏发起的叫号重复播报次数，夹紧 1~5。**v7.18 口径确认：维持 1~5 不变**——不按场景分开、不按每次叫号指定、不引入 `0 = 不播`（关闭用 `EnableVoice=false`）；`Screen` 模式取目标屏、`Master` 模式取发起屏；抢占打断第 i 次循环即止不续播（详见 `docs/Design/voice-playback-conflict-policy.md` §3.5 / C8 / D11） |
| `VoiceConflictPolicy`（v7.18） | `TerminalConfig`（v7.18 新增列） | `Queue` | 本屏作为播报落点时的冲突策略：`Queue` 排队（默认 = 现状）/ `Preempt` 抢占打断；仅 `VoiceOutput=Screen` 生效（`Master` 模式忽略、恒 `Queue`）；脏值读取归一化 `Queue` + 自检 `VOICE_CONFLICT_POLICY_INVALID`；屏端行为与判定口径见 `docs/Design/voice-playback-conflict-policy.md` §4.6 |
| `Kds:Voice:SpeakTimeoutSeconds` | `appsettings.json`（新增节，主机级） | `10` | 单次播报超时；超时 → `Failed` + `ErrorMessage=Timeout` |
| `Kds:Voice:QueueCapacity` | `appsettings.json` | `64` | 播报队列容量；满 → 丢弃新任务 + Warning（不阻塞端点） |
| `Kds:Voice:OutputDevice` | `appsettings.json` | `null` | 仅透传给将来的 `Http`/自定义回调（D3） |
| `Kds:Voice:Http:EndpointUrl` / `KDS_VOICE_HTTP_KEY` | 环境变量/`appsettings`（**不进 DB、不进日志**） | — | 预留，V1 不读也不校验 |

**投影扩展（`src/Kds.Api/Snapshot/`）**：`StoreState` 增加 `DefaultLang / TtsProvider / TtsVolume / TtsRate / CallCooldownSeconds / CallQuietHours / CallAutoOnAllExpo`（+7）；`TerminalState` 增加 `CurrentLang / EnableCall / EnableVoice / CallRepeatCount`（+4）。`SnapshotLoader.LoadAsync` 一并填充；管理端改这些配置后走既有 `ReloadProjectionAsync`（`AdminCommandService` 已如此）→ 叫号热路径 **0 次配置查库**。

---

## 4. 模板渲染器与校验器（`src/Kds.Core/Voice/`，纯函数）

文件：`VoiceVariables.cs`（白名单 + 场景矩阵 + 分隔符表）、`VoiceTemplateParser.cs`（切词，校验与渲染共用）、`VoiceTemplateRenderer.cs`、`VoiceTemplateValidator.cs`、`VoiceTemplateDefaults.cs`（内置默认 5×3）、`VoiceTemplateSample.cs`（样例数据 3 语言）、`VoiceTemplateMetrics.cs`（字数/秒数/摘要哈希）、`QuietHours.cs`。

### 4.1 变量白名单（8 项）与取值来源

| 变量 | 含义 | 取值来源 | 查询 | 空值口径 |
|---|---|---|---|:--:|---|
| `{TableNo}` | 本卡桌号 | ① `CallRequest.TableNo`（调用方内存值）② 快照 `LineState.TableNo` / `OrderDetail.TableNo` | 0 | `""` |
| `{TableNos}` | 联台桌号（`A05+A06`） | 该订单 `OrderTableRel(Status='Active')` 的 `TableCodeSnapshot`（空则 `DiningTable.TableCode`），按 `SortOrderSnapshot, TableId` 升序，`+` 连接；单桌 = 本桌号 | Q1 | `""` |
| `{TableName}` | 桌台名（优先于桌号 = 模板作者选择） | `DiningTable.TableName`（LocalizedText）按播报语言解析（§9.16 链）→ 空则取 `{TableNo}` | Q1 | → `{TableNo}` |
| `{DishNames}` | 菜名列表（§4.2） | 本卡明细：`OrderDetail LEFT JOIN DishItem`，`ItemName`（LocalizedText）按播报语言解析 → 缺 → `OrderDetail.DishName`；**排除 `WorkflowStage ∈ {Cancelled, Closed} ∪ {Void}`**；按 `LineNo` 升序，**按解析后菜名去重** | Q2 | `""` |
| `{DishName}` | 单个菜名（仅 `Timeout`/`SoldOut`） | 同上集合的第 1 个；`Timeout` = 触发超时那行（调用方传入），调用方未给则取第 1 个 | Q2 | `""` |
| `{DishCount}` | 涉及菜品数 | **去重后菜名总数**（= `{DishNames}` 的 N） | Q2 | `"0"` |
| `{GuestCount}` | 就餐人数 | `OrderHeader.GuestCount` | Q1 | `null`/`≤0` → `""` |
| `{StoreName}` | 门店名 | 快照 `Store.StoreName`（主语言解析值；V1 门店名视为单语，**不按屏语言重解析**） | 0 | `""` |

**有界查询（仅当模板用到相应变量才执行；同一次叫号内各 1 次，无循环 → 不构成 N+1）**

```sql
-- Q1（模板用到 {TableNos}/{TableName}/{GuestCount} 时才查）
SELECT h.GuestCount, r.TableId, r.TableCodeSnapshot, r.SortOrderSnapshot, t.TableCode, t.TableName
FROM OrderHeader h
LEFT JOIN OrderTableRel r ON r.OrderId = h.OrderId AND r.IsDeleted = 0 AND r.Status = 'Active'
LEFT JOIN DiningTable t  ON t.Uid = r.TableId
WHERE h.OrderId = @orderId
ORDER BY r.SortOrderSnapshot, r.TableId;

-- Q2（模板用到 {DishNames}/{DishName}/{DishCount} 时才查）
SELECT d.DetailId, d.LineNo, d.DishName, i.ItemName
FROM OrderDetail d
LEFT JOIN DishItem i ON i.Uid = d.DishItemId
WHERE d.OrderId = @orderId AND d.TableId = @tableId
  AND d.WorkflowStage NOT IN ('Cancelled', 'Closed', 'Void')
ORDER BY d.LineNo;
```

> 两条都是**方言中立** SQL（无 `TOP/LIMIT`、无日期函数、无拼接函数），SQLite / SQL Server 通用；走既有 Dapper 读路径（`ISqlDialect` 无需翻译）。`RenderedText` / `TableCodeSnapshot` 的**快照字段**（红线 8）用调用方内存值（`request.TableNo` / 快照），不为了填快照而查库。

### 4.2 `{DishNames}` 算法（写死，进单测）

```
输入：按 LineNo 升序的行 → 解析菜名 → 去重（保留首次出现顺序）→ D[0..N-1]
N == 0        → ""
N <= 3        → join(分隔符, D[0..N-1])
N >  3        → join(分隔符, D[0..2]) + 语言包 tts.list.more（{n} = N，总数）
分隔符        → zh-CN / zh-TW：`、`；其它语言：`, `
tts.list.more → zh-CN `等 {n} 道` / zh-TW `等 {n} 道` / en-US `and {n} more`
```

- `N = 总数`（不是剩余数）：「宫保鸡丁、米饭、例汤等 5 道」读作「一共 5 道」；选「剩余 2 道」会写成「等 2 道」与事实不符。
- 示例：`A05桌，{DishNames}已好，请取餐` + 5 道 → `A05桌，宫保鸡丁、米饭、例汤等 5 道已好，请取餐`；2 道 → `A05桌，宫保鸡丁、米饭已好，请取餐`。
- en-US：`Table A05, Kung Pao Chicken, Steamed Rice, Soup of the Day and 5 more ready`。

### 4.3 渲染算法（`VoiceTemplateRenderer.Render(template, vars, lang)`）

1. **单遍扫描**：`VoiceTemplateParser` 从左到右切 token（`Literal` / `Placeholder`），渲染只做一遍 `StringBuilder.Append`——**替换结果绝不再扫描**（菜名里含 `{TableNo}` 原样输出，防变量注入）★。
2. 白名单外的占位符（只可能来自手改库/旧数据）→ 替换成 `""` 并返回 `Warnings: TemplateUnknownVariable@{Index}:{token}`（同时 `ILogger.Warning`；**永不输出 `{X}` 原文**——三条核心原则之一）。
3. 值缺失 → `""`；不做「悬挂标点清理」（避免把正常文案改坏）。
4. 收尾：`Trim()`，把 `\r\n` / `\n` / `\r` / `\t` 折叠为单个空格（TTS 不吃换行）。
5. 输出 > 500 字（`CallLog.RenderedText` 列上限）→ 截断到 500 + `Warning`。

### 4.4 校验器（`VoiceTemplateValidator.Validate(kind, lang, body)`；返回 `Errors[]` / `Warnings[]`，每项 `{Code, Message, Index, Length}`）

| 校验 | `Code`（= `Reason` 前缀） | 级别 | 规则 |
|---|---|---|:--:|
| 花括号配对 | `TemplateBraceUnbalanced` | Error | 未闭合 `{`、孤立 `}`、嵌套 `{`（`{` 后未见 `}` 先遇 `{`）、空 `{}`、占位符内含空白（`{ TableNo }` 视为未知变量） |
| 变量白名单 | `TemplateUnknownVariable` | Error | `{X}` 的 `X` ∉ 8 项白名单；`Message` 附「可用变量：{TableNo}/{TableNos}/…」 |
| 变量与场景匹配 | `TemplateVariableNotAllowedInScene` | Error | 下表矩阵不允许该 `Kind` 使用该变量 |
| 硬长度 | `TemplateBodyTooLong` | Error | `body.Length > 500`（`VoiceTemplate.Body` 列上限） |
| 控制字符 | `TemplateControlChar` | Error | 含 `\r`/`\n`/`\t` 以外的 `char < 0x20` |
| 软长度 | `TemplateLong` | Warning | 样例渲染结果**字数 > 60**（`Message` 含预计秒数） |
| 空正文 | `TemplateEmpty` | Info（非错） | `body == ""` 允许；保存成功、渲染为空、叫号 `Skipped/TemplateEmpty` |
| 长度上限（存后） | — | — | `Body` 500 字符上限由 DB 列约束兜底，校验先拦 |
| 变量重复 | — | — | 允许（同一变量可出现多次，逐处替换） |

**场景 × 变量矩阵（真值；与 `SeedData.SeedVoiceTemplatesAsync` 现有 5 条种子的 `Variables` 逐格一致）**

| 变量 | `Call` | `AllDone` | `Timeout` | `Remind` | `SoldOut` |
|---|:-:|:-:|:-:|:-:|:-:|
| `{TableNo}` | ✅ | ✅ | ✅ | ✅ | ✅ |
| `{TableNos}` | ✅ | ✅ | ✅ | ✅ | ✅ |
| `{TableName}` | ✅ | ✅ | ✅ | ✅ | ✅ |
| `{DishNames}` | ✅ | ❌ | ✅ | ✅ | ❌ |
| `{DishName}` | ❌ | ❌ | ✅ | ❌ | ✅ |
| `{DishCount}` | ✅ | ✅ | ❌ | ❌ | ❌ |
| `{GuestCount}` | ✅ | ✅ | ✅ | ✅ | ✅ |
| `{StoreName}` | ✅ | ✅ | ✅ | ✅ | ✅ |

**字数 / 预计秒数**（`VoiceTemplateMetrics`）：`CharCount = new StringInfo(rendered).LengthInTextElements`；`EstimatedSeconds = Math.Round(CharCount / 5m, 1, MidpointRounding.AwayFromZero)`。空正文 → `CharCount=0, EstimatedSeconds=0.0`。

### 4.5 5 级回退链（`VoiceTemplateCache.Resolve(kind, lang)`）

| 级 | 来源 | 命中条件 | 命中后 |
|:-:|---|---|---|
| L1 | 门店行 `(StoreId, Kind, lang)` | 行存在 ∧ `IsEnabled=true` | 用其 `Body`（**含 `""`** → 停在这里：不播报，不向下回落） |
| L2 | 门店行 `(StoreId, Kind, StoreConfig.DefaultLang)` | `DefaultLang != lang` ∧ 行存在 ∧ `IsEnabled=true` | 用其 `Body`（`""` 同样终止） |
| L3 | **内置默认** `VoiceTemplateDefaults[kind][lang]` | `lang ∈ {zh-CN, en-US, zh-TW}` | 用内置正文 |
| L4 | **内置默认** `zh-CN` | `lang != zh-CN` | 用 zh-CN 内置正文 |
| L5 | 空 | 以上皆不中（如 `lang=ja-JP` 且 L1/L2 未配） | 不播报；`CallLog.SpeakResult=Skipped, SkipReason=TemplateEmpty, RenderedText=null` |

**内置默认模板（`VoiceTemplateDefaults`，编译期常量；与 `SeedData` 现有 zh-CN 种子同文）**

| Kind | zh-CN | zh-TW | en-US |
|---|---|---|---|
| `Call` | `{TableNo}桌，菜品已好` | `{TableNo}桌，菜品已好` | `Table {TableNo}, your dishes are ready` |
| `AllDone` | `{TableNo}桌，菜品已全部上齐` | `{TableNo}桌，菜品已全部上齊` | `Table {TableNo}, all dishes are served` |
| `Timeout` | `{TableNo}桌，{DishName}已超时` | `{TableNo}桌，{DishName}已逾時` | `Table {TableNo}, {DishName} is overtime` |
| `Remind` | `{TableNo}桌，请注意催菜` | `{TableNo}桌，請注意催菜` | `Table {TableNo}, please check the order` |
| `SoldOut` | `{DishName}已售完` | `{DishName}已售完` | `{DishName} is sold out` |

**样例数据（`VoiceTemplateSample`，预览/保存校验共用，3 语言一致语义）**

| 变量 | zh-CN | zh-TW | en-US |
|---|---|---|---|
| `TableNo` | `A05` | `A05` | `A05` |
| `TableNos` | `A05+A06` | `A05+A06` | `A05+A06` |
| `TableName` | `鸟语花香桌` | `鳥語花香桌` | `Flower Room` |
| `DishNames` | `宫保鸡丁`、`米饭`、`例汤`、`青菜`、`红烧肉` | `宮保雞丁`、`米飯`、`例湯`、`青菜`、`紅燒肉` | `Kung Pao Chicken`、`Steamed Rice`、`Soup of the Day`、`Green Vegetables`、`Braised Pork` |
| `DishName` | `宫保鸡丁` | `宮保雞丁` | `Kung Pao Chicken` |
| `DishCount` | `5` | `5` | `5` |
| `GuestCount` | `4` | `4` | `4` |
| `StoreName` | `思乐餐厅` | `思樂餐廳` | `Sile Restaurant` |

**缓存（`VoiceTemplateCache`，单例）**：启动时加载该门店全部 `VoiceTemplate` 行（几十行）+ 合并内置 → 内存字典 `(Kind, Lang) → (Body, IsEnabled)`。失效：`Invalidate()`（保存/恢复默认/回滚后立即调用，下次 `Resolve` 同步重建）+ **30 秒 TTL 兜底**（防外部直接改库）。`Resolve` 不查库；重建 = 1 次 `SELECT * FROM VoiceTemplate WHERE StoreId=@s`。

---

## 5. 叫号触发链路

### 5.1 手动叫号时序（`POST /api/Terminal/{terminalId}/Call`）

```
屏端点击【叫号】                         (本地立即: 显示 已叫号 A05 + 按钮倒计时置灰)
   │  POST /api/Terminal/{terminalId}/Call  { TableId, OrderId, TableNo, OperatorName? }
   ▼
CallService.CallAsync(terminalId, request, now, ct)
 1) 终端校验（内存快照，0 查库）
      !TryGetTerminal            → 401 UNAUTHORIZED (Reason=TerminalNotFound)
      !IsEnabled                → 403 TERMINAL_DISABLED
      !EnableCall               → 403 TERMINAL_NOT_ALLOWED (Reason=EnableCallDisabled)
 2) 入参校验
      TableId == Guid.Empty / OrderId == Guid.Empty → 400 VALIDATION_FAILED
      快照中该订单无有效行（不存在/已完结）→ 404 ORDER_NOT_FOUND
      订单存在但 TableId 不在其 Active 关联里 → 400 VALIDATION_FAILED (Reason=TableNotInOrder)
 3) 组渲染上下文「按模板变量集按需取」
      lang = terminal.CurrentLang
      resolved = templates.Resolve("Call", lang)     // 5 级回退链
      若 resolved 为空 → 不取值、不播报（仍走 4 冷却+写行，SkipReason=TemplateEmpty）
      否则按模板用到的变量执行 Q1 / Q2（0~2 次点查）→ VoiceRenderContext
 4) 【关键段：striped lock = tableId 取 64 条带之一】
      a) 冷却：cooldown = max(0, store.CallCooldownSeconds)
         cooldown > 0 时 1 次 seek：
           SELECT CreatedAt FROM CallLog
           WHERE StoreId=@s AND TableId=@t AND CreatedAt > @now - cooldown
           ORDER BY CreatedAt DESC  LIMIT 1 / TOP 1     -- 走 IX_CallLog_Cooldown
         命中 → 释放锁，返回 200 { ErrorCode:"CALL_COOLDOWN", Ignored:true,
                                   CooldownRemainingSeconds = ceil(命中行.CreatedAt + cooldown - now) }
                 ★ 不写 CallLog（冷却命中不留行）
      b) 渲染：rendered = Renderer.Render(resolved.Body, ctx, lang)（空模板时 rendered = ""）
      c) 决定声源跳过原因（§5.3 优先级）→ skipReason / providerName / repeat
      d) INSERT CallLog 一行（单条 INSERT，无事务包裹）：
           Uid=new, StoreId, OrderId, TableId, TableCodeSnapshot=request.TableNo ?? 快照桌号,
           TerminalId, OperatorName, TriggerSource="Manual", RenderedText=rendered(空模板时 null),
           TemplateKind="Call", Lang=lang, TtsProvider=providerName(跳过时也可填 Console/实际名),
           SpeakResult="Skipped", SkipReason=skipReason(要播时 = NULL), ErrorMessage=null,
           BusinessDate=BusinessDateOf(now, store.BusinessDayStartHour), CreatedAt=now
    释放锁
 5) skipReason == NULL → queue.Enqueue(job { CallLogUid, Text, Lang, Volume, Rate, OutputDevice, Repeat })（非阻塞；满则丢 + Warning）
 6) 返回 200 { ErrorCode:"OK", Uid, CalledAt:now, RenderedText:rendered, Lang, TemplateKind:"Call",
                SpeakResult:"Skipped"(初值), CooldownSeconds:cooldown,
                CooldownRemainingSeconds:0, Ignored:false }
```

**请求/响应契约（贴实现卡原文）**

```jsonc
// POST /api/Terminal/{terminalId:guid}/Call     （对齐 08 §10.5；新增均为可选字段）
{
  "TableId": "7f1a0000-0000-0000-0000-000000000001",   // 必填；桌台 Uid（本卡）
  "OrderId": "8f2e0000-0000-0000-0000-000000000002",   // 必填；订单 Uid
  "TableNo": "A05",                                     // 可选（PRD 必填，服务端容忍缺省 → 快照兜底）；用作 TableCodeSnapshot 与 {TableNo}
  "OperatorName": "张三"                                // 可选；落 CallLog.OperatorName
}

// 200 OK（叫号已受理；是否出声由后台 TTS 决定，屏端不等）
{
  "ErrorCode": "OK",
  "Uid": "c0a1...",                       // CallLog.Uid（排查用；屏端可忽略）
  "CalledAt": "2026-12-26T12:00:00+08:00",
  "RenderedText": "A05桌，宫保鸡丁、米饭已好，请取餐",   // 空模板时 = ""
  "Lang": "zh-CN",
  "TemplateKind": "Call",
  "SpeakResult": "Skipped",               // 入队时初值（终值在 CallLog 里）
  "CooldownSeconds": 30,
  "CooldownRemainingSeconds": 0,
  "Ignored": false
}

// 200 冷却命中（不写 CallLog；屏端按 CooldownRemainingSeconds 重置倒计时 + 提示 scr.call.cooldown）
{ "ErrorCode": "CALL_COOLDOWN", "Uid": null, "CalledAt": null, "RenderedText": null, "Lang": "zh-CN",
  "TemplateKind": "Call", "SpeakResult": "Skipped", "CooldownSeconds": 30,
  "CooldownRemainingSeconds": 21, "Ignored": true }
```

**失败信封**：`401 UNAUTHORIZED`（终端不存在）· `403 TERMINAL_DISABLED` · `403 TERMINAL_NOT_ALLOWED`（`Reason=EnableCallDisabled`）· `400 VALIDATION_FAILED`（`Reason=MissingTableId|MissingOrderId|TableNotInOrder`）· `404 ORDER_NOT_FOUND` · `500 INTERNAL_ERROR`（DB 不可用，连 CallLog 都写不进——屏端已先做过本地视觉反馈，提示失败可重试）。

**离线补发通道**：`POST /api/Terminal/{terminalId}/Action`（与 `/ReportAction`）的 `Action="CallTable"`（08 §10.5.3 已列）→ 载荷同上、走**同一个 `CallService.CallAsync`**；幂等由冷却窗口兜底（`ClientEventId` 不落 `CallLog`；`CooldownSeconds=0` 时离线重放可能多播——在自检 `Warn: CallCooldownZero` 提示，§未决 Q6）。

### 5.2 自动叫号（`CallAutoOnAllExpo` → `AllDone`）

```csharp
// Kds.Api/Services/LineCommandService.cs：ApplyBumpAsync 提交 + 快照更新 + Publish 之后（BumpAsync 末尾）
await callService.TryAutoAllExpoAsync(orderId, tableId, terminalId, request.OperatorName, now, cancellationToken)
     .ConfigureAwait(false);   // 内部全 catch：任何异常只记 Warning，绝不影响划单返回
```

`TryAutoAllExpoAsync(orderId, tableId, terminalId?, operatorName?, now, ct)` 判定顺序（任一不中即返回，不写行）：

| # | 条件 | 不满足时 |
|:-:|---|---|
| 1 | `store.EnableWorkflowState == true`（二态门店没有 Expo 概念） | 返回 |
| 2 | `store.CallAutoOnAllExpo == true` | 返回 |
| 3 | 快照中该卡（`OrderId × TableId`）**有效行**（排除 `Cancelled/Closed/Void`）全部 `WorkflowStage ∈ {Expo, Done}`，且**至少 1 行**；且本次划单**至少一行从 <Expo 推进到 {Expo, Done}**（判法见下） | 返回 |
| 4 | 模板解析 `Resolve("AllDone", store.DefaultLang)`；非空时按模板变量集执行 Q1/Q2 渲染，并按 §5.3 优先级定 `skipReason / providerName` | — |
| 5 | 【桌锁关键段，与 §5.1 步骤 4 同一组 64 条带、同一 30s 冷却】冷却命中（同 §5.5 查询，任意 `TriggerSource`）→ 释放锁返回 | 冷却命中 → 丢弃（不写行） |
| 6 | 锁内 INSERT `CallLog`（`TriggerSource="AutoAllExpo"`, `TemplateKind="AllDone"`, `Lang=DefaultLang`, `TerminalId=本屏`, `OperatorName=本次操作人`, `TableCodeSnapshot=快照桌号`）→ 释放锁 → `skipReason==NULL` 时入队 | — |

> 渲染放在锁外（Q1/Q2 是只读点查，不参与竞态）；锁内只做「冷却复查 + 单条 INSERT」，与手动叫号关键段等长。

**「本次推进」怎么判（不新增状态的实现口径）**：`BumpPolicy` 返回的 `plan.FromStage / plan.ToStage` 已在手（`BumpAsync` 内即可见）。钩子签名改为 `TryAutoAllExpoAsync(orderId, tableId, fromStage, toStage, terminalId, operatorName, now, ct)`：仅当 `fromStage ∈ {Pending, Prep, Cook}` ∧ `toStage ∈ {Expo, Done}` 才继续判定（其它划单直接返回）；批量划（`StageCompleteBatch`）逐行有 `plan` → 只要本次有任意一行满足该跃迁就判一次（**一次划单最多触发 1 次**）。撤销、报损、退菜、跨日清理不调此钩子。

**为什么不与手动叫号合并成「同一触发源」**：`CallLog.TriggerSource` 已有 `Manual` / `AutoAllExpo` 两值，必须可区分；但**共用冷却**——刚自动叫过 30 秒内再手动点 → `CALL_COOLDOWN`（防同一桌连续被喊两遍）。

### 5.3 跳过原因与优先级（决定 `SpeakResult/SkipReason/TtsProvider`，手动与自动一致）

| 顺序 | 条件 | `SpeakResult` | `SkipReason` | `TtsProvider` 列 | 是否入队 |
|:-:|---|---|---|---|:--:|
| 1 | 模板解析为空（L5）或 `Body=""` | `Skipped` | `TemplateEmpty` | `null` | 否 |
| 2 | 静音时段命中（§5.6） | `Skipped` | `QuietHours` | `null` | 否 |
| 3 | 手动叫号 ∧ `!terminal.EnableVoice`（自动叫号**不判**此项） | `Skipped` | `VoiceDisabled` | `null` | 否 |
| 4 | `store.TtsProvider` 取不到已注册实现：`Console` / `Http` / `CustomWebhook` / 未识别值 | `Skipped` | `NoTts` | 配置原值（如 `Console`） | 否 |
| 5 | 否则（`LocalSapi` 已注册） | `Skipped`（待播） | `NULL` | `LocalSapi` | ✅ 入队 |

> 顺序里「空模板」最优先：没有文案就无所谓静音/开关；`NoTts` 在 `VoiceDisabled` 之后：本屏明确关语音时原因归「本屏」，不归「门店没配引擎」。

### 5.4 TTS 派发队列（`VoiceCallQueue` + `VoiceDispatchService`）

```csharp
public sealed record VoiceJob(Guid CallLogUid, string Text, string Lang, int Volume, int Rate,
                              string? OutputDevice, int RepeatCount, string ProviderName);

// 入队（CallService 调；非阻塞）
public bool TryEnqueue(VoiceJob job);   // Channel.CreateBounded<VoiceJob>(new BoundedChannelOptions(QueueCapacity)
                                        //   { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true })
```

`VoiceDispatchService : BackgroundService`（单消费者，串行 → 不会两段语音叠音）：

```
foreach job in reader.ReadAllAsync(stoppingToken):
    ok = true; err = null
    for i in 1..clamp(job.RepeatCount, 1, 5):
        if !ok break
        using cts = CreateLinkedTokenSource(stoppingToken); cts.CancelAfter(SpeakTimeoutSeconds)
        try   { ok = await provider.SpeakAsync(new TtsRequest(job.Text, job.Lang, job.Volume, job.Rate, job.OutputDevice, job.CallLogUid), cts.Token); if !ok err = "ProviderReturnedFalse"; }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { ok=false; err="Timeout"; }
        catch (Exception ex) { ok=false; err=FirstLine(ex.Message); }
    // 条件 UPDATE（只回填「待播」行；静音/无 TTS 行永不被覆盖）
    UPDATE CallLog SET SpeakResult=@r, ErrorMessage=@e, TtsProvider=@p
    WHERE Uid=@uid AND SpeakResult='Skipped' AND SkipReason IS NULL
      -- @r = ok ? "Success" : "Failed"; @e = ok ? null : Truncate(err,200)
    // 失败只记 Warning 日志；UPDATE 自身异常也只记 Warning（不重试、不抛出循环）
```

- **重复次数** = 发起屏 `TerminalConfig.CallRepeatCount`（夹紧 1~5）；任一第 i 次失败即停（不「失败还继续念」）；次数之间**无额外间隔**（SAPI `Speak` 本身返回即念完）。
- **冲突策略（v7.18）**：`Queue`（默认）沿用本节单消费者串行；`Preempt`（抢占打断）见 `docs/Design/voice-playback-conflict-policy.md`（`VoiceJob`/`VoicePlayDto` 尾 +`ConflictPolicy`；`Master` 模式忽略策略、恒 `Queue`；抢占发生在屏端，Master 派发侧无逻辑变化）。
- **状态机**：`Skipped+SkipReason NULL`（待播）→ `Success` / `Failed`；**不设 Pending 枚举值**（PRD 枚举只有三值，只增不改）。
- **崩溃语义**：进程在回填前退出 → 该行永远停在「待播」（`Skipped` + `SkipReason NULL`）→ 管理端叫号记录按此可识别；**不补播**（重启不重放叫号：重放喊错时点比没喊更糟）。
- **可测性**：`ITtsProvider` 由 DI 注入，测试用 `RecordingTtsProvider`（记录 `TtsRequest[]`、可返回 false/抛异常/延迟）验证「不阻塞、失败降级、重复次数、超时」。

### 5.5 冷却判定与并发竞态

| 项 | 口径 |
|---|---|
| 查询 | `SELECT CreatedAt FROM CallLog WHERE StoreId=@s AND TableId=@t AND CreatedAt > @since ORDER BY CreatedAt DESC`（取 1 行）→ **range seek `IX_CallLog_Cooldown (StoreId, TableId, CreatedAt)`**，反序扫 1 行即止；`@since = now.AddSeconds(-cooldown)`（**严格大于**：整 30.000 秒时冷却已过） |
| 消耗 | 任意 `TriggerSource` / 任意 `SpeakResult`（静音时段也叫过 = 计入冷却，避免静音与解除边界连喊）；`TableId IS NULL` 的行不参与（无桌台叫号不冷却） |
| 冷却查询位置 | **不在**屏幕推送/轮询热路径（红线 1 只管推送）；只在用户点【叫号】/自动叫号时 1 次 seek |
| 并发 | 进程内**64 条带 `SemaphoreSlim(1,1)`**（索引 = `(uint)TableId.GetHashCode() % 64`，只锁「检查 + INSERT」，不含渲染与网络）；`CallAutoOnAllExpo` 与手动共用同锁。两屏同毫秒叫同一桌 → 恰 1 行写入，另一请求收 `CALL_COOLDOWN` |
| 单进程前提 | V1 架构 = 单 Master（`KdsApiHost` 单实例）。**不支持多 Master**：多实例下带锁不跨进程，会出现双播（列入 §11 不动清单） |
| 异常 | 冷却查询本身失败（DB 不可用）→ 按「无冷却」继续，INSERT 会同时失败 → 返回 `500 INTERNAL_ERROR`（不会「因查不到冷却就放行播报」） |

### 5.6 静音时段（`Kds.Core/Voice/QuietHours.cs`，纯函数）

| 项 | 口径 |
|---|---|
| 语法 | 逗号（`,`）分隔多段，每段 `HH:mm-HH:mm`（24 小时制、2 位补零）；`CallQuietHours` 空/`NULL` = 不静音 |
| 判定区间 | `[start, end)` 左闭右开；`end > start` 同日段；`end < start` 跨夜（如 `22:00-02:00`）；`end == start` 视为非法 |
| 参照时钟 | Master 本机本地时间 `now.ToLocalTime().TimeOfDay`（门店一套时区，与营业日同源） |
| 非法串 | **任一段非法 → 整串忽略（不静音）** + `ILogger.Warning` + 自检 `Error: VoiceQuietHoursInvalid`（宁可吵到人发现，不要整天哑） |
| 边界例 | `14:00-17:00`：`14:00:00` 静音、`16:59:59` 静音、`17:00:00` **不**静音 |
| 静音后果 | 仍写 `CallLog`（`SpeakResult=Skipped, SkipReason=QuietHours`，且带 `RenderedText`）；**不占冷却**？——**占**（§5.5：任意行计入冷却） |
| 试播 | `Preview(Speak=true)` **不受**静音约束（管理员显式动作），不写 `CallLog` |

### 5.7 视觉反馈（屏端 `app.html` 契约，页面由 coder 落地）

| 项 | 规格 |
|---|---|
| 按钮 | 卡尾左【叫号】（次级样式，§3.5.2）；`EnableCall=0` 或只读屏 → **整条不渲染** |
| 点击瞬间 | ① 卡片/顶栏 toast `已叫号 {TableNo}`（`scr.call.done`，绿色）；② 按钮置灰 + 显示剩余秒 `({n}s)`，本地每秒自减（不发请求），到 0 恢复；③ 若已过 `EnableOperate`/离线态 按 §3.6 禁用规则走 |
| 响应 `OK` | 保持「已叫号」状态（3 秒后自动消失）；若 `CooldownSeconds=0` 则按钮立即恢复 |
| 响应 `CALL_COOLDOWN` | 用 `CooldownRemainingSeconds` 重置倒计时；toast 改 `叫号太频繁，请 {s} 秒后再试`（`scr.call.cooldown`，黄） |
| 失败（网络/500/403） | toast `叫号失败，请重试`（`scr.call.failed`，红）；按钮不置灰、可重试；403 `EnableCallDisabled` → 本地隐藏按钮直到配置刷新 |
| 语义 | 视觉反馈与 TTS **完全解耦**：`RenderedText` 为空（空模板/静音）也照样显示「已叫号」 |

---

## 6. 模板 CRUD 端点 + 审计 + 回滚

### 6.1 端点清单与鉴权

| 方法 | 路径 | 鉴权（`AdminEndpointPolicy`） | 说明 |
|---|---|---|---|
| `GET` | `/api/Admin/VoiceTemplates` | `RequireAdminSession`（**新 GET 端点一次到位**，不回改既有 GET） | 5 场景 × 3 语言矩阵 + 内置默认 + 变量表 + 样例 |
| `PUT` | `/api/Admin/VoiceTemplates/{kind}/{lang}` | `RequireAdminPermission(ConfigEdit)`（P08）+ `X-Kds-Request: 1` | 保存（含校验、审计、缓存失效） |
| `DELETE` | `/api/Admin/VoiceTemplates/{kind}/{lang}` | 同上 | **恢复内置默认** = 置 `IsEnabled=false`（不删行） |
| `POST` | `/api/Admin/VoiceTemplates/Preview` | 同上（`Speak=true` 有实际发声副作用 → 按写端点要求会话 + CSRF + `ConfigEdit`） | 渲染 + 校验 + 可选试播；**不写任何表** |
| `POST` | `/api/Admin/VoiceTemplates/{kind}/{lang}/Rollback` | 同上 | 回滚到上一版（`Version+1`） |
| `GET` | `/api/Admin/VoiceTemplates/{kind}/{lang}/History?limit=20` | `RequireAdminSession` | 审计历史（读 `OperationLog`） |
| `GET` | `/api/Admin/CallLogs?businessDate=&tableId=&page=&pageSize=` | `RequireAdminSession` | 叫号记录（08 §10.8.7 补契约） |
| `GET` | `/api/Admin/Voice/SelfCheck` | `RequireAdminSession` | 自检（§3.3；同时并入 `/api/Admin/Health/SelfCheck` 的 `Voice` 类） |

### 6.2 `GET /api/Admin/VoiceTemplates`

```jsonc
{
  "Kinds": ["Call", "AllDone", "Timeout", "Remind", "SoldOut"],
  "Langs": ["zh-CN", "en-US", "zh-TW"],          // V1 支持语言（= 语言包三语）
  "DefaultLang": "zh-CN",                          // StoreConfig.DefaultLang（回退第二级）
  "Variables": [                                   // 8 项；按钮/说明区数据源
    { "Token": "{TableNo}", "Scenes": ["Call","AllDone","Timeout","Remind","SoldOut"], "SampleValue": "A05" }
    // … 其余 7 项
  ],
  "Samples": { "zh-CN": { /* §4.5 样例数据：TableNo/TableNos/TableName/DishNames[]/DishName/DishCount/GuestCount/StoreName */ },
               "en-US": { … }, "zh-TW": { … } },
  "Items": [                                       // 5 × 3 = 15 行，固定顺序 Kind 升序 × Lang 升序
    {
      "TemplateKind": "Call", "Lang": "zh-CN",
      "Source": "Custom",           // Custom（有启用行）| Disabled（有行但 IsEnabled=false）| Builtin（无行）
      "Body": "{TableNo}桌，菜品已好",   // 生效正文（回退链解析结果；空串 = 该场景不播报）
      "IsEnabled": true,            // 行是否存在启用；Source=Builtin 时恒 true
      "Version": 3,                 // 无行 = 0
      "Variables": ["{TableNo}"],   // 解析出的去重变量（出现顺序）
      "UpdatedAt": "2026-12-20T10:00:00+08:00", "UpdatedBy": "owner",   // 无行 = null
      "CharCount": 9, "EstimatedSeconds": 1.8, "Warnings": [],            // 按 §4.4 口径（样例渲染："A05桌，菜品已好" = 9 字）
      "BuiltInBody": "{TableNo}桌，菜品已好",  // 内置默认（本语言；本语言无内置时为 zh-CN 内置，附 BuiltInLang）
      "BuiltInLang": "zh-CN",
      "HasPrevious": true, "PreviousVersion": 2, "PreviousBody": "{TableNo}桌,菜品已好"  // 无 = false/null
    }
    // … 其余 14 行
  ]
}
```

`Source` 语义：`Custom` = 该语言行 `IsEnabled=true`（L1 命中）；`Disabled` = 有行但 `IsEnabled=false`（走回退，可再启用）；`Builtin` = 无行（L3/L4 命中）。编辑页「未配置 / 已自定义」标记直接用 `Source`。

### 6.3 `PUT /api/Admin/VoiceTemplates/{kind}/{lang}`

```jsonc
// 请求（必须带 X-Kds-Request: 1）
{ "Body": "{TableNo}桌，{DishNames}已好，请取餐",   // 必填（可为 "" = 该场景不播报）；null → 400
  "IsEnabled": true,                                  // 可选，缺省 true
  "ExpectedVersion": 3 }                              // 可选；0/缺省 + 无行 = 首次新建（Version=1）；有行时不传 = 不做乐观锁

// 200 OK
{ "ErrorCode": "OK", "TemplateKind": "Call", "Lang": "zh-CN", "Source": "Custom",
  "Body": "{TableNo}桌，{DishNames}已好，请取餐", "IsEnabled": true, "Version": 4,
  "Variables": ["{TableNo}", "{DishNames}"], "CharCount": 26, "EstimatedSeconds": 5.2,
  "Warnings": [], "UpdatedAt": "2026-12-26T12:10:00+08:00", "UpdatedBy": "owner",
  "PreviousVersion": 3, "PreviousBody": "{TableNo}桌，菜品已好" }
```

| 情形 | 结果 |
|---|---|
| `kind` ∉ 5 值 | `400 VALIDATION_FAILED` `Reason=InvalidTemplateKind` |
| `lang` ∉ `{zh-CN,en-US,zh-TW}` 或不合 BCP-47 `^[a-z]{2}-[A-Z]{2}$` | `400 VALIDATION_FAILED` `Reason=InvalidLang` |
| 校验 `Errors` 非空 | `400 VALIDATION_FAILED`，`Reason="<首个 Error.Code>@<Index>"`（如 `TemplateUnknownVariable@14`），`ErrorMessage` = 该错误文案 + 可用变量清单 |
| 仅 `Warnings`（>60 字） | `200 OK`，`Warnings[]` 带回；**照存** |
| 内容无变化（`Body` 与 `IsEnabled` 都等于当前行） | `200 OK` 原样返回，**`Version` 不 +1、不写审计、不动 `Previous*`**（幂等，避免审计噪音） |
| 有行且 `ExpectedVersion` ≠ 当前 `Version` | `409 VERSION_CONFLICT` `Reason=VoiceTemplateVersion` |
| 首次新建（无行，`ExpectedVersion` 为 0/缺省/1） | INSERT：`Version=1`、`PreviousBody=NULL`、`IsEnabled` 取请求（缺省 true） |
| 更新 | `PreviousBody = 旧 Body`、`PreviousIsEnabled = 旧 IsEnabled`、`Version+1`、`UpdatedAt/By=now/账号` |
| 任一成功写 | 同事务（本地 `SaveChanges`）写 **1 行 `OperationLog`**（§6.8）→ 提交后 `VoiceTemplateCache.Invalidate()` |

写库实现口径：`db.VoiceTemplates` 单行 upsert（EF 写路径；不加 `ExecuteUpdate` 乐观锁——`ExpectedVersion` 用「查到行后比对 + 单写者（模板编辑是管理端低频，且 SQLite 单写）」，冲突时返回 409 即可；若并发写同模板期望更强一致 → 用 `WHERE Version=@expected` 影响行数 0 判冲突，实现二选一，**行为契约相同**）。

### 6.4 `DELETE /api/Admin/VoiceTemplates/{kind}/{lang}`（恢复内置默认）

- 语义：**置 `IsEnabled=false`**（保留 `Body` 与 `Version`，`Previous*` 保留最新一次编辑的前值）→ 回退链从 L2/L3 继续解析。**不删行**（C2：可再启用、可回滚）。
- 无行 → `204 No Content`（幂等；调用方以 `GET` 为准）。
- 已是 `IsEnabled=false` → `200 OK` 不变（不写审计）。
- 成功变更 → `Version+1`、写审计（`After = {Body 不变, IsEnabled:false}`）。
- 200 响应体：与 `PUT` 同形状（`Source="Disabled"`，`Body` = 生效正文 = 内置默认，`BuiltInBody` 同值）。

### 6.5 `POST /api/Admin/VoiceTemplates/Preview`（试播；**不写任何表**）

```jsonc
// 请求（X-Kds-Request: 1）
{ "TemplateKind": "Call", "Lang": "zh-CN",
  "Body": "{TableNo}桌，{DishNames}已好，请取餐",   // 必填（用当前正文；Body 可来自未保存的输入）
  "Sample": null,                                    // 可选：覆盖样例数据的任意子集（前端「用我的真实桌号试」）
  "Speak": false }                                   // true = 试播（用当前 TTS Provider 播一次；不写 CallLog；不受静音/冷却约束）

// 200 OK（无论 Body 是否合法都 200；错误在 Errors 里）
{ "RenderedText": "A05桌，宫保鸡丁、米饭、例汤等 5 道已好，请取餐",   // Errors 非空时 = null
  "CharCount": 26, "EstimatedSeconds": 5.2,
  "Errors": [], "Warnings": [],
  "Spoken": null,                                    // Speak=false → null
  "SpeakError": null }                               // Speak=true 且失败 → "TtsVoiceUnavailable:zh-CN" 等

// Errors[] 元素形状（示例）：{ "Code": "TemplateUnknownVariable",
//   "Message": "未知变量 {TableNumber}，可用：{TableNo}、{TableNos}…", "Index": 14, "Length": 13 }
//   → 同时 RenderedText = null（校验不通过就不渲染，防「渲染出一段能念的错文案」）
// Warnings[] 元素形状（示例）：{ "Code": "TemplateLong", "Message": "超过 60 字，预计播报 14.0 秒", "Index": 0, "Length": 70 }
```

- `Errors` 非空 → `RenderedText=null`、不渲染、不试播（`Speak=true` 时 `Spoken=null`, `SpeakError="TemplateInvalid"`）。
- `Speak=true`（仅 `Errors` 为空时）：同步走当前生效 `ITtsProvider`（`Console` → `Spoken=true` 且返回 `SpeakError=null`，文案无声音；未注册的自定义 provider → `Spoken=false`, `SpeakError="TtsProviderNotImplemented:{name}"`）；**超时 = min(SpeakTimeoutSeconds, 5s)**。
- 不写 `CallLog` / `VoiceTemplate` / `OperationLog`；不占冷却。
- 编辑页实时预览 = `Speak=false` 防抖 300ms（D10）。

### 6.6 `POST /api/Admin/VoiceTemplates/{kind}/{lang}/Rollback`

```jsonc
// 请求
{ "ExpectedVersion": 4 }    // 可选；不一致 → 409 VERSION_CONFLICT
// 200 OK → 形状同 PUT 响应
```

- 无行 / `PreviousBody IS NULL` → `409 VALIDATION_FAILED`？→ 用 **`409 VERSION_CONFLICT` 不合适**；定 `409` 新码 **`VOICE_TEMPLATE_NO_PREVIOUS`**（`Reason=NoPreviousBody`）。见 §6.12。
- 成功：`Body = PreviousBody`、`IsEnabled = PreviousIsEnabled ?? 当前 IsEnabled`、`Version+1`、`PreviousBody = 旧 Body`、`PreviousIsEnabled = 旧 IsEnabled` → **回滚的回滚**可用；写审计（`Action=Rollback` in Remark）。
- 回滚**不恢复**到更早版本（1 步）；「版本号只增」——回滚不重置 `Version`。

### 6.7 `GET /api/Admin/VoiceTemplates/{kind}/{lang}/History?limit=20`

从 `OperationLog` 取：`Action="ConfigChange"` ∧ `Remark` 以 `VoiceTemplate:{kind}/{lang}` 开头 ∧ `CreatedAt >= now-180d`，按 `CreatedAt DESC` 取 `limit`（夹紧 1~50）。响应：

```jsonc
{ "Items": [ { "Version": 4, "OccurredAt": "…", "OperatorName": "owner",
               "ChangeType": "Save",       // Save | Reset | Rollback（从 Remark JSON 里读）
               "Before": { "Body": "…", "IsEnabled": true, "Version": 3 },
               "After":  { "Body": "…", "IsEnabled": true, "Version": 4 } } ] }
```

> 已知取舍：`OperationLog` 无 `Action/Remark` 索引 → 该查询为有界扫描（`CreatedAt` 窗 + 低频管理端）。模板编辑一年不过数十次，不值得为它加索引；列入不动清单（§11）。

### 6.8 审计（`OperationLog` 行格式，**每次成功变更 1 行**）

| 列 | 值 |
|---|---|
| `Uid` | new guid |
| `StoreId` | 当前门店 |
| `TerminalId` | `null`（管理端非屏端） |
| `OperatorName` | 登录账号 `UserAccount.UserName`（会话上下文取，不取请求体） |
| `Action` | `"ConfigChange"`（07 §9.12 既有闭集值，**不新增 Action 值**） |
| `OrderId` / `DetailId` / `Stage` / `FromStage` / `ToStage` / `FromStatus` / `ToStatus` / `Qty` / `VersionAt` / `IsUndoable` / `RevertedAt` / `RevertedBy` / `BatchUid` / `RedoOfOperationUid` / `RedoAt` / `ClientEventId` | 全部 `null` / `false`（`IsUndoable=0`：**不参与撤销查询面**） |
| `BeforeState` | ≤200 字摘要 JSON：`{"Kind":"Call","Lang":"zh-CN","Version":3,"BodyHash":"9f2c1ab0","Len":14,"IsEnabled":true}` |
| `AfterState` | 同上（新值） |
| `Result` | `"Success"` |
| `Remark` | `VoiceTemplate:Call/zh-CN` + `\n` + 完整 JSON：`{"ChangeType":"Save","Kind":"Call","Lang":"zh-CN","Before":{"Body":"…","IsEnabled":true,"Version":3},"After":{"Body":"…","IsEnabled":true,"Version":4}}`（`Remark` 在两引擎都是 `TEXT`/`nvarchar(max)`，不截断） |
| `BusinessDate` | 当前营业日（`BusinessDateOf(now, StoreConfig.BusinessDayStartHour)`） |
| `OccurredAt` / `CreatedAt` | `now`（秒级截断，与既有写法一致） |

`BodyHash` = `SHA-256(UTF8(Body))` 前 8 位小写 hex（对齐/排查用，不作为回滚源）。

### 6.9 回滚数据流（一句话）

`VoiceTemplate.PreviousBody/PreviousIsEnabled` 是**回滚唯一真值**；`OperationLog` 只是**审计流水**（谁在何时把什么改成什么）。两者不互查。

### 6.10 缓存与生效

`VoiceTemplateCache.Invalidate()` 在 `PUT` / `DELETE` / `Rollback` 事务提交后调用（同一请求内）→ 下一次 `Resolve` 重建（1 次 `SELECT`）→ **保存即生效（毫秒级）**；30 秒 TTL 兜底外部改库。跨屏下发**不需要**（模板只在 Master 用，屏端不渲染）。**不递增 `ConfigVersion`、不推 `ConfigChanged`**（模板不影响终端配置快照，屏端也不持有模板）。

### 6.11 `GET /api/Admin/CallLogs`（08 §10.8.7 既有端点，补契约）

`?businessDate=2026-12-26&tableId=<guid>&page=1&pageSize=50`（`businessDate` 缺省 = 当前营业日；`tableId` 可缺省；`pageSize` 夹紧 1~200）

```jsonc
{ "Total": 3, "Page": 1, "PageSize": 50, "Items": [
  { "Uid": "c0a1…", "CreatedAt": "2026-12-26T12:00:00+08:00", "BusinessDate": "2026-12-26",
    "OrderId": "8f2e…", "TableId": "7f1a…", "TableCodeSnapshot": "A05",
    "TerminalId": "t-guid", "OperatorName": "张三", "TriggerSource": "Manual",
    "TemplateKind": "Call", "Lang": "zh-CN", "RenderedText": "A05桌，宫保鸡丁、米饭已好，请取餐",
    "TtsProvider": "LocalSapi", "SpeakResult": "Success", "SkipReason": null, "ErrorMessage": null }
]}
```

查询走 `IX_CallLog_Biz (StoreId, BusinessDate)`（有 `tableId` 时按 `TableId` 过滤；Dapper 读路径 + 方言中性分页由既有 `ISqlDialect` 处理）。**「没叫出声」排查口径**：`SpeakResult=Skipped ∧ SkipReason IS NULL` = 待播未回填（进程崩溃/刚入队）；`Skipped + SkipReason` = 明确跳过（原因就在列里）；`Failed` = 看 `ErrorMessage`。

### 6.12 新增错误码（只增不改；PM 落 08 §10.6）

| 错误码 | HTTP | 含义 | 处理建议 |
|---|:--:|---|---|
| `CALL_COOLDOWN` | 200 | 同桌冷却中，本次忽略（`Ignored=true`） | 屏端按 `CooldownRemainingSeconds` 倒计时；**不是错误** |
| `VOICE_TEMPLATE_NO_PREVIOUS` | 409 | 无可回滚的上一版（`Reason=NoPreviousBody`） | 刷新模板列表；首次新建的模板本就无前版 |

- 复用既有：`VALIDATION_FAILED`(400，模板校验全部 `Reason="<Code>@<Index>"` / `InvalidTemplateKind` / `InvalidLang`)、`VERSION_CONFLICT`(409，`Reason=VoiceTemplateVersion`)、`TERMINAL_NOT_ALLOWED`(403，`Reason=EnableCallDisabled`)、`UNAUTHORIZED` / `TERMINAL_DISABLED` / `ORDER_NOT_FOUND` / `AUTH_REQUIRED` / `FORBIDDEN` / `INTERNAL_ERROR`。
- `ErrorCodeHttpStatus.Map` 白名单加 `"CALL_COOLDOWN" => 200`、`"VOICE_TEMPLATE_NO_PREVIOUS" => 409`。
- `CallLog.ErrorMessage`（列级，**不是** HTTP 码）：`TtsVoiceUnavailable:{lang}`、`Timeout`、`ProviderReturnedFalse`、`PlatformNotSupported`、异常首行（截断 200）。

### 6.13 新增语言包 key（`tts.*` / `adm.tts.*` / `scr.call.*`；三语同步由语言包卡核账）

| Key | zh-CN 基准值 | 用途 |
|---|---|---|
| `tts.list.more` | `等 {n} 道` | `{DishNames}` 截断后缀（zh-TW 同；en-US `and {n} more`） |
| `adm.tts.scene.Call` | `叫号` | 场景下拉（AllDone 整桌齐 / Timeout 超时 / Remind 催菜 / SoldOut 沽清 同法） |
| `adm.tts.var.tableNos` | `联台桌号` | 变量按钮 / 说明区 |
| `adm.tts.var.tableName` | `桌台名` | 同上 |
| `adm.tts.var.dishNames` | `菜名列表` | 同上 |
| `adm.tts.var.dishName` | `单个菜名` | 同上 |
| `adm.tts.var.dishCount` | `菜品数` | 同上 |
| `adm.tts.var.guestCount` | `就餐人数` | 同上 |
| `adm.tts.var.storeName` | `门店名` | 同上 |
| `adm.tts.varDesc.{token}` | （8 条：含义/会变成什么/例子） | 折叠说明区（§3.5.5 ①） |
| `adm.tts.preview.rendered` | `实时预览` | 编辑页 |
| `adm.tts.charCount` | `字数 {n}` | 编辑页 |
| `adm.tts.estimate` | `预计播报 {s} 秒` | 编辑页 |
| `adm.tts.source.custom` / `.builtin` / `.disabled` | `已自定义` / `未配置（走默认）` / `已恢复默认` | 模板列表标记 |
| `adm.tts.reset` / `.rollback` / `.save` / `.cancel` / `.history` | `恢复内置默认` / `回滚到上一版` / `保存` / `取消` / `修改历史` | 按钮 |
| `adm.tts.emptyConfirm` | `该场景将不播报，确定？` | 保存空正文二次确认 |
| `adm.tts.warn.long` | `超过 60 字，预计播报 {s} 秒` | `TemplateLong` |
| `adm.tts.err.unknownVariable` / `.notAllowedInScene` / `.braceUnbalanced` / `.tooLong` | 校验错误文案（`{token}` / `{scene}` 占位） | `Errors[]` 渲染（服务端只回 Code+Index，文案由前端按 Code 取 key） |
| `adm.tts.speak` / `.speaking` / `.speakFailed` | `试播` / `试播中…` / `试播失败：{reason}` | 试播 |
| `scr.call.done` | `已叫号 {tableNo}` | 卡尾视觉反馈 |
| `scr.call.cooldown` | `叫号太频繁，请 {s} 秒后再试` | 冷却命中 |
| `scr.call.failed` | `叫号失败，请重试` | 请求失败 |

> 既有 `adm.tts.title/template/preview/var.table/var.dish/var.qty` 与 `tts.call/remind/soldOut/timeout/...`（离线 TTS 旧键）保留不动；`tts.var.qty` 语义与本方案 `{DishCount}` 不同，编辑页**不用**旧键（列给语言包卡清理/改名）。

---

## 7. 数据层增量（**只加 3 列**；SQLite / SQL Server 两份 DDL 同步 + EF 迁移口径）

### 7.1 列定义

| 表 | 列 | SQLite | SQL Server | 可空 | 含义 |
|---|---|---|---|:--:|---|
| `VoiceTemplate` | `PreviousBody` | `TEXT` | `nvarchar(500)` | 是 | 上一版正文（回滚源；首次新建为 NULL） |
| `VoiceTemplate` | `PreviousIsEnabled` | `INTEGER` | `bit` | 是 | 上一版 `IsEnabled` |
| `CallLog` | `SkipReason` | `TEXT` | `nvarchar(32)` | 是 | `QuietHours` / `VoiceDisabled` / `TemplateEmpty` / `NoTts`；`NULL`（且 `SpeakResult=Skipped`）= 待播 |

**表数不变（29）、索引净额不变（75）**——不加索引（`IX_VoiceTemplate_Version` 之类无查询面；`CallLog` 两个既有索引够用）。

### 7.2 两份 DDL 要改的两处（沿用既有「新库段 + 升级脚本段」约定）

**① 新库段（`CREATE TABLE` 正文逐列对齐）**

```sql
-- KDS-DDL-SQLite.sql / KDS-DDL-SqlServer.sql —— VoiceTemplate 段末尾（CreatedAt 之前或 UpdatedBy 之后，随现有列序）
-- SQLite:
    PreviousBody                    TEXT,                       -- 上一版正文（回滚源；§6.9）
    PreviousIsEnabled               INTEGER,                    -- 上一版 IsEnabled
-- SQL Server:
    PreviousBody                    nvarchar(500)    NULL,
    PreviousIsEnabled               bit              NULL,
-- CallLog 段（SpeakResult 之后 / ErrorMessage 之前）:
-- SQLite:
    SkipReason                      TEXT,                       -- QuietHours / VoiceDisabled / TemplateEmpty / NoTts；NULL = 待播
-- SQL Server:
    SkipReason                      nvarchar(32)     NULL,
```

**② 文件尾部「存量库升级脚本」段（`>>> KDS-UPGRADE-SCRIPT-BEGIN` 与 `<<< KDS-UPGRADE-SCRIPT-END` 之间追加）**

```sql
-- SQLite（KDS-DDL-SQLite.sql 升级段）
-- 语音叫号（docs/Design/voice-call.md §7；+3 列，索引/表数不变）
ALTER TABLE VoiceTemplate ADD COLUMN PreviousBody      TEXT;
ALTER TABLE VoiceTemplate ADD COLUMN PreviousIsEnabled INTEGER;
ALTER TABLE CallLog       ADD COLUMN SkipReason        TEXT;
```

```sql
-- SQL Server（KDS-DDL-SqlServer.sql 升级段）
-- 语音叫号（docs/Design/voice-call.md §7；+3 列，索引/表数不变）
ALTER TABLE VoiceTemplate ADD PreviousBody      nvarchar(500) NULL;
ALTER TABLE VoiceTemplate ADD PreviousIsEnabled bit           NULL;
ALTER TABLE CallLog       ADD SkipReason        nvarchar(32)  NULL;
```

### 7.3 EF 实体 / Configuration / 迁移口径

- `VoiceTemplate` 实体加 `public string? PreviousBody { get; set; }`、`public bool? PreviousIsEnabled { get; set; }`；`VoiceTemplateConfiguration`：`.HasMaxLength(500)` / 无长度（`bit`）。
- `CallLog` 实体加 `public string? SkipReason { get; set; }`；`CallLogConfiguration`：`.HasMaxLength(32)`。
- EF 迁移（SQLite 侧，手写迁移沿用既有风格，**只 AddColumn × 3，不动索引**）：
  - 名称：`<yyyyMMddHHmmss>_AddVoiceCallColumns`
  - `Up`：`migrationBuilder.AddColumn<string>("PreviousBody", "VoiceTemplate", "TEXT", nullable: true)`、`AddColumn<bool>("PreviousIsEnabled", "VoiceTemplate", "INTEGER", nullable: true)`、`AddColumn<string>("SkipReason", "CallLog", "TEXT", nullable: true)`（SQLite 列类型字符串按现有迁移写法，`bool?` 用可空 `INTEGER`）
  - 同步 `KdsDbContextModelSnapshot`
  - SQL Server 侧：**不改 EF 迁移**（仓库只有 `Migrations/Sqlite`）；按 §7.2 ② 的手写脚本升级 + `SchemaContractTests`「双引擎 DDL 逐表对齐」用例照旧守门（新增 3 列逐列比对）
- **不建新表、不新增触发器/视图/存储过程**。

### 7.4 投影扩展（`Kds.Api/Snapshot/`，无 DDL）

`StoreState` +7：`DefaultLang, TtsProvider, TtsVolume, TtsRate, CallCooldownSeconds, CallQuietHours, CallAutoOnAllExpo`。
`TerminalState` +4：`CurrentLang, EnableCall, EnableVoice, CallRepeatCount`。
`SnapshotLoader.LoadAsync` 从已读的 `StoreConfig` / `TerminalConfig` 行直接填（0 额外查询）；`StoreState.Empty` / 既有测试夹具补默认值（`TtsProvider="Console"`, `CallCooldownSeconds=30`, `EnableCall=true`, `EnableVoice=true`, `CallRepeatCount=1`, `CurrentLang="zh-CN"`）。

---

## 8. 管理端模板编辑页（前端契约；页面由 coder 落地，§3.5.5 线框已定）

```
┌─ 语音播报模板 ────────────────────────────────────────────┐
│ 场景 [叫号 ▾]   语言 [简体中文 ▾]          [预览] [试播]  │
├──────────────────────────────────────────────────────────┤
│ 模板正文  ┌────────────────────────────────────────────┐ │
│           │ {TableNo}桌，{DishNames}已好，请取餐        │ │  ← 校验错误按 Index/Length 高亮该段
│           └────────────────────────────────────────────┘ │
│ 插入变量： [桌号] [联台桌号] [桌台名] [菜名列表] [单个菜名] [菜品数] [人数] [门店名] │ ← 按当前场景矩阵禁用不适用项
│ 实时预览： A05桌，宫保鸡丁、米饭、例汤等 5 道已好，请取餐 │  ← 防抖 300ms 调 Preview(Speak=false)
│ 字数 26 / 预计播报 5.2 秒                                 │  ← 超 60 字转黄 + Warning 文案
│ ▸ 变量说明（8 行：Token / 含义 / 样例值）                  │  ← 数据来自 GET Items/Variables
├──────────────────────────────────────────────────────────┤
│ [恢复内置默认] [回滚到上一版 v3]        [取消]  [保存]     │
└──────────────────────────────────────────────────────────┘
```

| 交互 | 接口调用 | 说明 |
|---|---|---|
| 首屏加载 | `GET /api/Admin/VoiceTemplates` | 填 4 个下拉/按钮组（`Kinds`、`Langs`、`Variables`、`Samples`）+ 15 行矩阵（含「已自定义/未配置/已恢复默认」标记、`Version`、`UpdatedBy/At`、`HasPrevious`） |
| 切换场景/语言 | 无（客户端用已加载的 `Items`） | 若当前有未保存修改 → 浏览器内存缓存草稿（对话级），切回还原；**不落 localStorage**（06 §5.1 铁律） |
| 输入正文 | `POST …/Preview {Speak:false}`（防抖 300ms） | 回填「实时预览 / 字数 / 预计秒数 / Errors（高亮）/ Warnings」；`Errors` 非空时禁用【保存】并给提示 |
| 点变量按钮 | 无 | 在光标处插入 `{Token}`，随即触发 Preview |
| 点【保存】 | `PUT …/{kind}/{lang} {Body, IsEnabled, ExpectedVersion}` | 带 `X-Kds-Request: 1`；`Errors` 非空时按钮禁用；`Body === ""` 先弹 `adm.tts.emptyConfirm`；`409 VERSION_CONFLICT` → 提示「已被他人修改」+ 重新加载；成功 → 用响应刷新该行 + toast |
| 点【预览】 | `POST …/Preview {Speak:false}`（立即，不等防抖） | 见 §6.5 |
| 点【试播】 | `POST …/Preview {Speak:true}` | 先同步校验；`Errors` 非空不播；显示「试播中…」→ `Spoken/SpeakError` → `adm.tts.speakFailed{reason}`；静音时段也出声 |
| 点【恢复内置默认】 | `DELETE …/{kind}/{lang}` | 二次确认（`adm.tts.resetConfirm`）→ 响应刷新该行（`Source=Disabled`、`Body=BuiltInBody`） |
| 点【回滚到上一版】 | `POST …/{kind}/{lang}/Rollback {ExpectedVersion}` | 仅在 `HasPrevious=true` 时可点；显示 `PreviousVersion`；确认后回填响应 |
| 修改历史 | `GET …/{kind}/{lang}/History` | 抽屉列表：时间 / 操作人 / 类型（保存/恢复默认/回滚）/ 改前改后正文（可复制） |
| 权限 | — | 无 `CONFIG_EDIT` → 全部只读（按钮隐藏）；未登录 → 401 由既有登录页处理 |

---

## 9. 多语言与边界（汇总口径）

| 主题 | 口径 |
|---|---|
| 播报语言 | 手动 = 发起屏 `TerminalConfig.CurrentLang`；自动 = `StoreConfig.DefaultLang`。`CallLog.Lang` 记实际使用语言（= 模板解析语言 = 变量值解析语言） |
| 模板回退 | §4.5 五级链。**L1/L2 命中空正文 → 停在该级不播报**（显式空 = 店长意图「这个场景别喊」） |
| 变量值语言 | `{DishNames}/{DishName}`（`DishItem.ItemName` LocalizedText）、`{TableName}`（`DiningTable.TableName` LocalizedText）按播报语言走 §9.16 回退链：`播报语言 → StoreConfig.DefaultLang → 对象内字典序第一个非空 → ""`；`{DishNames}` 缺译回退到 `OrderDetail.DishName`（入库快照） |
| `{StoreName}` | 快照 `Store.StoreName`（主语言）；V1 门店名不按屏语言重解析（门店名是牌子，通常单语）——列为已知边界 |
| 语言不在 V1 三语 | 门店行「已配置该 lang」→ L1 命中可用；未配置 → L2（默认语言）→ L5 空；**不阻写**（lang 校验只允许三语，故 L5 实际只会在 `DefaultLang` 非三语等异常配置下出现） |
| 联台 | `{TableNos}` = 该订单全部 Active 关联按 `SortOrderSnapshot, TableId` 排序 `+` 连接；`{TableNo}` = 本卡桌台（D10「一条关联=一卡」）。联台各桌**各自冷却、各自自动叫号**（`TableId` 维度） |
| 同桌冷却 | §5.5；`TableId` 维度（联台任一桌冷却不影响另一桌）；冷却命中不写行；所有 `TriggerSource/SpeakResult` 均计入 |
| 并发竞态 | §5.5 带锁；两屏同毫秒同桌 → 恰 1 行；自动 + 手动同刻 → 恰 1 行 |
| 空模板 / 缺译 | 空模板 → 视觉反馈照常、`CallLog.Skipped/TemplateEmpty`、`RenderedText=""`；发不出菜名（缺译且无快照）→ 变量为空串（**永不输出 `{DishNames}` 原文**） |
| TTS 超时 / 失败 | API 不等 TTS；后台单次超时 `SpeakTimeoutSeconds`；失败 `Failed` + `ErrorMessage`；**不重试**（下一条语音等着，重试会叠音）；无业务影响。**抢占打断**（`Preempt`：停当前 + 清排队 + 回执 `Failed/Preempted`）见 `docs/Design/voice-playback-conflict-policy.md` |
| 离线 | 店内有 Master 即可：`Console` 不出声但流程/记录完整；`LocalSapi` 完全离线出声（语音包装好）；Http/Custom 预留且断网会 `Failed`（不阻塞） |
| 日切 | `BusinessDate` = `BusinessDateOf(now, StoreConfig.BusinessDayStartHour)`（与 `PosEventService/AdminOverviewService` 既有私有一致；建议落地时抽一个 `Kds.Core` 或 `Kds.Api` 内共享工具，不强制） |
| 时区 | 静音时段与营业日都按 Master 本机本地时间（`now.ToLocalTime()`）；`CreatedAt` 存 `datetimeoffset`（秒级截断，与既有写库口径一致） |
| `ClientEventId` | `Call` 不带幂等键（PRD 未定义）；重试由冷却窗口吞掉；`CooldownSeconds=0` 时离线重放可能重复播报（§未决 Q6） |

---

## 10. 边界用例表（★ = 最容易实现跑偏）

| # | 场景 | 输入 / 前置 | 期望输出 | 落点 |
|:-:|---|---|---|---|
| B1 | 冷却命中 | 09:00:00 叫号成功；09:00:09 再点 | 200 `CALL_COOLDOWN`、`Ignored=true`、`CooldownRemainingSeconds=21`；`CallLog` **仍 1 行** | CallService |
| B2 | ★ 并发双击 / 两屏同毫秒 | 两请求同 `TableId`、`now` 同秒并发 | 恰 **1 行** `CallLog`；另一请求 `CALL_COOLDOWN`（或若第一行已超窗则各自顺序执行，绝无双行同窗） | striped lock |
| B3 | 冷却边界整点 | 09:00:00 有行，`CooldownSeconds=30`，请求 `now=09:00:30` | 不冷却（`CreatedAt > now-30s` 为假）→ 新行 | 查询 `>` |
| B4 | 冷却不跨桌 | A05 刚叫，A06 点叫号 | A06 正常受理 | 查询按 `TableId` |
| B5 | 静音边界 `[start,end)` | `14:00-17:00`；`14:00:00` / `16:59:59` / `17:00:00` | 静音 / 静音 / **不静音** | QuietHours |
| B6 | ★ 跨夜静音 | `22:00-02:00`；`01:30` / `22:00` / `02:00` | 静音 / 静音 / 不静音 | QuietHours |
| B7 | 静音非法串 | `14:00~17:00` / `25:00-26:00` / `17:00-17:00` / `14:00-17:00,bad` | 整串忽略（不静音）+ 自检 Error；`CallLog` 照写且 `SpeakResult` 按其余优先级 | QuietHours + SelfCheck |
| B8 | ★ 空模板终止回退 | 门店 `Call/zh-CN` 行 `IsEnabled=true, Body=""`；门店默认语言 `en-US` 有正文；`CurrentLang=zh-CN` | 停在 L1：`Skipped/TemplateEmpty`、`RenderedText=""`、**不播 en-US 正文** | Resolve |
| B9 | 门店行禁用 → 回退 | `Call/zh-CN` 行 `IsEnabled=false`；内置 zh-CN 存在 | L3 命中内置 zh-CN；`Source=Disabled` | Resolve |
| B10 | 内置无该语言 | `lang=zh-TW`，门店 `zh-TW` 无行、`DefaultLang=zh-CN` 无行 | L3 命中内置 zh-TW（有内置）；若 `lang=ja-JP`（无内置）→ L4 zh-CN 内置 | Resolve |
| B11 | ★ 未知变量脏数据 | 库里手改为 `{TableNumber}桌已好` | 渲染 `桌已好` + Warning；**输出中不出现 `{` / `}`** | Renderer |
| B12 | ★ 菜名含占位符 | 菜名 = `特{TableNo}套餐`，模板 `{TableNo}：{DishNames}` | `A05：特{TableNo}套餐`（**不二次替换**） | Renderer 单遍 |
| B13 | `{DishNames}` 截断 | 去重后 2 / 3 / 4 / 5 道 | `A、B` / `A、B、C` / `A、B、C等 4 道` / `A、B、C等 5 道`（N=总数） | Renderer |
| B14 | 同名多行去重 | 两行 LineNo 1、2 都是「米饭」 | 去重为 1 个；`{DishCount}` 计 1 | Q2 + Renderer |
| B15 | ★ 退菜 / 报损行不入列 | 明细含 `Cancelled` 行「凉菜」、`Void` 行「牛肉」 | `{DishNames}` 不含这两道 | Q2 WHERE |
| B16 | 空行集 | 本卡有效行 0（全退） | `{DishNames}=""`、`{DishCount}="0"`；不抛异常 | Renderer |
| B17 | 联台 | 订单关联 A06(SortOrder 2)、A05(1)；本卡 A05 | `{TableNo}=A05`、`{TableNos}=A05+A06`；本卡 A06 叫号不影响 A05 冷却 | Q1 |
| B18 | 桌台名缺译 | `TableName=null`，`TableCode=A05` | `{TableName}=A05`；`{TableName}` 与 `{TableNo}` 同值 | Q1 |
| B19 | 人数 0/缺 | `GuestCount=null` / `0` | `{GuestCount}=""` | Renderer |
| B20 | ★ TTS 抛异常 | `RecordingTtsProvider` 抛 `InvalidOperationException("TtsVoiceUnavailable:zh-CN")` | API 先 200 返回；`CallLog` 最终 `Failed` + `ErrorMessage=TtsVoiceUnavailable:zh-CN`；后一条叫号不受影响 | Dispatcher |
| B21 | ★ TTS 超时 | provider 延迟 > `SpeakTimeoutSeconds`(测试设 1s) | `Failed` + `ErrorMessage=Timeout`；播报线程不阻塞队列下一项超过超时 | Dispatcher |
| B22 | 重复播报次数 | `CallRepeatCount=3` | provider 被调用 3 次（同 `Text`）；第 2 次返回 false → 计 2 次后停，`Failed` | Dispatcher |
| B23 | 崩溃未回填 | 入队后进程退出（模拟：不启 Dispatcher） | `CallLog.SpeakResult=Skipped`、`SkipReason=null`、`ErrorMessage=null`（可被管理端识别为「待播」）；重启不补播 | 两阶段 |
| B24 | Console 默认 | `TtsProvider=Console` | `Skipped/NoTts`，`TtsProvider="Console"`，`RenderedText` 有值，不出声，不报错 | 优先级 |
| B25 | 本屏语音关 | `EnableVoice=false`，`LocalSapi` | `Skipped/VoiceDisabled`；CallLog 照写 | 优先级 |
| B26 | 本屏叫号关 | `EnableCall=false` | `403 TERMINAL_NOT_ALLOWED` `Reason=EnableCallDisabled`；按钮不渲染 | CallAsync |
| B27 | 优先级：静音+空模板 | 空正文且 `now` 在静音段 | `Skipped/TemplateEmpty`（空模板优先） | 优先级 |
| B28 | ★ 自动叫号触发 | 卡两行：第 1 行已 `Expo`，第 2 行 `Cook` 划完 → `Expo`；`CallAutoOnAllExpo=1` | 1 行 `CallLog`：`TriggerSource=AutoAllExpo`、`TemplateKind=AllDone`、`Lang=DefaultLang`、`TerminalId=本次屏` | Hook |
| B29 | ★ 自动叫号与手动共用冷却 | B28 后 10s 内手动点【叫号】 | `CALL_COOLDOWN`（不写行） | 同锁同冷却 |
| B30 | 自动叫号不重复 | 同一卡再划（无行可划）不触发；新加菜后（>30s）全部到 Expo → 再触发 1 行 | 每次「全部到达」恰 1 行 | Hook |
| B31 | 自动叫号不看的条件 | ① `CallAutoOnAllExpo=0` ② `EnableWorkflowState=false` ③ 因报损/退菜导致全在 Expo ④ 撤销 ⑤ 订单创建首站即 `Expo` | 均不写 `CallLog` | Hook |
| B32 | 自动叫号本屏语音关 | 完成最后一行的屏 `EnableVoice=false` | **照常播**（自动叫号不看单屏开关，D8） | Hook |
| B33 | ★ 保存未知变量 | `Body="{TableNumber}桌已好"` | `400 VALIDATION_FAILED` `Reason="TemplateUnknownVariable@0"`、`ErrorMessage` 含可用变量；库未变 | Validator+PUT |
| B34 | 场景不匹配 | `kind=Call`、`Body="{DishName}已好"` | `400` `Reason="TemplateVariableNotAllowedInScene@0"` | Validator |
| B35 | 花括号未配 | `"{TableNo桌已好"` / `"TableNo}桌"` / `"{{TableNo}}"` / `"{}"` | 均 `400` `Reason="TemplateBraceUnbalanced@…"` | Validator |
| B36 | ★ 长度双阈值 | 样例渲染 61 字 → 200 + `TemplateLong` 警告照存；`Body.Length=501` → 400 `TemplateBodyTooLong` | 见左 | Validator |
| B37 | 保存无变化 | 同 Body 同 IsEnabled 再 PUT | 200，`Version` 不变，无 `OperationLog` 新行 | PUT |
| B38 | 版本冲突 | 当前 `Version=3`，`ExpectedVersion=2` | `409 VERSION_CONFLICT` `Reason=VoiceTemplateVersion` | PUT |
| B39 | 首次新建 | 无行，`ExpectedVersion` 缺省 | INSERT `Version=1`、`PreviousBody=null`；`Source=Custom` | PUT |
| B40 | 回滚 | Version=3（PreviousBody=「旧」）→ Rollback | Version=4、`Body="旧"`、`PreviousBody`= 回滚前的正文；再 Rollback → 回到回滚前（可逆） | Rollback |
| B41 | 回滚无前版 | 新建行 `PreviousBody=null` | `409 VOICE_TEMPLATE_NO_PREVIOUS` | Rollback |
| B42 | 恢复默认再启用 | DELETE（IsEnabled=false）→ PUT `IsEnabled=true` | Version 连续 +1；L1 重新生效；`Previous*` 记录上一状态 | DELETE+PUT |
| B43 | ★ Preview 零写入 | `Preview(Speak=false)` 任何次数 | `CallLog`/`VoiceTemplate`/`OperationLog` 行数全部不变 | Preview |
| B44 | 试播静音时段 | 静音中 `Preview(Speak=true)`（LocalSapi） | 照常出声；`Spoken=true`；**不写 CallLog** | Preview |
| B45 | 生效时延 | PUT 保存后立即 `POST /Call` | 用新正文（缓存即时失效）；≤30s 内读不到旧值 | Cache |
| B46 | 跨日 | `BusinessDayStartHour=4`，`now=02:30` | `CallLog.BusinessDate` = 前一自然日 | BusinessDateOf |
| B47 | 空 `TableNo` 请求 | 请求不带 `TableNo`，快照有 `A05` | `TableCodeSnapshot=A05`、`{TableNo}=A05` | CallAsync |
| B48 | 订单不在快照 | `OrderId` 无有效行 | `404 ORDER_NOT_FOUND` | CallAsync |
| B49 | `lang` 非三语保存 | `PUT …/Call/ja-JP` | `400` `Reason=InvalidLang` | PUT |
| B50 | 字数口径 | `RenderedText="A05桌，宫保鸡丁、米饭已好，请取餐"` | `CharCount=18`、`EstimatedSeconds=3.6`；emoji/代理对按文本元素计 1 | Metrics |

---

## 11. 影响面、不动清单、文档联动、建议拆卡、验证清单

### 11.1 改动文件清单（实施参考）

| 新增 | 说明 |
|---|---|
`src/Kds.Core/Ports/Voice/{ITtsProvider,TtsRequest}.cs` | 契约（§3.1）
`src/Kds.Core/Voice/{VoiceVariables,VoiceTemplateParser,VoiceTemplateRenderer,VoiceTemplateValidator,VoiceTemplateDefaults,VoiceTemplateSample,VoiceTemplateMetrics,QuietHours,VoiceRenderContext}.cs` | 纯函数（§4）
`src/Kds.Infrastructure/Voice/{ConsoleTtsProvider,LocalSapiTtsProvider,TtsProviderRegistry,VoiceTemplateCache,VoiceCallQueue,VoiceDispatchService,VoiceOptions,VoiceServiceCollectionExtensions}.cs` | 实现（§3.2/§4.5/§5.4）
`src/Kds.Api/Services/{CallService,VoiceTemplateAdminService,VoiceSelfCheckService}.cs` | 编排
`src/Kds.Api/Endpoints/VoiceEndpoints.cs` + `Contracts/VoiceContracts.cs` | 端点 + DTO
`tests/Kds.Core.Tests/Voice/*`、`tests/Kds.Infrastructure.Tests/Voice/*`、`tests/Kds.Api.Tests/{CallEndpointTests,VoiceTemplateAdminTests,VoiceAutoAllExpoTests}.cs` | 单测/契约
修改 | `Kds.Infrastructure.csproj`（+`System.Speech` 10.0.x，版本写死）；`Kds.Api/Snapshot/{SnapshotModels,SnapshotLoader}.cs`（+11 字段）；`Kds.Api/KdsApiHost.cs`（`AddKdsVoice()` + 端点映射）；`Kds.Api/Services/LineCommandService.cs`（`BumpAsync` 末尾调自动叫号钩子）；`Kds.Core/Domain/Enums/ErrorCode.cs` + `ErrorCodeText` + `ErrorCodeHttpStatus`（+2 码 / 1 白名单 200）；`Kds.Infrastructure/Persistence/Entities/{VoiceTemplate,CallLog}.cs` + 两个 Configuration；`Migrations/Sqlite/*_AddVoiceCallColumns.cs`；`docs/Prd/KDS-DDL-SQLite.sql` / `KDS-DDL-SqlServer.sql`（§7.2）；`docs/Prd/prototype/v2/{admin.html,app.html}`（编辑页 + 卡尾叫号反馈）；`docs/Design/lang/{zh-CN,en-US,zh-TW}.json`（§6.13）；`Kds.App` 无改动（TTS 在 Master）

### 11.2 不动清单（红线核对）

| 红线 / 约束 | 本方案核对 |
|---|---|
热路径不查库（推送 0 查询） | 推送/轮询路径 0 改动 0 查询；冷却 1 次 seek 只在用户点击/自动叫号时
七步写路径 / 乐观锁 | 叫号不碰 `OrderDetail`，不回滚、不改状态机
契约号段只增不改 | 只加 `CALL_COOLDOWN`(200) / `VOICE_TEMPLATE_NO_PREVIOUS`(409)；`SpeakResult/TriggerSource/TemplateKind` 枚举值不动；`Action` 不新增值（用既有 `ConfigChange` / `CallTable`）
入站 schema 严格 / 出站宽松 | 不改 `schema/`
SQL Server 2008 不做 / 无 `if(isSql2008)` | 新增 SQL 中性（§4.1 两条 + 冷却 seek 由 `ISqlDialect` 分页/TOP-LIMIT 归一）
终端不直连 DB / 配置不落 localStorage | 屏端只调 HTTP；模板草稿只在内存
禁止 N+1 | 渲染取值 ≤2 次有界查询（每条 1 次，无循环内查询）
日志/轨迹写入零反查 | `CallLog.TableCodeSnapshot` 用请求/内存值；`RenderedText` 的菜名来自 Q2（渲染必需，不算「为拼展示字段反查」）
TTS 失败不阻塞 / 不回滚 | §5.4：先 INSERT 后播；后台回填；异常只记 Warning
不落明文凭据 | HttpTts 预留密钥只走环境变量/凭据存储；DB 无密钥列
双引擎时间格式 | `CreatedAt = now` 秒级截断（与既有写库一致）

### 11.3 文档联动（PM 排卡；本卡未改这些文件）

| 文件 | 改什么 |
|---|---|
`docs/Prd/KDS-DDL-SQLite.sql` / `KDS-DDL-SqlServer.sql` | §7.2：新库段 +3 列、升级段追加 |
`docs/Prd/KDS-07-数据库与数据字典.md` | §9.15a 加 `PreviousBody/PreviousIsEnabled`；§9.15c 加 `SkipReason` 并改 `SpeakResult` 说明（`Skipped` + `SkipReason` 口径）；§9.1 `CallQuietHours` 补多段/跨夜/非法口径 |
`docs/Prd/KDS-08-接口契约.md` | §10.5 `/Call` 响应补字段（`ErrorCode/Uid/Lang/TemplateKind/SpeakResult/Ignored/CooldownRemainingSeconds`、`CALL_COOLDOWN`）；§10.8 新增 4 个模板端点（DELETE/Rollback/History/自检）+ `GET /api/Admin/CallLogs` 补契约 + `POST /api/Admin/VoiceTemplates/Preview` 补形状；§10.6 错误码表 +2 |
`docs/Prd/KDS-04-屏幕视图与UI规格.md` | §3.5.3 删掉 `StoreConfig.CallTemplate` 草稿（C1）；补「播报在 Master」与 `EnableVoice` 语义（C6）；§3.5.4 空正文/`IsEnabled=false` 口径（C2） |
`docs/Prd/KDS-06-系统架构.md` / `KDS-13-项目结构与附录.md` | 若采纳 Q5 的「不新建项目」→ 补 `Kds.Infrastructure/Voice` + `Kds.Core/Voice` 目录说明；否则补 `Kds.Voice` 项目 |
`docs/Design/2026-10-24-语言包key清单.md` + `lang/*.json` | §6.13 的 key（三语同步；`tts.var.qty` 旧键去留） |
`docs/Prd/prototype/v2/admin.html` | §3.5.5 模板编辑页落地（§8 契约）；`app.html` 卡尾叫号反馈（§5.7） |

### 11.4 建议拆卡（供 PM 参考；一次只干一件事）

| # | 卡 | 范围 | 依赖 |
|:-:|---|---|---|
| 1 | 数据层增量 | §7：3 列 + 2 实体/Configuration + SQLite 迁移 + 两份 DDL + `SchemaContractTests` 对齐 | — |
| 2 | `Kds.Core/Voice` 纯函数 | §4：变量矩阵/解析器/渲染器/校验器/内置默认/样例/度量/静音时段 + Core 单测（B5–B19、B33–B36、B50 全在此层可测） | — |
| 3 | TTS 提供者 + 队列 | §3/§5.4：`ITtsProvider`、`Console`、`LocalSapi`、Registry、Options、Queue、Dispatcher、DI + 自检服务 + Infrastructure 单测（B20–B24） | 2 |
| 4 | 快照扩展 + `CallService` 手动叫号 + `/Call` 端点 | §5.1/§5.3/§5.5/§5.6：投影 +11 字段、冷却带锁、两阶段写、优先级、`Action=CallTable` 离线通道 + Api 测试（B1–B4、B24–B27、B45、B47–B48） | 1,2,3 |
| 5 | 自动叫号钩子 | §5.2：`LineCommandService.BumpAsync` 接 `TryAutoAllExpoAsync` + 测试（B28–B32） | 4 |
| 6 | 模板管理端点 + 缓存 + 审计 + 回滚 | §6：6 端点 + `VoiceTemplateCache` + `OperationLog` 审计 + `Previous*` + Api 测试（B33–B44） | 1,2,4 |
| 7 | 编辑页 + 叫号反馈 + 语言包 | §8/§5.7/§6.13：`admin.html` 编辑页、`app.html` 反馈、三语 key + G1 语言包自检 | 4,6 |
| 8 | 验证卡（tester） | §11.5 验收清单 + 真机 `LocalSapi` 中文语音包走查 | 5,6,7 |

### 11.5 验证 / 验收清单（实施卡 & tester 用）

| # | 项 | 怎么验 |
|:-:|---|---|
| V1 | 构建零警告 | `dotnet build Kds.sln -c Release`（`TreatWarningsAsErrors` 对所有 src 工程生效） |
| V2 | 全量测试绿 + 原始输出附卡 | `dotnet test Kds.sln -c Release` |
| V3 | Schema 对齐 | `SchemaContractTests` 双引擎 DDL 逐表比对通过（+3 列）；SQLite 迁移 `Up/Down` 可往返 |
| V4 | 渲染/校验单测覆盖 B5–B19 / B33–B36 / B50 | Core 测试；每条正 + 反至少各 1 |
| V5 | 不阻塞实测 | 注入 3 秒延迟 provider：`POST /Call` 响应 <200ms；`LocalSapi` 真实播报不拖端点 |
| V6 | 真机离线出声 | Win10 1809+ 装 zh-CN 语音包 → `TtsProvider=LocalSapi` → 点【叫号】听到 `A05桌，菜品已好`；`GET /api/Admin/Voice/SelfCheck` 显示 `zh-CN` 有语音；卸载/无 `zh-CN` 语音的机器 → `Failed` + `TtsVoiceUnavailable:zh-CN`，业务无异常 |
| V7 | 默认路径跑通 | `TtsProvider=Console`：点叫号有视觉反馈、`CallLog` 有行（`Skipped/NoTts/TtsProvider=Console`）、无异常日志 |
| V8 | 冷却可感 | 连点 5 次只播 1 次、1 行 `CallLog`；等 31 秒再点可再播 |
| V9 | 模板热生效 | 管理端保存新正文 → 1 秒内叫号用新正文；`VoiceTemplate.Version` 递增；`OperationLog` 有 `ConfigChange` 行且 `Remark` 含前后正文 |
| V10 | 编辑页走查 | 8 个变量按钮按场景禁用正确；实时预览/字数/秒数/超 60 黄字；非法变量定位高亮且保存禁用；空正文二次确认；恢复默认/回滚/历史可用；`Viewer/Manager` 无 `CONFIG_EDIT` 时只读 |
| V11 | 回滚往返 | 保存 v2 → 回滚 → 正文=v1、Version=3 → 再回滚 → 正文=v2、Version=4 |

---

## 12. 未决问题（需 PM / 用户拍板）

| # | 问题 | 本方案默认（未拍板前按此实施） | 需谁拍 |
|:-:|---|---|---|
| **Q1** | **自动叫号的语言**取 `StoreConfig.DefaultLang`（D8）还是「完成最后一行那块屏的 `CurrentLang`」？ | `StoreConfig.DefaultLang`（确定、不随划单顺序飘） | 用户 |
| **Q2** | `{DishNames}` 截断的 **N = 总数**（「等 5 道」）还是剩余数（「等 2 道」）？ | 总数（§4.2） | 用户（文案口径） |
| **Q3** | **自动叫号是否受单屏 `EnableVoice` 约束**？ | 不约束（门店级规则，D8）；手动叫号受约束 | 用户 |
| **Q4** | `CallLog` 增加 `SkipReason` 列 vs 塞进 `ErrorMessage`？ | 加列（C3，查询/排查语义清晰；`ErrorMessage` 只放失败原因） | PM 确认 DDL 增量可接受 |
| **Q5** | 语音实现放 `Kds.Infrastructure/Voice`（+`Kds.Core/Voice`）**不新建 `Kds.Voice` 项目**；还是对齐 `Kds.Printing` 建独立项目？ | 不新建（省 PRD §15 结构变更；目录/命名空间可整块搬迁） | PM |
| **Q6** | 叫号是否需要**幂等键**（`ClientEventId`，支持离线重放/`CooldownSeconds=0`）？ | 不需要；冷却窗口兜底；离线 `Action=CallTable` 重放由冷却吞掉 | PM（若要 → `CallLog` 再加 1 列 + 唯一索引） |
| **Q7** | 模板**保存即生效**的缓存策略选「保存即失效 + 30s TTL」（D12/§6.10）还是照 PRD 字面「30 秒内刷新」（等 TTL）？ | 保存即失效（更快、且 TTL 仍在） | PM 确认 PRD 04 §3.5.4「30 秒内刷新」措辞可放宽为「≤30 秒，保存后即时」 |
| **Q8** | `VoiceTemplate` 的 `IsEnabled=false` 作为「恢复内置默认」的唯一手段（不删行，C2）；管理端「删除这个自定义模板」是否也要一个真删除入口？ | 不做真删除（PRD 无此入口；`IsEnabled=false` 已覆盖语义） | PM |
| **Q9** | `{StoreName}` 是否需要按播报语言解析（现在取主语言值）？ | V1 不解析（门店名单语） | 用户 |
| **Q10** | 选配「中文离线语音包」是否需要一个**安装引导文档/向导页**（B-xx）？ | 本方案只给自检与安装命令；向导页归 §13.12 初始化向导卡 | PM |

---

## 13. 变更记录

| 日期 | 变更 |
|---|---|
| 2026-12-26 | 初版（卡 t_3dfc198f）：ITtsProvider 契约 + System.Speech 选型与中文语音包口径 + 渲染器/校验器/5 级回退 + 手动/自动叫号链路 + 带锁冷却 + 静音 + 模板 CRUD/试播/审计/回滚 + 3 列 DDL 增量 + 编辑页契约 + 50 条边界用例 + 10 条未决 |
| 2026-12-30 | v7.18（卡 t_bcd3d75c 文档联动）：§3.4 `CallRepeatCount` 行补「口径确认 1~5 维持不变」（`voice-playback-conflict-policy.md` §3.5）+ 新增 `VoiceConflictPolicy` 行（`TerminalConfig` 屏级，默认 `Queue`，`Screen` 生效 / `Master` 忽略）；§5.4 与 §9 补「抢占见 `voice-playback-conflict-policy.md`」 |
