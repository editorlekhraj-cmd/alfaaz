"""Makes the two packages to share: the full one, and a small one without the speech files. Run after build.ps1."""
import os
import sys
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SPEECH = {"models/speech.bin", "runtime/ffmpeg.exe", "runtime/ffmpeg-LICENSE.txt"}
START = """ALFAAZ - Video se text copy karne ki app

1. Poora ZIP extract karo (right-click, Extract All). ZIP ke andar se mat chalana.
2. "Alfaaz.exe" kholo. Windows roke to More info, phir Run anyway.
   Exe ko runtime, models aur src folder ke saath hi rakhna.

VIDEO PAR LIKHA TEXT:  Ctrl + Alt + X, phir text par box banao. Copy ho gaya.
"""
HEARING = """VIDEO MEIN BOLA HUA:   Ctrl + Alt + S se shuru, wahi dobara dabao to ruk kar copy.
PC KI VIDEO FILE:      "Choose video file" dabao. Video chalani nahi padti.
Hindi kis lipi mein aaye, Roman ya Devanagari, app mein chuno.
"""
END = """Paste:                 Ctrl + V

Hindi, English, Hinglish. YouTube ya PC ki koi bhi video. Internet nahi chahiye.
64-bit Windows 10 ya 11 chahiye.
"""


def files():
    yield from ("Alfaaz.exe", "src/reader.py", "src/roman.py")
    for folder in ("runtime", "models"):
        for path in (ROOT / folder).rglob("*"):
            if path.is_file():
                yield path.relative_to(ROOT).as_posix()


for name, skip, guide in (("Alfaaz.zip", set(), START + HEARING + END), ("Alfaaz (small).zip", SPEECH, START + END)):
    unfinished = ROOT / (name + ".part")
    with zipfile.ZipFile(unfinished, "w", zipfile.ZIP_DEFLATED, compresslevel=5) as z:
        z.writestr("Alfaaz/Kaise chalayein.txt", guide.replace("\n", "\r\n"))
        for f in files():
            if f not in skip:
                z.write(ROOT / f, "Alfaaz/" + f, zipfile.ZIP_STORED if f.endswith((".bin", ".onnx")) else None)
    os.replace(unfinished, ROOT / name)
    print(name, round((ROOT / name).stat().st_size / 1e6), "MB")
