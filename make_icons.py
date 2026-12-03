# -*- coding: utf-8 -*-
"""生成 ICO：<=128 用 BMP(DIB) 帧，256 用 PNG。
Windows Shell 对小尺寸的 PNG 帧支持不稳定（会显示白板），
BMP 帧是传统格式，兼容性最好。"""

import struct
import io
from PIL import Image

SIZES_BMP = [16, 24, 32, 48, 64, 128]
SIZES_PNG = [256]


def dib_frame(img):
    """ICO 内嵌的 BMP：BITMAPINFOHEADER + BGRA（自下而上）+ AND 掩码"""
    w, h = img.size
    header = struct.pack(
        "<IiiHHIIiiII",
        40,      # biSize
        w, h * 2,  # 宽，高 ×2（XOR + AND 两张图）
        1, 32,   # planes, bpp
        0,       # compression = BI_RGB
        0,       # sizeImage
        0, 0, 0, 0,
    )
    px = img.tobytes("raw", "BGRA")
    rows = [px[y * w * 4:(y + 1) * w * 4] for y in range(h)]
    xor = b"".join(reversed(rows))
    # AND 掩码：全 0 表示完全不透明（alpha 通道自己管）
    mask_row = ((w + 31) // 32) * 4
    and_mask = b"\x00" * (mask_row * h)
    return header + xor + and_mask


def png_frame(img):
    buf = io.BytesIO()
    img.save(buf, format="PNG", optimize=True)
    return buf.getvalue()


def build_ico(src_path, out_path):
    src = Image.open(src_path).convert("RGBA")

    frames = []
    for s in SIZES_BMP:
        frames.append((s, dib_frame(src.resize((s, s), Image.LANCZOS))))
    for s in SIZES_PNG:
        frames.append((s, png_frame(src.resize((s, s), Image.LANCZOS))))

    header = struct.pack("<HHH", 0, 1, len(frames))
    offset = 6 + 16 * len(frames)
    entries = b""
    blobs = b""
    for size, data in frames:
        entries += struct.pack(
            "<BBBBHHII",
            size % 256, size % 256, 0, 0, 1, 32, len(data), offset
        )
        blobs += data
        offset += len(data)

    with open(out_path, "wb") as f:
        f.write(header + entries + blobs)

    print(f"{out_path}: {offset} bytes, {len(frames)} frames")


if __name__ == "__main__":
    # 爱心：从 512 生成
    heart = Image.open(r"C:\DSH\AMS\brand\heart-512.png")
    heart.save(r"C:\DSH\AMS\_heart_tmp.png")
    build_ico(r"C:\DSH\AMS\_heart_tmp.png", r"C:\DSH\AMS\ams.ico")

    # 头像：从 256 生成
    build_ico(r"C:\DSH\AMS\brand\ams-256.png", r"C:\DSH\AMS\dist\avatar.ico")
