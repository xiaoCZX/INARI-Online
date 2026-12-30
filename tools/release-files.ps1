$releasePluginPath = 'BepInEx/plugins/InariOnline'
$releaseDlls = @(
  'InariOnline.Mod.dll', 'InariOnline.Core.dll', 'InariOnline.Transport.dll',
  'InariOnline.Steam.dll', 'InariOnline.Game.dll', 'LiteNetLib.dll'
)
$releaseZpixAssets = @('zpix-atlas.png', 'zpix-atlas.tsv')
$releaseZpixNotice = 'zpix-LICENSE-NOTICE.md'

function Get-ReleaseDirectoryPath([string]$Path) {
  $fullPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
  $directory = [IO.DirectoryInfo]::new($fullPath)
  $fullPath = $directory.FullName
  if ($null -ne $directory.Parent) {
    $fullPath = $fullPath.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
  }
  while ($null -ne $directory) {
    $item = Get-Item -LiteralPath $directory.FullName -Force -ErrorAction SilentlyContinue
    if ($null -ne $item -and (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint))) {
      throw "Expected a regular directory: $($directory.FullName)"
    }
    $directory = $directory.Parent
  }
  return $fullPath
}

function Get-ReleaseOutputPath([string]$Path) {
  $fullPath = Get-ReleaseDirectoryPath $Path
  $directory = [IO.DirectoryInfo]::new((Join-Path $fullPath 'InariOnline'))
  while ($null -ne $directory) {
    if (Test-Path -LiteralPath (Join-Path $directory.FullName 'Inari.exe') -PathType Leaf) {
      throw "Release output cannot be inside a game directory: $($directory.FullName)"
    }
    $directory = $directory.Parent
  }
  return $fullPath
}

function Get-ReleaseFile([string]$Path) {
  $item = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
  if ($null -eq $item -or $item.PSIsContainer -or $item.Length -eq 0 -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw "Required file is missing, empty or not a regular file: $Path"
  }
  return $item
}

function Get-ReleaseStreamHash([IO.Stream]$Stream) {
  $sha256 = [Security.Cryptography.SHA256]::Create()
  try { return [BitConverter]::ToString($sha256.ComputeHash($Stream)).Replace('-', '') }
  finally { $sha256.Dispose() }
}

function Get-ReleaseFileHash([string]$Path) {
  $stream = [IO.File]::OpenRead($Path)
  try { return Get-ReleaseStreamHash $stream }
  finally { $stream.Dispose() }
}

function Get-ReleaseLanguagePaths([string]$Assets) {
  $source = Get-ReleaseDirectoryPath (Join-Path $Assets 'lang')
  $files = @(Get-ChildItem -LiteralPath $source -Force -File -Filter '*.json' | Sort-Object Name)
  if ($files.Count -eq 0) { throw "No language JSON files in $source" }
  foreach ($file in $files) {
    # Match the canonical locale filenames accepted by LanguageTable.Load.
    if ($file.Name -cnotmatch '\A[a-z]{2,3}(?:-[A-Z][a-z]{3})?(?:-[A-Z]{2}|-[0-9]{3})?\.json\z') {
      throw "Invalid release language filename: $($file.Name)"
    }
    $null = Get-ReleaseFile $file.FullName
    "lang/$($file.Name)"
  }
}

function Get-ReleaseTreePaths([string]$Directory, [string]$Prefix = '') {
  if (!(Test-Path -LiteralPath $Directory -PathType Container)) { throw "Missing directory: $Directory" }
  foreach ($item in Get-ChildItem -LiteralPath $Directory -Force) {
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Unexpected link: $($item.FullName)" }
    $path = $Prefix + $item.Name
    if ($item.PSIsContainer) {
      "$path/"
      Get-ReleaseTreePaths $item.FullName "$path/"
    } else {
      $path
    }
  }
}

function Assert-ReleasePaths([string[]]$Expected, [string[]]$Actual) {
  $remaining = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
  foreach ($path in $Expected) {
    if (!$remaining.Add($path)) { throw "Duplicate allowlist entry: $path" }
  }
  foreach ($path in $Actual) {
    if (!$remaining.Remove($path)) { throw "Unexpected or duplicate release path: $path" }
  }
  if ($remaining.Count -ne 0) { throw "Missing release paths: $($remaining -join ', ')" }
}

function Copy-ReleaseFiles([string]$Source, [string]$Destination, [string[]]$Paths) {
  foreach ($path in $Paths) {
    $inputFile = Get-ReleaseFile (Join-Path $Source $path)
    $target = Join-Path $Destination $path
    [IO.Directory]::CreateDirectory((Split-Path -Parent $target)) | Out-Null
    Copy-Item -LiteralPath $inputFile.FullName -Destination $target
  }
}

