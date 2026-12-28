# M0 侦察报告 · INARI Playtest 构建（2026-12-27 文件）

> 侦察日期：2026-12-28 · 样本：`Game.bak/`（与 Steam 实际安装目录 `steamapps/common/INARI Playtest` 的 `Inari.Runtime.dll`、`Assembly-CSharp.dll` SHA-256 完全一致）

## 1. 构建信息（已实测）

| 项 | 结果 |
|---|---|
| 游戏目录结构 | `Inari.exe`、`Inari_Data/`、`MonoBleedingEdge/`、`UnityPlayer.dll`、`D3D12/` |
| Unity 版本 | **6000.3.9f1**（`Inari.exe` / `UnityPlayer.dll` 产品版本 `6000.3.9f1 (7a9955a4f2fa)`；BepInEx 日志 `Running under Unity v6000.3.9.8034645`） |
| 脚本后端 | **Mono**（有 `MonoBleedingEdge/` 与 `Inari_Data/Managed/Assembly-CSharp.dll`，没有 `GameAssembly.dll` / `il2cpp_data`） |
| 启动 build-guid | `1a13d9bb45d4432b948d44dee6106dc0`（`Inari_Data/boot.config`） |
| Steam AppID | **5573140**（`SteamService.AppId = 5573140`，Playtest；代码中写死，并用 `SteamAPI.RestartAppIfNecessary(5573140)`） |
| Steam 封装 | **Steamworks.NET 2025.165.0**（`com.rlabrecque.steamworks.net.dll`，`Inari_Data/Plugins/Steamworks.NET.txt`：Steamworks SDK 1.65，Steam API DLL 10.73.00.09） |
| 原生 Steam 库 | `Inari_Data/Plugins/x86_64/steam_api64.dll`，文件版本 10.87.46.89，319,128 字节；`ISteamNetworkingSockets` 可用（实测 `CreateListenSocketP2P` 返回有效句柄 131073） |
| 游戏主程序集 | `Inari.Runtime.dll`（3,145,216 字节，反编译约 1,676 个类型，游戏逻辑几乎全部在这里）；`Assembly-CSharp.dll`（219,648 字节，仅 18 个文件：输入动作、渲染 Feature 等） |
| BepInEx | `5.4.23.5`（工作区压缩包，x64）实测可加载 Unity 6000.3.9f1 Mono 并运行插件 |

**构建指纹**（`InariOnline.Core.GameBuild.GameBuildFingerprint` 计算）：

```
BuildGuid      = 1a13d9bb45d4432b948d44dee6106dc0
Inari.Runtime  = cd4f0c6f3dbb2123b922de27c0e304247c1e89437c519e90112ee6b0c853350f
Assembly-CSharp= f19cdab9c19035c854728997d557077695b71521136479ce798f7dadf77f4ab8
steam_api64    = e6d9bafb9a41e42fba7b21553db49f8719027af3f0deb23ff86cfc44d60e776d
Fingerprint    = SHA256("guid|runtime|csharp|steam_api") = 242d918f09f6c2edb9dbd364414520e6f47b925fca79f79db0ae717d906fcba0
ShortTag       = 242d918f09f6c2ed（写入 Steam 大厅 io_game）
```

## 2. 关键系统与补丁点（真实符号）

