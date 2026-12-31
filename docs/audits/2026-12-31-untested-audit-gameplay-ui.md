# INARI Online 未勾选项代码审核 · 2026-12-31

## 摘要

审核基线为 `codex/audit-untested-2`、提交 `0419b4b`、协议 v25 / Pump v3。清单共有 49 个带编号的未勾选项和 4 项准备检查。本报告也复核了明确待实机的 T-121、T-122、T-124，以及与本轮问题相关的已勾选项。该版清单止于 T-148。Release 测试 **409/409 通过**，四份语言表各 525 键通过校验。

- **共同剧情等待没有进度、倒计时 HUD 或同步进度消息。** v25 在 15 秒超时后放行各端已拦截的本地触发。T-114 写的强制共同播放沿用旧行为。临近超时时，播放授权仍可能被旧的触发截止时间截断。
- **追赶按钮取决于房主验证的检查点与存活状态。** 客人先到房主从未加载的场景时，真实存档点的上报可能过期，差距达不到阈值。跨场景传送中，BOSS 召集可把出生点回退误报为到达目标，追赶会拒绝零坐标出生点。
- **模式 1 在联机开局失败时可能丢掉已接管的复活。** 房主仍在关卡、本轮因客人退房或加载失败回大厅时，清理会撤掉死亡等待，且该分支未发重开事件。
- **三人召集和语音输入存在可静态确认的缺口。** 一人回复会清掉其他客人的召集提示。实体键盘在编辑留言或密码时仍可触发语音热键。
- **苦无与实体有单测覆盖的协议边界，也有 Unity 对象生命周期缺口。** 未绑定实体会使钉附退化为世界坐标。新建渲染器在首次绑定判定失败时可能仍显示。

## 验证范围

- 使用本机 `D:\project\INARI-Online\.tools\dotnet\dotnet.exe` 运行 `dotnet test tests\InariOnline.Tests\InariOnline.Tests.csproj -c Release`。首轮未注入游戏依赖，402/402 通过。完整复跑使用主仓库的 `Game.bak`、`.tools/bepinex/BepInEx/core` 作为 `INARI_GAME_DIR`、`BepInExCoreDir`，并将构建输出放到临时目录。初次使用临时输出时，14 个本地化测试因测试夹具无法向上定位仓库而失败。把清单依赖的词表、解决方案标记和被扫描源码原样复制到临时目录后，全套 **409 通过、0 失败、0 跳过**。增量 7 例是条件编译的 `MarkDetonationHookTests`，覆盖记号引爆逻辑及回滚，Unity 内的补丁安装与调用时序仍待验证。首轮测试在 Git 忽略的 `bin/obj` 中输出构建产物。递归清理命令返回审批请求失败，相关目录保留。Git 状态仅列出本报告。
- `python -X utf8 tests/check_language_tables.py --expected-count 525` 通过。另按 `assets/fonts/zpix-atlas.tsv` 逐码位比对词表，忽略空白和颜色标签，未渲染界面。
- 结论依据当前源码、项目内规格和自动测试。标为「静态缺口」的是由分支或数据流可推出的行为，标为「风险」的是还取决于原生关卡对象、硬件、时序或产品约定的场景。未启动 Unity 或 Steam 双端。表中「覆盖」只对应所述的自动化范围。
- `docs/06-待测试清单.md:52,215-220` 的历史说明与现代码不完全一致。死亡、追赶、平衡和敌人/BOSS 傀儡均已接入。超时语义和检查点边界以 v21 引入的规格及 v25 现代码核对。`docs/gameplay-rules-v21.md:7-13,19-27`

## 未勾选项分类表

