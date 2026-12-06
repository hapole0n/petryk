# Shared by install.ps1, uninstall.ps1 and tests\Test-InstallScripts.ps1 (Windows PowerShell 5.1+). Dot-source it.
# Every path is derived from %LOCALAPPDATA% / %APPDATA% when it is used, so a test can point them at a sandbox.

$script:Tar = Join-Path $env:SystemRoot 'System32\tar.exe'
$script:RunKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$script:StartupApprovedKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'

# --- locations -------------------------------------------------------------------------------------------------------

function Get-UserFolder([string]$Name) {
    $value = [Environment]::GetEnvironmentVariable($Name)
    # An empty or relative value would move every path, and every delete, somewhere unexpected.
    if (-not $value -or -not [IO.Path]::IsPathRooted($value) -or $value.TrimEnd('\').Length -lt 4) { throw "%$Name% is not an absolute folder: '$value'" }
    [IO.Path]::GetFullPath($value).TrimEnd('\')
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
# Dir: the model's folder (or, for a single file, its folder) under models\; Files: what must be there, relative to Dir;
# Cache: the folder under %LOCALAPPDATA%\ClaudePetryk\downloads\ that keeps the archive. Optional models are checked
# when present, never downloaded. Vosk files: what Vosk's model loader reads.
$script:VoskFiles = @('am/final.mdl', 'conf/mfcc.conf', 'conf/model.conf', 'graph/disambig_tid.int', 'graph/Gr.fst', 'graph/HCLr.fst',
    'graph/phones/word_boundary.int', 'ivector/final.dubm', 'ivector/final.ie', 'ivector/final.mat', 'ivector/global_cmvn.stats',
    'ivector/online_cmvn.conf', 'ivector/splice.conf')
$script:ModelSpecs = @(
    [pscustomobject]@{
        Name = 'sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01'; Optional = $false
        Url = 'https://github.com/k2-fsa/sherpa-onnx/releases/download/kws-models/sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01.tar.bz2'
        Sha256 = 'f170013b4716e41b62b9bfd809687c207cef798ef9bc6534d524e17af9b6561a'
        Cache = 'sherpa-kws-gigaspeech-3.3M-2024-01-01'; Dir = 'sherpa/sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01'
        Files = @('encoder-epoch-12-avg-2-chunk-16-left-64.onnx', 'decoder-epoch-12-avg-2-chunk-16-left-64.onnx',
            'joiner-epoch-12-avg-2-chunk-16-left-64.onnx', 'tokens.txt')
    }
    [pscustomobject]@{
        Name = 'silero_vad.onnx'; Optional = $false
        Url = 'https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx'
        Sha256 = '9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6'
        Cache = 'sherpa-silero-vad'; Dir = 'sherpa'; Files = @('silero_vad.onnx')
    }
    [pscustomobject]@{
        Name = 'vosk-model-small-uk-v3-nano'; Optional = $false
        Url = 'https://alphacephei.com/vosk/models/vosk-model-small-uk-v3-nano.zip'
        Sha256 = 'd6b50be0a2d20f891720f3a83c98290bb2d396fd666142dbf716e8ad302f8233'
        Cache = 'vosk-model-small-uk-v3-nano'; Dir = 'vosk/vosk-model-small-uk-v3-nano'; Files = $script:VoskFiles + 'graph/words.txt'
    }
    [pscustomobject]@{
        Name = 'vosk-model-small-ru-0.22'; Optional = $true
        Url = 'https://alphacephei.com/vosk/models/vosk-model-small-ru-0.22.zip'
        Sha256 = '961d5ff98a17f4aa6de69864d0aa71fa5bac682301d2b5d17a3f24c5c99a46d4'
        Cache = 'vosk-model-small-ru-0.22'; Dir = 'vosk/vosk-model-small-ru-0.22'; Files = $script:VoskFiles
    }
)

# models\manifest.json maps "<Dir>/<file>" to its SHA-256.
function Read-ModelManifest([string]$Path) {
    $map = @{}
    if (Test-Path -LiteralPath $Path) {
        try { $json = [IO.File]::ReadAllText($Path) | ConvertFrom-Json } catch { Write-Warning "Ignoring unreadable $Path`: $($_.Exception.Message)"; return $map }
        foreach ($p in $json.files.PSObject.Properties) { $map[$p.Name] = [string]$p.Value }
    }
    $map
}

function Write-ModelManifest([string]$Path, [hashtable]$Map) {
    $files = [ordered]@{}
    foreach ($key in $Map.Keys | Sort-Object) { $files[$key] = $Map[$key] }
    [void](New-Item -ItemType Directory -Force -Path (Split-Path $Path))
    Write-TextAtomic $Path ([ordered]@{ schema = 1; updated_at = (Get-Date).ToUniversalTime().ToString('o'); files = $files } | ConvertTo-Json)
}

# Missing files, files whose SHA-256 differs from the manifest, and the SHA-256 of every file that is there.
function Test-ModelFiles($Spec, [string]$ModelsDir, [hashtable]$Manifest) {
    $result = [pscustomobject]@{ Missing = @(); Modified = @(); Hashes = @{} }
    foreach ($file in $Spec.Files) {
        $key = "$($Spec.Dir)/$file"
        $path = Join-Path $ModelsDir $key
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { $result.Missing += $key; continue }
        $result.Hashes[$key] = Get-Sha256 $path
        if ($Manifest.ContainsKey($key) -and $Manifest[$key] -ne $result.Hashes[$key]) { $result.Modified += $key }
    }
    $result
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
        Copy-Item -LiteralPath $Archive -Destination (Join-Path $dir $Spec.Files[0]) -Force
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
