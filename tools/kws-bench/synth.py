"""Synthetic speech for the KWS benchmark corpus.

Piper voices (%LOCALAPPDATA%\\ClaudePetryk\\models\\piper\\*.onnx) and the installed Windows voices
(SAPI5 and OneCore, through winvoice.ps1). Every output is a 16 kHz mono 16-bit PCM WAV,
resampled with soxr and peak-normalized to -1 dBFS.

  python synth.py list
  python synth.py say "Пе́трику, йди сюди" uk_UA-lada-medium out.wav [--length-scale 1.2] [--speaker S]
  python synth.py batch jobs.jsonl [--workers 3]
  python synth.py selfcheck [--out DIR]

batch reads one JSON job per line: {"text", "voice", "out", "length_scale"?, "speaker"?} and prints
one JSON result per job: {"job" (0-based index), "out", "ok", "duration" + "phonemes" | "error"}.

Stress: put U+0301 after the stressed vowel of Ukrainian and Russian words ("Пе́трику"). Without it
espeak-ng says Петри́ку (uk) and Петри́к (ru); with it every uk/ru Piper voice here stresses Пе́-.
"""

import argparse
import json
import os
import re
import subprocess
import sys
import tempfile
import unicodedata
import wave
from concurrent.futures import ProcessPoolExecutor, as_completed
from functools import lru_cache
from pathlib import Path

import numpy as np
import onnxruntime
import soxr
from piper import PhonemeType, PiperConfig, PiperVoice, SynthesisConfig

PIPER_DIR = Path(os.environ["LOCALAPPDATA"]) / "ClaudePetryk" / "models" / "piper"
WINVOICE = ["powershell", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
            "-File", str(Path(__file__).with_name("winvoice.ps1"))]
RATE = 16000
PEAK = 10 ** (-1 / 20)  # -1 dBFS
MAX_WORKERS = 3  # hard cap: the laptop must stay usable while the corpus is generated
CHUNK = 50  # jobs per worker task
STRESS = "́"
UK_VOWELS = set("аеєиіїоуюяАЕЄИІЇОУЮЯ")
IPA_VOWELS = set("aeiouyæɐɑɒɔəɛɨɪʊʌ")
PHRASES = {"uk": f"Пе{STRESS}трику, йди сюди", "ru": f"Пе{STRESS}трик, иди сюда",
           "pl": "Patryku, chodź tutaj", "en": "Patrick, come here"}


@lru_cache(maxsize=1)
def voices() -> dict:
    """Usable voices: id -> {engine, lang, locale, speakers (name -> id, {} if single), model | name}."""
    reg = {}
    for cfg in sorted(PIPER_DIR.glob("*.onnx.json")):
        vid = cfg.name.removesuffix(".onnx.json")
        locale = vid.split("-")[0]
        reg[vid] = {"engine": "piper", "lang": locale.split("_")[0], "locale": locale,
                    "speakers": json.loads(cfg.read_text(encoding="utf-8")).get("speaker_id_map", {}),
                    "model": str(cfg.with_suffix(""))}
    p = _powershell(["-List"])
    if p.returncode:
        print(f"warning: no Windows voices: {p.stderr.strip()}", file=sys.stderr)
        return reg
    for line in p.stdout.splitlines():
        v = json.loads(line)
        locale = v["culture"].replace("-", "_")
        short = v["name"].removeprefix("Microsoft ").removesuffix(" Desktop").lower().replace(" ", "_")
        reg[f"{v['engine']}-{locale}-{short}"] = {"engine": v["engine"], "lang": locale.split("_")[0],
                                                  "locale": locale, "speakers": {}, "name": v["name"]}
    return reg


def synth(text: str, voice_id: str, out_wav, length_scale: float = 1.0, speaker=None) -> float:
    """Speak text with voice_id into out_wav (16 kHz mono 16-bit PCM); return its duration in seconds.

    length_scale is relative to the voice's own default (> 1 slower). speaker: id (int) or name (str),
    multi-speaker Piper voices only.
    """
    v = voices()[voice_id]
    if v["engine"] == "piper":
        audio, rate, _ = _piper(v, text, length_scale, speaker)
        return _write(out_wav, audio, rate)
    with tempfile.TemporaryDirectory() as tmp:
        result = _windows(v, [(text, out_wav, length_scale, speaker)], Path(tmp))[0]
    if isinstance(result, Exception):
        raise result
    return result


