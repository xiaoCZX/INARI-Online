# 05 · 实现进度与验证记录（截至 2027-01-02）

> 对应代码：`src/`、`tests/`；基线与决策更新见 [04-risk-register.md](04-risk-register.md)；侦察事实见 [recon/00-recon-report.md](recon/00-recon-report.md)。

## 1. 一句话状态

当前产品版本为 **alpha-0.1.1**，使用协议 **v27 / Pump v3**。wire 兼容标识继续为 `0.1.0`，所以 alpha-0.1.0 与 alpha-0.1.1 可双向游玩普通战役。首领战仅在所有玩家都具备挑战能力时开放。Steam 合作房间默认容量为四名玩家，包含房主和最多三位客人。客人剧情、能力与重生点进度同步默认关闭，客人复制最新兼容本地档至临时存档 #99 后进入房主场景。

## 2. 已实现并验证

| 能力 | 位置 | 验证方式与结果 |
|---|---|---|
| 版本门禁（构建指纹 + 白名单） | `InariOnline.Core/GameBuild/*` | 单元测试 8 项；真实游戏启动日志：`242d918f09f6c2ed…` 命中白名单，`onlineEntryAvailable=True` |
| 死亡/复活规则（两种模式 + 死亡惩罚） | `Core/Rules/RespawnRuleEngine.cs` | 单元测试；默认 `RespawnAtLastRespawnPoint` + 惩罚（3s 起，每次 +2s，上限 30s） |
| 追赶传送（阈值 2、每小时 3 次、不强制；可选每存档次数/强制倒计时） | `Core/Rules/RespawnRuleEngine.cs`、`CatchUpTeleportOptions` | 单元测试 9 项（含 A 打 2 个记号/B 打 1 个的规格例） |
| 记号归属与引爆资格 | `Core/Rules/MarkOwnershipTracker.cs` + `Game/Patches/MarkPatches.cs` | 单元测试 + 真实游戏补丁 4/4 应用；A 2 个、B 1 个 → A/B 可引爆全部，C 不可；超时重置/引爆后清空 |
| 苦无归属（只能瞬移自己的苦无） | `Core/Rules/KunaiRegistry.cs` | 单元测试；游戏原生 `ShurikenObject.PlayerInGameEntity` 已有归属字段，克隆阶段接入 |
| 联机平衡（怪物血量/韧性条增幅，可选固定值或每加入一人，默认关闭） | `Core/Rules/CoopBalanceOptions.cs` | 单元测试 4 项 |
| 回环数据报泵 + LiteNetLib 隧道 | `Transport/HostPump.cs`、`ClientPump.cs`、`LiteNetTransport.cs` | 集成测试 8 项：1 房主 + 2 客人经真实回环 UDP + LiteNetLib，5 个通道、8KB 可靠分片、拒绝原因、超长包丢弃、断开释放、错误 key 拒绝 |
| 大厅创建/搜索/加入/邀请/富状态 | `Steam/SteamLobbyService.cs` | 真实游戏内曾创建 2 人大厅成功；alpha-0.1.0 默认容量为 4 人，搜索/加入代码路径已编译但**未做双账号实测** |
| SNS P2P 监听/连接 | `Steam/SteamSns.cs` | 真实游戏内 `CreateListenSocketP2P` 成功（句柄 131073）；中继状态变为 Current；客人 `ConnectP2P` 待双账号实测 |
| 像素风 UI + Zpix | `Mod/PixelTheme.cs`、`NetRunner.cs`、`assets/fonts/zpix.ttf` | 字体加载成功（`fontNames=Zpix/…`）；截图确认 F9 面板可显示（新版像素主题界面已部署到 `.tools/game-run`，待再次截图确认视觉细节） |
| 自动化测试 | `tests/InariOnline.Tests` | `dotnet test`：**50 通过 / 0 失败** |

> **通道语义实测修正**：LiteNetLib 1.3.5 的 `DeliveryMethod.Unreliable` 不携带通道号（总在通道 0 收到）。因此快照与输入的不可靠数据改用 `DeliveryMethod.Sequenced`（不可靠、按通道去重保序、旧包丢弃），映射到 `TransportDelivery.UnreliableSequenced`。协议文档已同步。

## 3. 规则默认值（已写入配置，游戏内执行待接入）

| 规则 | 默认 | 配置键（`BepInEx/config/io.inari.online.cfg`） |
|---|---|---|
| 房间容量 | **默认四人，范围二至四人**；房主可调低新房间容量 | `Network.MaxPlayers` |
| 剧情同步 | **默认关闭**；客人复制自己最新本地进度到 #99，没有兼容本地档时使用全新临时档；客人仍会进入房主场景并完成首次位置对齐。开启时同步房主剧情、能力和重生点并对齐位置 | `Story.SyncStoryWithHost` |
| 死亡模式 | **模式 2：在上一（最新激活的）重生点复活** | `Rules.DeathMode = RespawnAtLastRespawnPoint` |
| 死亡惩罚 | **开启**：第 1 次 3s，同一重生点周期每多死一次 +2s，上限 30s；激活新重生点后重置 | `Rules.DeathPenalty.*` |
| 模式 1 | 可选（观战到新重生点激活） | `Rules.DeathMode = SpectateUntilNextRespawnPoint` |
| 追赶传送 | **开启**；落后（相对最新重生点）≥ 2 个重生点可主动传送；**每人每小时 3 次**（滚动 3600s 窗口） | `Rules.CatchUp.*` |
| 追赶传送次数模式 | `PerHour`（可选 `PerSave` 每存档/每轮流程、`None` 不限） | `Rules.CatchUp.LimitMode`、`PerHourLimit=3`、`PerSaveLimit=3` |
| 强制传送 | **默认关闭**；开启后落后**超过** `N=3` 个重生点触发 10s 倒计时，归零强制传送到最新重生点（不消耗主动次数；差距缩小/死亡/主动传送会取消） | `Rules.CatchUp.ForceTeleport.*` |
| 联机平衡 | **默认关闭**；开启后模式 `PerAdditionalPlayer`（每多 1 名客人）或 `Fixed`（固定值），血量/韧性可分别用 `Percent` 或 `Flat`；示例默认值：每人 +50% 血量、+25% 韧性 | `Rules.CoopBalance.*` |
| 记号 | 每个目标上限 3 个，全队可见；引爆者必须在该目标上拥有 ≥ 1 个记号；引爆清空全部 | 代码常量 `MarkOwnershipTracker.MaxMarksPerTarget = 3` |
| 苦无 | 只有投掷者能瞬移到自己的苦无；瞬移到扎在敌人身上的己方苦无时给该敌人打上归属自己的记号 | `KunaiRegistry` |

**追赶传送的语义约定**（实现与测试一致）：

- 重生点编号：起点区域为 0，每次激活新的 Hub 递增 1..N；重访旧点不重置死亡计数、不触发追赶。
- 玩家所在重生点：存活玩家在激活新点时更新（触发者 = 新点）；其余存活玩家保持原编号，直到自己到达新点、主动/强制传送，或死亡后在最新点复活（模式 2 死亡复活后也视为到达最新点）。
- 新重生点激活时：所有死亡玩家立即在新点复活；全员死亡计数清零；强制倒计时取消。
- “相差两个以上”→ 阈值 `GapThreshold=2`（≥2 可传）；“超过 N 个”→ 强制阈值严格大于 N。

## 3.5 M4 / M5 进展（2026-12-28 追加）

**M4 协议与网络核心（已完成，28 项新测试）**
- `Core/Protocol`：二进制编解码（控制/输入/快照/基线/实体与事件消息，小端、长度前缀、严格边界与数量上限；截断/恶意 count 均被拒绝）。
- `Core/Net`：`HostSession`（Join 校验与拒绝原因、Ready/Load 屏障、StartSession、输入消费、20Hz 快照与字节预算裁剪、事件/基线下发、Kick/EndSession、加载超时踢人）与 `ClientSession`（Join、Ready、BeginLoad 自动 LoadComplete、输入冗余帧、快照旧包丢弃、快照看门狗触发 StateSyncRequest、基线重组应用、RTT）。
- `InputBuffer`（最新样本消费、250ms 重复/中性回退、序号回绕）、`BaselineReassembler`（乱序/重复/缺片超时/CRC 校验）、`Crc32`。
- 测试：`NetworkCoreTests.cs`、`SessionFlowTests.cs`；总计 **78 通过 / 0 失败**。
- 真实链路适配（已完成）：`Transport/HostPacketAdapter`、`ClientPacketAdapter` 把回环泵 + LiteNetLib 的 `NetPeer` 映射为会话层 `IPacketTransport`；新增端到端测试 `EndToEndTunnelSessionTests`（会话→适配器→回环泵→真实回环 UDP→LiteNetLib→对端），完整走通 Join/Ready/BeginLoad/LoadComplete/StartSession/基线/输入/快照。
- 端到端测试发现并修复两个真实问题：① 基线改为可靠有序（原先可靠无序会让 End 先于分片/Begin 到达导致重组不完成）；② 分片每次到达后都检查是否已收齐。总计 **79 通过 / 0 失败**。
- 尚未接入：`OnlineRuntime` 把建立的隧道切换为 `HostSession`/`ClientSession` + 真实游戏适配器（当前隧道只做到握手与通道验证）。

**M5 角色、输入与克隆（进行中）**
- 已实现（编译通过，部分实机验证）：
  - `Game/Input/InputSampler`：把本地 `PlayerInputController` 采样为 `InputSample`（移动/跳跃/潜行/蓄力为按住状态，攻击/投掷/冲刺/技能等为 `OnInputAction` 按下沿）。
  - `Game/Input/RemoteInputApplier`：反射调用原生 `Handle*` 私有处理器/属性 setter，把网络输入注入“已断开全局 InputManager 订阅”的 `PlayerInputController`。
  - `Game/Coop/PlayerCloneService`：`Instantiate` 房主 `PlayerStateMachine` 克隆体 → 禁用相机/AudioListener/Cinemachine → 手动 `OnDisable` 解除克隆体与全局 InputManager 的订阅 → 注册为 `P1`。
  - 调试实验：游戏关卡内按 `F7` 生成 P1 克隆并施加脚本输入（左右走/周期跳/攻击/冲刺），`F6` 清除；`Debug.AutoExperimentClone` 可自动触发（已修正为仅在 `PlayMode.GameMode` 生效）。实测日志确认可克隆成功且无异常；但**克隆体能否完整跟随原生移动/战斗状态机行动、以及硬编码房主玩家的访问点（`ShurikenComponent.player`、弱点上限、爆炸音效/镜头等）导致的偏差，仍需人工在关卡内验收**。
- 未完成：客人本地权威门（屏蔽本地世界模拟）、本地移动预测/误差纠偏、把克隆与 `HostSession`/`ClientSession` 接通、修正上述单玩家硬编码访问点。

**Zpix 像素字体（已改为位图图集方案）**
- 实测 Unity 6 下 `Font.CreateDynamicFontFromOSFont` 对私有/用户级字体不可用（文字不渲染/行高为 0）。改为 `tools/bake_zpix_atlas.py` 预烘焙 7544 字形的 `zpix-atlas.png` + `.tsv`，由 `ZpixBitmapFont` 用 `GUI.DrawTextureWithTexCoords` 逐字绘制；无需安装系统字体。
- 已截图确认 F8/F9 面板以 Zpix 像素字体 + 像素边框正常显示。`assets/fonts/zpix.ttf` 仅作为烘焙源保留，运行时不再加载。

## 3.6 UI 与邀请体验修正（2026-12-28 晚）

- **默认不弹窗**：联机大厅与诊断面板启动时均隐藏；左上角常驻一个半透明像素风按钮“联机 F8”，点击或按 `F8` 打开大厅，`F9` 打开诊断。
- **字号放大**：正文字号 2x（24px 像素字形）、标题 3x（36px），窗口加宽到 924px；Zpx 位图字体，实机截图确认清晰可读。
- **玩家界面去技术化**：大厅只保留“创建房间/搜索房间/加入码/邀请好友/复制加入码/房间成员/友好状态”；版本指纹、SteamID、nonce、补丁名、回环泵/LiteNetLib 等技术信息全部移到 F9 诊断面板（默认隐藏）与日志。
- **无 Steam 覆盖层时的邀请方案**：
  - 房主点“邀请好友”打开 UI 内好友列表（`GetFriendCount/GetFriendByIndex/GetFriendPersonaName/GetFriendGamePlayed`，正在玩 INARI 的好友排前），点“邀请”调用 `SteamFriends.InviteUserToGame(friend, "+connect_lobby <lobbyId>")`，不依赖覆盖层；
  - 好友在 Steam 中接受邀请：游戏运行中走 `GameLobbyJoinRequested_t` 回调自动加入；游戏未运行则由 Steam 带 `+connect_lobby <id>` 启动，插件解析启动参数自动加入；
  - 另提供“复制加入码 / 输入加入码加入”：房主复制大厅 ID，好友在大厅界面粘贴后点“加入”（走 `JoinLobby` + `io_proto/io_game` 版本校验）。
- 用户截图已确认：游戏关卡内按 `F7` 生成的 P1 克隆体可见、可被脚本输入驱动移动与攻击（E1/E2 初步通过）；仍需修正单玩家硬编码访问点并接入网络输入。

## 3.7 双机实测 bug 修复（2026-12-29）

- **好友列表误报离线**：游戏本身不请求好友信息，`GetFriendPersonaState` 本地缓存为空导致在线好友显示“离线”。改为对每位好友 `RequestUserInformation` + `RequestFriendRichPresence`，监听 `PersonaStateChange_t`，好友列表打开期间每秒刷新；状态返回前显示“获取状态中…”，邀请按钮始终可用。
- **客人隧道秒断（`sns-closed`）**：真实 Steam P2P 的 `ConnectP2P` 会先经历 Connecting/FindingRoute（`IsConnected=false` 但未关闭），旧 `ClientPump.Poll` 把它误判为已断开，导致 `ClientSession` 永远等不到隧道（日志表现为 `客人隧道关闭：sns-closed` 出现在 `FindingRoute -> Connected` 之前）。新增 `ISnsLink.IsClosed` 区分“建立中”和“已关闭”，ClientPump 在建立中只等待；新增 `DelayedConnectTests` 回归测试。
- 客人侧增加 20 秒建连超时与失败/断开的中文状态提示，并显示在大厅界面。
- “复制加入码”增加醒目提示；Steam 加入失败原因（如房间不存在/已关闭、已满、未开放）映射为中文并显示。
- 测试总数：**81 通过 / 0 失败**。

## 3.8 会话层接入与“房主进游戏 → 客人自动进入”（2026-12-29）

- 真实隧道之上接入 `HostSession`/`ClientSession`：`CoopHostGame` / `CoopClientGame` 实现 `IHostGame`/`IClientGame`，`HostPacketAdapter`/`ClientPacketAdapter` 驱动。
- **房主进入游戏检测**：`OnlineRuntime.Poll` 检测房主 `PlayMode == GameMode` → `HostSession.BeginLoad(sceneName)`（若客人尚未完成会话加入则挂起，待 `PlayerJoined` 后触发）→ 客人 `ClientSession` 收到 `BeginLoad` → `CoopClientGame.AutoEnterGame`：有本地存档则 `GameManager.MainMenu2MoveScene(slot)` 续玩，无存档则发布 `GameStartScenarioEvent(0, Normal)` 开新档 → `LoadComplete` → `StartSession`。
- **输入链路**：房主 `OnSessionStarted` 为已加入客人 `PlayerCloneService.Spawn` 克隆角色；客人 `CoopClientGame.SampleInput` 用 `InputSampler` 采样本地玩家输入 → `InputFrame` → 房主 `InputBuffer` → `RemoteInputApplier` 注入克隆体。即房主世界里会出现由客人真实操作驱动的角色。
- **已知限制**：客人端仍运行自己的单机世界（权威门/傀儡表现/世界同步未做）；客人自动进入的是客人本地存档/新档，与房主进度不一定相同；敌人/投射物/机关未同步（M6）；客人端输入预测/纠偏未做。日志新增 `[Session]`、`[NetGame]` 前缀便于两端联调。

## 3.9 场景同步、召集/前往BOSS战、剧情设置（2026-12-29，协议 v2）

- **场景同步**：房主基线改为 `OutGameData.CurrentSceneName`（当前关卡场景名）；客人收到基线后若本地场景不同，在游戏模式下调用 `GameManager.MoveScene(hostScene, false, true)` 切换场景；每次快照用客人在房主世界的克隆体位置对齐客人本地角色（首次偏差 >0.5 单位立即 `OnTeleport`，之后 >3 单位且 1.5 秒冷却才纠偏）。
- **召集 / 前往BOSS战（房主权威）**：`Core/Rules/GatherRuleEngine`（单元测试覆盖：单召集、15 秒过期、BOSS 战中的玩家不接收/不能接受、目标顺序 0>1>2>3）＋协议消息 `GatherRequest/Invite/Response/Resolved/State`、`BossGoRequest`；`CoopWorldQuery` 通过 `BossBlackboard.IsBossStarted + BossArena.Contains` 计算谁在 BOSS 战中；游戏内 HUD 显示“召集队友 / 召集进行中 Ns / 前往 BOSS 战 / 同意前往 / 拒绝”与提示。
- **剧情设置（UI/规则/协议已加，游戏过场钩子待接）**：
  - 个人开关 `Story.SyncStoryWithHost`（默认关）：大厅内可切换；开启时自动跳过房主已看过的剧情并同步房主能力，关闭时保留客人自己的剧情与能力进度。
  - 房间规则 `Story.CoopCutsceneAllPlayers`（默认关，只取房主设置，写入 `SessionRules` 并随 JoinAccepted/StartSession 下发；协议 v2）：大厅内房主可切换；`CutsceneSyncMsg` 协议已预留。
  - 本轮只完成了设置/规则/协议与 UI；实际跳过/全员同时播放过场需要接入游戏的 `ScenarioManager/TimelineModulePlayer.Skip()` 流程，尚未接入。
- 协议版本升级为 **2**（`GameBuildCatalog.ProtocolVersion = 2`、`PluginInfo.ProtocolVersion = 2`）；旧包与新包不能互通。测试总数 **90 通过 / 0 失败**。

## 3.10 场景重复切场景修复、留言板与头顶名牌（2026-12-29）

