"""Build a sherpa-onnx keywords file from a raw keyword list and check every token.

Raw line:  WORDS [:boost] [#threshold] [@NAME]      (lines starting with '#' are comments)
- BPE models (bpe.model next to tokens.txt): WORDS are upper-cased and split with sentencepiece.
- Other models (the zh-en model uses ARPAbet phones): WORDS already are tokens and are only checked.

Usage: python -I -X utf8 make_keywords.py <model-dir> <raw.txt> <out.txt>
Needs the `sentencepiece` package only for BPE models (dev venv, see ../ENGINES.md).
"""
import os
import sys


def main(model_dir, raw_path, out_path):
    with open(os.path.join(model_dir, 'tokens.txt'), encoding='utf-8') as f:
        known = {line.split()[0] for line in f if line.strip()}
    bpe = os.path.join(model_dir, 'bpe.model')
    sp = None
    if os.path.exists(bpe):
        import sentencepiece as spm
        sp = spm.SentencePieceProcessor(model_file=bpe)

    out, bad = [], []
    with open(raw_path, encoding='utf-8') as f:
        for n, line in enumerate(f, 1):
            line = line.strip()
            if not line or line.startswith('#'):
                continue
            parts = line.split()
            words = [p for p in parts if p[0] not in ':#@']
            opts = [p for p in parts if p[0] in ':#@']
            tokens = sp.encode(' '.join(words).upper(), out_type=str) if sp else words
            bad += [f'line {n}: {t}' for t in tokens if t not in known]
            out.append(' '.join(tokens + opts))

    if bad:
        sys.exit('tokens not in tokens.txt: ' + '; '.join(bad))
    with open(out_path, 'w', encoding='utf-8', newline='\n') as f:
        f.write('\n'.join(out) + '\n')
    print(f'{len(out)} keywords -> {out_path}')


if __name__ == '__main__':
    if len(sys.argv) != 4:
        sys.exit(__doc__)
    main(*sys.argv[1:])
