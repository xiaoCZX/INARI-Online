# M7 SOP · 游戏流程、重生与断线重连

| 项 | 内容 |
|---|---|
| 目标 | 把“死亡/观战/复活、检查点、全灭重试、关卡切换、过场、暂停、退出、断线重连、迟到加入、房主离开”做成完整、可解释的会话流程；试玩版全流程双人可通关 |
| 依赖 | M6 通过 |
| 预计投入 | 7–10 人日 |
| 产出 | 规则配置、检查点/复活/全灭事件链、场景切换与过场同步、暂停屏蔽、重连协议实现、迟到加入判定、会话清理、流程测试报告 |
| 门禁 | **G7**：试玩版全流程双人通关 + 断线重连/强杀/房主退出/切场景中断测试矩阵全部通过 |

## 1. 先定稿规则（开工第 1 天完成，写入 `02-architecture.md §9` 与配置）

与产品/试玩负责人逐条确认下表并冻结到本批结束（默认值来自架构文档，允许调整）：

| 规则 | 默认值 | 可配置 | 决策要点 |
|---|---|---|---|
| 人数与难度 | 沿用 `io_max`；难度由房主在大厅选择 | 是 | 难度模式（硬核一击即死 / 故事魂片）是否允许客人看到并确认 |
| 友伤 | 关闭 | 否（v1） | 房主侧克隆体的攻击过滤队友 |
| Boss 数值缩放 | 2 人时 Boss 生命 ×1.5（可关） | 是 | 需要客户端同步同一规则值（进 `sessionConfig.rules`） |
| 故事模式魂片 | 沿用单机机制，个人魂片只属于本人 | 否 | 宿主敌人可能被队友击杀——允许队友帮忙击杀回收，这是合作乐趣 |
| 真死亡后 | 观战；到下一个检查点（或队友在检查点复活时）复活；Boss 战中不中途复活 | 是 | 硬核模式同样：Boss 战中死亡即观战到战斗结束/全灭 |
| 全灭 | 全员死亡 → 原生失败/重试流程 → 回最近检查点，所有玩家复活 | 否 | 需要把客人也拉回同一地点并清空傀儡 |
| 暂停 | 多人会话不暂停世界；Esc 只开本地覆盖菜单 | 否 | 屏蔽 `Time.timeScale=0` 或等效逻辑 |
| 游戏内退出 | 客人可随时退出；房主退出即结束整个会话 | 否 | 房主退出前发 `SessionEnd` |
| 迟到加入 | 仅安全态（大厅、非 Boss 战/过场的检查点状态）允许；从最近检查点出生 | 是 | Boss 战/过场/加载中 `io_join=0` |
| 掉线宽限 | 60 s；期间角色原地待机/隐藏并免伤；超时移除 | 是 | 观战/存活状态下的处理见 §4.4 |
| 房主掉线 | 会话终止，无迁移 | 否（v1） | 客人提示并清理大厅 |
| 联机存档 | 不写单机存档（待 Q-03 最终确认） | 否（v1） | 若产品改为需要，另行评审 |

把确认后的规则映射为 `SessionRules`（进 `JoinAccepted`/`StartSession`/基线）与 BepInEx 配置（仅房主可改的项在大厅 UI 展示）。

## 2. 流程事件与状态扩展

在现有 `GameEvent` 基础上确认并实现以下事件（字段与去重规则登记到 02 与黄金样例）：

| 事件 | 方向 | 字段 | 说明 |
|---|---|---|---|
| `CheckpointActivated` | H→C | `checkpointEntityId, playerId, respawnPos, baselineVersion` | 房主原生激活后广播 |
| `PlayerDied` | H→C | `playerId, cause, killerEntityId, pos, soulSpawned(bool), soulHostEntityId` | 房主判定死亡后广播 |
| `PlayerRespawned` | H→C | `playerId, respawnPos, mode(checkpoint/soul/teamWipe), hp/stamina` | 复活后广播，随后快照覆盖数值 |
| `SoulSpawned` / `SoulRecovered` | H→C | `playerId, hostEntityId` | 魂片表现与恢复 |
| `TeamWiped` | H→C | `checkpointEntityId, respawnPos` | 全灭重试开始 |
| `SceneTransition` | H→C | `sceneId, mode, fadeOutMs` | 与 `BeginLoad` 配合；用于提前淡出/锁定输入 |
| `CutsceneStarted` / `CutsceneEnded` / `CutsceneSkipped` | H→C | `cutsceneId, nodeId` | 过场同步 |
| `PlayerConnectionChanged` | H→C | `playerId, online(bool), graceSeconds` | 掉线/重连状态，用于 UI 与角色处理 |
| `RunCompleted` | H→C | `stats`（可选） | 结算/通关（若试玩版有） |

