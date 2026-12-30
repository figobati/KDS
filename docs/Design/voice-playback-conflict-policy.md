# 屏端语音播报冲突策略可配置（抢占打断 vs 排队）+ 循环次数口径确认 — 架构方案

> **卡**：t_6e37c95d（architect 架构方案卡）· **分支** `wt/t_6e37c95d`（基线 `main f458a42`，已验证 `voice-screen-playback` 已合并实现）
> **产出**：本文件。**本卡只出方案 + 契约 + 边界用例**；不改 `src/`、`docs/Prd/`（含两份 DDL）、`docs/Prd/schema/`、`docs/Prd/prototype/`、`docs/ProtoType/`、`docs/Design/lang/*.json`、不建卡不拆卡；实施由 PM 拆卡后按本文执行；PRD/设计原文改动只列清单（§9）。
> **输入真值顺序**（冲突时按此裁决）：卡面「已定方向（据此落地，不重新推翻）」→ 本方案 §1 口径裁决 / §2 决策 → 已合并设计 `docs/Design/voice-screen-playback.md`（D1–D14、§4.1–§4.15、§6 R1–R10）→ `docs/Design/voice-call.md`（D1–D16、§5）→ 已合并代码（§1.1 为基线 `main f458a42` 实测行号）→ PRD 04 / 07 / 08 / 09 / 10。
> **范围**：① 冲突策略列与值域（`TerminalConfig.VoiceConflictPolicy` = `Queue` / `Preempt`，默认 `Queue`）；② 抢占语义（停当前 + 清排队 + 回执 `Failed/Preempted`）；③ 排队语义维持现状（FIFO 容量 4 / `PlayQueueFull` 一字不改）；④ `CallRepeatCount`（1~5）口径确认（**不**新增按场景 / 按叫号覆盖）；⑤ 配置写入与下发（`/Config`、`ConfigChanged`、`VoicePlay`、管理端窄写端点）；⑥ 测试先行用例 + 边界用例表；⑦ PRD / 设计文档变更清单。
> **不做**：`VoiceOutput=Master` 主机动声路径的抢占（单消费者串行、无重叠，见 D9）；自动叫号 vs 手动叫号的优先级排序（D10）；按场景/按叫号单独指定循环次数（D11）；语音「撤回/取消」；`Timeout/Remind/SoldOut` 触发点；`Station.EnableVoice`；`Snd*` 本屏提示音（均沿用 voice-screen-playback 不动清单）。

---

## 0. 方案摘要

1. **策略归属屏级**：`TerminalConfig.VoiceConflictPolicy`（`nvarchar(16) NOT NULL DEFAULT 'Queue'`；取值 `Queue` 排队（默认，= 现状）/ `Preempt` 抢占打断）。它与 `EnableVoice` / `CallRepeatCount` 同轴——「本屏作为播报落点时**怎么播**」属屏级；「**谁播**」（`StoreConfig.VoiceOutput` / `VoiceTerminalId`）才属门店级。**默认 `Queue` 逐字节保持现有行为，零回归**。
2. **抢占判定看「新到消息自带的策略」**：Master 在派发瞬间从目标屏快照取 `VoiceConflictPolicy`，随 `VoicePlay.ConflictPolicy` 下发；屏端以**每条消息自己的 `ConflictPolicy`** 决定处理方式（`Preempt` → 立即停当前（含第 N 次循环中、含 fetch 在途）→ 清空排队旧条目 → 播新条；其它值/缺省 → 走现有队列路径）。屏幕不持策略状态，配置变更只对之后到达的消息生效（D7 / D13）。
3. **被抢 / 被清空的结果记 `SpeakResult='Failed' + ErrorMessage='Preempted'`**：屏端回执仍走既有 `POST …/Voice/Ack {Result:"Failed", Error:"Preempted"}`（`Result` 值域不动、`VoicePlaybackService.AckAsync` **零改动**、`CallLog` 零 DDL）；`SpeakResult` 三值枚举（`Skipped/Success/Failed`）**不增新值**；`ErrorMessage` 列级值域新增 `Preempted`（只增不改）。
4. **抢占模式不设队列容量、不产生 `PlayQueueFull`**（队列恒空、最新一条必胜）；排队模式维持 `VOICE_QUEUE_MAX=4` + 满则 `Ack Failed/PlayQueueFull`。任何被中断 / 被清空的条目**必须**回执 `Preempted`（不得静默丢弃，否则每条都要等 `ScreenAckTimeout` 误记成超时）。
5. **数据层 +1 列**（`TerminalConfig.VoiceConflictPolicy`，表 29 / 索引 77 不变，无新表无新索引）；**端点不新增**；`GET …/Config` 尾 +1、`ConfigChanged` 尾 +1、`AdminTerminalDto` 尾 +1、`AdminTerminalVoiceRequest` +1 可选、`VoicePlay` 载荷 +1；`PUT /api/Admin/terminals/{uid}/Voice` 扩 1 个可选字段；新增 1 个 `Reason=InvalidVoiceConflictPolicy`（复用 400 `VALIDATION_FAILED`）与 1 个自检 Warn `VOICE_CONFLICT_POLICY_INVALID`。
6. **循环次数确认**：`CallRepeatCount`（1~5，屏级；`Screen` 模式 = 目标屏、`Master` 模式 = 发起屏）**维持不动，够用**——不按场景分开、不按每次叫号指定、不引入 `0 = 不播`（关闭用 `EnableVoice=false`，双控必打架）。抢占打断即打断第 i 次循环，不再续播余下次。

---

## 1. 现状盘点与口径裁决（本方案一次收口）

### 1.1 现状（已核对基线 `main f458a42`）

| # | 现状（出处） | 与本改造的关系 |
|---|---|---|
| 1 | `docs/Design/voice-screen-playback.md` | **D11 / §6 R7 / §4.12**：屏端 `VoicePlayer` 单通道 FIFO 容量 4、不叠音；队列满 → `Ack Failed/PlayQueueFull`；**无抢占模式**。本方案改写 D11 / R7 / §4.12（§9 变更清单第 1 条） |
| 2 | `docs/ProtoType/app.html` §4.9 VoicePlayer（L3464–3724，实现已合并）：`VOICE_SEEN_MAX=32` / `VOICE_QUEUE_MAX=4`；`voice = { queue, playing, pumping, seen, unlocked, muted, ackChain, packs, bar, mutedEl }`；`onVoicePlay(dto)` 去重 → 容量判定 `pending=(voice.playing!=null?1:0)+voice.queue.length` → `queue.push` → `pumpVoiceQueue()`；`playVoiceItem(dto)` 内 `fetch(AudioUrl)` → `blob` → `objectUrl` → `new Audio` → `for i in 0..repeat-1` 顺序 `playVoiceOnce` → `Ack Played/Failed`；`pumpVoiceQueue` 的 `.then` 无条件 `voice.playing=null; voice.pumping=false; pumpVoiceQueue()` | 抢占改造点全在此块；**注意现状 `.then` 无条件清 `voice.playing` 与 `playVoiceItem` 无中止机制**——抢占必须补「当前条目身份守卫 + 中止」（§4.6，最容易写错） |
| 3 | `src/Kds.Infrastructure/Voice/VoiceDispatchService.cs`（522 行，实现已合并）：`DispatchLoopAsync` 单消费者；Screen 分支 S1–S7 = 合成 → 缓存 → 在线判定 → 推 `VoicePlay` → `_ackTracker.Register`，**不 await 回执**即取下一 job | Master 派发连续推送、不等回执 → 屏端队列会积压（最多 4）；**抢占完全发生在屏端**，Master 派发侧零逻辑改动，只多带一个字段 |
| 4 | `src/Kds.Infrastructure/Voice/VoiceJob.cs`（尾 `Output`, `TargetTerminalId`）、`VoicePlayDto.cs`（9 字段）、`VoiceConstants.cs`（`VoiceSpeakResults` / `VoiceSkipReasons` / `VoiceErrorMessages`） | 分别 +1 字段 / +1 字段 / +1 常量 `Preempted` |
| 5 | `src/Kds.Core/Voice/VoiceOutputModes.cs`（`Screen`/`Master` + `IsValid`/`Normalize`，大小写不敏感，脏值按 `Screen`） | 新增同风格 `VoiceConflictPolicies`（§4.2） |
| 6 | `src/Kds.Api/Services/CallService.cs`：`ResolveVoiceTarget`(L635) / `ResolveRepeatCount`(L674) / `ResolveSkipReason`(L707) / `PlayTerminalId` 写入 / `VoiceJob` 构造（L328、L574） | 新增 `ResolveConflictPolicy`；`ResolveSkipReason` 6 档优先级**不改**；`VoiceJob` 构造补 1 字段 |
| 7 | `src/Kds.Api/Services/VoicePlaybackService.cs`（231 行）：`AckAsync` 校验 `CallLogUid → Result ∈ {Played, Failed} → Error.Length ≤ 200`，`Error` 非空原样截断存 `ErrorMessage`；`TryComplete` 命中 → 条件 UPDATE `WHERE SpeakResult='Skipped' AND SkipReason IS NULL` | **零改动**：`Failed` + `Error:"Preempted"` 直接复用既有分支 |
| 8 | `src/Kds.Api/Contracts/{TerminalContracts,PollContracts,AdminContracts,VoiceContracts}.cs`：`TerminalConfigResponse`（尾 `VoiceOutput` / `VoiceTerminalId`）、`ConfigChangedDto`（尾 `EnableVoice/EnableCall/CallRepeatCount`）、`AdminTerminalDto`（尾 `EnableVoice/EnableCall/CallRepeatCount` 再 `EnablePrint/EnableReprint/PrintPriority`）、`AdminTerminalVoiceRequest{bool? EnableVoice, int? CallRepeatCount}` | 均尾部 additive +1（§4.4/§4.5） |
| 9 | `src/Kds.Api/Services/AdminCommandService.cs`：`UpdateTerminalVoiceAsync`(L316–362) 校验顺序 `EnableVoiceRequired → CallRepeatCountOutOfRange → TerminalNotFound:{uid}`；同值幂等（不写/不递增/不重载/不推）；变化写列 + `ConfigVersion+1` → `ReloadProjectionAsync` → 只推本终端 `ConfigChanged`(L1337)；整块 `PUT /api/Admin/terminals/{uid}` 不碰这些列；新建终端 `new TerminalConfig{…}`(L81) 逐列赋值 | 扩 1 个可选字段 + 校验 + 幂等比较 + 新建终端显式赋默认（§4.5） |
| 10 | `src/Kds.Api/Snapshot/{SnapshotModels,SnapshotLoader}.cs`：`TerminalState` 已有 `EnableVoice/EnableCall/CurrentLang/CallRepeatCount`；`SnapshotLoader.ProjectTerminal`(L399–400) 逐列填 | `TerminalState` 尾 +1 + `ProjectTerminal` 归一化填充（0 额外查询） |
| 11 | `src/Kds.Infrastructure/Voice/VoiceSelfCheckService.cs`：`VOICE_OUTPUT_INVALID`(Error) / `VOICE_TERMINAL_NOT_FOUND|DISABLED|MUTED|OFFLINE` / `VOICE_SYNTH_NOT_SUPPORTED:{name}`；`VoiceSelfCheckResult` 尾 3 字段 | +1 Warn `VOICE_CONFLICT_POLICY_INVALID`（每脏值终端 1 条）；结果记录**不加字段** |
| 12 | `src/Kds.Infrastructure/Persistence/Entities/TerminalConfig.cs`（L39 `CallRepeatCount`、L66 `EnableVoice`、L70 `EnableCall`）+ `TerminalConfigConfiguration`（`HasDefaultValue(true)` 等）；`Migrations/Sqlite/20261229111117_AddVoicePlaybackColumns.cs`；`Seed/SeedData.cs`(L435) 与 `AdminCommandService`(L81) 建终端行 | +1 列实体/配置/迁移/种子（§4.1）；**EF 字符串列默认值需 `HasDefaultValue("Queue")` + 实体初始值**，新建与种子行显式赋值（§4.1 ③） |
| 13 | 两份 DDL：`KDS-DDL-SQLite.sql` `TerminalConfig` 语音段 `EnableVoice`(L192)/`EnableCall`(L193)，升级段 L1031–1088；`KDS-DDL-SqlServer.sql` L166–167，升级段 L974–1033；`SchemaContractTests`：29 表 / 77 索引 + `SchemaContractTests.VoicePlayback.cs` 列对齐/升级语句断言 | +1 列（新库段 + 升级段各 1 行两引擎逐列对齐），表/索引计数不变（§4.1） |
| 14 | 管理端原型 `docs/ProtoType/admin.html`：终端卡/抽屉「本屏语音播报 / 重复播报次数」（L869–872、L1302–1305；`case 'term:voiceEnable'` L4057、`case 'term:callRepeat'` L4596 各自发 `PUT …/terminals/{uid}/Voice`，**必带 `EnableVoice` 当前值**）；门店设置「播报落点」（L1315、L4079 → `PUT /api/Admin/StoreConfig/Voice`） | 终端卡/抽屉加第三个控件（冲突策略下拉）；门店设置页**不动** |
| 15 | 语言包 `docs/Design/lang/{zh-CN,zh-TW,en-US}.json` 现各 1303 条（有门禁计数）；`adm.term.voiceEnable` / `adm.term.callRepeat` / `adm.voice.*` 已存在 | +4 key（三语），门禁计数 1303→1307（§4.8 / §9） |
| 16 | e2e：`tests/web/e2e/voice-player.spec.ts`（V1–V6，SignalR 桩 + `<audio>` 桩 `window.__audioHold/__audioPolicy` + `page.route` 拦 Audio/Ack）、`admin-voice.spec.ts`（管理端语音用例，含 L0 语言包 key 断言） | 新增抢占用例 + 管理端策略控件用例；**现有 `__audioHold` 桩即可造「在播」态**（§10） |

