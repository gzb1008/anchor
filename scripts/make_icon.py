"""Generates the Anchor brand icon set (no third-party assets, only Pillow).

Usage: python scripts/make_icon.py
Run from the repository root.
"""
from __future__ import annotations

import math
from pathlib import Path

from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent.parent
S = 1024
ACCENT = (52, 211, 189, 255)
ACCENT_SOFT = (94, 234, 212, 255)


def rounded_mask(size: int, radius: int) -> Image.Image:
    mask = Image.new("L", (size, size), 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, size - 1, size - 1), radius=radius, fill=255)
    return mask


def make_master() -> Image.Image:
    # Vertical gradient background with a warm teal glow towards the bottom.
    img = Image.new("RGBA", (S, S), (11, 21, 27, 255))
    px = img.load()
    for y in range(S):
        t = y / (S - 1)
        for x in range(S):
            # radial glow centred slightly below the middle
            d = math.hypot((x - S * 0.5) / (S * 0.62), (y - S * 0.72) / (S * 0.65))
            glow = max(0.0, 1.0 - d)
            r = int(17 * (1 - t) + 10 * t + 10 * glow)
            g = int(36 * (1 - t) + 24 * t + 42 * glow)
            b = int(45 * (1 - t) + 32 * t + 40 * glow)
            px[x, y] = (r, g, b, 255)
    # Subtle concentric rings, like a calm ripple around an anchor.
    rings = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    rd = ImageDraw.Draw(rings)
    for radius, alpha in ((420, 26), (330, 20)):
        rd.ellipse((S // 2 - radius, S // 2 - radius, S // 2 + radius, S // 2 + radius),
                   outline=(52, 211, 189, alpha), width=4)
    img = Image.alpha_composite(img, rings)

    d = ImageDraw.Draw(img)
    w = 54

    def line(points, width=w, fill=ACCENT):
        d.line(points, fill=fill, width=width, joint="curve")
        for x, y in (points[0], points[-1]):
            d.ellipse((x - width // 2, y - width // 2, x + width // 2, y + width // 2), fill=fill)

    # Ring at the top.
    rc = (S // 2, 256)
    rr = 96
    d.ellipse((rc[0] - rr, rc[1] - rr, rc[0] + rr, rc[1] + rr), outline=ACCENT, width=w)

    # Shaft and crossbar.
    line([(S // 2, 352), (S // 2, 832)])
    line([(346, 444), (678, 444)], width=w - 4, fill=ACCENT_SOFT)

    # Bottom curve: lower arc of a circle, drawn as a polyline for control.
    cx, cy, ar = S // 2, 566, 286
    pts = []
    for i in range(0, 121):
        ang = math.radians(16 + (164 - 16) * i / 120)
        pts.append((cx + ar * math.cos(ang), cy + ar * math.sin(ang)))
    line(pts, width=w)

    # Flukes pointing up and outward.
    right = pts[-1]
    left = pts[0]
    line([right, (right[0] + 86, right[1] - 102)], width=w - 4, fill=ACCENT_SOFT)
    line([left, (left[0] - 86, left[1] - 102)], width=w - 4, fill=ACCENT_SOFT)

    # Inner border highlight.
    overlay = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    od = ImageDraw.Draw(overlay)
    od.rounded_rectangle((14, 14, S - 15, S - 15), radius=224, outline=(120, 200, 200, 48), width=5)
    img = Image.alpha_composite(img, overlay)

    img.putalpha(rounded_mask(S, 232))
    return img


def main() -> None:
    master = make_master()
    assets = ROOT / "src" / "Anchor" / "Assets"
    ext_icons = ROOT / "extension" / "icons"
    docs = ROOT / "docs"
    for folder in (assets, ext_icons, docs):
        folder.mkdir(parents=True, exist_ok=True)

    # Windows .ico used by the exe and tray.
    ico_sizes = [16, 24, 32, 48, 64, 128, 256]
    master.resize((256, 256), Image.LANCZOS).save(assets / "anchor.ico", format="ICO", sizes=[(s, s) for s in ico_sizes])
    for size in (16, 32, 48, 64, 128, 256, 512):
        master.resize((size, size), Image.LANCZOS).save(assets / f"anchor-{size}.png")
    for size in (16, 32, 48, 128):
        master.resize((size, size), Image.LANCZOS).save(ext_icons / f"icon{size}.png", optimize=True)
    master.resize((512, 512), Image.LANCZOS).save(docs / "icon.png", optimize=True)
    print("icon assets written")


if __name__ == "__main__":
    main()
