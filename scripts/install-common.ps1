# Shared by install.ps1, uninstall.ps1 and tests\Test-InstallScripts.ps1 (Windows PowerShell 5.1+). Dot-source it.
# Every path is derived from %LOCALAPPDATA% / %APPDATA% when it is used, so a test can point them at a sandbox.

$script:Tar = Join-Path $env:SystemRoot 'System32\tar.exe'
$script:RunKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$script:StartupApprovedKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'

# --- locations -------------------------------------------------------------------------------------------------------

# %LOCALAPPDATA% or %APPDATA%, but only when it is the known folder the app itself uses (AppPaths: Environment.GetFolderPath),
# or a folder inside the test root that tests\Test-InstallScripts.ps1 declares in %CLAUDEPETRYK_TEST_ROOT%. Any other value
# would move every path, and every delete, somewhere unexpected.
function Get-UserFolder([string]$Name) {
    $value = [string][Environment]::GetEnvironmentVariable($Name)
    $known = [Environment]::GetFolderPath(@{ LOCALAPPDATA = 'LocalApplicationData'; APPDATA = 'ApplicationData' }[$Name])
    $full = try { [IO.Path]::GetFullPath($value).TrimEnd('\') } catch { '' }
    $testRoot = $env:CLAUDEPETRYK_TEST_ROOT
    if ($full -and ($full -eq $known -or ($testRoot -and $full.StartsWith("$($testRoot.TrimEnd('\'))\", [StringComparison]::OrdinalIgnoreCase)))) { return $full }
    throw "%$Name% is '$value', not the known folder $known."
}
function Get-DefaultInstallDir { Join-Path (Get-UserFolder LOCALAPPDATA) 'Programs\ClaudePetryk' }
function Get-DataDir { Join-Path (Get-UserFolder LOCALAPPDATA) 'ClaudePetryk' }
function Get-SettingsDir { Join-Path (Get-UserFolder APPDATA) 'ClaudePetryk' }
function Get-StartMenuDir { Join-Path (Get-UserFolder APPDATA) 'Microsoft\Windows\Start Menu\Programs' }
function Get-DefaultShortcutPath { Join-Path (Get-StartMenuDir) 'ClaudePetryk.lnk' }

function Get-Sha256([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }

# UTF-8 without BOM through a temp file in the same folder, so readers see the old or the new file.
function Write-TextAtomic([string]$Path, [string]$Text) {
    $tmp = "$Path.tmp"
    [IO.File]::WriteAllText($tmp, $Text, (New-Object Text.UTF8Encoding($false)))
    if (Test-Path -LiteralPath $Path) { [IO.File]::Replace($tmp, $Path, [NullString]::Value) } else { [IO.File]::Move($tmp, $Path) }
}

# --- the delete guard --------------------------------------------------------------------------------------------------

# The only places uninstall.ps1 may delete: the app folder, the data folder and the settings folder.
function Get-RemovableRoots { @((Get-DefaultInstallDir), (Get-DataDir), (Get-SettingsDir)) }

# The hard guard in front of every delete. Returns the full path, or throws unless the path is one of the roots above or
# inside one, or a ClaudePetryk*.lnk directly in the Start menu Programs folder; and also when the path or any folder
# between it and its root is a junction or symbolic link (a delete through it would land somewhere else).
function Resolve-RemovablePath([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { throw 'Refusing to delete: the path is empty.' }
    try { $full = [IO.Path]::GetFullPath($Path).TrimEnd('\') } catch { throw "Refusing to delete '$Path': $($_.Exception.Message)" }
    $root = $null
    foreach ($r in Get-RemovableRoots) {
        if ([string]::Equals($full, $r, [StringComparison]::OrdinalIgnoreCase) -or $full.StartsWith("$r\", [StringComparison]::OrdinalIgnoreCase)) { $root = $r }
    }
    # [IO.Path], not Split-Path: Split-Path fails on "C:" and reads it as the current folder of drive C.
    if (-not $root -and [string]::Equals([IO.Path]::GetDirectoryName($full), (Get-StartMenuDir), [StringComparison]::OrdinalIgnoreCase) -and
        [IO.Path]::GetFileName($full) -like 'ClaudePetryk*.lnk') {
        $root = $full
    }
    if (-not $root) { throw "Refusing to delete $full`: it is not inside $((Get-RemovableRoots) -join ', ') and not a ClaudePetryk*.lnk in $(Get-StartMenuDir)." }
    for ($p = $full; $p.Length -ge $root.Length; $p = [IO.Path]::GetDirectoryName($p)) {
        $item = Get-Item -LiteralPath $p -Force -ErrorAction SilentlyContinue
        if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Refusing to delete $full`: $p is a junction or symbolic link." }
    }
    $full
}

# Deletes a guarded file or folder tree; $false when it was not there. Retries briefly while a file is in use.
function Remove-GuardedPath([string]$Path) {
    $full = Resolve-RemovablePath $Path
    if (-not (Test-Path -LiteralPath $full)) { return $false }
    for ($i = 1; ; $i++) {
        try { Remove-ItemNoFollow (Get-Item -LiteralPath $full -Force); return $true }
        catch { if ($i -ge 5) { throw }; Start-Sleep -Milliseconds 500 }
    }
}

# A junction or symbolic link is deleted as a link: its target is never entered (Remove-Item -Recurse in Windows
# PowerShell 5.1 can follow it).
function Remove-ItemNoFollow($Item) {
    $isLink = [bool]($Item.Attributes -band [IO.FileAttributes]::ReparsePoint)
    if ($Item.PSIsContainer -and -not $isLink) {
        foreach ($child in @(Get-ChildItem -LiteralPath $Item.FullName -Force)) { Remove-ItemNoFollow $child }
    }
    if (-not $isLink -and ($Item.Attributes -band [IO.FileAttributes]::ReadOnly)) { $Item.Attributes = $Item.Attributes -bxor [IO.FileAttributes]::ReadOnly }
    if ($Item.PSIsContainer) { [IO.Directory]::Delete($Item.FullName) } else { [IO.File]::Delete($Item.FullName) }
}

# --- the running app -------------------------------------------------------------------------------------------------

$script:NativeSource = @'
using System;
using System.Runtime.InteropServices;
public static class ClaudePetrykInstallNative
{
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);

    // WM_QUERYENDSESSION with ENDSESSION_CLOSEAPP to every top-level window of the process, as Restart Manager sends it
    // to apps an installer must close; a WPF Application answers it with Shutdown(). Returns how many windows were asked.
    public static int AskToClose(int processId)
    {
        int asked = 0;
        EnumWindows(delegate (IntPtr hwnd, IntPtr lParam)
        {
            uint pid;
            GetWindowThreadProcessId(hwnd, out pid);
            if (pid == (uint)processId)
            {
                IntPtr result;
                SendMessageTimeout(hwnd, 0x0011, IntPtr.Zero, new IntPtr(1), 0x0002 /* SMTO_ABORTIFHUNG */, 2000, out result);
                asked++;
            }
            return true;
        }, IntPtr.Zero);
        return asked;
    }
}
'@

# ClaudePetryk processes of this Windows session that run $InstallDir\ClaudePetryk.exe, or all of them with -AnyPath.
function Get-ClaudePetrykProcess([string]$InstallDir, [switch]$AnyPath) {
    $exe = Join-Path ([IO.Path]::GetFullPath($InstallDir)) 'ClaudePetryk.exe'
    $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
    @(Get-Process -Name 'ClaudePetryk' -ErrorAction SilentlyContinue | Where-Object {
        $_.SessionId -eq $session -and ($AnyPath -or [string]::Equals($_.Path, $exe, [StringComparison]::OrdinalIgnoreCase))
    })
}

# Asks the process to close (see AskToClose) and waits; kills it if it is still there. Returns closed, killed or exited.
function Stop-ClaudePetrykProcess([Diagnostics.Process]$Process, [int]$GraceSeconds = 10) {
    if ($Process.HasExited) { return 'exited' }
    if (-not ('ClaudePetrykInstallNative' -as [type])) { Add-Type -TypeDefinition $script:NativeSource }
    if ([ClaudePetrykInstallNative]::AskToClose($Process.Id) -gt 0 -and $Process.WaitForExit($GraceSeconds * 1000)) { return 'closed' }
    Stop-Process -Id $Process.Id -Force -ErrorAction SilentlyContinue
    if (-not $Process.WaitForExit(10000)) { throw "ClaudePetryk (PID $($Process.Id)) is still running after Stop-Process." }
    'killed'
}

# Copies to "<Destination>.new", then swaps it in with File.Replace, which first renames the old file to "<Destination>.old":
# that works even while the old exe runs (Claude Code may be running the tap right then). Retries on errors such as
# sharing violations. A .old that is still running stays until the next run removes it.
function Copy-FileSafely([string]$Source, [string]$Destination) {
    $new = "$Destination.new"
    $old = "$Destination.old"
    Remove-Item -LiteralPath $old -Force -ErrorAction SilentlyContinue
    Copy-Item -LiteralPath $Source -Destination $new -Force
    for ($i = 1; ; $i++) {
        try {
            if (Test-Path -LiteralPath $Destination) { [IO.File]::Replace($new, $Destination, $old) } else { [IO.File]::Move($new, $Destination) }
            break
        } catch {
            if ($i -ge 40) { Remove-Item -LiteralPath $new -Force -ErrorAction SilentlyContinue; throw "Could not replace $Destination`: $($_.Exception.Message)" }
            Start-Sleep -Milliseconds 250
        }
    }
    Remove-Item -LiteralPath $old -Force -ErrorAction SilentlyContinue
}

# --- autostart -------------------------------------------------------------------------------------------------------

# The logon task (docs/recon/misc.md 4): this user only, limited rights, 10 s after logon, also on battery, no 72 h time
# limit, 3 restarts a minute apart, normal priority (the default 7 is below normal), one instance at a time.
# Task Scheduler retries only a launch that fails, not an app that crashes later (docs/INSTALL.md, Known limits).
function Register-ClaudePetrykTask([string]$Name, [string]$Exe) {
    $user = "$env:USERDOMAIN\$env:USERNAME"
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
    $trigger.Delay = 'PT10S'
    $settings = @{
        AllowStartIfOnBatteries = $true; DontStopIfGoingOnBatteries = $true; ExecutionTimeLimit = [TimeSpan]::Zero
        RestartCount = 3; RestartInterval = (New-TimeSpan -Minutes 1); Priority = 5; MultipleInstances = 'IgnoreNew'; StartWhenAvailable = $true
    }
    $task = @{
        TaskName = $Name; TaskPath = '\'; Force = $true; Trigger = $trigger
        Description = 'Starts ClaudePetryk (Claude usage limits in the taskbar) at logon. Created by scripts\install.ps1.'
        Action = New-ScheduledTaskAction -Execute $Exe -WorkingDirectory (Split-Path $Exe)
        Principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
        Settings = New-ScheduledTaskSettingsSet @settings
    }
    [void](Register-ScheduledTask @task)
}

function Get-ClaudePetrykTask([string]$Name) { Get-ScheduledTask -TaskName $Name -TaskPath '\' -ErrorAction SilentlyContinue }

function Get-RunValue([string]$Name) { (Get-ItemProperty -LiteralPath $script:RunKey -Name $Name -ErrorAction SilentlyContinue).$Name }
function Set-RunValue([string]$Name, [string]$Exe) { [void](New-ItemProperty -LiteralPath $script:RunKey -Name $Name -Value "`"$Exe`"" -PropertyType String -Force) }

# Task Manager > Startup apps keeps its on/off switch for a Run value in StartupApproved\Run (first byte 3 = off).
function Test-RunValueDisabled([string]$Name) {
    $state = (Get-ItemProperty -LiteralPath $script:StartupApprovedKey -Name $Name -ErrorAction SilentlyContinue).$Name
    $state -and $state[0] -eq 3
}

# The Run value or its Task Manager switch exists.
function Test-RunEntry([string]$Name) {
    foreach ($key in $script:RunKey, $script:StartupApprovedKey) {
        if ($null -ne (Get-ItemProperty -LiteralPath $key -Name $Name -ErrorAction SilentlyContinue)) { return $true }
    }
    $false
}

# Removes the Run value and its Task Manager switch; $true when there was something to remove.
function Remove-RunValue([string]$Name) {
    $removed = $false
    foreach ($key in $script:RunKey, $script:StartupApprovedKey) {
        if ($null -ne (Get-ItemProperty -LiteralPath $key -Name $Name -ErrorAction SilentlyContinue)) {
            Remove-ItemProperty -LiteralPath $key -Name $Name
            $removed = $true
        }
    }
    $removed
}

# --- speech models -----------------------------------------------------------------------------------------------------

# The models the app loads (src/ClaudePetryk/Speech), with the official URLs and SHA-256 from docs/THIRD_PARTY.md.
# Dir: the model's folder (or, for a single file, its folder) under models\; Files: what must be there, relative to Dir,
# with its SHA-256 in that archive (pinned, so a damaged or half-extracted file is never taken for good); Cache: the folder
# under %LOCALAPPDATA%\ClaudePetryk\downloads\ that keeps the archive. Optional models are checked when present, never
# downloaded. Vosk files: what Vosk's model loader reads.
$script:ModelSpecs = @(
    [pscustomobject]@{
        Name = 'sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01'; Optional = $false
        Url = 'https://github.com/k2-fsa/sherpa-onnx/releases/download/kws-models/sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01.tar.bz2'
        Sha256 = 'f170013b4716e41b62b9bfd809687c207cef798ef9bc6534d524e17af9b6561a'
        Cache = 'sherpa-kws-gigaspeech-3.3M-2024-01-01'; Dir = 'sherpa/sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01'
        Files = [ordered]@{
            'encoder-epoch-12-avg-2-chunk-16-left-64.onnx' = '063fbc1aeae8a9b574607a331a00e60371846ef9eaa3c1d9ea48176665dfc693'
            'decoder-epoch-12-avg-2-chunk-16-left-64.onnx' = 'f61ebd3eed3773a44d088d53dfae92dbb6aec4839f4dcaee2d402414741663a3'
            'joiner-epoch-12-avg-2-chunk-16-left-64.onnx'  = '0d7a37e749d8055223029318d6ffae82db1dae2d315d0892a68ba5dad17c1d2d'
            'tokens.txt'                                   = 'fd2ded4050a55d2b1578870ba8697d02371980217806b7558bd0a5cc60f3ba53'
        }
    }
    [pscustomobject]@{
        Name = 'silero_vad.onnx'; Optional = $false
        Url = 'https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx'
        Sha256 = '9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6'
        Cache = 'sherpa-silero-vad'; Dir = 'sherpa'
        Files = [ordered]@{ 'silero_vad.onnx' = '9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6' }
    }
    [pscustomobject]@{
        Name = 'vosk-model-small-uk-v3-nano'; Optional = $false
        Url = 'https://alphacephei.com/vosk/models/vosk-model-small-uk-v3-nano.zip'
        Sha256 = 'd6b50be0a2d20f891720f3a83c98290bb2d396fd666142dbf716e8ad302f8233'
        Cache = 'vosk-model-small-uk-v3-nano'; Dir = 'vosk/vosk-model-small-uk-v3-nano'
        Files = [ordered]@{
            'am/final.mdl'                   = '13300029ec57992bb0c0b25063e2103823329b0e00260e07b1a67f444c0ef6ba'
            'conf/mfcc.conf'                 = '274d4d8ff33c5783a5ff208ba82e8b6216e95854fa881cc2579945e9fd25f24f'
            'conf/model.conf'                = 'facb8b258fea4707b755b4a314bd91e22615180c668c4d494415bf6930a18b0e'
            'graph/disambig_tid.int'         = '4926dd4cac3f27c5cf6ef42eebd16f810a6974e1e129b42a57fba50fde06fd25'
            'graph/Gr.fst'                   = '4c49a19a41631437c236e2ff52e1195a08df3771b331fb2cd6e73dc446e1c251'
            'graph/HCLr.fst'                 = '3f4e05603f9015b80b70fc54e071795c89e55757c8f3e41393e774b27b89a60b'
            'graph/phones/word_boundary.int' = '2620db276caf34cd951c71c98c2ae79b3b10264705ab80e83a987694e6f40cfb'
            'graph/words.txt'                = 'd13a86b3cd4ad14ef2851761a250ff25d9b9a002eaf84379ae68b4566bf298b2'
            'ivector/final.dubm'             = 'dab6cddaf21611816343ce130bdd3060b1a461388e8f9dda47fbc3deff14e3a3'
            'ivector/final.ie'               = '7dccf49ea02201593d2e52797a94555aef4456902c7d96ea2513fb079005fb7b'
            'ivector/final.mat'              = '92b3af4ae0e077041492a2f1bea51e20b5cb71e3d30d445af74fe050e301824b'
            'ivector/global_cmvn.stats'      = 'bf866d4721dce0db6aaa028438c489255c423dcab468a3c5cf8060462a3676b7'
            'ivector/online_cmvn.conf'       = 'a2f3571754b64297cb7efb2e7ca3df61995c5a45fcbb97188f90613552bb2dfe'
            'ivector/splice.conf'            = '9f0c5f7c82d18eaf25d8bce470efa9f7741f88411fe428774bc0a9bb69a24756'
        }
    }
    [pscustomobject]@{
        Name = 'vosk-model-small-ru-0.22'; Optional = $true
        Url = 'https://alphacephei.com/vosk/models/vosk-model-small-ru-0.22.zip'
        Sha256 = '961d5ff98a17f4aa6de69864d0aa71fa5bac682301d2b5d17a3f24c5c99a46d4'
        Cache = 'vosk-model-small-ru-0.22'; Dir = 'vosk/vosk-model-small-ru-0.22'
        Files = [ordered]@{
            'am/final.mdl'                   = '36d67b53dc90d96ea48097f9e17e7c5937689ad76cb8bed25091317bbaf25919'
            'conf/mfcc.conf'                 = '1e2228006d01d805ad1c267fee9f79709ca87ac51bd82b0e3f5c69ba543f0fc4'
            'conf/model.conf'                = 'dd7178da0e99fdbe489816c1e9702c3daa28e02accacc2993e0becb7af33b80c'
            'graph/disambig_tid.int'         = 'c3af3dbc5eb301c4b282480d785c04b1642a8db83210a12332e9790e50146fd2'
            'graph/Gr.fst'                   = '189b4f67c69eb34b9d8b47b12f184665e5445667ca5264579b61c6b9eb2cef1e'
            'graph/HCLr.fst'                 = '0b096f4676f306aa3e60d2244ef1e24c5c699b8794acf3c3946b59bcc9dca831'
            'graph/phones/word_boundary.int' = '23081404fe1cc7338c013a4beec133637147d60472c06ab64ff88ee3d028a7b5'
            'ivector/final.dubm'             = '7dffe22bd992d7274fba925632bded4756d82dfd9b962d3c703110251fdf35b8'
            'ivector/final.ie'               = '94f2558d00fe199ac01409281352eb16707ec075baaf9cc0d7b53011583cfa0e'
            'ivector/final.mat'              = '956577d396b636fe359b4321f10df5ed6a76bdfdec366b4a2b7d3242e524f04f'
            'ivector/global_cmvn.stats'      = 'c600cbf4acfbfac99d587040d48dc31129cd635b112ff15bfa2e9d3b0cece1f8'
            'ivector/online_cmvn.conf'       = 'a2f3571754b64297cb7efb2e7ca3df61995c5a45fcbb97188f90613552bb2dfe'
            'ivector/splice.conf'            = '9f0c5f7c82d18eaf25d8bce470efa9f7741f88411fe428774bc0a9bb69a24756'
        }
    }
)

# "missing <Dir>/<file>" and "modified <Dir>/<file>" (SHA-256 not the pinned one), in the order of $Spec.Files.
function Test-ModelFiles($Spec, [string]$ModelsDir) {
    foreach ($file in $Spec.Files.Keys) {
        $key = "$($Spec.Dir)/$file"
        $path = Join-Path $ModelsDir $key
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { "missing $key" }
        elseif ((Get-Sha256 $path) -ne $Spec.Files[$file]) { "modified $key" }
    }
}

# The archive from its cache folder, else downloaded from $Spec.Url (and nowhere else) to a ".partial" file that is kept
# only when its SHA-256 matches.
function Get-ModelArchive($Spec, [string]$DownloadsDir) {
    $dir = Join-Path $DownloadsDir $Spec.Cache
    $name = ([uri]$Spec.Url).Segments[-1]
    $file = Join-Path $dir $name
    if ((Test-Path -LiteralPath $file -PathType Leaf) -and (Get-Sha256 $file) -eq $Spec.Sha256) { return $file }
    [void](New-Item -ItemType Directory -Force -Path $dir)
    $partial = "$file.partial"
    Invoke-WebRequest -Uri $Spec.Url -OutFile $partial -UseBasicParsing
    $actual = Get-Sha256 $partial
    if ($actual -ne $Spec.Sha256) {
        Remove-Item -LiteralPath $partial -Force
        throw "The download of $($Spec.Url) has SHA-256 $actual, expected $($Spec.Sha256); deleted it."
    }
    Move-Item -LiteralPath $partial -Destination $file -Force
    $file
}

# Entries of a .zip or .tar.* archive as { Name; Type = file | dir | link }.
function Get-ArchiveEntries([string]$Archive) {
    if ($Archive -like '*.zip') {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zip = [IO.Compression.ZipFile]::OpenRead($Archive)
        try {
            foreach ($entry in $zip.Entries) {
                $type = if ($entry.FullName.EndsWith('/')) { 'dir' } elseif ((($entry.ExternalAttributes -shr 16) -band 0xF000) -eq 0xA000) { 'link' } else { 'file' }
                [pscustomobject]@{ Name = $entry.FullName; Type = $type }
            }
        } finally { $zip.Dispose() }
        return
    }
    $ErrorActionPreference = 'Continue' # a tar warning on stderr must not abort; the exit code decides
    $names = @(& $script:Tar -tf $Archive)
    if ($LASTEXITCODE -ne 0) { throw "tar could not list $Archive (exit $LASTEXITCODE)." }
    $modes = @(& $script:Tar -tvf $Archive)
    if ($LASTEXITCODE -ne 0 -or $modes.Count -ne $names.Count) { throw "tar could not list $Archive consistently." }
    for ($i = 0; $i -lt $names.Count; $i++) {
        $type = switch ([string]$modes[$i][0]) { 'd' { 'dir' } '-' { 'file' } default { 'link' } }
        [pscustomobject]@{ Name = $names[$i]; Type = $type }
    }
}

# Only plain files and folders under "<Top>/" whose names use ASCII letters, digits and . _ - (no leading dot): nothing can
# land outside the destination (no absolute paths, drive letters, backslashes, "." or ".." segments, links).
function Assert-SafeArchiveEntries([object[]]$Entries, [string]$Top) {
    if (-not $Entries) { throw 'The archive is empty.' }
    foreach ($entry in $Entries) {
        $segments = $entry.Name.TrimEnd('/').Split('/')
        if ($entry.Type -eq 'link' -or $segments[0] -cne $Top -or @($segments | Where-Object { $_ -cnotmatch '^[A-Za-z0-9_][A-Za-z0-9._-]*$' }).Count) {
            throw "Unsafe archive entry '$($entry.Name)': refusing to extract."
        }
    }
}

# Extracts the archive (or copies the single file) into models\. Checks the SHA-256 again right before using it.
function Install-ModelArchive($Spec, [string]$Archive, [string]$ModelsDir) {
    $actual = Get-Sha256 $Archive
    if ($actual -ne $Spec.Sha256) { throw "$Archive has SHA-256 $actual, expected $($Spec.Sha256): not using it." }
    if ($Archive -notmatch '\.(zip|tar\.bz2)$') {
        $dir = Join-Path $ModelsDir $Spec.Dir
        [void](New-Item -ItemType Directory -Force -Path $dir)
        Copy-Item -LiteralPath $Archive -Destination (Join-Path $dir @($Spec.Files.Keys)[0]) -Force
        return
    }
    $into = Join-Path $ModelsDir (Split-Path $Spec.Dir)
    Assert-SafeArchiveEntries @(Get-ArchiveEntries $Archive) (Split-Path -Leaf $Spec.Dir)
    [void](New-Item -ItemType Directory -Force -Path $into)
    if ($Archive -like '*.zip') {
        Expand-Archive -LiteralPath $Archive -DestinationPath $into -Force
    } else {
        $ErrorActionPreference = 'Continue'
        & $script:Tar -xf $Archive -C $into
        if ($LASTEXITCODE -ne 0) { throw "tar could not extract $Archive (exit $LASTEXITCODE)." }
    }
}
