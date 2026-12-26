"""Scores KwsBench runs against the corpus manifests (dev tool).

Usage: python -I -X utf8 bench_eval.py
Reads out/bench/<config>/<chunk>.jsonl (written by bench_run.py) and corpus/{pos,neg}/manifest.jsonl.
Writes results/metrics.csv (one row per detector variant), results/details.json (per form, per word, false alarm
list) and results/resources.csv (CPU and memory of the res-* runs).

Rules:
- An event is (evidence time, decision time). Evidence = when the word was heard (Vosk/Whisper word end, KWS hit
  time); decision = when the app would know (KWS hit time, Vosk report time, or verifier window end + Whisper time).
- Positive clip: hit if an event's evidence time is >= kw_start (-0.5 s for clips whose span is approximate).
  Latency = first hit's decision time - kw_end, on clips with an exact span.
- Negative audio: events closer than MERGE_S are one false alarm (the hare holds FINGER for seconds anyway).
"""
import csv
import json
import math
import os
import re
import statistics
from collections import Counter, defaultdict

HERE = os.path.dirname(os.path.abspath(__file__))
OUT = os.path.join(HERE, 'out', 'bench')
RES = os.path.join(HERE, 'results')
POS = os.path.join(HERE, 'corpus', 'pos')
NEG = os.path.join(HERE, 'corpus', 'neg')
MERGE_S = 2.0
VAD_MIN_SILENCE = 0.3  # KwsBench default: a VAD segment is emitted this long after its speech ends
# Keyword regexes for Whisper text. STRICT is the harness default (Matcher.Default in Program.cs). FUZZY also takes
# the near misses Whisper writes for Slavic speech: b for p (Бетрик, Batrik), l for r (Петлик), o/y after p (Потреку).
STRICT = re.compile(r"p[ae]h?tt?r[iyíeę]{1,2}(?:ck|k|c)(?:a|u|iem|om|em|owi|ie|i)?\b"
                    r"|п[еэаєі]тр[иіыїе]{1,2}к(?:а|у|ом|ові|е|и|ів)?\b", re.I)
FUZZY = re.compile(r"[pb](?:[aeyæ]|ie|ye)h?tt?[rl][iyíeęɪ]{1,2}(?:ck|k|c)(?:a|u|iem|om|em|owi|ie|i)?\b"
                   r"|[пб][еэаєіиыо]т[рл][иіыїеэ]{1,2}к(?:а|у|ом|ові|е|и|ів)?\b", re.I)
VOSK_COMBOS = {  # name -> per-model runs whose detections are joined (recognizers are independent)
    'vosk4[en+pl+ru+uk-nano]': ['vosk-en', 'vosk-pl', 'vosk-ru', 'vosk-uknano'],
    'vosk4[en+pl+ru+uk-small]': ['vosk-en', 'vosk-pl', 'vosk-ru', 'vosk-uksmall'],
    'vosk3[en+pl+uk-nano]': ['vosk-en', 'vosk-pl', 'vosk-uknano'],
    'vosk3[en+pl+uk-small]': ['vosk-en', 'vosk-pl', 'vosk-uksmall'],
    'vosk3[en+pl+ru]': ['vosk-en', 'vosk-pl', 'vosk-ru'],
    'vosk4[en+pl+ru+uk-nano-LM]': ['vosk-en', 'vosk-pl', 'vosk-ru', 'vosk-uknano-lm'],
    'vosk4-nodecoys[en+pl+ru+uk-nano]': ['vosk-en-nodec', 'vosk-pl-nodec', 'vosk-ru-nodec', 'vosk-uknano-nodec'],
    'casc-vosk3[en+pl+ru]->tiny': ['casc-vosk-en-tiny', 'casc-vosk-pl-tiny', 'casc-vosk-ru-tiny'],
}


# Detector unions: an event from any member counts (e.g. KWS for en/pl joined with the uk LM for uk/ru).
# name -> [variant]; a variant is (label, [(run, detector)]), built with U().
UNIONS = {}


def U(*members):
    """One union variant from (run, label, detector) members."""
    return (' + '.join(l for _, l, _ in members), [(m, f) for m, _, f in members])


def key(path):
    return os.path.normcase(os.path.normpath(path if os.path.isabs(path) else os.path.join(HERE, path)))


