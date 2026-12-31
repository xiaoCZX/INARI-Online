# 2026-12-31 未勾选项代码审计报告

审计基线为分支 `codex/audit-untested-1`、协议 v25、Pump v3。审计只读源码、测试和文档，未修改生产源码、测试或配置。

## 摘要

最高风险集中在大厅生命周期和房主迁移。

- **高**　`SteamLobbyService.SetLobbyState` 没有被 `OnlineRuntime` 的会话状态转换调用，公开大厅的 `io_state/io_join` 会长期停在 `lobby/1`。加载中仍可能被列表标为可加入，游戏中也不会显示 `playing`。
- **高**　Steam owner 已转给继任者、继任者在 `TryCommit` 前退出时，旧房主只更新“等待提交”状态，无法恢复 owner 或关闭卡死的迁移计划，其他成员最终只能超时离房。
- **中高**　既有客人在房主后来设置密码后迁移，`FollowHandoff` 因没有原始明文密码而发送空 proof，新房主会拒绝重连。
- **中高**　被踢后等待审批的成员没有 `_joinedHostNonce`，也没有收到 `HostMigrating`，迁移后不能执行 `FollowHandoff`，会在迁移超时离房。
- **中**　客人跨场景同意召集时，房主先尝试移动房主世界中的客人代理并忽略返回值，客人本地切场景或落地失败也不会回报房主。
- **中**　客人隧道 watchdog 固定 8 秒，短于 Pump/SNS 的 12 秒建立期限，FindingRoute 或中继延迟较高时可能提前关闭合法连接。
- **中**　T-91 要求的“语音播放器已创建”日志在当前 `VoicePlayback` 实现中不存在。无麦克风或设备拔除返回 `NoData` 时也不会转为不可用状态。

本次执行 `D:\project\INARI-Online\.tools\dotnet\dotnet.exe test tests\InariOnline.Tests\InariOnline.Tests.csproj -c Release`，结果为 **402 通过、0 失败、0 跳过**。NuGet 漏洞源访问产生 `NU1900` 警告。`INARI_GAME_DIR` 与 `BepInExCoreDir` 未设置，因此该结果覆盖核心/Transport 测试，不能证明 Unity、Steamworks、真实音频和实体设备行为。

## 未勾选项分类表

