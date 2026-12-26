# How the program is built

| Project | Runs on | What is in it |
|---|---|---|
| `src/Petryk.Core` | Linux, macOS, Windows | limits, wake word, animation, pixels, rules for the place, texts |
| `src/Petryk` | Windows 11 | the taskbar window, WPF text, popup, settings, microphone |
| `src/Petryk.Tap` | Linux, macOS, Windows | a small program in the status line that saves the limits |
| `src/Petryk.Listen` | Linux, macOS, Windows | the detector for WAV files |
| `tools/film` | Linux, macOS, Windows | writes down what the real code did, for the films |

## The place on the taskbar

Windows 11 has no interface for a program that wants to stand in the taskbar. The widget is a child window of `Shell_TrayWnd` and has
to find free space itself.

1. **Where Start is.** UI Automation gives the button `StartButton`. When it does not answer in 2 s, the old hidden window `Start`
   is asked, which follows the visible button within a pixel.
2. **What stands on the left.** Of everything between the left edge and Start, the element with the right-most edge counts. No name is
   assumed, so a button that I do not know is respected too. Skipped are the widget itself, hidden elements, containers wider
   than half the taskbar and things that hang above it.
3. **What fits.** With 8 pixels free on both sides: the full widget, else the compact one without bars, else nothing.
4. **When it moves.** A new layout counts after two equal passes, so nothing jumps while icons slide. The search runs every 1.5 s and
   100 ms after the taskbar reports a move.

These rules are pure functions in `Petryk.Core/Taskbar/Geometry.cs`, tested without a taskbar.

UI Automation asks Explorer, and Explorer can hang. The search has its own thread and nobody waits for it. The window has its own
thread too: a child window that stops answering blocks the input of the whole taskbar. A watchdog looks at it, and when it stands
still, the program starts again with a separate window above the taskbar.

## The hare

`tools/sprites` turns text files into `atlas.png` with 10 frames of 32 x 24 pixels. `HareAnimator` has no timer, it says when it wants to be
asked again. `PixelBlit` enlarges a frame by whole numbers, so every pixel stays a square: 1 at 100 %, 2 at 125 % and 150 %. Text and bars
are drawn by WPF once and kept, one frame of the hare on them took about 28 us.

## The numbers

Two sources, the newer one wins:

- the status line of the assistant hands its limits to `petryk-tap`, which writes them into a file and can call another status line;
- otherwise the usage endpoint is asked, every 150 s, never twice in 60 s, with longer pauses after errors. The endpoint is not
  documented. The sign-in token is read from the file of the assistant at the moment of the request, it is never written, logged or
  renewed.

When a reset time has passed without new data, the widget shows "about 100 %". Numbers older than 15 minutes are dimmed.

## Memory and processor

![Memory and processor in 12 minutes with the live microphone](assets/live.png)

Measured on 6 December 2026 with both speech engines. The chart shows the private working set, the number that the Task Manager calls memory:
208 MB on average, 225 MB at most. What the process reserved for itself (private bytes) was 986 MB on average, up to 1005 MB, most of it not in
physical memory. Two findings decided how it is published
(`src/Petryk/Properties/PublishProfiles/win-x64.pubxml`):

1. Packing the native libraries into the exe makes Windows unpack them into a temporary folder, where another account of the computer
   could replace them. They lie next to the exe.
2. A compressed exe takes 10 to 70 MB more memory.

## Build

```bash
dotnet build                                   # everything, also on Linux: the Windows projects only run on Windows
dotnet test tests/Petryk.Core.Tests
dotnet test tests/Petryk.Tap.Tests
dotnet test tests/Petryk.Tests                 # Windows
dotnet publish src/Petryk -p:PublishProfile=win-x64
dotnet publish src/Petryk.Tap -c Release -r win-x64 -o artifacts/tap     # Windows, NativeAOT needs its C++ tools
```

Developer checks of the program: `--demo`, `--diagnostics`, `--print-usage`, `--dev-render <folder>`, `--dev-host-test`, `--mic-file <wav>`.
