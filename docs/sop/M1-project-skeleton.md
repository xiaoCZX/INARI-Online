# M1 SOP · 工程骨架与基础设施

| 项 | 内容 |
|---|---|
| 目标 | 建立可构建、可测试、可一键部署到游戏的解决方案；跑通 BepInEx 插件入口、配置、日志、诊断面板与 CI |
| 依赖 | M0 通过（确定 BepInEx 主版本、Steam 封装、目标框架） |
| 预计投入 | 3–4 人日 |
| 产出 | `src/` 下 5 个项目、`tests/` 下测试项目、`tools/build.ps1`、`tools/deploy.ps1`、`docs/test-reports/` 模板、`.github/workflows/ci.yml`（或等效 CI） |
| 验收 | 插件在游戏内加载并输出启动横幅；`dotnet test` 全绿；一条命令部署；单机模式行为无变化 |

## 1. 前置确认（来自 M0）

把以下值填入 `Directory.Build.props` 或 `src/Directory.Build.props`，不要散落在各 csproj：

| 变量 | 取值来源 | 示例 |
|---|---|---|
| `InariGameDir` | 环境变量 `INARI_GAME_DIR` | `D:\SteamLibrary\steamapps\common\INARI ...` |
| `BepInExRefsDir` | BepInEx 安装后的 `BepInEx/core` 或 `BepInEx/interop` | `$(InariGameDir)\BepInEx\core` |
| `GameManagedDir` | `$(InariGameDir)\<Game>_Data\Managed`（IL2CPP 时为 interop 生成目录） | — |
| `PluginTfm` | Mono/BepInEx 5：`net472` 或 `net48`（与游戏运行时匹配）；IL2CPP/BepInEx 6：`netstandard2.1` | `net472` |
| `SteamWrapper` | M0 决策 D-06 | `Facepunch` / `SteamworksNet` / `GameProvided` |

## 2. 创建解决方案结构

```powershell
cd D:\project\INARI-Online
dotnet new sln -n InariOnline
dotnet new classlib -n InariOnline.Core      -o src/InariOnline.Core      -f netstandard2.0
dotnet new classlib -n InariOnline.Transport -o src/InariOnline.Transport -f netstandard2.0
dotnet new classlib -n InariOnline.Steam     -o src/InariOnline.Steam     -f netstandard2.0
dotnet new classlib -n InariOnline.Game      -o src/InariOnline.Game      -f netstandard2.0
dotnet new classlib -n InariOnline.Mod       -o src/InariOnline.Mod       -f netstandard2.1
dotnet new xunit   -n InariOnline.Core.Tests -o tests/InariOnline.Core.Tests
dotnet new xunit   -n InariOnline.Transport.Tests -o tests/InariOnline.Transport.Tests
dotnet new console -n InariOnline.Bots       -o tests/InariOnline.Bots
dotnet sln add src/*/*.csproj tests/*/*.csproj
```

> 若 G0 决定 `PluginTfm = net472/net48`：`Core`、`Transport`、`Steam` 保持 `netstandard2.0`（可被 net472 引用）；`Game`、`Mod` 改成 `net472`；`InariOnline.Steam` 若引用仅支持 netstandard2.1 的 Facepunch 2.5.2，则不能走 net472 路线（改用 Steamworks.NET 或把 Steam 项目单独设为 netstandard2.1，前提是游戏运行时支持）。所以 **Steam 封装与目标框架必须一起定**。
> 若 `PluginTfm = netstandard2.1`（IL2CPP/BE6）：所有项目可统一 `netstandard2.1`，测试项目用 `net8.0` 引用被测项目需要多目标（见 §3）。

### 2.1 公共构建属性（`Directory.Build.props`）

