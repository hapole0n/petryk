<#
.SYNOPSIS
Points Claude Code's statusLine at claudepetryk-tap.exe.

.DESCRIPTION
Backs up settings.json to %LOCALAPPDATA%\ClaudePetryk\backups\settings.json.<yyyyMMdd-HHmmss>.bak, then
edits it as text so every other byte stays the same:
- no statusLine key: inserts "statusLine": {"type": "command", "command": "<tap>"} right after the
  top-level '{';
- statusLine with a command: replaces only that command string, and saves the original command plus the
  shell Claude Code runs it with to %LOCALAPPDATA%\ClaudePetryk\statusline_tap.json, so the tap runs it
  and passes its output through unchanged.
The result is validated; on any failure the original bytes are put back atomically, but only if
settings.json still holds what this script wrote. What was done is recorded in
%LOCALAPPDATA%\ClaudePetryk\statusline_install.json for restore-statusline.ps1.

.EXAMPLE
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\install-statusline-tap.ps1 -TapPath "$env:LOCALAPPDATA\Programs\ClaudePetryk\claudepetryk-tap.exe" -DryRun
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$SettingsPath = (Join-Path $env:USERPROFILE '.claude\settings.json'),
    [Parameter(Mandatory = $true)][string]$TapPath,
    # Same as -WhatIf: show the planned change, write nothing.
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
if ($DryRun) { $WhatIfPreference = $true }
. (Join-Path $PSScriptRoot 'statusline-common.ps1')

$tapCommand = (Resolve-Path -LiteralPath $TapPath).ProviderPath.Replace('\', '/')
# Claude Code runs the command through bash -c (or PowerShell): no spaces or shell metacharacters.
if ($tapCommand -notmatch '^[A-Za-z]:/[\w./-]+$') { throw "The tap path must not contain spaces or shell metacharacters: $tapCommand" }

$dataDir = Get-ClaudePetrykDataDir
$recordPath = Join-Path $dataDir 'statusline_install.json'
$wrapPath = Join-Path $dataDir 'statusline_tap.json'
if (Test-Path -LiteralPath $recordPath) { throw "Already installed ($recordPath). Run restore-statusline.ps1 first." }
# A leftover wrap config would make the tap run some old command.
if (Test-Path -LiteralPath $wrapPath) { throw "Found $wrapPath without an install record. Remove it first." }

$settings = Read-SettingsFile (Resolve-Path -LiteralPath $SettingsPath).ProviderPath
$statusLine = @(Get-JsonMember $settings.Root 'statusLine')
if ($statusLine.Count -gt 1) { throw 'settings.json has more than one top-level statusLine key; not touching it.' }

$record = [ordered]@{
    schema        = 1
    installed_at  = (Get-Date).ToUniversalTime().ToString('o')
    settings_path = $settings.Path
    tap_command   = $tapCommand
}
if ($statusLine.Count -eq 0) {
    # Copy the newline and indentation of the first member so the block looks native.
    $after = $settings.Root.Start + 1
    $space = $script:JsonSpace.Match($settings.Text, $after).Value
    $nl = $space.LastIndexOf("`n")
    $prefix = ''
    if ($nl -ge 0) { $prefix = $(if ($nl -gt 0 -and $space[$nl - 1] -eq "`r") { "`r`n" } else { "`n" }) + $space.Substring($nl + 1) }
    $comma = if ($settings.Root.Items.Count -gt 0) { ',' } else { '' }
    $inserted = $prefix + '"statusLine": {"type": "command", "command": "' + $tapCommand + '"}' + $comma
    $newText = $settings.Text.Insert($after, $inserted)
    $record.mode = 'insert'
    $record.inserted_text = $inserted
    $plan = "insert after the top-level '{': $($inserted.Trim())"
} else {
    $command = @(Get-JsonMember $statusLine[0].Value 'command')
    if ($command.Count -ne 1 -or $command[0].Value.Kind -ne 'string') { throw 'statusLine has no single string "command"; not touching it.' }
    $token = $command[0].Value
    $original = ConvertFrom-JsonStringToken $token.Text
    if ($original -match 'claudepetryk-tap') { throw "statusLine already runs the tap: $original" }
    $shell = Find-StatuslineShell
    $newText = $settings.Text.Substring(0, $token.Start) + '"' + $tapCommand + '"' + $settings.Text.Substring($token.End)
    $record.mode = 'replace'
    $record.original_command_token = $token.Text
    $record.original_command = $original
    $record.shell = $shell
    $plan = "replace statusLine.command $($token.Text) with `"$tapCommand`"; the tap runs the original through $shell"
}

# Validate before anything is written.
$check = Read-JsonDocument $newText
$checkLine = @(Get-JsonMember $check 'statusLine')
if ($checkLine.Count -ne 1 -or (Get-JsonString $checkLine[0].Value 'command') -cne $tapCommand) {
    throw 'Internal error: the edited settings.json would not point at the tap. Nothing was written.'
}
$newBytes = ConvertTo-SettingsBytes $newText $settings.Bom

Write-Host "settings: $($settings.Path)"
Write-Host "plan:     $plan"
if (-not $PSCmdlet.ShouldProcess($settings.Path, 'Point statusLine at claudepetryk-tap')) { return }

$record.backup_path = New-SettingsBackup $settings.Bytes
Write-Host "backup:   $($record.backup_path)"
try {
    if ($record.mode -eq 'replace') {
        # Before settings.json: Claude Code reruns the statusline as soon as the command changes.
        Write-Utf8File $wrapPath ([ordered]@{ wrap = $original; shell = $shell } | ConvertTo-Json -Compress)
    }
    Assert-SettingsUnchanged $settings
    Write-SettingsAtomic $settings.Path $newBytes
    Write-Utf8File $recordPath ($record | ConvertTo-Json)
} catch {
    Undo-SettingsWrite $settings.Path $newBytes $settings.Bytes $record.backup_path
    foreach ($p in $wrapPath, $recordPath) { if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Force } }
    throw
}
Write-Host "done:     statusLine runs $tapCommand ($($record.mode)); record: $recordPath"
