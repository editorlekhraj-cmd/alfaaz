"""Reads Hindi, English and Hinglish text in pictures, offline, with two PP-OCRv5 models.

Run without arguments it is a helper for the app: one picture path per line in, one JSON line out.
A line "roman <JSON string>" returns that Hindi text in Roman spelling instead.
Run with a picture path it prints the text.
"""
import functools
import json
import math
import re
import sys
from pathlib import Path

import cv2
import numpy as np
import onnxruntime as ort

sys.path.insert(0, str(Path(__file__).resolve().parent))
from roman import plain, romanise

MODELS = Path(__file__).resolve().parent.parent / "models"


def session(name):
    options = ort.SessionOptions()
    options.log_severity_level = 3
    return ort.InferenceSession(str(MODELS / name), options, providers=["CPUExecutionProvider"])


finder, reader = session("det.onnx"), session("rec.onnx")
# Index 0 is the "no character" class; the space comes after the listed characters.
CHARS = [""] + reader.get_modelmeta().custom_metadata_map["character"].splitlines() + [" "]
IDS = {c: i for i, c in reversed(list(enumerate(CHARS)))}


def find_boxes(img):
    """Four corners (top-left first, clockwise) of every text line."""
    h, w = img.shape[:2]
    scale = min(max(1.0, 736 / min(h, w)), 2560 / max(h, w))
    nh, nw = (max(32, round(v * scale / 32) * 32) for v in (h, w))
    x = cv2.resize(img, (nw, nh)).astype(np.float32) / 255
    x = (x - [0.485, 0.456, 0.406]) / [0.229, 0.224, 0.225]
    heat = finder.run(None, {"x": x.transpose(2, 0, 1)[None].astype(np.float32)})[0][0, 0]
    contours, _ = cv2.findContours((heat > 0.3).astype(np.uint8), cv2.RETR_LIST, cv2.CHAIN_APPROX_SIMPLE)
    boxes = []
    for c in contours:
        (cx, cy), (a, b), angle = cv2.minAreaRect(c)
        if min(a, b) < 3:
            continue
        mask = np.zeros(heat.shape, np.uint8)
        cv2.drawContours(mask, [c], -1, 1, -1)
        if cv2.mean(heat, mask)[0] < 0.5:
            continue
        grow = 2 * a * b * 1.6 / (2 * (a + b))  # the model marks only the core of a line
        pts = cv2.boxPoints(((cx, cy), (a + grow, b + grow), angle)) * [w / nw, h / nh]
        pts = pts[np.argsort(pts[:, 0])]
        left, right = pts[:2][np.argsort(pts[:2, 1])], pts[2:][np.argsort(pts[2:, 1])]
        boxes.append(np.array([left[0], right[0], right[1], left[1]], np.float32))
    return boxes


def mend(boxes):
    """A big short word such as हैं can be found as two pieces, one above the other. Makes them one box again.

    Only beside a taller word that spans both, so two lines of text are never taken for one word.
    """
    # shortcut: compares upright boxes, so strongly tilted text is not mended; turn the corners first if that matters
    boxes = list(boxes)
    for word in sorted(boxes, key=lambda b: -np.ptp(b[:, 1])):
        (left, top), (right, bottom) = word.min(0), word.max(0)
        tall = bottom - top
        near = [b for b in boxes if np.ptp(b[:, 1]) < 0.75 * tall and b[:, 1].min() > top - 0.2 * tall and b[:, 1].max() < bottom + 0.2 * tall
                and (0 <= b[:, 0].min() - right + 0.2 * tall < tall or 0 <= left - b[:, 0].max() + 0.2 * tall < tall)]
        for a in near:
            for b in near:
                wide = min(a[:, 0].max(), b[:, 0].max()) - max(a[:, 0].min(), b[:, 0].min())
                if a[:, 1].mean() < b[:, 1].mean() and wide > 0.6 * min(np.ptp(a[:, 0]), np.ptp(b[:, 0])) and b[:, 1].min() - a[:, 1].max() < 0.2 * tall:
                    (x, y), (x2, y2) = np.vstack([a, b]).min(0), np.vstack([a, b]).max(0)
                    rest = [c for c in boxes if c is not a and c is not b]
                    return mend(rest + [np.array([[x, y], [x2, y], [x2, y2], [x, y2]], np.float32)])
    return boxes


