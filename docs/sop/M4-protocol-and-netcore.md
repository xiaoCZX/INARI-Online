# M4 SOP · 协议层与主机权威网络核心

| 项 | 内容 |
|---|---|
| 目标 | 在不依赖游戏的情况下，完成消息协议、编解码、会话状态机、输入缓冲、快照调度、基线分片/重组、事件通道与机器人客户端；用模拟游戏适配器打通 1 房主 + N 机器人 |
| 依赖 | M3（`ITransport` 可用） |
| 预计投入 | 6–8 人日 |
| 产出 | `InariOnline.Core` 全部核心类、`InariOnline.Bots`、协议黄金样例、压测/模糊测试报告 |
| 验收 | 1 房主 + 2 机器人经真实传输（隧道）连续运行 2 小时无错误；带宽/CPU 达标；异常输入不崩溃；状态机覆盖所有迁移 |

> 本批**不修改游戏**。`IGameAdapter` 提供一个 `StubGameAdapter`（模拟一个 2D 世界：玩家、若干移动实体、可触发事件），M5 再把它换成真实游戏适配器。这样协议与同步问题不会和游戏 Bug 混在一起。

## 1. 领域对象与 `IGameAdapter` 边界

`Core` 只认识网络语义，不认识 Unity 类型。定义：

```csharp
public readonly struct PlayerId { public readonly byte Value; }      // 0=房主，1..3=客人
public readonly struct EntityId { public readonly uint Value; }
public struct Vec2 { public float X, Y; }

public interface IGameAdapter {
    // 房主：给客人创建/销毁权威角色；把网络输入喂给该角色；采集快照状态
    void HostSpawnPlayer(PlayerId id, PlayerSpawnInfo info);
    void HostDespawnPlayer(PlayerId id);
    void HostApplyInput(PlayerId id, in InputSample input);
    void HostCollectPlayers(List<PlayerSnapshot> dst);
    void HostCollectEntities(List<EntitySnapshot> dst, SnapshotBudget budget);
    void HostBuildBaseline(BaselineBuilder builder);
    void HostApplyDisconnect(PlayerId id, DisconnectMode mode);

    // 客人：本地控制与表现
    void ClientSetLocalPlayer(PlayerId id, SessionConfig cfg);
    void ClientApplySnapshot(in Snapshot snap);
    void ClientApplyBaseline(in Baseline baseline);
    void ClientSpawnEntity(in SpawnInfo info);
    void ClientDespawnEntity(EntityId id, DespawnReason reason);
    void ClientApplyEvent(in GameEvent ev);

    // 公共
    InputFrame ClientSampleInput(ushort seq, ushort clientTick);
    SessionRules HostRules { get; }
    uint GameBuildHash { get; }
}
```

- `StubGameAdapter` 实现：玩家按输入在 2D 平面内移动（速度上限、简单边界）；随机刷出 20–100 个来回移动的“实体”；每 2 秒触发一次 `StubPing` 事件；可配置主动“伤害/死亡”用于测试事件。
- M5 的 `UnityGameAdapter` 实现同一接口，`Core` 无需修改。

## 2. 协议实现清单

### 2.1 消息与通道

完整消息表见 [02-architecture.md §6.2](../02-architecture.md)。实现时建立 `MsgId` 枚举与 `MessageCodec`：

| 通道 | 通道号 | 投递 | 消息 |
|---|---|---|---|
| Control | 0 | ReliableOrdered | `JoinRequest(0x10)`、`JoinAccepted(0x11)`、`JoinRejected(0x13)`、`PlayerReady(0x14)`、`LoadingState(0x15)`、`BeginLoad(0x16)`、`LoadComplete(0x17)`、`StartSession(0x18)`、`Kick(0x19)`、`SessionEnd(0x1A)`、`StateSyncRequest(0x1B)`、`Ping(0x40)`、`Pong(0x41)`、`RejoinRequest(0x50)`、`RejoinAccepted(0x51)`、`RejoinRejected(0x52)` |
| Events | 1 | ReliableOrdered | `EntitySpawn(0x34)`、`EntityDespawn(0x35)`、`GameEvent(0x36)`、`ChatMessage(0x60)`、`DebugCommand(0x70)` |
| Snapshots | 2 | Sequenced | `Snapshot(0x30)` |
| Input | 3 | Unreliable | `InputFrame(0x20)` |
| Baseline | 4 | ReliableOrdered（实测由 ReliableUnordered 调整） | `BaselineBegin(0x31)`、`BaselineChunk(0x32)`、`BaselineEnd(0x33)` |

### 2.2 编解码实现要求

