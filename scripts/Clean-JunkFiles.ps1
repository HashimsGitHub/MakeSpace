#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Removes temporary and junk files to free disk space. Never touches the Downloads folder.

.DESCRIPTION
    Only deletes data that Windows or the app rebuilds automatically:
      - User and Windows temp folders (files older than -MinAgeDays)
      - Windows Update download cache, Delivery Optimization cache
      - Error reports, crash dumps, thumbnail cache, IE/Edge legacy cache
      - Browser caches (Chrome, Edge, Brave, Opera, Firefox) - NOT history, cookies, passwords
      - App caches (Teams, Discord, VS Code, Slack, Spotify, GPU shader caches, npm/pip)
      - Windows component store cleanup (DISM, keeps uninstall ability for current updates)
      - Recycle Bin (asks first)
      - Optionally Disk Cleanup (cleanmgr) with only its safe options

    Your Downloads, Documents, Desktop, Pictures, app settings and saved logins are not touched.

.PARAMETER DryRun
    Show how much would be freed, delete nothing.

.PARAMETER MinAgeDays
    Only delete temp-folder files older than this (default 1), so running installers aren't broken.

.PARAMETER SkipBrowsers
    Don't clear browser caches.

.PARAMETER RunDiskCleanup
    Also run Windows Disk Cleanup (cleanmgr) silently with only its safe options (never Downloads,
    Recycle Bin, File History versions, driver packages or Windows rollback files).