| 编号及标题 | 外部条件 | 可替代验证 | 审核结论 |
| --- | --- | --- | --- |
| 准备项 1 · 同包、Steam、好友 | 两个可并行登录的 Steam 客户端、好友邀请、中继及同一份包。只有一台 PC 时先确认能否并行运行，账号数本身不足以证明环境就绪 | `EndToEndTunnelSessionTests`、`PumpTunnelTests`、`VersionGateTests` 可覆盖消息和版本，有效 Steam 所有权/好友状态仍依赖实机 | 代码使用 v25 / Pump v3，测试不证明 Steam 好友可见或同包部署成功。`src/InariOnline.Core/GameBuild/GameBuildCatalog.cs:29`、`src/InariOnline.Transport/PumpProtocol.cs:12` |
| 准备项 2 · 启动按钮、F8 | 单个游戏实例即可，观察标题布局和 F8 循环 | 状态转换可静态检查，可补 IMGUI 测试 | 隐藏 → 房间 → 留言 → 隐藏，设置页 F8 直接隐藏。标题 HUD 由各自绘制条件约束。`src/InariOnline.Mod/NetRunner.cs:464-495,500-539` |
| 准备项 3 · F9 门禁 | 单个受支持游戏构建，需成功装载 Harmony 补丁 | 协议和 8 个必需项可静态核数，门禁单测已覆盖 | F9 取真实门禁报告及补丁计数。仓库内有 8 项必需定义，实机 8/8 仍需核对。`src/InariOnline.Game/Patches/PatchRegistry.cs:46-54,90-114`、`src/InariOnline.Mod/NetRunner.cs:1837,1853-1877` |
| 准备项 4 · 新旧存档和技能 | 房主过教程且装备特殊苦无，客人有新档，最好另备普通旧档 | `StorySyncCodecTests`、`GuestSaveIsolationTests` 覆盖消息、槽位、文件保护 | 技能、装备和 Hub 通过剧情数据写入临时槽 #99，真正技能绑定和剧情触发需游戏资产。`src/InariOnline.Game/Coop/CoopNetGames.cs:652-667,694-751` |
| T-26、T-27 · 房主与客人分别先触发 | 两端同一段仍可触发的 Timeline，需交换先后顺序 | `CutsceneDeathCheckpointTests` 覆盖 guest-first、全员门槛、播放回执，缺原生拦截及显示 | 门槛在回合 `InGame` 生效，客人可先上报。缺少 1/N 日志与 HUD，房主确认开始后才发客人播放指令。见 P1-1、P1-2 |
| T-28 · 关闭共同剧情与解除等待 | 单端可看关闭后的原生播放。双端开关热更新和已有等待需两端 | 队列禁用放行单测已覆盖 | `ApplyGameplayRules` 清房主门槛并 tick 本地队列，当前持有的有效触发进入放行。原生播放与切场景仍依赖 Timeline。`src/InariOnline.Mod/OnlineRuntime.GameplayRules.cs:157-169`、`src/InariOnline.Game/Coop/CutsceneSync.cs:227-267` |
| T-114 · 15 秒、进度、共同播放 | 两端可用同一过场，安排一端迟到、一直不触发及连续两段 | 假时钟可验证门槛和超时。HUD 缺失可静态确认 | 清单的强制共同播放与 v25 放行行为有规格差异。没有进度/倒计时，授权临界竞争与退档参与见 P1-1、P1-2 |
| T-31、T-32、T-50 · 双向 BOSS 召集 | 两端在 BOSS 内/外互换。排除已参战者需第三人，复现两个应答者也需三人 | `GatherRuleTests` 覆盖 15 秒、单邀请、参战者排除、同意与拒绝 | 双向发邀请及本地 HUD 已接入。首个响应会清他人提示，客人发起时房主可看到误导性的无目标公告。`src/InariOnline.Mod/OnlineRuntime.cs:1174-1246,2559-2576`，见 P2-2 |
| T-33 · 前往 BOSS 与目标优先级 | 双端可验单目标。切换完整 P0→P3 优先级须四个槽位 | `GatherRuleTests.cs:100-126` 可替代目标排序验证；落点需实机 | 优先级与规格一致。汇总使用未设超时的客人 BOSS 标志，退档期间可能仍选到已无代理的目标。见 P2-2 |
| T-51、T-54 · 召集传送、安全回退 | 双端场景分离、不同碰撞加载状态，需能布置无地面目的地 | 模拟场景就绪和地面可替代状态机验证。Unity 地面/墙/虚空仍需实机 | 同场景有原位回滚；新版跨场景先加载再落地。后备出生点会被当作召集成功，T-51 的旧场景原位文字需与 T-54 统一。见 P2-3 |
| T-53 · Q 发起/应答与门禁 | 一台键盘可验输入状态，真实邀请需双端 | 热键分派可用预造邀请和输入事件验证 | 对房间/设置和已打开的文字输入有门禁，F9 单独打开及 T 与 Q/Y 同帧有缝隙。见 P2-9 |
| T-55 · 跨场景在线保持与代理重现 | 双端能切场景，需观测连接、旧场景、代理显隐与新坐标 | `RoundRecoveryTests` 和内存隧道测试覆盖回合、基线和重连，场景行为仅部分 | 首次同步后基线只更新房主场景名，房主按场景和可见位显示客人代理。客人镜像在非 GameMode 的显隐仍有风险。`src/InariOnline.Game/Coop/CoopNetGames.cs:624-648`、`src/InariOnline.Game/Coop/PlayerCloneService.cs:296-314`，见 P2-7 |
| T-39 · 踢出后申请、审批、拒绝 | Steam 成员进出、同一房间复入、10 秒等待、两端面板 | `LobbyAdmissionTests`、`LobbyPumpLifecycleTests` 覆盖审批、超时、申请身份；T-112 记录已覆盖主要手工路径 | HUD 键盘 Y/N，房主重新核验请求有效性。成功挪出踢出名单。清理以成员离开事件为界，丢失事件时终态可能占用下一次真实入会。`src/InariOnline.Core/Net/LobbyAdmission.cs:49-64,85-121,125-139`、`src/InariOnline.Mod/NetRunner.cs:937-955` |
| T-70 · 普通敌人命中及原生受击 | 二人同场，客人站入实际敌人判定，观察血量、击退和无敌帧 | `CombatSyncTests` 覆盖受击路由、去重、旧回合/场景及延迟。T-71 验过 BOSS，不同敌人仍须测 | 只转发有 `IHitShapeQuery` 的攻击，用姿态 AABB 近似客人身体。同一命中代次每人至多发送一次，客人调用原生 `RequestDamage`。日志是调用记录，实扣血及无敌帧需看原生结果。`src/InariOnline.Game/Coop/CombatSyncRuntime.cs:77-94,99-203` |
| T-72 · 多目标、分场景 | 双端聚怪，需近战/冲刺、跨场景再打 | `CombatSyncTests` 覆盖会话授权、连段各窗口、多次包筛选。真实命中框仍需关卡 | 遍历同场景目标，按每个攻击事件匹配所有重叠者。主客不同场景时授权前丢弃，分支没有清单中预期的专门日志。形状和首个窗口漏发风险见 P2-5 |
| T-74 · 普通苦无约 7 单位 | 双端放置近、远、反向以及隔墙目标 | 几何可补自动化，结合游戏投掷/碰撞做边界回归 | v25 发送实际投掷角度的 7 单位射线，清单备注中的矩形已过时。房主只测敌人 AABB，隔墙和多目标差异见 P2-5 |
| T-75、T-91 · 双向麦克风及播放 | 两端、可用麦克风/音频输出、真实 Steam Voice。监听器和首段音质需人工 | `VoiceTests` 覆盖 PCM、抖动、封包、收发和清理，T-77/T-79 覆盖开关/退出部分 | `VoiceEngine` 连到 Steam 采集、解码和 Unity 播放，仍有首包/首解码 Info。`VoicePlayback` 现实现会建后备监听器，清单要求的「播放器已创建/新建AudioListener」文字没有相应日志。`src/InariOnline.Mod/VoiceEngine.cs:293-299,353-376,481-513`、`src/InariOnline.Mod/VoicePlayback.cs:20-95` |
| T-76 · 房主说话、三人同时说话 | 单房主两客人、各自能收听并有独立语音流 | `VoiceTests.cs:151-253,295-361` 可模拟流并发、归属和槽位重用。三人实听仍需设备 | 房主按连接分流并向其余端转发，客人按成员/流 ID 解复用。`src/InariOnline.Mod/VoiceEngine.cs:99-131,276-299` |
| T-78、T-82 · 总音量、单人静音/音量 | 双端可验 0/50/100%，三人可验证其他说话者不受影响 | 每成员偏好、PCM 增益和槽位重用可测。T-83 已验偏好持久化 | 总增益乘单人音量，静音时清本地播放缓冲，SteamID 有值时落盘。仅听感、音量曲线和切换瞬态需实机。`src/InariOnline.Mod/VoiceEngine.cs:230-273,330-336,475-502` |
| T-80 · 弱网和 10 分钟语音 | 中继/热点或限网、设备和时间 | 可用假时钟、受控延迟和内存检查替代队列压力。真实听感、Steam 采集尾段仍需实机 | 抖动值传入接收端，协议/PCM 测试可检容量和顺序。错误分支与原生录制尾段见 P2-10。`src/InariOnline.Mod/NetRunner.cs:1774-1778`、`src/InariOnline.Mod/VoiceEngine.cs:293-336,382-437` |
| T-81 · 语音 HUD 与自静音 | 单机无法替代另一端是否实际收听。双端观察文字状态和松键尾段 | `VoiceTests` 能模拟发言/接收。HUD 可做假输入绘制 | 开关、时限、发言者和 HUD 已连通。自静音走停止录制并发送已采集尾段，应核对 UI 与实际听感。`src/InariOnline.Mod/NetRunner.cs:981-1002`、`src/InariOnline.Mod/VoiceEngine.cs:166-170,382-430` |
| T-99、T-103 · 正常关窗、强退 | 双端 Steam，隔离存档，记录关窗和强制结束后的不同事件 | `LobbyHandoffTests.cs:181-200` 可验证仅断线不等于离房。SDK 事件和交付时间无法由内存测试替代 | 正常关窗尝试发送 `SessionEnd`；强退要等 Steam 确认后才启动 15 秒等待，到期退档/离房。`src/InariOnline.Mod/OnlineRuntime.cs:1934-1966,2021-2033,2784-2789` |
| T-101、T-102、T-104 · 计划移交、满房与连续移交 | T-101 两端即可。满员、审批等待、再移交需三或四端及多轮 | `LobbyHandoffTests`、`MigrationTests` 可模拟候选、容量、规则、密码配置、踢出名单和回滚 | 选已加入且仍连通的最低客人槽位，保留 Steam Lobby。所有权和提交不一致时存在等待无终止分支。`src/InariOnline.Core/Net/HostSession.cs:186-191`、`src/InariOnline.Mod/OnlineRuntime.cs:1802-1858,1861-1931,1973-2003`，见 P2-8 |
| T-115 · 剧情同步开关、普通档与 #99 | 两端、多轮、客人有/无普通档，核对磁盘文件和装备 | `GuestSaveIsolationTests`、`RoundRecoveryTests`，T-24/T-110/T-111 已验证相邻路径 | UI 即时写 `SyncStoryEnabled`，进档准备取当时的选项。关闭时从普通档复制或建新临时槽，仍进入房主场景。写盘与清理用所有权代次。`src/InariOnline.Mod/OnlineRuntime.cs:1351-1354`、`src/InariOnline.Game/Coop/CoopGuestSave.cs:25-36,60-105,122-163`、`src/InariOnline.Game/Coop/CoopNetGames.cs:950-1027` |
| T-116 · 主动/强制追赶跨场景和回退 | 双端分场景、实际检查点、物理流式加载及人工看落地 | `CutsceneDeathCheckpointTests.cs:192-251` 覆盖全局序号、预留、落地提交、失败不扣次。T-61/T-63 已验成功路径 | 先加载、等场景就绪再试落地，失败分支有重试和出生点回退。目标判定、场景未加载和额度生命周期见 P1-3、P2-4 |
| T-117 · 单房主/客人停标题、同时阵亡与 Esc | 单房主房间可做一半。标题客人、先后/同帧死亡、暂停和退出需双端 | `CutsceneDeathCheckpointTests.cs:22-92` 覆盖全灭回执、失去姿态和重复通知。T-108/T-109 已验早期运行时 | 已明确不在档的客人会被排除，等待态需匹配死亡 ID 与全灭代次。开局中尚无在档状态会阻塞。清理原生回调风险见 P1-4 |
| T-121 · 构建及必需补丁门禁（部分验证） | 受支持构建及隔离副本，模拟不支持指纹和任一必需补丁缺失 | `VersionGateTests.cs:34-124` 可验证决策。Steam 附着与 F8/F9 渲染需 Unity | 插件先计算门禁，运行时轮询在附着前检查；手动、自动、邀请、启动参数都受联机就绪约束。`src/InariOnline.Mod/InariOnlinePlugin.cs:66-86`、`src/InariOnline.Mod/OnlineRuntime.cs:1458-1487,1649-1767` |
| T-122 · 可选补丁失败回退（待实机） | 隔离构建让 `playMode`、`_deathRestartOverride` 各自缺失 | 反射目标检查可做夹具，原生剧情/死亡需实机 | 缺字段使目标绑定失败并登记可选项，原生路径保留。`src/InariOnline.Game/Patches/CutscenePatches.cs:12-19`、`src/InariOnline.Game/Patches/DeathRulePatches.cs:15-38`、`src/InariOnline.Game/Patches/PatchRegistry.cs:54-68,90-115` |
| T-124 · 元数据、日志降噪、Zpix（待双机） | Steam 房间、客人延迟加载及 F8/F9 视觉 | 可静查日志参数和字体资源；延迟重试、真实日志量、渲染需实机 | 房间元数据修复日志只含键名和结果，输入详情为 Debug。共同剧情首次目标缺失有警告，最终 gate 释放缺独立超时警告。`src/InariOnline.Steam/SteamLobbyService.cs:429-446`、`src/InariOnline.Mod/NetRunner.cs:213,241,251,1913`，见 P1-1、P3-3 |
| T-125 · 标题导航、滚动、确认和返回 | 单个手柄和小窗口，覆盖 Steam 未就绪/就绪两态，观察焦点 | `GamepadFoundationTests`、`GamepadUiFocusTests` 覆盖按键与视口，IMGUI 绘制需实机 | F8 入口、B 层级返回、A 排队及方向连发有对应路径，确认在 Repaint 重新对齐可见控件。`src/InariOnline.Mod/NetRunner.GamepadUi.cs:32-89,110-175` |
| T-126 · 五页签、左右调节和恢复焦点 | 单端能验界面，人数上限及房主规则需建房 | 页签绕回、每页控件 ID、禁用跳过有单测 | 聚焦左右有调整功能时优先调值，B 返回房间。设置焦点独立记忆，重新打开时滚动从顶重新定位。人数取自房主配置用于下一次创建。`src/InariOnline.Mod/NetRunner.GamepadUi.cs:55-81,157-175`、`src/InariOnline.Mod/GamepadUiFocus.cs:24-32,55-87`、`src/InariOnline.Mod/NetRunner.cs:536-539,1553-1569,1723-1754` |
| T-127 · 房间刷新、好友列表与房内操作 | 双端/公开房间结果、Steam 在线好友。队友进退和按钮状态需实机 | 空/禁用列表、ID 调序、替换条目避免误激活已有 `GamepadUiFocusTests.cs:28-101` | 房间、好友、成员分别用稳定 Steam ID 或 Lobby ID，激活核对上一帧可见控件，列表消失时会落到安全的可用行。重复操作及 Steam 回调需看实机。`src/InariOnline.Mod/NetRunner.cs:1271-1303,1317-1345,1372-1384,1425-1477`、`src/InariOnline.Mod/NetRunner.GamepadUi.cs:149-175` |
| T-128 · Steam 键盘及内置键盘 | 真实 Steam 大屏幕/覆盖层、控制器、实体键盘。无回调须等待或用测试夹具 | `GamepadTextInputTests` 覆盖数字、长度、代理对、编辑和按键模型。可注入 Steam 回调状态补超时 | 优先请求 Steam，拒绝/取消/90 秒超时退回内置；草稿留在编辑器，提交走同一入口。少数回调与重开时序见 P3-4。`src/InariOnline.Mod/SteamGamepadTextInput.cs:21-104`、`src/InariOnline.Mod/NetRunner.GamepadText.cs:88-168` |
| T-129 · 双输入按住说话、自静音与 LB 页签 | 一台手柄可验键位与 HUD，另端+麦克风才可验采集尾音 | 两输入 OR、松键、静音、页签互斥可用 fake input/Steam 测。音频部分同 T-75 | 语音 `held` 合并键盘与手柄。设置中的 LB 走页签。键盘热键绕过了文字输入守卫，见 P2-10。`src/InariOnline.Mod/NetRunner.cs:395-406`、`src/InariOnline.Mod/VoiceEngine.cs:353-376` |
| T-130 · 审批/召集共享热键、长按 | 两端可分别触发。三端才可稳定重叠审批与召集；需手柄 | `GamepadGestureStateTests`、审批和召集规则测试覆盖单动作/过期。组合由 UI 分派核对 | 默认 North 优先审批，游戏内邀请可用 North，键盘召集是 Q。改为 `North@350` 后分派仍可能先执行即时召集。见 P2-9 |
| T-131 · 输入来源、焦点、热插拔与改绑 | Xbox / PS 或通用手柄，Alt+Tab、拔插、鼠标滚动 | 解析、`None`、设备族、单键冲突和重复可单测；设备事件交替需 InputSystem/硬件 | 失焦和拔出会重置手势及更新门禁。冲突日志服务于同上下文同单键，复合键未纳入检测。`src/InariOnline.Core/Input/GamepadBindings.cs:72-101`、`src/InariOnline.Mod/GamepadInputService.cs:142-152,174-188,219-265,280-309` |
| T-132 · Start 原版透传、组合键、关面板后复位 | Xbox/PS 实机，按住摇杆/按钮后关窗。客人攻击由房主观察结算 | 手势和边沿单测只覆盖组合规则。原生 InputMap、设备归零/重入、战斗需要 Unity | 组合键优先，关闭会保留捕获直至松开。客人以本地原生动作生成权威姿态和事件。`src/InariOnline.Mod/GamepadInputService.cs:294-345,447-467`、`src/InariOnline.Mod/GamepadInputGate.cs:15-64`、`src/InariOnline.Game/Coop/CoopNetGames.cs:78-83` |
| T-133 · 客人普通档等待与写盘才开局 | 双端，客人先留普通档再回标题，观测 #99 和目标场景就绪 | `RoundRecoveryTests.cs:15-45,261-293` 覆盖剧情收到、等待和回执；`GuestSaveIsolationTests` 覆盖写资格 | `TickSaveEntry` 等标题和写盘闲置，`PollLoad` 等原生场景及角色，房主等各客人的 LoadComplete 和 StoryAck。`src/InariOnline.Game/Coop/CoopNetGames.cs:653-667,870-900,923-981`、`src/InariOnline.Core/Net/HostSession.cs:779-798` |
| T-134 · 加载中退出、清理一次、同场景新回合 | 双端需精确卡加载时机并再进同一关；还需看实际磁盘 | `RoundRecoveryTests.cs:47-195` 覆盖离房、房主回标题、一次性通知和旧回合隔离 | 当前状态机按回合通知；临时槽位清理按代次、离开场景和写盘状态重试。加载失败与同时死亡有交叉缺口，见 P1-4。`src/InariOnline.Core/Net/HostSession.cs:957-973,992-1013`、`src/InariOnline.Game/Coop/CoopGuestSave.cs:122-163` |
| T-135 · 暂停/过场下超时，30 FPS | 有暂停和过场的双端，帧率限制或手动时钟。实际操作要观测延迟 | `RoundRecoveryTests.cs:197-258,295-318` 已验证基线重试、30 FPS 模拟下每秒 60 host tick、20 快照、30 输入采样 | Unity 更新把 unscaledDeltaTime 传入，两端会话时钟在暂停下继续。房主每帧最多追 8 tick 且最多发一批快照，严重掉帧时频率会降。`src/InariOnline.Mod/OnlineRuntime.cs:1474-1497,1553-1559`、`src/InariOnline.Core/Net/HostSession.cs:1087-1125` |
| T-136、T-137、T-140 · 跨端系统留言、即时切换及旧协议 | 双端可轮换语言，需在 60 秒内观察同一历史，另需 v23 旧包及移交场景 | `LocalizationTests.cs:73-171,200-212`、`SystemChatTests` 已覆盖不同 locale、历史重绘、未知键和消息验证。精确协议门禁已有测试 | 系统消息传键/参数、按接收端语言重绘；玩家文本不经翻译，富文本渲染会改变形似颜色标签的原文。精确协议门禁会拒绝 v23。`src/InariOnline.Core/Net/HostSession.cs:643-647`、`src/InariOnline.Core/Protocol/SystemChatMsg.cs:15-39,74-84`、`src/InariOnline.Mod/OnlineRuntime.cs:557-597`，见 P3-1、P3-2 |
| T-141 · 发现额外词表，缺词/坏文件回退 | 一台 PC 和隔离安装，新增/损坏/移除文件后重启 | `LocalizationTests.cs:216-247,284-333` 已覆盖法语发现、破损隔离和回退 | 启动读取程序集旁 `lang/`，同 locale 主目录优先。缺词条依次英文和简中，无法读的文件记录并跳过。自定义模板参数校验仍有缺口。`src/InariOnline.Mod/Localization.cs:32-68`、`src/InariOnline.Core/Localization/LanguageCatalog.cs:40-65,136-151`，见 P3-1 |
| T-145 · PS/Xbox 设备切换、双端快捷键 | 同端至少 PS 和 Xbox，线缆/蓝牙/Steam 输入；语音另需麦克风，审批和原生联机动作需双端 | `GamepadDeviceFamilyTests`、`GamepadButtonLabelsTests` 及手势测试已覆盖已知字符串和标签 | XInput 包装优先 Xbox；识别 DualSense 才用 Create，只有 Sony/通用无线名称时按 PS4 回退。设备热插拔及原生透传需实机。`src/InariOnline.Core/Input/GamepadDeviceFamily.cs:12-31`、`src/InariOnline.Core/Input/GamepadButtonLabels.cs:12-26`，见 P2-9、P3-4 |
| T-147 · 苦无钉附、跟随、消耗、换场/退房、箭头 | 双端墙/地面/普通敌人/BOSS，移动实体、闪现消耗、反复加载；观察本地和代理 | `ShurikenFxTests` 已验 Throw/Stick/Remove、同场转发、过期、清除和槽位隔离。Prefab、挂点和箭头需 Unity | 远端独立渲染，不结算碰撞伤害。Detach/OnDisable、轮次与场景清队列；两侧代理共用隐藏瞄准组件。客人实体挂点与首次分配的渲染器有风险。`src/InariOnline.Game/Patches/ShurikenFxPatches.cs:25-107`、`src/InariOnline.Game/Coop/AvatarProxyUtil.cs:14-21,48-50,59-106`，见 P2-6、P2-7 |
| T-148 · 日志降噪、退出及重载 | 一端能核对日志级别和补丁状态，数分钟控制包和关房需双端，Harmony 错误需真装载 | 静态可确认逐包日志级别与生命周期钩子；可加游戏安装冒烟夹具 | 逐包记录降为 Debug，日志收集 Debug 时仍会输出。`__runOriginal` 仍被使用，现有运行结果未覆盖 Unity 补丁安装/卸载。`src/InariOnline.Mod/OnlineRuntime.cs:2400-2405`、`src/InariOnline.Mod/InariOnlinePlugin.cs:95-101`，见 P3-3 |

