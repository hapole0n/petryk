<#
.SYNOPSIS
Builds ClaudePetryk and installs it for the current user, without admin rights. See docs/INSTALL.md.

.DESCRIPTION
1. Build through scripts\dotnet.ps1: publishes the tap (NativeAOT) to artifacts\tap, runs the unit tests (unless
   -SkipTests), publishes the app (self-contained single file) to artifacts\app. -SkipBuild uses what is there.
2. Stops a running ClaudePetryk: asks it to close, then Stop-Process, and waits until it has exited.
3. Copies ClaudePetryk.exe and claudepetryk-tap.exe to %LOCALAPPDATA%\Programs\ClaudePetryk (temp name, then replace).
4. Checks every required file of the speech models in %LOCALAPPDATA%\ClaudePetryk\models against its pinned SHA-256
   (install-common.ps1). A missing or modified required model is downloaded only from its official URL
   (docs/THIRD_PARTY.md); the archive's SHA-256 is checked before it is extracted. Other models are never deleted.
5. Autostart: a Task Scheduler logon task for this user; if Windows refuses it, the HKCU Run value instead. Autostart
   that the user turned off stays off.
6. Start menu shortcut.
7. Status line tap: only reported (installed by Phase 1); with -InstallStatuslineTap it is set up when missing.
8. Starts the app (unless -NoStart) and checks that it keeps running.
9. Writes %LOCALAPPDATA%\ClaudePetryk\install.json. Exit code 2 when the app did not keep running.
Running it again updates the install in place.

.EXAMPLE
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\install.ps1
.EXAMPLE
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\install.ps1 -DryRun
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    # Same as -WhatIf: show the plan, change nothing.
    [switch]$DryRun,
    # Install artifacts\app\ClaudePetryk.exe and artifacts\tap\claudepetryk-tap.exe as they are.
    [switch]$SkipBuild,
    [switch]$SkipTests,
    [switch]$NoStart,
    # Point Claude Code's statusLine at the installed tap if it is not set up yet (install-statusline-tap.ps1).
    [switch]$InstallStatuslineTap,
    # Test only: another install folder (then only ClaudePetryk processes running from it are stopped).
    [string]$InstallDir,
    # Test only: name of the scheduled task and of the HKCU Run value. No wildcards: the task cmdlets would expand them.
    [ValidatePattern('^[^*?\[\]]+$')][string]$TaskName = 'ClaudePetryk',
    # Test only: another shortcut path.
    [string]$ShortcutPath,
    # Test only: no autostart.
    [switch]$NoAutostart,
    # Test only: check the models, but download and write nothing.
    [switch]$ModelsReportOnly
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue' # Invoke-WebRequest and Expand-Archive are much slower with a progress bar
if ($DryRun) { $WhatIfPreference = $true }
. (Join-Path $PSScriptRoot 'install-common.ps1')

$repo = Split-Path $PSScriptRoot
$appArtifact = Join-Path $repo 'artifacts\app\ClaudePetryk.exe'
$tapArtifact = Join-Path $repo 'artifacts\tap\claudepetryk-tap.exe'
# Installing the real app: stop every instance, since the single-instance mutex would make the new one exit at once.
$stopAnyPath = -not $InstallDir
if (-not $InstallDir) { $InstallDir = Get-DefaultInstallDir }
if (-not $ShortcutPath) { $ShortcutPath = Get-DefaultShortcutPath }
$InstallDir = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
$exe = Join-Path $InstallDir 'ClaudePetryk.exe'
$tap = Join-Path $InstallDir 'claudepetryk-tap.exe'
$dataDir = Get-DataDir
# install-statusline-tap.ps1 edits the real ~/.claude/settings.json: never point it at a test install that goes away.
if ($InstallStatuslineTap -and ((Get-UserFolder LOCALAPPDATA) -ne [Environment]::GetFolderPath('LocalApplicationData') -or $InstallDir -ne (Get-DefaultInstallDir))) {
    throw '-InstallStatuslineTap works only for the real install: the default install folder, %LOCALAPPDATA% not redirected.'
}