.PARAMETER UserProfilePath
    Profile to clean (default: the current user's profile).

.EXAMPLE
    .\Clean-JunkFiles.ps1 -DryRun
    .\Clean-JunkFiles.ps1
    .\Clean-JunkFiles.ps1 -RunDiskCleanup
#>
[CmdletBinding()]
param(
    [switch]$DryRun,
    [int]$MinAgeDays = 1,
    [switch]$SkipBrowsers,
    [switch]$RunDiskCleanup,
    [string]$UserProfilePath = $env:USERPROFILE
)

$ErrorActionPreference = 'Continue'
$Local   = Join-Path $UserProfilePath 'AppData\Local'
$Roaming = Join-Path $UserProfilePath 'AppData\Roaming'
$LocalLow = Join-Path $UserProfilePath 'AppData\LocalLow'

$logFile = Join-Path ([Environment]::GetFolderPath('Desktop')) "junk-cleanup-$(Get-Date -Format yyyyMMdd-HHmm).log"
Start-Transcript -Path $logFile -Force | Out-Null

# ---------------------------------------------------------------------------
# Protected folders: nothing at or under these paths is ever deleted
# ---------------------------------------------------------------------------
$Protected = [System.Collections.Generic.List[string]]::new()
$Protected.Add((Join-Path $UserProfilePath 'Downloads'))
try {
    # Real Downloads location (in case it was moved, e.g. to D:\ or OneDrive)
    $dl = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders' -ErrorAction Stop).'{374DE290-123F-4565-9164-39C4925E467B}'
    if ($dl) { $Protected.Add([Environment]::ExpandEnvironmentVariables($dl)) }
} catch {}
foreach ($f in 'Desktop','MyDocuments','MyPictures','MyMusic','MyVideos') {
    $p = [Environment]::GetFolderPath($f); if ($p) { $Protected.Add($p) }
}
# Classic Outlook opens attachments from this folder; edits saved there exist nowhere else.
$Protected.Add((Join-Path $UserProfilePath 'AppData\Local\Microsoft\Windows\INetCache\Content.Outlook'))
foreach ($ver in '16.0','15.0','14.0') {
    foreach ($root in 'HKCU:\Software\Microsoft\Office', 'HKCU:\Software\Policies\Microsoft\Office') {
        try {
            $v = (Get-ItemProperty "$root\$ver\Outlook\Security" -ErrorAction Stop).OutlookSecureTempFolder
            if ($v) { $Protected.Add([Environment]::ExpandEnvironmentVariables($v)) }
        } catch {}
    }
}
$Protected = $Protected | ForEach-Object { $_.TrimEnd('\') } | Sort-Object -Unique

function Test-Protected([string]$path) {
    foreach ($p in $Protected) {
        if ($path -eq $p -or $path.StartsWith("$p\", [StringComparison]::OrdinalIgnoreCase)) { return $true }
    }
    $false
}

# ---------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------
$script:Results = [System.Collections.Generic.List[object]]::new()

# Walks a folder WITHOUT following junctions or symbolic links. (Windows PowerShell 5.1's
# Get-ChildItem -Recurse does follow them, which could lead a cleanup outside the cache folder.)
function Get-SafeItems {
    param([string]$Root, [string]$Filter = '*', [switch]$Directories)
    try { $rootInfo = [System.IO.DirectoryInfo]::new($Root) } catch { return }
    if (-not $rootInfo.Exists) { return }
    if ($rootInfo.Attributes -band [IO.FileAttributes]::ReparsePoint) { return }
    $stack = [System.Collections.Generic.Stack[System.IO.DirectoryInfo]]::new()
    $stack.Push($rootInfo)
    while ($stack.Count -gt 0) {
        $d = $stack.Pop()
        try { $entries = $d.GetFileSystemInfos() } catch { continue }
        foreach ($e in $entries) {
            if ($e.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }   # never follow links
            if ($e -is [System.IO.DirectoryInfo]) {
                $stack.Push($e)
                if ($Directories) { $e }
            } elseif (-not $Directories -and $e.Name -like $Filter) {
                $e
            }
        }
    }
}

function Get-SizeBytes([string]$path) {
    $s = (Get-SafeItems -Root $path | Measure-Object Length -Sum).Sum
    if ($s) { [long]$s } else { 0 }
}

function Format-Size([double]$bytes) {
    if ($bytes -ge 1GB) { '{0:N2} GB' -f ($bytes / 1GB) }
    elseif ($bytes -ge 1MB) { '{0:N1} MB' -f ($bytes / 1MB) }
    else { '{0:N0} KB' -f ($bytes / 1KB) }
}

# Empties a folder's contents (keeps the folder itself). Supports wildcards in the path.
function Clear-Target {
    param(
        [string]$Label,
        [string]$Path,
        [int]$OlderThanDays = 0,
        [string]$Filter = '*'
    )
    $resolved = @(Resolve-Path -Path $Path -ErrorAction SilentlyContinue | ForEach-Object { $_.ProviderPath })
    foreach ($dir in $resolved) {
        if (Test-Protected $dir) { Write-Host "  SKIP (protected): $dir" -ForegroundColor DarkYellow; continue }
        if (-not (Test-Path -LiteralPath $dir -PathType Container)) { continue }

        $cutoff = (Get-Date).AddDays(-$OlderThanDays)
        $files = @(Get-SafeItems -Root $dir -Filter $Filter |
                 Where-Object { $_.LastWriteTime -lt $cutoff -and -not (Test-Protected $_.FullName) })
        $before = ($files | Measure-Object Length -Sum).Sum; if (-not $before) { $before = 0 }

        $freed = 0
        if ($DryRun) {
            $freed = $before
        } else {
            foreach ($f in $files) {
                try { Remove-Item -LiteralPath $f.FullName -Force -ErrorAction Stop; $freed += $f.Length } catch { }  # in-use files are skipped
            }
            # remove empty subfolders (deepest first), never the target folder itself
            Get-SafeItems -Root $dir -Directories |
                Sort-Object { $_.FullName.Length } -Descending |
                Where-Object { -not (Test-Protected $_.FullName) } |
                ForEach-Object { try { $_.Delete() } catch { } }   # Delete() without arguments only removes EMPTY folders
        }
        if ($freed -gt 0) {
            Write-Host ("  {0,-38} {1,10}   {2}" -f $Label, (Format-Size $freed), $dir)
            $script:Results.Add([pscustomobject]@{ Item = $Label; Path = $dir; Bytes = $freed })
        }
    }
}

function Write-Section($t) { Write-Host ""; Write-Host "== $t ==" -ForegroundColor Cyan }

$drive = (Split-Path $env:SystemDrive -Qualifier)
$freeBefore = (Get-PSDrive ($drive.TrimEnd(':'))).Free

Write-Host "Junk file cleanup  $(if ($DryRun) {'(DRY RUN - nothing will be deleted)'})" -ForegroundColor Green
Write-Host "Profile: $UserProfilePath"
Write-Host "Protected (never touched):"; $Protected | ForEach-Object { Write-Host "   $_" -ForegroundColor DarkGray }

# ---------------------------------------------------------------------------
# DISM component cleanup is started now and collected at the end. It spends its minutes waiting on the
# servicing stack rather than the disk, so it overlaps with everything below instead of adding to it.
# Its own analysis says in well under a minute whether there is anything to reclaim; the slow
# StartComponentCleanup only runs when the answer is yes.
# ---------------------------------------------------------------------------
$dismJob = $null
if (-not $DryRun) {
    $dismJob = Start-Job -ScriptBlock {
        $report = & Dism.exe /English /Online /Cleanup-Image /AnalyzeComponentStore 2>&1 | Out-String
        if ($report -match 'Component Store Cleanup Recommended\s*:\s*No') {
            $last = if ($report -match 'Date of Last Cleanup\s*:\s*(\S.*?)\s*$') { " (last cleaned $($Matches[1]))" } else { '' }
            return "Component store is already clean$last, nothing to remove."
        }
        $why = if ($report -match 'Number of Reclaimable Packages\s*:\s*(\d+)') { "$($Matches[1]) superseded package(s)" } else { 'cleanup recommended' }
        & Dism.exe /Online /Cleanup-Image /StartComponentCleanup /Quiet /NoRestart | Out-Null
        "Removed $why (DISM exit code $LASTEXITCODE)."
    }
}

# ---------------------------------------------------------------------------
Write-Section "Temporary files"
# ---------------------------------------------------------------------------
Clear-Target 'User temp'               (Join-Path $Local 'Temp')              -OlderThanDays $MinAgeDays
Clear-Target 'Windows temp'            (Join-Path $env:windir 'Temp')         -OlderThanDays $MinAgeDays
# Note: C:\Windows\Installer is deliberately NOT touched - Windows needs it to repair/uninstall apps

# ---------------------------------------------------------------------------
Write-Section "Windows caches and logs"
# ---------------------------------------------------------------------------
# Windows Update downloads - skipped while updates are waiting for a restart (they may still be needed)
$restartPending = (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired') -or
                  (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending')
if ($restartPending) {
    Write-Host "  Windows Update downloads: SKIPPED - updates are waiting for a restart. Restart, then run again." -ForegroundColor Yellow
} else {
    if (-not $DryRun) {
        'wuauserv','bits','dosvc' | ForEach-Object { Stop-Service $_ -Force -ErrorAction SilentlyContinue }
    }
    Clear-Target 'Windows Update downloads'  (Join-Path $env:windir 'SoftwareDistribution\Download')
    if (-not $DryRun) { 'wuauserv','bits','dosvc' | ForEach-Object { Start-Service $_ -ErrorAction SilentlyContinue } }
}

# Delivery Optimization (update sharing cache)
$doPath = Join-Path $env:windir 'ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache'
if (Get-Command Delete-DeliveryOptimizationCache -ErrorAction SilentlyContinue) {
    $doSize = Get-SizeBytes $doPath
    if (-not $DryRun) { Delete-DeliveryOptimizationCache -Force -ErrorAction SilentlyContinue }
    if ($doSize -gt 0) {
        Write-Host ("  {0,-38} {1,10}" -f 'Delivery Optimization cache', (Format-Size $doSize))
        $script:Results.Add([pscustomobject]@{ Item = 'Delivery Optimization cache'; Path = $doPath; Bytes = $doSize })
    }
}

Clear-Target 'Error reports (system)'    (Join-Path $env:ProgramData 'Microsoft\Windows\WER\ReportArchive')
Clear-Target 'Error reports (system)'    (Join-Path $env:ProgramData 'Microsoft\Windows\WER\ReportQueue')
Clear-Target 'Error reports (user)'      (Join-Path $Local 'Microsoft\Windows\WER')
Clear-Target 'Crash dumps (user)'        (Join-Path $Local 'CrashDumps')
Clear-Target 'Minidumps'                 (Join-Path $env:windir 'Minidump')
if (Test-Path (Join-Path $env:windir 'MEMORY.DMP')) {
    $m = Get-Item (Join-Path $env:windir 'MEMORY.DMP') -Force
    if (-not $DryRun) { Remove-Item $m.FullName -Force -ErrorAction SilentlyContinue }
    Write-Host ("  {0,-38} {1,10}" -f 'Full memory dump', (Format-Size $m.Length))
    $script:Results.Add([pscustomobject]@{ Item = 'Full memory dump'; Path = $m.FullName; Bytes = $m.Length })
}
Clear-Target 'Thumbnail cache'           (Join-Path $Local 'Microsoft\Windows\Explorer') -Filter 'thumbcache_*.db'
Clear-Target 'Icon cache'                (Join-Path $Local 'Microsoft\Windows\Explorer') -Filter 'iconcache_*.db'
Clear-Target 'Internet cache (legacy)'   (Join-Path $Local 'Microsoft\Windows\INetCache')
Clear-Target 'Windows Defender scans history' (Join-Path $env:ProgramData 'Microsoft\Windows Defender\Scans\History\Results') -OlderThanDays 30
Clear-Target 'Old Windows logs'          (Join-Path $env:windir 'Logs\CBS') -Filter '*.cab'
Clear-Target 'Setup logs'                (Join-Path $env:windir 'Panther') -Filter '*.log' -OlderThanDays 30

# ---------------------------------------------------------------------------
Write-Section "Browser caches (history, cookies and passwords are kept)"
# ---------------------------------------------------------------------------
if (-not $SkipBrowsers) {
    $browserProcs = 'chrome','msedge','brave','opera','firefox'
    $running = Get-Process -Name $browserProcs -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Name -Unique
    $doBrowsers = $true
    if ($running -and -not $DryRun) {
        Write-Host "  Browsers open: $($running -join ', '). Their caches are locked while running." -ForegroundColor Yellow
        $ans = Read-Host "  Close them now? Tabs will restore on next start. (y = close, n = skip browsers)"
        if ($ans -match '^[yY]') { Get-Process -Name $browserProcs -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 2 }
        else { $doBrowsers = $false }
    }
    if ($doBrowsers) {
        $chromium = @{
            'Chrome' = Join-Path $Local 'Google\Chrome\User Data'
            'Edge'   = Join-Path $Local 'Microsoft\Edge\User Data'
            'Brave'  = Join-Path $Local 'BraveSoftware\Brave-Browser\User Data'
            'Opera'  = Join-Path $Roaming 'Opera Software\Opera Stable'
        }
        foreach ($b in $chromium.GetEnumerator()) {
            if (-not (Test-Path $b.Value)) { continue }
            # profiles: Default, Profile 1, Profile 2 ... (Opera keeps cache at the root)
            $profiles = @(Get-ChildItem $b.Value -Directory -ErrorAction SilentlyContinue |
                          Where-Object { $_.Name -eq 'Default' -or $_.Name -like 'Profile *' } | ForEach-Object FullName)
            if (-not $profiles) { $profiles = @($b.Value) }
            foreach ($p in $profiles) {
                foreach ($c in 'Cache','Code Cache','GPUCache','Service Worker\CacheStorage','Service Worker\ScriptCache','DawnCache','DawnWebGPUCache','DawnGraphiteCache') {
                    Clear-Target "$($b.Key) cache" (Join-Path $p $c)
                }
            }
            Clear-Target "$($b.Key) shader cache" (Join-Path $b.Value 'ShaderCache')
            Clear-Target "$($b.Key) GrShader cache" (Join-Path $b.Value 'GrShaderCache')
        }
        Clear-Target 'Opera cache' (Join-Path $Local 'Opera Software\Opera Stable\Cache')
        Clear-Target 'Firefox cache' (Join-Path $Local 'Mozilla\Firefox\Profiles\*\cache2')
        Clear-Target 'Firefox startup cache' (Join-Path $Local 'Mozilla\Firefox\Profiles\*\startupCache')
    }
}

# ---------------------------------------------------------------------------
Write-Section "App caches"
# ---------------------------------------------------------------------------
$appCaches = [ordered]@{
    'Teams (new)'             = Join-Path $Local 'Packages\MSTeams_8wekyb3d8bbwe\LocalCache\Microsoft\MSTeams\EBWebView\Default\Cache'
    'Teams (classic) cache'   = Join-Path $Roaming 'Microsoft\Teams\Cache'
    'Teams (classic) GPU'     = Join-Path $Roaming 'Microsoft\Teams\GPUCache'
    'Teams (classic) code'    = Join-Path $Roaming 'Microsoft\Teams\Code Cache'
    'Teams (classic) blobs'   = Join-Path $Roaming 'Microsoft\Teams\blob_storage'
    'Discord cache'           = Join-Path $Roaming 'discord\Cache'
    'Discord code cache'      = Join-Path $Roaming 'discord\Code Cache'
    'Discord GPU cache'       = Join-Path $Roaming 'discord\GPUCache'
    'Slack cache'             = Join-Path $Roaming 'Slack\Cache'
    'Slack code cache'        = Join-Path $Roaming 'Slack\Code Cache'
    'Slack service worker'    = Join-Path $Roaming 'Slack\Service Worker\CacheStorage'
    'VS Code cache'           = Join-Path $Roaming 'Code\Cache'
    'VS Code cached data'     = Join-Path $Roaming 'Code\CachedData'
    'VS Code extension VSIXs' = Join-Path $Roaming 'Code\CachedExtensionVSIXs'
    'VS Code code cache'      = Join-Path $Roaming 'Code\Code Cache'
    'VS Code logs'            = Join-Path $Roaming 'Code\logs'
    'Zoom logs'               = Join-Path $Roaming 'Zoom\logs'
    'Spotify cache'           = Join-Path $Local 'Spotify\Data'
    'OneDrive logs'           = Join-Path $Local 'Microsoft\OneDrive\logs'
    'DirectX shader cache'    = Join-Path $Local 'D3DSCache'
    'NVIDIA DX cache'         = Join-Path $Local 'NVIDIA\DXCache'
    'NVIDIA GL cache'         = Join-Path $Local 'NVIDIA\GLCache'
    'NVIDIA DX cache (LL)'    = Join-Path $LocalLow 'NVIDIA\PerDriverVersion\DXCache'
    'AMD DX cache'            = Join-Path $Local 'AMD\DxCache'
    'AMD DXC cache'           = Join-Path $Local 'AMD\DxcCache'
    'AMD GL cache'            = Join-Path $Local 'AMD\GLCache'
    'Intel shader cache'      = Join-Path $LocalLow 'Intel\ShaderCache'
    'npm cache'               = Join-Path $Local 'npm-cache'
    'pip cache'               = Join-Path $Local 'pip\Cache'
    'Yarn cache'              = Join-Path $Local 'Yarn\Cache'
    'NuGet HTTP cache'        = Join-Path $Local 'NuGet\v3-cache'
    'Package Cache temp'      = Join-Path $Local 'Package Cache\Temp'
}
foreach ($a in $appCaches.GetEnumerator()) { Clear-Target $a.Key $a.Value }

# Store app temp folders (every UWP/Store app has a TempState / AC\Temp)
Clear-Target 'Store app temp' (Join-Path $Local 'Packages\*\TempState') -OlderThanDays $MinAgeDays
Clear-Target 'Store app temp' (Join-Path $Local 'Packages\*\AC\Temp')   -OlderThanDays $MinAgeDays
Clear-Target 'Store app INetCache' (Join-Path $Local 'Packages\*\AC\INetCache')

# ---------------------------------------------------------------------------
Write-Section "Recycle Bin"
# ---------------------------------------------------------------------------
$rbSize = 0
Get-PSDrive -PSProvider FileSystem | Where-Object { $_.Used -gt 0 } | ForEach-Object {
    $rb = Join-Path $_.Root '$Recycle.Bin'
    if (Test-Path $rb) { $rbSize += Get-SizeBytes $rb }
}
Write-Host "  Recycle Bin holds about $(Format-Size $rbSize)"
if ($rbSize -gt 0) {
    if ($DryRun) {
        $script:Results.Add([pscustomobject]@{ Item = 'Recycle Bin'; Path = '$Recycle.Bin'; Bytes = $rbSize })
    } elseif ((Read-Host "  Empty the Recycle Bin? (y/N)") -match '^[yY]') {
        Clear-RecycleBin -Force -ErrorAction SilentlyContinue
        $script:Results.Add([pscustomobject]@{ Item = 'Recycle Bin'; Path = '$Recycle.Bin'; Bytes = $rbSize })
        Write-Host "  Emptied." -ForegroundColor Green
    }
}

# ---------------------------------------------------------------------------
Write-Section "Windows component store (old update files)"
# ---------------------------------------------------------------------------
if ($DryRun) {
    Write-Host "  Would run: DISM /Online /Cleanup-Image /AnalyzeComponentStore, then /StartComponentCleanup if it reports anything to reclaim"
} else {
    if ($dismJob.State -eq 'Running') { Write-Host "  Waiting for DISM to finish (started at the beginning, running in the background)..." }
    $dismResult = Receive-Job -Job $dismJob -Wait -AutoRemoveJob
    Write-Host "  $dismResult"
}

# ---------------------------------------------------------------------------
if ($RunDiskCleanup) {
    Write-Section "Windows Disk Cleanup (safe options only)"
    $vc = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches'
    $flag = 'StateFlags0099'
    # ALLOW-LIST: only these handlers run. Everything else stays off - including Downloads, Recycle Bin,
    # "User file versions" (File History backups), "Device Driver Packages" (driver rollback),
    # "Language Pack", "Temporary Sync Files", "Internet Cache Files" (holds Outlook's opened attachments)
    # and Windows upgrade rollback files. New handlers added by future Windows updates are never run.
    $safe = 'Active Setup Temp Folders','BranchCache','D3D Shader Cache','Delivery Optimization Files',
            'Diagnostic Data Viewer database files','Downloaded Program Files','Feedback Hub Archive log files',
            'Old ChkDsk Files','RetailDemo Offline Content','Setup Log Files','System error memory dump files',
            'System error minidump files','Temporary Files','Temporary Setup Files','Thumbnail Cache',
            'Update Cleanup','Upgrade Discarded Files','Windows Error Reporting Files'
    Get-ChildItem $vc | ForEach-Object {
        $value = if ($safe -contains $_.PSChildName) { 2 } else { 0 }
        Set-ItemProperty -Path $_.PSPath -Name $flag -Value $value -Type DWord -ErrorAction SilentlyContinue
    }
    if ($DryRun) {
        Write-Host "  Would run: cleanmgr /sagerun:99"
    } else {
        Write-Host "  Running cleanmgr (a progress window may appear)..."
        Start-Process cleanmgr.exe -ArgumentList '/sagerun:99' -Wait
    }
    # remove our flags so the normal Disk Cleanup UI is unaffected
    Get-ChildItem $vc | ForEach-Object { Remove-ItemProperty -Path $_.PSPath -Name $flag -ErrorAction SilentlyContinue }
}

# ---------------------------------------------------------------------------
Write-Section "Summary"
# ---------------------------------------------------------------------------
$total = ($script:Results | Measure-Object Bytes -Sum).Sum; if (-not $total) { $total = 0 }
$script:Results | Group-Object Item | ForEach-Object {
    [pscustomobject]@{ Item = $_.Name; Size = Format-Size (($_.Group | Measure-Object Bytes -Sum).Sum); Bytes = ($_.Group | Measure-Object Bytes -Sum).Sum }
} | Sort-Object Bytes -Descending | Format-Table Item, Size -AutoSize | Out-String | Write-Host

if ($DryRun) {
    Write-Host ("Would free about {0}. Run again without -DryRun to clean." -f (Format-Size $total)) -ForegroundColor Green
} else {
    $freeAfter = (Get-PSDrive ($drive.TrimEnd(':'))).Free
    Write-Host ("Cleaned items: {0}" -f (Format-Size $total)) -ForegroundColor Green
    Write-Host ("Free space on {0}: {1} -> {2}" -f $drive, (Format-Size $freeBefore), (Format-Size $freeAfter)) -ForegroundColor Green
}

Write-Host ""
Write-Host "Log saved to $logFile"
Stop-Transcript | Out-Null