```xml
<Project>
  <PropertyGroup>
    <LangVersion>9.0</LangVersion>
    <Nullable>disable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <Deterministic>true</Deterministic>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <NoWarn>$(NoWarn);CS1591</NoWarn>
    <Version>0.1.0</Version>
    <InariGameDir Condition="'$(InariGameDir)' == ''">$(INARI_GAME_DIR)</InariGameDir>
  </PropertyGroup>
</Project>
```

- 所有第三方依赖锁定精确版本（`PackageReference` 写死版本号），提交 `packages.lock.json`（在 csproj 中启用 `RestorePackagesWithLockFile=true`）。
- 依赖版本基线：`LiteNetLib 1.3.5`；Steam 封装按 M0 结论锁定（Facepunch `2.5.2` 或 Steamworks.NET `2025.165.0`）；测试 `xunit`、`Microsoft.NET.Test.Sdk` 用当前稳定版并锁定。

### 2.2 引用游戏程序集的方式

- `InariOnline.Game` 以 `HintPath` 引用游戏托管程序集（`Assembly-CSharp.dll`、`UnityEngine*.dll`、`Unity.*.dll`、BepInEx 与 Harmony 程序集），全部设置 `Private=false`、`SpecificVersion=false`，**绝不复制到输出目录**。
- 引用路径来自 `$(InariGameDir)`，不进仓库。
- IL2CPP 时改为引用 BepInEx 6 生成的 `BepInEx/interop/*.dll`，同样 `Private=false`。

```xml
<ItemGroup>
  <Reference Include="Assembly-CSharp">
    <HintPath>$(GameManagedDir)\Assembly-CSharp.dll</HintPath>
    <Private>false</Private>
  </Reference>
  <Reference Include="BepInEx">
    <HintPath>$(BepInExRefsDir)\BepInEx.dll</HintPath>
    <Private>false</Private>
  </Reference>
  <Reference Include="0Harmony">
    <HintPath>$(BepInExRefsDir)\0Harmony.dll</HintPath>
    <Private>false</Private>
  </Reference>
</ItemGroup>
```

## 3. 测试项目的目标框架

- `Core`、`Transport` 多目标：`<TargetFrameworks>netstandard2.0;net8.0</TargetFrameworks>`；测试项目引用 `net8.0` 版本，这样单元测试跑在 .NET 8 上，而发布产物仍是 netstandard2.0。若某 API 在 netstandard2.0 不可用，用条件编译隔离或换实现，不升级发布目标。
- 需要引用 `netstandard2.1` 项目时测试项目同样用 `net8.0` 引用即可。
- 不把 UnityEngine 引入单元测试；`Game` 项目的纯逻辑（如阈值计算、状态映射）尽量下沉到 `Core` 并测试。

## 4. 插件入口与生命周期

### 4.1 `InariOnline.Mod`

```csharp
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace InariOnline.Mod
{
    [BepInPlugin(PluginInfo.Guid, PluginInfo.Name, PluginInfo.Version)]
    [BepInProcess("INARI.exe")] // 以 M0 记录的实际进程名为准；Playtest 与正式版进程名不同则分别处理
    public sealed class InariOnlinePlugin : BaseUnityPlugin
    {
        internal static InariOnlinePlugin Instance;
        internal static ManualLogSource Log;
        internal static OnlineConfig Cfg;
        private Harmony _harmony;

        private void Awake()
        {
            Instance = this;
            Log = Logger;
            Cfg = new OnlineConfig(Config);
            Log.LogInfo($"INARI Online {PluginInfo.Version} loading | Unity {Application.unityVersion} | " +
                        $"AppID(if known later) | role=Offline");
            _harmony = new Harmony(PluginInfo.Guid);
            PatchRegistry.ApplyAll(_harmony);          // 每个补丁登记在册，失败时输出清单
            gameObject.AddComponent<NetRunner>();      // 常驻，驱动 Pump/PollEvents/诊断
            Logger.LogInfo("INARI Online loaded (Offline mode; network disabled until session starts).");
        }

        private void OnDestroy()
        {
            _harmony?.UnpatchSelf();
            Log.LogInfo("INARI Online unloaded.");
        }
    }

    public static class PluginInfo
    {
        public const string Guid = "io.inari.online";
        public const string Name = "INARI Online";
        public const string Version = "0.1.0";
        public const int ProtocolVersion = 1;
    }
}
```

