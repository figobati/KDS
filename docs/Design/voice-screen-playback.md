# 语音播报落点改造：作业屏终端本地出声（Master 合成音频 + 屏端播放）架构方案

> **卡**：t_b5843e35（architect 架构方案卡）· **分支** `wt/t_b5843e35`（基线 `main 41e5f1c`）
> **产出**：本文件。**本卡只出方案 + 契约 + 边界用例**；不改 `src/`、`docs/Prd/`（含两份 DDL）、`docs/Prd/schema/`、`docs/Prd/prototype/`、`docs/Design/lang/*.json`、不建卡不拆卡；实施由 PM 拆卡后按本文执行；PRD/设计原文改动只列清单（§9）。
> **输入真值顺序**（冲突时按此裁决）：卡面「已定方向（据此落地，不重新推翻）」→ 本方案 §1 口径裁决 / §2 决策 → 已实现并合并的 `docs/Design/voice-call.md`（叫号触发 / 模板渲染 / CallLog / 冷却 / 静音那些部分）→ `docs/Prd/KDS-04 §3.5.2–§3.5.5`、`KDS-07 §9.1 §9.2 §9.15c`、`KDS-08 §10.5 §10.6 §10.8`、`KDS-09 §11` → 已合并代码（见 §1.1）。
> **范围**：① 播报落点从「Master 进程本机音箱一次播报」改为「目标作业屏终端本地播放（音频仍由 Master 合成）」；② 播报落点选屏规则（单播点）；③ 配置语义改写（`StoreConfig` +2 列、`TerminalConfig.EnableVoice/CallRepeatCount` 语义改写）；④ 传输契约（Hub `VoicePlay` + 音频拉取 + 回执 + 双端超时）；⑤ 屏端播放/解锁契约（WPF+WebView2 与 BS 两种终端）；⑥ 防重复规则；⑦ 边界用例表；⑧ PRD/设计文档变更清单。
> **不做**：`Http` 云端 TTS 的实现（只定结构：`ITtsSynthesizer` 端口 + 音频字节契约，V1 只有 `LocalSapi` 与 `Console`）；屏幕端 Web Speech API 本地合成（否决理由见 §3）；试播 `Preview(Speak=true)` 改落屏（保持 Master 本机，§4.10 备注）；`Station.EnableVoice`（档口语音，与叫号链路无关）；`SndCall` 等本屏按键提示音（本地 UI 音，不动）；`Timeout/Remind/SoldOut` 触发点（沿用 voice-call 不动清单）。

---

## 0. 方案摘要

1. **落点方案选 B（Master 合成音频、屏端本地播放），屏端本地 TTS（方案 A）否决**：Master 用既有 `LocalSapi`（System.Speech 10.0.0）把渲染文本合成 **WAV 字节**（实测 22050 Hz / 16-bit / 单声道，≈44.1 KB/s，一条 3.2 s 的播报 ≈ 140 KB，§4.2 有实测），经 SignalR 新 Hub 方法 `VoicePlay` 通知目标屏，屏用 `GET /api/Terminal/{id}/Voice/Audio/{callLogUid}` 拉字节、`<audio>` 本地播放、`POST /api/Terminal/{id}/Voice/Ack` 回执。**理由**：语音包与 `TtsProvider` 仍整店一套（语音包只在主机）、多语言音色全店一致、后续美团/云端 TTS 的密钥不外发到每块屏、WPF+WebView2 与 BS（含 Win7 Edge 109）行为一致；且「语音包按屏装、WebView2/Edge109 语音支持差异」正是方案 A 的死穴。
2. **单播点不变量：一次叫号恒有 ≤1 个播报点，不存在多屏各播一遍**。目标屏派生：**`StoreConfig.VoiceTerminalId`（门店指定播报屏）已配置 → 它；未配置 → 发起屏（`CallLog.TerminalId`）**。手动叫号默认在发起屏本地出声；自动叫号（整桌齐）默认在「最后推进屏」出声，可配 `VoiceTerminalId` 固定落到传菜口那块屏。既有桌锁 + `CallCooldownSeconds`（按 `TableId`）保证同桌冷却内恰 1 行 `CallLog`、恰 1 次推送；屏端再按 `CallLogUid` 去重 + 单通道 FIFO 串行（不叠音）。**「同屏组只播一次」「按桌认领」均不采用**（需要「组/主屏选举/跨屏租约」，单播点从根上消灭重复，§6）。
3. **选配开关：`StoreConfig.VoiceOutput`（`Screen` 默认 / `Master` 兼容旧行为）、`StoreConfig.VoiceTerminalId`（Guid? 指定播报屏）**。`Master` 模式保留既有「Master 本机一次播报」整条老路径（`ITtsProvider.SpeakAsync`，零改动），用于小店单机或回退；默认 `Screen`。**`TerminalConfig.EnableVoice` 语义改写为「本屏作为播报落点是否出声（本屏静音开关）」**（`Master` 模式下仍按旧口径 = 本屏发起的叫号是否出声）；`TtsProvider/TtsVolume/TtsRate` **仍整店一套，不做终端覆盖**；`TtsVolume` 在 `Screen` 模式下作用于**屏端播放器音量**（`audio.volume = Volume/100`），`TtsRate` 作用于 **Master 合成语速**（SAPI `Rate`；SAPI 的 `Volume` 不影响 WAV 字节，实现者最容易跑偏的点之一）。
4. **播报语言不变**：手动 = 发起屏 `CurrentLang`；自动 = `StoreConfig.DefaultLang`；**目标屏的 `CurrentLang` 不决定播报语言**（屏只播字节）。变量值/模板 5 级回退链/静音时段/冷却/模板 CRUD/试播/审计/回滚全部沿用 voice-call.md。
5. **数据层 +3 列、无新表、无新索引**：`StoreConfig.VoiceOutput` / `StoreConfig.VoiceTerminalId` / `CallLog.PlayTerminalId`（播报落点屏 Uid；`NULL` = Master 本机或未播）。`CallLog.SkipReason` 值域新增 `VoiceTargetInvalid`；`CallLog.ErrorMessage` 值域新增屏侧失败码（`ScreenOffline` / `ScreenAckTimeout` / `ScreenPushFailed` / `AudioNotFound` / `AudioFetchFailed` / `AutoplayBlocked` / `PlayError` / `PlayQueueFull` / `AudioTooLarge` / `PlayFailed`）。**两阶段写与终值判定不变**：INSERT `Skipped`+`SkipReason=NULL`（待播）→ 屏端回执或超时后条件 UPDATE `WHERE Uid=@uid AND SpeakResult='Skipped' AND SkipReason IS NULL`。
6. **传输契约（全部 additive）**：新增 Hub 方法 1 个 `VoicePlay`（11 → 12）；新增终端端点 2 个 `GET …/Voice/Audio/{callLogUid}`（二进制 WAV，鉴权同 `PUT …/CardRows` 的 `X-Kds-DeviceKey` 口径）与 `POST …/Voice/Ack`；`/Call` 响应尾部加 `VoiceOutput` / `PlayTerminalId`；`/Config` 响应尾部加 `EnableCall/EnableVoice/CurrentLang/CallRepeatCount/VoiceOutput/VoiceTerminalId`；`ConfigChanged` 载荷尾部加 `EnableVoice/EnableCall/CallRepeatCount`；新增管理端窄写端点 2 个 `PUT /api/Admin/terminals/{uid}/Voice`、`PUT /api/Admin/StoreConfig/Voice`；新增 1 个 HTTP 错误码 `VOICE_AUDIO_NOT_FOUND`(404)。
7. **屏端真实风险不是「无语音包」（B 方案不经浏览器语音，无语音包也能播），而是浏览器自动播放策略**：`Kds.App` 的 WebView2 环境加 `--autoplay-policy=no-user-gesture-required` 直接放行；BS 终端（Edge 109）需**一次用户手势解锁**——屏端显示「点击任意处开启语音播报」提示条，`play()` 被拒时回执 `Failed` + `AutoplayBlocked`，**被拦的那条不补播**（与「不补播已过期叫号」同口径）。
8. **可观测性**：`CallLog` 一行一叫号不变；`SpeakResult=Success` 表示「目标屏回执已播完」；`Failed` 看 `ErrorMessage` 区分「合成失败（TtsVoiceUnavailable/Timeout）」「屏离线（ScreenOffline）」「屏没回执（ScreenAckTimeout）」「屏侧播不了（AutoplayBlocked/AudioNotFound/…）」。语音自检新增 5 个条目（指定播报屏无效/停用/静音/离线、provider 不支持合成）。

---

## 1. 现状盘点与口径裁决（本方案一次收口）

### 1.1 代码 / 文档现状（已核对 2026-12-29 / `main 41e5f1c`）

| # | 现状（出处） | 与本改造的关系 |
|---|---|---|
| 1 | `docs/Design/voice-call.md` **D1**（中文离线 TTS 引擎 = `System.Speech` 10.0.x + `Microsoft Huihui Desktop`；语音包只在主机）、**C6/D8**（「播报在 Master 进程一次；`EnableVoice` = 本屏发起的叫号是否出声；自动叫号不看任何屏的 `EnableVoice/EnableCall`、语言取 `DefaultLang`」） | **D1 的选型继续有效**（Master 仍用 SAPI5 合成）；**C6/D8 的「落点」部分被本方案改写**（→ C1/C2） |
| 2 | 已实现：`Kds.Core/Ports/Voice/{ITtsProvider,TtsRequest}`（只有 `Task<bool> SpeakAsync(TtsRequest, ct)`）；`Kds.Infrastructure/Voice/{ConsoleTtsProvider,LocalSapiTtsProvider,SapiSynthesizer,TtsProviderRegistry,VoiceCallQueue,VoiceDispatchService,VoiceOptions,VoiceSelfCheckService,VoiceServiceCollectionExtensions,VoiceConstants,VoiceJob}.cs` | **只有「本机出声」能力，没有「产出音频字节」能力** → 新增 `ITtsSynthesizer`（§4.2） |
| 3 | `src/Kds.Api/Services/CallService.cs`（1014 行）：`CallAsync` 渲染 → `ResolveSkipReason` 5 档优先级 → INSERT `CallLog` → `queue.TryEnqueue(new VoiceJob(callLogUid, text, lang, store.TtsVolume, store.TtsRate, options.OutputDevice, repeatCount, providerName))`；`TryAutoAllExpoAsync` 同一套（`Lang=store.DefaultLang`、`terminalId` 可空） | 落点判定与 `PlayTerminalId` 落在这里；`VoiceJob` 加 `Output` + `TargetTerminalId` |
| 4 | `src/Kds.Infrastructure/Voice/VoiceDispatchService.cs`：单消费者 `foreach job → for i in 1..RepeatCount → provider.SpeakAsync(TtsRequest(...), cts(Timeout))` → 条件 UPDATE 回填 `CallLog` | `Master` 模式 = 这段原样；`Screen` 模式新增兄弟分支（合成 → 缓存 → 推 `VoicePlay` → 登记回执等待 → 周期扫描超时） |
| 5 | `src/Kds.Api/Contracts/VoiceContracts.cs`：`CallResponse(ErrorCode, Uid, CalledAt, RenderedText, Lang, TemplateKind, SpeakResult, CooldownSeconds, CooldownRemainingSeconds, Ignored)` | 尾部追加 `VoiceOutput` / `PlayTerminalId`（可选参数，向后兼容） |
| 6 | `src/Kds.Api/Contracts/TerminalContracts.cs`：`TerminalConfigResponse(ErrorCode, TerminalId, ConfigVersion, IsEnabled, EnableScreenWindowControls, CardRows, EnableOperate=false, SoldOutMode="PosConfirm", SupportsUnableToCook=true, SupportsSoldOut=true)` —— **不含 `EnableCall/EnableVoice/CurrentLang/CallRepeatCount`**；`PUT /api/Terminal/{id}/CardRows` 的屏端鉴权口径 = 快照存在(401 `TerminalNotFound`) → 启用(403 `TERMINAL_DISABLED`) → `X-Kds-DeviceKey` 校验(401 `DeviceKeyMismatch`，未配置 `DeviceKey` 放行) | 新端点沿用同一鉴权链；`/Config` 尾部补 4+2 字段（§4.10） |
| 7 | `src/Kds.Api/Contracts/PollContracts.cs`：`ConfigChangedDto(TerminalId, ConfigVersion, EnableScreenWindowControls, CardRows)`（推送只发本终端组 `terminal:{uid:N}`，`AdminCommandService.PushConfigChangedAsync`） | 载荷尾部补 `EnableVoice/EnableCall/CallRepeatCount` |
| 8 | `src/Kds.Api/Realtime/KdsHub.cs`：Hub 路径 `/hub/KdsHub`，一屏一组，`OnConnectedAsync` 校验 terminalId + `deviceKey`；`TerminalPresenceService.IsOnline(Guid)` = 该屏有 ≥1 个 SignalR 连接（`AdminQueryService.IsOnline`、`PrintSelfCheckService` 都在用） | 「屏在线」唯一口径 = `presence.IsOnline`；`VoicePlay` 推 `GroupFor(target)` |
| 9 | 终端页面：`Kds.App`（WPF+WebView2 壳）与 BS 终端**加载同一个由 Master 托管的 `app.html`**（`Kds.App/Core/ScreenUrl.cs` 拼 `{ServerBaseUrl}/app.html`；`Kds.Api/Hosting/PrototypeStaticSite.cs` 挂静态目录）。`ScreenWindow.xaml.cs:220,691` 用 `CoreWebView2Environment.CreateAsync(null, userDataFolder, new CoreWebView2EnvironmentOptions())`（**无 AdditionalBrowserArguments**）。`docs/Prd/prototype/v2/app.html` 目前是**纯静态原型**（无 fetch/无 API 调用、无音频） | 屏端「本地出声」= 给 `app.html` 加播放器（§4.12）；WPF 壳加 autoplay 参数（§4.13）；原型无既有叫号音频实现需兼容 |
| 10 | `src/Kds.Api/Snapshot/SnapshotModels.cs`：`StoreState` 尾字段 `DefaultLang/TtsProvider/TtsVolume/TtsRate/CallCooldownSeconds/CallQuietHours/CallAutoOnAllExpo/SoldOutMode`；`TerminalState` 已有 `CurrentLang/EnableCall/EnableVoice/CallRepeatCount`（voice-call §7.4 已投影）；`SnapshotLoader` 整行读 `StoreConfig`/`TerminalConfig` 后填 | `StoreState` +2（`VoiceOutput`、`VoiceTerminalId`），`ProjectStore` 两行赋值，0 额外查询 |
| 11 | `src/Kds.Infrastructure/Persistence/Entities/{StoreConfig,TerminalConfig,CallLog}.cs` + 两份 DDL：`StoreConfig` 叫号列（`TtsProvider … TtsRate`，SQLite L110–115 / SqlServer L92–97）；`CallLog`（SQLite L790–810 / SqlServer 约 L735–757，已含 `SkipReason`）；`TerminalConfig` 已有 `EnableVoice/EnableCall/CurrentLang/CallRepeatCount/SndCall` | §4.1：+3 列（两份 DDL「新库段 + 升级段」逐字对齐） |
| 12 | `src/Kds.Api/Endpoints/{VoiceEndpoints,KdsEndpoints,AdminCommandEndpoints}.cs`：`POST /api/Terminal/{id}/Call`、`/Action`、`/ReportAction`（`Action=CallTable`）；管理端窄端点先例 `PUT /api/Admin/terminals/{uid}/WindowControls`、`/CardRows`（均 `.RequireAdminPermission(AdminPermission.ConfigEdit)`）；**无任何 `/api/Admin/StoreConfig` 端点**（PRD 列了但未实现） | 新窄端点对齐先例；Store 级新字段用新窄端点 `PUT /api/Admin/StoreConfig/Voice` 落（§4.11） |
| 13 | `src/Kds.Api/Contracts/ApiContracts.cs`：`ErrorCodeHttpStatus.Map` 白名单（`CALL_COOLDOWN`→200、`VOICE_TEMPLATE_NO_PREVIOUS`→409 …） | 只新增 `VOICE_AUDIO_NOT_FOUND`→404 |
| 14 | 实测（本机 2026-12-29，`System.Speech` 10.0.0，一次性探针，不入库）：`SpeechSynthesizer.SetOutputToWaveStream(MemoryStream)` 与 `SetOutputToWaveFile(临时文件)` 输出**逐字节一致**且是合法 RIFF/WAVE：`fmt ` 块 **size=18**（PCM=1 / 单声道 / 22050 Hz / byteRate=44100 / 16 bit），9 字中文「A05桌，菜品已好」→ `data` 140400 B（= 3.18 s）、整文件 140446 B；本机已装语音 `Microsoft Huihui Desktop(zh-CN)` / `Microsoft Zira Desktop(en-US)` | ① `DurationMs = round(dataSize / byteRate × 1000)`；② **解析 WAV 必须按 chunk 遍历**（`fmt ` 是 18 字节不是 16，写死偏移 44 会错读 `data`）；③ 单条 ≈ 44.1 KB/s → 缓存容量按字节兜底（§4.6） |

### 1.2 口径裁决（冲突 / 缺口一次收口）

