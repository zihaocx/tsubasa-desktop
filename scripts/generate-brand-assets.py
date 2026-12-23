"""Build Tsubasa Desk's UI / Windows icon assets from the supplied brand artwork.

Usage (from the repository root):
    python scripts/generate-brand-assets.py

Requires Pillow. The supplied JPEG is kept byte-for-byte as
branding/logo-original.jpg; all other files here are generated from it.
"""

from __future__ import annotations

from pathlib import Path
from shutil import copyfile

from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parents[1]
BRANDING = ROOT / "branding"
APP_ASSETS = ROOT / "src" / "TsubasaDesk.App" / "Assets"
ORIGINAL = BRANDING / "logo-original.jpg"
MASTER_SIZE = 1024
CORNER_RADIUS = 156
ICO_SIZES = [(16, 16), (20, 20), (24, 24), (32, 32), (40, 40), (48, 48), (64, 64), (128, 128), (256, 256)]


def rounded_mask(size: int, radius: int) -> Image.Image:
    """Supersampled rounded-square alpha mask for smooth icon edges."""
    scale = 4
    large = Image.new("L", (size * scale, size * scale), 0)
    draw = ImageDraw.Draw(large)
    draw.rounded_rectangle(
        (0, 0, size * scale - 1, size * scale - 1),
        radius=radius * scale,
        fill=255,
    )
    return large.resize((size, size), Image.Resampling.LANCZOS)


def main() -> None:
    if not ORIGINAL.is_file():
        raise SystemExit(f"Missing source artwork: {ORIGINAL}")
    if Image.open(ORIGINAL).size != (MASTER_SIZE, MASTER_SIZE):
        raise SystemExit("The supplied master artwork must be 1024 x 1024 pixels.")

    BRANDING.mkdir(exist_ok=True)
    APP_ASSETS.mkdir(parents=True, exist_ok=True)

    rgb = Image.open(ORIGINAL).convert("RGB")
    master = rgb.convert("RGBA")
    master.putalpha(rounded_mask(MASTER_SIZE, CORNER_RADIUS))

    png = BRANDING / "logo.png"
    master.save(png, "PNG", optimize=True)
    copyfile(png, APP_ASSETS / "logo.png")

    ico = BRANDING / "logo.ico"
    master.save(ico, format="ICO", sizes=ICO_SIZES)
    copyfile(ico, APP_ASSETS / "logo.ico")

    for path in (png, ico, APP_ASSETS / "logo.png", APP_ASSETS / "logo.ico"):
        print(f"{path.relative_to(ROOT)}  {path.stat().st_size:,} bytes")


if __name__ == "__main__":
    main()
