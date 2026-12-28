# 启动本目录下的 INARI（适用于“复制的游戏目录 + 解压测试包”的方式）
# 需要先启动 Steam 并登录有 Playtest 权限的账号
$ErrorActionPreference = "Stop"
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$exe = Join-Path $dir "Inari.exe"
if (-not (Test-Path $exe)) { throw "未找到 Inari.exe：$exe（请把本脚本放在游戏根目录，与 Inari.exe 同级）" }
$env:SteamAppId = "5573140"
$env:SteamGameId = "5573140"
Start-Process -FilePath $exe -WorkingDirectory $dir
Write-Host "已启动 Inari。日志：$(Join-Path $dir 'BepInEx\LogOutput.log')"