| # | 现状（出处） | 冲突 / 缺口 | 本方案裁决 |
|---|---|---|---|
| **C1** | `docs/Design/voice-call.md` §0-1 / D1 / C6：「TTS 落点 = Master 进程（门店主机）一次播报，**不向各屏分发语音**」 | 与卡面已定方向「作业屏终端与 Master 距离远，必须由作业屏自己出声」直接冲突 | **改写该口径**：播报落点默认 = **目标作业屏本地播放**（音频仍由 Master 合成、经 LAN 下发，属「分发音频字节」）；`Master` 本机播报降级为 `StoreConfig.VoiceOutput=Master` 的可选兼容模式。`voice-call.md` 的 D1（SAPI5 选型）、多语言、渲染器、冷却、静音、模板 CRUD **全部不推翻**；由 PM 按 §9 清单同步改文 |
| **C2** | `KDS-07 §9.2`：`EnableVoice` = 「是否开启语音播报（综合屏默认 false）」；`voice-call.md` C6：`EnableVoice` = 「**由本屏发起的**叫号是否出声」；自动叫号不看任何屏的 `EnableVoice`（Q3） | 落点改到屏后，`EnableVoice` 再按「谁点的按钮」定义就错位了：音在目标屏出，开关必须在目标屏 | **`Screen` 模式**：`EnableVoice` = 「**本屏作为播报落点时是否出声**（本屏静音开关）」；自动叫号**要**看**目标屏**的 `EnableVoice`（不再看发起屏）。**`Master` 模式**：沿用旧口径（手动看发起屏 `EnableVoice`；自动不看任何屏）。一句话：**`EnableVoice` 总是管「本屏会不会出声」——`Screen` 下是「会不会作为落点出声」，`Master` 下是「本屏点的叫号会不会让主机动声」** |
| **C3** | `KDS-07 §9.2`：`CallRepeatCount` = 「叫号重复播报次数（1~5）」；`voice-call.md` §3.4：本屏发起的叫号重复次数 | `Screen` 模式下重复几次是**播报屏**的事 | `Screen` 模式：取**目标屏**的 `CallRepeatCount`（夹紧 1~5；目标屏不存在时按 1）；`Master` 模式：维持既有（发起屏的 `CallRepeatCount`，自动叫号取最后推进屏的、缺省 1） |
| **C4** | `KDS-04 §3.5.3` 仍有 `ITtsProvider` 草稿（`Name` 注释 `Local/Baidu/Azure/Custom`）与 `StoreConfig.CallTemplate` 草稿；同节「多语言 播报语言取该屏 `CurrentLang`」「防轰炸 同一桌 30 秒内重复叫号 → 忽略」 | `voice-call.md` C1 已裁掉 `CallTemplate`，但 §3.5.3 原文未改；「播报语言取该屏 CurrentLang」在「落点屏 ≠ 发起屏」时二义 | 播报语言 = **触发语言**：手动取**发起屏** `CurrentLang`、自动取 `StoreConfig.DefaultLang`（`voice-call.md` D8 不变）；目标屏 `CurrentLang` 只影响它自己界面语言，**不影响播报语言**。§3.5.3 的 TTS 草稿以 `voice-call.md` §3 为准（PM 同步） |
| **C5** | `KDS-07 §9.15c CallLog.Lang` 写「播报语言（取屏幕 `CurrentLang`）」 | 自动叫号实际取 `DefaultLang`（已实现） | 补一句：手动 = 发起屏 `CurrentLang`；自动 = `StoreConfig.DefaultLang` |
| **C6** | `KDS-08 §10.5`：`POST /api/Terminal/{terminalId}/Call` 行描述「写 `CallLog` + **TTS 广播**（§3.5.3）」；Hub 推送方法表 **11 个** | 「TTS 广播」在屏端播放下是三段（合成 / 推送 / 拉取+回执）；Hub 方法数要加 | 描述改为「写 `CallLog` + 按落点派发播报（`Screen`：推 `VoicePlay` + 拉取/回执；`Master`：本机播报）」；Hub 推送表 +`VoicePlay`（11→12）；终端端点表 +2 条；§10.8 +2 条管理端点；计数以落地复核为准（只增不改） |
| **C7** | `KDS-08 §10.5` 的 Hub 方法里**没有**任何「播报」类方法；`Poll` 只送明细增量（voice-call 明确「不新增 Hub 方法」） | 屏端要「什么时候播什么」的触发信号，`Poll` 兜底不适合语音（迟到喊错时点比不喊更糟） | **新增 Hub 方法 `VoicePlay`**（只推目标屏组）；**语音不走 `Poll` 补偿**：错过推送 = `Failed/ScreenOffline` 或 `ScreenAckTimeout`，**不补播**（与 voice-call §5.4 崩溃语义一致）。voice-call.md §0-5「不新增 Hub 方法」改为「新增 1 个 `VoicePlay`，其余不新增」 |
| **C8** | 已实现的 `ITtsProvider` 只有 `SpeakAsync`（出声）；`LocalSapiTtsProvider` 的 `SpeechSynthesizer` 没有「产出字节」的方法 | 需要新端口，但要保持 `SpeakAsync` 语义（`Master` 模式 + 试播继续用） | 新增 `Kds.Core.Ports.Voice.ITtsSynthesizer`（`SynthesizeAsync → TtsAudio`）；`LocalSapiTtsProvider` **同时实现两个接口**；`ConsoleTtsProvider` 都不出声（`NoTts`）；`ITtsProvider` 契约 T1–T5 **不改一字** |
| **C9** | PRD 07 里还有 `Station.EnableVoice`（档口级「本档口是否启用语音」）；`TerminalConfig` 有 `SndCall/SndNewOrder/SndFire/SndRemind/SndBumpSuccess`（本屏按键/事件提示音） | 实现者可能误把档口语音或 `SndCall` 拉进叫号链路 | **都不动、不参与叫号播报**：`Station.EnableVoice` 保持预留（V1 叫号链路不读它）；`Snd*` 是本屏本地提示音（`.wav`/WebAudio 由页面自理），与 `VoicePlay` 无耦合 |
| **C10** | `KDS-08 §10.5` Hub 鉴权要求 `deviceKey` 匹配；但终端 REST（`ActiveItems`/`Poll`/`Config`）现无鉴权；`PUT …/CardRows` 已做 `X-Kds-DeviceKey`（配置了 `DeviceKey` 才校验） | 新加两个终端端点（拉音频、回执）鉴权口径 | 与 `PUT …/CardRows` **同一条链**：快照存在(401 `TerminalNotFound`) → 启用(403 `TERMINAL_DISABLED`) → `DeviceKey` 已配置才校验 `X-Kds-DeviceKey`(401 `DeviceKeyMismatch`)；音频归属校验 = 缓存条目 `TerminalId` 必须等于路径 `terminalId`，否则 404（不泄露给别屏） |
| **C11** | 管理端有 `PUT /api/Admin/terminals/{uid}`（整块覆盖，且 `AdminTerminalRequest` **不含** `EnableVoice`/`CallRepeatCount`）；**没有** `/api/Admin/StoreConfig` 端点 | 新的 2 个门店列与 2 个终端列怎么写入？ | 按既有窄写端点先例：新增 `PUT /api/Admin/terminals/{uid}/Voice`（只改 `EnableVoice`、可选 `CallRepeatCount`）与 `PUT /api/Admin/StoreConfig/Voice`（只改 `VoiceOutput`、`VoiceTerminalId`）；**不改**任何既有整块 PUT 的请求字段（同 `WindowControls` D3 的理由：整块请求加布尔缺省 `false` 会把已开的屏悄悄关掉） |

---

## 2. 关键决策总表

| # | 决策 | 选型 | 为什么不选另一个 |
|---|---|---|---|
| **D1** | 播报落点方案 | **B：Master 合成音频（WAV 字节）→ 下发目标屏本地播放**（`Screen` 默认；`Master` 兼容可配） | 否决 A（屏端本地 TTS / Web Speech API）：① 每台屏要装语音包（BS 终端/Win7 尤为麻烦，管理员权限）；② WebView2 与 Edge 109 的语音列表、在线语音可用性不可控（Edge 在线语音需外网）；③ 后续美团/云端 TTS 需要把密钥发到每块屏，违反「不落明文凭据」；④ 各屏音色/语言不一致（同店同叫号忽中忽英、音色不同）；⑤ 语音包缺失属屏级碎片故障，运维成本不可接受。对比表见 §3 |
| **D2** | 屏端播放器载体 | **同源页面 `app.html` 里的 `<audio>`（blob URL）+ 小封装 `VoicePlayer`**；WPF 壳与 BS 浏览器**同一份代码** | 不用 WPF 原生 `System.Media.SoundPlayer`/NAudio：WPF 终端本身就是 WebView2 壳加载 Master 的 `app.html`（`ScreenUrl.cs`），语音触发/回执/配置都在页面侧；给壳加一条 WPF↔页面的音频桥（`WebMessage`）等于两套播放器（WPF 一套 + BS 一套）且 BS 终端仍缺能力。`<audio>` 播 WAV 在 WebView2（Chromium）、Edge 109、Chrome 均原生支持，无新增依赖 |
| **D3** | 音频格式 | **RIFF/WAVE PCM（SAPI `SetOutputToWaveStream` 默认 22050 Hz / 16-bit / 单声道；实测 `fmt ` 块 18 字节、byteRate 44100）**，`Content-Type: audio/wav` | 不选 MP3/OGG 编码：WebView2/Edge 能播但得引编码器依赖（LAME/MediaFoundation 封装），V1 单条 140 KB 在 LAN 上无压力；将来 `HttpTts` 云端返回 MP3 时 `TtsAudio.ContentType` 已能表达（`audio/mpeg`），屏端 `<audio>` 同样能播，无需改契约 |
| **D4** | 音频传输通道 | **推送只发「通知与元数据」(`VoicePlay`)，字节走独立的 `GET …/Voice/Audio/{callLogUid}`**；内存缓存 `VoiceAudioCache`（TTL 60 s / ≤16 条 / ≤16 MB） | 不把 base64 塞进 SignalR 消息：单条约 140 KB → base64 约 190 KB，会顶到 SignalR 默认消息上限（客户端 `MaximumReceiveMessageSize` 默认 32 KB）要改配置，且挤占 Hub；不落盘不落库：音频是瞬时物（TTL 60 s），落库增表增迁移无收益；不缓存按文本哈希跨叫号复用：V1 单播点、叫号低频，先不做（列入不做清单，未来可加） |
| **D5** | 目标屏派生（防重复核心） | **`VoiceTerminalId`（已配）→ 它；未配 → 发起屏（`CallLog.TerminalId`）**；恒 ≤1 块屏 | 否决「所有 `EnableVoice=true` 的屏都播」：同一空间多块屏同时念同一句 = 回声/错位，且冷却只挡同 60 s 内重复叫号挡不住多屏齐播；否决「同屏组选主」：要新增「播报组」概念 + 组内选主（配置漂移/主屏离线谁接管）；否决「按桌认领/首屏抢答」：要跨屏租约或分布式锁，且抢答有竞态。单播点只需 1 个可选列，规则一行说清 |
| **D6** | 自动叫号归属屏 | 同一规则：`VoiceTerminalId ?? 最后推进屏（CallLog.TerminalId）`；`terminalId=null` 且未配 `VoiceTerminalId` → `Skipped/VoiceTargetInvalid`；`Lang=DefaultLang` 不变；触发/冷却/桌锁 **全不变** | 不选「自动叫号看发起屏 `EnableVoice`」：最后划单的常是厨房切配屏（没喇叭/不在传菜口），按旧口径要么不响要么响错地方 → 用 `VoiceTerminalId` 把「谁推进」与「在哪响」解耦 |
| **D7** | `EnableVoice` / `CallRepeatCount` 语义 | 见 C2 / C3：`Screen` 模式 = 「本屏作为落点是否出声」「本屏作为落点的重复次数」；`Master` 模式 = 旧口径不变 | 不新增 `IsVoiceSpeaker`/`MuteVoice` 等第三、第四个布尔：屏级已经有一个语义最接近的 `EnableVoice`，新增同义列会让管理员两处打架；旧语义在 `Master` 模式保留按模式分派（实现只是 `ResolveSkipReason` 里一个 `Output==Screen` 分支） |
| **D8** | `TtsProvider/TtsVolume/TtsRate` 粒度 | **仍整店一套（`StoreConfig`），不做终端覆盖**；`TtsVolume` 在 `Screen` 模式传给屏端当播放器音量（`audio.volume = clamp(Volume,0,100)/100`）；`TtsRate` 给 Master 合成（SAPI `Rate`）。**SAPI 的 `Volume` 不影响 `SetOutputToWaveStream` 字节，不要试图把音量混进音频** | 不做屏级音量覆盖：现场音量通常一次性统一调；加列/加 UI 的收益小于复杂度（列为 §12 Q6，后续可 add）；不把音量做进合成：SAPI5 的 `Volume` 只作用于输出设备，对 wave 流无效（实现者最容易踩的坑之一，写死在此） |
| **D9** | 回执与终值 | 屏端播完（`RepeatCount` 次都完成）→ `POST …/Voice/Ack {CallLogUid, Result:"Played"}` → 条件 UPDATE `Success`；失败 → `Result:"Failed", Error:"<码>"` → `Failed` + `ErrorMessage`；Master 侧 `VoiceAckTracker` 超时（公式见 §4.9）→ `Failed` + `ScreenAckTimeout`；推送前 `presence.IsOnline=false` → 立即 `Failed` + `ScreenOffline` | 不等回执、推送即记 `Success`：账上「成功」而现场没响，排查骂人；不设「Pending」枚举值（PRD 枚举只增不改，且 `Skipped+SkipReason NULL` 已是「待播」标记）；不做重试补播（重时会喊错时点） |
| **D10** | 合成/选声/语言 | 沿用 `LocalSapiTtsProvider.SelectVoice`（精确 `Culture == Lang` → 语言前缀 `zh-*`/`en-*` → 都没有抛 `TtsVoiceUnavailable:{lang}`）；`Console` 不可合成 → `NoTts`；`Screen` 模式还要求 provider 实现 `ITtsSynthesizer`，否则 `NoTts` | 不降级到「别的语言音色念」：英文店念中文音色更糟；不回退到浏览器 `speechSynthesis`：见 D1 |
| **D11** | 屏端串行与去重 | 屏端 `VoicePlayer`：**单通道串行、不叠音**；**按每条 `VoicePlay` 自带的 `ConflictPolicy` 分两策略**（v7.18，详见 `docs/Design/voice-playback-conflict-policy.md` D3–D7）：`Queue`（默认，= 原 **FIFO 队列容量 4**，队列满 → 立即 `Ack Failed/PlayQueueFull`）/ `Preempt`（抢占：停当前（含循环中、含 `fetch` 在途）→ 清排队 → 被中断/被清空的各条 `Ack Failed/Preempted` → 立即起播新条；**无容量上限、不产生 `PlayQueueFull`**，见 R14）；已见 `CallLogUid` 集合（最近 32 条）去重（**重推不抢占自己**）；策略缺省/无法识别 → 按 `Queue` | 不并发播：两桌同时叫号会叠音听不清；不去重：重连/重推会播两遍（虽单播点也可能因 SignalR 重发收到重复）；不做双策略则「最新一条必胜」的需求无法满足（见 conflict-policy C4/D6） |
| **D12** | 自动播放策略（浏览器静音策略） | WPF 壳：`ScreenWindow` 的 `CoreWebView2EnvironmentOptions` 加 `AdditionalBrowserArguments = "--autoplay-policy=no-user-gesture-required"`；BS 终端：屏端显示一次性提示条「点击任意处开启语音播报」，任意点击解锁；`play()` 被拒 → `Ack Failed/AutoplayBlocked` + 显示提示条，**不补播** | 不给页面加「静音小播音图标」伪装：kiosk 屏无人点；不做「服务端绕过」：浏览器策略只能在壳参数或用户手势处解决；不靠 `muted` 自动播放再取消静音（Chromium 允许 `muted` autoplay，但解除静音仍需手势，不可靠） |
| **D13** | 屏端在线口径 | `TerminalPresenceService.IsOnline(terminalId)`（SignalR 连接数 > 0）——与 `GET /api/Admin/terminals` 的 `IsOnline`、`PrintSelfCheckService` 同一口径 | 不用 Heartbeat 判定：heartbeat 不是同一套数据；不新设「播报在线」心跳：多一个口径就多一处漂移 |
| **D14** | 试播 `Preview(Speak=true)` | **保持 Master 本机出声**（管理员在配置页点试播，主机动声）；`Screen` 模式只影响叫号播报 | 不把试播也推到某块屏：试播是「听模板念得对不对」的管理员动作，推到传菜屏会吓到现场；试播在目标屏出声的方案列为 §12 Q5，本 V1 不做 |

---

## 3. 播报落点方案对比（WPF+WebView2 / BS 两种终端）