新增控制消息：`RejoinRequest(0x50)`、`RejoinAccepted(0x51)`（复用 `JoinAccepted` 字段 + `rejoined(bool)` + `graceRemainingSec`）、`RejoinRejected(0x52)`（原因：令牌无效、已超时、场景不可重连、会话已结束）。

## 3. 实施顺序

### 3.1 检查点与死亡/复活（2–3 天）

1. **检查点**：定位游戏原生检查点激活入口（`symbols.md` 中的 `Checkpoint`/`Respawn` 类）。房主原生激活后，Postfix 记录 `lastCheckpoint`（场景 ID、检查点实体 ID、重生坐标、需要恢复的世界状态），广播 `CheckpointActivated`。客人只播放激活动画/音效，不本地激活。检查点状态写入基线（`lastCheckpointEntityId`），迟到/重连玩家由此出生。
2. **玩家死亡**：
   - 房主侧克隆体走原生受击/死亡逻辑；在“玩家死亡结算”入口 Postfix：置该玩家状态为 `Dead`，发 `PlayerDied`，保留实体但停止输入；若魂片机制触发，记录宿主敌人 `entityId` 并在宿主死亡时发 `SoulRecovered`。
   - 客人本地玩家：收到 `PlayerDied` 后关闭输入/预测、切观战相机，播放对应死亡表现（屏蔽本地自行结算的重复死亡表现）；`ClientAuthorityGate` 确保本地不因被敌人碰到而自行扣血/死亡。
   - 本地预测中“被击中”的反馈：不预测伤害；只有收到 `PlayerDamaged/PlayerDied` 才播放受击/死亡（延迟一个 RTT 可接受，因为躲避判定在房主）。
3. **复活**：
   - 检查点复活：房主在激活检查点时对 `Dead` 且无魂片在外的玩家调用原生重生（或克隆体的复活入口），发 `PlayerRespawned`；客人收到后复位本地角色位置/状态/无敌时间并切回相机。
   - 魂片复活：房主在宿主敌人死亡时调用该玩家的复活流程并发 `SoulRecovered` + `PlayerRespawned(mode=soul)`；若宿主意外消失（场景切换/被脚本移除），按规则直接复活或判死并记录。
   - 硬核模式/Boss 战：不触发中途复活；`CheckpointActivated` 在 Boss 战中不会发生（若游戏有 Boss 战后检查点则在战后触发）。
4. **全灭**：
   - 房主检测全部玩家 `Dead` → 调用原生的“失败/重试”逻辑前，先广播 `TeamWiped`；客人清空输入、显示重试 UI/淡出，屏蔽本地重试按钮（避免各按各的）。
   - 房主完成重试后：所有玩家恢复到最近检查点，重置 Boss 实体（重新登记、新 `EntityId`），发 `PlayerRespawned` 与新的场景基线；客人清空旧傀儡表再按基线/事件重建。若原生的重试是“重新加载场景”，走 3.2 的加载流程。
5. **客人侧死亡表现的细节**：本地玩家对象在等待复活期间保持存在但不可操作（或被隐藏/设为观战），避免相机/UI 引用失效；具体按 `symbols.md` 中角色结构选择并写入 `docs/recon/respawn-notes.md`。

### 3.2 场景切换与关卡流程（2 天）

