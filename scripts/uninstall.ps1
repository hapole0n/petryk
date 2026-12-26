<#
.SYNOPSIS
Removes ClaudePetryk for the current user. See docs/INSTALL.md.

.DESCRIPTION
1. Checks every path it may delete against the hard guard first (install-common.ps1, Resolve-RemovablePath): only
   %LOCALAPPDATA%\Programs\ClaudePetryk, %LOCALAPPDATA%\ClaudePetryk, %APPDATA%\ClaudePetryk and a ClaudePetryk*.lnk in
   the Start menu, never through a junction or symbolic link. Anything else: it stops before changing anything.
2. Stops ClaudePetryk running from the install folder (asks it to close, then Stop-Process).
3. Removes the scheduled task and the HKCU Run value, when present.
4. Puts Claude Code's statusLine back with restore-statusline.ps1 if it runs this install's tap. If that fails while
   settings.json still names the tap, or the status line record is damaged, the tap stays (statusLine may still need
   it) and the reason is shown. If statusLine no longer runs the tap, the stale records are removed.
5. Deletes the program folder and the Start menu shortcut.
6. Asks whether to delete the settings (%APPDATA%\ClaudePetryk) and the data, logs, downloads and models
   (%LOCALAPPDATA%\ClaudePetryk); default No. -RemoveData / -KeepData answer without asking.
Running it again, or with nothing installed, is safe.

.EXAMPLE
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\uninstall.ps1
.EXAMPLE
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\uninstall.ps1 -DryRun
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    # Same as -WhatIf: show the plan, change nothing.
    [switch]$DryRun,
    # Delete the settings, data and models without asking.
    [switch]$RemoveData,
    # Keep the settings, data and models without asking.
    [switch]$KeepData,
    # Test only: as in install.ps1.
    [string]$InstallDir,
    [ValidatePattern('^[^*?\[\]]+$')][string]$TaskName = 'ClaudePetryk',
    [string]$ShortcutPath
)
$ErrorActionPreference = 'Stop'
if ($DryRun) { $WhatIfPreference = $true }
if ($RemoveData -and $KeepData) { throw 'Pass -RemoveData or -KeepData, not both.' }
. (Join-Path $PSScriptRoot 'install-common.ps1')

function Write-Step([string]$Name, [string]$Text) { Write-Host ('{0,-11} {1}' -f "${Name}:", $Text) }

# 1. The guard, before anything changes.
if (-not $InstallDir) { $InstallDir = Get-DefaultInstallDir }
if (-not $ShortcutPath) { $ShortcutPath = Get-DefaultShortcutPath }
$InstallDir = Resolve-RemovablePath $InstallDir
$ShortcutPath = Resolve-RemovablePath $ShortcutPath
$dataDir = Resolve-RemovablePath (Get-DataDir)
$settingsDir = Resolve-RemovablePath (Get-SettingsDir)
$tap = Join-Path $InstallDir 'claudepetryk-tap.exe'

# 2. Stop the app.
foreach ($process in Get-ClaudePetrykProcess $InstallDir) {
    if ($PSCmdlet.ShouldProcess("PID $($process.Id) $($process.Path)", 'Stop ClaudePetryk')) {
        Write-Step 'stop' "PID $($process.Id): $(Stop-ClaudePetrykProcess $process)"
    }
}

# 3. Autostart.
if (-not (Get-ClaudePetrykTask $TaskName)) { Write-Step 'autostart' "no scheduled task \$TaskName" }
elseif ($PSCmdlet.ShouldProcess("\$TaskName", 'Unregister the scheduled task')) {
    Unregister-ScheduledTask -TaskName $TaskName -TaskPath '\' -Confirm:$false
    Write-Step 'autostart' "removed the scheduled task \$TaskName"
}
if (-not (Test-RunEntry $TaskName)) { Write-Step 'autostart' "no HKCU Run value '$TaskName'" }
elseif ($PSCmdlet.ShouldProcess("HKCU Run value '$TaskName'", 'Remove')) {
    [void](Remove-RunValue $TaskName)
    Write-Step 'autostart' "removed the HKCU Run value '$TaskName'"
}