| 维度 | A. 屏端本地 TTS（浏览器 `speechSynthesis`） | **B. Master 合成音频 + 屏端本地播放（采用）** |
|---|---|---|
| **WPF + WebView2（`Kds.App`）** | WebView2 里能调 `speechSynthesis`，语音取**该机 Windows SAPI 语音**：每台屏都要装 zh-CN 语音包；WebView2 版本/内核差异导致 voice 列表不同；`speechSynthesis` 同样受自动播放策略（需用户手势/壳参数） | `<audio>` 播 Master 给的 WAV，**不依赖本机语音包**；只需壳加 `--autoplay-policy=no-user-gesture-required` 即免手势；与 BS 同一段页面代码 |
| **BS 终端（Win10 Edge / Win7 Edge 109）** | `speechSynthesis` 可用但：Win7 默认无中文 SAPI 语音；**Edge 的「在线语音」需外网**（断网/内网隔离即哑），本地语音取决于 OS；同店不同机音色不同 | `<audio>` 播 WAV，Edge 109 原生支持；不依赖屏上语音包/外网；仅需一次用户手势解锁（人工点一下，§4.12）；Win7 与 Win10 行为一致 |
| **TTS 引擎 / 配置归属** | 每屏一套（语音包、音色、语言支持各异）→ `StoreConfig.TtsProvider` 失去意义，且与「TTS 引擎整店一套」（07 §9.1 v6.95 口径）冲突 | 整店一套：`StoreConfig.TtsProvider/TtsRate`，语音包只在主机（沿用 voice-call D1/D2） |
| **云端 TTS（美团/讯飞/Azure，后续）** | 必须把 API Key 下发到每块屏（违反「不落明文凭据」），且每块屏要能出外网 | Master 调云端拿音频字节（`HttpTts : ITtsSynthesizer`），屏照播；密钥只在 Master；屏不需外网 |
| **多语言一致** | 各屏语音包不同 → 同一叫号在不同屏可能中文/英文音色不同、甚至某屏静默失败 | 同一次叫号同音色（Master 同一套语音）；语言由 Master 按 `Lang` 选声（`zh-TW` 无专音色时按既有规则前缀回退 `zh-CN`） |
| **网络依赖（LAN）** | 叫号事件仍需 Master 推送（断网都收不到）；合成本地 0 拉取 | 叫号推送 + 音频拉取两次同源 LAN 请求（≈140 KB/条，局域网毫秒级）；与叫号链路同一 LAN 依赖，**不多一类网络依赖**（页面本身也由 Master 托管） |
| **离线可用性（互联网断）** | 本地语音包可离线（若装了）；Edge 在线语音不可用 | `LocalSapi` 本地合成可离线：**互联网断也照常播**；云 TTS 模式下断网 → `Failed`（`HttpTts` 错误）不阻塞（HTTP 云端预留） |
| **时延** | 合成 ~几十 ms（若可用） | 合成 ~100–300 ms（SAPI 首次初始化约 100 ms 计入）+ 拉取 + 播放 → 首音约 **0.3–0.8 s**；屏端「已叫号」视觉反馈仍本地即时（voice-call D13 不变）；`/Call` 接口不等合成（既有不阻塞口径不变） |
| **失败可观测** | 失败原因分散（无语音/被策略拦/浏览器不支持），且服务端无法确知是否真出声（也得加回执） | 合成失败在 Master 直接落 `Failed` + 明确 `ErrorMessage`（`TtsVoiceUnavailable:{lang}`/`Timeout`）；屏侧 `Failed` 带具体码（`AutoplayBlocked`/`AudioNotFound`/`PlayError`/`PlayQueueFull`） |
| **代码改动量** | `app.html`：`speechSynthesis` 调用 + voice 枚举/匹配 + 回执；Master：落点判定 + 推文本（无音频端口） | Master：`ITtsSynthesizer` + 音频缓存 + AckTracker + `VoicePlay` 推送 + 拉取/回执端点 + ack 超时 + 自检；屏端：`VoicePlayer`（fetch blob → `<audio>` → ack）+ 解锁提示 |
| **新增配置** | 需「屏端用哪个语音/语音名」类屏级配置 | 门店级 2 列（`VoiceOutput`、`VoiceTerminalId`）+ 2 个终端开关语义 |
| **结论** | **不采用** | **采用（唯一主路径，`VoiceOutput=Screen` 默认）** |

---

## 4. 接口 / 数据契约变更（可直接贴进实现卡）

### 4.1 数据层增量（**+3 列，无新表、无新索引**；两份 DDL + EF 迁移）

| 表 | 列 | SQLite | SQL Server | 可空 | 默认 | 含义 |
|---|---|---|---|:--:|---|---|
| `StoreConfig` | `VoiceOutput` | `TEXT NOT NULL DEFAULT 'Screen'` | `nvarchar(16) NOT NULL CONSTRAINT DF_StoreConfig_Vo DEFAULT N'Screen'` | 否 | `Screen` | 播报落点模式：`Screen`（作业屏本地播放，默认）/ `Master`（Master 本机音箱一次播报，兼容旧行为） |
| `StoreConfig` | `VoiceTerminalId` | `TEXT` | `uniqueidentifier NULL` | 是 | `NULL` | 指定播报屏 `TerminalConfig.Uid`；`NULL` = 跟随发起屏；仅 `VoiceOutput=Screen` 生效（`Master` 模式下即使有值也忽略） |
| `CallLog` | `PlayTerminalId` | `TEXT` | `uniqueidentifier NULL` | 是 | `NULL` | 播报落点屏 `Uid`（`Screen` 模式 = 目标屏；`Master` 模式 / 未播 = `NULL`） |

**① 新库段（逐列对齐）**

```sql
-- KDS-DDL-SQLite.sql —— StoreConfig 段（现有 TtsRate 之后）
    -- 叫号与 TTS（§3.5.3）
    TtsProvider                     TEXT    NOT NULL DEFAULT 'Console',
    CallCooldownSeconds             INTEGER NOT NULL DEFAULT 30,
    CallQuietHours                  TEXT,
    CallAutoOnAllExpo               INTEGER NOT NULL DEFAULT 0,
    TtsVolume                       INTEGER NOT NULL DEFAULT 100,
    TtsRate                         INTEGER NOT NULL DEFAULT 0,
    VoiceOutput                     TEXT    NOT NULL DEFAULT 'Screen', -- Screen（作业屏本地播）/ Master（主机音箱播）
    VoiceTerminalId                 TEXT,                             -- 指定播报屏 Uid；NULL = 跟随发起屏

-- KDS-DDL-SQLite.sql —— CallLog 段（TerminalId 之后）
    TerminalId                      TEXT,
    PlayTerminalId                  TEXT,                             -- 播报落点屏 Uid；NULL = Master 本机 / 未播
```

```sql
-- KDS-DDL-SqlServer.sql —— StoreConfig 段（现有 TtsRate 之后）
    TtsRate                         int              NOT NULL CONSTRAINT DF_StoreConfig_Tr  DEFAULT 0,
    VoiceOutput                     nvarchar(16)     NOT NULL CONSTRAINT DF_StoreConfig_Vo  DEFAULT N'Screen',
    VoiceTerminalId                 uniqueidentifier NULL,

-- KDS-DDL-SqlServer.sql —— CallLog 段（TerminalId 之后）
    TerminalId                      uniqueidentifier NULL,
    PlayTerminalId                  uniqueidentifier NULL,
```

**② 文件尾部升级脚本段（`>>> KDS-UPGRADE-SCRIPT-BEGIN` / `<<< KDS-UPGRADE-SCRIPT-END` 之间追加）**

```sql
-- SQLite: 语音播报落点（docs/Design/voice-screen-playback.md §4.1；+3 列，索引/表数不变）
ALTER TABLE StoreConfig ADD COLUMN VoiceOutput     TEXT NOT NULL DEFAULT 'Screen';
ALTER TABLE StoreConfig ADD COLUMN VoiceTerminalId TEXT;
ALTER TABLE CallLog     ADD COLUMN PlayTerminalId  TEXT;
```

```sql
-- SQL Server: 语音播报落点（docs/Design/voice-screen-playback.md §4.1；+3 列，索引/表数不变）
ALTER TABLE StoreConfig ADD VoiceOutput     nvarchar(16)     NOT NULL CONSTRAINT DF_StoreConfig_Vo DEFAULT N'Screen';
ALTER TABLE StoreConfig ADD VoiceTerminalId uniqueidentifier NULL;
ALTER TABLE CallLog     ADD PlayTerminalId  uniqueidentifier NULL;
```

**③ EF 实体 / Configuration / 迁移口径**

- `StoreConfig`：`public string VoiceOutput { get; set; } = "Screen";`、`public Guid? VoiceTerminalId { get; set; }`；`StoreConfigConfiguration`：`VoiceOutput` `.HasMaxLength(16)`、`VoiceTerminalId` 无长度（Guid 可空）。
- `CallLog`：`public Guid? PlayTerminalId { get; set; }`；`CallLogConfiguration` 无长度。
- EF 迁移（SQLite 侧手写，沿用既有风格，**只 `AddColumn` × 3，不动索引**）：名 `AddVoicePlaybackColumns`；`Up` 三条 `AddColumn`（string/Guid?）；同步 `KdsDbContextModelSnapshot`；`SeedData` 若有 StoreConfig 建行（`DefaultSeed`）显式赋 `VoiceOutput="Screen"`。
- SQL Server 侧：不改 EF 迁移，按 ② 手写升级 + `SchemaContractTests`「双引擎 DDL 逐表对齐」守门（新增 3 列逐列比对）。
- **表数不变、索引净额不变**（不加索引：`PlayTerminalId` 无查询面；回执按 `CallLog.Uid` 主键定位）。

**④ 投影扩展（`Kds.Api/Snapshot`，无 DDL，热路径 0 查库）**

- `StoreState`（位置记录尾部追加，带默认值不破既有构造）：`..., string SoldOutMode = "PosConfirm", string VoiceOutput = "Screen", Guid? VoiceTerminalId = null)`
- `StoreState.Empty` 同步补 `VoiceOutput: "Screen", VoiceTerminalId: null`
- `SnapshotLoader.ProjectStore` 在 `new StoreState(...)` 尾部补两行：`string.IsNullOrWhiteSpace(config.VoiceOutput) ? "Screen" : config.VoiceOutput`（非法值归一化见下）、`config.VoiceTerminalId`
  - **非法值归一化**：`VoiceOutput` 不区分大小写匹配 `Screen`/`Master`，其它值 → 视为 `Screen`（并自检 `Error: VOICE_OUTPUT_INVALID`）。
- `TerminalState` **不改**（`EnableVoice/EnableCall/CurrentLang/CallRepeatCount` 已投影）。

### 4.2 TTS 端口扩展（`src/Kds.Core/Ports/Voice/`）

```csharp
namespace Kds.Core.Ports.Voice;

/// <summary>合成出的音频（Screen 模式：Master 合成 → 屏端播放）。</summary>
/// <param name="ContentType">MIME：LocalSapi 恒 <c>audio/wav</c>；将来 HttpTts 可为 <c>audio/mpeg</c>。</param>
/// <param name="Bytes">音频字节（WAV 时为完整 RIFF/WAVE）。</param>
/// <param name="DurationMs">时长（毫秒；0 = 未知，回执超时走保底值）。</param>
/// <param name="ProviderName">实际提供者名（线上名，如 <c>LocalSapi</c>）。</param>
public sealed record TtsAudio(string ContentType, byte[] Bytes, int DurationMs, string ProviderName);

/// <summary>把文本合成为音频字节（不改现有 <see cref="ITtsProvider"/> 的「本机出声」语义）。</summary>
public interface ITtsSynthesizer
{
    /// <summary>线上名（与 <see cref="ITtsProvider.Name"/> 逐字相等）。</summary>
    string Name { get; }

    /// <summary>合成一次。失败抛异常（调用方记 Failed，口径同 T1）；实现必须尊重 ct。</summary>
    Task<TtsAudio> SynthesizeAsync(TtsRequest req, CancellationToken ct);
}
```

**约定 S1–S5（写死，进单测）**

| # | 约定 |
|---|---|
| S1 | `SynthesizeAsync` 抛任何异常 → `Failed`；`ErrorMessage` = `FirstLine(ex.Message)` 截断 200；`ct` 触发取消 → `OperationCanceledException` → `ErrorMessage="Timeout"`（与 `SpeakAsync` T1/T3 同口径） |
| S2 | 实现不得读 DB/配置；不得改 `TtsRequest`（同 T2） |
| S3 | **`TtsRequest.Volume` 不参与合成**：SAPI5 `Volume` 只作用输出设备，对 wave 流无效（实测/文档口径）；音量由屏端播放器按 `VoicePlay.Volume` 施加。`TtsRequest.Rate` 生效（SAPI `Rate = clamp(Rate,-10,10)`） |
| S4 | 选声规则 = 既有 `LocalSapiTtsProvider.SelectVoice`（精确 → 前缀 → 抛 `InvalidOperationException("TtsVoiceUnavailable:{lang}")`）；每次调用**新建并 Dispose** 合成器；`Speak` 同步调用包 `Task.Run` |
| S5 | `LocalSapiTtsProvider` 同时实现 `ITtsProvider` 与 `ITtsSynthesizer`；`ConsoleTtsProvider` 不实现 `ITtsSynthesizer`；将来 `HttpTtsProvider` 只实现 `ITtsSynthesizer`（云端返回音频字节；`Master` 模式若选它则 `NoTts`） |

**`LocalSapiTtsProvider.SynthesizeAsync` 实现口径（实测依据见 §1.1 #14）**

1. 新建 `SpeechSynthesizer`：`SelectVoice`（既有规则）→ `Rate = ClampRate(req.Rate)` → 不设 `Volume`。
2. 输出：`SetOutputToWaveStream(MemoryStream)`（`using var ms`）→ `Speak(req.Text)` → `SetOutputToNull()` → `ms.ToArray()`。**必须校验产出**：前 4 字节 `RIFF`、偏移 8 的 4 字节 `WAVE`；否则退用 `SetOutputToWaveFile(<%TEMP%\kds-voice-{guid}.wav)` → 读回字节 → `finally` 删除临时文件（两者产出实测一致，此退路仅防未来 .NET/OS 行为变化）。
3. `DurationMs`：**按 chunk 遍历** WAV（`fmt ` 块 size 实测为 18，不能写死偏移 44）：在 `fmt ` 读 `nAvgBytesPerSec`（offset 8+8）、在 `data` 读 chunkSize → `DurationMs = (int)Math.Round((double)dataSize / avgBytesPerSec * 1000)`；解析失败 → 0。
4. `ContentType = "audio/wav"`，`ProviderName = "LocalSapi"`。

**`SapiSynthesizer` 抽象扩展**（现有 `ISapiSynthesizer` 只有 `Speak`）：加 `void SetOutputToWaveStream(Stream output)`（或新增 `ISapiWaveSynthesizer` 适配器），单测用内存假实现验证 S1–S4 + WAV 头解析（喂固定字节的假 WAV，断言 `DurationMs`/`ContentType`/`Bytes`）。

### 4.3 手动叫号链路（`CallService.CallAsync`，落点判定与派发）

时序（**① ② ③ ④ ⑥ 不变**，只有 ⑤ 的派发目标判定与入队字段变）：

```
① 终端校验（快照 0 查库））            不变：401 UNAUTHORIZED / 403 TERMINAL_DISABLED / 403 TERMINAL_NOT_ALLOWED(EnableCallDisabled)
② 入参校验（快照）                      不变
③ 渲染上下文 + 模板 5 级回退            不变：lang = terminal.CurrentLang（发起屏）
④ 【桌锁关键段（64 条带）】             不变：冷却 seek → 渲染 → 跳过原因（新表见 §4.5）→ INSERT CallLog
     INSERT 增补：PlayTerminalId = Screen 模式 ? 目标屏 Uid : null
⑤ 释放锁 → skipReason==NULL 入队：
     VoiceJob + Output("Screen"|"Master") + TargetTerminalId(目标屏 Uid，Master 模式 null)
⑥ 200 响应                               契约向后兼容，尾部加 2 字段（下）
```

**目标屏派生（唯一实现 `ResolveVoiceTarget(store, initiatorTerminalId)`，纯函数进单测）**

```
若 store.VoiceOutput == Master → { Output=Master, Target=null }
否则（Screen）：
  cand = store.VoiceTerminalId ?? initiatorTerminalId（发起屏 Uid，自动叫号时可空）
  cand == null                                  → Target=null,  Invalid
  snapshot 中无此屏 / 屏 IsEnabled=false        → Target=null,  Invalid（SkipReason=VoiceTargetInvalid）
  否则                                          → Target=cand（是否出声看它的 EnableVoice，§4.5）
```

**`POST /api/Terminal/{terminalId}/Call` 响应（尾部 +2，缺省值保证旧解析兼容）**

```jsonc
{
  "ErrorCode": "OK",
  "Uid": "c0a1...",
  "CalledAt": "2026-12-29T12:00:00+08:00",
  "RenderedText": "A05桌，菜品已好",
  "Lang": "zh-CN",
  "TemplateKind": "Call",
  "SpeakResult": "Skipped",
  "CooldownSeconds": 30,
  "CooldownRemainingSeconds": 0,
  "Ignored": false,
  "VoiceOutput": "Screen",              // 新增："Screen" | "Master"
  "PlayTerminalId": "3f0a…"             // 新增：Screen 模式 = 目标屏 Uid（即使被 Skipped/VoiceDisabled 也填，便于排查）；Master 模式 / 无目标 = null
}
```

```csharp
public sealed record CallResponse(
    string ErrorCode, Guid? Uid, DateTimeOffset? CalledAt, string? RenderedText, string Lang,
    string TemplateKind, string SpeakResult, int CooldownSeconds, int CooldownRemainingSeconds, bool Ignored,
    string VoiceOutput = "Master",        // 缺省 "Master"：既有构造调用（测试）不传 = 旧行为；服务端显式填 "Screen"/"Master"
    Guid? PlayTerminalId = null);
```

