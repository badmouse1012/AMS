from PIL import Image, ImageDraw, ImageFilter
import numpy as np

S = 1024
yy, xx = np.mgrid[0:S, 0:S].astype(np.float32) / (S - 1)

t = np.clip(xx * 0.30 + yy * 0.72, 0, 1)
c1 = np.array([122, 182, 226], np.float32)
c2 = np.array([20, 48, 74], np.float32)
rgb = c1 * (1 - t[..., None]) + c2 * t[..., None]

d = np.sqrt((xx - 0.30) ** 2 + (yy - 0.20) ** 2)
hl = np.clip(1 - d * 2.1, 0, 1) ** 2
rgb = rgb + hl[..., None] * 46
rgb = np.clip(rgb, 0, 255).astype(np.uint8)

img = Image.fromarray(rgb, "RGB").convert("RGBA")

mask = Image.new("L", (S, S), 0)
md = ImageDraw.Draw(mask)
md.rounded_rectangle([26, 26, S - 26, S - 26], radius=232, fill=255)
img.putalpha(mask)

# inner glass rim
rim = Image.new("RGBA", (S, S), (0, 0, 0, 0))
rd = ImageDraw.Draw(rim)
rd.rounded_rectangle([26, 26, S - 26, S - 26], radius=232, outline=(255, 255, 255, 90), width=6)
img = Image.alpha_composite(img, rim)

# play glyph with soft shadow
tri = Image.new("RGBA", (S, S), (0, 0, 0, 0))
td = ImageDraw.Draw(tri)
poly = [(404, 306), (404, 718), (742, 512)]
td.polygon(poly, fill=(255, 255, 255, 255))

shadow = Image.new("RGBA", (S, S), (0, 0, 0, 0))
sd = ImageDraw.Draw(shadow)
sd.polygon([(p[0] + 8, p[1] + 14) for p in poly], fill=(4, 18, 34, 110))
shadow = shadow.filter(ImageFilter.GaussianBlur(18))

img = Image.alpha_composite(img, shadow)
img = Image.alpha_composite(img, tri)

img256 = img.resize((256, 256), Image.LANCZOS)
img256.save(r"C:\DSH\AMS\ams.ico", sizes=[(256, 256), (128, 128), (64, 64), (48, 48), (32, 32), (16, 16)])
img256.save(r"C:\DSH\AMS\icon-256.png")
print("icon ok")
