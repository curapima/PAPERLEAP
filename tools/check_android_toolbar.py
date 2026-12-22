"""Check a static reader page before, during and after a toolbar toggle.

Pass three PNG screenshots from the same orientation. Requires Pillow.
Use the detailed illustration on page 4 of the sample book, with no system UI.
"""
import sys

from PIL import Image, ImageChops


def check(shown, hidden, restored):
    if shown.size != hidden.size or shown.size != restored.size:
        raise SystemExit("The viewport size changed")
    width, height = shown.size
    # The middle third stays clear of both bars in portrait and landscape.
    center = (0, height // 3, width, 2 * height // 3)
    if shown.crop(center).getcolors(1) is not None:
        raise SystemExit("Use a page with detail in the center")
    diff = ImageChops.difference(shown, hidden)
    if not diff.crop((0, 0, width, height // 3)).getbbox() or not diff.crop(
            (0, 2 * height // 3, width, height)).getbbox():
        raise SystemExit("Both toolbars must change visibility")
    changes = diff.crop(center)
    if changes.getbbox():
        changed = sum(pixel != (0, 0, 0) for pixel in changes.getdata())
        raise SystemExit(f"{changed} pixels changed in the unobstructed region")
    if ImageChops.difference(shown, restored).getbbox():
        raise SystemExit("The restored screen differs from the initial screen")
    print(f"{width}x{height} OK, both bars toggled, page unchanged")


if __name__ == "__main__":
    if len(sys.argv) != 4:
        raise SystemExit("Usage: check_android_toolbar.py shown.png hidden.png restored.png")
    check(*(Image.open(path).convert("RGB") for path in sys.argv[1:]))