*设计注*：`CallResponse` 新字段默认值取 `"Master"`（不是 `"Screen"`）——这样既有 `new CallResponse(...)` 的测试/构造调用语义保持「无落点信息 = 旧行为」，只有服务端显式填 `Screen` 时才表示屏端模式。冷却命中（`CALL_COOLDOWN`）响应同样带 `VoiceOutput`，`PlayTerminalId=null`。

### 4.4 自动叫号（`TryAutoAllExpoAsync`）

| 项 | 口径 |
|---|---|
| 触发条件 / 锁 / 冷却 | **全部不变**（`EnableWorkflowState` ∧ `CallAutoOnAllExpo` ∧ 本次推进 ∧ 该卡有效行全 ∈ {Expo, Done}；与手动共用 64 条带桌锁与同一冷却；渲染在锁外） |
| 落点 | `ResolveVoiceTarget(store, terminalId)`：`VoiceTerminalId` 已配 → 它；未配 → 最后推进屏（`terminalId`）；`terminalId=null` 且未配 → `Skipped/VoiceTargetInvalid` |
| 语言 | `StoreConfig.DefaultLang`（不变）；`CallLog.Lang = DefaultLang` |
| 开关 | **`Screen` 模式：看目标屏 `EnableVoice`**（不看发起屏）；`Master` 模式：不看任何屏（旧口径 Q3 保留） |
| `CallRepeatCount` | `Screen` 模式：目标屏的（缺省 1）；`Master` 模式：最后推进屏的（缺省 1，既有行为） |
| `CallLog` | `TerminalId` = 最后推进屏（归属不变）；`PlayTerminalId` = 目标屏（`Screen`）或 `null`（`Master`） |
| 钩子异常 | 全 catch 只记 Warning，绝不影响划单返回（不变） |

### 4.5 跳过原因与优先级（`CallService.ResolveSkipReason` 新表；**顺序即优先级**）

| 顺序 | 条件 | `SpeakResult` | `SkipReason` | `PlayTerminalId` 列 | 是否派发 |
|:-:|---|---|---|---|:-:|
| 1 | 模板解析为空（L5）或 `Body=""` | `Skipped` | `TemplateEmpty` | `null` | 否 |
| 2 | 静音时段命中（`QuietHours.IsQuietAt(CallQuietHours, now)`，非法串整串忽略 + Warning） | `Skipped` | `QuietHours` | `null` | 否 |
| 3 | `VoiceOutput=Screen` ∧ 目标屏解析失败（`VoiceTerminalId` 指向不存在/已软删/停用屏；或 发起屏=null 且未配 `VoiceTerminalId`） | `Skipped` | **`VoiceTargetInvalid`**（新） | `null` | 否 |
| 4 | ① `VoiceOutput=Screen` ∧ 目标屏 `EnableVoice=false`；或 ② `VoiceOutput=Master` ∧ 手动 ∧ 发起屏 `EnableVoice=false` | `Skipped` | `VoiceDisabled` | Screen：目标屏 Uid；Master：`null` | 否 |
| 5 | `TtsProvider` 取不到可派发实现（`Console`/`Http`/`CustomWebhook`/未识别）**或** `Screen` 模式下该实现不是 `ITtsSynthesizer` | `Skipped` | `NoTts` | Screen：目标屏 Uid；Master：`null` | 否 |
| 6 | 否则 | `Skipped`（待播，`SkipReason=NULL`） | `NULL` | Screen：目标屏 Uid；Master：`null` | **是** |

> 说明：`VoiceTargetInvalid` 排在 `VoiceDisabled` 之前（无目标屏就无所谓静音）；`TemplateEmpty` 仍在最前；`QuietHours` 仍在落点判定前（静音时段不看哪块屏，全店静音）。既有 B27（空模板优先于静音）仍成立。

### 4.6 派发（`VoiceJob` 扩展 + `VoiceDispatchService` 的 Screen 分支）

**`VoiceJob` 扩展（位置记录尾部加可选参数）**

```csharp
public sealed record VoiceJob(
    Guid CallLogUid, string Text, string Lang, int Volume, int Rate, string? OutputDevice,
    int RepeatCount, string ProviderName,
    string Output = "Master",          // 新增："Screen" | "Master"
    Guid? TargetTerminalId = null);    // 新增：Screen 模式必填（目标屏 Uid）
```

**`VoiceDispatchService`（仍单消费者 → 合成/播报天然串行，不会两段 SAPI 抢资源）**

```
foreach job in _queue.ReadAllAsync(stoppingToken):
  if job.Output == "Master":
      既有路径不变（provider.SpeakAsync × Repeat → 条件 UPDATE Success/Failed）
  else:  // Screen
      S1 provider = _registry.Find(job.ProviderName)
         provider is not ITtsSynthesizer → 条件 UPDATE Failed + ErrorMessage="NoTts"（防御分支；正常被 §4.5 第5档挡住）
      S2 using cts = CreateLinkedTokenSource(stoppingToken); cts.CancelAfter(SpeakTimeout)
         try    { audio = await synth.SynthesizeAsync(new TtsRequest(job.Text, job.Lang, Volume: 0 /*S3 不参与*/, job.Rate, OutputDevice: null, job.CallLogUid), cts.Token); }
         catch OperationCanceledException when cts.IsCancellationRequested → 条件 UPDATE Failed + "Timeout"; continue
         catch Exception ex → 条件 UPDATE Failed + FirstLine(ex.Message); continue
      S3 audio.Bytes.Length > AudioCacheMaxBytes → 条件 UPDATE Failed + "AudioTooLarge"; continue（不缓存、不推）
      S4 entry = _audioCache.Add(job.CallLogUid, target=job.TargetTerminalId!.Value, audio, expiresAt: now + AudioTtlSeconds)
      S5 if !_presence.IsOnline(target) → 条件 UPDATE Failed + "ScreenOffline"; continue（不推）
      S6 try { await _hub.Clients.Group(KdsHub.GroupFor(target)).SendAsync("VoicePlay", dto, stoppingToken); }
         catch Exception ex { 条件 UPDATE Failed + "ScreenPushFailed"; log Warning; continue; }
      S7 _ackTracker.Register(job.CallLogUid, target, deadline: now + AckTimeout(job.RepeatCount, audio.DurationMs))
         （不 await 回执；本 job 处理完毕）
  同时一个 1 s 周期扫描（同一 BackgroundService 内第二个 Task 或 PeriodicTimer）：
      foreach (expired in _ackTracker.Expire(now)) → 条件 UPDATE Failed + "ScreenAckTimeout"（WHERE 条件同下）
```

**条件 UPDATE（唯一终值写法，与既有实现同 SQL 形状）**

```sql
UPDATE CallLog SET SpeakResult = @Result, ErrorMessage = @Error
WHERE Uid = @Uid AND SpeakResult = 'Skipped' AND SkipReason IS NULL
```

（EF 写路径 `ExecuteUpdateAsync` 对该过滤条件；`@Result ∈ {Success, Failed}`；`@Error` = 失败码，截断 200；静音/无 TTS/空模板等 `SkipReason 非空` 的行永不被覆盖。`TtsProvider` 列在 INSERT 时已填，无需回填。）

**回执超时公式**

```
AckTimeoutSeconds = min(120, max(Kds:Voice:ScreenAckTimeoutSeconds(默认 15),
                                 RepeatCount × (ceil(DurationMs / 1000.0) + 5)))
```
例：`DurationMs=3183`、`RepeatCount=2` → `max(15, 2×9=18)` = 18 s。`DurationMs=0`（解析失败）→ 保底 `15 × RepeatCount`（上限 120）。

**`VoiceAudioCache`（new，singleton，内存，无 DB 无磁盘）**

| 项 | 口径 |
|---|---|
| 键 | `CallLogUid`（一次叫号一份音频；`VoicePlay` 与拉取/回执共用这一个 id，无独立 `PlayId`） |
| 条目 | `(CallLogUid, TerminalId, Bytes, ContentType, DurationMs, CreatedAt, ExpireAt)` |
| 容量 | 条数 ≤ `Kds:Voice:AudioCacheMaxEntries`（默认 16）**且** 字节 ≤ `Kds:Voice:AudioCacheMaxBytes`（默认 16 MB = 16777216）；超限先清过期，再按 `ExpireAt` 最早逐出（FIFO） |
| TTL | `Kds:Voice:AudioTtlSeconds`（默认 60 s）；`VoicePlay.ExpireAt = CreatedAt + TTL` |
| 单条上限 | `Bytes.Length > AudioCacheMaxBytes` → 拒缓存，`Failed` + `AudioTooLarge`（防 500 字长模板把内存打满） |
| 取用 | `TryGet(callLogUid, terminalId)`：命中且 `entry.TerminalId == terminalId` 且 `now < ExpireAt` → 返回；否则 `null`（端点 404）。**不消费式删除**（TTL 内可重复拉，幂等） |

**`VoiceAckTracker`（new，singleton，内存）**

| 方法 | 行为 |
|---|---|
| `Register(callLogUid, terminalId, deadline)` | 登记待回执（同键重复登记 = 覆盖，不双写） |
| `TryComplete(callLogUid, terminalId, out entry)` | 命中且 `entry.TerminalId == terminalId` → 移除并返回 true；否则 false（超时/已终值/别屏/未知） |
| `Expire(now)` | 返回 `deadline <= now` 的条目并移除 |
| 单测 | 注入可控时钟（`TimeProvider`），验证超时判定与并发 `TryComplete` 单次命中 |

### 4.7 Hub 推送契约：**`VoicePlay`**（Master → 终端，PRD 08 §10.5 新增第 12 个方法）

- 只推目标屏组 `terminal:{target:uid:N}`（复用 `KdsHub.GroupFor`）；**不广播**其它屏；不新增 `Hub` 客户端→服务端方法（回执走 HTTP）。
- 载荷（PascalCase，JSON）：

```jsonc
// Hub 方法 "VoicePlay"（Master → 终端）
{
  "CallLogUid": "c0a1e2f3-0000-0000-0000-000000000001",
  "Text": "A05桌，菜品已好",                                  // 调试/无障碍/静音时页面可展示；播放以音频为准
  "Lang": "zh-CN",
  "AudioUrl": "/api/Terminal/3f0a…/Voice/Audio/c0a1e2f3-0000-0000-0000-000000000001",
  "ContentType": "audio/wav",
  "DurationMs": 3183,
  "Volume": 100,                                              // 0~100（= StoreConfig.TtsVolume，夹紧后下发）
  "RepeatCount": 2,                                           // 1~5（= 目标屏 CallRepeatCount，夹紧后下发）
  "ExpireAt": "2026-12-29T12:01:00+08:00",                    // Master 时钟；过期后拉取 404
  "ConflictPolicy": "Queue"                                   // v7.18 新增：本屏冲突策略 "Queue" | "Preempt"（= 目标屏 VoiceConflictPolicy 归一化值；缺省/其它值屏端按 Queue；设计 voice-playback-conflict-policy §4.3）
}
```

```csharp
public sealed record VoicePlayDto(
    Guid CallLogUid, string Text, string Lang, string AudioUrl, string ContentType,
    int DurationMs, int Volume, int RepeatCount, DateTimeOffset ExpireAt,
    string ConflictPolicy = "Queue");   // v7.18 新增：Queue | Preempt（屏端判定依据；见 voice-playback-conflict-policy §4.3）
```

- 屏端**可忽略 `ExpireAt` 直接拉取**（以拉取 404 为准）；`AudioUrl` 为站内绝对路径（页面与 Master 同源）。
- **不新增「播报取消」**：本方案没有「撤回已播语音」（冷却命中不写行不推送；无法撤回已出门的声音）。

### 4.8 终端端点：`GET /api/Terminal/{terminalId:guid}/Voice/Audio/{callLogUid:guid}`

- 鉴权链（与 `PUT …/CardRows` 同口径）：快照无终端 → 401 `UNAUTHORIZED` `Reason=TerminalNotFound`；停用 → 403 `TERMINAL_DISABLED`；终端配了 `DeviceKey` 且请求头 `X-Kds-DeviceKey` 缺失/不等 → 401 `UNAUTHORIZED` `Reason=DeviceKeyMismatch`（未配置 `DeviceKey` 放行）。头值不落日志。
- 命中：`200 OK`，**响应体是二进制（不走 JSON 信封）**：`Content-Type: {entry.ContentType}`（`audio/wav`）、`Content-Length: {len}`、`Cache-Control: no-store`。
- 未命中（未知 / TTL 过期 / 被逐出 / 条目 `TerminalId` ≠ 路径 `terminalId`）→ **404 `VOICE_AUDIO_NOT_FOUND`**（失败信封 JSON `{ErrorCode:"VOICE_AUDIO_NOT_FOUND", ErrorMessage:"…"}`；别屏的音频与不存在同样 404，不泄露）。
- 实现落点：`Kds.Api/Endpoints/VoiceEndpoints.cs` 注册 + `Kds.Api/Services/VoiceAudioService`（或直接端点在 `VoiceEndpoints` 内调 `VoiceAudioCache`）；DI 注册 `VoiceAudioCache` 单例。

### 4.9 终端端点：`POST /api/Terminal/{terminalId:guid}/Voice/Ack`

```jsonc
// 请求（X-Kds-DeviceKey: 同 §4.8；Content-Type: application/json）
{ "CallLogUid": "c0a1e2f3-0000-0000-0000-000000000001",
  "Result": "Played",        // "Played" | "Failed"
  "Error": null }            // 可选；Result=Failed 且缺省 → 落 ErrorMessage="PlayFailed"；长度 ≤200

// 200 OK（重复/迟到/未知也 200，幂等）
{ "ErrorCode": "OK", "Accepted": true }
```

| 情形 | 结果 |
|---|---|
| 鉴权失败（同 §4.8 链） | 401 `UNAUTHORIZED` `TerminalNotFound` / 403 `TERMINAL_DISABLED` / 401 `UNAUTHORIZED` `DeviceKeyMismatch` |
| `CallLogUid` 缺省/空 | 400 `VALIDATION_FAILED` `Reason=MissingCallLogUid` |
| `Result` 非 `Played`/`Failed` | 400 `VALIDATION_FAILED` `Reason=InvalidAckResult` |
| `Error` 长度 > 200 | 400 `VALIDATION_FAILED` `Reason=AckErrorTooLong` |
| pending 命中且 `TerminalId` 一致、`Result=Played` | 条件 UPDATE `SpeakResult='Success', ErrorMessage=NULL` → 200 `Accepted=true` |
| pending 命中且 `Result=Failed` | 条件 UPDATE `SpeakResult='Failed', ErrorMessage=Error ?? "PlayFailed"`（截断 200）→ 200 `Accepted=true` |
| 无 pending（已超时/已终值/未知 id/别屏 id） | **不写库**，200 `Accepted=false`（幂等；迟到的 `Played` 不改已 `Failed/ScreenAckTimeout` 的行） |

- 不写任何新表、不写 `OperationLog`、不占冷却（冷却早在 `/Call` 时占过）。
- 实现落点：`VoiceEndpoints.cs` + `CallService.AckVoiceAsync(terminalId, request, deviceKeyHeader, ct)`（或独立 `VoiceAckService`；需注入 `VoiceAckTracker` + `db`）。
- **失败码值域（`CallLog.ErrorMessage`，屏幕侧上报，写死）**：`AudioNotFound`（拉取 404）、`AudioFetchFailed`（网络/其它非 200）、`AutoplayBlocked`（`play()` 被策略拒）、`PlayError`（解码/播放 `error` 事件）、`PlayQueueFull`（本地队列满）、`PlayFailed`（屏上 Failed 未给 Error 的缺省）；Master 侧产生：`ScreenOffline`、`ScreenPushFailed`、`ScreenAckTimeout`、`AudioTooLarge`、`NoTts`（防御）、`Timeout`、`TtsVoiceUnavailable:{lang}`、`PlatformNotSupported`、异常首行。

### 4.10 屏配置端点 `GET /api/Terminal/{terminalId}/Config` 与 `ConfigChanged`（全部尾部追加）

`TerminalConfigResponse` 尾部加 **7 个**可选参数（默认值 = 现状语义，既有构造调用不破；第 7 个 `VoiceConflictPolicy` 为 v7.18 新增，见 `voice-playback-conflict-policy.md` §4.4）：

```csharp
public sealed record TerminalConfigResponse(
    string ErrorCode, Guid TerminalId, int ConfigVersion, bool IsEnabled,
    bool EnableScreenWindowControls, int CardRows, bool EnableOperate = false,
    string SoldOutMode = "PosConfirm", bool SupportsUnableToCook = true, bool SupportsSoldOut = true,
    bool EnableCall = true,            // 新增：本屏【叫号】按钮与 /Call 端点开关（页面据此渲染按钮）
    bool EnableVoice = true,           // 新增：本屏作为播报落点是否出声（静音指示）
    string CurrentLang = "zh-CN",      // 新增：本屏当前语言（页面文案语言）
    int CallRepeatCount = 1,           // 新增：本屏作为播报落点的重复次数（仅展示/排查；实际值随 VoicePlay 下发）
    string VoiceOutput = "Screen",     // 新增：门店播报落点模式（界面提示用；页面不据此决定播不播）
    Guid? VoiceTerminalId = null,      // 新增：指定播报屏（= 本屏 Uid 或 null 时表示「本屏可能是落点」，仅供提示）
    string VoiceConflictPolicy = "Queue"); // v7.18 新增：本屏冲突策略归一化值（Queue / Preempt；回显/排查，屏端不作播放判定）
```

