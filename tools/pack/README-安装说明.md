# INARI Online 联机测试包（v0.1.0，协议 v22，Pump v3）

此包适用于《INARI: The Seven Daughters》Playtest 的 2026-12-27 构建，随附 Windows x64 BepInEx 5.4.23.5。每位玩家需要同一游戏构建、同一模组包，以及各自拥有 Playtest 权限的 Steam 账号。

INARI Online 是非官方社区模组，与 1HP STUDIO、Devolver Digital 和 Valve 无隶属关系。

## 安装

1. 完全退出游戏。
2. 从 Steam 库选择「管理 → 浏览本地文件」，找到 `Inari.exe` 所在目录。使用本机测试副本时，选择副本内 `Inari.exe` 所在目录。
3. 更新模组时，先移走旧的 `BepInEx/plugins/InariOnline/`。将 ZIP 内容解压到上一步找到的目录，合并 `BepInEx` 文件夹。
4. 从 Steam 启动游戏。使用本机测试副本时，登录 Steam 后在副本目录运行 `启动游戏.ps1`。

## 验证与联机

1. 按 `F9` 打开诊断。确认显示「协议 22」「Pump 3」「版本门禁 Supported」「必需补丁 4/4」。使用中文界面时，检查「Zpix 位图字体已加载」。大厅入口被禁用时，`F8` 会给出原因，`F9` 列出失败的补丁。仍可单机游玩。
2. 房主按 `F8` 创建房间。可通过同一面板邀请 Steam 好友，也可把加入码私下发给对方。
3. 客人接受 Steam 邀请或在 `F8` 输入加入码。确认双方都显示隧道已连接，再进入联机游戏。
4. 测试结束后点击「关闭房间」或「离开房间」。

`BepInEx/LogOutput.log` 记录版本、补丁和联机诊断。请在分享日志前遮盖 SteamID、昵称、加入码和本机路径。语音设置和本机偏好见 [隐私说明](PRIVACY.md)。

## 卸载和授权

删除 `BepInEx/plugins/InariOnline/` 即可卸载模组。参照 [隐私说明](PRIVACY.md) 清理模组的本地配置和语音偏好。

中文像素风界面使用随包的 Zpix v3.3.0 位图图集。图集和 [Zpix 授权说明](BepInEx/plugins/InariOnline/zpix-LICENSE-NOTICE.md) 与插件一起安装。个人和教育项目可免费使用，商业使用需作者授权。发布预烘焙图集前须另行取得作者对转换和分发的许可。

分发测试包时，请同时提供与包内 Doorstop 二进制匹配的源码下载。加载器及其依赖的许可证和对应源码地址见 [第三方声明](THIRD-PARTY-NOTICES.md)。
