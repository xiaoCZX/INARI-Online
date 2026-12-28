# INARI Online — 《稻荷之刃：七皇女》联机模组工程文档

> 非官方模组项目文档 · 版本 0.1（规划稿）· 2026-12-28
>
> 游戏：**INARI: The Seven Daughters**（1HP STUDIO / Devolver Digital）
> 目标：基于 BepInEx + Steamworks + LiteNetLib，为这款纯单机游戏加装“Steam 大厅 + 主机权威”的 P2P 联机合作模式。

## 先说结论

1. **整体可行，但属于“有条件可行”**：网络层（Steam 大厅、好友邀请、P2P 中继、语音）都有官方 API，且有可复用的社区先例；真正的工作量和风险在**把纯单机游戏改造成主机权威模拟**，而不是 Steam 接入。
2. **一个必须先纠正的技术认知**：LiteNetLib 不能直接“跑在 Steam 中继上”。Steam 的 P2P/中继（`ISteamNetworkingSockets`）不暴露原始 UDP 套接字。推荐做法是**本地回环 UDP 隧道（loopback pump）**：LiteNetLib 仍然端到端负责可靠性、分片、排序与心跳，它的每个 UDP 数据报被 1:1 塞进 Steam 的不可靠消息里，由 Steam 完成打洞或 SDR 中继。社区项目 BannerlordCoop 已用同一思路落地（见 [Issue #1668](https://github.com/Bannerlord-Coop-Team/BannerlordCoop/issues/1668)）。
3. **推荐的 v1 范围**：2 人（可扩展 4 人）**合作闯关**，好友/不公开大厅，房主权威，支持邀请、断线重连、Steam 语音。**不做** PvP、专用服务器、房主迁移、公开匹配排名。一击即死的动作游戏里，PvP 对延迟和公平性极不友好，且房主权威天然让房主占优。
4. **下一步不是写网络代码，而是执行 M0 侦察**：确认 Unity 后端（Mono / IL2CPP）、Steam 封装与 SDK 版本、玩家控制器能否被克隆并注入输入。M0 的 G0 门禁不过，后续排期与方案都要调整。

## 当前进度（2026-12-28，真实游戏内已验证）

- **M0 侦察完成**：Unity **6000.3.9f1 · Mono**；游戏逻辑集中在 `Inari.Runtime.dll`；自带 **Steamworks.NET 2025.165.0（SDK 1.65）**；AppID `5573140`。BepInEx `5.4.23.5` 实测可加载，详见 [docs/recon/00-recon-report.md](docs/recon/00-recon-report.md)。
- **版本门禁**：已生效。当前构建指纹 `242d918f09f6c2ed…` 命中白名单；不在白名单的游戏构建将禁用联机入口（单机不受影响），联机双方必须指纹完全一致。
- **记号归属与引爆资格**：房主补丁 4/4 应用成功；上限 3 个、全队共享；A 打 2 个 + B 打 1 个 → A、B 均可引爆全部，C 不能；超时/引爆后清空归属。
- **联机链路**：Steam 附着、创建 2 人好友大厅、`CreateListenSocketP2P`、中继就绪、回环数据报泵 + LiteNetLib 隧道启动均已实测；客人侧 `ConnectP2P/ClientPump` 已实现并通过内存模拟链路测试，**尚待双账号实机验证**。
- **像素风 UI + Zpix 字体**：F9 诊断面板、F8 联机大厅面板；字体 `Zpix` 已成功加载。**注意 Zpix 许可**：个人/教育免费，商业使用需向作者付费授权（见 [assets/fonts/README.md](assets/fonts/README.md)）。
- **规则层（Core，已单测，游戏内执行待接入）**：默认模式 2（上一重生点复活）+ 死亡惩罚（3s 起每次 +2s，上限 30s，新重生点重置）；追赶传送默认开启（落后 ≥2 个重生点可传到最新重生点，每人每小时 3 次，可选每存档次数/强制倒计时，默认不强制）；联机平衡默认关闭（开启后可选固定值或每多 1 人增幅，分别作用于怪物血量/韧性条）。
- **尚未实现**：第二玩家角色克隆与输入接管、世界/敌人同步、死亡/追赶传送/联机平衡在游戏内的实际执行、Steam Voice、重连。**当前还不能双人一起打怪**；详见 [docs/05-implementation-status.md](docs/05-implementation-status.md)。
- **M4 已完成**：协议编解码、Host/Client 会话状态机、输入缓冲、基线重组、快照/事件；测试 **78 通过 / 0 失败**。
- **M5 进行中**：本地输入采样、网络输入注入、客人角色克隆服务与 `F7` 克隆实验（关卡内按 `F7` 生成脚本驱动的 P1 克隆，`F6` 清除；`Debug.AutoExperimentClone` 可自动触发）；用户实机截图已确认克隆体可见并能移动/攻击。客人本地权威门、预测纠偏、真实网络接入与单玩家硬编码访问点修正尚未完成。
- **像素 UI**：Zpix 位图图集渲染（无需安装字体），20/36px 大字；界面默认隐藏，左上角半透明“联机 F8”按钮或 F8 打开大厅，F9 打开诊断。支持 UI 内好友邀请（`InviteUserToGame`，不依赖 Steam 覆盖层）、复制/输入加入码。
- 详见 [docs/05-implementation-status.md](docs/05-implementation-status.md)。

## 文档地图

| 文档 | 内容 |
|---|---|
| [docs/01-feasibility.md](docs/01-feasibility.md) | 调研与可行性分析：事实基线、选型对比、逐项评估、关键发现、合规 |
| [docs/02-architecture.md](docs/02-architecture.md) | 总体架构与详细设计：分层、Steam 大厅、隧道传输、协议、同步模型、适配层、语音 |
| [docs/03-implementation-plan.md](docs/03-implementation-plan.md) | 实施计划与批次总览：依赖图、排期、人力、完成定义、测试矩阵 |
| [docs/04-risk-register.md](docs/04-risk-register.md) | 风险登记册与技术决策记录（ADR） |
| [docs/05-implementation-status.md](docs/05-implementation-status.md) | 实现进度、已验证结果、规则默认值与下一步 |
| [docs/06-待测试清单.md](docs/06-待测试清单.md) | 待测试项清单（按场景/编号，明早逐项测试用） |
| [docs/recon/](docs/recon/) | M0 侦察报告与真实符号表 |
| [docs/sop/](docs/sop/) | M0–M9 每批次的操作规程（SOP） |

### 批次与 SOP 索引

| 批次 | 主题 | 预计投入 | 关键交付 / 门禁 | SOP |
|---|---|---|---|---|
| M0 | 侦察与可行性门禁 | 4–5 人日 | 侦察报告、技术选型定稿、G0 | [M0-recon-and-gate.md](docs/sop/M0-recon-and-gate.md) |
| M1 | 工程骨架与基础设施 | 3–4 人日 | 可加载插件、构建与部署脚本、CI | [M1-project-skeleton.md](docs/sop/M1-project-skeleton.md) |
| M2 | Steam 会话层：大厅、邀请、成员 | 6–8 人日 | 双账号可创建/搜索/邀请/加入 | [M2-steam-lobby.md](docs/sop/M2-steam-lobby.md) |
| M3 | LiteNetLib–Steam 隧道传输 | 8–10 人日 | 直连与中继两种路径下 IM 收发通过 | [M3-litenetlib-steam-tunnel.md](docs/sop/M3-litenetlib-steam-tunnel.md) |
| M4 | 协议层与主机权威网络核心 | 6–8 人日 | 无游戏依赖的机器人联调通过 | [M4-protocol-and-netcore.md](docs/sop/M4-protocol-and-netcore.md) |
| M5 | 角色、输入与本地预测 | 10–15 人日 | 双人测试房间跑跳打同步 | [M5-player-and-input-sync.md](docs/sop/M5-player-and-input-sync.md) |
| M6 | 世界实体与战斗同步 | 12–18 人日 | 可双人打通一个完整 Boss | [M6-world-and-combat-sync.md](docs/sop/M6-world-and-combat-sync.md) |
| M7 | 游戏流程、重生与断线重连 | 7–10 人日 | 试玩版全流程 + 重连通过 | [M7-flow-respawn-reconnect.md](docs/sop/M7-flow-respawn-reconnect.md) |
| M8 | 语音与社交体验 | 5–7 人日 | 语音可用、大厅 UI 完整 | [M8-voice-and-social.md](docs/sop/M8-voice-and-social.md) |
| M9 | 加固、性能与发布 | 8–10 人日 | 发布候选包与发布检查单 | [M9-hardening-and-release.md](docs/sop/M9-hardening-and-release.md) |

> 合计约 70–95 人日（1 名有经验的开发者约 14–19 周；2 人并行约 11–13 周）。估算基于“试玩版 3 个 Boss、2 人合作”的范围，不含美术与本地化。

## 范围边界（v1）

- 平台：Windows x64、Steam 正式版客户端；游戏需通过 Steam 启动并拥有对应 App（试玩版 `5573140`，正式版 `3910680`）。
- 拓扑：星型，玩家房主即服务器；1 房主 + 1–3 客人（首发验证 2 人，架构上限 4 人）。
- 连接：默认走 Steam P2P（优先直连，失败自动 SDR 中继）；不要求端口映射。
- 同步：主机权威，客人只发输入；本地移动预测；20 Hz 快照 + 可靠事件。
- 规则：默认死亡模式 2 + 死亡惩罚；追赶传送（默认开、每小时 3 次、不强制）；记号/苦无归属；联机平衡（默认关）。
- 非目标：PvP、专用服务器、房主迁移、跨平台、云存档同步、反作弊、公开匹配排名、观战。

## 事实与来源说明

- 游戏的商店信息（名称、开发商、类型、仅单人、支持语言、App ID）来自 Steam 官方 `appdetails` 接口，查询日期 2026-12-28。
- 游戏当前处于公开测试阶段（Playtest，2026-12-03 上线），正式版尚未发售；**游戏内部结构、版本号和 Steamworks SDK 版本均需在 M0 实地确认**。
- 本文档中所有以 `PlayerController`、`GameManager` 等通用名出现的类型均为**占位名**，M0 侦察后替换为真实符号并记录在 `docs/recon/`。
- 本项目为非官方社区模组，与 1HP STUDIO、Devolver Digital、Valve 均无隶属关系；不分发游戏本体或 Valve 的专有二进制文件。
