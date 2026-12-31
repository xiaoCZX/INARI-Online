# 01 · 调研与可行性分析

> 版本 0.1 · 2026-12-28 · 适用于 INARI: The Seven Daughters（《稻荷之刃：七皇女》）

## 1. 结论摘要

**结论：有条件可行（Conditionally Feasible）。** 建议立项，但以 M0 侦察门禁（G0）和 M3 隧道原型门禁（G3）为两个硬性检查点，并采用“2 人合作、主机权威、Steam 大厅 + Steam P2P 承载 LiteNetLib 隧道”的收敛范围。

| 维度 | 判断 | 说明 |
|---|---|---|
| 加载器注入 | 可行，待确认后端 | Mono 用 BepInEx 5 稳定版；IL2CPP 只能用 BepInEx 6（仍为 pre-release），工作量与风险显著上升 |
| Steam 大厅 / 邀请 / 好友加入 | 可行，成熟 | `ISteamMatchmaking` 官方 API，覆盖创建、搜索、加入、邀请、富状态 |
| Steam 中继 + LiteNetLib | 可行，需专门适配 | 不能直接叠加；用本地回环 UDP 隧道把 LiteNetLib 数据报桥接到 `ISteamNetworkingSockets`，有 BannerlordCoop 先例 |
| 游戏世界同步 | 最大风险与最大工作量 | 游戏是纯单机（Steam 商店仅标注 Single-player），敌人、Boss、场景、存档都没有为联机设计，需要逐一“接管或屏蔽” |
| 动作手感 | 需要本地预测 | 一击即死 + 高速位移，若客人的输入要等一个 RTT 才生效，体验不可接受 |
| 语音 | 可行 | Steam Voice 只负责采集/压缩/解码，传输必须自己做；可走同一条 Steam P2P 连接 |
| 2 人合作试玩版范围 | **推荐** | 约 70–95 人日，可交付可玩版本 |
| 4 人全流程 / 正式版全内容 | 可行但显著更大 | 实体数量、带宽、关卡特例、版本跟进都会放大；建议 v1 验证后再扩 |

**为什么不是“直接可行”**：用户设想的“Steam 负责大厅和 P2P 信令/中继，LiteNetLib 负责 UDP 数据传输”在逻辑上成立，但在 Steamworks 的 API 现实里，中继数据面走的是 Steam 自己的连接抽象，不给你一个可用的远端 UDP 地址。若坚持用 LiteNetLib 作为端到端协议，就必须自己写桥接层；否则就得放弃 LiteNetLib，直接用 `ISteamNetworkingSockets` 收发消息。两者都能到终点，本文推荐前者，并把后者列为 G3 的备选。

---

## 2. 调研对象与事实基线

### 2.1 游戏事实（已核实）

通过 Steam 官方 `https://store.steampowered.com/api/appdetails` 于 2026-12-28 查询：

| 项目 | 正式条目 | Playtest 条目 |
|---|---|---|
| 名称 | INARI: The Seven Daughters | INARI: The Seven Daughters Playtest |
| App ID | `3910680` | `5573140` |
| 开发商 / 发行商 | 1HP STUDIO / Devolver Digital | 1HP STUDIO / （未列） |
| 类型 | Action / Adventure / Indie | 同左 |
| 分类 | **Single-player**、完整手柄支持、DualShock、家庭共享 | **Single-player**、完整手柄支持、DualShock |
| 平台 | 仅 Windows | 仅 Windows |
| 发售 | 即将推出（TBA） | 2026-12-03 已上线 |
| 语言 | 韩、英、法、德、日、俄、简中、繁中、波兰、葡巴、西拉 | — |

> 注：用户写作“稻禾之刃”，社区与媒体常见译名为《稻荷之刃：七皇女》《稻荷：七公主》或《INARI：七皇女》，本文档统一写作《稻荷之刃：七皇女》。“七皇女”即七位皇女，分别是各关卡（或各领地）的 Boss，玩法为苦无投掷 + 瞬移 + 斩击的高速 2D 像素动作平台跳跃，硬核模式一击即死，故事模式有“魂片回收”机制。公开报道称试玩版包含 3 个 Boss、约 1 小时内容（以实际版本为准）。

