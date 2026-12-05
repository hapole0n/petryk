<#
.SYNOPSIS
Undoes install-statusline-tap.ps1, using %LOCALAPPDATA%\ClaudePetryk\statusline_install.json.

.DESCRIPTION
- "insert" install: removes the inserted statusLine block. If the text is still exactly as inserted it is
  cut out byte for byte; if Claude Code reformatted settings.json since, the statusLine member is removed.
- "replace" install: puts the original command string back (its exact JSON text).
Refuses to touch a statusLine that someone changed since the install. settings.json is backed up first,
written atomically and validated. Afterwards the wrap config and the install record are removed.

.EXAMPLE
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\restore-statusline.ps1 -DryRun
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    # Same as -WhatIf: show the planned change, write nothing.
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
if ($DryRun) { $WhatIfPreference = $true }
. (Join-Path $PSScriptRoot 'statusline-common.ps1')

$dataDir = Get-ClaudePetrykDataDir
$recordPath = Join-Path $dataDir 'statusline_install.json'
$wrapPath = Join-Path $dataDir 'statusline_tap.json'
if (-not (Test-Path -LiteralPath $recordPath)) { Write-Host "Nothing to restore: $recordPath not found."; return }
$record = [IO.File]::ReadAllText($recordPath) | ConvertFrom-Json

$settings = Read-SettingsFile $record.settings_path
$statusLine = @(Get-JsonMember $settings.Root 'statusLine')
if ($statusLine.Count -gt 1) { throw 'settings.json has more than one top-level statusLine key; not touching it.' }
$refuse = "statusLine in $($settings.Path) was changed since the install; not touching it. The pre-install backup is $($record.backup_path)"

$newText = $null
if ($record.mode -eq 'insert') {
    if ($statusLine.Count -eq 0) {
        $plan = 'statusLine is already gone; settings.json stays as it is'
    } else {
        $value = $statusLine[0].Value
        $ours = $value.Kind -eq 'object' -and $value.Items.Count -eq 2 -and
            (Get-JsonString $value 'type') -ceq 'command' -and (Get-JsonString $value 'command') -ceq $record.tap_command
        if (-not $ours) { throw $refuse }
        $after = $settings.Root.Start + 1
        $inserted = [string]$record.inserted_text
        if ($settings.Text.Length -ge $after + $inserted.Length -and $settings.Text.Substring($after, $inserted.Length) -ceq $inserted) {
            $exact = $settings.Text.Remove($after, $inserted.Length)
            if (Test-JsonDocument $exact) { $newText = $exact; $plan = 'cut out the inserted statusLine block' }
        }
        if ($null -eq $newText) {
            $newText = Remove-JsonMember $settings 'statusLine'
            $plan = 'remove the statusLine member (settings.json was reformatted since the install)'
        }
    }
} elseif ($record.mode -eq 'replace') {
    $command = @(if ($statusLine.Count -eq 1) { Get-JsonMember $statusLine[0].Value 'command' })
    if ($command.Count -ne 1 -or $command[0].Value.Kind -ne 'string') { throw $refuse }
    $current = ConvertFrom-JsonStringToken $command[0].Value.Text
    if ($current -ceq $record.original_command) {
        $plan = 'statusLine.command is already the original; settings.json stays as it is'
    } elseif ($current -cne $record.tap_command) {
        throw $refuse
    } else {
        $token = $command[0].Value
        $newText = $settings.Text.Substring(0, $token.Start) + $record.original_command_token + $settings.Text.Substring($token.End)
        $plan = "put back statusLine.command $($record.original_command_token)"
    }
} else {
    throw "Unknown install mode '$($record.mode)' in $recordPath."
}

if ($null -ne $newText) {
    $check = Read-JsonDocument $newText
    $checkLine = @(Get-JsonMember $check 'statusLine')
    $ok = $checkLine.Count -eq 0
    if ($record.mode -eq 'replace') { $ok = $checkLine.Count -eq 1 -and (Get-JsonString $checkLine[0].Value 'command') -ceq $record.original_command }
    if (-not $ok) { throw 'Internal error: the restored settings.json would be wrong. Nothing was written.' }
    $newBytes = ConvertTo-SettingsBytes $newText $settings.Bom
}

Write-Host "settings: $($settings.Path)"
Write-Host "plan:     $plan; remove $wrapPath and $recordPath"
if (-not $PSCmdlet.ShouldProcess($settings.Path, 'Restore the original statusLine')) { return }

if ($null -ne $newText) {
    $backup = New-SettingsBackup $settings.Bytes
    Write-Host "backup:   $backup"
    Assert-SettingsUnchanged $settings
    try {
        Write-SettingsAtomic $settings.Path $newBytes
    } catch {
        Undo-SettingsWrite $settings.Path $newBytes $settings.Bytes $backup
        throw
    }
}
# After settings.json: once the tap is out of statusLine its wrap config is unused.
foreach ($p in $wrapPath, $recordPath) { if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Force } }
Write-Host 'done:     statusLine restored.'
