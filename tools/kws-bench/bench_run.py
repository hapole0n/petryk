"""Runs KwsBench configurations over the benchmark corpus, chunk by chunk, in parallel.

Usage (from anywhere; build first: scripts/dotnet.ps1 build tools/kws-bench/KwsBench -c Release -o tools/kws-bench/out/kwsbench2):
    python -I bench_run.py [-j 6] [-c pos,hard] <config> [<config>...]      configs: see CONFIGS, or 'list'
    -c limits the run to some chunks (pos, hard, bg, s1, s2, s3), e.g. to screen a configuration first.
    -s 0.05,0.1 replaces the KWS threshold sweep for this invocation (fewer spotters on long background chunks;
       bench_eval.py scores only thresholds present in every chunk).
Output: out/bench/<config>/<chunk>.jsonl (KwsBench JSON Lines, last line = summary) and <chunk>.log (stderr).
A chunk whose .jsonl already ends with a summary line is skipped, so an interrupted run can be resumed.
Scoring: bench_eval.py.
"""
import json
import os
import subprocess
import sys
import time
from concurrent.futures import ThreadPoolExecutor, as_completed

HERE = os.path.dirname(os.path.abspath(__file__))
# A private build (scripts/dotnet.ps1 build KwsBench -c Release -o out/kwsbench2), so running jobs never lock a rebuild.
EXE = os.path.join(HERE, 'out', 'kwsbench2', 'KwsBench.exe')
OUT = os.path.join(HERE, 'out', 'bench')
C = 'corpus'

# Positives, hard negatives, other negative clips, and the three 24-minute background streams.
CHUNKS = {
    'pos': [f'{C}/pos'],
    'hard': [f'{C}/neg/hard'],
    'bg': [f'{C}/neg/ordinary', f'{C}/neg/music', f'{C}/neg/noise'],
    's1': [f'{C}/neg/streams/stream1_home.wav'],
    's2': [f'{C}/neg/streams/stream2_office.wav'],
    's3': [f'{C}/neg/streams/stream3_tv.wav'],
    # subsets for the costly Whisper base run: clean positives, the main hard negatives (list made from the manifest)
    'clean': [f'{C}/pos/clean'],
    'hardspec': ['@out/hardspec.txt'],
    # 5-minute excerpts for realtime CPU runs (out/excerpts, see docs/KWS_BENCHMARK.md): TV evening, quiet room
    'tv5': ['out/excerpts/tv_5min.wav'],
    'quiet5': ['out/excerpts/quiet_5min.wav'],
}

SWEEP = '0.05,0.1,0.15,0.2,0.3,0.4,0.5'
GIGA = 'sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01'
ZHEN = 'sherpa-onnx-kws-zipformer-zh-en-3M-2025-12-20'
VOSK = {'en': 'vosk-model-small-en-us-0.15', 'pl': 'vosk-model-small-pl-0.22', 'ru': 'vosk-model-small-ru-0.22',
        'uknano': 'vosk-model-small-uk-v3-nano', 'uksmall': 'vosk-model-small-uk-v3-small',
        # uk-v3-nano with --beam=10 in conf/model.conf (the other small models use 10, nano ships 13): a hard-linked
        # copy, only model.conf differs
        'uknanob10': 'vosk-model-small-uk-v3-nano-beam10'}
# Whisper verifier: short window (post is pure latency), 4 candidate languages, token cap against loops.
VERIFY = ['--whisper-lang', 'pl,uk,ru,en', '--whisper-actx', '128', '--whisper-max-tokens', '32',
          '--verify-pre', '1.5', '--verify-post', '0.3']


def kws(model, keywords, score, *extra):
    return ['kws', '--kws-model', model, '--keywords', keywords, '--kws-score', str(score), '--kws-sweep', SWEEP, *extra]