## 与本轮相关的已勾选项

| 编号 | 当前代码与仍需回归的边界 |
| --- | --- |
| T-24、T-42、T-48、T-89、T-110、T-111 | `#99` 所有权限定写入与清理。重连、首次同步结束后的基线不会要求再次对齐，原生存档/场景重开须测多轮。`src/InariOnline.Game/Coop/CoopNetGames.cs:565-620,624-648,670-685` |
| T-09、T-98、T-112 | T-112 可作为 T-39 的历史实机记录。当前菜单离房只要有合格继任者就可走移交，包括 2 人房间。关窗用独立关闭路径，强退依赖 Steam 确认。T-09/T-98 的单客人直接关房预期需要按菜单、正常关窗和强退分别复核。`src/InariOnline.Mod/OnlineRuntime.cs:1799-1850,1934-1966,2784-2789` |
| T-52、T-90 | 召集和追赶 HUD 只在 `LocalInGameplay` 绘制。召集提示、审批提示同屏和 3× 小窗口另有重叠风险。`src/InariOnline.Mod/NetRunner.cs:853-935,937-975` |
| T-58、T-59、T-60、T-108、T-109 | 模式 2 用 unscaledTime 计算惩罚，模式 1 以新点/全灭通知唤醒并在本地原生重开，Tick 在暂停时保留等待。Esc 补丁还要求原版玩家输入映射启用、无过渡且处于 GameMode/FreeCutSceneMode。纯死亡引擎的测试独立于实际 `PlayerDeadState.Enter`。`src/InariOnline.Game/Coop/RespawnRuleRuntime.cs:91-203`、`src/InariOnline.Game/Patches/DeathRulePatches.cs:26-66`、`src/InariOnline.Game/Patches/SpectatePausePatch.cs:14-26` |
| T-61、T-62、T-63、T-64 | 历史双端有主动/强制跨场景成功记录。v25 按房主全局序号与预留提交，默认主动差距 ≥2、每小时 3 次，强制默认关闭，启用后默认差距 >3、10 秒。差距不足、额度为零、已有预留或不够新鲜的姿态会导致按钮隐藏。房主规则修改时复制进度和预留。`src/InariOnline.Core/Rules/RespawnRuleEngine.cs:74-84,238-273,509-531,547-588,605-627`、`src/InariOnline.Mod/OnlineRuntime.cs:745-777,1356-1374` |
| T-56、T-57、T-65～T-69、T-71、T-73、T-107 | 敌人/BOSS 同步和普通战斗已接入。`EntityBalancePolicyTests` 验同场、预算、实体匹配、人数与零血量。房主从保存的基础属性计算增幅及复原，客人傀儡按 ID 绑定、禁 AI/碰撞并写 HP，原生对象识别、错配和人数抖动须复验。`src/InariOnline.Game/Coop/CoopBalanceRuntime.cs:24-34,52-103,117-168`、`src/InariOnline.Game/Coop/EntitySyncRuntime.cs:298-317,337-379,451-487` |
| T-93、T-105、T-113 | v25 的回合 `Loading` 尚不启用共同剧情拦截。开场 Timeline 可能原生播放，不能用两端均看见 CG 推定经过共同 gate。名牌和代理有各自显隐条件，客人镜像风险见 P2-7。`src/InariOnline.Mod/OnlineRuntime.GameplayRules.cs:78-80`、`src/InariOnline.Mod/NetRunner.cs:751-785` |
| T-118、T-119、T-120 · 动画、飞行、闪现 | 普通连段携带 `ActionSeq` 驱动 `NormalAttack`，两方向代理走同一动画方法。飞行范围/速度有截断，闪现只有原生传送序列增长且位移达阈值才发。快照非逐帧，短动画能否显示完整需实机。`src/InariOnline.Game/Coop/AvatarStateUtil.cs:176-204`、`src/InariOnline.Game/Coop/ShurikenFxRuntime.cs:45-71,185-189,280-295`、`src/InariOnline.Game/Patches/ShurikenFxPatches.cs:118-148` |
| 战斗手册 · 共享记号与引爆 | 上限三层，按玩家和连接代次保留归属，原生引爆完成且原生层清零才提交。离房把对应归属置空并保留原生层计数，这是既有测试约定。三层全来自已离房玩家时需等原生重置才可再打层，建议实机核对超时、Boss 阶段切换及重新连接。`src/InariOnline.Core/Rules/MarkOwnershipTracker.cs:67-79,109-145`、`src/InariOnline.Game/Patches/MarkPatches.cs:58-90,155-165,219-263`、`tests/InariOnline.Tests/CombatSyncTests.cs:399-429` |
| T-123、T-138、T-139、T-142 | T-123 的旧版构建/部署和 T-142 的包白名单有清单记录。此次仅复跑词表检查，未重打包或部署。语言切换、系统字形和 1×/2×/3× 排版有手工记录，日语大量实际用系统字体及同时 HUD 的遮挡仍值得复核。见 P3-1、P3-2 |
| T-143、T-144、T-146 | 识别/标签和虚拟键盘已有记录。位图图集包含 ×、○、□、△ 四字符。实际 IME 的占位、确认与长按必须在对应窗口测，`Delete` 缺少统一 400/50 ms 路径。`assets/fonts/zpix-atlas.tsv`、`src/InariOnline.Mod/NetRunner.TextInput.cs:85-99,125-161,167-224,260-261`，见 P3-5 |