| 编号/标题 | 外部条件 | 可替代验证 | 审核结论 |
|---|---|---|---|
| 准备项 0 | 两台电脑或同机双 Steam 实例、两个账号、好友关系、同一 zip。还需要房主推进存档和客人初始存档 | 单机可检查启动、F8/F9 和配置读取。Steam 好友、跨实例和存档隔离无法由单元测试替代 | 真实联机前置条件，当前条件不足时应保留未勾选 |
| T-26/T-27/T-28 全员共同剧情 | 两个账号、双方真实关卡和过场触发。T-26/T-27 需要触发顺序，T-114 还需要一方 15 秒不触发 | `CutsceneDeathCheckpointTests` 已覆盖 barrier、超时释放、播放确认和旧轮过滤 | 纯逻辑大部分已有覆盖。Unity Timeline、暂停、场景卸载和真实播放仍需双端实机 |
| T-31/T-32/T-33、T-50/T-51/T-53/T-54/T-55 召集与前往 BOSS | 至少两个账号。T-32/T-33 和同时提示最好使用三至四个账号。T-51/T-54/T-55 需要不同场景、场景加载和可站立地面 | `GatherRuleTests`、消息编解码和 `OnlineRuntime` 代码审查可替代规则层验证 | 规则层有测试。客人跨场景响应存在 R5，真实场景和落地仍需实机 |
| T-39 踢出、重新申请、审批 | 两个账号、Steam 成员仍在大厅、房主按同意/拒绝或等待 10 秒 | `LobbyAdmissionTests` 已覆盖同 nonce、终态、踢出名单、密码和 grant 窗口 | 审批状态机基本满足预期。Steam 成员移除延迟和热键优先级仍需实机。与迁移组合存在 R4 |
| T-70/T-72/T-74 战斗命中与不同场景 | 两个账号、真实敌人/BOSS、不同场景、投掷距离和近战判定 | `CombatSyncTests`、`HardeningTests` 已覆盖 round/scene/stamp、重复包和越界输入 | 代码能拒绝旧轮和异场景攻击。真实 hitbox、伤害和动画不能由现有测试替代 |
| T-75/T-76/T-78/T-80/T-81/T-82/T-91 语音采集播放 | 双账号和真实 Steam Voice。需要麦克风、耳机/扬声器。T-76 需要房主加两名客人，T-80 需要十分钟和热点/中继 | `VoiceTests` 已覆盖包头、分片、乱序、jitter、host relay、双客人路由、PCM bounded、roster 和清理 | 代码/协议覆盖充分但没有真实音频。T-91 播放器创建日志缺失，T-80 设备与弱网仍需实机，见 R8/R9 |
| T-99 房主正常关闭或强制结束 | 两个账号。强退需要任务管理器或进程工具，Steam owner 状态变化和确认超时 | `MigrationTests`、`LobbyHandoffTests` 可验证计划编码和纯逻辑。强杀、Steam 回调和进程消失不能替代 | 正常关闭路径已有代码。强退和继任者进程崩溃仍是实机缺口，后者有 R2 |
| T-101/T-102/T-103/T-104 房主迁移与容量 | T-101 两账号。T-102 至少三至四账号、满员、密码、踢出后审批成员。T-103 需要强退和 Steam owner 传播。T-104 需要连续两代迁移 | `LobbyHandoffTests` 已覆盖容量 2/3/4、密码 proof、踢出名单、owner 延迟、元数据丢失和回滚。`HostSession.FindMigrationCandidate` 已按 P1→P3 选举 | 迁移主流程结构完整。owner 转移后继任者崩溃、审批成员和后设密码场景存在 R2/R3/R4 |
| T-114/T-115 超时共同剧情与实时切换同步 | 两账号。一方不触发满 15 秒，客人分别有普通档和无档，并在房间内切换同步开关 | `CutsceneDeathCheckpointTests`、`GuestSaveIsolationTests` 和 `RoundRecoveryTests` 可覆盖状态与旧轮 | 实机仍要确认原生存档写盘时序、Timeline 和临时 #99 清理 |
| T-116 跨场景追赶传送 | 两账号、不同场景、目标重生点刚加载、无地面和重试路径 | `GatherRuleTests`、坐标/场景校验代码可做协议级验证 | `TickPendingTeleport` 有等待、重试和出生点回退。客人召集响应的房主代理预传送仍需修复并实机验证 |
| T-117 无客人死亡、同时阵亡 | 仅需房主或双账号，真实死亡模式、观战和 Esc 暂停 | 规则单元测试可覆盖死亡计数。`OnlineRuntime.TryBeginHostLoad` 在无客人时只等待客人，不会进入网络 InGame | 该项主要是 Unity 原生死亡流程。不能用 HostSession 单元测试证明“房间内无客人”网络路径 |
| T-125/T-126/T-128/T-130/T-131/T-132 UI、输入、审批热键 | 手柄、鼠标、键盘、Steam overlay、无回调等待、Alt+Tab、拔插手柄。T-130 还要审批和召集提示同时出现 | `GamepadFoundationTests`、绑定/焦点/重复按键模型测试可覆盖纯逻辑 | `GamepadInputService` 有设备移除、失焦、ResetGestures 和输入锁清理代码。Unity InputSystem、overlay 和实体设备生命周期仍需实机 |
| T-127 公开房搜索、刷新、好友邀请、进出房间 | 至少两个账号和一个公开房。需要刷新时条目消失/重排、邀请、踢人、离房和关闭房间 | `SteamLobbyService` 的过滤、排序、owner=0 回退可审查。无真实 Steam 列表回调时不能验证焦点保持 | 发现 R1。公开房的协议过滤逻辑存在，状态和可加入标记当前不会随会话变化 |
| T-129 语音双键、D-pad 静音和手柄设置 | 双端、键盘 V 与手柄 LB 同时/交错按住，D-pad 静音，收起模组窗口 | `GamepadFoundationTests`、`VoiceTests` 可覆盖绑定和协议 | 实体手柄与真实音频仍需实机。语音采集状态还受 R9 影响 |
| T-133/T-134/T-135 回合、普通档、加载中离房、30 FPS | 双账号。客人普通档与房主关卡并行，加载中退出，房主回标题，暂停/过场等待，限制 30 FPS | `RoundRecoveryTests` 已覆盖 ReturnToLobby、旧轮消息、加载失败、迟到加入、基线恢复和标题回房。`ClientSession` 使用 `Time.unscaledDeltaTime` 计时 | 回合号和旧轮过滤逻辑成立。#99 写盘、Unity 回主菜单事件、真实 30 FPS 和一次性清理仍需手工验收。`HostSession` 的 Ready 复位不会同步 Steam member data，建议顺带观察列表状态 |
| T-136/T-137/T-140 跨端系统提示与聊天 | 两账号分别设简中/日语，再复验韩语/英语。T-137 需要在 60 秒历史窗口内切语言，T-137 还需要混合 v23/v25 客户端 | `LocalizationTests`、`SystemChatTests` 已覆盖每端 locale、历史重渲染、未知 wire key、参数、限流和安全 fallback | 协议与 I18N 逻辑已有覆盖。Steam/Pump v3 双端版本门禁和真实 UI 仍需实机 |
| T-141 新词表和回退 | 单机隔离副本即可，加入有效 `fr-FR.json`、损坏文件、移除文件并重启 | `LocalizationTests` 已覆盖 fr-FR 发现、坏 JSON 隔离、移除 zh-CN、English→简中→key 回退 | 代码路径满足预期。未覆盖 Unity 重启、插件目录优先级和缺词日志的手工细节 |
| T-145 双端 PS/Xbox 操作与设备切换 | 双账号、PS/Xbox 实体手柄、拔下当前手柄再重连，同时验证语音/审批/拒绝/原版动作 | 绑定和焦点模型测试可替代部分验证 | 设备族、Steam Input 和真实透传必须实机 |
| T-147 苦无钉附/移除、远端箭头 | 双端、墙/地面/敌人/BOSS、实体移动、闪现、清屏、切场景和离房 | `ShurikenFxTests` 已覆盖 stamp、重复/旧包、slot reuse、remove 和异场景拒绝。`ShurikenFxRuntime` 有实体移除、场景 `Clear` 和远端对象回收 | 协议与清理代码较完整。实际 prefab、anchor、BOSS 和箭头显示仍需 Unity 实机 |
| T-148 日志降噪与稳定性 | 双端运行数分钟，观察 `LogOutput.log`，退出/重载并配合苦无手册 | `rg` 和日志级别代码审查可确认客户端逐包日志为 Debug。不能证明 HarmonyX 生命周期日志和长时稳定性 | 需实机长时观察。当前未发现可由纯逻辑测试证明的回归 |

