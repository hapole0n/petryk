"""Charts of the README from the committed benchmark results. No engine runs here.

    python tools/film/charts.py        writes docs/assets/engines.png, languages.png and live.png, and results.json
"""

import csv
import json
import sys
from datetime import datetime
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools" / "style"))
from wykres import GOLD, GRAY, NAVY, RED, TEAL, okno, plt  # noqa: E402

BENCH = ROOT / "tools" / "kws-bench" / "results"
ACCEPT = ROOT / "docs" / "acceptance"
OUT = ROOT / "docs" / "assets"
CHOICE = ("U: kws-g-b1 ∪ uk-LM b10 gated", "thr=0.3 + uk-LM b10 gated final+partial")


def rows() -> list[dict]:
    with (BENCH / "metrics.csv").open(encoding="utf-8") as f:
        return list(csv.DictReader(f))


def pick(table: list[dict], config: str, variant: str) -> dict:
    return next(r for r in table if (r["config"], r["variant"]) == (config, variant))


def family(config: str) -> str | None:
    if config.startswith("U:"):
        return "two or three together"
    if config.startswith("kws"):
        return "keyword spotter (sherpa-onnx)"
    if config.startswith("vosk"):
        return "Vosk, list of words" if not config.lower().endswith("-lm") else "Vosk, whole language model"
    return "Whisper after a voice detector" if config.startswith("wh") else None


def engines(table: list[dict]) -> None:
    looks = {"two or three together": (GRAY, "o", 16), "keyword spotter (sherpa-onnx)": (NAVY, "s", 26), "Vosk, list of words": (RED, "^", 30),
             "Vosk, whole language model": (GOLD, "D", 34), "Whisper after a voice detector": ("#7a3b96", "v", 40)}
    fig, ax = plt.subplots(figsize=(8.2, 4.5))
    shown = 0
    for name, (color, marker, size) in looks.items():
        pts = [(max(float(r["fa_per_h_bg"]), 0.25), 100 * float(r["recall_clean"])) for r in table
               if family(r["config"]) == name and r["fa_per_h_bg"] and float(r["bg_hours"]) > 1.9 and "vadgate" not in r["variant"]]
        shown += len(pts)
        ax.scatter(*zip(*pts), s=size, c=color, marker=marker, label=name, alpha=0.75, linewidths=0)
    c = pick(table, *CHOICE)
    x, y = float(c["fa_per_h_bg"]), 100 * float(c["recall_clean"])
    ax.scatter([x], [y], s=190, facecolors="none", edgecolors=TEAL, linewidths=2.6, zorder=5)
    ax.annotate(f"in the widget:\n{y:.1f} % heard, {x:.1f} per hour", (x, y), (1.7, 9), color=TEAL, weight="bold", arrowprops={"arrowstyle": "-", "color": TEAL})
    ax.set_xscale("log")
    ax.set_xticks([0.25, 0.5, 1, 2, 5, 10, 20, 50, 100, 300], ["0", "0.5", "1", "2", "5", "10", "20", "50", "100", "300"])
    ax.minorticks_off()
    ax.set_ylim(0, 102)
    ax.set_xlabel("false alarms per hour, in 1.97 hours of speech, music and noise without the name")
    ax.set_ylabel("calls heard, % of 320")
    ax.legend(loc="lower right", fontsize=8.5)
    okno(fig, OUT / "engines.png", "engines.csv", "chart", status=[f"{shown} of {len(table)} settings, the rest is in metrics.csv", "synthetic speech, 6.12.2026"])


def languages(table: list[dict]) -> None:
    bars = [("keyword spotter alone", pick(table, "kws-g-b1", "thr=0.3"), NAVY), ("Vosk Ukrainian alone", pick(table, "vosk-uknanob10-lm", "final+partial"), GOLD),
            ("both, as in the widget", pick(table, *CHOICE), TEAL)]
    fig, ax = plt.subplots(figsize=(8.2, 3.5))
    langs = [("en", "English\n70 calls"), ("pl", "Polish\n90"), ("uk", "Ukrainian\n100"), ("ru", "Russian\n60")]
    for i, (name, r, color) in enumerate(bars):
        ys = [100 * float(r[f"recall_clean_{k}"]) for k, _ in langs]
        xs = [j + (i - 1) * 0.27 for j in range(4)]
        ax.bar(xs, ys, 0.25, color=color, label=name)
        for a, b in zip(xs, ys):
            ax.text(a, b + 1.5, f"{b:.0f}", ha="center", fontsize=9)
    ax.set_xticks(range(4), [n for _, n in langs])
    ax.set_ylim(0, 112)
    ax.set_ylabel("calls heard, %")
    ax.grid(axis="x", visible=False)
    ax.legend(loc="upper right", fontsize=9)
    okno(fig, OUT / "languages.png", "languages.csv", "chart", status=["clean recordings, threshold 0.30"])


