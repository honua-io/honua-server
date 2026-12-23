"""Check that a rendered map is a complete PNG of the requested size with something drawn on it."""

from __future__ import annotations

import struct
import zlib
from functools import lru_cache

PNG_MAGIC = b"\x89PNG\r\n\x1a\n"
REQUESTED_SIZE = (256, 256)
HEADER_FORMAT = ">IIBBBBB"
CHANNELS_BY_COLOR_TYPE = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}


@lru_cache(maxsize=64)
def check_map_image(_content_type: str, body: bytes) -> tuple[bool, str]:
    """Accept only a decodable map image that has more than one distinct pixel."""
    if not body.startswith(PNG_MAGIC):
        return False, f"invalid PNG magic bytes: {body[:200].decode('utf-8', errors='replace')}"
    try:
        chunks = _read_chunks(body)
        width, height, bit_depth, color_type, _, _, interlace = struct.unpack(HEADER_FORMAT, chunks[b"IHDR"])
        if (width, height) != REQUESTED_SIZE:
            return False, f"expected a {REQUESTED_SIZE[0]}x{REQUESTED_SIZE[1]} PNG, got {width}x{height}"
        if bit_depth != 8 or interlace or color_type not in CHANNELS_BY_COLOR_TYPE:
            return False, f"unsupported PNG layout: depth {bit_depth}, color type {color_type}, interlace {interlace}"
        channels = CHANNELS_BY_COLOR_TYPE[color_type]
        rows = _unfilter(zlib.decompress(chunks[b"IDAT"]), width * channels, channels)
    except (KeyError, ValueError, struct.error, zlib.error) as exc:
        return False, f"undecodable PNG: {exc!r}"
    if len(rows) != height:
        return False, f"PNG holds {len(rows)} of {height} rows"
    first_pixel = bytes(rows[0][:channels])
    if all(row == first_pixel * width for row in rows):
        return False, "map image is blank"
    return True, f"ok ({len(body)} bytes)"


def _read_chunks(body: bytes) -> dict[bytes, bytes]:
    chunks: dict[bytes, bytes] = {}
    offset = len(PNG_MAGIC)
    while b"IEND" not in chunks:
        length, kind = struct.unpack_from(">I4s", body, offset)
        payload_end = offset + 8 + length
        (checksum,) = struct.unpack_from(">I", body, payload_end)
        if zlib.crc32(body[offset + 4:payload_end]) != checksum:
            raise ValueError(f"corrupt {kind!r} chunk")
        chunks[kind] = chunks.get(kind, b"") + body[offset + 8:payload_end]
        offset = payload_end + 4
    return chunks


def _unfilter(data: bytes, stride: int, channels: int) -> list[bytearray]:
    if len(data) % (stride + 1):
        raise ValueError("incomplete PNG scanline")
    rows: list[bytearray] = []
    above = bytearray(stride)
    for start in range(0, len(data), stride + 1):
        row = bytearray(data[start + 1:start + 1 + stride])
        predict = _PREDICTORS[data[start]]
        for index in range(stride):
            left = row[index - channels] if index >= channels else 0
            above_left = above[index - channels] if index >= channels else 0
            row[index] = (row[index] + predict(left, above[index], above_left)) & 0xFF
        rows.append(row)
        above = row
    return rows


def _paeth(left: int, above: int, above_left: int) -> int:
    estimate = left + above - above_left
    return min((left, above, above_left), key=lambda candidate: abs(estimate - candidate))


_PREDICTORS = {
    0: lambda left, above, above_left: 0,
    1: lambda left, above, above_left: left,
    2: lambda left, above, above_left: above,
    3: lambda left, above, above_left: (left + above) // 2,
    4: _paeth,
}
