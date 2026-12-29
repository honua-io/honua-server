# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Shared ogrinfo output parsers for GDAL discovery interoperability tests."""

from __future__ import annotations

import re

FEATURE_COUNT_PATTERN = re.compile(r"Feature Count:\s*(-?\d+)")


def assert_positive_feature_count(ogrinfo_output: str, protocol: str) -> int:
    """Parse ``Feature Count: N`` from ``ogrinfo -so`` output and require ``N > 0``."""
    match = FEATURE_COUNT_PATTERN.search(ogrinfo_output)
    assert match is not None, f"No integer Feature Count in {protocol} schema output:\n{ogrinfo_output}"
    count = int(match.group(1))
    assert count > 0, f"Expected positive {protocol} feature count, got {count}:\n{ogrinfo_output}"
    return count
