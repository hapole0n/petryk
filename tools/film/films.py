"""Draws the moving pictures of the README from what the real code of the widget did.

    python tools/film/films.py [banner states windows animations place]

Input, in tools/film/data (made by record.sh):
  timeline.json   petryk-film timeline tests/data/calls.wav: words, speech, finger and every frame of the hare, with times
  place.json      petryk-film place: where the widget goes while the icons become more
  hare.rgba       petryk-film hare 64 60: the frames of the atlas on a taskbar of 60 px, enlarged by the blitter of the widget
The strip of the taskbar with its text is a screenshot from Windows 11 (docs/screenshots). Only the hare on it is replaced, by
the frame that the animator showed at that moment.
"""

import json
import sys
import wave as wavefile
from pathlib import Path

import numpy as np
from PIL import Image

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools" / "style"))
import okna as o  # noqa: E402
from okna import BLACK, GOLD, GREEN, NAVY, RED, TEAL, WHITE, Box  # noqa: E402
from ostre import Ostry, zapisz  # noqa: E402

DATA = ROOT / "tools" / "film" / "data"
SHOTS = ROOT / "docs" / "screenshots"
OUT = ROOT / "docs" / "assets"
SKY, DARK = (114, 192, 227), (24, 27, 34)


def hare_frames() -> dict[str, np.ndarray]:
    names = (DATA / "hare.names").read_text().split()
    raw = np.frombuffer((DATA / "hare.rgba").read_bytes(), np.uint8).reshape(len(names), 60, 64, 4)[:, 6:54]
    return dict(zip(names, raw))


HARE = hare_frames()


def find(strip: np.ndarray, finger: bool) -> tuple[int, int]:
    """Where the hare sits on a screenshot: the place at which one of the frames fits pixel for pixel. The screenshots with the
    finger show the drawing of 6 December, which has the same ears as the present one, so there only the ears are compared."""
    frames = [f for name, f in HARE.items() if name.startswith("finger") == finger]
    for y in range(4, 9):
        for x in range(120, 200):
            part = strip[y : y + 48, x : x + 64]
            for f in frames:
                m = f[..., 3] > 0
                if finger:
                    m = m.copy()
                    m[18:], m[:, :26] = False, False
                if (part[m] == f[m][:, :3]).all():
                    return x, y
    raise SystemExit("no hare on the screenshot")


class Strip:
    """A screenshot of the taskbar with the hare taken out; with(frame) puts another one in."""

    def __init__(self, name: str):
        self.im = np.asarray(Image.open(SHOTS / f"taskbar_demo_{name}.png").convert("RGB")).copy()
        self.x, self.y = find(self.im, "finger" in name)
        x0, x1 = self.x - 2, self.x + 66
        a = np.linspace(0, 1, x1 - x0)[None, :, None]
        self.im[:, x0:x1] = (self.im[:, x0 - 1 : x0] * (1 - a) + self.im[:, x1 : x1 + 1] * a).round()

    def show(self, frame: str) -> np.ndarray:
        im, f = self.im.copy(), HARE[frame]
        m = f[..., 3] > 0
        im[self.y : self.y + 48, self.x : self.x + 64][m] = f[m][:, :3]
        return im


def enlarge(a: np.ndarray, k: int) -> Image.Image:
    return Image.fromarray(a.repeat(k, 0).repeat(k, 1))


def at(steps: list[dict], t: float, key: str, first):
    value = first
    for s in steps:
        if s["t"] > t:
            break
        value = s[key]
    return value


def bubble(s: Ostry, x: int, y: int, text: str, tail: int) -> None:
    w = s.width(text, "leadb") + 20
    s.d.rounded_rectangle([x, y, x + w, y + 27], 6, fill=WHITE, outline=BLACK)
    s.d.polygon([(tail, y + 27), (tail + 14, y + 27), (tail - 4, y + 38)], fill=WHITE)
    s.d.line([(tail, y + 27), (tail - 4, y + 38), (tail + 14, y + 27)], fill=BLACK)
    s.text(x + 10, y + 6, text, "leadb", NAVY)


