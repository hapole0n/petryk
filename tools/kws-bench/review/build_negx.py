"""Review of docs/KWS_BENCHMARK.md: confusables missing from texts/hard_negatives.txt.

Synthesizes review/hard_review.txt (every phrase x every voice of its language, length_scale 1.0) with make_neg.py's
own job and voice helpers into out/review/negx/ (corpus/neg stays untouched). Piper is random from run to run, so a
rebuild is a new sample of the same design.

  .venv\\Scripts\\python -I review\\build_negx.py
Then: run_review.py out/review/negx negx-bench kws-g-b1 vosk-uknanob10-lm-gated vosk-ru-lm; review_eval.py.
"""
import re
import shutil
import sys
from pathlib import Path

KB = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(KB))
import make_neg as mn  # noqa: E402

mn.NEG = KB / "out" / "review" / "negx"  # tts_job and entry look the name up at call time


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    groups, key = {}, None
    for s in mn.lines(Path(__file__).with_name("hard_review.txt")):
        if s.startswith("["):
            key = tuple(s.strip("[]").split(" ", 2))
        else:
            groups.setdefault(key, []).append(s)
    bad = [s for v in groups.values() for s in v if mn.KEYWORD.search(s.replace("+", ""))]
    assert not bad, f"keyword in a negative text: {bad}"
    shutil.rmtree(mn.NEG, ignore_errors=True)
    jobs = []
    for (group, lang, word), phrases in groups.items():
        slug = re.sub(r"\W+", "_", word.lower())
        pairs = [(k, v) for k in range(len(phrases)) for v in mn.voice_list(lang, 3)]
        jobs += [mn.tts_job("hard", lang, phrases[k], vid, spk, 1.0, f"{group}-{slug}-{i:02d}", group=group, word=word)
                 for i, (k, (vid, spk)) in enumerate(pairs)]
    entries = mn.synthesize(jobs)
    mn.write_jsonl(mn.NEG / "manifest.jsonl", entries)
    print(f"{len(entries)} of {len(jobs)} clips -> {mn.NEG}")


if __name__ == "__main__":
    main()
