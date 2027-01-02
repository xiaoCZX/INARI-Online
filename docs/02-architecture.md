# 02 · 总体架构与详细设计

> 版本 0.1 · 2026-12-28 · 配套文档：[01-feasibility.md](01-feasibility.md)、[03-implementation-plan.md](03-implementation-plan.md)

## 1. 目标与非目标

### 1.1 目标

- 为《INARI: The Seven Daughters》提供 1 房主 + 1–3 客人的**合作闯关**联机，v1 以 2 人验收、架构上限 4 人。
- Steam 大厅负责会合、邀请、成员管理；Steam P2P（SNS）负责打洞与中继；LiteNetLib 端到端负责游戏数据报的可靠/不可靠传输。
- 房主是唯一模拟权威；客人只发送输入；提供本地移动预测、实体插值、可靠事件、断线重连。
- 玩家无需端口映射，无需额外服务器；支持 Steam 好友邀请与 Steam Voice 语音。

### 1.2 非目标（v1）

- PvP、专用服务器、观战系统、公开匹配评分、跨平台、反作弊、云存档同步。
- 对游戏本体的任何永久修改（不写回游戏文件；仅运行时补丁）。

### 1.3 设计原则

1. **宿主机跑真逻辑，客人机跑表现**：最大化复用原生游戏代码，减少“重写一份游戏”的诱惑。
2. **主机权威、输入单一来源**：客人不产生权威状态；所有伤害、死亡、生成、拾取由房主裁决。
3. **传输可替换**：`ITransport` 之下可以是回环隧道或直连 SNS；`IDatagramLink` 之下可以是真实 SNS 或测试用模拟链路。
4. **协议显式、带版本**：消息 ID、字段布局、版本号写入文档与黄金样例测试；不依赖反射序列化。
5. **先门禁后投入**：每个批次有可量化的验收标准；高风险项（M0、M3、M5）先做最小实验。
6. **故障可解释**：所有断线、拒绝、超时都有明确原因码并显示给玩家；日志结构化、可导出。

---

## 2. 系统拓扑与数据流

```
                         ┌───────────────────────────────┐
                         │        Steam Backend          │
                         │  Lobby / Matchmaking / SDR    │
                         └───────▲───────────────▲───────┘
              大厅 API / 邀请 / 会合信令 │               │ 大厅 API
                         ┌───────┴───────┐   ┌───┴──────────────────┐
                         │   房主进程     │   │      客人进程         │
                         │               │   │                      │
  ┌───────────────┐      │ ┌───────────┐ │   │ ┌──────────┐         │
  │ 房主本地玩家   │◄────►│ │ 游戏权威层 │ │   │ │ 游戏表现层│◄──────┐ │
  │ (原生角色)     │      │ │ HostSim   │ │   │ │ ClientView│      │ │
  └───────────────┘      │ └─────┬─────┘ │   │ └────▲─────┘      │ │
                         │       │快照/事件│   │      │快照/事件    │ │
                         │ ┌─────▼─────┐ │   │ ┌────┴─────┐      │ │
  客人克隆角色(权威) ◄────┼─┤ NetCore   │ │   │ │ NetCore  │      │ │
                         │ └─────┬─────┘ │   │ └────┬─────┘      │ │
                         │   LiteNetLib  │   │   LiteNetLib          │
                         │       ↕回环UDP │   │       ↕回环UDP        │
                         │  HostPump ◄───┼───┼──► ClientPump         │
                         └───────┬───────┘   └───────┬──────────────┘
                                 │  SNS 连接：承载 LNL 隧道数据报    │
                                 └───────────────────────────────────┘
```

**关键数据流**

| 方向 | 内容 | 承载 | 频率 |
|---|---|---|---|
| 客人 → 房主 | 输入帧（含最近 4 帧冗余） | LNL 通道 3，`Sequenced`（不可靠、旧包丢弃） | 每帧/60 Hz |
| 房主 → 客人 | 快照（玩家、附近实体、Boss 状态） | LNL 通道 2，`Sequenced` | 20 Hz |
| 房主 → 客人 | 事件（伤害、死亡、刷怪、机关、Boss 阶段） | LNL 通道 1，`ReliableOrdered` | 事件驱动 |
| 房主 → 客人 | 基线（全量世界状态分片） | LNL 通道 4，`ReliableOrdered` | 加入/重连/纠偏 |
| 任意 → 房主 → 其他客人 | 语音压缩帧 | LNL 通道 6，完整帧 `Sequenced`，分片 `ReliableUnordered` | 随 Steam Voice 采集输出 |
| 双向 | 大厅创建/搜索/加入/邀请/元数据 | Steam Lobby API | 低频，仅状态变化时 |

---

## 3. 模块划分与仓库结构

```
INARI-Online/
├─ docs/                          # 本套文档
├─ src/
│  ├─ InariOnline.Core/           # 纯 C#（netstandard2.0）：协议、会话状态机、快照调度、输入缓冲、时间同步、日志抽象
│  ├─ InariOnline.Transport/      # LiteNetLib 封装 + 回环泵（不依赖 UnityEngine）
│  ├─ InariOnline.Steam/          # ISteamGateway 及 Facepunch/Steamworks.NET 适配器、大厅服务、语音服务
│  ├─ InariOnline.Game/           # 游戏适配：Harmony 补丁、实体注册表、HostSim/ClientView、输入注入、UI
│  └─ InariOnline.Mod/            # BepInEx 插件入口、配置、生命周期、诊断面板
├─ tests/
│  ├─ InariOnline.Core.Tests/     # 编解码黄金样例、状态机、调度器
│  ├─ InariOnline.Transport.Tests/# 模拟链路、隧道、端口映射、丢包/延迟
│  └─ InariOnline.Bots/           # 无头机器人客户端，用于 M4 压测
├─ tools/                         # build.ps1 / deploy.ps1 / pack.ps1 / 网络模拟脚本
└─ docs/recon/                    # M0 侦察产物（符号表、实验结论；不提交反编译源码）
```

**依赖方向（禁止反向引用）**

```
Mod ──► Game ──► Core
 │        │
 │        ├──► Transport ──► Core
 │        └──► Steam ──────► Core
 └──► Steam / Transport
```

- `Core` 不引用 UnityEngine、LiteNetLib、Steamworks，可用普通单元测试覆盖。
- `Transport` 只暴露 `ITransport`、`IPeer`、`TransportStats`；不让上层看到 `NetPeer`。
- `Steam` 通过 `ISteamGateway` 隔离封装差异；大厅回调在 `LobbyService` 中转为纯 C# 事件。
- `Game` 是唯一允许写 Harmony 补丁的程序集；补丁只做转发，不写业务逻辑。

### 3.1 核心接口（示意）

```csharp
// Core
public interface ITransport {
    event Action<PlayerId> OnPeerConnected;
    event Action<PlayerId, DisconnectReason> OnPeerDisconnected;
    void StartHost(int maxPeers);
    void StartClient(PlayerId hostId);
    void Poll();                                  // 主线程每帧调用
    void Send(PlayerId peer, Channel channel, Delivery delivery, ReadOnlySpan<byte> payload);
    TransportStats GetStats(PlayerId peer);
}

public enum Channel : byte { Control = 0, Events = 1, Snapshots = 2, Input = 3, Baseline = 4 }
public enum Delivery : byte { Unreliable, Sequenced, ReliableOrdered, ReliableUnordered }
```

```csharp
// Steam
public interface ISteamGateway {
    bool IsReady { get; }
    SteamId LocalId { get; }
    void Pump();                                  // 等价于 RunCallbacks
    // 大厅
    Task<LobbyId> CreateLobbyAsync(LobbyVisibility visibility, int maxMembers);
    Task<JoinResult> JoinLobbyAsync(LobbyId id);
    void LeaveLobby(LobbyId id);
    Task<List<LobbyId>> SearchLobbiesAsync(LobbyFilter filter);
    string GetLobbyData(LobbyId id, string key);
    bool SetLobbyData(LobbyId id, string key, string value);
    // 邀请/富状态
    void OpenInviteDialog(LobbyId id);
    void SetRichPresence(string key, string value);
    event Action<LobbyId> InviteJoinRequested;    // GameLobbyJoinRequested_t
    // SNS P2P
    NetConn ConnectP2P(SteamId remote, int virtualPort);
    NetListenSocket CreateListenSocketP2P(int virtualPort);
    void AcceptConnection(NetConn conn);
    void CloseConnection(NetConn conn, int reason, string debug);
    SteamSendResult SendToConnection(NetConn conn, byte[] data, int length, SteamSendMode mode, int lane);
    int ReceiveFromConnection(NetConn conn, byte[] buffer, out int lane); // 返回 0 表示无消息
    event Action<NetConn, ConnectionStateInfo> ConnectionStateChanged;
    ConnectionQuality GetQuality(NetConn conn);
}
```

`ISteamGateway` 的具体实现由 M0/G0 决定（见 §15 D-06）；其余模块只依赖接口。

---

## 4. Steam 会合层

### 4.1 初始化与回调

1. 插件启动时检查 Steam 是否已由游戏初始化：
   - 若游戏已初始化且封装可复用，只注册自己的回调并随游戏已有的回调泵工作；不重复调用初始化，不调用关停。
   - 若游戏未初始化，插件以当前进程 AppID 初始化并负责每帧泵回调；退出时只关停自己初始化的情况。
2. `InitRelayNetworkAccess()`：初始化 SNS 中继网络访问；在创建大厅前轮询中继网络状态直到可用或超时（通常数秒内）。状态未就绪时允许创建大厅但标记 `io_join=0`，就绪后再放开。
3. AppID：默认 `SteamUtils.GetAppID()` 取运行时值；开发机脱离 Steam 启动时用 `steam_appid.txt`（`5573140` 或 `3910680`），**发行包不附带该文件**。
4. 每帧在固定位置调用一次 `ISteamGateway.Pump()`（由 `NetRunner.Update` 统一驱动，避免重复泵）。

### 4.2 大厅数据模式

键名统一加 `io_` 前缀，避免与其他模组或游戏自身键冲突。所有值用 ASCII。

