#!/usr/bin/env python3
"""Render a sprite preview sheet from text pixel maps.

The sheet shows the two style references, every frame at x8 on three
backgrounds, and actual-size strips (x2, x1) pasted into the real taskbar
screenshot and into a light-theme mock. --gif also writes every animation as
an animated GIF at x4 (sprites_anim_<animation>.gif). See README.md next to this script.
"""
import argparse
import sys
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

from build_atlas import DEFAULT_SRC, H, ROOT, W, SpriteError, frame_image, load_animations, load_frames

REFERENCES = [ROOT / "reference" / "style_hare_head.png", ROOT / "reference" / "style_rabbit_finger.png"]
TASKBAR = ROOT / "docs" / "recon" / "taskbar_now.png"  # physical 1920x60 screenshot at 125 % scaling
GAP_RIGHT = 684  # Start button's left edge in TASKBAR: x < 684 is free (docs/recon/taskbar_summary.txt)
STRIP_W = 760  # strip crop: the free gap plus the Start button, for scale
BACKGROUNDS = [("#16223a reference navy", (0x16, 0x22, 0x3A)),
               ("#1c2028 dark taskbar", (0x1C, 0x20, 0x28)),
               ("#eef0f4 light taskbar", (0xEE, 0xF0, 0xF4))]
# One-shot animations hand over to these loops in the app; GIFs append the loop so the motion reads in context.
NEXT = {"head_blink": "head_idle", "head_ear": "head_idle", "head_nose": "head_idle",
        "to_finger": "finger_idle", "to_head": "head_idle"}
SHEET_BG, INK = (0x0B, 0x0D, 0x12), (0xC8, 0xCE, 0xD8)
M, GAP, LABEL, REF_H, ZOOM, COLS = 16, 12, 18, 200, 8, 6
FONT = ImageFont.load_default(size=13)


def scale(img, k):
    return img.resize((img.width * k, img.height * k), Image.Resampling.NEAREST)


def flatten(img, color):
    """RGBA sprite onto a solid colour; alpha is 0/255, so colours stay exact."""
    bg = Image.new("RGB", img.size, color)
    bg.paste(img, mask=img)
    return bg


def strips(sprites):
    """[(label, strip)]: sprites at actual size x2 and x1 in the taskbar's free gap, dark and light."""
    dark = Image.open(TASKBAR).convert("RGB")
    dark = dark.crop((0, 0, STRIP_W, dark.height))
    light = Image.new("RGB", dark.size, BACKGROUNDS[2][1])
    ImageDraw.Draw(light).line([(0, 0), (STRIP_W, 0)], fill=(0xD5, 0xD8, 0xDE))  # light taskbar's top border
    out = []
    for theme, bar in (("docs/recon/taskbar_now.png (dark, 125 %)", dark), ("light-theme mock", light)):
        for k in (2, 1):
            strip, x = bar.copy(), 8
            for s in sprites:
                if x + W * k > GAP_RIGHT - 8:  # gap is full: continue on a fresh strip
                    out.append((f"x{k} on {theme}", strip))
                    strip, x = bar.copy(), 8
                big = scale(s, k)
                strip.paste(big, (x, (bar.height - big.height) // 2), big)
                x += big.width + 4
            out.append((f"x{k} on {theme}", strip))
    return out


def sheet(frames, title):
    names, sprites = list(frames), [frame_image(rows) for rows in frames.values()]
    refs = []
    for p in REFERENCES:
        im = Image.open(p).convert("RGB")
        refs.append((p.name, im.resize((round(im.width * REF_H / im.height), REF_H), Image.Resampling.LANCZOS)))
    cols = min(COLS, len(sprites))
    tw, th = W * ZOOM, H * ZOOM
    section_h = LABEL + -(-len(sprites) // cols) * (LABEL + th + GAP) + GAP
    gx = M + max(im.width for _, im in refs) + 2 * M  # x of the frame grids
    top = M + LABEL + GAP
    sy = top + max(len(refs) * (LABEL + REF_H + GAP), len(BACKGROUNDS) * section_h)  # y of the strips
    actual = strips(sprites)
    width = max(gx + cols * (tw + GAP), M + STRIP_W) + M
    height = sy + LABEL + len(actual) * (LABEL + actual[0][1].height + GAP) + M
    img = Image.new("RGB", (width, height), SHEET_BG)
    d = ImageDraw.Draw(img)
    d.text((M, M), title, font=FONT, fill=INK)
    y = top
    for name, im in refs:
        d.text((M, y), f"reference: {name}", font=FONT, fill=INK)
        img.paste(im, (M, y + LABEL))
        y += LABEL + REF_H + GAP
    for i, (label, color) in enumerate(BACKGROUNDS):
        y = top + i * section_h
        d.text((gx, y), f"x{ZOOM} on {label}", font=FONT, fill=INK)
        for j, (name, s) in enumerate(zip(names, sprites)):
            x, ty = gx + j % cols * (tw + GAP), y + LABEL + j // cols * (LABEL + th + GAP)
            d.text((x, ty), name, font=FONT, fill=INK)
            img.paste(flatten(scale(s, ZOOM), color), (x, ty + LABEL))
    d.text((M, sy), "actual size, 1 image px = 1 screen px: x2 at 125 % and 150 %, x1 at 100 %", font=FONT, fill=INK)
    y = sy + LABEL
    for label, strip in actual:
        d.text((M, y), label, font=FONT, fill=INK)
        img.paste(strip, (M, y + LABEL))
        y += LABEL + strip.height + GAP
    return img


def gifs(frames, anims, out_dir):
    """Write sprites_anim_<animation>.gif at x4 on the dark taskbar colour. Every GIF loops, for viewing."""
    for name, a in anims.items():
        seq = a["frames"] + (anims[NEXT[name]]["frames"] if not a["loop"] and NEXT.get(name) in anims else [])
        imgs = [flatten(scale(frame_image(frames[f["frame"]]), 4), BACKGROUNDS[1][1]) for f in seq]
        imgs[0].save(out_dir / f"sprites_anim_{name}.gif", save_all=True, append_images=imgs[1:],
                     duration=[f["ms"] for f in seq], loop=0)
    return out_dir / "sprites_anim_*.gif"


def main(argv=None):
    p = argparse.ArgumentParser(description="Render a sprite preview sheet (see README.md).")
    p.add_argument("--src", type=Path, default=DEFAULT_SRC, help="directory with *.txt frames (default: %(default)s)")
    p.add_argument("--out", type=Path, default=ROOT / "docs" / "sprites_preview.png",
                   help="preview PNG to write (default: %(default)s)")
    p.add_argument("--gif", action="store_true",
                   help="also write every animation (needs animations.json) as an x4 GIF, "
                        "sprites_anim_<animation>.gif next to the preview PNG")
    args = p.parse_args(argv)
    try:
        frames = load_frames(args.src)
        anims = load_animations(args.src, frames) if args.gif else None
    except SpriteError as e:
        print(f"{e}\npreview failed", file=sys.stderr)
        return 1
    args.out.parent.mkdir(parents=True, exist_ok=True)
    sheet(frames, f"{args.src} - {len(frames)} frames").save(args.out)
    print(f"preview -> {args.out}")
    if anims:
        print(f"gifs -> {gifs(frames, anims, args.out.parent)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