CONFIGS = {
    'vad': ['vad'],
    # sherpa-onnx KWS alone: boost (keywords_score) x threshold sweep, keyword token variants, second model
    'kws-g-b1': kws(GIGA, 'keywords/gigaspeech.txt', 1),
    'kws-g-b2': kws(GIGA, 'keywords/gigaspeech.txt', 2),
    'kws-g-b3': kws(GIGA, 'keywords/gigaspeech.txt', 3),
    'kws-gx-b1': kws(GIGA, 'keywords/gigaspeech-ext.txt', 1),
    'kws-gx-b2': kws(GIGA, 'keywords/gigaspeech-ext.txt', 2),
    'kws-gx-b3': kws(GIGA, 'keywords/gigaspeech-ext.txt', 3),
    'kws-z-b1': kws(ZHEN, 'keywords/zh-en.txt', 1),
    'kws-z-b2': kws(ZHEN, 'keywords/zh-en.txt', 2),
    'kws-z-b3': kws(ZHEN, 'keywords/zh-en.txt', 3),
    'kws-zx-b2': kws(ZHEN, 'keywords/zh-en-ext.txt', 2),
    'kws-zx-b3': kws(ZHEN, 'keywords/zh-en-ext.txt', 3),
    # Whisper on every VAD segment (segments <= 8 s, so a 9 s audio context is enough)
    'wh-tiny': ['whisper', '--whisper', 'ggml-tiny.bin', '--whisper-lang', 'pl,uk,ru,en', '--whisper-actx', '448',
                '--whisper-max-tokens', '96'],
    'wh-base': ['whisper', '--whisper', 'ggml-base.bin', '--whisper-lang', 'pl,uk,ru,en', '--whisper-actx', '448',
                '--whisper-max-tokens', '96'],
    # cascades: KWS candidates (whole sweep) -> Whisper verifier
    'casc-gx-b3-tiny': kws(GIGA, 'keywords/gigaspeech-ext.txt', 3, '--whisper', 'ggml-tiny.bin', *VERIFY),
    'casc-gx-b3-base': kws(GIGA, 'keywords/gigaspeech-ext.txt', 3, '--whisper', 'ggml-base.bin', *VERIFY),
    'casc-zx-b3-tiny': kws(ZHEN, 'keywords/zh-en-ext.txt', 3, '--whisper', 'ggml-tiny.bin', *VERIFY),
    # the +-1.5 s window (more context for Whisper, but post = 1.5 s of extra latency)
    'casc-gx-b3-tiny-p15': kws(GIGA, 'keywords/gigaspeech-ext.txt', 3, '--whisper', 'ggml-tiny.bin',
                               '--whisper-lang', 'pl,uk,ru,en', '--whisper-actx', '192', '--whisper-max-tokens', '48',
                               '--verify-pre', '1.5', '--verify-post', '1.5'),
}
# Vosk grammar recognizers, one model per run (recognizers are independent, combinations are scored offline)
for k, m in VOSK.items():
    CONFIGS[f'vosk-{k}'] = ['vosk', '--vosk', m, '--vosk-decoys']
    CONFIGS[f'vosk-{k}-nodec'] = ['vosk', '--vosk', m]
CONFIGS['vosk-uknano-lm'] = ['vosk', '--vosk', VOSK['uknano'], '--vosk-no-grammar']
# Full language model (no grammar) for the other small models too: the uk LM found the name with no false alarms.
for k in ('en', 'pl', 'ru'):
    CONFIGS[f'vosk-{k}-lm'] = ['vosk', '--vosk', VOSK[k], '--vosk-no-grammar']
# The app would feed a costly recognizer only while Silero hears speech: same LMs behind the VAD gate.
CONFIGS['vosk-uknanob10-lm'] = ['vosk', '--vosk', VOSK['uknanob10'], '--vosk-no-grammar']
for k in ('uknano', 'uknanob10', 'en', 'pl', 'ru'):
    CONFIGS[f'vosk-{k}-lm-gated'] = ['vosk', '--vosk', VOSK[k], '--vosk-no-grammar', '--vosk-vad-gate']
CONFIGS['kws-gx-b1'] = kws(GIGA, 'keywords/gigaspeech-ext.txt', 1)
CONFIGS['kws-zx-b2'] = kws(ZHEN, 'keywords/zh-en-ext.txt', 2)
for k in ('en', 'pl', 'ru'):
    CONFIGS[f'casc-vosk-{k}-tiny'] = ['vosk', '--vosk', VOSK[k], '--vosk-decoys', '--whisper', 'ggml-tiny.bin', *VERIFY]

