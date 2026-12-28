# M8 SOP · 语音与社交体验

| 项 | 内容 |
|---|---|
| 目标 | 基于 Steam Voice 实现按键说话、房主星型转发的游戏内语音；完善大厅/游戏内 UI，使整个联机流程对普通玩家可用 |
| 依赖 | M3（SNS 泳道可用）、M5（UI 挂点、玩家列表）；可在 M6/M7 期间并行开发，最终在 M9 前合入 |
| 预计投入 | 5–7 人日 |
| 产出 | `VoiceService`（采集/分包/收发/重组）、`VoiceRouter`（房主转发）、`VoiceReceiver`/`VoicePlayback`（抖动缓冲与播放）、语音控制与设置、正式大厅 UI 与 HUD |
| 验收 | 双人/三人语音清晰可懂、延迟可接受；静音/按键说话/音量有效；大厅从创建到开始游戏的全流程无需调试面板即可完成 |

> Steam Voice 的边界再强调一次：`StartVoiceRecording` / `GetAvailableVoice` / `GetVoice` 只负责采集与压缩，`DecompressVoice` 只负责解码；**压缩帧的传输完全由我们负责**。不要期待调用 API 后对方就能听到。

## 1. 语音数据通路

```
本地麦克风 → Steam 采集/Opus 压缩 → GetVoice → VoicePacket(≤900B 分片) ──SNS 泳道1, UnreliableNoDelay──► 房主
                                                                                           │
房主校验 sender/length/限速 ──► 转发给除发送者外所有客人（泳道1）；房主自己的语音直接发所有客人
                                                                                           ▼
客人 VoiceReceiver：按 sender 抖动缓冲 → 重组 → DecompressVoice(PCM s16 mono, optimal rate) → 环形缓冲 → OnAudioFilterRead → AudioSource
```

- 语音**不走 LiteNetLib 隧道**：它是 SNS 连接上的泳道 1 不可靠消息，与泳道 0 的隧道互不阻塞。
- 每个客人到房主只有一条 SNS 连接；语音与隧道共用它，减少连接维护成本。
- **按泳道分发**：每条 SNS 连接只能有一个接收者调用 `ReceiveMessagesOnConnection`。M3 的泵在收包时读出 `lane`：`lane == 0` 交给隧道转发，`lane == 1` 入队给 `VoiceRouter`/`VoiceReceiver`，其他泳道忽略。不要让 M3 泵与 M8 语音模块各自去读同一个连接。

## 2. 实现步骤

### 2.1 协议与分片（0.5 天）

SNS 泳道 1 使用独立的 `VoiceProtocol`，**不占用 LNL 的 `MsgId` 编号空间**（LNL 的 0x50 是 `RejoinRequest`，两者互不相干）：

```
VoicePacket {
  u8  version = 1;
  u8  kind;            // 0=Opus 帧完整, 1=分片
  u8  flags;           // bit0=起始说话, bit1=结束说话, bit2=静音帧（VAD 占位，可选）
  u64 frameId;         // 每说话者单调递增
  u16 seq;             // 采样帧序号（每帧 +1，用于抖动缓冲与丢帧检测）
  u16 fragIndex;       // kind=0 时为 0
  u16 fragCount;       // kind=0 时为 1
  u16 payloadLen;      // ≤ 900
  byte[payloadLen] payload;
}
```

- 一次 `GetVoice` 的压缩块 > 900 字节时切分为 `kind=1` 的多个分片（相同 `frameId/seq`，不同 `fragIndex`）；接收端在 100 ms 内收齐后拼接，缺片则丢弃整帧。
- 单包总长 ≤ 1024 字节；每说话者发送上限约 100 包/秒（令牌桶），超出丢弃并计数。
- 上界：`payloadLen ≤ 900`、`fragCount ≤ 32`；读取时校验。

### 2.2 采集 `VoiceCapture`（1 天）

```csharp
public sealed class VoiceCapture {
    private readonly byte[] _buf = new byte[8192];
    private bool _recording;
    private ulong _frameId;
    private ushort _seq;

    public void Tick(bool pushToTalkHeld, bool voiceActiveMode, float dt) {
        bool want = VoiceEnabled && !SelfMuted && (pushToTalkHeld || VadActive());
        if (want && !_recording) { _steam.StartVoiceRecording(); _recording = true; SendFlag(flagStart); }
        if (!want && _recording) { _steam.StopVoiceRecording(); _recording = false; }

        // 松开后仍需继续轮询，直到没有更多数据（Steam 会多录一小段尾音）
        for (int guard = 0; guard < 8; guard++) {
            var avail = _steam.GetAvailableVoice(out uint compressedBytes);
            if (avail != VoiceResult.OK || compressedBytes == 0) break;
            var got = _steam.GetVoice(_buf, out uint written, out bool speakerActive);
            if (got != VoiceResult.OK || written == 0) break;
            Emit(_buf.AsSpan(0, (int)written));       // 分片并通过当前连接的泳道 1 发送
            if (!_recording && !HasMoreVoice()) break;
        }
    }
}
```

