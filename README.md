<div align="center">

# INARI Online

### 把《INARI: The Seven Daughters》变成可好友联机的合作动作冒险

<p align="center">
<img src="https://img.shields.io/badge/Unity-6000.3.9f1-222222?style=flat-square&logo=unity&logoColor=white" alt="Unity 6000.3.9f1" />
<img src="https://img.shields.io/badge/BepInEx-5-7044a2?style=flat-square" alt="BepInEx 5" />
<img src="https://img.shields.io/badge/Windows-64--bit-0078D6?style=flat-square&logo=windows" alt="Windows 64-bit" />
<img src="https://img.shields.io/badge/Steam-P2P%20%2F%20SDR-1b2838?style=flat-square&logo=steam&logoColor=white" alt="Steam P2P and SDR" />
<img src="https://img.shields.io/badge/合作-最多%204%20人-36a269?style=flat-square" alt="最多 4 人合作" />
<img src="https://img.shields.io/badge/界面-四语-dc5264?style=flat-square" alt="四语界面" />
<img src="https://img.shields.io/badge/非官方-社区模组-e89b45?style=flat-square" alt="非官方社区模组" />
</p>

</div>

一款为原版单机动作游戏加入 Steam 好友合作的社区模组。从标题页开房、邀请好友或输入加入码，最多四位玩家可以一起探索、看剧情、打怪、挑战 Boss，还能边玩边语音聊天。

🌾 **带上朋友重新出发**

你的好友可以加入同一场冒险，一起穿越场景、追上队伍、分享战斗与剧情。房间、语音和合作规则都从游戏内的 **F8 联机面板**操作。

## 三步开始合作

1. **准备游戏**　双方通过 Steam 安装受支持的 INARI Playtest 游戏构建。
2. **安装模组**　双方将完整测试包 `INARI-Online-0.1.1-playtest.zip`（协议 v27 / Pump v3）解压到各自的游戏目录。包内附带 BepInEx 5.4.23.5 x64、模组插件和 Zpix 位图图集。alpha-0.1.0 仍可与 alpha-0.1.1 双向游玩普通战役。
3. **邀请好友**　从 Steam 启动游戏，按 `F8` 建房、邀请好友或输入加入码，随后一起进入冒险。

<p align="center">
<a href="docs/USAGE.md"><strong>使用说明与功能介绍 →</strong></a>
　<a href="tools/pack/README-安装说明.md"><strong>安装说明 →</strong></a>
　<a href="PRIVACY.md"><strong>隐私说明 →</strong></a>
　<a href="THIRD-PARTY-NOTICES.md"><strong>第三方组件与许可 →</strong></a>
</p>

## 一起玩，体验会更完整

### 🏠 开房与联机

- 房间可以公开或私密，也可以设置密码。

- 可以邀请 Steam 好友，或复制加入码。公开大厅会显示房间和当前人数。

- 队伍最多支持四人（房主加三位客人），默认开放四个房间名额，房主可调低新房间上限，并可允许好友迟到加入。

- 遇到短时断线，模组会自动尝试重连。

- 房主可以踢出玩家。被踢的玩家重新申请加入时，房主有 10 秒通过 `Y` 或拒绝 `N`。

- 申请通过后，该玩家在本次房间无需再次申请。

- 房主从联机面板离开时，房间按 `P1 → P2 → P3` 的顺序移交给首位符合条件的客人。无人可接管时，房间关闭。

### 🧭 四人一起冒险

- 客人在自己的电脑上独立操作角色。房主能看到客人角色，客人也能看到房主的角色镜像。

- 角色位置、朝向与动画随冒险同步，包含移动、攻击、瞬移、爬墙和天花板姿态。

- 加入游戏时会衔接到房主所在场景。

- 客人可看到同场景中的其他队友；房主可看到所有已进入游戏的客人。

- 需要召集队友或前往 Boss 战时，可以在不同场景间安全传送。

- 客人使用临时存档 **#99** 加入联机，不覆盖本地存档。

- 关闭剧情同步后，客人保留自己的剧情与能力进度。

- 房主结束当前存档时，队友会一起回到标题页并留在房间等待下一局。

### 📖 剧情与成长

- 剧情与房主同步默认关闭。开启后会在客人加入时同步房主剧情、能力解锁和重生点，并传送到房主位置。

- 关闭时客人将自己最新的本地存档复制到临时存档 #99 并保留自身进度；没有本地存档时使用全新临时档。客人仍会对齐房主场景和位置。

- 房主可开启全员共同剧情，队友都能看到等待进度和倒计时。全员触发同一剧情后一起播放，等待超时后已触发的玩家可各自播放。

- **死亡模式 1**以观战等待为主，等待新的重生点或全队阵亡后的统一复活。

- **死亡模式 2**在上一重生点复活，并加入逐次增加的死亡惩罚。

- 全队阵亡后统一复活。

- 可以召集掉队队友。落后者可查看差距和剩余次数，追赶至队伍最新的重生点。房主也可启用强制追赶传送。

### ⚔️ 并肩战斗

- 房主可从标题页开启独立首领战，已连接的客人随房主进入挑战、重试或换关。首领战联机仍在实机验证阶段，操作见[使用指南](docs/USAGE.md#独立首领战测试中)。

- 敌人和 Boss 的战斗状态由房主侧同步。

- 客人的攻击会在房主世界结算，敌人与 Boss 命中客人也会造成伤害。

- 房主可调整合作平衡，为队伍人数增加怪物血量与韧性。

- 苦无保留玩家归属和标记引爆资格。投掷苦无及苦无闪现的画面效果也会同步给队友。

### 🎙️ 语音与界面

- Steam 语音支持按住说话，语音默认关闭。

- 可以静音自己、调整队友音量或单独静音，并通过语音 HUD 查看发言状态。

- 界面支持简体中文、日本語、한국어和 English，默认跟随游戏语言，也可在联机设置中切换。

- 按 `F8` 打开联机面板，查看留言板、设置分页和房间状态。

- 合作战斗沿用原版手柄操作，也能用手柄操作联机面板、按住说话和输入文字。
- 支持中文、日文和韩文 IME 输入，其他玩家端可见投掷并钉附在场景或实体上的苦无。

- 队友头顶显示名字与连接信号，发送的留言也会成为角色头顶气泡。

## 当前状态

- 这是玩家社区制作的 **Alpha / Playtest 联机模组**。请先确认游戏构建已登记且受支持，当前确认的目标环境为 Unity `6000.3.9f1` 与 BepInEx 5。
- 部分合作表现仍在 Playtest 中测试与打磨。双方安装的游戏构建和模组版本需要匹配。
- 当前不提供 PvP、专用服务器或云存档同步。

## 社区与许可

INARI Online 是《INARI: The Seven Daughters》的非官方粉丝社区模组，与 **1HP STUDIO、Devolver Digital 或 Valve 均无隶属关系**。项目不包含游戏文件或 Valve 原生库。

Zpix v3.3.0 位图图集和授权说明随测试包附带。个人和教育项目可免费使用 Zpix，商业使用需作者授权。发布预烘焙图集前须另行取得作者对转换和分发的许可。[Zpix 字体说明](assets/fonts/README.md)

第三方组件和各自许可见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。项目会使用 Steam 提供的联机与语音功能，收集和保存的信息见 [PRIVACY.md](PRIVACY.md)。

发现问题、想法建议或希望一起完善模组，欢迎前往 [GitHub Issues](https://github.com/xiaoCZX/INARI-Online/issues) 反馈。

<p align="center"><sub>与好友一起，走进稻荷之刃的冒险。</sub></p>
