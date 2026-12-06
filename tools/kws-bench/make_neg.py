"""Negative corpus for the KWS benchmark: corpus/neg/<step>/... and corpus/neg/manifest.jsonl.

  .venv\\Scripts\\python -I make_neg.py [hard] [ordinary] [music] [noise] [streams]    (no argument: all, in order)

  hard      texts/hard_negatives.txt: the main words ("spec": every phrase x every voice of the language)
            and extra confusables ("extra": one clip per voice, at least 8 per word)
  ordinary  texts/ordinary_<lang>.txt: every sentence by 2 voices of its language
  music     6 x 60 s, procedural: chord pad, bass, melody (often a vowel-like "singing" lead), drums
  noise     white/pink/brown noise, fan hum, keyboard, dishes, TV babble (3 or 5 ordinary-speech tracks mixed)
  streams   3 x 24 min: speech turns (ordinary + some hard negatives) over beds of music/babble/noise/quiet,
            natural gaps, a room-noise floor; <name>.segments.jsonl gives every event's start and end

Each step empties its folder, refills it and writes <folder>/index.jsonl; manifest.jsonl joins all index files
and the run ends with a format check and minutes per category. noise and streams reuse the hard/ordinary clips,
so run those first. Everything is seeded, but Piper's durations are random (noise_w): speech, and the stream
layouts built from it, are not bit-exact between rebuilds.
"""

import json
import re
import shutil
import sys
import time
import wave
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))  # python -I leaves the script folder off sys.path
import synth  # noqa: E402

NEG = HERE / "corpus" / "neg"
TEXTS = HERE / "texts"
RATE = synth.RATE
LANGS = ("uk", "pl", "ru", "en")
STEPS = ("hard", "ordinary", "music", "noise", "streams")
# KwsBench's Matcher.Default: no text of the negative corpus may contain the keyword.
KEYWORD = re.compile(r"p[ae]h?tt?r[iyíeę]{1,2}(?:ck|k|c)(?:a|u|iem|om|em|owi|ie|i)?\b"
                     r"|п[еэаєі]тр[иіыїе]{1,2}к(?:а|у|ом|ові|е|и|ів)?\b", re.I)
# Ordinary speech also stays clear of the hard negatives, so the two categories measure different things.
HARD_STEMS = re.compile(r"patr|petr|piotr|peter|pete\b|patyk|metry|metric|electric|frederick|hat trick|matryc"
                        r"|патр|петр|пётр|пітер|питер|пет[яеіи]|метр|електр|электр|дмитр", re.I)

VOWELS = {"a": (800, 1150, 2900), "o": (450, 800, 2830), "u": (325, 700, 2530), "e": (400, 1700, 2600),
          "i": (300, 2200, 3000)}  # formants F1-F3 in Hz
PROGRESSIONS = ([0, 4, 5, 3], [5, 3, 0, 4], [0, 5, 3, 4], [1, 4, 0, 5], [0, 3, 4, 4], [0, 3, 0, 4], [0, 6, 5, 4])
RHYTHMS = {4: ([1, 1, 1, 1], [.5] * 8, [1.5, .5, 1, 1], [2, 1, 1], [1, .5, .5, 2], [.5, .5, 1, .5, .5, 1]),
           3: ([1, 1, 1], [2, 1], [.5, .5, 1, 1], [1.5, .5, 1])}  # note lengths in beats, one bar each
KEYS = "C C# D D# E F F# G G# A A# B".split()

STREAM_MIN = 24
STREAMS = {  # name: seed, speech language weights, background bed weights
    "stream1_home": (101, {"uk": 4, "pl": 3, "ru": 1.5, "en": 1.5},
                     {"quiet": 3, "fan": 2, "dishes": 2, "music": 2, "babble": 1}),
    "stream2_office": (102, {"en": 4, "pl": 4, "uk": 1, "ru": 1},
                       {"quiet": 3, "keyboard": 3, "fan": 2, "white": 1, "music": 1}),
    "stream3_tv": (103, {"ru": 3, "uk": 3, "en": 2, "pl": 2},
                   {"babble": 3, "music": 3, "quiet": 1, "brown": 1, "dishes": 1}),
}
BED_DB = {"fan": (-48, -40), "dishes": (-40, -32), "music": (-34, -24), "babble": (-40, -30),
          "keyboard": (-46, -38), "white": (-54, -46), "brown": (-48, -40)}  # RMS range per bed, dBFS
