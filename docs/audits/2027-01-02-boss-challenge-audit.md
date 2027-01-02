# 2027-01-02 首领战联机审核

## 结论

基线 `08b36e6` 的独立首领战 **不支持可用的联机流程**。Steam 房间和通用战斗层能继续运行。客人会收到真实场景名，但仍走战役进档，缺少挑战初始化、专用记录隔离、同场重试和阶段切换。现有实体快照也不足以重放首领的阶段表现和场景机关。

审核读取 `Game.bak/Inari_Data/Managed/Inari.Runtime.dll` 与 `Assembly-CSharp.dll` 的 ILSpy 9.1 反编译。两份程序集的 SHA-256 前缀分别是 `cd4f0c6f3dbb` 和 `f19cdab9c190`，对应项目已支持的 Playtest 构建。下表原生行号以 `ilspycmd -p --nested-directories` 生成的文件为准。首领战调用链在 `Inari.Runtime.dll`，`Assembly-CSharp.dll` 没有平行入口。场景名和场景组件另从同一安装的 `data.unity3d` 核对。

## 原版流程

| 环节 | 证据与行为 |
|---|---|
| 主菜单与选关 | `MainMenuUI.cs:144–145,213–229` 处理 `bossChallenge` 按钮，确认后打开 `BossChallengeSelectUI`。`BossChallengeSelectUI.cs:202–234` 的点击和确认键共用 `StartSelected`，第一页解锁，后续页读取前一页的本地通关记录。`GameModeSelectUI.cs:76–95` 的普通模式面板只提供普通和困难战役。任何调用原生挑战方法的界面都会走同一个字符串重载。 |
| 场景与存档 | `GameManager.cs:327–347` 根据 `SceneReferenceData` 或默认设置解析场景，清空持久化注册，重建 `SavePaths.kBossChallengeSlot`（`SavePaths.cs:17`，#10），载入困难档，解锁普通和爆炸苦无，补耐力，保存并以 `isLoad: false` 进场。`SceneTranslationManager.cs:151–194,421–430` 卸载旧场景、载入场景、应用世界初始状态并采用场景自带的 `PlayMode`。`PlayMode.cs:1–12` 没有独立挑战枚举。`DifficultyManager.cs:81` 按 `BossChallengeStage.IsActive` 选挑战难度。 |
| 挑战地图 | `globalgamemanagers` 的 `BuildSettings.scenes` 索引 35、36、37 是 `Scene_BossChallenge_0`、`Scene_BossChallenge_1`、`Scene_BossChallenge_2`。三个 `SceneRoot.PlayMode` 序列化值均为 0（`GameMode`）。三图各有 `BossChallengeStage`、`BossChallengeTimer` 和首领，第一图为守门人，后两图为 Kanae。前两图有指向下一图的 `SceneMoveTrigger`，第二图的出口还挂有 `BossChallengeBgmStopTrigger`。`SceneMoveTrigger.cs:18–39` 从玩家碰撞调用 `MoveScene2NextStage`，普通过图路径继续使用当前槽。 |
| 战斗与阶段 | `BossBlackboard.cs:321–367,499–522,1014–1050` 启动首领、绑定 Boss HUD、打开竞技场相机、关门并开始 BGM。`BossBlackboard.cs:1365–1399,1617–1683` 在掉命时恢复下一条血并切换阶段，按血线推进音乐参数，终结时切换 BGM、收回战斗状态并开启击杀演出。三张图还原有存档触发和环境机关。`BossChallengeAxeTracker.cs:16–50` 清除守门人的反弹斧，`BossChallengeWalkAnimationSync.cs:18–38` 调整走路动画速度。Kanae 变体还使用 `KanaeBomb`、`KanaePetalField` 和 `HitInstance` 生成长矛、引爆和花瓣范围攻击。 |
| 通关、计时和重试 | `BossChallengeStage.cs:50–71,82–131` 按首领开战开始计时，暂停时停止累加，最后一命耗尽时冻结时间，无过场击败回调提交通关并控制首领隐藏。`BossChallengeTimer.cs:49–58,112–181` 在场内计时器显示通关时间与互动提示，确认后调用 `BossChallengeStage.Restart`（179–183），停止音乐并以同一个场景名重新开 #10。`BossChallengeRecord.cs:27–33,62–68` 更新内存缓存并写入 `SavePaths.SettingFile` 的 `BossChallengeCleared` 和按场景划分的 `BossChallengeBestTime_*`。藏在 #99 中的挑战进度本身无法阻断这两项写入。 |
| 死亡、退出 | `PlayerDeadState.cs:12–55` 保存死亡计数、停止首领 BGM，死亡动画结束后走覆盖回调或 `GameRestartScenarioEvent`。后者的 `ExecuteScenarioRoutine` 会重置全部实体和对象池并恢复存档。`PauseUI.cs:199` 与 `GameInGame2MainMenuScenarioEvent.cs:5–19` 走原版保存及回主菜单。`BossChallengeBgmStopTrigger.cs:7–13` 在下阶段出口停止 BGM 和环境音。 |

