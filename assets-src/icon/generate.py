"""Build the app icon (Assets/app.ico, Assets/logo.png) and its SVG masters.

Design (AGS-3, direction A "serif letter"): a #0a0a0a rounded square (corner radius 22% of the side, like
Windows 11 app tiles), an italic serif capital A in #f2f2f0 set in the bundled Fraunces Italic, and a
#34c759 dot in the top-right corner. Sizes up to 32 px use a separate small master: heavier, larger A,
a pixel-snapped baseline/cap height and a dot of at least 3 px, so the tray icon stays readable.

Geometry is computed once (font outline from fontTools, placed in a unit square) and drawn two ways from the
same numbers: as SVG paths (icon.svg / icon-small.svg) and rasterized here with Pillow (8x supersampled).
Variable-font instances keep overlapping and self-crossing contours (at the apex), so the fill must be
nonzero winding, as in the font and in SVG: fill_nonzero() is a scanline fill that sums edge directions,
checked against a FreeType render of the same instance.

Usage:  python assets-src/icon/generate.py [--preview DIR]
Needs:  Pillow, numpy, fontTools, brotli (for the woff2 font). Nothing is downloaded.
"""
import functools

import numpy as np
import io
import math
import struct
import sys
from pathlib import Path

from fontTools.pens.basePen import BasePen
from fontTools.pens.boundsPen import BoundsPen
from fontTools.ttLib import TTFont
from fontTools.varLib import instancer
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parents[2]
ASSETS = ROOT / "src" / "AntigravitySwitcher.App" / "Assets"
FONT = ASSETS / "fonts" / "fraunces-italic-latin.woff2"
HERE = Path(__file__).resolve().parent

BG, INK, DOT = (0x0A, 0x0A, 0x0A), (0xF2, 0xF2, 0xF0), (0x34, 0xC7, 0x59)
RADIUS = 0.22          # corner radius / side
SUPERSAMPLE = 8
ICO_SIZES = (16, 20, 24, 32, 40, 48, 64, 128, 256)

# Masters. cap = A ink height / side; shift = optical nudge (fraction of side, + right / + down);
# dot = dot diameter / side; pad = gap between dot and the tile edge along the corner diagonal.
LARGE = dict(name="icon", opsz=72, wght=640, cap=0.65, shift_x=-0.022, shift_y=0.012, dot=0.12, pad=0.055)
# 128/256 px use opsz 72 rather than the display 144: Windows draws Explorer/desktop icons (64-96 px) by
# shrinking the 256 frame, and the opsz-144 hairline vanished there (seen in shell-extract-*.png).
# 40-64 px: a lower optical size and more weight again, so the thin diagonal stays visible.
MID = dict(name="icon-mid", opsz=24, wght=760, cap=0.64, shift_x=-0.03, shift_y=0.02, dot=0.14, pad=0.05)
SMALL = dict(name="icon-small", opsz=9, wght=900, cap=0.62, shift_x=-0.04, shift_y=0.09, dot=0.19, pad=0.0)
# Per size: (dot diameter px, dot inset from top/right edge px). At least 3 px, whole pixels so it stays round.
SMALL_DOT = {16: (3, 1), 20: (4, 1), 24: (4, 2), 32: (5, 3)}
SMALL_NUDGE = {16: dict(shift_y=0.12)}         # 16 px: drop the A one more pixel so the dot keeps clear of the apex
MIN_DOT_SEPARATION_PX = 2                      # at least one background pixel between dot and A at small sizes


class FlattenPen(BasePen):
    """Collects contours as point lists, flattening quadratic/cubic curves."""

    def __init__(self, glyphset, steps=24):
        super().__init__(glyphset)
        self.contours, self.cur, self.steps = [], [], steps

    def _moveTo(self, p):
        self.cur = [p]

    def _lineTo(self, p):
        self.cur.append(p)

    def _curveToOne(self, p1, p2, p3):
        p0 = self.cur[-1]
        for i in range(1, self.steps + 1):
            t = i / self.steps; u = 1 - t
            self.cur.append((u**3 * p0[0] + 3 * u * u * t * p1[0] + 3 * u * t * t * p2[0] + t**3 * p3[0],
                             u**3 * p0[1] + 3 * u * u * t * p1[1] + 3 * u * t * t * p2[1] + t**3 * p3[1]))

    def _qCurveToOne(self, p1, p2):
        p0 = self.cur[-1]
        for i in range(1, self.steps + 1):
            t = i / self.steps; u = 1 - t
            self.cur.append((u * u * p0[0] + 2 * u * t * p1[0] + t * t * p2[0], u * u * p0[1] + 2 * u * t * p1[1] + t * t * p2[1]))

    def _closePath(self):
        if self.cur:
            self.contours.append(self.cur)
        self.cur = []

    _endPath = _closePath


