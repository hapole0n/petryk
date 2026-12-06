"""Review of docs/KWS_BENCHMARK.md: is the spliced positive corpus easier than natural speech?

Renders every non-isolated clean base of corpus/pos both ways: spliced from its separately synthesized pieces (what
make_pos.py does for 4 of 5 bases) and spoken as one natural sentence (what it does for every 5th). Same voice,
speaker, length_scale, keyword piece and simulated room (make_pos.py's seeds). The half that is already in the
corpus must come out bit-identical. New TTS goes to out/review/pieces; corpus/ and out/pos-pieces stay untouched.

  .venv\\Scripts\\python -I review\\build_paired.py [--seed 7]
Output: out/review/paired/{natural,spliced}/<lang>/*.wav and manifest.jsonl; then run_review.py, review_eval.py.
"""
import json
import sys
from pathlib import Path

import numpy as np

KB = Path(__file__).resolve().parents[1]
SEED = int(sys.argv[sys.argv.index("--seed") + 1]) if "--seed" in sys.argv else 7
sys.path.insert(0, str(KB))
import make_pos as mp  # noqa: E402

REV = KB / "out" / "review"
OUT = REV / "paired"
_corpus_piece_path = mp.piece_path


def piece_path(b, text):
    """Pieces and the 56 corpus sentences from the corpus cache; the new sentences from the review cache."""
    p = _corpus_piece_path(b, text)
    if text == b["text"] and not p.exists():
        return REV / "pieces" / p.relative_to(mp.PIECES)
    return p


mp.piece_path = piece_path  # build_base and synthesize look the name up at call time


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    manifest = [json.loads(line) for line in open(mp.OUT / "manifest.jsonl", encoding="utf-8")]
    clean = {r["base"]: r for r in manifest if r["split"] == "clean"}
    bases = mp.plan(SEED)
    for b in bases:  # the plan must be the corpus' plan
        r = clean[b["base"]]
        assert (r["voice"], r["speaker"], r["text"], r["kw_approx"]) == (b["voice"], b["speaker"], b["text"], b["natural"]), b
    todo = [b for b in bases if b["position"] != "isolated"]
    natural = [dict(b, natural=True) for b in todo]
    for out, err in mp.synthesize(natural, 3).items():
        print("synthesis failed:", out, err)
    rows = []
    for version, group in (("natural", natural), ("spliced", [dict(b, natural=False) for b in todo])):
        for b in group:
            r = mp.build_base(b, np.random.default_rng([SEED, b["base"]]))
            if isinstance(r, str):
                print(f"dropped {version} base {b['base']}: {r}")
                continue
            clip, kw0, kw1 = r
            audio, f = mp.render("clean", None, clip, np.random.default_rng([SEED, b["base"], 0]), [])
            c = clean[b["base"]]
            assert (f["augmentation"], f["rt60"]) == (c["augmentation"], c["rt60"]), (b["base"], f)
            rel = f"{version}/{b['lang']}/b{b['base']:03d}_{b['tag']}_{b['position']}.wav"
            mp.write_pcm16(OUT / rel, audio)
            rows.append({"path": rel, "version": version, "split": "clean", "lang": b["lang"], "form": b["form"],
                         "position": b["position"], "voice": b["voice"], "speaker": b["speaker"], "text": b["text"],
                         "augmentation": f["augmentation"], "duration_s": round(len(audio) / mp.RATE, 3),
                         "kw_start_s": round(kw0 / mp.RATE, 3), "kw_end_s": round(kw1 / mp.RATE, 3),
                         "kw_approx": version == "natural", "base": b["base"],
                         "corpus_path": c["path"] if c["kw_approx"] == (version == "natural") else None})
    with open(OUT / "manifest.jsonl", "w", encoding="utf-8", newline="\n") as fh:
        fh.writelines(json.dumps(r, ensure_ascii=False) + "\n" for r in rows)
    twins = [r for r in rows if r["corpus_path"]]
    same = sum(np.array_equal(mp.synth._read_wav(mp.OUT / r["corpus_path"])[0], mp.synth._read_wav(OUT / r["path"])[0])
               for r in twins)
    print(f"{len(rows)} clips; {len(twins)} also in the corpus, {same} of them bit-identical")
    assert same == len(twins), "the corpus half differs: seeds or pieces are not the corpus' ones"


if __name__ == "__main__":
    main()
