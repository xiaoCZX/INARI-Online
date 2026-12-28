# M2 SOP · Steam 会话层：初始化、大厅、邀请

| 项 | 内容 |
|---|---|
| 目标 | 封装 Steam 接入；实现大厅创建/搜索/加入/离开、好友邀请、`+connect_lobby`、成员与元数据、版本门禁；提供最小调试 UI |
| 依赖 | M1；M0 的 D-06（Steam 封装）与 E4 结论 |
| 预计投入 | 6–8 人日 |
| 产出 | `InariOnline.Steam` 的 `ISteamGateway` 实现、`LobbyService`、`SessionController` 的大厅部分、调试界面 |
| 门禁 | **G2**：双账号完整走通创建/搜索/邀请/加入/退出，版本不符可被拦截 |

## 1. 实现顺序（必须按此顺序，每步可单独验证）

1. `ISteamGateway` 与 DTO 定义（纯 C#，放 `Core` 或 `Steam.Abstractions`）。
2. 选定封装的最小初始化：获取本地 SteamID，确认不干扰游戏；回调每帧泵一次。
3. 大厅创建/离开 + 调试按钮。
4. 大厅数据读写、成员数据读写 + 回调刷新。
5. 搜索 + 过滤器 + 加入。
6. 邀请对话框、`GameLobbyJoinRequested_t`、富状态 `connect`、`+connect_lobby`。
7. `LobbyService` 状态机与版本门禁、僵尸大厅检测。
8. 调试 UI 整理、用例测试、G2 评审。

## 2. `ISteamGateway` 接口与适配器

接口签名见 [02-architecture.md §3.1](../02-architecture.md)。实现要点：

- 所有 Steam 异步调用（`CreateLobby`、`JoinLobby`、`RequestLobbyList`）用 `TaskCompletionSource` 包装成 `Task`，超时 15 s；回调到达时在主线程（`Pump()` 内）完成 `TrySetResult`。禁止在回调线程/游戏线程外触碰 Unity 对象。
- `Pump()` 每帧只调用一次，由 `NetRunner.Update` 负责；如果游戏自己已经在泵回调，验证重复调用是否安全（E4），安全则保留，否则改为只注册回调不泵。
- 初始化所有权：
  - 若检测到游戏已经初始化 Steam（E4 的结论），网关只做“附着”：不再 `Init`、不 `Shutdown`、不调用任何会改变全局状态的 Steam 设置。
  - 否则插件负责 `Init`（使用运行时 `SteamUtils.GetAppID()` 或开发用 `steam_appid.txt`）并在退出时 `Shutdown`。
- 失败路径：Steam 未运行/未登录/覆盖层禁用/初始化失败，分别给出明确错误码，UI 禁用联机入口并显示原因。
- 统一用 `SteamId`（`ulong` 包装结构）、`LobbyId`（`ulong` 包装结构），不把封装库类型泄漏到 `LobbyService` 之外。
- 把 Steam 返回码映射为本项目 `ResultCode`，保留原始错误码用于日志。

**调试用最小接口**：`ISteamGateway` 先实现本批需要的大厅与身份方法；SNS 相关方法在 M3 补齐（可以先抛 `NotImplementedException` 并在 M3 删除占位）。

## 3. `LobbyService` 职责

```csharp
public sealed class LobbyService {
    public LobbyState State { get; private set; }        // Idle / Hosting / Guest / Joining / Searching
    public LobbyId CurrentLobby { get; private set; }
    public bool IsHost => State == LobbyState.Hosting;

    public Task<LobbyId> HostAsync(LobbyOptions opts);   // FriendsOnly/Public、maxPlayers、规则摘要
    public Task<IReadOnlyList<LobbySummary>> SearchAsync(LobbyFilter filter);
    public Task<JoinOutcome> JoinAsync(LobbyId id);      // 校验版本、写成员数据
    public void Leave();                                  // 区分房主/客人清理顺序
    public void SetReady(bool ready);
    public void SetLoading(byte percent);
    public void SetJoinable(bool open, string state);    // 更新 io_join / io_state / SetLobbyJoinable
    public void OpenInviteDialog();
    public event Action<LobbySnapshot> Changed;           // 成员、数据、状态变化合并后的快照
    public event Action<JoinRequest> JoinRequested;       // 来自邀请链接或 +connect_lobby
}
```

- `LobbySnapshot` 包含：`LobbyId`、`HostSteamId`（来自 `io_host`）、`OwnerSteamId`（`GetLobbyOwner`）、`State`、`Joinable`、`MaxPlayers`、`Members[] { SteamId, PersonaName, Slot, Ready, LoadPercent, IsHost, ModVersion }`、`Compatible`、`IncompatibilityReason`。
- 成员昵称通过 `GetLobbyMemberData` 或 `GetFriendPersonaName` 获取（缓存，避免每帧查询）。