| 键 | 设置者 | 示例 | 说明 |
|---|---|---|---|
| `io_proto` | 房主，创建时 | `23` | 网络协议主版本。不兼容的客户端直接过滤或拒绝 |
| `io_mod` | 房主 | `0.1.0` | wire 兼容标识（alpha-0.1.0 与 alpha-0.1.1 保持相同）；产品版本显示在 F9 |
| `io_game` | 房主 | `a1b2c3d4` | 游戏程序集构建哈希（M0 定义，取主程序集 MVID 或文件哈希前 8 位） |
| `io_mode` | 房主 | `coop` | 玩法模式；为未来扩展保留 |
| `io_state` | 房主 | `lobby` / `loading` / `playing` / `closed` | 会话阶段 |
| `io_join` | 房主 | `1` / `0` | 是否接受新成员；0 时同时 `SetLobbyJoinable(false)` |
| `io_max` | 房主 | `2` | 最大玩家数（含房主），2–4，和 Steam 大厅容量一致 |
| `io_host` | 房主 | `7656119...` | 当前已发布房主的 SteamID |
| `io_nonce` | 房主 | 16 位十六进制 | 本次会话随机数，隧道握手校验 |
| `io_epoch` | 房主 | `<SteamID>/<nonce>` | 最后写入的代次提交标记 |
| `io_pw` / `io_pw_salt` | 房主 | 校验值 / 16 位十六进制 | 密码校验值与大厅生命周期内固定的盐 |
| `io_handoff` | 原房主 | Base64 | 移交前后的代次、继任者、规则、密码及踢出名单 |
| `io_peer1` 至 `io_peer3` | 房主 | `<SteamID>/<nonce>` | 当前代次已通过会话校验的客人身份 |
| `io_scene` | 房主 | `Forest_01` | 当前场景标识（仅展示/加载参考，不作同步依据） |

成员数据包括 `io_slot`（0=房主，1–3=客人）、`io_ready`（`0/1`）、`io_load`（`0–100`）、`io_ver`（wire 兼容标识 `0.1.0`）和继任者确认 `io_handoff_ready`。产品版本为 alpha-0.1.1，普通战役仍与 alpha-0.1.0 双向互通。

大厅移交记录受 Steam 大厅元数据的长度限制。若无法完整保存记录，原房主保留房间并显示失败状态。

### 4.3 创建、搜索、加入

**创建（房主）**

1. 将请求人数规范化到 2–4，调用 `CreateLobby(Private, maxMembers)`。创建回调使用同一个人数写入并核验 `io_max`。
2. SNS 虚拟端口 0 与 LiteNetLib 回环监听就绪后，设置公开或好友可见并调用 `SetLobbyJoinable(true)`。
3. 设置富状态：`SetRichPresence("connect", "+connect_lobby <lobbyId>")`、`SetRichPresence("status", "INARI Online 大厅")`；打开 Steam 好友列表即可看到“加入游戏”。

**搜索（客人）**

1. `AddRequestLobbyListStringFilter("io_proto", ProtoVersion, EqualTo)`、`io_mode=coop`、`io_join=1`；**不按 `io_state` 过滤**，这样处于 `playing` 且安全态（允许迟到加入）的大厅也能出现，并在列表里标注“游戏中”；`AddRequestLobbyListFilterSlotsAvailable(1)`；`AddRequestLobbyListResultCountFilter(50)`；距离过滤先用 Worldwide，后续可加 Near。排序时 `lobby` 状态优先于 `playing`。
2. 回调返回后再次读取阶段和 `io_join`，展示仍可加入的公开房间。进入 Steam 大厅后，邀请、加入码和搜索条目统一重查入口。房主在隧道与会话准入两处复核。
3. 大厅阶段为 `lobby/1`，加载阶段为 `loading/0`。游戏中为 `playing`，入口随加载、BOSS 战和过场切换。回到大厅恢复 `lobby/1`。房主每秒核对 Steam 元数据并重试入口写入。

**加入（客人）**

1. 入口三种：大厅列表点击、好友邀请（`GameLobbyJoinRequested_t`）、启动参数 `+connect_lobby <id>`（游戏未运行时由 Steam 拉起）。
2. 去重：同一 `lobbyId` 的并发加入只保留一个。
3. `JoinLobby(id)` → `LobbyEnter_t` 成功 → 校验 `io_proto`/`io_game`/`io_mode` → 进入 `LobbyGuest`。alpha-0.1.1 保持 wire 兼容标识 `0.1.0`，Steam 列表与加入不以产品补丁版本筛选房间。
4. 客人核验 Steam owner、`io_host`、`io_nonce` 与 `io_epoch`，以及容量、加入状态和房间密码。未就绪时退出并显示失败原因。

### 4.4 邀请与“加入游戏”

- 大厅内界面按钮“邀请好友”：`ActivateGameOverlayInviteDialog(lobbyId)`（需要 Steam 覆盖层；覆盖层被禁用时退化为“复制大厅 ID”，提示通过好友聊天发送）。
- 处理 `GameLobbyJoinRequested_t`：若当前在大厅/游戏中，先离开当前会话再加入；若在加载中则排队到主菜单后处理。
- 处理命令行 `+connect_lobby`：插件在游戏主菜单就绪后自动触发加入流程。
- 关闭房间时先停止加入，再清除富状态并调用 `LeaveLobby`。从联机菜单离开的房主按 §4.6 移交。

### 4.5 会话状态机

```
房主： Idle → CreatingLobby → LobbyHost ──StartGame──► Loading ──AllLoaded──► InGame ──► PostGame
                                  │                       │                      │
                                  └──── Cancel/Error ◄────┴──── HostClosed ◄────┘
客人： Idle → Searching → JoiningLobby → LobbyGuest ──Accepted──► Connecting ──► Loading ──► InGame
                                   │            │                     │                       │
                                   └── Error ◄──┴── Rejected/Timeout ─┴── Disconnected ──► Reconnecting（限时）
```

会话阶段由 `HostSession` 和 `ClientSession` 管理。创建和 Steam 大厅加入各有 15 s 期限，会话加载期限为 60 s。隧道建连按 §5.3 分阶段计时。

### 4.6 房主移交

1. 原房主从当前已通过会话准入且仍在 Steam 大厅的客人中按 P1 → P2 → P3 选择继任者。原房主暂停接入并写入 `io_handoff`，通过 `HostMigrating` 和自己的 Steam 成员数据 `io_handoff_ready` 发布准备记录摘要。继任者以该次移交的 nonce 确认准备就绪。仍在大厅等待审批的成员也可核验原房主的摘要。
2. 原房主调用 `SetLobbyOwner` 并等待 Steam 确认。继任者取得所有权后启动 SNS 和 LiteNetLib 监听，核验并发布继承的容量、规则、密码和踢出名单。`io_epoch` 最后提交。
3. 客人核验 Steam owner、新旧代次和大厅元数据，清除旧回合状态，在新代次重新握手。当前密码校验值与本地凭据失配时，客人在原 Steam 大厅内重新输入密码。踢出名单随房间保留，待审批成员以新请求重新申请。
4. 原房主等客人确认已观察到新代次，最多等待 5 s 后离开。新房主在原房主离开或 5 s 宽限到期后按大厅阶段开放入口。入口写失败时，新房主可操作房间，后台继续修复入口。
5. 准备、提交和恢复分别有 8 s、12 s 和 6 s 的期限。继任者失败时尝试归还所有权。继任者消失后，Steam 指定的剩余 owner 可在原房主仍在场时归还所有权。原房主经核验后恢复旧代次和当前阶段。恢复失败时各端结束等待并提示，实际 owner 可关闭遗留入口。
6. 普通断线继续尝试重连。没有移交记录的强退由 Steam 确认后开始 15 s 等待，超时后客人回标题并退出大厅。

---

## 5. 传输层：LiteNetLib over Steam 隧道

### 5.1 组件

| 组件 | 职责 |
|---|---|
| `IDatagramLink` | 抽象“把本端的一个回环 UDP 数据报送给远端”的链路；生产实现为 `SnsDatagramLink`，测试实现为 `LoopbackLink` / `LossyLink` |
| `PumpHandshake` | SNS 连接建立后的可靠握手：`PumpHello` → `PumpWelcome/PumpReject`，校验大厅成员、nonce、版本，分配 `PlayerId` 与 `pumpToken` |
| `HostPump` | 监听 SNS 连接；为每个通过握手的客人创建独立回环 UDP socket；双向转发 |
| `ClientPump` | 连接房主 SNS；绑定一个回环 UDP socket 供本地 LiteNetLib 连接；双向转发 |
| `LiteNetTransport` | 包装 `NetManager`，实现 `ITransport`；把 LNL 投递语义映射为 `Channel`/`Delivery` |

### 5.2 端口与映射

所有回环端口均为 `127.0.0.1` 上的临时端口，由系统分配，不写死。

| 端 | 套接字 | 绑定 | 对端 | 用途 |
|---|---|---|---|---|
| 房主 | `lnlListen`（LiteNetLib 监听） | `127.0.0.1:0` → 实际端口 P | 各客人的 `perPeerSocket` | 接收 LNL 握手与数据 |
| 房主 | `perPeerSocket[i]`（每客人一个） | `127.0.0.1:0` | `127.0.0.1:P` | 代表客人 i 与 LNL 通信；源端口唯一，LNL 据此区分 `NetPeer` |
| 客人 | `pumpListen` | `127.0.0.1:0` → 实际端口 Q | 本地 LiteNetLib 客户端 | 接收 LNL 数据报并送往 SNS；把 SNS 收到的数据报发回 LNL 的源端点 |
| 客人 | `lnlClient`（LiteNetLib 内部 socket） | `127.0.0.1:0` | `127.0.0.1:Q` | 普通 LNL 客户端 |

**映射表**

- 房主以 SteamID、PlayerId、连接代次及 LiteNetLib `NetPeer` 对象绑定隧道。接受 LNL 请求时校验并记录该隧道的 token。
- 客人把 Pump 固定到本地 LiteNetLib 套接字绑定的回环端点。

### 5.3 外层 SNS 连接