> **PRD 联动状态提醒**：`docs/Design/voice-screen-playback.md §9` 的 PRD 变更清单（07 §9.1/§9.2/§9.15c、08 §10.5/§10.6/§10.8、04 §3.5.3、09、10 等）**尚未落**（已核对 PRD 07/08 里仍无 `VoiceOutput/VoiceTerminalId/PlayTerminalId`）。本方案新增字段/端点差异**与那批清单同批写入**，PM 排卡时合并到同一张「文档联动」卡（§9 末注）。

### 1.2 口径裁决（冲突 / 缺口一次收口）

| # | 现状（出处） | 冲突 / 缺口 | 本方案裁决 |
|---|---|---|---|
| **C1** | 卡面要决定「策略放 `StoreConfig`（整店默认）还是 `TerminalConfig`（每屏可覆盖整店）」 | 放哪一层？ | **放 `TerminalConfig`（屏级），不做两层覆盖**（D1/§5）。`VoiceOutput`/`VoiceTerminalId` 是「谁播」= 门店级；冲突策略是「本屏作为落点怎么播」= 屏级，与 `EnableVoice`/`CallRepeatCount` 同轴；屏级天然搭既有 `PUT …/terminals/{uid}/Voice` + `ConfigChanged` 推送通道；`VoicePlay.ConflictPolicy` 从目标屏快照取值（§4.3） |
| **C2** | 07 §9.15c `CallLog.SpeakResult` 三值 `Skipped/Success/Failed`；`ErrorMessage` 是「失败原因」短码列（nvarchar(200)）；`voice-call.md` §5.4 明写「不设 Pending 枚举值」 | 被抢那条怎么记？新枚举 `Preempted` 还是 `Failed`+`ErrorMessage`？ | **`SpeakResult='Failed'` + `ErrorMessage='Preempted'`**（`ErrorMessage` 值域新增 `Preempted`）；屏端回执 `Result:"Failed", Error:"Preempted"`。不加 `SpeakResult` 第四值（波及 07 枚举说明、管理端筛选/统计/失败率文案、既有断言；且 `ErrorMessage` 已能精确区分），不给 Ack 加 `Result:"Preempted"`（改白名单、零收益）。管理端展示把 `Failed+Preempted` 标「被抢占」而不是故障（§9 清单） |
| **C3** | 抢占时屏上可能有最多 3 条已在 FIFO 队列里等 | 清空还是保留？ | **清空**，且每条被清的都回执 `Failed/Preempted`（D5）。保留会让「最新一条」先播、旧条随后插播 → 顺序错乱且抢占语义自相矛盾（被「打断」的旧条还是播了）；清空不丢账（每条都有 `CallLog` 行 + 终值） |
| **C4** | `voice-screen-playback.md` D11/R7：队列容量 4、满则 `PlayQueueFull` | 抢占模式还要容量 4 / `PlayQueueFull` 吗？ | **不要**（D6）：抢占模式下队列恒空（新条接管前先清空），容量判定无意义；且若保留，队列满时丢的会是**最新**那条——恰是抢占最不该丢的。`PlayQueueFull` 只在 `Queue` 模式出现 |
| **C5** | 屏端已从 `/Config` 拿 `uiConfig.enableVoice/callRepeatCount`；VoicePlay 载荷有 `Volume/RepeatCount` | 策略从哪来：屏幕本地配置还是消息字段？ | **消息字段 `VoicePlay.ConflictPolicy`**（D7）：配置变更与在播/排队的时序无需在屏上维护状态；一条消息的策略在派发瞬间定格、可追溯；`/Config` 与 `ConfigChanged` 也带（回显/排查/UI 用），但**不作播放判定依据** |
| **C6** | `VoiceOutput=Master` 时 `VoiceDispatchService` 单消费者 `for i in 1..Repeat → SpeakAsync` 串行；`VoiceJob.Output != "Screen"` | Master 模式要不要抢占（跳过队列里未播的旧 job）？ | **不支持、忽略策略**（D9）：Master 模式 `ResolveConflictPolicy` 恒 `Queue`，`VoicePlay` 根本不发。V1 `Master` 是可退回的兼容路径（voice-screen-playback Q3），预抢占需在 Master 队列里做「撤销未播 job + 回填 `Preempted`」，属另一条链路，列 Q3 不默认做 |
| **C7** | 自动叫号（`AutoAllExpo`）与手动（`Manual`）共用同一 64 条带桌锁、同一冷却、同一派发 FIFO；无优先级字段 | 抢占/排队时自动 vs 手动有无优先级？ | **不设优先级**（D10）：`Queue` 按到达顺序；`Preempt` 后到者胜（不区分来源）。单条 ~3 s、同桌冷却、`CallLog.TriggerSource` 已有两值仅用于区分来源与统计。要「手动优先」需新配置 + 新优先级字段 + 屏端排序逻辑，列 Q4 不默认做 |
| **C8** | `CallRepeatCount` 1~5（`TerminalConfig`），`ResolveRepeatCount` 夹紧、`VoiceDispatchService`/`BuildVoicePlayDto` 再夹紧；`VoicePlay.RepeatCount` 下发 | 1~5 够不够？要不要按场景/按叫号单独指定？ | **维持 1~5、屏级一套、不新增覆盖维度**（D11 / §3.5）：V1 触发只有 `Call`/`AllDone` 两场景；「不播」由 `EnableVoice=false` 承担（不引入 0）；抢占打断第 i 次即止，不续播 |
| **C9** | `voice-screen-playback.md` §4.10：`VoiceOutput`/`VoiceTerminalId` 变更**不推** `ConfigChanged`、不递增 `ConfigVersion` | 新字段变更要不要推 `ConfigChanged`？ | **推**（D8）：`VoiceConflictPolicy` 是屏级列，走既有 `UpdateTerminalVoiceAsync` 的「变化 → `ConfigVersion+1` → 重载投影 → 只推本屏 `ConfigChanged`」；同值幂等不推。注意：推 `ConfigChanged` 只是让 `uiConfig` 保持新鲜，**不驱动**播放（C5） |
| **C10** | `voice-screen-playback.md` R10：不补播；R8 回执幂等（条件 UPDATE） | 抢占与「不补播 / 幂等 / 冷却 / 去重」是否冲突？ | **全部沿用**：抢占不重播、不续播、不写新 `CallLog` 行、不占/不退冷却、不绕 `seenCallLogUids` 去重；被抢 `Preempted` 终值行永不被后续条件 UPDATE 覆盖（§6 R11–R16） |

---

## 2. 关键决策总表

| # | 决策 | 选型 | 为什么不选另一个 |
|---|---|---|---|
| **D1** | 策略归属 | **`TerminalConfig.VoiceConflictPolicy`（屏级）**，整店一套默认靠「所有屏默认同为 `Queue`」自然成立 | 否决 `StoreConfig`（整店一列）：「谁播」属门店（`VoiceOutput/VoiceTerminalId`），「本屏怎么播」属屏幕（`EnableVoice/CallRepeatCount`）；多个播报点可能各要不同策略（如传菜口屏取 `Preempt`、大厅屏取 `Queue`）；门店级改动按 §4.10 不推 `ConfigChanged`，屏下一次拉 `/Config` 才知道；屏级直接搭既有窄写 + 推送。否决「两层（`StoreConfig` 默认 + `TerminalConfig` nullable 覆盖）」：多一个 null 三态 + 继承规则 + 自检解释「生效值」，V1 唯一默认值就是 `Queue`，收益为零 |
| **D2** | 字段名 / 取值 / 默认 | `VoiceConflictPolicy`；`Queue`（默认）/ `Preempt`；去空白忽略大小写归一化；脏值按 `Queue` 跑 + 自检 `Warn: VOICE_CONFLICT_POLICY_INVALID` | 不选中文枚举、不选 int 0/1：与 `VoiceOutput`/`SkipReason`/`ErrorMessage` 全仓短英文码风格一致；`Queue`/`Preempt` 直接可读在 `VoicePlay` 载荷与日志里 |
| **D3** | 抢占语义 | 新到消息 `ConflictPolicy=Preempt` → ① 停当前（`abort()` 在途 fetch、`audio.pause()`、`currentTime=0`、解除 `ended` 监听、让 `playVoiceOnce` promise 立即 settle）② 清空 `voice.queue` ③ 被中断与被清空的每条 `Ack Failed/Preempted` ④ 立即起播新条 | 否决「等当前播完再停」：不是抢占；否决「只停当前、保留队列」：见 C3 |
| **D4** | 被抢结果落账 | `SpeakResult='Failed'` + `ErrorMessage='Preempted'`；Ack 走既有 `Result:"Failed", Error:"Preempted"` | 否决新 `SpeakResult='Preempted'`（C2）；否决 Ack 新 `Result` 值（改校验白名单）；否决写 `Success`（没播完，账实不符）；否决留待播等超时（误记 `ScreenAckTimeout`） |
| **D5** | 抢占下旧排队条目 | **清空 + 逐条 `Ack Failed/Preempted`**（FIFO 顺序） | 否决保留（C3）；否决静默丢弃（无 Ack 则每条挂到 `ScreenAckTimeout`，账上「超时」而非「被抢」） |
| **D6** | 抢占下队列容量 | **不做容量判定**（队列恒空）；`Queue` 模式维持 `VOICE_QUEUE_MAX=4` + `PlayQueueFull` | 见 C4 |
| **D7** | 策略判定依据 | **每条 `VoicePlay` 自带的 `ConflictPolicy`**（Master 从目标屏快照取值，缺省/无法识别 → `Queue`） | 否决屏端读 `uiConfig`：`/Config` 与消息不同步（旧消息按新配置处理？），且 `ConfigChanged` 可能丢/迟；消息带值 ⇒ 行为由「派发那一刻的配置」唯一决定 |
| **D8** | 配置下发面对称性 | `VoicePlay`（权威） + `GET …/Config`（尾 +1，回显/排查） + `ConfigChanged`（尾 +1，uiConfig 保鲜） + `AdminTerminalDto`（尾 +1，管理端回显） | 只放 `VoicePlay`：`/Config` 与 `AdminTerminalDto` 就看不见该字段，管理端回显断链（同 `EnableVoice/CallRepeatCount` 先例：四处都有）；只放 `/Config`：见 D7 |
| **D9** | `Master` 模式 | 忽略策略（恒 `Queue`，不发 `VoicePlay`，主机动声串行不变） | 见 C6；列 Q3 |
| **D10** | 自动 vs 手动优先级 | 不设优先级；`Queue` 到达顺序、`Preempt` 后到者胜 | 见 C7；列 Q4 |
| **D11** | 循环次数 | `CallRepeatCount` 1~5 不动；不加按场景/按叫号/0=不播 | 见 C8 / §3.5 |
| **D12** | 屏端并发/竞态守卫 | 每个在播条目一个**身份对象**（`voice.current`）+ `acked` 一次性标志 + `aborted` 标志；完成回调只清「仍是自己」的 `voice.current`；抢占后旧条目后续回调一律不再 Ack、不再清 `voice.current` | 不靠“最后写赢”：现状 `pumpVoiceQueue` 的 `.then` 无条件 `voice.playing=null; voice.pumping=false`，抢占起播新条后旧 `.then` 会把新条的 `playing` 清掉并再次 `pumpVoiceQueue` → 双播/状态错乱（★ 最容易写错，§7 B2/B8/B9 覆盖） |
| **D13** | 配置变更生效点 | **只对之后到达的 `VoicePlay` 生效**；已在播的播完、已排队的按原样播完；不因 `ConfigChanged` 立刻清队列 | 否决「切到 `Preempt` 立刻清队列」：屏端多一个配置驱动分支，且 `ConfigChanged` 可丢/页面可能没订阅到 → 行为不可预期；队列最多 3 条（≈10 s）自然播完。列 Q7 供 PM 确认 |
| **D14** | 兼容策略 | 契约全部尾部 additive + 缺省值；旧屏忽略未知字段 ⇒ `Preempt` 降级成排队；新屏收到无 `ConflictPolicy` 的消息 ⇒ 归一化 `Queue` | 不升协议版本号（既有字段从未版本化）；灰度期双向兼容见 §7 B32/B33 |

---

## 3. 冲突策略语义

### 3.1 名词与不变量

| 名词 | 定义 |
|---|---|
| **策略（ConflictPolicy）** | 一条 `VoicePlay` 消息携带的策略值：`Queue` = 若屏上已有在播/排队则进 FIFO 等待；`Preempt` = 立即接管 |
| **在播条目（current）** | 屏端已开始取音频或正在 `<audio>` 播放的条目（含 `fetch` 在途、第 i 次循环中） |
| **排队条目（queued）** | `Queue` 策略下 `voice.queue` 中等待 FIFO 消费的条目（≤3，加上在播合计 ≤4） |
| **被抢占（Preempted）** | 在播条目被 `Preempt` 消息中断，或排队条目被 `Preempt` 消息清空；两者统一记 `Failed/Preempted` |

**不变量（写死，进单测）**

- **I1** 一条 `CallLog` 至多一个终值（既有两阶段写 + 条件 UPDATE，不变）。
- **I2** 同一时刻屏上至多 1 条在播（不叠音，`voice-screen-playback` R7 不变）。
- **I3** 抢占判定只看**新到消息**的 `ConflictPolicy`，不回溯当前配置。
- **I4** 每一条收到且通过去重（`seen`）的 `VoicePlay`，最终必须发出**恰好一次** `Voice/Ack`（`Played` / `Failed+码` 之一，网络失败重试 1 次后放弃）。被中断/被清空也必须是 `Failed/Preempted`，不得无声丢弃。
- **I5** 抢占不改变冷却、桌锁、去重、`SkipReason` 优先级、不补播、不写新 `CallLog` 行。
- **I6** `Preempt` 消息永远不会因为「队列满」被拒：它清空旧队列后必然起播。

### 3.2 屏端 `VoicePlayer` 状态机（`docs/ProtoType/app.html` §4.9 改写口径）

状态：`idle` →（`voiceStartItem`）→ `fetching` → `playing(repeat i/N)` → `acked(Played|Failed)` → `idle`；任一在播态收到 `Preempt` → `aborted(Preempted ack)` → `idle`（并同步起播新条）。