1. 找到游戏发起场景切换/关卡加载的入口。房主在“确定要切场景”时：`io_state=loading`、`SetJoinable(false)`、广播 `SceneTransition{sceneId}` + `BeginLoad`，暂停输入发送/快照（或降频），再调用原生加载。
2. 客人收到 `BeginLoad`：锁定输入、停止预测、显示加载提示；调用游戏同一场景加载入口（或按 `symbols.md` 的替代路径加载场景并等待就绪）；完成后发 `LoadComplete{sceneId, ok}`。
3. 客人场景加载期间要清理：`EntityRegistry`（所有傀儡）、`PuppetFactory` 缓存、快照缓冲、基线重组状态、预测历史、输入环；不要复用上一场景的旧对象。
4. 房主在所有客人 `LoadComplete(ok)`（60 s 超时）或超时踢人后：扫描新场景 → 登记实体 → 生成并下发基线 → 发 `StartSession{startHostTick}` → `InGame`；客人收到基线并应用后进入 `InGame`，再恢复输入/快照。
5. 大厅状态联动：加载中 `io_state=loading`、`io_join=0`；进入 `InGame` 后 `io_state=playing`，`io_join` 按 `AllowLateJoin` 与当前是否处于安全态设置（见 3.4）；回到大厅/结束时 `io_state=lobby` 或关闭。`io_state` 与 `io_join` 只在变化时写入（限频）。
6. 场景切换中断处理：加载中客人掉线 → 房主继续，超时后踢出；加载中房主退出 → 客人清理加载状态回主菜单；客人加载失败（`LoadComplete(ok=false)` 或超时）→ 房主踢出并继续其他玩家，日志与 UI 写原因。

### 3.3 过场、暂停与菜单（1–1.5 天）

1. **过场/cutscene**：
   - 房主触发过场时广播 `CutsceneStarted{cutsceneId}`，客人本地触发同一过场（找到游戏播放过场的入口）；若某过场的触发点只在本地剧情触发器里，则权威门屏蔽客人触发器，完全由事件驱动。
   - 过场期间输入屏蔽、快照可降频；`CutsceneEnded` 后恢复。
   - 跳过：v1 仅房主可发起（按 Esc/跳过键时房主先执行原生跳过，成功后广播 `CutsceneSkipped{nodeId}`；客人收到后直接跳到同一节点，必要时等待基线/快照校正位置）。若原生跳过会瞬移或切场景，按位置校正/场景切换处理。
2. **暂停**：
   - 定位所有会把世界冻结的入口（`Time.timeScale=0`、自定义 `PauseManager`、`AudioListener.pause` 等）。会话进行中（`InGame`）通过 Harmony 前缀阻止其冻结效果，但允许本地打开菜单覆盖层。
   - 房主与客人同样处理；`Offline` 时完全放行。
   - 部分游戏用暂停菜单做“退出到主菜单/重开”，这些按钮在联机下要替换为联机会话的退出确认（客人=离开会话；房主=结束会话），不能直接调用原生回主菜单逻辑。
3. **结算/通关**：若试玩版在最后一个 Boss 后有结算或回主菜单流程，房主在触发时广播 `RunCompleted`（可选），然后走场景切换/会话结束流程；客人不自行走单机结算跳转。

### 3.4 迟到加入与安全态（1 天）

- 房主维护 `safeToJoin`：`InGame` 且不在 Boss 战、不在过场、不在加载、`AllowLateJoin=true`。变化时更新 `io_join` 与 `SetLobbyJoinable`（限频，仅在变化时写）。
- 新人加入流程：M2 大厅加入（大厅在游戏中也保持存在，只有 `io_join=1` 时 joinable）→ 隧道握手 → LNL → `JoinRequest` → `JoinAccepted` → 房主为其生成角色（在最近检查点）→ 发完整基线 → 广播 `PlayerConnectionChanged{online=true}` / 或直接进入正常同步。
- 若 `JoinRequest` 到达时 `safeToJoin=false`：回复 `JoinRejected(GameInProgress)` 并关闭；大厅 UI 对 `io_join=0` 的会话不提供加入（列表本身也不会返回不可加入的大厅，但邀请链接/`+connect_lobby` 可能绕过，需在 `JoinRequest` 兜底）。
- 新玩家的 `io_slot` 分配、角色生成、检查点出生、基线应用与 M4 流程一致；从头开始播放入场表现（可选）。

### 3.5 断线与重连（2–3 天）

**掉线检测**：外层 SNS 断开回调（主）→ LNL 超时（兜底）→ 静默超时（输入/快照 3 s 无活动）。仅在 `InGame`/`Loading` 阶段进入重连宽限；大厅阶段掉线直接移除。

