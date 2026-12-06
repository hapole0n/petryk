# Wake-word engines and the benchmark harness

Candidate engines for spotting Patrick / Patryk / Петрик and the C# harness `KwsBench` that
streams WAV files through them. The corpus and the report (`docs/KWS_BENCHMARK.md`) are separate steps.
Dev tooling only: nothing here ships with the app.

Files of this step: `KwsBench/` (harness), `keywords/` (sherpa-onnx keyword files and their generator),
`grammars/` (Vosk word lists), this file. `synth.py`, `winvoice.ps1`, `.venv/` and `out/` belong to the corpus tooling.

## Models

All under `%LOCALAPPDATA%\ClaudePetryk\models\`. URLs, versions, SHA-256 and licences: `docs/THIRD_PARTY.md`.
Originals stay in `%LOCALAPPDATA%\ClaudePetryk\downloads\<name>\`.

| Folder / file | What it is | Size on disk (MiB) |
|---|---|---|
| `sherpa\sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01\` | Streaming zipformer transducer for KWS, English, 500 BPE tokens (`bpe.model`, `tokens.txt`), fp32 and int8, chunk 16 (0.32 s decode step). Ships `test_wavs/` | 20 |
| `sherpa\sherpa-onnx-kws-zipformer-zh-en-3M-2025-12-20\` | Newest KWS model in the `kws-models` release: Chinese + English. English units are ARPAbet phones with stress (`AE1`, `IH0`...), `en.phone` is its lexicon. Encoders for chunk 16 and chunk 8 (half the step), fp32 and int8 (decoder fp32 only) | 39 |
| `sherpa\silero_vad.onnx` | Silero VAD, the copy from the sherpa-onnx `asr-models` release | 0.6 |
| `vosk\vosk-model-small-en-us-0.15\` | Vosk small, lookahead graph (`graph\HCLr.fst` + `Gr.fst`), grammar capable | 68 |
| `vosk\vosk-model-small-pl-0.22\` | Same, Polish | 92 |
| `vosk\vosk-model-small-ru-0.22\` | Same, Russian | 88 |
| `vosk\vosk-model-small-uk-v3-nano\` | Ukrainian, "nano model from Speech Recognition for Ukrainian" (Vosk models page; `obsolete` in model-list.json), lookahead graph, garbage word `<UNK>` | 128 |
| `vosk\vosk-model-small-uk-v3-small\` | Same project, "small" model, bigger graph (`HCLr.fst` 264 MB) | 417 |
| `whisper\ggml-tiny.bin`, `ggml-base.bin` | Whisper multilingual, f16 | 75 / 142 |
| `whisper\ggml-tiny-q5_1.bin`, `ggml-base-q5_1.bin` | Same, 5-bit quantized | 31 / 57 |

All five Vosk models are lookahead, so all accept grammars. The uk v3 models are big for "small": they decide the
RAM picture (see below).

## Packages (nuget.org)

| Package | Version | Use |
|---|---|---|
| `org.k2fsa.sherpa.onnx` + `org.k2fsa.sherpa.onnx.runtime.win-x64` | 2.0.3 | `KeywordSpotter`, `VoiceActivityDetector` (pulls all nine platform runtime packages into the NuGet cache) |
| `Vosk` | 0.3.38 | only for `libvosk.dll` and its MinGW runtime DLLs; the harness calls libvosk itself (see Vosk below) |
| `Whisper.net` + `Whisper.net.Runtime` | 1.9.1 | whisper.cpp, CPU build (AVX2, OpenMP); GPU runtimes are not referenced |

Dev venv for the keyword generator: `%LOCALAPPDATA%\ClaudePetryk\venvs\kws-tools` with `sentencepiece` 0.2.3 only.

## Build and run

```
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\dotnet.ps1 build tools\kws-bench\KwsBench -c Release
cd tools\kws-bench
# the .NET 10 runtime is per user, so tell the apphost where it is (Git Bash: DOTNET_ROOT="$LOCALAPPDATA\Microsoft\dotnet")
set DOTNET_ROOT=%LOCALAPPDATA%\Microsoft\dotnet
KwsBench\bin\Release\net10.0\win-x64\KwsBench.exe <engine> [options] <file.wav | dir | @list.txt>...
```

Run from `tools\kws-bench` (default paths `keywords\...`, `grammars\...` are relative). Input: 16 kHz mono WAV, PCM16
or float32 (anything else is rejected). Directories are read recursively. `KwsBench selftest` checks the keyword regex
against the main lists and the sweep rewrite.

| Engine | Pipeline |
|---|---|
| `vad` | Silero VAD only; speech segments per file |
| `kws` | sherpa-onnx KeywordSpotter; `--vad` adds VAD; `--whisper F` verifies every candidate; `--vosk M` also runs Vosk in the same process (to measure a combined pipeline) |
| `vosk` | one Vosk recognizer per `--vosk MODEL` (all on the same audio); `--vad` and `--whisper F` as above |
| `whisper` | VAD, then Whisper on every speech segment; hits = keyword regex on the transcript |
| `vocab` | lists which keyword and decoy words each Vosk model knows (all models unless `--vosk` is given) |

Audio is fed in `--chunk-ms` pieces (default 20 ms) as fast as possible; `--realtime` sleeps to 1x speed like a
microphone. One engine configuration per process run, so the CPU and memory numbers belong to that configuration.
`--lead-in S` feeds S seconds of silence before each file (times stay file-relative), so streaming models are
warm at the first word. Tried for the benchmark: no gain (see `docs/KWS_BENCHMARK.md`), so it is off by default.

### Output (JSON Lines on stdout, or `--out FILE.jsonl` with the summary also on stderr)

One line per file:
`{"type":"file","file":..,"dur":..,"detections":[..],"vad":[{"s":..,"e":..,"text":..,"lang":..,"ms":..}]}`

| Detection field | Meaning |
|---|---|
| `src` | `kws`, `vosk:<model>` (utterance-final result), `vosk-partial:<model>` (first time the hit shows in a partial result), `whisper` |
| `kw` | keyword name (`@NAME` of the KWS line) or the matched word |
| `t` | audio time in seconds when the engine reported it, i.e. detection latency = `t` − end of the word. KWS hits in the last 0.5 s of padding after a file can have `t > dur` |
| `start`, `end` | word span when the engine gives one (Vosk, Whisper segment) |
| `score` | Vosk word confidence (`conf`) or Whisper segment probability; sherpa-onnx KWS exposes no score (its C# `KeywordResult` has only the keyword), tune it with thresholds |
| `thr` | KWS threshold of this pass (`--kws-sweep` only) |
| `verify` | Whisper verdict: `ok` (regex matched the window transcript), `text`, `prob`, `lang`, `ms` (compute), `decisionT` = audio time when the verdict exists (window end + compute) |

Last line, `"type":"summary"`: the full config, `audioS`, `loadCpuS` / `loadWallS` (model loading), `procCpuS` /
`procWallS` (streaming), `cpuMsPerAudioS` (CPU per second of audio = average load at real time on one core),
`cpuPctMachine` (same, as % of all 8 logical CPUs, Task Manager style), `rtf`, `peakPrivateMb` (peak commit),
`peakWorkingSetMb`, `privateWsAfterLoadMb` / `privateWsMaxMb` (private working set = Task Manager "Memory", sampled after
load and after each file), `whisperCalls`, `whisperMsAvg`.

## Silero VAD (sherpa-onnx)

`--vad-threshold 0.5` speech probability; `--vad-min-silence 0.3` s of silence that ends a segment;
`--vad-min-speech 0.25` s shortest segment; `--vad-max-speech 8` s, longer speech is split (bounds Whisper input);
window 512 samples (32 ms), 1 thread. Segments are emitted when they end, so they arrive `min-silence` after the speech.
`Reset()` between files restarts segment times at 0 (checked).

## sherpa-onnx KeywordSpotter

Keywords file: one keyword per line, model tokens separated by spaces, optional `:boost`, `#threshold`, `@NAME`.
`make_keywords.py` builds it from a readable list and rejects tokens missing from `tokens.txt` (the harness checks the
same before loading, because the native side fails without a useful message):