- 房主在 `LobbyHost` 之前调用 `CreateListenSocketP2P(0, options)`；虚拟端口 0。
- 客人拿到房主 SteamID 后调用 `ConnectP2P(hostIdentity, 0, options)`。
- 连接状态回调：
  - `Connecting`（监听 socket 上）→ 房主调用 `AcceptConnection`（可延迟到大厅成员校验后，但 v1 先接受再在应用层 `PumpHello` 校验）。
  - `FindingRoute` / `Connecting` → UI 显示“正在与房主建立 P2P 连接…”，等待 ICE/中继协商。
  - `Connected` → 客人发送 `PumpHello`（可靠，泳道 0）。
  - `ClosedByPeer` / `ProblemDetectedLocally` → 清除追踪并调用 `CloseConnection` 释放句柄，触发上层断线流程。
- 客人 Pump 对 SNS 建连、Pump Hello 和收到 Welcome 后的 LNL/会话准入分别计时 12 s、5 s、12 s。收到 `JoinAccepted` 后结束建连计时。
- 发送数据报统一用 `Unreliable | NoNagle | NoDelay`（`UnreliableNoDelay`），泳道 0；握手用 `Reliable | NoNagle`，泳道 0。
- 连接质量：每秒取一次 `GetConnectionRealTimeStatus`，记录 RTT、丢包、是否中继（`relayed`）、远端 POP；显示在大厅 HUD 与诊断面板。

### 5.4 隧道握手

应用协议 v27 使用 Pump v3。`PumpHello` 布局为 `magic("IOP1") | type=0x01 | pumpVersion(u16) | lobbyId(u64) | sessionNonce(u64) | clientNonce(u64) | gameFingerprintTag(8 bytes) | modVersionLen(u8)+utf8 | proofLen(u8)+proof`。`modVersion` 在 v27 中是精确比较的 wire 兼容标识 `0.1.0`，不是 F9 显示的产品版本；alpha-0.1.0 与 alpha-0.1.1 因此能双向进行普通战役握手。密码校验值长度为 0 或 8 字节。

`PumpWelcome`：`magic | type=0x02 | playerId(u8) | pumpToken(16 bytes) | hostTick(u32)`。
`PumpReject`：`magic | type=0x03 | reasonCode(u8) | messageLen(u16)+utf8`。

房主校验顺序：

1. 远端 SteamID 是当前大厅成员且不是房主本人；大厅 ID、`io_nonce` 与本地会话一致。
2. `pumpVersion == PumpProtocolVersion`，`gameBuild` 与大厅 `io_game` 一致。
3. 校验密码、当前审批与容量。一次申请的所有轮询和 `JoinRequest` 使用同一 `clientNonce`。申请有效期为 10 秒，结果可重复查询。成功加入后才解除踢出限制。
4. 预留 `PlayerId`，生成 16 字节 `pumpToken` 并建立回环隧道。房主收到 `JoinRequest` 时再次校验该 SteamID 的成员身份、当前审批与密码。
5. 拒绝或踢出时关闭 SNS 与 LNL，客户端按 `PumpReject` 或 SNS 应用关闭原因显示结果。审批拒绝、过期、取消、申请者离开分别使用 10、14、15、16，待审批使用 9。

客人收到 `PumpWelcome` 后才启动 LiteNetLib 客户端：

```csharp
// 示意：客人侧启动顺序
var listenPort = clientPump.ListenPort;                   // 回环端口 Q
netManager.Start();                                       // 绑定 127.0.0.1:0
netManager.Connect("127.0.0.1", listenPort, pumpTokenHex); // key 用于房主 LNL 层校验
```

房主在 `OnConnectionRequest` 中通过请求来源端点找到 `PeerTunnel`，调用 `request.AcceptIfKey(pumpTokenHex)`；找不到映射或 key 不符则 `Reject`。

### 5.5 数据报转发规则

- 转发 `1 ≤ length ≤ 1500` 字节的数据报。SNS 在分配和复制前检查上限，LNL 的 MTU 固定为 1024。
- 房主每个 SNS 连接的消息只允许通过其对应的 `perPeerSocket` 写入 LNL，绝不混用 socket。
- 最多同时保留 8 条等待 Hello 的链接，每条限 5 秒和 6000 字节。Welcome 后预留槽位最多 12 秒，加入前的字节预算为 96000。
- SNS 发送返回非 `OK`（如 `LimitExceeded`、`Ignored`）时仅计数丢弃；LNL 会对可靠包重传。
- SNS 或 LiteNetLib 任一侧关闭时，先撤销该连接映射与会话状态并关闭两侧，再释放槽位。旧 `NetPeer` 的包和回调不影响后续同槽位玩家。

### 5.6 LiteNetLib 配置

| 配置 | 值 | 理由 |
|---|---|---|
| `IPv6Enabled` | `false` | 只走 IPv4 回环 |
| `MtuOverride` | `1024` | 与 1.3.x 初始 MTU 一致，确保单数据报可装入 SNS 不可靠消息；禁止 MTU 发现 |
| `MtuDiscovery` | `false` | 路径 MTU 由外层负责 |
| `ChannelsCount` | `5` | 控制、事件、快照、输入、基线 |
| `UpdateTime` / `PingInterval` / `DisconnectTimeout` | `15 ms` / `1000 ms` / `5000 ms` | 默认值；断线由外层 SNS 回调先行通知 |
| `SimulatePacketLoss` / `SimulateLatency` | 仅测试构建开启 | 通过网络模拟配置注入 |
| `AutoRecycle` | `false` | 手动管理读取器生命周期，避免误用 |
| 连接 key | `pumpToken` 十六进制 | 防止本机其他进程向回环端口注入 LNL 握手 |
| `NatPunchModule` | 不使用 | 外层已负责 NAT |

`LiteNetTransport` 的 `Channel`→LNL 通道映射与 `Delivery`→`DeliveryMethod` 映射：

| Channel | LNL 通道号 | Delivery | DeliveryMethod |
|---|---|---|---|
| Control | 0 | ReliableOrdered | `ReliableOrdered` |
| Events | 1 | ReliableOrdered | `ReliableOrdered` |
| Snapshots | 2 | Sequenced | `Sequenced` |
| Input | 3 | Unreliable | `Sequenced`（见下方说明） |
| Baseline | 4 | ReliableOrdered | `ReliableOrdered` |

> 注意：`Sequenced` 在丢包时会丢弃旧快照、保证新快照不被旧快照覆盖，且不重传；这正是状态快照需要的语义。**实测补充**：LiteNetLib 1.3.5 的 `DeliveryMethod.Unreliable` 不携带通道号（总在通道 0 收到），因此输入与快照这类“需要独立通道的不可靠数据”统一使用 `DeliveryMethod.Sequenced`（代码中为 `TransportDelivery.UnreliableSequenced`）；输入帧自带冗余样本，旧输入被丢弃无影响。

### 5.7 线程模型

- **主线程**（Unity 更新循环）：`NetRunner.Update()` 依次执行 `gateway.Pump()`（Steam 回调）→ `LiteNetTransport.Poll()`（`netManager.PollEvents()`）→ 处理事件/快照 → 生成并发送本帧包。LiteNetLib 的事件在 `PollEvents()` 内同步回调，全部在主线程处理，游戏对象访问无需加锁。
- **泵线程**：每个 `HostPump`/`ClientPump` 可有一个专用后台线程阻塞在回环 UDP 的 `Receive` 与 SNS `ReceiveMessagesOnConnection` 上；数据报的封包/转发不触碰 Unity 对象。SNS 的发送与接收接口按 Steamworks 文档允许跨线程调用；实现时仍以 G3 压测验证。
- 共享状态（映射表）用 `ConcurrentDictionary` 或短临界区保护；关闭顺序：先停泵线程（关闭 socket 解除阻塞）→ 关闭 SNS 连接 → 停 LNL。
- 回环泵不直接调用 `NetManager` 的方法；它只搬字节。对端连接/断开由主线程轮询泵状态后转成上层事件，避免线程竞争。

### 5.8 性能与故障预期

- 每数据报额外开销：回环 UDP 一跳 + SNS 消息头/加密 + SNS 调度。目标：隧道引入的额外 RTT 中位数 ≤ 5 ms（同机基准外推），CPU 每客户端 ≤ 1% 单核（100 包/秒场景）。
- 丢包：SNS 不可靠消息可能丢失，LNL 重传可靠数据；快照丢失由下一帧覆盖。
- 抖动：SNS 的 `UnreliableNoDelay` 在积压约 200 ms 时丢包，防止延迟膨胀；LNL 输入帧自带冗余。
- Relay 模式：SNS 自动经 SDR 中继，上层无感知；`relayed=true` 时 UI 显示“中继”。
- 日志级别：Tunnel 逐包收发（包括 `channel=Control bytes=9`）只记 `Debug`，不在 `Info` 级别逐包刷屏。连接、握手、场景、关键战斗事件和错误继续使用 `Info`，便于定位会话状态。

### 5.9 G3 备选：直接使用 SNS 消息

若隧道原型不达标，移除 `HostPump`/`ClientPump`/`LiteNetTransport`，实现 `SnsTransport : ITransport`：

- `Channel 0/1` 可靠有序 → SNS 可靠消息 + 泳道（每条泳道内部有序）；`Channel 2/3` → `UnreliableNoDelay`，应用层带序号丢弃旧快照；`Channel 4` → 可靠消息分片。
- `ITransport` 以上代码零改动；M4–M9 不受影响。代价：放弃 LiteNetLib 的成熟重传/分片/冗余输入实现，需要自行补齐（约 3–5 人日）。

---

## 6. 协议设计

### 6.1 帧格式与编码规则

- 所有多字节整数小端；浮点用 IEEE-754 `float32`（v1 不做量化，带宽足够；M9 再按剖析结果决定是否量化）。
- 字符串使用 `u16 length + UTF-8`，默认上限为 64 字节。数组的计数字段和上限在各自消息中声明。
- 消息首字节为 `MsgId`；协议版本在握手时协商，不放进每个包。
- 每个消息有 `Serialize(NetDataWriter)` / `Deserialize(NetDataReader)`；读取时先检查剩余长度，任何越界都返回失败而不是抛异常到上层。
- 不使用 `NetPacketProcessor` 的自动类型注册；消息 ID 显式维护在 `MsgId` 枚举中，保证跨版本稳定。
- 黄金样例：`tests/InariOnline.Core.Tests/Golden/` 保存每条消息的十六进制字节与期望字段，任何字段布局改动必须同步更新并升级协议版本。

### 6.2 消息一览