## 代码发现

### P1 · 会影响剧情推进、追赶可达性或复活

#### P1-1 共同剧情等待没有可见进度，T-114 的超时预期也已变更

**静态缺口（T-26、T-27、T-114、T-124）。** `CutsceneBarrier` 持有触发者、期望者和截止时间，暴露的只是可播放/是否确认齐全。房主收触发后仅更新 barrier，向客户端发送 `Play` 或 `Release`，现有消息无人数/剩余时间字段。房主端也没有把人数/时间提供给 `DrawUi`。等待过场时玩家无法在界面上区分「还差一人」「等待房主开始」「正在重试本地目标」。房主超时时删 gate、放行房主已有本地触发并发 Release。未触发的一端收到 Release 后没有目标可播。行为符合 v21 规格中的本地放行，清单的「强制共同播放并输出警告」需要更新。`src/InariOnline.Core/Rules/CutscenePlaybackQueue.cs:105-129`、`src/InariOnline.Mod/OnlineRuntime.GameplayRules.cs:372-392,421-488`、`src/InariOnline.Core/Protocol/ExtraMessages.cs:457-479,671-691`、`src/InariOnline.Mod/NetRunner.cs:464-495,853-935`、`docs/gameplay-rules-v21.md:9,21-24`

建议提供每段触发进度和各端等待截止时间，发送有限频率的进度变化或用同步截止时间本地计时。全员齐、规则关闭、切场景、超时和播放确认各自关闭等待提示并记简明日志。先确认 checklist 使用当前的放行语义。

