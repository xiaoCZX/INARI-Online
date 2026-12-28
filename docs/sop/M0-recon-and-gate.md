# M0 SOP · 侦察与可行性门禁

| 项 | 内容 |
|---|---|
| 目标 | 弄清目标游戏构建的真实结构、Steam 接入方式、可用的模组/补丁切入点；完成克隆与输入注入的最小实验；定稿技术选型 |
| 依赖 | 无 |
| 预计投入 | 4–5 人日（其中 2–3 天必须用于 E1/E2 实验） |
| 产出 | `docs/recon/00-侦察报告.md`、`docs/recon/symbols.md`、`probe/` 探针插件、实验录屏、更新后的 04 文档（D-05/D-06、Q-01/Q-02） |
| 门禁 | **G0**（见 §5） |

> 安全与合规：只分析你合法拥有/有 Playtest 权限的游戏副本；反编译结果只用于记录符号与行为，不提交反编译源码、游戏 DLL 或资源到仓库。不要修改游戏安装目录的原始文件（BepInEx 安装除外，部署前备份/记录清单）。

## 1. 准备清单

- [ ] 目标游戏已通过 Steam 安装并至少启动过一次；Playtest 账号可正常进入游戏。
- [ ] 第二个可访问 Playtest 的 Steam 账号（用于 M2 起的双账号测试）；第二台 Windows 机器或带 GPU 的虚拟机；可选手机热点用于 NAT 测试。
- [ ] 工具：.NET SDK 8、Git、7-Zip、文本编辑器；逆向工具 **dnSpyEx** 或 **ILSpy**（Mono）；**Cpp2IL + Il2CppDumper + Il2CppInspector**（IL2CPP，按需）；**UnityExplorer**（对应 Mono/IL2CPP 的构建）；可选 **AssetRipper**（只看资源结构，不导出到仓库）。
- [ ] 磁盘上建立工作目录：`D:\work\inari-recon\`（不进仓库），用于放置工具、转储、截图。

## 2. 步骤

### 2.1 冻结目标构建信息

1. 在 Steam 客户端右键游戏 → 管理 → 浏览本地文件，记录游戏根目录 `$Game`。
2. 在 `steamapps\appmanifest_5573140.acf`（以及正式版发布后的 `appmanifest_3910680.acf`）中记录 `buildid`、`LastUpdated`。
3. 记录游戏根目录、可执行文件名、Unity 版本、安装大小。

```powershell
$Game = "D:\SteamLibrary\steamapps\common\INARI The Seven Daughters Playtest"  # 以实际路径为准
Get-ChildItem -LiteralPath $Game -Force | Select-Object Name, Length, LastWriteTime
Get-ChildItem -LiteralPath $Game -Filter *.exe | ForEach-Object { $_.VersionInfo | Select-Object FileName, FileVersion, ProductVersion }
$DataDir = Get-ChildItem -LiteralPath $Game -Directory -Filter "*_Data" | Select-Object -First 1
"DataDir = $($DataDir.FullName)"
```

把结果写入 `docs/recon/00-侦察报告.md` 的“构建信息”表。

### 2.2 判定 Unity 后端、BepInEx 主版本

```powershell
# Mono 的特征
Test-Path (Join-Path $DataDir.FullName "Managed\Assembly-CSharp.dll")
Test-Path (Join-Path $Game "MonoBleedingEdge")
# IL2CPP 的特征
Test-Path (Join-Path $Game "GameAssembly.dll")
Test-Path (Join-Path $DataDir.FullName "il2cpp_data")
```

| 结果 | 结论 | 后续 |
|---|---|---|
| 有 `Managed\Assembly-CSharp.dll` 与 `MonoBleedingEdge` | Mono | 使用 **BepInEx 5.4.23.6**（x64），默认排期 |
| 有 `GameAssembly.dll` 与 `il2cpp_data` | IL2CPP | 使用 **BepInEx 6 最新 nightly**（记录具体构建号），按 R01 预留额外工期 |
| 两者都不典型 | 特殊后端/加壳/混淆 | 在 G0 记录，暂停后续批次，单独评估 |

在报告中记录：Unity 版本（启动日志或 `globalgamemanagers`/UnityExplorer 可读）、脚本后端、是否 64 位、是否混淆（类型/方法名是否为无意义字符串）。

### 2.3 检查 Steam 接入方式

```powershell
# 找出所有原生 Steam 库（可能在根目录或 Plugins/x86_64）
Get-ChildItem -LiteralPath $Game -Recurse -Include "steam_api64.dll","steam_api.dll" -ErrorAction SilentlyContinue |
  ForEach-Object { [pscustomobject]@{ Path=$_.FullName; FileVersion=$_.VersionInfo.FileVersion; ProductVersion=$_.VersionInfo.ProductVersion } }
