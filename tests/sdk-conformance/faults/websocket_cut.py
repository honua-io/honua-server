# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""RFC 6455 frame-aware stream cuts for WebSocket upgrades."""

from __future__ import annotations

from dataclasses import dataclass
from typing import Iterator

from content import StreamCut, cut_after_bytes
from fault_rules import Fault

FIN_BIT = 0x80
OPCODE_MASK = 0x0F
MASK_BIT = 0x80
LENGTH_MASK = 0x7F
CONTINUATION_OPCODE = 0x0
DATA_OPCODES = (0x1, 0x2)
CONTROL_BIT = 0x8


@dataclass(frozen=True)
class WsFrame:
    raw: bytes
    fin: bool
    opcode: int
    payload: bytes


class _FrameReader:
    def __init__(self, chunks: Iterator[bytes]) -> None:
        self._chunks = chunks
        self._buffer = bytearray()
        self._eof = False

    def read_exact(self, size: int) -> bytes | None:
        while len(self._buffer) < size and not self._eof:
            try:
                chunk = next(self._chunks)
            except StopIteration:
                self._eof = True
                break
            self._buffer += chunk
        if len(self._buffer) < size:
            return None
        data = bytes(self._buffer[:size])
        del self._buffer[:size]
        return data

    def remainder(self) -> bytes:
        data = bytes(self._buffer)
        self._buffer.clear()
        return data


def _read_payload_length(reader: _FrameReader, length_code: int) -> tuple[bytes, int] | None:
    if length_code < 126:
        return b"", length_code
    width = 2 if length_code == 126 else 8
    extra = reader.read_exact(width)
    if extra is None:
        return None
    return extra, int.from_bytes(extra, "big")


def _unmask(payload: bytes, mask: bytes) -> bytes:
    if not mask:
        return payload
    return bytes(byte ^ mask[index % 4] for index, byte in enumerate(payload))


def _read_frame(reader: _FrameReader) -> WsFrame | None:
    head = reader.read_exact(2)
    if head is None:
        return None
    first, second = head[0], head[1]
    extra_and_len = _read_payload_length(reader, second & LENGTH_MASK)
    if extra_and_len is None:
        return None
    extra, length = extra_and_len
    mask = reader.read_exact(4) if second & MASK_BIT else b""
    if mask is None:
        return None
    body = reader.read_exact(length)
    if body is None:
        return None
    return WsFrame(head + extra + mask + body, bool(first & FIN_BIT), first & OPCODE_MASK, _unmask(body, mask))


def cut_websocket_after_events(chunks: Iterator[bytes], text: bytes, remaining: int) -> Iterator[bytes]:
    """Yield raw WebSocket frames until `remaining` matching data messages pass, then raise StreamCut."""
    reader = _FrameReader(chunks)
    active_opcode: int | None = None
    assembled = bytearray()
    while (frame := _read_frame(reader)) is not None:
        yield frame.raw
        if frame.opcode & CONTROL_BIT:
            continue
        if frame.opcode != CONTINUATION_OPCODE:
            active_opcode = frame.opcode
            assembled.clear()
        assembled += frame.payload
        if not frame.fin or active_opcode not in DATA_OPCODES:
            continue
        message = bytes(assembled)
        active_opcode = None
        assembled.clear()
        if text in message:
            remaining -= 1
            if remaining == 0:
                raise StreamCut
    if tail := reader.remainder():
        yield tail


def cut_websocket_chunks(fault: Fault, chunks: Iterator[bytes]) -> Iterator[bytes]:
    """Apply a `cut` fault to server-to-client WebSocket chunks."""
    if "afterBytes" in fault.document:
        return cut_after_bytes(chunks, fault.parameter("afterBytes"))
    return cut_websocket_after_events(
        chunks, fault.parameter("eventText", "").encode("utf-8"), fault.parameter("afterEvents"))
