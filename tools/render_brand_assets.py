"""Generates the packaged app assets (tray/taskbar .ico, MSIX tiles, store and splash images).

By default the app icon comes from the master artwork at ``assets/branding/bthaven-app-icon.png``
when that file exists; without it the original procedural mark is drawn. The master may have a
plain white background around the rounded tile (as image generators usually export it): the
corners are made transparent here.

    python tools/render_brand_assets.py                    # master artwork if present
    python tools/render_brand_assets.py --procedural       # always the drawn mark
    python tools/render_brand_assets.py --icon some.png    # another source image
    python tools/render_brand_assets.py --out some/folder  # write somewhere else
"""
from __future__ import annotations

import argparse
from pathlib import Path
from PIL import Image, ImageChops, ImageDraw, ImageFilter, ImageFont

REPO = Path(__file__).resolve().parents[1]
ROOT = REPO / "src" / "BTHaven.App" / "Assets"
MASTER_ICON = REPO / "assets" / "branding" / "bthaven-app-icon.png"
SCALE = 4
NAVY = (11, 32, 54, 255)
BLUE = (30, 141, 255, 255)
CYAN = (118, 231, 255, 255)
WHITE = (248, 253, 255, 255)


def load_font(size: int, semibold: bool = False):
    candidates = [
        Path(r"C:\Windows\Fonts\segoeuisb.ttf") if semibold else Path(r"C:\Windows\Fonts\segoeui.ttf"),
        Path(r"C:\Windows\Fonts\segoeui.ttf"),
    ]
    for candidate in candidates:
        if candidate.exists():
            return ImageFont.truetype(str(candidate), size)
    return ImageFont.load_default()


# Master artwork, loaded once by main(); None means "draw the procedural mark".
SOURCE_ICON: Image.Image | None = None