# 找出托管 Steam 封装
Get-ChildItem -LiteralPath (Join-Path $DataDir.FullName "Managed") -Filter "*.dll" |
  Where-Object { $_.Name -match "steam|facepunch|rlabrecque" } | Select-Object Name, Length
Get-ChildItem -LiteralPath $Game -Recurse -Filter "*.dll" -ErrorAction SilentlyContinue |
  Where-Object { $_.Name -match "Facepunch|Steamworks" } | Select-Object FullName, Length
```

记录：

- [ ] 是否有 `steam_api64.dll`，版本号/文件大小/时间戳；是否随游戏启动已加载（可用 Process Explorer / `listdlls` 查看游戏进程模块）。
- [ ] 封装库名称与版本（`Facepunch.Steamworks`、`Steamworks.NET`、`com.rlabrecque.steamworks.net`、或游戏自研封装/IL2CPP 生成的 `Assembly-CSharp` 内调用）。
- [ ] 用 dnSpy/ILSpy 搜索 `SteamAPI.Init`、`SteamClient.Init`、`SteamManager`、`Steamworks` 命名空间，确认初始化时机（启动时？进入某界面时？）与是否每帧 `RunCallbacks`。
- [ ] 检查原生 `steam_api64.dll` 的导出表（`dumpbin /exports steam_api64.dll` 或 Dependencies/PE 浏览器）中是否存在 `SteamAPI_SteamNetworkingSockets_SteamAPI_v012`（或更高 `_v0xx`）；把找到的最高版本记入报告。**这决定 SNS 能否直接使用（R04）。**
- [ ] 查找 `steam_appid.txt`（应在开发机手动放置，不应存在于游戏目录）。

### 2.4 建立符号地图（`docs/recon/symbols.md`）

用 dnSpyEx / ILSpy / Cpp2IL 输出 + UnityExplorer 运行时观察，至少找到下表所列角色。**只记录“完整类型名、关键方法/字段签名、内存地址/偏移不需要、备注”，不粘贴大段源码。**

| 角色 | 搜索关键词（中/英/韩都可能） | 要记录的内容 |
|---|---|---|
| 游戏主循环 / 管理器 | `GameManager`, `GameController`, `StageManager`, `SceneLoader`, `Director`, `Singleton` | 场景切换入口、暂停、重开、胜负判定 |
| 玩家控制器 | `Player`, `PlayerController`, `PlayerMotor`, `Character`, `Ninja`, `Kunoichi`, `Move`, `Jump`, `Dash`, `Wall` | 移动/跳跃/冲刺/爬墙方法；状态机/Animator 参数；是否用 `Rigidbody2D`/自定义射线 |
| 玩家输入层 | `Input`, `PlayerInput`, `InputReader`, `Controls`, `Rewired`, `InputSystem` | 输入读取方式（旧 Input Manager / 新 Input System / 第三方）；每帧读取点 |
| 攻击与苦无 | `Kunai`, `Throw`, `Teleport`, `Blink`, `Attack`, `Slash`, `Projectile` | 投掷/瞬移/命中判定入口，投射物对象来源 |
| 受击、生命、死亡 | `Health`, `Damage`, `Hit`, `Die`, `Death`, `Respawn`, `Soul`, `Revive`, `Checkpoint` | 伤害结算入口；魂片生成/回收；检查点激活与复活 |
| 敌人与 Boss | `Enemy`, `Boss`, `AI`, `Spawner`, `Wave`, `Phase`, `Princess` | AI 更新入口、生成入口、Boss 阶段切换、场地机关 |
| 镜头与 UI | `Camera`, `Cinemachine`, `Follow`, `HUD`, `Canvas`, `Pause` | 相机跟随目标的绑定方式；暂停与 `Time.timeScale` 使用点 |
| 场景对象 | `Door`, `Gate`, `Pickup`, `Item`, `Breakable`, `Platform`, `Trigger`, `Cutscene` | 可交互/可破坏/会移动的对象更新入口 |
| 存档 | `Save`, `SaveManager`, `Profile`, `PlayerPrefs`, `ES3` | 写入时机，便于联机会话屏蔽 |
| Steam | `Steam`, `Lobby`, `Achievement`, `Stats` | 现有 Steam 调用与回调泵位置 |

同时在 `docs/recon/00-侦察报告.md` 记录：是否有任何已存在的联机/合作/远程同乐代码（搜索 `Mirror`, `Netcode`, `NetPeer`, `LiteNetLib`, `Facepunch`, `P2P`, `Multiplayer`），是否使用了第三方插件（如 Rewired、DOTween、Cinemachine、Addressables、Odin），以便评估适配方式。

### 2.5 安装 BepInEx 并跑通探针插件

1. 备份游戏根目录文件清单：`Get-ChildItem -LiteralPath $Game -Recurse -File | Select FullName,Length,LastWriteTime | Export-Csv D:\work\inari-recon\game-files-before.csv`。
2. 按 2.2 的结论下载 BepInEx 对应版本（Mono → BepInEx 5.4.23.6 x64；IL2CPP → BepInEx 6 nightly x64），解压到游戏根目录（`winhttp.dll`、`doorstop_config.ini`、`BepInEx/` 与游戏 exe 同级）。
3. 先不装任何插件，通过 Steam 启动一次；确认 `BepInEx/LogOutput.log` 生成且无致命错误。把 `BepInEx.cfg` 的 `[Logging.Console] Enabled=true`、`[Logging.Disk] Enabled=true` 打开。
4. 创建探针插件项目 `probe/InariOnline.Probe`（独立于主工程，BepInEx 版本与 2.2 一致）：

```csharp
using System;
using System.Linq;
using BepInEx;
using BepInEx.Logging;
using UnityEngine;

