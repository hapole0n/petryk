"""Seeded audio augmentation for the KWS corpus. numpy only.

Signals are 1-D float arrays at 16 kHz with full scale 1.0. Every random choice comes from the numpy Generator
passed in, so a given seed always gives the same audio. make_pos.py seeds one Generator per clip:
default_rng([seed, base, split]).

  python augment.py      # self-check (asserts); writes nothing
"""

import numpy as np

RATE = 16000
FRAME = RATE // 100  # 10 ms


def frame_db(x) -> np.ndarray:
    n = len(x) // FRAME * FRAME
    return 10 * np.log10((x[:n].reshape(-1, FRAME) ** 2).mean(axis=1) + 1e-12)


def speech_frames(x) -> np.ndarray:
    """Mask of 10 ms speech frames: within 40 dB of the loudest frame and 12 dB above the floor (10th
    percentile). The floor term keeps out breath and the hiss of noisy voices (pl_PL-bass-high); the threshold
    never goes above peak - 20 dB, so audio without any silence still counts as speech."""
    db = frame_db(x)
    return db > min(max(db.max() - 40, np.percentile(db, 10) + 12), db.max() - 20)


def speech_span(x) -> tuple:
    """(first, end) sample of speech: from the first speech frame to the end of the last one."""
    idx = np.flatnonzero(speech_frames(x))
    return int(idx[0] * FRAME), int((idx[-1] + 1) * FRAME)


def active_rms(x) -> float:
    """RMS over the speech frames: the speech level that SNR refers to."""
    m = speech_frames(x)
    return float(np.sqrt((x[: len(m) * FRAME].reshape(-1, FRAME)[m] ** 2).mean()))


def rms(x) -> float:
    return float(np.sqrt(np.mean(np.square(x))))


def white(n, rng) -> np.ndarray:
    """Gaussian white noise, unit RMS."""
    x = rng.standard_normal(n)
    return x / rms(x)


def pink(n, rng) -> np.ndarray:
    """Noise with a 1/f power spectrum (-3 dB per octave, no DC), unit RMS."""
    spec = np.fft.rfft(rng.standard_normal(n))
    spec[0] = 0
    spec[1:] /= np.sqrt(np.arange(1, len(spec)))
    x = np.fft.irfft(spec, n)
    return x / rms(x)


def babble(n, rng, pool, talkers=6) -> np.ndarray:
    """Several people talking at once, unit RMS. pool: speech arrays without the keyword. Each talker strings
    random pool items together with 0.05-0.3 s pauses, starts at a random offset and gets a level within +-3 dB."""
    out = np.zeros(n)
    for _ in range(talkers):
        parts, total = [], 0
        while total < n + RATE:  # one extra second for the random start offset
            s = pool[rng.integers(len(pool))]
            parts += [s / active_rms(s), np.zeros(int(rng.uniform(0.05, 0.3) * RATE))]
            total += len(parts[-2]) + len(parts[-1])
        off = int(rng.integers(RATE))
        out += np.concatenate(parts)[off:off + n] * 10 ** (rng.uniform(-3, 3) / 20)
    return out / rms(out)


def mix_snr(x, noise, snr_db) -> np.ndarray:
    """x plus noise scaled so that the speech level of x (active_rms) is snr_db above the noise RMS."""
    return x + noise * (active_rms(x) / rms(noise) * 10 ** (-snr_db / 20))


def rir(rt60, drr_db, rng, rate=RATE) -> np.ndarray:
    """Synthetic room impulse response, rt60 seconds long: a unit direct path, then Gaussian noise from 2.5 ms on
    under an exponential envelope (energy -60 dB at rt60), its total energy drr_db below the direct path."""
    t = np.arange(int(rt60 * rate)) / rate
    h = rng.standard_normal(len(t)) * np.exp(-3 * np.log(10) * t / rt60)
    h[: int(0.0025 * rate)] = 0
    h *= np.sqrt(10 ** (-drr_db / 10) / np.sum(h ** 2))
    h[0] = 1.0
    return h