**泵层（SNS 泳道 0，不经 LiteNetLib）**

| ID | 名称 | 可靠性 | 方向 | 说明 |
|---|---|---|---|---|
| 0x01 | PumpHello | 可靠 | C→H | 握手请求 |
| 0x02 | PumpWelcome | 可靠 | H→C | 分配 playerId、pumpToken |
| 0x03 | PumpReject | 可靠 | H→C | 拒绝原因 |

**LiteNetLib 通道 0 · Control（可靠有序）**

| ID | 名称 | 方向 | 主要字段 |
|---|---|---|---|
| 0x10 | JoinRequest | C→H | `protoVersion, modVersion, gameBuildHash, clientNonce, preferredSlot, rejoinToken, passwordProof` |
| 0x11 | JoinAccepted | H→C | `protoVersion, playerId, slot, tickRate, snapshotHz, hostTick, rejoinToken(16B), rules` |
| 0x13 | JoinRejected | H→C | `reason, message` |
| 0x14 | PlayerReady | C→H | `ready(bool)` |
| 0x15 | LoadingState | C→H | `sceneId, progress(0–100), loaded(bool)` |
| 0x16 | BeginLoad | H→C | `roundId, sceneId, mode, hostTick, includesStory(bool)` |
| 0x17 | LoadComplete | C→H | `roundId, sceneId, ok(bool), failure` |
| 0x18 | StartSession | H→C | `startHostTick, roundId, combatRound, combatConnection, rules` |
| 0x19 | Kick | H→C | `playerId, reason` |
| 0x1A | SessionEnd | H→C | `reason`（房主正常结束） |
| 0x1B | StateSyncRequest | C→H | `roundId` |
| 0x66 | CutsceneSync | H→C | `action:u8, roundId:u32, syncId:u32, key`，Waiting／Ready 追加 `triggeredCount:u8, expectedCount:u8, remainingMs:u16` |
| 0x67 | ChatSend | C→H | 玩家原文 `text` |
| 0x68 | ChatBroadcast | H→C | `sender, text`，玩家号须在 0–3 内 |
| 0x6A | CutsceneTrigger | C→H | `roundId, syncId, playbackConfirmed, key` |
| 0x6C | PlayerPresence | C→H | `roundId, inGame, inSave` |
| 0x6E | RespawnPointActivated | 双向 | `playerId, index, x, y, sceneName, roundId, poseSequence, checkpointId` |
| 0x6F | CatchUpState | H→C | `selfIndex, activeIndex, gap, remainingUses, forceRemainingMs, flags, roundId` |
| 0x75 | HostMigrating | H→C | `nextHostSteamId, reason`（移交准备记录摘要） |
| 0x76 | TeamRespawn | H→C | `roundId, generation, deathId` |
| 0x77 | ShurikenFx | 双向 | `owner:u8, kind:u8, combatStamp(6×u32), x/y/angle/speed/range/endX/endY:float32, visualId:u64, entityId:u32, z/anchorX/anchorY/anchorAngle:float32` |
| 0x79 | CombatScene | 双向 | 声明战斗场景与在场代次 |
| 0x7A | CatchUpArrival | C→H | `roundId, reservationId, landed, avatarSequence` |
| 0x7B | DeathState | C→H | `roundId, deathId, state` |
| 0x69 | StorySyncData | H→C | `roundId`、保存点、场景与完整解锁/剧情集合 |
| 0x6B | ReturnToLobby | H→C | `roundId, code, reason` |
| 0x72 | RulesUpdate | H→C | `roundId, rules`（大厅中回合号为 0） |
| 0x7C | StorySyncAck | C→H | `roundId` |
| 0x7D | SystemChat | H→C | `keyLen:u16 key:utf8 argCount:u8 [argLen:u16 arg:utf8] × argCount` |
| 0x81 | BossChallengeSupport | C→H | 空负载，客人在 JoinAccepted 与回到 Lobby 后声明首领战能力；房主对匹配连接代次幂等接收 |
| 0x82 | BossChallengeState | H→C | v27 基础 39 字节；可选扩展到 52 字节，附动画播放序号、片段键、归一化进度与停止标记 |

`JoinRequest.modVersion` 与 `PumpHello.modVersion` 一样使用精确比较的 wire 兼容标识 `0.1.0`。产品版本 `0.1.1` 供 F9 和发布包显示，不参与 v27 握手。

首领战是 v27 的可选功能。房主确认所有已接入的客人声明能力后，才会为原版三张 `Scene_BossChallenge_*` 发送 `BeginLoad.Mode=1`，并关闭本轮的剧情发送与应答等待。旧版 v27 客人可继续加入普通战役。挑战期间（含两轮之间重新加载的间隙）暂停首次加入和断线重入。重试或前往下一阶段使用 `ReturnToLobby.Code=3` 和新的回合号，基线继续传当前场景名。`BossChallengeState` 只在同一挑战回合应用，旧 39 字节状态仍可读取。扩展状态为 52 字节。`flags` 从低位起为开战、击败、已记录、有用时、隐藏、朝左和机制血量。韧性上限为 12800，按每段 100 点限制为最多 128 个 UI 分段。

`ShurikenFx` 的 `Kind` 取值为 `0 Throw`、`1 Dash`、`2 Stick`、`3 Remove`。`VisualId` 为 `uint64`，Kind=0/2/3 必须非零，Kind=1（Dash）固定为 0。`EntityId` 为 `uint32` 的房主快照实体 ID，Kind=2 可携带实体锚点；`Z`、`AnchorX`、`AnchorY` 和 `AnchorAngle` 均为 `float32`。世界锚点使用 `EntityId=0`，实体锚点只用于 Stick。

协议 v27 的 `SystemChat` 在可靠有序的 Control 通道上发给已加入的客人。键长为 1–128 字节，字符限 `[A-Za-z0-9_.-]`。每条最多 4 个 UTF-8 参数，每项最多 128 字节。客人限收每秒 10 条，最多突发 10 条。收到的键和参数数量与系统模板表匹配时，留言板按当前语言渲染。缺少本地译文时回退到可用词表，未知模板显示通用提示。客人不能发送系统留言，`ChatBroadcast` 拒绝 v23 的系统发送者 255。

**LiteNetLib 通道 1 · Events（可靠有序）**

| ID | 名称 | 方向 | 主要字段 |
|---|---|---|---|
| 0x34 | EntitySpawn | H→C | `roundId, entityId, archetype, prefabKey, ownerPlayerId, sceneId, spawnTick, initialState` |
| 0x35 | EntityDespawn | H→C | `roundId, entityId, reason` |
| 0x36 | GameEvent | H→C | `roundId, eventId, eventType, entityId, sourcePlayerId, tick, payload(按类型)` |
| 0x70 | DebugCommand | 双向 | 仅测试构建启用 |

`GameEvent` 的 `eventType`（节选，M6 扩充并登记）：`PlayerDamaged`、`PlayerDied`、`PlayerRespawned`、`EnemyHit`、`EnemyDied`、`PlayerHitEnemy`、`ProjectileSpawned`、`CheckpointActivated`、`SoulSpawned`、`SoulRecovered`、`BossPhaseChanged`、`BossDefeated`、`DoorOpened`、`PickupCollected`、`SceneTransition`、`CutsceneStarted`、`CutsceneSkipped`、`PerfectDodge`。

**LiteNetLib 通道 2 · Snapshots（Sequenced，不可靠）**

| ID | 名称 | 方向 | 主要字段 |
|---|---|---|---|
| 0x30 | Snapshot | H→C | 见 §6.3 |

**LiteNetLib 通道 3 · Input（Unreliable）**

| ID | 名称 | 方向 | 主要字段 |
|---|---|---|---|
| 0x20 | InputFrame | C→H | 见 §6.4 |

**LiteNetLib 通道 4 · Baseline（可靠有序）**

| ID | 名称 | 方向 | 主要字段 |
|---|---|---|---|
| 0x31 | BaselineBegin | H→C | `roundId, baselineId, hostTick, uncompressedSize, crc32, chunkCount, compressed(bool)` |
| 0x32 | BaselineChunk | H→C | `roundId, baselineId, index, data(≤1000 bytes)` |
| 0x33 | BaselineEnd | H→C | `roundId, baselineId, hostTick` |

**其他**

| ID | 名称 | 通道 | 说明 |
|---|---|---|---|
| 0x40 | Ping | Control | `clientSendTimeMs` |
| 0x41 | Pong | Control | 回显 + 房主时间（仅诊断，不替代 SNS 统计） |
| 0x50 | RejoinRequest | Control | v27 预留 |
| 0x51 | RejoinAccepted | Control | v27 预留 |
| 0x52 | RejoinRejected | Control | v27 预留 |

### 6.3 Snapshot 结构

```
Snapshot {
  u32 roundId;
  u32 tick;                 // 房主模拟 tick
  u16 seq;                  // 快照序号，每发送一次 +1（用于纠正/重连定位）
  u16 baselineTick;         // 本快照相对哪个已确认状态计算（v1 为全量，填 0）
  u16 lastProcessedInputSeq;// 房主已处理的本客人最新输入序号（用于纠偏）
  u64 hostTimeMs;           // 房主非缩放时钟
  u32 sceneHash;
  u8  playerCount;
  PlayerState[playerCount];
  u8  entityCount;          // 不超过本帧预算
  EntityState[entityCount];
}
PlayerState {               // 15 字节
  u8  playerId; u8 flags;   // flags: 存活/受击无敌/爬墙/冲刺/蓄力…
  float posX, posY;         // 世界坐标
  float velX, velY;
  u8  facing;               // 0 左 / 1 右
  u8  state;                // 移动状态机枚举（适配层映射到 Animator）
  u16 animStateHash;        // 当前动画状态稳定哈希
  u8  animPhase;            // 动画归一化时间 0–255
  u8  hp; u8 stamina;       // 当前生命/体力（上限可由 archetype 表查到）
  u16 actionSeq;            // 最近一次动作事件的本地序号（用于避免重复触发特效）
}
EntityState {               // 按 archetype 变化，头部 12 字节
  u32 entityId;
  u16 archetype;
  u8  flags;                // 休眠/无敌/阶段等
  u8  hp;
  float posX, posY;
  float velX, velY;         // 仅对运动实体发送
  ...archetype 专属字段
}
```

