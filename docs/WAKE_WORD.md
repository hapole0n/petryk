# How the wake word was chosen and measured

The hare has to react to "Patrick", "Patryk" and "Петрик", said in English, Polish, Ukrainian or Russian, on a computer without
internet for it, next to a television. All numbers below are from 5 and 6 December 2026 on one Windows 11 laptop. The raw
tables lie in `tools/kws-bench/results/`, the program that made them in `tools/kws-bench/`.

## 1. The test

| Part | What | How much |
|---|---|---|
| Calls | 105 sentences with the name in the beginning, middle and end or alone, 28 synthetic voices | 320 clean clips, 18 minutes |
| Harder calls | the same with noise (5 to 20 dB), quiet (12 to 24 dB lower), in a room with echo | 320 clips |
| Similar words | patrz, patriota, pattern, metryka, петрушка and others in sentences | 1,049 clips, 45 minutes |
| Background | three streams of 24 minutes (home, office, television) and separate speech, music and noise | 1.97 hours |

A call counts when the engine reports it while the name is said or shortly after. A false alarm is a report in the
background. The delay is counted from the end of the name.

## 2. The candidates

310 settings were scored. Five of them show the choice:

| Engine | Calls heard | False alarms per hour | Similar words that fire | Delay |
|---|---|---|---|---|
| Vosk, four languages, list of words | 98.4 % | 311.7 | 56.3 % | 0.0 s |
| Vosk, four languages, whole language model | 85.9 % | 1.0 | 1.9 % | 0.17 s |
| Whisper tiny after a voice detector | 67.5 % | 0 | 0.2 % | 3.6 s |
| sherpa-onnx keyword spotter, threshold 0.30 | 49.4 % | 1.0 | 1.6 % | 0.39 s |
| **spotter and Vosk Ukrainian, whole language model** | **74.1 %** | **1.0** | **1.9 %** | **0.34 s** |

A recogniser that knows only the names and a few other words hears a name in almost everything. With the whole language model
the false alarms go away. Four such models hear more than the widget, but every one of them takes its own memory: four models with the list of
words reached 638 MB, the spotter with one whole language model 260 MB. Four whole language models were not measured for memory. Whisper is precise and
answers too late for a hare that should look up while you still talk.

The widget uses the last row: the spotter for English and most of Polish, Vosk for Ukrainian. Russian stays weak, 18 % of 60 calls.
In the settings the Russian model can be chosen instead of the Ukrainian one.

## 3. From the microphone to the finger

1. The sound comes in blocks of 20 ms, 16 kHz, mono.
2. The keyword spotter gets every block. When speech starts, it begins again with the last 1.0 s.
3. Silero VAD says when somebody speaks. Vosk works only then and gets the 0.5 s before the start too.
4. A hit of the spotter or a word of Vosk that fits the pattern is one event. Words closer than 2 s are the same event.
5. The finger goes up, stays while you talk and goes down 3 s after you stop, at the latest after 60 s.

The sensitivity in the settings, 1 to 10, is the threshold 0.55 - 0.05 x sensitivity. The start value 5 is 0.30.

## 4. What the test did not show

- **One long stream is harder than single clips.** The same 320 calls in one stream of 34 minutes: 227 heard instead of 237.
  Polish fell from 83 % to 73 %. This is why the spotter now begins again at every start of speech.
- **My voice is harder than synthetic voices.** On a recording with 14 calls the first version heard 3. The English model hears my
  "Petryk" as BADRICK or BATHRIC, so three such spellings were added. Now it hears 8 of 14. The spellings were chosen on the same
  recording, a second one was not made. The recording is not in the repository.
- **Vosk grows.** In 24 minutes of television the process went from 240 to 511 MB. A new recogniser after 10 s of decoded speech
  keeps it under 315 MB and costs 27 % more processor time on that stream.
- All voices of the test are synthetic. Nobody measured many people, far microphones or a week of living with it.

Files of these checks: `docs/acceptance/4b_*`.

## 5. Try it without Windows

```bash
tools/get-models.sh                                            # 20 MB, checks SHA-256
dotnet run --project src/Petryk.Listen -- tests/data/calls.wav --scores
```

`petryk-listen` is the same detector for WAV files on Linux, macOS and Windows. `--vosk vosk-model-small-uk-v3-nano-beam10` adds the
second engine after `tools/get-models.sh --vosk`.