## 按严重度列出的代码发现

### 高风险

#### R1 公开大厅状态没有随会话转换更新

`SteamLobbyService.SetLobbyState` 是唯一同时写 `io_state`、`io_join` 和 Steam `SetLobbyJoinable` 的入口，见 `src/InariOnline.Steam/SteamLobbyService.cs:826-841`。`OnlineRuntime` 的 `HostSession.StateChanged` 只更新本地状态、语音和系统留言，见 `src/InariOnline.Mod/OnlineRuntime.cs:2182-2213`，没有调用该入口。`MaintainHostMetadata` 的期望键也不包含 `io_state/io_join`，见 `src/InariOnline.Steam/SteamLobbyService.cs:405-445`。

失败场景是房主进入 Loading 或 InGame 后，Steam 列表仍读到 `io_state=lobby`、`io_join=1`。列表会显示“等待中”，并允许用户尝试加入。应用层在 Loading 才由 `HostSession.HandleJoinRequest` 拒绝，造成大厅可见状态与实际入口不一致。架构文档要求 Loading 写 `loading/0`，安全的 InGame 写 `playing` 并按迟到加入策略设置 `io_join`。

修复方向是把 `SetLobbyState` 接到唯一的 HostSession 状态转换处，并在安全态变化时更新 joinable。`MaintainHostMetadata` 也应校验状态和入口键。补充 Loading、InGame、回大厅、BOSS/过场安全态的公开搜索测试。

#### R2 继任者在 owner 转移后、提交前退出时迁移无法回滚

`TickHostHandoff` 在 owner 已不是旧房主时只更新等待状态并返回，见 `src/InariOnline.Mod/OnlineRuntime.cs:1894-1899`。超时和恢复分支只位于 owner 仍是旧房主的后续逻辑，见 `src/InariOnline.Mod/OnlineRuntime.cs:1901-1924`。`LobbyHandoff.TryRestore` 通过 `LobbyPublication.Publish` 要求 owner 等于旧房主，见 `src/InariOnline.Core/Net/LobbyHandoff.cs:200-202`。旧房主调用的 `ReturnHandoffOwnership` 最终要求本地成员不是旧房主，见 `src/InariOnline.Core/Net/LobbyHandoff.cs:196-198`。