def load_source_icon(path: Path) -> Image.Image:
    """Returns the artwork as a square RGBA image with transparent corners."""
    image = Image.open(path).convert("RGBA")
    if image.getchannel("A").getextrema()[0] == 255:
        # Opaque export: the background is the near-white area connected to the image borders.
        probe = image.convert("RGB")
        marker = (255, 0, 255)
        width, height = probe.size
        for corner in ((0, 0), (width - 1, 0), (0, height - 1), (width - 1, height - 1)):
            ImageDraw.floodfill(probe, corner, marker, thresh=48)
        background = probe.getchannel("R").point(lambda v: 255 if v == 255 else 0)
        background = ImageChops.multiply(background, probe.getchannel("G").point(lambda v: 255 if v == 0 else 0))
        # Erode the kept area by one pixel to drop the light anti-aliasing fringe, then soften.
        keep = ImageChops.invert(background).filter(ImageFilter.MinFilter(3)).filter(ImageFilter.GaussianBlur(0.8))
        image.putalpha(keep)

    bbox = image.getchannel("A").point(lambda v: 255 if v > 8 else 0).getbbox()
    if bbox is None:
        raise SystemExit(f"{path} has no visible artwork")
    image = image.crop(bbox)
    side = max(image.size)
    square = Image.new("RGBA", (side, side), (0, 0, 0, 0))
    square.alpha_composite(image, ((side - image.width) // 2, (side - image.height) // 2))
    return square


def mark(size: int) -> Image.Image:
    if SOURCE_ICON is not None:
        return SOURCE_ICON.resize((size, size), Image.Resampling.LANCZOS)
    return drawn_mark(size)


def drawn_mark(size: int) -> Image.Image:
    high = size * SCALE
    image = Image.new("RGBA", (high, high), (0, 0, 0, 0))
    draw = ImageDraw.Draw(image)
    radius = int(high * 0.23)
    draw.rounded_rectangle((0, 0, high - 1, high - 1), radius=radius, fill=NAVY)

    center = high / 2
    outer = int(high * 0.34)
    inner = int(high * 0.27)
    draw.ellipse((center - outer, center - outer, center + outer, center + outer), outline=(118, 231, 255, 38), width=max(2, int(high * 0.035)))
    draw.ellipse((center - inner, center - inner, center + inner, center + inner), outline=(118, 231, 255, 60), width=max(1, int(high * 0.008)))

    line_width = max(3, int(high * 0.05))
    x = center
    top = int(high * 0.21)
    bottom = int(high * 0.79)
    right = int(high * 0.70)
    left = int(high * 0.30)
    mid = int(high * 0.50)
    points = [
        (x, top), (right, int(high * 0.39)), (x, mid),
        (right, int(high * 0.61)), (x, bottom),
    ]
    draw.line([(x, top), (x, bottom)], fill=CYAN, width=line_width, joint="curve")
    draw.line([points[0], points[1], points[2], points[3], points[4]], fill=BLUE, width=line_width, joint="curve")
    draw.line([(x, mid), (left, int(high * 0.34))], fill=CYAN, width=line_width, joint="curve")
    draw.line([(x, mid), (left, int(high * 0.66))], fill=CYAN, width=line_width, joint="curve")

    node_radius = max(3, int(high * 0.035))
    for px, py, color in [
        (x, top, WHITE), (right, int(high * 0.39), WHITE),
        (right, int(high * 0.61), WHITE), (x, bottom, WHITE),
        (left, int(high * 0.34), (166, 243, 255, 255)),
        (left, int(high * 0.66), (166, 243, 255, 255)),
    ]:
        draw.ellipse((px - node_radius, py - node_radius, px + node_radius, py + node_radius), fill=color)

    return image.resize((size, size), Image.Resampling.LANCZOS)


def save_icon(name: str, size: int):
    image = mark(size)
    image.save(ROOT / name)


def save_wide():
    width, height = 620, 300
    image = Image.new("RGBA", (width, height), (0, 0, 0, 0))
    draw = ImageDraw.Draw(image)
    draw.rounded_rectangle((0, 0, width - 1, height - 1), radius=34, fill=NAVY)
    icon = mark(220)
    image.alpha_composite(icon, (34, 40))
    draw.text((290, 90), "BTHaven", font=load_font(54, True), fill=WHITE)
    draw.text((294, 155), "Bluetooth hub for Windows", font=load_font(21), fill=(166, 243, 255, 255))
    image.save(ROOT / "Wide310x150Logo.scale-200.png")


def save_splash():
    width, height = 1240, 600
    image = Image.new("RGBA", (width, height), NAVY)
    icon = mark(360)
    image.alpha_composite(icon, (108, 120))
    draw = ImageDraw.Draw(image)
    draw.text((545, 220), "BTHaven", font=load_font(82, True), fill=WHITE)
    draw.text((552, 320), "Open Bluetooth hub for Windows", font=load_font(30), fill=(166, 243, 255, 255))
    image.save(ROOT / "SplashScreen.scale-200.png")


def main() -> None:
    global ROOT, SOURCE_ICON
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--icon", type=Path, help="source image (default: assets/branding/bthaven-app-icon.png)")
    parser.add_argument("--procedural", action="store_true", help="ignore artwork and draw the original mark")
    parser.add_argument("--out", type=Path, help="output folder (default: src/BTHaven.App/Assets)")
    args = parser.parse_args()

    if args.out:
        ROOT = args.out
    source = args.icon or (MASTER_ICON if MASTER_ICON.exists() else None)
    if args.procedural:
        source = None
    SOURCE_ICON = load_source_icon(source) if source else None
    print(f"App icon: {source if source else 'procedural mark'}")

    ROOT.mkdir(parents=True, exist_ok=True)
    save_icon("Square150x150Logo.scale-200.png", 300)
    save_icon("Square44x44Logo.scale-200.png", 88)
    save_icon("Square44x44Logo.targetsize-24_altform-unplated.png", 24)
    save_icon("Square44x44Logo.targetsize-48_altform-lightunplated.png", 48)
    save_icon("LockScreenLogo.scale-200.png", 48)
    save_icon("StoreLogo.png", 50)
    mark(256).save(ROOT / "AppIcon.ico", format="ICO", sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])
    save_wide()
    save_splash()
    print(f"Generated BTHaven app assets in {ROOT}")


if __name__ == "__main__":
    main()