#### P1-2 播放授权沿用旧截止时间，退档与多段剧情还可能保留旧等待

**静态缺口及场景风险（T-26、T-27、T-114）。** `Hold` 写入触发后 15 秒，`Authorize` 找到现有项时只改变授权和下次尝试时刻，`Tick` 又先判过期再尝试播放。末位玩家接近 15 秒才触发时，暂停、加载、上一段 Timeline 尚在播或控制包传输时间都能让当前段走放行分支。房主开始后才通知客人，控制消息没有用于同帧起播的时间戳。已有单测明确覆盖授权于第 14 秒但第 15 秒仍放行的行为，缺少端到端测试校验第二段在播放队列中的有效时间。`src/InariOnline.Core/Rules/CutscenePlaybackQueue.cs:24-50,77-102`、`src/InariOnline.Game/Coop/CutsceneSync.cs:154-209`、`src/InariOnline.Mod/OnlineRuntime.GameplayRules.cs:394-405,446-484`、`tests/InariOnline.Tests/CutsceneDeathCheckpointTests.cs:136-189`

房主建 gate 取已加入客人，未按 `InSave` 过滤。客人退回标题仍占门槛，只有断开连接才从各 gate 移除，导致在场两端已触发仍需等超时。场景卸载清本地对象，授权可重试搭载的新对象。此时房主 gate 和客人的已处理序号仍是按 key、回合保存，无场景访问代次。客人单独触发后超时放行、另一端晚到、同一场景重新进入时，旧门槛或新建门槛都可能让同一 key 多等一次。无 ID 的 Timeline 依赖 sibling 顺序，需查同关卡两端实例布局是否一致。`src/InariOnline.Mod/OnlineRuntime.GameplayRules.cs:78-98,177-200,372-392,414-442,446-484`、`src/InariOnline.Game/Coop/CutsceneSync.cs:66-77,91-104,271-283`

建议分开触发截止和获准后播放窗口，定义同场在档参与者及退档语义，为每次场景访问的门槛、释放、回执赋同一标识。持有目标因场景失效而释放时记录原因。加入客人先触发、单方迟到、15 秒边缘、先后两段与同场重进的组合测试。

#### P1-3 客人先到未加载场景时，检查点未入账可直接解释追赶按钮不显示

**已知限制及可观测性缺口（T-61、T-63、T-116）。** v25 按已验证检查点计算差距。房主只登记已扫描场景里的原生保存点，已加载过的点可用缓存。客人在房主从未加载的场景激活检查点时，报告在 1.5 秒内无法解析会被丢弃，客人发包成功后不再追收确认。房主以后进入该场景也不会补收该次报告，须再次触发新场景中的原生保存动作。文档已写清重访前置，F9/HUD 没有给出「房主尚未识别该重生点」的解释。两个场景同坐标用场景名区分，同一场景两个保存对象若量化至同一百分位坐标会共享同一 key 和序号。该边界需由关卡数据确认。`src/InariOnline.Mod/OnlineRuntime.GameplayRules.cs:16-19,252-323,574-606`、`src/InariOnline.Game/Coop/RespawnCheckpointObjects.cs:13-46,56-81`、`src/InariOnline.Core/Rules/CheckpointLedger.cs:23-36,60-68`、`docs/gameplay-rules-v21.md:10-13`

排查时核对房主是否出现 `[Rules] P… 激活重生点 #…`，再查落后者的有效姿态、资格和剩余次数，最后看 HUD 是否处于 `LocalInGameplay`。房主已以 `_team.IsPresent(pid)` 过滤下发，客人先发送在档状态并更新本地标记，正常顺序已有对应保护。客户端暂在暂停、加载或标题不会显示游戏内按钮。`src/InariOnline.Mod/OnlineRuntime.GameplayRules.cs:331,527-551,624-635,748-774`、`src/InariOnline.Mod/OnlineRuntime.cs:481-499,745-777,2503-2506`、`src/InariOnline.Mod/NetRunner.cs:853-860,904-923`

建议区分「未核验」「已登记」「姿态不符/过期」并回传，给合规点提供有限重试或从可信关卡索引读取校验坐标。保留现有坐标核验和顺序，避免单凭远端上报更新全局进度。诊断显示当前序号、差距、额度和资格原因。

#### P1-4 开局取消可清掉已接管的本地死亡等待

**静态缺口，原生表现待实机（T-108、T-109、T-117、T-134）。** 房主死亡接管允许处于 `Loading` 的会话。模式 1 等到原生死亡回调后进入等待，未知在档成员会阻塞全灭。若此时唯一客人退房或未能加载，房主仍在关卡，`HostSession` 可以回 `Lobby`。该分支以 `resumeDeath=false` 重置等待，`ClearPending` 撤掉接管回调，没有发布本地重开。如果原生死亡回调此前已被消耗，房主缺少恢复推进的入口。`src/InariOnline.Mod/OnlineRuntime.GameplayRules.cs:88-90,113-119,229-249`、`src/InariOnline.Core/Net/HostSession.cs:957-973,992-1013`、`src/InariOnline.Mod/OnlineRuntime.cs:2182-2208`、`src/InariOnline.Game/Coop/RespawnRuleRuntime.cs:58-68,91-104,145-155`、`src/InariOnline.Game/Patches/DeathRulePatches.cs:26-66`

标准全灭路径已校验在档、等待回执、回合、接收者死亡 ID 及全灭代次，可靠回执允许跨姿态中断。初始 Unknown 阻塞是防误全灭的现有策略，收到明确未在档或断开后能继续。Esc 在原版映射允许时可开菜单，暂停中 Tick 延后重开。应补「加载取消 × 死亡等待」、菜单退出及通知和新检查点相邻到达三个用例。修复方向是在房主仍持有关卡的清理路径保留或一次性恢复原生死亡处理，同时保留退出标题时的安全清理。`src/InariOnline.Core/Rules/TeamRespawnState.cs:37-96,109-140`、`src/InariOnline.Game/Coop/RespawnRuleRuntime.cs:122-142,188-202`、`tests/InariOnline.Tests/CutsceneDeathCheckpointTests.cs:22-92`


### P2 · 影响特定场景、战斗或输入

#### P2-1 房主扫描多个加载场景时，实体归属和联机人数可能偏离当前关卡

**场景风险（T-55、T-65～T-68、T-107、T-147）。** 房主采集使用全局 `FindObjectsByType`，仅按对象激活状态筛选敌人/BOSS，然后把生成消息的 `SceneId` 取为房主当前关卡。快照也是统一用房主场景标记。若 additive 过渡期间两个 SceneRoot 的对象同时激活，其他场景同原型、近坐标的对象可能被客人绑到当前场景的傀儡。客人按场景、类型、原型及最近的对象匹配，最大距离 16 单位。有预算遗漏而对象仍在房主扫描结果里时不会触发销毁，与真正 despawn 分支有明确区分。应让房主采集和生成事件都依附于同一活动 SceneRoot，复用实体场景判定，实测相邻场景重叠及同原型对象交叉。`src/InariOnline.Game/Coop/EntitySyncRuntime.cs:94-166,186-205,337-362,398-448`、`src/InariOnline.Core/Net/HostSession.cs:1160-1194`

**静态计数差异（T-56、T-57、T-64、T-107）。** 房主在场事件按 `_present.Count` 刷平衡，收快照前又按实际收集到的克隆条目覆写 `PlayerCount`；客人按快照的 `Players.Length` 刷自己的基础数值。若客人确认在场但代理暂未生成，房主已刷新成双人属性，客人可能收到单人计数。同样需要核对切回过场和暂停时的暂隐对人数的影响。可按房主认可的在档人数生成独立权威计数，在同一人数变化点更新双方平衡。`src/InariOnline.Game/Coop/CoopNetGames.cs:118-152,249-282,481-488`、`src/InariOnline.Mod/OnlineRuntime.cs:2224-2228`、`src/InariOnline.Game/Coop/CoopBalanceRuntime.cs:65-103`

#### P2-2 一人回复召集即清除其他成员的 HUD