1. 每个消息一个 `struct/class` + `TryRead(NetDataReader r, out T msg)` / `Write(NetDataWriter w)`；统一 `MessageCodec.TryDecode(msgId, reader, out object msg)`，`msgId` 不在表中时返回 `false` 并让调用方计数丢弃（不抛异常）。
2. 所有字符串先读长度再判断剩余字节；数组 `count` 必须 ≤ 约定上限（`samples ≤ 8`、`entityCount ≤ 128`、`playerCount ≤ 4`、`chunkCount ≤ 256`）。
3. `NetDataReader` 在读取前检查 `AvailableBytes`；所有 `TryRead` 遇到越界返回 `false`，不向上抛异常。
4. 发送端使用 `ArrayPool<byte>` + 复用 `NetDataWriter`；单条消息写入完成后交给 `ITransport.Send`，由 Transport 复制到 LNL 的发送路径（是否二次拷贝在 M3 已确定，本批只统计分配）。
5. 黄金样例：为每类消息构造一条最小样例与一条最大边界样例，断言字节序列与往返结果；布局改动必须同步改样例并把 `ProtocolVersion` +1。

### 2.3 会话握手序列

```
客人                                              房主
 │  SNS Connect + Pump 握手（M3）                   │
 │ ───────────────────────────────────────────────► │
 │  LNL Connect（key=pumpToken）                    │
 │ ───────────────────────────────────────────────► │
 │  JoinRequest{proto, mod, gameBuild, clientNonce, preferredSlot=0, rejoinToken=null}  [Control,可靠]
 │ ───────────────────────────────────────────────► │  校验 proto/gameBuild/人数/状态
 │ ◄─────────────────────────────────────────────── │  JoinAccepted{playerId, slot, sessionConfig, hostTick}
 │  PlayerReady{false} → 等待房主流程               │
 │  LoadingState{sceneId, progress, loaded}         │
 │ ◄─────────────────────────────────────────────── │  BeginLoad{sceneId, mode, hostTick}
 │ ───────────────────────────────────────────────► │  LoadComplete{sceneId, ok}
 │ ◄─────────────────────────────────────────────── │  [基线: Begin/Chunk.../End]  [Baseline,可靠无序]
 │ ◄─────────────────────────────────────────────── │  StartSession{startHostTick, rules}  [Control]
 │  InputFrame 每帧 →                                │  Snapshot 20Hz ← / GameEvent ←
```

- 所有拒绝都走 `JoinRejected{reason, message}` 再关闭；原因码：`VersionMismatch=1, GameBuildMismatch=2, LobbyFull=3, GameInProgress=4, NotReady=5, RejoinExpired=6, Kicked=7, InternalError=8`。
- `JoinRequest.clientNonce` 用于日志关联与防重放；`rejoinToken` 在 M7 启用，M4 先留空并在 `JoinAccepted` 中下发 16 字节令牌（客人内存保存）。
- 状态机迁移非法时（例如 `Loading` 中收到 `InputFrame`）记录并忽略该消息，不断开会话。

## 3. `SessionController`（核心状态机）

放 `InariOnline.Core`，不依赖 Steam/Unity。职责：驱动大厅之后的会话阶段，管理玩家表、tick、输入、快照、基线、事件发送，向 `IGameAdapter` 发命令。

### 3.1 房主侧

```csharp
public sealed class HostSession {
    // 玩家表：slot -> PeerState { PlayerId, SteamId, Connected, Ready, Loaded, LastInputSeq, InputRing, DisconnectDeadlineUtc }
    // 状态：WaitingForPlayers / Loading / InGame / Closing
    public void OnPeerJoined(PlayerId id, SteamId steamId);       // 分配 slot，发 JoinAccepted
    public void OnJoinRequest(PlayerId id, JoinRequest req);
    public void OnPacket(PlayerId from, Channel ch, ReadOnlySpan<byte> payload);
    public void Tick(float deltaTimeSeconds);                    // 主线程每帧
}
```

- **tick 驱动**：`Tick(dt)` 用固定步长 1/60 s 的累加器（最多执行 1 次 tick/帧，避免追帧），`hostTick` 递增；每次 tick：
  1. 对每个已连接客人：从输入环取出本 tick 的 `InputSample`（缺失则重复上一帧，超过 250 ms 无新输入则用中性输入），调用 `adapter.HostApplyInput`；记录 `lastProcessedInputSeq`。
  2. 执行模拟（真实游戏中由原生 Update 驱动；`HostSession.Tick` 只负责在正确时机应用输入与采集状态，不重复驱动游戏循环。`StubGameAdapter` 在 `HostApplyInput` 内推进）。
  3. 每 `tickRate / snapshotHz` 个 tick 调用 `SendSnapshots()`。