- 动态实体（玩家、敌人、Boss、投射物、移动平台）每帧发送；静态/低频实体只在 `EntitySpawn`、`GameEvent` 或基线中同步，不占每帧预算。
- 单帧预算默认 1000 字节（见 §12）。超出时按优先级挑选：玩家 > 当前 Boss > 玩家附近 15 单位内的敌人/投射物 > 其他；未入选的实体顺延到后续快照，保证每个活跃实体至少每 3 帧更新一次。
- 客人仅在进行中的回合应用当前回合快照，使用可回绕的序号丢弃旧快照。连续 500 毫秒无快照时请求基线，房主每名客人每 5 秒最多处理一次。

### 6.4 InputFrame 结构

```
InputFrame {
  u32 roundId;
  u16 seq;                  // 客人输入序号，单调递增
  u16 clientTick;           // 客人本地 tick（诊断/估计用）
  u8  samples;              // 冗余样本数，默认 4（含当前）
  InputSample[samples];     // 最新的在前
}
InputSample {               // 6 字节
  u16 seq;
  s16 moveX;                // -32767..32767，映射到 -1..1
  s16 moveY;
  u16 buttons;              // 跳跃/攻击/投掷/冲刺/滑铲/苦无瞬移/特殊/交互…
}
```

- 客人每帧（默认 60 Hz）发送一次；`moveX/moveY` 来自游戏输入层采样并做死区/量化。
- 房主为每个客人维护按 `seq` 排序的环形缓冲（容量 32）。若收到更新的帧，把缺失的旧序号用最近已知样本补齐（持续丢包时最多重复 250 ms，之后视为中性输入）。
- 房主每个模拟 tick 消费该客人的一帧；找最接近“当前 tick 应有输入”的序号，缺省重复上一帧；把消费到的最大序号写进快照的 `lastProcessedInputSeq`。
- 客人收到快照后用 `lastProcessedInputSeq` 在本地历史缓冲中定位对应位置（见 §7.3）。

### 6.5 事件 vs 快照的边界

| 放快照（可丢失、可覆盖） | 放可靠事件（不可丢） |
|---|---|
| 连续变化的 Transform、速度、朝向、动画相位、HP 数值 | 受伤/死亡/复活动作，Boss 阶段切换，刷怪/消失，投射物生成，检查点激活，拾取，过场开始/跳过，场景切换 |
| 晚到一帧无影响的状态 | 丢失会导致状态机错乱、软锁、重复/漏掉反馈的动作 |

原则：**快照负责“现在是什么样”，事件负责“刚刚发生了什么”**。事件只触发表现和状态机的离散迁移，不携带需要持续插值的数值。

---

## 7. 主机权威模拟与同步模型

### 7.1 角色与权威边界

| 对象 | 房主进程 | 客人进程 |
|---|---|---|
| 房主自己的玩家 | 原生角色，本地输入，完全权威 | 傀儡（他人角色），只按快照驱动 |
| 客人的玩家 | 原生角色克隆，输入来自网络，完全权威 | **本地玩家**：采集输入、移动预测；攻击/受击等待房主 |
| 敌人 / Boss | 原生 AI 与物理，完全权威 | 傀儡：AI/物理/伤害判定全部关闭 |
| 投射物 / 危险物 / 移动平台 | 原生逻辑，完全权威 | 傀儡或按房主参数的本地表现 |
| 生成器 / 拾取 / 机关 / 检查点 | 原生逻辑，完全权威 | 屏蔽原生逻辑，只响应 `EntitySpawn` / `GameEvent` |
| 场景加载 / 过场 | 发起者与裁决者 | 跟随 `BeginLoad` / `GameEvent` |
| 存档写入 | 唯一写入者（v1 不把联机进度写入单机存档） | 禁止写入 |

**客人本地玩家为什么保留原生控制器**：相机、动画、音效、UI 都绑在这个对象上；让它继续运行并只预测移动，是改动最小的方案。但它必须处于“请求态”：不能自己结算伤害、不能自己生成权威投射物、不能触发检查点/拾取。实现上由 `ClientAuthorityGate` 在对应 Harmony 补丁点直接短路（见 §8.4）。

### 7.2 时间与 tick

- **房主 tick**：房主 `NetRunner.Update()` 每帧递增 `hostTick`（默认上限 60，不掉帧就不丢 tick；用固定 60 Hz 累加器更稳，若游戏本身在 `FixedUpdate` 跑物理则优先用其步进）。一帧可以执行 0 或 1 次模拟 tick；不做追帧补算，避免卡顿雪崩。
- **快照发送**：按 `hostTick` 每 3 个 tick（60→20 Hz）或按实际时间 50 ms 发送一次。
- **客人时钟**：维护 `serverTimeOffset = hostTimeMs - localRecvTimeMs` 的滑动中位数，估算当前服务器时间；只用于超时判断、显示与输入前瞻，不参与移动预测的正确性。
- **表现插值**：客人维护快照缓冲（默认保留 500 ms），以“最新收到的服务器时间 − 100 ms”作为渲染时刻，在两个快照之间插值他人及敌人；本地玩家不插值。缓冲不足时外推最多 100 ms，超出则冻结等待。

### 7.3 客人本地移动预测与纠偏

目标：客人按下移动/跳跃后本地立刻响应，同时最终位置收敛到房主的权威结果。

1. 客人本地玩家照常运行原生移动代码（输入来自本地）。同时把每帧预测状态写入历史环：`(inputSeq, predictedPos, predictedVel, moveState, localTick)`。
2. 收到快照时，取 `lastProcessedInputSeq`，在历史环中找到该序号对应的预测位置 `P_pred`，与权威位置 `P_auth` 求误差 `e = P_auth − P_pred`。
3. 不直接瞬移。维护一个平滑偏移 `correctionOffset`（世界向量），先叠加到本地角色的渲染位置/物理位置上，再随帧指数衰减（半衰期约 80–120 ms），把误差“吃掉”：

```
if |e| < 0.05 单位: 忽略，仅累计偏移的残余
else: correctionOffset += e；历史环中该序号之后的预测位置统一平移 e（可选）
每帧: 实际应用位置 = 预测位置 + correctionOffset；correctionOffset *= exp(-dt / tau)
if |e| > 2.0 单位（严重偏差/瞬移）: 硬纠正到权威位置并清空历史，播放短促的校正反馈
```

4. 阈值：位置误差 < 0.05 单位不处理；≥ 2.0 单位或连续 3 次误差同向增大 → 请求全量状态/基线。阈值以 M5 实测调整并写入配置。
5. 受击/死亡/传送/场景切换：由房主事件强制接管，客人清空历史并以事件后的权威快照重建。
6. 攻击、投掷、苦无瞬移等动作**不做预测**：本地可以立即播放输入反馈（抬手动画/音效），但位移、命中、伤害一律等房主事件/快照。若 M5 实测动作延迟影响手感，再评估把“瞬移”纳入预测（它本质是位移，收益最大）。

**为什么不用完整回滚重放**：原生控制器依赖 `Time.deltaTime`、协程、`Rigidbody2D` 与可能的非固定步长，逐帧重放很难保证与主机一致，且改动面大。误差偏移法对合作游戏足够，且不会因一次误判把玩家弹回很远。

### 7.4 实体模型与标识

- `NetworkEntityId` 为 `uint`，由房主分配，从 1 递增；0 保留为“无”。`PlayerId` 为 `byte`：0 = 房主，1–3 = 客人。
- **原型（Archetype）**：`ushort`，在 `ArchetypeCatalog` 中登记，描述该类实体的同步字段集、是否每帧发送、优先级、是否可由客人预测。示例：`1=Player`、`10=EnemyMelee`、`11=EnemyRanged`、`12=EnemyFlying`、`20=Boss`、`30=Projectile`、`31=Hazard`、`40=Pickup`、`41=Checkpoint`、`42=Door`、`43=MovingPlatform`、`50=Breakable`。M6 按实际游戏内容扩充。
- **Prefab 映射**：`prefabKey` 是字符串（如 `Enemies/Guard_A`），由 `PrefabCatalog` 在双方启动时从“游戏实际加载过的预制体/场景对象”建立映射；握手时交换目录哈希，不一致则拒绝加入（避免版本/资源不一致）。
- **场景内预置对象**：房主在场景加载完成后按 `sceneId + 路径/序号` 给场景内实体编号，随基线发送；客人按同一 `sceneId` 与路径定位本地对象并绑定 `NetworkEntityId`。找不到匹配对象时，客人向房主报告该 `entityId`，房主在后续快照中不再向其发送该实体（记录差异日志）。
- **动态生成对象**：房主用原游戏的实例化代码生成后注册为实体，发 `EntitySpawn` + `prefabKey`；客人的生成器已被屏蔽，只在收到事件时实例化对应预制体（或从对象池取用）。

### 7.5 基线、加入与迟到加入

- 房主在开局或迟到加入时发送基线，并按当前回合响应 `StateSyncRequest`。当前 Unity 适配器的基线内容是 UTF-8 场景名，实体状态随快照更新。
- 通道 4 可靠有序发送 `BaselineBegin`、`BaselineChunk`、`BaselineEnd`。每片最多 1000 字节，每份最多 256 片（256000 字节）。接收端仅保留一份重组缓冲，收齐后校验长度、回合、基线号、房主 tick 与 CRC32。
- 缺初始基线、快照超时或重组失败会触发恢复。请求等候 4 秒，重组自 Begin 起最多 3 秒。请求按 5、10、20 秒逐步退避，最多 4 次，耗尽后记录错误。同轮后续收到有效基线可恢复。
- 回到大厅或断开时清理重组缓冲、请求状态和快照序号。回合号随快照、事件、基线与需要回合上下文的控制消息传输。
- 会话加载阶段暂拒加入。游戏进行中获准的迟到客人收到当前回合的 `StartSession` 和剧情/基线，进入临时档沿用迟到加入流程。

### 7.6 断线检测与重连（概要，细节见 M7 SOP）

- SNS 关闭或 LNL 超时都会触发清理。传输断开后客人在同一 Steam 大厅中重新握手和加入，房主重新分配连接代次。
- v27 的 `RejoinToken` 为预留字段。进程重启后按普通加入流程处理，重新核验入口、密码和审批。
- 房主按 SteamID 保存同场景的断线位置。输入、姿态、标记和语音流按断开的连接清理，客人重新加入后接收当前基线。
- 房主离开由 Steam 状态确认，移交流程见 §4.6。

