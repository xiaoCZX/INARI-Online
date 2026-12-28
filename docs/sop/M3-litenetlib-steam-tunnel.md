# M3 SOP · LiteNetLib–Steam 隧道传输

| 项 | 内容 |
|---|---|
| 目标 | 把 LiteNetLib 的 UDP 数据报通过本地回环泵桥接到 Steam `ISteamNetworkingSockets`（SNS），在**直连**与**强制 SDR 中继**两种路径下稳定收发 |
| 依赖 | M2（Steam 网关、回调、大厅成员校验） |
| 预计投入 | 8–10 人日 |
| 产出 | `PumpProtocol`、`HostPump`、`ClientPump`、`SnsDatagramLink`、`LiteNetTransport`、`TunnelMetrics`、基准报告 |
| 门禁 | **G3**：1 房主 + 2 客人经隧道完成可靠/不可靠/大消息/连续 2 小时；关闭 ICE 强制中继后仍通过；指标达标 |

> 本批是技术核心。**先把纯回环与模拟链路跑通，再接 SNS**；每一步都有独立验证，出问题时能立刻定位是回环泵、Steam 连接还是 LiteNetLib 的问题。

## 1. 前置检查（开工前 30 分钟）

- [ ] M2 的 G2 通过；`ISteamGateway` 已实现 SNS 相关方法（创建监听、连接、接受、发送、接收、状态回调、质量查询）。
- [ ] E4 结论：SNS 接口在游戏内可获取；`InitRelayNetworkAccess` 可调用。
- [ ] 两个 Steam 账号可同时在线；A 建房、B 加入后能拿到房主 SteamID。
- [ ] 确认 LiteNetLib 1.3.5 已锁定；`InariOnline.Transport` 不引用 UnityEngine。
- [ ] 在 `docs/recon/` 记录 `ISteamGateway` 对 SNS 的封装是否包含：`CreateListenSocketP2P`、`ConnectP2P`、`AcceptConnection`、`SendMessageToConnection`、`ReceiveMessagesOnConnection`、`GetConnectionRealTimeStatus`、`GetConnectionInfo` 以及连接状态回调。

## 2. 组件与文件

```
src/InariOnline.Transport/
├─ IDatagramLink.cs          // 单条数据报链路的抽象（SnsDatagramLink 在 Steam 项目实现或通过回调注入）
├─ PumpProtocol.cs           // PumpHello / PumpWelcome / PumpReject 编解码 + magic + 版本
├─ HostPump.cs
├─ ClientPump.cs
├─ LiteNetTransport.cs       // NetManager 包装，实现 ITransport
├─ TunnelMetrics.cs
└─ Testing/
   ├─ LoopbackLink.cs        // 直接 MemoryStream/队列 或本机 UDP 回环
   └─ LossyLink.cs           // 延迟/抖动/丢包/乱序/重复，用于自动化测试
```

`InariOnline.Steam` 提供 `SnsDatagramLink`（实现 `IDatagramLink`）与连接状态事件；`InariOnline.Transport` 不直接引用 Steam 封装。`IDatagramLink` 建议接口：

```csharp
public interface IDatagramLink {
    bool IsOpen { get; }
    // 发送一个完整数据报：不可靠、不合并、不重传；返回 false 表示被丢弃/队列满
    bool SendDatagram(ReadOnlySpan<byte> datagram);
    // 非阻塞取出一个收到的完整数据报；返回 payload 长度，0 表示当前没有
    int ReceiveDatagram(byte[] buffer, out int lane);
    void Close(int reason, string debug);
}
```

> `SnsDatagramLink` 内部：`SendDatagram` 调 `SendToConnection(conn, data, len, UnreliableNoDelay, lane: 0)`；`ReceiveDatagram` 调 `ReceiveFromConnection(conn, buffer, out lane)`。握手用的可靠消息走单独的 `SendReliable/ReceiveReliable` 方法（同一泳道 0，但用可靠标志）。

## 3. 步骤

### 步骤 1 · 纯回环基线（0.5 天）

不接 Steam，先用 `LoopbackLink` + `LiteNetTransport` 跑通：