`ConfigChangedDto` 尾部加 **4 个**可选参数（`AdminCommandService.PushConfigChangedAsync` 一并传；第 4 个 `VoiceConflictPolicy` 为 v7.18 新增）：

```csharp
public sealed record ConfigChangedDto(
    Guid TerminalId, int ConfigVersion, bool EnableScreenWindowControls, int CardRows,
    bool EnableVoice = true, bool EnableCall = true, int CallRepeatCount = 1,
    string VoiceConflictPolicy = "Queue");   // v7.18 新增（屏级列，变化推本屏）
```

- 读路径不变：`GET …/Config` 走 `MasterSnapshot`（0 查库）。
- **`VoiceOutput`/`VoiceTerminalId` 变更不推 `ConfigChanged`、不递增任何终端 `ConfigVersion`**（门店级配置，屏不消费；叫号落点由 Master 在 `/Call` 时用快照判定）。屏端要读到新值只需下次拉 `/Config`（或页面刷新）。

### 4.11 管理端端点（2 个窄写，均 `.RequireAdminPermission(AdminPermission.ConfigEdit)`）

**① `PUT /api/Admin/terminals/{uid:guid}/Voice`** —— 只改该屏「本屏语音」相关列（`EnableVoice` 必有、`CallRepeatCount` 可选、v7.18 + `VoiceConflictPolicy` 可选），对齐 `WindowControls`/`CardRows` 先例（值变化才写库 + `ConfigVersion+1` → `ReloadProjectionAsync` → 只推该终端 `ConfigChanged`；同值幂等不写/不推）。

```jsonc
// 请求
{ "EnableVoice": true,          // 必填；null/缺失 → 400 VALIDATION_FAILED Reason=EnableVoiceRequired
  "CallRepeatCount": 2,         // 可选；缺省/null = 不改；给值必须 1..5，否则 400 Reason=CallRepeatCountOutOfRange
  "VoiceConflictPolicy": "Preempt" } // v7.18 可选；缺省/null = 不改；给值必须 Queue|Preempt（去空白/忽略大小写），否则 400 Reason=InvalidVoiceConflictPolicy（见 voice-playback-conflict-policy §4.5）

// 200 OK（AdminWriteResponse<AdminTerminalDto>，与 WindowControls 同形：Item 为刷新后的终端条目）
{ "ErrorCode": "OK", "Item": { "Uid": "3f0a…", "TerminalCode": "EXP-01", "…": "…",
  "EnableVoice": true, "EnableCall": true, "CallRepeatCount": 2, "VoiceConflictPolicy": "Preempt" } }
```

- `AdminTerminalDto` 尾部加 **4 个**可选参数：`bool EnableVoice = true, bool EnableCall = true, int CallRepeatCount = 1, string VoiceConflictPolicy = "Queue"`（v7.18 +1；`AdminQueryService.GetTerminals` 从快照填；0 查库）。
- 校验顺序（v7.18 写死）：① `EnableVoiceRequired` ② `CallRepeatCountOutOfRange` ③ **`InvalidVoiceConflictPolicy`**（新增 Reason）④ `TerminalNotFound:{uid}`；三值幂等比较（同值不写/不递增/不重载/不推送）；变化写列 + `ConfigVersion + 1` + `UpdatedAt`/`UpdatedBy` → `ReloadProjectionAsync` → 只推本终端 `ConfigChanged` → 返回刷新后的 `AdminTerminalDto`；不写 `OperationLog`。
- `PUT /api/Admin/terminals/{uid}`（整块覆盖）**不改请求字段、不碰这三列**（`UpdateTerminalAsync` 只写既有列）。
- 未知/软删终端 → 400 `VALIDATION_FAILED` `Reason=TerminalNotFound:{uid}`（与 WindowControls 同口径）。

**② `PUT /api/Admin/StoreConfig/Voice`** —— 只改门店级 `VoiceOutput` / `VoiceTerminalId`（两列）。

```jsonc
// 请求
{ "VoiceOutput": "Screen",                  // 必填；"Screen" | "Master"（大小写不敏感），其它 → 400 Reason=InvalidVoiceOutput
  "VoiceTerminalId": "3f0a…" }              // 可空；null = 清除（跟随发起屏）；非空必须是存在且未软删的终端，否则 400 Reason=VoiceTerminalNotFound

// 200 OK
{ "ErrorCode": "OK", "Item": { "VoiceOutput": "Screen", "VoiceTerminalId": "3f0a…" } }
```

- 解析：`VoiceOutput` 归一化为 `Screen`/`Master`；`VoiceTerminalId` 按 `TerminalConfigs`（`!IsDeleted`）校验存在性（**允许**指向 `IsEnabled=false` 的屏 → 不拒绝，自检 Warn `VOICE_TERMINAL_DISABLED`；`EnableVoice=false` 的屏同理 Warn `VOICE_TERMINAL_MUTED`）。
- 写库：`StoreConfig` 首行更新两列（无行 → 400 `VALIDATION_FAILED` `Reason=StoreConfigNotFound`）；同值幂等（不写库、不重载，200 原值）；值变化 → `ReloadProjectionAsync`（刷新 `MasterSnapshot.Store`）→ **不推 `ConfigChanged`**。`UpdatedAt/UpdatedBy` 按既有 StoreConfig 更新口径写（`UpdatedBy` 取管理端登录账号，取不到填 `"Admin"`）。
- 不写 `OperationLog`（与 `WindowControls`/`CardRows` 一致；如需审计归 PM 另议，§12 Q7）。

### 4.12 屏端页面契约（`app.html`，WPF+WebView2 与 BS 共用同一份）

```
布局/组件：VoicePlayer（无 UI，纯逻辑）+ 一次性提示条（#voiceUnlock，仅未解锁时显示）
```

| 项 | 规格 |
|---|---|
| 订阅 | SignalR 连接（既有 `/hub/KdsHub?terminalId=&lang=&deviceKey=`）注册 `VoicePlay` 处理器；**断线重连后不补播**（不在重连回调里重放任何历史 `VoicePlay`） |
| 去重 | `seenCallLogUids`（FIFO 集合，容量 32）：命中 → 忽略（不播、不 Ack）；**重推同一条不得抢占自己**（v7.18，`seen` 判定在最前，先于策略分派） |
| 排队 / 抢占 | **按每条 `VoicePlay` 自带的 `ConflictPolicy` 分派**（v7.18，详见 `voice-playback-conflict-policy.md` §4.6）：`Queue`（默认，含缺省/无法识别）= 单通道 FIFO 队列（容量 4），入队前若队列满 → 立即 `POST Voice/Ack {CallLogUid, Result:"Failed", Error:"PlayQueueFull"}` 并丢弃该条；`Preempt` = 停当前（含第 N 次循环中 / `fetch` 在途；`Ack Failed/Preempted`）→ 清空排队（逐条 `Ack Failed/Preempted`）→ 立即起播新条（**无容量判定、不产生 `PlayQueueFull`**） |
| 播放 1 条 | ① `fetch(AudioUrl, { headers: deviceKey ? { "X-Kds-DeviceKey": deviceKey } : {} })`；非 200 → `Ack Failed`（404=`AudioNotFound`，其它=`AudioFetchFailed`）并继续下一条；② `blob = await res.blob()` → `objectUrl = URL.createObjectURL(blob)` → `audio = new Audio(objectUrl); audio.volume = clamp(Volume,0,100)/100;`；③ 顺序播 `RepeatCount` 次（`ended` 再设 `currentTime=0` 重播；`RepeatCount` 次都完成才算成功）；④ 全成功 → `Ack Played`；`audio.onerror`/`play()` reject → `Ack Failed`（`NotAllowedError`→`AutoplayBlocked`，其余→`PlayError`）；⑤ 结束后 `URL.revokeObjectURL` |
| 串行 | 同一时刻只播一条（队列消费单并发）→ 不叠音 |
| 解锁（BS 终端） | 页面初始化：尝试 `play()` 任一静音短声/或在第一次 `VoicePlay` 被 `NotAllowedError` 拒绝时 → `unlocked=false` → 显示底部提示条 `scr.voice.tapToEnable`（点击任意处）；用户任意点击 → 播一段 0 音量/极短 blob 以取得手势许可 → `unlocked=true` → 隐藏条。**被 `AutoplayBlocked` 拒绝的那一条不重播**（不补播） |
| 解锁（WPF 壳） | 壳侧放行（§4.13）→ 正常不出现提示条；若仍被拒（如 WebView2 版本差异）走同一解锁逻辑 |
| 提示/可观测 | `EnableVoice=false` 时页面可显示小标记 `scr.voice.muted`（可选）；不影响收 `VoicePlay`（Master 不会推给静音屏，见 §4.5 第 4 档） |
| 静音/隐藏时的文字 | 页面收到 `VoicePlay` 时可在 toast 显示 `Text`（可选，不影响播放逻辑） |
| Ack 重试 | `POST Voice/Ack` 网络失败 → 重试 1 次（间隔 1 s）；仍失败放弃（Master 侧超时兜底 `ScreenAckTimeout`）；Ack 不阻塞下一条播放 |
| 不做 | `localStorage` 不存任何语音配置（06 §5.1 铁律沿用：只存 deviceId/demo 草稿既有项）；不调 `speechSynthesis` |

### 4.13 `Kds.App` 壳（WPF+WebView2）

- `src/Kds.App/Views/ScreenWindow.xaml.cs` 两处 `CoreWebView2Environment.CreateAsync(null, _userDataFolder, new CoreWebView2EnvironmentOptions())`（约 L220、L691）→ 传 `new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required")`（或对象初始化 `AdditionalBrowserArguments = "--autoplay-policy=no-user-gesture-required"`，按 WebView2 SDK 实际构造函数签名二选一）。
- `AdminWindow` 不加该参数（管理端不需要自动播放）。
- 其余壳行为不变（`ScreenUrl` 仍是 `{ServerBaseUrl}/app.html`；`WebMessage` 命令不新增）。

### 4.14 自检（`VoiceSelfCheckService` / `GET /api/Admin/Voice/SelfCheck` / 并入统一健康检查 `Voice` 类）

`VoiceSelfCheckResult` 尾部加 3 个可选字段：

```csharp
public sealed record VoiceSelfCheckResult(
    string ActiveProvider, string EffectiveProvider, IReadOnlyList<VoiceInstalledVoice> InstalledVoices,
    IReadOnlyList<VoiceLangCoverage> LangCoverage, bool QuietHoursValid, int CooldownSeconds,
    IReadOnlyList<VoiceSelfCheckItem> Items,
    string VoiceOutput = "Screen",            // 新增
    Guid? VoiceTerminalId = null,             // 新增
    Guid? EffectiveTargetTerminalId = null);  // 新增：当前生效的播报落点（Screen 模式 = VoiceTerminalId；Master 模式 = null）
```

新增条目（每项 `Severity` / `Code` / `Message`；不阻断启动）：

| Severity | Code | 触发条件 |
|---|---|---|
| `Error` | `VOICE_OUTPUT_INVALID` | `StoreConfig.VoiceOutput` 不在 {Screen, Master}（已归一化按 `Screen` 跑） |
| `Warn` | `VOICE_TERMINAL_NOT_FOUND` | `VoiceTerminalId` 非空但快照里无此屏 / 已软删 |
| `Warn` | `VOICE_TERMINAL_DISABLED` | 指向的屏 `IsEnabled=false` |
| `Warn` | `VOICE_TERMINAL_MUTED` | 指向的屏 `EnableVoice=false`（Screen 模式下所有叫号会 `VoiceDisabled`） |
| `Info` | `VOICE_TERMINAL_OFFLINE` | 指向的屏当前 `presence.IsOnline == false`（运行态提示） |
| `Warn` | `VOICE_SYNTH_NOT_SUPPORTED:{name}` | `VoiceOutput=Screen` ∧ `TtsProvider` 已注册但实现 `ITtsSynthesizer` 的没有（如将来 `TtsProvider=Console` 已在既有规则里 `EffectiveProvider=None`，不重复告警） |

- 既有条目（`TtsVoiceUnavailable:{lang}`、`TTS_PROVIDER_NOT_IMPLEMENTED`、`VoiceQuietHoursInvalid`、`CallCooldownZero`）不变。
- 自检响应 additive（尾部 3 字段），既有断言（`ActiveProvider` 等）不动。

### 4.15 新增错误码 / 列级值 / 语言包 key

**HTTP 错误码（只增不改；白名单 `ErrorCodeHttpStatus.Map` 加 `"VOICE_AUDIO_NOT_FOUND" => 404`；`ErrorCode` 枚举加成员 + `ErrorCodeText`）**

| 错误码 | HTTP | 含义 | 处理建议 |
|---|:--:|---|---|
| `VOICE_AUDIO_NOT_FOUND` | 404 | 音频不存在 / 已过期（TTL 60 s）/ 被逐出 / 不属于本屏 | 屏端回执 `Failed/AudioNotFound`；不重试 |

**复用的既有码 + 新 `Reason`**：`VALIDATION_FAILED`(400) `Reason` 新增：`MissingCallLogUid`、`InvalidAckResult`、`AckErrorTooLong`、`EnableVoiceRequired`、`CallRepeatCountOutOfRange`、`InvalidVoiceOutput`、`VoiceTerminalNotFound`、`StoreConfigNotFound`、**`InvalidVoiceConflictPolicy`**（v7.18，`PUT /api/Admin/terminals/{uid}/Voice` 的 `VoiceConflictPolicy` 非法）；`UNAUTHORIZED`(401) 复用 `TerminalNotFound`/`DeviceKeyMismatch`；`TERMINAL_DISABLED`(403) 复用。

**`CallLog.SkipReason` 值域（列级）**：`QuietHours` / `VoiceDisabled` / `TemplateEmpty` / `NoTts` / **`VoiceTargetInvalid`**（新）；`NULL`（且 `Skipped`）= 待播。

**`CallLog.ErrorMessage` 值域（列级，截断 200）**：既有 `TtsVoiceUnavailable:{lang}` / `Timeout` / `ProviderReturnedFalse` / `PlatformNotSupported` / 异常首行；**新增** `ScreenOffline` / `ScreenPushFailed` / `ScreenAckTimeout` / `AudioTooLarge` / `AudioNotFound` / `AudioFetchFailed` / `AutoplayBlocked` / `PlayError` / `PlayQueueFull` / `PlayFailed` / **`Preempted`**（v7.18：屏端在播被抢占 / 排队被清空，与 `Failed` 组合；`SpeakResult` 值域仍三值不变，见 `voice-playback-conflict-policy.md` C2/D4）。

**语言包 key（三语同步，由语言包卡核账；zh-CN 基准值）**

| Key | zh-CN | 用途 |
|---|---|---|
| `scr.voice.tapToEnable` | `点击任意处开启语音播报` | BS 终端解锁提示条 |
| `scr.voice.muted` | `本屏静音` | 屏端静音标记（可选） |
| `adm.term.voiceEnable` | `本屏语音播报` | B-08 终端卡片/抽屉开关 |
| `adm.term.callRepeat` | `重复播报次数` | 同上（1~5） |
| `adm.voice.output` | `播报落点` | 门店设置页 |
| `adm.voice.output.Screen` | `作业屏本地播放` | 下拉项（默认） |
| `adm.voice.output.Master` | `主机音箱播报` | 下拉项（兼容） |
| `adm.voice.terminal` | `指定播报屏` | 门店设置页 |
| `adm.voice.terminal.follow` | `跟随发起屏` | 下拉项（= null） |
| `adm.voice.err.invalidOutput` | `播报落点取值非法` | `InvalidVoiceOutput` 提示 |
| `adm.voice.err.terminalNotFound` | `指定的播报屏不存在` | `VoiceTerminalNotFound` 提示 |
| `adm.voice.err.enableVoiceRequired` | `请指定本屏语音开关` | `EnableVoiceRequired` |
| `adm.voice.conflict` | `播报冲突策略` | v7.18：终端卡/抽屉下拉标签（+ aria-label，见 `voice-playback-conflict-policy.md` §4.8） |
| `adm.voice.conflict.Queue` | `排队播放` | v7.18：下拉项（默认） |
| `adm.voice.conflict.Preempt` | `抢占打断` | v7.18：下拉项 |
| `adm.voice.err.invalidConflictPolicy` | `冲突策略取值非法` | v7.18：`InvalidVoiceConflictPolicy` 的 Reason → 业务文案映射 |

**主机级配置（`Kds:Voice` 节，`appsettings.json` 追加；不加列）**

| 键 | 默认 | 语义 |
|---|---|---|
| `AudioTtlSeconds` | `60` | 音频内存缓存 TTL（秒），也是 `VoicePlay.ExpireAt - CreatedAt` |
| `AudioCacheMaxEntries` | `16` | 缓存最大条数（≥1 生效） |
| `AudioCacheMaxBytes` | `16777216` | 缓存最大字节（16 MB；单条超限拒缓存） |
| `ScreenAckTimeoutSeconds` | `15` | 回执超时下限（秒），参与 §4.6 公式（结果夹紧 ≤120） |

（既有 `SpeakTimeoutSeconds=10` / `QueueCapacity=64` / `OutputDevice` 不变；`VoiceOptions` 尾部加这 4 个属性 + `FromConfiguration` 读。）

---

## 5. 开关与配置语义表（StoreConfig vs TerminalConfig）

