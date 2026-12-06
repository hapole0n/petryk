r"""Build the positive clips of the KWS corpus in corpus/pos/.

  .venv\Scripts\python -I make_pos.py [--seed 7] [--workers 3]

1. Plan (seeded). Each language has a quota of base utterances. The bases cycle through the language's carrier
   phrases in a shuffled order (a carrier fixes the keyword form and position) and through all of its voices and
   speakers, shifted by one each cycle, so no carrier gets the same voice twice. Each base draws a length_scale
   from 0.85-1.2. libritts_r gets 3 voice slots, and each use picks one of its 904 speakers at random.
2. Synthesis (synth.batch, at most 3 processes), piece by piece: prefix, keyword, suffix. Joining the pieces gives
   exact keyword boundaries. Every 5th non-isolated base is also spoken as one natural sentence. Its keyword
   position is estimated from the piece lengths; a boundary that falls inside a pause moves to the pause's edge.
   These clips are flagged kw_approx=true.
   Pieces are cached in out/pos-pieces/. Piper output changes from run to run, but the same cache always
   rebuilds the same corpus bit for bit.
3. Base clip:
   - trim each piece to its speech plus 20 ms and bring the pieces to the same speech level;
   - join them with pauses: 0.04-0.1 s between words, 0.14-0.29 s after , : ; and 0.29-0.49 s after . ! ?
   - pad with 0.25-0.6 s of silence before and 0.8-1.2 s after; peak at -1 dBFS.
4. Splits (augment.py, one Generator per clip):
   clean   every base. Half of them get a mild room (rt60 0.15-0.4 s, DRR -3..+6 dB) to stand for <= 2 m.
   noisy   half of the bases: pink, white or babble noise at 20, 10 or 5 dB SNR (9 conditions, balanced).
           Babble is made from the carrier pieces, so it never contains the keyword.
   quiet   a quarter of the bases: -12, -18 or -24 dB gain over a -66 dBFS white floor. The floor stands for
           laptop mic self-noise; a scaled clip on digital silence would test nothing.
   reverb  a quarter of the bases: rt60 0.5, 0.7 or 0.9 s, DRR -6..+3 dB.
Output: corpus/pos/<split>/<lang>/*.wav (16 kHz mono 16-bit) and corpus/pos/manifest.jsonl (paths relative to it).
"""

import argparse
import hashlib
import json
import re
import shutil
import sys
import wave
from collections import Counter
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))  # python -I leaves the script's folder off sys.path
import augment  # noqa: E402
import synth  # noqa: E402

PIECES = HERE / "out" / "pos-pieces"
OUT = HERE / "corpus" / "pos"
RATE = synth.RATE
S = synth.STRESS
QUOTA = {"uk": 100, "pl": 90, "en": 70, "ru": 60}  # base utterances per language
SPLITS = ("clean", "noisy", "quiet", "reverb")
NOISY = [(noise, snr) for noise in ("pink", "white", "babble") for snr in (20, 10, 5)]
QUIET_DB = (-12, -18, -24)
REVERB_RT60 = (0.5, 0.7, 0.9)
FLOOR_DBFS = -66
MARGIN = int(0.02 * RATE)
NEGATIVES = ("patrz", "pattern", "patriot", "petrol", "petra", "peter", "петро", "петя", "метрик", "петруш", "патрон")

