from PIL import Image, ImageFilter
import numpy as np, os, glob

src = r'C:\DSH\AMS\app\splashframes'
out = r'C:\DSH\AMS\app\splashrgb'
os.makedirs(out, exist_ok=True)
KEY = (255, 0, 255)

files = sorted(glob.glob(os.path.join(src, '*.png')))
for i, f in enumerate(files):
    im = Image.open(f).convert('RGBA')
    alpha = im.getchannel('A')
    # erode 1px so the soft halo never turns into a magenta fringe,
    # then hard-threshold: pixels are either fully drawn or keyed out
    hard = alpha.filter(ImageFilter.MinFilter(3)).point(lambda v: 255 if v > 88 else 0)
    a = np.array(hard) > 0
    rgb = np.array(im.convert('RGB'))
    rgb[~a] = KEY
    # drop near-black residue from the digital-rain effect
    dark = rgb.max(axis=2) < 40
    rgb[dark] = KEY
    Image.fromarray(rgb, 'RGB').save(os.path.join(out, 'f%03d.png' % (i + 1)), optimize=True)

print('processed', len(files))