### 5.1 `StoreConfig`（门店级，整店一套；`Get/Put` 读快照 / 窄写端点）

| 字段 | 类型 | 默认 | 本方案变更 | `Screen` 模式语义 | `Master` 模式语义 |
|---|---|---|:--:|---|---|
| `VoiceOutput` | nvarchar(16) | `Screen` | **新增** | 播报落点在目标作业屏本地播放 | 播报落点在 Master 进程本机音箱（旧行为） |
| `VoiceTerminalId` | Guid? | `NULL` | **新增** | 指定播报屏（所有叫号固定落此屏）；`NULL` = 跟随发起屏（手动=发起屏，自动=最后推进屏） | 忽略（即使有值也不生效） |
| `TtsProvider` | nvarchar(32) | `Console` | 不变 | Master 用它在**合成音频**（须是已注册且实现 `ITtsSynthesizer` 的实现；`Console`/未实现 → `NoTts`） | Master 用它在**本机出声**（既有） |
| `TtsVolume` | int | `100` | 不变（语义细化） | 下发给目标屏当**播放器音量**（`audio.volume = clamp/100`）；**不参与合成** | 传给 `TtsRequest.Volume`（SAPI 输出设备音量） |
| `TtsRate` | int | `0` | 不变 | 传给合成器（SAPI `Rate`，夹紧 -10~10） | 同左 |
| `CallCooldownSeconds` | int | `30` | 不变 | 同桌冷却（按 `TableId`，任意 TriggerSource/任意 SpeakResult 计入；命中不写行不推播） | 同左 |
| `CallQuietHours` | nvarchar(50) | `NULL` | 不变 | 全店静音时段（`[start,end)`，非法整串忽略 + 自检 Error） | 同左 |
| `CallAutoOnAllExpo` | 0/1 | `0` | 不变 | 整桌全部到 Expo 自动叫号（触发点/判定不变；落点按 §4.4） | 同左 |
| `DefaultLang` | nvarchar(16) | `zh-CN` | 不变 | 自动叫号播报语言 + 模板回退第二级 | 同左 |

### 5.2 `TerminalConfig`（屏级）

| 字段 | 类型 | 默认 | 本方案变更 | 说明 |
|---|---|---|:--:|---|
| `EnableVoice` | 0/1 | `1` | **语义改写（Screen）** | `Screen`：**本屏作为播报落点是否出声**（本屏静音开关）；`Master`：旧义「本屏发起的叫号是否出声」。写入口 = `PUT /api/Admin/terminals/{uid}/Voice` |
| `EnableCall` | 0/1 | `1` | 不变 | 本屏【叫号】按钮与 `/Call` 端点开关（`false` → 按钮不渲染 + 403 `EnableCallDisabled`）。**只影响「能不能在这块屏点叫号」，不影响「这块屏能不能当播报屏」**（`EnableCall=false, EnableVoice=true` 的屏可以只播不收） |
| `CurrentLang` | nvarchar(16) | `zh-CN` | 不变 | 本屏界面语言 + **手动叫号的播报语言（= 发起屏的）**；目标屏 `CurrentLang` 不影响播报语言 |
| `CallRepeatCount` | int | `1` | **语义改写（Screen）** | `Screen`：本屏作为播报落点时的重复次数（1~5，夹紧）；`Master`：本屏发起的叫号重复次数（旧义） |
| `SndCall` / `SndNewOrder` / `SndFire` / `SndRemind` / `SndBumpSuccess` | 0/1 | — | 不变 | 本屏本地按键/事件提示音（页面自理，不进 `CallLog`，与 `VoicePlay` 无耦合） |
| `Station.EnableVoice`（另一张表） | 0/1 | `1` | 不变 | 档口级语音开关，**V1 叫号链路不读**（口径写死，防误接） |

### 5.3 粒度决策（回答「是否可终端覆盖 / 是否允许某屏静音」）

| 问题 | 结论 |
|---|---|
| `TtsProvider` 可终端覆盖？ | **否**（整店一套；屏端只播放字节，不选引擎） |
| `TtsVolume` 可终端覆盖？ | **否**（整店一套；V1 不做屏级音量，§12 Q6 留后续 additive 列） |
| `TtsRate` 可终端覆盖？ | **否**（合成在 Master，整店一套） |
| 允许某屏静音？ | **是**：`TerminalConfig.EnableVoice=false`（该屏作落点时不播，记 `Skipped/VoiceDisabled`，不推 `VoicePlay`，不跳到别的屏） |
| 广播到所有屏？ | **否**（单播点不变量；要换落点用 `VoiceTerminalId`，不要在配置里表达「多块屏同时播」） |

---

## 6. 防重复播报规则

| # | 规则 | 落点 |
|:-:|---|---|
| **R1** | **单播点不变量**：一次叫号（1 行 `CallLog`）的播报点集合大小 ≤ 1（`Screen` 模式 = 目标屏 1 块；`Master` 模式 = Master 本机 1 处）。不存在「多屏各播一遍」 | §4.3 / §4.4 / §4.5 |
| **R2** | **目标屏派生**（唯一公式）：`VoiceTerminalId`（已配、存在、启用）→ 它；否则 → 发起屏（手动 `CallLog.TerminalId`；自动 `terminalId`）；无有效目标 → `Skipped/VoiceTargetInvalid`（不播、不改投别屏） | `ResolveVoiceTarget` |
| **R3** | **并发与连点**：既有 64 条带桌锁 + `CallCooldownSeconds`（按 `TableId`、任意 TriggerSource / 任意 SpeakResult 计入）；冷却命中 `200 CALL_COOLDOWN` **不写行、不合成、不推播**；两屏同毫秒同桌 → 恰 1 行、恰 1 次推送 | `CallService`（不变） |
| **R4** | **自动叫号与手动共用冷却与锁**（不变）：自动叫号 30 s 内手动点 → `CALL_COOLDOWN`；自动叫号同一卡「全部到达」恰 1 行 | `CallService.TryAutoAllExpoAsync`（不变） |
| **R5** | **同一次叫号只派发一次**：`CallService` 入队 1 次；`VoiceDispatchService` 对该 job 只推 1 次 `VoicePlay`（不重试、不重推）；Master 重启不补播 | §4.6 |
| **R6** | **屏端去重**：`seenCallLogUids`（32）命中即忽略（重连重推/重复投递不二次播、不二次 Ack） | §4.12 |
| **R7** | **屏端串行（不叠音）**：单通道串行，同时只播一条。**v7.18 按消息 `ConflictPolicy` 分双策略**（见 `voice-playback-conflict-policy.md` D3/D6）：`Queue`（默认）= 原 FIFO 队列容量 4，满 → 新条 `Ack Failed/PlayQueueFull` 并丢弃；`Preempt` = 停当前（含循环中 / `fetch` 在途）+ 清空排队（逐条 `Ack Failed/Preempted`）→ 立即起播新条，**无容量上限、不产生 `PlayQueueFull`** | §4.12 / §6 R11–R14 |
| **R8** | **回执幂等**：同一 `CallLogUid` 的首次 `Accepted` 生效（条件 UPDATE `WHERE SpeakResult='Skipped' AND SkipReason IS NULL`），后续/迟到 `Accepted=false` 不改终值；`VoiceAckTracker` 到期扫描只对未终值行生效 | §4.9 / §4.6 |
| **R9** | **重复次数语义**：`CallRepeatCount` = **同一屏同一音频重复 N 次**（1~5），**不是 N 块屏各播一次** | §4.5 C3 |
| **R10** | **不补播**：`ScreenOffline`（推送时不在线）、错过推送、`ScreenAckTimeout`、`AutoplayBlocked`、过期音频（404）一律**不重放不补播**（迟到喊错时点比不喊更糟；与 voice-call §5.4 崩溃语义统一） | §4.6 / §4.9 / §4.12 |
| **R11** | **抢占判定只看新消息 `ConflictPolicy`**（v7.18）：`Preempt` 才停当前 + 清排队；缺省 / `Queue` / 无法识别一律走既有队列路径（不回溯当前配置） | `voice-playback-conflict-policy.md` §4.6.3 / D7 |
| **R12** | **被抢必回执**（v7.18）：每条在播被中断、排队被清空的 `CallLogUid` 必须发 `Ack Failed/Preempted`（`acked` 一次性保证下恰一次）；不得静默丢弃、不得落到 `ScreenAckTimeout` | 同上 §4.6.1 / I4 |
| **R13** | **抢占不绕既有防线**（v7.18）：`seenCallLogUids` 去重在最前（重推不抢自己）；冷却/桌锁/静音/`EnableVoice`/`VoiceTargetInvalid`/离线判定全在 Master 端、抢占不改；抢占不重播不续播、不写新 `CallLog` 行、不动冷却 | 同上 §4.6 / I5 |
| **R14** | **`Preempt` 无容量上限**（v7.18）：`Preempt` 消息清空队列后必然起播，永不 `PlayQueueFull`；容量 4 / `PlayQueueFull` 仅 `Queue` 模式 | 同上 §4.6.3 / D6 |
| **R15** | **同一条至多一次 Ack**（v7.18）：屏端 `acked` 一次性标志；抢占与自然完成/失败互斥（谁先 `voiceAckOnce` 谁生效）；Master 端 `TryComplete` 只接受第一份，迟到一律 `Accepted=false` 不改终值（沿用 R8） | 同上 §4.6.1 / §4.9 |
| **R16** | **配置变更不回溯**（v7.18）：已收到的消息按到达时 `ConflictPolicy` 处理完毕；策略切换只对之后到达的消息生效；不因 `ConfigChanged` 清队列/停播 | 同上 D13 / B24 |
| **R17** | **不叠音不变**（v7.18）：抢占期间也不得两条同时出声（先 `pause` 再起播新条；同一 task 同步停 + 异步起播） | 同上 §4.6 / I2 |

**为什么不选「同屏组只播一次」/「按桌只播一次」**：二者都是「多播点」问题的补丁——「同屏组」要新增播报组概念 + 组内选主（主屏离线谁接管？配置漂移？），「按桌认领」要跨屏租约/抢答（竞态 + 分布式锁，V1 单 Master 前提外的复杂度）。单播点从根上把重复消灭在「谁播」这一层，实现只需 1 个可空列 + 一行派生公式。

---

## 7. 边界用例表（★ = 最容易实现跑偏）

| # | 场景 | 输入 / 前置 | 期望输出 | 合法/非法 | 落点 |
|:-:|---|---|---|---|---|
| **B1** ★ | 多屏 Enabled，未配播报屏，A 屏手动叫号 | 三块屏均 `EnableVoice=true`、`EnableCall=true`；`VoiceTerminalId=null`；`TtsProvider=LocalSapi`；A 屏 `RepeatCount=1` | 仅 A 屏收到 `VoicePlay` 并播 1 遍；B/C 屏 0 条 `VoicePlay`；`CallLog` 1 行：`TerminalId=A`、`PlayTerminalId=A`、`SpeakResult` 由 `Skipped`(待播) → 回执后 `Success` | 合法 | 目标屏派生 |
| **B2** | 配了播报屏，别的屏点叫号 | `VoiceTerminalId=B`；A 屏点【叫号】；B 屏 `EnableCall=false`、`EnableVoice=true` | 仅 B 屏收 `VoicePlay` 并播；`CallLog.TerminalId=A`、`PlayTerminalId=B`；B 的 `EnableCall=false` 不影响它当落点 | 合法 | 目标屏派生 |
| **B3** | 目标屏静音 | 目标屏 `EnableVoice=false`；`LocalSapi` | 不合成不推（屏端 0 条）；`CallLog` `Skipped/VoiceDisabled`、`PlayTerminalId`=目标屏、无 `ErrorMessage`；不跳别屏 | 合法 | §4.5 第 4 档 |
| **B4** ★ | 播报屏无效（配置漂移） | 库里 `VoiceTerminalId` 指向已软删/不存在/停用（`IsEnabled=false`）的屏 | `Skipped/VoiceTargetInvalid`、`PlayTerminalId=null`；自检 `Warn: VOICE_TERMINAL_NOT_FOUND` / `VOICE_TERMINAL_DISABLED`；写端点拒绝不存在屏（400 `VoiceTerminalNotFound`） | 合法（写入非法被拒） | §4.5 第 3 档 / §4.14 |
| **B5** | 自动叫号 + 指定播报屏 | 整桌齐触发 `CallAutoOnAllExpo=1`；`VoiceTerminalId=B`；最后推进屏 = 厨房切配屏 C（`EnableVoice=false`） | 落点 B（C 的 `EnableVoice` 不影响）；`CallLog`：`TriggerSource=AutoAllExpo`、`TemplateKind=AllDone`、`TerminalId=C`、`PlayTerminalId=B`、`Lang=DefaultLang`；B 播 1 遍 | 合法 | §4.4 |
| **B6** | 自动叫号未配播报屏 | `VoiceTerminalId=null`；最后推进屏 C 的 `EnableVoice=false` | `Skipped/VoiceDisabled`（目标屏 = C）；若 `terminalId=null` 且未配 → `Skipped/VoiceTargetInvalid` | 合法 | §4.4 / §4.5 |
| **B7** ★ | 静音时段 | `CallQuietHours="14:00-17:00"`；`now=15:00`；屏在线 | `Skipped/QuietHours`（带 `RenderedText`）；不合成、不推、屏 0 条；仍占冷却；边界 `14:00:00` 静音 / `16:59:59` 静音 / `17:00:00` 不静音；跨夜 `22:00-02:00`；非法串 `14:00~17:00` 整串忽略 + 自检 Error | 合法 | `QuietHours`（不变） |
| **B8** | 冷却命中 | 09:00:00 叫号成功（任意屏）；09:00:09 再点；`CallCooldownSeconds=30` | 200 `CALL_COOLDOWN`、`Ignored=true`、`CooldownRemainingSeconds=21`；不写 `CallLog`、不合成、不推播；屏端按钮按剩余秒倒计时 | 合法 | 冷却（不变） |
| **B9** ★ | 并发两屏同毫秒叫同桌 | 两请求同 `TableId`、同秒并发 | 恰 1 行 `CallLog`、恰 1 次 `VoicePlay`；另一请求 `CALL_COOLDOWN` | 合法 | 桌锁（不变） |
| **B10** ★ | 目标屏离线（无 SignalR 连接） | `presence.IsOnline(target)=false` | 合成后不推；条件 UPDATE `Failed` + `ErrorMessage=ScreenOffline`；无屏端请求；不重试不补播 | 合法 | §4.6 S5 |
| **B11** ★ | 已推后屏断网 / 进程退出 | 推 `VoicePlay` 成功，屏 10 s 内断网（无 Ack） | `AckTimeout = min(120, max(15, Repeat×(ceil(DurationMs/1000)+5)))` 到点 → 条件 UPDATE `Failed` + `ScreenAckTimeout` | 合法 | §4.6 / §4.9 |
| **B12** ★ | Master 与屏断网（LAN 断） | 屏与 Master 之间网络中断 | 屏侧：`POST /Call` 失败 → toast `scr.call.failed`（`Call` 未受理，无行）；收不到 `VoicePlay`；**无本地 `speechSynthesis` 兜底**（不播）。Master 侧：自动叫号照常写行 → 推送 `ScreenOffline`（连接已断）或已推则 `ScreenAckTimeout` → `Failed`；恢复后不补播 | 合法（降级） | §4.6 / §4.12 |
| **B13** | `TtsProvider=Console` | 默认配置 | `Skipped/NoTts`（`PlayTerminalId`=目标屏）；不合成不推；无异常；自检 `EffectiveProvider=None` 且不告警 | 合法 | §4.5 第 5 档 |
| **B14** ★ | 合成失败 / 无语音包 | `LocalSapi` 且 `Lang=en-US` 无 en 语音 → 抛 `TtsVoiceUnavailable:en-US` | `/Call` 已先 200；派发侧不推 `VoicePlay`；`Failed` + `ErrorMessage=TtsVoiceUnavailable:en-US`；不重试、不换音色念外语、下一条不受影响 | 合法（降级） | §4.2 S1 / §4.6 S2 |
| **B15** | 合成超时 | 注入延迟 > `SpeakTimeoutSeconds`(测试 1 s) | `Failed` + `ErrorMessage=Timeout`；不推；消费者继续下一条 | 合法 | §4.6 S2 |
| **B16** ★ | 语言回退 | 发起屏 `CurrentLang=zh-TW`，主机只装 `zh-CN` 语音 | `SelectVoice` 前缀匹配 `zh-CN` 音色念 zh-TW 文案 → 正常出声；若 `Lang=en-US` 且无 en 语音 → `TtsVoiceUnavailable:en-US`；模板 5 级回退链（L1 空正文终止 / L2 DefaultLang / L3 内置 / L4 zh-CN / L5 空）不变 | 合法 | §4.2 S4 |
| **B17** | 目标屏语言 ≠ 发起屏语言 | 目标屏 B `CurrentLang=en-US`；发起屏 A `zh-CN` | 播报语言仍 `zh-CN`（`CallLog.Lang=zh-CN`）；B 界面语言仍 en-US；`{DishNames}` 等变量按 zh-CN 解析 | 合法 | C4 |
| **B18** ★ | WebView2/浏览器**没有语音包** | 屏端 Windows 未装任何 SAPI 语音 | **不影响播放**：播的是 Master 给的 WAV（不经 `speechSynthesis`）；WebView2 / Edge 109 / Win7 Edge 109 均可播 | 合法 | §3 / §4.12 |
| **B19** ★ | 浏览器自动播放被拦截 | BS 终端页面无任何用户手势；收到 `VoicePlay` → `audio.play()` reject `NotAllowedError` | 屏端 `POST Voice/Ack {Result:"Failed", Error:"AutoplayBlocked"}`；显示提示条 `scr.voice.tapToEnable`；用户点击后 `unlocked=true` 隐藏条；**被拦那条不补播**；后续叫号正常 | 合法（降级） | §4.12 / D12 |
| **B20** | WPF 壳（`Kds.App`） | WebView2 环境带 `--autoplay-policy=no-user-gesture-required` | 无用户手势也能播 → `Played`；不出现 B19 提示条 | 合法 | §4.13 |
| **B21** | 音频拉取 404 | `CallLogUid` 已过期（>60 s）/ 被逐出 / URL 的 `terminalId` ≠ 条目归属 | 404 `VOICE_AUDIO_NOT_FOUND`（跨屏同样 404，不泄露）；屏端 `Ack Failed/AudioNotFound`；不播 | 合法 | §4.8 / §4.12 |
| **B22** | 回执重复 | 同一 `CallLogUid` 连发两次 `Played` | 第 1 次 `Accepted=true`（行变 `Success`）；第 2 次 200 `Accepted=false`；行不被覆盖 | 合法 | §4.9 |
| **B23** | 回执迟到 | 超时已判 `Failed/ScreenAckTimeout` 后收到 `Played` | 条件 UPDATE 不命中 → 仍 `Failed/ScreenAckTimeout`；200 `Accepted=false`；记 Info 日志 | 合法（说明：阈值已按音频时长+重复放宽，正常不会走到） | §4.9 |
| **B24** | 重复次数 | 目标屏 `CallRepeatCount=3` | 屏端同一音频顺序播 3 次 → `Played`；第 2 次 `error` → 立即停 → `Failed` + `PlayError` | 合法 | §4.5 C3 / §4.12 |
| **B25** | 两桌几乎同时叫号 | A05、A06 同秒各 1 行 `CallLog` | 队列单消费者依次合成、先后推 2 条 `VoicePlay`；屏端 FIFO 串行播完 A05 再播 A06（不叠音） | 合法 | §4.6 / §4.12 |
| **B26** | 屏端队列溢出 | 未解锁或阻塞中累计 >4 条待播 | 第 5 条立即 `Ack Failed/PlayQueueFull`（不排队）；前 4 条照播 | 合法 | §4.12 |
| **B27** | 重复 `VoicePlay`（同 `CallLogUid`） | 重连/重投导致同 id 再收一次 | 屏端 `seenCallLogUids` 命中 → 忽略（不播、不 Ack） | 合法 | §4.12 |
| **B28** | `VoiceOutput=Master`（兼容旧行为） | 配置改 `Master`；手动叫号 | 旧路径：Master `SpeakAsync` × Repeat → `Success`；不推 `VoicePlay`；`PlayTerminalId=null`；手动且发起屏 `EnableVoice=false` → `Skipped/VoiceDisabled`；自动叫号不看任何屏 `EnableVoice`（旧 Q3） | 合法（兼容） | §4.5 / §4.6 |
| **B29** | 离线补发 `CallTable` | `POST /api/Terminal/{id}/Action` 或 `/ReportAction`，`Action="CallTable"` | 同一 `CallService.CallAsync` → 落点/开关/冷却同 B1–B4；屏必须在线才推，离线 → `ScreenOffline` | 合法 | §4.3 |
| **B30** | `CallCooldownSeconds=0` | 连点 2 次 | 2 行 `CallLog`、2 次 `VoicePlay`；屏端串行播；自检 `Warn: CallCooldownZero` 仍在 | 合法 | §6 R3 |
| **B31** | 写端点非法 `VoiceOutput` | `PUT /api/Admin/StoreConfig/Voice {"VoiceOutput":"Both"}` | 400 `VALIDATION_FAILED` `Reason=InvalidVoiceOutput`；DB 与快照不变 | 非法（拒绝） | §4.11 |
| **B32** | 写端点引用不存在屏 / 同值幂等 | `VoiceTerminalId` = 未知 guid / 同值再 PUT | 未知 → 400 `VALIDATION_FAILED` `Reason=VoiceTerminalNotFound`；同值 → 200 原值、不重载快照 | 合法 / 非法 | §4.11 |
| **B33** | 音频过大 | 极端长模板（500 字）合成字节 > `AudioCacheMaxBytes`（测试把上限调小） | 不缓存、不推；`Failed` + `AudioTooLarge` | 合法（保护内存） | §4.6 S3 |
| **B34** | Master 崩溃 / 重启（待播未回填） | 合成/推送前进程退出 | 行停 `Skipped` + `SkipReason NULL`（待播）；重启不补播；pending 丢失 → 迟到 Ack `Accepted=false` | 合法 | §4.6 |
| **B35** | 屏端口无扬声器 / 系统音量 0 | 播放器正常跑完 | `Played`（KDS 不可感知系统静音；现场人工核查，自检不报） | 边界说明 | §4.12 |
| **B36** | 音频/Ack 端点鉴权 | 屏配了 `DeviceKey`，请求缺/错 `X-Kds-DeviceKey` | 401 `UNAUTHORIZED` `Reason=DeviceKeyMismatch`（不返回字节）；未配 `DeviceKey` 的屏放行（与 `PUT CardRows` 同口径） | 非法 | §4.8 / §4.9 |
| **B37** | Ack 字段非法 | `Result="ok"` / `CallLogUid` 空 / `Error` 长 201 | 400 `VALIDATION_FAILED` `Reason` = `InvalidAckResult` / `MissingCallLogUid` / `AckErrorTooLong`；不写库 | 非法 | §4.9 |
| **B38** | `StoreConfig.VoiceOutput` 脏值（手改库） | `VoiceOutput="Screen "` / `"screen"` / `"both"` | 去空白后忽略大小写归一化 `Screen`/`Master`；`both` → 按 `Screen` 跑 + 自检 `Error: VOICE_OUTPUT_INVALID` | 合法（容错） | §4.1 / §4.14 |

