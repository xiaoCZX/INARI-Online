# v27 召集与落地回执

房主与客人均需协议 v27，Pump 版本为 3。握手拒绝 v26。召集维持一条有效邀请，房主在 15 秒内记录每个已送达玩家的 Pending、Accepted、Declined、Expired 或 Unavailable 状态。房主是收件人时计入送达数。全部进入终态、到期或发起人取消时关闭邀请。

房主从当前可玩的关卡和近期客人姿态选择 BOSS 目标。客人须在档、可见且存活，场景名和哈希相符，姿态年龄最多 1.5 秒。主动前往按 P0 至 P3 的顺序选择目标。

## 控制消息

消息首字节为下表 ID。整数和浮点数采用小端编码，场景名采用 u16 字节长度前缀的 UTF-8，最多 64 字节。消息须完整消费，RoundId 与当前回合匹配。

| 消息 | 方向 | ID | 字段顺序 |
| --- | --- | --- | --- |
| GatherInvite | 房主 → 收件人 | 0x61 | RoundId u32、InviteId u32、Summoner u8、RemainingMs u16 |
| GatherResponse | 客人 → 房主 | 0x62 | RoundId u32、InviteId u32、Accept bool。发起人发送 false 取消自己的邀请。 |
| GatherResolved | 房主 → 全员 | 0x63 | RoundId u32、InviteId u32、Responder u8、Accepted bool、Teleported bool、X f32、Y f32、Reason u8、SceneName |
| GatherTeleport | 房主 → 执行传送的客人 | 0x7E | RoundId u32、TransferId u64、InviteId u32、SceneName、X f32、Y f32 |
| GatherArrival | 客人 → 房主 | 0x7F | RoundId u32、TransferId u64、Landing u8、AvatarSequence u16、SceneName、X f32、Y f32 |
| GatherStarted | 房主 → 发起召集的客人 | 0x80 | RoundId u32、InviteId u32、Recipients u8 |

- InviteId 从 v26 的 u8 扩为 u32。InviteId 为 0 表示主动前往 BOSS。TransferId 由房主分配，非零且按回合与连接核对。
- Landing 为 Failed（0）、ArrivedTarget（1）或 FallbackSpawn（2）。成功回执包含实际场景和坐标。失败回执的场景、坐标和姿态序号为空或零。
- Reason 为 Accepted（0）、Declined（1）、Expired（2）、GoToBoss（3）、Failed（4）、FallbackSpawn（5）、Cancelled（6）、Completed（7）、TimedOut（8）或 Unavailable（9）。Expired、Cancelled、Completed 用 Responder 255 关闭整条邀请。其他结果只结束对应收件人的提示。Teleported 为真时坐标为实际落点。
- 房主等待回执期间暂停该代理的姿态更新。成功后使用落点，并以 AvatarSequence 丢弃落地前的姿态。客人同场景失败回滚到原位，跨场景重试后可在目的场景默认出生点落地。客人本地最多等待 35 秒，房主最多等待回执 42 秒。失败和超时结束等待并恢复常规姿态流。

[死亡等待与召集手工验证](../tests/InariOnline.Tests/DeathGather.manual.md)