```
%LOCALAPPDATA%\ClaudePetryk\venvs\kws-tools\Scripts\python.exe -I -X utf8 keywords\make_keywords.py ^
    %LOCALAPPDATA%\ClaudePetryk\models\sherpa\sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01 ^
    keywords\gigaspeech.raw.txt keywords\gigaspeech.txt
```

- `gigaspeech.raw.txt` → `gigaspeech.txt`: English spellings, BPE by sentencepiece. `PATRICK` → `▁PA T RI CK`,
  `PATRYK` → `▁PA T RY K`, `PETRIK` → `▁P ET RI K`, plus PATRIC, PATRIK, PETRYK, PETRICK, PYETRIK; names
  `@PATRICK`, `@PATRYK`, `@PETRIK`.
- `zh-en.raw.txt` → `zh-en.txt`: hand-written ARPAbet: `P AE1 T R IH0 K` (Patrick, as in `en.phone`), `P AA1 T R IH0 K`,
  `P AH1 T R IH0 K`, `P AA0 T R IH1 K` (Patryk, Patryku), `P EH1 T R IH0 K` (Петрик uk, `en.phone` has PETRIK),
  `P EH1 T R IY0 K`, `P Y EH1 T R IY0 K` (ru). Phones give finer control than English BPE spellings.