# 4. Claude Code's statusLine, before its tap goes away. $recordStays: the status line record stays, and with it the data
#    folder (it also holds the settings.json backups).
$keepTap = $false
$recordStays = $false
$statusRecord = Join-Path $dataDir 'statusline_install.json'
if (-not (Test-Path -LiteralPath $statusRecord)) {
    Write-Step 'statusline' 'tap not installed'
} else {
    $record = try { [IO.File]::ReadAllText($statusRecord) | ConvertFrom-Json } catch { $null }
    if (-not $record.tap_command) {
        $keepTap = $recordStays = $true
        Write-Warning ("Cannot read $statusRecord, so Claude Code's statusLine cannot be put back; $tap and $dataDir stay. " +
            "Fix ~/.claude/settings.json by hand (backups in $dataDir\backups), delete that file, then run this script again.")
    } elseif ($record.tap_command -ne $tap.Replace('\', '/')) {
        $recordStays = $true
        Write-Step 'statusline' "statusLine runs $($record.tap_command), not this install's tap; left alone"
    } else {
        try {
            & (Join-Path $PSScriptRoot 'restore-statusline.ps1') -WhatIf:$WhatIfPreference
        } catch {
            $reason = $_.Exception.Message
            # Read only. When settings.json cannot be read, assume it still runs the tap.
            $namesTap = try { -not $record.settings_path -or ((Test-Path -LiteralPath $record.settings_path) -and [IO.File]::ReadAllText($record.settings_path) -match 'claudepetryk-tap') } catch { $true }
            if ($namesTap) {
                $keepTap = $recordStays = $true
                Write-Warning ("Could not put Claude Code's statusLine back: $reason " +
                    "settings.json still names claudepetryk-tap, so $tap and $dataDir stay: deleting the tap would break Claude Code's status line. " +
                    "Fix ~/.claude/settings.json (backups in $dataDir\backups), run scripts\restore-statusline.ps1, then this script again.")
            } else {
                Write-Warning "Could not put Claude Code's statusLine back: $reason It no longer runs the tap, so there is nothing to put back; removing the stale status line records."
                foreach ($p in $statusRecord, (Join-Path $dataDir 'statusline_tap.json')) {
                    if ((Test-Path -LiteralPath $p) -and $PSCmdlet.ShouldProcess($p, 'Delete')) { [void](Remove-GuardedPath $p) }
                }
            }
        }
    }
}

# 5. Program folder and shortcut.
if (-not (Test-Path -LiteralPath $InstallDir)) {
    Write-Step 'program' "$InstallDir not found"
} elseif ($keepTap) {
    foreach ($item in @(Get-ChildItem -LiteralPath $InstallDir -Force | Where-Object { $_.FullName -ne $tap })) {
        if ($PSCmdlet.ShouldProcess($item.FullName, 'Delete')) { [void](Remove-GuardedPath $item.FullName) }
    }
    if (-not $WhatIfPreference) { Write-Step 'program' "deleted $InstallDir except claudepetryk-tap.exe" }
} elseif ($PSCmdlet.ShouldProcess($InstallDir, 'Delete the program folder')) {
    [void](Remove-GuardedPath $InstallDir)
    Write-Step 'program' "deleted $InstallDir"
}
if (-not (Test-Path -LiteralPath $ShortcutPath)) { Write-Step 'shortcut' "$ShortcutPath not found" }
elseif ($PSCmdlet.ShouldProcess($ShortcutPath, 'Delete the shortcut')) {
    [void](Remove-GuardedPath $ShortcutPath)
    Write-Step 'shortcut' "deleted $ShortcutPath"
}

# 6. Settings, data and models.
$remove = [bool]$RemoveData
if (-not $RemoveData -and -not $KeepData) {
    if ($WhatIfPreference) {
        Write-Step 'data' "would ask whether to delete $settingsDir and $dataDir"
    } else {
        try { $answer = Read-Host "Also delete the settings ($settingsDir) and the data, logs, downloads and models ($dataDir)? [y/N]" }
        catch { $answer = ''; Write-Step 'data' 'cannot ask here (no console); keeping them. Pass -RemoveData to delete them.' }
        $remove = $answer -match '^\s*y(es)?\s*$'
    }
}
if ($remove) {
    foreach ($dir in $settingsDir, $dataDir) {
        if (-not (Test-Path -LiteralPath $dir)) { Write-Step 'data' "$dir not found" }
        elseif ($dir -eq $dataDir -and $recordStays) {
            Write-Warning "Keeping $dataDir`: it holds the status line install record and the settings.json backups that restore-statusline.ps1 needs."
        }
        elseif ($PSCmdlet.ShouldProcess($dir, 'Delete')) { [void](Remove-GuardedPath $dir); Write-Step 'data' "deleted $dir" }
    }
} else {
    $installRecord = Join-Path $dataDir 'install.json'
    if ((Test-Path -LiteralPath $installRecord) -and $PSCmdlet.ShouldProcess($installRecord, 'Delete the install record')) { [void](Remove-GuardedPath $installRecord) }
    Write-Step 'data' "kept $settingsDir and $dataDir"
}