| 系统 | 真实类型 / 成员 | 说明 |
|---|---|---|
| 游戏根管理器 | `GameManager : Singleton<GameManager>` | 私有 `[SerializeField] _playerStateMachine`，公开只读 `PlayerStateMachine`；含 `InputManager`、`SteamService`、`SceneTranslationManager`、`DataManager`、`EventBusManager`、`DifficultyManager`、`UIManager` 等子系统；`SetPlayMode` 在 `ReStartMode/MenuMode` 会清空苦无并停用玩家/相机 |
| 玩家状态机 | `PlayerStateMachine : StateMachine<PlayerStateType, PlayerState, PlayerStateMachine, PlayerInGameEntity, PlayerCollision2D>` | `InputController`、`CombatProfile`、`PhysicsProfile`、`_shurikenModule`、`Entity`；`SetDeathRestartOverride/TryConsumeDeathRestartOverride`、`TryReviveFromBossKill` 等 |
| 玩家输入 | `PlayerInputController`（590 行）；`InputManager`（运行时在 `Inari.Runtime`，字段 `GameManager.InputManager`） | `OnEnable` 订阅 `InputManager` 的 `OnMovementHorizontal/OnMoveMentVertical/OnJumpPerformed/OnJumpCanceled/OnAttackPerformed/OnThrowPerformed/OnDashPerformed/OnInteractivePerformed/OnShurikenMovePerformed/OnShurikenBlowPerformed/OnSkillSlot1/2...`，写入 `InputX/InputY/JumpPressed/...`；`SetInputable` |
| 输入资产 | `Assembly-CSharp` 的 `PlayerInputActions`、`EditorInputActions` | 使用 Unity Input System 包 |
| 苦无模块 | `PlayerShurikenModule`（1,959 行） | `List<ShurikenObject> ActiveShurikens`；`ShurikenTeleport()` 只从自己的 `ActiveShurikens` 中选 `DistanceFromShooter` 最大者；`ShurikenObject.PlayerInGameEntity` 在 `Shoot()` 中由 shooter 赋值；`ShurikenObject.StuckInGameEntity` 记录扎在哪个实体上 |
| 弱点/记号组件 | `WeaktableCharacterInGameEntity.EnemyWeakPointComponent`；`EnemyWeakPointComponent.MaximumWeakPoint => PlayerStateMachine.Entity.StatComponent.GetFinalStat(WeakPointMaxStack)`；`WeakPointInfo { Amount, Angle, ResetTime, IsStick, Source, WeakPointSide }` | 层数上限默认 3（`PlayerInGameEntity.Initialize` 设置 `WeakPointMaxStack=3`）；`EnemyWeakPointComponent.Update` 在 `ResetTime` 到期时发布 `WeakPointReset` 并调用 `ResetWeakPoint()` |
| 打记号入口 | `EnemyShurikenComponent.RequestShuriken()`、`BossShurikenComponent.RequestShuriken()` | 两者都调用 `Owner.EnemyWeakPointComponent.RequestWeakPoint(1, angle, WeakPointCooldown, isStick: true, Owner)` —— 注意 `Source` 传的是**敌人自己**而不是玩家，原生没有“谁打的”归属 |
| 引爆入口 | `DamageReactionModule.ApplyEntry(...)` → `TriggerWeakPointExplosion(host, table, sender)`；`EnemyDamageReactions.WeakPointExplosions`（`WeakPointExplosionTrigger.Always` 或 `OnlyWhenMax`） | `sender.Source` 为攻击者 `InGameEntity`；`host` 实现 `IDamageReactionHost`（`EnemyInGameEntity` / `BossInGameEntity`，均继承 `InGameEntity`）；爆炸内部多处直接引用 `Singleton<GameManager>.Instance.PlayerStateMachine`（音效位置、朝向等） |
| 死亡与重开 | `PlayerDeadState.Enter()` → `LateUpdated()` 中 `EventBus.Publish(new GameRestartScenarioEvent())`；`SceneTranslationManager.RestartStart()` / `RestartEnd()`；`DeathUI` | `PlayerDeadState.Enter` 停用碰撞体、记录 `OutGameData.PlayerDeadCount++`、清空第一把苦无、停 BGM；随后由重开流程处理 |
| 重生点/存档点 | `InGameHubTriggerAction : SaveTriggerAction`（`HubData hubData`，`InGameHubUI`）→ `DataManager.OutGameData.UnlockHub(hubData.HubId)`；`OutGameData.SpawnPoint` / `StageSpawnPoint` / `UnlockHub`；`GameRestartAtHubScenarioEvent` | 游戏里的“重生点”即 Hub（神龛/存档点）。`GameManager.MoveSceneImmediate` 会记录/清零 `SpawnPoint`；`MoveSceneStage` 使用 `StageSpawnPoint` |
| 难度 | `DifficultyManager` / `DifficultyPreset` / `DifficultyLevels` | `PlayerInGameEntity.Reset()` 从 `DifficultyPreset.clutchCharges` 初始化魂片次数；`TryReviveFromBossKill` 与 `PlayerClutchModule` 处理故事模式魂片复活 |
| Steam | `SteamService`（`Inari.Runtime`） | `[RuntimeInitializeOnLoadMethod(BeforeSceneLoad)] Boot()`：`RestartAppIfNecessary(5573140)` → `SteamAPI.InitEx()`；`Tick()` 内 `SteamAPI.RunCallbacks()`；`Release()` 中 `SteamAPI.Shutdown()`。插件只能“附着”，不能重复 Init/Shutdown |

> 完整符号表见 [symbols.md](symbols.md)。反编译源码只放在 `.tools/recon/`（已被 `.gitignore` 排除），不进入仓库。

## 3. 实验结果