HARD_SHARE = 0.08  # share of stream utterances that are hard negatives


def main():
    for out in (sys.stdout, sys.stderr):
        out.reconfigure(encoding="utf-8")
    steps = sys.argv[1:] or list(STEPS)
    if not set(steps) <= set(STEPS):
        sys.exit("usage: make_neg.py [" + "] [".join(STEPS) + "]")
    check_texts()
    for step in STEPS:
        if step in steps:
            t0 = time.time()
            shutil.rmtree(NEG / step, ignore_errors=True)
            entries = globals()["make_" + step]()
            write_jsonl(NEG / step / "index.jsonl", entries)
            print(f"{step}: {len(entries)} files, {sum(e['duration'] for e in entries) / 60:.1f} min "
                  f"({time.time() - t0:.0f} s)", flush=True)
    sys.exit(write_manifest())


# ---------------------------------------------------------------- texts and speech

def lines(path) -> list:
    return [s.strip() for s in Path(path).read_text(encoding="utf-8").splitlines()
            if s.strip() and not s.lstrip().startswith("#")]


def hard_phrases() -> dict:
    """{(group, lang, word): [phrase, ...]} from texts/hard_negatives.txt."""
    out, key = {}, None
    for s in lines(TEXTS / "hard_negatives.txt"):
        if s.startswith("["):
            key = tuple(s.strip("[]").split(" ", 2))
        else:
            out.setdefault(key, []).append(s)
    return out


def check_texts():
    hard = hard_phrases()
    ordinary = [s for lang in LANGS for s in lines(TEXTS / f"ordinary_{lang}.txt")]
    assert all(KEYWORD.search(w) for w in ("Patrick", "Patryku", "Петрику", "Петрик")), "KEYWORD regex broken"
    bad = [s for s in sum(hard.values(), []) + ordinary if KEYWORD.search(s.replace("+", ""))]
    bad += [s for s in ordinary if HARD_STEMS.search(s)]
    assert not bad, f"keyword or hard-negative stem in the texts: {bad}"
    assert {g for g, _, _ in hard} == {"spec", "extra"} and {lang for _, lang, _ in hard} <= set(LANGS), hard.keys()


def voice_list(lang, n_libritts) -> list:
    """[(voice id, speaker or None)] of a language; a voice with hundreds of speakers gives a seeded sample."""
    out = []
    for vid, v in synth.voices().items():
        if v["lang"] == lang:
            ids = sorted(v["speakers"].values())
            if len(ids) > 3:
                ids = sorted(np.random.default_rng(n_libritts).choice(ids, n_libritts, replace=False))
            out += [(vid, int(s)) for s in ids] or [(vid, None)]
    return out


def tts_job(category, lang, text, vid, spk, length_scale, stem, **meta) -> dict:
    name = f"{stem}-{vid}" + ("" if spk is None else f"-s{spk}")
    text = re.sub(r"\+(\w)", lambda m: m[1] + synth.STRESS, text)  # "+" before a vowel -> U+0301 after it
    return {"text": text, "voice": vid, "speaker": spk, "length_scale": round(float(length_scale), 2),
            "out": str(NEG / category / lang / f"{name}.wav"), "category": category, "lang": lang, **meta}


