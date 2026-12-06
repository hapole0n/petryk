"""Runs KwsBench configurations (arguments exactly as in bench_run.CONFIGS) over one review clip folder, in parallel.

  python -I -X utf8 review\\run_review.py <input dir, relative to kws-bench> <out name> <config>...
Output: out/review/<out name>/<config>.jsonl (KwsBench JSON Lines, last line = summary) and <config>.log.
"""
import os
import subprocess
import sys
from concurrent.futures import ThreadPoolExecutor

KB = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, KB)
import bench_run as br  # noqa: E402


def main(inp, outname, *configs):
    bad = [c for c in configs if c not in br.CONFIGS]
    if bad or not configs:
        sys.exit(f"unknown or missing config(s): {bad or 'none given'}")
    out = os.path.join(KB, 'out', 'review', outname)
    os.makedirs(out, exist_ok=True)
    env = dict(os.environ, DOTNET_ROOT=os.path.join(os.environ['LOCALAPPDATA'], 'Microsoft', 'dotnet'))

    def run(c):
        with open(os.path.join(out, c + '.log'), 'w', encoding='utf-8') as log:
            return c, subprocess.run([br.EXE, *br.CONFIGS[c], '--out', os.path.join(out, c + '.jsonl'), inp],
                                     cwd=KB, env=env, stdout=log, stderr=log).returncode

    with ThreadPoolExecutor(len(configs)) as pool:
        rcs = list(pool.map(run, configs))
    for c, rc in rcs:
        print(c, 'ok' if rc == 0 else f'FAILED rc={rc}')
    return 1 if any(rc for _, rc in rcs) else 0


if __name__ == '__main__':
    sys.exit(main(*sys.argv[1:]))