FORMS = {  # (lang, form) -> (text given to the TTS, ASCII tag for file names)
    ("en", "Patrick"): ("Patrick", "patrick"), ("en", "Patric"): ("Patric", "patric"),
    ("pl", "Patryk"): ("Patryk", "patryk"), ("pl", "Patryku"): ("Patryku", "patryku"),
    ("pl", "Patryka"): ("Patryka", "patryka"), ("pl", "Patrykiem"): ("Patrykiem", "patrykiem"),
    ("uk", "Петрик"): (f"Пе{S}трик", "petryk"), ("uk", "Петрику"): (f"Пе{S}трику", "petryku"),
    ("uk", "Петрика"): (f"Пе{S}трика", "petryka"), ("uk", "Петриком"): (f"Пе{S}триком", "petrykom"),
    ("ru", "Петрик"): (f"Пе{S}трик", "petrik"), ("ru", "Петрика"): (f"Пе{S}трика", "petrika"),
}
# {kw} is the keyword; punctuation right after it is spoken with it. No carrier contains a word of the main negative list.
TEMPLATES = {
    "uk": {
        "Петрику": ["{kw}!", "{kw}?", "{kw}, йди сюди на хвилинку.", "{kw}, обід уже готовий!", "{kw}, ти мене чуєш?",
                    "{kw}, де ти поклав ключі?", "Слухай, {kw}, нам треба поговорити.",
                    "Добрий день, {kw}, як твої справи?", "Знаєш, {kw}, завтра в нас зустріч.", "Дякую тобі, {kw}.",
                    "Куди ти йдеш, {kw}?", "На добраніч, {kw}.", "Іди вечеряти, {kw}!"],
        "Петрик": ["{kw}!", "{kw} сьогодні працює вдома.", "{kw} уже повернувся зі школи?",
                   "Вчора {kw} полагодив мені велосипед.", "Мій брат {kw} працює в Києві.",
                   "Це мій найкращий друг {kw}.", "Тобі телефонує {kw}."],
        "Петрика": ["{kw} сьогодні немає в офісі.", "Запитай {kw}, чи він прийде завтра.",
                    "Я не бачила {kw} цілий тиждень.", "Ми чекаємо {kw} біля кінотеатру.", "Це машина {kw}.",
                    "Треба запитати {kw}."],
        "Петриком": ["{kw} опікується бабуся.", "Я розмовляв із {kw} по телефону.", "Ми з {kw} ходили в кіно.",
                     "Бабуся дуже пишається {kw}.", "Завтра я граю у футбол із {kw}."],
    },
    "pl": {
        "Patryku": ["{kw}!", "{kw}?", "{kw}, chodź tutaj na chwilę.", "{kw}, obiad jest już gotowy!",
                    "{kw}, słyszysz mnie?", "{kw}, gdzie położyłeś klucze?", "Słuchaj, {kw}, musimy porozmawiać.",
                    "Dzień dobry, {kw}, jak się masz?", "Wiesz, {kw}, jutro mamy spotkanie.",
                    "Dziękuję ci bardzo, {kw}.", "Dokąd idziesz, {kw}?", "Dobranoc, {kw}.",
                    "Chodź na kolację, {kw}!"],
        "Patryk": ["{kw}!", "{kw}, chodź tu szybko!", "{kw} pracuje dzisiaj z domu.", "{kw} już wrócił ze szkoły?",
                   "Wczoraj {kw} naprawił mi rower.", "Mój brat {kw} mieszka w Krakowie.",
                   "To jest mój najlepszy kolega {kw}.", "Dzwoni do ciebie {kw}."],
        "Patryka": ["{kw} nie ma dzisiaj w biurze.", "Zapytaj {kw}, czy przyjdzie jutro.",
                    "Nie widziałam {kw} od tygodnia.", "Czekamy na {kw} przed kinem.", "To jest samochód {kw}.",
                    "Trzeba zapytać {kw}."],
        "Patrykiem": ["{kw} opiekuje się babcia.", "Rozmawiałem z {kw} przez telefon.",
                      "Spotkałam się z {kw} wczoraj wieczorem.", "Babcia jest bardzo dumna z {kw}.",
                      "Jutro gram w piłkę z {kw}."],
    },
    "en": {
        "Patrick": ["{kw}!", "{kw}?", "{kw}, come here for a second.", "{kw}, dinner is ready!", "{kw}, can you hear me?",
                    "{kw} is working from home today.", "{kw}, where did you put the keys?",
                    "Hey {kw}, can you help me with this?", "Listen, {kw}, we need to talk.",
                    "I think {kw} left his phone on the table.", "Tell {kw} that the meeting moved to Friday.",
                    "Good morning, {kw}, how are you?", "Thank you so much, {kw}.", "Where are you going, {kw}?",
                    "Good night, {kw}.", "I had lunch with {kw}.", "This message is for {kw}.",
                    "Come and have dinner, {kw}!"],
        "Patric": ["{kw}!", "{kw}, come here for a second.", "Hey {kw}, can you help me with this?",
                   "Thank you so much, {kw}."],
    },
    "ru": {
        "Петрик": ["{kw}!", "{kw}?", "{kw}, иди сюда на минутку.", "{kw}, ужин уже готов!", "{kw}, ты меня слышишь?",
                   "{kw} сегодня работает из дома.", "Слушай, {kw}, нам надо поговорить.",
                   "Привет, {kw}, как твои дела?", "Вчера {kw} починил мне велосипед.",
                   "Мой брат {kw} живёт в Новосибирске.", "Спасибо тебе, {kw}.", "Куда ты идёшь, {kw}?",
                   "Это мой лучший друг {kw}.", "Иди ужинать, {kw}!"],
        "Петрика": ["{kw} сегодня нет в офисе.", "Спроси {kw}, придёт ли он завтра.", "Я не видела {kw} целую неделю.",
                    "Мы ждём {kw} у кинотеатра.", "Это машина {kw}.", "Надо спросить {kw}."],
    },
}


