# -*- coding: utf-8 -*-
"""生成粉色爱心图标（与界面 LOGO 一致）"""
import math
from PIL import Image, ImageDraw, ImageFilter

S = 512
SS = 4  # 超采样倍数
W = S * SS


def heart_outline(steps=720):
    """标准心形参数方程，归一化到 [-1, 1]"""
    pts = []
    for i in range(steps):
        t = 2 * math.pi * i / steps
        x = 16 * math.sin(t) ** 3
        y = 13 * math.cos(t) - 5 * math.cos(2 * t) - 2 * math.cos(3 * t) - math.cos(4 * t)
        pts.append((x / 17.0, y / 17.0))   # 归一化
    return pts


def build():
    # ---- 背景：粉色斜向渐变 + 圆角 ----
    grad = Image.new("RGB", (W, W))
    gd = ImageDraw.Draw(grad)
    c1 = (255, 205, 226)   # 浅粉
    c2 = (255, 126, 176)   # 中粉
    c3 = (255, 82, 141)    # 深粉
    for y in range(W):
        for_t = y / W
        for x in range(0, W, 2):
            t = (x / W) * 0.55 + for_t * 0.45
            if t < 0.55:
                k = t / 0.55
                col = tuple(int(c1[i] + (c2[i] - c1[i]) * k) for i in range(3))
            else:
                k = (t - 0.55) / 0.45
                col = tuple(int(c2[i] + (c3[i] - c2[i]) * k) for i in range(3))
            gd.line([(x, y), (x + 1, y)], fill=col)

    radius = int(W * 0.235)
    mask = Image.new("L", (W, W), 0)
    ImageDraw.Draw(mask).rounded_rectangle([0, 0, W - 1, W - 1], radius=radius, fill=255)

    img = Image.new("RGBA", (W, W), (0, 0, 0, 0))
    img.paste(grad, (0, 0), mask)

    # ---- 顶部高光 ----
    gloss = Image.new("RGBA", (W, W), (0, 0, 0, 0))
    gdr = ImageDraw.Draw(gloss)
    gdr.ellipse([-W * 0.25, -W * 0.75, W * 1.25, W * 0.42], fill=(255, 255, 255, 74))
    gloss.putalpha(Image.composite(gloss.split()[3], Image.new("L", (W, W), 0), mask))
    img = Image.alpha_composite(img, gloss)

    # ---- 白色爱心 ----
    pts = heart_outline()
    scale = W * 0.30
    cx, cy = W / 2, W * 0.505
    poly = [(cx + px * scale, cy - py * scale) for px, py in pts]

    heart = Image.new("RGBA", (W, W), (0, 0, 0, 0))
    hd = ImageDraw.Draw(heart)

    # 轻微投影
    shadow = Image.new("RGBA", (W, W), (0, 0, 0, 0))
    sd = ImageDraw.Draw(shadow)
    sd.polygon([(x, y + W * 0.012) for x, y in poly], fill=(176, 28, 82, 70))
    shadow = shadow.filter(ImageFilter.GaussianBlur(W * 0.012))
    img = Image.alpha_composite(img, shadow)

    hd.polygon(poly, fill=(255, 255, 255, 255))
    img = Image.alpha_composite(img, heart)

    # ---- 降采样 ----
    return img.resize((S, S), Image.LANCZOS)


if __name__ == "__main__":
    icon = build()
    icon.save(r"C:\DSH\AMS\brand\heart-512.png")
    icon.save(
        r"C:\DSH\AMS\ams.ico",
        sizes=[(256, 256), (128, 128), (64, 64), (48, 48), (32, 32), (16, 16)],
    )
    print("heart icon written")