- **客人重复播放上一个剧情动画**：根因是客人端 `OutGameData.CurrentSceneName` 为空，旧的场景同步逻辑认为“本地场景 ≠ 房主场景”，每 5 秒重复调用 `GameManager.MoveScene(房主场景)`，每次切场景都会重播一次进入场景的剧情。改为每个房主场景只主动调用一次 `MoveScene`，之后用 `SceneManager.GetSceneByName(hostScene).isLoaded` 判断是否加载完成；只有房主场景变化时才再次切换。加载完成后才允许用快照对齐客人本地角色位置。
- **F8 循环**：隐藏 → 房间面板 → 留言板 → 隐藏。`T` 键随时打开输入框（自动切到留言板并暂停本地角色输入，Enter 发送、Esc 取消）。
- **留言板**：无边框、无背景，无消息时不显示任何内容；消息 60 秒留存、最多最新 20 条，新消息把旧消息顶上去（底部对齐）；每条消息左侧白色竖杠，格式为 `<玩家名（按房间序号固定配色）> 消息（白色）`；系统消息（加入/离开房间、连接、房主开始游戏、进入游戏等）以“系统”名义混排。
- **头顶名牌**：房主世界（自己+客人克隆体）与客人本地角色头顶显示彩色名字 + 右侧四格信号（半透明灰底，跟随角色）；信号按 60/120/220ms 阈值取 4/3/2/1 格（房主=4 格，客人克隆按 LNL RTT，客人本机按 ClientSession RTT）。
- **头顶消息**：玩家发送的留言同时以该玩家颜色在其角色头顶显示 10 秒，跟随角色移动。
- 协议新增 `ChatSend(0x67)` / `ChatBroadcast(0x68)`；测试新增 ChatLog/留言编解码，共 **92 通过 / 0 失败**。

## 3.11 剧情同步改为“仅在客人加入房间时执行一次”（2026-12-29）

- 移除“全员共同剧情”房间功能与界面入口（`CoopCutsceneAllPlayers` 字段仅保留兼容，不再生效）；不再做“全员触发后同时播放剧情”的持续同步。
- **剧情与房主同步**（个人开关，默认关）只在客人加入房间/开局时执行一次：
  1. 房主在客人加入时生成 `StorySyncMsg`（场景、重生点坐标 `OutGameData.SpawnPoint`（为零时用房主当前位置）、房主 `InGameData` 中所有 `*_IsPlayed=true` 的时间线记录键），随基线后通过控制通道发送一次；
  2. 客人开启该开关时：自动进入游戏改用“载入本地存档 → 写入房主已播放剧情记录（`SaveInGameDataPartial`）→ 把本地 `SpawnPoint` 设为房主位置并保存 → 直接 `MoveScene(房主场景)`”，游戏原生 `SkipsAutoPlayForSavedSpawn`（`SpawnPoint != zero`）与已播放记录会让入场/已看过的剧情自动跳过；加载完成后由快照对齐把客人角色传送到房主克隆体（房主位置）并开始输入同步；
  3. 客人关闭该开关时：忽略剧情记录与跳过，仅保留必要的场景/位置同步（仍可正常操作同步）。
- 新增协议消息 `StorySyncData(0x69)`；日志前缀 `[StorySync]`。

## 3.12 剧情同步只在加入时一次；恢复“全员共同剧情”（2026-12-29）

- **“剧情与房主同步”只在客人首次加入房间/开局时执行一次**：房主后续切换场景不再把客人拉过去（`ApplyBaseline` 在 `_joinSyncCompleted` 后忽略房主场景变化）；快照位置对齐只做首次一次（把客人传到房主身边），之后不再用快照拉客人位置，避免进度领先的客人被传回房主处。
- **恢复“全员共同剧情”开关与功能**：房主大厅可切换（默认关，只取房主设置，写入 `SessionRules.CoopCutsceneAllPlayers`）；客人端只读显示。
  - 实现：Harmony 后置补丁 `TimelineModulePlayer.Play`（可选补丁，已实测 OK，共 5 个补丁）→ `CutsceneSync.NotifyLocalPlayed` 上报剧情 key（Timeline ID 或层级路径）；房主用 `CutsceneSync.PlayRemote(key)` 本地播放并广播 `CutsceneSyncMsg(Action=0)`，客人收到后在本地 `Resources.FindObjectsOfTypeAll<TimelineModulePlayer>()` 找到同 ID 的剧情调用 `Play()` 同时播放；客人本地触发时通过 `CutsceneTriggerMsg(0x6A)` 上报房主统一广播。远程播放加抑制标记防止回环；仅过场类时间线（CutSceneMode/InGameCutSceneMode/FreeCutSceneMode）参与同步。
  - 限制：找不到同 ID 剧情（双方不在同一场景/该剧情不在本地场景中）时只记录日志；各玩家可自行手动跳过本地过场，暂不强制同步“跳过”动作。

## 3.13 退出存档/主菜单名牌、房主退出联动、客人看到房主角色（2026-12-29）

- **主菜单残留名牌**：`DrawNameplates` 现在只在 `PlayMode == GameMode` 且对象激活时绘制；退出存档/回主菜单/加载中不再显示玩家名字、信号与气泡。
- **房主退出存档 → 客人自动退出**：房主端检测到 `GameMode → MenuMode`（退出存档回主菜单）时向客人发 `SessionEnd("房主结束了游戏")` + 系统留言，0.8 秒后关闭房间；客人收到会话结束/连接关闭后在游戏中自动发布 `GameInGame2MainMenuScenarioEvent` 回到主菜单，并自动离开房间。房主直接关闭游戏进程时，客人由 SNS 断开触发同样的自动退出。
- **客人端显示房主操控的角色**：`CoopRemotePlayerView` 在客人端克隆一个只做显示的房主角色镜像（关闭玩法/输入/碰撞/物理/相机，仅保留外观），位置/朝向由快照 `PlayerId=0` 驱动；房主名牌、四格信号与发言气泡也显示在这个镜像角色头顶。客人离开/会话结束/退出存档时销毁镜像。
- 场景/位置同步、全员共同剧情等保持 3.12 的行为；测试 92 通过。现行构建默认仅产出文件，部署方式见第 5 节。

## 3.14 标题页名牌、房主角色名牌、房间保留与“进入游戏”按钮（2026-12-29）

- **标题页残留名牌**：额外用 `GameManager.IsGameMode()`（排除加载中）+ 主菜单场景已加载检测来隐藏名牌；退出存档/标题页不再显示名字与信号。
- **客人端房主角色名牌**：`GetPlayerDisplayName(0)` 在客人端改为从大厅成员数据按槽位 0（或房主成员）读取房主昵称，不再错误返回客人本机昵称；颜色仍为房主金色，信号条使用与房主连接的 RTT。
- **房间保留**：房主退出存档回标题时改为 `HostSession.SuspendSessionToLobby`（发送 `ReturnToLobby(0x6B)`，会话回到 Lobby、保留隧道与已加入玩家、清理本轮克隆角色 `CoopHostGame.ResetRound`），**不再关闭房间**；客人收到后自动退出存档回标题并重置本轮同步状态，但**留在房间**（不再自动离开）。房主再次进入游戏会重新 `BeginLoad`，客人自动进入；若客人手动退出了存档留在标题而房主已在游戏中，联机面板（F8）会显示 **“进入游戏”** 按钮，点击后重新进入房主场景并做一次剧情/位置同步。
- 仅在房主主动“关闭房间”或退出游戏进程（SNS 断开）时，客人才自动退出存档并离开房间。

## 3.15 客人回标题房主侧隐藏模型、独立设置页（2026-12-29）

- **客人退出存档回标题后房主侧仍显示客人模型**：新增 `PlayerPresence(0x6C)`（客人→房主）上报“进入游戏 / 退出存档回标题”。房主 `CoopHostGame.SetPlayerPresent`：false 时移除该客人的克隆角色并停止同步其输入（保留房间成员与槽位）；true 时若房主在游戏中重新生成克隆角色；`StartSession` 只为在场客人生成克隆。客人点击“进入游戏”重新进入关卡后自动恢复。
- **独立设置页**：房间面板内新增“设置”按钮（所有角色都可见，客人同样可改个人设置）进入设置页（`_f8Mode=3`，F8 直接关闭/返回）；三个分页：
  - 界面/剧情：联机面板字号（1x/2x/3x 循环）、留言板字号（1x/2x/3x 循环）、剧情与房主同步、全员共同剧情（房主设置）；字号立即生效并保存到 `BepInEx/config/io.inari.online.cfg` 的 `[Ui]`。
  - 死亡/追赶：死亡模式、死亡惩罚开关、首次等待/每次增加/等待上限、追赶传送开关、相差重生点数、次数限制模式、每小时/每存档次数、强制传送开关/阈值/倒计时（带 - / + 步进）。
  - 联机平衡：开关、增幅方式（固定/每多1人）、血量/韧性单位（百分比/固定值）、固定或每人增幅数值（- / + 步进 5）与当前效果预览。
  - 房主修改房间规则时同步调用 `HostSession.SetRules`（新加入/下一轮生效）。
- 所有 UI 布局行高/按钮高度随面板字号自适应（1x=42px、2x=54px、3x=66px 按钮高度；两行成员框按字号计算）；留言板输入框高度与历史区域随留言板字号自适应。

## 3.16 剧情同步附带游戏功能（能力解锁）同步（2026-12-29，协议 v3）

- **问题**：仅同步已播放剧情时，客人跳过了初生点教程，缺少“投掷苦无”等教程解锁能力（以及后续特殊苦无）。
- **解决**：`StorySyncMsg` 扩展并随加入同步一次发送房主 `OutGameData` 的能力状态：
  - `PlayerSkills`（技能位掩码，含 NormalShuriken 投掷苦无、Laido、Projectile/ShurikenBlow/Explosive/Guided/Shard/Chain/Transfer 等特殊苦无）、`EquippedSkills`（装备槽）、难度；
  - `UnlockedShopItemIds`、`CollectedItemIds`、`CollectedHiddenIds`、`SeenTutorialStepIds`、`UnlockedHubIDs`、`EnteredZones`。
  - 客人开启“剧情与房主同步”时写入本地 `OutGameData` 并保存，然后**再次 `LoadSlot(slot)`** 让 `RestoreSlotSession → RehydrateSkillsFromSave` 把同步后的技能/装备恢复到运行时（否则只写存档不生效）；房主/客人日志输出技能掩码、是否含投掷苦无、装备槽与各集合数量。
- 协议版本升级为 **3**（旧包不互通）；新增 `StorySyncCodecTests`，共 **93 通过 / 0 失败**。
- 新增 [docs/06-待测试清单.md](06-待测试清单.md)：把今晚所有未实机验证/半验证项按场景编号整理，明早逐项测试。

## 3.17 能力解锁同步竞态修复、设置分页可点击、UI 随字号整体缩放（2026-12-29）

- **同步后能力仍未解锁**：根因是 `DataManager.SaveOutGameData()` / 写盘是异步的，之前写入同步数据后立刻 `LoadSlot(slot)` 想重建技能，结果从磁盘读回了旧数据把内存中刚同步的解锁覆盖掉。改为不再立刻读盘：修改内存 `OutGameData`（技能位掩码/装备槽/掉落与教程/重生点等）后直接调用 `PlayerStateMachine.ResetForSlotChange()` + `RehydrateSkillsFromSave()`，用内存数据立即重绑 `BoundSkillRegistry` 与 `SkillSlotManager`（投掷苦无/特殊苦无等）。磁盘保存仍由 `SaveOutGameData`/`SaveInGameDataPartial` 异步完成，供下次读档使用。
- **设置页后两个分页点不了**：三个分页按钮之前把“当前是否选中”误传成了 `enabled` 参数，导致未选中的分页被禁用。改为按钮始终可用，当前分页文字前加 `◆` 标记。
- **字号缩小后 UI 没跟着缩小**：整个联机面板布局按 `U = 面板字号/2` 等比缩放：窗口宽度（1x:462 / 2x:924 / 3x:1386 左右）、按钮高度（34/54/74）、行距、Box 内边距、成员/好友行高、输入框、列间距、固定宽度按钮，以及留言板宽度/输入框/竖杠随留言板字号缩放；标题字号 1x 时自动降为 2 倍（24px）。窗口位置不变，高度按内容自动适应。
- 测试仍为 **93 通过 / 0 失败**。

## 3.18 客人端体力条、房主镜像特殊状态（爬墙等）（2026-12-29）

- **客人端体力条未显示**：`PlayerStaminaUI.ShowStaminaGauge()` 只有在 `OutGameData` 触发 `ModelEventType.SkillChanged / Init` 时才把体力条显示出来；剧情同步写入技能后没有通知模型。现在 `ApplyStoryDataToLocalSave` 写入后调用 `og.OnEvent(ModelEventType.SkillChanged)`，体力条（以及监听技能变化的 HUD）会随同步后的 NormalShuriken 解锁显示。
- **爬墙等特殊状态不同步**：客人端房主镜像（`CoopRemotePlayerView`）之前只跟随位置/翻转。现在按快照里的 `PlayerStateType`（`State` 字段）驱动镜像的 `CustomAnimator`：
  - 爬墙（Climb）按 `VelY` 触发 `ClimbUp / ClimbDown / ClimbIdle`；LedgeClimb、Jump、AirJump、FallLoop、Land、Dash、NormalAttack、JumpAttack、ThrowStand、ShurikenDash、Sit、Dead、StaminaDrainAttack、Assassination 等均映射到原生 `AnimationParameter` 触发器；
  - 位置跟随插值系数提高到 0.72，减少 20Hz 快照下在窄墙面上的滞后。
  - 限制：客人本地自己操控的角色仍运行客人本地单机世界（复杂地形/机关不同步时可能状态不同）；这里同步的是客人端显示的“房主操控角色镜像”。
- 测试 93 通过 / 0 失败。

## 3.19 连接稳定性：自动重试、迟到加入、避免误退房间（2026-12-29）

- 日志 `Connecting -> ProblemDetectedLocally` 表示 Steam P2P 首次建连失败（网络/NAT/中继波动或房主监听尚未就绪）。旧实现一次失败就关闭隧道、20 秒后放弃，并且客人随后检测到大厅所有权变化就离开房间；如果房主当时也退出/关闭了房间，旧加入码就会一直 `DoesntExist`。
- 修复：
  1. **自动重试**：SNS 建连失败/超时（本次尝试超时从 20 秒缩短为 8 秒）、LNL 断开、可恢复的握手拒绝（满员/ID 暂被旧连接占用/内部错误）时，不离开房间，1.5 秒后自动重建 SNS+ClientPump+ClientSession 重试，最多 6 次（`[Tunnel] 自动重试连接房主（第 n/6 次尝试）`）；版本/大厅/成员等永久性拒绝不重试。
  2. **迟到加入**：房主已在游戏中（`InGame`）时不再拒绝新客人；`HostSession` 接受加入并补发 `JoinAccepted + StartSession + 基线 + 剧情/能力同步`，客人 `ClientSession` 进入会话 InGame 状态；客人仍在标题页时联机面板显示“进入游戏”，点击后走原有加入同步流程进入房主场景。加载/切换过程中仍拒绝。
  3. **不误退房间**：`IsHostStillOwner()` 在取不到 owner（Steam 抖动）时视为“未知，继续等待”；客人需连续 2 个检查周期（约 4 秒）确认 owner 变化才判定房主离开。
- 单测更新：`Join_During_InGame_Is_Accepted_As_LateJoin_With_StartSession_And_Baseline`；仍为 **93 通过 / 0 失败**。
- 注意：如果房主真的关闭房间/退出游戏/换新房间，旧加入码对应的大厅已被 Steam 销毁（`DoesntExist` 属正常），需要用房主当前新的加入码或重新邀请。

## 3.20 房间公开/私密、可选密码、房主踢人（2026-12-29，协议 v4）

- **可见性**：房主创建房间时可选择“公开”或“私密”（默认私密）：公开=Steam 大厅类型 `Public`，写入大厅数据 `io_vis=public`，会出现在联机面板“可加入的房间”列表；私密=`FriendsOnly`，不进入列表，仅好友邀请/加入码。房间面板“设置 → 房间”可随时切换（`SetLobbyType` + 更新 `io_vis`），并广播系统留言。
- **大厅列表**：`SearchAsync` 只返回 `io_vis=public` 的同协议/同游戏版本房间，展示 `房主名 · 当前人数/上限 · 等待中/游戏中 · 加密/无密码`；打开联机面板（未进房间）时每 6 秒自动刷新一次，人数实时更新。
- **密码**：可选；房主创建前或建房后设置/修改/清除密码（最少 0 字节表示无密码）。大厅数据保存 `io_pw = hex(SHA256(UTF8(密码) + sessionNonce[LE8])[0..8])`（`RoomPassword.ComputeProof`），不传明文；加入者在 `OnLobbyEnter` 核对：缺失/错误时自动 `LeaveLobby` 并提示“该房间已加密，请输入房间密码”/“房间密码错误，请重新输入”，UI 弹出像素风密码输入框（`*` 掩码，Enter 确认/Esc 取消，输入时暂停角色操作）。大厅层通过后，会话层 `JoinRequestMsg` 还携带 8 字节 `PasswordProof`，`HostSession` 以 `RequiredPasswordProof` 校验（不符拒绝 `InvalidPassword`），防止绕过大厅直接进隧道。
- **加入方式**：列表里无密码房间点“加入”直接进入；加密房间点“加入”先弹密码框。加入码加入加密房间同样会弹密码框。
- **踢人**：房主在房间成员列表每行右侧看到“踢出”按钮 → `HostSession.Kick` 发送 `Kick` 消息 + 断开 LNL/SNS 隧道，并把 SteamID 加入本次房间黑名单（`LobbyValidator` 拒绝其重新握手），系统留言广播“xxx 已被房主移出房间”；被踢客人自动退出存档并离开房间，状态显示“你已被房主移出房间”。重新创建房间时清空黑名单。
- 协议版本升至 **v4**（`JoinRequestMsg` 增加 PasswordProof），**两台电脑必须同时更新**。
- 单测新增 `RoomAccessTests`（密码证明、缺/错密码拒绝、正确密码加入与清除密码、踢人通知与移除），共 **97 通过 / 0 失败**。
- 注意：Steam 大厅不支持“房主强制移除成员”，被踢客人依赖客户端收到 Kick 后主动 `LeaveLobby`；若对方断线/异常，房主侧仍通过黑名单阻止其重连，成员列表会在 Steam 超时后消失。

