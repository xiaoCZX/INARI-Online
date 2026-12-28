# M5 SOP · 角色、输入与本地预测

| 项 | 内容 |
|---|---|
| 目标 | 在游戏内打通“双人测试房间”：房主克隆客人角色并注入网络输入；客人本地角色可预测移动；双方看到彼此的位置、朝向、动画、移动状态与基础动作；完成误差偏移纠偏 |
| 依赖 | M4；M0 实验 E1（克隆）、E2（输入注入）结论；`docs/recon/symbols.md` |
| 预计投入 | 10–15 人日（风险最高、最不可压缩的游戏适配批次） |
| 产出 | `UnityGameAdapter`（玩家部分）、`InputSampler`、`InputInjector`、`HostPlayerSpawner`、`ClientAuthorityGate`（初版）、`PuppetView`（玩家）、预测/纠偏模块、调试 HUD |
| 门禁 | **G5**：双人测试房间跑/跳/冲刺/爬墙/攻击/投掷/瞬移 30 分钟无不同步；预测手感可接受 |

> 所有游戏类型名以 M0 的 `symbols.md` 为准；本 SOP 里的 `PlayerController`、`PlayerInput` 等只是角色代称。**先在一个最小场景做通，再迁移到真实关卡。**

## 1. 前置检查

- [ ] M4 验收通过；`IGameAdapter` 接口与 `StubGameAdapter` 稳定。
- [ ] symbols.md 已列出：玩家控制器的移动/动作方法、输入读取点、受击/死亡入口、玩家实例化入口、相机绑定、动画参数、场景加载入口。
- [ ] 确认游戏输入系统：旧 Input Manager / 新 Input System / 第三方；是否可用手柄（Steam 分类标注完整手柄支持）。
- [ ] 已选好“测试房间”：从主菜单能直接进入、无强制过场、有一小段平台和 1–2 个杂兵；如果找不到，先用游戏开局场景。
- [ ] 在 `NetRunner` 中可手动切换 `NetRole`（调试命令），不依赖大厅即可联调。

## 2. 实施顺序

1. 角色生命周期：房主侧克隆 / 销毁客人角色（先用调试命令生成，不走大厅）。
2. 输入抽象与注入：让克隆角色听网络输入，主角不受影响。
3. 客人侧表现：本地玩家控制 + 远端玩家的傀儡视图。
4. 接入 `HostSession`/`ClientSession`：真实握手后自动创建/销毁，输入/快照接通。
5. 本地移动预测与误差偏移纠偏。
6. 基础动作同步：攻击、投掷、苦无瞬移、受击/无敌（先只做表现与基础事件）。
7. 调试 HUD、测试记录、G5 评审。

## 3. 详细步骤

### 3.1 房主：客人角色的生成、绑定与销毁