| 事件 | `Queue` 消息（含缺省/无法识别） | `Preempt` 消息 |
|---|---|---|
| `VoicePlay(L)` 到达且 `seen` 命中 | 忽略（不播、不 Ack、不影响在播） | **同样忽略**（重推不得抢占自己，§7 B10） |
| `VoicePlay(L)` 到达且 `seen` 未命中，`idle` | 入队 → 立即消费 | 直接起播（无 Ack 他人） |
| 同上，正在播 / 连续到达 | 入队（在播+排队 ≥4 → `Ack Failed/PlayQueueFull` 并丢弃本条） | **停当前（Ack `Preempted`）→ 清队列（逐条 Ack `Preempted`）→ 起播本条** |
| 当前条 `ended` 且循环次数已满 | `Ack Played` → 取下一条 | 同左（无差别） |
| 当前条 `error` / `play()` 非 `NotAllowedError` 拒绝 | `Ack Failed/PlayError` → 取下一条 | 同左 |
| 当前条 `NotAllowedError` | `markVoiceLocked()` + `Ack Failed/AutoplayBlocked`（不补播） | 同左（若此刻正被抢占，以 `acked` 一次性为准，先到者胜） |
| `fetch` 非 200 / 网络错 | 404→`AudioNotFound`，其它→`AudioFetchFailed` | 同左；**若已被抢占中止（`aborted`）则不发任何 Ack**（抢占处理器已发 `Preempted`） |
| 抢占发生时当前条 `aborted` | — | `playVoiceOnce` promise 立即 settle（reject 一个 `{name:'Preempted'}` 哨兵）；`playVoiceItem` 识别哨兵直接 return，**不报 `PlayError`** |

### 3.3 抢占时序（含第 N 次循环中被打断）

```
t0  屏在播 A（RepeatCount=3，正在第 2 次循环；voice.current = itemA, voice.playing = A.CallLogUid）
t1  Hub 推 VoicePlay(B, ConflictPolicy="Preempt")
    onVoicePlay(B):
      ① seen 去重（B 未见过）→ 入 seen(32)
      ② policy = normalize(dto.ConflictPolicy) == 'Preempt'
      ③ voiceStopCurrent():
           itemA.aborted = true
           itemA.controller.abort()            // 若在 fetch 阶段
           itemA.audio.pause(); currentTime=0  // 若已起播
           itemA.cancelPlay()                  // 让 playVoiceOnce 立即 settle（不等 ended）
           voiceAckOnce(itemA, 'Failed', 'Preempted')   // → ackChain 入队
           voice.current = null; voice.playing = null
      ④ 清队列：dropped = voice.queue.splice(0)
           for each d in dropped（FIFO 顺序）: sendVoiceAck(d, 'Failed', 'Preempted')
      ⑤ voiceStartItem(B)  // 立即；无容量判定；B 按自己 RepeatCount 播 N 次
t2  Master 收 Ack(A, Failed, Preempted) → ackTracker.TryComplete(A) 命中 → 条件 UPDATE
      CallLog(A): SpeakResult='Failed', ErrorMessage='Preempted' → 200 Accepted=true
t3  B 播完 → Ack(B, Played, null) → CallLog(B): Success
```

> 旧的 `pumpVoiceQueue` 链在 `itemA` settle 后仍会执行其 `.then`：它以 `voice.current === itemA` 为条件才清 `voice.current/voice.playing`（此刻已是 `itemB` → 不清），随后 `voice.pumping=false` 并调 `pumpVoiceQueue()`（`voice.current != null` → 直接返回）。**这是 D12 的落地形态**。

### 3.4 Master 侧链路变化点

| 位置 | 现状 | 变化 |
|---|---|---|
| `src/Kds.Core/Voice/VoiceConflictPolicies.cs` | 无 | **新增**：`Queue`/`Preempt` 常量 + `IsValid` + `Normalize`（仿 `VoiceOutputModes`，§4.2） |
| `CallService.ResolveConflictPolicy(voiceTarget)` | 无 | **新增**：`Screen` ∧ 目标屏有效 → `Normalize(target.VoiceConflictPolicy)`；否则（`Master` / 无效）→ `Queue`。不查库（读 `TerminalState`） |
| `CallService.CallAsync` / `TryAutoAllExpoAsync` 的 `new VoiceJob(...)` | 9 个实参 | 尾补 `ConflictPolicy: ResolveConflictPolicy(voiceTarget)`（两处） |
| `VoiceJob` | 尾 `Output="Master"`, `Guid? TargetTerminalId=null` | 尾 `+ string ConflictPolicy = "Queue"` |
| `VoiceDispatchService.BuildVoicePlayDto(job, target, entry)` | 9 字段 | 尾 `+ ConflictPolicy: VoiceConflictPolicies.Normalize(job.ConflictPolicy)` |
| `VoicePlayDto` | 9 字段 | 尾 `+ string ConflictPolicy = "Queue"` |
| `VoiceDispatchService.ProcessScreenJobAsync` S1–S7 | — | **不改**（不等待回执、不重试、不重推） |
| `VoicePlaybackService.AckAsync` / `VoiceAckTracker` | — | **不改**（`Failed`+`Error:"Preempted"` 走既有分支） |
| `CallService.ResolveSkipReason`（6 档优先级） | — | **不改** |
| `VoiceErrorMessages` | 屏侧码常量 | `+ public const string Preempted = "Preempted";`（仅文档/测试引用；Master 侧不产出该值） |

### 3.5 循环次数口径确认（回答卡面「确认够不够 / 是否按场景或按叫号指定」）

| 项 | 结论 | 理由 |
|---|---|---|
| 取值与上限 | **维持 `CallRepeatCount` 1~5**（`TerminalConfig`，默认 1） | 单条约 3.2 s（实测 `voice-screen-playback` §1.1 #14），5 次 ≈ 16 s 已是餐桌可容忍上限；再多只会压住后续叫号；回执超时公式已随 `RepeatCount` 放大（`min(120, max(N, Repeat×(ceil(ms/1000)+5)))`） |
| 归属 | **屏级一套，`Screen` = 目标屏、`Master` = 发起屏**（现状，未改） | voice-screen-playback C3/D7 已收口；与 `EnableVoice` 同轴 |
| 写入校验 | 1..5；越界 400 `CallRepeatCountOutOfRange`（既有）；脏值读取时夹紧 1..5（既有） | 不改 |
| 按场景指定（`Call` / `AllDone` / `Timeout` / `Remind` / `SoldOut` 各一个次数） | **V1 不做** | 触发点只有 `Call`/`AllDone` 两个，无客户/CR 要求；要加是 additive（如 `CallRepeatCountAllDone` 列或 JSON 列），不破本契约；列 Q6 |
| 按每次叫号指定（`/Call` 入参带次数 / 屏端可选） | **不做** | 多一处入参校验 + 审计 + UI；按钮是「一键叫号」，不该让服务员选次数 |
| `0 = 不播` / `RepeatCount=0` | **不做**（脏值 0 夹到 1） | 「不播」唯一开关是 `EnableVoice=false`（`Skipped/VoiceDisabled`）；两套关闭手段必然打架且排查时分不清是哪个关的 |
| 与抢占交互 | 正在第 i 次循环被抢 → **立即停，不续播第 i+1 次**，`Ack Failed/Preempted`（不是 `Success`） | 抢占了就是没播完；「播了一半算成功」账实不符 |

---

## 4. 接口 / 数据契约变更（可直接贴进实现卡）

### 4.1 数据层增量（**+1 列，无新表、无新索引**；两份 DDL + EF 迁移）

| 表 | 列 | SQLite | SQL Server | 可空 | 默认 | 含义 |
|---|---|---|---|:--:|---|---|
| `TerminalConfig` | `VoiceConflictPolicy` | `TEXT NOT NULL DEFAULT 'Queue'` | `nvarchar(16) NOT NULL CONSTRAINT DF_TerminalConfig_Vcp DEFAULT N'Queue'` | 否 | `Queue` | 本屏作为播报落点时「前一条没播完又来新一条」的冲突策略：`Queue`（FIFO 排队，默认 = 现状）/ `Preempt`（抢占打断）；仅 `StoreConfig.VoiceOutput=Screen` 生效（`Master` 模式忽略） |

**① 新库段（逐列对齐；位置 = 两份 DDL 的 `TerminalConfig` 「语音与叫号」段 `EnableCall` 之后）**

```sql
-- KDS-DDL-SQLite.sql —— TerminalConfig 段（现有 EnableCall 之后）
    -- 语音与叫号
    EnableVoice                     INTEGER NOT NULL DEFAULT 1,
    EnableCall                      INTEGER NOT NULL DEFAULT 1,
    VoiceConflictPolicy             TEXT    NOT NULL DEFAULT 'Queue', -- 播报冲突策略：Queue（FIFO 排队）/ Preempt（抢占打断）；voice-playback-conflict-policy §4.1

-- KDS-DDL-SqlServer.sql —— TerminalConfig 段（现有 EnableCall 之后）
    EnableVoice                     bit              NOT NULL CONSTRAINT DF_TerminalConfig_Ev  DEFAULT 1,
    EnableCall                      bit              NOT NULL CONSTRAINT DF_TerminalConfig_Ec  DEFAULT 1,
    VoiceConflictPolicy             nvarchar(16)     NOT NULL CONSTRAINT DF_TerminalConfig_Vcp DEFAULT N'Queue',
```

**② 文件尾部升级脚本段（`>>> KDS-UPGRADE-SCRIPT-BEGIN` / `<<< KDS-UPGRADE-SCRIPT-END` 之间追加；紧接既有语音播报三行之后）**

```sql
-- SQLite: 语音冲突策略（voice-playback-conflict-policy §4.1；+1 列，索引/表数不变）
ALTER TABLE TerminalConfig ADD COLUMN VoiceConflictPolicy TEXT NOT NULL DEFAULT 'Queue';
```

```sql
-- SQL Server: 语音冲突策略（voice-playback-conflict-policy §4.1；+1 列，索引/表数不变）
ALTER TABLE TerminalConfig ADD VoiceConflictPolicy nvarchar(16) NOT NULL CONSTRAINT DF_TerminalConfig_Vcp DEFAULT N'Queue';
```

**③ EF 实体 / Configuration / 迁移 / 种子**

- `src/Kds.Infrastructure/Persistence/Entities/TerminalConfig.cs`：`public string VoiceConflictPolicy { get; set; } = "Queue";`（放在 `EnableCall` 附近；**非空 + 初始值**，与 `VoiceOutput` 同风格）。
- `TerminalConfigConfiguration`：`builder.Property(x => x.VoiceConflictPolicy).IsRequired().HasMaxLength(16).HasDefaultValue("Queue");`（对齐 `StoreConfigConfiguration` 的 `VoiceOutput` 写法）。
- 迁移（SQLite 侧手写，沿用既有风格，**只 `AddColumn` × 1，不动索引**）：名 `AddVoiceConflictPolicy`（时间戳 `<yyyyMMddHHmmss>`，排在 `20261229111117_AddVoicePlaybackColumns` 之后）：

```csharp
migrationBuilder.AddColumn<string>(
    name: "VoiceConflictPolicy",
    table: "TerminalConfig",
    type: "TEXT",
    maxLength: 16,
    nullable: false,
    defaultValue: "Queue");
```

`Down` → `DropColumn`。同步 `KdsDbContextModelSnapshot`。
- **新建终端行两处显式赋值**（`AdminCommandService.cs:81` `new TerminalConfig{…}` 与 `Seed/SeedData.cs:435` `new TerminalConfig{…}`）：加 `VoiceConflictPolicy = VoiceConflictPolicies.Queue,`（`AdminCommandService` 在 `Kds.Api`，引用 `Kds.Core.Voice`；`SeedData` 在 `Kds.Infrastructure` 同理）；避免依赖哨兵/初始值差异（与既有 `EnableCall = true` 注释同因）。
- SQL Server 侧：不改 EF 迁移，按 ② 手写升级 + `SchemaContractTests`「双引擎 DDL 逐表对齐」守门（新增 1 列逐列比对 + 升级语句 `Contains` 断言，仿 `SchemaContractTests.VoicePlayback.cs`）。
- **表数 29 / 索引 77 净额不变**（不加索引：该列无查询面，只随整行投影读）。

### 4.2 值域常量（新增 `src/Kds.Core/Voice/VoiceConflictPolicies.cs`，仿 `VoiceOutputModes.cs`）

```csharp
namespace Kds.Core.Voice;

/// <summary>屏端语音播报冲突策略（设计 docs/Design/voice-playback-conflict-policy.md §4.2）。</summary>
public static class VoiceConflictPolicies
{
    /// <summary>排队：单通道 FIFO 顺序播（默认 = 现状，容量 4，满则 PlayQueueFull）。</summary>
    public const string Queue = "Queue";

    /// <summary>抢占打断：停当前 → 清排队 → 播新条（被中断/被清空记 Failed/Preempted）。</summary>
    public const string Preempt = "Preempt";

    /// <summary>是否合法：去空白后不区分大小写等于 <see cref="Queue"/> 或 <see cref="Preempt"/>。</summary>
    public static bool IsValid(string? raw)
    {
        var trimmed = raw?.Trim();
        return string.Equals(trimmed, Queue, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, Preempt, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>归一化：去空白 + 不区分大小写匹配 <c>Preempt</c>，其它（含空 / <see langword="null"/> / 脏值）→ <see cref="Queue"/>。</summary>
    public static string Normalize(string? raw)
        => string.Equals(raw?.Trim(), Preempt, StringComparison.OrdinalIgnoreCase) ? Preempt : Queue;
}
```

**约定（写死，进单测）**