def plan(seed: int) -> list:
    """Base utterances: lang, form, position, text, pieces [prefix, keyword, suffix] ('' if none), natural,
    voice, speaker, length_scale."""
    rng, reg, bases = np.random.default_rng(seed), synth.voices(), []
    for lang, quota in QUOTA.items():
        units = []  # (voice, speaker); '*' = a random libritts_r speaker each time
        for vid, v in sorted(reg.items()):
            if v["lang"] == lang:
                names = list(v["speakers"])
                units += [(vid, "*")] * 3 if len(names) > 3 else [(vid, n) for n in names or [None]]
        carriers = [(form, t) for form, ts in TEMPLATES[lang].items() for t in ts]
        carriers = [carriers[i] for i in rng.permutation(len(carriers))]
        units = [units[i] for i in rng.permutation(len(units))]
        k = 0
        for i in range(quota):
            cycle, j = divmod(i, len(carriers))  # the voice shifts by one per cycle: no carrier meets a voice twice
            (form, tpl), (vid, spk) = carriers[j], units[(j + cycle) % len(units)]
            if spk == "*":
                names = sorted(reg[vid]["speakers"])
                spk = names[rng.integers(len(names))]
            spoken, tag = FORMS[lang, form]
            assert not any(neg in tpl.lower() for neg in NEGATIVES), tpl
            pre, post = tpl.split("{kw}")
            punct = re.match(r"[,.!?]*", post).group()
            pieces = [pre.strip(), spoken + punct, post[len(punct):].strip()]
            position = ("isolated" if not (pieces[0] or pieces[2]) else
                        "begin" if not pieces[0] else "end" if not pieces[2] else "middle")
            natural = position != "isolated" and k % 5 == 4
            k += position != "isolated"
            bases.append({"base": len(bases), "lang": lang, "form": form, "tag": tag, "position": position,
                          "text": tpl.replace("{kw}", spoken), "pieces": pieces, "natural": natural, "voice": vid,
                          "speaker": spk, "length_scale": round(float(rng.uniform(0.85, 1.2)), 2)})
    return bases


def piece_path(b: dict, text: str) -> Path:
    """Cache file of one piece. The base id is part of the key, so no two clips share a TTS sample."""
    key = json.dumps([b["base"], text, b["voice"], b["speaker"], b["length_scale"]], ensure_ascii=False)
    return PIECES / b["voice"] / (hashlib.sha1(key.encode()).hexdigest()[:16] + ".wav")