**冲突策略组（v7.18，全量 B1–B42 见 `docs/Design/voice-playback-conflict-policy.md` §7，此处摘录必测项）**：

| # | 场景 | 期望输出 | 落点 |
|:-:|---|---|---|
| CR-B1 | 默认（未改配置）：`A(Queue)` 在播 + `B(Queue)` + `C(Queue)` | 与现状逐字一致：FIFO 顺序播、容量 4 有效、无 `Preempted` | conflict-policy B1 |
| CR-B2 ★ | 抢占打断：`A` 在播（`Repeat=1`），`B(Preempt)` 到达 | `A` 立即 `pause`+`currentTime=0`、`Ack(A,Failed,Preempted)`；`B` 起播并 `Played`；`CallLog(A)=Failed/Preempted`、`CallLog(B)=Success` | conflict-policy B2 |
| CR-B4 ★ | 抢占清排队（`A` 在播、`Q1`/`Q2` 排队） | `A`/`Q1`/`Q2` 各 `Ack Failed/Preempted`（FIFO 顺序）；仅 `B` 起播 | conflict-policy B4 |
| CR-B6 ★ | `Preempt` 连发 6 条 | 前 5 条 `Preempted`、最后 1 条 `Played`；**0 条 `PlayQueueFull`** | conflict-policy B6 |
| CR-B7 ★ | `fetch` 阶段被抢 | 只发 `Ack(A,Failed,Preempted)`（不得 `AudioFetchFailed`/`PlayError`） | conflict-policy B7 |
| CR-B10 ★ | 重推同 `CallLogUid`（`Preempt`） | `seen` 命中 → 忽略，不抢占自己、不二次 Ack | conflict-policy B10 |
| CR-B14 | `VoiceOutput=Master` 且某屏 `Preempt` | 忽略策略（恒 `Queue`）；不推 `VoicePlay`；主机动声串行 | conflict-policy B14 |
| CR-B16 | `PUT …/terminals/{uid}/Voice {"EnableVoice":true,"VoiceConflictPolicy":"Both"}` | 400 `VALIDATION_FAILED` `Reason=InvalidVoiceConflictPolicy`；库/快照/`ConfigVersion` 不变 | conflict-policy B16 |
| CR-B19/B20 ★ | 三值同值再 PUT / 仅改 `Queue→Preempt` | 同值：不写库/不递增/不推；变化：写 1 列 + `ConfigVersion+1` + 只推本屏 `ConfigChanged`，下一条 `/Call` 的 `VoicePlay` 即带 `"Preempt"` | conflict-policy B19/B20 |
| CR-B21 | 整块 `PUT /api/Admin/terminals/{uid}` | `VoiceConflictPolicy` 保持原值（不被重置 `Queue`） | conflict-policy B21 |
| CR-B22/B23 | `/Config` 回显、`VoicePlay` 载荷形态 | `VoiceConflictPolicy`（归一化）/ `ConflictPolicy`（PascalCase）尾字段；`CallResponse` 无该字段 | conflict-policy B22/B23 |
| CR-B24 | `Queue` 模式在播+排队中切 `Preempt` | 已到达的按原样播完（不因 `ConfigChanged` 清队列）；仅之后到达的 `VoicePlay` 按新策略 | conflict-policy B24 |
| CR-B32/B33 | 旧屏 + 新 Master / 新屏 + 旧 Master | 旧屏忽略未知字段（降级排队）；缺字段/空 → `Queue` | conflict-policy B32/B33 |

---

## 8. 影响面与不动清单

### 8.1 改动文件清单（实施参考）

| 新增 | 说明 |
|---|---|
| `src/Kds.Core/Ports/Voice/ITtsSynthesizer.cs`（含 `TtsAudio`） | §4.2 |
| `src/Kds.Infrastructure/Voice/VoiceAudioCache.cs`、`VoiceAckTracker.cs`、`VoicePlayDto.cs`（或放 `Kds.Api/Contracts`） | §4.6 |
| `src/Kds.Api/Services/VoiceAckService`（或并入 `CallService.AckVoiceAsync`）/`VoiceTargetResolver`（纯函数可放 `Kds.Core/Voice/VoicePlaybackTarget.cs`） | §4.3 / §4.9 |
| `tests/Kds.Core.Tests/Voice/VoicePlaybackTargetTests.cs`、`tests/Kds.Infrastructure.Tests/Voice/{TtsSynthesizerTests,VoiceAudioCacheTests,VoiceAckTrackerTests}.cs`、`tests/Kds.Api.Tests/{VoiceScreenPlaybackTests,VoicePlaybackAdminTests}.cs`、`tests/web/e2e/voice-player.spec.ts` | §10 |

| 修改 | 说明 |
|---|---|
| `src/Kds.Core/Ports/Voice/ITtsProvider.cs` | **不改**（`ITtsSynthesizer` 是独立端口） |
| `src/Kds.Infrastructure/Voice/{LocalSapiTtsProvider,SapiSynthesizer}.cs` | 实现 `ITtsSynthesizer`（`SynthesizeAsync` + WAV 头/chunk 解析 + 时长） |
| `src/Kds.Infrastructure/Voice/{VoiceJob,VoiceDispatchService,VoiceOptions,VoiceSelfCheckService,VoiceServiceCollectionExtensions,VoiceConstants}.cs` | `VoiceJob` +2 字段；Dispatcher Screen 分支 + ack 超时扫描；`VoiceOptions` +4 键；自检 +6 条目 +3 字段；DI 注册 `VoiceAudioCache`/`VoiceAckTracker`；常量加新 `SkipReason/ErrorMessage` 值 |
| `src/Kds.Api/Services/CallService.cs` | 目标屏派生、跳过优先级（+`VoiceTargetInvalid`）、`PlayTerminalId` 写入、`VoiceJob` 填 `Output/TargetTerminalId`、`CallResponse` 新字段、`AckVoiceAsync`（或独立服务） |
| `src/Kds.Api/Contracts/{VoiceContracts,TerminalContracts,PollContracts,AdminContracts,ApiContracts}.cs` | `CallResponse` +2；`TerminalConfigResponse` +6；`ConfigChangedDto` +3；`AdminTerminalDto` +3；`VoicePlayDto`/`VoiceAckRequest`/`VoiceAckResponse` 新；`ErrorCodeHttpStatus.Map` +`VOICE_AUDIO_NOT_FOUND`；`AdminVoiceTerminalRequest`/`AdminStoreVoiceRequest` 新 |
| `src/Kds.Core/Domain/Enums/ErrorCode.cs` + `ErrorCodeText` | +`VoiceAudioNotFound`（`VOICE_AUDIO_NOT_FOUND`） |
| `src/Kds.Api/Endpoints/{VoiceEndpoints,KdsEndpoints,AdminCommandEndpoints}.cs` | 2 个终端端点 + 2 个管理端端点注册（鉴权同先例） |
| `src/Kds.Api/Services/{AdminCommandService,AdminQueryService}.cs` | `UpdateTerminalVoiceAsync`（窄写，同 `ApplyTerminalCardRowsAsync` 模式）/ `UpdateStoreVoiceAsync`；`PushConfigChangedAsync` 载荷补 3 字段；`GetTerminals` 补 3 字段；`UpdateTerminalAsync` **不碰**新 3 列 |
| `src/Kds.Api/Snapshot/{SnapshotModels,SnapshotLoader}.cs` | `StoreState` +2 + `Empty` + `ProjectStore` 赋值 + 非法值归一化 |
| `src/Kds.Infrastructure/Persistence/Entities/{StoreConfig,CallLog}.cs` + 两个 Configuration + `Migrations/Sqlite/*_AddVoicePlaybackColumns.cs` + `KdsDbContextModelSnapshot` + `SeedData` | §4.1 |
| `docs/Prd/KDS-DDL-SQLite.sql` / `KDS-DDL-SqlServer.sql` | §4.1 ① ② |
| `src/Kds.App/Views/ScreenWindow.xaml.cs` | WebView2 `CoreWebView2EnvironmentOptions` 加 `--autoplay-policy=no-user-gesture-required`（2 处） |
| `src/Kds.Api/appsettings.json` | `Kds:Voice` 加 4 键（§4.15） |
| `docs/Prd/prototype/v2/{app.html,admin.html}` | 屏端 `VoicePlayer` + 解锁提示（§4.12）；管理端：B-08 终端卡片「本屏语音/重复次数」+ 门店设置「播报落点/指定播报屏」 |
| `docs/Design/lang/{zh-CN,zh-TW,en-US}.json` | §4.15 12 个新 key |

### 8.2 不动清单（红线核对）

| 红线 / 约束 | 本方案核对 |
|---|---|
| 热路径不查库（推送 0 查询） | 推送/轮询路径 0 改动 0 查询；落点判定读 `MasterSnapshot.Store`（内存）；音频缓存/回执表均为内存；`GET …/Config` 仍 0 查库 |
| 七步写路径 / 乐观锁 | 叫号不碰 `OrderDetail`，不回滚、不改状态机 |
| 契约号段只增不改 | 枚举值（`SpeakResult`/`TriggerSource`/`TemplateKind`）不动；HTTP 错误码只加 `VOICE_AUDIO_NOT_FOUND`(404)；`SkipReason`/`ErrorMessage` 值域只加不改；Hub 只加 1 个方法 |
| 入站 schema 严格 / 出站宽松 | 不改 `schema/`（入站 POS 事件、出站回执均不涉；`VoicePlay` 是 SignalR 推送不是 schema 出站事件） |
| SQL Server 2008 不做 / 无 `if(isSql2008)` | 新增 3 列 SQL 中性；无新 SQL 查询（回执走 EF 条件 UPDATE，与既有同路径） |
| 终端不直连 DB / 配置不落 localStorage | 屏端只调 HTTP + SignalR；`seenCallLogUids`/播放队列/解锁状态只在内存 |
| 禁止 N+1 | 无新增查询循环；音频回执 1 次条件 UPDATE |
| 日志/轨迹写入零反查 | `CallLog` 新增列 `PlayTerminalId` 用内存快照/入参，不反查 |
| TTS 失败不阻塞 / 不回滚 | 合成/推送在后台队列；屏端回执走 HTTP 不阻塞 `/Call`；异常只记 Warning |
| 不落明文凭据 | `deviceKey` 只在 header，不落日志（沿用 CardRows 口径）；云 TTS 密钥只在 Master 环境变量（预留） |
| 双引擎时间格式 | `ExpireAt` 仅内存；`CallLog.CreatedAt` 秒级不变；不新增时间列 |
| 表数 / 索引数 | 不变（+3 列，无新表无新索引） |
| `Station.EnableVoice` / `Snd*` / `Preview` / 模板 CRUD / 渲染器 / 冷却 / 静音 / 审计 / 回滚 | **全部不动** |

---

## 9. PRD / 设计文档变更清单（只列清单，本卡不改原文）