失败场景是 `SetOwner(successor)` 已生效，继任者进程随后消失，`TryCommit` 尚未发布新 epoch。旧房主仍在大厅但没有恢复 owner 的路径，`io_join=0` 和 `io_handoff` 会长期残留，其他客人无法重新连接并在迁移等待超时后离房。

修复方向是为 owner 已改变但新 epoch 未提交增加故障恢复协议。可由仍在大厅的成员确认 successor 消失后重新选举，或让旧房主在 owner 变化且 successor 不可用时获得受限回退权限。必须增加“转移后继任者强杀”故障注入测试。

### 中高风险

#### R3 后设房间密码会使既有客人在迁移时丢失 proof

`FollowHandoff` 只在 `_pendingJoinPassword` 非空时按 handoff 的 salt 重算 proof，否则设置空数组，见 `src/InariOnline.Steam/SteamLobbyService.cs:715-721`。该字段只由 `JoinAsync` 记录，既有无密码成员不会拥有它。房主后来通过 `SetRoomPasswordFromUi` 设置密码时，既有客人的连接不受影响，见 `src/InariOnline.Mod/OnlineRuntime.cs:806-821`，但迁移会重新建立隧道并要求 proof。

失败场景是既有客人连接期间房主设置或更改密码，然后迁移。无密码加入者的 `_pendingJoinPassword` 为空，会携带空 proof。曾用旧密码加入者会用旧密码重算 proof。两种情况都与 handoff 中的新 proof 不一致，新房主的 `LobbyAdmission` 会拒绝 `InvalidPassword`。

修复方向是让迁移客人使用 handoff 中的 proof 作为已在大厅成员的迁移凭据，或实现明确的安全重认证流程并向客人提示重新输入密码。补充“改密码后迁移”回归测试。

#### R4 审批中的被踢成员不能跟随房主迁移

`_joinedHostNonce` 只在客人会话 `Joined` 回调中设置，见 `src/InariOnline.Mod/OnlineRuntime.cs:2458-2462`。被踢客人等待审批时不会完成 ClientSession.Joined。`HostSession.NotifyHostMigrating` 只遍历 `p.Joined`，见 `src/InariOnline.Core/Net/HostSession.cs:1041-1053`。客人迁移处理要求 `_joinedHostNonce == handoff.OldNonce` 才会 `FollowHandoff`，见 `src/InariOnline.Mod/OnlineRuntime.cs:1975-2004`。

失败场景是 T-102 中被踢客人仍是 Steam lobby member、审批尚未通过，房主把已加入客人交给新房主。该成员可以读到 handoff，但 `_joinedHostNonce` 仍为 0，既没有跟随新 owner，也没有重新建立审批上下文，最终在迁移超时路径离房。

修复方向是用 Lobby.JoinAsync 成功时保存旧 epoch，或者允许拥有匹配 `HostSteamId/SessionNonce` 的 Steam 成员在审批态跟随 handoff，并让新房主重新建立审批状态。补充三人房“审批中成员迁移”测试。

### 中风险

#### R5 客人召集响应存在跨场景预传送和失败回报缺口

客人响应路径在广播坐标前直接调用 `CoopWorldQuery.TeleportPlayer(responder, targetPos)`，忽略返回值，见 `src/InariOnline.Mod/OnlineRuntime.cs:1284-1288`。客人收到 `GatherResolved` 后才决定是否切场景并本地传送，见 `src/InariOnline.Mod/OnlineRuntime.cs:2571-2601`。本地传送失败只显示提示，没有向房主发送失败回执。

失败场景是房主和客人在不同场景，房主世界中的客人代理被先移动到无效坐标或旧场景。客人本地切场景失败时，房主已经广播成功，双方状态可能分叉。

修复方向是客人响应只发送目标场景和坐标，等待客人回执后再更新房主代理。失败回执应携带 invite/round，房主据此取消或重试。补充不同场景、加载中、无地面和客人回执超时测试。

#### R6 8 秒客人隧道 watchdog 早于 Pump/SNS 的合法建立期限