## 3.21 位置持续对齐、爬墙/天花板镜像动画、客人切场景不再掉房间（2026-12-29，协议 v5）

- **客人本地角色位置不同步**（房主视角客人在右、客人视角自己在左）：客人本地角色由本地输入模拟，房主侧克隆体由同一输入在房主世界模拟（权威），两边碰撞/地形/时机差异会累积错位。
  - 修复：`CoopClientGame.SyncLocalPlayerFromSnapshot` 在首次加入对齐后不再“完全不管”，而是每次快照使用 `PlayerId=本地玩家` 的权威克隆体位置做持续对齐：偏差 > 0.8 时按 18% 平滑收敛（20Hz 快照，避免延迟导致明显橡皮筋），偏差 > 3.0 时直接 `OnTeleport` 传送；只在客人本地场景 == 房主当前场景时生效，走不同场景（领先/落后）时不做位置对齐。日志关键字 `[PosSync]`。
- **房主镜像爬墙/倒挂动画**：旧实现只在 `State` 变化时触发一次，挂墙静止后仍循环“上爬”，天花板也只会播竖直攀爬。
  - 修复：快照 `PlayerSnapshot` 新增 `ClimbMode` 字节（`ComputeClimbMode` 复刻游戏 `PlayerClimbState` 判定：1 上爬 2 下滑 3 墙角 4 挂墙静止 5 天花板静止 6 天花板移动 7 墙上→天花板过渡 8 天花板→墙过渡）；`CoopRemotePlayerView` 每次快照按 `State+ClimbMode` 触发对应动画（`ClimbUp/ClimbDown/ClimbCorner/ClimbIdle/ClimbCeiling/CeilingMove/WallToCeilChange/CeilToWallChange`），静止挂墙播 `ClimbIdle`，倒挂静止/移动播 `ClimbCeiling/CeilingMove`。客人本地场景与房主不同时不显示房主镜像（含名牌）。
- **客人切换场景时掉出房间**：日志显示客人切换场景时 LNL 5 秒超时 → `ClientSession` 以 `Timeout` 关闭 → 旧逻辑把任何会话结束都当成“房主退出”，自动退出存档并离开大厅（重连逻辑还没机会生效）。
  - 修复：
    1. LiteNetLib `DisconnectTimeout` 从 5s 放宽到 15s，减少加载卡顿造成的误判断线。
    2. 传输层 `Timeout/TransportClosed` 不再等同会话结束：客人保持当前存档与房间、状态“连接暂时中断，正在自动重连……”，走原有 1.5s×6 次自动重连；重连成功后进入“重连恢复模式”（`IsRejoin`）：迟到加入重新建立会话/快照，但**不重复剧情/能力同步、不切场景、不把领先的客人拉回房主场景**；房主在客人断线瞬间记录克隆体位置，`Timeout/TransportClosed` 重连时 `SpawnAt` 回到断线前位置附近（`[NetGame] 客人 P1 断线重连：按断线前位置 … 恢复克隆角色`）。被踢/房主结束/关闭房间仍按原逻辑退出存档并离开房间。
- 协议版本升至 **v5**（快照新增 ClimbMode 字段），两端需同时更新。
- 单测仍为 **97 通过 / 0 失败**（快照编解码测试覆盖新字段）。

## 3.22 角色权威姿态复制（不再拉回客人）、滑鼠劫持与留言板穿透（2026-12-29，协议 v6）

- **彻底移除客人的位置拉回**（上一版 3.21 的持续位置对齐设计被否决：延迟/苦无瞬移后会把客人硬拖回原地，体验极差）：
  - 改为“每个玩家本地完整模拟自己的角色 + 权威姿态复制”：客人本地角色完全自主模拟（移动/爬墙/苦无瞬移/技能零延迟、不被任何网络位置拉回）；访客加入时仅对齐到房主位置一次。
  - 客人以 30Hz 在独立 `Avatar` 通道（`PacketChannel.Avatar=5`，不可靠保序）向房主上报 `AvatarStateMsg`（PlayerId/Seq/Flags/SceneHash/位置/速度/朝向/PlayerStateType/ClimbMode/Hp/Stamina）；房主 `HostSession` 校验隧道身份后触发 `AvatarStateReceived`。
  - 房主端客人形象改为**纯显示代理克隆**（`PlayerCloneService.SpawnProxy`，关闭玩法/输入/碰撞/物理/相机，只留 SpriteRenderer+CustomAnimator），按客人上报的权威姿态用 `RemoteAvatarSmoother` 插值（回看 60ms，位移突变 >2 单位直接吸附 = 苦无瞬移/传送立即同步）；动画由共用 `PlayerAvatarAnimator` 按 `State+ClimbMode` 驱动（爬墙/天花板子状态与客人本地完全一致）。不再用 `RemoteInputApplier` 驱动网络客人克隆（该管线保留给本地调试克隆实验）。
  - 客人端房主镜像也用同一个 `RemoteAvatarSmoother`（回看 80ms，20Hz 快照平滑显示；>2 单位瞬移直接吸附），不再每快照 Lerp 0.72。
  - 场景哈希（`AvatarStateUtil.GetLocalSceneHash`，关卡场景名 CRC32）：房主快照新增 `SceneHash`（`IHostSceneHash`），客人 `AvatarStateMsg` 携带 `SceneHash`；双方只在同一场景时显示对方模型/名牌，任一方切到别的场景时隐藏对方模型（避免幽灵模型），切回同场景后自动恢复并吸附到权威位置。
  - 断线重连恢复：不再重复剧情/场景同步；房主在客人断线（Timeout/TransportClosed）时保留其最后权威位置，重连后代理按最后位置恢复。
  - 首次加入同步目标从“房主端客人克隆位置”改为房主角色（P0）位置；之后客人本地角色只受本地输入控制。
- **鼠标点击劫持 / 留言板穿透**：新增 `UiInputGate`（`InariOnline.Game.Input`）与 5 个可选 Harmony 补丁：
  - 指针位于 F8 联机面板 / 设置页 / F9 诊断 / 左上“联机 F8”按钮 / 密码输入弹窗（全屏遮罩）上时：`PlayerInputController.HandleAttackPerformed`/`HandleThrowPerformed` 跳过（左/右键点击不会触发攻击/投掷），`InputManager.PublishInputEvent` 不广播 `MS_Attack/MS_Throw/Attack/Throw`，`CustomUIInputModule.ProcessMouseButtonEvents/ProcessScrollEvents` 跳过（不会点穿到游戏底层 UI）。
  - 留言板（F8 显示历史，无边框/背景）不加入命中区域：鼠标点击/右键/滚轮完全穿透给游戏；T 输入状态下仍暂停角色输入。
  - 所有命中判定实时用 `Mouse.current.position`（InputSystem 左下原点换算为 IMGUI 左上坐标）与当前 UI 窗口屏幕矩形，窗口拖动后也正确。
- 协议版本升至 **v6**（新增 `AvatarState` 消息与通道、快照 `SceneHash`），两端必须同时更新。
- 单测新增 `AvatarStateTests`（姿态消息编解码与截断、快照 SceneHash/ClimbMode、仅 InGame 发送、隧道身份覆盖伪造 PlayerId），共 **100 通过 / 0 失败**。

## 3.23 修复 Avatar 通道发送越界（LogOutput (10)）

- 现象：客人日志每 33ms 刷 `[Avatar] 上报姿态异常：Specified argument was out of the range of valid values. Parameter name: channel`，房主收不到任何客人姿态（位置/动画复制实际未生效）。
- 根因：新增 `TransportChannel.Avatar = 5`，但 `LiteNetTransport.ChannelCount` 仍为 5，`Send` 校验 `(byte)channel >= ChannelCount` 直接抛 `ArgumentOutOfRangeException(nameof(channel))`；接收端过滤同样会丢弃通道 5。
- 修复：`ChannelCount = 6`（Control/Events/Snapshots/Input/Baseline/Avatar），NetManager 的 `ChannelsCount` 随之为 6，接收过滤放行通道 5。
- 回归测试：`PumpTunnelTests.Packets_Flow_BothWays_OnCorrectChannels_AndChunkedReliablePayload` 增加在 `TransportChannel.Avatar` 上发送并校验房主收到的包内容；共 **100 通过 / 0 失败**。
- 协议版本保持 **v6**（仅修复传输层通道数，协议格式未变；两端仍须同时使用新包）。

## 3.24 鼠标劫持修正：IMGUI 坐标命中 + 鼠标原始按键值 + InputSystemUIInputModule（2026-12-29）

- 反馈：3.22 的鼠标劫持在实机中未生效。排查发现两点薄弱处：
  1. 命中判定用 `Mouse.current.position` 手工换算 `Screen.height - y`（Input System 左下原点 → IMGUI 左上原点），可能因坐标系/时机与实际 IMGUI 窗口矩形错位；
  2. `PlayerInputController.HandleAttackPerformed` / `HandleThrowPerformed` 在 Input System 的 action 回调内触发，此时 `ButtonControl.wasPressedThisFrame` 依赖帧内更新计数，可能尚未为 true，导致 `LeftClickHijacked` 为 false 而不拦截。
- 修复：
  - `NetRunner.OnGUI` 每帧记录 `Event.current.mousePosition`（IMGUI 坐标系，与 `_lobbyRect/_settingsRect/_diagRect` 完全一致）作为权威指针位置；判定时同时检查 IMGUI 缓存坐标与 Input System 换算坐标，任一命中即劫持。
  - 鼠标按键判定改用 `ButtonControl.ReadValue()` 原始按下值（`> 0.01`）并保留 `wasPressedThisFrame/isPressed` 兜底，在 action 回调内可靠为真。
  - 增加可选补丁 `InputSystemUIInputModule.Process`：指针在联机面板上时跳过其点击处理（若游戏 UI 使用该模块也不会点穿）。
  - 劫持生效时写日志 `[UI] 已劫持鼠标左键/右键：mode=… guiPos=… lobby=… settings=…`（每秒最多一条），便于确认命中区域。
- 补丁总数 11（5 必需 + 6 可选）；单测仍 **100 通过 / 0 失败**；协议保持 v6。

## 3.25 修复客人死亡复活被拉回房主重生点（重复剧情同步覆盖本地重生点）（2026-12-29，协议仍 v6）

- 现象（LogOutput (11)）：客人远离房主死亡后，复活在房主附近（房主加入时的重生点），而不是客人自己最近激活的重生点。
- 根因（日志证据）：客人死亡/重开或加载卡顿期间快照暂时中断 → `ClientSession` 超时发送 `StateSyncRequest` → 房主重发基线 → `OnlineRuntime` 的 `BaselineSent` 处理器**每次基线都重发剧情同步**；客人 `CoopClientGame.ApplyStorySync` 也**没有“本轮只执行一次”的守卫**，于是反复执行 `ApplyStoryDataToLocalSave`，把 `OutGameData.SpawnPoint`、`CurrentSceneName` 等覆盖回房主加入时的旧值（LogOutput (11) 第 68~76 行：多次 `收到房主剧情同步 … 重生点设为 (230.6,-611.0)`）。客人死亡重开时 `PlayerStateMachine.TeleportStartPosition` 读取 `OutGameData.SpawnPoint`，因此复活到房主旧重生点；客人本地 `SaveTriggerAction` 激活的新重生点被覆盖。
- 修复（双重保护）：
  1. **房主**：`OnlineRuntime` 新增 `_hostStorySyncedPeers`，同一轮每个客人只发送一次剧情同步；重发基线（`StateSyncRequest`）时只发基线不再重发剧情同步（日志 `本轮已向 P… 发送过剧情同步，重发基线不重复发送`）。轮到新一轮（会话状态进入 Loading / 回到 Lobby）或客人离开/被踢时清理，重连后新会话仍会发送一次（客人端按重连模式跳过）。
  2. **客人**：`CoopClientGame` 新增 `_storySyncReceivedThisRound`，本轮第一次收到剧情同步后，后续重复的 `StorySyncData` 一律忽略（日志 `本轮已执行/已接收过剧情/能力同步，忽略重复数据`），不再覆盖客人本地 `SpawnPoint`/场景/收集进度；`ResetForNextRound`（房主结束本轮回房间、客人再次进入游戏）才允许下一轮再同步一次。`OnlineRuntime` 用 `_guestStorySyncDone` 跨断线重连保留“本轮已同步”状态，重连时进入重连恢复模式不重复应用。
- 修复后：客人激活自己的重生点（存档点）后，该重生点写入 `OutGameData.SpawnPoint` 并保留；死亡/重开（原生模式 2：在上一次重生点复活）会在客人自己最后激活的重生点复活，不会被拉回房主位置。首次加入房间时仍会同步到房主场景/位置一次（含房主当前重生点，用于跳过房主已过剧情）。
- 单测仍为 **100 通过 / 0 失败**；协议版本保持 **v6**（两端需同时使用新包）。

## 3.26 鼠标劫持改在 InputSystem 事件层拦截（最底层，彻底生效）（2026-12-29）

- 反馈：3.24 的高层补丁（PlayerInputController/InputManager/UI module）实机仍无效。继续排查后改为**在 Input System 处理事件之前直接吞掉鼠标按键事件**：
  - 在 `NetRunner.Start` 订阅 `InputSystem.onEvent`（`InputEventListener.operator+` 直接挂到 `InputManager.onEvent`，位于 InputSystem 状态更新与 InputAction/UI 分发之前；`InputManager.OnUpdate` 在回调后检查 `eventPtr.handled` 并跳过整个事件）。
  - 回调中：判断 `device is Mouse` 且为 `StateEvent`，读取 `StateEvent.GetState<MouseState>(eventPtr)` 的 `buttons` 与 `position`；若指针位于 F8 联机面板 / 设置页 / F9 诊断 / 左上“联机 F8”按钮 / 密码弹窗上，则把左/右/中键按下事件 `eventPtr.handled = true` 吞掉并记住按键位；该按键按住期间的所有鼠标事件及最终释放事件也一并吞掉（避免游戏收到孤立的释放/按压状态）。
  - 游戏侧 `MS_Attack`/`MS_Throw` 等 InputAction、`CustomUIInputModule`、`InputSystemUIInputModule` 等全部收不到这次点击；我们的 IMGUI 面板按钮属于 Unity 原生 IMGUI 输入通道，不受 `InputSystem` handled 影响，正常响应。
  - 命中坐标仍以 IMGUI 坐标系为准（`Event.current.mousePosition` 与窗口矩形同一坐标系），并用事件自带的 `state.position` 换算作为兜底；留言板（F8=2）不在命中区域，鼠标按键事件照常下发给游戏（穿透）。
  - 生效日志：`[UI] 已在 InputSystem 事件层劫持鼠标按键 1：mode=… guiPos=… lobby=… settings=…`（每秒最多一条；1=左键，2=右键，4=中键）。
  - 原 3.24 的 Harmony 补丁保留作为第二道保险。
- 单测仍为 **100 通过 / 0 失败**；协议保持 v6。

## 3.27 鼠标劫持彻底生效：修复 NetRunner.Start 因 PixelTheme 访问 GUI.skin 抛异常导致所有接线从未执行（2026-12-29）

- **真正根因**（Unity `Player.log` 证据）：
  `ArgumentException: You can only call GUI functions from inside OnGUI. at UnityEngine.GUI.get_skin() at PixelTheme.Build() at PixelTheme.Create() at NetRunner.Start()`。
  `NetRunner.Start()` 在 `_theme = PixelTheme.Create()` 处每局都抛异常中断，**后面所有初始化都没有执行**：
  `OnlineRuntime.JoinPasswordPrompt = …`（房间密码弹窗回调）、`UiInputGate.IsPointerOverPanel/LeftClickHijacked/RightClickHijacked = …`、`InputSystem.onEvent += OnInputSystemEvent` 全部没接线。
  所以 3.22/3.24/3.26 的所有鼠标劫持代码虽已部署、补丁 11/11 应用成功，但判定委托始终为 null / 事件回调从未订阅，实机表现为“劫持完全无效”。OnGUI 里 `if (_theme == null) _theme = PixelTheme.Create();` 在 OnGUI 内执行成功，所以面板 UI 本身一直能显示，掩盖了 Start 早已崩溃。
  （同样被这一异常吞掉的还有：房间密码错误/需要密码时弹出密码输入框的回调。）
- 修复：
  1. `PixelTheme.Build()` 的 `TextField` 不再访问 `GUI.skin.font`（非 OnGUI 阶段访问会抛异常）；GUIStyle 默认字体在使用时由 GUI 解析。
  2. `NetRunner.Start()` 每项初始化独立 try/catch，互不阻断：主题创建失败也不会再影响密码弹窗回调、`UiInputGate` 委托、`InputSystem.onEvent` 订阅；订阅成功写日志 `[UI] 鼠标劫持已就绪：已订阅 InputSystem.onEvent`。
  3. `InputSystem.onEvent` 事件拦截同时支持 `StateEvent` 与 `DeltaStateEvent`（从事件内存直接读取 MouseState 的 position/buttons，允许含按键位与位置位的局部更新；按键释放/按住期间事件一并吞掉），并记录首个鼠标事件类型、命中/未命中诊断日志。
  4. `PlayerStateMachine.InputActionEvent` 增加第三道保险补丁（Attack/Throw 在被劫持时直接跳过），与 `PlayerInputController`、`InputManager`、UI 模块补丁及事件层拦截共同生效。
- **本地实测验证**（`.tools/game-run`，2560x1600 全屏）：启动后 `Player.log` 无 GUI 异常，LogOutput 出现 `[UI] 鼠标劫持已就绪` 与 `InputSystem 鼠标事件已进入拦截器：type=StateEvent hasButtons=True hasPos=True`；点击左上“联机 F8”与面板内“搜索房间”均记录 `[UI] 已在 InputSystem 事件层劫持鼠标按键 1（StateEvent）：mode=…`，同时 IMGUI 正常响应（打开面板、按钮触发搜索），证明事件层只拦游戏 InputAction/UI、不影响模组面板点击。
- 单测仍为 **100 通过 / 0 失败**；协议保持 v6（客户端修复为主，两端建议同时更新）。

## 3.28 客人端 BOSS 战召集按键不显示：以客人本机上报的 BOSS 战状态为准（2026-12-29，协议仍 v6）

