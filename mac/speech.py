"""Writes the words spoken in a sound or video file, offline. The Mac app runs it once per file: speech.py <file>

One JSON line out for each step: {"shape": [...]}, {"progress": 0..1}, and last {"text": "..."} or {"error": "..."}.
Same rules as Speech in windows-src/TextCopy.cs. No files are written, so it can be killed at any time.
"""
import json
import os
import re
import subprocess
import sys
from pathlib import Path

import numpy as np
from imageio_ffmpeg import get_ffmpeg_exe

MODEL = Path(__file__).resolve().parent.parent / "models" / "speech.bin"
RATE, PIECE, BARS = 16000, 15, 52
VOICE = "highpass=f=1000,highpass=f=1000,lowpass=f=4000"


def load(file, sound_filter="anull"):
    # shortcut: all sound is held in memory, about 230 MB an hour; read in parts if anyone needs many hours
    run = subprocess.run(
        [get_ffmpeg_exe(), "-nostdin", "-v", "error", "-i", file, "-map", "0:a:0", "-ac", "1", "-ar", str(RATE),
         "-af", sound_filter, "-f", "s16le", "-"], capture_output=True)
    if run.returncode:
        why = run.stderr.decode("utf-8", "replace")
        raise ValueError("This video has no sound." if "matches no streams" in why else "This file could not be opened as a video.\n" + why[-300:])
    return np.frombuffer(run.stdout, np.int16)


def outline(sound):
    return [float(np.abs(part[::7].astype(np.int32)).max(initial=0)) / 32768 for part in np.array_split(sound, BARS)]


def cut(voice):
    """Start and end of each piece: 8 to 14.5 seconds, ending in the quietest third of a second there.

    Given long speech, the model repeats itself and makes up numbers. Pauses are looked for in the voice
    frequencies only, otherwise music hides them and words are cut in two.
    """
    step, longest = RATE // 50, RATE * 29 // 2
    pause = 16 * step
    total = np.concatenate([[0], np.cumsum(np.abs(voice.astype(np.int64)))])
    start, pieces = 0, []
    while len(voice) - start > longest:
        at = np.arange(start + RATE * 8, start + longest - pause + 1, step)
        end = int(at[np.argmin(total[at + pause] - total[at])]) + pause // 2
        pieces.append((start, end))
        start = end
    return pieces + [(start, len(voice))] * (len(voice) > start)


def write(model, sound, pieces, language, say):
    lines = []
    for n, (start, end) in enumerate(pieces, 1):
        piece = np.zeros(PIECE * RATE, np.float32)
        piece[: end - start] = sound[start:end] / np.float32(32768)
        lines += [s.text.strip() for s in model.transcribe(piece, language=language)]
        say(progress=n / len(pieces))
    lines = [line for line in lines if line]
    if lines and lines[-1] == "you":  # what the model writes for a silent ending
        lines.pop()
    return " ".join(lines)


def words(file, say):
    sound = load(file)
    say(shape=outline(sound))
    if len(sound) < RATE / 2 or np.abs(sound.astype(np.int32)).max() < 33:
        return ""
    voice = np.resize(load(file, VOICE), len(sound))
    from pywhispercpp.model import Model

    model, pieces = Model(str(MODEL), print_progress=False), cut(voice)
    text = write(model, sound, pieces, "auto", say)
    # Spoken Hindi is sometimes taken for Urdu and written in Arabic letters.
    return write(model, sound, pieces, "hi", say) if re.search("[\u0600-\u06ff]", text) else text


def selftest():
    # 34 seconds of noise with silence at 12 s and 23 s: the cuts must land there.
    noise = np.tile(np.array([900, -900], np.int16), 17 * RATE)
    noise[12 * RATE : 12 * RATE + 8000] = noise[23 * RATE : 23 * RATE + 8000] = 0
    pieces = cut(noise)
    assert [s // RATE for s, _ in pieces] == [0, 12, 23] and pieces[-1][1] == len(noise), pieces
    assert cut(noise[:0]) == [] and len(outline(noise)) == BARS
    print("OK")


if __name__ == "__main__":
    if sys.argv[1] == "--selftest":
        selftest()
        sys.exit()
    # The speech library may print to stdout by itself. Keep that away from the app.
    answers = os.fdopen(os.dup(1), "w", encoding="utf-8")
    os.dup2(2, 1)

    def say(**step):
        print(json.dumps(step), file=answers, flush=True)

    try:
        say(text=words(sys.argv[1], say))
    except Exception as e:
        say(error=str(e))