- `[BepInProcess]` 用 M0 确认的 exe 名；若 Playtest 与正式版 exe 名不同，列出多个或在 G0 确定统一策略。
- `PatchRegistry.ApplyAll` 用 `PatchProcessor`/`AccessTools` 对每个目标做存在性检查，失败时记录 `[PatchMissing]` 并禁用联机入口，不抛出到游戏主循环（对应 R05）。
- `NetRunner` 在 `M1` 只做 `Update()` 空轮询、F9 诊断开关、配置热重载日志；M2 起接入 `ISteamGateway.Pump()` 与 `LobbyService`。

### 4.2 配置（`OnlineConfig`）

把 [02-architecture.md §13](../02-architecture.md) 的键全部用 `ConfigEntry<T>` 建好，并按 `General`、`Network`、`Transport`、`Lobby`、`Voice`、`Diagnostics`、`Debug` 分组。约定：

- 每个配置项写 `ConfigDefinition` 描述与合法范围；读取时钳制（如 `SnapshotHz` 15–30）。
- 在 `Config.SettingChanged` 上记录变化日志；需要重启才生效的项集中登记到 `RequiresRestart` 列表，UI 上标注。
- 诊断开关 `F9` 由 `NetRunner` 读取 `Diagnostics.ShowOverlay`。

### 4.3 日志

- 统一用 `ManualLogSource` 包装成 `ILog`（`Core` 定义），格式：`[IO][<subsystem>] <message>`；高频日志（每包/每帧）走 `Verbose` 且仅在 `VerboseLog=true` 时输出。
- 关键事件（状态迁移、被拒绝、断线原因、基线开始/结束、版本不符）必须用 `Info/Warning`，带玩家 ID、对端、原因码。
- 日志限频：相同错误 1 秒内最多 1 条；统计计数通过诊断面板展示。

## 5. 诊断面板（F9）与测试记录模板

- 用 `OnGUI` 实现一个可拖动的调试窗口，M1 先显示：模组版本、协议版本、当前 `NetRole`、FPS、配置摘要、已应用/缺失的补丁列表、`Open Log` 按钮；后续批次逐项加 RTT、快照序号、纠错次数、语音状态。
- 创建 `docs/test-reports/TEMPLATE.md`：

```markdown
# 测试记录 Mn · YYYY-MM-DD
- 构建：模组 x.y.z / 协议 vN / 提交 abc1234
- 游戏：AppID / buildid / 主程序集哈希
- 环境：机器 A（角色、系统、网络）/ 机器 B（...）
- 网络条件：LAN / 宽带 / 强制中继 / 丢包 x% / 延迟 x ms
- 结果：用例编号 → 通过/失败，证据（日志路径/截图/录屏）
- 遗留问题：编号、严重级别、负责人
```

## 6. 构建与部署脚本

### 6.1 `tools/build.ps1`

要求：

- 参数 `-Configuration Release`、`-SkipTests`、`-Pack`。
- 先 `dotnet test`（可用 `-SkipTests` 跳过），再 `dotnet publish`/`dotnet build` 各项目。
- 输出到 `dist/InariOnline/`：
  ```
  dist/InariOnline/
  ├─ BepInEx/plugins/InariOnline/
  │  ├─ InariOnline.Mod.dll
  │  ├─ InariOnline.Game.dll
  │  ├─ InariOnline.Core.dll
  │  ├─ InariOnline.Transport.dll
  │  ├─ InariOnline.Steam.dll
  │  ├─ LiteNetLib.dll
  │  └─ <Steam 封装托管 DLL，若游戏未自带>
  └─ manifest.json（后续发布用）
  ```