def jsonl(path):
    with open(path, encoding='utf-8') as f:
        return [json.loads(line) for line in f if line.strip()]


def load_corpus():
    pos = {key(os.path.join(POS, r['path'])): r for r in jsonl(os.path.join(POS, 'manifest.jsonl'))}
    neg = {key(os.path.join(NEG, r['path'])): r for r in jsonl(os.path.join(NEG, 'manifest.jsonl'))}
    segs = {}
    for k, r in neg.items():
        if r['category'] == 'streams':
            segs[k] = [s for s in jsonl(os.path.join(NEG, r['segments']))]
    return pos, neg, segs


def load_run(name):
    """file key -> file record, plus the summaries of the finished chunks. None if no chunk is finished."""
    d = os.path.join(OUT, name)
    if not os.path.isdir(d):
        return None
    files, summaries = {}, []
    for fn in sorted(os.listdir(d)):
        if not fn.endswith('.jsonl'):
            continue
        try:
            rows = jsonl(os.path.join(d, fn))
        except json.JSONDecodeError:  # still being written
            continue
        if not rows or rows[-1].get('type') != 'summary':
            continue  # incomplete chunk: score the run on the finished ones
        summaries.append(dict(rows[-1], chunk=fn[:-len('.jsonl')]))
        for r in rows[:-1]:
            files[key(r['file'])] = r
    return (files, summaries) if summaries else None


def join_runs(runs):
    """Union of detections per file over several runs, on the files that every run covers (a run may lack chunks)."""
    common = set.intersection(*(set(fs) for fs, _ in runs))
    files = {}
    for fs, _ in runs:
        for k in common:
            r = fs[k]
            files.setdefault(k, {'file': r['file'], 'dur': r['dur'], 'detections': []})['detections'] += r['detections']
    return files


# ---- detector variants: rec -> [(evidence_t, decision_t)] ----

def verified_ok(v, rx):
    return bool(v) and (bool(rx.search(v['text'])) if rx else v['ok'])


def ev_kws(thr, verified=False, gate=None, post=0.3, rx=None, ms=None):
    """rx: re-judge the Whisper transcript with another regex; ms: Whisper time per call measured on an idle machine
    (quality runs share the CPU, so their own Whisper times are inflated)."""
    def f(rec):
        out = []
        for d in rec['detections']:
            if d['src'] != 'kws' or (thr is not None and abs((d.get('thr') or 0) - thr) > 1e-6):
                continue
            if gate is not None and not gate(rec, d['t']):
                continue
            if verified:
                v = d.get('verify')
                if verified_ok(v, rx):
                    out.append((d['t'], d['t'] + post + (ms or v['ms']) / 1000))
            else:
                out.append((d['t'], d['t']))
        return out
    return f


def ev_vosk(partial=True, minconf=0.0, verified=False, post=0.3, rx=None, ms=None):
    def f(rec):
        out = []
        for d in rec['detections']:
            kind = d['src'].split(':')[0]
            if kind not in ('vosk', 'vosk-partial') or (kind == 'vosk-partial' and not partial):
                continue
            if kind == 'vosk' and (d.get('score') or 0) < minconf:
                continue
            evidence = d['end'] if d.get('end') is not None else d['t']
            if verified:
                v = d.get('verify')
                if verified_ok(v, rx):  # the harness verifies [end - pre, end + post] as soon as that audio exists
                    out.append((evidence, max(d['t'], evidence + post) + (ms or v['ms']) / 1000))
            else:
                out.append((evidence, d['t']))
        return out
    return f


def ev_whisper(minprob=0.0):
    def f(rec):
        return [(d['end'] if d.get('end') is not None else d['t'], d['t'])
                for d in rec['detections'] if d['src'] == 'whisper' and (d.get('score') or 0) >= minprob]
    return f


def ev_whisper_text(rx):
    """Engine whisper re-judged with another regex on the VAD segment transcripts; decision = segment emitted
    (end + VAD min silence) + Whisper time."""
    def f(rec):
        return [(v['e'], v['e'] + VAD_MIN_SILENCE + (v.get('ms') or 0) / 1000)
                for v in rec.get('vad') or [] if rx.search(v.get('text') or '')]
    return f


