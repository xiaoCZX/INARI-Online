[CmdletBinding(DefaultParameterSetName = 'Build')]
param(
  [string]$Configuration = 'Release',
  [string]$DotnetPath,
  [string]$GameDir = $env:INARI_GAME_DIR,
  [string]$BepInExCoreDir = $env:BepInExCoreDir,
  [string]$OutputDir,
  [switch]$SkipTests,
  [Parameter(ParameterSetName = 'Build')][switch]$SkipDeploy,
  [Parameter(Mandatory, ParameterSetName = 'TestCopy')][switch]$DeployTestCopy,
  [Parameter(Mandatory, ParameterSetName = 'Game')][string]$DeployGameDir,
  [Parameter(ParameterSetName = 'Game')][switch]$ConfirmGameDeploy
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'release-files.ps1')

if (!$OutputDir) { $OutputDir = Join-Path $root 'dist' }
$OutputDir = Get-ReleaseOutputPath $OutputDir
if (!$GameDir) { $GameDir = Join-Path $root 'Game.bak' }
if (!$BepInExCoreDir) { $BepInExCoreDir = Join-Path $root '.tools/bepinex/BepInEx/core' }
if (!$DotnetPath) {
  $DotnetPath = Join-Path $root '.tools/dotnet/dotnet.exe'
  if (!(Test-Path -LiteralPath $DotnetPath -PathType Leaf)) { $DotnetPath = 'dotnet' }
}

$deployParent = $null
if ($DeployGameDir -and !$ConfirmGameDeploy) {
  throw 'Deployment to -DeployGameDir requires explicit -ConfirmGameDeploy.'
}
if ($DeployTestCopy) { $DeployGameDir = Join-Path $root '.tools/game-run' }
if ($DeployGameDir) {
  $targetGame = Get-ReleaseDirectoryPath $DeployGameDir
  $null = Get-ReleaseFile (Join-Path $targetGame 'Inari.exe')
  $deployParent = Get-ReleaseDirectoryPath (Join-Path $targetGame 'BepInEx/plugins')
}

$GameDir = (Resolve-Path -LiteralPath $GameDir).ProviderPath
$BepInExCoreDir = (Resolve-Path -LiteralPath $BepInExCoreDir).ProviderPath
$gameManaged = Join-Path $GameDir 'Inari_Data/Managed'
$modProject = Join-Path $root 'src/InariOnline.Mod/InariOnline.Mod.csproj'
$gameProject = Join-Path $root 'src/InariOnline.Game/InariOnline.Game.csproj'
$steamProject = Join-Path $root 'src/InariOnline.Steam/InariOnline.Steam.csproj'
foreach ($path in @('Inari.exe', 'Inari_Data/boot.config', 'Inari_Data/Plugins/x86_64/steam_api64.dll')) {
  $null = Get-ReleaseFile (Join-Path $GameDir $path)
}
foreach ($project in @($modProject, $gameProject, $steamProject)) {
  [xml]$projectXml = Get-Content -LiteralPath $project -Raw -Encoding UTF8
  foreach ($hint in $projectXml.SelectNodes('//Reference/HintPath')) {
    $reference = $hint.InnerText.Replace('$(InariGameDir)', $GameDir).Replace('$(GameManagedDir)', $gameManaged)
    $reference = $reference.Replace('$(BepInExCoreDir)', $BepInExCoreDir)
    $null = Get-ReleaseFile $reference
  }
}

if (!$SkipTests) {
  & $DotnetPath test (Join-Path $root 'tests/InariOnline.Tests/InariOnline.Tests.csproj') -c $Configuration --nologo
  if ($LASTEXITCODE -ne 0) { throw "Tests failed (exit $LASTEXITCODE)." }
}

$compilerOutput = New-ReleaseStage $OutputDir
$stage = $null
try {
  & $DotnetPath build $modProject -c $Configuration --nologo -o $compilerOutput "-p:InariGameDir=$GameDir" "-p:BepInExCoreDir=$BepInExCoreDir"
  if ($LASTEXITCODE -ne 0) { throw "Build failed (exit $LASTEXITCODE)." }

  $builtDlls = @(Get-ChildItem -LiteralPath $compilerOutput -Force -File -Filter '*.dll' | ForEach-Object { $_.Name })
  Assert-ReleasePaths -Expected $releaseDlls -Actual $builtDlls
  $stage = New-ReleaseStage $OutputDir
  $stagePlugin = Join-Path $stage $releasePluginPath
  Copy-ReleaseFiles $compilerOutput $stagePlugin $releaseDlls
  $fontSource = Get-ReleaseDirectoryPath (Join-Path $releaseAssets 'fonts')
  Copy-ReleaseFiles $fontSource $stagePlugin $releaseZpixAssets
  $fontNotice = Get-ReleaseFile (Join-Path $fontSource 'README.md')
  Copy-Item -LiteralPath $fontNotice.FullName -Destination (Join-Path $stagePlugin $releaseZpixNotice)
  Copy-ReleaseFiles $releaseAssets $stagePlugin $releaseLanguagePaths
  New-PluginManifest $stagePlugin
  Assert-PluginManifest $stagePlugin
  Assert-ReleasePaths -Expected ($releasePluginDirs + $releasePluginPaths) -Actual @(Get-ReleaseTreePaths $stage)

  $dist = Join-Path $OutputDir 'InariOnline'
  Publish-ReleaseDirectory $stage $dist
  Write-Host "BUILD OK: $dist"
} finally {
  if ($stage) { Remove-ReleaseStage $OutputDir $stage }
  Remove-ReleaseStage $OutputDir $compilerOutput
}

if ($deployParent) {
  $deployStage = New-ReleaseStage $deployParent
  try {
    Copy-ReleaseFiles (Join-Path $dist $releasePluginPath) $deployStage $releasePluginFiles
    Assert-PluginManifest $deployStage
    $deployTarget = Join-Path $deployParent 'InariOnline'
    Publish-ReleaseDirectory $deployStage $deployTarget
    Write-Host "DEPLOY OK: $deployTarget"
  } finally {
    Remove-ReleaseStage $deployParent $deployStage
  }
}