**关键含义**：

1. **没有任何官方联机代码可复用**，商店分类只有 Single-player；Steam 层和同步层都要从零建设。
2. **App ID 有两个**：模组默认读取当前运行进程的 AppID（`SteamUtils.GetAppID()`），开发/测试期通常是 `5573140`，正式版发售后再验证 `3910680`。写死 AppID 会导致大厅在另一个条目下不可见。
3. 游戏尚未正式发售、更新频繁；模组必须做**游戏版本门禁**，并且预期“每次游戏更新都可能需要适配”。

### 2.2 信息可信度说明

- App ID、分类、语言、发行日期：来自 Steam 官方商店接口，可信度高。
- 玩法细节（3 个 Boss、魂片机制等）：来自游戏媒体与社区报道，仅用于判断同步需求，不作为接口依据。
- 引擎判断：社区资料与安卓移植包默认包名间接指向 Unity；**Unity 版本、Mono/IL2CPP、Steamworks SDK 版本必须以 M0 实地检查为准**。

---

## 3. 技术选型调研

### 3.1 模组加载器：BepInEx 5 还是 6

| 项 | BepInEx 5 | BepInEx 6（BE） |
|---|---|---|
| 稳定状态 | 稳定，最新 `5.4.23.6`（2026-10-23） | 仍是 pre-release（GitHub 最新预发布 `6.0.0-pre.2`，持续 nightly） |
| Unity 后端 | 仅 Mono | Mono 与 IL2CPP |
| 适用场景 | `*_Data/Managed/Assembly-CSharp.dll` 存在 | `GameAssembly.dll` + `il2cpp_data` 存在 |
| 插件 API | `BaseUnityPlugin` + HarmonyX | 类似，但 IL2CPP 下类型经 Il2CppInterop 生成，反射/泛型/协程有差异 |
| 建议 | **Mono 游戏首选** | **仅 IL2CPP 时使用**，并预留额外 20–30% 适配时间 |

**结论**：M0 先判定后端。Mono → BepInEx 5.4.23.6；IL2CPP → BepInEx 6 最新可用 nightly（锁定具体构建号），并优先验证 Harmony 补丁、`MonoBehaviour` 克隆、协程/异步在 IL2CPP 下是否可用。

### 3.2 Steam C# 封装

| 项 | Facepunch.Steamworks | Steamworks.NET |
|---|---|---|
| 最新版本（查询日） | `2.5.2`（2026-04-23） | `2025.165.0`（2026-10-29） |
| 风格 | 地道的 C#：事件、`async`、封装好的 `SteamNetworkingSockets` / `Lobby` | 与 Valve C++ API 近乎 1:1，需手动 `RunCallbacks()` |
| 许可 | MIT（托管封装）；原生 `steam_api64.dll` 是 Valve 的 | MIT（托管封装）；原生库同样是 Valve 的 |
| 目标框架 | `netstandard2.1` / `net10.0` | `net48` / `netstandard2.1` |
| 优点 | 代码短、Unity 集成好、自带 Socket/Connection/Lobby 封装 | 文档可直接对照 Valve 官方文档，版本跟进快 |
| 风险 | SDK 较旧；与游戏自带封装并存时有两套运行时 | 需要大量样板代码；回调结构体手动处理 |

**建议（在 M0 定稿）**：

1. 优先**复用游戏已随包分发的封装**（看 `Managed/` 里是 `Facepunch.Steamworks.dll`、`Steamworks.NET.dll` 还是别的），避免同一进程出现两套 Steam 初始化与回调泵。
2. 若游戏自带的封装可用且包含 `ISteamNetworkingSockets`（v012 及以上）能力，直接引用它。
3. 若没有或版本过旧：Mono/较旧 Unity 选 Steamworks.NET；Unity 2021+ 的 IL2CPP 选 Facepunch 2.5.2。
4. 无论哪种，都在代码里用 `ISteamGateway` 接口隔离，切换封装的成本限制在一个适配器内。