def vad_gate(vad_files, before=1.5):
    """Keep a hit only if Silero VAD saw speech that ended at most `before` s earlier (or is still going)."""
    def g(rec, t):
        v = vad_files.get(key(rec['file']))
        return v is not None and any(s['s'] <= t and s['e'] >= t - before for s in v.get('vad') or [])
    return g


# ---- metrics ----

def merge(times):
    n, last = 0, -1e9
    for t in sorted(times):
        if t - last > MERGE_S:
            n += 1
        last = t
    return n


def clusters(events):
    """First event of each false alarm: events closer than MERGE_S in decision time are one (same chaining as merge)."""
    out, last = [], -1e9
    for e in sorted(events, key=lambda e: e[1]):
        if e[1] - last > MERGE_S:
            out.append(e)
        last = e[1]
    return out


def wilson(k, n, z=1.96):
    if n == 0:
        return (0.0, 0.0)
    p = k / n
    c = z * math.sqrt(p * (1 - p) / n + z * z / (4 * n * n)) / (1 + z * z / n)
    m = (p + z * z / (2 * n)) / (1 + z * z / n)
    return (m - c, m + c)


def poisson_ub(n, conf=0.95):
    """One-sided upper confidence bound of a Poisson mean after observing n events (n = 0 gives 3.0)."""
    cdf = lambda lam: sum(math.exp(k * math.log(lam) - lam - math.lgamma(k + 1)) for k in range(n + 1)) if lam > 0 else 1.0
    lo, hi = 0.0, n + 10.0 * math.sqrt(n + 1) + 10.0
    for _ in range(60):
        mid = (lo + hi) / 2
        lo, hi = (mid, hi) if cdf(mid) > 1 - conf else (lo, mid)
    return hi


def pct(xs, q):
    if not xs:
        return None
    xs = sorted(xs)
    return xs[min(len(xs) - 1, max(0, math.ceil(q * len(xs)) - 1))]


def attribute(segs, t):
    """What was playing in a stream when a false alarm fired: the speech turn ending last before t, else the bed."""
    best = None
    for s in segs:
        if s['track'] == 'speech' and s['start'] - 0.2 <= t <= s['end'] + 2.0 and (best is None or s['start'] > best['start']):
            best = s
    if best:
        return f"{best['category']}: {best.get('text', '')}"
    beds = [s['category'] for s in segs if s['track'] == 'background' and s['start'] <= t <= s['end']]
    return 'background: ' + ('+'.join(beds) or 'quiet')


