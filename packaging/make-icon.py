#!/usr/bin/env python3
"""Writes src/Sparehost/Assets/Sparehost.ico from the Mac icon's 1024-pixel picture. Needs only Python itself.

    python3 packaging/make-icon.py icon-1024.png src/Sparehost/Assets/Sparehost.ico

The Mac picture has a wide empty edge with a soft shadow. Windows draws icons edge to edge, so both are cut off here.
"""
import struct
import sys
import zlib

SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]
TILE = (96, 96, 928, 928)   # where the tile is in the 1024 picture, with 4 pixels around it
SHADOW = 60                 # what is fainter than this is shadow, not tile


def read_png(path):
    data = open(path, "rb").read()
    assert data[:8] == b"\x89PNG\r\n\x1a\n", "not a PNG"
    at, packed = 8, b""
    while at < len(data):
        length, kind = struct.unpack(">I4s", data[at:at + 8])
        body = data[at + 8:at + 8 + length]
        if kind == b"IHDR":
            width, height, depth, colour, _, _, interlace = struct.unpack(">IIBBBBB", body)
            assert (depth, colour, interlace) == (8, 6, 0), "only plain 8-bit RGBA is read"
        elif kind == b"IDAT":
            packed += body
        at += 12 + length
    raw, row, rows = zlib.decompress(packed), bytearray(width * 4), []
    for y in range(height):
        start = y * (width * 4 + 1)
        kind, line = raw[start], bytearray(raw[start + 1:start + 1 + width * 4])
        for i in range(width * 4):
            left = line[i - 4] if i >= 4 else 0
            up = row[i]
            corner = row[i - 4] if i >= 4 else 0
            if kind == 1:
                add = left
            elif kind == 2:
                add = up
            elif kind == 3:
                add = (left + up) // 2
            elif kind == 4:
                guess = left + up - corner
                a, b, c = abs(guess - left), abs(guess - up), abs(guess - corner)
                add = left if a <= b and a <= c else up if b <= c else corner
            else:
                add = 0
            line[i] = (line[i] + add) & 255
        row = line
        rows.append(line)
    return rows


def scaled(rows, size):
    """Every new pixel is the average of the area it covers, weighted by how solid each old pixel is."""
    left, top, right, bottom = TILE
    step = (right - left) / size
    spans = []
    for n in range(size):
        a, b = n * step, (n + 1) * step
        spans.append([(p, min(b, p + 1) - max(a, p)) for p in range(int(a), min(right - left, int(b) + 1)) if min(b, p + 1) > max(a, p)])
    out = []
    for ys in spans:
        line = bytearray()
        for xs in spans:
            total = [0.0] * 4
            for y, high in ys:
                source = rows[top + y]
                for x, wide in xs:
                    i = (left + x) * 4
                    solid = source[i + 3]
                    if solid <= SHADOW:
                        continue
                    weight = high * wide * solid
                    total[0] += source[i] * weight
                    total[1] += source[i + 1] * weight
                    total[2] += source[i + 2] * weight
                    total[3] += weight
            if total[3] == 0:
                line += b"\0\0\0\0"
            else:
                line += bytes(min(255, round(total[c] / total[3])) for c in range(3)) + bytes([min(255, round(total[3] / (step * step)))])
        out.append(line)
    return out


def png(lines):
    size = len(lines)

    def part(kind, body):
        return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body))
    return (b"\x89PNG\r\n\x1a\n" + part(b"IHDR", struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0))
            + part(b"IDAT", zlib.compress(b"".join(b"\0" + bytes(line) for line in lines), 9)) + part(b"IEND", b""))


def bitmap(lines):
    """The older form inside an .ico, which every program can read: rows from the bottom up, blue first, then an empty mask."""
    size = len(lines)
    body = b"".join(bytes(v for i in range(0, size * 4, 4) for v in (line[i + 2], line[i + 1], line[i], line[i + 3])) for line in reversed(lines))
    mask = b"\0" * ((size + 31) // 32 * 4 * size)
    return struct.pack("<IiiHHIIiiII", 40, size, size * 2, 1, 32, 0, len(body) + len(mask), 0, 0, 0, 0) + body + mask


def main(source, target):
    rows = read_png(source)
    pictures = []
    for size in SIZES:
        lines = scaled(rows, size)
        pictures.append(png(lines) if size == 256 else bitmap(lines))
    at, head, body = 6 + 16 * len(SIZES), struct.pack("<HHH", 0, 1, len(SIZES)), b""
    for size, picture in zip(SIZES, pictures):
        head += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(picture), at + len(body))
        body += picture
    with open(target, "wb") as file:
        file.write(head + body)
    print(f"{target}: {', '.join(map(str, SIZES))} pixels, {len(head) + len(body)} bytes")


main(*sys.argv[1:3])