**静态缺口（T-31、T-32、T-33、T-50、T-130）。** `TryRespond` 不记录谁已应答，`ActiveInvite` 在有效答复后仍留至过期。房主对任一成功回复都先清同 ID 的本地邀请，拒绝时直接广播，客人同意时也广播。任意客人收到同 ID 的 `GatherResolved` 就清自己的邀请。三人房间 P0 召集，P1 拒绝后 P2 的邀请随即消失，P2 无法再用 HUD 选择。相同的路径可在已有人应答时仍报告「15 秒内无人响应」。此外，客人发起双人召集时房主是本地收件人，`sent` 只累计发给客人的消息，所以会同时出现邀请和「其他队友都在 BOSS 战中或不在房间」。`src/InariOnline.Core/Rules/GatherRuleEngine.cs:54-101`、`src/InariOnline.Mod/OnlineRuntime.cs:1137-1143,1196-1246,1285-1288,2559-2576`

BOSS 目标取已加入玩家的最后一个 `FlagInBossFight` 和场景名，未用 `InSave` 或姿态时效再核对。退档会移除代理，房主仍可能暂选到该玩家并提示找不到位置。可按收件人维护已送达、应答、过期和落地结果，用最新在档/存活姿态构建召集目标。`src/InariOnline.Mod/OnlineRuntime.cs:1108-1129,1248-1258,1291-1316,2224-2228,2253-2265`、`src/InariOnline.Game/Coop/CoopWorldQuery.cs:14-36`

#### P2-3 跨场景召集回退后仍广播原目标成功

**静态缺口（T-51、T-54）。** 同场传送失败时，`TeleportLocalPlayerSafe` 尝试回到传送前的位置。跨场景排队路径在等目标场景、延迟 0.35 秒、短时重试后尝试默认出生点。对非追赶传送，出生点回退成功会以 `ok=true` 完成。房主应邀跨场景时再广播 `Teleported=true` 和原目标坐标，虽然房主实际落在默认出生点。客人应邀时房主也会在客人本地尝试之前发 `Teleported=true`，没有来自客人的落地结果用于更正。此处应核对 T-51 的旧「留在原位」与 T-54 的跨场景规则，分别记录同场回滚、跨场默认落点、成功到目标及完全失败。客人权威姿态可继续驱动显示代理，无须以代理预传送作为落地凭据。`src/InariOnline.Game/Coop/CoopWorldQuery.cs:146-195,216-229`、`src/InariOnline.Mod/OnlineRuntime.cs:942-964,1025-1082,1264-1288,2583-2605`

#### P2-4 追赶落地可被加载期的未知状态取消，额度也随回合/断线重置

**原生时序风险（T-61～T-63、T-116）。** 预留 ID 由房主发放，客人报告落地与姿态序号，房主在 42 秒内以近期同场姿态确认，再提交进度和主动额度。失败和默认出生点回退保留额度。客人轮询在调用传送 tick 前将 `ObserveLife != Alive` 统一作为取消条件。若场景切换短暂缺失玩家状态机，`ObserveLife` 会得到 Unknown 并取消预留。应区分过渡中的 Unknown 和明确死亡、退档，在原加载截止时间内继续等待。`src/InariOnline.Mod/OnlineRuntime.GameplayRules.cs:527-575,637-663,677-759`、`src/InariOnline.Game/Coop/RespawnRuleRuntime.cs:49-55`、`src/InariOnline.Core/Rules/RespawnRuleEngine.cs:547-588`

默认点接近 `Vector3.zero` 时回退直接被拒。在 `Collision2D` 缺失或取碰撞失败的情况下，安全传送和落地辅助函数存在默认放行分支。当前代码会在目标场景已就绪后才读取当前位置作为局部回滚点。应以已激活的目标 SceneRoot、可确认的原生出生点和有效碰撞为准，给加载超时、无可用碰撞、已安全回退分别设结果。零坐标能否是有效原生出生点需关卡实测。原生切场后保存的 `CurrentSceneName/SpawnPoint` 也需要复活一次来抽验，落地验收自身只核对活动 SceneRoot、地面和坐标半径。`src/InariOnline.Mod/OnlineRuntime.cs:859-868,967-1018,1045-1082`、`src/InariOnline.Mod/OnlineRuntime.GameplayRules.cs:737-745`、`src/InariOnline.Game/Coop/CoopWorldQuery.cs:146-195`

断线从规则引擎删除玩家，整轮返回大厅重建引擎，均会丢弃该实例中保存的额度使用历史。若产品约定「每小时」跨回合、或「每存档」在短断重连后仍有效，需要用稳定成员身份跨短断保存次数，另定义回合换档时保留哪类额度。仅在房间内同一回合切设置时已有复制限额记录和预留。`src/InariOnline.Mod/OnlineRuntime.GameplayRules.cs:113-148,177-194,608-621`、`src/InariOnline.Core/Rules/RespawnRuleEngine.cs:253-273,446-457,476-496`

#### P2-5 客人攻击首次发送失败后失去整个判定窗口，普通苦无是即时射线

**静态缺口与几何差异（T-70、T-72、T-74、T-118～T-120、T-132）。** 客人第一次收到某个 `HitInstance` 的通知就先置 `AttackSent`，随后才构造和试发。若场景通告、时钟刚恢复或第一次构造失败，后续活跃帧不会再送同代攻击。应让发送返回状态，在仍属本次访问、有效时限内重试；保持事件 ID 和首帧攻击形状，避免重复伤害。已有协议测试验证连段窗口、来源、连接/场景代次、伤害边界和去重。当前范围含 Box、Circle、Raycast、BoxCast，剩余 `IHitShapeQuery` 会回退成状态估算框，房主用包围盒相交计算，普通/BOSS 的实际受击反馈仍需 Unity。`src/InariOnline.Game/Coop/CombatSyncRuntime.cs:77-94,213-226,229-284,310-316,342-377`、`src/InariOnline.Core/Net/ClientSession.cs:214-239`、`src/InariOnline.Core/Net/HostSession.cs:515-536`、`tests/InariOnline.Tests/CombatSyncTests.cs:146-268`

普通苦无发出时立即用实际角度的 7 单位射线遍历敌人/BOSS，`ShapeOverlaps` 只做射线段与目标 AABB 相交。它无法体现行进时间、墙体阻挡和第一个碰撞点规则，多个共线目标可同时扣血。飞行 FX 看起来正确时，这个结算差异仍可存在。应补真游戏的墙后、同线多敌、反向与射程边界测试，由房主原生碰撞或兼容的有效命中模型决定是否结算。`src/InariOnline.Game/Coop/ShurikenFxRuntime.cs:45-63`、`src/InariOnline.Game/Coop/CombatSyncRuntime.cs:287-296,356-361,414-479`

#### P2-6 苦无首次钉附失败时可能留下可见对象，实体跟随依赖已绑定对象

**静态缺口及原生碰撞风险（T-147）。** `Spawn` 新建 `GameObject`/`SpriteRenderer` 后设置图和坐标，`UpdateAnchor` 在目标已死亡或已释放时会失败。失败分支把渲染器压回 `Available`，未关闭新对象。它没有进入 `Remote` 字典，普通 Remove 和逐帧清理无法按该 ID 关闭。场景清理会销毁池内对象。应在出生时保持对象禁用，确认绑定后启用，并断言池内对象不可见。另需覆盖实体正好死亡时收到 Stick 的时序。`src/InariOnline.Game/Coop/ShurikenFxRuntime.cs:162-197,220-247,280-315`、`src/InariOnline.Game/Coop/EntitySyncRuntime.cs:55-67,215-224`

客人只有击中本机已对应到 `_puppets` 的活实体才有共享挂点 ID，傀儡接管本身会禁用该对象及其子物体的 Collider2D。普通苦无命中本地傀儡因而取决于原生是否还有另一条碰撞/命中路径。只剩真实本地对象或快照预算裁剪时，发送端可能生成世界坐标 Stick，或接收端因无法解析、初次位置偏差超过 8 单位而暂时固定在原地。房主侧 FX/伤害接收是两个入口，近似攻击命中不会自动补实体挂点。应为房主权威实体提供一致的钉附来源，测试双方实例、绑定前后及实体销毁。`src/InariOnline.Game/Coop/EntitySyncRuntime.cs:43-68,451-479`、`src/InariOnline.Game/Coop/ShurikenFxRuntime.cs:73-114,220-235`、`src/InariOnline.Game/Patches/ShurikenFxPatches.cs:84-106`