| # | 约定 |
|---|---|
| P1 | `Normalize` 是唯一读取口径：快照投影、`VoiceJob`→`VoicePlayDto`、屏端 `voiceNormalizePolicy` 三处语义一致（去空白、忽略大小写、非 `Preempt` 一律 `Queue`） |
| P2 | 写端点用 `IsValid` 严格校验（脏值拒绝 400 `InvalidVoiceConflictPolicy`）；读路径用 `Normalize` 容错（脏值按 `Queue` 跑 + 自检 Warn）——与 `VoiceOutput` 同口径 |
| P3 | 常量值大小写写死：`Queue` / `Preempt`（线上 JSON 与库内值均此拼写） |

**`VoiceErrorMessages` 追加 1 常量**（`src/Kds.Infrastructure/Voice/VoiceConstants.cs`）：

```csharp
/// <summary>屏端被抢占（在播被 Preempt 消息中断，或排队条目被清空；设计 voice-playback-conflict-policy §4.4）。</summary>
public const string Preempted = "Preempted";
```

### 4.3 投影 + `VoiceJob` + `VoicePlayDto`（Master → 屏端）

**`TerminalState`（`src/Kds.Api/Snapshot/SnapshotModels.cs`，位置记录尾部追加，带默认不破既有构造）**

```csharp
public sealed record TerminalState(
    ...,
    bool EnableVoice = true,
    int CallRepeatCount = 1,
    /* ↓ 新增（放记录最后，排在 Print 三列等既有尾字段之后亦可，只要不给中间插参） */
    string VoiceConflictPolicy = "Queue");
```

- `TerminalState.Empty` / 测试夹具 `new TerminalState(...)` 构造调用不传 → 默认 `"Queue"`（既有断言不破）。
- `SnapshotLoader.ProjectTerminal`（L399–400 之后）追加：`VoiceConflictPolicies.Normalize(terminal.VoiceConflictPolicy)`（0 额外查询）。
- `StoreState` **不改**。

**`VoiceJob`（`src/Kds.Infrastructure/Voice/VoiceJob.cs`）**

```csharp
public sealed record VoiceJob(
    Guid CallLogUid, string Text, string Lang, int Volume, int Rate, string? OutputDevice,
    int RepeatCount, string ProviderName,
    string Output = "Master",
    Guid? TargetTerminalId = null,
    string ConflictPolicy = "Queue");   // 新增：Queue | Preempt（Screen 模式 = 目标屏的 VoiceConflictPolicy；Master 模式恒 Queue）
```

**`VoicePlayDto`（`src/Kds.Infrastructure/Voice/VoicePlayDto.cs`）**

```csharp
public sealed record VoicePlayDto(
    Guid CallLogUid, string Text, string Lang, string AudioUrl, string ContentType,
    int DurationMs, int Volume, int RepeatCount, DateTimeOffset ExpireAt,
    string ConflictPolicy = "Queue");   // 新增：屏端判定依据（缺省/未知 → 按 Queue 处理，向后兼容旧屏）
```

**`VoicePlay` Hub 载荷（PascalCase；尾部 +1，§4.7 原样其余字段）**

```jsonc
// Hub 方法 "VoicePlay"（Master → 终端）
{
  "CallLogUid": "c0a1e2f3-0000-0000-0000-000000000001",
  "Text": "A05桌，菜品已好",
  "Lang": "zh-CN",
  "AudioUrl": "/api/Terminal/3f0a…/Voice/Audio/c0a1e2f3-0000-0000-0000-000000000001",
  "ContentType": "audio/wav",
  "DurationMs": 3183,
  "Volume": 100,
  "RepeatCount": 2,
  "ExpireAt": "2026-12-29T12:01:00+08:00",
  "ConflictPolicy": "Queue"            // 新增："Queue" | "Preempt"（= 目标屏 VoiceConflictPolicy 归一化值；缺省/其它值屏端按 Queue）
}
```

- **`VoiceJob` 填值两处**（`CallService.CallAsync` L328、`CallService.TryAutoAllExpoAsync` L574）：`ConflictPolicy: ResolveConflictPolicy(voiceTarget)`。
- `ResolveConflictPolicy` 口径（写死）：

```
ResolveConflictPolicy(voiceTarget):
  若 voiceTarget.Output != Screen            → "Queue"
  若 !voiceTarget.IsValid 或 TargetTerminalId 为 null → "Queue"
  若 snapshot 取不到该屏                      → "Queue"
  否则 → VoiceConflictPolicies.Normalize(target.VoiceConflictPolicy)
```

- `CallResponse`（`/Call` 响应）**不改**（不带该字段）。
- `VoicePlaybackService` / `VoiceAckTracker` / `VoiceDispatchService.ProcessScreenJobAsync` 逻辑**不改**；仅 `BuildVoicePlayDto` 多传一个实参。

### 4.4 终端 `GET /api/Terminal/{terminalId}/Config` 与 `ConfigChanged`

`TerminalConfigResponse` 尾部 +1（默认值 = 现状语义，既有构造调用不破）：

```csharp
public sealed record TerminalConfigResponse(
    string ErrorCode, Guid TerminalId, int ConfigVersion, bool IsEnabled,
    bool EnableScreenWindowControls, int CardRows, bool EnableOperate = false,
    string SoldOutMode = "PosConfirm", bool SupportsUnableToCook = true, bool SupportsSoldOut = true,
    bool EnableCall = true, bool EnableVoice = true, string CurrentLang = "zh-CN",
    int CallRepeatCount = 1, string VoiceOutput = "Screen", Guid? VoiceTerminalId = null,
    string VoiceConflictPolicy = "Queue");   // 新增：本屏冲突策略（归一化值；回显/排查用，屏端不作播放判定）
```

`ConfigChangedDto` 尾部 +1：

```csharp
public sealed record ConfigChangedDto(
    Guid TerminalId, int ConfigVersion, bool EnableScreenWindowControls, int CardRows,
    bool EnableVoice = true, bool EnableCall = true, int CallRepeatCount = 1,
    string VoiceConflictPolicy = "Queue");   // 新增
```

- 读路径不变：`OkConfig`（`AdminCommandService.cs:1395`，`GET …/Config` 与 `PUT …/CardRows` 回包同形）与 `PushConfigChangedAsync`（L1337）各补 1 个实参（取 `TerminalState.VoiceConflictPolicy`，0 查库）。
- 语义：`VoiceConflictPolicy` 是屏级列 → 变更**要**递增本屏 `ConfigVersion` 并推本屏 `ConfigChanged`（与 `EnableVoice/CallRepeatCount` 一致）；`VoiceOutput` / `VoiceTerminalId`（门店级）仍**不推**（voice-screen-playback §4.10 不变）。
- 屏端 `app.html`：`uiConfig` 存 `voiceConflictPolicy`（仅回显/探针，见 §4.6）。

### 4.5 管理端 `PUT /api/Admin/terminals/{uid}/Voice`（扩 1 个可选字段）

**请求（`AdminTerminalVoiceRequest` 尾部 +1）**

```jsonc
// PUT /api/Admin/terminals/{uid:guid}/Voice   （权限 ConfigEdit；X-Kds-Request: 1；会话 同既有）
{
  "EnableVoice": true,             // 必填（不变）；null/缺失 → 400 VALIDATION_FAILED Reason=EnableVoiceRequired
  "CallRepeatCount": 2,            // 可选（不变）；缺省/null = 不改；给值必须 1..5，否则 Reason=CallRepeatCountOutOfRange
  "VoiceConflictPolicy": "Preempt" // 新增 可选；缺省/null = 不改；给值必须 Queue|Preempt（去空白/忽略大小写），否则 Reason=InvalidVoiceConflictPolicy
}
```

```csharp
public sealed class AdminTerminalVoiceRequest
{
    public bool? EnableVoice { get; init; }
    public int? CallRepeatCount { get; init; }
    /// <summary>本屏冲突策略（可选；Queue | Preempt，大小写不敏感；缺省 = 保持原值）。</summary>
    public string? VoiceConflictPolicy { get; init; }
}
```

**校验顺序（写死）**：① `EnableVoice` 缺失/null → `EnableVoiceRequired`；② `CallRepeatCount` 给值越界 → `CallRepeatCountOutOfRange`；③ `VoiceConflictPolicy` 给值且 `!VoiceConflictPolicies.IsValid` → **`InvalidVoiceConflictPolicy`**（新增 Reason）；④ 终端不存在/软删 → `TerminalNotFound:{uid}`（400，不变）。
**归一化**：`policy = request.VoiceConflictPolicy is null ? entity.VoiceConflictPolicy : VoiceConflictPolicies.Normalize(request.VoiceConflictPolicy)`（`IsValid` 已过，`Normalize` 结果即规范值）。
**幂等比较**：三值（`EnableVoice`、`CallRepeatCount`、`policy`）全部未变 → 200 原值、不写库、不递增 `ConfigVersion`、不重载投影、不推 `ConfigChanged`。
**变化**：写 3 列 + `ConfigVersion += 1` + `UpdatedAt` 秒级 + `UpdatedBy` → SaveChanges → `ReloadProjectionAsync` → 只推本终端 `ConfigChanged`（含新 `VoiceConflictPolicy`）→ 返回刷新后的 `AdminTerminalDto`。不写 `OperationLog`（与既有窄写一致）。

**响应（`AdminTerminalDto` 尾部 +1）**

```csharp
public sealed record AdminTerminalDto(
    ..., bool EnableVoice = true, bool EnableCall = true, int CallRepeatCount = 1,
    bool EnablePrint = false, bool EnableReprint = false, int PrintPriority = 0,
    string VoiceConflictPolicy = "Queue");   // 新增：本屏冲突策略（归一化值）
```

```jsonc
// 200 OK（AdminWriteResponse<AdminTerminalDto>，与既有同形：Item = 刷新后的终端条目，尾部多 1 字段）
{ "ErrorCode": "OK", "Item": { "Uid": "3f0a…", "TerminalCode": "EXP-01", "…": "…",
  "EnableVoice": true, "EnableCall": true, "CallRepeatCount": 2, "VoiceConflictPolicy": "Preempt" } }
```

- `AdminQueryService.GetTerminals`（`src/Kds.Api/Services/AdminQueryService.cs:35` 附近）补映射 `terminal.VoiceConflictPolicy`；其余查询路径不受影响。
- 整块 `PUT /api/Admin/terminals/{uid}`（`AdminTerminalRequest` / `UpdateTerminalAsync`）**不改请求字段、不碰该列**（同 voice-screen-playback C11 理由）。
- 不新增端点；`PUT /api/Admin/StoreConfig/Voice` **不改**（本方案无门店级字段）。

### 4.6 屏端页面契约（`docs/ProtoType/app.html` §4.9 VoicePlayer 改写口径）

**结构**：现有 `voice` 对象改为「当前条目对象 + 队列」；新增字段如下（其余 `seen/unlocked/muted/ackChain/packs/bar/mutedEl` 不动）：

```js
var voice = {
  queue: [],           /* 待播 FIFO（Queue 模式才可能有；元素 = VoicePlayDto） */
  current: null,       /* 在播条目对象（§4.6.2）；null = 空闲 */
  playing: null,       /* 在播 CallLogUid（KDS_CLIENT.voice() 探针沿用） */
  pumping: false,      /* Queue 模式消费中 */
  lastPolicy: null,    /* 最近一条 VoicePlay 归一化后的策略（探针用） */
  seen: [], unlocked: true, muted: false, ackChain: Promise.resolve(), packs: {}, bar: null, mutedEl: null
};
```

**`4.6.1` 策略归一化 + 关停原语（函数级契约，实现细节由 coder 定）**

| 函数 | 契约 |
|---|---|
| `voiceNormalizePolicy(p)` | `String(p == null ? '' : p).trim().toLowerCase() === 'preempt' ? 'Preempt' : 'Queue'`（与 `VoiceConflictPolicies.Normalize` 同口径） |
| `voiceAckOnce(item, result, error)` | `item.acked` 已 true → 直接返回；否则置 true 并 `sendVoiceAck(item.dto, result, error)`（**每条至多一次 Ack**，I4） |
| `voiceStopCurrent()` | `voice.current` 为空 → 返回。否则：`item.aborted = true`；`item.controller` 存在则 `abort()`；`item.audio` 存在则 `pause()` + `currentTime = 0`；调 `item.cancelPlay()`（使 `playVoiceOnce` promise 立即 settle）；`voiceAckOnce(item, 'Failed', 'Preempted')`；`voice.current = null; voice.playing = null`。**全程同步**（在 `onVoicePlay` 同一 task 内完成，保证「立即停」） |
| `voiceDropQueueAsPreempted()` | `var dropped = voice.queue.splice(0)`；按 FIFO 顺序对每个 `dto` 调 `sendVoiceAck(dto, 'Failed', 'Preempted')` |

**`4.6.2` 条目对象（`voiceStartItem(dto)` 创建并返回其完成 Promise）**

```
item = {
  dto: dto,
  acked: false,        // voiceAckOnce 一次性标志
  aborted: false,      // 被抢占标志
  controller: (typeof AbortController === 'function') ? new AbortController() : null,
  audio: null,         // 起播后挂 <audio> 元素（供抢占 pause）
  objectUrl: null,
  cancelPlay: null     // playVoiceOnce 注册：调用即让当前等待的 promise 以 {name:'Preempted'} reject
}
voice.current = item; voice.playing = String(dto.CallLogUid);
playVoiceItem(item).catch(function () {}).then(function () {
  if (voice.current === item) { voice.current = null; voice.playing = null; }   // ★ 身份守卫（D12）
  if (!voice.pumping) { pumpVoiceQueue(); }   // Queue 模式：仅当不是 pump 链在驱动时补一次
});
```

**`4.6.3` `onVoicePlay(dto)`（改写；去重与容量口径）**

```
onVoicePlay(dto):
  if !dto || !dto.CallLogUid: return
  key = String(dto.CallLogUid).toLowerCase()
  if voice.seen.indexOf(key) >= 0: return            // 去重最优先（两种策略一致；重推不得抢占自己）
  voice.seen.push(key); if len > 32 shift
  var policy = voiceNormalizePolicy(dto.ConflictPolicy); voice.lastPolicy = policy
  if (policy === 'Preempt'):
      voiceStopCurrent()             // 停当前（若在播）→ Ack 当前 Failed/Preempted
      voiceDropQueueAsPreempted()    // 清排队（若有）→ 逐条 Ack Failed/Preempted
      voiceStartItem(dto)            // 立即起播；不做容量判定（I6）
      return
  // Queue（现状不变）
  pending = (voice.playing != null ? 1 : 0) + voice.queue.length
  if (pending >= VOICE_QUEUE_MAX): sendVoiceAck(dto, 'Failed', 'PlayQueueFull'); return
  voice.queue.push(dto); pumpVoiceQueue()
```

