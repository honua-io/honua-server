#!/usr/bin/env python3
"""Unit tests for shared review_paths helpers and caller parity."""

import importlib.util
import os
import sys
import tempfile
import unittest
from pathlib import Path

CI_DIR = Path(__file__).resolve().parent


def _load_module(name: str, path: Path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    assert spec is not None and spec.loader is not None
    spec.loader.exec_module(module)
    return module


class ReviewPathsTests(unittest.TestCase):
    def setUp(self) -> None:
        self.review_paths = _load_module("review_paths", CI_DIR / "review_paths.py")

    def test_is_test_path_matches_expected_cases(self) -> None:
        cases = [
            ("tests/dotnet/Foo/Bar.cs", True),
            ("src/Honua.Core/tests/Bar.cs", True),
            ("test/Bar.cs", True),
            ("src/Honua.Core/test/Bar.cs", True),
            ("src\\Honua.Core\\Tests\\Bar.cs", True),
            ("src\\Honua.Core\\Test\\Bar.cs", True),
            ("src/Foo/Bar.Tests.cs", True),
            ("src/Foo/Bar.test.cs", True),
            ("src/Foo.Tests.Integration/Bar.cs", True),
            ("src/Foo.Test.Helpers/Bar.cs", True),
            ("src/Foo.Tests/Bar.cs", False),
            ("src/Foo.Test/Bar.cs", False),
            ("src/Honua.Core/Features/Raster.cs", False),
            ("src/Honua.Core/TestingHelper.cs", False),
            ("src/Honua.Core/Contest.cs", False),
            ("", False),
        ]
        for path, expected in cases:
            with self.subTest(path=path):
                self.assertEqual(self.review_paths.is_test_path(path), expected)

    def test_review_scripts_share_is_test_path_from_arbitrary_cwd(self) -> None:
        original_cwd = Path.cwd()
        original_sys_path = list(sys.path)
        try:
            with tempfile.TemporaryDirectory() as tmpdir:
                os.chdir(tmpdir)
                sys.path = [p for p in sys.path if Path(p or ".").resolve() != CI_DIR]
                arch_review = _load_module(
                    "architecture_review_under_test",
                    CI_DIR / "architecture-review.py",
                )
                local_review = _load_module(
                    "local_architecture_review_under_test",
                    CI_DIR / "local-architecture-review.py",
                )
                shared = sys.modules["review_paths"]
                self.assertIs(arch_review.is_test_path, shared.is_test_path)
                self.assertIs(local_review.is_test_path, shared.is_test_path)
                self.assertTrue(arch_review.is_test_path("tests/unit/Example.cs"))
                self.assertTrue(local_review.is_test_path("src\\Foo.Tests.Unit\\Example.cs"))
                self.assertFalse(arch_review.is_test_path("src/Honua.Core/Example.cs"))
                self.assertFalse(local_review.is_test_path("src/Honua.Core/Example.cs"))
        finally:
            os.chdir(original_cwd)
            sys.path = original_sys_path


if __name__ == "__main__":
    unittest.main()
