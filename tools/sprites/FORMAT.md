# Sprite text-map format

The hare is drawn as plain-text pixel maps. `build_atlas.py` validates them and packs
them into one PNG atlas plus JSON metadata, which the app loads.

```
assets/sprites/src/        default --src
  *.txt                    frames: one file per animation or set, one or more frames each
  animations.json          which frames each animation plays, and for how long
assets/sprites/            default --out
  atlas.png, atlas.json    build output, used by the app
```

## Palette

One character per pixel. Monochrome blue "screen pixel" look: dark-blue shadows,
light-blue mid tones, near-white highlights.

| Char | Colour | Use |
|---|---|---|
| `.` | transparent | background |
| `0` | `#0e172a` | deep navy: 1 px outline, pupil |
| `1` | `#265587` | darkest shadow |
| `2` | `#4c79a8` | shadow |
| `3` | `#63a6c8` | dark mid tone |
| `4` | `#72c0e3` | mid tone |
| `5` | `#81d1f3` | light mid tone |
| `6` | `#8fe0fc` | light |
| `7` | `#c2f9ff` | highlight |

## Frame files (`*.txt`)

- A line `= frame <name>` starts a frame. Names use letters, digits, `_`, `.` and `-`,
  and must be unique across all files.
- Exactly **24 rows** of exactly **32 palette characters** follow. Row 1 is the top row,
  column 1 the left column.
- Lines that start with `#` are comments. Blank lines and trailing spaces are ignored.
  Leading spaces are not: a space is not a palette character.
- UTF-8 text; a BOM is accepted.
- The atlas packs frames in file-name order, then in order within each file. Read
  positions from `atlas.json`; never compute them.

Example (an early placeholder `head_0`; a frame is always 24 rows of 32 characters):

```
# Hare head in profile, facing left.
= frame head_0
.............0660......0........
.............06460...0060.......
............064430..066460......
............064430.0644230......
............0644300644220.......
...........06444306442230.......
...........0644430642230........
...........0644306422230........
...........060000642230.........
..........000666600030..........
.........066644446660...........
........06444444744460..........
......00644704444444460.........
.....066444004444444420.........
....0644444444444444420.........
...01244444444444444420.........
66.06444444444444444420.........
..6662444444444444444460........
....062444444444444444460.......
..66.06222244444444444420.......
66....0000064444444444420.......
...........0624444444220........
............00622222200.........
..............0000000...........
```

## `animations.json`

A JSON object that maps each animation name to its loop flag and frame list:

```json
{
  "head_idle":  {"loop": true,  "frames": [{"frame": "head_0", "ms": 1000}]},
  "head_blink": {"loop": false, "frames": [{"frame": "head_blink", "ms": 140}]}
}
```

- Each animation has exactly two keys: `loop` (true or false) and `frames` (a non-empty list).
- Each frame entry has exactly two keys: `frame` (a frame name from the `*.txt` files)
  and `ms` (an integer, at least **84**, i.e. at most 12 fps).
- A frame can be used by several animations. Extra animations are allowed and are
  copied to `atlas.json` as they are.
- The app needs these animations, with these loop flags:

| Animation | Loop | When the app plays it |
|---|---|---|
| `head_idle` | true | normal state (hare head in profile) |
| `head_blink` | false | from `head_idle`, every 3-8 s at random; then back to `head_idle` |
| `head_ear` | false | from `head_idle` now and then: ear twitch; then `head_idle` |
| `head_nose` | false | from `head_idle` now and then: nose wiggle; then `head_idle` |
| `to_finger` | false | word heard: head to raised finger (2-3 frames or a quick pop); then `finger_idle` |
| `finger_idle` | true | while the finger is up: slight finger sway |
| `to_head` | false | finger back to head; then `head_idle` |

A one-shot animation does not have to end on the idle frame: after its last frame has
been shown for its `ms`, the app switches to the next loop.

## Output

`atlas.png`: RGBA, exact palette colours, alpha only 0 or 255. Frames sit on a grid of
up to 8 columns with a 1 px transparent gutter.

`atlas.json`:

```json
{
  "version": 1,
  "frameWidth": 32,
  "frameHeight": 24,
  "image": "atlas.png",
  "frames": {
    "head_0": {"x": 0, "y": 0, "w": 32, "h": 24}
  },
  "animations": {
    "head_idle": {"loop": true, "frames": [{"frame": "head_0", "ms": 1000}]}
  }
}
```

`animations` is `animations.json` after validation. `image` is relative to `atlas.json`.
The app shows frames at an integer scale with nearest-neighbour sampling: x1 at 100 %,
x2 at 125 % and 150 % display scaling.

## Errors

The build checks everything before it writes anything. Each problem is one line that
names the file, line, frame, row and column; the exit code is 1:

```
...\src\head.txt:8: frame 'head_0' row 2 col 7: invalid char 'x' (allowed: .01234567)
...\src\head.txt:12: frame 'head_0' row 6 col 32: row has 31 chars, expected 32
...\src\head.txt:31: frame 'head_1' row 23 col 1: missing row (frame has 22 rows, expected 24)
build failed: 3 error(s), nothing written
```

Once the frames are valid, `animations.json` is checked the same way, for example:

```
...\src\animations.json: animation 'head_blink' frame #1: ms must be an integer >= 84 (<= 12 fps), got 50
```