def join(boxes):
    """Hindi lines are found word by word. Reading the whole line at once keeps the marks at word edges."""
    lines = []
    for box in sorted(mend(boxes), key=lambda b: b[:, 0].min()):
        h = np.linalg.norm(box[3] - box[0])
        for line in lines:
            tall = np.linalg.norm(line[3] - line[0])
            along = (line[1] - line[0]) / np.linalg.norm(line[1] - line[0])
            down = np.array([-along[1], along[0]])
            step = (box[0] + box[3] - line[1] - line[2]) / 2
            if abs(step @ down) < 0.35 * min(h, tall) and -h < step @ along < max(h, tall) < 2 * min(h, tall):
                pts, origin = np.vstack([line, box]) - line[0], line[0].copy()
                x, y = pts @ along, pts @ down
                corners = (x.min(), y.min()), (x.max(), y.min()), (x.max(), y.max()), (x.min(), y.max())
                line[:] = [origin + along * i + down * j for i, j in corners]
                break
        else:
            lines.append(box.copy())
    return lines


WORDS = {plain(w.strip()) for w in open(MODELS / "hindi-words" / "hi_IN.dic", encoding="utf-8")}
COMMON = {plain(w) for w in open(MODELS / "hindi-words" / "common.txt", encoding="utf-8").read().split()}
# The dictionary has base words only. Verbs: ending -> "ना" form. Nouns: ending -> what it replaced.
VERB_ENDINGS = (
    "ें े ो ा ी ते ता ती तीं कर ने नी एं ए ओ ऊं ई ईं या यी ये ऊंगा ऊंगी एगा एगी एंगे ओगे ूं ूंगा ूंगी ेगा ेगी ेंगे ोगे "
    "िए िये इए ाएं ाए ाना ाने ाया ाई ाते ाता ाती ाओ ाकर ाएगा ाएंगे"
).split()
NOUN_ENDINGS = {
    "ियों": ("ी", "ि"), "ियां": ("ी", "ि"), "ों": ("", "ा", "े"), "ें": ("",), "े": ("ा", ""), "ी": ("ा",),
    "ओं": ("", "ु", "ू"), "ुओं": ("ू",), "एं": ("", "ा"), "यों": ("", "ी"),
}

CONSONANTS = {chr(c) for c in (*range(0x915, 0x93A), *range(0x958, 0x960))}
VOWEL_SIGNS = set("ािीुूृॄॅेैॉोौॆॊ")
VOWELS = {chr(c) for c in range(0x904, 0x915)} | set("ॠॲ")
HINDI = CONSONANTS | VOWEL_SIGNS | VOWELS | set("़्ंँः")
UNKNOWN_WORD, COMMON_WORD, MIXED_WORD = -4.0, 3.0, -3.0  # tuned on Hindi captions in several fonts and colours


@functools.lru_cache(100_000)
def word_score(word):
    word = plain(word)
    if len(word) < 2:
        return 0.0
    if word in COMMON:
        return COMMON_WORD
    known = (
        word in WORDS
        or any(word.endswith(e) and len(word) > len(e) + 1 and word[: -len(e)] + "ना" in WORDS for e in VERB_ENDINGS)
        or word + "ना" in WORDS
        or any(word.endswith(e) and any(word[: -len(e)] + base in WORDS for base in bases) for e, bases in NOUN_ENDINGS.items())
    )
    return 0.0 if known else UNKNOWN_WORD


def last_word_score(text):
    word = re.search("[\u0900-\u0963]+$", text)
    return word_score(word[0]) if word else 0.0