**客人掉线（房主侧）**：

1. 标记 `PeerState.Online=false`、记录 `DisconnectDeadline = now + graceSeconds(60)`；保留 `PlayerId`、`slot`、`rejoinToken`、角色对象。
2. 广播 `PlayerConnectionChanged{online=false, graceSeconds}`。
3. 角色处理（按规则表）：立即停止应用输入（中性输入或冻结）；角色免伤/不被敌人锁定或直接隐藏/移除视觉；不触发死亡/魂片/得分。默认：**原地待机、免伤、不参与 Boss 锁定**，UI 显示“断线中”。若角色正处于被 Boss 技能锁定/演出中，M6 的特例按实际处理并登记。
4. 期间禁止新玩家占用该槽位（房主分配权威槽位 `playerId` 时跳过保留槽位，客人随后把自己的成员数据 `io_slot` 改写为房主下发值；即使 Steam 大厅成员数未满，新人也会因无可用槽位而被拒，并离开大厅）；`io_join` 不受影响（其他安全态加入仍可用剩余槽位；满员时 `io_join` 也应置 0 并关闭大厅加入）。
5. 宽限到期：广播 `EntityDespawn`/`PlayerConnectionChanged{online=false, removed=true}`，销毁克隆体，释放槽位；若该角色持有魂片（故事模式），按规则处理（魂片回到最近检查点或直接移除该玩家的魂片状态）。
6. 房主在宽限期内收到同令牌重连：见下。

**客人重连（客户端侧）**：

1. 在 `InGame` 中检测到断线 → 状态 `Reconnecting`，停止输入、显示遮罩与倒计时。进入会话时房主在 `JoinAccepted` 中下发的 `rejoinToken` 必须**落盘保存**到 `BepInEx/config/inari.online.session.json`（内容：`lobbyId、hostSteamId、sessionNonce、rejoinToken、playerId、writtenAtUtc`；正常离开会话或收到 `SessionEnd` 时删除），以便游戏进程被强杀后重开仍能重连。令牌是本地文件秘密，不写日志、不发给第三方。
2. 根据入口走两条路径：
   - **同进程网络闪断**（游戏没退出，仍是 Steam 大厅成员）：直接重新建立 SNS 连接 + 隧道握手（`PumpHello` 带同一 `lobbyId/nonce`）+ LNL 连接（新 token），不需要重新 `JoinLobby`；任何阶段都适用。
   - **进程重启后重连**（游戏重新启动）：主菜单就绪后读取 `inari.online.session.json`，先 `JoinLobby(lobbyId)` 重新成为大厅成员，再走同样的 SNS/隧道/LNL 流程。由于房主用 `io_join` 同时控制 `SetLobbyJoinable`，这条路径只在房主当前处于安全态（`io_join=1`：非 Boss 战、非过场、非加载）时可行；大厅不可加入时提示“房主暂不接受加入，稍后重试”，并在宽限期内按 3 s 间隔重试（房主回到安全态会重新打开加入）。
3. 发 `RejoinRequest{rejoinToken, lastSnapshotSeq}`；房主校验令牌（存在、未过期、绑定同一 SteamID 与槽位）、宽限期、场景一致性：
   - 通过：`RejoinAccepted`（含 `playerId/slot/graceRemaining`）→ 更新 Peer 映射 → 发完整基线（当前场景/检查点/实体）→ `PlayerConnectionChanged{online=true}` → 恢复输入/快照。
   - 拒绝：`RejoinRejected{reason}`（`InvalidToken/Expired/SceneChanged/SessionEnded`）→ 客人回主菜单并提示原因。
4. 客人应用基线并复位预测/输入环；本地角色位置以基线为准（调用 `PredictionCorrector.Reset`）。
5. 重试策略：每 3 s 重试一次，总时长不超过宽限期 + 10 s；房主已结束会话或 Steam 连接失败时立即停止并提示。

**重连期间发生场景切换/Boss 战切换**：v1 简化处理——若房主在宽限期内切了场景或完成了 Boss 战，重连请求以“当前最新状态”处理：允许则发新基线；若规则不允许（如正处于过场/Boss 战锁定阶段），`RejoinRejected(SceneChanged)` 并引导回主菜单。把这条规则写入 `respawn-notes.md` 并在 UI 上明确提示。