`OnlineRuntime` 在未收到 TunnelReady 8 秒后主动断开，见 `src/InariOnline.Mod/OnlineRuntime.cs:1546-1552`。Pump 的 HelloTimeout 为 5 秒，JoinTimeout 为 12 秒，见 `src/InariOnline.Transport/PumpProtocol.cs:15-16`。SNS 未连接隧道也会等待 12 秒，见 `src/InariOnline.Steam/SteamSns.cs:108-116`。

失败场景是中继或 Steam FindingRoute 在 8–12 秒内完成，客户端已进入合法建立过程却被 watchdog 关闭并重试。现有 `DelayedConnectTests` 覆盖“未连接时 ClientPump 不误关闭”，没有覆盖 OnlineRuntime 的 8 秒外层计时。

修复方向是统一使用 Pump JoinTimeout，或至少在 ClientPump 仍处于 WaitingForLink/HelloSent 且 SNS 未报告终止时延长 watchdog。补充延迟 9–11 秒的端到端测试。

#### R7 RejoinToken 生成但没有回传和校验

房主在 `HostSession.HandleJoinRequest` 生成并放入 `JoinAcceptedMsg`，见 `src/InariOnline.Core/Net/HostSession.cs:687-705`。客人每次 `SendJoin` 都发送空 `RejoinToken`，见 `src/InariOnline.Core/Net/ClientSession.cs:156-169`。房主 JoinRequest 处理路径没有 token 校验分支，见 `src/InariOnline.Core/Net/HostSession.cs:639-716`。

失败场景是依赖协议设计的跨进程或强杀后令牌恢复时，旧连接和新连接无法绑定。当前运行时实际依赖 Steam 成员、审批和新 JoinRequest，T-42 的同进程重连可以工作，但“令牌恢复”并未实现。

修复方向是把客户端保存的 token 传入重连 JoinRequest，房主按 SteamID、槽位和 token 绑定，并明确 token 失效和踢出策略。若当前版本不支持进程级 token 恢复，应从文档中移除该承诺并把 T-99 限定为 owner 迁移测试。

#### R8 T-91 要求的播放器创建日志缺失

`VoicePlayback.Create/Init` 只创建 `GameObject`、`AudioClip`、`AudioSource` 和 listener，见 `src/InariOnline.Mod/VoicePlayback.cs:20-66`，没有“语音播放器已创建”或“新建 AudioListener”日志。`VoiceEngine.PlayFrame` 只记录首帧解码成功，见 `src/InariOnline.Mod/VoiceEngine.cs:499-506`。

失败场景是按当前 T-91 验收观察日志时，播放器创建日志必然缺失，即使真实音频播放成功。

修复方向是在 `VoicePlayback.Init` 成功创建 clip/source 后记录播放器、采样率和 listener 状态，或同步修正文档和 T-91 验收项。

#### R9 无音频设备和设备切换缺少可观测状态

`VoiceEngine.ReadCapture` 对 `GetVoice` 返回 `NoData` 直接忽略，见 `src/InariOnline.Mod/VoiceEngine.cs:408-431`。`TickCapture` 先把状态设为 Recording/Idle，连续 NoData 不会转为 Unavailable，见 `src/InariOnline.Mod/VoiceEngine.cs:339-377`。`VoicePlayback.Init` 只在创建时读取 `AudioSettings.outputSampleRate`，见 `src/InariOnline.Mod/VoicePlayback.cs:39-46`，没有监听音频配置变化并重建 PCM/clip。

失败场景是系统禁用麦克风、拔除设备或切换输出采样率后，UI 仍可能显示正常但没有音频，或已有播放器继续使用旧采样率。

修复方向是对连续 NoData 设置超时并提示不可用，监听 `AudioSettings.OnAudioConfigurationChanged` 后重建播放链路。需要真实设备拔插和采样率切换测试。

### 低风险与观察项

