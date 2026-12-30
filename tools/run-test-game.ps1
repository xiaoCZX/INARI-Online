# 一键启动带最新模组的测试副本（.tools/game-run，不修改 Steam 安装目录）
# 请先启动 Steam 并登录有 Playtest 权限的账号；如需联机测试，另需第二个 Steam 账号。
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot
$gameDir = Join-Path $root ".tools\game-run"
$exe = Join-Path $gameDir "Inari.exe"
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Test copy not found: $exe (prepare .tools/game-run, then run tools/build.ps1 -DeployTestCopy)" }
$env:SteamAppId = "5573140"
$env:SteamGameId = "5573140"
Start-Process -FilePath $exe -WorkingDirectory $gameDir
Write-Host "Launched $exe"
Write-Host "Log: $(Join-Path $gameDir 'BepInEx\LogOutput.log')"