- 按键：默认 `V`（`Voice.PushToTalkKey` 可配，注意避开游戏自身按键；在 UI 设置里可改键）；可选“语音激活”（简单能量阈值 + 静音保持 200 ms，v1 默认关闭，配置项预留）。
- 说话状态：`_recording` 为真时通过控制消息或语音包头让房主知道，用于 HUD “说话中”指示；简化做法：接收端按最近 300 ms 内是否收到某 sender 的语音包判断。
- 本地自听（可选开关，默认关）：把本地 PCM 以低音量播放，用于麦克风测试界面。

### 2.3 发送与房主转发 `VoiceRouter`（1 天）

- 发送路径：
  - 客人：当前与房主 `ISteamGateway` 连接的泳道 1 发送 `VoicePacket`（`UnreliableNoDelay`）。
  - 房主：自己的语音直接写入每个客人的连接泳道 1。
- 房主接收循环（主线程 `NetRunner.Update` 或泵线程安全队列，二选一并在 M3 已验证的线程模型上实现）：
  1. 对每条客人连接收取泳道 1 消息；校验长度与 `version/kind/fragCount`。
  2. 以连接对应的 `PlayerId` 作为 `senderId`（**不信任包内自带的 sender**），把 `senderId` 写回 2 字节头后再发给其他客人（或让 `VoicePacket` 头带 `senderId`，由房主填写）。
  3. 令牌桶限速（每 sender 约 100 包/秒、每包 ≤ 1024 字节）；超限丢弃并计数，不踢人（连续严重超限可记录告警）。
  4. 转发给除发送者外的所有已连接、已 `InGame` 的客人；若某连接队列返回 `LimitExceeded/Ignored`，直接丢弃该语音包（实时语音丢了就丢了）。
- 解码与游戏状态无关：大厅阶段默认不转发语音（或允许？v1 限定 `InGame` 与 `Loading` 可语音，大厅阶段可听但不发，减少大厅调试复杂度；按产品确认）。

### 2.4 接收、抖动缓冲与解码 `VoiceReceiver`（1.5 天）

```csharp
public sealed class VoiceReceiver {
    // 按 senderId 独立维护：重组缓冲（最多 32 个未完成 frameId）、抖动缓冲（按 seq）、去重窗口
    public void OnPacket(VoicePacket pkt, long nowMs);
    public bool TryDequeue(long renderTimeMs, out PcmChunk pcm);   // 取出到期的完整帧
}
```

- 重组：同 `frameId` 的分片在 100 ms 内收齐后放入抖动缓冲；`kind=0` 直接进入。
- 抖动缓冲：
  - 维护 `nextSeq` 与字典/环；目标深度默认 80 ms（可配 40–150 ms），按 `seq` 排序，渲染时刻 = 最新到达的帧序号时间 − 目标深度。
  - 迟到超过 200 ms 或 `seq` 过旧的帧丢弃；`seq` 跳跃表示丢帧，直接跳到新帧继续播放（不做复杂 PLC，最多重复/淡出上一帧几毫秒避免爆音）。
  - 自适应：每秒统计丢包率，> 5% 时目标深度 +20 ms（上限 150 ms），< 1% 持续 10 s 则逐步回落；在 HUD/日志中可见。
- 解码：`DecompressVoice(compressed, len, pcmBuf, out written, optimalRate)`；`optimalRate` 启动时用 `GetVoiceOptimalSampleRate()` 获取一次（如果封装提供；否则 48000）。输出为单声道 s16 PCM。
- 解码在主线程执行还是音频线程？Steam API 调用应在主线程（与回调一致）；把解码后的 PCM 块推入播放环形缓冲即可。若主线程解码耗时明显（剖析确认），再做解码缓冲池优化。

### 2.5 播放 `VoicePlayback`（1 天）

