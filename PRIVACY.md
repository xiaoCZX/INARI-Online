# 隐私与数据说明（INARI Online 模组）

本模组为社区非官方合作联机模组，不收集任何遥测数据，不上传任何日志或统计到第三方服务器。

## 本模组读取的 Steam 信息
- 本地 SteamID、Steam 昵称（用于成员列表、房主权限判断、语音偏好文件名）；
- Steam 大厅数据（房间公开/私密、密码校验值、人数、槽位、游戏构建指纹、协议版本）；
- Steam P2P / SDR（Steam Datagram Relay）用于玩家之间的连接与语音传输（由 Steam 客户端完成）。

## 网络连接
- 联机仅通过 Steam 提供的 P2P/SDR 网络在房间成员之间建立连接（房主星型拓扑）；
- 语音与游戏数据仅在同一房间成员之间传输，不经过本模组作者的服务器；
- 不使用任何第三方统计、广告或追踪服务。

## 本地保存的文件
- `BepInEx/config/inari.online.cfg`：模组设置（联机规则、界面字号、语音开关/按键/音量等）；
- `BepInEx/config/inari.online.voice.json`：按 SteamID 保存的队友静音与每玩家音量偏好；
- 游戏启动器与 BepInEx 自身可能生成的日志：`BepInEx/LogOutput.log`、游戏 `Player.log`（仅保存在本机）。
删除模组目录（`BepInEx/plugins/InariOnline/`）及上述两个配置文件即可完全移除本模组及其本地数据。

## 语音
- 语音默认关闭；仅当玩家在联机游戏中手动开启后才访问 Steam Voice（系统默认麦克风）；
- 语音数据在房间成员之间经 Steam P2P/SDR 实时转发，不保存到磁盘。