def can_follow(a, b):
    """Whether Hindi writing allows sign b straight after a."""
    if b in VOWEL_SIGNS or b == "्":
        return a in CONSONANTS or a == "़"
    if b == "़":
        return a in CONSONANTS
    if b in "ंँः":
        return a == "़" or a in CONSONANTS or a in VOWEL_SIGNS or a in VOWELS
    return a != "्" or b in CONSONANTS or b not in HINDI


def pair_score(a, b):
    latin_a, latin_b = a.isascii() and a.isalpha(), b.isascii() and b.isalpha()
    if latin_a and b in HINDI or latin_b and a in HINDI:
        return MIXED_WORD
    if "a" <= a <= "z" and b.isdigit():
        return -1.5  # "vide0"
    return -1.0 if "०" <= b <= "९" else 0.0


def guesses(p, size=8):
    """Likely texts for one model output with their language scores (CTC prefix beam search)."""
    beams, bonus = {"": (1.0, 0.0)}, {"": 0.0}  # text -> chance ending in a gap, chance ending in a character
    for row in p:
        if row[0] > 0.9995:
            beams = {s: (gap + char, 0.0) for s, (gap, char) in beams.items()}
            continue
        top = [k for k in np.argpartition(row, -8)[-8:] if k and row[k] > 0.003]
        new = {}
        for s, (gap, char) in beams.items():
            old, last = new.get(s, (0.0, 0.0)), s[-1:]
            new[s] = (old[0] + (gap + char) * row[0], old[1])
            for k in top:
                c, chance = CHARS[k], gap + char
                if c == last:  # the same character again needs a gap between, else it is one long character
                    new[s] = (new[s][0], new[s][1] + char * row[k])
                    chance = gap
                if chance <= 0 or not can_follow(last, c) or c == " " and last in ("", " "):
                    continue
                longer = s + c
                if longer not in bonus:
                    ended = last in HINDI and c not in HINDI
                    bonus[longer] = bonus[s] + pair_score(last, c) + (last_word_score(s) if ended else 0.0)
                old = new.get(longer, (0.0, 0.0))
                new[longer] = (old[0], old[1] + chance * row[k])
        best = sorted(new.items(), key=lambda i: -math.log(sum(i[1]) + 1e-300) - bonus[i[0]])[:size]
        most = max(sum(v) for _, v in best) or 1.0  # keeps the numbers from shrinking to zero
        beams = {s: (gap / most, char / most) for s, (gap, char) in best}
    return {s: bonus[s] + last_word_score(s) for s in beams if s.strip()}


def fit(p, text):
    """Log chance that this model output spells exactly this text."""
    ids = np.array([IDS[c] for c in text])
    path = np.zeros(2 * len(ids) + 1, int)
    path[1::2] = ids
    chance = p[:, path] + 1e-7
    skip = np.zeros(len(path), bool)
    skip[3::2] = ids[1:] != ids[:-1]
    at = np.zeros(len(path))
    at[:2] = chance[0, :2]
    total = 0.0
    for row in chance[1:]:
        new = at.copy()
        new[1:] += at[:-1]
        new[2:] += at[:-2] * skip[2:]
        at = new * row
        most = at.sum()
        total += math.log(most)
        at /= most
    return total + math.log(at[-2:].sum() + 1e-300)


def run_model(line, wide):
    width = max(48, round(48 * line.shape[1] / line.shape[0] * wide))
    x = np.zeros((1, 3, 48, max(320, width)), np.float32)
    x[0, :, :, :width] = cv2.resize(line, (width, 48)).transpose(2, 0, 1) / 127.5 - 1
    return reader.run(None, {"x": x})[0][0].astype(float)


def confidence(p):
    ids, sure = p.argmax(1), p.max(1)
    keep = (ids != 0) & (ids != np.roll(ids, 1))
    keep[0] = ids[0] != 0
    return float(sure[keep].mean()) if keep.any() else 0.0