- 现象：客人进入 BOSS 战后左上角没有“召集队友”按键。
- 根因：房主用**房主世界**的 BOSS 列表/Arena 判断每个玩家是否在 BOSS 战中（`CoopWorldQuery.GetBossFightState` 检查房主本地主角与客人显示代理坐标）。但本模组中客人本地世界与房主世界各自独立模拟 BOSS：客人触发的 BOSS 战在房主世界里可能并未开战（或客人代理坐标/场景与房主世界不匹配），于是房主下发给客人的 `GatherStateMsg.SelfInBossFight` 一直是 false，客人端 `DrawGatherHud` 因此不画“召集队友”按钮。
- 修复：
  1. 客人本地判定自己是否在 BOSS 战中：新增 `CoopWorldQuery.GetLocalPlayerBossFightState(out anyBossStarted)`（扫描客人本机 `GameManager.GetBossesNonAlloc` 中 `IsBossStarted` 且 `Arena.Contains(本机主角位置)` 的 BOSS）。
  2. 客人 30Hz 的 `AvatarStateMsg.Flags` 增加 bit1 `FlagInBossFight`（仅客人处于游戏关卡时上报；回标题/加载为 0）。
  3. 房主 `OnlineRuntime` 收到客人姿态后更新 `_guestBossFight[pid]`（变化时日志 `[Gather] 客人 P1 上报 BOSS 战状态：在/不在 BOSS 战中`）；`HostCollectBossFightPlayers` 汇总：房主自己按房主世界判定，客人按客人上报判定，`active = 房主任意 BOSS 已开战 || 任一客人在 BOSS 战中`。
  4. 召集/响应/前往 BOSS 战的资格与目标选择（`HostStartGather` / `HostHandleGatherResponse` / `HostHandleBossGo` / 每 0.25s 的 `HostPollGather`）全部改用该汇总结果：客人只要在自己本地 BOSS 战中即可看到“召集队友”并成功发起；已在 BOSS 战中的客人不接收召集；未参战玩家（含房主）“前往 BOSS 战”按 房主>1号客人>2号客人>3号客人 顺序选在战中的玩家为目标。
  5. 召集传送目标位置：`CoopWorldQuery.GetPlayerPosition` 对客人显示代理优先使用其最新权威姿态坐标（`LastAvatar`），即使代理因场景不同/暂未显示根节点未更新也能拿到正确位置。
  6. 日志：`[Gather] 房主汇总 BOSS 战状态：active=… hostSelf=… inFight=[…] guestsReported=[…]`（状态变化时输出）。
- 单测仍为 **100 通过 / 0 失败**；协议保持 v6（字段复用 AvatarStateMsg.Flags 的 bit1，两端需同时更新）。

## 3.29 召集修复：安全传送（不再掉入虚空）、UI 随字号缩放、Q 快捷键（2026-12-29，协议仍 v6）

- **同意召集后房主掉入虚空**：
  - 根因：客人本地世界与房主世界独立模拟，客人上报的坐标在房主本地世界里可能没有已加载的地面（跨场景/区域流式场景尚未激活/BOSS 房未在房主世界加载），`OnTeleport` 直接把人放到空中后下落。
  - 修复：新增 `CoopWorldQuery.TeleportLocalPlayerSafe`：`OnTeleport` 后调用 `PlaceOnFloorBelow(64)` / `StickToGround` 吸附地面，并检查 `CollisionInfo.below/climbingWall/climbingCeil`；若目的地没有任何可站立地面则**回滚到原位置**并返回失败原因，绝不留在空中下落。房主本机角色与客人本机角色（`CoopClientGame.TeleportLocalPlayerTo`）都走此安全传送。
  - 场景校验：房主在同意召集/前往 BOSS 战前比较双方场景哈希（房主本地场景 vs 客人 `AvatarStateMsg.SceneHash`），不在同一场景直接拒绝并提示，不再传送到无意义坐标。
  - 失败反馈：`GatherResolveReason.Failed = 4`；`NotifyGatherTeleportFailed` 通知发起/响应的客人；客人端收到失败/落地失败显示“传送失败：双方不在同一场景或目的地不可达 / 目的地没有可站立的地面（对方所在区域可能尚未在本地加载）”。日志 `[Gather] 安全传送回滚…`、`[Gather] 房主角色传送失败…`、`[Gather] 召集传送失败…`。
- **召集 UI 跟随面板字号缩放**：`DrawGatherHud` 全部改用 `U = PanelScale/2`、`BtnH`、`PanelScale` 与 `MeasureHeight/DrawWrapped`（提示框宽高/按钮宽高/文字/间距/公告框都随 1x/2x/3x 缩放）；召集按钮/前往按钮/同意/拒绝/提示框全部加入鼠标劫持命中区域 `_gatherHitRects`（点击不会触发攻击，留言板仍穿透）。
- **Q 快捷键**：
  - 收到召集且在 15 秒有效期内按 **Q** = 同意前往（`RespondInviteFromUi(true)`）；
  - 自己在 BOSS 战中（`SelfInBossFight`）按 **Q** = 发起召集（`RequestGatherFromUi()`）；
  - 快捷键提示加入按钮/提示文字（`召集队友 (Q)`、`同意前往 (Q)`、邀请框“按 Q 快速同意”）；
  - 聊天输入（T）、密码输入弹窗、F8 面板/设置页打开时不触发 Q。
- **打怪同步状态（明确回答）**：**尚未实现**。`CoopHostGame.CollectEntities` 目前为空（M6 未做），敌人/BOSS/机关/投射物/拾取/伤害/血量都没有同步；客人端只是本地单机世界 + 自己角色权威姿态上报/房主端显示代理，客人打怪只作用于客人本地世界，不会同步到房主世界，反之亦然。这是下一个大项（需要实体 ID 对齐、生成/销毁、血量/韧性/状态、伤害归属与房主权威结算）。
- 单测仍为 **100 通过 / 0 失败**；协议保持 v6（使用既有 `GatherResolvedMsg.Reason` 新增值 4，两端需同时更新）。

## 3.30 跨场景召集传送：先加载目标场景，加载完成后再传送（2026-12-29，协议 v7）

- 需求：同意召集/前往 BOSS 战时双方可能不在同一场景，不能直接传送到另一场景坐标；应先切换到对方所在场景，等场景加载完成后再传送。
- 协议 v7：
  - `AvatarStateMsg` 新增 `SceneName`（客人 30Hz 上报自己当前关卡场景名；房主记录到 `_guestSceneNames[pid]`）；`EncodedBytes` 改为最大长度。
  - `GatherResolvedMsg` 新增 `SceneName`（房主下发的传送目标所在场景名）。
- 房主侧（`OnlineRuntime`）：
  - `HostHandleGatherResponse`（房主本人响应）/`HostHandleBossGo`（房主前往）：目标场景名与房主当前场景不同时不再直接传送，而是 `ScheduleHostTeleport` 排队：`PendingLocalTeleport` 记录 scene/x/y/类型/邀请Id/35 秒超时；`TickPendingHostTeleport` 每帧驱动：`SceneTranslationManager.IsLoadingScene` 空闲时调用 `GameManager.MoveScene(targetScene, skipTransition:false, isLoad:true)`；等待 `PlayMode==GameMode` 且 `SceneManager.GetSceneByName(targetScene).isLoaded`（`IsGameSceneReadyNow`）后再等 0.35 秒让流式/物理稳定；最后调用 `TeleportLocalPlayerSafe` 落地传送。完成后广播 `GatherResolved`（带给客人的 `SceneName`）。
  - 失败/超时（场景切换异常、超时 35s、目的地无地面）会回滚/不传送并提示，同时取消当前召集 (`_gather.Cancel()`) 并广播 `Failed`。
  - 房主响应的邀请：等跨场景传送成功后才广播 `Accepted/Teleported=true`，失败广播 `Failed`。
- 客人侧：
  - 收到 `GatherResolved` 且自己是响应者：若 `SceneName` 与本地当前场景不同，`ScheduleGuestTeleport` 排队；`TickPendingGuestTeleport` 调用 `GameManager.MoveScene(targetScene, false, isLoad:true)`，等目标场景真正加载完成 + 0.35s 后调用 `CoopClientGame.TeleportLocalPlayerTo(x,y)`（内部使用 `TeleportLocalPlayerSafe` 落地/防虚空回滚）。
  - 同场景时保持立即安全传送；`GatherResolvedMsg.Reason=Failed` 显示“传送失败：双方不在同一场景或目的地不可达 / 目的地没有可站立的地面”。
  - 场景切换期间 `Presence` 会自动上报退出/进入游戏，房主端客人显示代理随之隐藏/重建；客人已加入同步状态 `_joinSyncCompleted` 不会触发再次剧情/场景同步。
- 日志：`[Gather] 房主/客人跨场景传送已排队：目标场景=…（等待场景加载完成后传送）`、`[Gather] 开始切换场景：旧 -> 新`、`[Gather] 跨场景传送完成…`、`[Gather] 已处于目标场景…`、`[Gather] 传送失败：…`。
- 单测更新 `AvatarStateTests`/`GatherRuleTests` 的 SceneName 编解码，共 **100 通过 / 0 失败**；协议版本升至 **v7**（两端必须同时更新）。

## 3.31 联机平衡在游戏内生效（怪物血量/韧性条增幅）（2026-12-29，协议仍 v7）

- 之前联机平衡只有规则层/配置/设置页，没有真正改怪物；本批接入游戏执行：
  - 新增 `CoopBalanceRuntime`（Game 层）：
    - 记录每只敌人/BOSS 的原始基础属性（`ConditionalWeakTable<WeaktableCharacterInGameEntity, Origin>`），重复应用不会叠加放大；
    - 按房间规则 `SessionRules.ToBalance()` + 实际房间人数（`Math.Max(2, MaxPlayers)`）调用 `ApplyHealth/ApplyPoise`，把结果写入 `StatComponent.SetBaseStat(MaxHealth/MaxDefense)`、`DefenceComponent.SetMaxDefence` 并同步当前 `Health`；
    - 关闭/恢复时还原原始基础属性。
  - 新增可选 Harmony 补丁（补丁总数 14：5 必需 + 9 可选）：
    - `EnemyInGameEntity.Initialize` 后置：敌人初始化（Profile 写入基础属性后）立即应用；
    - `BossInGameEntity.Initialize` 后置：BOSS 初始化立即应用。
  - 会话开始/规则更新时调用 `CoopBalanceRuntime.RefreshAllInScene()` 扫描场景中已存在的 `EnemyInGameEntity` / `BossInGameEntity` 应用一次（房主已进入关卡后开平衡或中途在设置页切换也能生效）；客人端在会话进入 InGame 时同样刷新（规则来自房主 `SessionRules`，两端各自本地世界的怪物增幅一致）。
  - 日志：`[Balance] 敌人/BOSS 应用联机平衡（2 人）：血量 100 -> 150，韧性 40 -> 50`；关闭时 `[Balance] … 恢复原始属性`。
- 单机（`CoopRuntime.InSession == false`）不生效，全部放行；协议保持 v7（复用既有 SessionRules 平衡字段）。
- 单测仍为 **100 通过 / 0 失败**（规则层 `CoopBalanceOptions` 测试已有）。

## 3.32 死亡模式 / 死亡惩罚倒计时游戏内执行 + 重生点激活事件同步（2026-12-29，协议 v8）

- 新增 `RespawnRuleRuntime`（Game 层，联机会话生效，单机保持原版）：
  - 拦截本地主角死亡：`PlayerDeadState.Enter` 后置给 `PlayerStateMachine.SetDeathRestartOverride` 挂接覆盖回调（若已有剧情死亡覆盖则保留不动），死亡动画结束后由规则运行时代替原版立刻重开。
  - **模式2（默认）**：读取 `SessionRules.DeathMode / ToPenalty()`；每次死亡 `DeathCount++`，等待 `base + inc × (count−1)`（上限 max）后发布 `GameRestartScenarioEvent`（原生在上一重生点复活）；`DeathCount` 在新重生点激活时重置。
  - **模式1**：死亡后进入观战等待，直到新的重生点被激活（本地或远端事件）才发布重开事件复活。
  - 新增游戏内 HUD（`NetRunner.DrawRespawnHud`，随面板字号缩放）：显示“你已阵亡：X 秒后在上一个重生点复活（本重生点周期第 N 次死亡）”或“观战中，等待新重生点被激活后复活”，并计入鼠标劫持区域。
  - 存档点（重生点）激活钩子（可选补丁）：`SaveTriggerAction.ExecuteAction` 与 `TimelineSaveMoudle.SaveSpawnPoint` 后置 → 以 `场景|坐标` 去重，首次激活触发 `OnLocalCheckpointActivated`：重置本地死亡计数、立即结束等待/观战，并通过 `RespawnRuleRuntime.LocalCheckpointActivated` 上报网络层。
- 网络同步（协议 v8）：新增 `RespawnPointActivated(0x6E)` 控制消息：
  - 房主本地激活新重生点 → 广播给所有客人；客人本地激活 → 发送给房主 → 房主调用 `OnRemoteCheckpointActivated` 重置自身并转发给其他客人；
  - 收到远端激活事件：`DeathCount = 0`，若本机正等待复活（模式2倒计时/模式1观战）立即重开。
  - 补丁总数 17（5 必需 + 12 可选）；日志关键字 `[Rules] 死亡模式…`、`[Rules] 本地/远端激活新重生点…`、`[Rules] 死亡惩罚倒计时结束，开始复活`。
- 说明：由于客人本地世界与房主世界目前仍各自独立，模式1 的“下一个重生点”以任意玩家首次激活的新重生点事件为准，复活位置为本地存档最近激活的重生点（后续世界实体/存档统一后可进一步对齐）。
- 单测新增 `RespawnActivatedMsg_Codec_And_Session_Routing`（编解码 + 客人→房主/房主→客人路由与身份覆盖），**101 通过 / 0 失败**；协议版本升至 **v8**（两端必须同时更新）。

## 3.33 追赶传送游戏内执行：落后判定 / 次数限制 / 强制倒计时 / HUD（2026-12-29，协议 v9）

- 房主权威使用 `RespawnRuleEngine` 执行追赶传送规则（`SessionRules.ToCatchUp()`：默认开启、差距 ≥2、每人每小时 3 次、不强制；可选每存档/不限次数、强制传送默认关闭）：
  - 重生点序号：`RespawnPointActivatedMsg` 扩展携带 `Index`（玩家本地第几个首次激活的重生点）、`X/Y/SceneName`；房主在 `HostRecordCheckpoint` 更新 `RespawnRuleEngine.SetPlayerRespawnPointIndex`，`ActiveRespawnPointIndex = 所有玩家最大序号`，并记录最新重生点坐标/场景（序号更高或相等时更新）。`RespawnRuleEngine.SetPlayerRespawnPointIndex` 只增不减（追赶传送后本地新点不会让序号倒退）。
  - 追赶传送状态：房主每 0.25s 为每位客人计算并发送 `CatchUpStateMsg`（自身序号/最新序号/差距/剩余次数/强制倒计时毫秒/是否可主动使用）；房主本人直接更新 `OnlineRuntime.CatchUpCanUse / CatchUpRemainingUses / CatchUpGap / CatchUpForceActive / CatchUpForceRemaining` 等属性。
  - 主动追赶：HUD 显示按钮“追赶传送（剩余 N 次）”/“追赶传送（不限次数）”（随面板字号缩放，纳入鼠标劫持命中区）；房主点击本地执行，客人点击发送 `CatchUpRequest(0x70)` → 房主 `TryCatchUpTeleport` 校验差距与额度（成功后扣除次数、目标指针置为最新序号），通过 `CatchUpTeleportMsg(0x71，含目标场景名/坐标/是否强制)` 通知客人；跨场景时复用既有“先 MoveScene 加载目标场景，加载完成后再安全传送”的排队逻辑（`PendingLocalTeleport.IsCatchUp`）。
  - 强制传送：开启后房主每帧调用 `_catchUpEngine.Update(now)`/`RefreshForceCountdowns`，对差距超过阈值的玩家启动倒计时；倒计时结束 `ForcedTeleports` 执行强制传送（不消耗主动次数）；差距回到阈值内或到达新重生点会取消倒计时；HUD 显示“落后过多：X 秒后强制传送到最新重生点（当前相差 N 个重生点）”。
  - 日志：`[CatchUp] 追赶传送规则已初始化…`、`[CatchUp] 记录 P… 重生点…`、`[CatchUp] 执行主动/强制追赶传送…`、`[CatchUp] P… 主动追赶传送被拒绝：…`。
- 单测更新 `RespawnActivatedMsg` + `CatchUpStateMsg/CatchUpTeleportMsg` 编解码与会话路由，**101 通过 / 0 失败**；协议版本升至 **v9**（两端必须同时更新）。
- 说明：死亡状态未同步到房主规则引擎（追赶传送的存活判定暂以本地世界为准）。

## 3.34 房间规则实时下发客人 + 追赶引擎热重建（2026-12-29，协议 v10）

- 之前房主在设置页修改规则只更新房主本地与 HostSession 内部规则，客人端仍用加入时的旧 `SessionRules`（平衡/死亡模式/惩罚/追赶/全员共同剧情需重进房间才生效）。
- 本批：
  - 新增控制消息 `RulesUpdate(0x72)`（`RulesUpdateMsg` 内含完整 `SessionRules`）；`HostSession.BroadcastRulesUpdate(rules)` 广播给所有已加入客人；`ClientSession` 解码后更新自身 `Rules` 并触发 `RulesUpdated`。
  - 房主 `UpdateHostRulesFromUi`：构建新规则 → `SetRules` → `BroadcastRulesUpdate` → `CoopRuntime.Rules = newRules` → `RebuildCatchUpEngine(newRules)`（`RespawnRuleEngine.CopyProgressFrom` 保留玩家重生点序号、传送次数、强制倒计时进度）→ `CoopBalanceRuntime.RefreshAllInScene()`。
  - 客人 `RulesUpdated`：更新 `CoopRuntime.Rules` 并刷新本地世界敌人/BOSS 联机平衡；死亡模式/惩罚下一次死亡即按新规则执行；追赶传送由房主引擎按新规则计算并下发 `CatchUpStateMsg`；全员共同剧情规则随 `ClientSession.Rules` 更新。
  - 日志：`[Session] 房主更新房间规则并已实时下发给客人…`、`[Session] 客人收到房主更新的房间规则：…`、`[CatchUp] 规则更新后重建追赶引擎：…`。
- 单测新增 `RulesUpdateMsg_Codec_And_Client_Rules_Updated`，**102 通过 / 0 失败**；协议版本升至 **v10**（两端必须同时更新）。