def score(files, fn, pos, neg, segs):
    rec_by = defaultdict(lambda: [0, 0])
    lat, early, fa, fa_hardturn = [], 0, Counter(), 0
    hours = Counter()
    hard = defaultdict(lambda: [0, 0])
    fa_list = []
    for k, rec in files.items():
        events = fn(rec)
        if k in pos:
            m = pos[k]
            tol = 0.5 if m['kw_approx'] else 0.1
            hits = [e for e in events if e[0] >= m['kw_start_s'] - tol]
            early += len(hits) < len(events)
            hit = bool(hits)
            for g in ('all', m['split'], f"{m['split']}/{m['lang']}", f"{m['split']}/form/{m['lang']}:{m['form']}",
                      f"{m['split']}/pos/{m['position']}", f"{m['split']}/aug/{m['augmentation']}"):
                rec_by[g][0] += hit
                rec_by[g][1] += 1
            if hit and m['split'] == 'clean' and not m['kw_approx']:
                lat.append(min(e[1] for e in hits) - m['kw_end_s'])
        elif k in neg:
            m = neg[k]
            cat = m['category']
            hours[cat] += rec['dur'] / 3600
            cl = clusters(events)
            n = len(cl)
            fa[cat] += n
            if k in segs:  # streams: false alarms fired by one of the embedded hard-negative turns
                fa_hardturn += sum(attribute(segs[k], e[0]).startswith('hard:') for e in cl)
            if cat == 'hard':
                for g in (f"{m['lang']}/{m['word']}", f"group/{m['group']}", 'all'):
                    hard[g][0] += n > 0
                    hard[g][1] += 1
            elif n:
                where = [attribute(segs[k], e[0]) for e in events] if k in segs else [m.get('text', '')]
                fa_list.append({'file': m['path'], 'cat': cat, 'lang': m.get('lang'), 'n': n,
                                't': sorted(round(e[1], 2) for e in events), 'what': where})
    bg_h = sum(hours[c] for c in ('ordinary', 'music', 'noise', 'streams'))
    bg_n = sum(fa[c] for c in ('ordinary', 'music', 'noise', 'streams'))
    r = {g: v[0] / v[1] for g, v in rec_by.items() if v[1]}
    lo, hi = wilson(*rec_by['clean'])
    row = {
        'recall_clean': r.get('clean'), 'recall_clean_lo95': lo, 'recall_clean_hi95': hi,
        **{f'recall_{s}': r.get(s) for s in ('noisy', 'quiet', 'reverb', 'all')},
        **{f'recall_clean_{l}': r.get(f'clean/{l}') for l in ('uk', 'pl', 'en', 'ru')},
        'early_clips': early,
        'lat_med_s': statistics.median(lat) if lat else None, 'lat_p95_s': pct(lat, 0.95),
        'fa_bg': bg_n, 'bg_hours': bg_h, 'fa_per_h_bg': bg_n / bg_h if bg_h else None,
        'fa_per_h_bg_ub95': poisson_ub(bg_n) / bg_h if bg_h else None,
        'fa_bg_hardturns': fa_hardturn,
        'fa_per_h_bg_excl_hardturns': (bg_n - fa_hardturn) / bg_h if bg_h else None,
        'fa_streams': fa['streams'], 'fa_ordinary': fa['ordinary'], 'fa_music': fa['music'], 'fa_noise': fa['noise'],
        'hard_far': hard['all'][0] / hard['all'][1] if hard['all'][1] else None,
        'hard_far_spec': hard['group/spec'][0] / hard['group/spec'][1] if hard['group/spec'][1] else None,
        'hard_far_extra': hard['group/extra'][0] / hard['group/extra'][1] if hard['group/extra'][1] else None,
        'fa_per_h_hard': fa['hard'] / hours['hard'] if hours['hard'] else None,
    }
    detail = {'recall': {g: [v[0], v[1]] for g, v in sorted(rec_by.items())},
              'hard': {g: [v[0], v[1]] for g, v in sorted(hard.items())},
              'fa_bg': fa_list, 'latency_n': len(lat)}
    return row, detail


def evaluations(runs):
    """(name, member runs, files, [(variant, fn)]) for every run or combination present on disk."""
    vad = runs.get('vad')
    gate = vad_gate(vad[0]) if vad else None
    iso = isolated_ms(runs)
    out = []
    for name, (files, summ) in sorted(runs.items()):
        cfg = summ[0]['config']
        if name.startswith('res-') or name == 'vad':
            continue
        if cfg['engine'] == 'kws':
            # thresholds present in every chunk (background chunks may have run with a shorter sweep)
            sweeps = [set(x['config'].get('kwsSweep') or []) for x in summ]
            thrs = sorted(set.intersection(*sweeps)) or [None]
            if cfg.get('whisper'):
                ms, post = iso.get((cfg['whisper'], cfg['whisperActx'])), cfg['verifyPost']
                out.append((name, files, [(f'thr={t}+verify', ev_kws(t, verified=True, post=post, ms=ms)) for t in thrs] +
                            [(f'thr={t}+verify(fuzzy)', ev_kws(t, verified=True, post=post, rx=FUZZY, ms=ms)) for t in thrs]))
            else:
                v = [(f'thr={t}', ev_kws(t)) for t in thrs]
                if gate:
                    v += [(f'thr={t}+vadgate', ev_kws(t, gate=gate)) for t in thrs]
                out.append((name, files, v))
        elif cfg['engine'] == 'vosk':
            out.append((name, files, vosk_variants(cfg, iso)))
        elif cfg['engine'] == 'whisper':
            out.append((name, files, [('any', ev_whisper()), ('any(fuzzy)', ev_whisper_text(FUZZY))]))
    out = [(n, [n], f, v) for n, f, v in out]
    for union, variants in UNIONS.items():
        names = list(dict.fromkeys(m for _, members in variants for m, _ in members))
        if all(m in runs for m in names):
            # tag every detection with its run, so each member's detector sees only its own run
            files = join_runs([({k: {**r, 'detections': [{**d, '_run': m} for d in r['detections']]}
                                 for k, r in runs[m][0].items()}, None) for m in names])
            vs = []
            for label, members in variants:
                fns = [(lambda rec, m=m, f=f: f({**rec, 'detections': [d for d in rec['detections'] if d['_run'] == m]}))
                       for m, f in members]
                vs.append((label, lambda rec, fns=fns: [e for f in fns for e in f(rec)]))
            out.append((union, names, files, vs))
    for combo, members in VOSK_COMBOS.items():
        if all(m in runs for m in members):
            files = join_runs([runs[m] for m in members])
            cfg = runs[members[0]][1][0]['config']
            out.append((combo, members, files, vosk_variants(cfg, iso)))
    return out