def reverb(x, h) -> np.ndarray:
    """x convolved with h (FFT), cut to len(x): the direct path is at lag 0, so word times do not move."""
    m = 1 << (len(x) + len(h) - 2).bit_length()
    return np.fft.irfft(np.fft.rfft(x, m) * np.fft.rfft(h, m), m)[: len(x)]


def gain(x, db) -> np.ndarray:
    return x * 10 ** (db / 20)


def peak_normalize(x, dbfs=-1.0) -> np.ndarray:
    return x * (10 ** (dbfs / 20) / np.abs(x).max())


def selfcheck():
    rng = np.random.default_rng
    n = 4 * RATE
    assert np.array_equal(pink(n, rng(1)), pink(n, rng(1))) and not np.array_equal(pink(n, rng(1)), pink(n, rng(2)))

    # pink: mean PSD per bin falls 6 dB over the two octaves from 250-500 Hz to 1-2 kHz; white stays flat
    def band_db(x, lo, hi):
        psd = np.abs(np.fft.rfft(x)) ** 2
        f = np.fft.rfftfreq(len(x), 1 / RATE)
        return 10 * np.log10(psd[(f >= lo) & (f < hi)].mean())
    p, w = pink(16 * RATE, rng(3)), white(16 * RATE, rng(3))
    assert abs(band_db(p, 250, 500) - band_db(p, 1000, 2000) - 6.02) < 1, "pink slope"
    assert abs(band_db(w, 250, 500) - band_db(w, 1000, 2000)) < 1, "white is flat"
    assert abs(rms(p) - 1) < 1e-9 and abs(rms(w) - 1) < 1e-9

    # speech span and SNR on a tone burst between silences (plus a -70 dBFS floor that must not count)
    tone = np.zeros(n)
    tone[RATE:3 * RATE] = 0.3 * np.sin(2 * np.pi * 440 * np.arange(2 * RATE) / RATE)
    s, e = speech_span(tone + gain(white(n, rng(4)), -70))
    assert abs(s - RATE) <= FRAME and abs(e - 3 * RATE) <= FRAME, (s, e)
    for kind in (white, pink):
        y = mix_snr(tone, kind(n, rng(5)), 10)
        assert abs(20 * np.log10(active_rms(tone) / rms(y - tone)) - 10) < 0.01, "SNR"
    pool = [tone[RATE:2 * RATE], tone[RATE:3 * RATE] * 0.1]
    b = babble(n, rng(6), pool)
    assert np.array_equal(b, babble(n, rng(6), pool)) and abs(rms(b) - 1) < 1e-9

    # RIR: direct path at lag 0, DRR as asked, T20 from Schroeder backward integration within 10 % of rt60
    for rt60, drr in ((0.3, 6.0), (0.9, -3.0)):
        h = rir(rt60, drr, rng(7))
        assert h[0] == 1 and abs(10 * np.log10(1 / np.sum(h[1:] ** 2)) - drr) < 1e-9
        edc = np.cumsum(h[1:][::-1] ** 2)[::-1]
        edc_db = 10 * np.log10(edc / edc[0])
        t5, t25 = np.argmax(edc_db < -5), np.argmax(edc_db < -25)
        assert abs(3 * (t25 - t5) / RATE - rt60) < 0.1 * rt60, ("rt60", rt60, 3 * (t25 - t5) / RATE)
        impulse, expected = np.zeros(RATE), np.zeros(RATE)
        impulse[0] = 1
        expected[:len(h)] = h[:RATE]
        assert np.allclose(reverb(impulse, h), expected, atol=1e-9)
    assert abs(np.abs(peak_normalize(tone)).max() - 10 ** (-1 / 20)) < 1e-12
    print("augment selfcheck ok")


if __name__ == "__main__":
    selfcheck()
