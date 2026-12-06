"""Scores the review experiments of docs/KWS_BENCHMARK.md (section 7) with bench_eval.py's own rules.

  python -I -X utf8 review\\review_eval.py
1. paired clean set (build_paired.py): recall spliced -> natural per detector, sign test on the discordant bases;
   the 32 isolated calls are the same audio in both renderings and come from the corpus runs;
2. corpus runs: recall per TTS voice (clean split), chosen pair and the ru alternative;
3. background: how much stream speech is the same audio as the ordinary clips;
4. extra confusables (build_negx.py): share of clips with a false alarm, per word.
Needs the corpus runs in out/bench and the review runs in out/review/{paired,negx}-bench (run_review.py).
"""
import math
import os
import statistics
import sys
from collections import defaultdict

KB = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, KB)
import bench_eval as be  # noqa: E402

REV = os.path.join(KB, 'out', 'review')
KWS, UK, RU = 'kws-g-b1', 'vosk-uknanob10-lm-gated', 'vosk-ru-lm'
DET = {
    'KWS g-b1 0.3': [(KWS, be.ev_kws(0.3))],
    'KWS g-b1 0.4': [(KWS, be.ev_kws(0.4))],
    'uk LM b10 gated': [(UK, be.ev_vosk())],
    'ru LM': [(RU, be.ev_vosk())],
    'CHOSEN KWS 0.3 + uk LM': [(KWS, be.ev_kws(0.3)), (UK, be.ev_vosk())],
    'ALT KWS 0.3 + ru LM': [(KWS, be.ev_kws(0.3)), (RU, be.ev_vosk())],
    'KWS 0.4 + uk LM': [(KWS, be.ev_kws(0.4)), (UK, be.ev_vosk())],
    'KWS 0.4 + ru LM': [(KWS, be.ev_kws(0.4)), (RU, be.ev_vosk())],
}


def review_run(sub, cfg, keys):
    rows = be.jsonl(os.path.join(REV, sub, cfg + '.jsonl'))
    assert rows[-1]['type'] == 'summary', f'{sub}/{cfg} is not finished'
    files = {be.key(r['file']): r for r in rows[:-1]}
    assert set(files) == set(keys), f'{sub}/{cfg} does not cover the clip set'
    return files


def manifest(folder):
    return {be.key(os.path.join(REV, folder, r['path'])): r for r in be.jsonl(os.path.join(REV, folder, 'manifest.jsonl'))}


def events(det, runs, k):
    return [e for run, fn in DET[det] for e in fn(runs[run][k])]


def hit(det, runs, k, m):
    """(hit, decision time of the first hit - kw_end) with bench_eval's rule: evidence >= kw_start - tolerance."""
    h = [e for e in events(det, runs, k) if e[0] >= m['kw_start_s'] - (0.5 if m['kw_approx'] else 0.1)]
    return bool(h), (min(e[1] for e in h) - m['kw_end_s']) if h else None


def sign_p(a, b):
    """Two-sided exact sign test on the discordant pairs."""
    n = a + b
    return min(1.0, 2 * sum(math.comb(n, i) for i in range(min(a, b) + 1)) / 2 ** n) if n else 1.0


def pct(a, n):
    return 100 * a / n if n else float('nan')


