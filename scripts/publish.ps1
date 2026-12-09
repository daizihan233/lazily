<#
    Assembles a runnable Lazily folder from the three projects that actually ship:
      Lively.exe (core)  ->  <out>/
      Lively.UI.WinUI    ->  <out>/plugins/UI/
      Lively.Player.WebView2 ->  <out>/plugins/webview2/

    Lively.csproj copies Plugins\** into the core output, but that folder is gitignored, so a
    fresh clone does not have it. This script therefore stages it first: the Watchdog helper is
    built here from source, and mpv.exe must already be present (see "plugins/mpv" below).
    ffmpeg/steamcmd are linked into the UI output by Lively.UI.WinUI.csproj.

    Usage:
      pwsh -File scripts/publish.ps1                  # build + assemble into dist/lazily
      pwsh -File scripts/publish.ps1 -SkipBuild       # assemble whatever is already built
      pwsh -File scripts/publish.ps1 -Zip             # also produce dist/lazily.zip (portable copy)

    The zip is for handing someone a folder to unzip. It is NOT the auto-update package:
    the updater runs the downloaded file directly with Inno Setup switches
    (/SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS), so latest.json must point at an
    Inno installer .exe, not at this archive. See docs/lazily-wallpaper-engine.md.
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Platform = 'x64',
    [string]$Output = '',
    [switch]$SkipBuild,
    [switch]$Zip
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $Output) { $Output = Join-Path $root 'dist\lazily' }
$Output = [System.IO.Path]::GetFullPath($Output)

$projects = @(
    (Join-Path $root 'src\Lively\Lively\Lively.csproj'),
    (Join-Path $root 'src\Lively\Lively.UI.WinUI\Lively.UI.WinUI.csproj'),
    (Join-Path $root 'src\Lively\Lively.Player.WebView2\Lively.Player.WebView2.csproj')
)

$watchdogProject = Join-Path $root 'src\Lively\Lively.Utility.Watchdog\Lively.Utility.Watchdog.csproj'
$pluginsDir = Join-Path $root 'src\Lively\Lively\Plugins'

# Lively.UI.WinUI.csproj declares <RuntimeIdentifiers>win-x86;win-x64;win-arm64</RuntimeIdentifiers>.
# Without an explicit RID the NuGet native assets of ALL of those platforms are copied into the
# output, which is where the ~490MB of linux/osx/android/ios binaries came from (the app only
# ever runs the Windows ones). Pinning the RID keeps just win-x64 and drops the rest.
$runtimeId = switch ($Platform) {
    'x64'   { 'win-x64' }
    'x86'   { 'win-x86' }
    'arm64' { 'win-arm64' }
    default { throw "unsupported platform: $Platform" }
}

# A RID-scoped build does not delete output left by an earlier RID-less build, so stale
# runtimes/ folders survive and get mirrored into the publish. Reset the outputs to make the
# result depend on the sources only.
function Reset-ProjectOutput([string]$project) {
    if ($SkipBuild) { return }
    $dir = Split-Path -Parent $project
    foreach ($sub in @('bin', 'obj')) {
        $path = Join-Path $dir $sub
        if (Test-Path $path) { Remove-Item $path -Recurse -Force }
    }
}

# src/Lively/Lively/Plugins/ is gitignored, so it is not in a fresh clone. Everything the core
# needs at runtime has to be staged there BEFORE the core build, because that is when
# Lively.csproj copies the folder into its output.
function Stage-Plugins {
    $watchdogOut = Join-Path $pluginsDir 'Watchdog\Lively.Watchdog'
    $mpvExe = Join-Path $pluginsDir 'mpv\mpv.exe'

    if (-not $SkipBuild) {
        Write-Host "build Lively.Utility.Watchdog.csproj (for Plugins\Watchdog) ..."
        Reset-ProjectOutput $watchdogProject
        & dotnet build $watchdogProject -c $Configuration -p:Platform=$Platform -p:RuntimeIdentifier=$runtimeId -v:q
        if ($LASTEXITCODE -ne 0) { throw "build failed: $watchdogProject" }
    }

    $watchdogExe = Join-Path (Split-Path -Parent $watchdogProject) "bin\$Platform\$Configuration\Lively.Utility.Watchdog.exe"
    if (-not (Test-Path $watchdogExe)) { throw "no watchdog build output: $watchdogExe" }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $watchdogOut) | Out-Null
    Copy-Item $watchdogExe $watchdogOut -Force
    Write-Host "  staged Plugins\Watchdog\Lively.Watchdog"

    if (-not (Test-Path $mpvExe)) {
        throw ("missing plugins\mpv\mpv.exe. Video wallpapers need it, and it is not in the repo " +
            "(src/Lively/Lively/Plugins/ is gitignored). Put an mpv build there: take " +
            "'mpv.exe' + 'd3dcompiler_43.dll' from a shinchiro/mpv-winbuild-cmake x86_64 release " +
            "and copy them into $pluginsDir\mpv\ . See docs/lazily-wallpaper-engine.md.")
    }
    Write-Host "  ok      Plugins\mpv\mpv.exe"
}

