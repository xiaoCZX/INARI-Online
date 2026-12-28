# 第三方组件与许可说明

本项目自身代码建议以 MIT 许可发布（如无另行说明）。以下为运行时/构建时使用的第三方组件，均不在本仓库中重新分发游戏本体或 Valve 专有二进制。

| 组件 | 版本 | 许可 | 使用方式 / 备注 |
|---|---|---|---|
| LiteNetLib | 1.3.5（NuGet） | MIT | 随模组包分发托管 DLL `LiteNetLib.dll` |
| BepInEx | 5.4.23.5（x64） | LGPL-2.1 | 前置加载器，由玩家自行安装；仓库不包含其二进制（`.tools/` 与 zip 均被忽略） |
| HarmonyX (`0Harmony`) | 随 BepInEx 5 | MIT | 由 BepInEx 提供，不随模组包分发 |
| Steamworks.NET | 2025.165.0 | MIT（托管封装） | **复用游戏目录中已有的** `com.rlabrecque.steamworks.net.dll`；不复制、不分发 |
| Steamworks SDK 原生库 `steam_api64.dll` | 游戏自带（SDK 1.65 / 文件版本 10.87.46.89） | Valve 专有 | 仅使用游戏已安装的原生库；**禁止**打包进模组发布包 |
| Zpix（最像素）字体 | 3.3.0 | 作者自定义：个人/教育免费，商业产品需付费授权（单产品 USD $1000 / RMB ¥7000） | 见 `assets/fonts/README.md`；商业发布前必须购买授权或替换字体 |
| xUnit / Microsoft.NET.Test.Sdk | 测试项目 | Apache-2.0 / MIT | 仅测试使用，不进入发布包 |
| INARI: The Seven Daughters | Playtest 构建 `1a13d9bb…` | 1HP STUDIO / Devolver Digital 版权所有 | 本项目为非官方社区模组，与开发商/发行商/Valve 无隶属关系；不分发游戏文件、资源或反编译代码 |
