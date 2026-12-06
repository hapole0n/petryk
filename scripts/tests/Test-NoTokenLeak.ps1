# Token-leak check. Loads the Claude Code OAuth access token into memory (read-only; the refresh token is not
# used: the app never reads it) and searches every file under the project folder (artifacts, logs and bin/obj
# included) and under %LOCALAPPDATA%\ClaudePetryk (logs, cache, state, ...), the app's crash dumps
# (%LOCALAPPDATA%\CrashDumps\ClaudePetryk*.dmp: Windows Error Reporting writes them when the machine has LocalDumps on),
# plus every git object of each repository found there, decompressed by git cat-file (a token committed and later
# deleted is found too).
# Needles, as UTF-8 and as UTF-16LE bytes: the whole token; 32 characters of its random body after the
# 13-character "sk-ant-oat01-" prefix (any copy without the prefix has them); its last 24 characters (a
# masked copy such as "sk-ant-oat01-...<tail>" has them).
# Prints only the paths of matching (or unreadable) files and a final PASS/FAIL line, never a token.
# A self-test with a synthetic token under artifacts\test-tmp runs first; the real token never touches the disk.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File scripts\tests\Test-NoTokenLeak.ps1
# Exit codes: 0 PASS, 1 FAIL (match, unreadable file or self-test failure), 2 credentials not readable.
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path (Split-Path $PSScriptRoot)
$dumps = @(Get-ChildItem -LiteralPath (Join-Path $env:LOCALAPPDATA 'CrashDumps') -Filter 'ClaudePetryk*.dmp' -File -ErrorAction SilentlyContinue | ForEach-Object FullName)
$roots = @($projectRoot, (Join-Path $env:LOCALAPPDATA 'ClaudePetryk')) + $dumps # a root may be a single file
$latin1 = [Text.Encoding]::GetEncoding(28591) # maps byte n to char n, so byte patterns can be found with string search
$git = Get-Command git.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1

# Each part of the token as the bytes of its UTF-8 and UTF-16LE encodings, held as Latin-1 strings.
function New-Needles([string]$token) {
    $parts = [ordered]@{ 'whole token' = $token; 'body' = $token.Substring(13, 32); 'tail' = $token.Substring($token.Length - 24) }
    foreach ($part in $parts.Keys) {
        foreach ($enc in @([Text.Encoding]::UTF8, [Text.Encoding]::Unicode)) {
            $encName = if ($enc -eq [Text.Encoding]::UTF8) { 'UTF-8' } else { 'UTF-16LE' }
            [pscustomobject]@{ Pattern = $latin1.GetString($enc.GetBytes($parts[$part])); Label = "$part ($encName)" }
        }
    }
}

# Sorted labels of the needles found in the stream. Reads in chunks that overlap by the longest needle - 1.
function Find-Needles([IO.Stream]$stream, [long]$length, [object[]]$needles, [int]$chunk) {
    $found = New-Object 'Collections.Generic.SortedSet[string]' ([StringComparer]::Ordinal)
    $overlap = 0
    foreach ($nd in $needles) { $overlap = [Math]::Max($overlap, $nd.Pattern.Length - 1) }
    $size = [int][Math]::Min([long]$chunk, [Math]::Max($length, 1L))
    $buf = New-Object byte[] ($size + $overlap)
    $carry = 0
    while (($n = $stream.Read($buf, $carry, $size)) -gt 0) {
        $len = $carry + $n
        $text = $latin1.GetString($buf, 0, $len)
        foreach ($nd in $needles) {
            if (-not $found.Contains($nd.Label) -and $text.IndexOf($nd.Pattern, [StringComparison]::Ordinal) -ge 0) { [void]$found.Add($nd.Label) }
        }
        $carry = [Math]::Min($overlap, $len)
        [Array]::Copy($buf, $len - $carry, $buf, 0, $carry)
    }
    , @($found)
}

