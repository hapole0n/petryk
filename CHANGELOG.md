# Changelog

## 1.0.0, 26 December 2026

First public version.

- The program is called Petryk, before it had the working name ClaudePetryk.
- `Petryk.Core`: everything that needs no WPF is a library of its own, built and tested on Linux too.
- `petryk-listen`: the wake word detector as a program for WAV files.
- `tests/data/calls.wav`: spoken calls and similar words, the detector is tested on them from the sound to the event.
- "Microphone on" in the menu: switched off, the microphone is closed and the speech models leave the memory.
- The raised finger is drawn again, the first drawing could be read as a rude gesture.
- Tests of the status line program.
- `tools/film`: the films of the README are drawn from what the real code did.
- The installer copies the native libraries, which have been next to the exe since 6 December. Before it refused such a build.

## 5 to 7 December 2026

- The widget: place on the taskbar, hare, popup, settings, both sources of the limits.
- Benchmark of the wake word engines and the choice.
- Microphone, detector, test window, installer.