- Only stems are listed: a keyword fires as soon as its last token is decoded, so Patryka, Patrykiem, Петрику,
  Петриком fire through the stem. The negatives of 7.2 diverge before the last token (`▁PA T RI O T`, `▁P ET RO`).

| Option | sherpa-onnx field | Meaning |
|---|---|---|
| `--keywords FILE` | `keywords_file` | keyword list as above (UTF-8) |
| `--kws-score 1.0` | `keywords_score` | boost added per keyword token during the search; higher = more hits and more false alarms. A line's `:x` overrides it |
| `--kws-threshold 0.25` | `keywords_threshold` | trigger probability the keyword path must reach; lower = more hits. A line's `#x` overrides it |
| `--kws-trailing-blanks 1` | `num_trailing_blanks` | blank frames required after the last token before firing; more = fewer prefix hits, more latency |
| `--kws-max-paths 4` | `max_active_paths` | beam size |
| `--kws-chunk 16` / `8` | encoder file | decode step 0.32 s / 0.16 s (8 exists for zh-en only); sets the latency granularity |
| `--kws-int8` | encoder/decoder/joiner file | int8 files where present |
| `--kws-threads 1` | `num_threads` | onnxruntime threads. Keep 1: with 2, real-time CPU went from 61 to 807 ms per audio second (most likely onnxruntime worker threads spin-waiting between chunks) |
| `--kws-sweep 0.05,0.1,...` | | one spotter per value, every line's threshold replaced by it; hits carry `thr`. For ROC sweeps in one pass (CPU numbers of such a run are not meaningful) |

`KeywordSpotter.Reset(stream)` is called after every hit (required by the API); each file gets a new stream and 0.5 s
of silence at the end to flush the last chunk. The sweep writes temporary UTF-8 keyword files because the C# config's
`KeywordsBuf` string is marshalled as ANSI and would break `▁`.

## Vosk (grammar mode and full LM)

The grammar is built per model from `grammars/keywords.txt` (all keyword forms of all languages) and, with
`--vosk-decoys`, `grammars/decoys.txt` (similar words, so the decoder can choose them instead of forcing a keyword).
Each model keeps only the words in its vocabulary (`vosk_model_find_word`); missing keyword forms are printed at start.
The garbage word is added automatically: `[unk]` for en/pl/ru, `<UNK>` for the uk v3 models (`--vosk-unk auto|none|WORD`).
A hit is any recognized word matching the keyword regex. `--vosk-no-grammar` runs the full language model instead.
`--vosk-partial-ms 100` polls partial results every 100 ms (0 = off) and reports `vosk-partial:` hits, typically
0.4-1.2 s before the utterance-final result (that one waits for the endpoint silence rules in `conf/model.conf`,
0.5-1.0 s trailing silence). Partial hits are noisier than final ones (see the smoke test).