`Stick` 和 `Throw` 各按发送时刻打戳，600 ms 校验的是单包新鲜度。投掷飞到钉附用时超过 600 ms 仍可送新鲜的 Stick。弱网延迟、收发端刚换场且姿态失效则可丢 Stick，属于当前可靠性取舍。合法 Remove 绕过新鲜度限制并仍校验回合/连接/场景访问，发送方离场与断开时房主会清该玩家的视觉状态。`src/InariOnline.Core/Net/ClientSession.cs:224-248`、`src/InariOnline.Core/Net/HostSession.cs:539-579,596-617`、`tests/InariOnline.Tests/ShurikenFxTests.cs:166-260`

#### P2-7 已生成的房主镜像在客人切出 GameMode 时可能保持可见

**原生显隐风险（T-55、T-105、T-113、T-147）。** 客人从 GameMode 进已有镜像的过场时，快照更新在检测过场前先对非 GameMode 返回，已有的 `_visible` 和根节点未关闭。每帧插值仍只看 `_visible`。Unity 同时销毁或隐藏原对象时可能掩盖该路径。房主侧 Tick 有同场和过场判定，名牌另走自己的显示守卫。应在 Unity 状态变化时复用可见性判定，显式隐藏并在恢复时以最新帧重置位置。`src/InariOnline.Game/Coop/CoopNetGames.cs:534-555`、`src/InariOnline.Game/Coop/CoopRemotePlayerView.cs:26-58`、`src/InariOnline.Game/Coop/PlayerCloneService.cs:296-314`、`src/InariOnline.Mod/NetRunner.cs:751-785`

房主和客人的纯显示代理都调用 `AvatarProxyUtil.Prepare`，靠反射字段和子对象树关闭苦无箭头/Cursor。外部引用、与角色 SpriteRenderer 共用祖先、字段缺失会跳过部分隐藏。该保护可避免误关本地箭头及角色外观。应在真实 prefab 上核对鼠标箭头、手柄瞄准和镜像反复启用，验证替换游戏构建时字段失效可诊断。`src/InariOnline.Game/Coop/AvatarProxyUtil.cs:14-21,48-50,59-106`、`src/InariOnline.Game/Coop/PlayerCloneService.cs:198-228`、`src/InariOnline.Game/Coop/CoopRemotePlayerView.cs:69-87`

#### P2-8 Steam 已转移所有权后，等待提交没有终态

**失败边界（T-99、T-101～T-104）。** 计划移交等待继任者准备、发出转移、等待提交。若 Steam 所有者先改变，继任者在提交前退出或失败且没能归还所有权，旧房主超过截止时间仅设置「等待新房主提交」状态，然后每次继续返回。初始准备阶段的回滚逻辑只在仍是旧房主时可达。此时 `Busy` 和暂停加入的状态可能长时间无法自愈。继任者已提交却还待旧房主离场时也反复等待 Steam 成员变化。应为转移后未提交、旧成员未退出、开入口失败分别建立可恢复的终态和明确界面，补所有权先变化后 SDK 事件丢失的状态机测试。`src/InariOnline.Mod/OnlineRuntime.cs:1826-1858,1861-1924,2021-2033,2052-2083`

无计划强退另按 Steam 的所有权/成员或已关闭代次判断，网络超时本身进入重连。取得确认后发生 15 秒失配退出，实际 SDK 的确认延迟和旧房间入口是否关闭仍需实机。`src/InariOnline.Core/Net/LobbyHandoff.cs:72-78`、`src/InariOnline.Mod/OnlineRuntime.cs:1566-1573,1952-1966,2021-2033,2333-2357`

#### P2-9 同键长按审批时，低优先级召集仍可能先执行

**静态缺口（T-53、T-130、T-131、T-145）。** 例如，审批改为 `North@350`，召集仍用即时 North，两个提示同屏。输入服务独立采样两个动作。按下时 `WasPressed(Approve)` 尚未成立，分派随后立即采纳召集；长按达阈值后还可执行审批。默认同为即时 North 的审批优先路径存在。应在手势开始时把该键保留给当前最高优先级提示，等待触发或取消，再明确是否允许低优先级处理。`src/InariOnline.Mod/GamepadGestureState.cs:12-28`、`src/InariOnline.Mod/GamepadInputService.cs:312-346`、`src/InariOnline.Mod/NetRunner.cs:395-445`

实体键盘入口先检查文字窗口状态，再处理 T、Q、Y/N。如果同一帧按 T 打开留言，后续 Q/Y 仍使用进入该分支前的判断。F9 单独打开也不满足现有的 F8 房间/设置禁用条件。应让打开输入的动作结束该帧热键分派，再按清单约定明确诊断和留言历史的召集门禁。`src/InariOnline.Mod/NetRunner.cs:80-85,344-375,843-850`

#### P2-10 实体键盘编辑时仍可触发语音录制或自静音

**静态缺口（T-75、T-81、T-129）。** 手柄按住说话和自静音依赖 `CanUseGamepadAction`，文字窗口打开时只允许返回和确认。语音引擎另外直接读键盘 PTT 和静音，未取窗口焦点或文本输入状态。已启用语音且语音成员就绪时，在密码或留言输入中按 V，或在该窗口使用 Ctrl+V，均可开始录音，按 M 可改变自静音。应把键盘与手柄语音动作接到同一焦点/文本门禁，原生录音停止及收听各有独立状态。`src/InariOnline.Mod/NetRunner.cs:80-91,395-406`、`src/InariOnline.Mod/VoiceEngine.cs:339-376`

键盘配置仅用 `Enum.TryParse`，给 `Key.None` 或数值但无对应控件时可能走索引异常。外层 `Poll` 静默捕获语音异常，后续该帧的 `_receive.Tick` 及增益同步也会跳过。建议检验具体控件并节流报告。松开/静音后 `CaptureTail.Send` 会继续读取原生尾帧，连续 `NoData` 的分支缺少明确尾读截止。需要在 Steam 实机确认何时返回 `NotRecording`，再决定尾部保留时间和结束信号。`src/InariOnline.Mod/VoiceEngine.cs:320-336,353-393,403-437`、`src/InariOnline.Mod/OnlineRuntime.cs:1466-1470`


### P3 · 显示、输入兼容和验收可观测性

#### P3-1 玩家留言的颜色标签会被解析，自定义词表可能上屏未格式化模板

**静态缺口（T-136、T-137、T-140、T-141）。** 系统消息使用可靠控制通道，登记允许的键与参数个数，接收端按当前 locale 渲染，未知键或错误参数个数回退安全提示。聊天记录缓存渲染函数，切换语言后历史在其 60 秒保留期内重新取文案。系统消息显示层隔离昵称尖括号与换行。玩家留言、名牌与气泡则会把玩家提供的文本交给会识别颜色标签的渲染器。一条形似 `<color=#FF0000>文字</color>` 的原文会丢掉标签字面并改变颜色。普通消息走 UTF-8 安全截断及首尾空白清理，长度约束和富文本行为要分别验收。可把受信的样式和用户输入作为独立文本片段渲染，保留用户输入中的尖括号。`src/InariOnline.Core/Protocol/SystemChatMsg.cs:15-39,59-84`、`src/InariOnline.Core/Rules/ChatLog.cs:14-20,23-69`、`src/InariOnline.Mod/OnlineRuntime.cs:557-597,608-635`、`src/InariOnline.Mod/NetRunner.cs:702-724,800-837`、`src/InariOnline.Mod/ZpixBitmapFont.cs:194-231,364-408`

词表加载校验 JSON、locale 和内容长度。自定义表同名键的占位符与主表签名不符仍可被注册，`GetRaw` 会选中该词条，`Format` 遇到缺参数退回带占位符的原文，缺少按条回退到英文或简中的路径。发布词表验证比对的是占位符集合，同一占位符出现多次时无法发现少用了一次。参数位置和类型各有约束，重复次数可按词条允许语种差异。应报告自定义键的格式不符并对该条应用语言回退，同时覆盖重复和转义大括号。`src/InariOnline.Core/Localization/LanguageInfo.cs:56-117`、`src/InariOnline.Core/Localization/LanguageCatalog.cs:40-65,123-151`、`src/InariOnline.Core/Localization/LanguageTableValidator.cs:29-47`、`src/InariOnline.Core/Localization/PlaceholderFormatter.cs:10-39,41-91`

#### P3-2 日语首选位图，实际大部分现有词条需要系统字体