def isolated_ms(runs):
    """Whisper ms per verifier call from the res-casc-* runs (run alone), keyed by (model, audio context)."""
    return {(s['config']['whisper'], s['config']['whisperActx']): s['whisperMsAvg']
            for n, (_, summ) in runs.items() if n.startswith('res-casc') for s in summ if s.get('whisperMsAvg')}


def vosk_variants(cfg, iso=None):
    if cfg.get('whisper'):
        post, ms = cfg['verifyPost'], (iso or {}).get((cfg['whisper'], cfg['whisperActx']))
        return [(f'final+verify{n}', ev_vosk(partial=False, verified=True, post=post, rx=rx, ms=ms)) for n, rx in (('', None), ('(fuzzy)', FUZZY))] + \
            [(f'final+partial+verify{n}', ev_vosk(partial=True, verified=True, post=post, rx=rx, ms=ms)) for n, rx in (('', None), ('(fuzzy)', FUZZY))]
    return [('final', ev_vosk(partial=False)), ('final+partial', ev_vosk(partial=True))] + \
        [(f'final conf>={c}', ev_vosk(partial=False, minconf=c)) for c in (0.6, 0.8, 0.9, 0.95)]


def resources(runs):
    rows = []
    for name, (_, summ) in sorted(runs.items()):
        if not name.startswith('res-'):
            continue
        for s in summ:
            rows.append({'config': name, 'chunk': s['chunk'], 'files': s['files'], 'audio_s': s['audioS'], 'realtime': s['config']['realtime'],
                         'cpu_ms_per_audio_s': s['cpuMsPerAudioS'], 'cpu_pct_one_core': s['cpuMsPerAudioS'] / 10,
                         'cpu_pct_machine': s['cpuPctMachine'], 'private_ws_max_mb': s.get('privateWsMaxMb'),
                         'peak_ws_mb': s['peakWorkingSetMb'], 'peak_commit_mb': s['peakPrivateMb'],
                         'load_s': s['loadWallS'], 'whisper_calls': s['whisperCalls'], 'whisper_ms_avg': s['whisperMsAvg']})
    return rows


def sweeps_md(rows):
    """One markdown table per configuration: every variant with the headline numbers."""
    f = lambda v, d=0: '' if v is None else (f'{v * 100:.{d}f}' if isinstance(v, float) else str(v))
    s = lambda v: '' if v is None else f'{v:.2f}'
    out = ['Recall in %, FA = merged false alarms on ordinary background (ordinary clips, music, noise, streams; in '
           'brackets: how many of them a hard-negative turn inside a stream fired), '
           'hard = share of hard-negative clips with a false alarm (%), latency in s (clean, exact spans).', '']
    for cfg in dict.fromkeys(r['config'] for r in rows):
        out += [f'### {cfg}', '', '| variant | clean | uk | pl | en | ru | noisy | quiet | reverb | FA bg | FA/h | '
                'hard spec | hard extra | lat med | lat p95 |', '|' + '---|' * 15]
        for r in (r for r in rows if r['config'] == cfg):
            out.append(f"| {r['variant']} | {f(r['recall_clean'], 1)} | {f(r['recall_clean_uk'])} | {f(r['recall_clean_pl'])} | "
                       f"{f(r['recall_clean_en'])} | {f(r['recall_clean_ru'])} | {f(r['recall_noisy'])} | {f(r['recall_quiet'])} | "
                       f"{f(r['recall_reverb'])} | {r['fa_bg']}{f' ({h})' if (h := r['fa_bg_hardturns']) else ''} | {s(r['fa_per_h_bg'])} | {f(r['hard_far_spec'], 1)} | "
                       f"{f(r['hard_far_extra'], 1)} | {s(r['lat_med_s'])} | {s(r['lat_p95_s'])} |")
        out.append('')
    return '\n'.join(out)


