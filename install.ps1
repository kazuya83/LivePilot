# LivePilot installer (Windows)
#
#   irm https://raw.githubusercontent.com/kazuya83/LivePilot/main/install.ps1 | iex
#
# Pin a version:  $env:LIVEPILOT_VERSION = "0.1.0"; irm ... | iex
# Uninstall:      $env:LIVEPILOT_UNINSTALL = "1"; irm ... | iex
# Do not launch:  $env:LIVEPILOT_NO_LAUNCH = "1"; irm ... | iex
#
# It extracts the zip into %LOCALAPPDATA%\Programs\LivePilot and creates Start menu and
# desktop shortcuts. No administrator privileges and no .NET installation are required.
# Messages are in English on purpose: Windows PowerShell 5.1 can garble other text piped through iex.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'  # makes Invoke-WebRequest much faster

$repo = 'kazuya83/LivePilot'
$appName = 'LivePilot'
$version = if ($env:LIVEPILOT_VERSION) { $env:LIVEPILOT_VERSION } else { 'latest' }
$dest = Join-Path $env:LOCALAPPDATA "Programs\$appName"
$exe = Join-Path $dest "$appName.exe"
$startMenuLnk = Join-Path ([Environment]::GetFolderPath('Programs')) "$appName.lnk"
$desktopLnk = Join-Path ([Environment]::GetFolderPath('Desktop')) "$appName.lnk"

function Info($msg) { Write-Host "==> $msg" -ForegroundColor Cyan }
function Warn($msg) { Write-Host "Warning: $msg" -ForegroundColor Yellow }

function Stop-App {
  Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path -like "$dest\*" } | ForEach-Object {
    Info "Quitting running $appName"
    $_ | Stop-Process -Force -ErrorAction SilentlyContinue
  }
  Start-Sleep -Milliseconds 500
}

if ($env:LIVEPILOT_UNINSTALL) {
  Stop-App
  foreach ($p in @($dest, $startMenuLnk, $desktopLnk)) {
    if (Test-Path $p) { Remove-Item $p -Recurse -Force; Info "Removed: $p" }
  }
  Info 'Settings (%APPDATA%\LivePilot) and logs (%LOCALAPPDATA%\LivePilot) were left in place. Delete them manually if you no longer need them.'
  return
}

# The overlay is hidden from screen capture with an API that needs Windows 10 version 2004 or later
$build = [Environment]::OSVersion.Version.Build
if ($build -lt 19041) { throw "LivePilot needs Windows 10 version 2004 (build 19041) or later. This PC is build $build." }

# A 64-bit ARM PC reports ARM64 in one of these, depending on which PowerShell is running
$arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64' -or $env:PROCESSOR_ARCHITEW6432 -eq 'ARM64') { 'arm64' } else { 'x64' }
if (-not [Environment]::Is64BitOperatingSystem) { throw 'LivePilot needs 64-bit Windows.' }

[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

# Do not use the GitHub API (unauthenticated calls can hit the rate limit and return 403).
# The latest release is taken from the redirect target of github.com/.../releases/latest (.../releases/tag/v0.1.0).
Info "Fetching release information ($version)"
if ($version -eq 'latest') {
  $resp = Invoke-WebRequest -Uri "https://github.com/$repo/releases/latest" -Method Head -UseBasicParsing
  # Windows PowerShell 5.1 and PowerShell 7 expose the final URL differently
  $final = if ($resp.BaseResponse.ResponseUri) { $resp.BaseResponse.ResponseUri.AbsoluteUri } else { $resp.BaseResponse.RequestMessage.RequestUri.AbsoluteUri }
  $tag = ($final.TrimEnd('/') -split '/')[-1]
} else {
  $tag = "v$($version.TrimStart('v'))"
}
if ($tag -notmatch '^v\d') { throw "Release not found ($tag). See https://github.com/$repo/releases" }
$name = "livepilot-$($tag.TrimStart('v'))-win-$arch.zip"

$tmpDir = Join-Path $env:TEMP ("livepilot-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmpDir | Out-Null
try {
  $zip = Join-Path $tmpDir 'app.zip'
  $downloaded = $false
  $lastError = ''
  # github.com/.../releases/download/... sometimes answers 504 for a while, so retry a few times
  for ($attempt = 1; $attempt -le 3 -and -not $downloaded; $attempt++) {
    Info "Downloading: $name$(if ($attempt -gt 1) { " (retry $attempt/3)" })"
    try {
      Invoke-WebRequest -Uri "https://github.com/$repo/releases/download/$tag/$name" -OutFile $zip -UseBasicParsing
      $downloaded = $true
    } catch {
      $lastError = $_.Exception.Message
      # 404 means this file is not in the release; retrying will not help
      if ($_.Exception.Response -and [int]$_.Exception.Response.StatusCode -eq 404) { break }
      Start-Sleep -Seconds (2 * $attempt)
    }
  }
  if (-not $downloaded) {
    throw "Download failed: $name ($lastError). Check that $tag has this file at https://github.com/$repo/releases, or try again later"
  }
  Unblock-File -Path $zip

  Info 'Extracting...'
  $unpacked = Join-Path $tmpDir 'app'
  Expand-Archive -Path $zip -DestinationPath $unpacked -Force
  $found = Get-ChildItem $unpacked -Recurse -Filter "$appName.exe" | Select-Object -First 1
  if (-not $found) { throw "Could not find $appName.exe inside the zip" }

  Stop-App
  if (Test-Path $dest) { Remove-Item $dest -Recurse -Force }
  New-Item -ItemType Directory -Path (Split-Path $dest) -Force | Out-Null
  Move-Item -Path $found.DirectoryName -Destination $dest
} finally {
  Remove-Item $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
}
Get-ChildItem $dest -Recurse -File | Unblock-File

$shell = New-Object -ComObject WScript.Shell
foreach ($lnkPath in @($startMenuLnk, $desktopLnk)) {
  try {
    $lnk = $shell.CreateShortcut($lnkPath)
    $lnk.TargetPath = $exe
    $lnk.WorkingDirectory = $dest
    $lnk.IconLocation = "$exe,0"
    $lnk.Save()
  } catch {
    Warn "Could not create shortcut: $lnkPath"
  }
}

Info "Installed: $dest ($tag, $arch)"
Info "Launch it from `"$appName`" on the Start menu or the desktop. It lives in the notification area (system tray)."
Info 'Press Ctrl+Alt+Space to start or stop listening.'
Info 'To use your voice, turn on: Settings > Privacy & security > Speech > Online speech recognition.'

if (-not $env:LIVEPILOT_NO_LAUNCH) {
  Info 'Launching'
  Start-Process -FilePath $exe -WorkingDirectory $dest
}