function New-PluginManifest([string]$Directory) {
  $files = foreach ($path in $releasePluginPayload) {
    $file = Get-ReleaseFile (Join-Path $Directory $path)
    [ordered]@{ path = $path; size = $file.Length; sha256 = Get-ReleaseFileHash $file.FullName }
  }
  [ordered]@{ schema = 1; files = @($files) } | ConvertTo-Json -Depth 4 |
    Set-Content -LiteralPath (Join-Path $Directory 'manifest.json') -Encoding UTF8
}

function Assert-PluginManifest([string]$Directory) {
  $Directory = Get-ReleaseDirectoryPath $Directory
  Assert-ReleasePaths -Expected ($releasePluginFiles + 'lang/') -Actual @(Get-ReleaseTreePaths $Directory)
  $manifestFile = Get-ReleaseFile (Join-Path $Directory 'manifest.json')
  $manifest = Get-Content -LiteralPath $manifestFile.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
  if ($manifest.schema -ne 1) { throw "Unsupported plugin manifest schema: $($manifestFile.FullName)" }
  Assert-ReleasePaths -Expected $releasePluginPayload -Actual @($manifest.files | ForEach-Object { $_.path })
  foreach ($entry in $manifest.files) {
    $file = Get-ReleaseFile (Join-Path $Directory $entry.path)
    if ($file.Length -ne $entry.size -or (Get-ReleaseFileHash $file.FullName) -ne $entry.sha256) {
      throw "Plugin manifest check failed: $($file.FullName)"
    }
  }
}

function New-ReleaseStage([string]$Parent) {
  $parentPath = Get-ReleaseDirectoryPath $Parent
  return [IO.Directory]::CreateDirectory((Join-Path $parentPath ('.inari-stage-' + [guid]::NewGuid().ToString('N')))).FullName
}

function Remove-ReleaseStage([string]$Parent, [string]$Path) {
  $parentPath = Get-ReleaseDirectoryPath $Parent
  $directory = Get-ReleaseDirectoryPath $Path
  if ([IO.Path]::GetDirectoryName($directory) -ne $parentPath -or (Split-Path -Leaf $directory) -notmatch '^\.inari-(stage|backup)-[0-9a-f]{32}$') {
    throw "Refusing to remove a directory outside the release staging area: $directory"
  }
  if (Test-Path -LiteralPath $directory -PathType Container) {
    $null = Get-ReleaseTreePaths $directory
    Remove-Item -LiteralPath $directory -Recurse -Force
  }
}

function Publish-ReleaseDirectory([string]$Stage, [string]$Target) {
  $targetPath = Get-ReleaseDirectoryPath $Target
  $stagePath = Get-ReleaseDirectoryPath $Stage
  $parent = [IO.Path]::GetDirectoryName($targetPath)
  if ([IO.Path]::GetDirectoryName($stagePath) -ne $parent -or (Split-Path -Leaf $targetPath) -ne 'InariOnline') {
    throw "Invalid InariOnline replacement: $stagePath -> $targetPath"
  }

  $mutex = [Threading.Mutex]::new($false, 'InariOnline.ReleaseDirectory')
  $locked = $false
  try {
    try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (!$locked) { throw 'Another InariOnline build or deployment is publishing. Retry after it finishes.' }
    $backup = Join-Path $parent ('.inari-backup-' + [guid]::NewGuid().ToString('N'))
    $hadTarget = Test-Path -LiteralPath $targetPath -PathType Container
    if ($hadTarget) {
      $null = Get-ReleaseTreePaths $targetPath
      [IO.Directory]::Move($targetPath, $backup)
    }
    try {
      [IO.Directory]::Move($stagePath, $targetPath)
    } catch {
      if ($hadTarget) {
        try { [IO.Directory]::Move($backup, $targetPath) }
        catch { throw "Could not restore $targetPath. The previous directory is at $backup. $_" }
      }
      throw
    }
    if ($hadTarget) { Remove-ReleaseStage $parent $backup }
  } finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
  }
}

$releaseAssets = Join-Path (Split-Path -Parent $PSScriptRoot) 'assets'
$releaseLanguagePaths = @(Get-ReleaseLanguagePaths $releaseAssets)
$releasePluginPayload = $releaseDlls + $releaseZpixAssets + $releaseZpixNotice + $releaseLanguagePaths
$releasePluginFiles = $releasePluginPayload + 'manifest.json'
$releasePluginPaths = @($releasePluginFiles | ForEach-Object { "$releasePluginPath/$_" })
$releasePluginDirs = @('BepInEx/', 'BepInEx/plugins/', "$releasePluginPath/", "$releasePluginPath/lang/")
