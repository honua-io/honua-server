# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Unit tests for gdal_euclidean_distance.py driver allowlist parsing."""

from __future__ import annotations

import importlib.util
from pathlib import Path

import pytest

REPO_ROOT = Path(__file__).resolve().parents[3]
SCRIPT_PATH = REPO_ROOT / "src/Honua.Worker.Gdal/Scripts/gdal_euclidean_distance.py"


def load_module():
    spec = importlib.util.spec_from_file_location("gdal_euclidean_distance", SCRIPT_PATH)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


DISTANCE = load_module()


def test_extract_allowed_drivers_strips_flag_and_preserves_proximity_args():
    allowed, forwarded = DISTANCE._extract_allowed_drivers(
        [
            "--allowed-drivers",
            "GTiff,PNG",
            "-of",
            "GTiff",
            "-nodata",
            "-9999",
            "input.tif",
            "output.tif",
        ]
    )

    assert allowed == ["GTiff", "PNG"]
    assert forwarded == ["-of", "GTiff", "-nodata", "-9999", "input.tif", "output.tif"]


def test_extract_allowed_drivers_supports_equals_form():
    allowed, forwarded = DISTANCE._extract_allowed_drivers(
        ["--allowed-drivers=GTiff,JPEG", "input.tif", "output.tif"]
    )

    assert allowed == ["GTiff", "JPEG"]
    assert forwarded == ["input.tif", "output.tif"]


def test_extract_allowed_drivers_rejects_empty_list():
    with pytest.raises(ValueError, match="at least one GDAL driver"):
        DISTANCE._extract_allowed_drivers(["--allowed-drivers=", "input.tif", "output.tif"])