# Resource runs: one setting each (no sweep), run alone on an idle machine; chunk s1 fast-forward, tv5/quiet5 realtime.
RES = {
    'res-vad': ['vad'],
    'res-kws-g': ['kws', '--kws-model', GIGA, '--keywords', 'keywords/gigaspeech-ext.txt'],
    'res-kws-g-int8': ['kws', '--kws-model', GIGA, '--keywords', 'keywords/gigaspeech-ext.txt', '--kws-int8'],
    'res-kws-z': ['kws', '--kws-model', ZHEN, '--keywords', 'keywords/zh-en-ext.txt'],
    'res-vosk-en': ['vosk', '--vosk', VOSK['en'], '--vosk-decoys'],
    'res-vosk-3': ['vosk', '--vosk', VOSK['en'], '--vosk', VOSK['pl'], '--vosk', VOSK['uknano'], '--vosk-decoys'],
    'res-vosk-4': ['vosk', '--vosk', VOSK['en'], '--vosk', VOSK['pl'], '--vosk', VOSK['ru'], '--vosk', VOSK['uknano'],
                   '--vosk-decoys'],
    'res-uklm': ['vosk', '--vosk', VOSK['uknano'], '--vosk-no-grammar'],
    'res-uklm-gated': ['vosk', '--vosk', VOSK['uknano'], '--vosk-no-grammar', '--vosk-vad-gate'],
    'res-wh-tiny': CONFIGS['wh-tiny'],
    'res-wh-base': CONFIGS['wh-base'],
    # finalists: the chosen spotter setting with VAD, and KWS + VAD + one gated Vosk LM in one process (the app pipeline)
    'res-kws-final': ['kws', '--kws-model', GIGA, '--keywords', 'keywords/gigaspeech.txt', '--kws-score', '1',
                      '--kws-threshold', '0.3', '--vad'],
    'res-rulm': ['vosk', '--vosk', VOSK['ru'], '--vosk-no-grammar'],
    'res-rulm-gated': ['vosk', '--vosk', VOSK['ru'], '--vosk-no-grammar', '--vosk-vad-gate'],
    'res-pllm-gated': ['vosk', '--vosk', VOSK['pl'], '--vosk-no-grammar', '--vosk-vad-gate'],
}
RES['res-uklmb10-gated'] = ['vosk', '--vosk', VOSK['uknanob10'], '--vosk-no-grammar', '--vosk-vad-gate']
for k in ('uknano', 'uknanob10', 'ru', 'pl'):
    RES[f'res-final-{k}'] = RES['res-kws-final'] + ['--vosk', VOSK[k], '--vosk-no-grammar', '--vosk-vad-gate']
RES['res-final-uknanob10-ungated'] = RES['res-kws-final'] + ['--vosk', VOSK['uknanob10'], '--vosk-no-grammar']  # what the gate saves
# Whisper verifier time per call on an idle machine (bench_eval uses it for cascade latency): chunk 'clean'.
for w in ('tiny', 'base'):
    RES[f'res-casc-{w}'] = ['kws', '--kws-model', GIGA, '--keywords', 'keywords/gigaspeech-ext.txt', '--kws-score', '3',
                            '--kws-threshold', '0.05', '--whisper', f'ggml-{w}.bin', *VERIFY]
for k, v in list(RES.items()):
    CONFIGS[k] = v
    CONFIGS[k + '-rt'] = v + ['--realtime']


def done(path):
    try:
        with open(path, 'rb') as f:
            f.seek(max(0, os.path.getsize(path) - 4096))
            return b'"type":"summary"' in f.read().splitlines()[-1]
    except (OSError, IndexError):
        return False


def run(config, chunk, sweep=None):
    d = os.path.join(OUT, config)
    os.makedirs(d, exist_ok=True)
    out = os.path.join(d, f'{chunk}.jsonl')
    if done(out):
        return config, chunk, 'skip', 0.0
    env = dict(os.environ, DOTNET_ROOT=os.path.join(os.environ['LOCALAPPDATA'], 'Microsoft', 'dotnet'))
    t = time.time()
    with open(os.path.join(d, f'{chunk}.log'), 'w', encoding='utf-8') as log:
        args = list(CONFIGS[config])
        if sweep and '--kws-sweep' in args:
            args[args.index('--kws-sweep') + 1] = sweep
        rc = subprocess.run([EXE, *args, '--out', out, *CHUNKS[chunk]], cwd=HERE, env=env,
                            stdout=log, stderr=log).returncode
    return config, chunk, 'ok' if rc == 0 and done(out) else f'FAILED rc={rc}', time.time() - t


def main(argv):
    jobs, order, sweep = 6, ['s1', 's2', 's3', 'bg', 'hard', 'pos'], None  # long chunks first so the pool drains evenly
    while argv[:1] in (['-j'], ['-c'], ['-s']):
        if argv[0] == '-j':
            jobs = int(argv[1])
        elif argv[0] == '-s':
            sweep = argv[1]
        else:
            order = [c for c in [*order, 'clean', 'hardspec', 'tv5', 'quiet5'] if c in argv[1].split(',')]
        argv = argv[2:]
    if not argv or argv == ['list']:
        print('\n'.join(f'{k}: {" ".join(v)}' for k, v in CONFIGS.items()))
        return 0
    bad = [c for c in argv if c not in CONFIGS]
    if bad:
        sys.exit(f'unknown config(s): {bad}')
    tasks = [(c, ch) for ch in order for c in argv]
    failed = 0
    with ThreadPoolExecutor(jobs) as pool:
        for fut in as_completed([pool.submit(run, *t, sweep) for t in tasks]):
            config, chunk, status, secs = fut.result()
            print(f'{config:22} {chunk:5} {status} {secs:7.0f} s', flush=True)
            failed += status.startswith('FAILED')
    return 1 if failed else 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