| 实验 | 结果 | 证据 |
|---|---|---|
| E0 BepInEx 加载 | **通过** | `BepInEx 5.4.23.5` 启动日志 `Running under Unity v6000.3.9.8034645`，插件 `INARI Online 0.1.0` 加载成功 |
| E4 Steam 共存与 SNS | **通过** | 游戏自身 `SteamService` 完成初始化；插件 `SteamAPI.IsSteamRunning()` 后附着成功，`AppId=5573140`，本地 SteamID 读取正常；`SteamNetworkingSockets.CreateListenSocketP2P(0)` 返回句柄 `131073`；`InitRelayNetworkAccess` 状态由 Attempting 变为 Current（就绪）；`CreateLobby(FriendsOnly, 2)` 成功（实测 lobby id `109775244801570678`，`metadataOk=True`） |
| E4b 游戏侧补丁 | **通过** | 4 个记号归属/引爆补丁全部应用成功（`[Patch] OK ...` ×4）；游戏启动运行 40 秒无异常（`Player.log` 0 个 Exception） |
| E-UI 像素主题与 Zpix | **通过（字体加载）** | `AddFontResourceExW(zpix.ttf, FR_PRIVATE)` 返回 2；`Font.CreateDynamicFontFromOSFont` 得到 `fontNames=Zpix/Zpix (最像素)/Zpix Regular`；界面截图由用户确认可显示 |
| E1 克隆玩家角色 | **未做 / 下一步** | 已发现强耦合点（见 §4），需要专门实验；这是“双人合作”的关键路径 |
| E2 输入注入 | **未做 / 下一步** | 输入层已定位（`InputManager` 事件 + `PlayerInputController`），但 `PlayerInputController` 直接绑定全局 `GameManager.InputManager`，克隆体需要自定义输入源 |
| E3 客人本地屏蔽 | **未做 / 下一步** | 需要列出所有世界逻辑入口（AI、伤害、拾取、检查点等） |

## 4. 对“双人合作”的直接影响（必须正视）

1. **大量单例/单玩家假设**：`ShurikenComponent<T>.player => Singleton<GameManager>.Instance.PlayerStateMachine` 是硬编码的（`EnemyShurikenComponent`、`BossShurikenComponent` 的 `RequestShuriken`、`StuckShuriken` 都用它）；`EnemyWeakPointComponent.MaximumWeakPoint`、弱点爆炸的音效/镜头、`DamageReactionModule.SpawnHitEffect` 的朝向等也都直接读房主玩家。**客人克隆体要真正按自己的输入移动/攻击，必须把这些访问点改为“按角色解析的当前玩家”**（逐个补丁/transpiler，或克隆时附带上下文并在 Harmony 前缀替换）。
2. **`InputManager` 是全局单例**：`PlayerInputController.OnEnable` 直接订阅 `GameManager.InputManager` 事件；克隆体默认会复制房主输入。需要在克隆体上禁用/替换输入源（`RemoteInputProxy`）。
3. **死亡/重生/场景切换是全局单机流程**：`PlayerDeadState` 直接发布 `GameRestartScenarioEvent`；`SceneTranslationManager.RestartStart/End` 面向“唯一玩家”。实现两种死亡模式、观战、追赶传送，需要在 `NetRole=Host/Guest` 下接管该流程（`SetDeathRestartOverride`、`TryReviveFromBossKill`、Hub 触发器与 `RestartEnd(onRespawnPoint)` 都是可用切入点）。
4. **苦无归属天然存在**：`ShurikenObject.PlayerInGameEntity` + 每个 `PlayerShurikenModule.ActiveShurikens` 已经是“按投掷者隔离”的；联机时只要保证每个角色有自己的 `PlayerShurikenModule`、客人端的他人苦无是傀儡且不进入本地 `ActiveShurikens`，即可满足“A 的苦无 B 不能瞬移”。网络同步时需要携带 `ownerPlayerId` 与 `stuckTargetId`（`KunaiRegistry` 已建模）。
5. **WeakPoint 上限 3 与引爆逻辑已存在**：原生 `RequestWeakPoint` 每次 +1、上限 3；`DamageReactionModule` 的 `WeakPointExplosionTrigger.Always/OnlyWhenMax` 决定何时引爆。我们只需要补“每个记号的归属玩家 + 引爆资格判定”（已实现 Core 规则与房主补丁）。
6. **Steam 覆盖层**：测试环境 `SteamUtils.IsOverlayEnabled()=False`（通过环境变量启动的副本，Steam 未挂覆盖层）；好友邀请对话框不可用时会退化为“复制大厅 ID”。

## 5. 结论

- **G0 工程可行性：通过（Mono 路线）**。BepInEx 5 + 复用游戏自带 Steamworks.NET 2025.165.0 的路线已在真实游戏中验证；版本门禁、记号补丁、大厅创建、SNS 监听、回环隧道启动均工作。
- **G0 的玩法改造（E1/E2/E3）尚未完成**：双人角色同场与输入接管是下一阶段的主要工作，预计仍占整个项目 60% 左右工作量。当前可交付的是“平台层 + 规则层 + 客人可连接房主的 P2P 隧道”；完整“两个角色一起打怪”尚未实现，不应对外宣称已可联机通关。
