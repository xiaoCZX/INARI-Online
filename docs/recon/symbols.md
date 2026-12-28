# 符号表（M0 侦察 · 真实类型/成员）

> 来源：对 `Game.bak/Inari_Data/Managed/Inari.Runtime.dll`、`Assembly-CSharp.dll` 的反编译阅读 + 运行时验证。仅记录符号与行为要点，不包含反编译源码。

## 入口与全局

| 符号 | 位置 | 备注 |
|---|---|---|
| `GameManager : Singleton<GameManager>` | `Inari.Runtime` | `[SerializeField] private PlayerStateMachine _playerStateMachine;`；`public PlayerStateMachine PlayerStateMachine => _playerStateMachine;`；子系统字段：`CameraManager`、`GameSettingManager`、`UIManager`、`SceneTranslationManager`、`InputManager`、`SteamService`、`ObjectPoolingManager`、`TimeManager`、`EventBusManager`、`DifficultyManager`、`DataManager` 等 |
| `GameManager.PlayMode` / `SetPlayMode(PlayMode, bool force)` | 同上 | `PlayMode`：`LoadingMode`、`MenuMode`、`GameMode`、`CutSceneMode`、`InGameCutSceneMode`、`ReStartMode`、`PauseMode`、`ShopMode`、`FreeCutSceneMode`；`CutSceneMode/LoadingMode/ReStartMode/MenuMode` 时清空苦无；`ReStartMode` 隐藏鼠标 |
| `GameManager.MoveScene(string, bool skipTransition, bool isLoad)` / `MoveSceneImmediate` / `MoveScene2NextStage` / `MoveSceneStage` | 同上 | 更新 `OutGameData.CurrentSceneName/SpawnPoint/BeforeSpawnPoint`，再调用 `SceneTranslationManager.SwitchScene(...)` |
| `GameManager.GetBossesNonAlloc`、`GetEnemy(Transform)`、`GetEnemies` 等 | 同上 | 用于遍历场景敌人/Boss |
| `SteamService` | `Inari.Runtime` | `public const uint AppId = 5573140u;`；`[RuntimeInitializeOnLoadMethod(BeforeSceneLoad)] Boot()` → `RestartAppIfNecessary(5573140)` + `SteamAPI.InitEx()`；`Tick()` → `SteamAPI.RunCallbacks()`；`Release()` → `SteamAPI.Shutdown()` |
| `Singleton<T>` | `Inari.Runtime`（全局命名空间） | 全局单例基类 |

## 玩家与输入

| 符号 | 备注 |
|---|---|
| `PlayerStateMachine` | 继承状态机；字段/属性：`GFX`、`_shurikenModule`、`_stealthModule`、`_doorPromptModule`、`_clutch`、`InputController`、`CombatProfile`、`PhysicsProfile`、`Entity`、`PlayerRunTimeData`；方法：`OnTeleport(Vector3, bool isStuck)`、`GetFaceDirection()`、`GetColliderCenter()`、`TryConsumeDeathRestartOverride()`、`SetDeathRestartOverride(Action)`、`TryReviveFromBossKill()`、`ReviveForTimelineReplay()`、`ResettleAfterStreaming`、`IsCommonAttackWeakPointExplosionEnabled` |
| `PlayerInGameEntity` | `Initialize(PlayerStateMachine)` 设置基础属性：`WeakPointCooldown=10f`、`WeakPointMaxStack=3f`、`WeakPointRange=1f` 等；`Reset()` 从 `DifficultyPreset.clutchCharges` 初始化 `ClutchCharges` |
| `PlayerInputController`（`MonoBehaviour`，`[RequireComponent]` 由 `PlayerStateMachine` 引用） | `InputX/InputY/JumpPressed/StealthPressed/StaminaDrainPressed/SkillPressed/LeftTriggerPressed`、`IsInputable`、`SetInputable(bool)`、`SetInputRestriction(IReadOnlyList<KeyType>)`、`ClearInputRestriction()`、`OnInputAction`；`OnEnable/OnDisable` 订阅 `Singleton<GameManager>.Instance.InputManager` 的事件（见报告） |
| `InputManager` | `GameManager.InputManager`；事件：`OnMovementHorizontal`、`OnMoveMentVertical`、`OnJumpPerformed/Canceled`、`OnAttackPerformed`、`OnThrowPerformed`、`OnDashPerformed`、`OnInteractivePerformed`、`OnShurikenMovePerformed/Canceled`、`OnShurikenBlowPerformed`、`OnStealthPerformed/Canceled`、`OnStaminaDrainAttackPerformed/Canceled`、`OnDashAttackPerformed`、`OnSkillSlot1/2Performed`、把手事件等；`GetCurrentHorizontalInputState()`、`CurrentUsedDeviceType` |
| `PlayerInputActions`（`Assembly-CSharp`） | 由 Input System 生成 |