---

## 8. 游戏适配层

> 本节所有类型名均为占位名。M0 侦察后，在 `docs/recon/symbols.md` 中登记真实完整类型名、方法签名与补丁点，并在这里回填。

### 8.1 运行模式

```csharp
public enum NetRole { Offline, Host, Guest }
```

- `Offline`：默认单机，所有补丁直接放行（`return true`），保证模组不影响单机。
- `Host`：开启权威模拟；额外客人的角色克隆由 `HostSim` 创建与驱动。
- `Guest`：启用 `ClientAuthorityGate`；本地玩家进入“预测 + 请求态”；世界对象转为傀儡或屏蔽。

`NetRole` 只在主菜单/会话建立/会话结束时切换，会话中不改变。

### 8.2 房主侧：克隆与驱动

1. 客人完成 `JoinRequest` 并被接受后，房主在进入场景/开局时为每个客人实例化一个原生玩家角色：
   - 优先复用游戏的“生成玩家/重生玩家”方法（保证初始化完整），找不到时克隆当前主角对象并重置状态。
   - 克隆体必须重绑/移除：重复相机、`AudioListener`、本地玩家标记、单例注册、输入读取、HUD 绑定。保留：物理体、动画器、移动与战斗组件、受击判定、与敌人交互所需的组件。
2. 为克隆体挂 `RemoteInputProxy`，通过 §8.3 的输入注入把客人 `InputFrame` 喂给原生移动/动作代码。
3. 克隆体的网络标识：`PlayerId=slot`，`NetworkEntityId` 由房主分配；它的 Transform/速度/状态/HP 由快照采集器读取。
4. 克隆体死亡/复活/传送由房主原生逻辑处理，采集器只观察并广播事件。

**典型坑位**：克隆体会触发“主角专属”逻辑（唯一摄像机跟随、唯一 UI 血条、过场镜头、存档点写入、暂停菜单、输入设备切换）。逐一在 M0/M5 列出并处理；处理方式优先“改引用/加标记”，其次才是 Harmony 补丁。

### 8.3 输入采样与注入

- **采样（客人）**：不直接读底层 `UnityEngine.Input` 全局状态（那会连同 UI 导航一起影响）。优先找游戏的输入抽象层（如 `PlayerInput`、`InputReader`、`PlayerControls` 或控制器里读取轴/按钮的方法）。若游戏直接在各处调用 `Input.GetAxisRaw`/`GetButtonDown`，用 Harmony 在这些调用点（或它们所在的控制器方法）上包裹，按当前 `NetRole` 决定返回本地值还是网络值。
- **统一输入帧**：`InputSampler.Sample()` 每帧生成 `InputFrame`（移动向量、按键位掩码）。字段与游戏动作一一对应，新增动作必须同步升级协议并登记。
- **注入（房主克隆体）**：`RemoteInputProxy` 实现与游戏输入层相同的读取接口；Harmony 前缀只对“绑定了 `RemoteInputProxy` 的玩家实例”短路。房主自己的角色仍走原生输入。
- **注入（客人本地预测）**：本地玩家同样走原生输入，不需要注入；但 `ClientAuthorityGate` 需要知道“当前输入”来决定是否放行纯移动逻辑。

```csharp
// 示意：输入注入补丁骨架（占位类型名）
[HarmonyPatch(typeof(PlayerInput), nameof(PlayerInput.GetMove))]
internal static class Patch_GetMove {
    private static bool Prefix(PlayerInput __instance, ref Vector2 __result) {
        if (!NetRuntime.IsActive) return true;                 // 单机放行
        var proxy = NetRegistry.GetInputProxy(__instance);     // 仅房主克隆体有
        if (proxy == null) return true;
        __result = proxy.Current.Move;                         // Vector2，来自 InputFrame
        return false;
    }
}
```

> 如果输入层是属性/字段而非方法，改为在每个模拟 tick 开头由 `HostSim` 通过反射写入克隆体的对应字段，并在原 Update 读取前生效（用 `[HarmonyPriority(Priority.First)]` 的 Update 前缀）。具体方式由 M0 实验 E2 定。

### 8.4 客人侧：屏蔽与傀儡

客人进程里，原生游戏世界仍在运行；我们必须让它“只演不算”。采用**集中式权威门（`ClientAuthorityGate`）**：

- 在 M0/M5 中列出所有会改变游戏状态或触发副作用的入口方法（敌人 AI `Update/FixedUpdate`、Boss 控制器、刷怪器、伤害/受击结算、拾取、检查点、门、机关、投射物生成、存档写入、暂停/时间缩放）。为每个入口加一个极薄的 Harmony 前缀：`if (ClientAuthorityGate.Blocks(context)) return false;`。
- `Blocks` 的判定基于对象角色：世界对象（非本地玩家）默认全部屏蔽；本地玩家只放行“移动/动画/相机”相关，屏蔽“命中结算/生成权威投射物/触发世界交互”。
- 傀儡的动画不再由其控制器驱动：`PuppetView` 根据快照里的 `state/animStateHash/animPhase` 直接设置 Animator 参数或播放对应状态；位移直接写 Transform，不再受力/碰撞推动（必要时临时禁用 `Rigidbody2D.simulated` 或碰撞体层）。
- 视觉/音效事件（枪口火光、打击音、死亡特效）由 `GameEvent` 触发；生成与销毁统一走 `PuppetFactory`。
- 如果某些系统难以逐点屏蔽（例如整张地图的脚本），退化为“场景加载后禁用这些对象上的逻辑组件，只留渲染/动画/音频”，由 `PuppetView` 接管。

### 8.5 场景与加载

- 房主确认关卡就绪后分配 `RoundId` 并发送 `BeginLoad`。客人用同一回合号接收剧情，通过 `StorySyncAck` 确认完整数据；单份剧情上限 64 KiB，未确认的发送每 5 秒重试。
- 客人持有已准备的 #99、目标场景已激活、场景切换结束且主角可用时回 `LoadComplete(ok)`。房主收到本轮全部有效成功回执后发送 `StartSession`，随后发送基线。场景无效、进档失败、取消和超时均有独立失败码。没有成功客人时，加载失败或 60 秒超时可使房间退回大厅。仅部分客人失败时，其余已加载客人可以继续，失败客人可以重连。
- 过场动画：房主触发，广播 `CutsceneStarted`；客人本地播放对应过场。跳过规则见 §9.4。
- 客人只向本次拥有的 #99 写入剧情和进度。房主经过加载页退出时保持回合退出待完成状态，标题加载完成后发送 `ReturnToLobby`，客人释放 #99 并保留房间资格。

---

## 9. 游戏规则与流程

`InariOnline.Core/Rules` 提供规则逻辑，游戏适配与会话运行时负责接入原生事件和下发房主状态。[实现与验证记录](05-implementation-status.md)

### 9.1 规则总表

| 规则 | 默认 | 配置 | 说明 |
|---|---|---|---|
| 人数 | 2 人合作验收，上限 4 | `Network.MaxPlayers` | 架构上限 4 |
| 敌我伤害 | 无友伤 | — | 房主侧过滤队友 |
| **死亡模式** | **模式 2：在上一（最新激活的）重生点复活** | `Rules.DeathMode` | 可选模式 1：死后观战，直到新重生点激活 |
| **死亡惩罚（模式 2，可选）** | **开启**：第 1 次 3s，同一重生点周期每多死一次 +2s，上限 30s | `Rules.DeathPenalty.*` | 激活新重生点后重置；可关闭（立即复活） |
| **追赶传送（可选）** | **开启**：与最新重生点相差 ≥ 2 个重生点的存活玩家可主动传送到最新重生点 | `Rules.CatchUp.*` | 默认每名玩家每小时（滚动 3600s）3 次；可选每存档/每轮流程 N 次或不限 |
| **强制传送（可选加功能）** | **关闭**；开启后落后超过 N=3 个重生点启动 10s 倒计时，归零强制传送 | `Rules.CatchUp.ForceTeleport.*` | 不消耗主动次数；差距缩小、死亡、主动传送会取消倒计时 |
| **联机平衡（可选）** | **关闭**；开启后由房主设置怪物血量、韧性条增幅 | `Rules.CoopBalance.*` | 模式：固定值 / 每多 1 名客人一份；单位：百分比 / 固定数值 |
| 苦无 | 只有投掷者能瞬移到自己的苦无 | `KunaiRegistry` | 瞬移到扎在敌人身上的己方苦无 → 在该敌人上打归属自己的记号 |
| 记号 | 每目标上限 3 个、全队共享；引爆者必须在该目标上拥有 ≥ 1 个记号；引爆清空该目标全部记号 | `MarkOwnershipTracker` | 例：A 打 2 个、B 打 1 个 → A、B 都能引爆全部 3 个，C 不能 |
| 暂停 | 多人会话不暂停世界 | — | Esc 只开本地覆盖菜单；补丁阻止冻结逻辑 |
| 退出 | 客人随时可退；房主退出结束会话 | — | 房主退出前发 `SessionEnd` |
| 联机存档 | 不写单机存档 | — | 追赶传送的 `PerSave` 额度按“一次会话/一轮流程”计，新会话重置 |

### 9.2 死亡、观战、复活与追赶传送

- **重生点编号**从 0 开始。房主核对客人当轮的在场状态、场景、检查点标识和近期附近姿态，优先采用已知原生存档点坐标。房主尚未加载目标场景时，可采用合法可加载场景中通过校验的上报坐标。检查点以场景与规范化坐标为全局标识，首次确认发放下一个编号，重访沿用原编号。客人在匹配姿态仍可用时每约 0.5 秒重试上报，最长 8 秒，收到匹配的房主检查点通知后停止重试。
- **模式 1（观战）**。死亡后等待队伍确认新检查点。全体在场玩家都播完死亡动画且原版回调就绪时，房主按该回合和全灭代次通知各端在各自上一重生点复活。暂停和切图期间保留在场资格，回标题或离房移出等待集合。
- **模式 2（默认，上一重生点复活）**：
  - 死亡 → `等待 = 惩罚.Enabled ? min(Max, Base + Increment × (本次重生点周期内第几次死亡 − 1)) : 0`，倒计时结束回到**本机上一处重生点**；死亡计数只在激活新重生点时清零。
  - 新重生点激活时：所有死亡玩家立即在新点复活；全员死亡计数与等待时间清零；重访旧点无效。
  - Boss 战中不单独中途复活（规则与实现见 M7；全灭走 `OnTeamWipeRestart`）。
  - 故事模式魂片机制照常：魂片在外的玩家不进入普通等待，由 `SoulRecovered` 复活；`RespawnRuleEngine` 之外由宿主事件协调。