**`4.6.4` `pumpVoiceQueue()`（仅 Queue 模式驱动；保留单通道串行）**

```
pumpVoiceQueue():
  if voice.pumping || voice.current != null || !voice.queue.length: return
  var dto = voice.queue.shift(); voice.pumping = true
  voiceStartItem(dto).then ?                     // 见下：与 voiceStartItem 的完成 Promise 串联
      // 实现口径：pump 用一个本地 promise（内部 await voiceStartItem 的完成）→ .then:
      //   voice.pumping = false; pumpVoiceQueue()
```

> 实现可选：让 `voiceStartItem(dto)` 返回 `Promise`（在 `.then` 身份守卫之后 resolve），`pumpVoiceQueue` 用 `voiceStartItem(dto).then(function () { voice.pumping = false; pumpVoiceQueue(); })`；`onVoicePlay` 的 Preempt 分支忽略返回 Promise。**要求**：`voice.pumping` 只由 pump 链清，抢占不碰 `voice.pumping`；抢占起播的新条不会因为旧 pump 链的 `.then` 被清 `voice.current/voice.playing`（身份守卫）。

**`4.6.5` `playVoiceItem(item)`（改写要点；其余与现状同）**

1. `fetch(dto.AudioUrl, { headers: deviceKey?…, cache: 'no-store', signal: item.controller ? item.controller.signal : undefined })`；catch：`if (item.aborted) return;` 否则 `voiceAckOnce(item,'Failed','AudioFetchFailed')`。
2. `response.status !== 200`：`if (item.aborted) return;` 否则 `voiceAckOnce(item,'Failed', status===404?'AudioNotFound':'AudioFetchFailed')`。
3. `blob` 失败同上（`item.aborted` 先判）。
4. `objectUrl = URL.createObjectURL(blob); audio = new Audio(objectUrl); audio.volume = clamp(Volume,0,100)/100; item.audio = audio; item.objectUrl = objectUrl;`
5. 循环：`for (var i = 0; i < repeat; i++) { if (item.aborted) return; if (i > 0) try { audio.currentTime = 0 } catch(e){}; await playVoiceOnce(audio, item); if (item.aborted) return; }`
6. 全成：`voiceAckOnce(item, 'Played', null)`。
7. catch：`if (item.aborted) return;`；`err.name === 'NotAllowedError'` → `markVoiceLocked()` + `voiceAckOnce(item,'Failed','AutoplayBlocked')`；否则 `voiceAckOnce(item,'Failed','PlayError')`。
8. `finally`：`if (item.audio) { pause; removeAttribute('src') }`；`if (item.objectUrl) URL.revokeObjectURL(item.objectUrl)`；清 `item.audio/item.objectUrl`。
9. **不得**在被抢占后继续调用 `ack('Failed','...')` 其它码——抢占处理器已经发过 `Preempted`（`acked` 一次性保证不会双发）。

**`4.6.6` `playVoiceOnce(audio, item)`（适配抢占）**

- 现状是 `ended` / `error` / `play()` reject 三路 settle。新增：`item.cancelPlay = function () { done(reject, preemptedSentinel()); }`（`preemptedSentinel` = `{ name: 'Preempted' }` 的 Error 或对象），settle 时清 `item.cancelPlay = null`；`cleanup()` 同时移除 `ended/error` 监听。
- `audio.pause()` 不会触发 `ended`，所以抢占必须靠 `cancelPlay()` 让等待的 promise 立即 settle，否则 `playVoiceItem` 永远悬挂、pump 链卡死。

**`4.6.7` 探针（`window.KDS_CLIENT.voice()`，e2e 用）**

```js
voice: function () {
  return {
    queue: voice.queue.map(function (d) { return String(d.CallLogUid); }),
    playing: voice.playing,
    seen: voice.seen.slice(),
    unlocked: voice.unlocked,
    muted: uiConfig.enableVoice === false,
    lastPolicy: voice.lastPolicy,          // 新增（可选）：最近一条 VoicePlay 的策略
    currentPolicy: voice.current ? voice.current.dto.ConflictPolicy : null   // 新增（可选）
  };
}
```

**`4.6.8` 不做**：`localStorage` 不存策略（沿用铁律）；不调 `speechSynthesis`；不新增 Hub 方法 / 不新增屏端端点；`#voiceUnlock` 提示条与解锁逻辑不变。

### 4.7 自检（`VoiceSelfCheckService`）

- 新增条目（**不阻断启动**）：

| Severity | Code | 触发条件 |
|---|---|---|
| `Warn` | `VOICE_CONFLICT_POLICY_INVALID` | 存在 `!IsDeleted` 的终端 `VoiceConflictPolicy` 不在 `{Queue, Preempt}`（读取时已按 `Queue` 归一化；每条脏值终端 1 条，Message 含 `TerminalCode` + 原值） |

- 实现口径：1 次只读查询 `TerminalConfigs.AsNoTracking().Where(x => !x.IsDeleted)` 取 `(Uid, TerminalCode, VoiceConflictPolicy)`（自检非热路径，有界全表小表读取）；`IsValid` 为 false 的逐个加条目。
- `VoiceSelfCheckResult` 记录**不加字段**（既有尾 3 字段 `VoiceOutput/VoiceTerminalId/EffectiveTargetTerminalId` 不变）；既有条目与断言不动。

### 4.8 错误码 / Reason / 列级值 / 语言包 key

**HTTP 错误码**：**无新增**。
**复用的既有码 + 新 `Reason`**：`VALIDATION_FAILED`(400) `Reason` 新增：**`InvalidVoiceConflictPolicy`**（`PUT /api/Admin/terminals/{uid}/Voice` 的 `VoiceConflictPolicy` 非法）。
**`CallLog.SkipReason` 值域**：不变（`QuietHours` / `VoiceDisabled` / `TemplateEmpty` / `NoTts` / `VoiceTargetInvalid` / `NULL`=待播）。
**`CallLog.ErrorMessage` 值域（列级，截断 200）**：既有 + 屏侧码（`AudioNotFound`/`AudioFetchFailed`/`AutoplayBlocked`/`PlayError`/`PlayQueueFull`/`PlayFailed`/`ScreenOffline`/`ScreenPushFailed`/`ScreenAckTimeout`/`AudioTooLarge`/`NoTts`/`Timeout`/`TtsVoiceUnavailable:{lang}`/`PlatformNotSupported`/异常首行/`ProviderReturnedFalse`）；**新增 `Preempted`**（屏端产生：在播被抢占 / 排队被清空）。
**`CallLog.SpeakResult` 值域**：**不变**（`Skipped` / `Success` / `Failed`）。
**`TerminalConfig.VoiceConflictPolicy` 值域**：`Queue` / `Preempt`（脏值归一化 `Queue`）。

**语言包 key（三语同步；zh-CN 基准值；管理端终端卡/抽屉「本屏语音」分区）**

| Key | zh-CN | 用途 |
|---|---|---|
| `adm.voice.conflict` | `播报冲突策略` | 终端卡/抽屉下拉标签（+ aria-label） |
| `adm.voice.conflict.Queue` | `排队播放` | 下拉项（默认） |
| `adm.voice.conflict.Preempt` | `抢占打断` | 下拉项 |
| `adm.voice.err.invalidConflictPolicy` | `冲突策略取值非法` | `InvalidVoiceConflictPolicy` 的 Reason → 业务文案映射（`ADM_VOICE_ERR_KEY` / `admVoiceErrText` 同表追加） |

> 三语同步：zh-TW / en-US 由语言包卡核账；G1 门禁计数 1303 → 1307（`I18nSelfCheckTests` / `SelfCheckGateTests` / `LanguagePackCatalogTests` 同步，仿打印卡 +94 key 的先例）。

**管理端 UI 契约（`docs/ProtoType/admin.html`，B-08 终端卡与编辑抽屉）**

- 现有「本屏语音播报 / 重复播报次数」分区（L869–872、L1302–1305）追加第三项：`<select class="adm-inp" data-sel="term:conflictPolicy" data-id="{uid}" aria-label="{adm.voice.conflict}">`，选项 `Queue`（`adm.voice.conflict.Queue`）/ `Preempt`（`adm.voice.conflict.Preempt`）；无 `CONFIG_EDIT` 或保存中 → `disabled`。
- `change` 处理：与 `term:callRepeat` 同形——`PUT /api/Admin/terminals/{uid}/Voice {EnableVoice: 当前值, CallRepeatCount: 当前值, VoiceConflictPolicy: 新值}`（该端点 `EnableVoice` 必填，故三值一并带上）；响应 `Item` 回写 `t.conflictPolicy`、`t.enableVoice`、`t.callRepeat`、`t.cfgVer`；失败 toast `admVoiceErrText(err)` 并回显原值；同值不发送。
- 终端卡/抽屉渲染取 `t.conflictPolicy`（来自 `GET /api/Admin/terminals` 的 `VoiceConflictPolicy`；缺省显示 `Queue`）。
- 门店设置页「播报落点」**不动**（门店级两字段未变）。

---

## 5. 配置语义与归属结论（`StoreConfig` vs `TerminalConfig`）

### 5.1 冲突策略归属决策（回答卡面问题 1）

| 维度 | StoreConfig（整店默认） | **TerminalConfig（屏级，采用）** |
|---|---|---|
| 语义归类 | 「谁播」都在 Store（`VoiceOutput`/`VoiceTerminalId`） | 「本屏作为落点时怎么播」与 `EnableVoice`/`CallRepeatCount` 同轴（voice-screen-playback C2/C3/D7） |
| 多播报点差异 | 不支持：所有屏同一策略 | 支持：传菜口屏 `Preempt` + 大厅屏 `Queue` 可同店共存 |
| 写入通道 | 需扩 `PUT /api/Admin/StoreConfig/Voice`（再改一次窄写契约） | 直接扩既有 `PUT /api/Admin/terminals/{uid}/Voice`（已带 `EnableVoice`/`CallRepeatCount`） |
| 下发通道 | 门店级改动按 §4.10 不推 `ConfigChanged`（屏只能下次拉 `/Config`） | 屏级改动走既有「变化 → `ConfigVersion+1` → 推本屏 `ConfigChanged`」 |
| 默认值 / 向后兼容 | `DEFAULT 'Screen'` 式全店默认 | `NOT NULL DEFAULT 'Queue'` → 存量屏全为 `Queue` = 现状 |
| 两层覆盖（Store 默认 + 屏覆盖） | — | 不做：多 null 三态 + 继承规则 + 自检解释；V1 无需求（§12 Q2） |

**结论：`TerminalConfig.VoiceConflictPolicy`（屏级），单层，不设门店级默认列。**

### 5.2 语音相关配置全表（本方案后的最终归属；★ = 新增）

| 字段 | 归属 | 类型 | 默认 | 粒度 | `Screen` 模式语义 | `Master` 模式语义 | 本方案变更 |
|---|---|---|---|:--:|---|---|:--:|
| `VoiceOutput` | `StoreConfig` | nvarchar(16) | `Screen` | 门店 | 落点在目标作业屏本地播放 | 落点在 Master 本机音箱 | 不变 |
| `VoiceTerminalId` | `StoreConfig` | Guid? | `NULL` | 门店 | 指定播报屏；null=跟随发起屏 | 忽略 | 不变 |
| `TtsProvider` / `TtsVolume` / `TtsRate` | `StoreConfig` | — | `Console`/`100`/`0` | 门店 | 合成 / 屏端播放器音量 / 合成语速 | 本机出声 | 不变 |
| `CallCooldownSeconds` / `CallQuietHours` / `CallAutoOnAllExpo` / `DefaultLang` | `StoreConfig` | — | `30`/`NULL`/`0`/`zh-CN` | 门店 | 同桌冷却 / 静音时段 / 自动叫号 / 自动叫号语言 | 同左 | 不变 |
| `EnableVoice` | `TerminalConfig` | bit | `1` | 屏 | 本屏作为落点是否出声 | 本屏发起的叫号是否出声 | 不变 |
| `EnableCall` | `TerminalConfig` | bit | `1` | 屏 | 本屏【叫号】按钮与 `/Call` 端点的开关 | 同左 | 不变 |
| `CurrentLang` | `TerminalConfig` | nvarchar(16) | `zh-CN` | 屏 | 界面语言 + 手动叫号**触发语言** | 同左 | 不变 |
| `CallRepeatCount` | `TerminalConfig` | int | `1` | 屏 | 本屏作为落点时的重复次数（1~5，夹紧） | 本屏发起的叫号重复次数（1~5） | **口径确认，不改**（§3.5） |
| **`VoiceConflictPolicy`** ★ | `TerminalConfig` | nvarchar(16) | `Queue` | 屏 | 本屏作为落点时的冲突策略：`Queue` 排队 / `Preempt` 抢占 | **忽略**（恒按 `Queue`；主机动声路径单消费者串行、无重叠） | **新增** |

### 5.3 粒度决策 Q&A

| 问题 | 结论 |
|---|---|
| 冲突策略可整店统一吗？ | 可以，但方式是「把所有要播的屏都设为 `Queue` / `Preempt`」（默认即 `Queue`），不需要门店级列 |
| 允许同一门店不同屏不同策略？ | **是**（屏级列）；只有被指定为播报落点（`VoiceTerminalId` 或发起屏）的屏才生效 |
| 切换 `VoiceTerminalId` 后策略跟谁走？ | 跟**新目标屏**（Master 在派发时从目标屏快照取值）；旧屏的排值与在播不会被打断、按原样播完 |
| `Master` 模式设了 `Preempt` 管用吗？ | 不管用（D9）；自检**不**为此告警（不是错误配置） |

