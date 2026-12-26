"""Draws app.ico: the letter "अ" between sound bars. Needs Pillow and the Windows font Nirmala UI."""
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont

S = 1024
INK, AMBER = "#0E1719", "#F4B93E"


def bold(size):
    for file in ("C:/Windows/Fonts/NirmalaB.ttf", "C:/Windows/Fonts/Nirmala.ttc"):
        for index in range(6):
            try:
                font = ImageFont.truetype(file, size, index=index)
            except OSError:
                break
            if font.getname()[1] == "Bold":
                return font
    raise SystemExit("Nirmala UI Bold not found")


def draw(bars):
    icon = Image.new("RGBA", (S, S))
    d = ImageDraw.Draw(icon)
    d.rounded_rectangle([24, 24, S - 24, S - 24], 232, fill=AMBER)
    font = bold(620 if bars else 860)
    l, t, r, b = d.textbbox((0, 0), "अ", font=font)
    d.text(((S - l - r) / 2, (S - t - b) / 2), "अ", font=font, fill=INK)
    if bars:
        for x, h in ((112, 150), (186, 300), (S - 186, 300), (S - 112, 150)):
            d.rounded_rectangle([x - 21, (S - h) / 2, x + 21, (S + h) / 2], 21, fill=INK)
    return icon


sizes = [256, 64, 48, 32, 24, 16]
frames = [draw(s >= 48).resize((s, s), Image.LANCZOS) for s in sizes]  # the bars would only blur the small ones
frames[0].save(Path(__file__).with_name("app.ico"), sizes=[(s, s) for s in sizes], append_images=frames[1:])