### 3.1 成员槽位

> Steam 的 `SetLobbyMemberData` **只能写本地用户自己的数据**（官方文档："Sets per-user metadata for the local user"），房主不能替客人写 `io_slot`。因此大厅阶段由客人自报槽位，房主在 P2P 握手时做最终裁决。

- 房主固定 `slot 0`，写成员数据 `io_slot=0`。
- 客人加入后写自己的 `io_ver`、`io_ready=0`、`io_load=0`，然后**自选槽位**并写 `io_slot`：
  1. 读取当前所有成员的 `io_slot`，在 `1..max-1` 中选最小空闲值。
  2. 若发现自己与另一成员（SteamID 更小者）槽位冲突，则让位：SteamID 较小者保留，自己重新选下一个空闲槽位并写入（确定性规则，双方最终收敛）。
  3. 若没有空闲槽位，等待 3 s 让成员列表稳定后再次检查；仍无空位则 `LeaveLobby` 并提示“大厅已满”。
- 大厅阶段的 `io_slot` 只是 UI 展示用的“自报值”。M3 起，房主在 `PumpWelcome`/`JoinAccepted` 中下发权威的 `playerId`（= 槽位），客人收到后把 `io_slot` 改写为该值；若房主分配的不同于自报值，以房主为准。房主侧以内部玩家表为准，不信任成员数据里的 `io_slot`。
- 满员与超员：房主在 P2P 握手中校验可用槽位（含为断线玩家保留的槽位）；无空位时 `PumpReject(LobbyFull)` 或 `JoinRejected(LobbyFull)`，客人清理并离开。即使 Steam 大厅成员数未满，也可能因槽位保留而被拒。
- 同一 SteamID 重复加入（不应发生）直接以最新为准。

### 3.2 元数据写入规则

- 写大厅数据统一走 `LobbyService.PublishLobbyState()`：对比本地 `Dictionary<string,string>` 缓存，只对变化的键调用 `SetLobbyData`；连续调用之间至少间隔 50 ms（避免触发 Steam 写入限频）。
- 写成员数据同理：只有 `ready`、`load`、`slot`、`ver` 变化时才写；`io_load` 只在整数百分比变化且间隔 ≥ 200 ms 时写（加载进度也可以不写，改为通过 P2P 控制消息发，进入 M4 后评估）。
- 大厅键值表见 [02-architecture.md §4.2](../02-architecture.md)，禁止添加未登记键。

## 4. 流程实现细节

### 4.1 创建大厅（房主）

1. 检查 `ISteamGateway.IsReady`；未就绪则报错返回。
2. 调 `CreateLobby(visibility, maxMembers)`；成功回调后读取 `LobbyId`。
3. 写入：`io_proto=ProtocolVersion`、`io_mod=PluginInfo.Version`、`io_game=GameBuildHash`（M0 定义并实现在 `Core` 中，如主程序集 MVID 的 8 位十六进制）、`io_mode=coop`、`io_state=lobby`、`io_max=maxPlayers`、`io_host=LocalSteamId`、`io_nonce=随机 64 位十六进制`、`io_join=1`。
4. `SetLobbyJoinable(true)`。
5. 设置富状态：`connect = "+connect_lobby <lobbyId>"`，`status = "INARI Online：等待队友"`。
6. 若 SNS 监听/中继尚未就绪（M3 起），先 `io_join=0` 且 `SetLobbyJoinable(false)`；就绪后回调 `LobbyService.SetJoinable(true, "lobby")`。M2 阶段可先视为就绪。
7. 状态 → `Hosting`，发布快照。

### 4.2 搜索（客人）

- 过滤器：`io_proto == ProtocolVersion`、`io_mode == "coop"`、`io_join == "1"`；**不过滤 `io_state`**（允许加入的 `playing` 状态大厅也要能被发现，用于迟到加入；列表里标注“游戏中”并排在 `lobby` 之后）；`AddRequestLobbyListFilterSlotsAvailable(1)`；`AddRequestLobbyListResultCountFilter(50)`；距离 `Worldwide`。
- 对结果逐个 `GetLobbyData` 读 `io_mod`、`io_game`、`io_host`、`io_max`、`io_nonce`、`io_scene`、`io_state`；`io_game` 不一致的条目标记“游戏版本不一致”，不让点“加入”（仍可展示并说明原因）。
- 如果 `GetLobbyOwner(id) != io_host`，判定为僵尸大厅，不显示。
- 结果按“同游戏版本优先、未满优先、人数多优先”排序；缓存 10 s，提供手动刷新。
- 注意：`RequestLobbyList` 只返回仍可加入（joinable）的大厅；`SetLobbyJoinable(false)` 后大厅不会出现在列表里，这是预期行为。