Full language model (`--vosk-no-grammar`): the benchmark's precise mode (no false alarm from ordinary speech; see
`docs/KWS_BENCHMARK.md`). `--vosk-vad-gate` feeds the recognizers only while Silero hears speech: the last 0.5 s
before speech start is fed first, and the utterance is flushed 0.3 s after speech ends. Decoder settings are read
from the model's `conf/model.conf`: uk-v3-nano ships `--beam=13.0`, the other small models `--beam=10.0`.
`models\vosk\vosk-model-small-uk-v3-nano-beam10` is the same model as hard links with only that line changed to
`--beam=10.0` (nothing downloaded): same recall, about half the CPU in dense speech (real time on a TV evening:
61 instead of 113 ms per audio second).

Vocabulary check (`KwsBench vocab`):

| Model | Keyword forms present | Missing |
|---|---|---|
| en-us-0.15 | patrick, patric, patrik, petrik | petrick |
| pl-0.22 | patrick, patryk, patryku, patryka, patrykiem, patrykowi | (none of the Polish forms) |
| ru-0.22 | петрик, петрика, патрик | петрику, петриком |
| uk-v3-nano | петрик, петрику, петрика, патрік | петриком, петрикові, петрік, патрик |
| uk-v3-small | петрик, петрику, петрика, петриком, петрикові, петрік, патрик, патрік | — |

Decoys present: en 9 (pattern, patriot, petrol, petra, peter, petro, piotr, patron, metric), pl 13 (patrz, patrzy, patrzę,
patriota, metryka, pietruszka...), ru 8 (петро, петя, петра, петр, метрика, петрушка, патрон, патриот), uk-nano 5, uk-small 8.

The Vosk 0.3.38 C# wrapper passes strings as ANSI (code page 1252 here): Cyrillic grammar words become `?` and Polish
letters are best-fitted (`patrzę` → `patrze`). The harness therefore calls `libvosk.dll` directly with UTF-8
(`VoskNative` in `Engines.cs`); the app must do the same.

## Whisper (whisper.cpp via Whisper.net)

`--whisper FILE` (name under `models\whisper` or a path). As engine `whisper` it transcribes every VAD segment; with
`kws`/`vosk` it verifies each candidate on the window `[anchor − verify-pre, anchor + verify-post]` (anchor = KWS hit
time, or the Vosk word end), cut from a rolling buffer once the stream reaches the window end, so `decisionT` includes
the wait for `verify-post`. Identical windows are transcribed once.

| Option | Meaning |
|---|---|
| `--whisper-lang auto` | `auto` = whisper.cpp language detection (costs a second encoder pass); `pl` = fixed; `pl,uk,ru,en` = detect among these only, then transcribe (free detection on 2-3 s clips sometimes picks Korean) |
| `--whisper-threads 4` | whisper.cpp threads |
| `--whisper-actx 0` | encoder audio context, 0 = full 30 s. N covers N × 20 ms of audio: 128 ≈ 2.5 s window, 448 ≈ 9 s segment. Smaller = faster; audio past N × 20 ms is ignored, so keep `verify-pre + verify-post` inside it |
| `--whisper-max-tokens 0` | > 0: single segment capped at N tokens; stops the repetition loops seen on short windows (one base-q5_1 window: 12.0 s without the cap, 3.5 s with 24) |
| `--whisper-prompt TEXT` | initial prompt, e.g. the name spellings (biases the transcript; untested) |
| `--verify-pre 1.5`, `--verify-post 1.5` | verifier window around the anchor; post is pure latency |
| `--match REGEX` | keyword regex used for Whisper and Vosk text (default below) |

Inputs shorter than 1.1 s are padded with silence (whisper.cpp returns nothing under 1 s). Default regex,
case-insensitive (`Matcher.Default` in `Program.cs`):