**原生 DLL 风险（高）**：Windows 按模块名加载 `steam_api64.dll`，进程里通常只有一份。若游戏自带的原生库 SDK 较旧，缺少新版封装所调用的导出函数（如 `SteamAPI_SteamNetworkingSockets_SteamAPI_v012`），会在首次调用时抛 `EntryPointNotFoundException`。对策见 M0 实验 E4 与风险 R04，**不允许静默替换游戏目录里的 Valve DLL**。

### 3.3 传输库：LiteNetLib 版本

| 项 | LiteNetLib 1.3.5 | LiteNetLib 2.1.6 |
|---|---|---|
| 发布时间 | 较早，社区使用最广 | 2026-12-22 |
| 目标框架 | `netstandard2.0/2.1`、`net6/7/8` | `netstandard2.1`、`net8.0` |
| API 变化 | 经典 `NetManager`、`Start`、`PollEvents`、`NetPeer.Send(DeliveryMethod)` | 基类拆分为 `LiteNetManager`、原生 socket 优化、API 有调整 |
| 与 BepInEx 5（net472 插件）兼容 | 好 | 差（netstandard2.1 无法被 net472 引用） |
| 建议 | **默认锁定 1.3.5** | 仅当 M0 确认 Unity 2021+ 且能统一 netstandard2.1 时评估升级 |

**重要事实**：LiteNetLib 不提供公开的“自定义底层 socket/transport”注入点（1.x 的 `INetSocket` 思路在 2.x 源码中已不存在，收发直接建立在 `Socket` 上，见 `LiteNetManager.Socket.cs`）。因此不要计划“给 LiteNetLib 写一个 Steam 传输实现”或 fork；用本地回环 UDP 隧道，LiteNetLib 完全不用改。

LiteNetLib 能力与本项目匹配度：

- 投递语义齐全：`ReliableOrdered`、`ReliableUnordered`、`Sequenced`、`Unreliable`、`ReliableSequenced`，正好对应事件、分片基线、快照、输入。
- 1.x 支持 1–64 个独立通道，避免可靠事件阻塞快照。
- 内置协议握手（连接 key）、分片重组、RTT/丢包统计、模拟丢包与延迟（测试用）。
- 默认初始 MTU 为 1024 字节，可在连接上强制 `MtuOverride=1024` 并关闭 MTU 发现，保证每个数据报都能装进 Steam 的单个不可靠消息。

### 3.4 Steam 网络 API 对比

| API | 能做什么 | 为什么不用作本项目数据面 |
|---|---|---|
| `ISteamMatchmaking`（Lobby） | 创建/搜索/加入大厅、元数据、成员数据、邀请、聊天消息 | 只做会话与信令；官方明确大厅聊天带宽有限，不适合高频数据 |
| 旧版 `ISteamNetworking`（`SendP2PPacket` 等） | 基于 SteamID 的可靠/不可靠 P2P 包，可中继 | 面向包的老接口，无连接状态机、无通道/泳道；仍然不是原始 UDP，喂不给 LiteNetLib |
| `ISteamNetworkingMessages` | 面向消息的 P2P，自动 NAT/中继，按频道收发 | 会话型，无连接生命周期；仍无法桥接 LiteNetLib 的原始 UDP 负载 |
| **`ISteamNetworkingSockets`（SNS）** | 面向连接的 P2P：`CreateListenSocketP2P` / `ConnectP2P`，自动 ICE 打洞 + SDR 中继；消息可靠性/泳道/连接统计/回调齐全 | **选它做隧道外层**。它的每条消息保持边界，正好一对一承载 LiteNetLib 的一个 UDP 数据报 |
| 自建直连（大厅交换公网 IP:端口 + LiteNetLib 直连） | LAN 或端口可达时延迟最低 | Steam 不提供可靠的公网端点发现；对称 NAT/CGNAT 下打洞失败且没有中继，不能作为默认路径 |