def glyph_a(master):
    return _glyph_a(master["opsz"], master["wght"])


@functools.lru_cache(maxsize=None)
def _glyph_a(opsz, wght):
    font = instancer.instantiateVariableFont(TTFont(FONT), {"opsz": opsz, "wght": wght})
    gs = font.getGlyphSet()
    name = font.getBestCmap()[ord("A")]
    pen = FlattenPen(gs); gs[name].draw(pen)
    bp = BoundsPen(gs); gs[name].draw(bp)
    return pen.contours, bp.bounds


def layout(master, side_px=None):
    """Place the A in a unit square (y down). With side_px, snap baseline and cap height to whole pixels."""
    contours, (x0, y0, x1, y1) = glyph_a(master)
    cap = master["cap"]
    if side_px:
        cap = round(cap * side_px) / side_px
    s = cap / (y1 - y0)                                  # font units -> unit square
    w = (x1 - x0) * s
    left = (1 - w) / 2 + master["shift_x"]
    top = (1 - cap) / 2 + master["shift_y"]
    if side_px:
        top = round(top * side_px) / side_px
        left = round(left * side_px * 2) / (side_px * 2)
    pts = [[(left + (x - x0) * s, top + (y1 - y) * s) for (x, y) in c] for c in contours]
    return pts


def dot_geometry(master, side_px=None):
    """Dot centre on the corner diagonal, inside the rounded corner with `pad` to spare."""
    if side_px:
        d_px, inset_px = SMALL_DOT[side_px]
        r = d_px / 2 / side_px
        cx = 1 - (inset_px + d_px / 2) / side_px
        cy = (inset_px + d_px / 2) / side_px
        return cx, cy, r
    r = master["dot"] / 2
    d = RADIUS - r - master["pad"]
    return 1 - RADIUS + d / math.sqrt(2), RADIUS - d / math.sqrt(2), r


def clearance(pts, dot):
    cx, cy, r = dot
    return min(math.hypot(x - cx, y - cy) for c in pts for (x, y) in c) - r


def fill_nonzero(contours, size):
    """Scanline fill with the nonzero winding rule; samples pixel centres. Returns a bool array."""
    e = np.array([(x0, y0, x1, y1) for c in contours for (x0, y0), (x1, y1) in zip(c, c[1:] + c[:1]) if y0 != y1])
    x0, y0, x1, y1 = e.T
    direction = np.where(y1 > y0, 1, -1)
    lo, hi = np.minimum(y0, y1), np.maximum(y0, y1)
    out = np.zeros((size, size), dtype=bool)
    for row in range(size):
        yc = row + 0.5
        on = (lo <= yc) & (yc < hi)
        if not on.any():
            continue
        xs = x0[on] + (yc - y0[on]) * (x1[on] - x0[on]) / (y1[on] - y0[on])
        order = np.argsort(xs, kind="stable")
        xs, wind = xs[order], np.cumsum(direction[on][order])
        for i in np.nonzero(wind[:-1] != 0)[0]:
            a, b = int(np.ceil(xs[i] - 0.5)), int(np.ceil(xs[i + 1] - 0.5))
            out[row, max(a, 0):min(b, size)] = True
    return out


def pixel_separation(im):
    """Chebyshev distance in pixels between the nearest green dot pixel and the nearest A ink pixel."""
    a = np.asarray(im.convert("RGB")).astype(int)
    green = (a[..., 1] - a[..., 0] > 40) & (a[..., 1] - a[..., 2] > 20)
    ink = (a.min(-1) > 60) & ~green
    g = np.argwhere(green)[:, None, :]
    i = np.argwhere(ink)[None, :, :]
    return int(np.abs(g - i).max(-1).min())


