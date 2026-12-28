param(
  [string]$Configuration = "Release",
  [switch]$SkipTests,
  [switch]$SkipDeploy
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot
$localDotnet = Join-Path $root ".tools\dotnet"
if (Test-Path $localDotnet) { $env:DOTNET_ROOT = $localDotnet; $env:PATH = "$localDotnet;$env:PATH" }
if (-not $env:INARI_GAME_DIR) { $env:INARI_GAME_DIR = Join-Path $root "Game.bak" }

if (-not $SkipTests) {
  & dotnet test (Join-Path $root "tests\InariOnline.Tests\InariOnline.Tests.csproj") -c $Configuration --nologo
  if ($LASTEXITCODE -ne 0) { throw "tests failed" }
}

& dotnet build (Join-Path $root "src\InariOnline.Mod\InariOnline.Mod.csproj") -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) { throw "build failed" }

$out = Join-Path $root "src\InariOnline.Mod\bin\$Configuration\netstandard2.1"
$dist = Join-Path $root "dist\InariOnline\BepInEx\plugins\InariOnline"
if (Test-Path $dist) { Remove-Item -Recurse -Force $dist }
New-Item -ItemType Directory -Force -Path $dist | Out-Null

$files = @(
  "InariOnline.Mod.dll", "InariOnline.Core.dll", "InariOnline.Transport.dll", "InariOnline.Steam.dll", "InariOnline.Game.dll",
  "InariOnline.Mod.pdb", "InariOnline.Core.pdb", "InariOnline.Transport.pdb", "InariOnline.Steam.pdb", "InariOnline.Game.pdb"
)
foreach ($f in $files) {
  $p = Join-Path $out $f
  if (Test-Path $p) { Copy-Item $p (Join-Path $dist $f) -Force }
}
$liteNet = Join-Path $env:USERPROFILE ".nuget\packages\litenetlib\1.3.5\lib\netstandard2.1\LiteNetLib.dll"
Copy-Item $liteNet (Join-Path $dist "LiteNetLib.dll") -Force
Copy-Item (Join-Path $root "assets\fonts\zpix-atlas.png") (Join-Path $dist "zpix-atlas.png") -Force
Copy-Item (Join-Path $root "assets\fonts\zpix-atlas.tsv") (Join-Path $dist "zpix-atlas.tsv") -Force
Copy-Item (Join-Path $root "assets\fonts\README.md") (Join-Path $dist "zpix-LICENSE-NOTICE.md") -Force

# 白名单断言：禁止任何游戏文件或 Valve 原生库进入发布包
$forbidden = Get-ChildItem $dist -Recurse -File | Where-Object { $_.Name -match "^(steam_api64?\.dll|Assembly-CSharp.*\.dll|Inari\.Runtime\.dll|Inari\.exe|steam_appid\.txt)$" }
if ($forbidden) { throw ("forbidden files in dist: " + ($forbidden.Name -join ", ")) }

if (-not $SkipDeploy) {
  $gameDir = Join-Path $root ".tools\game-run"
  if (-not (Test-Path $gameDir)) { $gameDir = $env:INARI_GAME_DIR }
  $deployDir = Join-Path $gameDir "BepInEx\plugins\InariOnline"
  if ($gameDir -and (Test-Path (Split-Path (Split-Path $deployDir)))) {
    New-Item -ItemType Directory -Force -Path $deployDir | Out-Null
    Copy-Item (Join-Path $dist "*") $deployDir -Force
    Write-Host "Deployed to $deployDir"
  } else {
    Write-Host "Skip deploy: no game dir found (set INARI_GAME_DIR)"
  }
}
Write-Host "Build OK: $dist"
