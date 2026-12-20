#!/usr/bin/env python3
"""Generate the DragonScroll DSD Studio application icon (multi-resolution ICO + preview PNG)."""
from __future__ import annotations

from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parent.parent
ASSETS = ROOT / "src" / "ScrollDSD.App" / "Assets"
ASSETS.mkdir(parents=True, exist_ok=True)
S = 4
W = 256 * S


def sc(*values: float) -> tuple[int, ...]:
    return tuple(int(round(v * S)) for v in values)


def diamond(cx: float, cy: float, rx: float, ry: float) -> list[tuple[int, int]]:
    pts = [(cx, cy - ry), (cx + rx, cy), (cx, cy + ry), (cx - rx, cy)]
    return [tuple(map(int, (x * S, y * S))) for x, y in pts]


def make_image() -> Image.Image:
    img = Image.new("RGBA", (W, W), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    # Background tile with vertical gradient.
    grad = Image.new("RGBA", (W, W), (0, 0, 0, 0))
    gd = ImageDraw.Draw(grad)
    for y in range(W):
        t = y / (W - 1)
        r = int(34 + (11 - 34) * t)
        g = int(41 + (14 - 41) * t)
        b = int(54 + (20 - 54) * t)
        gd.line([(0, y), (W, y)], fill=(r, g, b, 255))
    mask = Image.new("L", (W, W), 0)
    md = ImageDraw.Draw(mask)
    md.rounded_rectangle(sc(9, 9, 247, 247), radius=int(48 * S), fill=255)
    img.paste(grad, (0, 0), mask)
    d = ImageDraw.Draw(img)
    d.rounded_rectangle(sc(9, 9, 247, 247), radius=int(48 * S), outline=(82, 94, 116, 255), width=int(3.2 * S))

    # Subtle glow behind the diamond.
    glow = Image.new("RGBA", (W, W), (0, 0, 0, 0))
    gdraw = ImageDraw.Draw(glow)
    gdraw.ellipse(sc(48, 48, 208, 208), fill=(217, 172, 85, 36))
    from PIL import ImageFilter

    glow = glow.filter(ImageFilter.GaussianBlur(22 * S))
    img.alpha_composite(glow)
    d = ImageDraw.Draw(img)

    # Outer diamond and inner gold diamond.
    d.line(diamond(128, 128, 93, 93) + [diamond(128, 128, 93, 93)[0]], fill=(217, 172, 85, 255), width=int(5.2 * S), joint="curve")
    inner = diamond(128, 128, 55, 55)
    # Vertical gold gradient inside inner diamond.
    gold = Image.new("RGBA", (W, W), (0, 0, 0, 0))
    gd2 = ImageDraw.Draw(gold)
    for y in range(int(72 * S), int(184 * S)):
        t = (y - 72 * S) / (112 * S)
        r = int(247 + (178 - 247) * t)
        g = int(214 + (127 - 214) * t)
        b = int(143 + (48 - 143) * t)
        gd2.line([(0, y), (W, y)], fill=(r, g, b, 255))
    imask = Image.new("L", (W, W), 0)
    ImageDraw.Draw(imask).polygon(inner, fill=255)
    img.paste(gold, (0, 0), imask)
    d = ImageDraw.Draw(img)
    d.line(inner + [inner[0]], fill=(255, 236, 188, 235), width=int(2 * S), joint="curve")

    # Bold translation glyph.
    glyph = "\u8bd1"  # 译
    font_path = Path(r"C:\Windows\Fonts\msyhbd.ttc")
    if not font_path.exists():
        font_path = Path(r"C:\Windows\Fonts\msyh.ttc")
    font = ImageFont.truetype(str(font_path), int(58 * S), index=0)
    box = d.textbbox((0, 0), glyph, font=font)
    tw, th = box[2] - box[0], box[3] - box[1]
    d.text(((W - tw) / 2 - box[0], (W - th) / 2 - box[1] + 1 * S), glyph, font=font, fill=(24, 19, 12, 255))

    # Corner accents.
    for cx, cy in [(52, 58), (204, 58), (52, 198), (204, 198)]:
        d.polygon(diamond(cx, cy, 4.2, 4.2), fill=(217, 172, 85, 220))
    # Tiny top/bottom accent bars.
    d.line(sc(118, 22, 138, 22), fill=(240, 203, 123, 220), width=int(2.4 * S))
    d.line(sc(118, 234, 138, 234), fill=(240, 203, 123, 220), width=int(2.4 * S))

    return img.resize((256, 256), Image.Resampling.LANCZOS)


def main() -> None:
    img = make_image()
    img.save(ASSETS / "app_icon_256.png")
    sizes = [(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)]
    img.save(ASSETS / "app.ico", format="ICO", sizes=sizes)
    print("Icon written:", ASSETS / "app.ico")


if __name__ == "__main__":
    main()