def render(side, master, snap):
    if snap:
        master = dict(master, **SMALL_NUDGE.get(side, {}))
    big = side * SUPERSAMPLE
    pts = layout(master, side if snap else None)
    dot = dot_geometry(master, side if snap else None)
    img = Image.new("RGBA", (big, big), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    d.rounded_rectangle((0, 0, big - 1, big - 1), radius=RADIUS * big, fill=BG + (255,))
    mask = Image.fromarray(fill_nonzero([[(x * big, y * big) for (x, y) in c] for c in pts], big).astype(np.uint8) * 255)
    img.paste(Image.new("RGBA", (big, big), INK + (255,)), (0, 0), mask)
    cx, cy, r = dot
    d.ellipse(((cx - r) * big, (cy - r) * big, (cx + r) * big, (cy + r) * big), fill=DOT + (255,))
    return img.resize((side, side), Image.LANCZOS if side >= 64 else Image.BOX), clearance(pts, dot)


def svg(master, side_px=None):
    view = side_px or 1024
    pts = layout(master, side_px)
    cx, cy, r = dot_geometry(master, side_px)
    path = " ".join("M" + " L".join(f"{x * view:.2f} {y * view:.2f}" for (x, y) in c) + " Z" for c in pts)
    return (f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {view} {view}" width="{view}" height="{view}">\n'
            f'  <!-- generated by generate.py: Fraunces Italic opsz {master["opsz"]} wght {master["wght"]} -->\n'
            f'  <rect width="{view}" height="{view}" rx="{RADIUS * view:.2f}" fill="#0a0a0a"/>\n'
            f'  <path d="{path}" fill="#f2f2f0" fill-rule="nonzero"/>\n'
            f'  <circle cx="{cx * view:.2f}" cy="{cy * view:.2f}" r="{r * view:.2f}" fill="#34c759"/>\n</svg>\n')


def write_ico(path, frames):
    """ICO with 32-bit BMP frames (plus AND mask) below 256 px and a PNG frame at 256, for broad loader support."""
    blobs = []
    for im in frames:
        w, h = im.size
        if w >= 256:
            b = io.BytesIO(); im.save(b, "PNG", optimize=True); blobs.append(b.getvalue()); continue
        px = im.convert("RGBA").transpose(Image.FLIP_TOP_BOTTOM).tobytes("raw", "BGRA")
        mask_row = ((w + 31) // 32) * 4
        header = struct.pack("<IiiHHIIiiII", 40, w, h * 2, 1, 32, 0, len(px) + mask_row * h, 0, 0, 0, 0)
        blobs.append(header + px + b"\x00" * (mask_row * h))
    out = struct.pack("<HHH", 0, 1, len(frames))
    offset = 6 + 16 * len(frames)
    for im, blob in zip(frames, blobs):
        w, h = im.size
        out += struct.pack("<BBBBHHII", w % 256, h % 256, 0, 0, 1, 32, len(blob), offset)
        offset += len(blob)
    path.write_bytes(out + b"".join(blobs))


def main():
    frames, report = [], []
    for side in ICO_SIZES:
        small = side <= 32
        master = SMALL if small else MID if side <= 64 else LARGE
        im, gap = render(side, master, snap=small)
        frames.append(im); report.append((side, master["name"], round(gap * side, 2)))
        assert gap > 0, f"dot touches the A at {side}px"
        if small:
            sep = pixel_separation(im)
            assert sep >= MIN_DOT_SEPARATION_PX, f"dot and A pixels only {sep}px apart at {side}px"
    write_ico(ASSETS / "app.ico", frames)
    # logo.png is only shown as the 18 CSS-px brand mark in the title bar (27-49 device px), so it uses the
    # mid master whose strokes survive that size; the 512 px canvas keeps it sharp at any zoom.
    logo, _ = render(512, MID, snap=False)
    logo.save(ASSETS / "logo.png", optimize=True)
    (HERE / "icon.svg").write_text(svg(LARGE), encoding="utf-8")
    (HERE / "icon-mid.svg").write_text(svg(MID), encoding="utf-8")
    (HERE / "icon-small.svg").write_text(svg(SMALL, 32), encoding="utf-8")
    for side, kind, gap in report:
        print(f"{side:>3}px {kind:<10} dot-to-A gap {gap}px")

    if "--preview" in sys.argv:
        out = Path(sys.argv[sys.argv.index("--preview") + 1]); out.mkdir(parents=True, exist_ok=True)
        ico = Image.open(ASSETS / "app.ico")
        sizes = sorted(ico.info["sizes"])
        for bg_name, bg in (("dark", (32, 32, 32)), ("light", (243, 243, 243))):
            sheet_w = sum(s for s, _ in sizes) + 20 * (len(sizes) + 1)
            sheet = Image.new("RGB", (max(sheet_w, 20 + sum(4 * s + 20 for s, _ in sizes if s <= 64)), 256 + 40 + 4 * 64 + 40), bg)
            x = zx = 20
            for (s, _) in sizes:
                ico.size = (s, s); fr = ico.copy().convert("RGBA")
                sheet.paste(fr, (x, 20 + 256 - s), fr)
                if s <= 64:                                     # 4x nearest-neighbour zoom of the small frames
                    z = fr.resize((s * 4, s * 4), Image.NEAREST); sheet.paste(z, (zx, 256 + 60), z); zx += 4 * s + 20
                x += s + 20
            sheet.save(out / f"ico-sizes-{bg_name}.png")
        print("preview ->", out)


if __name__ == "__main__":
    main()