## 苦无与瞬移

| 符号 | 备注 |
|---|---|
| `ShurikenObject : SkillObject` | 属性 `PlayerInGameEntity { get; private set; }`（`Shoot()` 中由 `shooter as PlayerInGameEntity` 赋值）、`StuckInGameEntity { get; private set; }`、`DistanceFromShooter`、`LastFlightDir`；方法 `Shoot(int damage, float moveSpeed, InGameEntity shooter)`、`TryDestroyShuriken(ShurikenDisappearType)`、`EndFrameFollow()`、`BeginFrameFollow(...)` |
| `PlayerShurikenModule` | `List<ShurikenObject> ActiveShurikens`；`ShurikenTeleport()` 取 `ActiveShurikens.OrderByDescending(s => s.DistanceFromShooter).FirstOrDefault()`；若 `StuckInGameEntity != null`，取该实体的 `ShurikenComponent.TryComputeTeleportPos` 与 `RequestShuriken()` 后传送；`ClearShurikensQuietly(bool)`、`ResetThrowCooldowns()` |
| `ShurikenComponent` / `ShurikenComponent<T1>` | `ShurikenObject` 属性；`Owner`；`protected PlayerStateMachine player => Singleton<GameManager>.Instance.PlayerStateMachine;`（**单玩家硬编码**）；`ShurikenInfo` |
| `EnemyShurikenComponent.RequestShuriken()` | 若 `Owner.BuffComponent.CanShurikenHit()`：`Owner.EnemyWeakPointComponent.RequestWeakPoint(1, angle, PlayerStateMachine.Entity.StatComponent.GetFinalStat(WeakPointCooldown), isStick: true, Owner)`，并 `Owner.RequestDamage(new DamageSender(ShurikenDashDamage, player.Entity){AttackType=ShurikenDash})` |
| `BossShurikenComponent.RequestShuriken()` / `StuckShuriken()` | 同上，另有 `groundSnapMaxHoverHeight`、`ComputeTeleportPos` |
| `PlayerWeakMarkPoint` | 空 `MonoBehaviour`（未找到逻辑，可能是场景标记组件） |

## 记号（WeakPoint）与引爆

| 符号 | 备注 |
|---|---|
| `WeakPointComponent : EntityComponent` | `MaximumWeakPoint => 3`；`WeakPoint`、`ResetTime`、`Owner`、`IgnoreWeakPoint`、`OnWeakPointChanged`；`RequestWeakPoint(WeakPointInfo)` / `RequestWeakPoint(int amount, float angle, float resetTime, bool isStick, InGameEntity source)`；`virtual ResetWeakPoint()` |
| `WeakPointInfo` | `Amount`、`Angle`、`ResetTime`、`IsStick`、`Source`、`WeakPointSide` |
| `EnemyWeakPointComponent : WeakPointComponent` | `MaximumWeakPoint => PlayerStateMachine.Entity.StatComponent.GetFinalStat(StatType.WeakPointMaxStack)`；`Update()` 在 `ResetTime` 到期后发布 `ActionEvent{ActionMessage="WeakPointReset"}` 并 `ResetWeakPoint()`；`OnWeakPointChanged`、`OnWeakPointRanged` |
| `WeaktableCharacterInGameEntity` | `EnemyWeakPointComponent` 公开字段；`WeakPoint => EnemyWeakPointComponent.WeakPoint`；`ShurikenComponent` 抽象属性 |
| `EnemyInGameEntity` / `BossInGameEntity` | 实现 `IDamageReactionHost`；`OnWeakPointExplosionTriggered(int stack)` 内调用 `EnemyWeakPointComponent.ResetWeakPoint()` |
| `DamageReactionModule`（静态） | `Apply(host, receiver, reactions, weakPointExplosions)`；`TryResolveAsWeakPoint(reactions, attackType)`；`private static void ApplyEntry(...)`；`public static void TriggerWeakPointExplosion(IDamageReactionHost host, IReadOnlyDictionary<int, WeakPointExplosionEntry> table, DamageSender sender)` |
| `EnemyDamageReactions`（`DHUtil.DamageReaction`） | `Table`（攻击类型 → `DamageReactionEntry`，其中 `CommonAttack/StrongAttack/StaminaDrainAttack/ShurikenDashAttack/ShurikenBlow/ProjectileShuriken/ExplosiveShuriken` 等 `ResolveAsWeakPoint=true`，`WeakPointExplosion` 多为 `Always`，`ProjectileShuriken` 为 `OnlyWhenMax`）；`WeakPointExplosions`：1/2/3 层对应 `StackHit1/2/3` + `Eff_WeaknessExposure_ver1/2/3` |
| `BossDamageReactions`（`DHUtil.DamageReaction`） | `WeakPointExplosions = EnemyDamageReactions.WeakPointExplosions` |
| `DamageSender` | `Source`（`InGameEntity`，攻击者）；`AttackType`、`DamageProfile`、`Angle`、`DirectionX`、`HitOrigin` |
| `DamageReceiver` | `ResolvedWeakPoint(WeakPointComponent)` 等 |