**`ISteamNetworkingSockets` 关键行为**（Valve 文档与 SDK 头文件）：

- `CreateListenSocketP2P(0, ...)` 建监听；客户端用房主 SteamID 调 `ConnectP2P(identity, 0, ...)`。连接会经过 Valve 网络，优先尝试点对点直连，失败时由 Steam Datagram Relay（SDR）中继。
- `SendMessageToConnection` 的 `k_nSteamNetworkingSend_Unreliable` 不保证到达且不做分片；可靠消息单条上限 512 KB 并在内部自动分片。因此**隧道只把 LiteNetLib 的完整数据报作为“不可靠消息”发送**，可靠性交给 LiteNetLib，避免双层重传与队头阻塞。
- 建议标志：`Unreliable | NoNagle | NoDelay`（头文件中的 `k_nSteamNetworkingSend_UnreliableNoDelay`）。`NoDelay` 会在连接尚未完全建立或队列积压超过约 200 ms 时直接丢弃，这对实时数据报是正确的取舍，LiteNetLib 会负责重发需要可靠的数据。
- 连接状态通过 `SteamNetConnectionStatusChangedCallback_t` 回调；连接质量用 `GetConnectionRealTimeStatus` 查询（含是否走中继）。

### 3.5 语音：Steam Voice 不是“聊天室”

Valve 的 Steam Voice 文档写得很清楚：`StartVoiceRecording` → 每帧 `GetAvailableVoice` → `GetVoice` 拿到压缩数据；**语音数据怎么发给别人，API 不管，要自己用网络库发**；接收方 `DecompressVoice` 还原为单声道 16 位 PCM。也就是说：

- 采集、Opus 编码、解码由 Steam 客户端完成，省掉自己集成编解码器。
- 传输可复用已建立的 SNS 连接（独立泳道），由房主转发给其他客人，不需要额外连接。
- 需要自己做：按压缩帧发送、抖动缓冲、丢帧隐藏、播放（`OnAudioFilterRead` 环形缓冲）、按键说话/静音/音量。

---

## 4. 逐项可行性评估

| # | 能力 | 评级 | 依据 | 主要不确定性 | 验证门禁 |
|---|---|---|---|---|---|
| F1 | BepInEx 注入并加载插件 | 高 | 框架成熟；游戏为 Unity | Mono/IL2CPP 未知；IL2CPP 工具链较脆弱 | G0 |
| F2 | Steam 大厅创建/搜索/加入/邀请 | 高 | 官方 API 完整，最多 250 人，元数据 255 字节键 / 8 KB 值 | 游戏自带 Steam 初始化与回调是否冲突 | G0/E4、G2 |
| F3 | SNS 监听/连接/中继 | 高 | 官方 API，Playtest 也是 Steam 应用；同 AppID 即可互通 | 游戏自带 `steam_api64.dll` 版本是否够新 | G0/E4、G3 |
| F4 | LiteNetLib 数据报经 Steam 隧道 | 中高 | BannerlordCoop 已实现同类方案；回环 UDP 可靠；MTU 1024 足够小 | 额外一跳回环与 SNS 开销；宿主/客户端端口映射细节需自写 | G3 |
| F5 | 房主内模拟 + 快照同步 | 中 | 架构通用；2–4 人、20 Hz 快照带宽很低 | 游戏更新循环、时间缩放、暂停、物理不一定是固定步长 | G4、G5 |
| F6 | 客人输入注入与克隆角色 | 中 | 常见模组手法（Harmony 注入输入源、实例化原生角色） | 输入读取方式、角色与相机/UI 强耦合、单例假设 | G0 实验 E1/E2、G5 |
| F7 | 敌人/Boss/机关/关卡流程同步 | 中低 | 可逐个“宿主管 AI、客人变傀儡” | 种类多、关卡特例多、瞬移/魂片/复活等机制耦合深 | G5、G6 |
| F8 | 客人本地预测与纠偏 | 中 | 复用原生移动代码 + 历史缓冲 | 若移动与攻击/物理耦合紧密，难以只预测移动 | G5 |
| F9 | 断线重连 | 中 | 同进程 Steam 成员身份 + 全量基线 | 重连时世界状态与本地表现重建 | G7 |
| F10 | Steam 语音 | 高 | API 完整，传输复用 SNS | 回环/抖动缓冲/Unity 音频线程细节 | G8 |
| F11 | 正式版全量适配 | 中 | 可复用框架 | 发售版本改动、七个 Boss 各自的特殊情况 | 发售后再评估 |