- 在 `HostPlayerSpawner` 中实现：
  - `SpawnGuest(PlayerId, slotInfo)`：调用游戏原生“生成玩家”入口（若不存在则 `Instantiate` 主角并调用其初始化方法）；给根对象挂 `NetworkIdentityTag { EntityId, PlayerId, IsGuestClone }`；设置出生位置（M5 先用主角位置偏移 1–2 个单位，避免重叠；M7 改为检查点）。
  - 克隆体检清单（逐项打勾，问题与处理方式记入 `docs/recon/clone-checklist.md`）：

    | 检查项 | 期望 | 常见问题 | 处理 |
    |---|---|---|---|
    | 渲染与层级 | 正常显示，无重复影子 | 排序层错误/材质实例重复 | 调 SortingOrder，必要时重建 SpriteRenderer 缓存 |
    | 物理与碰撞 | 能站地、撞墙、被平台承载 | 与主角碰撞互相挤开 | 设置独立碰撞层或禁用玩家间碰撞 |
    | 相机 | 仍跟随房主主角 | `Camera.main` 被克隆体上的相机抢走 | 销毁克隆体上的相机与 AudioListener |
    | 输入 | 来自 `RemoteInputProxy` | 克隆体仍读取本机键盘 | 注入补丁按实例短路（3.2） |
    | 单例/静态引用 | 游戏仍以主角为 `CurrentPlayer` | `Player.Current` 被覆盖、HUD 显示错人 | 克隆后恢复静态引用，加入 `IsClone` 判断 |
    | 动画器 | 参数由克隆体自身控制器驱动 | 共享 AnimatorController 参数正常，但 Trigger 取名冲突 | 正常；记录参数名表，傀儡视图复用 |
    | 受击/无敌帧 | 能受伤、有受击反馈 | 无敌帧/受击闪烁 UI 绑主角 | 为克隆体单独绑定视觉反馈组件 |
    | 死亡/复活 | 死亡事件能触发 | 死亡后进入“游戏结束”单例流程 | 屏蔽单机 GameOver 流程，改为广播事件（见 M6/M7） |
    | 与敌人交互 | 敌人能锁定/攻击克隆体 | 敌人只认主角标签/图层 | 补图层/标签，或修敌人目标选择逻辑 |
    | 拾取/交互 | 可拾取物品、触发检查点 | 交互 UI 弹在主角旁边 | 交互提示跟随各自角色；判定走房主 |
    | 音效 | 克隆体动作有声音 | 多个 AudioSource 重叠异常 | 限制同时发声数或只保留关键音效（M9 优化） |

  - `Despawn(PlayerId)`：先广播 `EntityDespawn`（M6 接入），再销毁克隆体并清理所有注册表/字典引用；置空事件订阅，防止泄漏。
- **禁止**给克隆体重新走“主菜单→开局”整套流程；只调用最小的生成/初始化入口。如果游戏的角色初始化与 UI/场景强绑定，记录在体检表并优先改引用而不是重写。

### 3.2 输入采样与注入

**采样（客人本地）**：

```csharp
public sealed class InputSampler {
    // 按 symbols.md 定位到的输入层读取；若无抽象层，用 Harmony 在控制器读取点旁路采集
    public InputFrame Sample(ushort seq, ushort clientTick, int redundancy) {
        var cur = new InputSample {
            Seq = seq,
            MoveX = Quantize(ReadMoveAxis().x),
            MoveY = Quantize(ReadMoveAxis().y),
            Buttons = PackButtons(jumpHeld, jumpPressed, attack, throwKunai, dash, slide, teleport, special, interact)
        };
        _history.Push(cur);
        return new InputFrame { Seq = seq, ClientTick = clientTick, Samples = _history.LatestFirst(redundancy) };
    }
}
```

- `MoveX/MoveY` 量化到 `s16`；按钮位定义集中在 `InputButtons` 枚举，新增动作必须同步协议、`InputSample` 与 `02-architecture.md §6.4`。
- **采样点必须在游戏自身读取输入之前**：在 `NetRunner.Update` 用 `[DefaultExecutionOrder(-10000)]` 或把 `NetRunner` 挂到脚本执行顺序最前的对象；或在玩家的 `Update` 前缀中采样并直接注入。以 E2 的结论为准。

**注入（房主克隆体）**：按 E2 选定的路径实现 `InputInjector`：

- 路径 A（推荐，存在输入抽象层）：为每个克隆体创建 `RemoteInputProxy : <游戏输入接口>`，在读取方法的前缀里按实例返回代理值。
- 路径 B（直接读 `UnityEngine.Input`）：在控制器读取轴/按键的具体方法（而非全局 `Input` 类）上加前缀，按 `NetworkIdentityTag` 找到对应代理；若某帧没有新输入，使用上次样本。
- 路径 C（字段驱动）：每个 tick 由 `HostSession` 用反射写入控制器的输入字段，优先级设为 `Priority.First` 的 `Update` 前缀保证在控制器逻辑前写入。

```csharp
// 路径 A 示意（占位类型）
[HarmonyPatch(typeof(PlayerInput), nameof(PlayerInput.GetMove))]
static class Patch_PlayerInput_GetMove {
    static bool Prefix(PlayerInput __instance, ref Vector2 __result) {
        if (NetRuntime.Role != NetRole.Host) return true;
        var proxy = InputProxyRegistry.Find(__instance);
        if (proxy == null) return true;
        __result = proxy.Move;   // 由 HostSession 每 tick 写入
        return false;
    }
}
```