### 4.3 加入（客人）

1. 入口统一进 `JoinAsync(id)`，用 `Dictionary<LobbyId, Task>` 去重。
2. `JoinLobby(id)` → 成功回调后读取全部 `io_*`。
3. 版本校验：`io_proto != ProtocolVersion` → 原因 `ProtocolMismatch`；`io_game != GameBuildHash` → `GameBuildMismatch`；`io_mode != coop` → `UnsupportedMode`；`io_host == LocalSteamId` 且不是自己创建的会话 → `StaleSession`。不通过则 `LeaveLobby` 并把原因返回 UI。
4. 成员数据写 `io_ver=PluginInfo.Version`、`io_ready=0`、`io_load=0`；按 §3.1 自选 `io_slot` 并写入；把 `CurrentLobby` 状态切到 `Guest`（等 P2P 握手后以房主下发的 `playerId` 覆盖）。
5. 监听数据变化：`io_state` 变为 `loading`/`playing` 或 `io_join` 变化时发出 `Changed` 事件（M4 起触发加载/开局流程）。

### 4.4 离开与关闭

- 客人：清富状态 → 清成员数据（可选）→ `LeaveLobby` → 状态 `Idle`。
- 房主：`SetLobbyJoinable(false)` → 设 `io_join=0`、`io_state=closed`（尽力而为）→ 清富状态 → `LeaveLobby` → 状态 `Idle`。如果 M3 之后已有 SNS 连接，先发 `SessionEnd` 再执行本流程（M7 完善）。
- 任何 `JoinAsync`/`HostAsync` 进行中被取消/退出，都要确保迟到回调不会把状态改回 `Hosting/Guest`（用请求代次 `generation` 丢弃过期回调）。

### 4.5 邀请、富状态与 `+connect_lobby`

- 邀请按钮：`OpenInviteDialog(lobbyId)`；若覆盖层被禁用（`SteamUtils.IsOverlayEnabled()==false`），按钮改为“复制大厅 ID”，并提示可用好友聊天发送。
- `GameLobbyJoinRequested_t` 回调：若来自好友邀请，切到主菜单后调用 `JoinAsync(lobbyId)`；正在会话中则先确认是否离开当前会话。
- 启动参数：`Environment.GetCommandLineArgs()` 中查找 `+connect_lobby` 及其后的 64 位十进制 ID；在游戏主菜单可用后（M5 起用主菜单状态检测；M2 阶段用延迟 3 s 的调试入口）调用 `JoinAsync`。找不到大厅或已过期时显示“邀请已失效”。
- 富状态 `connect` 仅在房主处于可加入状态时设置；`SetJoinable(false)` 时清除 `connect` 并设 `status` 为“游戏中”。

### 4.6 僵尸大厅与房主丢失

- 每 2 s 检查（仅客人）：`GetLobbyOwner(CurrentLobby) == io_host` 且 `io_state != "closed"`；不满足则触发 `HostLost` 事件 → 离开大厅 → UI 提示“房主已离开”。
- 若自己意外成为 owner（`GetLobbyOwner == LocalSteamId` 且 `io_host != LocalSteamId`）：先 `SetLobbyJoinable(false)` 再 `LeaveLobby`，日志记录原房主 ID。
- 房主本地不依赖大厅心跳判断客人离线（M4 起用 P2P 连接状态）。

## 5. 调试 UI（M2 版）

在 F9 面板旁增加一个可折叠的“Online Debug”窗口（`OnGUI` 即可）：

- 顶部：Steam 状态（Ready/NotReady、本地 SteamID、AppID、昵称、Overlay 是否可用）。
- 房主区：人数上限下拉、可见性（FriendsOnly/Public）、“创建大厅”、当前 lobbyId（可复制）、“打开邀请对话框”、“关闭大厅”。
- 搜索区：“刷新列表”、结果列表（大厅 ID 短码、房主昵称、人数、`io_game`、兼容性、加入按钮）。
- 当前大厅：成员表（槽位、昵称、SteamID、ready、load、版本、是否房主）、`io_state`、`io_join`、owner 与 io_host 是否一致、离开按钮。
- 事件日志区：最近 20 条大厅回调摘要（用于肉眼核对回调是否触发）。

## 6. 测试用例（G2 必须全部通过）