def banner() -> None:
    line = json.loads((DATA / "timeline.json").read_text())
    said = json.loads((ROOT / "tests" / "data" / "calls.json").read_text(encoding="utf-8"))
    with wavefile.open(str(ROOT / "tests" / "data" / "calls.wav")) as f:
        sound = np.frombuffer(f.readframes(f.getnframes()), "<i2") / 32768
    fps, n = 10, int(line["seconds"] * 10)
    wave = Box(312, 32, 512, 62)
    step = len(sound) / wave.w
    peaks = np.array([np.abs(sound[int(i * step) : int((i + 1) * step)]).max() for i in range(wave.w)])
    px = lambda t: wave.x + int(t / line["seconds"] * wave.w)  # noqa: E731
    strip = Strip("1_normal")
    base = Ostry(840, 306)
    c = base.window(8, 10, 290, 258, "petryk", "hare", menu=["File", "View", "Help"], status=["C#, .NET 10, WPF", "name heard offline"])
    base.text(c.x + 10, c.y + 4, "Petryk", "h1", NAVY)
    base.lines(c.x + 11, c.y + 50, ["A hare in the Windows taskbar.", "It shows how much of a usage", "limit is left and raises a finger", "when it hears its name."], "lead", step=19)
    for i, (icon, text) in enumerate([("chart", "237 of 320 test calls heard"), ("clock", "2 false alarms in 2 hours"), ("lock", "the sound never leaves the computer")]):
        base.icon(icon, c.x + 11, c.b - 62 + i * 20, 16)
        base.text(c.x + 34, c.b - 60 + i * 20, text, "ui")
    base.window(304, 10, 528, 112, "calls.wav, what the microphone hears", "scope")
    base.window(304, 128, 528, 140, "taskbar, enlarged", "hare")
    frames = []
    for i in range(n):
        t = i / fps
        s = base.copy()
        s.rect(wave, o.SCOPE)
        for a, b in zip(line["speech"][::2], line["speech"][1::2]):
            if a["t"] < t:
                s.rect(Box(px(a["t"]), wave.y, max(1, px(min(t, b["t"])) - px(a["t"])), wave.h), (12, 44, 56))
        mid, fooled = wave.y + wave.h // 2, False
        for k in range(px(t) - wave.x):
            h = max(1, int(peaks[k] * 54))
            s.d.line([(wave.x + k, mid - h // 2), (wave.x + k, mid + h // 2)], fill=GREEN)
        for w in line["words"]:
            if w["t"] <= t:
                right = any(x["call"] and x["start"] <= w["t"] <= x["end"] + 1 for x in said)
                color, label = (GOLD, "name") if right else (RED, "fooled")
                s.d.line([(px(w["t"]), wave.y), (px(w["t"]), wave.b - 1)], fill=color, width=2)
                s.text(px(w["t"]) + 5, wave.y + 1, label, "uib", color)
                fooled = not right
        s.d.line([(px(t), wave.y), (px(t), wave.b - 1)], fill=WHITE)
        up = at(line["finger"], t, "on", False)
        state = "quiet" if not at(line["speech"], t, "on", False) else "somebody speaks, no name yet"
        if up:
            state = "a similar word, a false alarm" if fooled else "heard its name, finger up"
        s.text(312, 101, state, "ui")
        for a, b in zip(line["finger"][::2], line["finger"][1::2]):
            if a["t"] < t:
                s.rect(Box(px(a["t"]), 97, max(1, px(min(t, b["t"])) - px(a["t"])), 4), GOLD)
        s.text(824, 101, f"{t:4.1f} s", "ui", anchor="ra")
        picture = strip.show(at(line["frames"], t, "frame", "head_0"))[:, 152:498]
        room = Box(309, 156, 518, 102)
        s.rect(room, TEAL)
        s.foto(Box(309, 168, 518, 90), enlarge(picture, 3).crop((0, 0, 1036, 180)))
        now = next((x for x in said if x["start"] - 0.1 <= t <= x["end"] + 0.9), None)
        if now:
            bubble(s, 446, 152, now["text"], 460)
        s.taskbar([("hare", "petryk"), ("scope", "calls.wav"), ("hare", "taskbar")], "26.12.2026", active=2 if up else 1)
        frames.append(s.gotowa())
    print("banner", zapisz(frames, OUT / "banner.webp", 1000 // fps, quality=80), len(frames))


def states() -> None:
    texts = [("1_normal", "42 % and 69 % left", "The bars and numbers show what is left, the arrow says when the window starts again."),
             ("2_amber", "20 % left or less: amber", "Only the row that runs low changes its colour."),
             ("3_red_finger", "5 % left or less: red", "The finger is up here because the name was said."),
             ("4_stale", "Old data: dimmed", "No answer for more than 15 minutes, so the numbers go pale."),
             ("5_assumed_finger", "The window has started again", "No fresh number yet: about 100 %, marked with a wave sign."),
             ("6_no_5h", "One of the two is missing", "A dash and no bar, which is not the same as 0 %.")]
    order = ["head_0"] * 8 + ["head_blink_0", "head_blink_1", "head_blink_0"] + ["head_0"] * 8 + ["head_ear"] * 3 + ["head_0"] * 4
    raised = ["to_finger_0", "to_finger_1"] + ["finger_0"] * 6 + ["finger_1", "finger_2"] * 6 + ["finger_0"] * 6
    frames = []
    for name, title, text in texts:
        strip = Strip(name)
        for f in raised if "finger" in name else order:
            s = Ostry(840, 210)
            c = s.window(10, 10, 820, 190, "taskbar of Windows 11, screenshots of the demo mode", "hare", status=["125 %, 60 pixels high", "the text was drawn by WPF, the hare on it moves as the animator moves it"])
            s.foto(Box(c.x + 26, c.y + 8, 760, 60), enlarge(strip.show(f), 2))
            s.text(c.x + 26, c.y + 78, title, "h2", NAVY)
            s.text(c.x + 26, c.y + 107, text, "lead")
            frames.append(s.gotowa())
    print("states", zapisz(frames, OUT / "states.webp", 110, quality=86))


def windows() -> None:
    popup, menu = (Image.open(f).convert("RGB") for f in (SHOTS / "popup.png", ROOT / "docs" / "acceptance" / "menu.png"))
    mic = Image.open(ROOT / "docs" / "acceptance" / "4b_mictest_kws_event_speech.png").convert("RGB")
    s = Ostry(840, 246)
    c = s.window(8, 8, 226, 222, "a click", "hare")
    s.foto(Box(c.x + 3, c.y + 6, 211, 156), popup.crop((0, 0, 422, 312)))
    s.text(c.x + 4, c.y + 171, "Exact times until the reset", "ui")
    c = s.window(242, 8, 226, 222, "the right button", "hare")
    s.foto(Box(c.x + 3, c.y + 6, 211, 122), menu.crop((152, 56, 574, 300)))
    s.text(c.x + 4, c.y + 137, "Menu on 6 December. The line", "ui")
    s.text(c.x + 4, c.y + 151, "\"Microphone on\" was added later.", "ui")
    c = s.window(476, 8, 356, 222, "microphone test", "scope")
    s.foto(Box(c.x + 3, c.y + 6, 340, 64), mic.crop((22, 172, 702, 300)))
    s.foto(Box(c.x + 3, c.y + 78, 340, 52), mic.crop((22, 446, 702, 550)))
    s.text(c.x + 4, c.y + 139, "Level of the microphone and every moment at which", "ui")
    s.text(c.x + 4, c.y + 153, "the detector heard the name. Here from a WAV file.", "ui")
    Image.fromarray(s.gotowa()).save(OUT / "windows.png", optimize=True)
    print("windows")


def animations() -> None:
    atlas = json.loads((ROOT / "assets" / "sprites" / "atlas.json").read_text())["animations"]
    notes = {"head_idle": "waits", "head_blink": "every 3 to 8 s", "head_ear": "every 20 to 40 s", "head_nose": "every 15 to 30 s",
             "to_finger": "heard its name", "finger_idle": "while you talk", "to_head": "3 s after you stop"}
    after = {"to_finger": "finger_0", "finger_idle": "finger_0"}
    length = 3600
    frames = []
    for t in range(0, length, 90):
        s = Ostry(840, 330)
        c = s.window(10, 10, 820, 310, "atlas.png, all 7 animations", "hare", status=["10 frames of 32 x 24 pixels", "no frame is shorter than 84 ms"])
        for i, (name, a) in enumerate(atlas.items()):
            x, y = c.x + 8 + (i % 4) * 202, c.y + 6 + (i // 4) * 126
            left, frame = t - (0 if a["loop"] else 700), None
            total = sum(f["ms"] for f in a["frames"])
            if a["loop"]:
                left %= total
            for f in a["frames"]:
                if 0 <= left < f["ms"]:
                    frame = f["frame"]
                left -= f["ms"]
            if frame is None:
                frame = ("finger_0" if name == "to_head" else "head_0") if t < 700 else after.get(name, "head_0")
            cell = np.full((184, 380, 3), DARK, np.uint8)
            big = HARE[frame].repeat(3, 0).repeat(3, 1)
            m = big[..., 3] > 0
            cell[20:164, 94:286][m] = big[m][:, :3]
            s.foto(Box(x, y, 190, 92), Image.fromarray(cell))
            s.text(x, y + 95, name, "uib", NAVY)
            s.text(x + 190, y + 95, notes[name], "ui", anchor="ra")
        frames.append(s.gotowa())
    print("animations", zapisz(frames, OUT / "animations.webp", 90, quality=88))


def place() -> None:
    d = json.loads((DATA / "place.json").read_text())
    # Both modes as WPF drew them on Windows 11, on a crop of its taskbar: rows of 60 px, 68 apart, centred in 684 px.
    sheet = np.asarray(Image.open(ROOT / "docs" / "acceptance" / "recheck_sheet_dark_60.png").convert("RGB"))
    drawn = {mode: sheet[8 + row * 68 :][:60, 190 + (684 - d[mode]) // 2 :][:, : d[mode]] for mode, row in (("full", 0), ("compact", 8))}
    k = 776 / d["tray"]
    frames, times = [], []
    for step in d["steps"]:
        s = Ostry(840, 208)
        c = s.window(10, 10, 820, 188, "where is room for the hare", "hare", status=[f"{step['icons']} icons", f"free: {step['gap'][1] - step['gap'][0]} px",
                     {"Full": f"full widget, {d['full']} px", "Compact": f"no room for bars: compact, {d['compact']} px", "Hidden": "too narrow: hidden"}[step["fit"]]])
        x0, y = c.x + 18, c.y + 46
        s.rect(Box(x0, y, 776, 40), DARK)
        g0, g1 = (x0 + int(v * k) for v in step["gap"])
        for x in range(g0, g1, 6):
            s.d.line([(x, y + 44), (x + 2, y + 44)], fill=NAVY, width=2)
        s.text(g0, y + 50, f"free space, {d['margin']} px stay empty on both sides", "ui", NAVY)
        if step["widgets"]:
            s.rect(Box(x0 + 5, y + 6, int(d["weather"] * k) - 4, 28), (52, 60, 74))
            s.text(x0 + 12, y + 13, "weather", "ui", WHITE)
        for i in range(step["icons"]):
            x = x0 + int((step["start"] + i * d["icon"]) * k)
            s.rect(Box(x + 3, y + 11, 17, 17), SKY if i == 0 else [(196, 118, 34), (46, 160, 90), (122, 59, 150), (208, 32, 32), (128, 128, 128)][i % 5])
        s.text(x0 + int(step["start"] * k), y - 16, "Start", "ui")
        if step["x"] is not None:
            w = step["width"]
            box = Box(x0 + int(step["x"] * k), y + 4, int(w * k), 32)
            s.foto(box, Image.fromarray(drawn[step["fit"].lower()]).resize((2 * box.w, 2 * box.h), Image.LANCZOS))
            s.d.rectangle([box.x - 1, box.y - 1, box.r, box.b], outline=GOLD)
        s.text(c.x + 18, c.y + 8, "The icons in the middle grow, the weather button appears, the widget moves after two equal passes.", "ui")
        frames.append(s.gotowa())
        times.append(160 if step["pass"] == 1 else 420)
    print("place", zapisz(frames, OUT / "place.webp", times, quality=86))


if __name__ == "__main__":
    for name in sys.argv[1:] or ["banner", "states", "windows", "animations", "place"]:
        {"banner": banner, "states": states, "windows": windows, "animations": animations, "place": place}[name]()