- **输入环**：`InputFrame.samples` 逆序（最新在前）写入按 `seq` 索引的环形结构；重复/过旧（`seq <= lastProcessedSeq - 16`）丢弃；乱序在窗口内按 `seq` 填补。接收限频：每客人输入包 ≤ 120/s，超出丢弃并计数。
- **快照**：`HostCollectPlayers` 必发；`HostCollectEntities(budget)` 返回本帧预算内的实体列表（预算默认 1000 字节，按 archetype 估计序列化大小）；超过预算的实体顺延，用轮转游标保证公平。快照通过 `Snapshots` 通道 `Sequenced` 发送，单包 ≤ 1000 字节；组装后若超过 1000 字节，裁剪低优先级实体并重试一次，仍超则只发玩家并记录警告。
- **事件**：`BroadcastEvent(GameEvent ev)` 进可靠通道；事件按 `hostTick` 排序发送；高频事件（如同帧 50 个伤害）合并为批量事件或限流，避免可靠通道积压（超过 64 条/帧时合并同类）。所有事件带单调 `eventId` 便于日志关联。
- **基线**：`SendBaseline(PlayerId to)` 由 `StateSyncRequest`、场景加载完成、重连触发；同一玩家同一时刻只允许一个基线任务；生成后分片发送（每 tick 最多 8 片，`BaselineChunk` 经通道 4）；客户端按 `baselineId` 重组。发送期间如有新请求，取消旧任务。
- **加载门**：进入 `Loading` 后广播 `BeginLoad`；收到全部 `LoadComplete(ok)`（60 s 超时）后房主发送基线 → `StartSession` → `InGame`；超时/失败者 `Kick` 并关闭其连接，继续其他玩家（单人也可继续）。
- **踢人/关闭**：`Kick(id, reason)` 发 `Kick` 后关闭；房主正常关闭发 `SessionEnd`，再按顺序清理。

### 3.2 客人侧

```csharp
public sealed class ClientSession {
    // 状态：Connecting / Joining / Lobby / Loading / InGame / Reconnecting / Closed
    public void OnPacket(Channel ch, ReadOnlySpan<byte> payload);
    public void Tick(float deltaTimeSeconds);
}
```

- **输入发送**：每帧（或按 `InputHz` 节流）从 `adapter.ClientSampleInput` 取当前样本，附带最近 `InputRedundancy-1` 个旧样本组成 `InputFrame`，经通道 3 发送；本地历史环保存 `(seq, 预测状态)` 供预测纠偏使用（M5 接入真实状态，M4 用 Stub 位置）。
- **快照处理**：记录 `lastSnapshotSeq`/`lastSnapshotTick`；丢弃旧包；将快照交给 `adapter.ClientApplySnapshot`；每 500 ms 统计一次快照间隔/丢失率；若 500 ms 无快照或连续丢 10 个，发 `StateSyncRequest`（限频 5 s 一次），并在 UI/日志提示。
- **基线处理**：收到 `BaselineBegin` 时创建重组缓冲；`BaselineChunk` 写到对应索引（重复分片忽略）；收齐且 `BaselineEnd` 到达后按 `baselineId` 校验、可选解压、CRC32 校验，然后 `adapter.ClientApplyBaseline`；重组超时 10 s 则丢弃并发起重试（最多 3 次）。
- **握手超时**：`JoinRequest` 10 s 无响应、`BeginLoad` 60 s 未完成、`StartSession` 未到 → 断开并显示原因。
- **Ping**：测试阶段每 1 s 发 `Ping{clientSendTimeMs}`，收到 `Pong` 计算应用层 RTT 并显示；不作为时钟同步依据。

### 3.3 事件分发

`MessageRouter` 把解码后的消息按 `MsgId` 分发给 `HostSession` 或 `ClientSession` 的处理器；所有处理器返回 `void`，外层统一 try/catch 记录限频日志并计数 `HandlerExceptions`；**任何消息异常都不允许传播到 Unity 主循环**。

## 4. 测试与验证

### 4.1 单元测试（`InariOnline.Core.Tests`）

- 每条消息：最小样例、最大边界、截断/越界/非法 count/未知 MsgId 的 `TryDecode` 返回 `false` 且不抛异常。
- `InputRing`：顺序、乱序、重复、窗口外丢弃、缺帧补齐、250 ms 中性回退。
- `BaselineReassembler`：乱序分片、重复分片、缺片超时、CRC 失败、并发两个 baselineId（旧任务取消）。
- `SnapshotScheduler`：预算裁剪、轮转公平、序列号回绕（`ushort` 从 65535 到 0 的处理——比较时用有符号差值）。
- `SessionController`：用 `FakeTransport` 驱动完整握手、加载、开局、踢人、断线；非法迁移被忽略。
- 状态机覆盖：每个状态至少一条进入/退出/超时用例；用表驱动测试列出状态×事件矩阵。

### 4.2 机器人客户端（`tests/InariOnline.Bots`）