## 3.35 M6 世界实体同步第一阶段：主机敌人/BOSS 快照采集 + 客人端实体登记（2026-12-29，协议仍 v10）

- 新增 `EntitySyncRuntime`（Game 层）：
  - 原型编号：`ArchetypeEnemy=10`、`ArchetypeBoss=20`；
  - 房主 `CoopHostGame.CollectEntities` 接入 `CollectHostEntities`：每 20Hz 快照采集当前场景所有激活的 `EnemyInGameEntity` / `BossInGameEntity`（`EntityId = CoopRuntime.EntityIds.GetId(entity)`，位置、`Hp`、`Extra = [kind, float hp, float maxHp]` 9 字节），受 HostSession 每秒快照实体预算裁剪；
  - 客人 `CoopClientGame.ApplySnapshot` 调用 `ApplyGuestSnapshot`，按 `EntityId` 登记远端敌人/BOSS 最新状态（`EntitySyncRuntime.TryGetGuestEntity` 可查）；提供 `HostEnemyCount / HostBossCount / GuestEntityCount / GuestSnapshotsApplied` 统计。
  - 日志：`[EntitySync] 房主采集世界实体快照：敌人 N 个，BOSS M 个`、`[EntitySync] 客人收到远端世界实体快照：N 个`。
- 本阶段**只做数据采集与登记**，不改变客人本地世界敌人 AI/战斗（傀儡接管、生成/销毁事件、血量/韧性显示、伤害结算与攻击转发在下一阶段接入）。
- 无协议布局变化（复用既有 `EntitySnapshot`/`Extra`），协议保持 v10；单测仍 **102 通过 / 0 失败**。

## 3.36 M6 世界实体同步第二阶段：生成/销毁事件（EntitySpawn/EntityDespawn）（2026-12-29，协议仍 v10）

- `EntitySyncRuntime` 增加房主实体表与采集对比：每次 `CollectHostEntities` 记录本帧见到的实体 ID，新出现在实体表里的敌人/BOSS 触发 `OnHostEntitySpawned`（`EntitySpawnMsg`，PrefabKey 暂为 `enemy`/`enemy_boss`，InitialState 为当前快照 Extra），上一帧存在但本帧消失的触发 `OnHostEntityDespawned`。
- `OnlineRuntime` 启动时挂接：房主 `OnHostEntitySpawned/Despawned` → `HostSession.BroadcastSpawn/BroadcastDespawn`（可靠事件通道；`BroadcastDespawn` 对未连接玩家安全忽略）。
- 客人 `CoopClientGame.OnEntitySpawn/OnEntityDespawn` 接入 `EntitySyncRuntime.OnGuestSpawn/Despawn`：登记/移除远端实体并输出日志（傀儡对象生成与动画接管仍待下一阶段）。
- 日志：`[EntitySync] 客人收到实体生成：#id 原型=… key=…`、`[EntitySync] 客人收到实体销毁：#id 原因=…`。
- 单测仍 **102 通过 / 0 失败**；协议保持 v10（复用既有 EntitySpawn/EntityDespawn 消息）。

## 3.37 M6 世界实体同步第三阶段：远端实体血量/死亡信息解析与登记（2026-12-29，协议仍 v10）

- 客人 `EntitySyncRuntime` 新增 `ReplicatedEntityInfo`（Id/Archetype/Kind/Hp/MaxHp/IsBoss/IsDead），从 `EntitySnapshot.Extra`（kind + float hp + float maxHp）解析并存入 `_guestInfo`；提供 `TryGetGuestEntityInfo(id, out info)` 查询。
- 远端实体死亡/复活（血量跨过 0）时输出日志：`[EntitySync] 远端实体 #id（敌人/BOSS）死亡/复活/刷新 血量=…/…`，供下一阶段傀儡表现（血条、死亡动画、消失）与伤害结算接入使用。
- 本阶段仍不改动客人本地世界敌人行为；单测 102 通过 / 0 失败，协议保持 v10。

## 3.38 M6 世界实体同步第四阶段：客人端敌人/BOSS 傀儡接管（位置/血量/显隐）（2026-12-29，协议仍 v10）

- 客人 `EntitySyncRuntime` 接收到房主实体快照后，按“同类 + 最近距离（64 单位内）”把远端实体与客人本地 `EnemyInGameEntity`/`BossInGameEntity` 绑定为傀儡（`_puppets`，`TryGetGuestEntityInfo` 等可查；`GuestPuppetCount` 统计）。
- 绑定后禁用该本地傀儡的 AI 状态机（敌人 `EnemyStateMachine` / BOSS `Blackboard`）、所有 `Collider2D` 与 `Rigidbody2D` 模拟；此后由房主快照驱动：位置直接同步到房主世界实体坐标，血量写入 `Health`，死亡/复活切换 `SetActive`，实体销毁事件隐藏本地对象。
- 新增日志：`[EntitySync] 客人绑定远端实体 #id（敌人/BOSS）到本地傀儡 name（已禁用本地 AI/碰撞，由房主快照驱动）`。
- 说明：本阶段客人端敌人/BOSS 外观与位置/血量/死亡可见性已跟随房主；客人本地对这些傀儡的伤害结算与攻击转发尚未接入（下一步），因此客人本地攻击暂不结算到傀儡/房主世界。
- 单测 102 通过 / 0 失败；协议保持 v10。

## 3.39 协作攻击同步第一版：客人攻击转发房主结算伤害（2026-12-29，协议 v11）

- 新增 `CombatSyncRuntime`（Game 层）与 `CombatAttack(0x73)` 消息（位置/朝向/伤害）：
  - 客人端在 `OnlineRuntime.Poll` 每帧观察本地主角 `PlayerStateMachine`：进入 `Attack / DashAttack / JumpAttack / StaminaDrainAttack` 且 `StateChangeSequence` 变化时生成一次攻击事件（伤害取 `Entity.StatComponent.GetFinalStat(AttackDamage)`，位置/朝向取本地主角），通过 `OnGuestAttack → ClientSession.SendControl` 上报房主。
  - 房主 `HostSession.CombatAttackReceived` → `CombatSyncRuntime.ApplyGuestAttack`：在房主世界当前存活的 `EnemyInGameEntity` / `BossInGameEntity` 中按“朝向侧 + 最近距离（约 4.5 单位，BOSS 放宽）”选一个目标，调用 `RequestDamage(damage, hostPlayerEntity)` 在房主世界结算伤害（房主权威血量/死亡/后续快照自动同步回客人傀儡）。
  - 日志：`[Combat] 客人 P1 攻击结算到 xxx：伤害 12（剩余血量 …）`。
- 限制：目前仅近战类攻击状态、单个最近目标、距离近似（未使用原生攻击判定盒/多段判定）；客人受击（怪物攻击客人）与投射物/苦无伤害尚未同步；下一批继续补齐怪物索敌/攻击客人以及投射物与更精确命中判定。
- 协议升至 **v11**（两端必须同时更新）；单测 102 通过 / 0 失败。

## 4. 尚未实现 / 下一步（按优先级）

1. **E1/E2/E3：双人角色同场与输入接管（最大工作项）**
   - 已定位的硬耦合：`ShurikenComponent<T>.player`、`EnemyWeakPointComponent.MaximumWeakPoint`、`DamageReactionModule` 内的音效/朝向等多处直接读 `GameManager.PlayerStateMachine`。需要引入“按实体解析的玩家上下文”（例如克隆体挂 `NetworkIdentityTag`，补丁在前缀中按 `shuriken.PlayerInGameEntity` / `damageSender.Source` 解析），不能只克隆 `PlayerStateMachine` 就结束。
   - `PlayerInputController` 订阅全局 `InputManager`；克隆体需要禁用原生订阅并由 `RemoteInputProxy` 驱动（路径 A：替换订阅；路径 B：前缀短路 `Handle*` 方法；需实验确认）。
   - 客人本地世界屏蔽清单（权威门）尚未建立；目前 `CoopRuntime.Role` 只有记号规则使用。
2. **网络核心（M4）**：`HostSession`/`ClientSession`、`InputFrame`/`Snapshot`/`Baseline`/`GameEvent` 协议与机器人客户端；当前只有泵握手与 LiteNetLib 通道，应用层消息尚未定义代码。
3. **规则接入游戏**：
   - Hub 触发器 → `OnRespawnPointActivated`；`PlayerDeadState` 拦截 `GameRestartScenarioEvent` → 两种死亡模式/观战/惩罚倒计时/复活（可用 `SetDeathRestartOverride`、`RestartEnd(onRespawnPoint)`）。
   - 追赶传送：HUD 提示与快捷键、`Update()` 强制倒计时、执行传送（`PlayerStateMachine.OnTeleport` / 场景传送入口）。
   - 联机平衡：在敌人/Boss 初始化血量、韧性时按 `CoopBalanceOptions.ApplyHealth/ApplyPoise` 应用（先定位韧性条字段，可能在 `DefenceComponent` / Boss 相关组件）。
   - 苦无网络实体：`KunaiRegistry` 接入同步；客人端他人苦无傀儡不进入本地 `ActiveShurikens`。
4. **双账号实测**：本轮环境只有单个 Steam 账号，搜索/加入/客人侧 `ConnectP2P`/`ClientPump`/LiteNetLib 回环连接只完成了编译与内存模拟链路测试，需要在两台机器/两个账号上验证并记录日志。
5. **像素 UI 打磨**：当前为代码生成 9-slice 像素边框 + Zpix 动态字体；大厅内直接编辑联机平衡/死亡规则的表单控件（文本框、下拉、开关）尚未制作（目前改配置文件），视觉细节待用户截图反馈后调整。

## 5. 如何构建与验证

主仓库的 `.tools` 下已有 .NET 8 SDK 与 BepInEx。独立 worktree 可以引用主仓库的游戏和加载器文件。

```powershell
$main = 'D:/project/INARI-Online'
$env:INARI_GAME_DIR = Join-Path $main 'Game.bak'
$bepinex = Join-Path $main '.tools/bepinex'
$env:BepInExCoreDir = Join-Path $bepinex 'BepInEx/core'
$sdk = Join-Path $main '.tools/dotnet/dotnet.exe'
powershell -NoProfile -ExecutionPolicy Bypass -File tools/build.ps1 -DotnetPath $sdk -OutputDir dist/release-audit
powershell -NoProfile -ExecutionPolicy Bypass -File tools/pack-test.ps1 -BepInExDir $bepinex -OutputDir dist/release-audit
```

`build.ps1` 检查游戏及加载器引用，运行单元测试并构建插件。暂存五个插件 DLL、`LiteNetLib.dll`、两份 Zpix 图集文件、`zpix-LICENSE-NOTICE.md` 和从 `assets/lang/` 发现的语言表。`InariOnline/BepInEx/plugins/InariOnline/manifest.json` 记录这些文件的字节数与 SHA-256。`pack-test.ps1` 用同一目录作为输入，校验清单、白名单、加载器和说明文件，校验 ZIP 后输出大小与 SHA-256。默认输出目录是 `dist/`。Windows 测试包使用协议 v27 / Pump v3，附带 BepInEx 5.4.23.5 x64 和 Doorstop 4.5.0，分发时请同时提供对应 Doorstop 源码并遵循 Zpix 图集授权条款。[第三方组件与许可](../THIRD-PARTY-NOTICES.md)