- 克隆体上的按钮“按下沿”（`jumpPressed` 等）：网络输入是采样值，房主侧用“上一 tick 未按、本 tick 按”生成沿；确保 `samples` 中每帧样本都被消费一次，不重复触发。
- 原生角色若在 `Update` 里读输入、在 `FixedUpdate` 里移动，按实际执行顺序喂输入；用 `HostSession.Tick` 的固定 60 Hz 与输入环解耦。

### 3.3 客人侧：本地玩家、傀儡与权威门

**本地玩家（slot == 本地 PlayerId）**：

- 保留原生角色、相机、输入、动画；在 `ClientAuthorityGate` 中标记为 `LocalPredicted`。
- 移动/跳跃/冲刺/爬墙等**移动类**逻辑放行（本地预测）；攻击命中结算、敌人受击、拾取、检查点、投射物权威生成、存档写入、场景切换等**世界状态类**逻辑屏蔽或转入“请求态”（见 3.5）。

**其他玩家（房主与其他客人）**：

- 不销毁游戏里已有对象，而是把它们变成 `PuppetView`：禁用/打补丁屏蔽其控制器、输入、相机、AudioListener、碰撞体与物理（保留或重建渲染与 Animator）；由快照驱动 Transform 与动画。
- 动态生成/销毁统一走 `PuppetFactory`（M6 完善）；M5 先处理场景中已存在的对象。

**`ClientAuthorityGate`（初版）**：

```csharp
public static class ClientAuthorityGate {
    // 返回 true 表示“这次原生调用不应执行”
    public static bool Blocks(object context, AuthorityOp op) {
        if (NetRuntime.Role != NetRole.Guest) return false;
        if (context is localPlayer) {
            return op switch {
                AuthorityOp.Move or AuthorityOp.Animate or AuthorityOp.CameraInput => false, // 放行预测
                AuthorityOp.DealDamage or AuthorityOp.SpawnAuthoritativeProjectile or
                AuthorityOp.ActivateCheckpoint or AuthorityOp.Pickup or
                AuthorityOp.SpawnEnemy or AuthorityOp.WriteSave => true,
                _ => true   // 默认保守：未登记的操作先屏蔽，再逐项放行
            };
        }
        return true;        // 非本地玩家的一切逻辑由网络驱动
    }
}
```

- **默认拒绝（deny by default）** 是客人侧的核心安全策略：新发现的原生入口若未分类，先屏蔽；确认是纯表现后再放行。每个被屏蔽的入口登记到 `docs/recon/authority-gates.md`（类型、方法、操作类别、处理方式、验证用例）。
- 屏蔽方式优先 Harmony 前缀 `return false`；若目标方法返回值被调用方立即使用，改为在方法体内前缀改写参数/返回默认值，或改用后置覆盖；必要时用 transpiler（最后手段）。

### 3.4 快照采集与傀儡驱动（玩家）

- 房主 `HostCollectPlayers`：读取每个玩家（含克隆体）的 `Transform.position`、速度（若 `Rigidbody2D` 存在用 `linearVelocity/velocity`，否则由位置差分估算并滤波）、朝向、移动状态枚举、`Animator` 当前状态哈希/归一化时间、HP/体力（按 symbols.md 的字段/属性）、`lastProcessedInputSeq`。
- 客人 `PuppetView`：
  - 位置/速度：每帧用快照缓冲插值得到渲染时刻的位置并写入 Transform；禁用其物理推进，避免本地物理与快照打架。
  - 状态/动画：把 `state` 与 `animStateHash` 映射为 Animator 参数或 `Animator.Play(hash, 0, phase)`（推荐后者，简单且与相位一致）。若游戏使用自定义帧动画而非 Animator，则用同样的状态枚举找到对应动画帧设置。
  - 朝向：翻转 `SpriteRenderer.flipX` 或缩放。
  - 受击/无敌：由事件触发短时闪烁，不用快照驱动。
- 本地玩家的快照处理：不直接把位置写死，而是交给预测纠偏（3.5）。

### 3.5 本地移动预测与误差偏移纠偏