**综合评级**：2 人合作试玩版 = **中高可行**（有明确路径，工作量集中在 F6/F7）；4 人全流程 = **中等**；竞技 PvP = **不推荐**。

---

## 5. 关键发现与架构修正

### 5.1 “LiteNetLib 走 Steam 中继”需要一座桥

**问题**：`ISteamNetworkingSockets` 的连接不是 UDP 套接字，本地拿不到“远端 IP:端口”，也不能把任意 UDP 报文直接交给它。LiteNetLib 只认 `Socket`。

**方案：本地回环数据报泵（Loopback Datagram Pump）**

```
房主进程                                                   客人进程
┌──────────────────────────────┐                          ┌──────────────────────────────┐
│ 游戏/同步层                   │                          │ 游戏/同步层                   │
│   └ NetManager (LiteNetLib)  │                          │   └ NetManager (LiteNetLib)  │
│        ↕ 回环 UDP            │                          │        ↕ 回环 UDP            │
│ HostPump                     │   SNS 连接 (SDR/直连)     │ ClientPump                   │
│  ├ 每客人一个回环 socket ────┼──── 不可靠消息，泳道0 ────┼─→ 转发到 SNS                │
│  └ 收 SNS 消息 → 对应 socket │←── 不可靠消息，泳道0 ─────┼── 收 SNS → 发给 LiteNetLib  │
└──────────────────────────────┘                          └──────────────────────────────┘
```

- **对 LiteNetLib 零修改**：它以为自己在和 `127.0.0.1` 上的普通 UDP 对端通信，握手、可靠通道、分片、心跳全部照常工作。
- **每个客人一个回环源端口**：房主侧为每条 SNS 连接绑定独立的 `127.0.0.1:0` UDP socket 去连 LiteNetLib 的监听端口，这样 LiteNetLib 才能把不同客人识别成不同的 `NetPeer`。
- **数据报映射**：LiteNetLib 1.3.x 默认 MTU 1024，强制 `MtuOverride=1024`、关闭 MTU 发现，单个数据报必然小于 SNS 的单包上限；1:1 以 `UnreliableNoDelay` 发送。不能改成可靠消息，否则 SNS 的重传会叠加在 LiteNetLib 重传之下，还会造成跨客人的队头阻塞。
- **外层连接建立后再开闸**：SNS 连接处于 `Connecting/FindingRoute` 时发不可靠消息会被丢弃，所以先做可靠的应用层 `PUMP_HELLO / PUMP_WELCOME` 握手（校验大厅成员身份、会话 nonce、协议版本），收到 WELCOME 才让 LiteNetLib 发起连接。
- **先例**：BannerlordCoop Issue #1668 明确采用“localhost datagram pump + LiteNetLib 端到端 + SNS 不可靠消息 + 单机 `CreateSocketPair` 驱动测试”，并指出分离的 `/server` 进程需要用 GameServer 身份避免同账号冲突；**本项目房主就是玩家本人，用玩家自己的 Steam 身份即可，不需要 GameServer 登录**。
- **备选方案（G3 触发）**：若回环隧道在实测中出现无法接受的开销/稳定性问题，去掉 LiteNetLib，直接用 SNS 消息实现同一套协议与通道语义。上层协议、同步模型、游戏适配全部不变，只替换 `ITransport` 实现。