`GamePlaySettingUI.cs:211–226` 在挑战中隐藏切换简单难度的入口。原版记录函数以场景名和用时为输入，未检查玩家人数。联机沿用房主正常的挑战记录格式，成绩界面使用场内计时器和原版选关页。`KanaeBomb.cs:1346–1388`、`KanaePetalField.cs:887–907` 和 `KanaeChainBomb.cs:174–202` 的范围攻击走原版 `HitInstance`，`Projectile.cs:155–163` 的斧头类实体用触发器。静态刺的玩家判定见 `SettedSpike.cs:17–38`。

## 基线模组审计与修复清单

下表模组行号对应 `08b36e6`，可用 `git show 08b36e6:<path>` 复查。

| 范围 | 基线证据与缺口 | 修复 |
|---|---|---|
| 房间、加载和基线 | `OnlineRuntime.cs:555–570,1531–1583` 依据已加载的关卡根与状态判断，与普通关卡命名无关，但所有 `BeginLoad` 都用模式 0。`HostSession.cs:763–854` 默认发送并等待战役剧情同步。`CoopNetGames.cs:450–464,573–594,820–949` 走战役存档准备和初次跟随，随后有意停止跟随房主过图。基线是 UTF-8 场景名，快照以场景哈希及回合关联。 | 识别原版三张场景，单独进档，继续使用 LoadComplete、快照、基线、超时和回退。房主换阶段或同场重试时开新回合。 |
| 存档与记录 | `CoopGuestSave.cs:52–82,119–158` 按对象和代次持有 #99，并等待原生写盘闲置才清理。默认进场会复制本地普通存档，剧情同步开启时会取房主战役数据。客人也能执行原版设置文件写入。 | 挑战客人每轮建立全新 #99，并复用原生挑战条件。挑战隔离战役 StorySync；成绩仅由房主保存。 |
| 实体、攻击、机关 | `EntitySyncRuntime.cs:144–213,281–438,496–547` 只采集敌人/首领生命、位置及原型，绑定后停本地 AI 和碰撞，不驱动首领生命周期。`CombatSyncRuntime.cs:99–187,415–484` 可将玩家攻击交给房主，也可转发首领形状命中，但触发器型投射物另走原生碰撞。苦无和记号有现有的专用同步。 | 复用同场权威同步，补首领阶段、动画、HUD、门、计时以及实测风险较大的动态投射物和范围攻击。 |
| 生死、规则和社交 | `RespawnRuleRuntime.cs:102–167` 的等待结束会发布原生全场重开。`OnlineRuntime.GameplayRules.cs:250–271,756–832` 的全灭检测、在线姿态以及死亡上报可复用；战役追赶、召集和共同剧情可能跨场或触发原版副作用。语音按会话回合建立，玩家镜像和气泡按同场哈希工作。 | 以房主控制挑战重试和换图。挑战中关闭跨场队伍调度，保留姿态、战斗、语音和社交，迟到和断线重入按游戏进行中拒绝。 |

`SteamLobbyService.cs:283–284,528–535,945–951` 的大厅筛选和回调识别 `io_mode=coop` 与 `io_join`。`HostPump.cs:254` 的 Pump 版本门禁在游戏会话之前，`TransportPacketAdapter.cs` 将 Control、Snapshot 等通道原样送到会话。`LobbyAdmission.CanStartJoin` 会放行仍在 Steam 房间的已准入身份，因此挑战需在 Pump 和会话额外关闭该入口。`VoiceEngine.cs:86–102,320–342` 依据会话是否在加载或游戏中处理采集、路由和清理，无首领战场景名特判。

## 本次实现边界

- 房主用原版挑战入口。客人每轮用新 #99 和原版挑战初始化，保留游戏自带计时显示，挑战成绩与最好成绩只在房主端写入。旧 v27 客人仍能参加战役。
- 首领阶段、生命数、血量、韧性、动画状态、原版 BGM 参数、场内通关时间和场景门按房主状态驱动。斧头、长矛及连锁炸弹用本机已加载的精灵或轮廓显示，花瓣点燃、落点预警及爆炸使用按快照预算同步的提示。静态环境碰撞按原版在本地执行。首领 AI 继续用原版选目标逻辑，客人的伤害与受击由房主结算。
- 挑战中的模式 1 全灭以新回合重试，模式 2 在当前地图恢复本地角色。通关后队伍保留在当前挑战地图读秒和确认出口，房主重试、换关或返回标题时清理上一轮。

## 风险与实机验证

- 客人重现首领动画状态和主要攻击区域。复杂粒子、尾迹、装饰破坏及终结演出的逐帧一致性超出本次同步范围。需要分别验收守门人的反弹斧、Kanae 的投射物及爆炸、阶段切换和终结。
- Steam 好友邀请、四人延迟、标题返回、#99 文件回收与房主记录落盘需要多实例实机确认。单元测试可验证编码、回合隔离、准入和存档策略。
