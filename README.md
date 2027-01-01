**English** | [Polski](README.pl.md)

![The hare in the taskbar raises a finger when it hears its name, above it the sound with the moment of the hit](docs/assets/banner.webp)

[![CI](https://github.com/hapole0n/petryk/actions/workflows/ci.yml/badge.svg)](https://github.com/hapole0n/petryk/actions/workflows/ci.yml)
[![Licence: MIT](https://img.shields.io/badge/licence-MIT-000080)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10-008080)](Directory.Build.props)
[![Windows 11](https://img.shields.io/badge/Windows-11-d02020)](docs/INSTALL.md)

Petryk is a pixel hare that sits in the empty part of the Windows taskbar. It shows how much of the usage limit of Claude is
left, for the 5 hour and the 7 day window, and raises a finger when somebody says "Patrick", "Patryk" or "Петрик". In a test with
synthetic voices on 6 December it heard 237 of 320 calls and gave 2 false alarms in 2 hours.

**The microphone is on all the time while the widget runs.** The sound is neither saved nor sent, the name is recognised on the
computer itself. A line in the menu switches the microphone off. The limits come from the internet: the widget asks Anthropic for them
with the sign-in of Claude Code that is already on the computer. Details are under [Privacy](#privacy). This is my own project, not
affiliated with Anthropic.

The banner is drawn from a real run: the detector got the WAV file in the upper window, and its answers moved the hare. The strip with the
numbers is a screenshot from Windows 11, only the hare on it is drawn anew.

## What it shows

![Six states of the widget on screenshots of the Windows 11 taskbar](docs/assets/states.webp)

![Screenshots: the window after a click, the menu, the microphone test with one event](docs/assets/windows.png)

A click opens a window with the exact times, a right click opens a menu. The microphone test shows what the detector hears, so the
sensitivity can be set for a room. The program can be tried with invented numbers:

```powershell
git clone https://github.com/hapole0n/petryk.git
cd petryk
dotnet run --project src\Petryk -- --demo
```

You need Windows 11 and the .NET SDK 10. The installation with models and start after sign-in is in [docs/INSTALL.md](docs/INSTALL.md).
The films of this page as mp4 are in the [release](https://github.com/hapole0n/petryk/releases). There is no ready exe in it, because this
version has not been tried on a real taskbar yet.

## How the name is recognised

```mermaid
flowchart LR
    M[Microphone, 16 kHz] --> K[Keyword spotter, every 20 ms]
    M --> V[Silero VAD: is somebody speaking]
    V -->|only then| U[Vosk, Ukrainian]
    K --> E[Event]
    U --> E
    E --> F[Finger up, stays while you talk]
```

I compared 310 settings of three engines (sherpa-onnx, Vosk, Whisper) on synthetic speech in four languages: 320 calls, 45 minutes of
similar words and 1.97 hours of background without the name.

![Calls heard against false alarms per hour for the settings, the chosen one is marked](docs/assets/engines.png)

| Engine | Calls heard | False alarms per hour | Delay |
|---|---|---|---|
| Vosk in four languages, list of words | 98.4 % | 311.7 | 0.0 s |
| Vosk in four languages, whole language model | 85.9 % | 1.0 | 0.17 s |
| Whisper tiny after a voice detector | 67.5 % | 0 | 3.6 s |
| Keyword spotter alone | 49.4 % | 1.0 | 0.39 s |
| **Spotter and Vosk Ukrainian, in the widget** | **74.1 %** | **1.0** | **0.34 s** |

The setting that hears almost everything also hears a name five times a minute in ordinary speech. Four Vosk models with the whole
language were better than my choice, with the same false alarms. I did not take them because of the memory: four models took 638 MB (measured
with the list of words), the spotter with one model 260 MB. The spotter knows English spellings, so
it finds "Patrick" and most of "Patryk". Vosk adds the Ukrainian form. Russian stays weak, 18 %.

![Calls heard in each language, for both engines alone and together](docs/assets/languages.png)

My own voice was harder than the test. On a recording with 14 calls the first version heard 3. The English model writes my "Petryk" as
BADRICK or BATHRIC. With three such spellings added it hears 8 of 14, on the same recording from which I chose them.
All numbers: [docs/WAKE_WORD.md](docs/WAKE_WORD.md).

Try the detector on Linux, without the widget:

```bash
tools/get-models.sh                                                      # 20 MB, checked with SHA-256
dotnet run --project src/Petryk.Listen -- tests/data/calls.wav --scores
```

```text
  event {"t":5.32,"src":"kws","kw":"PATRICK"}      Patryku, chodź tutaj!
  event {"t":12.46,"src":"kws","kw":"PATRICK"}     Patrzę przez okno i widzę patrol.
  event {"t":20.08,"src":"kws","kw":"PATRICK"}     Patrick, come here please.
```

Three events in 26 seconds, the sentences on the right are added by me. The second one is a false alarm: "Patrzę" (I am looking) begins
like the name. Among 1,049 clips with such words 1.9 % set off the hare. I left the sentence in the banner.

## How it finds a place

![The icons on a taskbar become more, the widget changes to the small form, hides and comes back next to the weather button](docs/assets/place.webp)

Windows 11 has no interface for programs that want to stand in the taskbar. The widget asks UI Automation for the Start button and for
the right-most thing left of it. What lies between them is free. The full form needs 376 pixels at 125 %, the small one 186, and
when neither fits, the hare hides. A new place counts after two equal passes, so nothing jumps while icons slide.

In the film the positions come from the same functions as in the widget. The taskbar in it is drawn.
More about threads, a hanging Explorer and memory: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## The hare

![All seven animations of the hare](docs/assets/animations.webp)

Ten frames, written as text files with one digit for every pixel (`assets/sprites/src`). A script checks them and makes the atlas. The program
enlarges them only by whole numbers, so every pixel stays a square. The drawing of the raised finger changed on 26 December. The
screenshots of 6 December in `docs/screenshots` and `docs/acceptance` still show the first one.

## What went wrong and what I changed

| What happened | What I changed |
|---|---|
| A child window of the taskbar that stops answering blocks the input of the whole taskbar | A thread of its own, a watchdog and a second kind of window above the taskbar |
| Vosk took more and more memory: 511 MB after 24 minutes of television | A new recogniser after 10 s of speech: under 315 MB, 27 % more processor time |
| Single clips flattered the spotter: in one long stream it lost 10 of 90 Polish calls | It starts again at every beginning of speech, with the last second of sound |
| The single exe unpacked its libraries into a temporary folder that another account may write to | The libraries lie next to the exe |
| The installer still refused a build with libraries next to the exe. Found while preparing this repository | It copies them and checks that they are there |
| "4 %" did not say whether it is used or left | The word "left" stands in the widget |
| The raised finger was thin and stood in the middle of the fist, so it looked like a rude gesture | A new drawing: the finger at the edge of the fist, the thumb spread |
| An empty bar looked like a missing number | A missing number has a dash and no bar |

## Tests

```bash
dotnet test tests/Petryk.Core.Tests      # Linux, macOS, Windows
dotnet test tests/Petryk.Tap.Tests
dotnet test tests/Petryk.Tests           # Windows: drawing, microphone, command line
```

On Linux, 26 December 2026: 415 tests of the core pass and one is skipped, because it needs Windows. Two of the 415 run the detector on
`calls.wav` from the sound to the event, a third one switches the microphone off and on. Without the models these three are skipped as well. The 9 tests of the status line program start it as a
real process. The Windows projects compile on Linux without warnings, their tests run only in CI on `windows-latest`.

The pictures: `tools/film/record.sh` runs the real code, `python tools/film/films.py` and `python tools/film/charts.py` draw. The numbers lie in
[results.json](results.json).

## Files

```text
src/Petryk.Core/     limits, wake word, animation, rules for the place
src/Petryk/          the widget: taskbar window, WPF, microphone, settings
src/Petryk.Tap/      small program for the status line that saves the limits
src/Petryk.Listen/   the detector for WAV files
tests/               and tests/data with four spoken sentences
tools/kws-bench/     the comparison of the engines and its results
tools/sprites/       from text files to the atlas
tools/recon/         scripts that list what stands in the taskbar and which microphones there are
docs/acceptance/     measurements and screenshots from Windows, December 2026
```

## Privacy

- **Microphone.** It is open as long as the widget runs, except while the display is off. "Microphone on" in the menu closes it, and it stays
  closed after a restart until it is switched on again.
- **Sound.** About 10 seconds stay in memory. Nothing is written to disk and nothing is sent. Only a debug setting, off from the start,
  keeps the last call in a file.
- **Log.** It keeps only the time and the form of the name that was heard, never other words.
- **Limits.** Every 150 seconds the widget reads the sign-in token of Claude Code from its file and sends it to `api.anthropic.com`, nowhere
  else. The token is never saved again or shown in the log.

## Limitations

- The usage endpoint is not documented, it can change or disappear any day.
- One voice, one laptop, one taskbar at the bottom of the main screen.
- The speech in the test is synthetic, television and room are mixed in by a program. With noise 43 % of the calls are heard instead of 74 %.
- The widget itself last ran on 7 December 2026. After that I sorted the code into projects. Since then only tests have run, it
  has not been on a real taskbar again. The microphone switch is from 26 December, it was tested with a substitute for the microphone. macOS was not tried at all.

## About

My own project, December 2026. The commits from 5 to 7 December are the real days of the work, notes and recordings were taken out of them.
Everything else carries the day on which it was written.

Code: [MIT](LICENSE). The hare: [CC BY 4.0](assets/sprites/LICENSE.md). What the program uses: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
Fonts in the pictures: Liberation, SIL Open Font License. Voices in `calls.wav`: Piper, trained on CC0 recordings.
Contact: [mail@kropyva.com](mailto:mail@kropyva.com)
