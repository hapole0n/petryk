#!/usr/bin/env python3
"""Build the hare sprite atlas (atlas.png + atlas.json) from text pixel maps.

Reads every *.txt frame file and animations.json in --src, validates them and
writes atlas.png and atlas.json to --out. Nothing is written if validation
fails. File formats: see FORMAT.md next to this script.
"""
import argparse
import json
import re
import sys
from pathlib import Path

from PIL import Image

ROOT = Path(__file__).resolve().parents[2]
DEFAULT_SRC = ROOT / "assets" / "sprites" / "src"
DEFAULT_OUT = ROOT / "assets" / "sprites"

W, H = 32, 24  # fixed frame size: contract with the app
PALETTE = {  # char -> RGBA
    ".": (0, 0, 0, 0),
    "0": (0x0E, 0x17, 0x2A, 255),  # deep navy: outline, pupil
    "1": (0x26, 0x55, 0x87, 255),
    "2": (0x4C, 0x79, 0xA8, 255),
    "3": (0x63, 0xA6, 0xC8, 255),
    "4": (0x72, 0xC0, 0xE3, 255),
    "5": (0x81, 0xD1, 0xF3, 255),
    "6": (0x8F, 0xE0, 0xFC, 255),
    "7": (0xC2, 0xF9, 0xFF, 255),  # highlight
}
MIN_MS = 84  # every frame lasts >= 84 ms, i.e. <= 12 fps
REQUIRED = {  # animation the app plays -> its loop flag
    "head_idle": True, "head_blink": False, "head_ear": False, "head_nose": False,
    "to_finger": False, "finger_idle": True, "to_head": False,
}
COLS, GUTTER = 8, 1  # 1 px transparent gutter: sampling a cell can never bleed into its neighbour
HEADER = re.compile(r"=\s*frame\s+([A-Za-z0-9_][A-Za-z0-9_.-]*)\s*")


class SpriteError(Exception):
    """Validation failure; the message holds one error per line."""


def parse_file(path):
    """Parse one text map file -> ([(name, header line no, rows)], [errors])."""
    frames, errors = [], []
    try:
        text = path.read_text(encoding="utf-8-sig")
    except (OSError, UnicodeDecodeError) as e:
        return frames, [f"{path}: cannot read as UTF-8 text: {e}"]
    cur = None  # (name, header line no, rows) of the frame being read

    def finish():
        if cur and len(cur[2]) < H:
            errors.append(f"{path}:{cur[1]}: frame '{cur[0]}' row {len(cur[2]) + 1} col 1: "
                          f"missing row (frame has {len(cur[2])} rows, expected {H})")

    for n, raw in enumerate(text.splitlines(), 1):
        line = raw.rstrip()
        if not line or line.startswith("#"):
            continue
        if line.startswith("="):
            finish()
            m = HEADER.fullmatch(line)
            if m:
                cur = (m.group(1), n, [])
                frames.append(cur)
            else:
                errors.append(f"{path}:{n}: bad header {ascii(line)}, expected '= frame <name>' "
                              "(name: letters, digits, _ . -)")
                cur = ("?", n, [])  # swallow its rows so one typo gives one error
            continue
        if cur is None:
            errors.append(f"{path}:{n}: pixel row before the first '= frame <name>' header")
            continue
        rows = cur[2]
        rows.append(line)
        where = f"{path}:{n}: frame '{cur[0]}' row {len(rows)}"
        if len(rows) > H:
            if len(rows) == H + 1:
                errors.append(f"{where} col 1: extra row (a frame has exactly {H} rows)")
            continue
        bad = [c for c, ch in enumerate(line, 1) if ch not in PALETTE]
        if bad:
            more = f", {len(bad) - 1} more in this row" if len(bad) > 1 else ""
            errors.append(f"{where} col {bad[0]}: invalid char {ascii(line[bad[0] - 1])} "
                          f"(allowed: {''.join(PALETTE)}){more}")
        if len(line) != W:
            errors.append(f"{where} col {min(len(line), W) + 1}: row has {len(line)} chars, expected {W}")
    finish()
    return frames, errors