**被否决的方案**：

- *大厅交换 IP + LiteNetLib 裸 UDP*：Steam 不提供稳定的公网端点发现，无中继，NAT 失败率高。
- *Fork LiteNetLib 换 socket*：升级与维护成本高，收益与回环泵相同。
- *把可靠事件也走可靠 SNS 消息*：双层可靠 + 队头阻塞。

### 5.2 真正的难点在游戏侧，不在网络侧

网络层（M1–M4、M8）约占总工作量的 40%，且路径清晰；**游戏适配（M5–M7）占 60% 且不确定性高**。原因：

- 纯单机代码默认“只有一个玩家”“相机跟随主角”“场景里的敌人自己跑 AI”“暂停就是 `Time.timeScale=0`”“切场景就是 `SceneManager.LoadScene`”。
- 采用“**宿主机跑真逻辑，客人机跑表现**”可以最大化复用原生代码：
  - 房主：自己的角色是原生主角；为每个客人实例化一个原生角色克隆，用 Harmony 把克隆的输入源替换成客人网络输入。攻击、受击、伤害、Boss 判定仍由原游戏代码执行。
  - 客人：自己的本地角色保留相机与控制，只预测**移动**；其他玩家、敌人、Boss 都是“傀儡”，关闭其 AI/物理/碰撞判定，只按房主快照驱动 Transform 与 Animator。
  - 客人本地的刷怪器、拾取、机关、伤害判定必须被屏蔽，否则会出现“客户端自己打死怪”“重复触发检查点”等问题。
- 因此 **M0 必须先用实验证明克隆与输入注入可行**，再承诺完整排期。

### 5.3 同步模型：状态复制，不是帧同步/确定性锁步

- Unity 的物理与浮点运算不保证跨机器确定性；一击即死的判定误差不可接受。
- 采用**主机权威状态复制**：房主是唯一模拟者；客人发送输入；房主回发快照与事件；客人做表现插值。不存在“所有人算同一份结果”的锁步要求。
- 客人自己的移动做**客户端预测 + 服务器纠偏**：本地立刻响应，收到含 `lastProcessedInput` 的快照后回滚到该时刻重放未确认输入，残差平滑修正。攻击、受击、死亡、道具拾取不做预测，等房主事件（这些不是躲避操作的关键路径）。
- 若 M5 证明移动与攻击/物理无法拆分，则降级为“整角色预测 + 硬纠偏”，或退一步接受未预测攻击的延迟；用实测手感决定，不提前过度设计。

### 5.4 玩法与体验约束

- **一击即死**使延迟极其敏感：同区域直连目标 RTT p95 ≤ 120 ms；中继或跨区域目标 RTT ≤ 250 ms 时仍应可通关（靠预测）。
- **合作规则需要在 M7 前定稿**：共享检查点、个人死亡后观战/下一个检查点复活、全灭重开、Boss 战中是否允许中途复活、暂停是否冻结世界、过场跳过规则。这些是设计决策，不是纯技术问题，先给默认值再试玩调优。
- **不做 PvP**：房主零延迟、客人有延迟，一击即死的对抗没有公平可言。

### 5.5 Steam 语音需要自建传输

Steam Voice 只做采集与编解码（Opus，PCM 输出 11025–48000 Hz 单声道）。传输复用每条客人–房主的 SNS 连接：泳道 0 走 LiteNetLib 隧道，泳道 1 走语音帧；客人发房主、房主转发给其他客人。详见架构文档 §11 与 M8 SOP。

### 5.6 分发与合规