- **白名单拷贝**：只从构建输出拷贝上述程序集；显式排除 `steam_api64.dll`、游戏 DLL、`steam_appid.txt`、PDB（发布包可选带 PDB 便于排障，体积允许时保留）。
- 生成 `dist/InariOnline/BUILD-INFO.txt`（提交号、时间、版本、协议版本）。

### 6.2 `tools/deploy.ps1`

```powershell
param(
  [string]$GameDir = $env:INARI_GAME_DIR,
  [switch]$Clean
)
$ErrorActionPreference = "Stop"
if (-not $GameDir -or -not (Test-Path $GameDir)) { throw "INARI_GAME_DIR 未设置或不存在" }
$dst = Join-Path $GameDir "BepInEx\plugins\InariOnline"
if ($Clean -and (Test-Path $dst)) { Remove-Item -Recurse -Force $dst }
New-Item -ItemType Directory -Force -Path $dst | Out-Null
Copy-Item -Path (Join-Path $PSScriptRoot "..\dist\InariOnline\BepInEx\plugins\InariOnline\*") -Destination $dst -Force
Write-Host "Deployed to $dst"
```

- 部署脚本**不**安装 BepInEx 本体，也**不**替换任何游戏文件或原生 DLL；BepInEx 由 M0 手动安装，文档中写明。
- 提供 `tools\uninstall.ps1`：删除 `BepInEx\plugins\InariOnline` 与 `BepInEx\config\inari.online.cfg`。

## 7. 持续集成（可选但推荐）

- 触发：push / PR。
- 步骤：`dotnet restore --locked-mode` → `dotnet build`（Core/Transport/Steam 项目，不依赖游戏目录）→ `dotnet test`。引用游戏程序集的项目在 CI 中跳过或使用占位引用，不把游戏 DLL 上传到 CI。
- 产物：仅上传 `dist` 的程序集（不含 Valve 原生库与游戏文件）。
- 若仓库托管在 GitHub，添加 `LICENSE`（代码建议 MIT）与 `THIRD-PARTY-NOTICES.md` 列出 LiteNetLib、HarmonyX、Steam 封装等许可证。

## 8. 验收检查单

- [ ] 解决方案加载无警告（或豁免已登记）；`dotnet build -c Release` 成功。
- [ ] `dotnet test` 全绿（至少包含占位冒烟测试与配置钳制测试）。
- [ ] `tools/build.ps1` 生成符合 §6.1 的 `dist/`，白名单外文件为零（特别是没有 `steam_api64.dll`）。
- [ ] `tools/deploy.ps1` 后通过 Steam 启动游戏：`LogOutput.log` 出现 `INARI Online 0.1.0 loading` 与 `loaded (Offline mode...)`；F9 可开关诊断面板；配置文件中出现全部配置组。
- [ ] F9 面板能显示补丁状态（M1 阶段允许“未注册任何补丁”）。
- [ ] 关闭模组（移走插件目录）后游戏单机行为与安装模组前一致。
- [ ] `docs/test-reports/TEMPLATE.md` 与首份 `M1-*.md` 已创建。
- [ ] 04 文档中 D-05、D-06 已从“待定稿”更新为 M0 结论。

## 9. 常见问题

| 现象 | 处置 |
|---|---|
| 构建报找不到 `Assembly-CSharp.dll` | 检查 `INARI_GAME_DIR` 与 `GameManagedDir`；IL2CPP 下路径是 interop 目录 |
| 插件编译通过但游戏内不加载 | 检查目标框架、`[BepInProcess]` 的 exe 名大小写、BepInEx 日志 |
| `TreatWarningsAsErrors` 被第三方引用警告卡住 | 只对自有项目启用；对引用警告用 `<NoWarn>` 精确豁免，不整体关闭 |
| 发布目录混入原生 Steam DLL | 检查 csproj 中引用是否误设 `Private=true`；在 build.ps1 加白名单断言并在 CI 失败 |