def make_hard() -> list:
    rng, jobs = np.random.default_rng(1), []
    for (group, lang, word), phrases in hard_phrases().items():
        voices = voice_list(lang, 3)
        if group == "spec":  # every phrase x every voice
            pairs = [(k, v) for k in range(len(phrases)) for v in voices]
        else:  # one clip per voice, at least 8; the phrase shifts every round so pairs do not repeat
            pairs = [((i + i // len(voices)) % len(phrases), voices[i % len(voices)])
                     for i in range(max(8, len(voices)))]
        slug = re.sub(r"\W+", "_", word.lower())
        for i, (k, (vid, spk)) in enumerate(pairs):
            jobs.append(tts_job("hard", lang, phrases[k], vid, spk, rng.uniform(0.9, 1.2), f"{group}-{slug}-{i:02d}",
                                group=group, word=word))
    return synthesize(jobs)


def make_ordinary() -> list:
    rng, jobs = np.random.default_rng(2), []
    for lang in LANGS:
        voices = voice_list(lang, 8)
        order = rng.permutation(len(voices))
        for i, text in enumerate(lines(TEXTS / f"ordinary_{lang}.txt")):
            for j in range(2):  # two voices per sentence, round-robin over a shuffled voice list
                vid, spk = voices[order[(2 * i + j) % len(voices)]]
                jobs.append(tts_job("ordinary", lang, text, vid, spk, rng.uniform(0.9, 1.15), f"{i:03d}-{j}"))
    return synthesize(jobs)


def synthesize(jobs) -> list:
    """Runs the jobs through synth.batch (at most 3 processes); returns entries of the clips that worked."""
    entries, failed = {}, []
    for n, r in enumerate(synth.batch(jobs), 1):
        j = jobs[r["job"]]
        if r["ok"]:
            meta = {k: j.get(k) for k in ("lang", "group", "word", "text", "voice", "speaker", "length_scale")}
            entries[r["job"]] = entry(j["out"], j["category"], r["duration"], **meta, phonemes=r.get("phonemes"))
        else:
            failed.append(f"{Path(j['out']).name}: {r['error']}")
        if n % 200 == 0:
            print(f"  {n}/{len(jobs)}", flush=True)
    for f in failed:
        print("  FAILED", f, flush=True)
    return [entries[k] for k in sorted(entries)]


# ---------------------------------------------------------------- music

def make_music() -> list:
    out = []
    for seed in (1, 2, 5, 22, 30, 46):  # picked to cover 3/4, no drums, minor/major and every lead timbre
        x, desc = music(seed, 60.0)
        path = NEG / "music" / f"music_{seed:02d}.wav"
        save(path, x)
        out.append(entry(path, "music", len(x) / RATE, seed=seed, **desc))
    return out


def music(seed, seconds):
    """Seeded instrumental: chord pad, bass, melody (vowel-like 'singing' or a synth lead), drums, room reverb."""
    rng = np.random.default_rng(seed)
    bpm, meter, minor = rng.uniform(70, 140), 3 if rng.random() < 0.2 else 4, rng.random() < 0.5
    scale = [0, 2, 3, 5, 7, 8, 10] if minor else [0, 2, 4, 5, 7, 9, 11]
    root = 45 + int(rng.integers(12))  # MIDI A2..G#3
    prog = PROGRESSIONS[rng.integers(len(PROGRESSIONS))]
    pad, lead = str(rng.choice(["soft", "saw"])), str(rng.choice(["voice", "voice", "square", "soft"]))
    drums = bool(rng.random() < 0.8)

    def hz(deg, octave=0):  # scale degree above the root -> Hz
        return 440 * 2 ** ((root + scale[deg % 7] + 12 * (deg // 7 + octave) - 69) / 12)

    beat = 60 / bpm
    bar = meter * beat
    x = np.zeros(int((seconds + bar + 1) * RATE))
    deg = 14
    for b in range(int(seconds / bar) + 1):
        t0, chord = b * bar, prog[b % len(prog)]
        for s in (0, 2, 4):
            add(x, note(hz(chord + s), bar, pad, attack=0.3, release=0.4), t0, 0.10)
        for q in range(meter):
            add(x, note(hz(chord, -1), 0.9 * beat, "soft", attack=0.01, release=0.05, decay=0.25), t0 + q * beat, 0.3)
            if drums:
                add(x, kick() if q % 2 == 0 else snare(rng), t0 + q * beat, 0.5 if q % 2 == 0 else 0.25)
                for h in (0, 0.5):
                    add(x, hat(rng), t0 + (q + h) * beat, 0.12)
        t = t0
        for d in RHYTHMS[meter][rng.integers(len(RHYTHMS[meter]))]:
            if rng.random() > 0.12:  # else a rest
                step = rng.choice([-2, -1, -1, 0, 1, 1, 2])
                deg = chord + 14 if t == t0 and rng.random() < 0.5 else int(np.clip(deg + step, 9, 20))
                vowel = str(rng.choice(list(VOWELS)))
                add(x, note(hz(deg), d * beat, lead, attack=0.03, release=0.08, vowel=vowel), t, 0.22)
            t += d * beat
    x = x[: int(seconds * RATE)]
    tail = np.arange(int(0.8 * RATE)) / RATE
    wet = convolve(x, rng.standard_normal(len(tail)) * np.exp(-tail / 0.15))[: len(x)]
    x = x + 0.25 * wet * np.abs(x).max() / (np.abs(wet).max() + 1e-9)
    x *= np.minimum(1, np.minimum(np.arange(len(x)), len(x) - np.arange(len(x))) / RATE)  # 1 s fades
    desc = {"bpm": int(round(bpm)), "meter": f"{meter}/4", "key": KEYS[root % 12] + ("m" if minor else ""),
            "pad": pad, "lead": lead, "drums": drums}
    return x * 0.89 / (np.abs(x).max() + 1e-9), desc


def note(f0, dur, timbre, attack, release, decay=None, vowel="a"):
    """One note by additive synthesis (harmonics below 7 kHz) with an attack/release (+ decay) envelope."""
    t = np.arange(int(dur * RATE)) / RATE
    vib = 0.006 * np.sin(2 * np.pi * 5.5 * t) if timbre == "voice" else 0
    phase = 2 * np.pi * np.cumsum(f0 * (1 + vib)) / RATE
    k = np.arange(1, max(1, min(10 if timbre == "soft" else 40, int(7000 / f0))) + 1)
    if timbre == "voice":  # a 1/k glottal-like source through three vowel formants
        amp = sum(a / (1 + ((k * f0 - f) / 110) ** 2) for f, a in zip(VOWELS[vowel], (1, .5, .25))) / k + 1e-3
    else:
        amp = {"soft": k ** -2.0, "saw": 1.0 / k, "square": (k % 2) / k}[timbre]
    y = sum(a * np.sin(n * phase) for n, a in zip(k, amp)) / amp.sum()
    env = np.minimum(1, np.minimum(t / attack, (dur - t) / release))
    return y * env * (np.exp(-t / decay) if decay else 1)


def kick():
    t = np.arange(int(0.35 * RATE)) / RATE
    return np.sin(2 * np.pi * np.cumsum(45 + 80 * np.exp(-t / 0.03)) / RATE) * np.exp(-t / 0.12)


def snare(rng):
    t = np.arange(int(0.2 * RATE)) / RATE
    return (0.5 * np.diff(rng.standard_normal(len(t) + 1)) + 0.6 * np.sin(2 * np.pi * 190 * t)) * np.exp(-t / 0.05)


def hat(rng):
    t = np.arange(int(0.06 * RATE)) / RATE
    return 0.5 * np.diff(rng.standard_normal(len(t) + 1)) * np.exp(-t / 0.012)


# ---------------------------------------------------------------- noise

def make_noise() -> list:
    rng = np.random.default_rng(3)
    clips = [NEG / e["path"] for e in read_jsonl(NEG / "ordinary" / "index.jsonl")]
    n = lambda s: int(s * RATE)  # noqa: E731
    items = [("white", -35, lambda: colored(rng, n(40), 0)), ("pink", -32, lambda: colored(rng, n(40), 1)),
             ("brown", -28, lambda: colored(rng, n(40), 2)), ("fan_1", -38, lambda: fan(rng, n(45))),
             ("fan_2", -32, lambda: fan(rng, n(45))), ("keyboard", -38, lambda: keyboard(rng, n(60))),
             ("dishes", -32, lambda: dishes(rng, n(60))),
             ("tv_babble_3", -30, lambda: babble(rng, clips, n(60), 3)),
             ("tv_babble_5", -30, lambda: babble(rng, clips, n(60), 5))]
    out = []
    for name, db, make in items:
        path = NEG / "noise" / f"{name}.wav"
        x = make()
        x = save(path, at_db(x, db) + at_db(colored(rng, len(x), 1), -65))  # room floor: no digital silence
        out.append(entry(path, "noise", len(x) / RATE, kind=name.rstrip("_0123456789"),
                         level_dbfs=round(20 * np.log10(rms(x)), 1)))
    return out


def colored(rng, n, alpha):
    """Noise with power ~ 1/f^alpha (0 white, 1 pink, 2 brown), flat below 20 Hz."""
    f = np.maximum(np.fft.rfftfreq(n, 1 / RATE), 20.0)
    return np.fft.irfft(np.fft.rfft(rng.standard_normal(n)) * f ** (-alpha / 2), n)


def band(x, lo, hi):
    """Smooth zero-phase band-pass (4th-order slopes) in the frequency domain."""
    f = np.maximum(np.fft.rfftfreq(len(x), 1 / RATE), 1.0)
    return np.fft.irfft(np.fft.rfft(x) / (1 + (lo / f) ** 4) / (1 + (f / hi) ** 4), len(x))


def fan(rng, n):
    """Low-passed airflow, 50 Hz mains hum with harmonics and a wobbling blade tone."""
    t = np.arange(n) / RATE
    air = band(colored(rng, n, 1), 30, rng.uniform(600, 2500))
    hum = sum(a * np.sin(2 * np.pi * 50 * h * t + rng.uniform(0, 2 * np.pi))
              for h, a in ((1, 1), (2, .6), (3, .4), (4, .2), (6, .1)))
    blade = np.sin(2 * np.pi * rng.uniform(90, 220) * t) * (1 + 0.3 * np.sin(2 * np.pi * rng.uniform(0.3, 1.5) * t))
    return air / rms(air) + rng.uniform(0.1, 0.4) * hum / rms(hum) + rng.uniform(0.05, 0.2) * blade / rms(blade)


def keyboard(rng, n):
    """Typing: words of 2-11 key presses (a click and a softer release each), spaces and pauses."""
    x, t = np.zeros(n), rng.uniform(0.2, 1)
    tt = np.arange(int(0.012 * RATE)) / RATE
    while t < n / RATE - 0.5:
        for _ in range(rng.integers(2, 12)):
            for dt, a in ((0, rng.uniform(0.4, 1)), (rng.uniform(0.05, 0.11), rng.uniform(0.1, 0.3))):
                click = np.diff(rng.standard_normal(len(tt) + 1)) + np.sin(2 * np.pi * rng.uniform(1800, 4500) * tt)
                add(x, click * np.exp(-tt / 0.0025), t + dt, a)
            t += rng.gamma(4, 0.035)
        t += rng.uniform(0.1, 0.3) if rng.random() < 0.85 else rng.uniform(1, 4)
    return x


def dishes(rng, n):
    """Clinks and short rattles: a few inharmonic decaying partials plus a click each."""
    x, t = np.zeros(n), rng.uniform(0.2, 1)
    tt = np.arange(int(0.8 * RATE)) / RATE
    while t < n / RATE - 1:
        for _ in range(rng.choice([1, 1, 2, 3])):
            k = rng.integers(3, 7)
            ring = sum(a * np.sin(2 * np.pi * f * tt) * np.exp(-tt / d) for f, d, a in
                       zip(rng.uniform(1200, 7000, k), rng.uniform(0.04, 0.4, k), rng.uniform(0.2, 1, k)))
            add(x, ring + 0.5 * np.diff(rng.standard_normal(len(tt) + 1)) * np.exp(-tt / 0.002), t, rng.uniform(0.2, 1))
            t += rng.uniform(0.03, 0.15)
        t += rng.exponential(1.2) + 0.2
    return x


def babble(rng, clips, n, voices):
    """TV babble: `voices` independent tracks of ordinary-speech clips, summed and band-limited like a TV speaker."""
    x = np.zeros(n)
    for _ in range(voices):
        t = rng.uniform(0, 1.5)
        while t < n / RATE:
            c = trim(load(clips[rng.integers(len(clips))]))
            add(x, c, t, 10 ** (rng.uniform(-4, 0) / 20))
            t += len(c) / RATE + rng.uniform(0.1, 0.6)
    return band(x, 200, 5000)


# ---------------------------------------------------------------- streams

def make_streams() -> list:
    ordinary = read_jsonl(NEG / "ordinary" / "index.jsonl")
    hard = read_jsonl(NEG / "hard" / "index.jsonl")
    return [stream(name, *cfg, ordinary, hard) for name, cfg in STREAMS.items()]


def stream(name, seed, langs, beds, ordinary, hard) -> dict:
    """One continuous recording-like file: speech turns with natural gaps over changing background beds."""
    rng = np.random.default_rng(seed)
    total = STREAM_MIN * 60
    floor = [at_db(colored(rng, 60 * RATE, 1), -62) for _ in range(STREAM_MIN)]  # room noise, minute by minute
    y = np.concatenate(floor).astype(np.float32)
    segs, pools = [], {}
    babble_clips = [NEG / e["path"] for e in ordinary]

    def choose(weights):
        keys = list(weights)
        p = np.array([weights[k] for k in keys], float)
        return keys[rng.choice(len(keys), p=p / p.sum())]

    def pick(kind, lang):  # shuffled pools: a clip repeats only after its whole pool was used
        if not pools.get((kind, lang)):
            src = [e for e in (hard if kind == "hard" else ordinary) if e["lang"] == lang]
            pools[(kind, lang)] = [src[i] for i in rng.permutation(len(src))]
        return pools[(kind, lang)].pop()

    t = 0.0
    while t < total - 5:  # background beds
        kind, dur = choose(beds), min(rng.uniform(20, 90), total - t)
        if kind != "quiet":
            m = int(dur * RATE)
            x = {"music": lambda: music(int(rng.integers(1 << 31)), dur)[0],
                 "babble": lambda: babble(rng, babble_clips, m, int(rng.integers(3, 6))),
                 "fan": lambda: fan(rng, m), "dishes": lambda: dishes(rng, m), "keyboard": lambda: keyboard(rng, m),
                 "white": lambda: colored(rng, m, 0), "brown": lambda: colored(rng, m, 2)}[kind]()[:m]
            db = rng.uniform(*BED_DB[kind])
            fade = np.minimum(1, np.minimum(np.arange(len(x)), len(x) - np.arange(len(x))) / RATE)
            add(y, at_db(x, db) * fade, t)
            segs.append({"start": round(t, 2), "end": round(t + len(x) / RATE, 2), "track": "background",
                         "category": kind, "level_dbfs": round(db, 1)})
        t += dur + rng.uniform(0, 4)

    t = rng.uniform(1, 4)
    while t < total - 10:  # speech turns
        lang, gain = choose(langs), rng.uniform(-14, -4)
        for _ in range(rng.integers(1, 5)):  # one speaker turn: 1-4 utterances
            e = pick("hard" if rng.random() < HARD_SHARE else "ordinary", lang)
            x, g = trim(load(NEG / e["path"])), gain + rng.uniform(-1.5, 1.5)
            if t + len(x) / RATE > total:
                break
            add(y, x, t, 10 ** (g / 20))
            segs.append({"start": round(t, 2), "end": round(t + len(x) / RATE, 2), "track": "speech",
                         "category": e["category"], "lang": lang, "path": e["path"], "text": e["text"],
                         "gain_db": round(g, 1)})
            t += len(x) / RATE + rng.uniform(0.2, 0.9)
        t += float(rng.choice([rng.uniform(0.5, 3), rng.uniform(3, 12), rng.uniform(20, 60)], p=[.6, .3, .1]))

    path = NEG / "streams" / f"{name}.wav"
    peak = float(np.abs(y).max())
    save(path, y)
    segs.sort(key=lambda s: s["start"])
    write_jsonl(path.with_suffix(".segments.jsonl"), segs)
    speech = [s for s in segs if s["track"] == "speech"]
    beds_s = {}
    for s in segs:
        if s["track"] == "background":
            beds_s[s["category"]] = round(beds_s.get(s["category"], 0) + s["end"] - s["start"], 1)
    return entry(path, "streams", len(y) / RATE, seed=seed,
                 segments=path.with_suffix(".segments.jsonl").relative_to(NEG).as_posix(),
                 speech_s=round(sum(s["end"] - s["start"] for s in speech), 1),
                 hard_negatives=sum(s["category"] == "hard" for s in speech), background_s=beds_s,
                 scaled_db=round(min(0.0, 20 * np.log10(0.99 / peak)), 1))  # < 0 if save() had to avoid clipping


# ---------------------------------------------------------------- helpers

def add(buf, x, t, gain=1.0):
    i = int(t * RATE)
    m = min(len(x), len(buf) - i)
    if m > 0:
        buf[i:i + m] += gain * x[:m]


def convolve(a, b):
    n = 1 << (len(a) + len(b) - 2).bit_length()
    return np.fft.irfft(np.fft.rfft(a, n) * np.fft.rfft(b, n), n)[: len(a) + len(b) - 1]


def rms(x) -> float:
    return float(np.sqrt(np.mean(np.square(x, dtype=np.float64)))) + 1e-12


def at_db(x, db):
    """Scaled to an RMS level in dBFS."""
    return x * (10 ** (db / 20) / rms(x))


def load(path):
    return synth._read_wav(path)[0]


def trim(x, margin=0.05):
    """Cuts leading/trailing silence (10 ms frames more than 40 dB below the loudest), keeping a margin."""
    f = RATE // 100
    db = 10 * np.log10(np.square(x[: len(x) // f * f].reshape(-1, f)).mean(axis=1) + 1e-12)
    on = np.flatnonzero(db > db.max() - 40)
    m = int(margin * RATE)
    return x[max(0, on[0] * f - m): (on[-1] + 1) * f + m]


def save(path, x):
    """16 kHz mono 16-bit PCM, scaled down only if it would clip; returns the samples written."""
    x = x / max(1.0, float(np.abs(x).max()) / 0.99)
    Path(path).parent.mkdir(parents=True, exist_ok=True)
    with wave.open(str(path), "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(RATE)
        w.writeframes(np.round(x * 32767).astype("<i2").tobytes())
    return x


def entry(path, category, duration, **fields) -> dict:
    return {"path": Path(path).relative_to(NEG).as_posix(), "category": category, "positive": False,
            "duration": round(duration, 3), **{k: v for k, v in fields.items() if v is not None}}


def read_jsonl(path) -> list:
    return [json.loads(s) for s in Path(path).read_text(encoding="utf-8").splitlines() if s.strip()]


def write_jsonl(path, rows):
    Path(path).parent.mkdir(parents=True, exist_ok=True)
    Path(path).write_text("".join(json.dumps(r, ensure_ascii=False) + "\n" for r in rows), encoding="utf-8")


def write_manifest() -> int:
    """Joins the index files into manifest.jsonl, checks every WAV, prints the totals; returns 1 if a target is missed."""
    entries = [e for step in STEPS if (NEG / step / "index.jsonl").exists()
               for e in read_jsonl(NEG / step / "index.jsonl")]
    for e in entries:
        with wave.open(str(NEG / e["path"]), "rb") as w:
            assert (w.getframerate(), w.getnchannels(), w.getsampwidth()) == (RATE, 1, 2), e["path"]
            assert abs(w.getnframes() / RATE - e["duration"]) < 0.01, e["path"]
    write_jsonl(NEG / "manifest.jsonl", entries)
    minutes = {s: sum(e["duration"] for e in entries if e["category"] == s) / 60 for s in STEPS}
    count = {s: sum(e["category"] == s for e in entries) for s in STEPS}
    streams = [e["duration"] / 60 for e in entries if e["category"] == "streams"]
    checks = [("hard", ">= 400 clips", count["hard"] >= 400), ("ordinary", ">= 25 min", minutes["ordinary"] >= 25),
              ("music", ">= 5 min", minutes["music"] >= 5), ("noise", ">= 5 min", minutes["noise"] >= 5),
              ("streams", "2-3, >= 20 min each", 2 <= len(streams) <= 3 and min(streams, default=0) >= 20)]
    print(f"\n{'category':10} {'files':>6} {'min':>7}  target")
    for s, target, ok in checks:
        print(f"{s:10} {count[s]:6} {minutes[s]:7.1f}  {target} {'ok' if ok else 'MISSED'}")
    clips = sum(minutes[s] for s in STEPS if s != "streams")
    checks.append(("clips", ">= 45 min", clips >= 45))
    print(f"{'clips':10} {sum(count[s] for s in STEPS if s != 'streams'):6} {clips:7.1f}  >= 45 min "
          f"{'ok' if clips >= 45 else 'MISSED'} (all but streams)")
    return 0 if all(ok for _, _, ok in checks) else 1


if __name__ == "__main__":
    main()
