[CmdletBinding()]
param(
  [string]$BepInExDir,
  [string]$OutputDir
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'release-files.ps1')
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

if (!$OutputDir) { $OutputDir = Join-Path $root 'dist' }
if (!$BepInExDir) { $BepInExDir = Join-Path $root '.tools/bepinex' }
$OutputDir = Get-ReleaseOutputPath $OutputDir
$BepInExDir = (Resolve-Path -LiteralPath $BepInExDir).ProviderPath
$dist = Get-ReleaseDirectoryPath (Join-Path $OutputDir 'InariOnline')
$distPlugin = Join-Path $dist $releasePluginPath
$name = 'INARI-Online-0.1.0-playtest'
$outZip = Join-Path $OutputDir "$name.zip"

$coreDlls = @(
  '0Harmony.dll', '0Harmony20.dll', 'BepInEx.dll', 'BepInEx.Harmony.dll', 'BepInEx.Preloader.dll', 'HarmonyXInterop.dll',
  'Mono.Cecil.dll', 'Mono.Cecil.Mdb.dll', 'Mono.Cecil.Pdb.dll', 'Mono.Cecil.Rocks.dll', 'MonoMod.RuntimeDetour.dll', 'MonoMod.Utils.dll'
)
$loaderPaths = @('winhttp.dll', '.doorstop_version', 'changelog.txt') + @($coreDlls | ForEach-Object { "BepInEx/core/$_" })
$docs = @('PRIVACY.md', 'THIRD-PARTY-NOTICES.md')
$packFiles = @('doorstop_config.ini', 'README-安装说明.md', '启动游戏.ps1', 'licenses/LGPL-2.1.txt')
$packagePaths = $loaderPaths + $docs + $packFiles + $releasePluginPaths
$packageDirs = $releasePluginDirs + @('BepInEx/core/', 'licenses/')

Assert-ReleasePaths -Expected ($releasePluginDirs + $releasePluginPaths) -Actual @(Get-ReleaseTreePaths $dist)
Assert-PluginManifest $distPlugin
$loader = Get-ReleaseFile (Join-Path $BepInExDir 'BepInEx/core/BepInEx.dll')
$doorstopVersion = Get-ReleaseFile (Join-Path $BepInExDir '.doorstop_version')
if ($loader.VersionInfo.FileVersion -ne '5.4.23.5' -or (Get-Content -LiteralPath $doorstopVersion.FullName -Raw).Trim() -ne '4.5.0') {
  throw 'Expected the BepInEx 5.4.23.5 x64 distribution with Doorstop 4.5.0.'
}

$work = New-ReleaseStage $OutputDir
try {
  $stage = Join-Path $work 'package'
  Copy-ReleaseFiles $BepInExDir $stage $loaderPaths
  Copy-ReleaseFiles $dist $stage $releasePluginPaths
  Copy-ReleaseFiles $root $stage $docs
  Copy-ReleaseFiles (Join-Path $PSScriptRoot 'pack') $stage $packFiles
  Assert-PluginManifest (Join-Path $stage $releasePluginPath)
  Assert-ReleasePaths -Expected ($packageDirs + $packagePaths) -Actual @(Get-ReleaseTreePaths $stage)

  $stagedZip = Join-Path $work "$name.zip"
  $archive = [IO.Compression.ZipFile]::Open($stagedZip, [IO.Compression.ZipArchiveMode]::Create)
  try {
    foreach ($path in $packagePaths) {
      [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $stage $path), $path,
        [IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
  } finally { $archive.Dispose() }

  $archive = [IO.Compression.ZipFile]::OpenRead($stagedZip)
  try {
    Assert-ReleasePaths -Expected $packagePaths -Actual @($archive.Entries | ForEach-Object { $_.FullName })
    foreach ($entry in $archive.Entries) {
      $file = Get-ReleaseFile (Join-Path $stage $entry.FullName)
      $stream = $entry.Open()
      try {
        if ($entry.Length -ne $file.Length -or (Get-ReleaseStreamHash $stream) -ne (Get-ReleaseFileHash $file.FullName)) {
          throw "ZIP entry check failed: $($entry.FullName)"
        }
      } finally { $stream.Dispose() }
    }
  } finally { $archive.Dispose() }

  $size = (Get-ReleaseFile $stagedZip).Length
  $hash = Get-ReleaseFileHash $stagedZip
  $existing = Get-Item -LiteralPath $outZip -Force -ErrorAction SilentlyContinue
  if ($null -eq $existing) {
    [IO.File]::Move($stagedZip, $outZip)
  } else {
    if ($existing.PSIsContainer -or ($existing.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
      throw "Expected a regular ZIP destination: $outZip"
    }
    [IO.File]::Replace($stagedZip, $outZip, [NullString]::Value)
  }

  Write-Host "PACK OK: $outZip"
  Write-Host "SIZE: $size bytes"
  Write-Host "SHA256: $hash"
} finally {
  Remove-ReleaseStage $OutputDir $work
}