- **追赶传送**：
  - 房主已记录目标检查点，且功能开启、玩家在场存活、`差距 = 最新重生点编号 − 玩家所在重生点编号` 达到 `GapThreshold`（默认 2）并有可用额度时，才允许主动追赶。
  - 客人通过可靠 Control 上报 `PlayerPresence`，变化时立即发送，稳定时每秒补发。`InSave` 表示参与当前回合，切场景和暂停期间保留。`InGame` 控制代理显示与战斗参与。房主在 InGame 会话内每 0.25 秒计算各已加入客人的 `CatchUpState`，状态变化时发送，稳定时约每 2 秒重发。房主 HUD 直接用本地计算结果，客人 HUD 使用房主下发的状态。
  - 主动传送（`TryCatchUpTeleport`）：预留最新检查点为目的地，验证落地后消耗 1 次额度（PerHour 记入滚动窗口；PerSave 累加，`ResetPerSaveUses` 重置）。
  - 传送失败、回退和超时释放预留。重连与迟到加入走各自的存档和位置恢复流程。
  - 强制传送（`ForceTeleportEnabled`）：`差距 > ForceGapThreshold(3)` 时由 `OnRespawnPointActivated` 启动 `ForceCountdownSeconds` 倒计时；`Update(now)` 归零后强制传送并返回 `ForcedTeleports`（不消耗额度）。差距回落到阈值内、玩家死亡/复活、主动传送、新点激活均会取消或重算倒计时。HUD 应显示倒计时。
  - 主动和强制传送都尝试在最新检查点安全落地。HUD 随 `LocalInGameplay` 检查实际活动关卡，显示差距、可用次数或强制倒计时。`[CatchUp]` 记录在场和追赶状态变化，`[Rules]` 记录新检查点，`[Gather]` 记录跨场景落地或回退。

### 9.3 苦无与记号归属

- 本地投掷者由 `ShurikenObject.PlayerInGameEntity` 确认。房主根据客人近期通过校验的投掷轨迹和传送落点，在当前场景寻找对应敌人并应用原生记号。每个目标最多三层，全队共享；记号归属包含玩家号和连接代次。客人离开后，其记号层数继续计入上限，原连接失去引爆资格。
- 房主从伤害对象解析攻击者。攻击者拥有至少一层记号时可以引爆全部层数；消费在原生成功重置后提交。超时和阶段切换的原生重置同样清理归属。
- 投掷特效读取原生苦无预制件的精灵，在独立的显示对象池播放。闪现只上报本次成功调用的起止点。

#### 战斗与回合消息（v27）

- `GameBuildCatalog.ProtocolVersion` 统一驱动大厅公告、加入握手和规则解码门禁。较早协议的客户端会被 v27 会话的版本门禁拒绝。布尔字段只接受 0 和 1，控制与事件消息必须完整消费对应负载。
- `GatherRequest`、`BossGoRequest`、`CatchUpRequest`、`StateSyncRequest` 和 `StorySyncAck` 的负载为一个 `u32` 回合号。召集响应、邀请、结果、状态也带回合号。
- 网络时钟使用 Unity 的非缩放时间。房主按固定网络步长推进，每帧最多补 8 步并合并快照发送；客人每帧最多采一个新输入，保留发送间隔的小数余量。

- `StartSession` 依次编码 `StartHostTick`、规则回合号 `RoundId`、`CombatRound` 与 `CombatConnection`（均为小端 `u32`），随后是 `SessionRules`。`AvatarState` 在姿态字段之后依次编码 `RoundId`、`CombatRound`、`CombatConnection`、`CombatVisit` 和 `CombatTimeMs`（均为小端 `u32`）。房主只用当前代次内新鲜、可见且存活的姿态授权结算。
- 控制通道上的 `CombatScene`（`0x79`）声明本次在场代次，场景哈希为 0 表示离开或切图。`CatchUpArrival` 使用 `0x7A`，`DeathState` 使用 `0x7B`。[剧情、死亡与检查点](gameplay-rules-v21.md)
- `CombatAttack`、`PlayerHurt` 和 `ShurikenFx` 共用战斗标记，依次编码六个小端 `u32` 字段（回合、连接代次、场景哈希、客人在场代次、序号、房主时钟毫秒）。攻击另有本地帧和房主在场代次，受击另有房主在场代次和目标玩家号。客人通过 `Ping/Pong` 估计房主时钟，三个消息的最大包龄分别为 450、400、600 毫秒。
- 同场时，房主按客人姿态和攻击类型限制命中框、伤害及每帧和每秒攻击数。每个原生攻击窗口保留各自的序号；房主在当前场景对重叠目标结算。房主收到苦无特效后按发送连接重写归属，只向同场且姿态有效的客人转发。
- 首领战快照使用实体类型 21、22、23 表示投射物、预警和爆炸区域。`Extra` 依次是精灵标识 `u32`、宽、高、角度 `f32`。`Flags` 的低三位是矩形、水平翻转和垂直翻转。显示对象无碰撞，实体上限与快照字节预算沿用会话规则，伤害通过同场的 `PlayerHurt` 下发。

### 9.4 联机平衡

- 默认关闭。开启后房主配置：`Mode = Fixed | PerAdditionalPlayer`；血量与韧性各自可选 `Percent`（最终 = 基础 × (1 + 增幅/100)）或 `Flat`（最终 = 基础 + 增幅）。
- `PerAdditionalPlayer`：增幅 × (玩家数 − 1)，只有房主 1 人时不增幅；`Fixed`：始终应用固定增幅，与人数无关。示例默认值：每人 +50% 血量、+25% 韧性。
- 应用点（待接入）：敌人/Boss 初始化最大生命与韧性条时读取房主会话规则并计算；客户端不本地计算，以房主快照/事件为准。规则值写入 `JoinAccepted`/基线，保证 UI 显示一致。

### 9.5 检查点、关卡与 Boss

- 房主记录本机激活和通过校验的客人上报，检查点序号用于计算死亡与追赶规则。迟到加入与重连各自走进档和位置恢复流程。
- 关卡切换、Boss 房门、Boss 击败后的出口开启：均由房主原生流程触发对应事件；客人只播放表现。
- Boss 阶段/计时器/场地机关：阶段切换和机关生成走可靠事件；连续状态（位置、HP、计时）进快照；Boss 战/过场/加载期间 `io_join=0`。

### 9.6 过场与暂停

- 开启「全员共同剧情」时，拦截对应的 Timeline 播放请求。房主按场景和剧情标识维护等待集合，等待房主和该段剧情开始等待时已加入的客人触发。客人通过 `CutsceneTrigger` 上报触发，房主在可靠有序的 Control 通道上约每 0.5 秒发布 `CutsceneSync` 的 `Waiting=1` 或 `Ready=2`，附带触发人数、期望人数和剩余毫秒。
- 全员在 15 秒的触发窗口内到齐后进入独立的播放窗口。房主确认本地 Timeline 已开始后发 `Play=0`，客人按 `SyncId` 确认实际播放。播放指令可在后续最长 20 秒内重试。触发超时发 `TriggerTimedOut=4`，清理或播放等待到期发 `Release=3`，各端放行已有的本地触发。
- 右下角 HUD 使用当前场景中最早截止的等待状态。客人按半程 RTT 校准倒计时。等待、准备播放、实际播放和触发超时由本地词表渲染，`[Cutscene]` 记录等待开始、进度变化、播放确认与超时放行。切场景、规则关闭、离场和回合切换清理对应 HUD。[剧情、死亡与检查点](gameplay-rules-v21.md)
- 暂停：`ClientAuthorityGate` 阻止客人本地把 `Time.timeScale` 设为 0 或触发原生暂停冻结；会话中不暂停世界，菜单 UI 仍可打开。若游戏用自定义时间字段而非 `Time.timeScale`，同样处理。

---

## 10. 大厅与游戏内 UI

v1 只需要一个可用的 IMGUI（OnGUI）或轻量 uGUI 面板，不追求美术；M8 再美化。

| 界面 | 元素 |
|---|---|
| 主菜单入口 | “在线合作”按钮；Steam 未初始化/未登录时禁用并说明 |
| 大厅页（房主） | 大厅 ID（可复制）、成员列表（头像/昵称/槽位/就绪状态/加载进度）、邀请好友、开始游戏、关闭大厅；难度与人数设置；连接质量提示 |
| 大厅页（客人） | 成员列表、准备/取消准备、离开大厅；不兼容原因提示 |
| 浏览页 | 公开大厅列表（若开放）、刷新、按版本过滤、加入 |
| 游戏内覆盖层 | 队友状态条（名字/生命/状态/语音）、连接状态（直连/中继、RTT、丢包）、语音说话指示、房主/客人的菜单入口 |
| 提示/错误 | 断线重连进度、房主离开、被踢、版本不一致、NAT/中继说明 |

UI 只调用 `SessionController` 与 `LobbyService` 的接口，不直接操作 Steamworks 或传输层。

---

## 11. 语音（Steam Voice）

### 11.1 采集与发送（客人 / 房主本地）

1. 联机会话处于 `Loading` 或 `InGame` 时开启语音，按住说话键（默认 `V`）启动 `StartVoiceRecording()`。
2. 每帧调用 `GetVoice` 取压缩数据。松开说话键后调用 `StopVoiceRecording()`，继续读到录音结束。关闭开关或结束本轮时丢弃尾音。
3. 大于 900 字节的压缩块按 900 字节切分。完整帧使用 LNL 通道 6 的 `Sequenced` 队列，分片使用同一通道的 `ReliableUnordered` 队列，重传与完整帧的发送独立。可靠发送窗口外每连接最多保留 32 个待发分片。
4. 联机协议 v27 使用语音包版本 2。客户端须使用联机协议 v27 才能加入。小端布局为 `version:u8 kind:u8 flags:u8 sender:u8 frameId:u64 seq:u16 fragIndex:u16 fragCount:u16 payloadLen:u16 streamId:u32 payload`。

