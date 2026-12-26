"""Writes Hindi speech text in everyday Roman spelling ("Aaj hum video edit karenge"). Run it to check itself."""
import re
import unicodedata
from pathlib import Path

LIST = Path(__file__).resolve().parent.parent / "models" / "hindi-words" / "roman.txt"


def plain(word):
    """Spelling variants that mean the same word: nukta dropped, chandrabindu as anusvara."""
    return unicodedata.normalize("NFD", word).replace("\u093c", "").replace("ँ", "ं")


SPELLING = {plain(w): r for w, r in (e.split(" ", 1) for e in re.split(r"[|\n]", LIST.read_text("utf-8")) if e.strip())}
CONSONANTS = dict(zip(
    "कखगघङचछजझञटठडढणतथदधनपफबभमयरलवशषसहळ",
    "k kh g gh n ch chh j jh n t th d dh n t th d dh n p ph b bh m y r l v sh sh s h l".split(),
))
WITH_DOT = {"ज": "z", "फ": "f"}
SIGNS = dict(zip("ािीुूृेैोौॅॉ", "aa i ee u oo ri e ai o au e o".split()))
VOWELS = dict(zip("अआइईउऊऋएऐओऔऍऑ", "a aa i ee u oo ri e ai o au e o".split()))
SHORT = {"aa": "a", "ee": "i", "oo": "u"}


def spell(word):
    """Spells a word that is not in the list from its sounds."""
    parts = []  # consonant, vowel ("" = none, None = the unwritten "a"), nasal
    letter = ""
    for c in unicodedata.normalize("NFD", word).replace("ज्ञ", "ग्य"):
        if c in CONSONANTS:
            parts.append([CONSONANTS[c], None, False])
            letter = c
        elif c in VOWELS:
            parts.append(["", VOWELS[c], False])
        elif parts and c == "\u093c":
            parts[-1][0] = WITH_DOT.get(letter, parts[-1][0])
        elif parts and c in SIGNS:
            parts[-1][1] = SIGNS[c]
        elif parts and c == "्":
            parts[-1][1] = ""
        elif parts and c in "ंँ":
            parts[-1][2] = True
    if not parts:
        return ""
    # The unwritten "a" is silent at the end of a word, and in the middle of vowel-consonant-?-consonant-vowel.
    last = parts[-1]
    if len(parts) > 1 and last[1] is None and not last[2] and not (parts[-2][1] == "" and last[0] in "ryv"):
        last[1] = ""
    for i in range(len(parts) - 2, 0, -1):
        if parts[i][1] is None and not parts[i][2] and parts[i - 1][1] != "" and parts[i + 1][0] and parts[i + 1][1] != "":
            parts[i][1] = ""
    # Long vowels are written double only in short closed words: "kaam", "theek", but "karna", "banana".
    closed = sum(v != "" for _, v, _ in parts) == 1 and last[1] == ""
    out = ""
    for i, (consonant, vowel, nasal) in enumerate(parts):
        vowel = "a" if vowel is None else vowel if closed else SHORT.get(vowel, vowel)
        if i == 0 and consonant == "v" and vowel.startswith("a"):
            consonant = "w"
        if vowel == "e" and not consonant and out.endswith("a"):
            consonant = "y"
        if nasal and i == len(parts) - 1 and vowel == "e":
            vowel = "ei"
        follows = parts[i + 1][0][:1] if i + 1 < len(parts) else ""
        out += consonant + vowel + ("m" if follows and follows in "pbm" else "n") * nasal
    return re.sub("^sv", "sw", out).replace("chchh", "chh")


def word(match):
    key = plain(match[0])
    if key in SPELLING:
        return SPELLING[key]
    if key.endswith("्स") and key[:-2] in SPELLING:
        return SPELLING[key[:-2]] + "s"
    return spell(match[0])


def romanise(text):
    text = re.sub("[\u0900-\u0963\u0970-\u097f]+", word, text)
    text = text.translate(str.maketrans("०१२३४५६७८९।", "0123456789."))
    return re.sub(r"(^|[.?!]\s+)([a-z])", lambda m: m[1] + m[2].upper(), text)


if __name__ == "__main__":
    for hindi, roman in {
        "आज हम वीडियो एडिट करेंगे": "Aaj hum video edit karenge",
        "भाई ये गलती कभी मत करना।": "Bhai ye galti kabhi mat karna.",
        "मैंने 10 मिनट में सीखा": "Maine 10 minute mein seekha",
        "अच्छा काम समझदारी से होता है": "Achha kaam samajhdari se hota hai",
        "UltraViewer खोलो, फिर प्रोजेक्ट्स बनाओ": "UltraViewer kholo, phir projects banao",
        "": "",
    }.items():
        assert romanise(hindi) == roman, ascii((roman, romanise(hindi)))
    print("OK")