def batch(jobs: list, workers: int = MAX_WORKERS):
    """Run jobs ({"text", "voice", "out", "length_scale"?, "speaker"?}) on at most 3 processes.

    Yields one result per job as soon as its chunk finishes (order not kept).
    """
    reg, groups = voices(), {}
    for i, j in enumerate(jobs):
        if not (isinstance(j, dict) and {"text", "voice", "out"} <= j.keys() and j["voice"] in reg):
            yield _result(i, j.get("out") if isinstance(j, dict) else None,
                          ValueError("a job needs text, out and a voice from 'synth.py list'"))
            continue
        groups.setdefault(j["voice"], []).append((i, j))  # one model load per chunk
    tasks = [(reg[vid], g[k:k + CHUNK]) for vid, g in groups.items() for k in range(0, len(g), CHUNK)]
    if not tasks:
        return
    with ProcessPoolExecutor(max_workers=max(1, min(workers, MAX_WORKERS, len(tasks)))) as pool:
        for future in as_completed([pool.submit(_run_chunk, v, chunk) for v, chunk in tasks]):
            yield from future.result()


def wav_stats(path) -> dict:
    """Format and level of a mono 16-bit WAV. speech = span of 10 ms frames within 40 dB of the loudest."""
    with wave.open(str(path), "rb") as w:
        rate, channels, bits = w.getframerate(), w.getnchannels(), 8 * w.getsampwidth()
    x, _ = _read_wav(path)
    n = rate // 100
    db = 10 * np.log10((x[: len(x) // n * n].reshape(-1, n) ** 2).mean(axis=1) + 1e-12)
    active = np.flatnonzero(db > db.max() - 40)
    span = x[active[0] * n:(active[-1] + 1) * n]
    return {"rate": rate, "channels": channels, "bits": bits, "duration": len(x) / rate,
            "speech": len(span) / rate, "lead": active[0] / 100, "trail": len(x) / rate - (active[-1] + 1) / 100,
            "rms_db": 10 * np.log10((span ** 2).mean()), "peak_db": 20 * np.log10(np.abs(x).max())}


def selfcheck(out_dir: Path) -> int:
    """Say the test phrase of each voice's language (up to 3 speakers per voice) at length_scale 1.0 and 2.0;
    check format, speech length, level and speed control. Returns the number of failed voices/speakers.

    Piper's length_scale is sublinear (pauses between phonemes do not stretch) and its durations are random
    (noise_w), so speed control only has to make speech at least 1.2x longer at length_scale 2.0."""
    jobs = []
    for vid, v in voices().items():
        ids = list(v["speakers"].values())
        for sid in ids[::max(1, len(ids) // 3)][:3] or [None]:
            for ls in (1.0, 2.0):
                tag = vid if sid is None else f"{vid}-s{sid}"
                jobs.append({"text": PHRASES[v["lang"]], "voice": vid, "speaker": sid, "length_scale": ls,
                             "out": str(out_dir / f"{tag}-ls{ls}.wav")})
    results = {r["job"]: r for r in batch(jobs)}
    failed = 0
    print(f"{'voice':34} {'spk':>4} {'dur s':>6} {'speech':>6} {'lead':>5} {'trail':>5} {'rms dB':>6} "
          f"{'x2.0':>5}  result  phonemes")
    for k in range(0, len(jobs), 2):
        job, base, slow = jobs[k], results[k], results[k + 1]
        problems = [r["error"] for r in (base, slow) if not r["ok"]]
        if not problems:
            s, s2 = wav_stats(base["out"]), wav_stats(slow["out"])
            ratio = s2["speech"] / s["speech"]
            problems = [name for name, bad in [
                ("format", (s["rate"], s["channels"], s["bits"]) != (RATE, 1, 16)),
                ("speech length", not 0.6 <= s["speech"] <= 3.5),
                ("level", not -30 <= s["rms_db"] <= -8 or abs(s["peak_db"] + 1) > 0.1),
                ("speed control", ratio < 1.2)] if bad]
            print(f"{job['voice']:34} {'-' if job['speaker'] is None else job['speaker']:>4} {s['duration']:6.2f} "
                  f"{s['speech']:6.2f} {s['lead']:5.2f} {s['trail']:5.2f} {s['rms_db']:6.1f} {ratio:5.2f}  "
                  f"{'FAIL ' + ','.join(problems) if problems else 'ok'}  {base.get('phonemes', '')}")
        else:
            print(f"{job['voice']:34} {job['speaker']!s:>4}  FAIL {problems}")
        failed += bool(problems)
    print(f"{len(jobs) // 2 - failed}/{len(jobs) // 2} ok; WAVs in {out_dir}")
    return failed


def _powershell(args: list) -> subprocess.CompletedProcess:
    return subprocess.run(WINVOICE + args, capture_output=True, text=True, encoding="utf-8", errors="replace",
                          creationflags=subprocess.CREATE_NO_WINDOW)


@lru_cache(maxsize=2)  # a worker handles one voice per chunk; keep RAM bounded
def _piper_voice(model: str) -> PiperVoice:
    opts = onnxruntime.SessionOptions()
    opts.intra_op_num_threads = opts.inter_op_num_threads = 1  # one core per worker process
    return PiperVoice(
        session=onnxruntime.InferenceSession(model, sess_options=opts, providers=["CPUExecutionProvider"]),
        config=PiperConfig.from_dict(json.loads(Path(model + ".json").read_text(encoding="utf-8"))))


def _piper(v: dict, text: str, length_scale: float, speaker):
    voice = _piper_voice(v["model"])
    if voice.config.phoneme_type == PhonemeType.TEXT:
        text = text.lower()  # its symbol map is lowercase only; piper silently drops unknown symbols
    elif STRESS in text and voice.config.espeak_voice == "uk":
        text = _uk_stress(voice, text)
    sid = speaker
    if isinstance(speaker, str):  # a name first: libritts_r speakers are named like "3922"
        sid = v["speakers"].get(speaker, int(speaker) if speaker.isdigit() else None)
    if speaker is not None and sid not in v["speakers"].values():
        raise ValueError(f"voice has no speaker {speaker!r}")
    syn = SynthesisConfig(speaker_id=sid, length_scale=voice.config.length_scale * length_scale)
    chunks = list(voice.synthesize(text, syn_config=syn))
    if not chunks:
        raise ValueError("nothing to speak")
    return (np.concatenate([c.audio_float_array for c in chunks]), voice.config.sample_rate,
            " ".join("".join(c.phonemes) for c in chunks))


def _uk_stress(voice: PiperVoice, text: str) -> str:
    """espeak-ng 'uk' ignores U+0301: phonemize the text without the marks, move the stress inside each marked
    word's phonemes and hand piper the whole utterance as one [[raw phoneme]] block (punctuation included)."""
    text = unicodedata.normalize("NFC", text)
    ph = " ".join("".join(s) for s in voice.phonemize(text.replace(STRESS, "")))
    for word in sorted(set(re.findall(rf"\w*{STRESS}\w*", text)), key=len, reverse=True):  # Петрику before Петрик
        plain = "".join(voice.phonemize(word.replace(STRESS, ""))[0]).strip()
        bare = plain.replace("ˈ", "").replace("ˌ", "")
        nth = sum(ch in UK_VOWELS for ch in word[:word.index(STRESS)]) - 1
        vowels = [k for k, ch in enumerate(bare) if ch in IPA_VOWELS]
        if plain not in ph or not 0 <= nth < len(vowels):
            raise ValueError(f"cannot move the stress of {word!r} in /{ph}/")
        ph = ph.replace(plain, bare[:vowels[nth]] + "ˈ" + bare[vowels[nth]:])
    return f"[[{ph}]]"


def _windows(v: dict, jobs: list, tmp: Path) -> list:
    """[(text, out, length_scale, speaker)] in one PowerShell run -> per job its duration or the exception."""
    results, todo = [None] * len(jobs), []
    for k, (text, _, length_scale, speaker) in enumerate(jobs):
        if speaker is not None:
            results[k] = ValueError(f"{v['name']} has a single speaker")
        elif not 1 / 6 <= length_scale <= 2:  # OneCore SpeakingRate range 0.5..6
            results[k] = ValueError("Windows voices need 1/6 <= length_scale <= 2")
        else:
            todo.append({"engine": v["engine"], "voice": v["name"], "text": text,
                         "out": str(tmp / f"{k}.wav"), "rate": 1 / length_scale})
    if not todo:
        return results
    jobs_file = tmp / "jobs.jsonl"
    jobs_file.write_text("".join(json.dumps(j, ensure_ascii=False) + "\n" for j in todo), encoding="utf-8")
    p = _powershell(["-Jobs", str(jobs_file)])
    errors = dict(line.split("\t", 2)[1:] for line in p.stderr.splitlines() if line.startswith("FAIL\t"))
    for k, (_, out, _, _) in enumerate(jobs):
        if results[k] is None:
            native = tmp / f"{k}.wav"
            try:
                results[k] = _write(out, *_read_wav(native))
            except Exception as e:  # report PowerShell's reason when it gave one
                results[k] = RuntimeError(errors.get(str(native)) or p.stderr.strip() or repr(e))
    return results


def _run_chunk(v: dict, chunk: list) -> list:
    jobs = [(j["text"], j["out"], float(j.get("length_scale", 1.0)), j.get("speaker")) for _, j in chunk]
    if v["engine"] != "piper":
        with tempfile.TemporaryDirectory() as tmp:
            return [_result(i, j["out"], r) for (i, j), r in zip(chunk, _windows(v, jobs, Path(tmp)))]
    out = []
    for (i, j), (text, wav, length_scale, speaker) in zip(chunk, jobs):
        try:
            audio, rate, phonemes = _piper(v, text, length_scale, speaker)
            out.append(_result(i, wav, _write(wav, audio, rate), phonemes))
        except Exception as e:  # one bad job must not stop its chunk
            out.append(_result(i, wav, e))
    return out


def _result(i, out, r, phonemes=None) -> dict:
    if isinstance(r, Exception):
        return {"job": i, "out": out, "ok": False, "error": f"{type(r).__name__}: {r}"}
    return {"job": i, "out": out, "ok": True, "duration": round(r, 3), **({"phonemes": phonemes} if phonemes else {})}


def _read_wav(path):
    with wave.open(str(path), "rb") as w:
        if (w.getnchannels(), w.getsampwidth()) != (1, 2):
            raise ValueError(f"expected mono 16-bit PCM: {path}")
        return np.frombuffer(w.readframes(w.getnframes()), "<i2").astype(np.float32) / 32768, w.getframerate()


def _write(out_wav, audio: np.ndarray, rate: int) -> float:
    x = soxr.resample(audio, rate, RATE) if rate != RATE else audio  # soxr default quality is HQ
    peak = float(np.abs(x).max()) if len(x) else 0.0
    if peak < 1e-4:
        raise ValueError("synthesized audio is silent")
    pcm = np.round(x * (PEAK / peak * 32767)).astype("<i2")
    Path(out_wav).parent.mkdir(parents=True, exist_ok=True)
    with wave.open(str(out_wav), "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(RATE)
        w.writeframes(pcm.tobytes())
    return len(pcm) / RATE


def main():
    for stream in (sys.stdout, sys.stderr):  # a redirected console uses cp1252, which has no Cyrillic
        stream.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    sub.add_parser("list", help="show usable voices")
    say = sub.add_parser("say", help="synthesize one text")
    say.add_argument("text")
    say.add_argument("voice")
    say.add_argument("out")
    say.add_argument("--length-scale", type=float, default=1.0)
    say.add_argument("--speaker", help="speaker name or id (multi-speaker Piper voices)")
    run = sub.add_parser("batch", help="run a JSONL file of jobs")
    run.add_argument("jobs")
    run.add_argument("--workers", type=int, default=MAX_WORKERS, help="at most 3")
    check = sub.add_parser("selfcheck", help="sanity-check every voice")
    check.add_argument("--out", type=Path, default=Path(__file__).parent / "out" / "selfcheck")
    a = ap.parse_args()

    if a.cmd == "list":
        for vid, v in voices().items():
            print(f"{vid:34} {v['engine']:8} {v['lang']:3} {v['locale']:6} {len(v['speakers']) or 1:4} speaker(s)")
    elif a.cmd == "say":
        print(f"{synth(a.text, a.voice, a.out, a.length_scale, a.speaker):.2f} s")
    elif a.cmd == "batch":
        lines = Path(a.jobs).read_text(encoding="utf-8").splitlines()
        failed = 0
        for r in batch([json.loads(line) for line in lines if line.strip()], a.workers):
            print(json.dumps(r, ensure_ascii=False), flush=True)
            failed += not r["ok"]
        sys.exit(1 if failed else 0)
    else:
        sys.exit(1 if selfcheck(a.out) else 0)


if __name__ == "__main__":
    main()
