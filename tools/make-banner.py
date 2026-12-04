"""Builds assets/banner.gif, the animated README banner, from assets/logo.png.

Needs Python 3 with Pillow (pip install pillow), and the Segoe UI fonts (Windows).
Run:  python tools/make-banner.py

The logo is used as it is (only scaled). A noisy wave flows in from the left and
settles before the logo; a still line leaves on the right. Every wave component
advances a whole number of cycles over the loop, so the last frame flows into the first.
"""
import math
import os
import random

from PIL import Image, ImageChops, ImageDraw, ImageFont, ImageStat

ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..")
LOGO = os.path.join(ROOT, "assets", "logo.png")
OUT = os.path.join(ROOT, "assets", "banner.gif")
FONTS = os.path.join(os.environ.get("WINDIR", r"C:\Windows"), "Fonts")

W, H = 1200, 300
FRAMES, FRAME_MS = 36, 60
SS = 3  # the wave is drawn this many times larger, then scaled down, for smooth edges

# The Stillvoice theme (src/Program.cs)
BG, PANEL, TEXT, MUTED, ACCENT = (0x0B, 0x12, 0x20), (0x1A, 0x27, 0x40), (0xE6, 0xED, 0xF5), (0x8F, 0xA3, 0xBA), (0x4F, 0xD1, 0xC5)

TITLE = "Stillvoice"
TAGLINE = "Real-time AI noise suppression for your microphone"
ICON, GAP, LINE_W, CY = 168, 40, 6, H // 2

title_font = ImageFont.truetype(os.path.join(FONTS, "seguisb.ttf"), 86)
tag_font = ImageFont.truetype(os.path.join(FONTS, "segoeui.ttf"), 25)


def background():
    """Flat ink blue with a soft lighter glow, dithered once so it has no bands and no flicker."""
    rnd = random.Random(1)
    px = bytearray()
    for y in range(H):
        gy = ((y - CY) / 190) ** 2
        for x in range(W):
            glow = math.exp(-(((x - W / 2) / 520) ** 2 + gy)) * 0.62
            noise = (rnd.random() - rnd.random()) * 0.75
            px.extend(max(0, min(255, round(b + glow * (p - b) + noise))) for b, p in zip(BG, PANEL))
    return Image.frombytes("RGB", (W, H), bytes(px))


def ramp(x0, x1):
    """An alpha mask: 0 at x0, 255 at x1 and beyond (x0 > x1 fades the other way)."""
    ts = [max(0.0, min(1.0, (x - x0) / (x1 - x0))) for x in range(W)]
    row = Image.frombytes("L", (W, 1), bytes(int(t * t * (3 - 2 * t) * 255) for t in ts))
    return row.resize((W, H), Image.NEAREST)


def stroke(points):
    """An anti-aliased round line through points, as an L mask."""
    big = Image.new("L", (W * SS, H * SS), 0)
    d = ImageDraw.Draw(big)
    pts = [(px * SS, py * SS) for px, py in points]
    d.line(pts, fill=255, width=LINE_W * SS, joint="curve")
    r = LINE_W * SS / 2
    for px, py in (pts[0], pts[-1]):
        d.ellipse((px - r, py - r, px + r, py + r), fill=255)
    return big.resize((W, H), Image.LANCZOS)


# Layout: logo, title and tagline as one centred group.
tb = title_font.getbbox(TITLE)
gb = tag_font.getbbox(TAGLINE)
text_w = max(tb[2], gb[2])
icon_x = (W - (ICON + GAP + text_w)) // 2
text_x = icon_x + ICON + GAP
wave_end = icon_x - 22          # the wave has settled here
still_start = text_x + text_w + 30

base = background()
logo = Image.open(LOGO).convert("RGBA").resize((ICON, ICON), Image.LANCZOS)
base.paste(logo, (icon_x, CY - ICON // 2), logo)
d = ImageDraw.Draw(base)
d.text((text_x - tb[0], CY - 78 - tb[1] + 10), TITLE, font=title_font, fill=TEXT)
d.text((text_x + 3, CY + 38), TAGLINE, font=tag_font, fill=MUTED)
# The still line on the right, fading out towards the edge.
still = ImageChops.multiply(stroke([(still_start, CY), (W + 20, CY)]), ramp(W - 10, still_start + 40))
base.paste(Image.new("RGB", (W, H), TEXT), (0, 0), still)

# (amplitude px, wavelength px, whole cycles per loop, phase)
PARTS = [(26, 170, 1, 0.0), (13, 80, 2, 1.3), (8, 47, 3, 2.1), (4, 29, 4, 0.4)]
wave_fade = ramp(0, 60)


def wave(frame, gain, shift):
    pts = []
    for x in range(-10, wave_end + 1, 2):
        u = max(0.0, (wave_end - x) / 140)          # 0 at the logo, grows to the left
        env = min(1.0, u) ** 2 * (3 - 2 * min(1.0, u))
        y = sum(a * math.sin(2 * math.pi * (x / wl - n * frame / FRAMES) + ph + shift) for a, wl, n, ph in PARTS)
        pts.append((x, CY + gain * env * y))
    return ImageChops.multiply(stroke(pts), wave_fade)


frames = []
for f in range(FRAMES):
    im = base.copy()
    faint = wave(f, 1.25, 2.4).point(lambda v: v * 0.28)   # a dimmer echo behind the main wave
    im.paste(Image.new("RGB", (W, H), ACCENT), (0, 0), faint)
    im.paste(Image.new("RGB", (W, H), ACCENT), (0, 0), wave(f, 1.0, 0.0))
    frames.append(im)

# One palette for every frame, no per-frame dithering: static pixels stay identical between frames.
palette = frames[0].quantize(256, method=Image.Quantize.MEDIANCUT, dither=Image.Dither.NONE)
out = [fr.quantize(palette=palette, dither=Image.Dither.NONE) for fr in frames]
out[0].save(OUT, save_all=True, append_images=out[1:], duration=FRAME_MS, loop=0, optimize=False, disposal=1)

# Self-check: the file has every frame, loops forever, and the seam is no rougher than any other step.
with Image.open(OUT) as g:
    assert g.n_frames == FRAMES and g.info.get("loop") == 0 and g.size == (W, H), (g.n_frames, g.info, g.size)


def step(a, b):
    return sum(ImageStat.Stat(ImageChops.difference(a, b)).mean) / 3


steps = [step(frames[i], frames[i + 1]) for i in range(FRAMES - 1)]
seam = step(frames[-1], frames[0])
assert seam <= max(steps) * 1.25, (seam, max(steps))
print("wrote %s: %dx%d, %d frames, %d ms each, %d bytes, seam diff %.3f (steps %.3f to %.3f)"
      % (os.path.normpath(OUT), W, H, FRAMES, FRAME_MS, os.path.getsize(OUT), seam, min(steps), max(steps)))
