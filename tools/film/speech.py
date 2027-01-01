"""Makes the speech of the films and of the end to end test: tests/data/calls.wav and calls.json, 16 kHz mono.

    pip install piper-tts==1.8.0 numpy soundfile
    python tools/film/speech.py VOICES

VOICES holds the unpacked Piper voices vits-piper-pl_PL-gosia-medium, vits-piper-pl_PL-darkman-medium and
vits-piper-en_US-joe-medium from the release "tts-models" of k2-fsa/sherpa-onnx. All three were trained on CC0 recordings, so
the sound may lie in this repository. Piper draws the lengths of the sounds at random: another run gives another file.
"""

import json
import sys
from pathlib import Path

import numpy as np
import soundfile
from piper import PiperVoice

ROOT = Path(__file__).resolve().parents[2]
RATE = 16000
LINES = [  # voice, text, is it a call, does it begin like the name, pause after it in seconds
    ("pl_PL-gosia-medium", "Dzień dobry, kawa jest gotowa.", False, False, 1.2),
    ("pl_PL-gosia-medium", "Patryku, chodź tutaj!", True, False, 5.6),
    ("pl_PL-darkman-medium", "Patrzę przez okno i widzę patrol.", False, True, 5.0),
    ("en_US-joe-medium", "Patrick, come here please.", True, False, 5.4),
]


def speak(voice: PiperVoice, text: str) -> tuple[np.ndarray, int]:
    chunks = list(voice.synthesize(text))
    return np.concatenate([c.audio_float_array for c in chunks]), chunks[0].sample_rate


def main(folder: Path) -> None:
    rng = np.random.default_rng(7)
    parts, lines, at = [np.zeros(int(0.9 * RATE))], [], 0.9
    voices = {name: PiperVoice.load(folder / f"vits-piper-{name}" / f"{name}.onnx") for name in {line[0] for line in LINES}}
    for name, text, call, similar, pause in LINES:
        x, rate = speak(voices[name], text)
        n = int(len(x) * RATE / rate)
        x = np.interp(np.arange(n) * rate / RATE, np.arange(len(x)), np.convolve(x, np.ones(2) / 2, "same"))
        x *= 0.5 / np.abs(x).max()
        lines.append({"start": round(at, 2), "end": round(at + n / RATE, 2), "voice": name, "text": text, "call": call, "similar": similar})
        parts += [x, np.zeros(int(pause * RATE))]
        at += n / RATE + pause
    y = np.concatenate(parts)
    y += rng.normal(0, 10 ** (-66 / 20), len(y))  # the floor of a quiet room
    out = ROOT / "tests" / "data"
    out.mkdir(parents=True, exist_ok=True)
    soundfile.write(out / "calls.wav", y, RATE, subtype="PCM_16")
    (out / "calls.json").write_bytes((json.dumps(lines, ensure_ascii=False, indent=1) + "\n").encode())
    print(json.dumps(lines, ensure_ascii=False, indent=1))


if __name__ == "__main__":
    main(Path(sys.argv[1]))