### 11.2 转发拓扑

- 房主在每轮开始及成员变化时，经可靠有序的控制通道发 `VoiceRoster`（`0x78`）。布局为 `id:u8 count:u8 [playerId:u8 streamId:u32 steamId:u64] × count`，SteamID 未知时为 0。每次加入和每轮开始分配新流标识。
- 房主依据发送连接重写 `sender`，校验流标识、包长并按连接限速。房主转发给除发送者外的其他客人，在本机开关关闭时仍继续转发。
- 接收方只接收当前成员表中槽位与流标识均匹配的语音。成员离开、替换、回大厅或迁移时释放对应的接收器、播放器和说话状态。

### 11.3 接收与播放

1. 每个远端语音流有独立的 `VoiceReceiver`。分片从首次到达起等待至多 100 ms，缺片则丢弃整帧。完整帧按 `seq` 排序，抖动缓冲默认目标 80 ms（可配 40–150 ms）。
2. 从缓冲取出完整压缩帧 → `DecompressVoice(..., desiredSampleRate = GetVoiceOptimalSampleRate())` → 单声道 16-bit PCM。
3. 每个语音流用 2D `AudioSource` 播放，`OnAudioFilterRead` 从最多半秒的 PCM 环形缓冲读取并重采样。欠载时淡出至静音。没有 Unity 监听器的场景使用一个共享的备用监听器。
4. 本机语音开关同时控制采集和接收。关闭时清除重组、抖动和 PCM 缓冲并释放播放资源。重新开启后按当前流接收新帧。

### 11.4 控制与反馈

- 按键说话、静音自己、按玩家静音（本地过滤，不通知对方）、每玩家音量、说话指示。
- Steam Voice 使用系统默认录音设备。已确认的队友偏好按 SteamID 持久化，未知身份按槽位与流标识保存在内存中。
- Steam P2P/SDR 将压缩语音发送到房主，由房主转发给其他客人。本机启用接收时才解码并播放。

---

## 12. 性能预算

| 指标 | 目标 | 测量方式 |
|---|---|---|
| 游戏数据下行 / 客人 | ≤ 64 kbps（不含语音），快照均值 ≤ 600 字节/帧 @20 Hz | `TransportStats` 字节计数 |
| 输入上行 / 客人 | ≤ 12 kbps（60 Hz × ~25 字节） | 同上 |
| 语音 | ≤ 48 kbps / 说话者 | 同上 |
| 单帧快照大小 | ≤ 1000 字节（单 MTU），最多 1200 字节 | 采集器统计 p95 |
| 主机 CPU 开销（网络 + 序列化 + 克隆驱动） | ≤ 5% 单核（4 核 CPU，2 客户端） | Unity Profiler / 自测计时 |
| 主线程分配 | 稳态每帧 ≤ 1 KB GC 分配（热路径复用缓冲） | Profiler GC Alloc |
| 额外 RTT（隧道 vs 裸 SNS） | 中位数 ≤ 5 ms | 对照测试 |
| 本地预测手感 | 同区域直连 p95 RTT ≤ 120 ms 时可正常躲避；纠偏频率 < 2 次/秒，幅度 < 0.25 单位 | 遥测与人工试玩 |
| 加载耗时 | 联机加载不超过单机 + 10 s | 秒表/日志时间戳 |

---

## 13. 配置项（实际文件：`BepInEx/config/io.inari.online.cfg`，由插件 GUID 自动命名）

| 键 | 默认 | 说明 |
|---|---|---|
| `General.Enabled` | `true` | 模组总开关；关闭时等同单机 |
| `Network.MaxPlayers` | `4` | 大厅/会话人数上限，v1 验收用 2 |
| `Network.SnapshotHz` | `20` | 快照频率（15–30） |
| `Network.InputHz` | `60` | 输入发送频率（30–60） |
| `Network.InputRedundancy` | `4` | 每个输入包的样本数 |
| `Network.InterpolationDelayMs` | `100` | 远端实体插值延迟 |
| `Network.Prediction` | `true` | 客人本地移动预测 |
| `Network.CorrectionHalfLifeMs` | `100` | 纠偏衰减半衰期 |
| `Network.HardSnapDistance` | `2.0` | 超过则硬纠正 |
| `Transport.Mtu` | `1024` | LNL MTU，不随意外改 |
| `Transport.PumpThreaded` | `true` | 泵使用后台线程；关闭则主线程轮询（排障用） |
| `Lobby.Visibility` | `FriendsOnly` | `FriendsOnly` / `Public` |
| `Lobby.AllowLateJoin` | `true` | 房间创建策略。游戏中仅在安全态开放新加入 |
| `Rules.DeathMode` | `RespawnAtLastRespawnPoint` | 死亡模式（2 默认 / 1 观战到新点） |
| `Rules.DeathPenalty.*` | `Enabled=true, Base=3, Increment=2, Max=30` | 模式 2 死亡惩罚 |
| `Rules.CatchUp.Enabled` | `true` | 追赶传送开关 |
| `Rules.CatchUp.GapThreshold` | `2` | 落后多少个重生点可主动传送 |
| `Rules.CatchUp.LimitMode` | `PerHour` | `PerHour` / `PerSave` / `None` |
| `Rules.CatchUp.PerHourLimit` / `PerSaveLimit` | `3` / `3` | 次数上限 |
| `Rules.CatchUp.ForceTeleport.Enabled` | `false` | 可选强制传送（默认关） |
| `Rules.CatchUp.ForceTeleport.GapThreshold` / `CountdownSeconds` | `3` / `10` | 差距严格大于 N 时倒计时 |
| `Rules.CoopBalance.*` | `Enabled=false, Mode=PerAdditionalPlayer, Unit=Percent, HealthPerAdditional=50, PoisePerAdditional=25` | 联机平衡（默认关） |
| `Voice.Enabled` | `false` | 本机语音采集和接收开关 |
| `Voice.PushToTalkKey` | `V` | 按键说话 |
| `Voice.JitterTargetMs` | `80` | 抖动缓冲目标 |
| `Voice.Volume` | `1.0` | 语音总音量 |
| `Diagnostics.VerboseLog` | `false` | 详细网络日志 |
| `Diagnostics.ShowOverlay` | `true` | 游戏内诊断覆盖层（F9 切换） |
| `Diagnostics.ShowLobbyPanel` | `true` | 联机大厅面板（F8 切换） |
| `Debug.AutoHostLobby` | `false` | 仅测试：自动创建大厅 |
| `Debug.ForceRelay` | `false` | 仅测试：关闭 ICE，强制走中继（配置 `P2P_Transport_ICE_Enable=0`） |

配置通过 BepInEx `ConfigFile` 绑定，运行时修改后即时生效的项在 `NetRunner` 中监听回调；需要重启的项在 UI 上标注。

---

## 14. 安全、隐私与健壮性

- **身份与准入**：SNS 连接对端身份以 Steam 提供的 `SteamNetworkingIdentity` 为准；校验其为大厅成员且 `io_nonce` 匹配；再经 `pumpToken` 校验 LNL 连接。拒绝非成员、满员、版本不符、过期会话。
- **输入校验**：所有读取做边界检查；`samples` 不超过 8；`moveX/Y` 钳制；未知 `MsgId` 忽略并计数；超大/空包丢弃。
- **限频**：每对端消息速率上限（如控制 30/s、输入 120/s、语音 120 包/s、基线请求 1 次/5 s），超出丢弃；SNS 层与 LNL 层都记日志，防止一个异常客户端拖垮房主。
- **主机权威**：客人无法直接修改敌人 HP、位置、生成物；客人本地预测位置只影响自己的显示。
- **隐私**：中继模式下对端不可见 IP；直连时可见。大厅默认 FriendsOnly；日志默认不记录 SteamID 以外的个人信息，SteamID 在分享日志前可用“导出诊断包”工具做截断。
- **健壮性**：任何异常不得把主线程打崩；消息处理外层统一 try/catch 并记录限频日志；Steam 回调在游戏关停阶段可能晚到，`SessionController` 需要在 `OnDestroy/OnApplicationQuit` 后忽略事件。
- **合规**：不分发 Valve 原生 DLL 与游戏文件；公开仓库不包含反编译源码与游戏资源。

---

## 15. 技术决策记录（摘要，完整见 04）

| 编号 | 决策 | 状态 |
|---|---|---|
| D-01 | 采用“Steam 大厅 + SNS 回环隧道承载 LiteNetLib + 主机权威”的总架构 | 已定 |
| D-02 | 传输层用本地回环数据报泵而不是 fork LiteNetLib 或让 LiteNetLib 直连公网 | 已定，G3 复核 |
| D-03 | 同步模型用状态复制，不用确定性锁步；客人只预测移动 | 已定，G5 复核 |
| D-04 | v1 合作房间支持 2–4 人 | 已定 |
| D-05 | LiteNetLib 锁定 1.3.5；只有 M0 确认 Unity 2021+ 且统一 netstandard2.1 时才评估 2.1.6 | 已定 |
| D-06 | Steam 封装优先复用游戏自带的；否则 Mono 用 Steamworks.NET、IL2CPP 用 Facepunch 2.5.2，由 `ISteamGateway` 隔离 | 待 M0 定稿 |
| D-07 | 游戏适配采用“房主克隆原生角色 + 客人傀儡 + 集中式权威门” | 已定，G0/G5 复核 |
| D-08 | 语音用 Steam Voice 采集/编解码，走 LNL 通道 6，由房主星型转发 | 已定 |
| D-09 | 外置 SNS 消息全部用 `UnreliableNoDelay` 承载 LNL 数据报；可靠控制用应用层握手 | 已定，G3 复核 |
| D-10 | 大厅元数据只放会合必需的小字段；昵称/加载进度用成员数据，且只在变化时写 | 已定 |
| D-11 | 房主移交以 Steam owner 与已提交的新代次为准 | 已定 |
| D-12 | 联机会话不写单机存档 | 待产品确认（M7） |