```
p[ae]h?tt?r[iyíeę]{1,2}(?:ck|k|c)(?:a|u|iem|om|em|owi|ie|i)?\b | п[еэаєі]тр[иіыїе]{1,2}к(?:а|у|ом|ові|е|и|ів)?\b
```

It accepts Patrick/Patric/Patrik/Patryk(u,a,iem,owi)/Petrik/Petryk and Whisper spellings Patreku/Patręku, Петрик(у,а,ом)/
Патрик/Патрік/Пэтрык, also glued to the previous word (tiny heard one uk clip as "Жена шпетрик."), and rejects patrz,
patrzy, pattern, patriot(a), petrol, Petra, Peter, Петро, Петя, метрика, петрушка, патрон, патриот, Patricia, repatriate.

## Smoke test, 2026-12-05

Inputs: the WAVs shipped with the KWS models, `test_silero_vad.wav` (60 s of English speech without the name, from the
sherpa-onnx release) and 12 short Piper clips made with the corpus helper `synth.py` (`out/engines-smoke/`, git-ignored):
8 positives (en ×2 "Patrick", pl ×2 "Patryk"/"Patryku", ru "Петрик"/"Петрика", uk "Петрику"/"Петрик") and 4 negative
sentences built from the 7.2 list (en, pl, ru, uk). This shows that each engine runs; it is not the benchmark.

| Engine | Runs | Smoke result |
|---|---|---|
| sherpa KWS gigaspeech | yes | shipped test keywords found (LIGHT UP, LOVELY CHILD, FOREVER). Ours, defaults: en 2/2, pl 1/2, ru 0/2, uk 1/2 (the short "Петрик" clip, as PETRIK), 0 false alarms. `--kws-score 2 --kws-threshold 0.15`: pl 2/2, still 0 false alarms. Boost 4, threshold 0.05: ru 0/2 and uk "Петрику" still missed, and one false alarm on the Polish negatives |
| sherpa KWS zh-en | yes | shipped test keywords found (LIGHT_UP, LOVELY_CHILD, all 8 Chinese ones). Ours: en 2/2, pl/ru/uk 0/6 (1/6 at boost 4), 1 false alarm (PETRIK at the end of the English negative sentence, which ends in "…Peter and Petra") |
| Silero VAD | yes | sensible segments on all inputs; one per short clip, two for "Петрик! Иди сюда!" |
| Vosk en / pl / ru, grammar | yes | without decoys: en 6/8 with 3 false hits, pl 8/8 with 8, ru 8/8 with 10 (pl fires on all 4 negative sentences, ru on 3). With `--vosk-decoys`: en 6/8, pl 7/8 with 0 false hits, ru 7/8 with 2 (on the Polish negatives). Each model also hits on the other languages' clips |
| Vosk uk-v3-nano / -small, grammar | yes, but | 2/8 each, none on the two uk clips: grammar mode never outputs петрик/петрику/петрика (with or without `<UNK>`, with or without decoys), while the full LM (`--vosk-no-grammar`) finds 5/8 with 0 false alarms, incl. петрик, петрику, петрика on the uk/ru clips. Cause unknown |
| Whisper tiny / base on VAD segments | yes | `--whisper-lang auto`: tiny 7/8 (the ru "Петрика" clip came out as Polish), base 8/8, 0 false alarms |
| KWS → Whisper tiny verifier | yes | gigaspeech at score 2 / threshold 0.15: 5 hits, all confirmed; `decisionT` 1.2-1.4 s after the KWS hit with `--verify-post 0.3 --whisper-actx 128 --whisper-lang pl,uk,ru,en --whisper-max-tokens 32` (0.9-1.1 s compute) |
| Vosk → Whisper verifier | yes | works; base-q5_1 took 2.5-4.3 s per call and 12.0 s on one looping window without a token cap, 3.5-3.7 s with `--whisper-max-tokens 24` |
| 60 s English speech, no name | | KWS (both models) 0 hits. Vosk + decoys, final hits: en 0, pl 1 (patrykowi), ru 0, uk-v3-small 2 (петрік, once for "Piketty"); partial hits per minute: pl 2, ru 4, uk-v3-small 5. The Whisper tiny verifier rejected all 3 final hits. uk-v3-nano full LM: 0 |