---

## 6. 防重复 / 并发规则补充（接 voice-screen-playback §6 R1–R10）

| # | 规则 | 落点 |
|:-:|---|---|
| **R11** | **抢占判定只看新消息 `ConflictPolicy`**：`Preempt` 才停当前 + 清排队；缺省 / `Queue` / 无法识别一律走既有队列路径 | §4.6.3 / D7 |
| **R12** | **被抢必回执**：每条在播被中断、排队被清空的 `CallLogUid` 必须发 `Ack Failed/Preempted`（在 `acked` 一次性保证下恰一次）；不得静默丢弃、不得让其落到 `ScreenAckTimeout` | §4.6.1 / I4 |
| **R13** | **抢占不绕任何既有防线**：`seenCallLogUids` 去重在最前（重推不抢自己）；冷却/桌锁/静音/`EnableVoice`/`VoiceTargetInvalid`/离线的判定全在 Master 端、抢占不改；抢占不重播不续播、不写新 `CallLog` 行、不动冷却 | §4.6 / I5 |
| **R14** | **`Preempt` 无容量上限**：`Preempt` 消息清空队列后必然起播，永不 `PlayQueueFull`；容量 4 / `PlayQueueFull` 仅 `Queue` 模式 | §4.6.3 / D6 |
| **R15** | **同一条至多一次 Ack**：屏端 `acked` 一次性标志；抢占与自然完成/失败互斥（谁先 `voiceAckOnce` 谁生效）；Master 端 `TryComplete` 只接受第一份，迟到一律 `Accepted=false` 不改终值（沿用 voice-screen-playback R8） | §4.6.1 / §4.9 |
| **R16** | **配置变更不回溯**：已收到的消息按到达时 `ConflictPolicy` 处理完毕；策略切换只对之后到达的消息生效；不因 `ConfigChanged` 清队列/停播 | D13 |
| **R17** | **不叠音不变**：抢占期间也不得两条同时出声（先 `pause` 再起播新条；同一 task 同步停+再异步起播） | §4.6 / I2 |

---

## 7. 边界用例表（★ = 最容易实现跑偏；每条：输入 → 期望 → 合法/非法 → 落点）

> 约定：`A / B / Q1 / Q2` 为不同 `CallLogUid` 的 `VoicePlay`；`Preempt` / `Queue` 指消息里的 `ConflictPolicy`（省略时按 `Queue`）；「终值」指 `CallLog` 行终值。

| # | 场景 | 输入 / 前置 | 期望输出 | 合法/非法 | 落点 |
|:-:|---|---|---|---|---|
| **B1** | 默认（未改配置） | 存量库升级；`A(Queue)` 在播（hold）；`B(Queue)` 到达；`C(Queue)` 到达 | 与现状逐字一致：A→B→C 顺序播；`Played` 各一次；`VOICE_QUEUE_MAX=4` 有效；无 `Preempted` 出现 | 合法 | §4.1 / §4.6 |
| **B2** ★ | 抢占打断单次在播 | A 在播（Repeat=1，未 ended）；`B(Preempt)` 到达 | A 立即 `pause` + `currentTime=0`；`Ack(A, Failed, Preempted)`；随后 `Ack(B, Played)`；`CallLog(A)=Failed/Preempted`、`CallLog(B)=Success`；A 的 `acked` 后 `ended` 不再发 Ack | 合法 | §3.3 / §4.6.5 |
| **B3** ★ | 循环中被抢（第 i 次循环） | A `RepeatCount=3`，正在第 2 次循环；`B(Preempt)` 到达（B `RepeatCount=2`） | A 停在第 2 次、不播第 3 次 → `Ack(A, Failed, Preempted)`；B 播满 2 次 → `Ack(B, Played)`；A 不是 `Success`；`<audio>` 不叠音（先 pause 后 B 起播） | 合法 | §3.3 / §3.5 |
| **B4** | 抢占清排队（混合态） | `Queue` 模式：A 在播，Q1、Q2 已排队；`B(Preempt)` 到达 | A、Q1、Q2 各 `Ack Failed/Preempted`（FIFO 顺序：A→Q1→Q2）；`voice.queue` 清空；只有 B 起播并 `Played`；三条 `CallLog` 终值 `Failed/Preempted` | 合法 | §4.6.3 / D5 |
| **B5** | 无在播时 Preempt 到达 | 空闲；`B(Preempt)` 到达 | 正常起播并 `Played`；**不产生**任何 `Preempted` Ack | 合法 | §4.6.3 |
| **B6** ★ | Preempt 连发（无容量上限） | 连续 6 条 `Preempt`（各 ~0.5 s）：P1..P6 | P1..P5 各 `Ack Failed/Preempted`；P6 播完 `Played`；全程 **0 条 `PlayQueueFull`**；最终 `voice.queue` 为空 | 合法 | §4.6.3 / R14 |
| **B7** ★ | fetch 阶段被抢 | A 正在 `fetch(AudioUrl)`（尚未建 `Audio`）；`B(Preempt)` 到达 | `AbortController.abort()` 中止 fetch；**只**发 `Ack(A, Failed, Preempted)`（不得出现 `AudioFetchFailed` / `PlayError`）；B 起播 `Played` | 合法 | §4.6.5 ① / B2 |
| **B8** ★ | 抢占瞬间 Ack 竞态（`ended` 先到） | A 的 `ended` 事件先执行（`Ack(A, Played)` 已入 ackChain）→ 同一 turn 后 `onVoicePlay(B,Preempt)` | A=`Success`；B 正常起播 `Played`；**不产生第二份 Ack(A)**；`voice.current` 归属 B | 合法（线性化：A 已完成） | §4.6.2 / R15 |
| **B9** ★ | 抢占瞬间 Ack 竞态（抢占先到） | `onVoicePlay(B,Preempt)` 先执行（停 A、Ack `Preempted`，解绑 `ended` 监听）→ 之后 `ended` 不再派发/不生效 | A=`Failed/Preempted`（`TryComplete` 命中）；无 `Played`；`voice.current` 归属 B；旧 pump 链 `.then` 不清 B 的 `voice.playing`（身份守卫） | 合法（线性化：A 被中断） | §4.6.2 / §4.6.6 / D12 |
| **B10** ★ | 重推同一条不得抢占自己 | A 在播；重推 `VoicePlay(A, Preempt)`（同 `CallLogUid`） | `seen` 命中 → 忽略：A 继续播完 → `Ack(A, Played)`；不 `pause`、不二次 Ack；`lastPolicy` 可不变（实现细节） | 合法 | §4.6.3 / R13 |
| **B11** ★ | 抢占回执与 Master pending | `Ack(A, Failed, Preempted)` 到达 | `TryComplete(A)` 命中 → 条件 UPDATE `SpeakResult='Failed', ErrorMessage='Preempted'` → 200 `Accepted=true`；`CallLog.SpeakResult` 仍三值域内；`ErrorMessage` 截断 200（值短） | 合法 | §4.9 / C2 |
| **B12** | 抢占回执迟到 | `Ack(A, Preempted)` 到达时 A 已被 `ScreenAckTimeout` 判 `Failed/ScreenAckTimeout` | `TryComplete` 未命中 → 200 `Accepted=false`；行保持 `Failed/ScreenAckTimeout` 不被覆盖；记 Info 日志 | 合法 | §4.9 / R15 |
| **B13** ★ | `Preempted` 行永不被覆盖 | A 终值 `Failed/Preempted` 后任何迟到 `Ack Played/Failed` 或超时扫描 | 条件 UPDATE `WHERE SpeakResult='Skipped' AND SkipReason IS NULL` 命中 0 行 → 行不变；200 `Accepted=false` | 合法 | §4.9 / R8 |
| **B14** | `Master` 模式忽略策略 | `VoiceOutput=Master`；某终端 `VoiceConflictPolicy=Preempt`；连点两次叫号 | 不推 `VoicePlay`；Master 单消费者 `SpeakAsync×Repeat` 串行；`CallLog=Success`；无 `Preempted`；`VoicePlayDto` 不产生 | 合法（策略被忽略） | D9 / C6 |
| **B15** ★ | 脏值读取归一化 | 库里 `VoiceConflictPolicy` = `"preempt"` / `" PREEMPT "` / `"Interrupt"` / `""` | 前两者 → `Preempt` 行为；后两者 → `Queue` 行为；自检对 `"Interrupt"`（及 `""` 若可能）出 `Warn: VOICE_CONFLICT_POLICY_INVALID`（含 TerminalCode + 原值）；不阻断启动 | 合法（容错） | §4.2 / §4.7 |
| **B16** | 写端点非法值 | `PUT …/terminals/{uid}/Voice {"EnableVoice":true,"VoiceConflictPolicy":"Both"}` | 400 `VALIDATION_FAILED` `Reason=InvalidVoiceConflictPolicy`；库、快照、`ConfigVersion` 均不变 | **非法（拒绝）** | §4.5 |
| **B17** | 写端点大小写/空白归一化 | `{"EnableVoice":true,"VoiceConflictPolicy":" preempt "}` | 200；库内存 `Preempt`；`Item.VoiceConflictPolicy="Preempt"`；`ConfigVersion+1` | 合法 | §4.5 |
| **B18** | 写端点校验顺序 | ① `{"VoiceConflictPolicy":"Both"}`（缺 EnableVoice）② `{"EnableVoice":true,"CallRepeatCount":9,"VoiceConflictPolicy":"Both"}` ③ `{"EnableVoice":true,"VoiceConflictPolicy":"Both"}` + 未知 uid | ① `EnableVoiceRequired` ② `CallRepeatCountOutOfRange` ③ `InvalidVoiceConflictPolicy`（输入校验先于存在性） | 非法 | §4.5 |
| **B19** | 写端点幂等 | 与当前三值完全相同再 PUT | 200 原值；不写库；不递增 `ConfigVersion`；不重载投影；不推 `ConfigChanged` | 合法 | §4.5 |
| **B20** ★ | 写端点变化 → 推送 + 热生效 | 仅改 `Queue→Preempt` | 写 1 列 + `ConfigVersion+1` + `UpdatedAt/By` → `ReloadProjectionAsync` → 只推本终端 `ConfigChanged`（含新值）→ 200 `Item` 新值；**下一条 `/Call` 的 `VoicePlay` 即带 `"Preempt"`**（不等下次 `/Config` 拉取） | 合法 | §4.5 / §4.3 |
| **B21** | 整块 PUT 不碰新列 | `PUT /api/Admin/terminals/{uid}`（整块覆盖，无该字段） | `VoiceConflictPolicy` 保持原值（不被重置为 `Queue`）；`EnableVoice/CallRepeatCount` 同样保持（既有） | 合法 | §4.5 |
| **B22** | `/Config` 回显 | `GET /api/Terminal/{id}/Config`（默认 / 设过 `Preempt`） | 尾字段 `VoiceConflictPolicy` = `"Queue"` / `"Preempt"`（归一化值）；其余 6 个语音字段不变 | 合法 | §4.4 |
| **B23** | `VoicePlay` 载荷形态 | `Screen` 模式派发 | JSON 含 `ConflictPolicy`（PascalCase），值 = 目标屏归一化策略；其余 9 字段不变；`CallResponse` **无**该字段 | 合法 | §4.3 |
| **B24** ★ | 配置切换不回溯（在播 + 排队中切策略） | `Queue` 模式：A 在播，Q1/Q2 排队；管理端改 `Preempt`（推 `ConfigChanged`） | A、Q1、Q2 **按原样播完**（各 `Played`）；**不**因 `ConfigChanged` 清队列/停 A；下一条 `VoicePlay`（带 `Preempt`）到达时才清/停 | 合法 | D13 / R16 |
| **B25** | 配置切换不回溯（切回 `Queue`） | `Preempt` 模式 A 在播；改回 `Queue` 后 `B(Queue)` 到达 | B 入队等待（`pending=(playing?1:0)+queue.length` 判容量），A 播完再播 B；不抢占 | 合法 | §4.6.3 |
| **B26** ★ | 自动叫号 vs 手动 | `AutoAllExpo` 的 AllDone A 在播；`Manual` 的 Call B 到达 | `Queue`：B 排队（到达顺序，无优先级）；`Preempt`：B 抢 A（A=`Preempted`，B=`Played`）；两条 `TriggerSource` 各自保留 | 合法（无优先级） | D10 |
| **B27** | 同秒两条 `Preempt`（两桌） | 两桌各 `/Call` 成功，`VoicePlay(A,Preempt)`、`VoicePlay(B,Preempt)` 相继到达（A 未播完） | A=`Failed/Preempted`，B=`Played`；恰 2 条 `CallLog` 行；无 `PlayQueueFull` | 合法 | §4.6.3 |
| **B28** | 静音/冷却/开关/空模板/无效目标 | `CallQuietHours` 命中 / 冷却命中 / `EnableVoice=false` / `TemplateEmpty` / `VoiceTargetInvalid` / `NoTts` | Master 侧不派发 → 屏端 0 条 `VoicePlay`；`CallLog` 按既有 `SkipReason`；策略无关、不影响 `VoiceConflictPolicy` | 合法 | §4.5（不改）/ R13 |
| **B29** | 抢占 Ack 网络失败重试 | `Ack(A, Preempted)` 首次网络失败 → 1 s 后重试一次 | 重试成功；不阻塞 B 播放（走 `ackChain`，异步）；仍失败则放弃（Master 侧超时兜底 `ScreenAckTimeout`，行= `Failed/ScreenAckTimeout`） | 合法（降级） | §4.6.1 / R12 |
| **B30** | 重连（在播期间断线） | A 在播时 SignalR 断线重连 | 不重放历史；A 播完照常 `Ack(A, Played)`；断线期间到达的 `VoicePlay(Preempt)` 丢失（Master 已推送即视为已发、不补播）→ 屏只播完 A | 合法（与 R10 一致） | §4.6 / voice-screen-playback B12 |
| **B31** | 页面刷新 / 进程重启（在播中） | 屏页面 F5（或 WebView2 重启） | 屏端 JS 状态全清 → A 无 Ack → Master `ScreenAckTimeout`；无 `Preempted` 误记；不补播（重连后） | 合法 | R10 |
| **B32** ★ | 旧屏 + 新 Master（版本错配） | 旧 `app.html` 不认识 `ConflictPolicy` | 旧屏按 `Queue` 行为处理（多出的 JSON 字段被忽略）；`CallLog` 记 `Success` 而非 `Preempted`——**降级为排队**，允许 | 合法（兼容降级） | D14 |
| **B33** ★ | 新屏 + 旧 Master（无字段） | `VoicePlay` 缺 `ConflictPolicy` / 为 `null` / 为 `""` | 屏端 `voiceNormalizePolicy` → `Queue`；按队列行为 | 合法（兼容） | §4.6.1 / D14 |
| **B34** | WebView2 与 BS 同行为 | `Kds.App`（WebView2，放行 autoplay）与 BS（Edge 109，需手势解锁）同一份 `app.html` | 抢占行为一致；差异仅解锁提示条。BS 被 `AutoplayBlocked` 的条目终值 `AutoplayBlocked`（非 `Preempted`） | 合法 | §4.6 |
| **B35** ★ | 被拦条目「在播」态被抢 | BS 未解锁：A `play()` 被 `NotAllowedError` → `Ack(A, Failed, AutoplayBlocked)`，`markVoiceLocked()`；随后 `B(Preempt)` 到达 | A 已终值（不在 `voice.current`）→ **不产生** `Preempted` Ack；B 尝试播放 → 同样 `AutoplayBlocked`；提示条保持 | 合法 | §4.6.5 ⑦ / R15 |
| **B36** | `Ack Played` 与抢占回执顺序 | 抢占 A 后 B 很快播完 | `ackChain` 串行保序：`Ack(A,Preempted)` 先于 `Ack(B,Played)` 发出；Master 两条各自命中 | 合法 | §4.6.1 |
| **B37** | 被抢的 B 自己合成失败（Master 侧） | A 正常在播；B 的 `/Call` 已 200，Master 合成抛错 → 不推 `VoicePlay` | 屏端未收到 B → A 继续播完 `Played`；B=`Failed/TtsVoiceUnavailable…`；无 `Preempted` | 合法 | §3.4 |
| **B38** ★ | 微任务间隙（刚入队未起播）被抢 | `Queue` 模式：A 刚到 → `voice.queue.push(A)` → `pumpVoiceQueue()` 因 `pumping`（正在收尾上一条）未立即起播；同 task 内 `B(Preempt)` 到达 | A 仍在 `voice.queue` → 被 `voiceDropQueueAsPreempted()` 清并 `Ack(A, Failed, Preempted)`；**不得**再起播 A；B 起播 `Played` | 合法 | §4.6.3 / B4 |
| **B39** | 抢占与「不补播 / 冷却」 | 抢占 A 后 | 冷却不被重置/退减；不新增 `CallLog` 行；被抢 A 不重播、不续播；`/Call` 响应契约不变 | 合法 | I5 / R13 |
| **B40** | 自检脏值条目正/反 | ① 全库 `VoiceConflictPolicy` ∈ {Queue,Preempt}（含大小写/空白）② 某屏为 `Interrupt` | ① 无 `VOICE_CONFLICT_POLICY_INVALID` 条目 ② 1 条 `Warn` 含该 `TerminalCode`；`VoiceSelfCheckResult` 字段集不变 | 合法 | §4.7 |
| **B41** | 写端点权限/会话 | 无 `CONFIG_EDIT` 的会话 / 缺 `X-Kds-Request: 1` | 403 `FORBIDDEN`（须 `ConfigEdit`）/ 既有 CSRF 拦截；策略列不变（与既有窄写同门禁） | 非法 | §4.5（沿用） |
| **B42** | DDL 双引擎对齐与升级 | 新库建表 vs 存量库跑升级脚本（两引擎） | `TerminalConfig.VoiceConflictPolicy` 非空、默认 `Queue`、nvarchar(16)/TEXT；表 29 / 索引 77 不变；`SchemaContractTests` 过 | 合法 | §4.1 |