function Write-Step([string]$Name, [string]$Text) { Write-Host ('{0,-11} {1}' -f "${Name}:", $Text) }

function Invoke-Dotnet([string[]]$Arguments) {
    $ErrorActionPreference = 'Continue' # build output on stderr must not abort; the exit code decides
    $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    # The per-user SDK and the NuGet settings live in the real profile folders, also when a test redirected the variables.
    $saved = $env:LOCALAPPDATA, $env:APPDATA
    $env:LOCALAPPDATA = [Environment]::GetFolderPath('LocalApplicationData')
    $env:APPDATA = [Environment]::GetFolderPath('ApplicationData')
    try { & $powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'dotnet.ps1') @Arguments | Out-Host }
    finally { $env:LOCALAPPDATA, $env:APPDATA = $saved }
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments -join ' ') failed (exit $LASTEXITCODE)." }
}

# 1. Build. The tap tests run the published tap, so it is published before the tests.
if ($SkipBuild) {
    Write-Step 'build' 'skipped (-SkipBuild)'
} else {
    $builds = @(
        , @('publish', (Join-Path $repo 'src\ClaudePetryk.Tap'), '-c', 'Release', '-r', 'win-x64', '-o', (Split-Path $tapArtifact))
        if (-not $SkipTests) { , @('test', (Join-Path $repo 'ClaudePetryk.slnx')) }
        # Uncompressed on purpose (no EnableCompressionInSingleFile): docs/ACCEPTANCE.md finding 3 (memory).
        , @('publish', (Join-Path $repo 'src\ClaudePetryk'), '-c', 'Release', '-r', 'win-x64', '--self-contained',
            '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true', '-o', (Split-Path $appArtifact))
    )
    foreach ($arguments in $builds) {
        if ($PSCmdlet.ShouldProcess("scripts\dotnet.ps1 $($arguments -join ' ')", 'Run')) { Invoke-Dotnet $arguments }
    }
}
foreach ($file in $appArtifact, $tapArtifact) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf) -and -not $WhatIfPreference) { throw "$file is missing: run without -SkipBuild." }
}
# Only the exe is installed, so anything else the publish left next to it (a native DLL or content file that is not
# bundled) would be missing from the installed app.
$extra = @(Get-ChildItem -LiteralPath (Split-Path $appArtifact) -Force -ErrorAction SilentlyContinue | Where-Object { $_.Name -notin 'ClaudePetryk.exe', 'ClaudePetryk.pdb' })
if ($extra) {
    throw "$(Split-Path $appArtifact) holds more than ClaudePetryk.exe: $($extra.Name -join ', '). The installer copies only the exe. Bundle them into the single file, or delete the folder if they are left over from an older publish, then run without -SkipBuild."
}

# 2. Stop the running app (before anything is replaced).
foreach ($process in Get-ClaudePetrykProcess $InstallDir -AnyPath:$stopAnyPath) {
    if ($PSCmdlet.ShouldProcess("PID $($process.Id) $($process.Path)", 'Stop ClaudePetryk')) {
        Write-Step 'stop' "PID $($process.Id) $($process.Path): $(Stop-ClaudePetrykProcess $process)"
    }
}

# 3. Program files.
foreach ($pair in @(@($appArtifact, $exe), @($tapArtifact, $tap))) {
    $source, $target = $pair
    # Left by an earlier run (the old tap was still running); Copy-FileSafely only cleans up when it copies.
    Remove-Item -LiteralPath "$target.old", "$target.new" -Force -ErrorAction SilentlyContinue
    if (-not (Test-Path -LiteralPath $source)) { Write-Step 'copy' "$target (from the build above)"; continue }
    if ((Test-Path -LiteralPath $target) -and (Get-Sha256 $source) -eq (Get-Sha256 $target)) { Write-Step 'copy' "$target is up to date"; continue }
    if ($PSCmdlet.ShouldProcess($target, "Copy $source")) {
        [void](New-Item -ItemType Directory -Force -Path $InstallDir)
        Copy-FileSafely $source $target
        Write-Step 'copy' $target
    }
}

