# kws-bench

Tools for the keyword-spotting benchmark. The report goes to `docs/KWS_BENCHMARK.md`.

## Synthetic speech: `synth.py`

Turns text into a **16 kHz mono 16-bit PCM WAV** (resampled with soxr HQ, peak-normalized to -1 dBFS) using:

- **20 Piper voices** in `%LOCALAPPDATA%\ClaudePetryk\models\piper\`: uk 6 (`ukrainian_tts` has 3 speakers), ru 4, pl 4,
  en 6 (`libritts_r` has 904 speakers);
- **8 Windows voices**, found when the script runs: SAPI5 Paulina (pl-PL), David, Zira (en-US) and OneCore Paulina, Adam (pl-PL),
  David, Zira, Mark (en-US), through `winvoice.ps1`. No Windows voice speaks uk or ru, so those come only from Piper.

### Setup

```powershell
python -m venv tools\kws-bench\.venv
tools\kws-bench\.venv\Scripts\python -m pip install --require-hashes -r tools\kws-bench\requirements-tts.txt
```

To install offline from the verified wheels, add `--no-index --find-links %LOCALAPPDATA%\ClaudePetryk\downloads\pypi-tts`.
The voices come from rhasspy/piper-voices at revision `0e65c26a` (put `.onnx` and `.onnx.json` into `models\piper\`). URLs and
hashes are in `docs/THIRD_PARTY.md`. `synth.py list` shows which voices it found.

**Why `piper-tts` 1.8.0 from PyPI and not `piper_windows_amd64.zip`:**
- rhasspy/piper is archived: its last build is 2023.11.14-2 and has no published checksum.
- `piper-tts` is its maintained successor (OHF-Voice/piper1-gpl). It ships a Windows abi3 wheel whose SHA-256 PyPI publishes, with espeak-ng bundled.
- It runs in-process. That means no stdin encoding trouble with Cyrillic, and each worker loads a model once.
- 1.9.0 (2026-12-03) was two days old and renames the module, so 1.8.0 is pinned.

### Usage

Use the venv's Python. Isolated mode (`-I`) works and is recommended.

```powershell
$py = "tools\kws-bench\.venv\Scripts\python.exe"
& $py -I tools\kws-bench\synth.py list
& $py -I tools\kws-bench\synth.py say "Пе́трику, йди сюди" uk_UA-oleksa-high out.wav --length-scale 1.2
& $py -I tools\kws-bench\synth.py say "Пе́трику, йди сюди" uk_UA-ukrainian_tts-medium out.wav --speaker tetiana
& $py -I tools\kws-bench\synth.py batch jobs.jsonl --workers 3
& $py -I tools\kws-bench\synth.py selfcheck        # WAVs go to tools\kws-bench\out\selfcheck
```

From Python, put `tools/kws-bench` on `sys.path`. On Windows, a script that calls `batch()` needs an `if __name__ == "__main__":` guard:

```python
import synth
synth.voices()   # {"uk_UA-oleksa-high": {"engine": "piper", "lang": "uk", "locale": "uk_UA", "speakers": {}, ...}, ...}
synth.synth("Patryku, chodź tutaj", "onecore-pl_PL-adam", "a.wav", length_scale=0.9)   # returns seconds
for r in synth.batch([{"text": "Patrick, come here", "voice": "en_US-libritts_r-medium", "out": "b.wav", "speaker": 7}]):
    print(r)