---

## 8. 影响面与不动清单

### 8.1 改动文件清单（实施参考）

| 新增 | 说明 |
|---|---|
| `src/Kds.Core/Voice/VoiceConflictPolicies.cs` | §4.2 |
| `src/Kds.Infrastructure/Persistence/Migrations/Sqlite/<ts>_AddVoiceConflictPolicy.cs`（+ `.Designer.cs`） | §4.1 ③ |
| `tests/Kds.Core.Tests/Voice/VoiceConflictPoliciesTests.cs`、`tests/Kds.Infrastructure.Tests/SchemaContractTests.VoiceConflict.cs`、`tests/Kds.Api.Tests/VoiceConflictPolicyTests.cs`、`tests/web/e2e/voice-player-preempt.spec.ts`（或并入 `voice-player.spec.ts`） | §10 |

| 修改 | 说明 |
|---|---|
| `src/Kds.Infrastructure/Persistence/Entities/TerminalConfig.cs` + `Configurations/TerminalConfigConfiguration.cs` + `Migrations/Sqlite/KdsDbContextModelSnapshot.cs` | +1 列（§4.1 ③） |
| `src/Kds.Api/Services/AdminCommandService.cs` | `UpdateTerminalVoiceAsync`（§4.5）；`OkConfig`(L1395) / `PushConfigChangedAsync`(L1337) 各 +1 实参；`GetTerminals` 经 `AdminQueryService`；`new TerminalConfig{…}`(L81) 显式赋默认 |
| `src/Kds.Api/Services/AdminQueryService.cs` | `GetTerminals` 映射 `VoiceConflictPolicy` |
| `src/Kds.Api/Services/CallService.cs` | 新增 `ResolveConflictPolicy`；两处 `new VoiceJob(...)` 尾补 1 实参 |
| `src/Kds.Api/Contracts/{TerminalContracts,PollContracts,AdminContracts}.cs` | `TerminalConfigResponse` +1；`ConfigChangedDto` +1；`AdminTerminalDto` +1；`AdminTerminalVoiceRequest` +1 |
| `src/Kds.Api/Snapshot/{SnapshotModels,SnapshotLoader}.cs` | `TerminalState` 尾 +1；`ProjectTerminal` 归一化填充 |
| `src/Kds.Infrastructure/Voice/{VoiceJob,VoicePlayDto,VoiceConstants,VoiceSelfCheckService}.cs` | `VoiceJob` +1、`VoicePlayDto` +1、`VoiceErrorMessages.Preempted`、自检 +1 Warn |
| `src/Kds.Infrastructure/Voice/VoiceDispatchService.cs` | 仅 `BuildVoicePlayDto` 多传 1 实参（`ProcessScreenJobAsync` S1–S7 不改） |
| `src/Kds.Infrastructure/Seed/SeedData.cs` | 种子终端行显式 `VoiceConflictPolicy = "Queue"` |
| `docs/Prd/KDS-DDL-SQLite.sql` / `docs/Prd/KDS-DDL-SqlServer.sql` | §4.1 ① ② |
| `docs/ProtoType/app.html` | §4.6 VoicePlayer 改写 + `KDS_CLIENT.voice()` 探针 |
| `docs/ProtoType/admin.html` | 终端卡/抽屉「本屏语音」分区 +1 下拉（§4.8 UI 契约）；门店设置页不动 |
| `docs/Design/lang/{zh-CN,zh-TW,en-US}.json` | §4.8 的 4 key（三语） |
| `tests/...`（见 §10） | 门禁计数（1303→1307）、Schema 对齐、Api/屏端/e2e 用例 |
| 注意：`docs/Prd/prototype/v2/app.html`、`admin.html` | 若与 `docs/ProtoType/` 是两份副本，按各分支既有约定同步（PM 排卡时确认哪份是运行时托管源；本卡未改任何原型） |

### 8.2 不动清单（红线核对）

| 红线 / 约束 | 本方案核对 |
|---|---|
| 热路径不查库（推送 0 查询） | 策略随 `TerminalState`（内存快照）读；`VoicePlayDto` 由 `VoiceJob` 带值；`/Config`、`AdminTerminalDto` 仍 0 查库；`Put …/Voice` 只写 1 行 |
| 七步写路径 / 乐观锁 | 不碰 `OrderDetail`、不改状态机 |
| 契约号段只增不改 | `SpeakResult`/`TriggerSource`/`TemplateKind` 枚举不动；HTTP 错误码无新增；`ErrorMessage`/`SkipReason` 只增；Ack `Result` 值域不动；Hub 方法数不变（12）；端点不新增 |
| 入站 schema 严格 / 出站宽松 | 不改 `docs/Prd/schema/`（`VoicePlay` 是 SignalR 推送） |
| SQL Server 2008 不做 / 无 `if(isSql2008)` | 新列 SQL 中性；无新查询 |
| 终端不直连 DB / 配置不落 localStorage | 屏端只读消息字段 + `uiConfig` 回显；策略不落 localStorage |
| 禁止 N+1 | 无新增查询循环；自检 1 次有界只读 |
| 日志/轨迹写入零反查 | 新列值全部来自内存快照/消息；无查询拼字段 |
| 双引擎时间格式 | 不新增时间列；`UpdatedAt` 沿用既有秒级截断 |
| 表数 / 索引数 | 不变（29 表 / 77 索引；+1 列） |
| 既有行为不回归 | 默认 `Queue` ⇒ 未改配置的部署行为与现状逐字一致；`Master` 模式零变化 |
| 不动 | `VoiceTemplate*`、冷却/静音/渲染/5 级回退、`/api/Admin/StoreConfig/Voice`、`StoreConfig` 既有列、`VoicePlaybackService`/`VoiceAckTracker`、`Station.EnableVoice`、`Snd*`、`Preview`、`#voiceUnlock` 解锁逻辑、`CallLog` 表结构、`docs/Prd/schema/` |

---

## 9. PRD / 设计文档变更清单（只列清单，本卡不改原文）

> **合并排期提示**：`docs/Design/voice-screen-playback.md §9` 的 PRD 变更（07/08/04/09/10 中 `VoiceOutput/VoiceTerminalId/PlayTerminalId/VoicePlay/Voice/Audio/Voice/Ack` 等）**尚未落**（已核对 PRD 07/08 无这些字段）。本表列出的是**本方案增量**；PM 排「文档联动」卡时与那批清单**同批合并写入**，不要写成两遍互相覆盖。

| # | 文件 | 改什么（本方案增量） |
|:-:|---|---|
| 1 | `docs/Design/voice-screen-playback.md` | **D11** 改写为「双策略」：`Queue`（默认，= 原 FIFO 容量 4）+ `Preempt`（抢占：停当前 + 清排队 + `Failed/Preempted`），并指向本文；**§4.7** `VoicePlayDto` 尾 +`ConflictPolicy`（载荷示例同步）；**§4.10** `TerminalConfigResponse` 尾 +`VoiceConflictPolicy`（6→7 字段）、`ConfigChangedDto` 尾 +1（3→4 字段）；**§4.11** `PUT …/terminals/{uid}/Voice` 请求 +可选 `VoiceConflictPolicy`、`AdminTerminalDto` 尾 +1；**§4.12** 队列行改写为「按消息 `ConflictPolicy` 分派：Queue 走原 FIFO 容量 4 / Preempt 停当前+清队列（无容量）+回执 `Failed/Preempted`」、去重行补「重推不抢占自己」；**§4.15** `ErrorMessage` 值域 +`Preempted`、`Reason` +`InvalidVoiceConflictPolicy`、语言包 +4 key；**§6** R7 改写 + 追加 R11–R17（引用本文 §6）；**§7** 边界表追加「冲突策略」组（引用本文 §7 B1–B42 或摘录必测项）；**§9** 自身变更清单同步；**§13** 变更记录追加一行（引用本文） |
| 2 | `docs/Design/voice-call.md` | §3.4 配置表 `CallRepeatCount` 行补「1~5 确认不变（voice-playback-conflict-policy §3.5）」；§3.4 或 §5.4 补一行 `VoiceConflictPolicy`（归属 `TerminalConfig`，屏端行为，见本文）；§9「TTS 超时/失败 不重试」补「抢占见 voice-playback-conflict-policy」；§13 变更记录追加一行 |
| 3 | `docs/Prd/KDS-04-屏幕视图与UI规格.md` | §3.5.3 补一句「冲突策略：`Queue` 排队 / `Preempt` 抢占打断（屏级 `TerminalConfig.VoiceConflictPolicy`，默认排队）；被抢占的播报记 `CallLog.Failed + ErrorMessage=Preempted`」；不删改既有文案 |
| 4 | `docs/Prd/KDS-07-数据库与数据字典.md` | §9.2 `TerminalConfig` 表 +`VoiceConflictPolicy` 行（`nvarchar(16)` 非空 默认 `Queue`；取值 `Queue`/`Preempt`；说明：`Screen` 模式本屏作为落点的冲突策略，`Master` 模式忽略）+ 列计数；§9.15c `CallLog` `ErrorMessage` 值域说明 +`Preempted`（屏端：在播被抢占 / 排队被清空）；`SpeakResult` 说明不改（仍三值）；与 `voice-screen-playback.md §9` 的 07 条目同批合并 |
| 5 | `docs/Prd/KDS-08-接口契约.md` | §10.5：`VoicePlay` 载荷字段表 +`ConflictPolicy`；`GET …/Config` 返回示例补 `VoiceConflictPolicy`；`ConfigChanged` 载荷补 `VoiceConflictPolicy`；§10.6：`VALIDATION_FAILED` 的 `Reason` 清单 +`InvalidVoiceConflictPolicy`；§10.8：`PUT /api/Admin/terminals/{uid}/Voice` 请求/响应 diff（`VoiceConflictPolicy` 可选；`AdminTerminalDto` +1）；`Voice/Ack` 的 `Error` 值域说明 +`Preempted`；与 `voice-screen-playback.md §9` 的 08 条目同批合并；计数不变（端点/方法数不改） |
| 6 | `docs/Prd/KDS-09-多语言与国际化.md` | §11.2 语言包 key 清单 +4（`adm.voice.conflict`、`adm.voice.conflict.Queue`、`adm.voice.conflict.Preempt`、`adm.voice.err.invalidConflictPolicy`，三语） |
| 7 | `docs/Prd/KDS-10-终端与NFR.md` | 终端运行要求补「屏端抢占依赖 `<audio>.pause()/currentTime=0` 与 `AbortController`（WebView2 / Edge 109 均支持）；`VoicePlay` 推送载荷含 `ConflictPolicy`」 |
| 8 | `docs/Prd/KDS-DDL-SQLite.sql` / `docs/Prd/KDS-DDL-SqlServer.sql` | §4.1 ① 新库段 +1 列、② 升级段 +1 行（逐字） |
| 9 | `docs/Prd/KDS-00-版本记录.md` | 追加一行（版本 / 日期 / 摘要：语音播报冲突策略可配（抢占/排队）+ 循环次数口径确认；卡号 `t_6e37c95d`） |
| 10 | `docs/Prd/prototype/v2/app.html`、`admin.html`（若为运行时副本） | 与 `docs/ProtoType/{app,admin}.html` 同步（§4.6 / §4.8） |
| 11 | `docs/Design/lang/{zh-CN,zh-TW,en-US}.json` | §4.8 的 4 key（三语同步 + 占位符一致；门禁计数 1303→1307） |
| 12 | `docs/Prd/KDS-README-文档索引.md`、`docs/Prd/KDS-UI清单与原型说明.md` | 若含接口/字段/界面计数或「单通道 FIFO」字样，按本表同步（低优先，PM 定）；管理端「语音播报记录（`CallLogs`）」展示文案建议把 `Failed + ErrorMessage=Preempted` 标为「被抢占」（非故障） |
| 13 | `docs/Design/2026-10-24-语言包key清单.md` | 若为 key 清单真值，同步 4 个新 key（按该文件既有维护约定） |