# 4. Speech models: every required file must be there with its pinned SHA-256.
$modelsDir = Join-Path $dataDir 'models'
$modelsOk = $true
foreach ($spec in $script:ModelSpecs) {
    $problems = @(Test-ModelFiles $spec $modelsDir)
    $failure = $null
    if ($problems -and -not $spec.Optional -and -not $ModelsReportOnly -and
        $PSCmdlet.ShouldProcess($spec.Name, "Download $($spec.Url) unless cached, check its SHA-256, extract into $modelsDir")) {
        try {
            $archive = Get-ModelArchive $spec (Join-Path $dataDir 'downloads')
            Write-Step 'model' "installing $($spec.Name) from $archive"
            Install-ModelArchive $spec $archive $modelsDir
            $problems = @(Test-ModelFiles $spec $modelsDir | ForEach-Object { "still $_" })
        } catch {
            $failure = "could not install: $($_.Exception.Message)"
        }
    }
    $state = if ($failure) { $failure }
        elseif (-not $problems) { 'ok' }
        elseif (@($problems -like 'missing *').Count -eq $spec.Files.Count) { 'not installed' + $(if ($spec.Optional) { ' (optional)' }) }
        else { $problems -join '; ' }
    if ($problems -and -not $spec.Optional) { $modelsOk = $false }
    Write-Step 'model' "$($spec.Name): $state"
}
if (-not $modelsOk) { Write-Warning "Some speech models are missing or modified (see 'model:' above); the widget works, the wake word does not." }

