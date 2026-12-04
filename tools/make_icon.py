"""python -I tools/make_icon.py
Draws release/icon.png (256x256) with code alone: a red error mark (a triangle with "!") under a teal magnifying
glass, on the house black with a faint grid. Nothing in it is a person, so it stays gender neutral."""
import os
from PIL import Image, ImageChops, ImageDraw, ImageFilter

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
K = 4  # drawn 4 times bigger, then shrunk, so the edges are smooth
N = 256 * K
BG, GRID = (0, 0, 0), (14, 24, 26)
TEAL, TEAL_DARK, RED, WHITE = (38, 214, 196), (18, 110, 102), (236, 72, 64), (240, 244, 246)

im = Image.new("RGB", (N, N), BG)
d = ImageDraw.Draw(im)
for i in range(0, N, 32 * K):
    d.line([(i, 0), (i, N)], fill=GRID, width=K)
    d.line([(0, i), (N, i)], fill=GRID, width=K)


def s(*v):
    return [x * K for x in v]


# red error mark: a warning triangle with "!", seen through the lens
cx, cy, r = 104, 100, 70
tri = [(cx, cy - 46), (cx + 46, cy + 34), (cx - 46, cy + 34)]
d.polygon([(x * K, y * K) for x, y in tri], fill=RED)
d.rounded_rectangle(s(cx - 6, cy - 22, cx + 6, cy + 12), radius=5 * K, fill=WHITE)
d.ellipse(s(cx - 7, cy + 17, cx + 7, cy + 31), fill=WHITE)

# glow around the lens (house style), then the lens ring and the handle
glow = Image.new("RGB", (N, N), (0, 0, 0))
g = ImageDraw.Draw(glow)
g.ellipse(s(cx - r - 6, cy - r - 6, cx + r + 6, cy + r + 6), outline=TEAL_DARK, width=22 * K)
g.line(s(cx + 52, cy + 52, 222, 218), fill=TEAL_DARK, width=40 * K)
glow = glow.filter(ImageFilter.GaussianBlur(10 * K))
im = ImageChops.add(im, glow)
d = ImageDraw.Draw(im)
d.ellipse(s(cx - r, cy - r, cx + r, cy + r), outline=TEAL, width=14 * K)
d.line(s(cx + 52, cy + 52, 214, 210), fill=TEAL, width=26 * K)
d.ellipse(s(214 - 13, 210 - 13, 214 + 13, 210 + 13), fill=TEAL)
# a small shine on the lens
d.arc(s(cx - r + 18, cy - r + 18, cx + r - 18, cy + r - 18), start=200, end=250, fill=WHITE, width=5 * K)

os.makedirs(os.path.join(ROOT, "release"), exist_ok=True)
out = os.path.join(ROOT, "release", "icon.png")
im.resize((256, 256), Image.LANCZOS).save(out)
print("saved", out, os.path.getsize(out), "bytes")