def texts(b: dict) -> list:
    return [t for t in b["pieces"] if t] + ([b["text"]] if b["natural"] else [])


def synthesize(bases: list, workers: int) -> dict:
    """Synthesize the pieces missing from the cache; return {out: error} of the failed ones."""
    jobs = {}
    for b in bases:
        for t in texts(b):
            out = piece_path(b, t)
            if not out.exists():
                jobs[str(out)] = {"text": t, "voice": b["voice"], "speaker": b["speaker"],
                                  "length_scale": b["length_scale"], "out": str(out)}
    print(f"{len(jobs)} pieces to synthesize", flush=True)
    failed = {}
    for i, r in enumerate(synth.batch(list(jobs.values()), workers), 1):
        if not r["ok"]:
            failed[r["out"]] = r["error"]
        if i % 100 == 0:
            print(f"  {i}/{len(jobs)}", flush=True)
    return failed


def load(path: Path) -> np.ndarray:
    x, rate = synth._read_wav(path)
    assert rate == RATE, path
    return x.astype(np.float64)


def trimmed(x: np.ndarray):
    """(speech of x with 20 ms margins and 5 ms fades, speech start, speech end) in samples of the result."""
    s, e = augment.speech_span(x)
    a, z = max(0, s - MARGIN), min(len(x), e + MARGIN)
    y, fade = x[a:z].copy(), np.linspace(0, 1, int(0.005 * RATE))
    y[:len(fade)] *= fade
    y[-len(fade):] *= fade[::-1]
    return y, s - a, e - a


def pause(prev: str, rng) -> int:
    """Silence after piece text prev, on top of the two 20 ms margins."""
    lo, hi = (0.25, 0.45) if prev[-1] in ".!?" else (0.1, 0.25) if prev[-1] in ",:;" else (0.0, 0.06)
    return int(rng.uniform(lo, hi) * RATE)


def snap(quiet: np.ndarray, t: float, step: int) -> float:
    """t (samples) if its 10 ms frame is not quiet; otherwise the first speech sample after the quiet run
    (step 1) or the end of the speech before it (step -1)."""
    f0 = f = int(t) // augment.FRAME
    while 0 <= f < len(quiet) and quiet[f]:
        f += step
    return t if f == f0 else (f + (step < 0)) * augment.FRAME


def build_base(b: dict, rng):
    """(clip, keyword start, keyword end) in samples, or the reason the base is dropped."""
    paths = {t: piece_path(b, t) for t in texts(b)}
    if not all(p.exists() for p in paths.values()):
        return "synthesis failed"
    parts = {t: trimmed(load(p)) for t, p in paths.items()}
    for t, (_, s, e) in parts.items():  # Piper sometimes makes a 2-3x too long (or squashed) utterance
        letters = sum(c.isalpha() for c in t)
        if letters >= 6 and not 0.025 <= (e - s) / RATE / letters <= 0.2:  # this run: 0.037-0.183 s per letter
            return f"{(e - s) / RATE / letters:.3f} s per letter in {t!r}"
    kw = parts[b["pieces"][1]]
    if b["natural"]:
        y, s, e = parts[b["text"]]
        lens = [parts[t][2] - parts[t][1] if t else 0 for t in b["pieces"]]
        r = (e - s) / sum(lens)  # the sentence's speech vs. its pieces' speech, spread evenly over the pieces
        if not 0.6 <= r <= 1.7:  # this run: 0.70-1.47; commas add pauses the pieces do not have
            return f"sentence/pieces length ratio {r:.2f}"
        speech, kw0, kw1 = y, s + r * lens[0], s + r * (lens[0] + lens[1])
        quiet = ~augment.speech_frames(y)  # an estimate inside a pause (a comma's) moves to the pause's speech edge
        a, z = snap(quiet, kw0, 1), snap(quiet, kw1, -1)
        if z - a >= 0.6 * lens[1]:  # unless that cuts the keyword: then the pause was not next to it
            kw0, kw1 = a, z
    else:
        chunks, pos, prev = [], 0, None
        for t in filter(None, b["pieces"]):
            y, s, e = parts[t]
            if prev:
                chunks.append(np.zeros(pause(prev, rng)))
                pos += len(chunks[-1])
            if parts[t] is kw:
                kw0, kw1 = pos + s, pos + e
            chunks.append(y * (0.1 / augment.active_rms(y)))
            pos, prev = pos + len(y), t
        speech = np.concatenate(chunks)
    lead, trail = int(rng.uniform(0.25, 0.6) * RATE), int(rng.uniform(0.8, 1.2) * RATE)
    return augment.peak_normalize(np.concatenate([np.zeros(lead), speech, np.zeros(trail)])), lead + kw0, lead + kw1


