# Shared by install-statusline-tap.ps1 and restore-statusline.ps1 (Windows PowerShell 5.1+). Dot-source it.
# settings.json is edited as text: a strict JSON scanner (RFC 8259, like Claude Code's JSON.parse) finds
# exact positions, so every byte outside the spliced range stays as it was (BOM, newlines, indentation,
# key order, escapes).

$script:Utf8Strict = New-Object Text.UTF8Encoding($false, $true)
$script:JsonToken = [regex]'\G(?:"(?:[^"\\\x00-\x1F]|\\(?:["\\/bfnrt]|u[0-9A-Fa-f]{4}))*"|-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?|true|false|null)'
$script:JsonSpace = [regex]'\G[ \t\r\n]*'

function Get-ClaudePetrykDataDir { Join-Path $env:LOCALAPPDATA 'ClaudePetryk' }

function Skip-JsonSpace { $script:jPos += $script:JsonSpace.Match($script:jText, $script:jPos).Length }

# Returns { Kind = object|array|string|literal; Start; End (exclusive); Items | Text }.
# Object items are { Key (decoded); KeyStart; Value }.
function Read-JsonValue {
    Skip-JsonSpace
    $start = $script:jPos
    if ($start -ge $script:jText.Length) { throw 'Invalid JSON: unexpected end of text.' }
    $c = $script:jText[$start]
    if ($c -eq '{' -or $c -eq '[') {
        $isObject = $c -eq '{'
        $close = if ($isObject) { '}' } else { ']' }
        $items = New-Object Collections.ArrayList
        $script:jPos++
        Skip-JsonSpace
        if ($script:jPos -lt $script:jText.Length -and $script:jText[$script:jPos] -eq $close) {
            $script:jPos++
        } else {
            while ($true) {
                if ($isObject) {
                    Skip-JsonSpace
                    $keyStart = $script:jPos
                    $key = $script:JsonToken.Match($script:jText, $keyStart)
                    if (-not $key.Success -or $script:jText[$keyStart] -ne '"') { throw "Invalid JSON: expected a property name at offset $keyStart." }
                    $script:jPos += $key.Length
                    Skip-JsonSpace
                    if ($script:jPos -ge $script:jText.Length -or $script:jText[$script:jPos] -ne ':') { throw "Invalid JSON: expected ':' at offset $($script:jPos)." }
                    $script:jPos++
                    $value = Read-JsonValue
                    [void]$items.Add([pscustomobject]@{ Key = (ConvertFrom-JsonStringToken $key.Value); KeyStart = $keyStart; Value = $value })
                } else {
                    [void]$items.Add((Read-JsonValue))
                }
                Skip-JsonSpace
                if ($script:jPos -ge $script:jText.Length) { throw 'Invalid JSON: unexpected end of text.' }
                $next = $script:jText[$script:jPos]
                $script:jPos++
                if ($next -eq ',') { continue }
                if ($next -eq $close) { break }
                throw "Invalid JSON: expected ',' or '$close' at offset $($script:jPos - 1)."
            }
        }
        $kind = if ($isObject) { 'object' } else { 'array' }
        return [pscustomobject]@{ Kind = $kind; Start = $start; End = $script:jPos; Items = $items }
    }
    $token = $script:JsonToken.Match($script:jText, $start)
    if (-not $token.Success) { throw "Invalid JSON: unexpected character at offset $start." }
    $script:jPos += $token.Length
    $kind = if ($c -eq '"') { 'string' } else { 'literal' }
    [pscustomobject]@{ Kind = $kind; Start = $start; End = $script:jPos; Text = $token.Value }
}

# Parses a whole document; the top level must be an object (settings.json).
function Read-JsonDocument([string]$text) {
    $script:jText = $text
    $script:jPos = 0
    $root = Read-JsonValue
    Skip-JsonSpace
    if ($script:jPos -ne $text.Length) { throw "Invalid JSON: unexpected text at offset $($script:jPos)." }
    if ($root.Kind -ne 'object') { throw 'Invalid settings: the top level is not a JSON object.' }
    $root
}

function Test-JsonDocument([string]$text) {
    try { [void](Read-JsonDocument $text); $true } catch { $false }
}