需要部署时，向 `build.ps1` 传入 `-DeployTestCopy`，选择当前工作区的 `.tools/game-run`。部署到其他已经存在的游戏目录时，使用 `-DeployGameDir <游戏根目录> -ConfirmGameDeploy`。脚本校验暂存文件后只替换 `BepInEx/plugins/InariOnline/`。先退出目标游戏，以免模组文件被占用。

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools/run-test-game.ps1
```

`F8` 显示联机入口及禁用原因，`F9` 显示版本状态、必需补丁计数和失败详情。版本门禁和必需补丁检查通过后，模组才附着 Steam，并允许搜索、自动开房及邀请入房。`Debug.AllowUnverifiedGameBuild` 只放行未登记的构建，必需补丁仍须通过。日志位于测试副本的 `BepInEx/LogOutput.log`。

## 3.40 协作攻击同步第二版：怪物/BOSS 命中客人回传受击 + 客人攻击多目标/攻击类型/场景校验（2026-12-29，协议 v12）

- 协议 v12：
  - `CombatAttack(0x73)` 增加 `AttackType` 字段（客人上报的服务端攻击类型：普通攻击/冲刺攻击/跳跃攻击/蓄力吸取/投掷苦无等），房主按类型选择判定框范围（近战约 2.5 单位高 1.5；冲刺 3.4；投掷 7.0 等）并放宽 BOSS 体型。
  - 新增 `PlayerHurt(0x74)`（房主→单个客人，Control 可靠有序）：伤害、击退力度/时长/方向、攻击类型、来源坐标。
- 房主端怪物/BOSS → 客人：
  - 新增 `CombatHitPatches`（6 个补丁 + 接入 `PatchRegistry`）：对 `WindowLifetime / OneShotLifetime / PersistentLifetime / ExternalLifetime / InlineLifetime` 的 `TryTick` 做后置记录“本帧命中框有效”，并在 `HitInstance.Tick` 后置调用 `CombatSyncRuntime.OnHitInstanceTick`。
  - 仅当 `Source` 为 `EnemyInGameEntity` / `BossInGameEntity` 且本帧处于有效攻击窗口时，用游戏原生 `IHitShapeQuery.OverlapsAabb`（支持盒子/圆/射线/盒投射/多盒）判定是否与客人显示代理的受击框（代理碰撞体 bounds，回退为约 0.8×2.1 单位）重叠；每次命中框每个客人只命中一次（按 `HitInstance.Generation` 去重，复用池对象自动重置）；要求客人代理可见且与房主同场景、客人生存（`AvatarStateMsg.Hp > 0`）。
  - 伤害/击退优先取 `HitInstance.SenderTemplate.DamageProfile`（BOSS/远程怪均走此路径）；敌人近战 InlineDispatch 无 SenderTemplate 时回退取 `EnemyStateMachine.AttackInfo.Damage`。命中后通过 `OnlineRuntime` 注入的 `OnHostSendHurt → HostSession.SendControl(pid, …)` 下发该客人。
  - 客人 `ClientSession.PlayerHurtReceived → CombatSyncRuntime.ApplyGuestHurt`：本地对主角 `PlayerInGameEntity.RequestDamage(DamageSender)`（带 `KnockbackInfo`、`AttackType=EnemyAttack` 等），走游戏原生流程：扣血（PlayerRunTimeData.Hp）、受击无敌帧、受击硬直、击退曲线、死亡进入 `PlayerDeadState`（自动衔接死亡模式/惩罚/观战/复活规则）。房主端不会对同一客人重复结算死亡。
- 客人端 `BuildAvatarState` 改为上报真实 `PlayerRunTimeData.Hp`（死亡上报 0），房主据此跳过已死亡客人的受击判定。
- 客人攻击转发改进：`ApplyGuestAttack` 由单目标改为攻击框内可多目标（敌人/BOSS 各自最多一次），并在客人代理与房主场景哈希不一致时忽略本次攻击，避免跨场景误伤房主世界敌人。
- 新增日志：`[Combat] 房主怪物 xxx 命中客人 P1：伤害 … 击退 … 类型=…`、`[Combat] 客人本地受到怪物攻击：伤害 … 方向 … 当前血量=…`、`[Combat] 客人 P1 攻击（…）结算到 …`、`[Combat] 客人 P1 与房主不在同一场景…忽略本次攻击`。
- 单测 105 通过 / 0 失败（新增 CombatAttack 编解码/截断、PlayerHurt 编解码/截断、会话路由与客人伪造受击包被忽略）；协议升至 **v12**（两端必须同时更新）。
- 限制：怪物 AI 索敌仍以房主主角为目标，客人只有在房主世界敌人攻击判定框覆盖到客人代理时才会受击（敌人不会主动追打客人）；客人本地傀儡暂无攻击动画；客人攻击判定仍按状态映射近似范围，未接入投射物独立飞行/命中归属（下一步）。

## 3.41 协作攻击同步第三版：客人原生攻击命中框精确转发（协议 v13）

- `CombatAttackMsg(0x73)` 升级为“命中框快照”：`Shape`（0=状态近似框，1=BoxOverlap，2=CircleOverlap，3=Raycast，4=BoxCast）+ 原点 `X/Y` + 朝向 + 伤害 + `AttackType` + 参数 `P1..P8`（offset/size/radius/angle/dir/distance）。
- 客人端（`CombatSyncRuntime.OnHitInstanceTick` 客人分支）：
  - 游戏 `HitInstance.Tick` 后置补丁在客人本地同样生效：当命中框 `Source == 本地主角 Entity`、本帧处于有效判定窗口（由 5 个 `IHitLifetime.TryTick` 探针记录）且本次 `Generation` 尚未上报时，提取 `SenderTemplate.DamageProfile` 的真实伤害、`AttackType`、原点、朝向和 `Lifetime.Detector` 形状（`BoxOverlapDetector / CircleOverlapDetector / RaycastDetector / BoxCastDetector`）生成一次 `CombatAttack` 上报房主。
  - 因此近战连击每一段（各自 HitInstance）、冲刺攻击 BoxOneShot、苦无冲刺 RaycastOneShot、爆炸苦无冲击波等均以客人本地真实攻击判定盒上报，伤害使用客人本地真实配装后的 DamageProfile。
  - 普通投掷苦无（飞行投射物无本地傀儡碰撞）暂由 `ObserveGuestAttack` 在进入 `Throw` 状态时用朝向侧近似范围兜底；其它攻击状态不再使用近似框，避免双重结算。
- 房主端（`ApplyGuestAttack`）：
  - 按 `Shape` 用游戏原生 `HitShapeMath`（BoxOverlapsAabb / CircleOverlapsAabb / SegmentIntersectsAabb）与房主世界敌人/BOSS 的碰撞体 bounds（`TryGetEntityBounds` 合并所有启用 Collider2D，回退约 1.0×2.0 单位）做精确相交判定；每个敌人/BOSS 每次攻击只结算一次；不再需要朝向侧最近目标限制，支持一次攻击命中范围内多个目标。
  - `Shape=StateBox` 时仍按攻击类型估算范围（投掷约 7.0 单位）。
  - 保留场景一致性校验：客人代理场景哈希与房主不一致时忽略本次攻击。
- 日志：`[Combat] 客人 P1 攻击（…）结算到 …`、`[Combat] 客人 P1 攻击（…，形状 N）未命中任何存活敌人/BOSS`。
- 协议升至 **v13**（两端必须同时更新）；单测 105 通过 / 0 失败（CombatAttack 编解码覆盖 Shape/P1..P8 及截断）。
- 限制：怪物 AI 索敌仍以房主主角为目标（客人需进入敌人攻击框才会受击）；苦无飞行命中/爆炸特殊机制未逐帧同步，普通苦无投掷仍为近似范围；客人本地傀儡暂无攻击动画状态同步。

## 3.42 M8 语音社交第一阶段：Steam Voice 采集/分片/房主转发/重组抖动缓冲/解码播放（2026-12-29，协议 v14）

- 新增语音协议（`InariOnline.Core/Protocol/VoiceProtocol.cs`）：
  - `VoicePacket`（version=1, kind 0/1, flags bit0 起始/bit1 结束/bit2 静音, sender, frameId, seq, fragIndex, fragCount, payloadLen≤900；包总长 ≤920 字节）；压缩块 >900B 时 `VoiceCodec.Fragment` 分片（≤32 片），接收端 100ms 内收齐否则整帧丢弃。
  - `VoiceRouter`（房主端）：校验包格式、按连接身份令牌桶限速（约 120 包/秒/人，超限丢弃不踢人）、**强制把 sender 重写为隧道分配的 peerId**（不信任客人包内 sender）。
  - `VoiceReceiver`（每个远端说话者独立）：分片重组 + 按 seq 排序抖动缓冲（默认目标提前量 80ms、40–150ms 可配、20ms 节拍输出）、去重/迟到丢弃，丢帧缺口等待 80ms 后跳到下一帧继续播放。
- 传输通道：新增 `PacketChannel.Voice=6` / `TransportChannel.Voice=6`（LiteNetLib 不可靠保序独立通道，ChannelCount 7），与快照/输入/控制/姿态流互不阻塞（注：与 SOP 原定的 SNS 泳道 1 不同，为降低改动风险先复用现有隧道独立通道，后续可迁移到 SNS 泳道 1）。
- 会话层：
  - `ClientSession.SendVoice`（仅 InGame/Loading 发送，超长/过小包拒绝）与 `VoiceReceived` 事件；
  - `HostSession.VoicePacketReceived` 事件（校验来源 peer 已加入、状态 InGame/Loading、包长范围）与 `BroadcastVoiceExcept(skipPid, data, offset, len)`（转发给除发送者外的所有已连接客人；队列满即丢弃）。
- Mod 端 `VoiceEngine`（懒初始化，单机/关闭/标题时完全不触碰麦克风）：
  - 采集：`SteamUser.StartVoiceRecording` / `GetAvailableVoice` / `GetVoice`（压缩数据），按住可配置按键（默认 V，可在设置→语音中循环切换 V/B/N/G）说话；松开后继续轮询尾音并发结束标记空包；按帧分片发送。
  - 房主：收到客人语音 → `VoiceRouter` 校验/限速/重写 → 转发给其他客人 → 本地交给接收管线播放；房主自己的语音直接广播所有客人（sender=0）。
  - 客人：收到语音包校验后丢弃自己 sender 的包，其余交给对应 `VoiceReceiver`。
  - 解码播放：主线程 `SteamUser.DecompressVoice`（采样率取 `GetVoiceOptimalSampleRate`，回退 48000）输出 s16 单声道 PCM；每个远端说话者一个 `VoicePlayback`（`AudioSource` 循环静音 + `OnAudioFilterRead` 环形缓冲 + 线性重采样到设备输出采样率；缓冲欠载补零淡出，避免爆音）。
- 配置（`inari.online.cfg [Voice]`）：`Enabled`（默认 **false**）、`Volume`（0–1）、`PushToTalkKey`（默认 V）、`JitterTargetMs`（40–150，默认 80）。
- 设置界面新增第 5 个页签“语音”：语音总开关、按键说话切换、音量、抖动缓冲、实时状态（本机说话中/队友说话中/远端播放人数/发送接收包数/解码帧数）与使用说明。
- 单测 111 通过 / 0 失败（新增 VoiceTests：包编解码与非法头拒绝、分片/重组/超时丢弃、乱序与抖动缓冲/丢帧跳过、房主 sender 强制重写与限速、会话层语音路由与超长包拒绝）。
- 协议升至 **v14**（两端必须同时更新）。
- 后续可继续：HUD 说话指示/队友静音与每玩家音量持久化、语音激活（VAD）、SNS 泳道 1 迁移、语音设置中英双语与正式大厅 UI 打磨。

## 3.43 M8 语音第二阶段：说话 HUD、自己静音、每玩家静音/音量与持久化（2026-12-29，协议仍 v14）

- 自己静音：新增 `[Voice] SelfMuteKey`（默认 `M`，可在配置修改）运行中切换自己静音；静音时立即停止采集并丢弃在录语音，设置页/状态文本显示“自己已静音（按静音键取消）”。`VoiceEngine.Reset`（退出会话）自动取消静音。
- 每玩家静音/音量：
  - `VoiceEngine` 为每个远端发送者维护静音与独立音量（0–1）；静音玩家不再解码其语音帧并清空其播放缓冲；音量 = 总音量 × 该玩家音量，实时作用于 `VoicePlayback`。
  - 设置→语音页签新增“自己静音”切换，以及当前会话内队友列表（`OnlineRuntime.GetVoicePeerCandidates`：房主列出已加入客人，客人先列出房主，并自动补充已经收到语音的说话者），每位队友一行静音切换 + 音量 ±10% 调节。
  - 持久化：保存到 `BepInEx/config/inari.online.voice.json`（`{"version":1,"players":{"<key>":{"muted":bool,"volume":0..1}}}`）；键优先用 SteamID（房主侧经 `HostPump.TryGetSteamIdByPlayerId` 反查，客人侧房主用 `Lobby.HostSteamId`、自己用本地 SteamID），无法解析时回退为 `pN`。文件读写全部 try/catch，不阻塞主流程。
- 游戏内语音 HUD：`NetRunner.DrawVoiceHud`（右上角，随像素字体 FixedScale；仅在语音开启且联机 InGame/Loading 且本机说话/自己静音/有远端说话时显示）：显示“自己说话中 / 自己已静音 / P1 说话中…”（基于最近 350ms 是否收到语音包）。
- 单测仍为 111 通过 / 0 失败（本阶段为 UI/状态与本地持久化改动，未改协议）。

## 3.44 M9 加固第一阶段：每对端限频、非有限浮点校验与协议模糊测试（2026-12-29，协议仍 v14）

- `HostSession` 每对端令牌桶限频：控制 30/s（容量 60）、输入 120/s、姿态 120/s、语音 180/s、留言 10/s、状态同步/基线请求 1 次/5 秒；超限丢弃并累计 `RateLimitedPackets`，不踢人；新建连接重置该对端令牌桶。
- 新增 `ProtocolValidation`：统一拒绝 NaN/Infinity；对 `AvatarStateMsg`（位置 ±100000、速度 ±10000）、`CombatAttackMsg`（坐标/形状参数 ±100000、伤害 0–1e6）、`RespawnActivatedMsg`、`PlayerHurtMsg`、`Snapshot`（玩家/实体位置速度）在房主接收/客人解码时校验与钳制，非法包计入 `InvalidPackets` 丢弃。
- 新增 `HardeningTests`（4 项，总测试 115 通过 / 0 失败）：
  - 留言/输入/基线请求限频计数与丢弃行为；
  - 非有限姿态/攻击被拒绝、超大坐标/伤害被钳制；
  - 20 类核心消息各 1000 次随机变异（截断/位翻转/扩长/破坏字节）不抛异常（20,000+ 次）；
  - 1500+ 恶意随机包注入房主/客人会话所有通道（含未知通道）不崩溃。
- 发布合规：新增 `PRIVACY.md`（说明读取的 Steam 信息、网络连接、本地文件与语音数据，默认不收集遥测）；`tools/pack-test.ps1` 打包时附带 `THIRD-PARTY-NOTICES.md` 与 `PRIVACY.md`；新增 `docs/test-reports/M9-security.md` 记录本阶段审计结果与剩余项。

## 3.45 联机体验修复批次（2026-12-29，协议仍 v14）

- **客人名字显示“队友 1”**：`OnlineRuntime.GetPlayerDisplayName` 改为本机玩家（含客人自己 P1）直接返回本地 Steam 昵称；房主端通过 `HostPump.TryGetSteamIdByPlayerId` 反查 SteamID 后从大厅成员/Steam 好友昵称匹配；客人端房主昵称也增加 `SteamGateway.GetPersonaName(HostSteamId)` 兜底。
- **房主退出存档/开新存档的轮次切换修复**：
  - `CoopClientGame.ResetForNextRound` 彻底清空 `PendingStorySync`/`LastStorySync`/`HostSceneName`/同步标志，不再复用上一轮旧存档剧情同步数据（此前导致房主开新存档时客人把旧存档 4 条进度写回并切到旧场景，进度互串）。
  - 新一轮收到 `BeginLoad` 时若开启“剧情与房主同步”，先记录待进入场景并等待本轮 `StorySync` 到达；客人回到标题页后再用本轮新同步数据（新存档进度）直接进入房主当前场景并切场景，避免先加载客人旧存档场景（超时 12 秒兜底）。
  - `ApplyStoryDataToLocalSave` 改为以房主进度为准：已存在但房主未播放的 `*_IsPlayed` 全部置 false、房主已播放置 true；商店/收集/隐藏/教程/重生点/区域集合整体替换（不再并集），避免旧存档进度残留。
  - 客人 `ReturnToLobby` 后若原生回主菜单事件偶发未生效（仍停在旧存档游戏中），`OnlineRuntime` 每 2 秒重试 `ExitSaveToMainMenu`，直到真正回到标题页或新一轮 `BeginLoad` 到来。
  - `CutsceneSync`：修复房主自己触发“全员共同剧情”时 `HostBroadcastCutsceneStart` 又对本机 `PlayRemote` 重入 `Play` 的问题（会导致房主开篇/当前剧情被重置或跳过）——仅当剧情由客人触发时房主本地才同步播放。
- **主菜单显示追赶传送按钮**：`DrawGatherHud/DrawRespawnHud/DrawVoiceHud` 增加 `OnlineRuntime.LocalInGameplay` 守卫（仅在联机关卡游戏模式且非主菜单显示）；`HostPollCatchUp` 仅在宿主会话 InGame 时下发追赶状态，离开游戏立即停止并清空客人状态；追赶状态改为仅在内容变化时发送（不再每 0.25 秒刷一条 14 字节控制包，日志更干净）。
- **语音听不到声音**：
  - 根因：游戏音频走 FMOD，主相机只禁用了 FMOD `StudioListener`，场景中可能不存在启用中的 Unity `AudioListener`，导致 `AudioSource` + `OnAudioFilterRead` 无输出。`VoicePlayback.Init` 现检测启用中的 Unity AudioListener，不存在时自动在语音播放器所在对象上挂一个 AudioListener；并设置 `ignoreListenerPause/bypassEffects/bypassListenerEffects/bypassReverbZones`。
  - 抖动缓冲节拍改为自适应 Steam Voice 实际帧间隔（EMA，约 80–100ms/帧，不再假设 20ms/帧导致过早排空缓冲/断续）。
  - 诊断增强：日志输出 `[Voice] 收到首个语音包`、`[Voice] 语音播放器已创建 P… srcRate=… outRate=… listener=…`、`[Voice] 首帧解码成功：in=…B pcm=…B rate=…`、解码失败前 3 次输出 `DecompressVoice 失败 res=…`；设置→语音页签新增 PCM 解码字节数与失败计数显示。
- 单测 115 通过 / 0 失败（VoiceReceiver 时序测试随自适应节拍调整通过）。

## 3.46 新存档开篇 CG 期间客人并发进入 + 修复客人卡 Loading（2026-12-29，协议仍 v14）

- 根因（`LogOutput (13).log`）：房主新存档开局时 `OutGameData.CurrentSceneName` 为空、Unity `SceneManager.GetActiveScene()` 仍是引导持久场景 `PersistableGameScene`，`AvatarStateUtil.GetCurrentSceneName`/`BuildStorySync`/`BuildBaseline` 都取到了 `PersistableGameScene`；客人据此调用 `gm.MoveScene("PersistableGameScene")` 去重载持久场景失败，卡在 Loading；同时房主只在 `PlayMode.GameMode` 才发 `BeginLoad`，开篇 CG（CutSceneMode）期间客人只能干等。
- 场景名解析统一改为 `AvatarStateUtil.GetCurrentSceneName`：优先 `GameManager.CurrentGameSequenceManager.CurrentSceneRoot.SceneName` → `SceneTranslationManager.CurrentSceneRoot.SceneName` → `OutGameData.CurrentSceneName` → ActiveScene，并过滤 `PersistableGameScene`；`BuildStorySync`/`BuildBaseline`/`AvatarStateMsg` 均使用该解析结果。
- 房主 `OnlineRuntime.IsHostInGameScene` 代替原先仅 `PlayMode.GameMode` 的判定：进入真实关卡场景后的 `CutSceneMode/InGameCutSceneMode/FreeCutSceneMode/GameMode` 都视为已进入游戏场景，房主在开篇 CG 开始播放时即发送 `BeginLoad`/会话开始，客人并发加载场景，不再等房主动画播完。
- 客人端防护：`ApplyStoryDataToLocalSave` 只写入有效关卡场景名（`PersistableGameScene`/空 一律写空）；`AutoEnterGame` 目标场景为空或持久场景时回退到 `GameSettingManager.FirstGameScene`（反射读取），`TrySyncScene`/`ApplyBaseline` 拒绝非法场景名，避免再次加载持久场景卡死。
- `CutsceneSync.PlayRemote` 增加 `TimelineModulePlayer.IsPlaybackActive` 检查：目标剧情正在本地播放时跳过重复触发，防止客人端触发同一开篇剧情时房主正播放中的 CG 被重入打断。
- 单测 115 通过 / 0 失败。

## 3.47 公开大厅“版本不同”导致无法加入：大厅元数据自检修复 + 不兼容原因明细（2026-12-29，协议仍 v14）

- 现象（截图/`LogOutput (14).log`）：同协议 v14、同构建指纹的房主公开房间出现在客人“可加入的房间”列表里，但被标记为“版本不同”且“加入”按钮禁用（实际 `ReadSummary` 的任何不兼容原因——协议/模式/游戏指纹/僵尸大厅——UI 都统一显示成“版本不同”）。
- 修复/增强：
  - `SteamLobbyService.MaintainHostMetadata()`：房主端每秒自检大厅数据（`io_proto/io_mod/io_game/io_mode/io_host/io_nonce/io_max/io_vis/io_pw`），发现与期望不一致立即重写并输出 `[Lobby] 修复大厅元数据 key：旧值 -> 新值 ok=...`；避免创建大厅瞬间连续写入多个 `SetLobbyData` 键时个别键失败/未生效导致客人看到房间却判定为版本不符。
  - 房主创建大厅/进入监听后日志打印完整大厅元数据快照（proto/mod/game/mode/join/vis/host/nonce/max/pw），便于对照两端。
  - 客人大厅列表 `ReadSummary` 对不兼容大厅只记录一次明细日志：`[Lobby] 发现不兼容公开大厅 lobby=… proto=…(本地 14) mode=… tag=…(本地 …) owner=… io_host=… 原因：…`。
  - 房间列表 UI 按原因显示标签：`协议不同 / 模式不同 / 版本不同 / 房主已离开 / 不可加入`，不再全部显示“版本不同”。
- 单测 115 通过 / 0 失败。

## 3.48 修复公开大厅被误判“房主已离开”：搜索结果 GetLobbyOwner 返回 0（2026-12-29，协议仍 v14）

- 根因（`LogOutput (15).log`）：`[Lobby] 发现不兼容公开大厅 … proto=14(本地 14) mode=coop tag=242d918f09f6c2ed(本地 242d918f09f6c2ed) owner=0 io_host=76561199688824111 原因：房主已离开（owner≠io_host）`。Steam 在“大厅搜索结果（本地玩家尚未加入该大厅）”上调用 `ISteamMatchmaking::GetLobbyOwner` 经常返回 0，`ReadSummary` 把 `owner(0) != host` 误判成僵尸大厅，导致同版本公开房显示“房主已离开/不可加入”。
- 修复：`ReadSummary` 中 `owner == 0` 时回退为 `io_host`，不再当作僵尸大厅；`OnLobbyEnter` 加入成功后的 owner 校验同样在 `ownerStr == "0"` 时以 `io_host` 为准，避免误拒。
- 单测 115 通过 / 0 失败。

## 3.49 修复客人开篇 CG 被跳过（原地落体）+ 房主关闭房间/关闭游戏后客人不退出存档（2026-12-29，协议仍 v14）

- **客人端开篇 CG 不播、原地落体**：
  - 根因：`BuildStorySync` 在房主 `OutGameData.SpawnPoint` 为零（新存档还没存过重生点）时用“房主当前角色坐标”兜底为非零坐标发给客人；客人拿到非零 SpawnPoint 后，原游戏 `TimelineModulePlayer.SkipsAutoPlayForSavedSpawn` 规则（`InGameCutSceneMode` + `StartPoint!=null` + `SpawnPoint!=Vector3.zero`）判定“已存档重生点”，于是跳过开场 CG 自动播放，客人以非剧情状态进入场景并原地下落。
  - 修复：`BuildStorySync` 只发送房主真实保存的 `OutGameData.SpawnPoint`（新存档未保存时保持 0,0,0），客人进门后可正常自动触发开场 CG；房主已播过时仍由 `PlayedKeys` 跳过（保持“跳过房主已过剧情”规则）。
  - 增加客人端“待补播剧情”机制：收到 `CutsceneSync`（全员共同剧情）时若客人尚在加载场景找不到对应 Timeline，记录 key 并在场景就绪后重试 `PlayRemote`（20 秒超时），防止错过房主开篇 CG 的同步触发。
- **房主关闭房间 / 关闭游戏后客人不退出存档回主菜单**：
  - 根因 1：房主“关闭房间”（`LeaveFromUi`）直接 `Leave`+释放隧道，从未发送 `SessionEnd`；客人只看到传输层 `TransportClosed`，被当作“临时断线”进入自动重连并一直停留在旧存档。
  - 修复：`LeaveFromUi` 在房主端先 `HostNotifyClose` → `HostSession.EndSession("房主关闭了房间")` 并尝试泵出，再关闭大厅/隧道；`Shutdown`（插件销毁/正常退出游戏）同样广播 `SessionEnd("房主关闭了游戏")`。
  - 根因 2：传输层断开被统一视为临时断线，重连 6 次失败后也只是提示，不退出存档；且客人离开房间（`LeaveFromUi`）不调用退出存档逻辑。
  - 修复：`LeaveFromUi` 在客人端先 `ExitSaveToMainMenu`；重连次数耗尽时判定房主已离开，退出存档并 1 秒后离开房间；房主成员检测新增 `SteamLobbyService.IsHostInLobby()`，客人每 2 秒同时检查“房主仍在成员列表且仍是 owner”，连续 2 次不满足即退出存档并结束会话（覆盖房主强杀/直接关闭进程场景）。
- 单测 115 通过 / 0 失败。

## 3.50 房主迁移（多客人顺延新房主）+ 房主离开时所有客人退出存档（2026-12-29，协议 v15）

- 需求：房主退出存档或退出房间时，所有客人先退出存档回到主菜单；若房主退出房间时房间中仍有 **2 位及以上客人**，把房主顺延给下一位客人（按槽位 P1→P2→P3）并保留房间，其余客人重连到新房主。
- 协议 v15：新增 `HostMigrating(0x75)`（`NextHostSteamId` + `Reason`），房主离开且有 ≥2 客人时发给所有已加入客人；`HostSession.NotifyHostMigrating`、`ClientSession.HostMigratingReceived`。
- 房主端（`LeaveFromUi` / `Shutdown`）：
  - 统计大厅内除自己外成员数；≥2 且可选出下一位客人时：发送 `HostMigrating` → `SteamMatchmaking.SetLobbyOwner` 把大厅所有权转给下一位客人（`SteamLobbyService.TransferLobbyOwnership`）→ 泵出消息 → `LeaveForMigration`（只离开大厅，不写 closed/joinable=0，避免关掉正在移交的房间）→ 本地清理。
  - 少于 2 位客人时维持原逻辑：发送 `SessionEnd` 关闭房间。
- 新房主（被顺延的客人）：`PromoteToHostAfterMigration` 校验/接管大厅 owner、生成新 `SessionNonce`、写回全部大厅元数据（`io_host/io_nonce/io_join=1/io_state=lobby/io_vis` 等）、把自己槽位设为 0；随后 `StartHostTunnel` 以新房主身份开房，等待其他客人重连。房主退出存档（回标题但不关房间）时所有客人通过既有 `ReturnToLobby` 退出存档回主菜单并留在房间，不触发迁移。
- 其余客人：收到 `HostMigrating` 后立即 `ExitSaveToMainMenu`、关闭旧隧道但**保留大厅成员身份**；若自己是新房主则晋升，否则等待新房主更新大厅元数据（`TryRefreshHostFromMetadata`，15 秒超时兜底离开）并自动 `StartClientTunnel` 重新连接新房主会话。
- 容错（房主强杀/通知丢失）：
  - 传输层断开时先检查 `Lobby.IsHostInLobby() && IsHostStillOwner()`：若房主仍在则按临时断线自动重连；若已不在则延迟到主线程 `HandleHostGone`：
    - 大厅剩余成员（含自己）< 2 → 退出存档并离开房间；
    - ≥2 → 选新房主（优先当前大厅 owner，其次最小槽位）并走同一迁移流程（本地晋升或等待重连）。
  - 重连次数耗尽同样转 `HandleHostGone` 而不是永远停留在旧存档。
- 单测 117 通过 / 0 失败（新增 MigrationTests：HostMigratingMsg 编解码与截断、房主通知所有客人且不直接关闭客人会话）。
- 协议升至 **v15**（两端必须同时更新）。

## 3.51 修复名牌在场景切换显示 / 客人进入存档不同步 / 联机平衡未生效 / 模式1 全灭复活（2026-12-29，协议 v16）

- **场景切换时出现名牌**：`NetRunner.DrawNameplates` 改为严格守卫：必须 `PlayMode == GameMode`、非主菜单场景、`SceneTranslationManager` 不在 `IsLoadingScene/IsTransitionInProgress/IsWorldSuspended`、且 `PlayerStateMachine` 存在且激活；加载简报/过场/自由过场画面不再绘制名牌。
- **房主进入存档后客人不同步进入、甚至无“进入游戏”按钮**：
  - `CoopClientGame.IsAtMainMenu/ResolveConfiguredSceneName` 使用反射读取 `GameSettingManager.MainMenuScene/FirstGameScene` 与 `SceneReferenceData.SceneReference`（这些是 **public 字段**不是属性，旧版 `GetProperty` 恒为 null，导致 `IsAtMainMenu` 只能依赖 `PlayMode==MenuMode`，标题页状态稍异就等不到进入；同时也让 FirstGameScene 兜底失效）。改为兼容字段+属性的 `GetMemberValue`，并把 `PlayerStateMachine == null` 也视为主菜单。
  - `OnlineRuntime.IsLocalInGameMode` 在 `IsMainMenuSceneLoaded()` 为真时返回 false，使标题页上 `CanEnterGameFromPanel` 正确为真并显示“进入游戏”按钮。
- **怪物血量/韧性增幅未生效**：
  - 根因 1：`HostSession.StartSession` 先 `SetState(InGame)` 触发房主的 `RefreshAllInScene()`，之后才调用 `_game.OnSessionStarted(rules)` 设置 `CoopRuntime.Rules`——场景加载阶段已生成的怪物在规则生效前被跳过，之后不再刷新；现在 `CoopHostGame.OnSessionStarted`/`CoopClientGame.OnSessionStarted` 设置规则后立即调用 `RefreshAllInScene()`。
  - 根因 2：`CoopBalanceRuntime` 用 `rules.MaxPlayers`（房间槽位上限）而不是实际玩家数，且客人加入/离开后不刷新；新增 `CoopRuntime.PlayerCount`（房主随 `_joined` 人数变化更新，客人按快照中的实际玩家数更新），`CoopHostGame.OnPlayerJoined/OnPlayerLeft` 更新并刷新场景敌人。
  - 应用后主动通知 HUD：写入 `Health` 并触发 `OnHealthChanged/OnHealthRatioChanged` 与 `EnemyRunTimeData.NotifyMaxHpChanged/NotifyHpChanged`，血条/韧性条立即按新上限显示。
- **死亡模式1（观战）全体阵亡统一在上一重生点复活**：
  - 新增 `TeamRespawn(0x76)`（房主→所有客人，可靠控制）；`HostSession.BroadcastTeamRespawn`、`ClientSession.TeamRespawnReceived`。
  - 客人 `AvatarStateMsg.Flags` 新增 bit2 `FlagDead`（阵亡/观战中），房主记录每位客人的 `FlagDead` 与 `PlayerPresence`；`HostPollTeamWipe` 在模式1 下检查：房主本人处于观战等待 + 所有仍在关卡中的客人均为阵亡 → 房主发布 `RespawnRuleRuntime.OnTeamWipeRespawn()`（本地在上一重生点复活）并广播 `TeamRespawn`，客人收到后执行本地上一重生点复活。
  - 在标题页等待的客人不计入“全体阵亡”；不再出现全体阵亡后仍无限等待新重生点。
- 单测 118 通过 / 0 失败（新增 TeamRespawn 广播路由测试）。
- 协议升至 **v16**（两端必须同时更新）。

## 3.52 观战死亡卡死 Esc 修复 / 客人临时存档隔离 / 被踢客人重复加入拦截（2026-12-30，协议仍 v16）

- **观战/死亡等待时 Esc 无法打开菜单卡死**：
  - 原版 `UIManager.CanOpenPauseMenu` 在 `PlayerStateType.Dead` 时直接禁止暂停菜单；我们在模式1 接管重开流程后玩家长时间停留在 Dead 状态，导致 Esc 按了无反应、退不出去。
  - 新增补丁 `Patch_UIManager_CanOpenPauseMenu_CoopSpectate`：联机会话中处于 `RespawnRuleRuntime.WaitingRespawn`（模式1 观战或模式2 惩罚等待）且 InputMap 可用、非场景切换时放行 `CanOpenPauseMenu`；`RespawnRuleRuntime.Tick` 在 `PlayMode.PauseMode` 时暂停倒计时/复活，关闭暂停菜单后继续。
  - 补丁登记至 `PatchRegistry`（当前 24 项）。
- **客人临时存档隔离（不覆盖客人已有存档）**：
  - `CoopClientGame.AutoEnterGame` 不再读取/覆盖客人 0–3 号本地存档：每次加入/开局先删除并使用隐藏临时存档槽位 `GuestTempSaveSlot=99`，`LoadSlot(99)` 得到全新默认存档 → 应用房主 StorySync 进度/解锁数据 → 进入房主场景；客人自己的存档完全不动。
  - 新增 `CoopClientGame.DeleteGuestTempSave()`；在客人收到 `ReturnToLobby`（房主退出存档）、离开房间/被踢/会话结束、房主离开迁移、插件退出等路径调度清理（退出游戏模式后约 2 秒删除 `GameSaveData99` 及 Zone 快照，若已进入下一轮则自动推迟，下一轮进入前也会先删旧临时存档）。
  - 初始化 `SaveDataIndex=99` 的临时存档不显示在原生 0–3 存档菜单中。
- **被踢客人再次加入被重复踢出**：
  - `HostSession.KickInternal` 改为先发送可靠 `Kick` 消息，延迟 0.4 秒（Tick 中）再断开底层传输，避免客人先收到 `RemoteClosed` 而误判为“房主退出”。
  - 客人收到 Kicked 或隧道握手 `NotMember(kicked by host)` 时记录 `_kickedLobbyId`；`JoinFromUi` 对同一大厅直接拦截并提示“你已被该房间房主移出，无法再次加入”，公开列表该房间显示“已被踢出”且禁用加入，不再反复加入大厅/握手；房主在好友列表重新主动邀请该好友时（`InviteFriend` 清除黑名单）或客人收到该房间新邀请时解除拦截；加入其他新大厅自动清除。
- 单测仍为 118 通过 / 0 失败（协议仍 v16）。

## 3.53 全员共同剧情等待全员触发 / 剧情同步开关实时生效 / 跨场景传送防掉虚空 / 踢出申请审批 / 模式1全灭修正 / 高频日志降级（2026-12-30，协议 v17）

- **高频日志降级**：客人/房主隧道收包日志中 `Snapshots / Voice / Avatar` 通道改为 `LogDebug`，不再写入 Info 日志；控制/事件/基线仍保留 Info（排查日志更干净）。
- **全员共同剧情改为“所有人触发后再共同播放”**：
  - `CutsceneSync` 重写：`TimelineModulePlayer.Play` Prefix 拦截本地过场播放；本地首次触发时上报（每 key 一次）并等待房主放行；`PlayRemote` 授权后实际播放（抑制再次拦截）。
  - 房主 `OnlineRuntime` 新增 CutsceneGate：收集房主+当时房间内所有玩家的触发集合，全部触发后房主本地播放并广播 `CutsceneSync(Action=0)`；显示触发进度日志；某客人离开时从等待集合移除并重新判定；15 秒仍有人未触发时超时强制共同播放（防止卡死）；已播放过的 key 若后来有客人触发则补发播放指令。
  - 过场/开篇动画播放期间隐藏远端玩家镜像/显示代理（`CoopWorldQuery.IsLocalCutsceneActive`），避免开场动画中多余/偏移的房主模型。
- **剧情与房主同步开关实时生效 + 关闭时保留客人自身进度**：
  - `NetRunner.SaveSettings/ToggleStorySetting` 调用 `OnlineRuntime.OnLocalSettingsChanged()` 实时更新运行中的 `_clientGame.SyncStoryEnabled`（此前只在创建隧道时读取一次配置，房间内切换无效）。
  - 关闭剧情同步时，`AutoEnterGame` 仍使用临时存档 #99，但先把客人自己最新本地存档（0–3 号）文件及 Zone 快照复制到 #99，保留自己的进度/能力，再进入房主场景；不写入房主剧情/解锁/重生点数据，也不修改客人原存档。
- **跨场景追赶/传送防掉虚空**：
  - 目的地无地面时短暂重试（2.5 秒，期间若当前角色不在可行走地面先救回当前场景默认出生点 `CurrentSceneRoot.GetSpawnPoint()`），重试后仍无可站地面则回退到当前场景默认出生点并提示，不再回滚到旧场景坐标留在新场景掉虚空。
  - 检查点激活补丁（`SaveTriggerAction` / `TimelineSaveMoudle`）改用 `AvatarStateUtil.GetCurrentSceneName(gm)` 记录真实场景名（修复房主重生点 SceneName 与坐标来源不一致导致跨场景目标错误）。
- **被踢出后申请式重新加入（协议 v17 / Pump v2）**：
  - `PumpRejectReason.PendingApproval=9`；房主 `LobbyValidator` 对曾被踢 SteamID 返回 PendingApproval 并创建 10 秒有效加入申请（`_joinRequests`），不再直接永久拒绝；
  - 房主 HUD 显示“【加入申请】… 剩 N 秒 按 Y 同意 / N 拒绝”（含可点击同意/拒绝按钮）；键盘 Y/N 快捷处理；同意后从 `_kickedSteamIds` 移除该 SteamID（本次房间后续无需再申请），拒绝则标记一次拒绝让客人收到被拒提示；
  - 客人收到 PendingApproval 后保留在大厅、状态显示等待房主同意与剩余秒数，每 ~1 秒重试握手；房主同意后进入房间并清除本地被踢标记；10 秒超时自动离开并提示；公开列表对曾被踢房间显示“需申请/申请”按钮。
- **死亡模式1 卡死修正**：`HostPollTeamWipe` 不再要求房主会话必须为 `InGame`（房主单独进入存档时 HostSession 可能仍为 Lobby），房内无客人或客人未进入游戏时房主阵亡也判定全体阵亡并立即在上一重生点复活；客人加入后 `_hostBeginLoadPending` 使用 `IsHostInGameScene` 判断。
- 单测 118 通过 / 0 失败。
- 协议升至 **v17**（Pump 协议 **v2**，两端必须同时更新）。

## 3.54 普通攻击挥刀动画同步 / 投掷苦无与苦无闪现特效同步（2026-12-30）

- **其他端看不到平地上的挥刀动作**：
  - 根因：普通攻击动画由 `PlayerAttackPattern` 用 `CustomAnimator.SetInt(NormalAttack, attackIndex)` 驱动，而代理/镜像的 `PlayerAvatarAnimator` 只调用了 `SetTrigger(NormalAttack)`，且同状态挥刀（连击）因为 `state == lastState` 被直接跳过。
  - 修复：`AvatarStateMsg.ActionSeq / PlayerSnapshot.ActionSeq` 现携带本地普通攻击连段索引（`AvatarActionUtil.CaptureAttackIndex` 读取 `PlayerAttackPattern.AttackIndex`）；`PlayerAvatarAnimator.Apply` 增加 `actionSeq/lastActionSeq`，进入或连击变化时用 `SetInt(NormalAttack, index)` 驱动攻击动画；`PlayerCloneService`/`CoopRemotePlayerView` 同步记录 `LastActionSeq`。
- **其他玩家看不到投掷苦无 / 苦无闪现特效**：
  - 新增 `ShurikenFx(0x77)` 消息（Owner/Kind/坐标/角度/速度/射程/终点），房主按连接身份重写 Owner 并转发其他客人；`HostSession.ShurikenFxReceived`、`ClientSession.ShurikenFxReceived` 路由。
  - 新增 `ShurikenFxRuntime` + `ShurikenFxPatches`：本地主角 `CreateShuriken` 后上报投掷事件；`ShurikenTeleport` 前后记录起止点上报闪现事件。
  - 远端收到后纯视觉复现：投掷苦无从 `ProjectilePoolingManager.Pop("Shuriken")` 取出、禁用所有 Collider、`Shoot(0, speed, 本地主角)` 后由 `RemoteShurikenVisual` 按射程/速度定时安静回收（不结算伤害、不影响本地玩家苦无/连击状态）；闪现特效调用游戏原生 `PlayerRunTimeEffectManager.CreateRange(start,end)` 与 `BackgroundDecalManager.SpreadShurikenTrail(start,end)`。
  - 同时加固客人原生攻击转发：只转发 `IHitShapeQuery` 形状判定器（Box/Circle/Ray/BoxCast/MultiBox），忽略 TriggerSink/SingleTarget 判定器，避免纯视觉苦无被误当成本地攻击发给房主。
- 补丁登记新增 `CreateShuriken coop fx` 与 `ShurikenTeleport coop fx`（`PatchRegistry` 共 27 项）。
- 单测 119 通过 / 0 失败（新增 ShurikenFxMsg 编解码/截断/会话路由与房主重写 Owner 测试）。
- 该批次测试包使用协议 **v19**。

## 3.55 战斗、记号与苦无特效（v20 引入）

- 房主按回合、连接代次、双方在场代次、姿态和时效授权客人攻击，限制伤害和形状，并按序号和帧限频。受击包绑定目标、场景及在场代次，客人丢弃重复和过期命中。
- 使用原生命中激活通知支持首个激活帧。房主用客人身份结算攻击；记号归属绑定连接，原生重置确认后消费共享层数。
- 远端投掷使用独立精灵池。投掷和闪现成功后上报，房主只向同场玩家转发。房主和客人均须使用当前的 v27 测试包。

## 3.56 大厅准入与玩法规则整合（适用 v27 / Pump v3）

- 大厅、Pump 及会话使用同一 2–4 人上限。移交经 Steam owner 和新代次确认，继承容量、房间规则、密码盐和踢出名单，失败时由原房主恢复准入。
- Pump v3 与游戏会话绑定 SteamID、槽位、连接代次和加入请求编号。协议 v27 校验战斗标记及规则回合号，并处理共同剧情确认、全灭通知、检查点和追赶落地。
- 四语词表覆盖审批终态、移交状态、准入与密码错误。F9 同时显示会话与隧道版本。
- 手柄审批使用 HUD 显示的请求编号。手柄输入门控、语音按键和 F9 设备诊断随版本交付。

## 3.57 回合、加载与恢复（适用 v27 / Pump v3）

- 房主在客人进 #99 前发送剧情，收到本轮的数据确认及加载成功回执后开局。标题场景就绪时结算回合并通知客人回房间，快照、事件、基线和规则携带回合号。
- 基线请求与重组分别超时，按退避计划重试。协议解码校验负载、坐标、场景、枚举和数据预算。网络时钟使用非缩放时间。

## 3.58 手柄适配（适用 v27 / Pump v3）

- **GP-1 输入模型**　Core 的 `Input` 模块实现逻辑键、组合键和长按解析、按场景的冲突检测、活动设备、焦点与页签、摇杆死区和方向重复，以及文本编辑器与虚拟键盘。
- **GP-2 输入门禁与热键**　`GamepadInputService` 接入 Unity Input System，按手柄和键鼠的有效活动切换设备。模组面板和文字输入期间通过 `GamepadInputGate` 保留原生输入锁并屏蔽误触，恢复时等待已捕获的控件释放。`[Input]` 配置非法值回退到默认，冲突计入 F9 诊断。默认 `Select` 切面板，`Start+Select` 开关诊断，`North` 同意召集或审批，`West` 拒绝审批，`LB` 按住说话，`DpadDown` 切换自己静音。原版角色动作继续走既有联机路径。
- **GP-3 焦点导航**　房间、公开列表、好友、成员操作和五个设置页支持十字键或左摇杆导航，`South` 确认，`East` 返回，`LB` / `RB` 换设置页签。按控件 ID 保留焦点，自动滚动到可见位置，列表刷新后按当前布局确认。键鼠仍可操作。
- **GP-4 文本输入**　加入码、房间密码和留言优先使用 Steam 单行手柄键盘。取消、失败或 90 秒无回调时打开内置键盘。内置键盘有数字和 ASCII 布局，密码以掩码显示，实体键盘与内置键盘可编辑同一草稿。
- **四语与自动化验证**　GP-3/GP-4 及手柄界面补充词条后，简体中文、日本語、한국어与 English 均为 **392 个键**，键名与格式占位符一致。Release 单元及集成测试 **321 通过 / 0 失败**。现有 GP-2～GP-4 手工用例已纳入验收清单。
- **实机待验**　复验各类手柄的焦点与设备切换、Steam 键盘及回退、原版按键冲突，以及双机语音、审批与客人手柄战斗。步骤见 [8.37 手柄操作](06-待测试清单.md#837-手柄操作)。

## 3.59 网络系统提示本地化（I18N-4，适用 v27 / Pump v3）

- 已加入的客人通过 Control 接收房主的 `SystemChat`。留言按各端当前语言渲染，切换语言会重绘保留的系统留言。玩家聊天继续走 `ChatSend` 和 `ChatBroadcast`。
- 版本门禁、构建探测和客人进临时档的提示使用本地词表。F9 与日志保留构建、文件和异常详情。四语各新增 14 个词条，每种语言共 525 个。
- Release 测试通过 337 项，Mod Release 构建成功。Steam 双端验收见 [运行期语言与字体手工验收](../tests/InariOnline.Tests/LocalizationRuntime.manual.md#网络系统留言与版本门禁)。

## 3.60 四语校对与发布验证（I18N-5，适用 v27 / Pump v3）

- 逐项核对四语各 525 个键，校正 168 个键下的 273 处文案（简中 5、日语 88、韩语 102、英语 78）。统一了房主移交、加入码、追赶传送、语音等术语，更新了全员共同剧情的等待条件及手柄输入提示。
- 源码扫描覆盖 Mod、Steam、Game、Core。扫描发现的大厅兼容原因、系统留言标题和字体状态在界面渲染时已使用本地词表。中文日志和生成配置的注释继续供排查使用，F9 的探测详情与补丁异常保留原始技术信息。
- `python -X utf8 tests/check_language_tables.py --expected-count 525` 核对键集合、顺序、重复键、空值、异常字符、占位符和疑似中文残留。日文汉字结合逐条校对。源词表和临时发布目录中的词表均通过检查。
- Release 测试 337 通过、0 失败，Mod 构建 0 错误。临时目录中的插件共 14 个文件，清单的 13 项哈希一致。测试 ZIP 的 35 个路径及内容均已核验，含四语词表、Zpix 图集、安装说明和许可文档。
- 四语即时切换、实机排版与字体、双端系统提示和扩展词表回退待 Unity 实机复验。[8.40 国际化最终 QA](06-待测试清单.md#840-国际化最终-qai18n-5协议-v27--pump-v3)

## 3.61 PlayStation 手柄支持（适用 v27 / Pump v3）

- 按 Unity Input System 的布局、设备类型和描述识别 DualShock 4、DualSense、DualSense Edge、Xbox、Switch 与通用手柄。Steam 输入暴露的 XInput 设备使用 Xbox 提示。F9 显示手柄型号与设备族，四语各 525 个键。
- 游戏随附的 Input System 1.14 在事件回调前处理 PS4 和 PS5 的 USB、蓝牙输入报告，面键、肩键、扳机、摇杆、十字键、Options 和 Share / Create 使用通用 `Gamepad` 控件。模组采样跳过缺失控件，切换手柄时重新初始化手势状态。
- 面板、设置、文字输入、审批和召集按当前手柄与绑定渲染提示。PS4 / PS5 显示 × / ○ / □ / △，分别用 Share / Create 标记 `Select`。四个符号均在 Zpix 图集中。
- Release 测试 385 项通过，其中新增 48 项，Mod Release 构建成功。四语词表通过键数、顺序与占位符校验。
- 直连、Steam 输入包装、热插拔、文字输入和双端操作待实机验收。[PlayStation 手工验收](../tests/InariOnline.Tests/GamepadPlayStation.manual.md)

## 3.62 输入法、苦无钉附与日志稳定性（适用 v27 / Pump v3）

- 文本输入支持中文、日文和韩文 IME 组合候选与上屏，覆盖留言、房间密码、加入密码和加入码弹窗；`Backspace`/`Delete` 长按约 400 ms 后每 50 ms 连续删除，Steam 手柄键盘与内置虚拟键盘继续可用。
- `ShurikenFx` 扩展为 Throw、Dash、Stick、Remove，远端可显示飞行苦无和钉在墙、地面、敌人或 BOSS 上的苦无；实体锚点随房主快照实体移动，苦无在消耗、瞬移、清场、切场景或离房时移除。远端角色的错误白色瞄准箭头已隐藏，本地玩家箭头保留。
- Tunnel 逐包日志降为 Debug，关键事件保留 Info；修复 `TriggerWeakPointExplosion` Finalizer，避免退出或重载时产生 HarmonyX `__runOriginal` 错误。
- 本批 Release 测试 **409 通过 / 0 失败**。文本输入全局劫持随后覆盖原生输入、键鼠与手柄，留言历史仍可透传指针。[输入劫持回归](../tests/InariOnline.Tests/ChatInput.manual.md#文本输入劫持回归)
- 待 Unity 实机验证：中文输入法组合与上屏、苦无钉附跟随、远端箭头隐藏，以及联机日志不再逐包刷屏。手工步骤见 [ShurikenStuck.manual.md](../tests/InariOnline.Tests/ShurikenStuck.manual.md)。

## 3.63 全员共同剧情等待 HUD 与跨端进度（协议 v27 / Pump v3）

- `CutsceneSync (0x66)` 扩展 Waiting、Ready、TriggerTimedOut，使用可靠有序 Control 通道。Waiting 与 Ready 周期携带 `TriggeredCount`、`ExpectedCount` 和 `RemainingMs`，客人按 RTT 校准倒计时。协议升级为 v27，隧道使用 Pump v3。
- 右下角 HUD 展示当前场景最早截止的剧情等待状态。全员触发后进入独立的播放窗口，房主确认开始后发 Play。15 秒触发超时会放行已有的本地触发。规则关闭、切场景、回合结束、离场和重连清理对应状态。[共同剧情 HUD 手工验证](../tests/InariOnline.Tests/CutsceneHud.manual.md)
- 本批记录 Core HUD、等待判定及回合消息等测试 **413 通过 / 0 失败**，Mod Release 构建成功。

## 3.64 追赶按钮恢复与双端回归（协议 v27 / Pump v3）

- **追赶按钮（`4d86f24`）**　客人每秒补发在场状态。房主向所有已加入的客人按变化或约每 2 秒下发追赶状态。检查点在附近姿态可用时最多重试 8 秒，匹配通知用于确认。房主可接受尚未加载关卡中通过校验的检查点坐标。`LocalInGameplay` 检查活动关卡，HUD 显示落后点数及剩余次数。[追赶 HUD 手工验证](../tests/InariOnline.Tests/CatchUpHud.manual.md)
- **共同剧情（`493ef9d`）**　双端显示触发进度与倒计时。待实机复验接近 15 秒时全员触发、无人补齐时放行已有本地触发、多段剧情和退档清理。追赶换边、跨场景落地、旧协议拒绝和文本输入劫持一并纳入复验。[8.44 双端待测项](06-待测试清单.md#844-追赶与全员共同剧情-hud协议-v27--pump-v3)
- **自动化验证**　使用主仓库游戏和 BepInEx 引用运行 Release 测试，**429 通过 / 0 失败 / 0 跳过**，包含 `CatchUpHudTests` 和 `CutsceneHudTests`。追赶新增 1 个 HUD 键，共同剧情新增 6 个，四份词表各 541 键通过 `python tests/check_language_tables.py --expected-count 541` 校验。
- **审核存档**　2026-12-31 的两份报告沿用各自的审计基线。[大厅与语音](audits/2026-12-31-untested-audit-lobby-voice.md) · [玩法与界面](audits/2026-12-31-untested-audit-gameplay-ui.md)

## 3.65 大厅、房主移交和语音审核修复（协议 v27 / Pump v3）

- 会话阶段发布到 Steam 大厅。加载、BOSS 战和过场期间关入口，安全态或回大厅后重开；元数据漂移与入口写失败每秒修复。已按旧会话准入且仍在 Steam 大厅的客人沿用同进程断线重连。
- 移交等待有截止时间。Steam 将所有权归还时原房主恢复当前阶段，恢复失败时提示离房。新房主为旧成员退出留出 5 s 宽限。改密后客人在原大厅重新认证，待审批成员向新房主发起申请。
- 客人 Pump 对 SNS、Hello 和 LNL/会话准入分别采用 12 s、5 s、12 s 的期限。`RejoinToken` 继续保留供协议兼容，重启进程后走普通加入。
- 语音首包、首解码、播放器和监听器日志可用于 T-91。持续 5 s 无采集数据时显示暂不可用。输出配置变化后重建 PCM 缓冲和剪辑，回合结束清零诊断计数，静音立即清除本机发言提示。
- Steam 所有权传播和音频设备切换的实机步骤见 [LobbyVoiceAudit.manual.md](../tests/InariOnline.Tests/LobbyVoiceAudit.manual.md)。
- `VoiceEngine`、`VoicePlayback` 和 `VoiceCaptureWatchdog` 的生命周期、设备切换与静音清理沿用大厅审核修复，`OnlineRuntime` 同时保留死亡等待、按收件人召集、跨场景落地回执、追赶与共同剧情 HUD。


## 3.66 模式 1 死亡等待、按收件人召集与跨场景落地回执（协议 v27 / Pump v3）

- 模式 1 在房主取消开局、回大厅或客人离房时保留死亡等待，依靠 `InterruptHostRound` 与 `TeamRespawnState` 继续到原版回调完成。
- 召集使用每个收件人的 `Pending`、`Accepted`、`Declined`、`Expired`、`Unavailable` 终态，房主不预传送客人代理，跨场景传送通过 `GatherTransferTracker` 和 `GatherArrival` 回执提交实际落点。
- Release 自动化测试共 **481 通过 / 0 失败 / 0 跳过**，四语词表各 **541 keys**，通过 `python tests/check_language_tables.py --expected-count 541`。手工步骤见 [DeathGather.manual.md](../tests/InariOnline.Tests/DeathGather.manual.md)。

## 3.67 alpha-0.1.0 默认剧情与四人容量（协议 v27 / Pump v3，2027-01-01）

- `Story.SyncStoryWithHost` 与 `CoopClientGame.SyncStoryEnabled` 默认关闭，连接隧道时继续从配置写入运行时开关。剧情同步关闭时客人使用最新兼容主档及 Zone 快照的 #99 副本，无兼容主档时使用干净临时档。房主剧情、能力和重生点数据不会写入客人存档，客人仍通过基线/场景路径进入房主场景，仅在首次加入时对齐位置。
- `Network.MaxPlayers`、`HostOptions` 与 `SessionRules` 默认四人，配置有效范围为二至四人。无效 Host 容量回退至协议上限，Lobby/Pump/会话、Steam `CreateLobby` 和 `io_max`、成员槽位及 P1→P2→P3 移交均使用相同容量，原 v27 玩家 ID `0–3` 无变更。
- 客人快照视图按玩家槽位保存同场景队友镜像，客人名牌显示本机与可见远端队友。四人联机测试覆盖三位客人加入、满员拒绝、四人快照/语音成员表、接管顺序与迁移容量。
- Release 自动化测试 **507 通过 / 0 失败 / 0 跳过**，四语词表各 **541 keys** 并通过语言 QA。协议仍为 v27、Pump 仍为 v3。实机 Steam 双端和三客人场景表现仍需验证。

## 3.68 独立首领战联机（2027-01-02）

- 审核基线 `08b36e6` 的原版反编译与场景资源，确认三张挑战地图沿用 `GameMode`、#10 和原版独立成绩。基线模组会把这条路径当成普通战役，缺少挑战初始化、成绩隔离、重试和过图。见[首领战审核](audits/2027-01-02-boss-challenge-audit.md)。
- 房主从原版菜单开始挑战，客人自动用全新 #99 同场加入。每次重试或切到下一阶段时，沿用加载回执、基线和新回合，上一轮 #99 退出并在原生写盘后清理。房主保留原版通关记录与最好成绩。挑战进行中暂停迟到加入及断线重入，回标题后重开房间入口。
- 同场复用房主权威战斗、角色代理、记号与苦无、平衡和语音。新增阶段、生命数、计时、血条、韧性、动画状态、场地门和 BGM 参数同步，并给客人显示主要投射物、花瓣预警及爆炸范围。死亡模式 1 全灭时开始新挑战回合，模式 2 在当前挑战内复活。
- 版本为 **v27 / Pump v3**。首领战使用可选能力声明，旧 v27 仍可玩普通战役。Release 自动化测试 **529 通过 / 0 失败 / 0 跳过**，Mod 构建 **0 警告 / 0 错误**。四语新增 5 键，各 **546 键**，通过 `python tests/check_language_tables.py --expected-count 546`。
- Steam 四人实机、完整攻防与表现、各端回合转换及写盘隔离列入[待测试 T-161 至 T-169](06-待测试清单.md#846-独立首领战联机)。

## 3.69 首领战联机审查修复（协议 v27 / Pump v3，2027-01-02）

- 关闭审核 **H01–H08、M01–M04、L01、L04**。客人加载回执前完成首领实体关联、CustomAnimator 状态表和只读苦无锚点；表现状态附播放序号、片段键、进度与停止位，并兼容旧 39 字节状态。Kanae 动态危险按关卡根对象、首领和回合归属登记，接触扫掠按最近命中排序。危险预警进入快照优先选择并轮转，使用游戏时间与出生序号，统计快照丢弃。
- 场景出口、选关和计时器在原生副作用前提交联机请求。拒绝时保持输入与交互可用；失败请求恢复重试入口。全灭凭据在接受重开后消费，短暂拒绝会重试，持续拒绝后向全队发安全复活通知。挑战加载等待期间接管死亡，通关后死亡不再等待重开并回到计时器附近的可站立点。
- InGame 迟到加入与回 Lobby 后幂等协商挑战能力，仍按连接代次隔离旧能力。韧性协议上限 12800，BossDefenceUI 硬限制 128 段；普通血量与机制血量分开显示。挑战钩子、反射绑定与客人原生写盘空闲绑定组成启动能力预检。
- Release 自动化测试 **540 通过 / 0 失败 / 0 跳过**。Mod Release 构建 **0 错误**；NuGet 漏洞索引不可达产生 NU1900 警告。四语词表各 **546 键**，语言表检查通过。未改版本号、发布脚本或审查报告。
- 新增实机步骤见 [T-170 至 T-174](06-待测试清单.md#846-独立首领战联机)。三图动画与锚点、active scene 分离下的 Kanae 长矛、拒绝/超时回滚、慢加载死亡、结果期安全复活和稠密危险预警仍待 Unity/Steam 多实例复验。

## 3.70 alpha-0.1.1 发布审查修复与版本（协议 v27 / Pump v3，2027-01-02）

- **H-1 版本与 wire 兼容**：产品版本升级为 0.1.1，`GameBuildCatalog.WireCompatibleVersion` 与兼容别名 `ModVersion` 保持 `0.1.0`。Pump Hello、JoinRequest、会话默认值、LobbyHandoff `io_mod` 和 Steam `io_mod` / `io_ver` 都保留 wire 值；F9 读取产品版本。两版普通战役双向兼容，旧客户端缺少首领战能力，混合版本房间不能开始挑战。
- **M-2 客人攻击发送**：命中代次用有限发送状态跟踪，只在 `SendGuestAttack` 返回成功时停止重试；CombatScene 授权尚未到达时最多重试 30 次，成功后不会重复提交。本地状态单测覆盖失败重试、成功停止和尝试上限。普通战役与首领战共用此路径。
- **L-1 聊天文本**：留言板中的玩家昵称和留言、头顶气泡都按纯文本转义小于号，系统聊天保留可信模板与频道颜色。测试覆盖记录文本不变和显示转义。
- **M-1 已知限制**：为保持 v27 / alpha-0.1.0 兼容，未改变快速 SHA-256 房间口令校验协议。公开大厅校验值可被离线猜测，建议使用高熵随机口令；慢速 KDF 或 PAKE 安排到后续协议版本。保留现有正确/错误口令在线校验测试。
- 延续 3.69 首领战审查修复，补足发布版号、旧 wire 握手兼容与混合版本挑战能力隔离。增加 T-175 验收 alpha-0.1.0 ↔ alpha-0.1.1 普通战役双向加入，以及挑战能力要求。
- Release 测试 **546 通过 / 0 失败 / 0 跳过**，Mod Release 构建 **0 错误**，语言表四语各 **546 键**且通过检查，`git diff --check` 通过。NuGet 漏洞索引不可达产生测试 4 条、构建 6 条 `NU1900` 警告。Steam 多端挑战实测仍待 [T-161 至 T-175](06-待测试清单.md#846-独立首领战联机)。