# Candidate-stage and precision-oriented unions (scored only when all member runs exist).
UNIONS.update({
    'U: vosk-en ∪ kws-zx-b3': [U(('vosk-en', 'vosk-en final+partial', ev_vosk()), ('kws-zx-b3', 'zx thr=0.05', ev_kws(0.05)))],
    'U: vosk-ru ∪ kws-gx-b3': [U(('vosk-ru', 'vosk-ru final+partial', ev_vosk()), ('kws-gx-b3', 'gx thr=0.05', ev_kws(0.05)))],
    'U: kws-gx-b3 ∪ kws-zx-b3': [U(('kws-gx-b3', 'gx thr=0.05', ev_kws(0.05)), ('kws-zx-b3', 'zx thr=0.05', ev_kws(0.05)))],
    'U: vosk-en ∪ vosk-ru': [U(('vosk-en', 'vosk-en final+partial', ev_vosk()), ('vosk-ru', 'vosk-ru final+partial', ev_vosk()))],
    'U: vosk-en conf ∪ uk-LM': [U(('vosk-en', 'vosk-en final conf>=0.8', ev_vosk(partial=False, minconf=0.8)),
                                  ('vosk-uknano-lm', 'uk-LM final+partial', ev_vosk()))],
})

# The RAM budget allows one Vosk model next to KWS: KWS (en, part of pl) joined with one full-LM recognizer.
LM = {'uk': 'vosk-uknano-lm', 'ru': 'vosk-ru-lm', 'pl': 'vosk-pl-lm', 'en': 'vosk-en-lm'}
for kw in ('kws-g-b1', 'kws-gx-b1', 'kws-gx-b2', 'kws-gx-b3'):
    for lang in ('uk', 'ru', 'pl'):
        UNIONS[f'U: {kw} ∪ {lang}-LM'] = [U((kw, f'thr={t}', ev_kws(t)), (LM[lang], f'{lang}-LM final+partial', ev_vosk()))
                                          for t in (0.05, 0.1, 0.2, 0.3, 0.4)]
# Over the RAM budget (two or four Vosk models), shown for what the languages would add.
UNIONS['U: uk-LM ∪ ru-LM'] = [U((LM['uk'], 'uk-LM final+partial', ev_vosk()), (LM['ru'], 'ru-LM final+partial', ev_vosk()))]
UNIONS['U: LM en+pl+ru+uk'] = [U(*[(LM[l], f'{l}-LM final+partial', ev_vosk()) for l in ('en', 'pl', 'ru', 'uk')])]
UNIONS['U: kws-gx-b2 ∪ uk-LM ∪ ru-LM'] = [U(('kws-gx-b2', f'thr={t}', ev_kws(t)), (LM['uk'], 'uk-LM final+partial', ev_vosk()),
                                            (LM['ru'], 'ru-LM final+partial', ev_vosk())) for t in (0.05, 0.2, 0.4)]

# Russian is the gap of KWS + uk-LM; the zh-en ARPAbet spotter finds most ru clips: both spotters + the uk LM.
for kw in ('kws-gx-b1', 'kws-gx-b2'):
    UNIONS[f'U: {kw} ∪ kws-zx-b3 ∪ uk-LM'] = [
        U((kw, f'gx thr={t}', ev_kws(t)), ('kws-zx-b3', f'zx thr={z}', ev_kws(z)), (LM['uk'], 'uk-LM final+partial', ev_vosk()))
        for t, z in ((0.05, 0.05), (0.1, 0.1), (0.2, 0.2), (0.2, 0.3), (0.3, 0.3), (0.4, 0.4))]
    UNIONS[f'U: {kw} ∪ kws-zx-b2 ∪ uk-LM'] = [
        U((kw, f'gx thr={t}', ev_kws(t)), ('kws-zx-b2', f'zx thr={z}', ev_kws(z)), (LM['uk'], 'uk-LM final+partial', ev_vosk()))
        for t, z in ((0.05, 0.05), (0.1, 0.1), (0.2, 0.2), (0.3, 0.3), (0.4, 0.4))]