实现 `PredictionCorrector`（放 `Core`，纯逻辑可单测）：

```csharp
public sealed class PredictionCorrector {
    // 历史环：由 ClientSession 每帧在本地预测步骤后记录 (inputSeq, predictedPos)
    public void Record(ushort inputSeq, Vec2 predictedPos);
    // 收到快照时：找到 lastProcessedInputSeq 对应的预测位置，算误差并决定如何修正
    public Correction Decide(ushort ackedInputSeq, Vec2 authoritativePos, float hardSnapDistance);
    public Vec2 CurrentOffset(float dtSeconds, float halfLifeSeconds); // 指数衰减
    public void Reset(Vec2 authoritativePos);                          // 传送/死亡/切场景
}
```

- 误差语义与公式见 [02-architecture.md §7.3](../02-architecture.md)：`e = authoritativePos − predictedPosAt(ackedSeq)`；`|e| < 0.05` 忽略；`|e| ≥ hardSnapDistance` 硬纠正并清空历史；否则把 `e` 加入 `correctionOffset` 并让历史中更晚的预测位置同步平移，随后指数衰减。
- 应用方式：`PuppetView`/本地玩家渲染位置 = 本地预测位置 + `correctionOffset`。若角色由物理驱动，可把偏移作用到 Transform 的视觉子节点，或在纠偏量较大时短暂接管物理；具体方法以 symbols.md 中角色结构为准，记录到 `docs/recon/prediction-notes.md`。
- 预测默认只覆盖移动类动作（移动、跳跃、冲刺、滑铲、爬墙）。**不做预测**：攻击命中、投射物、受击、死亡、拾取、检查点、场景切换。瞬移是否纳入预测在 M5 末尾根据实测延迟决定（记为 Q-08）。
- 瞬移/传送/复活后：房主通过事件或快照中的 teleport 标记通知，客人调用 `Reset(authoritativePos)`，避免把瞬移当成巨大误差去平滑。

### 3.6 基础动作同步（M5 范围）

| 动作 | M5 做到什么程度 | 说明 |
|---|---|---|
| 移动/跳跃/冲刺/爬墙/滑铲 | 完整：输入注入 + 快照 + 预测 | 克隆体执行原生移动代码 |
| 普攻/斩击 | 表现同步 + 命中请求由房主结算 | 克隆体在房主侧执行原生攻击，事件广播命中/受击；客人本地先播放起手动作（不预测结果） |
| 投掷苦无 | 投射物实体由房主生成并同步（M6 完整） | M5 先保证投掷动作与冷却/体力表现一致 |
| 苦无瞬移 | 位置/标记状态由房主权威，事件触发表现 | 是否预测见 Q-08 |
| 受击/无敌帧/死亡 | 事件驱动表现；HP 进快照 | 客人不自判死亡 |
| 体力/弹药等资源 | 进玩家快照（通用 byte 字段） | 资源名与映射在 symbols.md 记录 |

### 3.7 调试 HUD 与遥测

- 玩家头顶可选的调试标签（F10）：`P0/Host`、`P1/Guest`、延迟、预测误差、纠偏次数（仅测试构建/配置开启）。
- F9 面板“Sync”页：`lastProcessedInputSeq`、最近一次误差 `e`（x,y,|e|）、硬纠正次数、平均/最大纠偏频率、快照间隔 p95、RTT、服务端/客户端 tick 偏差。
- 日志限频输出纠偏事件摘要（每秒最多一条），便于离线分析。

## 4. 测试用例（G5 必须通过）

测试房间跑法：A 建房（跳过 M2 大厅的调试入口允许直接按“调试开局”），B 加入；两人同屏活动 30 分钟。

