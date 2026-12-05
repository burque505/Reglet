#!/usr/bin/env python3
"""Writes the BMP, GIF and TIFF fixtures of ImageConversionChecks (ADR-0053 phase 3).

Each fixture NAME.EXT comes with NAME.rgba: the pixels as the reference decoders (Pillow, libtiff) see them, RGBA,
4 bytes a pixel, rows from the top. Needs Pillow; tiffcp (libtiff) for predictor and tiles; sips (macOS) for Apple's
encoders. Run from the repository root:  python3 tools/generate-image-fixtures.py
"""
import os
import struct
import subprocess
import tempfile

from PIL import Image, ImageOps

OUT = os.path.join("tests", "Reglet.CompatibilityTests", "fixtures", "images")
W, H = 13, 7


def base(alpha=True):
    image = Image.new("RGBA", (W, H))
    for y in range(H):
        for x in range(W):
            image.putpixel((x, y), (x * 19 % 256, y * 37 % 256, (x * y * 11) % 256, 255 if not alpha else (x * 20 + 15) % 256))
    return image


def save_expected(name, path):
    with Image.open(path) as image:
        image.seek(0)
        data = image.convert("RGBA").tobytes()
    with open(os.path.join(OUT, name + ".rgba"), "wb") as f:
        f.write(data)


def pillow(name, image, fmt, **options):
    path = os.path.join(OUT, name)
    image.save(path, fmt, **options)
    save_expected(os.path.splitext(name)[0], path)


def tiffcp(name, source, *args):
    path = os.path.join(OUT, name)
    subprocess.run(["tiffcp", *args, source, path], check=True)
    save_expected(os.path.splitext(name)[0], path)


def sips(name, source, fmt):
    path = os.path.join(OUT, name)
    subprocess.run(["sips", "-s", "format", fmt, source, "--out", path], check=True, capture_output=True)
    save_expected(os.path.splitext(name)[0], path)


