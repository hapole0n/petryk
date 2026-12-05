# Sprite tools

Development tools that turn the hare's text pixel maps into the atlas the app loads.
They need Python 3.13 and Pillow; the app itself never runs Python.

| File | What it does |
|---|---|
| `build_atlas.py` | validates `assets/sprites/src/` and writes `assets/sprites/atlas.png` + `atlas.json` |
| `preview.py` | renders a preview sheet (and, with `--gif`, one GIF per animation) |
| `test_sprites.py` | self-checks for the parser and the atlas contract |
| `FORMAT.md` | text-map format, palette, `animations.json`, output contract |
| `requirements.txt` | Pillow 13.0.0, pinned by version and wheel hash |

Commands below run from the repository root in PowerShell.

## Setup (once)

```powershell
python -m venv tools\sprites\.venv
tools\sprites\.venv\Scripts\python -m pip install --require-hashes -r tools\sprites\requirements.txt
```

`.venv` is gitignored. Download details are in `docs/THIRD_PARTY.md`.

## Edit

- Frames: `assets/sprites/src/*.txt`. Each frame is a `= frame <name>` line, then 24 rows of
  32 characters from the palette `.01234567` (`.` transparent, `0` navy outline, `1`-`6`
  dark to light blue, `7` highlight). Use a monospace font.
- Timing: `assets/sprites/src/animations.json`. The app needs `head_idle`, `head_blink`,
  `head_ear`, `head_nose`, `to_finger`, `finger_idle` and `to_head`; every frame lasts at
  least 84 ms.
- Full rules: `FORMAT.md`.

The frames are the final hare: `1_head.txt` (head in profile, blink, ear twitch, nose
wiggle) and `2_finger.txt` (raised finger, transitions, finger sway). Every frame is
`head_0` plus a small patch, so the parts that do not move stay pixel-identical: when you
edit `head_0`, copy the change into the other frames. The finger frames use the same head
moved 2 px right, and the paw keeps a 1 px gap to the muzzle. A tone-1 rim on the lit
top and left edges keeps the silhouette readable on a light taskbar. The build refuses a
frame name that two files define. Earlier candidates are kept in
`assets/sprites/candidates/` (not built).

## Build

```powershell
tools\sprites\.venv\Scripts\python tools\sprites\build_atlas.py [--src DIR] [--out DIR]
```

Defaults: `--src assets/sprites/src`, `--out assets/sprites`. If anything is invalid, the
build lists every problem with file, line, frame, row and column, writes nothing and exits
with code 1.

## Preview

```powershell
tools\sprites\.venv\Scripts\python tools\sprites\preview.py [--src DIR] [--out PNG] [--gif]
```

Default `--out` is `docs/sprites_preview.png`. The sheet shows:

- left: the two style references from `reference/`, about 200 px tall;
- right: every frame at x8 on the reference navy `#16223a`, a dark taskbar `#1c2028` and
  a light taskbar `#eef0f4`, each labelled with its frame name;
- bottom: actual size (1 image px = 1 screen px). Frames at x2 (125 % and 150 % scaling) and
  x1 (100 %), pasted into the free gap of the real taskbar screenshot
  `docs/recon/taskbar_now.png` (1920 x 60, 125 %, left of the Start button at x = 684) and
  into a light-theme mock.

Open the sheet at 100 % zoom: the bottom strips are only true to size there.

The preview reads only the `*.txt` files, so a half-finished set still renders.
`--gif` also reads `animations.json` and writes `sprites_anim_<animation>.gif` at x4 next
to the sheet, for example `docs/sprites_anim_head_blink.gif`. Every GIF loops, and a
one-shot animation is followed by the loop the app returns to, so the motion is shown in
context.

## Test

```powershell
tools\sprites\.venv\Scripts\python -m unittest discover -s tools\sprites -v
```

The tests also check that the frames in `assets/sprites/src/` are valid.