# 5. Autostart. If the user turned it off (the task disabled, or the old Run value switched off in Task Manager), it stays
#    off: Register-ScheduledTask -Force would enable the task again.
$user = "$env:USERDOMAIN\$env:USERNAME"
$autostart = 'none'
$autostartOff = $false
if ($NoAutostart) {
    Write-Step 'autostart' 'skipped (-NoAutostart)'
} elseif ($PSCmdlet.ShouldProcess($TaskName, "Register the logon task for $user (the HKCU Run value if Task Scheduler refuses)")) {
    $autostartOff = "$((Get-ClaudePetrykTask $TaskName).State)" -eq 'Disabled' -or (Test-RunValueDisabled $TaskName)
    try {
        Register-ClaudePetrykTask $TaskName $exe
        $autostart = 'task'
    } catch {
        Write-Warning "Task Scheduler refused the logon task: $($_.Exception.Message) Using the HKCU Run key instead."
        Set-RunValue $TaskName $exe
        $autostart = 'run'
        $autostartOff = Test-RunValueDisabled $TaskName
        Write-Step 'autostart' "HKCU\Software\Microsoft\Windows\CurrentVersion\Run value '$TaskName'"
        if ($autostartOff) { Write-Warning "'$TaskName' is turned off in Task Manager > Startup apps; turn it on there or it will not start at logon." }
    }
    if ($autostart -eq 'task') {
        if (Remove-RunValue $TaskName) { Write-Step 'autostart' "removed the old HKCU Run value '$TaskName'" }
        if ($autostartOff) {
            [void](Disable-ScheduledTask -TaskName $TaskName -TaskPath '\')
            Write-Warning "Autostart was turned off, so the task \$TaskName stays disabled. To turn it on: Enable-ScheduledTask -TaskName $TaskName"
        }
        Write-Step 'autostart' "Task Scheduler task \$TaskName (at logon of $user, 10 s delay$(if ($autostartOff) { '; disabled' }))"
    }
}

# 6. Start menu shortcut.
if ($PSCmdlet.ShouldProcess($ShortcutPath, "Create a shortcut to $exe")) {
    [void](New-Item -ItemType Directory -Force -Path (Split-Path $ShortcutPath))
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut($ShortcutPath)
    $link.TargetPath = $exe
    $link.WorkingDirectory = $InstallDir
    $link.IconLocation = "$exe,0"
    $link.Description = 'Claude usage limits and a pixel hare in the taskbar'
    $link.Save()
    Write-Step 'shortcut' $ShortcutPath
}

# 7. Status line tap: ~/.claude is touched only by install-statusline-tap.ps1, and only with -InstallStatuslineTap.
$statusRecord = Join-Path $dataDir 'statusline_install.json'
$tapCommand = $tap.Replace('\', '/')
if (Test-Path -LiteralPath $statusRecord) {
    $installedTap = try { ([IO.File]::ReadAllText($statusRecord) | ConvertFrom-Json).tap_command } catch { $null }
    if (-not $installedTap) {
        $statusline = 'damaged record'
        Write-Warning "Cannot read $statusRecord; settings.json left as it is. restore-statusline.ps1 and uninstall.ps1 need that record: fix ~/.claude/settings.json by hand (backups in $dataDir\backups), then delete it."
    } else {
        $statusline = 'installed'
        Write-Step 'statusline' "tap installed ($installedTap); settings.json left as it is"
        if ($installedTap -ne $tapCommand) { Write-Warning "statusLine runs $installedTap, not this install's tap $tapCommand." }
    }
} elseif ($InstallStatuslineTap) {
    $statusline = 'installed'
    if ($WhatIfPreference) { Write-Step 'statusline' "would run install-statusline-tap.ps1 -TapPath $tap" }
    else {
        try { & (Join-Path $PSScriptRoot 'install-statusline-tap.ps1') -TapPath $tap }
        catch { $statusline = 'failed'; Write-Warning "The status line tap was not set up: $($_.Exception.Message)" }
    }
} else {
    $statusline = 'not installed'
    Write-Step 'statusline' 'tap not installed; ~/.claude left alone (add -InstallStatuslineTap to set it up)'
}

# 8. Start. Through Task Scheduler when possible: the app then runs outside this shell's process tree. A disabled task
#    cannot be started.
$started = $false
$startFailed = $false
if ($NoStart) {
    Write-Step 'start' 'skipped (-NoStart)'
} elseif ($PSCmdlet.ShouldProcess($exe, 'Start ClaudePetryk')) {
    if ($autostart -eq 'task' -and -not $autostartOff) { Start-ScheduledTask -TaskName $TaskName -TaskPath '\' } else { Start-Process -FilePath $exe -WorkingDirectory $InstallDir }
    $running = @()
    for ($deadline = (Get-Date).AddSeconds(20); -not $running -and (Get-Date) -lt $deadline; ) { Start-Sleep -Milliseconds 500; $running = Get-ClaudePetrykProcess $InstallDir }
    # A second instance exits within a second (single-instance mutex), so look again a little later.
    if ($running) { Start-Sleep -Seconds 3; $running = Get-ClaudePetrykProcess $InstallDir }
    if ($running) {
        $started = $true
        Write-Step 'start' "running, PID $($running[0].Id)"
    } else {
        $startFailed = $true
        $others = @(Get-ClaudePetrykProcess $InstallDir -AnyPath | ForEach-Object { "PID $($_.Id) $($_.Path)" })
        Write-Warning ("ClaudePetryk did not keep running. " + $(if ($others) { "Another instance holds the single-instance lock: $($others -join ', ')." } else { "See $dataDir\logs." }))
    }
}

# 9. Install record (uninstall.ps1 does not need it; it is for people and diagnostics).
if ($PSCmdlet.ShouldProcess((Join-Path $dataDir 'install.json'), 'Write the install record')) {
    $record = [ordered]@{
        schema         = 1
        version        = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion
        installed_at   = (Get-Date).ToUniversalTime().ToString('o')
        install_dir    = $InstallDir
        exe            = $exe
        tap            = $tap
        autostart      = [ordered]@{ kind = $autostart; name = $TaskName; enabled = $autostart -ne 'none' -and -not $autostartOff }
        shortcut       = $ShortcutPath
        models_ok      = $modelsOk
        statusline_tap = $statusline
        started        = $started
    }
    [void](New-Item -ItemType Directory -Force -Path $dataDir)
    Write-TextAtomic (Join-Path $dataDir 'install.json') ($record | ConvertTo-Json)
    Write-Step 'record' (Join-Path $dataDir 'install.json')
}
if ($startFailed) { exit 2 }