synth.wav_stats("a.wav")   # rate, channels, bits, duration, speech span, lead/trail silence, rms_db, peak_db
```

`batch` takes one JSON object per line: `{"text", "voice", "out", "length_scale"?, "speaker"?}`.
- **Output:** for each job, as soon as its chunk finishes, it prints `{"job", "out", "ok": true, "duration", "phonemes"}` or `{"job", "out", "ok": false, "error"}` to stdout. The exit code is 1 if any job failed.
- **Parallelism:** jobs are grouped by voice in chunks of 50 and run on **at most 3 worker processes**, each with one onnxruntime thread, so about 3 cores are busy at most. A chunk of Windows-voice jobs runs one PowerShell process.

### Parameters

- **Voice ids:** Piper file names (`uk_UA-lada-medium`), `sapi-<locale>-<name>` or `onecore-<locale>-<name>`. Ids have no `:`, so they are safe in file names.
- **length_scale:** relative to the voice's default; above 1 is slower.
  - Piper multiplies the voice's own `length_scale`. The effect is sublinear (the pads between phonemes do not stretch): 2.0 gives about 1.5-2x longer speech. Piper's durations are also random from run to run (`noise_w`).
  - SAPI uses SSML `<prosody rate="1/length_scale">` (within about 5 %). OneCore uses `SpeakingRate = 1/length_scale` (exact).
  - Windows voices accept 1/6 to 2.
- **speaker:** multi-speaker Piper voices only (`uk_UA-ukrainian_tts-medium`: lada, mykyta, tetiana; `en_US-libritts_r-medium`: 904). An int is an id. A string is tried as a name first, then as an id (libritts_r names are numbers such as `"3922"`).

### Pronunciation: mark the stress in Ukrainian and Russian

espeak-ng, Piper's phonemizer, stresses the target word wrongly:
- uk `Петрику` becomes /pɛt̪rˈɪku/ (Петри́ку);
- ru `Петрик` becomes /pʲitrʲˈik/.

Put **U+0301 (combining acute) after the stressed vowel**: `Пе́трику`, `Пе́трика`, `Пе́триком`, `Пе́трик`. Then:

- **ru voices:** espeak honours the mark and says /pʲˈetrʲik/.
- **uk espeak voices** (lada, mykyta, oleksa, tetiana): espeak ignores the mark, so `synth.py` moves the stress itself and passes the
  phonemes to Piper, giving /pˈɛt̪rɪku/.
- **`uk_UA-ukrainian_tts-medium`** reads letters and was trained on stress-marked text, so it gets the mark as is. `synth.py`
  lowercases the text for it: its symbol set has no capitals, and Piper silently drops unknown symbols.

Also mark uk negatives that espeak gets wrong: it says Пе́тро instead of Петро́ and метри́ка instead of ме́трика. Polish and
English come out right (/patrˈɨku/, /pˈætɹɪk/). The `phonemes` field of a batch result shows exactly what a Piper voice got.

### Known quirks

- **Silence:** Windows voices add about 0.75 s of trailing silence. Piper sometimes starts with more than 1 s of silence (random durations; seen on
  tetiana-high and ukrainian_tts). `synth.py` does not trim; `wav_stats()` gives `lead`, `trail` and `speech` to locate the speech.
- **`uk_UA-lada-x_low`:** an old 16 kHz voice. It logs `Missing phoneme from id map: ̪`, which is harmless: it was trained before espeak-ng
  marked the dental t̪, and the mark is dropped. It also makes an occasional outlier 2-3x too long, so drop clips whose speech span is far off.
- **Stress mover (uk espeak voices):** it finds a marked word by its phonemes spoken alone. If espeak voices the word's
  last consonant before a voiced one (`Пе́трик живе` → `pɛt̪rˈɪɡ ʒ…`), the job fails with `cannot move the stress`. Put a
  vowel, a voiceless consonant or punctuation after such a word.
- **Speed** with one thread per worker: medium voices run about 10x faster than real time, high voices about 1.4x (RTF 0.1 and 0.7).

### Self-check (2026-12-05)

`selfcheck` has every voice speak its language's phrase at length_scale 1.0 and 2.0:
`Пе́трику, йди сюди` (uk), `Пе́трик, иди сюда` (ru), `Patryku, chodź tutaj` (pl), `Patrick, come here` (en).
Multi-speaker voices use 3 speakers. It checks:
- format: 16 kHz, mono, 16-bit;
- a speech span of 0.6-3.5 s;
- RMS of the speech span between -30 and -8 dBFS, with the peak at -1 dBFS;
- speech at least 1.2x longer at 2.0.

Result: **32/32 ok** in 19 s. Speech spans were 0.87-1.94 s, RMS -12.6 to -22.5 dBFS, and the 2.0/1.0 ratio was 1.35-2.25.

### Licences

These are dev tools only; nothing here ships. `piper-tts` is GPL-3.0 because of the bundled espeak-ng. Some voice datasets are non-commercial
(see `docs/THIRD_PARTY.md`), so generated audio stays in the git-ignored `out/` and corpus folders.

## Positive corpus: `make_pos.py` and `augment.py`

`make_pos.py` writes the positive clips to `corpus/pos/` (git-ignored): 16 kHz mono 16-bit WAVs in
`<split>/<lang>/` plus `manifest.jsonl`. `augment.py` has the augmentation (numpy only; one seeded Generator per clip).

```powershell
& $py -I tools\kws-bench\augment.py     # self-check (asserts)
& $py -I tools\kws-bench\make_pos.py    # defaults: --seed 7 --workers 3; about 1.5 min, 14 s from the cache
```

- **Speech.** 320 base utterances (uk 100, pl 90, en 70, ru 60) from 105 carrier phrases:
  - every keyword form of 7.2 at the beginning, middle and end of a sentence, plus isolated calls (`Пе́трику!`);
  - no carrier contains a 7.2 negative (asserted);
  - all 28 voices, plus libritts_r with a different random speaker each time (45 voice/speaker pairs);
  - length_scale 0.85-1.2.
- **Keyword span.** Prefix, keyword and suffix are synthesized separately, trimmed and joined with pauses. So
  `kw_start_s` and `kw_end_s` are exact: the start and end of the keyword's speech.
  - Every 5th non-isolated base (56 of 320) is one natural sentence instead. Its span is estimated from the piece
    lengths and snapped to a comma pause when it falls inside one (`kw_approx: true`).
  - A rough check on 14 comma boundaries put the error at a median of 0.01-0.06 s. Where a voice makes no pause, the
    error can reach about 0.5 s.
  - Use exact clips for latency; for `kw_approx` clips, count any detection in the clip.
- **Splits.** Clips in different splits share base utterances (field `base`), so splits can be compared pair by pair.
  - `clean`: every base. Half of them get a mild room (rt60 0.15-0.4 s, DRR -3..+6 dB) to stand for <= 2 m.
  - `noisy`: half of the bases, with pink, white or babble noise at 20, 10 or 5 dB SNR. Babble is made from carrier
    speech, so it has no keyword.
  - `quiet`: a quarter of the bases, at -12, -18 or -24 dB gain over a -66 dBFS white floor (mic self-noise).
  - `reverb`: a quarter of the bases, rt60 0.5, 0.7 or 0.9 s, DRR -6..+3 dB.
- **Rebuild.** TTS pieces are cached in `out/pos-pieces/` (34 MB), and only missing pieces are synthesized.
  - The same cache and seed rebuild the corpus bit for bit (checked with SHA-256 of all 641 files).
  - Piper is random from run to run, so deleting the cache gives a new sample of the same design.
- **Manifest** (one JSON object per line):
  - `path`: relative to the manifest, with `/`;
  - `split`, `lang`, `form`, `position` (begin|middle|end|isolated);
  - `text`: as given to the TTS, with U+0301 in uk/ru;
  - `voice`, `speaker`, `length_scale`;
  - `augmentation`: none|reverb|noise:pink|noise:white|noise:babble|gain+floor;
  - `snr_db`, `gain_db` (noisy: the anti-clipping scale, usually 0), `floor_dbfs`, `rt60`, `drr_db`;
  - `duration_s`, `kw_start_s`, `kw_end_s`, `kw_approx`, `base`.

### Corpus build (2026-12-05, seed 7)

640 clips, 36.2 min (clean 18.3, noisy 9.1, quiet 4.3, reverb 4.5), 1.7-5.8 s each, 69 MB. No base was dropped.

| split | uk | pl | en | ru | all |
|---|---|---|---|---|---|
| clean | 100 | 90 | 70 | 60 | 320 |
| noisy | 50 | 45 | 35 | 30 | 160 |
| quiet | 25 | 22 | 18 | 15 | 80 |
| reverb | 25 | 22 | 18 | 15 | 80 |
| all | 200 | 179 | 141 | 120 | 640 |

Clean clips by form:
- uk: Петрику 41, Петрик 22, Петрика 20, Петриком 17;
- pl: Patryku 37, Patryk 22, Patryka 17, Patrykiem 14;
- en: Patrick 57, Patric 13;
- ru: Петрик 42, Петрика 18.

By position: begin 86, middle 99, end 103, isolated 32. Each noise×SNR cell has 16-19 clips, each quiet gain 26-28, each
reverb rt60 26-28.

Checks:
- `make_pos.py` re-reads every clip against the manifest. In every clean clip the keyword span holds speech.
- On the written files, measured SNR equals `snr_db` within 0.005 dB, and the quiet keyword-span level equals
  `gain_db` within 0.03 dB.
- `KwsBench kws` (defaults) read all 70 clean en clips and fired in 68. This is a smoke test, not the benchmark.

## Negative corpus: `make_neg.py`

Builds `corpus/neg/` (git-ignored) for the false-alarm side of the benchmark. Nothing is downloaded: speech comes
from `synth.py`, music and noise are synthesized with numpy.

```powershell
& $py -I tools\kws-bench\make_neg.py                      # everything, about 7 minutes
& $py -I tools\kws-bench\make_neg.py streams              # one step again: hard, ordinary, music, noise, streams
```

Each step empties its folder, refills it and writes `<folder>/index.jsonl`; `manifest.jsonl` joins them. The run ends
with a format check of every WAV and the minutes per category against the targets (exit code 1 if one is missed).
`noise` (TV babble) and `streams` reuse the `hard` and `ordinary` clips, so build those first. Everything is seeded,
but Piper's durations are random, so speech (and the stream layouts built from it) differ slightly between rebuilds.

| Folder | What | Source |
|---|---|---|
| `hard/<lang>/` | Words that must not fire, in carrier phrases. `spec`: the main list, every phrase × every voice of its language. `extra`: other confusables, one clip per voice (at least 8 per word) | `texts/hard_negatives.txt` |
| `ordinary/<lang>/` | Everyday sentences (home, work, cooking, kids, TV news), each by 2 voices of its language. No keyword and no hard-negative stems (checked) | `texts/ordinary_{uk,pl,ru,en}.txt` |
| `music/` | 6 × 60 s: chord pad with harmonics, bass, melody (a vowel-like "singing" lead in half of them), drums, reverb | seeded |
| `noise/` | white, pink, brown noise; 2 fans (airflow, 50 Hz hum, blade tone); keyboard; dishes; TV babble of 3 and 5 voices | seeded |
| `streams/` | 3 × 24 min (home, office, TV evening): speech turns of 1-4 utterances with natural gaps, 8 % of them hard negatives, over 20-90 s beds of music, babble, fan, keyboard, dishes, noise or quiet, plus a room-noise floor at -62 dBFS. `<name>.segments.jsonl` lists every event with start, end, category and text | the clips above |

**Extra confusables** (the next most likely false triggers):
- en: patrol, Patricia, metric, electric, hat trick, petri dish, petrified, Petrov, Frederick
- pl: patrol, Patrycja, Piotrek, metryka, patyk, matryca, patrzcie, patrzył
- uk: Петренко, Петрович(у), Петрусь, електрик, електрика, Петриківка/петриківський (holds "петрик" inside a longer word),
  біометрика, симетричний, метро, Дмитрик; the `spec` Петро phrases include Пе́тре (vocative), Петра́, Петру́, Петро́м
- ru: Петров, Петрович, Питер, электрик, электричка, патруль, метро, Петенька, Петербург, симметричный

`manifest.jsonl` has one JSON object per WAV: `path` (relative to `corpus/neg/`), `category` (hard, ordinary, music,
noise, streams), `positive: false`, `duration`; speech adds `lang`, `text`, `voice`, `speaker`, `length_scale`,
`phonemes` (Piper only) and, for hard, `group` (spec or extra) and `word`. Music and noise add their seed and settings;
streams add `segments`, `speech_s`, `hard_negatives` and `background_s` per bed. For false alarms per hour of ordinary
background, run the bench on `corpus/neg/streams` (and `ordinary`, `music`, `noise`); report `hard` separately.

Result (2026-12-06), 305 MB:

| Category | Files | Minutes | Notes |
|---|---|---|---|
| hard | 1049 | 45.2 | spec 708 clips (30.6 min), extra 341; net speech 37.7 min |
| ordinary | 632 | 32.7 | 79 sentences per language; net speech 28.6 min (uk 9.2, pl 8.5, ru 7.8, en 7.2 min of clips) |
| music | 6 | 6.0 | |
| noise | 9 | 7.5 | |
| **clips total** | **1696** | **91.4** | |
| streams | 3 | 72.0 | speech 588 / 626 / 693 s, hard negatives 13 / 17 / 22 |

Checked: no text contains the keyword (KwsBench's regex), every WAV is 16 kHz mono PCM16, and `KwsBench vad` reads all
streams and noise clips. Its Silero VAD finds no speech in the noise clips except the TV babble.

## Benchmark: `bench_run.py` and `bench_eval.py`

`bench_run.py` runs `KwsBench` configurations (engine settings: `python -I -X utf8 bench_run.py list`) over corpus
chunks in parallel and writes `out/bench/<config>/<chunk>.jsonl`; `bench_eval.py` scores them into `results/`
(`metrics.csv`, `sweeps.md`, `details.json`, `resources.csv`). Method, results and the engine choice:
`docs/KWS_BENCHMARK.md`; the harness and its options: `ENGINES.md`.

## Review experiments: `review/`

Checks of the benchmark's conclusions (`docs/KWS_BENCHMARK.md`, section 7), written to the git-ignored `out/review/`:
- `build_paired.py`: the clean positives as both spliced and natural sentences;
- `build_negx.py`: the extra confusables in `hard_review.txt`;
- `run_review.py`: runs `bench_run.py` configurations over those clips;
- `review_eval.py`: scores everything.
The commands are in section 7.3 of the report.
