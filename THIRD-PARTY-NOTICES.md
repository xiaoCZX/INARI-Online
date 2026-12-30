# 测试包第三方组件与许可证

Windows x64 完整测试包随附下列组件。游戏程序集和 Steamworks 依赖由玩家通过 Steam 安装的游戏提供。

| 组件 | 包内文件 | 版本及来源 | 许可 |
|---|---|---|---|
| BepInEx | `BepInEx.dll`、`BepInEx.Preloader.dll` | [5.4.23.5](https://github.com/BepInEx/BepInEx/tree/v5.4.23.5) | MIT，Copyright (c) 2018 Bepis |
| HarmonyX | `0Harmony.dll` | [2.9.0](https://github.com/BepInEx/HarmonyX/tree/v2.9.0) | MIT，Copyright (c) 2020 BepInEx |
| BepInEx.Harmony 兼容组件 | `BepInEx.Harmony.dll`、`0Harmony20.dll`、`HarmonyXInterop.dll` | [d4cdcb4](https://github.com/BepInEx/BepInEx.Harmony/tree/d4cdcb4cdeac14a0b77012165f5f5a9f5032a9fa) | MIT，Copyright (c) 2019 Bepis 及旧版 Harmony 的 Copyright (c) 2017 Andreas Pardeike |
| Mono.Cecil | `Mono.Cecil.dll`、`Mono.Cecil.Mdb.dll`、`Mono.Cecil.Pdb.dll`、`Mono.Cecil.Rocks.dll` | [0.10.4](https://github.com/jbevain/cecil/tree/0.10.4) | MIT，Copyright (c) 2008 - 2015 Jb Evain，Copyright (c) 2008 - 2011 Novell, Inc. |
| MonoMod | `MonoMod.RuntimeDetour.dll`、`MonoMod.Utils.dll` | [22.01.29.01](https://github.com/MonoMod/MonoMod/tree/v22.01.29.01) | MIT，Copyright (c) 2015 - 2020 0x0ade |
| LiteNetLib | `LiteNetLib.dll` | [1.3.5](https://github.com/RevenantX/LiteNetLib/tree/1.3.5) | MIT，Copyright (c) 2020 Ruslan Pyrch；NuGet 包 © 2024 Ruslan Pyrch |
| Unity Doorstop | `winhttp.dll`、`.doorstop_version` | [4.5.0，33dab9a](https://github.com/NeighTools/UnityDoorstop/tree/33dab9a6733862eb81869ff08431d9478b28784b) | LGPL-2.1，见 `licenses/LGPL-2.1.txt` |
| Zpix（最像素） | `zpix-atlas.png`、`zpix-atlas.tsv` | [SolidZORO v3.3.0](https://github.com/SolidZORO/zpix-pixel-font/tree/v3.3.0) | 个人和教育项目可免费使用，商业使用需作者授权 |

Doorstop 二进制取自 BepInEx 5.4.23.5 x64。打包使用项目提供的默认 `doorstop_config.ini`。分发二进制时，随包附上 [Doorstop 对应版本源码](https://github.com/NeighTools/UnityDoorstop/archive/33dab9a6733862eb81869ff08431d9478b28784b.zip)，或在提供二进制下载的同一位置提供等效的源码下载。

## 其他依赖和数据

- INARI Online 是社区模组。Steamworks.NET 托管封装 `com.rlabrecque.steamworks.net.dll` 采用 MIT。Valve 的原生 `steam_api64.dll` 按 Valve 的条款提供。
- 简体中文、日本語和 English 优先使用随包的 Zpix 位图图集。授权说明随图集放在 `BepInEx/plugins/InariOnline/zpix-LICENSE-NOTICE.md`。发布预烘焙图集前须另行取得作者对转换和分发的许可。[Zpix v3.3.0 授权与版权声明](https://github.com/SolidZORO/zpix-pixel-font/blob/v3.3.0/README.md#license-and-pricing)
- SteamID 和语音偏好在联机中的用途、本地存放路径及日志说明见 [隐私说明](PRIVACY.md)。

## MIT License

The copyright notices for the components covered by this permission notice
are listed above.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