---

## 10. 测试先行（实现卡必须先落用例；运行命令 + 原始输出附卡）

### 10.1 测试案例（卡面「测试案例」段可直接引用本表）

| # | 用例名（建议） | 断言（要点） | 层 / 命令 |
|:-:|---|---|---|
| T1 | `VoiceConflictPoliciesTests`: `Normalize`／`IsValid` 矩阵 | `Queue`/`queue`/` preempt `/`PREEMPT`/`Interrupt`/`""`/`null` 的归一化与合法性（P1/P2/P3） | Core：`dotnet test tests/Kds.Core.Tests -c Release --filter VoiceConflictPoliciesTests` |
| T2 | `SchemaContractTests`: `Ddl_VoiceConflict_AddsOneColumnOnBothEngines` / `Ddl_UpgradeScripts_ContainVoiceConflictAlterStatements` | 两引擎 `TerminalConfig.VoiceConflictPolicy` 存在、非空、类型 TEXT；29 表/77 索引不变；升级语句 `Contains`（B42） | Infrastructure：`--filter SchemaContractTests` |
| T3 | `VoiceConflictPolicyTests`: 写端点 正/反 | 非法值 400 `InvalidVoiceConflictPolicy`；大小写/空白归一化；校验顺序（B16–B18）；幂等不递增不推送；变化写 1 列 + `ConfigVersion+1` + 只推本屏 `ConfigChanged`（B19/B20）；整块 PUT 不重置（B21）；权限/CSRF（B41） | Api：`--filter VoiceConflictPolicyTests` |
| T4 | `VoiceConflictPolicyTests`: 读/派发链路 | `/Config` 尾字段（B22）；`AdminTerminalDto` 尾字段；`VoicePlay` 载荷 `ConflictPolicy`（B23）；`Master` 模式恒 `Queue`（B14）；脏值归一化（B15） | Api：同上 |
| T5 | `VoiceDispatchServiceTests`: `BuildVoicePlayDto` 带策略 | job `ConflictPolicy=Preempt` → dto 值 `Preempt`；缺省 → `Queue`；`RepeatCount` 夹紧 1..5 不受影响 | Infrastructure：`--filter VoiceDispatchServiceTests` |
| T6 | `VoicePlaybackService` 回归：`Failed`+`Preempted` | `Ack {Result:Failed, Error:"Preempted"}` → 行 `Failed/Preempted` `Accepted=true`（B11）；迟到 `Accepted=false` 不改终值（B12）；终值行不被覆盖（B13） | Api：既有 `VoicePlayback*Tests` 增补 |
| T7 | `VoiceSelfCheckServiceTests`: `VOICE_CONFLICT_POLICY_INVALID` 正/反 | 脏值 1 条 Warn（含 TerminalCode），合法值 0 条；结果字段集不变（B40） | Infrastructure：`--filter VoiceSelfCheckServiceTests` |
| T8 | e2e `voice-player`：抢占主流程 | 桩 Hub 推 `A(Queue)` + `window.__audioHold=true` → 推 `B(Preempt)` → 断言 `Ack(A,Failed,Preempted)` + `B` 起播 → 释放 → `Ack(B,Played)`；`callLog` 桩断言（B2） | Web：`npm test --prefix tests/web -- e2e/voice-player*.spec.ts` |
| T9 | e2e：循环中被抢 / fetch 中被抢 / 清排队 | Repeat=3 第 2 次被抢不再重播（B3）；`page.route` 延迟音频响应 + Preempt → 仅 `Preempted`（B7）；Q1/Q2 被清各 `Preempted`（B4/B38） | Web：同上 |
| T10 | e2e：Preempt 连发无 `PlayQueueFull` | 6 条 Preempt → 0 条 `PlayQueueFull`；5 条 `Preempted` + 1 条 `Played`（B6） | Web：同上 |
| T11 | e2e：重推同 id 不抢占自己；缺字段→Queue | 同 `CallLogUid` 再推 `Preempt` → 不中断、只 1 次 `Played`（B10）；无 `ConflictPolicy` → 队列行为（B33） | Web：同上 |
| T12 | e2e `admin-voice`：终端策略下拉 + 语言包 | 选 `Preempt` → `PUT` 带三字段 → 回显；失败 Reason 映射 `adm.voice.err.invalidConflictPolicy`；4 key 三语（L0 断言更新：1303→1307） | Web：`-- e2e/admin-voice.spec.ts` |
| T13 | 全量回归 | 后端 `dotnet test Kds.sln -c Release` + 前端 `npm test --prefix tests/web`，贴原始输出（各工程通过/失败数） | 两张命令 |

### 10.2 设计建议的实现注意点（给 coder）

1. `voice.playing` 的清除只在身份守卫内（`voice.current === item`）；抢占不许碰 `voice.pumping`。
2. `playVoiceOnce` 必须有 `cancelPlay` 出口（`audio.pause()` 不触发 `ended`）；不补这个，抢占后 promise 悬挂、pump 链死锁。
3. `AbortController` 在 Edge 109 / WebView2 可用；`voice.controller` 可空时 `fetch` 不带 `signal` 也要能工作（降级：靠 `item.aborted` 标志在 await 后判）。
4. `fetch` 中止抛的是 `AbortError`（`err.name === 'AbortError'`），**不是** `NotAllowedError`；catch 分支里先判 `item.aborted` 再映射错误码，否则被抢 A 会被误记 `AudioFetchFailed`/`PlayError`。
5. `Task` 测试桩：现有 `AUDIO_STUB` 的 `__audioHold/__releaseHeldAudio` 已可造「在播」；新增 Preempt 用例时注意 `audio.pause()` 后旧 `ended` 不会被自动派发，断言依据是 `Ack` 序列 + `window.KDS_CLIENT.voice()`。
6. 后端 `ResolveConflictPolicy` 不要读 DB；`TerminalState` 在 `SnapshotLoader` 归一化后使用；`AdminCommandService` 同值幂等比较要把新字段算进去，否则「只改策略」会被判无变化而静默不写。

### 10.3 验收清单（实施卡 & tester）

| # | 项 | 怎么验 |
|:-:|---|---|
| V1 | 构建零警告 | `dotnet build Kds.sln -c Release` |
| V2 | 全量测试绿 + 原始输出 | `dotnet test Kds.sln -c Release`；`npm test --prefix tests/web` |
| V3 | Schema 对齐 | `SchemaContractTests`（+1 列、29 表/77 索引、升级语句）；SQLite 迁移 `Up/Down` 往返 |
| V4 | 默认零回归 | 不改配置：既有 `voice-player.spec.ts` V1–V6 全绿；`PlayQueueFull` 仍由 Queue 模式产生 |
| V5 | 抢占语义 | e2e T8–T11 全绿；`Ack` 序列断言（无重复 Ack、无 `AudioFetchFailed` 误记） |
| V6 | 配置链路 | T3/T4：写端点校验/幂等/推送/热生效；`/Config`、`ConfigChanged`、`VoicePlay` 字段齐全 |
| V7 | 自检 | T7 正/反 |
| V8 | 管理端 | T12：策略下拉 + 失败文案 + 三语；无 `CONFIG_EDIT` 只读；门店设置页无变化 |
| V9 | 真机（WPF + BS） | 设 `Preempt` → 连续两次叫号 → 第一条被掐断、第二条完整播；`CallLog` 第一条 `Failed/Preempted`、第二条 `Success`；设回 `Queue` 恢复顺序播 |

---

## 11. 实现切片建议（供 PM 参考，**不建卡**）

| # | 切片 | 范围 | 依赖 |
|:-:|---|---|---|
| 1 | 数据层 + 值域 + 投影 + 自检 | §4.1（1 列、EF 迁移、两份 DDL、快照/种子显式赋值、`VoiceConflictPolicies` + `VoiceErrorMessages.Preempted`、`TerminalState` +1、`VoiceSelfCheckService` +1 条）+ T1/T2/T7 | — |
| 2 | Master 契约链路 | §4.3/§4.4/§4.5：`ResolveConflictPolicy` + 两处 `VoiceJob` + `VoicePlayDto`/`BuildVoicePlayDto` + `/Config`/`ConfigChanged`/`AdminTerminalDto`/`AdminTerminalVoiceRequest` + `VoiceDispatchService` 传参 + T3/T4/T5/T6 | 1 |
| 3 | 屏端 VoicePlayer 双策略 | §4.6：`app.html` 改写（`voice.current`/`acked`/`aborted`/`cancelPlay`/`controller`、`onVoicePlay` 分派、`pumpVoiceQueue` 身份守卫、`KDS_CLIENT.voice()` 探针）+ T8–T11 | 2（契约字段） |
| 4 | 管理端 UI + 语言包 + 文档联动 | §4.8 UI 契约（`admin.html`）+ 4 key 三语 + 门禁计数 + T12 + §9 的文档联动卡（可与 `voice-screen-playback §9` 合并一张） | 2 |

---

## 12. 未决问题（需 PM / 用户拍板；未拍板前按「本方案默认」实施）

| # | 问题 | 本方案默认 | 需谁拍 |
|:-:|---|---|---|
| **Q1** | 被抢占的 `CallLog` 记 **`Failed + ErrorMessage=Preempted`**（默认）还是给 `SpeakResult` 加第四值 `Preempted`？管理端「失败率」是否把 `Preempted` 排除在故障之外（展示为「被抢占」）？ | 默认 `Failed + Preempted`；管理端展示建议把 `Failed/Preempted` 标「被抢占」、不计故障 | PM / 用户 |
| **Q2** | 冲突策略放**屏级**（默认）还是门店级（整店一列）或两层覆盖？ | 屏级 `TerminalConfig.VoiceConflictPolicy`（D1/§5.1） | PM |
| **Q3** | `VoiceOutput=Master` 是否也要抢占（跳过 Master 队列里未播的旧 job，并回填 `Failed/Preempted`）？ | V1 不做（忽略策略；Master 单消费者串行） | PM / 用户 |
| **Q4** | 自动叫号 vs 手动叫号是否要优先级（如手动可越过自动）？ | 不设优先级；后到者胜 / 到达顺序（D10） | 用户 |
| **Q5** | 抢占时「排队被清空」的条目也统一记 `Preempted`（默认），还是要区分 `Superseded`（排队被清）/ `Preempted`（在播被断）两个码？ | 统一 `Preempted`（一码一事：被新播报抢占；排查用「是否曾开始播」看 `PlayTerminalId`/日志，不新增码） | PM |
| **Q6** | `CallRepeatCount` 是否要按场景分开（`Call` / `AllDone` 各一个，或将来 `Remind/Timeout` 各一个）？ | V1 不做（§3.5）；将来 additive 列不破契约 | 用户 |
| **Q7** | 管理端把策略从 `Queue` 切到 `Preempt` 时，屏上**已在排队**的旧条目要不要立刻清掉（Ack `Preempted`）？ | 不立刻清；按到达时策略播完，新到消息才按新策略（D13 / B24） | PM |
| **Q8** | 管理端「语音播报记录」是否需要按 `Preempted` 筛选/统计（`GET /api/Admin/CallLogs` 增查询参数）？ | V1 不加端点参数；管理端按 `ErrorMessage==='Preempted'` 显示「被抢占」文案 | PM |

---

## 13. 变更记录

| 日期 | 变更 |
|---|---|
| 2026-12-30 | 初版（卡 t_6e37c95d）：冲突策略屏级列 `TerminalConfig.VoiceConflictPolicy`（`Queue`/`Preempt`，默认 `Queue`）+ 抢占语义（停当前含循环/fetch 在途 + 清排队 + `Failed/Preempted` 回执）+ `PlayQueueFull` 仅 Queue 模式 + `VoicePlay.ConflictPolicy` 判定 + `/Config`/`ConfigChanged`/`AdminTerminalDto`/`AdminTerminalVoiceRequest` 各 +1 + 自检 `VOICE_CONFLICT_POLICY_INVALID` + 循环次数 1~5 口径确认 + 42 条边界用例 + 实现切片 + 8 条未决 |
