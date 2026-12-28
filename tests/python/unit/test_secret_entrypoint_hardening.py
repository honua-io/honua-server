#!/usr/bin/env python3
"""Focused hardening tests for docker/runtime/secret-entrypoint.c."""

from __future__ import annotations

import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
SRC = ROOT / "docker/runtime/secret-entrypoint.c"


def _compile_entrypoint(tmp_path: Path) -> Path:
    binary = tmp_path / "secret-entrypoint"
    subprocess.run(
        ["gcc", "-Wall", "-Wextra", "-Werror", "-O2", "-o", str(binary), str(SRC)],
        check=True,
    )
    return binary


def _run_probe(binary: Path, extra_env: dict[str, str], expr: str) -> subprocess.CompletedProcess[str]:
    env = {"PATH": os.environ["PATH"], **extra_env}
    return subprocess.run(
        [str(binary), "python3", "-c", expr],
        env=env,
        capture_output=True,
        text=True,
        timeout=5,
    )


@unittest.skipUnless(shutil.which("gcc"), "gcc required")
class SecretEntrypointHardeningTests(unittest.TestCase):
    def test_accepts_max_size_and_rejects_oversized_secret(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            binary = _compile_entrypoint(tmp_path)
            expr = "import os; print(len(os.environ['BOUNDARY_KEY']))"

            exact = tmp_path / "exact"
            exact.write_bytes(b"a" * 65536)
            ok = _run_probe(binary, {"HONUA_SECRET_FILE__BOUNDARY_KEY": str(exact)}, expr)
            self.assertEqual(ok.returncode, 0, ok.stderr)
            self.assertEqual(ok.stdout.strip(), "65536")

            too_big = tmp_path / "too_big"
            too_big.write_bytes(b"a" * 65537)
            over = _run_probe(binary, {"HONUA_SECRET_FILE__BOUNDARY_KEY": str(too_big)}, expr)
            self.assertNotEqual(over.returncode, 0)

    def test_rejects_fifo_without_blocking(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            binary = _compile_entrypoint(tmp_path)
            fifo = tmp_path / "secret_fifo"
            os.mkfifo(fifo)
            res = _run_probe(binary, {"HONUA_SECRET_FILE__FIFO_KEY": str(fifo)}, "print('bad')")
            self.assertNotEqual(res.returncode, 0)

    def test_rejects_embedded_newline_password_and_missing_connection(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            binary = _compile_entrypoint(tmp_path)

            newline_pw = tmp_path / "newline_pw"
            newline_pw.write_bytes(b"line1\nline2")
            res_nl = _run_probe(
                binary,
                {"ConnectionStrings__DefaultConnection": "Host=db", "HONUA_DATABASE_PASSWORD_FILE": str(newline_pw)},
                "print('bad')",
            )
            self.assertNotEqual(res_nl.returncode, 0)

            cr_pw = tmp_path / "cr_pw"
            cr_pw.write_bytes(b"line1\rline2")
            res_cr = _run_probe(
                binary,
                {"ConnectionStrings__DefaultConnection": "Host=db", "HONUA_DATABASE_PASSWORD_FILE": str(cr_pw)},
                "print('bad')",
            )
            self.assertNotEqual(res_cr.returncode, 0)

            good_pw = tmp_path / "good_pw"
            good_pw.write_bytes(b"secret123")
            res_missing = _run_probe(binary, {"HONUA_DATABASE_PASSWORD_FILE": str(good_pw)}, "print('bad')")
            self.assertNotEqual(res_missing.returncode, 0)

            res_empty = _run_probe(
                binary,
                {"ConnectionStrings__DefaultConnection": "", "HONUA_DATABASE_PASSWORD_FILE": str(good_pw)},
                "print('bad')",
            )
            self.assertNotEqual(res_empty.returncode, 0)

    def test_allows_multiline_generic_secret_file(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            binary = _compile_entrypoint(tmp_path)
            pem = tmp_path / "pem"
            pem.write_bytes(b"LINE1\nLINE2\r\n")
            res = _run_probe(
                binary,
                {"HONUA_SECRET_FILE__PEM_KEY": str(pem)},
                "import os; print(repr(os.environ['PEM_KEY']))",
            )
            self.assertEqual(res.returncode, 0, res.stderr)
            self.assertEqual(res.stdout.strip(), "'LINE1\\nLINE2'")


if __name__ == "__main__":
    unittest.main()