def main():
    pos, neg, segs = be.load_corpus()
    corpus = {c: be.load_run(c)[0] for c in (KWS, UK, RU)}
    iso = [k for k, m in pos.items() if m['split'] == 'clean' and m['position'] == 'isolated']

    print('== 1. paired clean set: spliced -> natural (recall %, 288 bases + 32 isolated calls)')
    man = manifest('paired')
    runs = {c: review_run('paired-bench', c, man) for c in (KWS, UK, RU)}
    pairs = defaultdict(dict)
    for k, m in man.items():
        pairs[m['base']][m['version']] = (k, m)
    assert len(pairs) == 288 and all(len(v) == 2 for v in pairs.values()), 'incomplete pairs'
    print(f"{'detector':24} {'all':>13} " + ' '.join(f'{l:>9}' for l in ('uk', 'pl', 'en', 'ru')) +
          '  spl-only/nat-only  sign p   natural latency med/p95 s')
    forms = {}
    for det in DET:
        acc, disc, lat = defaultdict(lambda: [0, 0]), [0, 0], []
        form = defaultdict(lambda: [0, 0])
        for v in pairs.values():
            hs, (hn, ln) = hit(det, runs, *v['spliced'])[0], hit(det, runs, *v['natural'])
            m = v['natural'][1]
            for ver, h in (('spl', hs), ('nat', hn)):
                for g in (ver, f"{ver}/{m['lang']}"):
                    acc[g][0] += h
                    acc[g][1] += 1
            form[f"{m['lang']}:{m['form']}"][0] += hn
            form[f"{m['lang']}:{m['form']}"][1] += 1
            disc[0] += hs and not hn
            disc[1] += hn and not hs
            lat += [] if ln is None else [ln]
        for k in iso:
            m = pos[k]
            h = hit(det, corpus, k, m)[0]
            for g in ('spl', f"spl/{m['lang']}", 'nat', f"nat/{m['lang']}"):
                acc[g][0] += h
                acc[g][1] += 1
            form[f"{m['lang']}:{m['form']}"][0] += h
            form[f"{m['lang']}:{m['form']}"][1] += 1
        forms[det] = form
        print(f"{det:24} {pct(*acc['spl']):5.1f} -> {pct(*acc['nat']):5.1f} " +
              ' '.join(f"{pct(*acc['spl/' + l]):3.0f} -> {pct(*acc['nat/' + l]):3.0f}" for l in ('uk', 'pl', 'en', 'ru')) +
              f"  {disc[0]:7}/{disc[1]:<9} {sign_p(*disc):8.2g}   {statistics.median(lat):.2f} / {be.pct(lat, 0.95):.2f}")
    for det in ('CHOSEN KWS 0.3 + uk LM', 'ALT KWS 0.3 + ru LM'):
        print(f'  natural, per form, {det}: ' +
              ', '.join(f'{g} {pct(a, n):.0f}' for g, (a, n) in sorted(forms[det].items())))

    print('\n== 2. corpus runs, clean split: recall per TTS voice (min - max over the voices of a language)')
    for det in ('CHOSEN KWS 0.3 + uk LM', 'ALT KWS 0.3 + ru LM'):
        acc = defaultdict(lambda: [0, 0])
        for k, m in pos.items():
            if m['split'] == 'clean':
                acc[(m['lang'], m['voice'])][0] += hit(det, corpus, k, m)[0]
                acc[(m['lang'], m['voice'])][1] += 1
        out = []
        for lang in ('uk', 'pl', 'en', 'ru'):
            v = sorted((pct(a, n), voice, n) for (l, voice), (a, n) in acc.items() if l == lang)
            out.append(f'{lang} {v[0][0]:.0f} ({v[0][1]}, {v[0][2]} clips) - {v[-1][0]:.0f} ({v[-1][1]})')
        print(f'  {det}: ' + '; '.join(out))

    print('\n== 3. background: stream speech that is the same audio as an ordinary or hard clip')
    paths = {c: {m['path'] for m in neg.values() if m['category'] == c} for c in ('ordinary', 'hard')}
    reuse = defaultdict(float)
    used = set()
    for ss in segs.values():
        for s in ss:
            if s['track'] == 'speech':
                reuse[next((c for c in paths if s['path'] in paths[c]), 'other')] += (s['end'] - s['start']) / 60
                used.add(s['path'])
    hours = defaultdict(float)
    for m in neg.values():
        hours[m['category']] += m['duration'] / 3600
    print(f"  stream speech, min: {dict((k, round(v, 1)) for k, v in reuse.items())}; distinct clips reused: "
          f"{len(used & paths['ordinary'])} of {len(paths['ordinary'])} ordinary, {len(used & paths['hard'])} hard")
    print(f"  background hours: {dict((k, round(v, 2)) for k, v in hours.items() if k != 'hard')}")

    print('\n== 4. extra confusables: clips with a false alarm / clips')
    man = manifest('negx')
    runs = {c: review_run('negx-bench', c, man) for c in (KWS, UK, RU)}
    dets = ('KWS g-b1 0.3', 'KWS g-b1 0.4', 'uk LM b10 gated', 'ru LM')
    acc = defaultdict(lambda: [0, 0])
    for k, m in man.items():
        for det in dets:
            fired = bool(events(det, runs, k))
            for g in (f"{m['lang']}/{m['word']}", 'all'):
                acc[(det, g)][0] += fired
                acc[(det, g)][1] += 1
    words = sorted({g for _, g in acc} - {'all'}) + ['all']
    print(f"  {'word':16}" + ''.join(f'{d:>17}' for d in dets))
    for w in words:
        print(f'  {w:16}' + ''.join(f'{acc[(d, w)][0]:>11}/{acc[(d, w)][1]:<5}' for d in dets))


if __name__ == '__main__':
    main()
