"""Build Tsubasa Desk's Windows icon assets from the supplied feather icon set.

Usage (from the repository root):
    python scripts/generate-brand-assets.py

Requires Pillow. ``branding/tsubasa-icon/`` keeps the user-supplied set
byte-for-byte. The multi-resolution ICOs used by Windows are assembled from its
already-optimised per-size PNGs; nothing is redrawn or recoloured here.
"""

from __future__ import annotations

from shutil import copyfile
from pathlib import Path

from PIL import Image

ROOT = Path(__file__).resolve().parents[1]
BRANDING = ROOT / "branding"
SOURCE_DIR = BRANDING / "tsubasa-icon"
APP_ASSETS = ROOT / "src" / "TsubasaDesk.App" / "Assets"
ICON_SIZES = (16, 32, 64, 128, 256)
ICON_VARIANTS = ("light", "dark")


def source_image(name: str, expected_size: int) -> Image.Image:
    """Load one supplied frame and reject missing or unexpectedly sized input."""
    path = SOURCE_DIR / name
    if not path.is_file():
        raise SystemExit(f"Missing supplied icon source: {path}")
    with Image.open(path) as image:
        if image.size != (expected_size, expected_size):
            raise SystemExit(
                f"{path.name} must be {expected_size} x {expected_size}, got {image.size[0]} x {image.size[1]}"
            )
        return image.convert("RGBA")


def build_ico(variant: str, destination: Path) -> None:
    """Package the supplied per-size PNGs as a real multi-resolution ICO."""
    frames = [
        source_image(f"tsubasa-icon-{variant}-{size}.png", size)
        for size in ICON_SIZES
    ]
    frames[-1].save(
        destination,
        format="ICO",
        sizes=[(size, size) for size in ICON_SIZES],
        append_images=frames[:-1],
    )

    with Image.open(destination) as checked:
        sizes = sorted(checked.ico.sizes())
        if sizes != [(size, size) for size in ICON_SIZES]:
            raise SystemExit(f"{destination.name} has unexpected frames: {sizes}")
        for size, expected in zip(ICON_SIZES, frames):
            actual = checked.ico.getimage((size, size)).convert("RGBA")
            if actual.tobytes() != expected.tobytes():
                raise SystemExit(f"{destination.name} frame {size} changed while packaging")


def main() -> None:
    if not SOURCE_DIR.is_dir():
        raise SystemExit(f"Missing supplied icon folder: {SOURCE_DIR}")

    BRANDING.mkdir(exist_ok=True)
    APP_ASSETS.mkdir(parents=True, exist_ok=True)

    # Branding output: the light icon matches the supplied tsubasa-icon.ico and
    # is also the fixed EXE/shortcut icon. The dark ICO keeps the same artwork
    # readable on the app's dark window surfaces.
    for variant in ICON_VARIANTS:
        light = BRANDING / ("logo.ico" if variant == "light" else "logo-dark.ico")
        build_ico(variant, light)
    copyfile(SOURCE_DIR / "tsubasa-icon-light-1024.png", BRANDING / "logo.png")

    # App resources: light is the default/EXE icon; dark follows the active
    # theme for the window and is also used for the tray icon.
    copyfile(BRANDING / "logo.ico", APP_ASSETS / "logo.ico")
    copyfile(BRANDING / "logo-dark.ico", APP_ASSETS / "logo-dark.ico")

    # Transparent glyphs for the import/edit dialog headers. Light surfaces use
    # the black line art and dark surfaces use the white line art.
    copyfile(SOURCE_DIR / "tsubasa-icon-transparent-black-256.png", APP_ASSETS / "brand-mark-black.png")
    copyfile(SOURCE_DIR / "tsubasa-icon-transparent-white-256.png", APP_ASSETS / "brand-mark-white.png")

    for path in (
        BRANDING / "logo.png",
        BRANDING / "logo.ico",
        BRANDING / "logo-dark.ico",
        APP_ASSETS / "logo.ico",
        APP_ASSETS / "logo-dark.ico",
        APP_ASSETS / "brand-mark-black.png",
        APP_ASSETS / "brand-mark-white.png",
    ):
        print(f"{path.relative_to(ROOT)}  {path.stat().st_size:,} bytes")


if __name__ == "__main__":
    main()