# The app pipeline: gigaspeech KWS + the uk-v3-nano LM at beam 10, fed only while Silero hears speech
# (only the thresholds each spotter run was swept at).
UKF = ('vosk-uknanob10-lm-gated', 'uk-LM b10 gated final+partial', ev_vosk())
for kw, ts in (('kws-g-b1', (0.05, 0.1, 0.15, 0.2, 0.3, 0.4, 0.5)), ('kws-gx-b1', (0.05, 0.1, 0.2, 0.3, 0.4))):
    UNIONS[f'U: {kw} ∪ uk-LM b10 gated'] = [U((kw, f'thr={t}', ev_kws(t)), UKF) for t in ts]
UNIONS['U: kws-g-b1 ∪ kws-zx-b3 ∪ uk-LM b10 gated'] = [
    U(('kws-g-b1', f'g thr={t}', ev_kws(t)), ('kws-zx-b3', f'zx thr={z}', ev_kws(z)), UKF)
    for t, z in ((0.3, 0.2), (0.3, 0.3), (0.3, 0.4), (0.4, 0.4))]
# Over the RAM budget (two Vosk models): the en-us grammar's final results are the most precise grammar detector.
UNIONS['U: vosk-en ∪ uk-LM b10 gated'] = [U(('vosk-en', f'vosk-en {lab}', fn), UKF) for lab, fn in (
    ('final', ev_vosk(partial=False)), ('final conf>=0.6', ev_vosk(partial=False, minconf=0.6)))]
UNIONS['U: kws-g-b1 ∪ vosk-en ∪ uk-LM b10 gated'] = [
    U(('kws-g-b1', f'thr={t}', ev_kws(t)), ('vosk-en', 'vosk-en final', ev_vosk(partial=False)), UKF) for t in (0.3, 0.4)]


def main():
    pos, neg, segs = load_corpus()
    runs = {}
    for name in sorted(os.listdir(OUT)) if os.path.isdir(OUT) else []:
        r = load_run(name)
        if r:
            runs[name] = r
    os.makedirs(RES, exist_ok=True)
    rows, details = [], {}
    for name, members, files, variants in evaluations(runs):
        calls = sum(s.get('whisperCalls') or 0 for m in members for s in runs[m][1])
        for label, fn in variants:
            row, detail = score(files, fn, pos, neg, segs)
            rows.append({'config': name, 'variant': label, 'whisper_calls_run': calls, **row})
            if '+vadgate' not in label:  # identical to the ungated KWS variant in every run so far
                # keep details.json small: the first 20 files with false alarms (fa_bg_files has the count)
                details[f'{name} | {label}'] = dict(detail, fa_bg=detail['fa_bg'][:20], fa_bg_files=len(detail['fa_bg']))
    cols = list(rows[0].keys()) if rows else []
    with open(os.path.join(RES, 'metrics.csv'), 'w', newline='', encoding='utf-8') as f:
        w = csv.DictWriter(f, cols)
        w.writeheader()
        for r in rows:
            w.writerow({k: (round(v, 4) if isinstance(v, float) else v) for k, v in r.items()})
    with open(os.path.join(RES, 'details.json'), 'w', encoding='utf-8') as f:
        # one compact line per variant: small, and still diffable per variant
        f.write('{\n' + ',\n'.join(json.dumps(k, ensure_ascii=False) + ':' + json.dumps(v, ensure_ascii=False, separators=(',', ':'))
                                   for k, v in details.items()) + '\n}\n')
    with open(os.path.join(RES, 'sweeps.md'), 'w', encoding='utf-8') as f:
        f.write(sweeps_md(rows))
    res = resources(runs)
    if res:
        with open(os.path.join(RES, 'resources.csv'), 'w', newline='', encoding='utf-8') as f:
            w = csv.DictWriter(f, list(res[0].keys()))
            w.writeheader()
            w.writerows(res)
    print(f'{len(rows)} variants from {len(runs)} runs -> {RES}')


