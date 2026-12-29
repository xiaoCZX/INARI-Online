# 打包给其他电脑测试用的完整压缩包（BepInEx + 模组 + 安装说明）
# 用法：powershell -ExecutionPolicy Bypass -File tools\pack-test.ps1
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot
$ver = "0.1.0"
$name = "INARI-Online-$ver-playtest"
$distPlugins = Join-Path $root "dist\InariOnline\BepInEx\plugins\InariOnline"
$bep = Join-Path $root ".tools\bepinex"
$stage = Join-Path $root ".tools\package\$name"
$outZip = Join-Path $root "dist\$name.zip"

$pluginDll = Join-Path $distPlugins "InariOnline.Mod.dll"
$preloader = Join-Path $bep "BepInEx\core\BepInEx.Preloader.dll"
if (-not (Test-Path -LiteralPath $pluginDll)) { throw "请先运行 tools/build.ps1" }
if (-not (Test-Path -LiteralPath $preloader)) { throw "缺少 .tools/bepinex (BepInEx 5.4.23.5)" }
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Force -Path $stage | Out-Null

# 1) BepInEx 加载器（根目录 + core）
Copy-Item (Join-Path $bep "winhttp.dll") $stage -Force
Copy-Item (Join-Path $bep "doorstop_config.ini") $stage -Force
Copy-Item (Join-Path $bep ".doorstop_version") $stage -Force
Copy-Item (Join-Path $bep "changelog.txt") $stage -Force
New-Item -ItemType Directory -Force -Path (Join-Path $stage "BepInEx\core") | Out-Null
Copy-Item (Join-Path $bep "BepInEx\core\*") (Join-Path $stage "BepInEx\core") -Recurse -Force

# 2) 模组插件
New-Item -ItemType Directory -Force -Path (Join-Path $stage "BepInEx\plugins\InariOnline") | Out-Null
Copy-Item (Join-Path $distPlugins "*") (Join-Path $stage "BepInEx\plugins\InariOnline") -Recurse -Force

# 3) 说明与启动脚本
Copy-Item (Join-Path $PSScriptRoot "pack\README-安装说明.md") (Join-Path $stage "README-安装说明.md") -Force
Copy-Item (Join-Path $PSScriptRoot "pack\启动游戏.ps1") (Join-Path $stage "启动游戏.ps1") -Force
if (Test-Path (Join-Path $root "THIRD-PARTY-NOTICES.md")) { Copy-Item (Join-Path $root "THIRD-PARTY-NOTICES.md") (Join-Path $stage "THIRD-PARTY-NOTICES.md") -Force }
if (Test-Path (Join-Path $root "PRIVACY.md")) { Copy-Item (Join-Path $root "PRIVACY.md") (Join-Path $stage "PRIVACY.md") -Force }

# 4) 发布包白名单断言：不得包含游戏文件 / Valve 原生库 / 本机配置
$forbidden = Get-ChildItem $stage -Recurse -File | Where-Object {
  $_.Name -match "^(steam_api64?\.dll|Assembly-CSharp.*\.dll|Inari\.Runtime\.dll|Inari\.exe|steam_appid\.txt|io\.inari\.online\.cfg|LogOutput\.log|inari\.online\.session\.json)$" -or $_.Name -match "\.pdb$" -or $_.FullName -match "\\BepInEx\\plugins\\InariOnline\\InariOnline\..*\.pdb$"
}
if ($forbidden) { throw ("forbidden files in package: " + (($forbidden | ForEach-Object { $_.FullName }) -join ", ")) }

# 5) 压缩
New-Item -ItemType Directory -Force -Path (Split-Path $outZip) | Out-Null
if (Test-Path $outZip) { Remove-Item -Force $outZip }
Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $outZip -CompressionLevel Optimal
$sha = [System.Security.Cryptography.SHA256]::Create()
$fs = [System.IO.File]::OpenRead($outZip)
$hash = ([BitConverter]::ToString($sha.ComputeHash($fs)) -replace "-", "")
$fs.Close()
Write-Host "PACK OK: $outZip"
Write-Host "SIZE: $((Get-Item $outZip).Length) bytes"
Write-Host "SHA256: $hash"
