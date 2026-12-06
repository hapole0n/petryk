# Self-tests for install.ps1 and uninstall.ps1 (no Pester needed). Everything happens in a sandbox: %LOCALAPPDATA% and
# %APPDATA% point into it, so the install folder, data, models, settings and Start menu are all there, and the scheduled
# task and the HKCU Run value are named 'ClaudePetryk-InstallTest'. At the end it checks that the real install, task, Run
# value, data and Claude Code's settings.json did not change, and lists what is left behind (nothing may be).
# Needs artifacts\app\ClaudePetryk.exe and artifacts\tap\claudepetryk-tap.exe: run scripts\install.ps1 once (it builds
# them), or the publish commands in docs/ARCHITECTURE.md.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File scripts\tests\Test-InstallScripts.ps1 [-SandboxRoot <folder>] [-Online]
param(
    # Parent folder of this run's sandbox (default: artifacts\test-tmp); only the run's own new subfolder is deleted.
    [string]$SandboxRoot = (Join-Path (Split-Path (Split-Path $PSScriptRoot)) 'artifacts\test-tmp'),
    # Also download silero_vad.onnx (644 KB) from its official URL.
    [switch]$Online
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$scriptsDir = Split-Path $PSScriptRoot
$repo = Split-Path $scriptsDir
$install = Join-Path $scriptsDir 'install.ps1'
$uninstall = Join-Path $scriptsDir 'uninstall.ps1'
. (Join-Path $scriptsDir 'install-common.ps1') # the helpers under test

$testName = 'ClaudePetryk-InstallTest'
$refusedName = "$testName|refused" # '|' is not allowed in a task name: Register-ScheduledTask fails
$appArtifact = Join-Path $repo 'artifacts\app\ClaudePetryk.exe'
$tapArtifact = Join-Path $repo 'artifacts\tap\claudepetryk-tap.exe'
foreach ($file in $appArtifact, $tapArtifact) {
    if (-not (Test-Path -LiteralPath $file)) { throw "$file is missing: run scripts\install.ps1 once (it builds it), or publish it (docs/ARCHITECTURE.md)." }
}

# --- the real state, compared at the end -------------------------------------------------------------------------------
$realLocal = $env:LOCALAPPDATA
$realRoaming = $env:APPDATA
function Get-PathState([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return 'absent' }
    $item = Get-Item -LiteralPath $Path -Force
    if (-not $item.PSIsContainer) { return "$($item.Length) $($item.LastWriteTimeUtc.Ticks) $(Get-Sha256 $Path)" }
    (@(Get-ChildItem -LiteralPath $Path -Force) | ForEach-Object { "$($_.Name) $($_.Length) $($_.LastWriteTimeUtc.Ticks)" }) -join '; '
}
function Get-RealState {
    [ordered]@{
        "Claude Code's settings.json" = Get-PathState (Join-Path $env:USERPROFILE '.claude\settings.json')
        'install folder'              = Get-PathState (Join-Path $realLocal 'Programs\ClaudePetryk')
        'install.json'                = Get-PathState (Join-Path $realLocal 'ClaudePetryk\install.json')
        'models\manifest.json'        = Get-PathState (Join-Path $realLocal 'ClaudePetryk\models\manifest.json')
        'status line install record'  = Get-PathState (Join-Path $realLocal 'ClaudePetryk\statusline_install.json')
        'settings folder'             = Get-PathState (Join-Path $realRoaming 'ClaudePetryk')
        'Start menu shortcut'         = Get-PathState (Join-Path $realRoaming 'Microsoft\Windows\Start Menu\Programs\ClaudePetryk.lnk')
        'scheduled task'              = if (Get-ClaudePetrykTask 'ClaudePetryk') { Export-ScheduledTask -TaskName 'ClaudePetryk' -TaskPath '\' } else { 'absent' }
        'Run value'                   = [string](Get-RunValue 'ClaudePetryk')
    }
}
$realBefore = Get-RealState
$otherInstances = @(Get-Process -Name 'ClaudePetryk' -ErrorAction SilentlyContinue)

# --- the sandbox -------------------------------------------------------------------------------------------------------
$root = Join-Path ([IO.Path]::GetFullPath($SandboxRoot)) ('install-' + [guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Force -Path $root)
$env:LOCALAPPDATA = Join-Path $root 'LocalAppData'
$env:APPDATA = Join-Path $root 'AppData'
$sbInstall = Get-DefaultInstallDir
$sbExe = Join-Path $sbInstall 'ClaudePetryk.exe'
$sbTap = Join-Path $sbInstall 'claudepetryk-tap.exe'
$sbData = Get-DataDir
$sbModels = Join-Path $sbData 'models'
$sbSettings = Get-SettingsDir
$sbShortcut = Join-Path (Get-StartMenuDir) "$testName.lnk"
$installArgs = @{ SkipBuild = $true; SkipTests = $true; NoStart = $true; InstallDir = $sbInstall; TaskName = $testName; ShortcutPath = $sbShortcut }
$uninstallArgs = @{ InstallDir = $sbInstall; TaskName = $testName; ShortcutPath = $sbShortcut }

$script:passed = 0
$script:failed = 0

# Deletes only inside this run's sandbox, never through a junction.
function Remove-Scratch([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    if (-not $full.StartsWith("$root\", [StringComparison]::OrdinalIgnoreCase)) { throw "refusing to delete outside $root`: $Path" }
    if (Test-Path -LiteralPath $full) { Remove-ItemNoFollow (Get-Item -LiteralPath $full -Force) }
}

function Stop-SandboxProcesses {
    foreach ($p in @(Get-Process -Name 'ClaudePetryk' -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith("$root\", [StringComparison]::OrdinalIgnoreCase) })) {
        Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        [void]$p.WaitForExit(10000)
    }
}

function Reset-Sandbox {
    Stop-SandboxProcesses
    foreach ($name in $testName, $refusedName) {
        if (Get-ClaudePetrykTask $name) { Unregister-ScheduledTask -TaskName $name -TaskPath '\' -Confirm:$false }
        [void](Remove-RunValue $name)
    }
    foreach ($dir in $env:LOCALAPPDATA, $env:APPDATA, (Join-Path $root 'work')) { Remove-Scratch $dir }
}

function Test-Case([string]$Name, [scriptblock]$Body) {
    try {
        & $Body
        $script:passed++
        Write-Host "PASS  $Name"
    } catch {
        $script:failed++
        Write-Host "FAIL  $Name`n      $($_.Exception.Message)" -ForegroundColor Red
    } finally {
        Reset-Sandbox
    }
}

function Assert-True($Condition, [string]$What) { if (-not $Condition) { throw "not true: $What" } }
function Assert-Equal($Expected, $Actual, [string]$What) {
    if (-not ($Expected -eq $Actual)) { throw "$What`n      expected: $Expected`n      actual:   $Actual" }
}
function Assert-Throws([scriptblock]$Action, [string]$Like) {
    try { & $Action } catch {
        if ($_.Exception.Message -notlike "*$Like*") { throw "wrong error: $($_.Exception.Message)" }
        return
    }
    throw "expected an error like '$Like', got none"
}

# Host output and warnings of a run, as text.
function Invoke-Install { & $install @installArgs @args 6>&1 3>&1 | Out-String }
function Invoke-Uninstall { & $uninstall @uninstallArgs @args 6>&1 3>&1 | Out-String }

function Write-File([string]$Path, [string]$Text = 'x') {
    [void](New-Item -ItemType Directory -Force -Path (Split-Path $Path))
    [IO.File]::WriteAllText($Path, $Text)
    $Path
}

function Assert-NothingInstalled {
    Assert-True (-not (Test-Path -LiteralPath $sbInstall)) 'no program folder'
    Assert-True (-not (Test-Path -LiteralPath $sbShortcut)) 'no shortcut'
    Assert-True (-not (Get-ClaudePetrykTask $testName)) 'no scheduled task'
    Assert-True (-not (Test-RunEntry $testName)) 'no Run value'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbData 'install.json'))) 'no install record'
}

# The task as Task Scheduler stored it (Export-ScheduledTask): what docs/recon/misc.md 4 asks for.
function Assert-TestTask {
    $xml = [xml](Export-ScheduledTask -TaskName $testName -TaskPath '\')
    $ns = @{ t = 'http://schemas.microsoft.com/windows/2004/02/mit/task' }
    $value = { param($xpath) $node = Select-Xml -Xml $xml -XPath $xpath -Namespace $ns; if ($node) { $node.Node.InnerText } }
    Assert-Equal 1 @(Select-Xml -Xml $xml -XPath '/t:Task/t:Triggers/*' -Namespace $ns).Count 'one trigger'
    Assert-Equal "$env:USERDOMAIN\$env:USERNAME" (& $value '/t:Task/t:Triggers/t:LogonTrigger/t:UserId') 'logon trigger for this user only'
    Assert-Equal 'PT10S' (& $value '/t:Task/t:Triggers/t:LogonTrigger/t:Delay') 'trigger delay'
    Assert-True ((& $value '/t:Task/t:Triggers/t:LogonTrigger/t:Enabled') -in $null, 'true') 'trigger enabled'
    Assert-Equal ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value) (& $value '//t:Principal/t:UserId') 'runs as this user'
    Assert-Equal 'InteractiveToken' (& $value '//t:Principal/t:LogonType') 'interactive logon, no password stored'
    Assert-True ((& $value '//t:Principal/t:RunLevel') -in $null, 'LeastPrivilege') 'limited rights (LeastPrivilege; Task Scheduler omits the default)'
    Assert-Equal 'false' (& $value '//t:Settings/t:DisallowStartIfOnBatteries') 'starts on battery'
    Assert-Equal 'false' (& $value '//t:Settings/t:StopIfGoingOnBatteries') 'keeps running on battery'
    Assert-Equal 'PT0S' (& $value '//t:Settings/t:ExecutionTimeLimit') 'no execution time limit'
    Assert-Equal '3' (& $value '//t:Settings/t:RestartOnFailure/t:Count') 'restart count'
    Assert-Equal 'PT1M' (& $value '//t:Settings/t:RestartOnFailure/t:Interval') 'restart interval'
    Assert-Equal '5' (& $value '//t:Settings/t:Priority') 'normal priority, not the default 7'
    Assert-Equal 'IgnoreNew' (& $value '//t:Settings/t:MultipleInstancesPolicy') 'one instance'
    Assert-Equal 'true' (& $value '//t:Settings/t:StartWhenAvailable') 'starts when available'
    Assert-True ((& $value '//t:Settings/t:Enabled') -in $null, 'true') 'task enabled'
    Assert-Equal $sbExe (& $value '//t:Actions/t:Exec/t:Command') 'runs the installed exe'
    Assert-Equal $sbInstall (& $value '//t:Actions/t:Exec/t:WorkingDirectory') 'in the install folder'
}

function Assert-Shortcut {
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut($sbShortcut)
    Assert-Equal $sbExe $link.TargetPath 'shortcut target'
    Assert-Equal $sbInstall $link.WorkingDirectory 'shortcut working folder'
}

# A zip with these entry names; the entry named $Link is marked as a Unix symbolic link.
function New-TestZip([string]$Path, [string[]]$Names, [string]$Link) {
    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::Open($Path, 'Create')
    try {
        foreach ($name in $Names) {
            $entry = $zip.CreateEntry($name)
            if ($name -ceq $Link) { $entry.ExternalAttributes = -1577123840 } # 0xA1FF0000: S_IFLNK, mode 0777
            if (-not $name.EndsWith('/')) { $writer = New-Object IO.StreamWriter($entry.Open()); $writer.Write("content of $name"); $writer.Dispose() }
        }
    } finally { $zip.Dispose() }
    $Path
}

# A spec for Install-ModelArchive that accepts exactly this archive.
function New-TestSpec([string]$Archive, [string]$Dir) {
    [pscustomobject]@{ Name = 'test'; Optional = $false; Url = "https://example.invalid/$(Split-Path -Leaf $Archive)"; Sha256 = (Get-Sha256 $Archive); Cache = 'test'; Dir = $Dir; Files = @('sub/a.txt') }
}

# A WPF app named ClaudePetryk.exe (like the real one: Application with OnExplicitShutdown, no windows). It writes the
# file in args[0] when WPF shuts it down; with "veto" it refuses WM_QUERYENDSESSION.
$standInSource = @'
using System;
using System.IO;
using System.Windows;
public static class StandIn
{
    [STAThread]
    public static void Main(string[] args)
    {
        var app = new Application();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        if (args.Length > 1 && args[1] == "veto") app.SessionEnding += delegate (object s, SessionEndingCancelEventArgs e) { e.Cancel = true; };
        app.Exit += delegate { File.WriteAllText(args[0], "graceful"); };
        app.Run();
    }
}
'@

try {
    # --- install -------------------------------------------------------------------------------------------------------
    Test-Case 'install -DryRun and -WhatIf change nothing' {
        [void](Invoke-Install -DryRun)
        [void](Invoke-Install -WhatIf)
        Assert-NothingInstalled
        Assert-True (-not (Test-Path -LiteralPath $sbData)) 'no data folder either'
    }

    Test-Case 'install into the sandbox: files, logon task, shortcut, record; models only reported' {
        $out = Invoke-Install -ModelsReportOnly
        Assert-Equal (Get-Sha256 $appArtifact) (Get-Sha256 $sbExe) 'ClaudePetryk.exe copied'
        Assert-Equal (Get-Sha256 $tapArtifact) (Get-Sha256 $sbTap) 'claudepetryk-tap.exe copied'
        Assert-Equal 2 @(Get-ChildItem -LiteralPath $sbInstall -Force).Count 'nothing else in the program folder (no .new / .old)'
        Assert-TestTask
        Assert-True ($out -match 'autostart: +Task Scheduler task') 'reports the task'
        Assert-True (-not (Test-RunEntry $testName)) 'no Run value next to the task'
        Assert-Shortcut
        $record = [IO.File]::ReadAllText((Join-Path $sbData 'install.json')) | ConvertFrom-Json
        Assert-Equal 'task' $record.autostart.kind 'record: autostart kind'
        Assert-Equal $testName $record.autostart.name 'record: autostart name'
        Assert-Equal $sbInstall $record.install_dir 'record: install folder'
        Assert-Equal (Get-Item -LiteralPath $appArtifact).VersionInfo.ProductVersion $record.version 'record: version'
        Assert-True ($out -match 'model: +vosk-model-small-uk-v3-nano: not installed') 'missing models are reported'
        Assert-True (-not (Test-Path -LiteralPath $sbModels)) 'report only: no manifest, nothing extracted'
        Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbData 'downloads'))) 'report only: nothing downloaded'
        Assert-True ($out -match 'statusline: +tap not installed') 'the status line is only reported'
    }

    Test-Case 'install again: updates in place' {
        [void](Invoke-Install -ModelsReportOnly)
        $out = Invoke-Install -ModelsReportOnly
        Assert-Equal 2 ([regex]::Matches($out, 'is up to date')).Count 'both files found up to date'
        Assert-TestTask
        Assert-Shortcut
    }

    # Only planned or reported: a real install-statusline-tap.ps1 run here would edit the real ~/.claude/settings.json.
    Test-Case 'status line: -InstallStatuslineTap is only planned in a dry run; an installed tap is reported, not touched' {
        $out = Invoke-Install -ModelsReportOnly -NoAutostart -InstallStatuslineTap -DryRun
        Assert-True ($out -match 'would run install-statusline-tap\.ps1') 'planned when no tap is installed'
        [void](Write-File (Join-Path $sbData 'statusline_install.json') '{"tap_command": "C:/elsewhere/claudepetryk-tap.exe"}')
        $out = Invoke-Install -ModelsReportOnly -NoAutostart -InstallStatuslineTap
        Assert-True ($out -match 'statusline: +tap installed \(C:/elsewhere/claudepetryk-tap\.exe\)') 'reported'
        Assert-True ($out -match "not this install's tap") 'warns that statusLine runs another tap'
        Assert-Equal 'installed' (([IO.File]::ReadAllText((Join-Path $sbData 'install.json')) | ConvertFrom-Json).statusline_tap) 'record'
    }

    Test-Case 'the HKCU Run fallback when Task Scheduler refuses: value written, then removed by uninstall' {
        $out = & $install -SkipBuild -SkipTests -NoStart -InstallDir $sbInstall -TaskName $refusedName -ShortcutPath $sbShortcut -ModelsReportOnly 6>&1 3>&1 | Out-String
        Assert-True ($out -match 'Task Scheduler refused the logon task') 'warns about the refusal'
        Assert-True (-not (Get-ClaudePetrykTask $refusedName)) 'no task'
        Assert-Equal "`"$sbExe`"" (Get-RunValue $refusedName) 'Run value: the quoted exe path'
        Assert-True (-not (Test-RunValueDisabled $refusedName)) 'not turned off in Task Manager'
        Assert-Equal 'run' (([IO.File]::ReadAllText((Join-Path $sbData 'install.json')) | ConvertFrom-Json).autostart.kind) 'record: autostart kind'
        $out = & $uninstall -InstallDir $sbInstall -TaskName $refusedName -ShortcutPath $sbShortcut -KeepData 6>&1 3>&1 | Out-String
        Assert-True ($out -match 'removed the HKCU Run value') 'uninstall reports it'
        Assert-True (-not (Test-RunEntry $refusedName)) 'Run value gone'
    }

    Test-Case 'registering the task removes an old Run value, so the app is not started twice' {
        Set-RunValue $testName $sbExe
        $out = Invoke-Install -ModelsReportOnly
        Assert-True ($out -match "removed the old HKCU Run value '$testName'") 'reported'
        Assert-True ((Get-ClaudePetrykTask $testName) -and -not (Test-RunEntry $testName)) 'task only'
    }

    # --- uninstall -----------------------------------------------------------------------------------------------------
    Test-Case 'uninstall -KeepData: program, shortcut and task go; settings and data stay' {
        [void](Invoke-Install -ModelsReportOnly)
        $settings = Write-File (Join-Path $sbSettings 'settings.json')
        $log = Write-File (Join-Path $sbData 'logs\ClaudePetryk.log')
        [void](Invoke-Uninstall -KeepData)
        Assert-NothingInstalled
        Assert-True ((Test-Path -LiteralPath $settings) -and (Test-Path -LiteralPath $log)) 'settings and data kept'
    }

    Test-Case 'uninstall -RemoveData: settings and data go too' {
        [void](Invoke-Install -ModelsReportOnly)
        [void](Write-File (Join-Path $sbSettings 'settings.json'))
        [void](Write-File (Join-Path $sbData 'models\vosk\x\model.conf'))
        [void](Invoke-Uninstall -RemoveData)
        Assert-NothingInstalled
        Assert-True (-not (Test-Path -LiteralPath $sbSettings) -and -not (Test-Path -LiteralPath $sbData)) 'settings and data deleted'
    }

    Test-Case 'uninstall asks about the data: Enter keeps it, y deletes it' {
        function Read-Host { '' }
        [void](Invoke-Install -ModelsReportOnly)
        [void](Write-File (Join-Path $sbSettings 'settings.json'))
        [void](Invoke-Uninstall)
        Assert-True (Test-Path -LiteralPath $sbSettings) 'default answer keeps the data'
        function Read-Host { 'y' }
        [void](Invoke-Install -ModelsReportOnly)
        [void](Invoke-Uninstall)
        Assert-True (-not (Test-Path -LiteralPath $sbSettings) -and -not (Test-Path -LiteralPath $sbData)) 'y deletes it'
    }

    Test-Case 'uninstall -DryRun changes nothing; uninstall with nothing installed is fine' {
        [void](Invoke-Install -ModelsReportOnly)
        [void](Invoke-Uninstall -DryRun -RemoveData)
        Assert-True ((Test-Path -LiteralPath $sbExe) -and (Test-Path -LiteralPath $sbShortcut) -and (Get-ClaudePetrykTask $testName)) 'all still there'
        Assert-True (Test-Path -LiteralPath (Join-Path $sbData 'install.json')) 'record still there'
        [void](Invoke-Uninstall -RemoveData)
        [void](Invoke-Uninstall -RemoveData)
        Assert-NothingInstalled
    }

    Test-Case 'uninstall restores the status line before it deletes the tap' {
        [void](Invoke-Install -ModelsReportOnly)
        $settings = Write-File (Join-Path $root 'work\claude\settings.json') "{`n  `"model`": `"opus`"`n}`n"
        $before = [IO.File]::ReadAllBytes($settings)
        & (Join-Path $scriptsDir 'install-statusline-tap.ps1') -SettingsPath $settings -TapPath $sbTap 6>$null
        Assert-True (Test-Path -LiteralPath (Join-Path $sbData 'statusline_install.json')) 'sandbox status line installed'
        $installed = [IO.File]::ReadAllBytes($settings)
        $out = Invoke-Uninstall -DryRun -KeepData
        Assert-True ($out -match 'plan: ') 'the dry run shows the restore plan'
        Assert-Equal ([Convert]::ToBase64String($installed)) ([Convert]::ToBase64String([IO.File]::ReadAllBytes($settings))) 'the dry run did not write settings.json'
        Assert-True ((Test-Path -LiteralPath (Join-Path $sbData 'statusline_install.json')) -and (Test-Path -LiteralPath $sbTap)) 'nor the record or the tap'
        $out = Invoke-Uninstall -KeepData
        Assert-True ($out -match 'statusLine restored') 'restore-statusline.ps1 ran'
        Assert-Equal ([Convert]::ToBase64String($before)) ([Convert]::ToBase64String([IO.File]::ReadAllBytes($settings))) 'settings.json restored byte for byte'
        Assert-True (-not (Test-Path -LiteralPath $sbInstall)) 'then the tap went with the program'
    }

    Test-Case 'uninstall keeps the tap and the data when the status line cannot be restored' {
        [void](Invoke-Install -ModelsReportOnly)
        $settings = Write-File (Join-Path $root 'work\claude\settings.json') '{"model": "opus"}'
        & (Join-Path $scriptsDir 'install-statusline-tap.ps1') -SettingsPath $settings -TapPath $sbTap 6>$null
        $text = [IO.File]::ReadAllText($settings)
        [IO.File]::WriteAllText($settings, $text.Replace($sbTap.Replace('\', '/'), 'echo mine')) # someone changed statusLine since
        [void](Write-File (Join-Path $sbSettings 'settings.json'))
        $out = Invoke-Uninstall -RemoveData
        Assert-True ($out -match 'Could not put Claude Code') 'the reason is shown'
        Assert-True (Test-Path -LiteralPath $sbTap) 'tap kept'
        Assert-True (-not (Test-Path -LiteralPath $sbExe)) 'the rest of the program deleted'
        Assert-True (Test-Path -LiteralPath (Join-Path $sbData 'statusline_install.json')) 'data kept: install record and backups'
        Assert-True (-not (Test-Path -LiteralPath $sbSettings)) 'the settings folder was still deleted'
    }

    # --- the delete guard ----------------------------------------------------------------------------------------------
    Test-Case 'guard: allows only the ClaudePetryk folders and Start menu shortcut' {
        $refused = @('', '   ', 'C:\', 'C:', '\', '.', 'a|b', $root, $env:LOCALAPPDATA, $env:APPDATA, "$sbData-evil", "$sbData\..\victim",
            (Join-Path $realLocal 'Programs\ClaudePetryk'), (Join-Path $realLocal 'ClaudePetryk'), (Join-Path $realRoaming 'ClaudePetryk'), $env:SystemRoot,
            (Join-Path (Get-StartMenuDir) 'Other.lnk'), (Join-Path (Get-StartMenuDir) 'ClaudePetryk.lnk.bak'), (Join-Path (Get-StartMenuDir) 'sub\ClaudePetryk.lnk'),
            (Join-Path $root 'ClaudePetryk.lnk'))
        foreach ($path in $refused) { Assert-Throws { Resolve-RemovablePath $path } 'Refusing' }
        foreach ($path in $sbInstall, $sbData, "$sbData\logs\x.log", $sbSettings, $sbShortcut, (Get-DefaultShortcutPath)) {
            Assert-Equal ([IO.Path]::GetFullPath($path)) (Resolve-RemovablePath $path) "allowed: $path"
        }
    }

    Test-Case 'guard: uninstall with a crafted -InstallDir or -ShortcutPath stops before changing anything' {
        [void](Invoke-Install -ModelsReportOnly)
        $canary = Write-File (Join-Path $root 'work\victim\ClaudePetryk\keep.txt')
        Assert-Throws { & $uninstall -InstallDir (Split-Path $canary) -TaskName $testName -ShortcutPath $sbShortcut -RemoveData 6>$null 3>$null } 'Refusing'
        Assert-Throws { & $uninstall -InstallDir $sbInstall -TaskName $testName -ShortcutPath (Join-Path $root 'work\victim\ClaudePetryk.lnk') -RemoveData 6>$null 3>$null } 'Refusing'
        Assert-True (Test-Path -LiteralPath $canary) 'victim untouched'
        Assert-True ((Get-ClaudePetrykTask $testName) -and (Test-Path -LiteralPath $sbExe) -and (Test-Path -LiteralPath $sbData)) 'nothing else happened'
    }

    Test-Case 'guard: a junction inside the program folder is removed as a link; its target survives' {
        [void](Invoke-Install -ModelsReportOnly)
        $canary = Write-File (Join-Path $root 'work\junction-target\keep.txt')
        [void](New-Item -ItemType Junction -Path (Join-Path $sbInstall 'link') -Target (Split-Path $canary))
        [void](Invoke-Uninstall -KeepData)
        Assert-True (-not (Test-Path -LiteralPath $sbInstall)) 'program folder deleted'
        Assert-True (Test-Path -LiteralPath $canary) 'junction target untouched'
    }

    Test-Case 'guard: refuses a program folder that is itself a junction' {
        $canary = Write-File (Join-Path $root 'work\junction-target\keep.txt')
        [void](New-Item -ItemType Directory -Force -Path (Split-Path $sbInstall))
        [void](New-Item -ItemType Junction -Path $sbInstall -Target (Split-Path $canary))
        Assert-Throws { Invoke-Uninstall -RemoveData } 'junction or symbolic link'
        Assert-True (Test-Path -LiteralPath $canary) 'junction target untouched'
    }

    # --- stopping the app and replacing its files ------------------------------------------------------------------------
    $standIn = Join-Path $root 'standin\ClaudePetryk.exe'
    [void](New-Item -ItemType Directory -Force -Path (Split-Path $standIn))
    Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase, System.Xaml
    Add-Type -TypeDefinition $standInSource -OutputAssembly $standIn -OutputType WindowsApplication -ReferencedAssemblies PresentationFramework, PresentationCore, WindowsBase, System.Xaml

    Test-Case 'stop: a WPF app is asked to close and exits by itself; only processes from the given folder are found' {
        $dir = Join-Path $root 'work\a'
        $exe = Join-Path $dir 'ClaudePetryk.exe'
        [void](New-Item -ItemType Directory -Force -Path $dir)
        Copy-Item -LiteralPath $standIn -Destination $exe
        $marker = Join-Path $dir 'exit.txt'
        $process = Start-Process -FilePath $exe -ArgumentList "`"$marker`"" -PassThru
        [void]$process.WaitForInputIdle(15000)
        $found = @(Get-ClaudePetrykProcess $dir)
        Assert-Equal "$($process.Id)" (($found | ForEach-Object { $_.Id }) -join ',') 'exactly the stand-in, not other ClaudePetryk processes'
        Assert-Equal 'closed' (Stop-ClaudePetrykProcess $found[0]) 'closed on request'
        Assert-True (Test-Path -LiteralPath $marker) 'WPF ran its Exit handler (a graceful shutdown)'
    }

    Test-Case 'stop: an app that refuses is killed; an exe is replaced while it runs' {
        $dir = Join-Path $root 'work\b'
        $exe = Join-Path $dir 'ClaudePetryk.exe'
        [void](New-Item -ItemType Directory -Force -Path $dir)
        Copy-Item -LiteralPath $standIn -Destination $exe
        $marker = Join-Path $dir 'exit.txt'
        $process = Start-Process -FilePath $exe -ArgumentList "`"$marker`"", 'veto' -PassThru
        [void]$process.WaitForInputIdle(15000)
        $replacement = Write-File (Join-Path $root 'work\new.bin') 'new build'
        Copy-FileSafely $replacement $exe
        Assert-Equal (Get-Sha256 $replacement) (Get-Sha256 $exe) 'replaced while the old one runs (as with the tap)'
        Assert-True (-not $process.HasExited) 'the old one keeps running'
        Assert-Equal 'killed' (Stop-ClaudePetrykProcess $process -GraceSeconds 3) 'killed after refusing'
        Assert-True (-not (Test-Path -LiteralPath $marker)) 'no graceful exit'
        Copy-FileSafely $replacement $exe
        Assert-True (-not (Test-Path -LiteralPath "$exe.old") -and -not (Test-Path -LiteralPath "$exe.new")) 'no .old or .new left once nothing runs it'
    }

    # --- speech models -------------------------------------------------------------------------------------------------
    Test-Case 'models: safe archives are extracted; unsafe entries and a wrong SHA-256 are refused before extracting' {
        $work = Join-Path $root 'work'
        [void](Write-File (Join-Path $work 'src\top\sub\a.txt') 'a')
        [void](Write-File (Join-Path $work 'outside.txt') 'outside')
        $zip = New-TestZip (Join-Path $work 'good.zip') @('top/', 'top/sub/', 'top/sub/a.txt')
        Install-ModelArchive (New-TestSpec $zip 'z/top') $zip $sbModels
        Assert-Equal 'content of top/sub/a.txt' ([IO.File]::ReadAllText((Join-Path $sbModels 'z\top\sub\a.txt'))) 'zip extracted'
        $tarFile = Join-Path $work 'good.tar.bz2'
        & $script:Tar -cjf $tarFile -C (Join-Path $work 'src') top
        Install-ModelArchive (New-TestSpec $tarFile 't/top') $tarFile $sbModels
        Assert-Equal 'a' ([IO.File]::ReadAllText((Join-Path $sbModels 't\top\sub\a.txt'))) 'tar.bz2 extracted'

        $unsafe = [ordered]@{
            'zip: ..'              = New-TestZip (Join-Path $work 'dots.zip') @('top/a.txt', 'top/../evil.txt')
            'zip: absolute path'   = New-TestZip (Join-Path $work 'abs.zip') @('top/a.txt', '/evil.txt')
            'zip: drive letter'    = New-TestZip (Join-Path $work 'drive.zip') @('top/a.txt', 'C:/evil.txt')
            'zip: backslashes'     = New-TestZip (Join-Path $work 'back.zip') @('top/a.txt', 'top\..\evil.txt')
            'zip: other top'       = New-TestZip (Join-Path $work 'other.zip') @('top/a.txt', 'evil/evil.txt')
            'zip: symbolic link'   = New-TestZip (Join-Path $work 'link.zip') @('top/a.txt', 'top/evil') 'top/evil'
        }
        $tarEvil = Join-Path $work 'dots.tar.bz2'
        & $script:Tar -cjPf $tarEvil -C (Join-Path $work 'src') top/sub/a.txt ../outside.txt # -P keeps the ../ name
        $unsafe['tar.bz2: ..'] = $tarEvil
        foreach ($case in $unsafe.GetEnumerator()) {
            Assert-Throws { Install-ModelArchive (New-TestSpec $case.Value 'u/top') $case.Value $sbModels } 'Unsafe archive entry'
        }
        Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbModels 'u'))) 'nothing extracted from an unsafe archive'
        Assert-Equal 0 @(Get-ChildItem -LiteralPath $sbData -Recurse -Force | Where-Object { $_.Name -like 'evil*' -or $_.Name -eq 'outside.txt' }).Count 'no entry escaped'

        $wrong = New-TestSpec $zip 'w/top'
        $wrong.Sha256 = '0' * 64
        Assert-Throws { Install-ModelArchive $wrong $zip $sbModels } 'not using it'
        Assert-True (-not (Test-Path -LiteralPath (Join-Path $sbModels 'w'))) 'nothing extracted with a wrong SHA-256'
    }

    Test-Case 'models: the manifest records SHA-256 and catches modified and missing files' {
        $spec = [pscustomobject]@{ Name = 'test'; Dir = 'x/m'; Files = @('a.bin', 'b/c.txt') }
        [void](Write-File (Join-Path $sbModels 'x\m\a.bin') 'a')
        [void](Write-File (Join-Path $sbModels 'x\m\b\c.txt') 'c')
        $check = Test-ModelFiles $spec $sbModels @{}
        Assert-Equal 0 ($check.Missing.Count + $check.Modified.Count) 'complete'
        Write-ModelManifest (Join-Path $sbModels 'manifest.json') $check.Hashes
        $manifest = Read-ModelManifest (Join-Path $sbModels 'manifest.json')
        Assert-Equal (Get-Sha256 (Join-Path $sbModels 'x\m\a.bin')) $manifest['x/m/a.bin'] 'manifest entry'
        [void](Write-File (Join-Path $sbModels 'x\m\a.bin') 'changed')
        Remove-Item -LiteralPath (Join-Path $sbModels 'x\m\b\c.txt')
        $check = Test-ModelFiles $spec $sbModels $manifest
        Assert-Equal 'x/m/a.bin' ($check.Modified -join ',') 'modified file found'
        Assert-Equal 'x/m/b/c.txt' ($check.Missing -join ',') 'missing file found'
    }

    $realDownloads = Join-Path $realLocal 'ClaudePetryk\downloads'
    $required = @($script:ModelSpecs | Where-Object { -not $_.Optional })
    $cached = @($required | ForEach-Object { Join-Path $realDownloads "$($_.Cache)\$(([uri]$_.Url).Segments[-1])" })
    if (@($cached | Where-Object { -not (Test-Path -LiteralPath $_) }).Count -eq 0) {
        Test-Case 'models: provisioned from verified archives; then checked against the manifest; a modified model is re-extracted; other models stay' {
            foreach ($file in $cached) {
                $target = Join-Path $sbData ('downloads\' + (Split-Path -Leaf (Split-Path $file)) + '\' + (Split-Path -Leaf $file))
                [void](New-Item -ItemType Directory -Force -Path (Split-Path $target))
                Copy-Item -LiteralPath $file -Destination $target
            }
            $keep = @((Write-File (Join-Path $sbModels 'vosk\other-model\keep.txt')), (Write-File (Join-Path $sbModels 'sherpa\claudepetryk-keywords.txt')))
            $out = Invoke-Install -NoAutostart
            foreach ($spec in $required) { Assert-True ($out -match "model: +$([regex]::Escape($spec.Name)): ok") "$($spec.Name) installed: $out" }
            $manifest = Read-ModelManifest (Join-Path $sbModels 'manifest.json')
            Assert-Equal (($required | ForEach-Object { $_.Files.Count } | Measure-Object -Sum).Sum) $manifest.Count 'one manifest entry per required file'
            # The real models came from the same verified archives, so their files must hash the same.
            foreach ($key in $manifest.Keys) {
                $real = Join-Path $realLocal "ClaudePetryk\models\$key"
                if (Test-Path -LiteralPath $real) { Assert-Equal (Get-Sha256 $real) $manifest[$key] "same as the real $key" }
            }
            $out = Invoke-Install -NoAutostart
            Assert-True ($out -notmatch 'installing') 'second run: verified against the manifest, nothing re-extracted'
            $tokens = Join-Path $sbModels 'sherpa\sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01\tokens.txt'
            Add-Content -LiteralPath $tokens -Value 'tampered'
            $out = Invoke-Install -NoAutostart
            Assert-True ($out -match 'installing sherpa-onnx-kws') 'the modified model was re-extracted'
            Assert-Equal $manifest['sherpa/sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01/tokens.txt'] (Get-Sha256 $tokens) 'tokens.txt is the archived one again'
            Assert-True ((Test-Path -LiteralPath $keep[0]) -and (Test-Path -LiteralPath $keep[1])) 'other files in models\ untouched'
        }
    } else {
        Write-Host "SKIP  models: provisioning from the download cache (needs $($cached -join ', '))"
    }

    Test-Case 'models: the real models folder has every required file (read only)' {
        $realModels = Join-Path $realLocal 'ClaudePetryk\models'
        $manifest = Read-ModelManifest (Join-Path $realModels 'manifest.json')
        foreach ($spec in $required) {
            $check = Test-ModelFiles $spec $realModels $manifest
            Assert-Equal '' (@($check.Missing) + @($check.Modified) -join ', ') "$($spec.Name) complete"
        }
    }

    if ($Online) {
        Test-Case 'models: downloads silero_vad.onnx from its official URL and checks its SHA-256' {
            $spec = $script:ModelSpecs | Where-Object { $_.Name -eq 'silero_vad.onnx' }
            $file = Get-ModelArchive $spec (Join-Path $sbData 'downloads')
            Assert-Equal $spec.Sha256 (Get-Sha256 $file) 'downloaded file'
            Assert-True (-not (Test-Path -LiteralPath "$file.partial")) 'no .partial left'
        }
    }
} finally {
    Reset-Sandbox
    Stop-SandboxProcesses
    $env:LOCALAPPDATA = $realLocal
    $env:APPDATA = $realRoaming
    if (Test-Path -LiteralPath $root) { Remove-ItemNoFollow (Get-Item -LiteralPath $root -Force) } # this run's own new folder
}

# --- nothing left behind, nothing real changed ---------------------------------------------------------------------------
$tasks = @(Get-ScheduledTask -TaskName 'ClaudePetryk*' -ErrorAction SilentlyContinue | ForEach-Object { $_.TaskPath + $_.TaskName })
$runValues = @(foreach ($key in $script:RunKey, $script:StartupApprovedKey) {
    (Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue).PSObject.Properties.Name | Where-Object { $_ -like 'ClaudePetryk*' } | ForEach-Object { "$key\$_" }
})
$links = @(Get-ChildItem -LiteralPath (Join-Path $realRoaming 'Microsoft\Windows\Start Menu\Programs') -Filter 'ClaudePetryk*.lnk' -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName })
Write-Host ''
Write-Host 'Left behind:'
Write-Host "  scheduled tasks ClaudePetryk*: $(if ($tasks) { $tasks -join ', ' } else { 'none' })"
Write-Host "  Run / StartupApproved values ClaudePetryk*: $(if ($runValues) { $runValues -join ', ' } else { 'none' })"
Write-Host "  Start menu shortcuts ClaudePetryk*.lnk: $(if ($links) { $links -join ', ' } else { 'none' })"
Write-Host "  sandbox $root`: $(if (Test-Path -LiteralPath $root) { 'STILL THERE' } else { 'deleted' })"
if (@($tasks + $runValues + $links | Where-Object { $_ -like "*$testName*" }).Count -or (Test-Path -LiteralPath $root)) {
    $script:failed++; Write-Host 'FAIL  the test left something behind' -ForegroundColor Red
} else { $script:passed++; Write-Host 'PASS  no test task, Run value, shortcut or sandbox left behind' }

$realAfter = Get-RealState
$changed = @($realBefore.Keys | Where-Object { $realBefore[$_] -ne $realAfter[$_] })
if ($changed) { $script:failed++; Write-Host "FAIL  real state changed during the run: $($changed -join ', ')" -ForegroundColor Red }
else { $script:passed++; Write-Host "PASS  the real install, task, Run value, data, shortcut and Claude Code's settings.json were not modified" }
foreach ($process in $otherInstances) {
    Write-Host "  other ClaudePetryk PID $($process.Id) ($($process.Path)): $(if ($process.HasExited) { 'has exited meanwhile' } else { 'still running' })"
}

Write-Host ''
Write-Host "passed: $($script:passed), failed: $($script:failed)"
exit [int]($script:failed -gt 0)
