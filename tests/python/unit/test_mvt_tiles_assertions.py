# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from _aux_gp_tiles_assertion_stubs import (
    FakeHttpClient,
    FakeResponse,
    load_python_test_module,
)


def _run_mvt_test(method_name: str, client: FakeHttpClient) -> None:
    with load_python_test_module("feature_server.test_tiles") as mod:
        getattr(mod.TestMvtTiles(), method_name)(client, 1000)


class MvtTilesAssertionsTests(unittest.TestCase):
    def test_returns_200_fails_on_204_empty_tile(self) -> None:
        client = FakeHttpClient(get_responses=[FakeResponse(204)])
        with self.assertRaises(AssertionError):
            _run_mvt_test("test_mvt_tile_returns_200", client)

    def test_content_type_fails_on_204_empty_tile(self) -> None:
        client = FakeHttpClient(get_responses=[FakeResponse(204)])
        with self.assertRaises(AssertionError):
            _run_mvt_test("test_mvt_tile_content_type", client)

    def test_where_clause_fails_when_filter_is_ignored(self) -> None:
        same_bytes = b"\x1a\x20" + (b"x" * 64)
        client = FakeHttpClient(
            get_responses=[
                FakeResponse(200, same_bytes),
                FakeResponse(200, same_bytes),
                FakeResponse(200, same_bytes),
            ]
        )
        with self.assertRaises(AssertionError):
            _run_mvt_test("test_mvt_tile_with_where_clause", client)

    def test_where_clause_fails_when_unmatched_filter_returns_200(self) -> None:
        client = FakeHttpClient(
            get_responses=[
                FakeResponse(200, b"\x1a\x40" + (b"x" * 80)),
                FakeResponse(200, b"\x1a\x10" + (b"x" * 16)),
                FakeResponse(200, b"\x1a\x02ab"),
            ]
        )
        with self.assertRaises(AssertionError):
            _run_mvt_test("test_mvt_tile_with_where_clause", client)

    def test_where_clause_passes_when_filter_narrows_and_empties_tile(self) -> None:
        client = FakeHttpClient(
            get_responses=[
                FakeResponse(200, b"\x1a\x40" + (b"x" * 80)),
                FakeResponse(200, b"\x1a\x10" + (b"x" * 16)),
                FakeResponse(204),
            ]
        )
        _run_mvt_test("test_mvt_tile_with_where_clause", client)
        self.assertEqual(len(client.get_calls), 3)

    def test_cache_headers_fails_when_cache_control_is_missing(self) -> None:
        client = FakeHttpClient(get_responses=[FakeResponse(200, b"\x1a\x04test")])
        with self.assertRaises(AssertionError):
            _run_mvt_test("test_mvt_tile_cache_headers", client)

    def test_cache_headers_fails_on_contradictory_directives(self) -> None:
        client = FakeHttpClient(
            get_responses=[
                FakeResponse(
                    200,
                    b"\x1a\x04test",
                    headers={"Cache-Control": "public, private, max-age=60"},
                )
            ]
        )
        with self.assertRaises(AssertionError):
            _run_mvt_test("test_mvt_tile_cache_headers", client)

    def test_cache_headers_passes_for_public_and_private_tile_policies(self) -> None:
        for header_value in (
            "public, max-age=60, s-maxage=300, stale-while-revalidate=60",
            "private, no-store",
        ):
            client = FakeHttpClient(
                get_responses=[
                    FakeResponse(
                        200,
                        b"\x1a\x04test",
                        headers={"Cache-Control": header_value},
                    )
                ]
            )
            with self.subTest(cache_control=header_value):
                _run_mvt_test("test_mvt_tile_cache_headers", client)


if __name__ == "__main__":
    unittest.main()