Stage-Plugins

if (-not $SkipBuild) {
    foreach ($project in $projects) {
        Write-Host "build $(Split-Path -Leaf $project) ..."
        Reset-ProjectOutput $project
        & dotnet build $project -c $Configuration -p:Platform=$Platform -p:RuntimeIdentifier=$runtimeId -v:q
        if ($LASTEXITCODE -ne 0) { throw "build failed: $project" }
    }
}

function Get-ProjectOutput([string]$project, [string]$tfmPattern) {
    $base = Join-Path (Split-Path -Parent $project) "bin\$Platform\$Configuration"
    if (-not (Test-Path $base)) { throw "no build output: $base" }
    $root = $base
    if ($tfmPattern) {
        $dir = Get-ChildItem $base -Directory -Filter $tfmPattern | Select-Object -First 1
        if (-not $dir) { throw "no $tfmPattern output under $base" }
        $root = $dir.FullName
    }
    # A RID-scoped build nests the runnable files one level deeper, under the runtime identifier.
    $ridDir = Join-Path $root $runtimeId
    if (Test-Path $ridDir) { return $ridDir }
    return $root
}

# A running build holds Lively.exe/mpv.exe open, which makes robocopy fail halfway and
# leaves a mixed folder. Catch it up front with an actionable message instead.
# Only a process running FROM the output folder actually holds these files open. A separate
# installed copy (e.g. D:\Lazily) can keep running while a new build is assembled elsewhere.
$outputFull = [System.IO.Path]::GetFullPath($Output).TrimEnd('\') + '\'
$running = @(Get-Process -Name 'Lively','Lively.UI.WinUI','Lively.Player.WebView2','mpv' -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($outputFull, [System.StringComparison]::OrdinalIgnoreCase) })
if ($running.Count -gt 0) {
    throw ("close the published app first (still running: " +
        (($running | ForEach-Object { $_.ProcessName } | Select-Object -Unique) -join ', ') + ")")
}

function Copy-Tree([string]$source, [string]$destination) {
    New-Item -ItemType Directory -Force -Path $destination | Out-Null
    robocopy $source $destination /MIR /NFL /NDL /NJH /NJS /NP /R:1 /W:1 | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed ($LASTEXITCODE): $source -> $destination" }
    $global:LASTEXITCODE = 0
}

# steamcmd keeps its sign-in session (config\config.vdf refresh token) and downloaded workshop
# items inside its own folder. /MIR purges destination directories the source does not have, so
# excluding them is not enough: the state is moved aside before the mirror and put back after.
# Without this every publish wiped the session and forced a fresh Steam login.
$steamCmdStateDirs = @('config', 'userdata', 'steamapps', 'appcache', 'depotcache', 'logs')