def splits(bases: list, seed: int):
    """(split, base, condition) for every clip; conditions cycle so each language gets them balanced."""
    rng = np.random.default_rng([seed, 1])
    for lang in QUOTA:
        group = [b for b in bases if b["lang"] == lang]
        for b in group:
            yield "clean", b, None
        for split, frac, conds in (("noisy", 1 / 2, NOISY), ("quiet", 1 / 4, QUIET_DB), ("reverb", 1 / 4, REVERB_RT60)):
            for i, j in enumerate(rng.choice(len(group), round(len(group) * frac), replace=False)):
                yield split, group[j], conds[i % len(conds)]


def render(split: str, cond, clip: np.ndarray, rng, pool: list):
    """Augmented clip and its manifest fields."""
    f = {"augmentation": "none", "snr_db": None, "gain_db": 0.0, "floor_dbfs": None, "rt60": None, "drr_db": None}
    if split == "reverb" or split == "clean" and rng.random() < 0.5:
        rt60 = cond if split == "reverb" else round(float(rng.uniform(0.15, 0.4)), 2)
        drr = round(float(rng.uniform(-6, 3) if split == "reverb" else rng.uniform(-3, 6)), 1)
        clip = augment.peak_normalize(augment.reverb(clip, augment.rir(rt60, drr, rng)))
        f.update(augmentation="reverb", rt60=rt60, drr_db=drr)
    elif split == "noisy":
        noise, snr = cond
        n = augment.babble(len(clip), rng, pool) if noise == "babble" else getattr(augment, noise)(len(clip), rng)
        clip = augment.mix_snr(clip, n, snr)
        g = min(0.0, -1 - 20 * np.log10(np.abs(clip).max()))  # keep the peak at or below -1 dBFS
        clip = augment.gain(clip, g)
        f.update(augmentation=f"noise:{noise}", snr_db=snr, gain_db=round(float(g), 2))
    elif split == "quiet":
        clip = augment.gain(clip, cond) + augment.gain(augment.white(len(clip), rng), FLOOR_DBFS)
        f.update(augmentation="gain+floor", gain_db=float(cond), floor_dbfs=FLOOR_DBFS)
    return clip, f


