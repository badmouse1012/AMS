# -*- coding: utf-8 -*-
"""生成 Shell 一定能读的 ICO：
- 只用 BMP(DIB) 帧（16/24/32/48/64/128），完全不含 PNG 帧
- AND mask 按 alpha 逐像素生成（不是全 0）
这是最传统的 ICO 结构，Windows Shell 只认这个。
"""
import struct
from PIL import Image

SRC = r"C:\DSH\AMS\brand\ams-256.png"
OUT = r"C:\DSH\AMS\dist\avatar.ico"
SIZES = [16, 24, 32, 48, 64, 128]


def and_mask(img):
    w, h = img.size
    row_bytes = ((w + 31) // 32) * 4
    mask = bytearray(row_bytes * h)
    px = img.load()
    for y in range(h):
        src_y = h - 1 - y          # BMP 自下而上
        base = y * row_bytes
        for x in range(w):
            if px[x, src_y][3] < 128:
                mask[base + (x >> 3)] |= (0x80 >> (x & 7))
    return bytes(mask)


def dib_frame(img):
    w, h = img.size
    header = struct.pack(
        "<IiiHHIIiiII",
        40, w, h * 2, 1, 32,
        0,                      # BI_RGB
        w * h * 4,              # biSizeImage
        0, 0, 0, 0,
    )
    px = img.tobytes("raw", "BGRA")
    rows = [px[y * w * 4:(y + 1) * w * 4] for y in range(h)]
    xor = b"".join(reversed(rows))
    return header + xor + and_mask(img)


src = Image.open(SRC).convert("RGBA")

frames = []
for s in SIZES:
    frames.append((s, dib_frame(src.resize((s, s), Image.LANCZOS))))

header = struct.pack("<HHH", 0, 1, len(frames))
offset = 6 + 16 * len(frames)
entries = b""
blobs = b""
for size, data in frames:
    entries += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(data), offset)
    blobs += data
    offset += len(data)

with open(OUT, "wb") as f:
    f.write(header + entries + blobs)

print(f"{OUT}: {offset} bytes, {len(frames)} BMP frames, no PNG")