1. 房主 `NetManager` 绑定 `127.0.0.1:0` 得到端口 `P`；客户端 `NetManager` 连 `127.0.0.1:P`。
2. 配好 LNL：`IPv6Enabled=false`、`MtuOverride=1024`、`MtuDiscovery=false`、`ChannelsCount=5`；`OnConnectionRequest` 用 `AcceptIfKey`。
3. 验证 5 个通道语义：控制可靠有序、事件可靠有序、快照 `Sequenced`（旧包被丢弃）、输入 `Unreliable`、基线 `ReliableUnordered`。
4. 单元测试：发送 64 B / 500 B / 1000 B（单包装下）、8 KB（可靠分片）、1 MB（确认失败/分片行为并记录）；确认 `MtuOverride=1024` 时单包负载上限并写进文档。

**注意**：LNL 1.3.x 的 `OnNetworkReceive` 回调签名带 `channel` 与 `DeliveryMethod`（`NetPacketReader reader, byte channel, DeliveryMethod deliveryMethod`）；用 `reader.GetRemainingBytesSpan()`/`GetBytes` 读负载后交给上层 `ArrayPool` 缓冲。

### 步骤 2 · 泵协议与模拟链路测试（1 天）

1. 实现 `PumpProtocol`：

```
PumpHello   (C→H, 可靠): magic "IOP1"(u32) | type=0x01(u8) | pumpVersion(u16) | lobbyId(u64) | sessionNonce(u64) | clientNonce(u64) | gameBuild(u32) | modLen(u8)+utf8
PumpWelcome (H→C, 可靠): magic "IOP1" | type=0x02 | playerId(u8) | pumpToken(16B) | hostTick(u32)
PumpReject  (H→C, 可靠): magic "IOP1" | type=0x03 | reason(u8) | msgLen(u16)+utf8
```

2. 写 `PumpStateMachine` 纯逻辑（不含 socket）：`Created → HelloSent → Open → Closing → Closed`；拒绝原因枚举 `VersionMismatch=1, LobbyFull=2, NotMember=3, GameInProgress=4, StaleSession=5, InternalError=6`。
3. 用 `LossyLink` 包装模拟链路，测试：正常握手、重复 Hello（幂等返回同一 Welcome）、错误 nonce、错误版本、满员、握手超时 10 s、关闭后迟到消息被忽略。
4. 黄金字节样例加入 `InariOnline.Core.Tests` 或 `Transport.Tests`。

### 步骤 3 · SNS 裸连接验证（1–1.5 天）

先不接 LNL，直接验证 Steam 连接本身：

1. 房主：`InitRelayNetworkAccess()`；轮询中继状态直到 OK（≤10 s）；`CreateListenSocketP2P(0, options)`；注册连接状态回调。
2. 客人：加入大厅后读取 `GetLobbyOwner()`/`io_host` → `ConnectP2P(hostIdentity, 0, options)`。
3. 回调处理：监听 socket 上的 `Connecting` → `AcceptConnection`；`Connected` → 客人发送可靠 `PumpHello`。
4. 写一个调试“回显”：客人发 32 字节、500 字节、1000 字节的不可靠消息各 1000 个，房主原样回显并统计收发数/耗时/大小。
5. 用 `GetConnectionRealTimeStatus` 打印：RTT、ping、质量、是否中继；用 `GetConnectionInfo` 读取 `relayed`、远端 POP（字段名以所选封装为准，记录在文档）。
6. **强制中继验证**：在测试构建中给 `ConnectP2P` 传入配置 `P2P_Transport_ICE_Enable = 0`（或封装提供的等价项），确认 `relayed=true` 且回显仍通过。若封装不支持该配置项，改为在防火墙/路由器上阻断两机之间的 UDP（保留 Steam 中继端点），记录实际方法。
7. 记录：直连建立耗时、强制中继建立耗时、RTT；若 `Connected` 长时间不出现，加日志区分“仍在 FindingRoute”与“已失败”。

**SNS 选项注意**：`SteamNetworkingConfigValue_t` 的 `P2P_Transport_ICE_Enable` 在不同 SDK 版本中枚举值可能不同，必须用封装暴露的常量，不手写数字。

### 步骤 4 · 回环数据报泵（2–2.5 天）

#### 4.1 房主侧 `HostPump`