- 每个远端说话者一个 `AudioSource`（`spatialBlend=0`，`loop=true`，`volume` 由用户设置与总音量决定，`priority` 适中），挂 `VoicePlayback : MonoBehaviour`，实现 `OnAudioFilterRead(float[] data, int channels)`：
  - 从 `PcmRingBuffer` 读取交错前的单声道样本；若为立体声输出则复制到双声道；
  - 样本是 `short` → 归一化到 `float`（`/ 32768f`）；环形缓冲空时写 0（静音）而不是阻塞；
  - 本地静音（按玩家静音/总静音）在写入环形缓冲前或通过 `AudioSource.mute` 处理；建议按玩家静音时直接不再解码/入队。
- 用一个循环的静音 `AudioClip`（`AudioClip.Create("voice", 1, 1, rate, false)` 或 1 秒静音循环）驱动 `AudioSource` 持续播放；无论有没有语音都在播静音，避免频繁 `Play/Stop` 造成爆音和开销。
- 初始化时机：首次收到某玩家语音时创建；玩家离开/静音时清空缓冲并停用。`OnDestroy` 释放 `AudioClip`。
- 采样率：`AudioClip` 创建使用 `optimalRate`，Unity 输出层会自动重采样到设备采样率；若 `OnAudioFilterRead` 直接写 `data`，则按 `AudioSettings.outputSampleRate` 做线性重采样或让 `AudioSource` 负责（`OnAudioFilterRead` 拿到的 `data` 就是输出采样率，需要自己重采样，不能直接用 48 kHz 假设）。**两种实现二选一**：推荐用 `AudioClip.Create` + `PCMReaderCallback`/`OnAudioFilterRead` 时明确输出采样率并做线性重采样；在实现笔记中写清所选路径。

### 2.6 控制、设置与 HUD（1 天）

- 按键：按住说话（默认 V，可改）；自己静音（默认 M 或面板按钮，避开游戏已有按键）；F9 调试面板不影响。
- 设置页（游戏内覆盖菜单或联机大厅设置）：
  - 语音开关、按键说话/语音激活、输入设备说明（Steam Voice 使用系统默认麦克风，不能选设备，需在 UI 说明）、总音量、每玩家音量与静音（列表中每位队友一行：静音按钮 + 音量滑条）、本地自听测试按钮与麦克风电平指示（用 `GetAvailableVoice` 返回的字节数/是否 active 近似）。
- HUD：队友列表旁显示喇叭图标（说话中 300 ms 内收到包）、静音标记、断线标记；自己说话时显示麦克风指示。
- 所有设置持久化到 BepInEx 配置（`Voice.Volume`、每玩家音量按 SteamID 存于本地文件 `BepInEx/config/inari.online.voice.json`，不写入大厅数据）。

### 2.7 正式大厅与社交 UI（1–1.5 天）

在 M2 的调试面板基础上，用 IMGUI 或轻量 uGUI 做**面向玩家**的界面（不需要美术资源，但布局清晰、键鼠与手柄可操作；若手柄操作成本高，至少保证键鼠完整可用并在 UI 标注）：

| 界面 | 必备元素 | 验收 |
|---|---|---|
| 主菜单入口 | “在线合作”按钮；Steam 未就绪时禁用并显示原因；“邀请已收到/正在加入”状态 | 从主菜单进入/返回不破坏游戏原有菜单 |
| 大厅（房主） | 大厅 ID 可复制、邀请好友、成员卡片（昵称/槽位/准备/加载/连接质量）、人数与难度设置、开始游戏、关闭大厅、提示“等待所有玩家准备” | 全程无需 F9 即可完成建房→邀请→开局 |
| 大厅（客人） | 成员列表、准备/取消、离开、版本不符/满员提示 | 同上 |
| 浏览/加入 | 刷新、列表项（房主昵称、人数、连接质量/延迟未知时显示“-”）、加入 | 仅当使用公开大厅时需要；FriendsOnly 下可隐藏 |
| 游戏内覆盖菜单 | 继续、语音设置、离开会话（客人）/结束会话（房主）、邀请好友（若允许迟到加入）、连接状态 | 不冻结世界；不调用原生回主菜单逻辑 |
| 错误与状态提示 | 连接中（直连/中继协商）、重连倒计时、房主离开、被踢、版本不符、Steam 覆盖层不可用等 | 每种错误都有可读文案与下一步建议 |

- UI 文案做中英双语（按 `Application.systemLanguage` 或配置），至少简中 + 英文；文本集中在 `UiStrings`。
- 手柄导航：如果时间不允许完整手柄导航，至少保证所有联机功能可用鼠标键盘完成，并在发布说明中注明。