## 死亡、重生点与场景

| 符号 | 备注 |
|---|---|
| `PlayerDeadState : PlayerState` | `Enter()`：触发 `AnimationParameter.Dead`、禁用输入与碰撞体、`OutGameData.PlayerDeadCount++`、`SaveOutGameData()`、BGM 快照、清空第一把苦无；`LateUpdated()`：等动画结束 → `TryConsumeDeathRestartOverride()`，否则 `EventBus.Publish(new GameRestartScenarioEvent())` |
| `GameRestartScenarioEvent`（`DHUtil.Scenario`） | 订阅者执行单机重开流程（见 `GameManager` 构造/订阅处） |
| `SceneTranslationManager` | `RestartStart()`（死亡 UI 淡入 + 黑屏遮罩）、`RestartEnd(bool sceneArrival, Action onRespawnPoint)`（黑屏淡出、调用 `deathUI.PlayerDeadRoutineOutro(onRespawnPoint)`）、`SwitchScene(...)`、`NonTransitionSwitchScene(...)` |
| `InGameHubTriggerAction : SaveTriggerAction` | `[SerializeField] InGameHubUI`、`[SerializeField] HubData hubData`；`ExecuteAction` → `OutGameData.UnlockHub(hubData.HubId)` + 显示 `InGameHubUI` + `UIManager.PushPauseUI(ui)`；监听 `HubUIClosedEvent` |
| `HubData`（`ScriptableObject`） | `HubId`、`DisplayName`、`SceneReference` |
| `OutGameData` | `UnlockHub(string)`、`SpawnPoint`、`StageSpawnPoint`、`BeforeSpawnPoint`、`CurrentSceneName`、`BeforeSceneName`、`PlayerDeadCount`、`CommitPendingSkillUnlocks()` 等 |
| `DataManager` | `OutGameData`、`SaveOutGameData()`、`SaveWorldState()`、`ClearPersistenceData()`、`AddPersistenceData(...)` |
| `PlayerStateMachine.SetDeathRestartOverride(Action)` | 死亡后可消费的自定义重开回调（可用于接管联机死亡） |
| `PlayerClutchModule` / `DifficultyPreset.clutchCharges` | 故事模式“魂片”相关 |

## 验证记录（2026-12-28 实测日志摘要）

```
[Gate] Supported: 游戏版本受支持：Playtest 2026-12-27 文件构建（Unity 6000.3.9f1）（242d918f09f6c2ed）
[Gate] onlineEntryAvailable=True (enabled=True, gate=Supported, patches=4/4)
[Patch] OK EnemyShuriken.RequestShuriken (mark ownership)
[Patch] OK BossShuriken.RequestShuriken (mark ownership)
[Patch] OK EnemyWeakPoint.ResetWeakPoint (mark reset)
[Patch] OK DamageReactionModule.TriggerWeakPointExplosion (detonation eligibility)
[UI] Zpix 已加载（AddFontResourceEx=2）；fontNames=Zpix/Zpix (最像素)/Zpix Regular
[Online] Steam 已附着：appId=5573140 steamId=76561199688824111 persona=... overlay=False relay=Attempting
[Lobby] 大厅已创建 lobby=109775244801570678 max=2 nonce=620ac411342d1bad metadataOk=True
[SNS] 监听 socket 已创建 (vport=0, forceRelay=False)
[Tunnel] 房主隧道已启动：SNS 监听 socket=131073，LNL 回环端口=58100
[Online] 已登记房主玩家实体用于记号归属判定
[Online] 中继网络访问 就绪：k_ESteamNetworkingAvailability_Current (net=..., relay=...)
```