```csharp
// 结构示意（省略错误处理与日志）
sealed class PeerTunnel {
    public NetConn Conn;
    public SteamId Remote;
    public byte PlayerId;
    public string PumpToken;          // 32 位十六进制，作为 LNL 连接 key
    public Socket Loopback;           // 绑定 127.0.0.1:0，仅用于本客人
    public IPEndPoint LnlEndpoint;    // LiteNetLib 在 127.0.0.1:P 的监听端点
    public bool Open;
}

void OnSnsMessage(NetConn conn, byte[] data, int len, int lane) {
    if (lane != 0) return;
    if (_tunnels.TryGetValue(conn.Id, out var t) && t.Open) {
        if (len < 1 || len > 1500) { _metrics.DropTooLarge++; return; }
        t.Loopback.SendTo(data, 0, len, SocketFlags.None, t.LnlEndpoint);   // 源端口 = t.Loopback 的端口
        _metrics.HostToLnl++;
        return;
    }
    TryHandlePumpHandshake(conn, data, len);   // 仅接受 PumpHello（可靠）
}

void OnLoopbackReadable(PeerTunnel t, byte[] buf) {
    // 专属泵线程中用 ReceiveFrom 读取 t.Loopback（来自 127.0.0.1:P）
    while (t.Loopback.Available > 0) {
        int n = t.Loopback.ReceiveFrom(buf, ref _tmpFrom);
        if (n <= 0) break;
        bool ok = _linkFor(t.Conn).SendDatagram(buf.AsSpan(0, n));   // UnreliableNoDelay, lane 0
        if (!ok) _metrics.SnsSendDropped++;
        _metrics.LnlToHost++;
    }
}
```

握手处理 `TryHandlePumpHandshake`：

1. 只接受类型 `PumpHello` 的可靠消息；校验 `magic`、`pumpVersion`、`lobbyId`、`sessionNonce`、`gameBuild`。
2. 取远端 SteamID（来自 SNS 连接身份）；校验其在大厅成员列表且非房主；校验当前状态允许加入；校验人数上限。
3. 分配 `PlayerId`（1..max-1，1 是第一个客人，0 留给房主）；生成 16 字节随机 `pumpToken`；创建 `Loopback` socket：`new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)`，`Bind(new IPEndPoint(IPAddress.Loopback, 0))`，增大 `ReceiveBufferSize`/`SendBufferSize` 到 1 MB 并 `Blocking=false`。
4. 记录 `LnlEndpoint`（LNL 监听端点 `127.0.0.1:P`），把 `Loopback.LocalEndPoint` 登记到 `_endpointToTunnel`。
5. 发送可靠 `PumpWelcome`（同一 SNS 连接，泳道 0），然后 `t.Open = true`，启动该 socket 的读取。
6. 拒绝：发 `PumpReject`，`CloseConnection(conn, reasonCode, debug)`，清理映射。

**LNL 监听**：房主 `NetManager.Start(IPAddress.Loopback, IPAddress.IPv6Any, 0)`，`LocalPort` 即 `P`。`OnConnectionRequest(ConnectionRequest request)`：

```csharp
public void OnConnectionRequest(ConnectionRequest request) {
    if (_pump.TryGetToken(request.RemoteEndPoint, out var token) &&
        string.Equals(token, request.Data.GetString(), StringComparison.Ordinal))
        request.Accept();
    else
        request.Reject();
}
```

> 读 `request.Data.GetString()` 前先确认剩余长度合理（token 固定 32 字符）；不匹配直接 `Reject` 即可。`request.RemoteEndPoint` 的端口是 `t.Loopback` 的本地端口，因此能唯一映射回客人。

#### 4.2 客人侧 `ClientPump`

```csharp
// 构造时：pumpSocket = new Socket(...); pumpSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
// ListenPort = ((IPEndPoint)pumpSocket.LocalEndPoint).Port;
// 1) SNS Connected → 发送可靠 PumpHello
// 2) 收到 PumpWelcome → 保存 playerId/pumpToken → 启动 LiteNetLib：
//      netManager.Start();  netManager.Connect("127.0.0.1", ListenPort, pumpToken);
// 3) 回环收到来自 LNL 客户端的数据报（_lnlEndpoint 为空时记录来源端点）→ link.SendDatagram(...)
// 4) SNS 收到 lane 0 消息 → 若 _lnlEndpoint != null 则 pumpSocket.SendTo(data, _lnlEndpoint)
```

- 客人只接受 `PumpWelcome/PumpReject`；在 `Open` 之前到达的普通数据报全部丢弃。
- 收到 `PumpReject`：映射原因码为 UI 文案，关闭连接，回到大厅/主菜单。
- 本机 LNL 客户端与 `pumpSocket` 都在 `127.0.0.1`；如果发现 `_lnlEndpoint` 的来源端口变化（LNL 重连），更新端点即可。