namespace InariOnline.Probe
{
    [BepInPlugin("io.inari.probe", "INARI Online Probe", "0.0.1")]
    public class ProbePlugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log;

        private void Awake()
        {
            Log = Logger;
            Log.LogInfo($"Probe awake | Unity={Application.unityVersion} | platform={Application.platform} | " +
                        $"version={Application.version} | dataPath={Application.dataPath}");
            Log.LogInfo("Args: " + string.Join(" ", Environment.GetCommandLineArgs()));
            gameObject.AddComponent<ProbeBehaviour>();   // 探针用组件挂到 BepInEx 常驻对象上
        }
    }

    public class ProbeBehaviour : MonoBehaviour
    {
        private void Update()
        {
            // 示例：每 5 秒打一次帧率与场景名，确认 Update 正常驱动
            if (Time.unscaledTime < _nextProbe) return;
            _nextProbe = Time.unscaledTime + 5f;
            ProbePlugin.Log.LogInfo($"[Probe] scene={UnityEngine.SceneManagement.SceneManager.GetActiveScene().name} " +
                                    $"fps={1f / Time.unscaledDeltaTime:F1} timeScale={Time.timeScale}");
        }
        private float _nextProbe;
    }
}
```

5. 构建并将 `InariOnline.Probe.dll` 放入 `BepInEx/plugins/InariOnline.Probe/`；通过 Steam 启动游戏，确认 `LogOutput.log` 出现 `Probe awake` 与周期日志。
6. 若加载失败：检查架构（x64）、BepInEx 后端是否选对、插件目标框架是否与 BepInEx 匹配、日志中的 `MissingMethodException`/类型加载错误。把解决方案写入报告。

### 2.6 关键实验（必须做，结果决定 G0）

所有实验用探针插件/临时补丁完成，结果记录到 `docs/recon/00-侦察报告.md`，附日志与 30–60 秒录屏。

**E4 · Steam 共存与 SNS 可用性（半天）**

1. 用 dnSpy/ILSpy 确认游戏初始化 Steam 的位置；在探针插件里尝试以游戏相同的封装/版本调用 `SteamUtils.GetAppID()`（若可复用封装），或在游戏启动后延迟数秒查询 `SteamClient.IsValid`/`SteamAPI.IsSteamRunning()`。
2. 确认不重复初始化、不关停游戏持有的 Steam；确认游戏回调正常（成就/覆盖层/游戏本身功能无异常）。
3. 写一个最小验证：获取 `ISteamNetworkingSockets` 接口并调用一个只读方法（如 `GetIdentity` 或创建再关闭一个监听 socket `CreateListenSocketP2P(0)`）。记录返回的句柄是否有效、是否抛 `EntryPointNotFoundException`/`DllNotFoundException`。
4. 通过 `dumpbin /exports` 交叉验证原生 DLL 的导出函数名。
5. 结论写成一句话并配证据：**“可用 / 需更换封装 / 需另想办法”**。

**E1 · 克隆玩家角色（1–1.5 天）**

1. 在正常进入第一个可操作场景后，用 UnityExplorer 或临时补丁在主角附近实例化第二个“玩家角色”（优先调用游戏的生成/重生方法；否则 `Object.Instantiate` 主角对象）。
2. 观察并逐项记录：
   - 是否成功出现第二个角色？渲染、碰撞、物理是否正常？
   - 摄像机/UI/音频监听是否被抢？原主角是否还能动？新角色是否被某个单例当作“当前玩家”？
   - 新角色能否被敌人识别/攻击？攻击敌人时伤害判定是否走同一套代码？
3. 把每个问题归类为：`改引用` / `加标记` / `Harmony 补丁` / `无法处理`，并估算工作量。
4. 成功标准：存在一种方法能让第二个角色与主角同场，且原主角仍可正常操作、相机仍跟随原主角。

**E2 · 输入注入（1 天）**

1. 找到输入读取点（见 2.4 表）。若存在输入层接口/组件：为第二个角色挂一个返回固定/脚本化输入的替代实现（例如让它持续向右移动 3 秒、跳跃 1 次），验证只有第二个角色响应而主角不受影响。
2. 若输入是直接读 `UnityEngine.Input`：至少找到控制器里读取移动轴/跳跃键的方法，用 Harmony 前缀按实例短路，注入测试输入。
3. 成功标准：能让克隆角色按脚本化输入完成“移动、跳跃”两个动作，且不影响主角与菜单 UI。

**E3 · 屏蔽客人本地模拟（0.5 天，可为 M5 预研）**

1. 在第二个游戏实例（或同一实例的临时开关）中，验证能否让某个敌人停止 AI/不再伤害玩家但仍显示动画（禁用组件或 Harmony 前缀），并记录敌人类的基础类型与更新入口。
2. 成功标准：至少一种敌人可被“冻结为傀儡”。

**E5 · 场景与暂停侦察（0.5 天）**

1. 记录场景切换调用链（从哪里发起、是否异步、加载界面是什么）。
2. 记录暂停实现（`Time.timeScale` 还是自定义状态），以及暂停时哪些系统停止。
3. 记录检查点/死亡的调用链。

### 2.7 测试环境就绪检查

- [ ] 第二台机器/虚拟机可登录第二个 Steam 账号并进入游戏。
- [ ] 两台机器可互相 ping，记录局域网 IP。
- [ ] 手机热点可用，用于后续 NAT/中继测试。
- [ ] 确认同一台电脑同一账号不能用于双开测试（Steam 单会话），并写入报告。

## 3. 交付物清单

| 文件 | 内容 |
|---|---|
| `docs/recon/00-侦察报告.md` | 构建信息、后端结论、Steam 封装与 SDK、E1–E5 结果、风险变化、选型定稿（D-05/D-06） |
| `docs/recon/symbols.md` | 2.4 表中的真实类型/方法/字段与补丁点候选 |
| `probe/` | 探针插件源码（不含游戏 DLL） |
| 实验录屏/日志 | 放在仓库外或 `docs/recon/evidence/`（只放日志摘要与截图，不放游戏二进制） |
| 04 文档更新 | 关闭/更新 R01、R02、R04、R13 状态，回答 Q-01、Q-02 |

## 4. 常见问题与处置

| 现象 | 可能原因 | 处置 |
|---|---|---|
| BepInEx 不生成日志 | 后端版本不对 / 游戏不是 Unity / 目录结构不对 | 核对 `winhttp.dll` 与 exe 同级、`doorstop_config.ini` 路径、BepInEx 主版本 |
| 插件 DLL 未加载 | 目标框架不匹配、x86/x64 错误、依赖缺失 | 看 `LogOutput.log` 的加载错误；先做无依赖探针 |
| `TypeLoadException` / `MissingMethodException` | BepInEx 5 与 6 API 差异、IL2CPP 生成类型缺成员 | 确认主版本；IL2CPP 用 BepInEx 6 模板；避免跨版本混用 |
| 找不到输入层 | 游戏直接调用 `Input.GetAxisRaw` | 改在控制器方法层面做前缀注入（E2 第 2 条），记录所有调用点 |
| 克隆角色后主角不能动 | 单例/静态“当前玩家”被覆盖 | 克隆后修复单例引用或给克隆加 `IsClone` 标记并打补丁；记录到符号表 |
| SNS 接口抛入口点缺失 | 原生 DLL SDK 过旧 | 记录最高可用接口版本；按 D-06 换封装或复用游戏封装；不要替换 DLL |
| 遇到加壳/强混淆/反调试 | 游戏做了保护 | 停止后续投入，在 G0 记录为阻断项，评估是否放弃 |

## 5. 门禁 G0 检查单

在 `docs/recon/00-侦察报告.md` 末尾逐项填写“通过 / 不通过 / 有条件通过”并签字（姓名+日期）：

- [ ] 已记录目标构建号、Unity 版本、后端（Mono / IL2CPP）、是否混淆。
- [ ] 已确定并验证 BepInEx 主版本与具体版本号；探针插件可稳定加载。
- [ ] 已确定 Steam 封装策略（复用游戏自带 / Steamworks.NET / Facepunch 2.5.2）并通过 E4（SNS 接口可获取）。
- [ ] E1 通过：存在可用的克隆角色方案，原主角与相机不受影响。
- [ ] E2 通过：存在可用的输入注入方案，克隆角色可按网络/脚本输入行动。
- [ ] E3 至少验证了一种敌人可被冻结为傀儡（允许“有条件通过”，M5 首周补做）。
- [ ] 符号地图覆盖 2.4 表中至少 80% 的角色，未知项有明确获取计划。
- [ ] 双账号 + 第二台机器/虚拟机测试环境就绪。
- [ ] 风险登记册 R01/R02/R04/R13 与决策 D-05/D-06 已更新；若 E1/E2 失败，已写明“下一步决策”。

**G0 结论模板**：

> 结论：通过 / 有条件通过（条件：____） / 不通过（阻断项：____）
> 选型：BepInEx ___；Steam 封装 ___；LiteNetLib 1.3.5；插件目标框架 ___。
> 对排期的影响：无 / 增加 ___ 人日（原因：____）。
> 决策人：____　日期：____

## 6. 回滚与清理

- 将 `BepInEx/`、`doorstop_config.ini`、`winhttp.dll`（以及 `changelog.txt` 等 BepInEx 新增文件）删除即恢复原状；用 `game-files-before.csv` 比对确认游戏目录未变。
- 实验用的临时补丁不要带进 M1 的主工程；需要保留的结论写进 `docs/recon/`。