- 控制台程序，无 Unity、无 Steam，使用 `LoopbackLink` 或直连 `LiteNetLib`（不经过 Steam）连接到 `StubHost`；命令行参数：`--clients 2 --rate 60 --entities 50 --duration 2h --loss 5 --latency 80 --seed 42`。
- 机器人行为：发送符合真实频率的 `InputFrame`（模拟移动、周期性按键）、响应 `BeginLoad/StartSession`、校验收到的快照序号单调、统计 `lastProcessedInputSeq` 前进速率、发现 500 ms 无快照时发 `StateSyncRequest`、校验基线 CRC 与实体数。
- 输出 JSON 报告：每客户端收发包数/字节、RTT、快照 p50/p95 间隔、丢包、请求基线次数、异常次数；进程退出码非 0 表示失败。
- 故障注入：`LossyLink` 在传输层模拟丢包/延迟/乱序/重复；机器人支持“突然停止发送”（模拟卡死）、“发送超大/畸形包”（限频少量）、“断开重连占位（M7 启用）”。

### 4.3 压测与模糊测试

| 用例 | 内容 | 通过标准 |
|---|---|---|
| P-01 | 1 房主 + 2 机器人，50 实体，20 Hz 快照，2 小时 | 无未处理异常；快照 p95 间隔 ≤ 80 ms；内存/RSS 不持续增长；输入确认持续前进 |
| P-02 | 同上，5% 丢包 + 100 ms 延迟 + ±30 ms 抖动 | 可靠通道最终全部送达；快照/输入丢失可恢复；基线请求 ≤ 1 次/分钟 |
| P-03 | 1 房主 + 3 机器人（仅验证上限） | 无崩溃；带宽/CPU 记录在案 |
| P-04 | 200 实体压力（超出预算） | 调度器按预算裁剪且轮转；快照 ≤ 1000 字节；无饿死实体（每个活跃实体至少每 3 帧更新） |
| P-05 | 模糊：随机字节/截断包/非法 count，10 万条（含 10% 合法包头） | 进程不崩溃、不 OOM（缓冲上限生效）、无未处理异常；日志限频生效 |
| P-06 | 限频：单机器人以 10 倍速率发输入/事件/基线请求 | 房主丢弃超额包且计数；其他客户端不受影响 |
| P-07 | 机器人突然静默 2 s 后恢复 | 房主回退中性输入；恢复后输入确认继续；快照正常 |
| P-08 | 主线程分配检查（StubHost 在 .NET 8 下测） | 稳态每 tick 分配 ≤ 1 KB（GC.GetAllocatedBytesForCurrentThread 差值） |

## 5. 交付物与验收检查单

- [ ] `MsgId` 枚举、所有消息的编解码、`MessageRouter`、`HostSession`、`ClientSession`、`InputRing`、`BaselineReassembler`、`SnapshotScheduler` 完成并有单元测试。
- [ ] `StubGameAdapter` 与 `InariOnline.Bots` 可独立运行，报告可复现。
- [ ] 用例 P-01 至 P-08 全部通过，报告写入 `docs/test-reports/M4-*.md`（含 JSON 摘要与原始日志路径）。
- [ ] 协议文档与代码一致：消息 ID、通道、字段、上限、原因码；黄金样例入库；`02-architecture.md §6` 回填本批最终字段。
- [ ] 任意畸形输入不导致进程退出；try/catch 与限频日志生效（用 P-05 验证）。
- [ ] 没有把 Unity/Steam/LiteNetLib 类型引入 `InariOnline.Core`（用架构测试或引用检查确认）。
- [ ] 04 文档 R12 状态更新；若协议实现过程中修改了架构中的字段假设，已同步更新文档并记录。

## 6. 常见问题

| 现象 | 处置 |
|---|---|
| 快照频繁“丢失” | 检查 LNL `Sequenced` 语义与序号比较（`ushort` 回绕用 `(short)(a-b) > 0`）；检查是否超过 MTU 被 LNL 拒绝发送 |
| 可靠事件积压导致输入/快照延迟 | 事件与快照在不同通道；检查是否在可靠通道发了高频小事件（应合并）；检查 LNL 窗口（ReliableOrdered 默认窗口 64） |
| 基线重组频繁超时 | 分片限速过慢或丢包重传慢；把每 tick 分片数上限适当调高；检查 `baselineId` 复用冲突 |
| 输入确认不前进 | 机器人发送序号回绕/房主环索引错误；检查 `seq` 为 `ushort` 回绕处理 |
| 单元测试在 net8 过、netstandard2.0 编译失败 | 检查是否用了仅 .NET 8 可用的 API（如 `Random.Shared`、`ArgumentNullException.ThrowIfNull`），用兼容实现替换 |