def best_text(line, widths):
    """Text of one picture read at several widths: score per character, text, how sure the model is."""
    outputs = [run_model(line, w) for w in widths]
    texts = {}
    for p in outputs:
        texts.update(guesses(p))
    if not texts:
        return -99.0, "", 0.0
    score, text = max((sum(fit(p, s) for p in outputs) / len(outputs) + bonus, s) for s, bonus in texts.items())
    return score / max(4, len(text)), text.strip(), max(map(confidence, outputs))


def by_colour(line):
    """One picture per main colour, with that colour dark and the rest light. Outlines on bold captions confuse the model."""
    pixels = line.reshape(-1, 3).astype(np.float32)
    cv2.setRNGSeed(1)
    _, _, colours = cv2.kmeans(pixels[:: max(1, len(pixels) // 4000)], 4, None, (3, 20, 1.0), 2, cv2.KMEANS_PP_CENTERS)
    for colour in colours:
        away = np.linalg.norm(line.astype(np.float32) - colour, axis=2) * 1.6
        yield cv2.merge([np.uint8(np.clip(away, 0, 255))] * 3)
    yield 255 - cv2.merge([line.min(axis=2)] * 3)  # white text on any background


def read_line(img, box):
    """Text of one line and how sure the model is."""
    # Trim a little above and add room at the sides; both measured on Hindi and English video frames.
    down = box[3] - box[0]
    side = (box[1] - box[0]) / np.linalg.norm(box[1] - box[0]) * np.linalg.norm(down) * 0.25
    box = np.float32([box[0] + down * 0.06 - side, box[1] + down * 0.06 + side, box[2] + side, box[3] - side])
    w, h = int(np.linalg.norm(box[0] - box[1])), int(np.linalg.norm(box[0] - box[3]))
    if w < 4 or h < 4:
        return "", 0
    flat = cv2.getPerspectiveTransform(box, np.float32([[0, 0], [w, 0], [w, h], [0, h]]))
    line = cv2.warpPerspective(img, flat, (w, h), flags=cv2.INTER_CUBIC, borderMode=cv2.BORDER_REPLICATE)
    best = best_text(line, (1.0, 1.2, 1.35))
    if best[2] < 0.7:  # measured: drawings score up to 0.62, captions from 0.82
        return "", 0
    words = re.findall("[\u0900-\u0963]+", best[1])
    if best[2] < 0.97 or any(word_score(word) < 0 for word in words):  # unclear, so also try each colour alone
        best = max([best, *(best_text(view, (1.0, 1.35)) for view in by_colour(line))])
    return best[1:]


def read(img):
    """All text, top to bottom; pieces on the same height are joined left to right."""
    img = cv2.copyMakeBorder(img, 24, 24, 24, 24, cv2.BORDER_REPLICATE)  # text at the very edge is missed otherwise
    found = []
    for box in join(find_boxes(img)):
        text, _ = read_line(img, box)
        if text:
            found.append((box[:, 1].mean(), np.ptp(box[:, 1]), box[:, 0].min(), text))
    rows = []
    for item in sorted(found):
        if rows and item[0] - rows[-1][0][0] < 0.5 * min(item[1], rows[-1][0][1]):
            rows[-1].append(item)
        else:
            rows.append([item])
    return "\n".join(" ".join(i[3] for i in sorted(row, key=lambda i: i[2])) for row in rows)


def load(path):
    img = cv2.imdecode(np.fromfile(path, np.uint8), cv2.IMREAD_COLOR)  # imread fails on non-English paths
    if img is None:
        raise ValueError("not a picture")
    return img


if __name__ == "__main__":
    sys.stdin.reconfigure(encoding="utf-8")
    sys.stdout.reconfigure(encoding="utf-8")
    if len(sys.argv) > 1:
        print(read(load(sys.argv[1])))
        sys.exit()
    print("ready", flush=True)
    for line in sys.stdin:
        try:
            line = line.strip()
            answer = {"text": romanise(json.loads(line[6:])) if line.startswith("roman ") else read(load(line))}
        except Exception as e:
            answer = {"error": str(e)}
        print(json.dumps(answer), flush=True)
