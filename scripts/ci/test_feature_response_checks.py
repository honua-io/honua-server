#!/usr/bin/env python3
"""Offline unit tests for the feature and map image response checks."""

from __future__ import annotations

import json
import struct
import sys
import unittest
import zlib
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import feature_response_checks as checks  # noqa: E402
import feature_response_samples as samples  # noqa: E402
from map_image_check import PNG_MAGIC, check_map_image  # noqa: E402

CHECKED_SAMPLES = (
    (checks.check_feature_query_json, samples.QUERY_JSON),
    (checks.check_feature_collection, samples.QUERY_GEOJSON),
    (checks.check_feature_query_pbf, samples.QUERY_PBF),
    (checks.check_vector_tile, samples.VECTOR_TILE),
)


class FeatureResponseChecksTests(unittest.TestCase):
    def test_recorded_answers_pass(self) -> None:
        for check, (content_type, body) in CHECKED_SAMPLES:
            with self.subTest(check=check.__name__):
                self.assertEqual(check(content_type, body)[0], True)

    def test_error_body_fails_even_under_the_expected_content_type(self) -> None:
        for check, (content_type, _) in CHECKED_SAMPLES:
            for error_type in (samples.GEOSERVICES_ERROR[0], content_type):
                with self.subTest(check=check.__name__, content_type=error_type):
                    self.assertFalse(check(error_type, samples.GEOSERVICES_ERROR[1])[0])

    def test_served_body_fails_under_another_content_type(self) -> None:
        for check, (_, body) in CHECKED_SAMPLES:
            with self.subTest(check=check.__name__):
                self.assertFalse(check("text/html", body)[0])

    def test_empty_or_truncated_body_fails(self) -> None:
        for check, (content_type, body) in CHECKED_SAMPLES:
            for broken in (b"", body[:-3]):
                with self.subTest(check=check.__name__, length=len(broken)):
                    self.assertFalse(check(content_type, broken)[0])

    def test_missing_features_fail(self) -> None:
        for check, (content_type, body) in CHECKED_SAMPLES[:2]:
            document = json.loads(body)
            for kept in (0, 1, len(document["features"]) - 1):
                with self.subTest(check=check.__name__, kept=kept):
                    cut = json.dumps({**document, "features": document["features"][:kept]}).encode()
                    self.assertFalse(check(content_type, cut)[0])

    def test_one_feature_stripped_of_a_value_fails(self) -> None:
        for check, (content_type, body), stripped in (
            (checks.check_feature_query_json, samples.QUERY_JSON, {"attributes": {"objectid": 6}}),
            (checks.check_feature_query_json, samples.QUERY_JSON, {"geometry": None}),
            (checks.check_feature_query_json, samples.QUERY_JSON, {"geometry": {"x": None, "y": None}}),
            (checks.check_feature_collection, samples.QUERY_GEOJSON, {"properties": {"objectid": 6, "name": None}}),
            (checks.check_feature_collection, samples.QUERY_GEOJSON, {"geometry": None}),
            (checks.check_feature_collection, samples.QUERY_GEOJSON, {"geometry": {"type": "Point", "coordinates": []}}),
        ):
            with self.subTest(check=check.__name__, stripped=stripped):
                document = json.loads(body)
                document["features"][-1].update(stripped)
                self.assertFalse(check(content_type, json.dumps(document).encode())[0])

    def test_binary_features_that_are_missing_or_stripped_fail(self) -> None:
        null_value, value = _message(1, b"\x50\x01"), _message(1, b"\x20\x01")
        point = _message(2, _message(3, b"\x02\x04"))
        fields = len(PBF_FIELDS)
        self.assertTrue(_check_pbf([value * fields + point] * 6)[0])
        for name, features in {
            "none": [],
            "five of six": [value * fields + point] * 5,
            "null attribute": [value * fields + point] * 5 + [value * (fields - 1) + null_value + point],
            "missing attribute": [value * fields + point] * 5 + [value * (fields - 1) + point],
            "no geometry": [value * fields + point] * 5 + [value * fields],
            "empty geometry": [value * fields + point] * 5 + [value * fields + _message(2, b"")],
        }.items():
            with self.subTest(features=name):
                self.assertFalse(_check_pbf(features)[0])
        tile = b"".join(_message(2, b"") for _ in range(5))
        self.assertFalse(checks.check_vector_tile(samples.VECTOR_TILE[0], _message(3, tile))[0])


class MapImageCheckTests(unittest.TestCase):
    def test_recorded_map_passes_and_blank_or_damaged_images_fail(self) -> None:
        body = samples.MAP_IMAGE[1]
        self.assertTrue(check_map_image("image/png", body)[0])
        damaged = body[:200] + bytes([body[200] ^ 0xFF]) + body[201:]
        for name, image in {
            "transparent": _solid_png(256, b"\x00\x00\x00\x00"),
            "white": _solid_png(256, b"\xff\xff\xff\xff"),
            "one pixel": _solid_png(1, b"\xff\x00\x00\xff"),
            "truncated": body[:-20],
            "damaged": damaged,
            "error": samples.GEOSERVICES_ERROR[1],
        }.items():
            with self.subTest(image=name):
                self.assertFalse(check_map_image("image/png", image)[0])
        self.assertEqual(
            check_map_image("image/png", _solid_png(256, b"\xff\xff\xff\xff")), (False, "map image is blank"))


PBF_FIELDS = ("objectid", *sorted(checks.SEEDED_ATTRIBUTES))


def _check_pbf(features: list[bytes]) -> tuple[bool, str]:
    header = _message(1, b"objectid") + b"".join(_message(13, _message(1, name.encode())) for name in PBF_FIELDS)
    result = header + b"".join(_message(15, feature) for feature in features)
    return checks.check_feature_query_pbf(samples.QUERY_PBF[0], _message(1, b"1.0") + _message(2, _message(1, result)))


def _message(number: int, payload: bytes) -> bytes:
    length = len(payload)
    prefix = bytes([length]) if length < 0x80 else bytes([length & 0x7F | 0x80, length >> 7])
    return bytes([number << 3 | 2]) + prefix + payload


def _solid_png(size: int, pixel: bytes) -> bytes:
    header = struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0)
    pixels = zlib.compress((b"\x00" + pixel * size) * size)
    return PNG_MAGIC + _chunk(b"IHDR", header) + _chunk(b"IDAT", pixels) + _chunk(b"IEND", b"")


def _chunk(kind: bytes, payload: bytes) -> bytes:
    return struct.pack(">I", len(payload)) + kind + payload + struct.pack(">I", zlib.crc32(kind + payload))


if __name__ == "__main__":
    unittest.main()