Resources (5 × 60 s of speech, fast-forward unless marked `--realtime`; i7-11370H, 8 logical CPUs). Private WS is
sampled after loading and after each file, so it can miss short peaks inside a Whisper call; peak WS (includes shared
DLL pages) and peak commit are true peaks.

| Configuration | CPU ms per audio s | ≈ machine CPU | Private WS max | Peak WS | Peak commit |
|---|---|---|---|---|---|
| VAD | 9.6 | 0.12 % | 30 MB | 70 MB | 36 MB |
| KWS gigaspeech fp32 (1 thread) | 36.8 | 0.46 % | 55 MB | 95 MB | 64 MB |
| KWS gigaspeech int8 | 32.4 | 0.41 % | 50 MB | 90 MB | 59 MB |
| KWS zh-en chunk 16 / chunk 8 | 30.7 / 44.8 | 0.38 / 0.56 % | 53 / 52 MB | 94 / 92 MB | 62 / 59 MB |
| KWS + VAD | 37.1 | 0.46 % | 67 MB | 108 MB | 76 MB |
| KWS + VAD, `--realtime` (60 s) | 60.9 | 0.76 % | 62 MB | 102 MB | 72 MB |
| KWS + VAD, 2 ORT threads, `--realtime` (60 s) | 807 | 10.1 % | 63 MB | 102 MB | 72 MB |
| Vosk en grammar + decoys | 23.4 | 0.29 % | 126 MB | 164 MB | 400 MB |
| Vosk en grammar + decoys, `--realtime` (60 s) | 45.1 | 0.56 % | 124 MB | 160 MB | 398 MB |
| Vosk pl grammar + decoys | 26.9 | 0.34 % | 174 MB | 213 MB | 442 MB |
| Vosk ru grammar + decoys | 25.1 | 0.31 % | 182 MB | 216 MB | 446 MB |
| Vosk en + pl + ru in one process (smoke clips) | 86 | 1.1 % | 449 MB | 483 MB | 856 MB |
| Vosk uk-v3-small grammar + decoys | 31.4 | 0.39 % | 644 MB | 678 MB | 1567 MB |
| Vosk uk-v3-nano, full LM | 162 | 2.0 % | 201 MB | 379 MB | 1262 MB |
| Whisper tiny per VAD segment, auto language (smoke clips) | 1.8 s per segment, 4 threads busy | — | 111 MB | 295 MB | 757 MB |
| Whisper base per VAD segment, auto language (smoke clips) | 3.8 s per segment | — | 178 MB | 408 MB | 870 MB |
| KWS + Whisper tiny verifier, actx 128, 4 candidate languages (smoke clips) | 1.0 s per call | — | 142 MB | 323 MB | 787 MB |

## What the benchmark should know

- Memory: Vosk commits far more than it touches; Task Manager shows the private working set, so compare that column
  with the 300 MB budget. Two small Vosk models together reach about 300 MB; uk-v3-small alone is over it. Whisper
  tiny peaks near 300 MB working set during a call.
- CPU: KWS, VAD and Vosk grammar are all under 1 % of the machine. Whisper is the expensive part: only as a verifier
  on rare candidates, with `--whisper-actx`, a fixed or candidate language and a token cap. Language auto-detection
  roughly doubles the cost.
- Measure CPU with `--realtime` for the final candidates: fast-forward under-reports (KWS + VAD 37 vs 61 ms per audio
  second, Vosk en 23 vs 45) and hides the 2-thread spinning (807 ms).
- False alarms: Vosk grammar mode makes the decoder pick an in-grammar word, so it needs decoys and still fires on
  unrelated speech (pl, ru, uk-v3-small above), partial results more than final ones. KWS stayed silent on that minute.
- Latency: KWS reports in 0.32 s steps (chunk 16); Vosk final results wait for endpoint silence, partials do not; the
  verifier adds `verify-post` + compute (0.9-1.1 s for tiny at actx 128), so `--verify-post 1.5` alone breaks the
  1.5 s budget.