def bmp(name, header_size, bits, compression, width, height, pixels, palette=b"", masks=b""):
    """A BMP written by hand (variants Pillow does not write: RLE, 16-bit, bit fields, V5 alpha)."""
    dib = struct.pack("<IiiHHIIiiII", header_size, width, height, 1, bits, compression, len(pixels), 2835, 2835,
                      len(palette) // 4 if palette else 0, 0)
    if header_size > 40:
        dib += masks.ljust(header_size - 40, b"\0")
        extra = b""
    else:
        extra = masks
    offset = 14 + len(dib) + len(extra) + len(palette)
    data = b"BM" + struct.pack("<IHHI", offset + len(pixels), 0, 0, offset) + dib + extra + palette + pixels
    with open(os.path.join(OUT, name + ".bmp"), "wb") as f:
        f.write(data)
    save_expected(name, os.path.join(OUT, name + ".bmp"))


def main():
    os.makedirs(OUT, exist_ok=True)
    rgba = base()
    rgb = base(alpha=False).convert("RGB")
    grey = rgb.convert("L")
    palette = rgb.convert("P", palette=Image.ADAPTIVE, colors=16)
    mono = grey.point(lambda v: 255 if v > 100 else 0).convert("1")

    # BMP from Pillow: 1, 4 (as 8), 8, 24, 32 bits.
    pillow("bmp-1bit.bmp", mono, "BMP")
    pillow("bmp-8bit.bmp", palette, "BMP")
    pillow("bmp-24bit.bmp", rgb, "BMP")
    pillow("bmp-32bit.bmp", rgba, "BMP")

    # BMP by hand: RLE8, RLE4, 16-bit 565 bit fields, 32-bit V5 with an alpha mask, top-down.
    pal = b"".join(struct.pack("<BBBB", b, g, r, 0) for r, g, b in [(0, 0, 0), (255, 0, 0), (0, 255, 0), (0, 0, 255)])
    # RLE8 6x2: bottom row red ×3, a delta of one pixel, black ×2; top row green blue red (absolute), black ×3.
    rle8 = bytes([3, 1, 0, 2, 1, 0, 2, 0, 0, 0, 0, 3, 2, 3, 1, 0, 3, 0, 0, 0, 0, 1])
    bmp("bmp-rle8", 40, 8, 1, 6, 2, rle8, pal)
    # RLE4 4x2: bottom row red green red green (encoded), top row blue green red (absolute), black.
    rle4 = bytes([4, 0x12, 0, 0, 0, 3, 0x32, 0x10, 1, 0x00, 0, 0, 0, 1])
    bmp("bmp-rle4", 40, 4, 2, 4, 2, rle4, pal)
    pixels565 = b""
    for y in range(2):
        row = b"".join(struct.pack("<H", (x * 15 << 11) | ((y * 40 + x * 5) << 5) | (31 - x * 10)) for x in range(3))
        pixels565 += row + b"\0" * 2
    bmp("bmp-16bit-565", 40, 16, 3, 3, 2, pixels565, masks=struct.pack("<III", 0xF800, 0x07E0, 0x001F))
    v5 = b""
    for y in range(2):
        for x in range(2):
            v5 += bytes([x * 100, y * 100, 50, 64 + x * 64 + y * 32])  # B G R A
    bmp("bmp-32bit-v5-alpha", 124, 32, 3, 2, -2, v5, masks=struct.pack("<IIII", 0x00FF0000, 0x0000FF00, 0x000000FF, 0xFF000000))

    # GIF: plain, interlaced, transparent, animated (first frame), a frame smaller than the screen.
    pillow("gif-plain.gif", palette, "GIF")
    pillow("gif-interlaced.gif", palette, "GIF", interlace=True)
    transparent = palette.copy()
    transparent.info["transparency"] = 0
    pillow("gif-transparent.gif", transparent, "GIF", transparency=0)
    frames = [palette, palette.transpose(Image.FLIP_LEFT_RIGHT)]
    pillow("gif-animated.gif", frames[0], "GIF", save_all=True, append_images=frames[1:], duration=100, loop=0)

    # TIFF: none, PackBits, LZW, Deflate; grey, palette, RGB, RGBA, 1-bit, 16-bit; LZW and Deflate with predictor;
    # tiles; big-endian; CMYK.
    pillow("tiff-rgb-none.tif", rgb, "TIFF", compression="raw")
    pillow("tiff-rgb-packbits.tif", rgb, "TIFF", compression="packbits")
    pillow("tiff-rgb-lzw.tif", rgb, "TIFF", compression="tiff_lzw")
    pillow("tiff-rgb-deflate.tif", rgb, "TIFF", compression="tiff_adobe_deflate")
    pillow("tiff-rgba-lzw.tif", rgba, "TIFF", compression="tiff_lzw")
    pillow("tiff-grey.tif", grey, "TIFF", compression="tiff_lzw")
    pillow("tiff-palette.tif", palette, "TIFF", compression="packbits")
    pillow("tiff-1bit.tif", mono, "TIFF", compression="packbits")
    # 16-bit grey: Pillow clips 16-bit values when converting, so the expectation is the high byte, written here.
    values = [v * 257 - (v % 7) * 3 if v else 0 for v in grey.tobytes()]
    grey16 = Image.frombytes("I;16", (W, H), struct.pack("<%dH" % len(values), *values))
    grey16.save(os.path.join(OUT, "tiff-grey16.tif"), "TIFF", compression="raw")
    with open(os.path.join(OUT, "tiff-grey16.rgba"), "wb") as f:
        f.write(b"".join(bytes([v >> 8, v >> 8, v >> 8, 255]) for v in values))
    pillow("tiff-cmyk.tif", rgb.convert("CMYK"), "TIFF", compression="tiff_lzw")
    with tempfile.TemporaryDirectory() as scratch:
        source = os.path.join(scratch, "rgb.tif")
        rgb.save(source, "TIFF", compression="raw")
        tiffcp("tiff-rgb-lzw-predictor.tif", source, "-c", "lzw:2")
        tiffcp("tiff-rgb-deflate-predictor.tif", source, "-c", "zip:2")
        tiffcp("tiff-rgb-tiles.tif", source, "-t", "-w", "16", "-l", "16", "-c", "lzw")
        tiffcp("tiff-rgb-bigendian.tif", source, "-B", "-c", "packbits")
        mono_source = os.path.join(scratch, "mono.tif")
        mono.save(mono_source, "TIFF", compression="raw")
        tiffcp("tiff-1bit-fillorder2.tif", mono_source, "-f", "lsb2msb", "-c", "none")
        for orientation in (3, 6, 8):
            name = f"tiff-orientation{orientation}"
            path = os.path.join(OUT, name + ".tif")
            subprocess.run(["tiffcp", "-c", "lzw", source, path], check=True)
            subprocess.run(["tiffset", "-s", "274", str(orientation), path], check=True)
            with Image.open(path) as image:
                upright = ImageOps.exif_transpose(image).convert("RGBA").tobytes()
            with open(os.path.join(OUT, name + ".rgba"), "wb") as f:
                f.write(upright)
        png = os.path.join(scratch, "rgba.png")
        rgba.save(png)
        sips("sips-tiff.tiff", png, "tiff")
        sips("sips-bmp.bmp", png, "bmp")
        sips("sips-gif.gif", png, "gif")


if __name__ == "__main__":
    main()