#### 4.3 泵的线程与调度

- 提供两种模式（配置 `Transport.PumpThreaded`）：
  - **线程模式（默认）**：每个泵一个后台线程；循环：`link.Poll()`（或 SNS 消息队列由 Steam 回调线程入队）→ 处理回环 socket（`Socket.Select`，最多 64 个，房主 4 人足够；或 `ReceiveFromAsync`）→ 检查停止标志。发送 SNS 与 SNS 接收是否线程安全需在本步骤实测；若有问题，改为泵线程只做回环收发，SNS 收发全部交给主线程的队列。
  - **主线程模式（排障用）**：`NetRunner.Update` 里调用 `pump.Poll()`，用非阻塞 `ReceiveFrom` 与 `Available` 检查。
- 两种模式共用同一套状态机与转发逻辑，只是驱动线程不同；默认线程模式必须通过 G3 压测。
- 停止：置 `_stopping` → `link.Close()` → 关闭所有 `Loopback`/`pumpSocket` 解除阻塞 → `Join(thread, 1000)`；主线程随后处理 LNL 的断开。

### 步骤 5 · 接入 `LiteNetTransport`（1.5 天）

1. 实现 `ITransport`（见架构 §3.1）。`StartHost(maxPeers)`：启动 LNL 监听（回环）→ 启动 `HostPump`（SNS 监听 socket 已在 M2/M3 步骤 3 创建）。
2. `StartClient(hostSteamId)`：发起 SNS 连接 → 握手 → 启动 LNL 客户端；把 `OnPeerConnected/Disconnected` 事件映射到 `PlayerId`（客人侧 host=0，房主侧由 `PumpWelcome` 分配的 `PlayerId`）。
3. 发送路径：`Send(peerId, channel, delivery, payload)` → 找 `NetPeer` → `writer.Reset(); writer.Put(payload); peer.Send(writer, ChannelToLnl(channel), ToDeliveryMethod(delivery))`。热路径复用 `NetDataWriter`/缓冲，避免每次分配。
4. 接收路径：`OnNetworkReceive` 中按通道把数据复制到池化缓冲，放入 `ReceiveQueue`；`Poll()` 末尾或上层 `Dispatch()` 在主线程回调 `OnPacket(peerId, channel, payload)`。**不要在 LNL 回调里直接执行游戏逻辑**（保持事件循环可控）。
5. 断开：`OnPeerDisconnected`（LNL 超时/主动断开）与泵的 SNS 断开两条路径去重，只向上层发一次 `OnPeerDisconnected(peerId, reason)`。
6. 拒绝/失败原因映射：`PumpReject` 的 6 个原因、SNS 连接失败、LNL 握手超时（10 s 无 `OnPeerConnected`）都要有明确的 `DisconnectReason`。

### 步骤 6 · 调试面板与指标（0.5 天）

F9 面板新增“Tunnel”页：

- 本端角色、SNS 连接状态、是否中继（relayed）、远端 POP（若有）、SNS RTT/质量。
- 每客人/本连接：`pumpId`、PlayerId、LNL 状态、LNL RTT、LNL 丢包率。
- 计数：`HostToLnl`、`LnlToHost`、`SnsSendDropped`、`DropTooLarge`、`HandshakeReject[reason]`、平均/峰值数据报大小、每秒包数。
- 事件日志：握手、连接、断开、拒绝（含原因码，不含敏感信息）。

### 步骤 7 · 基准与稳定性（1.5 天）

按以下矩阵跑，把数据写入 `docs/test-reports/M3-基准.md`：