| 编号 | 场景 | 步骤 | 预期 |
|---|---|---|---|
| L-01 | 创建 | A 创建 FriendsOnly 大厅，max=2 | A 进入 Hosting，lobbyId 有效，`io_*` 键写入，富状态 `connect` 存在 |
| L-02 | 搜索加入 | B 刷新列表并加入 | B 看到 A 的大厅；加入后双方成员表各 2 人；B 获得 slot=1 |
| L-03 | 好友邀请 | A 打开邀请对话框邀请 B | B 收到邀请，接受后自动加入；若 B 未运行游戏，Steam 以 `+connect_lobby` 拉起并加入 |
| L-04 | 准备状态 | B 切 ready 开/关 | A 在 1 s 内看到 B 的 ready 变化；写成员数据频率 ≤ 每秒 1 次（开启详细日志核对） |
| L-05 | 版本不符 | 临时修改 B 的 `ProtocolVersion` 或 `io_proto` 过滤器 | B 在列表中看不到或加入时被 `ProtocolMismatch` 拒绝，提示明确 |
| L-06 | 游戏版本不符 | 修改 B 的 `io_game` 校验逻辑模拟不一致 | 列表标灰并禁止加入；强行加入被 `GameBuildMismatch` 拒绝 |
| L-07 | 离开 | B 点击离开 | A 的成员表移除 B；B 回到 Idle；大厅仍可被搜索到（A 仍 joinable） |
| L-08 | 房主正常关闭 | A 关闭大厅 | A 回到 Idle；B 在 ≤2 s 内收到 HostLost 并回到 Idle；列表不再显示该大厅 |
| L-09 | 房主强杀 | 任务管理器结束 A 进程 | B 在 ≤3 s 内检测到 owner 变化/状态失效，离开并提示；若 B 成为 owner，B 离开后大厅消失（人工用另一账号搜索确认） |
| L-10 | 满员 | max=2，B 已在房，C 尝试加入 | C 找不到空闲槽位，3 s 后自动离开并提示“大厅已满”；A、B 不受影响 |
| L-10b | 同时加入 | max=3，B 与 C 几乎同时加入 | 两人按 SteamID 规则收敛到不同槽位，最终三人槽位为 0/1/2 且无重复；UI 稳定 |
| L-11 | 重复/取消 | 连续点击创建、加入、离开；加入过程中取消 | 无卡死状态；过期回调不覆盖当前状态；日志无异常 |
| L-12 | 单机回归 | 不进联机，正常玩 10 分钟 | 游戏行为、成就、覆盖层正常；日志无错误刷屏 |

**测试环境**：机器 A、机器 B（不同 Steam 账号），LAN 与手机热点各跑一轮；记录每轮结果到 `docs/test-reports/M2-YYYYMMDD.md`。

## 7. 验收检查单（G2）

- [ ] `ISteamGateway` 实现完成并可切换/注明底层封装；`LobbyService` 不引用任何具体封装命名空间。
- [ ] 测试用例 L-01 至 L-12 全部通过（附日志/截图）。
- [ ] 大厅键值表与实现一致，没有未登记键；连续操作下写入频率符合 §3.2。
- [ ] 版本不符、满员、僵尸大厅、房主丢失均有明确 UI 提示与原因码。
- [ ] 关闭模组或离线模式下，Steam 初始化与游戏自身功能无回归；插件退出时不会关停游戏持有的 Steam。
- [ ] 公开/好友可见性、邀请对话框、`+connect_lobby` 三种入口均实测；覆盖层被禁用时有降级提示（可手动在 Steam 设置关闭覆盖层测试）。
- [ ] 代码评审通过；00/04 文档中的 D-06、Q 项与 R04/R08 状态已更新。

## 8. 常见问题

| 现象 | 可能原因 | 处置 |
|---|---|---|
| 创建/搜索回调永不返回 | 没泵回调 / 游戏已关停 Steam / 生命周期错 | 确认 `Pump()` 每帧且只调一次；检查 E4 结论；日志记录回调到达 |
| 搜索列表为空但大厅存在 | 大厅被设为不可加入/状态不是 lobby/过滤器不匹配/距离过滤 | 对照 Steam 文档；调试 UI 显示本地写入的键值；尝试去掉距离过滤 |
| `JoinLobby` 返回 Full/DoesntExist | 大厅已满或刚被关闭 | 映射到 `LobbyFull`/`LobbyClosed` 提示；刷新列表 |
| 邀请对话框不弹 | Steam 覆盖层被禁用/不在大厅中 | 降级为复制大厅 ID；检查 `IsOverlayEnabled` |
| `+connect_lobby` 未触发 | 参数解析错误/游戏未到主菜单/已过期 | 打印完整命令行参数；在主菜单就绪后重试一次；检查 lobbyId 是否为 64 位十进制 |
| 房主退出后列表仍显示大厅 | 房主异常退出导致所有权转移 | 客人侧 owner 检查 + 不展示 owner≠io_host 的条目；指导用户升级到修复版本 |
| 某回调把状态打回旧值 | 取消/重复操作后的迟到回调 | 用 generation 计数丢弃过期请求；所有状态迁移集中在一个方法中 |