def write_pcm16(path: Path, x: np.ndarray):
    path.parent.mkdir(parents=True, exist_ok=True)
    with wave.open(str(path), "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(RATE)
        w.writeframes(np.clip(np.round(x * 32767), -32768, 32767).astype("<i2").tobytes())


def verify(rows: list):
    """Re-read every clip: format, duration and keyword span as in the manifest; in clean clips the keyword span
    must hold speech (RMS at most 15 dB under the clip's speech level), which also checks the estimated spans."""
    for r in rows:
        x, rate = synth._read_wav(OUT / r["path"])  # raises unless mono 16-bit
        assert rate == RATE and abs(len(x) / RATE - r["duration_s"]) < 1e-3, r["path"]
        assert 0 < r["kw_start_s"] < r["kw_end_s"] < r["duration_s"], r["path"]
        if r["split"] == "clean":
            kw = x[int(r["kw_start_s"] * RATE):int(r["kw_end_s"] * RATE)]
            assert augment.rms(kw) > augment.active_rms(x) * 10 ** (-15 / 20), r["path"]


def table(rows: list, key: str) -> str:
    langs = list(QUOTA)
    c = Counter((r[key], r["lang"]) for r in rows)
    lines = [f"{key:10}" + "".join(f"{lang:>6}" for lang in langs) + f"{'all':>6}"]
    for v in dict.fromkeys(r[key] for r in rows):
        lines.append(f"{v:10}" + "".join(f"{c[v, lang]:6}" for lang in langs) + f"{sum(c[v, l] for l in langs):6}")
    return "\n".join(lines + [f"{'all':10}" + "".join(f"{sum(r['lang'] == l for r in rows):6}" for l in langs)
                              + f"{len(rows):6}"])


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--seed", type=int, default=7)
    ap.add_argument("--workers", type=int, default=synth.MAX_WORKERS, help="at most 3")
    a = ap.parse_args()

    bases = plan(a.seed)
    for out, err in synthesize(bases, a.workers).items():
        print(f"synthesis failed: {out}: {err}")
    built = {}
    for b in bases:
        r = build_base(b, np.random.default_rng([a.seed, b["base"]]))
        if isinstance(r, str):
            print(f"dropped base {b['base']} ({b['voice']} {b['speaker']} {b['text']!r}): {r}")
        else:
            built[b["base"]] = r
    pool = [trimmed(load(piece_path(b, t)))[0] for b in bases if b["base"] in built
            for t in (b["pieces"][0], b["pieces"][2]) if t]  # babble: carrier speech, never the keyword

    if OUT.exists():
        shutil.rmtree(OUT)
    rows = []
    for split, b, cond in splits([b for b in bases if b["base"] in built], a.seed):
        clip, kw0, kw1 = built[b["base"]]
        audio, f = render(split, cond, clip, np.random.default_rng([a.seed, b["base"], SPLITS.index(split)]), pool)
        aug = f["augmentation"]
        cond_tag = ("" if aug == "none" else f"_rt{f['rt60']}" if aug == "reverb" else
                    f"_g{f['gain_db']:.0f}" if aug == "gain+floor" else f"_{cond[0]}{cond[1]}")
        spk = f"-{b['speaker']}" if b["speaker"] is not None else ""
        rel = f"{split}/{b['lang']}/b{b['base']:03d}_{b['tag']}_{b['position']}_{b['voice']}{spk}{cond_tag}.wav"
        write_pcm16(OUT / rel, audio)
        rows.append({"path": rel, "split": split, "lang": b["lang"], "form": b["form"], "position": b["position"],
                     "text": b["text"], "voice": b["voice"], "speaker": b["speaker"],
                     "length_scale": b["length_scale"], **f, "duration_s": round(len(audio) / RATE, 3),
                     "kw_start_s": round(kw0 / RATE, 3), "kw_end_s": round(kw1 / RATE, 3),
                     "kw_approx": b["natural"], "base": b["base"]})
    with open(OUT / "manifest.jsonl", "w", encoding="utf-8", newline="\n") as fh:
        fh.writelines(json.dumps(r, ensure_ascii=False) + "\n" for r in rows)
    verify(rows)

    print(f"\n{len(rows)} clips, {sum(r['duration_s'] for r in rows) / 60:.1f} min, from {len(built)} of "
          f"{len(bases)} bases; {sum(r['kw_approx'] for r in rows if r['split'] == 'clean')} clean clips with an "
          f"estimated keyword span\n")
    clean = [r for r in rows if r["split"] == "clean"]
    print(table(rows, "split"), table(clean, "form"), table(clean, "position"), table(rows, "augmentation"), "",
          sep="\n\n")
    print(f"voices: {len({r['voice'] for r in rows})}, voice/speaker pairs: "
          f"{len({(r['voice'], r['speaker']) for r in rows})}; manifest: {OUT / 'manifest.jsonl'}")


if __name__ == "__main__":
    main()