| 用例 | 场景 | 通过标准 |
|---|---|---|
| T-01 | 单机：`LoopbackLink` + LNL，1 房主 + 2 客户端，10 分钟 | 无异常；可靠消息 0 丢失；`Sequenced` 旧包被丢 |
| T-02 | 局域网：真实 SNS 直连，1+2，30 分钟 | 连接稳定；`relayed=false`；额外延迟（肉眼对比 SNS 裸 ping）≤ 5 ms 中位数 |
| T-03 | 强制中继：`ICE=0`，1+2，30 分钟 | `relayed=true`；连接建立 ≤ 15 s；消息收发正常 |
| T-04 | 大消息：基线 64 KB 可靠消息经 LNL 分片，连续 100 次 | 全部完整送达；CRC 校验一致；无内存增长 |
| T-05 | 高频小包：每客户端 60 包/秒 × 200 字节 × 10 分钟 | 丢失率与 SNS 裸链路同量级；LNL 可靠通道无卡死；CPU 达标 |
| T-06 | 客户端强退/拔线 | 房主 ≤ 5 s 内收到断开（以 SNS 回调为主）；回环 socket 被释放；重新加入正常 |
| T-07 | 2 小时浸泡（1+2，混合可靠/不可靠/大消息） | 无崩溃、无句柄/线程/内存持续增长；吞吐不衰减 |
| T-08 | 房主关闭 | 客人 ≤ 3 s 内收到断开并清理；大厅逻辑按 M2 处理 |

**额外延迟测量方法**：在 T-02 同一对机器上，用调试命令分别测“裸 SNS 往返 32 字节”和“经隧道 LNL Ping/应用层往返 32 字节”各 200 次，去掉首包，取 p50/p95 差值；同时记录 `GetConnectionRealTimeStatus` 的 RTT 作为背景值。

## 4. 异常处理清单

| 场景 | 行为 |
|---|---|
| SNS `Connecting/FindingRoute` 超过 20 s | 放弃，关闭连接，UI 提示“无法建立 P2P 连接（可能被防火墙/网络阻断）”，返回大厅/列表 |
| 连接被对端/Steam 关闭（`ClosedByPeer`/`ProblemDetectedLocally`） | 立即清理隧道与映射，向上层发断开；不要等待 LNL 5 s 超时 |
| `PumpHello` 重复到达（同一连接） | 幂等：若已有 Welcome 则重发同一个 Welcome（同一 playerId/token），不重复建 socket |
| 大厅成员校验失败 | `PumpReject(NotMember)` + 关闭连接；不记录对方 SteamID 到公开日志（可内部调试日志） |
| `SendToConnection` 返回 `LimitExceeded`/`Ignored` 等 | 计数并丢弃；不重试、不阻塞泵线程 |
| 回环 socket 收到来自非 LNL 端点的数据报 | 丢弃并计数（仅接受 `127.0.0.1:P` 或已记录的 LNL 客户端端点） |
| 线程阻塞/关闭卡住 | 关闭 socket 解除阻塞；`Join` 超时后放弃线程（标记异常），不卡死游戏退出 |
| LNL 层 `OnConnectionRequest` key 不匹配 | `Reject`，计数；不暴露 token 内容到日志 |

## 5. 验收检查单（G3）

- [ ] 步骤 1–6 的单元测试/集成测试全部通过；黄金样例入库。
- [ ] T-01 至 T-08 全部通过，测试报告含原始数据与日志路径。
- [ ] 直连与强制中继两种模式下均完成“LNL 可靠消息、LNL 不可靠消息、LNL 分片大消息（≥ 8 KB 经 LNL 可靠分片）”验证。
- [ ] `MtuOverride=1024`、`MtuDiscovery=false` 已生效；泵从不转发 > 1500 字节的包。
- [ ] 手动检查无以下问题：回环 socket 泄漏、泵线程未退出、重复的断开事件、握手后仍转发非 Open 连接的包。
- [ ] 基准：隧道额外 RTT 中位数 ≤ 5 ms（局域网直连）；CPU/带宽在预算内；2 小时稳定。
- [ ] 发布包仍不含 `steam_api64.dll`；`SnsDatagramLink` 之外无 Steam 依赖泄漏到 `Transport`。
- [ ] 若 G3 未通过：在 04 文档记录决策，切换到“直接 SNS 消息的 `SnsTransport`”备选，并重估 M4 之后的排期。

## 6. 备选切换预案（G3 失败时）

1. 新增 `SnsTransport : ITransport`：SNS 连接直接实现通道语义（控制/事件可靠 + 泳道有序；快照/输入 `UnreliableNoDelay` + 应用层序号；基线分片用可靠消息）。
2. 保留 `PumpProtocol` 的握手字段与原因码，只是不再启动回环泵与 LNL。
3. 上层 `NetRunner`/`SessionController`/协议不变；在 M4 SOP 中把“传输实现”标注为 `SnsTransport`。
4. 预估 3–5 人日；仍保留 LiteNetLib 作为未来优化选项。