# Starts git with stdout redirected for the caller; stderr is drained (never printed) so git cannot block on it.
function Start-Git([string]$repo, [string]$arguments) {
    $psi = New-Object Diagnostics.ProcessStartInfo($git.Source, "-C `"$repo`" $arguments")
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $p = [Diagnostics.Process]::Start($psi)
    [void]$p.StandardError.ReadToEndAsync()
    $p
}

function Invoke-Scan([string[]]$scanRoots, [string]$token, [int]$chunk) {
    $needles = @(New-Needles $token)
    $result = [pscustomobject]@{ Matches = @(); Unreadable = @(); Warnings = @(); Files = 0; Bytes = 0L }
    $repos = @()
    $stack = New-Object 'Collections.Generic.Stack[IO.DirectoryInfo]'
    $rootFiles = @()
    foreach ($r in $scanRoots) {
        if (Test-Path -LiteralPath $r -PathType Container) { $stack.Push((New-Object IO.DirectoryInfo $r)) }
        elseif (Test-Path -LiteralPath $r -PathType Leaf) { $rootFiles += New-Object IO.FileInfo $r }
    }
    $first = $true
    while ($first -or $stack.Count) {
        if ($first) { $first = $false; $entries = $rootFiles } # the single-file roots, as if a folder held them
        else {
            $dir = $stack.Pop()
            try { $entries = $dir.GetFileSystemInfos() } catch { $result.Unreadable += $dir.FullName; continue }
        }
        foreach ($e in $entries) {
            if ($e -is [IO.DirectoryInfo]) {
                # Reparse points (junctions, symlinks) are not followed: no loops, no scanning outside the roots.
                if ($e.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
                # zlib-compressed: git decompresses them below.
                if ($e.Name -eq 'objects' -and $dir.Name -eq '.git') { $repos += $dir.Parent.FullName; continue }
                $stack.Push($e)
                continue
            }
            try {
                $fs = [IO.FileStream]::new($e.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]'ReadWrite, Delete', 65536, [IO.FileOptions]::SequentialScan)
                try { $hits = Find-Needles $fs $e.Length $needles $chunk } finally { $fs.Dispose() }
                $result.Files++
                $result.Bytes += $e.Length
                if ($hits.Count) { $result.Matches += [pscustomobject]@{ Path = $e.FullName; What = $hits -join '; ' } }
            } catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {
                # Deleted while scanning.
            } catch {
                $result.Unreadable += $e.FullName
            }
        }
    }
    foreach ($repo in $repos) {
        $objects = Join-Path $repo '.git\objects'
        if (-not $git) { $result.Warnings += "git not found: $objects not scanned"; continue }
        try {
            # Every object, loose or packed, reachable or not, with deltas resolved.
            $p = Start-Git $repo 'cat-file --batch-all-objects --batch --unordered'
            try {
                $hits = Find-Needles $p.StandardOutput.BaseStream ([long]::MaxValue) $needles $chunk
                $p.WaitForExit()
                if ($p.ExitCode -ne 0) { throw "git cat-file exited with $($p.ExitCode)" }
            } finally { $p.Dispose() }
            if ($hits.Count) { $result.Matches += [pscustomobject]@{ Path = "$objects (git objects)"; What = $hits -join '; ' } }
        } catch {
            $result.Unreadable += "$objects ($($_.Exception.Message))"
        }
    }
    $result
}

function Invoke-SelfTest {
    $dir = Join-Path $projectRoot ('artifacts\test-tmp\leak-selftest-' + [guid]::NewGuid().ToString('N'))
    [void](New-Item -ItemType Directory -Path $dir)
    try {
        $fake = 'sk-ant-oat01-' + [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
        $chars = $fake.ToCharArray()
        $chars[20] = '#'; $chars[$fake.Length - 5] = '#' # one change inside the body, one inside the tail
        $nearMiss = -join $chars
        $pad = 'x' * 50 # with a 64-byte chunk the needles below straddle a chunk boundary
        $utf8 = New-Object Text.UTF8Encoding $false
        [IO.File]::WriteAllText("$dir\clean.txt", "$pad $nearMiss end", $utf8)
        [IO.File]::WriteAllText("$dir\whole-utf8.txt", "$pad$fake end", $utf8)
        [void](New-Item -ItemType Directory -Path "$dir\sub")
        [IO.File]::WriteAllText("$dir\sub\body-utf16.txt", "$pad$($fake.Substring(13))zz", [Text.Encoding]::Unicode)
        [IO.File]::WriteAllText("$dir\sub\masked-tail.txt", "$pad sk-ant-oat01-...$($fake.Substring($fake.Length - 24))", $utf8)
        if ($git) {
            # Committed, then deleted from the working tree: only the object store still has it.
            $repo = "$dir\repo"
            [void](New-Item -ItemType Directory -Path $repo)
            [IO.File]::WriteAllText("$repo\committed.txt", $fake, $utf8)
            $commit = '-c user.name=selftest -c user.email=selftest@invalid -c commit.gpgsign=false -c core.hooksPath=no-hooks commit -q --no-verify -m selftest'
            foreach ($arguments in 'init -q', 'add committed.txt', $commit) {
                $p = Start-Git $repo $arguments
                [void]$p.StandardOutput.ReadToEnd()
                $p.WaitForExit()
                if ($p.ExitCode -ne 0) { throw "self-test: git failed ($arguments)" }
            }
            Remove-Item -LiteralPath "$repo\committed.txt"
        }
        $r = Invoke-Scan @("$dir\sub\body-utf16.txt", $dir) $fake 64 # a file root (scanned twice here) and a folder
        $got = ($r.Matches | Sort-Object Path | ForEach-Object { (Split-Path -Leaf $_.Path) + ': ' + $_.What }) -join ' | '
        $want = @(
            if ($git) { 'objects (git objects): body (UTF-8); tail (UTF-8); whole token (UTF-8)' }
            'body-utf16.txt: body (UTF-16LE); tail (UTF-16LE)'
            'masked-tail.txt: tail (UTF-8)'
            'whole-utf8.txt: body (UTF-8); tail (UTF-8); whole token (UTF-8)'
        ) -join ' | '
        $want = $want -replace 'body-utf16.txt: body \(UTF-16LE\); tail \(UTF-16LE\)', '$0 | $0'
        if ($got -ne $want -or $r.Files -lt 5 -or $r.Unreadable.Count) { throw "self-test: got '$got', files $($r.Files), unreadable $($r.Unreadable -join ', ')" }
    } finally {
        Remove-Item -LiteralPath $dir -Recurse -Force # inside the project; -Force also takes git's read-only objects
    }
}

try { Invoke-SelfTest } catch { Write-Host "FAIL: scanner $($_.Exception.Message)"; exit 1 }

$credPath = Join-Path $env:USERPROFILE '.claude\.credentials.json'
try {
    # Read-only open that never blocks Claude Code from rewriting or replacing the file.
    $fs = [IO.FileStream]::new($credPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]'ReadWrite, Delete')
    try { $token = [string]((New-Object IO.StreamReader $fs).ReadToEnd() | ConvertFrom-Json).claudeAiOauth.accessToken } finally { $fs.Dispose() }
} catch {
    # No exception text: ConvertFrom-Json error messages quote the input, which holds the tokens.
    Write-Host "FAIL: could not read the access token from $credPath"
    exit 2
}
if ($token.Length -lt 45) { Write-Host "FAIL: no access token of the expected length in $credPath"; exit 2 } # prefix + body needle

$sw = [Diagnostics.Stopwatch]::StartNew()
$r = Invoke-Scan $roots $token 4MB
$token = $null
foreach ($m in $r.Matches) { Write-Host "MATCH       $($m.Path)  [$($m.What)]" }
foreach ($u in $r.Unreadable) { Write-Host "UNREADABLE  $u" }
foreach ($w in $r.Warnings) { Write-Host "WARN        $w" }
$summary = "$($r.Files) files, $([Math]::Round($r.Bytes / 1MB)) MB, $([Math]::Round($sw.Elapsed.TotalSeconds, 1)) s; roots: $($roots -join ', ')"
if ($r.Matches.Count -or $r.Unreadable.Count) {
    Write-Host "FAIL: $($r.Matches.Count) place(s) contain a part of the token, $($r.Unreadable.Count) unreadable ($summary)"
    exit 1
}
Write-Host "PASS: no part of the token found ($summary)"
exit 0