**房主掉线（客人侧）**：

- SNS 断开 + 心跳超时 → 进入 `HostLost`：停止所有输入/预测、隐藏/显示提示“房主已离开，会话结束”、按 M2 的僵尸大厅规则离开大厅（若自己成为 owner 先关 joinable 再离开）、清空世界改动（回主菜单/重新加载菜单场景）。
- 房主正常退出：先广播 `SessionEnd{reason=HostClosed}`（可靠）并等待 ≤ 500 ms → 关闭 SNS 连接 → 关闭大厅。客人收到 `SessionEnd` 立即走同样的清理，不需要等超时。

### 3.6 会话清理检查单（所有退出路径共用）

无论正常退出、被踢、房主关闭、重连过期、异常断线，都执行 `SessionCleanup`：

- [ ] 停止发送输入/快照，清空输入环、快照缓冲、基线重组器、预测历史。
- [ ] 销毁所有客人克隆体（房主）/所有傀儡（客人）；清空 `EntityRegistry`、`PuppetFactory` 缓存；恢复被屏蔽的本地对象/组件（重载场景或重新启用）。
- [ ] 角色恢复为“单机状态”：相机回到本地主角、移除调试标签、恢复原生输入、取消暂停屏蔽。
- [ ] 关闭泵与 LNL；释放回环 socket、线程、缓冲池。
- [ ] `NetRole = Offline`；UI 回主菜单/大厅；按身份执行 M2 的大厅离开/关闭与富状态清理。
- [ ] 删除 `BepInEx/config/inari.online.session.json`（正常离开、被踢、会话结束/过期时；仅异常崩溃时保留供下次启动尝试重连）。
- [ ] 写入一条 `[IO][Session] closed reason=... duration=...` 摘要日志。

## 4. 测试矩阵（G7 必须全部通过）

| 编号 | 场景 | 操作 | 预期 |
|---|---|---|---|
| F-01 | 正常通关 | 双人从主菜单建房 → 邀请 → 开局 → 打通全部试玩版内容（3 Boss 或实际数量）→ 结算/下一关 | 全程无卡关/软锁/重复结算；双人看到一致的 Boss 击败与场景切换 |
| F-02 | 检查点复活 | 客人死亡（非 Boss 战），队友到达下一检查点 | 客人观战 → 在下一检查点复活；复活点、HP/体力、相机正确；魂片机制按规则工作 |
| F-03 | Boss 战死亡 | 客人在 Boss 战死亡；队友继续并击败 Boss | 客人观战到 Boss 结束/全灭；不中途复活；Boss 击败后正常恢复流程 |
| F-04 | 全灭重试 | 双人在 Boss 战/普通关全灭 | 双方同步回到最近检查点；无残留旧 Boss/敌人；可再次挑战 |
| F-05 | 暂停屏蔽 | 会话中双方分别按 Esc/暂停键 | 世界不冻结（敌人/Boss 继续动）；本地菜单可开可关；退出按钮走联机会话流程 |
| F-06 | 过场同步与跳过 | 双人看过场；房主跳过 | 双方过场一致；跳过同步到同一节点；无输入卡死 |
| F-07 | 客人强杀重连 | 任务管理器结束客人进程；安全态（非 Boss 战/过场/加载）下、宽限 60 s 内重开游戏并重新加入/重连 | 房主显示断线中；客人重开后读取落盘的会话令牌，经重连流程回到原角色/槽位与当前检查点；世界状态一致 |
| F-07b | 同进程闪断重连 | 不断开游戏进程，临时禁用网卡/断网 5–10 s 后恢复（Boss 战中也可测） | 不重新加入大厅，直接重建 SNS+隧道+LNL 并通过 `RejoinRequest` 回到会话 |
| F-08 | 客人拔线超时 | 拔网线 > 60 s 再恢复 | 房主移除角色并释放槽位；客人恢复后提示会话已过期，回主菜单；房主可继续或接受新加入者 |
| F-09 | 房主强杀 | 结束房主进程 | 客人 ≤ 5 s 内提示房主丢失并清理；大厅按僵尸大厅规则消失或不再显示 |
| F-10 | 房主正常退出 | 房主从菜单结束会话 | 客人先收到 `SessionEnd` 并立即清理（不等待超时）；大厅关闭 |
| F-11 | 加载中掉线 | 切场景/加载过程中强杀客人或房主 | 客人掉线：房主超时踢出后继续；房主掉线：客人清理加载状态回主菜单；无卡死加载界面 |
| F-12 | 迟到加入 | 游戏中（安全态）第三账号加入 | 新玩家在当前检查点出生，看到完整世界与 Boss 状态（若适用）；不影响已有玩家 |
| F-13 | 非安全态加入 | Boss 战/过场中通过邀请/`+connect_lobby` 尝试加入 | 被 `GameInProgress` 拒绝并提示；现有会话不受影响 |
| F-14 | 重连令牌异常 | 篡改/复用旧会话令牌、过期后重连 | `InvalidToken`/`Expired` 拒绝；无槽位/角色泄漏 |
| F-15 | 单机回归 | 模组启用但不进联机，完整玩一遍开局 | 与未装模组行为一致；暂停、过场、存档正常 |

