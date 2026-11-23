"""Generate supersampled multi-resolution app.ico and logo.png for Antigravity Switcher."""
from pathlib import Path
import math
from PIL import Image, ImageDraw, ImageFilter


def create_logo(size: int = 1024) -> Image.Image:
    img = Image.new("RGBA", (size, size), (0, 0, 0, 0))

    # 1. Squircle background with vertical-diagonal rich dark gradient
    bg = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    bg_px = bg.load()
    for y in range(size):
        fy = y / (size - 1)
        for x in range(size):
            fx = x / (size - 1)
            t = 0.55 * fy + 0.45 * fx
            r = int(14 + 22 * (1 - t) + 10 * math.sin(fx * math.pi))
            g = int(20 + 28 * (1 - fy) + 18 * fx)
            b = int(38 + 58 * (1 - fy * 0.5))
            bg_px[x, y] = (min(255, r), min(255, g), min(255, b), 255)

    mask = Image.new("L", (size, size), 0)
    mdraw = ImageDraw.Draw(mask)
    pad = int(size * 0.05)
    radius = int(size * 0.23)
    mdraw.rounded_rectangle([pad, pad, size - pad, size - pad], radius=radius, fill=255)
    img.paste(bg, (0, 0), mask)

    # 2. Ambient radial glow inside squircle (indigo top-left, cyan bottom-right)
    glow = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    gdraw = ImageDraw.Draw(glow)
    gdraw.ellipse([int(size * 0.08), int(size * 0.06), int(size * 0.72), int(size * 0.70)], fill=(99, 102, 241, 95))
    gdraw.ellipse([int(size * 0.30), int(size * 0.32), int(size * 0.94), int(size * 0.96)], fill=(14, 165, 233, 95))
    glow = glow.filter(ImageFilter.GaussianBlur(radius=int(size * 0.10)))
    glow_masked = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    glow_masked.paste(glow, (0, 0), mask)
    img = Image.alpha_composite(img, glow_masked)

    # 3. Crisp squircle border
    bdraw = ImageDraw.Draw(img)
    bdraw.rounded_rectangle(
        [pad, pad, size - pad, size - pad],
        radius=radius,
        outline=(96, 165, 250, 115),
        width=max(2, int(size * 0.016)),
    )

    # 4. Two bold orbital switch arcs + arrowheads
    layer = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    ldraw = ImageDraw.Draw(layer)
    cx, cy = size // 2, size // 2
    ring_r = int(size * 0.275)
    stroke = int(size * 0.072)
    bbox = [cx - ring_r, cy - ring_r, cx + ring_r, cy + ring_r]

    cyan = (56, 189, 248, 255)
    indigo = (129, 140, 248, 255)

    # Top-left to top-right arc (cyan): 195 deg to 340 deg
    ldraw.arc(bbox, start=195, end=338, fill=cyan, width=stroke)
    # Bottom-right to bottom-left arc (indigo): 15 deg to 160 deg
    ldraw.arc(bbox, start=15, end=158, fill=indigo, width=stroke)

    def draw_arrow_tip(angle_deg: float, tangent_sign: float, color: tuple[int, int, int, int]) -> None:
        rad = math.radians(angle_deg)
        # Arc center line radius is ring_r - stroke/2
        mid_r = ring_r - stroke * 0.48
        px = cx + mid_r * math.cos(rad)
        py = cy + mid_r * math.sin(rad)
        # Tangent direction for clockwise PIL angles
        tx = -math.sin(rad) * tangent_sign
        ty = math.cos(rad) * tangent_sign
        nx, ny = -ty, tx
        head_len = stroke * 1.45
        head_half_w = stroke * 1.08
        tip = (px + tx * head_len * 0.72, py + ty * head_len * 0.72)
        left = (px - tx * head_len * 0.38 + nx * head_half_w, py - ty * head_len * 0.38 + ny * head_half_w)
        right = (px - tx * head_len * 0.38 - nx * head_half_w, py - ty * head_len * 0.38 - ny * head_half_w)
        ldraw.polygon([tip, left, right], fill=color)

    draw_arrow_tip(338, 1.0, cyan)
    draw_arrow_tip(158, 1.0, indigo)

    # 5. Center Antigravity 4-point star / core spark
    star_r_outer = int(size * 0.125)
    star_r_inner = int(size * 0.042)
    pts = []
    for i in range(8):
        ang = math.radians(i * 45 - 90)
        rr = star_r_outer if i % 2 == 0 else star_r_inner
        pts.append((cx + rr * math.cos(ang), cy + rr * math.sin(ang)))
    ldraw.polygon(pts, fill=(248, 250, 252, 255))

    # Soft outer glow behind arcs & star
    arc_glow = layer.filter(ImageFilter.GaussianBlur(radius=int(size * 0.028)))
    img = Image.alpha_composite(img, arc_glow)
    img = Image.alpha_composite(img, layer)
    return img


def main() -> None:
    root = Path(__file__).resolve().parent.parent
    assets_dir = root / "src" / "AntigravitySwitcher.App" / "Assets"
    assets_dir.mkdir(parents=True, exist_ok=True)

    master = create_logo(1024)
    png_path = assets_dir / "logo.png"
    ico_path = assets_dir / "app.ico"

    master.resize((256, 256), Image.Resampling.LANCZOS).save(png_path, format="PNG")
    master.save(
        ico_path,
        format="ICO",
        sizes=[(256, 256), (128, 128), (64, 64), (48, 48), (32, 32), (16, 16)],
    )
    print(f"Generated: {png_path} and {ico_path}")


if __name__ == "__main__":
    main()
