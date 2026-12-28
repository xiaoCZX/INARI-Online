#!/usr/bin/env python3
"""Bake a bitmap glyph atlas (PNG + TSV) from assets/fonts/zpix.ttf for the pixel IMGUI renderer.

Zpix is designed for 12px rendering. Glyphs are rendered at 12px into 16x16 cells, thresholded to
1-bit alpha (crisp pixels), and packed into a power-of-two atlas. The TSV maps codepoint -> advance/col/row.

Glyph set: ASCII + GB2312 + every non-ASCII character that appears in src/InariOnline.Mod/*.cs + extras.
Run: python tools/bake_zpix_atlas.py
"""
import glob
import math
import os
import sys
from PIL import Image, ImageDraw, ImageFont

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
FONT = os.path.join(ROOT, "assets", "fonts", "zpix.ttf")
OUT_PNG = os.path.join(ROOT, "assets", "fonts", "zpix-atlas.png")
OUT_TSV = os.path.join(ROOT, "assets", "fonts", "zpix-atlas.tsv")
CELL = 16
COLS = 128
EXTRA = "，。！？：；、“”‘’（）【】《》〈〉「」『』…—·～×÷→←↑↓▲▼◆◇■□★☆※≥≤≠±℃°"


def collect_chars():
    chars = set()
    for c in range(0x20, 0x7F):
        chars.add(chr(c))
    # GB2312 双字节区（符号 + 汉字），用 Python 自带的 gb2312 编解码筛选有效字符
    for hi in range(0xA1, 0xF8):
        for lo in range(0xA1, 0xFF):
            try:
                s = bytes([hi, lo]).decode("gb2312")
            except UnicodeDecodeError:
                continue
            if len(s) == 1:
                chars.add(s)
    for p in glob.glob(os.path.join(ROOT, "src", "InariOnline.Mod", "*.cs")):
        with open(p, encoding="utf-8") as f:
            for ch in f.read():
                if ord(ch) > 0x7F:
                    chars.add(ch)
    for ch in EXTRA:
        chars.add(ch)
    chars.discard("\ufeff")
    chars.discard("\n")
    chars.discard("\r")
    chars.discard("\t")
    return sorted(chars, key=ord)


def main():
    if not os.path.exists(FONT):
        sys.exit("missing font: " + FONT)
    chars = collect_chars()
    font = ImageFont.truetype(FONT, 12)
    rows = math.ceil(len(chars) / COLS)
    width = COLS * CELL
    height = 1
    while height < rows * CELL:
        height *= 2
    atlas = Image.new("RGBA", (width, height), (255, 255, 255, 0))
    entries = []
    for i, ch in enumerate(chars):
        col = i % COLS
        row = i // COLS
        cell = Image.new("L", (CELL, CELL), 0)
        d = ImageDraw.Draw(cell)
        d.text((0, 0), ch, font=font, fill=255)
        # 1-bit 阈值，保证像素锐利
        px = cell.load()
        for y in range(CELL):
            for x in range(CELL):
                px[x, y] = 255 if px[x, y] >= 96 else 0
        advance = max(1, int(round(font.getlength(ch))))
        # 若字形像素超出 advance（极少见），扩展到字形右边界，避免裁剪
        bbox = cell.getbbox()
        if bbox:
            advance = max(advance, bbox[2])
        advance = min(advance, CELL)
        rgba = Image.new("RGBA", (CELL, CELL), (255, 255, 255, 0))
        rgba.putalpha(cell)
        atlas.paste(rgba, (col * CELL, row * CELL))
        entries.append((ord(ch), advance, col, row))
    atlas.save(OUT_PNG)
    with open(OUT_TSV, "w", encoding="utf-8", newline="\n") as f:
        f.write("# zpix bitmap atlas v1 cell=%d cols=%d count=%d\n" % (CELL, COLS, len(entries)))
        for cp, adv, col, row in entries:
            f.write("%d\t%d\t%d\t%d\n" % (cp, adv, col, row))
    print("glyphs=%d atlas=%dx%d rows=%d" % (len(entries), width, height, rows))


if __name__ == "__main__":
    main()