**测试资源**：F-07/F-09/F-11 需要强杀进程；建议用脚本记录每次操作时间戳与双方日志，最后合并成时间线。F-01 至少完整跑 2 次（一次直连、一次强制中继或热点），并保存两台机器的录屏。

## 5. 验收检查单（G7）

- [ ] 第 1 节的规则表已由负责人确认并冻结；实现与 `02-architecture.md §9`、配置项一致。
- [ ] F-01 至 F-15 全部通过，记录在 `docs/test-reports/M7-*.md`（含时间线、日志路径、录屏）。
- [ ] 新增事件/消息已更新协议文档、枚举、黄金样例；`ProtocolVersion` 是否需要升级已评估。
- [ ] `SessionCleanup` 检查单在至少 4 条不同退出路径（正常/被踢/强杀/过期）上被验证；无回环 socket/线程/傀儡泄漏（用诊断面板与进程句柄观察）。
- [ ] 重连宽限、迟到加入、`io_join` 更新频率与 `SetLobbyJoinable` 行为经实测符合 M2 约束。
- [ ] 04 文档：Q-03、Q-04 有结论；R08、R15 状态更新；D-12/D-13 状态更新。
- [ ] 单机回归（F-15）通过；`Offline` 下暂停/过场/退出逻辑完全走原生路径。

## 6. 常见问题

| 现象 | 可能原因 | 处置 |
|---|---|---|
| 客人按 Esc 世界冻结 | 暂停屏蔽补丁点遗漏（自定义暂停管理/协程） | 搜索所有 `timeScale` 与暂停入口；用调试日志确认命中；必要时在 `NetRunner.Update` 末尾钳制 `Time.timeScale`（谨慎，避免与过场冲突） |
| 死亡后相机卡在观战 | 本地玩家对象被禁用/销毁，观战相机无目标 | 保持本地玩家对象存在；观战相机选存活队友或固定点；复活时切回 |
| 重连成功但角色原地漂移 | 基线应用后预测历史/偏移未清 | `ClientSession` 在应用基线时调用 `Reset` 并清空输入环 |
| 重连后关卡对象重复 | 新基线重建时旧傀儡未清 | 基线应用先清空 `PuppetFactory` 与 `EntityRegistry`，再重建 |
| 宽限期后槽位仍被占 | 超时任务未执行/时钟问题 | 房主每 tick 检查 `DisconnectDeadline`；用单调时间（`Stopwatch`/`Environment.TickCount64`）而非 `DateTime.Now` |
| 房主退出客人卡很久 | 只依赖超时，没有走到 `SessionEnd` | 房主退出先发 `SessionEnd` 并 `Flush`/短等 500 ms；客人收到即清理 |
| 过场跳过不同步 | 跳过动画改变了状态但未广播节点 | 广播 `CutsceneSkipped{nodeId}`；客人跳到同一节点后再以快照/基线校正 |
| 加载中客人卡在 Loading | 客人未发 `LoadComplete` 或房主未收到 | 超时踢人；日志记录客人的加载阶段；检查是否被本地原生加载界面/暂停卡住 |