| 编号 | 场景 | 预期 |
|---|---|---|
| S-01 | 克隆体检 | 3.1 表格所有适用项通过；房主看到两个角色且相机只跟随自己 |
| S-02 | 输入隔离 | B 按方向/跳跃，只有 B 的角色在 A 机器上移动；A 的本机输入不影响 B 的角色 |
| S-03 | 移动一致性 | 双人分别跑、跳、二段跳、冲刺、滑铲、爬墙；双方屏幕上的位置/朝向/移动状态一致（±0.25 单位内，肉眼无明显差异） |
| S-04 | 预测响应 | 在 80 ms 延迟下，B 的本地移动/跳跃无感知延迟；在 150 ms 延迟下仍可操作 |
| S-05 | 纠偏质量 | 正常游玩 10 分钟：硬纠正 ≤ 1 次/分钟；平滑纠偏不产生明显拉扯（录屏人工评审）；误差统计 p95 ≤ 0.25 单位 |
| S-06 | 丢包 | 3%/5% 丢包下移动仍连续；输入确认持续前进；170 ms 延迟不导致角色“橡皮筋” |
| S-07 | 基础动作 | 攻击、投掷、瞬移的动作与冷却表现一致，无重复触发；命中/受击只由房主结算一次 |
| S-08 | 边界 | 撞墙、掉坑/坠落死亡（若测试房间有）、暂停菜单、Alt-Tab、手柄与键盘各一组 | 
| S-09 | 稳定性 | 30 分钟双人游玩无异常日志、无内存持续增长、无明显帧率下降（< 3%） |
| S-10 | 单机回归 | `NetRole=Offline` 时 10 分钟正常游戏无差异 | 

**录屏要求**：S-03/S-05 需要两台机器的同屏录屏（或分屏合成），用于人工评估同步与纠偏平滑度。

## 5. 验收检查单（G5）

- [ ] S-01 至 S-10 全部通过；记录到 `docs/test-reports/M5-*.md`，附关键日志与录屏路径。
- [ ] `docs/recon/clone-checklist.md`、`authority-gates.md`、`prediction-notes.md` 已更新为最新真实符号与方案。
- [ ] `UnityGameAdapter` 实现 `IGameAdapter` 的玩家部分，`Core` 无游戏引用；`StubGameAdapter` 仍可用于回归。
- [ ] 预测纠偏逻辑在 `Core` 有单元测试（阈值、硬纠正、衰减、Reset）。
- [ ] 客人侧权威门为“默认拒绝”，所有放行的操作都有登记与理由。
- [ ] 手柄与键鼠都能正常采样/注入；输入设备切换不产生重复输入。
- [ ] 04 文档：R02、R07 状态更新；回答 Q-08（瞬移是否预测）；若 E1/E2 的备用方案被采用，已记录残余风险。
- [ ] 若预测手感或同步达不到 S-04/S-05：在 04 文档记录，评估“关闭预测仅保留纠偏”或“整角色预测”的替代方案，由评审决定是否进入 M6。

## 6. 常见问题

| 现象 | 可能原因 | 处置 |
|---|---|---|
| 克隆体动了但主角也动 | 注入补丁按全局而非实例短路 | 用 `NetworkIdentityTag`/代理注册表按实例判断 |
| 克隆体不动 | 原生 Update 在输入写入前执行 / 输入沿被吞 / 被权威门误屏蔽 | 调整脚本执行顺序；检查按钮沿生成；打印 authority-gates 命中日志 |
| 客人看到自己位置“回弹” | 快照直接覆盖本地位置 / 纠偏阈值过小 | 本地玩家不直接应用快照位置；放大忽略阈值；检查 ackedSeq 匹配是否错位 |
| 动画滑步或卡帧 | 傀儡只插值位置未驱动动画 / Animator 参数映射错误 | 用 `Animator.Play(hash, 0, phase)` 或补参数映射；逐动作录屏核对 |
| 客人本地敌人也在打我 | 权威门遗漏敌人 AI/伤害入口 | 查 `authority-gates.md` 是否覆盖；对未分类入口默认屏蔽 |
| 手柄输入采样为 0 | 采样点用了键盘专用 API / Input System 未启用对应设备 | 按实际输入系统采样；记录到 symbols.md |
| 只有房主机上角色动画正常 | 克隆体缺少初始化调用 | 优先调用游戏原生生成入口；按 clone-checklist 补初始化 |
| 纠偏时角色瞬移 | 硬纠正阈值太低 / 瞬移未走 Reset | 调高 `HardSnapDistance`；传送事件调用 `Reset` |