def load_frames(src):
    """Parse src/*.txt -> {name: rows}, ordered by file name, then by position in the file."""
    files = sorted(Path(src).glob("*.txt"))
    if not files:
        raise SpriteError(f"{src}: no *.txt frame files")
    frames, defined, errors = {}, {}, []
    for path in files:
        parsed, errs = parse_file(path)
        errors += errs
        for name, n, rows in parsed:
            if name in frames:
                errors.append(f"{path}:{n}: frame '{name}' already defined at {defined[name]}")
            else:
                frames[name], defined[name] = rows, f"{path}:{n}"
    if errors:
        raise SpriteError("\n".join(errors))
    return frames


def load_animations(src, frames):
    """Read src/animations.json and validate it against the parsed frames."""
    path = Path(src) / "animations.json"
    try:
        anims = json.loads(path.read_text(encoding="utf-8-sig"))
    except (OSError, ValueError) as e:
        raise SpriteError(f"{path}: {e}") from None
    if not isinstance(anims, dict):
        raise SpriteError(f'{path}: top level must be an object {{"<animation>": {{...}}}}')
    errors = [f"{path}: missing required animation '{a}'" for a in REQUIRED if a not in anims]
    for name, a in anims.items():
        where = f"{path}: animation '{name}'"
        if not (isinstance(a, dict) and set(a) == {"loop", "frames"} and isinstance(a["loop"], bool)
                and isinstance(a["frames"], list) and a["frames"]):
            errors.append(f'{where}: expected {{"loop": true|false, "frames": [...]}} with at least one frame')
            continue
        if REQUIRED.get(name, a["loop"]) != a["loop"]:
            errors.append(f"{where}: loop must be {str(REQUIRED[name]).lower()}")
        for i, f in enumerate(a["frames"], 1):
            fw = f"{where} frame #{i}"
            if not (isinstance(f, dict) and set(f) == {"frame", "ms"}):
                errors.append(f'{fw}: expected {{"frame": "<name>", "ms": <int>}}')
                continue
            if not (isinstance(f["frame"], str) and f["frame"] in frames):
                errors.append(f"{fw}: unknown frame {ascii(f['frame'])}")
            if type(f["ms"]) is not int or f["ms"] < MIN_MS:
                errors.append(f"{fw}: ms must be an integer >= {MIN_MS} (<= 12 fps), got {ascii(f['ms'])}")
    if errors:
        raise SpriteError("\n".join(errors))
    return anims


def frame_image(rows):
    """Text rows -> RGBA image with exact palette colours."""
    return Image.frombytes("RGBA", (W, H), b"".join(bytes(PALETTE[ch]) for row in rows for ch in row))


def build(src, out):
    """Validate src, then write atlas.png + atlas.json into out. Returns the atlas.json document."""
    frames = load_frames(src)
    anims = load_animations(src, frames)
    cols = min(COLS, len(frames))
    rows = -(-len(frames) // cols)
    atlas = Image.new("RGBA", (cols * (W + GUTTER) - GUTTER, rows * (H + GUTTER) - GUTTER))  # transparent
    rects = {}
    for i, (name, pixels) in enumerate(frames.items()):
        x, y = i % cols * (W + GUTTER), i // cols * (H + GUTTER)
        atlas.paste(frame_image(pixels), (x, y))
        rects[name] = {"x": x, "y": y, "w": W, "h": H}
    doc = {"version": 1, "frameWidth": W, "frameHeight": H, "image": "atlas.png",
           "frames": rects, "animations": anims}
    out = Path(out)
    out.mkdir(parents=True, exist_ok=True)
    atlas.save(out / "atlas.png")
    (out / "atlas.json").write_text(json.dumps(doc, indent=2) + "\n", encoding="utf-8", newline="\n")
    return doc


def main(argv=None):
    p = argparse.ArgumentParser(description="Build atlas.png + atlas.json from text pixel maps (see FORMAT.md).")
    p.add_argument("--src", type=Path, default=DEFAULT_SRC,
                   help="directory with *.txt frames and animations.json (default: %(default)s)")
    p.add_argument("--out", type=Path, default=DEFAULT_OUT, help="output directory (default: %(default)s)")
    args = p.parse_args(argv)
    try:
        doc = build(args.src, args.out)
    except SpriteError as e:
        print(f"{e}\nbuild failed: {str(e).count(chr(10)) + 1} error(s), nothing written", file=sys.stderr)
        return 1
    print(f"{len(doc['frames'])} frames, {len(doc['animations'])} animations -> "
          f"{args.out / 'atlas.png'}, {args.out / 'atlas.json'}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