- **不要分发**游戏 DLL、反编译代码、美术/音频资源，或 Valve 的 `steam_api64.dll`。模组包只包含自己的程序集和 MIT 许可的托管依赖；原生 Steam 库使用玩家游戏目录中已有的那一份。
- 模组要求玩家通过 Steam 启动并拥有游戏；不绕过任何所有权校验、DRM 或 Playtest 准入。
- 修改内存中的单机游戏用于联机属于社区模组常见做法，但游戏尚在 Playtest，需关注官方条款与社区态度；建议发布前阅读最终用户协议，保留更名为“非官方合作模组”的声明。
- 注意隐私：中继模式下对端看不到你的公网 IP；若 Steam 协商为直连，对端可能获知 IP（与任何 P2P 游戏相同），应在说明中告知。

---

## 6. 主要风险（摘要，完整见 04）

| ID | 风险 | 概率 | 影响 | 应对 |
|---|---|---|---|---|
| R01 | 游戏使用 IL2CPP，BepInEx 6 工具链不稳定 | 中 | 高 | G0 判定；预留 20–30% 适配时间；只在 Mono 下承诺原排期 |
| R02 | 角色控制器与相机/动画/单例耦合，无法单独克隆或注入输入 | 中 | 高 | M0 实验 E1/E2；失败则重新评估范围（可能只能做非对称玩法）或止损 |
| R03 | 隧道回环泵延迟/吞吐/稳定性不达标 | 低中 | 高 | M3 先做原型与基准；G3 备选：直接使用 SNS 消息替代 LiteNetLib |
| R04 | 游戏自带 `steam_api64.dll` 版本过旧，与所选封装不匹配 | 中 | 高 | M0/E4 验证导出函数；复用游戏封装或选匹配 SDK 的封装；禁止静默替换 DLL |
| R05 | 游戏更新导致 Harmony 补丁失效 | 高（长期） | 中 | 版本哈希门禁、快速回归清单、Playtest/正式版双分支支持 |
| R06 | 关卡/Boss 特例多，同步遗漏导致卡关或软锁 | 高 | 中 | 按关卡建同步清单；自动化冒烟 + 每个 Boss 的双人验收 |
| R07 | 一击即死 + 高延迟导致体验差 | 中 | 高 | 移动预测、纠偏、区域延迟提示、拒绝过高延迟加入或给出警告 |
| R08 | 大厅房主异常退出后 Steam 自动转移所有权，遗留“僵尸大厅” | 中 | 低中 | 大厅数据固化 `host` 与 `nonce`；检测 owner 变化即退出；不实现房主迁移 |
| R09 | 语音/游戏数据争抢带宽或主线程卡顿 | 低 | 中 | 独立泳道、码率上限、环形缓冲、性能预算与压测 |

---

## 7. 工作量估算与决策门

### 7.1 估算（2 人合作、试玩版 3 Boss 范围）

| 批次 | 内容 | 人日（低–高） |
|---|---|---|
| M0 | 侦察与门禁 | 4–5 |
| M1 | 工程骨架 | 3–4 |
| M2 | Steam 大厅 | 6–8 |
| M3 | 隧道传输 | 8–10 |
| M4 | 协议与网络核心 | 6–8 |
| M5 | 角色与输入同步 | 10–15 |
| M6 | 世界与战斗同步 | 12–18 |
| M7 | 流程、重生、重连 | 7–10 |
| M8 | 语音与社交 | 5–7 |
| M9 | 加固与发布 | 8–10 |
| **合计** | | **69–95 人日** |

- 1 名熟悉 Unity 模组、网络与 Steamworks 的开发者：约 14–19 周。
- 2 人（1 人偏网络/Steam，1 人偏游戏适配/UI）：约 11–13 周，M3 与 M2、M8 可部分并行。
- 不含：美术资源、多语言翻译、专属大厅场景制作、反作弊、专用服务器。
- 4 人全流程正式版：粗估 150–220 人日（风险与关卡特例非线性增长）。

### 7.2 三个 Go/No-Go 门禁

