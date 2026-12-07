"""Regenerates assets/icon.ico (the tray/app icon) from tray_icon.svg.

Pipeline: render tray_icon.svg at 1024 px in headless Chrome -> downscale per size.
Frames <= 64 px also get luminance-only unsharp, saturation x1.25 and contrast x1.15
so the highlights survive at small sizes.

Needs: Pillow, numpy, Chrome (override path with CHROME env var).
Usage: python make_tray_ico.py
"""
import io, os, struct, subprocess, tempfile
import numpy as np
from PIL import Image, ImageEnhance, ImageFilter

HERE = os.path.dirname(os.path.abspath(__file__))
SVG = os.path.join(HERE, 'tray_icon.svg')
OUT = os.path.join(HERE, '..', 'assets', 'icon.ico')
CHROME = os.environ.get('CHROME', r'C:\Program Files\Google\Chrome\Application\chrome.exe')
SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]

def url(p): return 'file:///' + p.replace(os.sep, '/')

def render(svg_text, d, name):
    """Render SVG text to a 1024 px transparent RGBA image with headless Chrome."""
    svg, html, png = (os.path.join(d, name + ext) for ext in ('.svg', '.html', '.png'))
    with open(svg, 'w', encoding='utf8') as f: f.write(svg_text)
    with open(html, 'w') as f:
        f.write(f'<html><body style="margin:0;background:transparent"><img src="{url(svg)}" width="1024" height="1024" style="display:block"></body></html>')
    subprocess.run([CHROME, '--headless', '--disable-gpu', '--default-background-color=00000000', '--hide-scrollbars',
                    '--window-size=1024,1024', f'--screenshot={png}', url(html)], check=True, capture_output=True)
    return Image.open(png).convert('RGBA')

with tempfile.TemporaryDirectory() as d:
    source = open(SVG, encoding='utf8').read()
    big = render(source, d, 'full')

def frame(k):
    f = big.resize((k, k), Image.LANCZOS)
    if k <= 64:
        a, r = f.getchannel('A'), f.convert('RGB')
        lo = r.convert('L')
        hi = lo.filter(ImageFilter.UnsharpMask(radius=max(0.6, k / 40), percent=110 if k <= 32 else 70, threshold=0))
        dl = np.array(hi).astype(int) - np.array(lo).astype(int)
        r = Image.fromarray(np.clip(np.array(r).astype(int) + dl[..., None], 0, 255).astype('uint8'))
        r = ImageEnhance.Contrast(ImageEnhance.Color(r).enhance(1.25)).enhance(1.15)
        f = Image.merge('RGBA', (*r.split(), a))
    return f

frames = []
for k in SIZES:
    b = io.BytesIO(); frame(k).save(b, 'PNG'); frames.append(b.getvalue())
out = struct.pack('<HHH', 0, 1, len(SIZES)); off = 6 + 16 * len(SIZES)
for k, fr in zip(SIZES, frames):
    out += struct.pack('<BBBBHHII', k % 256, k % 256, 0, 0, 1, 32, len(fr), off); off += len(fr)
open(OUT, 'wb').write(out + b''.join(frames))
print('wrote', os.path.normpath(OUT))
