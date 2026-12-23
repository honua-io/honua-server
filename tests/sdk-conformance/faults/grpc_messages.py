# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""The messages in a gRPC or gRPC-Web body, and the idempotency key that an edit carries in its message."""

from __future__ import annotations

import gzip
from typing import Iterable, Iterator
import zlib

CONTENT_TYPE = "application/grpc"
EMPTY_MESSAGE = bytes(5)
PREFIX_SIZE = 5
IS_COMPRESSED = 1
VARINT, FIXED64, LENGTH_DELIMITED, FIXED32 = 0, 1, 2, 5
IDEMPOTENCY_KEY_FIELDS = {
    "/geospatial.v1.FeatureService/ApplyEdits": 8,
    "/geospatial.v1.FeatureService/ApplyServiceEdits": 4,
}


def size_of(frame: bytes) -> int:
    """The size that the prefix announces, with the prefix."""
    return PREFIX_SIZE + int.from_bytes(frame[1:PREFIX_SIZE], "big")


def frames_in(chunks: Iterable[bytes]) -> Iterator[bytes]:
    """Whole messages with their prefix, and at the end whatever follows the last of them."""
    pending = b""
    for chunk in chunks:
        pending += chunk
        while len(pending) >= PREFIX_SIZE:
            end = size_of(pending)
            if len(pending) < end:
                break
            yield pending[:end]
            pending = pending[end:]
    if pending:
        yield pending


def messages_in(body: bytes) -> list[bytes]:
    """The messages, decompressed. A body of another kind has none, and neither has one that ends inside a message."""
    frames = list(frames_in([body]))
    if frames and size_of(frames[-1]) != len(frames[-1]):
        return []
    try:
        return [gzip.decompress(frame[PREFIX_SIZE:]) if frame[0] & IS_COMPRESSED else frame[PREFIX_SIZE:] for frame in frames]
    except (OSError, EOFError, zlib.error):
        return []


def read_varint(message: bytes, position: int) -> tuple[int, int]:
    """The number at the position, and the position after it."""
    number = shift = 0
    while True:
        byte = message[position]
        number |= (byte & 0x7F) << shift
        position, shift = position + 1, shift + 7
        if byte < 0x80:
            return number, position


def texts_of(message: bytes, wanted: int) -> Iterator[bytes]:
    """The values of one field of a protobuf message, for a field that holds text."""
    position = 0
    while position < len(message):
        tag, position = read_varint(message, position)
        field, wire_type = tag >> 3, tag & 7
        if wire_type == VARINT:
            _, position = read_varint(message, position)
            continue
        if wire_type == LENGTH_DELIMITED:
            size, position = read_varint(message, position)
        elif wire_type in (FIXED64, FIXED32):
            size = 8 if wire_type == FIXED64 else 4
        else:
            raise ValueError(f"the wire type {wire_type} is not in use")
        start, position = position, position + size
        if position > len(message):
            raise ValueError("the message ends inside a field")
        if field == wanted and wire_type == LENGTH_DELIMITED:
            yield message[start:position]


def idempotency_key(path: str, body: bytes) -> bytes | None:
    """The key of an edit, of which the last counts when it is repeated. A body that is no such message has none."""
    field = next((field for method, field in IDEMPOTENCY_KEY_FIELDS.items() if path.endswith(method)), None)
    if field is None:
        return None
    try:
        keys = [key for message in messages_in(body) for key in texts_of(message, field)]
    except (IndexError, ValueError):
        return None
    return keys[-1] if keys and keys[-1] else None