def _selfcheck():
    assert merge([0.0, 1.0, 2.5, 10.0]) == 2  # 0-1-2.5 chain into one event, 10 is another
    assert merge([]) == 0
    assert clusters([(0, 0.0), (0, 1.0), (5, 2.5), (9, 10.0)]) == [(0, 0.0), (9, 10.0)]
    lo, hi = wilson(90, 100)
    assert 0.82 < lo < 0.83 and 0.94 < hi < 0.95
    assert abs(poisson_ub(0) - 2.9957) < 1e-3 and abs(poisson_ub(1) - 4.7439) < 1e-3 and 1000 < poisson_ub(1000) < 1060
    assert pct([1, 2, 3, 4, 5, 6, 7, 8, 9, 10], 0.95) == 10 and pct([5], 0.5) == 5
    rec = {'file': 'x', 'detections': [{'src': 'kws', 't': 1.0, 'thr': 0.1},
                                       {'src': 'kws', 't': 2.0, 'thr': 0.2, 'verify': {'ok': True, 'ms': 500}}]}
    assert ev_kws(0.1)(rec) == [(1.0, 1.0)]
    assert ev_kws(0.2, verified=True, post=0.3)(rec) == [(2.0, 2.0 + 0.3 + 0.5)]
    v = {'file': 'x', 'detections': [{'src': 'vosk:m', 't': 3.0, 'end': 2.0, 'score': 0.7},
                                     {'src': 'vosk-partial:m', 't': 1.5}]}
    assert ev_vosk(partial=False, minconf=0.8)(v) == [] and ev_vosk()(v) == [(2.0, 3.0), (1.5, 1.5)]
    neg = ['patrz', 'patrzy', 'pattern', 'patriot', 'petrol', 'Petra', 'Peter', 'Петро', 'Петя', 'метрика', 'петрушка',
           'патрон', 'Patricia', 'Patrycja', 'Piotrek', 'патриот', 'Петрович', 'потрогать', 'Петриківка', 'Beatrice',
           'Patrice', 'metric', 'electric', 'Petrichor', 'repatriate', 'petri dish', 'Петренко']
    assert not [w for w in neg if FUZZY.search(w) or STRICT.search(w)]
    assert all(STRICT.search(w) and FUZZY.search(w) for w in ['Patrick', 'Patryku', 'Patrykiem', 'Петрику', 'Петриком'])
    assert all(FUZZY.search(w) and not STRICT.search(w) for w in ['Бетрик', 'Петлик', 'Потреку', 'Batrik', 'Pietrik'])
    assert ev_kws(0.2, verified=True, post=0.3, rx=FUZZY, ms=100)(
        {'detections': [{'src': 'kws', 't': 2.0, 'thr': 0.2, 'verify': {'ok': False, 'ms': 900, 'text': 'Бетрик!'}}]}) == [(2.0, 2.4)]
    a = {'k1': {'file': 'a', 'dur': 1, 'detections': [1]}, 'k2': {'file': 'b', 'dur': 1, 'detections': [2]}}
    assert join_runs([(a, None), ({'k1': {'file': 'a', 'dur': 1, 'detections': [3]}}, None)]) == \
        {'k1': {'file': 'a', 'dur': 1, 'detections': [1, 3]}}


def detail_md(name):
    """Per-form/position/augmentation recall and per-word hard-negative tables of one '<config> | <variant>'."""
    with open(os.path.join(RES, 'details.json'), encoding='utf-8') as f:
        d = json.load(f)[name]
    out = [f'#### {name}', '', '| group (clean split unless noted) | hits / clips | recall |', '|---|---|---|']
    for g, (k, n) in d['recall'].items():
        if g.startswith('clean/') or g in ('noisy', 'quiet', 'reverb') or g.startswith(('noisy/aug', 'quiet/aug', 'reverb/aug')):
            out.append(f'| {g} | {k} / {n} | {100 * k / n:.0f} % |')
    out += ['', '| hard negative (lang/word) | clips with a false alarm / clips |', '|---|---|']
    out += [f'| {g} | {k} / {n} |' for g, (k, n) in d['hard'].items() if k or g.startswith('group/') or g == 'all']
    out += ['', 'False alarms on ordinary background:', '']
    out += [f"- {x['file']} ({x['cat']}, {x['lang']}): {x['n']} at {x['t']} — {'; '.join(sorted(set(x['what'])))[:160]}"
            for x in d['fa_bg']] or ['- none']
    if d.get('fa_bg_files', 0) > len(d['fa_bg']):
        out.append(f"- ... {d['fa_bg_files'] - len(d['fa_bg'])} more files")
    return '\n'.join(out)


if __name__ == '__main__':
    import sys
    if sys.argv[1:2] == ['--detail']:
        print(detail_md(sys.argv[2]))
        sys.exit(0)
    _selfcheck()
    main()
