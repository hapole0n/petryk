<#
.SYNOPSIS
  Windows voices (SAPI5 System.Speech and OneCore WinRT) for synth.py.
.DESCRIPTION
  -List         Print the installed voices, one JSON object per line: {"engine", "name", "culture"}.
  -Jobs <file>  Read UTF-8 JSON lines {"engine": "sapi"|"onecore", "voice", "text", "out", "rate"} and write
                each WAV in the voice's native format (SAPI 22.05 kHz, OneCore 16 kHz); synth.py resamples.
                rate is a speed multiplier, 1.0 = the voice's default. A failed job prints
                "FAIL<TAB>out<TAB>message" to stderr and the remaining jobs still run.
#>
param([string]$Jobs, [switch]$List)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
Add-Type -AssemblyName System.Speech
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$WinRT = [Windows.Media.SpeechSynthesis.SpeechSynthesizer, Windows.Media.SpeechSynthesis, ContentType = WindowsRuntime]
$sapi = New-Object System.Speech.Synthesis.SpeechSynthesizer

if ($List) {
    foreach ($v in $sapi.GetInstalledVoices() | Where-Object Enabled) {
        @{ engine = 'sapi'; name = $v.VoiceInfo.Name; culture = $v.VoiceInfo.Culture.Name } | ConvertTo-Json -Compress
    }
    foreach ($v in $WinRT::AllVoices) {
        @{ engine = 'onecore'; name = $v.DisplayName; culture = $v.Language } | ConvertTo-Json -Compress
    }
    exit 0
}

$onecore = New-Object Windows.Media.SpeechSynthesis.SpeechSynthesizer
# Windows PowerShell 5.1 cannot await WinRT operations; convert IAsyncOperation to a Task instead
$asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
    $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' } | Select-Object -First 1
$asTask = $asTask.MakeGenericMethod([Windows.Media.SpeechSynthesis.SpeechSynthesisStream])
$failed = 0

foreach ($line in Get-Content -LiteralPath $Jobs -Encoding UTF8) {
    if (-not $line.Trim()) { continue }
    $j = $line | ConvertFrom-Json
    try {
        if ($j.engine -eq 'sapi') {
            $sapi.SelectVoice($j.voice)
            # SSML prosody takes a continuous rate; SpeechSynthesizer.Rate has only integer steps of ~12 %
            $ssml = "<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='$($sapi.Voice.Culture.Name)'>" +
                "<prosody rate='$($j.rate)'>$([Security.SecurityElement]::Escape($j.text))</prosody></speak>"
            $sapi.SetOutputToWaveFile($j.out)
            try { $sapi.SpeakSsml($ssml) } finally { $sapi.SetOutputToNull() }
        } elseif ($j.engine -eq 'onecore') {
            $voice = $WinRT::AllVoices | Where-Object DisplayName -eq $j.voice | Select-Object -First 1
            if (-not $voice) { throw "OneCore voice not installed: $($j.voice)" }
            $onecore.Voice = $voice
            $onecore.Options.SpeakingRate = $j.rate
            $stream = $asTask.Invoke($null, @($onecore.SynthesizeTextToStreamAsync($j.text))).GetAwaiter().GetResult()
            $file = [IO.File]::Create($j.out)
            try { [IO.WindowsRuntimeStreamExtensions]::AsStreamForRead($stream).CopyTo($file) }
            finally { $file.Close(); $stream.Dispose() }
        } else {
            throw "unknown engine: $($j.engine)"
        }
    } catch {
        $failed++
        Remove-Item -LiteralPath $j.out -ErrorAction SilentlyContinue  # no half-written WAV
        [Console]::Error.WriteLine("FAIL`t$($j.out)`t$($_.Exception.Message)")
    }
}
exit [int]($failed -gt 0)