**静态结果及排版风险（T-125、T-130、T-138、T-139、T-144）。** Auto 读取 Unity 游戏语言，再读 Steam 和系统语言，每秒重查；手动更改立即应用与保存，下一次 GUI 绘制更新字体策略。韩语直接优先系统字体。日语、简中、英语优先位图，渲染遇一个未收录字形即整条回退系统字体。对当前图集逐码位静查，未展开占位符并忽略空白和颜色标签时，**日语 445/525** 个词条含图集外字符，简中、英语均为 0。日语「設定」缺 `U+8A2D`，追赶文案「追いつき転送」缺 `U+8EE2`。图集已有 PS 四个符号。F9 位图状态表示图集已装载，而具体行的最终字体由文案决定。系统字体仍缺字时显示 `[U+…]`。韩语实际能否完整显示以及混合昵称行宽取决于系统字体和 Unity glyph 探测。`src/InariOnline.Mod/Localization.cs:71-115`、`src/InariOnline.Mod/NetRunner.cs:464-466,1571-1578,1913`、`src/InariOnline.Mod/FontPolicy.cs:9-38`、`src/InariOnline.Mod/ZpixBitmapFont.cs:20-23,135-169,207-233,303-333,342-408`、`assets/lang/ja-JP.json:118,444`、`assets/fonts/zpix-atlas.tsv`

主面板按视口滚动，召集与审批 HUD 各自计算 y=80 和 y=96 的起点，审批仅让开死亡提示。同屏时小窗口会重叠，例如宽 640 px、3× 字号时两者横向几乎完全覆盖。名牌按完整昵称量宽，靠屏幕边缘或系统字形回退时仍可能越界。英文 `settings.story.host_hint` 有 276 字符，日语 133，韩语 143，简中 88。这个长度差需要用实际字号、系统字体、窄窗和最长本地化值验证滚动、可点区域及焦点。可统一 HUD 排版避让并限制自动名牌宽度。`src/InariOnline.Mod/NetRunner.cs:800-812,853-875,937-975,1049-1076`、`assets/lang/en-US.json:387`、`assets/lang/ja-JP.json:387`、`assets/lang/ko-KR.json:387`、`assets/lang/zh-CN.json:387`

#### P3-3 日志量下降依赖日志级别，Harmony 安装及重载需实机

**部分验证（T-121、T-122、T-124、T-148）。** 客人 Tunnel 的逐包日志仍订阅所有包，级别是 Debug。以 Info 收集日志时此路径不刷 `channel=Control bytes=9`，开启 Debug 后仍会逐包记录。连接、阶段变化及关键剧情/战斗路径仍有 Info。共同剧情首次找不到本地目标会警告，播放窗口最终释放没有区分到期、关规则和切场景的诊断。若需 Debug 也低噪，可按通道和间隔累加计数并记录变化原因。`src/InariOnline.Mod/OnlineRuntime.cs:2274,2292-2298,2400-2405,2499-2500`、`src/InariOnline.Game/Coop/CutsceneSync.cs:154-173,212-233`

`__runOriginal` 仍出现在记号和苦无补丁。可选补丁的失败会列入 F9，关插件按先会话清理、后 `UnpatchSelf` 的顺序。七例引爆逻辑测试通过，未验证真实 HarmonyX 参数注入、补丁与其他模组并存或重加载。沿用现有实机清单对退出/重载、重复进档、投掷及标记做最小回归。`src/InariOnline.Game/Patches/PatchRegistry.cs:90-114`、`src/InariOnline.Game/Patches/ShurikenFxPatches.cs:41-47,65-91,137-150`、`src/InariOnline.Game/Patches/MarkPatches.cs:219-263`、`src/InariOnline.Mod/InariOnlinePlugin.cs:95-101`

#### P3-4 Steam 键盘回调和设备切换仍有同帧边界

**兼容风险（T-128、T-131、T-145）。** Steam 原生关闭事件没有请求 ID。应用端用自己的请求序号、AppId 和取消后 1 秒等待降低错配概率。若旧原生关闭事件在新请求已注册后才送达，回调参数仍可和当前 AppId 一致，草稿可能被错误提交或回退。焦点丢失时，90 秒超时结果等窗口重新激活才处理。需用真实 Steam 覆盖层或可注入回调夹具覆盖旧关闭事件晚到、失焦后恢复、覆盖层不可用和连续开关。`src/InariOnline.Mod/SteamGamepadTextInput.cs:21-104`、`src/InariOnline.Mod/NetRunner.cs:344-357`、`src/InariOnline.Mod/NetRunner.GamepadText.cs:107-145`

切换活动手柄时会重置新手柄手势、方向重复和虚拟键事件。切换分支保留了本帧已经排队的普通动作位，故同一帧 PS/Xbox 都发送有效活动时，旧手柄动作可能随新设备标签一起被消费。只含 Sony 或 Wireless Controller 的报告回退到 PS4，DualSense 的型号不足时会看到 Share。标签和输入选择可通过真实可枚举设备描述及事件队列测试补齐。`src/InariOnline.Mod/GamepadInputService.cs:111-129,219-256,280-309,399-405`、`src/InariOnline.Core/Input/GamepadDeviceFamily.cs:12-31`、`src/InariOnline.Core/Input/GamepadButtonLabels.cs:12-26`

#### P3-5 Delete 没有 Backspace 的 400/50 ms 长按实现

**静态缺口（T-128、T-146 回归）。** 实体输入框对 Backspace 使用实时重复状态，输入法有组合时让 Enter/Esc 和编辑按键走组合保护，密码组合另画遮罩。`Delete` 在普通栏主要沿用 IMGUI 原生行为，内置键盘的实体键路径只在 `wasPressedThisFrame` 时向右删除一次，实际重复速度取决于输入入口。可在实体键盘的两套视图共用独立的删除重复状态，覆盖选区、按键松开后重置、IME 预编辑和前后删。Steam 键盘由其自身管理原生输入，应独立验收。`src/InariOnline.Mod/NetRunner.TextInput.cs:85-99,125-161,167-224,226-261`、`src/InariOnline.Mod/NetRunner.GamepadText.cs:52-70`、`src/InariOnline.Core/Input/KeyRepeatState.cs:13-42`

## 测试缺口与实机安排

| 优先级 | 可脱离实机补的测试 | 必须实机观察 |
| --- | --- | --- |
| 首轮 · 共同剧情 | 假时钟和传输测试 1/N、房主或客人先触发、15 秒边缘授权、多段串行、释放后迟到、客人留房但退档、回到同场景及重复回执。断言 HUD 状态随事件消失 | 双端挑一个尚未播放的同段 Timeline，分别先触发并录下等待和实际开始。再让一方不触发满 15 秒。换场、暂停及新档开篇分别走一遍 |
| 首轮 · 死亡与追赶 | 加载取消 × 房主死亡等待，死亡 ID 回执与新点同帧，房主尚未扫描场景的检查点待验证/重报，近地证据与额度提交，未知状态穿过加载，零坐标回退与重复落地 | 单房主可验模式 1 单人以及模式 2/观战 Esc。双端验 T-116、T-117，分别让房主和客人领先，并在实际无落点场景检查默认点与下次死亡的存档场景 |
| 次轮 · 召集、战斗和实体 | 扩展三人邀请收件人/拒绝后剩余收件人、真实落地结果、多场采集隔离。补同线/墙后射线、同代次首包未发、实体绑定和销毁后首次 Stick 的池不变量 | 两端测相同敌人、隔墙和短连击。三端才覆盖一人拒绝另一人接受及完整记号归属。跟随钉附、白色箭头、受击无敌帧、真实平衡条与出生点都需观察 Unity |
| 次轮 · 输入、语音和语言 | 以可注入设备事件和 Steam 文本输入后端覆盖同键长按、跨设备同帧、覆盖层晚回调、焦点及 IME 计时。对语音加入键盘门禁、None 配置、尾段超时和并行流。词表和字体测试包括字面标签、未知键/错误占位符和布局极值 | 单端硬件即可做 T-125、T-126、T-128 的部分项目与 T-131、T-141。PS/Xbox 热切换需要两种手柄，Microsoft 拼音/日文/韩文候选需要对应 IME。Steam Voice 端到端、音量和 10 分钟弱网音质需设备与并行客户端 |
| 发布前 · 回合、迁移与日志 | 利用现有会话夹具补已加入但仍在普通档、Steam 成员变化丢失、所有权转移后无提交三类故障。用 2/3/4 槽保存规则、回合及预留幂等检查 | 两端可以跑 T-99、T-101、T-103、T-133～T-137 及 T-140。T-102/T-104 的满房和连续移交要额外成员。T-121/T-122 要隔离的原生构建与补丁负例，T-148 要同版部署及重载的真实日志 |

条件有限时可优先做单端 F8/F9、房主单人死亡、词表发现与回退。能并行两端后，先验两条反馈对应的共同剧情和追赶，再测两端跨场景落地与苦无。需要三人以上的并发提示、完整目标排序和迁移留给多端测试，协议与规则部分已有本轮自动化结果。
