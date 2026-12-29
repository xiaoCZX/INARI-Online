# M9 安全与健壮性审计（阶段 1）

日期：2026-12-29 · 协议版本：v14

## 已完成项
- [x] `PacketReader` 所有 `TryRead*` 检查剩余长度；带长度前缀的字节数组/字符串（`TryReadBytesPrefixed` / `TryReadString`）检查最大长度上限；未知 `MsgId`/未知通道直接计入 `UnknownPackets` 丢弃。
- [x] 协议编解码模糊测试：`HardeningTests.Protocol_Decoders_Survive_Random_Mutations_Without_Throwing` 对 20 类核心消息（含快照、实体事件、战斗、受击、姿态、语音、留言、房间规则等）各做 1000 次截断/位翻转/扩长/破坏字节变异（共 20,000+ 次），断言不抛出未处理异常。
- [x] 会话层恶意包模糊测试：`Sessions_Survive_Random_Hostile_Packets_On_All_Channels` 向房主/客人会话随机注入 1500+ 个包（含未知通道），断言会话不崩溃。
- [x] 房主端每对端限频（`HostSession`）：控制 30/s（突发容量 60）、输入 120/s、姿态 120/s、语音 180/s、留言 10/s、状态同步/基线请求 1 次/5 秒；超限丢弃并累计 `RateLimitedPackets`，不踢人。
- [x] 语音中继端限频与 sender 强制重写（`VoiceRouter`，约 120 包/s/人）；分片上限 32、负载 ≤900 字节、包长严格校验。
- [x] 非有限浮点校验与钳制（`ProtocolValidation`）：拒绝 NaN/Infinity；`AvatarStateMsg`（坐标 ±100000、速度 ±10000）、`CombatAttackMsg`（坐标/形状参数钳制、伤害 0–1e6）、`RespawnActivatedMsg`、`PlayerHurtMsg`、`Snapshot` 内玩家/实体坐标速度全部校验与钳制。
- [x] `PumpHello` 校验 SteamID ∈ 大厅成员、lobbyId/nonce/gameBuild 匹配、人数上限；LNL 连接只接受已登记端点与正确 pumpToken；踢人关闭 SNS/LNL 连接并清理。
- [x] 发布包白名单断言（`tools/pack-test.ps1`）：禁止 `steam_api64.dll`、游戏 DLL、`steam_appid.txt`、本机配置与日志；包内附 `THIRD-PARTY-NOTICES.md` 与 `PRIVACY.md`。

## 剩余项（后续批次）
- [ ] 基线分片总数/单分片硬上限与对端待发队列上限复核；
- [ ] 长时间性能/GC/句柄浸泡测试与报告（`docs/test-reports/M9-perf.md`）；
- [ ] 8 小时浸泡、干净机器发布候选安装/卸载冒烟测试；
- [ ] README/CHANGELOG/排障 FAQ 整理与发布检查单签字。