| # | 文件 | 改什么 |
|:-:|---|---|
| 1 | `docs/Design/voice-call.md` | **D1 不改**（SAPI5 选型仍有效）；**C6 改写**（落点 = 目标屏；`EnableVoice` 双模式语义；自动叫号看目标屏 `EnableVoice`）；§0 摘要第 1 条与第 5 条（不新增 Hub 方法 → 新增 `VoicePlay`）；§3.1 加 `ITtsSynthesizer`/`TtsAudio`（§4.2 原文可贴）；§3.2 `LocalSapi` 行补「亦实现 `ITtsSynthesizer`」；§3.4 配置表加 `VoiceOutput/VoiceTerminalId`，`EnableVoice`/`CallRepeatCount` 语义列改写；§5.1/§5.2 时序中派发段（§4.3/§4.4）；§5.3 跳过原因表加第 3 档 `VoiceTargetInvalid` 并改第 3/4 档条件（§4.5）；§5.4 加 Screen 分支；§6.12 错误码表加 `VOICE_AUDIO_NOT_FOUND`；§7.1 列清单（voice-call 的 3 列 → 7 列合并计，表数/索引数仍不变）；§10 边界表追加本方案 B1–B38 中不重复的（或引用本文）；§11.1 文件清单；§12 Q1（自动叫号语言 = DefaultLang 不变，但「归属屏」由本方案 D6 收口）、Q3（自动叫号受目标屏 `EnableVoice` 约束，改写）；§13 变更记录追加一行（引用本文件） |
| 2 | `docs/Prd/KDS-04-屏幕视图与UI规格.md` | §3.5.3：改写「点【叫号】→ 调用 TTS Provider 播报」为「写 `CallLog` → 按落点派发：目标作业屏本地播放（Master 合成音频）/ `Master` 模式主机播报」；`ITtsProvider` 草稿段替换为「见 `docs/Design/voice-call.md` §3 + `voice-screen-playback.md` §4.2」；删 `StoreConfig.CallTemplate` 草稿（voice-call C1 既裁）；「多语言 播报语言取该屏 CurrentLang」改「手动取发起屏 `CurrentLang`、自动取 `DefaultLang`」；新增行「浏览器自动播放策略：BS 终端首次需用户手势解锁（提示条 `scr.voice.tapToEnable`）」；`EnableVoice` 语义（§5.2 表） |
| 3 | `docs/Prd/KDS-06-系统架构.md` | 「系统架构要点 / 终端形态」若含「Master 本机音箱播报」暗示则补：音频由 Master 合成、经 LAN HTTP 下发到目标屏播放；终端只播不合成 |
| 4 | `docs/Prd/KDS-07-数据库与数据字典.md` | §9.1 `StoreConfig` 表：+`VoiceOutput`（nvarchar(16) 非空 默认 `Screen`）、+`VoiceTerminalId`（Guid 可空）两行 + 字段计数/附录对应表；§9.2 `TerminalConfig`：`EnableVoice`、`CallRepeatCount` 说明改写（双模式语义）；§9.15c `CallLog`：+`PlayTerminalId` 行、`SkipReason` 值域 +`VoiceTargetInvalid`、`ErrorMessage` 值域说明、`Lang` 说明补「自动叫号取 `DefaultLang`」、`SpeakResult` 说明补「Success = 目标屏回执已播完」 |
| 5 | `docs/Prd/KDS-08-接口契约.md` | §10.5：Hub 推送方法表 +`VoicePlay`（说明 + 载荷字段，11 → 12）；「终端 → Master 调用」REST 表 +`GET /api/Terminal/{terminalId}/Voice/Audio/{callLogUid}`、+`POST /api/Terminal/{terminalId}/Voice/Ack`；`POST …/Call` 行描述改写（落点）+ 响应字段说明补 `VoiceOutput/PlayTerminalId`；`GET …/Config` 返回示例补 6 字段；`ConfigChanged` 载荷补 3 字段；`/hub/KdsHub` 说明不动;§10.6 错误码表 +`VOICE_AUDIO_NOT_FOUND`(404) + 新 `Reason` 清单；§10.8 端点表 +`PUT /api/Admin/terminals/{uid}/Voice`、+`PUT /api/Admin/StoreConfig/Voice`（并注明 `GET/PUT /api/Admin/StoreConfig` 仍未实现）；§10.8 末尾「计数」段按落地复核更新（只增） |
| 6 | `docs/Prd/KDS-09-多语言与国际化.md` | §11.2 语言包 key 清单追加 §4.15 的 12 个 key（三语） |
| 7 | `docs/Prd/KDS-10-终端与NFR.md` | 终端运行要求补「屏端播放能力 = `<audio>` 播放 WAV；WPF 壳放行 autoplay；BS 终端首次需用户手势解锁（一次性）」；事件/推送能力补 `VoicePlay` |
| 8 | `docs/Prd/KDS-DDL-SQLite.sql` / `docs/Prd/KDS-DDL-SqlServer.sql` | §4.1 ① 新库段 +3 列、② 升级段追加（逐字） |
| 9 | `docs/Prd/KDS-00-版本记录.md` | 追加一行（版本号 / 日期 / 摘要：语音播报落点改为作业屏本地出声 + 卡号 `t_b5843e35`） |
| 10 | `docs/Prd/prototype/v2/app.html`、`docs/Prd/prototype/v2/admin.html` | app：`VoicePlayer`（SignalR `VoicePlay` 订阅 → fetch 音频 → `<audio>` → Ack）+ 解锁提示条；admin：B-08 终端卡片「本屏语音 / 重复次数」开关 → `PUT /api/Admin/terminals/{uid}/Voice`；门店设置「播报落点 / 指定播报屏」→ `PUT /api/Admin/StoreConfig/Voice` |
| 11 | `docs/Design/lang/{zh-CN,zh-TW,en-US}.json` | §4.15 的 12 个 key（三语同步 + 占位符一致） |
| 12 | `docs/Prd/KDS-UI清单与原型说明.md`、`docs/Prd/KDS-13-项目结构与附录.md`、`docs/Prd/KDS-README-文档索引.md` | 若含接口/界面/口径计数或「播报在 Master」字样，按 08 / 本方案同步（低优先，PM 定） |
| 13 | `docs/Design/voice-playback-conflict-policy.md`（v7.18 同批） | 本表 2/4/5/6/7/9/12 的 PRD 条目与冲突策略方案增量**同批合并写入**，不要写成两遍互相覆盖：`KDS-04 §3.5.3`、`KDS-07 §9.1/§9.2/§9.15c`、`KDS-08 §10.5/§10.6/§10.8`、`KDS-09 §11.1/§11.2`、`KDS-10 §13`、`KDS-00` v7.18、`README`/`UI清单`/`语言包key清单`、`KDS-13` 计数 |

> **落地状态（v7.18，卡 t_bcd3d75c）**：本表第 2/4/5/6/7/9/11/12/13 条（PRD 04/07/08/09/10 + 00 + README/UI清单/key清单 + 本文件 §4.7/§4.10/§4.11/§4.12/§4.15/§6/§7/§13 + `voice-call.md`）与 `voice-playback-conflict-policy.md` §9 增量**已同批写入**（计数：REST 111 端点 / 121 方法、Hub 12、语言包三语各 1307）。第 1/3/8/10 条（`voice-call.md` D1/C6 改写已完成于前轮实现卡；`KDS-06` 架构描述未在本批范围；两份 DDL 与 `app.html`/`admin.html` 原型已由实现卡落地，其中 `docs/Prd/prototype/v2/` 为旧版 v7.5 静态原型、非运行时托管源，未同步）。

---

## 10. 验证 / 验收清单（实施卡 & tester 用）

| # | 项 | 怎么验 |
|:-:|---|---|
| V1 | 构建零警告 | `dotnet build Kds.sln -c Release`（`TreatWarningsAsErrors` 全 src 生效） |
| V2 | 全量测试绿 + 原始输出附卡 | `dotnet test Kds.sln -c Release`；前端 `npm test --prefix tests/web` |
| V3 | Schema 对齐 | `SchemaContractTests` 双引擎 DDL 逐表比对通过（+3 列）；SQLite 迁移 `Up/Down` 往返 |
| V4 | 落点纯函数 | `VoicePlaybackTarget` 单测：B1–B6、B28、B29 全矩阵（合法/非法）；`ResolveSkipReason` 6 档优先级（含 `VoiceTargetInvalid` 排位） |
| V5 | 合成端口 | `LocalSapiTtsProvider.SynthesizeAsync`：假合成器喂固定 WAV 字节 → 断言 `ContentType=audio/wav`、`DurationMs`（chunk 遍历，`fmt ` 18 字节不错位）、S1（异常→Failed）、S3（`TtsRequest.Volume` 不影响产出）、S4（选声/新建 Dispose）；真机：`zh-CN` 出 `TtsVoiceUnavailable` 以外的正常音频、`en-US` 无语音抛 `TtsVoiceUnavailable:en-US` |
| V6 | 缓存 / Tracker | `VoiceAudioCacheTests`：TTL 过期、条数/字节逐出、跨屏 `TryGet` 返回 null、单条超限拒缓存；`VoiceAckTrackerTests`：可控时钟超时、并发 `TryComplete` 单次命中、重复 Register 覆盖 |
| V7 | 端点契约 | `GET …/Voice/Audio`：200 字节+头、404 `VOICE_AUDIO_NOT_FOUND`（过期/跨屏）、401/403/`DeviceKeyMismatch`；`POST …/Voice/Ack`：`Accepted=true/false`、B22/B23/B37、条件 UPDATE 不改已终值行 |
| V8 | 推送契约 | 集成测试（真宿主）：`VoicePlay` 只到目标屏组（同组外屏 0 条）、载荷字段名 PascalCase 与值（`AudioUrl/DurationMs/Volume/RepeatCount/ExpireAt`）；离线 → `Failed/ScreenOffline`；未 Ack → 推进时钟到 deadline → `Failed/ScreenAckTimeout` |
| V9 | `/Call` 与配置 | `/Call` 响应含 `VoiceOutput/PlayTerminalId`；`/Config` 含 6 字段；`ConfigChanged` 含 3 字段；`PUT …/Voice` / `PUT …/StoreConfig/Voice` 幂等/校验/推送粒度（`Voice` 推本屏、`StoreConfig/Voice` 不推）；既有整块 `PUT /api/Admin/terminals/{uid}` 不重置新列 |
| V10 | 自检 | `/api/Admin/Voice/SelfCheck` 与统一健康检查 `Voice` 类含新字段 + 6 条新条目各 1 正 1 反 |
| V11 | 屏端播放（真浏览器） | Playwright（`tests/web`）：拦截路由/桩 `VoicePlay` → 断言 `fetch(AudioUrl)`（带 `X-Kds-DeviceKey`）、`<audio>` 设 `volume`、`RepeatCount` 次后 `POST Voice/Ack {Result:"Played"}`；404 → `Ack Failed/AudioNotFound`；`play()` reject → `Ack Failed/AutoplayBlocked` + 提示条可见；同 id 重复 → 只播 1 次；队列 5 条 → 第 5 条 `PlayQueueFull` |
| V12 | 真机（WPF） | Win10 1809+ 装 zh-CN 语音包 → `Kds.App` 打开 `app.html`（不点页面）→ 另一屏点【叫号】→ **本屏**出「A05桌，菜品已好」；`CallLog` `Success` + `PlayTerminalId` = 本屏；`VoiceOutput=Master` → 改在主机动声、`PlayTerminalId=NULL` |
| V13 | 真机（BS） | 浏览器（Edge 109/Win10 Edge）打开 `app.html` → 首次未交互 → 叫号 → 提示条出现 + `CallLog Failed/AutoplayBlocked` → 点一下页面 → 再次叫号 → 正常出声 `Success`；Win7 + Edge 109 同样可播 |
| V14 | 多屏 | 三块屏都 `EnableVoice=true` 不配 `VoiceTerminalId`：A 屏点叫号只 A 屏响（B/C 无请求）；配 `VoiceTerminalId=B` 后只 B 屏响；B 静音 → `Skipped/VoiceDisabled` 全不响 |
| V15 | 不阻塞 | 注入 3 s 延迟合成：`POST /Call` 响应 < 200 ms；`VoicePlay` 在合成完成后到达（0.3–0.8 s 级） |

---

## 11. 实现切片建议（供 PM 参考，**不建卡**）

| # | 切片 | 范围 | 依赖 |
|:-:|---|---|---|
| 1 | 数据层 + 投影 + 自检字段 | §4.1（3 列、EF 迁移、两份 DDL、`StoreState` +2、`VoiceOutput` 归一化、`VoiceSelfCheckResult` +3 字段 + 6 条目）+ Schema 对齐测试 | — |
| 2 | 合成端口 | §4.2 `ITtsSynthesizer`/`TtsAudio` + `LocalSapiTtsProvider.SynthesizeAsync` + WAV 解析 + 单测（V5） | 1 |
| 3 | 屏端播放通道（Master 侧） | §4.6 `VoiceAudioCache`/`VoiceAckTracker`/`VoiceJob` 扩展/`VoiceDispatchService` Screen 分支 + §4.7 `VoicePlayDto` + §4.8/§4.9 两个终端端点 + `VoiceOptions` 4 键 + 自检条目（V6/V7/V8） | 1,2 |
| 4 | 落点判定 + 配置写入 | §4.3/§4.4/§4.5 `CallService`（`ResolveVoiceTarget`/`PlayTerminalId`/`VoiceTargetInvalid`/`/Call` 响应）+ §4.10 `/Config`/`ConfigChanged` + §4.11 两个管理端端点 + `AdminTerminalDto` + 测试（V4/V9） | 1,3 |
| 5 | 屏端页面 + 壳 + 管理端 UI + 语言包 | §4.12 `app.html` `VoicePlayer` + §4.13 `ScreenWindow` autoplay 参数 + §4.15 语言包 + admin UI + Playwright（V11/V12/V13/V14） | 4 |

---

## 12. 未决问题（需 PM / 用户拍板）

| # | 问题 | 本方案默认（未拍板前按此实施） | 需谁拍 |
|:-:|---|---|---|
| **Q1** | **升级后默认 `VoiceOutput=Screen`** 会让已配 `LocalSapi` 的门店从「主机响」静默变成「发起屏响」（发起屏 `EnableVoice` 默认 1）；未配 `LocalSapi`（默认 `Console`）的门店无变化（仍 `NoTts`） | 默认 `Screen`（卡面「替代 Master 一次播报」）；升级脚本默认值写 `Screen`；`Master` 留给管理员手动切 | 用户 / PM |
| **Q2** | 「指定播报屏 `VoiceTerminalId`」是否一期就落（1 列 + 1 端点 + 管理端下拉 + 3 条自检），还是先只做「发起屏本地播」、二期再加 | 一期就落（自动叫号在厨房屏触发、喇叭在传菜口的场景是刚需；字段与端点成本 1 列 1 端点） | PM |
| **Q3** | 是否保留 `VoiceOutput=Master` 兼容模式（老路径零改动保留）还是直接删掉只留 `Screen` | 保留（回退兜底 + 小店单机；老路径代码不动） | PM |
| **Q4** | 新终端端点（拉音频/回执）的 `X-Kds-DeviceKey` 鉴权是否**强制**（现状：终端未配置 `DeviceKey` 就放行；且仅配置了才校验） | 沿用 `PUT …/CardRows` 口径（不强制，强校验归鉴权专项卡） | PM |
| **Q5** | 试播 `Preview(Speak=true)` 是否也要能选屏试播（管理员不在主机旁时听不到） | V1 保持 Master 本机（D14）；屏端试播另议（可做成 `Preview(Speak=true, TerminalId=…)` 或屏端「测试语音」按钮） | 用户 |
| **Q6** | 是否需要**屏级音量覆盖**（`TerminalConfig.VoiceVolume`，nullable int 0~100，NULL = 用门店 `TtsVolume`） | V1 不做（整店一套音量）；如需后续 additive 加列即可（不影响本方案契约） | 用户 |
| **Q7** | 两个新窄写端点（`PUT …/terminals/{uid}/Voice`、`PUT …/StoreConfig/Voice`）是否写 `OperationLog` 审计 | 不写（与 `WindowControls`/`CardRows` 一致） | PM |
| **Q8** | BS 终端（Win7 Edge 109）「点击任意处开启语音」一次性手势解锁能否接受（现场 SOP）？若不接受需改部署形态（BS 终端一律走 `Kds.App` 壳） | 接受（提示条 + 一次点击；`Kds.App` 壳无此要求） | 用户 / 现场 |

---

## 13. 变更记录

| 日期 | 变更 |
|---|---|
| 2026-12-29 | 初版（卡 t_b5843e35）：方案 B（Master 合成 WAV + 屏端 `<audio>` 播放）定稿 + A/B 对比表 + `ITtsSynthesizer` 契约 + `VoicePlay`/音频拉取/回执三件套 + 单播点防重复 + 配置语义表（`StoreConfig` +2 列 / `CallLog` +1 列 / `EnableVoice`·`CallRepeatCount` 双模式语义）+ 38 条边界用例 + PRD/设计文档变更清单 + 8 条未决 |
| 2026-12-30 | v7.18（卡 t_bcd3d75c 文档联动）：D11 改双策略（`Queue` 默认 FIFO 容量 4 / `Preempt` 抢占无容量）；§4.7 `VoicePlayDto` 尾 +`ConflictPolicy`；§4.10 `TerminalConfigResponse` 6→7、`ConfigChangedDto` 3→4；§4.11 写端点 +可选 `VoiceConflictPolicy`（`InvalidVoiceConflictPolicy`）+ `AdminTerminalDto` +1；§4.12 队列行按消息策略分派 + 重推不抢占自己；§4.15 `ErrorMessage` +`Preempted`、语言包 +4 key；§6 R7 改写 + R11–R17；§7 摘录冲突策略必测组；§9 补落地状态；详见 `docs/Design/voice-playback-conflict-policy.md` |