- `VoiceEngine.SetSenderMuted` 只清空当前播放 PCM，见 `src/InariOnline.Mod/VoiceEngine.cs:235-244`。`VoiceReceiveSession.Tick` 在调用播放前就更新 `LastVoiceMs`，见 `src/InariOnline.Core/Protocol/VoiceReceiveSession.cs:117-134`。静音者仍可能在约 350ms 内显示为说话中，并继续占用接收/jitter 资源。建议静音时清 `LastVoiceMs` 或明确 HUD 语义。
- `VoiceEngine.EndRound` 重置 stream、router、frame/seq 和状态，但没有重置 `_loggedFirstPacket`、`_loggedFirstDecode`、`_loggedUnavailable`、`_decodeErrorLogs`，见 `src/InariOnline.Mod/VoiceEngine.cs:80-97`。跨回合诊断日志可能被旧回合抑制，建议按回合重置或在文档中说明计数语义。
- T-141 的全表失效回退需要补测。`Localization.Reload` 在语言目录没有可加载 JSON 时仍替换为空 `LanguageCatalog` 并把 `CurrentLocale` 设为 `en-US`，见 `src/InariOnline.Mod/Localization.cs:34-84`。普通 `Localization.T` 此时会返回原始 key，只有 `SystemChatMsg` 自身有固定英文安全回退。应确认“所有词表损坏/移除”时 UI 与网络系统消息的实际回退和日志。\n- T-140 的玩家聊天原文没有做富文本转义。`AddPlayerChatToLog` 直接保存原文，见 `src/InariOnline.Mod/OnlineRuntime.cs:580-585`，`DrawChatBoard` 把昵称和文本拼进带 `<color>` 标签的模板，见 `src/InariOnline.Mod/NetRunner.cs:707-710`。昵称或聊天中的 `<color>`、`<size>` 等标记可能改变显示，混合符号也可能不再按原文呈现。建议对玩家昵称和聊天文本统一转义，或关闭该控件的 rich text。\n- `HostSession.EndSession` 逐个发送 `SessionEnd` 时没有逐 peer 捕获，见 `src/InariOnline.Core/Net/HostSession.cs:1056-1064`。若传输实现抛异常，后续 `ClearRound/Closed` 可能中断。建议用 `try/finally` 保证会话状态清理，并加入关闭时失效 peer 测试。

## 测试缺口建议

1. 增加 `LobbyStateLifecycleTests`，驱动 HostSession 状态转换并断言 `io_state/io_join/SetLobbyJoinable` 的写入顺序。加入 Loading 中搜索、InGame 迟到加入和回大厅三条路径。
2. 增加迁移故障注入测试。覆盖 owner 已变更后 successor 崩溃、Steam owner 延迟、旧房主仍在线、审批成员存在、房主后来设置密码五种组合。
3. 为 `OnlineRuntime` 的 outer watchdog 增加可注入时钟和 9–11 秒 FindingRoute 场景。现有 Pump 单测无法捕获 8 秒外层逻辑。
4. 增加 gather integration harness，要求客人回传场景加载、落地成功或失败，禁止房主在客人确认前移动代理。
5. 为语音增加 SteamUser/AudioSettings 适配层测试或 Unity PlayMode 测试。至少覆盖播放器创建日志、NoData 超时、设备切换、静音 HUD 和回合重置。
6. 继续保留双端人工验收。T-75/T-76/T-80/T-91/T-99/T-102/T-103/T-127/T-136/T-140/T-145 需要真实 Steam 或硬件条件，现有 402 个核心测试不能替代这些观察。

## 已由代码或测试覆盖但仍未勾选的项目

- `CutsceneDeathCheckpointTests` 覆盖 T-26/T-27/T-28/T-114 的 barrier、超时、播放确认和释放逻辑。
- `LobbyAdmissionTests` 覆盖 T-39 的审批终态、同 nonce、密码和踢出策略。`LobbyHandoffTests`、`MigrationTests` 覆盖 T-101/T-102/T-104 的纯逻辑容量、owner、密码、踢出名单和回滚分支。
- `VoiceTests` 覆盖 T-75/T-76/T-78/T-80/T-81/T-82/T-91 的协议、分片、jitter、路由、roster、清理和 PCM 资源边界，但没有 SteamUser、AudioClip、真实麦克风或 HUD 集成。
- `RoundRecoveryTests`、`GuestSaveIsolationTests` 覆盖 T-133/T-134/T-135 的回合号、旧轮包、ReturnToLobby、加载失败、基线恢复和临时存档代次逻辑，但没有 Unity 原生写盘和场景加载。
- `LocalizationTests`、`SystemChatTests` 覆盖 T-136/T-137/T-140/T-141 的四语键表、系统消息历史重渲染、未知键安全回退、自动语言优先级、fr-FR 发现和坏文件隔离。
- `ShurikenFxTests` 覆盖 T-147 的 stamp、旧包、重复包、slot reuse、移除和异场景拒绝。真实 prefab、实体 anchor、BOSS 和远端箭头仍需手工观察。