function ConvertFrom-JsonStringToken([string]$token) {
    $escapes = @{ 'b' = "`b"; 'f' = "`f"; 'n' = "`n"; 'r' = "`r"; 't' = "`t"; '"' = '"'; '\' = '\'; '/' = '/' }
    [regex]::Replace($token.Substring(1, $token.Length - 2), '\\(?:u([0-9A-Fa-f]{4})|(.))', {
        param($m)
        if ($m.Groups[1].Success) { [string][char][Convert]::ToInt32($m.Groups[1].Value, 16) } else { $escapes[$m.Groups[2].Value] }
    })
}

# Members of a scanned object with this exact (case-sensitive) key; none for non-objects.
function Get-JsonMember($node, [string]$name) {
    if ($node.Kind -eq 'object') { $node.Items | Where-Object { $_.Key -ceq $name } }
}

# The decoded value of a single string member, else $null.
function Get-JsonString($node, [string]$name) {
    $m = @(Get-JsonMember $node $name)
    if ($m.Count -eq 1 -and $m[0].Value.Kind -eq 'string') { ConvertFrom-JsonStringToken $m[0].Value.Text }
}

# Removes a top-level member together with one adjoining comma; returns the new text.
function Remove-JsonMember($settings, [string]$name) {
    $items = $settings.Root.Items
    $k = 0
    while ($items[$k].Key -cne $name) { $k++; if ($k -ge $items.Count) { throw "No top-level '$name' member." } }
    $m = $items[$k]
    if ($k + 1 -lt $items.Count) { return $settings.Text.Remove($m.KeyStart, $items[$k + 1].KeyStart - $m.KeyStart) }
    if ($k -gt 0) { $prevEnd = $items[$k - 1].Value.End; return $settings.Text.Remove($prevEnd, $m.Value.End - $prevEnd) }
    $settings.Text.Remove($m.KeyStart, $m.Value.End - $m.KeyStart)
}

# Reads settings.json: original bytes, BOM flag, text without BOM and the scanned top-level object.
function Read-SettingsFile([string]$path) {
    $bytes = [IO.File]::ReadAllBytes($path)
    $bom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
    $skip = if ($bom) { 3 } else { 0 }
    try { $text = $script:Utf8Strict.GetString($bytes, $skip, $bytes.Length - $skip) }
    catch { throw "$path is not valid UTF-8; not touching it." }
    [pscustomobject]@{ Path = $path; Bytes = $bytes; Bom = $bom; Text = $text; Root = (Read-JsonDocument $text) }
}

function ConvertTo-SettingsBytes([string]$text, [bool]$bom) {
    [byte[]]$body = $script:Utf8Strict.GetBytes($text)
    if ($bom) { [byte[]]$body = [byte[]](0xEF, 0xBB, 0xBF) + $body }
    , $body
}

function Test-SameBytes([byte[]]$a, [byte[]]$b) { [Convert]::ToBase64String($a) -ceq [Convert]::ToBase64String($b) }

function Assert-SettingsUnchanged($settings) {
    if (-not (Test-SameBytes ([IO.File]::ReadAllBytes($settings.Path)) $settings.Bytes)) {
        throw "$($settings.Path) changed while this script was running; nothing was written. Run it again."
    }
}

# Copies the bytes to %LOCALAPPDATA%\ClaudePetryk\backups\settings.json.<yyyyMMdd-HHmmss>.bak; never overwrites one.
function New-SettingsBackup([byte[]]$bytes) {
    $dir = Join-Path (Get-ClaudePetrykDataDir) 'backups'
    [void](New-Item -ItemType Directory -Force -Path $dir)
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $path = Join-Path $dir "settings.json.$stamp.bak"
    for ($n = 2; Test-Path -LiteralPath $path; $n++) { $path = Join-Path $dir "settings.json.$stamp-$n.bak" }
    $file = New-Object IO.FileStream($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
    try { $file.Write($bytes, 0, $bytes.Length) } finally { $file.Dispose() }
    $path
}

# Temp file in the same folder + File.Replace, so readers see the old or the new file, never a mix.
# On failure the caller calls Undo-SettingsWrite.
function Write-SettingsAtomic([string]$path, [byte[]]$bytes) {
    $tmp = "$path.claudepetryk.tmp"
    [IO.File]::WriteAllBytes($tmp, $bytes)
    try { [IO.File]::Replace($tmp, $path, [NullString]::Value) }
    finally { if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Force } }
    if (-not (Test-SameBytes ([IO.File]::ReadAllBytes($path)) $bytes)) { throw "$path does not read back as written." }
}

# Rollback after a failure: puts $original back (atomically) only over our own $written bytes. If the file
# still holds $original the write never happened; anything else is someone else's edit and stays.
# Never throws, so the caller's original error is the one reported.
function Undo-SettingsWrite([string]$path, [byte[]]$written, [byte[]]$original, [string]$backup) {
    try {
        $current = [IO.File]::ReadAllBytes($path)
        if (Test-SameBytes $current $original) { return }
        if (Test-SameBytes $current $written) {
            Write-SettingsAtomic $path $original
            Write-Warning "$path was put back as it was."
            return
        }
        Write-Warning "$path was changed by someone else meanwhile; not touching it."
    } catch {
        Write-Warning "Could not put $path back: $($_.Exception.Message)"
    }
    Write-Warning "The copy from before this script ran: $backup"
}

function Write-Utf8File([string]$path, [string]$text) { [IO.File]::WriteAllText($path, $text, $script:Utf8Strict) }

# The shell Claude Code runs statusLine commands with on Windows: Git Bash when installed
# (CLAUDE_CODE_GIT_BASH_PATH, or bin\bash.exe next to git.exe), otherwise Windows PowerShell.
function Find-StatuslineShell {
    if ($env:CLAUDE_CODE_GIT_BASH_PATH -and (Test-Path -LiteralPath $env:CLAUDE_CODE_GIT_BASH_PATH -PathType Leaf)) {
        return (Resolve-Path -LiteralPath $env:CLAUDE_CODE_GIT_BASH_PATH).ProviderPath
    }
    $candidates = @()
    foreach ($git in @(Get-Command git.exe -CommandType Application -ErrorAction SilentlyContinue)) {
        $dir = Split-Path $git.Source
        for ($i = 0; $i -lt 3 -and $dir; $i++) { $dir = Split-Path $dir; if ($dir) { $candidates += Join-Path $dir 'bin\bash.exe' } }
    }
    $candidates += Join-Path $env:ProgramFiles 'Git\bin\bash.exe'
    foreach ($c in $candidates) { if (Test-Path -LiteralPath $c -PathType Leaf) { return $c } }
    Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
}