## 3. 测试用例

| 编号 | 场景 | 预期 |
|---|---|---|
| V-01 | 采集与收发 | 双人按键说话：对方 300 ms 内出现说话指示并听到语音；松开后尾音完整、无长静音 |
| V-02 | 中继路径 | 强制 SDR 中继下语音仍可懂；RTT p95 记录在报告 |
| V-03 | 三人混音 | 1 房主 + 2 客人同时说话：三人都能听到另外两人，互不串音，无爆音/明显卡顿 |
| V-04 | 丢包/抖动 | 模拟 3%/5% 丢包、±30 ms 抖动：语音只出现轻微断续，不卡死、不爆音；抖动缓冲能自适应 |
| V-05 | 分片 | 人为把 `GetVoice` 块调大/构造 > 900 字节压缩块：分片与重组正确；丢一片整帧丢弃且无崩溃 |
| V-06 | 静音与控制 | 自己静音后对方无语音；按玩家静音后本地听不到该玩家但其他人仍能听到；音量滑条生效 |
| V-07 | 非 InGame | 大厅/加载/断线重连期间不发送也不播放过时语音；重连后恢复正常 |
| V-08 | 长时间 | 语音开启 60 分钟：无内存增长、无 AudioClip/AudioSource 泄漏、GC 无明显增加 |
| U-01 | 新玩家全流程 | 未看过文档的测试者仅凭 UI：主菜单 → 邀请 → 加入 → 准备 → 开局 → 语音 → 退出，无需 F9 或看日志 |
| U-02 | 错误路径 | 版本不符、满员、房主离开、被踢、覆盖层关闭：每种都有清晰提示 |
| U-03 | 单机回归 | 不进联机时语音组件不创建 `AudioSource`、不采集、不占用麦克风；配置与按键不干扰单机 |

## 4. 验收检查单

- [ ] V-01 至 V-08、U-01 至 U-03 全部通过并记录在 `docs/test-reports/M8-*.md`，附录音/录屏（语音主观质量至少 2 人评审）。
- [ ] 语音包最大尺寸、分片上限、限速、异常包处理有单元测试；房主不信任包内 sender 字段。
- [ ] 语音开关/PTT/静音/音量/每玩家设置持久化且默认值符合配置文档；不使用麦克风时（关闭语音、单机、大厅前）不启动采集。
- [ ] 语音走 SNS 泳道 1，不占用 LiteNetLib 通道、不影响快照/输入带宽（对比开启/关闭语音的统计）。
- [ ] UI 文案中英双语；Steam 覆盖层禁用时邀请按钮降级为复制大厅 ID 并提示。
- [ ] 04 文档中 Q-06 有结论；R09 状态更新；02 文档 §11 与配置表回填最终参数。
- [ ] 合入后 M5/M6/M7 的关键回归用例重跑通过（尤其是输入按键冲突与主菜单流程）。

## 5. 常见问题

| 现象 | 可能原因 | 处置 |
|---|---|---|
| 对方听不到但说话指示亮 | 泳道号/包格式在房主转发时丢失 sender；或房主未转发给第三人 | 核对 `VoicePacket` 头字段与转发循环；三人用例复测 |
| 语音有规律卡顿 | 抖动缓冲目标过小 / 网络抖动大 / 主线程解码卡顿 | 提高目标深度、自适应调参；剖析解码耗时并考虑缓存 |
| 松开按键后丢尾音 | 立即停止轮询 `GetVoice` | 继续轮询直到 `NoVoice`（Steam 停止录制后仍会产出尾音） |
| 没有麦克风或权限被拒 | `GetAvailableVoice` 一直无数据 | UI 显示“未检测到麦克风/无权限”；不影响其他功能 |
| 播放有爆音/咔哒声 | 缓冲欠载时突然停止/重启，或直接拼接 PCM | 持续播放静音循环；欠载补零；必要时在帧边界做 2–5 ms 淡入淡出 |
| `OnAudioFilterRead` 没声音 | 采样率不匹配/未挂到有 `AudioSource` 的对象/未 Play | 明确使用输出采样率重采样并创建循环 clip，确保 `AudioSource.Play()` |
| 按键说话误触 | 默认键与游戏动作冲突 | 设置里可改键；冲突检测与提示；默认避开已用按键 |
| 单机时游戏弹出麦克风占用提示 | 语音组件在 `Offline` 下仍初始化了 Steam Voice | 懒初始化：仅 `InGame` 的联机会话且 `Voice.Enabled` 时启动 |