function Save-SteamCmdState([string]$live, [string]$backup) {
    if (Test-Path $backup) { Remove-Item $backup -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $backup | Out-Null
    foreach ($dir in $steamCmdStateDirs) {
        $from = Join-Path $live $dir
        if (Test-Path $from) {
            Copy-Item $from (Join-Path $backup $dir) -Recurse -Force
        }
    }
}

function Restore-SteamCmdState([string]$live, [string]$backup) {
    if (-not (Test-Path $backup)) { return }
    New-Item -ItemType Directory -Force -Path $live | Out-Null
    foreach ($dir in $steamCmdStateDirs) {
        $from = Join-Path $backup $dir
        if (Test-Path $from) {
            $to = Join-Path $live $dir
            if (Test-Path $to) { Remove-Item $to -Recurse -Force }
            Copy-Item $from $to -Recurse -Force
        }
    }
    Remove-Item $backup -Recurse -Force
}

$coreOut = Get-ProjectOutput $projects[0] 'net9.0-windows*'
$uiOut = Get-ProjectOutput $projects[1] 'net9.0-windows*'
$playerOut = Get-ProjectOutput $projects[2] $null

Write-Host "assembling $Output"
# The backup must happen before the FIRST mirror: the core mirror already purges plugins\UI
# (its own Plugins folder only holds the watchdog and mpv), which would take steamcmd with it.
$liveSteamCmd = Join-Path $Output 'plugins\UI\plugins\steamcmd'
$steamCmdBackup = Join-Path $env:TEMP ('lazily_steamcmd_state_' + [guid]::NewGuid().ToString('N').Substring(0, 8))
Save-SteamCmdState $liveSteamCmd $steamCmdBackup

Copy-Tree $coreOut $Output
Copy-Tree $uiOut (Join-Path $Output 'plugins\UI')
Restore-SteamCmdState $liveSteamCmd $steamCmdBackup
Copy-Tree $playerOut (Join-Path $Output 'plugins\webview2')

# Everything below is required for one of the features to work at runtime; a partial
# copy would only fail later on the target machine, so fail here instead.
$required = @(
    @{ Path = 'Lively.exe'; Why = 'core' },
    @{ Path = 'plugins\UI\Lively.UI.WinUI.exe'; Why = 'UI' },
    @{ Path = 'plugins\webview2\Lively.Player.WebView2.exe'; Why = 'scene/web player' },
    @{ Path = 'plugins\webview2\WebView2Loader.dll'; Why = 'scene/web player' },
    @{ Path = 'plugins\mpv\mpv.exe'; Why = 'video wallpapers' },
    @{ Path = 'plugins\Watchdog\Lively.Watchdog'; Why = 'watchdog' },
    @{ Path = 'plugins\UI\plugins\ffmpeg\ffmpeg.exe'; Why = 'transcoding' },
    @{ Path = 'plugins\UI\plugins\steamcmd\steamcmd.exe'; Why = 'workshop download' },
    @{ Path = 'plugins\UI\Assets\we2lively\webwallgl.global.min.js'; Why = 'scene renderer' }
)

$missing = @()
foreach ($item in $required) {
    $full = Join-Path $Output $item.Path
    if (Test-Path $full) {
        Write-Host ("  ok   {0}" -f $item.Path)
    } else {
        $missing += ("{0} ({1})" -f $item.Path, $item.Why)
    }
}
if ($missing.Count -gt 0) {
    throw ("missing from publish (see 'staging' above for how each is produced): " + ($missing -join '; '))
}

# The updater compares the installer's AppVersion against the running assembly. If the two
# drift apart the app updates, still sees a newer version, and offers the same update forever.
$assemblyVersion = (Get-Item (Join-Path $Output 'Lively.exe')).VersionInfo.FileVersion
$issFile = Join-Path $root 'src\installer\Script_x64.iss'
if (Test-Path $issFile) {
    $issVersion = (Select-String -Path $issFile -Pattern '^#define MyAppVersion "([^"]+)"' |
        Select-Object -First 1).Matches.Groups[1].Value
    if ($issVersion -and $issVersion -ne $assemblyVersion) {
        throw ("version mismatch: Lively.exe is $assemblyVersion but Script_x64.iss says $issVersion. " +
            "Installing it would leave the app reporting an update forever; update both together.")
    }
    Write-Host ("  version {0} (matches the installer script)" -f $assemblyVersion)
}

$bytes = (Get-ChildItem $Output -Recurse -File | Measure-Object -Property Length -Sum).Sum
Write-Host ("publish ready: {0} ({1:N1} MB, {2} files)" -f $Output, ($bytes / 1MB), (Get-ChildItem $Output -Recurse -File).Count)

if ($Zip) {
    $archive = Join-Path (Split-Path -Parent $Output) 'lazily.zip'
    if (Test-Path $archive) { Remove-Item $archive -Force }
    Write-Host "compressing $archive ..."
    Compress-Archive -Path (Join-Path $Output '*') -DestinationPath $archive -CompressionLevel Optimal
    Write-Host ("archive: {0} ({1:N1} MB)" -f $archive, ((Get-Item $archive).Length / 1MB))
}
