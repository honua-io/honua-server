# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""The messages in a gRPC or gRPC-Web body."""

from __future__ import annotations

from typing import Iterable, Iterator

CONTENT_TYPE = "application/grpc"
EMPTY_MESSAGE = bytes(5)
PREFIX_SIZE = 5


def frames_in(chunks: Iterable[bytes]) -> Iterator[bytes]:
    """Whole messages with their prefix, and at the end whatever follows the last of them."""
    pending = b""
    for chunk in chunks:
        pending += chunk
        while len(pending) >= PREFIX_SIZE:
            end = PREFIX_SIZE + int.from_bytes(pending[1:PREFIX_SIZE], "big")
            if len(pending) < end:
                break
            yield pending[:end]
            pending = pending[end:]
    if pending:
        yield pending
