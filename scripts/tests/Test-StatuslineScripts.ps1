# Self-tests for install-statusline-tap.ps1 and restore-statusline.ps1 (no Pester needed).
# Works only on synthetic settings.json files in a scratch folder under artifacts\test-tmp (nothing is deleted
# outside the project), with LOCALAPPDATA redirected there, and fails if the real ~/.claude/settings.json
# changed during the run.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File scripts\tests\Test-StatuslineScripts.ps1
$ErrorActionPreference = 'Stop'
$scriptsDir = Split-Path $PSScriptRoot
$install = Join-Path $scriptsDir 'install-statusline-tap.ps1'
$restore = Join-Path $scriptsDir 'restore-statusline.ps1'
. (Join-Path $scriptsDir 'statusline-common.ps1') # scanner and byte helpers, for unit tests and fixtures

$realSettings = Join-Path $env:USERPROFILE '.claude\settings.json'
$realHashBefore = if (Test-Path -LiteralPath $realSettings) { (Get-FileHash -LiteralPath $realSettings).Hash }
$realLocalAppData = $env:LOCALAPPDATA
$root = Join-Path (Split-Path $scriptsDir) ('artifacts\test-tmp\statusline-' + [guid]::NewGuid().ToString('N'))
$env:LOCALAPPDATA = Join-Path $root 'LocalAppData'
$dataDir = Get-ClaudePetrykDataDir
$recordPath = Join-Path $dataDir 'statusline_install.json'
$wrapPath = Join-Path $dataDir 'statusline_tap.json'
$tap = Join-Path $root 'Programs\ClaudePetryk\claudepetryk-tap.exe'
[void](New-Item -ItemType File -Force -Path $tap)
$tapCommand = $tap.Replace('\', '/')
# Non-ASCII built from escapes: Windows PowerShell 5.1 reads BOM-less .ps1 files as ANSI.
$U = [regex]::Unescape('\u041f\u0435\u0442\u0440\u0438\u043a \u2713 \ud83d\udc07')

$script:passed = 0
$script:failed = 0
$script:caseNo = 0
$old = [datetime]::new(2001, 1, 1, 0, 0, 0, [DateTimeKind]::Utc) # a file time no write can produce

# Deletes only inside this run's scratch folder: a wrong variable must never reach the real data folder.
function Remove-Scratch([string]$path) {
    if (-not ([IO.Path]::GetFullPath($path)).StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "refusing to delete outside $root`: $path"
    }
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
}

function Test-Case([string]$name, [scriptblock]$body) {
    try {
        & $body
        $script:passed++
        Write-Host "PASS  $name"
    } catch {
        $script:failed++
        Write-Host "FAIL  $name`n      $($_.Exception.Message)" -ForegroundColor Red
    } finally {
        Remove-Scratch $dataDir
    }
}

function Assert-True($condition, [string]$what) { if (-not $condition) { throw "not true: $what" } }
function Assert-Equal($expected, $actual, [string]$what) {
    if (-not ($expected -ceq $actual)) { throw "$what`n      expected: $expected`n      actual:   $actual" }
}
function Assert-Throws([scriptblock]$action, [string]$like) {
    try { & $action } catch {
        if ($_.Exception.Message -notlike "*$like*") { throw "wrong error: $($_.Exception.Message)" }
        return
    }
    throw "expected an error like '$like', got none"
}

# Writes a fixture to a fresh folder; text uses LF and @U@ for the non-ASCII sample.
function New-SettingsFile([string]$text, [bool]$crlf = $false, [bool]$bom = $false) {
    $script:caseNo++
    $dir = Join-Path $root "case$($script:caseNo)\.claude"
    [void](New-Item -ItemType Directory -Force -Path $dir)
    $text = $text.Replace("`r`n", "`n").Replace('@U@', $U)
    if ($crlf) { $text = $text.Replace("`n", "`r`n") }
    $path = Join-Path $dir 'settings.json'
    [IO.File]::WriteAllBytes($path, (ConvertTo-SettingsBytes $text $bom))
    $path
}

# Runs a process with stdin bytes; returns raw stdout/stderr bytes and the exit code.
# The .NET Framework Process API prefixes stdin with a UTF-8 BOM, the same for every run compared here.
function Invoke-Captured([string]$exe, [string[]]$argv, [byte[]]$stdin) {
    # Quote by the CommandLineToArgvW rules (Windows PowerShell 5.1 has no ArgumentList).
    $line = ($argv | ForEach-Object { '"' + (($_ -replace '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"' }) -join ' '
    $psi = New-Object Diagnostics.ProcessStartInfo($exe, $line)
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $p = [Diagnostics.Process]::Start($psi)
    $out = New-Object IO.MemoryStream
    $err = New-Object IO.MemoryStream
    $copyOut = $p.StandardOutput.BaseStream.CopyToAsync($out)
    $copyErr = $p.StandardError.BaseStream.CopyToAsync($err)
    $p.StandardInput.BaseStream.Write($stdin, 0, $stdin.Length)
    $p.StandardInput.Close()
    if (-not $p.WaitForExit(60000)) { $p.Kill(); throw "$exe timed out" }
    $copyOut.Wait(); $copyErr.Wait()
    [pscustomobject]@{ Out = $out.ToArray(); Err = $err.ToArray(); Code = $p.ExitCode }
}

function Invoke-Install { & $install @args 6>$null }
function Invoke-Restore { & $restore @args 6>$null }
function Get-Bytes([string]$path) { , [IO.File]::ReadAllBytes($path) }
function Get-Text([string]$path) { (Read-SettingsFile $path).Text }
function Read-Record { [IO.File]::ReadAllText($recordPath) | ConvertFrom-Json }
function ConvertTo-Canonical([string]$json) { ConvertFrom-Json $json | ConvertTo-Json -Compress -Depth 20 }
function Assert-NothingWritten([string]$path, [byte[]]$before) {
    Assert-True (Test-SameBytes (Get-Bytes $path) $before) 'settings.json unchanged'
    Assert-True (-not (Test-Path -LiteralPath $recordPath)) 'no install record'
    Assert-True (-not (Test-Path -LiteralPath $wrapPath)) 'no wrap config'
}

# --- fixtures ---------------------------------------------------------------------------------------
$claudeStyle = @'
{
  "model": "opus",
  "enabledPlugins": {
    "limit-band@my-mods": true
  },
  "theme": "dark",
  "description": "@U@ \u00e9 {braces} [brackets] \"statusLine\": {\"command\": \"x\"}"
}
'@
$nestedTabs = @'
{
	"hooks": {"statusLine": {"type": "command", "command": "not top-level"}},
	"list": [1, -2.5e3, true, false, null, {"statusLine": "nested"}, []],
	"empty": {}
}
'@
$withCommand = @'
{
  "model": "opus",
  "statusLine": {
    "type": "command",
    "command": "bash -c \"printf '%s' \\\"@U@\\\"\" C:\\\\tmp\\\\x \u00e9\/ok",
    "padding": 2
  },
  "theme": "dark"
}
'@
$lastMember = '{"model": "opus", "statusLine": {"command": "~/.claude/statusline.sh", "type": "command"}}'

function Test-RoundTrip([string]$name, [string]$text, [bool]$crlf, [bool]$bom, [string]$mode) {
    Test-Case "round trip ($mode): $name" {
        $path = New-SettingsFile $text $crlf $bom
        $original = Get-Bytes $path
        $originalText = Get-Text $path

        Invoke-Install -SettingsPath $path -TapPath $tap
        $record = Read-Record
        Assert-Equal $mode $record.mode 'install mode'
        $installedText = Get-Text $path
        Assert-Equal $bom (Read-SettingsFile $path).Bom 'BOM kept'
        $installed = ConvertFrom-Json $installedText
        Assert-Equal 'command' $installed.statusLine.type 'statusLine.type'
        Assert-Equal $tapCommand $installed.statusLine.command 'statusLine.command'
        $backup = @(Get-ChildItem -LiteralPath (Join-Path $dataDir 'backups'))
        Assert-True ($backup.Count -eq 1 -and $backup[0].Name -match '^settings\.json\.\d{8}-\d{6}\.bak$') "one dated backup, got: $($backup.Name)"
        Assert-True (Test-SameBytes (Get-Bytes $backup[0].FullName) $original) 'backup equals the original'
        if ($mode -eq 'insert') {
            $brace = $originalText.IndexOf('{')
            Assert-Equal $originalText.Insert($brace + 1, $record.inserted_text) $installedText 'only the block was inserted'
            $mixed = if ($crlf) { [regex]::IsMatch($installedText, "(?<!`r)`n") } else { $installedText.Contains("`r") }
            Assert-True (-not $mixed) 'the block uses the file''s newline style'
            Assert-True (-not (Test-Path -LiteralPath $wrapPath)) 'no wrap config for an inserted statusLine'
        } else {
            Assert-Equal $originalText $installedText.Replace("`"$tapCommand`"", $record.original_command_token) 'only the command string changed'
            $wrap = [IO.File]::ReadAllText($wrapPath) | ConvertFrom-Json
            Assert-Equal (ConvertFrom-Json $originalText).statusLine.command $wrap.wrap 'wrap config holds the original command'
            Assert-True (Test-Path -LiteralPath $wrap.shell -PathType Leaf) "wrap shell exists: $($wrap.shell)"
        }

        Invoke-Restore
        Assert-True (Test-SameBytes (Get-Bytes $path) $original) 'restored file is byte-identical to the original'
        Assert-True (-not (Test-Path -LiteralPath $recordPath)) 'install record removed'
        Assert-True (-not (Test-Path -LiteralPath $wrapPath)) 'wrap config removed'
    }
}

try {
    # --- install -> restore round trips must be byte-identical -------------------------------------
    Test-RoundTrip 'no statusLine, LF, no BOM' $claudeStyle $false $false 'insert'
    Test-RoundTrip 'no statusLine, CRLF, BOM' $claudeStyle $true $true 'insert'
    Test-RoundTrip 'no statusLine, tabs, nested statusLine keys' $nestedTabs $false $false 'insert'
    Test-RoundTrip 'empty object' '{}' $false $false 'insert'
    Test-RoundTrip 'minified' '{"model":"opus","theme":"dark"}' $false $true 'insert'
    Test-RoundTrip 'command with quotes, backslashes, unicode; LF, no BOM' $withCommand $false $false 'replace'
    Test-RoundTrip 'command with quotes, backslashes, unicode; CRLF, BOM' $withCommand $true $true 'replace'
    Test-RoundTrip 'statusLine as the last member' $lastMember $false $false 'replace'

    # --- install refuses and writes nothing ---------------------------------------------------------
    $refusals = [ordered]@{
        'trailing comma'          = @("{`n  `"a`": 1,`n}`n", 'Invalid JSON')
        'comment'                 = @("{`n  // note`n  `"a`": 1`n}", 'Invalid JSON')
        'top-level array'         = @('[{"a": 1}]', 'not a JSON object')
        'statusLine w/o command'  = @('{"statusLine": {"type": "command"}}', 'no single string "command"')
        'statusLine is the tap'   = @("{`"statusLine`": {`"type`": `"command`", `"command`": `"$tapCommand`"}}", 'already runs the tap')
        'duplicate statusLine'    = @('{"statusLine": {"command": "a"}, "statusLine": {"command": "b"}}', 'more than one')
    }
    foreach ($case in $refusals.GetEnumerator()) {
        Test-Case "install refuses: $($case.Key)" {
            $path = New-SettingsFile $case.Value[0]
            $before = Get-Bytes $path
            Assert-Throws { Invoke-Install -SettingsPath $path -TapPath $tap } $case.Value[1]
            Assert-NothingWritten $path $before
        }
    }

    Test-Case 'install refuses: settings.json is not UTF-8' {
        $path = New-SettingsFile '{}'
        [IO.File]::WriteAllBytes($path, [byte[]](0x7B, 0x22, 0xE9, 0x22, 0x3A, 0x31, 0x7D))
        $before = Get-Bytes $path
        Assert-Throws { Invoke-Install -SettingsPath $path -TapPath $tap } 'not valid UTF-8'
        Assert-NothingWritten $path $before
    }

    Test-Case 'install refuses: tap path with a space' {
        $spaced = Join-Path $root 'Program Files X\claudepetryk-tap.exe'
        [void](New-Item -ItemType File -Force -Path $spaced)
        $path = New-SettingsFile $claudeStyle
        $before = Get-Bytes $path
        Assert-Throws { Invoke-Install -SettingsPath $path -TapPath $spaced } 'spaces or shell metacharacters'
        Assert-NothingWritten $path $before
    }

    Test-Case 'install refuses: already installed' {
        $path = New-SettingsFile $claudeStyle
        Invoke-Install -SettingsPath $path -TapPath $tap
        $installed = Get-Bytes $path
        Assert-Throws { Invoke-Install -SettingsPath $path -TapPath $tap } 'Already installed'
        Assert-True (Test-SameBytes (Get-Bytes $path) $installed) 'settings.json unchanged by the second install'
    }

    Test-Case 'install refuses: leftover wrap config' {
        $path = New-SettingsFile $withCommand
        $before = Get-Bytes $path
        [void](New-Item -ItemType Directory -Force -Path $dataDir)
        Write-Utf8File $wrapPath '{"wrap":"old","shell":"C:/x/bash.exe"}'
        Assert-Throws { Invoke-Install -SettingsPath $path -TapPath $tap } 'without an install record'
        Assert-True (Test-SameBytes (Get-Bytes $path) $before) 'settings.json unchanged'
    }

    # --- dry runs write nothing ---------------------------------------------------------------------
    Test-Case 'install -DryRun and -WhatIf write nothing' {
        $path = New-SettingsFile $withCommand
        $before = Get-Bytes $path
        Invoke-Install -SettingsPath $path -TapPath $tap -DryRun
        Invoke-Install -SettingsPath $path -TapPath $tap -WhatIf
        Assert-NothingWritten $path $before
        Assert-True (-not (Test-Path -LiteralPath $dataDir)) 'no data folder (no backup either)'
    }

    Test-Case 'restore -DryRun and -WhatIf write nothing' {
        $path = New-SettingsFile $claudeStyle
        $original = Get-Bytes $path
        Invoke-Install -SettingsPath $path -TapPath $tap
        $installed = Get-Bytes $path
        Invoke-Restore -DryRun
        Invoke-Restore -WhatIf
        Assert-True (Test-SameBytes (Get-Bytes $path) $installed) 'settings.json unchanged by the dry runs'
        Assert-True (Test-Path -LiteralPath $recordPath) 'record kept'
        Assert-Equal 1 @(Get-ChildItem -LiteralPath (Join-Path $dataDir 'backups')).Count 'no extra backup'
        Invoke-Restore
        Assert-True (Test-SameBytes (Get-Bytes $path) $original) 'real restore still works'
    }

    Test-Case 'restore without a record does nothing' {
        Invoke-Restore
        Assert-True (-not (Test-Path -LiteralPath $dataDir)) 'nothing created'
    }

    # --- restore refuses a statusLine changed by someone else ---------------------------------------
    $tampering = [ordered]@{
        'inserted command changed' = @($claudeStyle, { param($t) $t.Replace("`"$tapCommand`"", '"echo mine"') })
        'padding added to block'   = @($claudeStyle, { param($t) $t.Replace("`"$tapCommand`"}", "`"$tapCommand`", `"padding`": 1}") })
        'inserted type changed'    = @($claudeStyle, { param($t) $t.Replace('"statusLine": {"type": "command"', '"statusLine": {"type": "static"') })
        'replaced command changed' = @($withCommand, { param($t) $t.Replace("`"$tapCommand`"", '"echo mine"') })
    }
    foreach ($case in $tampering.GetEnumerator()) {
        Test-Case "restore refuses: $($case.Key)" {
            $path = New-SettingsFile $case.Value[0]
            Invoke-Install -SettingsPath $path -TapPath $tap
            $settings = Read-SettingsFile $path
            $tampered = & $case.Value[1] $settings.Text
            Assert-True ($tampered -cne $settings.Text) 'the fixture was tampered with'
            [IO.File]::WriteAllBytes($path, (ConvertTo-SettingsBytes $tampered $settings.Bom))
            $before = Get-Bytes $path
            Assert-Throws { Invoke-Restore } 'was changed since the install'
            Assert-True (Test-SameBytes (Get-Bytes $path) $before) 'settings.json untouched'
            Assert-True (Test-Path -LiteralPath $recordPath) 'record kept for a later retry'
        }
    }

    # --- restore after Claude Code rewrote (reformatted) settings.json -------------------------------
    foreach ($case in @(@('insert', $claudeStyle), @('replace', $withCommand), @('insert', '{}'))) {
        Test-Case "restore after a reformat ($($case[0])): $($case[1].Substring(0, [Math]::Min(12, $case[1].Length)).Trim())..." {
            $path = New-SettingsFile $case[1]
            $originalText = Get-Text $path
            Invoke-Install -SettingsPath $path -TapPath $tap
            # Same data, different whitespace: what a JSON.stringify(settings, null, 2) rewrite would do.
            Write-Utf8File $path (ConvertFrom-Json (Get-Text $path) | ConvertTo-Json -Depth 20)
            Invoke-Restore
            $restoredText = Get-Text $path
            Assert-Equal (ConvertTo-Canonical $originalText) (ConvertTo-Canonical $restoredText) 'same data as before the install'
            Assert-True (-not (Test-Path -LiteralPath $recordPath)) 'install record removed'
        }
    }

    # --- a failed write is rolled back only over our own bytes, atomically ----------------------------
    Test-Case 'undo touches settings.json only while it holds our write' {
        $path = New-SettingsFile '{"a": 1}'
        $original = Get-Bytes $path
        $written = ConvertTo-SettingsBytes '{"a": 2}' $false
        [IO.File]::WriteAllBytes($path, $written)
        Undo-SettingsWrite $path $written $original 'the-backup' 3>$null
        Assert-True (Test-SameBytes (Get-Bytes $path) $original) 'our write was undone'

        [IO.File]::SetLastWriteTimeUtc($path, $old)
        Undo-SettingsWrite $path $written $original 'the-backup' 3>$null # the write never happened
        Assert-Equal $old ([IO.File]::GetLastWriteTimeUtc($path)) 'the original was not rewritten'

        $theirs = ConvertTo-SettingsBytes '{"a": 3}' $false
        [IO.File]::WriteAllBytes($path, $theirs)
        $warnings = Undo-SettingsWrite $path $written $original 'the-backup' 3>&1
        Assert-True (Test-SameBytes (Get-Bytes $path) $theirs) 'someone else''s edit is kept'
        Assert-True ("$warnings" -like '*not touching it*the-backup*') "the warning names the backup: $warnings"
    }

    foreach ($case in @(@('insert', $claudeStyle), @('replace', $withCommand))) {
        Test-Case "install fails cleanly when settings.json cannot be replaced ($($case[0]))" {
            $path = New-SettingsFile $case[1]
            $before = Get-Bytes $path
            [void](New-Item -ItemType Directory -Path "$path.claudepetryk.tmp") # the temp file cannot be created
            [IO.File]::SetLastWriteTimeUtc($path, $old)
            Assert-Throws { Invoke-Install -SettingsPath $path -TapPath $tap } 'claudepetryk.tmp'
            Assert-NothingWritten $path $before
            Assert-Equal $old ([IO.File]::GetLastWriteTimeUtc($path)) 'settings.json was not rewritten'
        }
    }

    Test-Case 'restore fails cleanly when settings.json cannot be replaced' {
        $path = New-SettingsFile $withCommand
        $original = Get-Bytes $path
        Invoke-Install -SettingsPath $path -TapPath $tap
        $installed = Get-Bytes $path
        [void](New-Item -ItemType Directory -Path "$path.claudepetryk.tmp")
        [IO.File]::SetLastWriteTimeUtc($path, $old)
        Assert-Throws { Invoke-Restore } 'claudepetryk.tmp'
        Assert-True (Test-SameBytes (Get-Bytes $path) $installed) 'settings.json unchanged'
        Assert-Equal $old ([IO.File]::GetLastWriteTimeUtc($path)) 'settings.json was not rewritten'
        Assert-True (Test-Path -LiteralPath $recordPath) 'record kept for a later retry'
        Remove-Scratch "$path.claudepetryk.tmp"
        Invoke-Restore
        Assert-True (Test-SameBytes (Get-Bytes $path) $original) 'the retry restores byte for byte'
    }

    Test-Case 'scratch deletes are confined to the scratch folder' {
        # Paths that do not exist: even a broken guard deletes nothing here.
        Assert-Throws { Remove-Scratch (Join-Path (Split-Path $root) 'no-such-folder') } 'refusing to delete'
        Assert-Throws { Remove-Scratch "$root-no-such-sibling" } 'refusing to delete' # shares the prefix
    }

    # --- end to end with the published tap: the wrap config written here must drive the real exe -----
    $realTap = Join-Path (Split-Path $scriptsDir) 'artifacts\tap\claudepetryk-tap.exe'
    $bash = Join-Path $env:ProgramFiles 'Git\bin\bash.exe'
    if ((Test-Path -LiteralPath $realTap) -and (Test-Path -LiteralPath $bash)) {
        Test-Case 'end to end: tap runs the original command byte for byte (bash -c, as Claude Code)' {
            # ' < > & and non-ASCII come out of ConvertTo-Json as \u escapes; the tap must decode them.
            $original = "cat >/dev/null; printf '<%s> & %s %s\r\n' `"it's`" `"`$((6*7))`" '$U'; echo err >&2; exit 3"
            $json = ConvertTo-Json -Compress ([ordered]@{ statusLine = [ordered]@{ type = 'command'; command = $original } })
            $path = New-SettingsFile $json
            $before = Get-Bytes $path
            Invoke-Install -SettingsPath $path -TapPath $realTap
            $tapCmd = (ConvertFrom-Json (Get-Text $path)).statusLine.command
            $stdin = [Text.Encoding]::UTF8.GetBytes('{"session_id":"x","rate_limits":{"five_hour":{"used_percentage":1,"resets_at":1765000000}}}')
            $direct = Invoke-Captured $bash @('-c', $original) $stdin
            $tapped = Invoke-Captured $bash @('-c', $tapCmd) $stdin
            Assert-Equal 3 $direct.Code 'direct exit code'
            Assert-Equal $direct.Code $tapped.Code 'exit code'
            Assert-True ([Text.Encoding]::UTF8.GetString($direct.Out).Contains("42 $U")) 'direct output is the expected text'
            Assert-True (Test-SameBytes $direct.Out $tapped.Out) 'stdout byte for byte'
            Assert-True (Test-SameBytes $direct.Err $tapped.Err) 'stderr byte for byte'
            Assert-True (Test-Path -LiteralPath (Join-Path $dataDir 'statusline_rate_limits.json')) 'rate_limits cached'
            Invoke-Restore
            Assert-True (Test-SameBytes (Get-Bytes $path) $before) 'restored byte for byte'
        }
    } else {
        Write-Host "SKIP  end to end: needs $realTap (publish it) and $bash"
    }

    # --- unit tests of the shared scanner ------------------------------------------------------------
    Test-Case 'scanner accepts valid JSON' {
        foreach ($t in '{}', ' {"a":1} ', '{"a":[]}', "{`"a`":{`"b`":[1,2.5,-3e-2,0,true,false,null,`"\u00e9\n\\\/`"]}}", '{"":1,"a":{"":[{}]}}') {
            Assert-True (Test-JsonDocument $t) "valid: $t"
        }
    }
    Test-Case 'scanner rejects invalid JSON' {
        foreach ($t in '', '{', '{"a":1,}', '{"a":01}', "{'a':1}", '{"a":1} x', '{"a":"\x"}', "{`"a`":`"raw`nnewline`"}", '{"a":1}}',
                '{a:1}', '[1]', '{"a":.5}', '{"a":1.}', '{"a":+1}', '{"a" 1}', '{"a":tru}', '{"a":NaN}', '{"a":[1,]}', '{"a":"\u12"}') {
            Assert-True (-not (Test-JsonDocument $t)) "invalid: $t"
        }
    }
    Test-Case 'string tokens decode like JSON.parse' {
        $decoded = ConvertFrom-JsonStringToken '"\"q\" \\ \/ \b\f\n\r\t \u0041\u00e9 \ud83d\udc07 Z"'
        Assert-Equal ("`"q`" \ / `b`f`n`r`t A" + [regex]::Unescape('\u00e9 \ud83d\udc07') + ' Z') $decoded 'decoded string'
    }
    Test-Case 'member removal keeps valid JSON in every position' {
        $cases = [ordered]@{
            '{"statusLine": 1, "a": 2}'          = '{"a": 2}'
            '{"a": 1, "statusLine": 2, "b": 3}'  = '{"a": 1, "b": 3}'
            "{`"a`": 1,`n `"statusLine`": 2`n}"  = "{`"a`": 1`n}"
            '{ "statusLine": 2 }'                = '{  }'
        }
        foreach ($c in $cases.GetEnumerator()) {
            $settings = [pscustomobject]@{ Text = $c.Key; Root = (Read-JsonDocument $c.Key) }
            Assert-Equal $c.Value (Remove-JsonMember $settings 'statusLine') "remove from $($c.Key)"
        }
    }
} finally {
    $env:LOCALAPPDATA = $realLocalAppData
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue # inside the project by construction
}

$realHashAfter = if (Test-Path -LiteralPath $realSettings) { (Get-FileHash -LiteralPath $realSettings).Hash }
if ($realHashAfter -ne $realHashBefore) { $script:failed++; Write-Host "FAIL  the real $realSettings changed during the run!" -ForegroundColor Red }
else { $script:passed++; Write-Host "PASS  the real $realSettings was not modified" }

Write-Host ''
Write-Host "passed: $($script:passed), failed: $($script:failed)"
exit [int]($script:failed -gt 0)