def samples(name: str) -> list[dict]:
    with (ACCEPT / name).open(encoding="utf-8-sig") as f:
        return list(csv.DictReader(f))


def live() -> dict:
    run = [r for r in samples("4b_live_10min.csv") if float(r["private_ws_mb"]) > 0]
    t = [float(r["t_s"]) / 60 for r in run]
    mem = [float(r["private_ws_mb"]) for r in run]
    cpu = [100 * (float(b["cpu_s"]) - float(a["cpu_s"])) / (float(b["t_s"]) - float(a["t_s"])) for a, b in zip(run, run[1:])]
    fig, (a, b) = plt.subplots(1, 2, figsize=(8.2, 2.7))
    a.plot(t, mem, color=TEAL)
    a.set(xlabel="minutes", ylabel="MB", title="private working set", ylim=(0, 260))
    b.plot(t[1:], cpu, color=NAVY)
    b.set(xlabel="minutes", ylabel="% of one core", title="processor", ylim=(0, None))
    okno(fig, OUT / "live.png", "live_10min.csv", "chart", status=["live microphone, Windows 11 laptop", "6.12.2026, 19:40 to 19:52"])
    steady = run[6:]
    seconds = float(steady[-1]["t_s"]) - float(steady[0]["t_s"])
    return {"minutes": round(t[-1], 1), "cpu_percent_of_one_core": round(100 * (float(steady[-1]["cpu_s"]) - float(steady[0]["cpu_s"])) / seconds, 1),
            "private_working_set_mb_mean": round(sum(float(r["private_ws_mb"]) for r in steady) / len(steady)), "private_working_set_mb_max": round(max(mem)),
            "private_bytes_mb_mean": round(sum(float(r["private_bytes_mb"]) for r in steady) / len(steady)),
            "private_bytes_mb_max": round(max(float(r["private_bytes_mb"]) for r in run))}


def numbers(table: list[dict]) -> dict:
    out = {}
    for name, key in {"widget": CHOICE, "spotter_alone": ("kws-g-b1", "thr=0.3"), "vosk_four_languages": ("vosk4[en+pl+ru+uk-nano]", "final+partial"),
                      "vosk_four_languages_whole_model": ("U: LM en+pl+ru+uk", "en-LM final+partial + pl-LM final+partial + ru-LM final+partial + uk-LM final+partial"),
                      "whisper_tiny": ("wh-tiny", "any(fuzzy)")}.items():
        r = pick(table, *key)
        out[name] = {"setting": " | ".join(key), "calls_heard_percent": round(100 * float(r["recall_clean"]), 1), "noisy_percent": round(100 * float(r["recall_noisy"]), 1),
                     "false_alarms": int(r["fa_bg"]), "background_hours": float(r["bg_hours"]), "false_alarms_per_hour": round(float(r["fa_per_h_bg"]), 1),
                     "similar_words_percent": round(100 * float(r["hard_far"]), 1), "delay_median_s": float(r["lat_med_s"])}
    return out


def memory() -> dict:
    """Largest private working set in five minutes of television, one run each. Four Vosk models ran with the list of words only."""
    with (BENCH / "resources.csv").open(encoding="utf-8") as f:
        mb = {(r["config"], r["chunk"]): round(float(r["private_ws_max_mb"])) for r in csv.DictReader(f)}
    return {"source": "tools/kws-bench/results/resources.csv", "vosk_four_languages_list_of_words": mb["res-vosk-4-rt", "tv5"],
            "spotter_and_vosk_ukrainian": mb["res-final-uknanob10-rt", "tv5"]}


def main() -> None:
    OUT.mkdir(parents=True, exist_ok=True)
    table = rows()
    engines(table)
    languages(table)
    path = ROOT / "results.json"
    results = json.loads(path.read_text(encoding="utf-8")) if path.exists() else {}
    results["benchmark_2026_12_06"] = {"source": "tools/kws-bench/results/metrics.csv", "settings": len(table), **numbers(table)}
    results["memory_mb_2026_12_06"] = memory()
    results["live_2026_12_06"] = {"source": "docs/acceptance/4b_live_10min.csv", **live()}
    results["charts_drawn"] = datetime.now().date().isoformat()
    path.write_text(json.dumps(results, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(results, ensure_ascii=False, indent=1))


if __name__ == "__main__":
    main()