| 门禁 | 时点 | 通过条件 | 不通过怎么办 |
|---|---|---|---|
| **G0** | M0 结束 | 插件可加载；确认 Mono/IL2CPP 与 Steam 封装策略；SNS 可访问；实验 E1（克隆角色）与 E2（注入输入）至少各有一条可行路径 | 缩小范围或止损；IL2CPP 方案重估工期；若无法控制角色，项目终止 |
| **G3** | M3 结束 | 直连与强制中继两种路径下，LiteNetLib 可靠/不可靠数据报均正常；额外延迟、CPU、丢包在预算内 | 切换到“直接 SNS 消息 + 同一套上层协议”，砍掉 LiteNetLib，其余计划不变 |
| **G5** | M5 结束 | 双人测试房间内跑、跳、冲刺、攻击、瞬移表现一致；30 分钟无不同步；本地移动预测手感可接受 | 退回“无预测”评估；若仍不可接受，则砍玩法范围或止损 |

---

## 8. 参考资料

**游戏信息**
- Steam 官方商店接口：`https://store.steampowered.com/api/appdetails?appids=3910680&cc=us&l=english`（2026-12-28 查询）
- Steam 官方商店接口（Playtest）：`https://store.steampowered.com/api/appdetails?appids=5573140&cc=us&l=english`
- SteamDB App 页面（仅作 App ID 交叉核对，未抓取）：https://steamdb.info/app/3910680/
- 4Gamer：INARI 公开测试报道（2026-12-04）：https://www.4gamer.net/games/973/G097380/20261204023/
- IndieGame.com：Devolver Direct 2026 公布报道：https://indiegame.com/en/archives/41912
- Game Chosun：1HP Studio 与 Devolver Digital 签约报道：https://www.gamechosun.co.kr/webzine/article/view.php?no=228544

**模组与框架**
- BepInEx GitHub：https://github.com/BepInEx/BepInEx
- BepInEx 安装文档：https://docs.bepinex.dev/articles/user_guide/installation/index.html
- BepInEx 5.4.23.6 与 6.0.0-pre.2 发布信息（GitHub Releases API）
- LiteNetLib GitHub：https://github.com/RevenantX/LiteNetLib
- LiteNetLib NuGet 版本：https://www.nuget.org/packages/LiteNetLib
- Facepunch.Steamworks GitHub：https://github.com/Facepunch/Facepunch.Steamworks
- Steamworks.NET GitHub：https://github.com/rlabrecque/Steamworks.NET

**Steamworks 官方文档**
- Steam 大厅：https://partner.steamgames.com/doc/features/multiplayer/lobbies
- `ISteamMatchmaking`：https://partner.steamgames.com/doc/api/ISteamMatchmaking
- `ISteamNetworkingSockets`：https://partner.steamgames.com/doc/api/ISteamNetworkingSockets
- Steam Datagram Relay：https://partner.steamgames.com/doc/features/multiplayer/steamdatagramrelay
- Steam Voice：https://partner.steamgames.com/doc/features/voice
- `ISteamUser`（语音接口）：https://partner.steamgames.com/doc/api/ISteamUser
- `steamnetworkingtypes.h`（发送标志、消息大小上限）：https://github.com/ValveSoftware/GameNetworkingSockets/blob/master/include/steam/steamnetworkingtypes.h
- GameNetworkingSockets P2P 说明：https://github.com/ValveSoftware/GameNetworkingSockets/blob/master/README_P2P.md

**社区先例**
- BannerlordCoop Issue #1668 “Steam P2P transport tunnel”：https://github.com/Bannerlord-Coop-Team/BannerlordCoop/issues/1668
- steamworks-tunnel（大厅作为会合点 + SNS P2P 示例）：https://github.com/bedasrv/steamworks-tunnel
- Edgegap：面向游戏开发者的 Steam Relay (SDR) 用途与限制：https://edgegap.com/zh/blog/steam-relay-sdr
