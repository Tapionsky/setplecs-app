#!/usr/bin/env python3
"""Generates the Setplecs icon: glossy coral tile with the S of the brand (same shape as I.Brand in Theme.xaml).

Usage: python3 tools/brand/make-icon.py   (requires Pillow)
Writes icon-256.png and setplecs.ico to src/Setplecs.App/Assets/brand.
"""
import io
import struct
from pathlib import Path

from PIL import Image, ImageChops, ImageDraw

OUT = Path(__file__).resolve().parents[2] / "src/Setplecs.App/Assets/brand"
S = [(84, 50), (209, 50), (209, 88), (97, 90), (74, 109), (180, 107), (209, 136), (209, 170), (172, 207),
     (48, 207), (48, 169), (160, 167), (181, 146), (76, 147), (48, 120), (48, 84)]
N = 1024


def lerp(a, b, t):
    return tuple(round(x + (y - x) * t) for x, y in zip(a, b))


def tile(margin):
    """Tile of N pixels; at small sizes, without margin, so that the S is legible."""
    m = round(N * margin)
    box = (m, m, N - m - 1, N - m - 1)
    radius = round((N - 2 * m) * 0.27)
    mask = Image.new("L", (N, N), 0)
    ImageDraw.Draw(mask).rounded_rectangle(box, radius, fill=255)
    face = Image.new("RGBA", (N, N))
    d = ImageDraw.Draw(face)
    for y in range(N):
        t = min(1, max(0, (y - m) / (N - 2 * m)))
        d.line([(0, y), (N, y)], fill=(*lerp((0xFF, 0x9D, 0x84), (0xD8, 0x36, 0x2F), t), 255))
    # Gloss of the upper half
    gloss = Image.new("L", (N, N), 0)
    g = ImageDraw.Draw(gloss)
    for y in range(m, N // 2):
        g.line([(0, y), (N, y)], fill=round(72 * (1 - (y - m) / (N / 2 - m))))
    face.alpha_composite(Image.merge("RGBA", (*[Image.new("L", (N, N), 255)] * 3, gloss)))
    k = (N - 2 * m) * 0.60 / 161
    o = (N - 161 * k) / 2, (N - 157 * k) / 2
    ImageDraw.Draw(face).polygon([(o[0] + (x - 48) * k, o[1] + (y - 50) * k) for x, y in S], fill=(255, 255, 255, 255))
    face.putalpha(ImageChops.multiply(face.getchannel("A"), mask))
    return face


big, small = tile(0.05), tile(0.0)
images = [(big if n >= 48 else small).resize((n, n), Image.LANCZOS) for n in (256, 128, 64, 48, 32, 24, 16)]
blobs = []
for im in images:
    b = io.BytesIO()
    im.save(b, "PNG", optimize=True)
    blobs.append(b.getvalue())
offset = 6 + 16 * len(images)
ico = struct.pack("<HHH", 0, 1, len(images))
for im, b in zip(images, blobs):
    ico += struct.pack("<BBBBHHII", im.width % 256, im.height % 256, 0, 0, 1, 32, len(b), offset)
    offset += len(b)
(OUT / "setplecs.ico").write_bytes(ico + b"".join(blobs))
(OUT / "icon-256.png").write_bytes(blobs[0])
print("→ setplecs.ico, icon-256.png")
