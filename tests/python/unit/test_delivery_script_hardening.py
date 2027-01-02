"""Regression tests for delivery, verification, and grid fetch shell scripts."""
from __future__ import annotations

import hashlib
import os
import stat
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]


def _write_executable(path: Path, body: str) -> Path:
    path.write_text(body, encoding="utf-8")
    path.chmod(path.stat().st_mode | stat.S_IXUSR)
    return path


class PostDeploymentVerificationTests(unittest.TestCase):
    def test_extra_curl_header_value_is_redacted_in_output(self) -> None:
        script = ROOT / "scripts/cloud/post-deployment-verification.sh"
        with tempfile.TemporaryDirectory() as tmp:
            fake_bin = Path(tmp) / "bin"
            fake_bin.mkdir()
            # Stub curl to fail readiness immediately after printing banner so no network call occurs.
            _write_executable(fake_bin / "curl", "#!/bin/sh\nexit 7\n")
            secret = "canary-secret-value-12345"
            for header, expected in (
                (f"X-Canary-Token: {secret}", "X-Canary-Token: [redacted]"),
                (secret, "Route header: [redacted]"),
            ):
                with self.subTest(header=header):
                    proc = subprocess.run(
                        ["bash", str(script)],
                        env={
                            **os.environ,
                            "PATH": f"{fake_bin}:{os.environ.get('PATH', '')}",
                            "BASE_URL": "http://127.0.0.1:9",
                            "VERIFICATION_TIMEOUT": "0",
                            "EXTRA_CURL_HEADER": header,
                        },
                        capture_output=True,
                        text=True,
                        timeout=10,
                    )
                    combined = proc.stdout + proc.stderr
                    self.assertNotIn(secret, combined)
                    self.assertIn(expected, combined)

    def test_missing_jq_fails_fast_with_clear_error(self) -> None:
        script = ROOT / "scripts/cloud/post-deployment-verification.sh"
        with tempfile.TemporaryDirectory() as tmp:
            fake_bin = Path(tmp) / "bin"
            fake_bin.mkdir()
            _write_executable(fake_bin / "curl", "#!/bin/sh\nexit 7\n")
            proc = subprocess.run(
                ["/bin/bash", str(script)],
                env={
                    "HOME": os.environ.get("HOME", tmp),
                    "PATH": str(fake_bin),
                    "BASE_URL": "http://127.0.0.1:9",
                    "VERIFICATION_TIMEOUT": "0",
                },
                capture_output=True,
                text=True,
                timeout=10,
            )
            combined = proc.stdout + proc.stderr
            self.assertNotEqual(0, proc.returncode)
            self.assertIn("jq", combined)


def _write_fake_dotnet(fake_bin: Path, record: Path) -> None:
    _write_executable(
        fake_bin / "dotnet",
        f"""#!/bin/sh
cfg=""
prev=""
for arg in "$@"; do
  if [ "$prev" = "--configfile" ]; then cfg="$arg"; fi
  prev="$arg"
done
echo "umask=$(umask)" >> "{record}"
"{sys.executable}" - "$cfg" "{record}" <<'PY'
import os, stat, sys
cfg, record = sys.argv[1], sys.argv[2]
lines = [f"cfg={{cfg}}"]
if cfg:
    lines.append(f"mode={{stat.S_IMODE(os.stat(cfg).st_mode):o}}")
    lines.append(f"dirmode={{stat.S_IMODE(os.stat(os.path.dirname(cfg)).st_mode):o}}")
with open(record, "a", encoding="utf-8") as handle:
    handle.write("\\n".join(lines) + "\\n")
PY
exit 0
""",
    )


class RestoreDotnetScriptTests(unittest.TestCase):
    def test_uses_private_temp_config_and_cleans_up(self) -> None:
        script = ROOT / "scripts/docker/restore-dotnet-with-github-packages.sh"
        with tempfile.TemporaryDirectory() as tmp:
            work = Path(tmp) / "work"
            work.mkdir()
            (work / "NuGet.config").write_text("<configuration/>\n", encoding="utf-8")
            temp_root = Path(tmp) / "tmp"
            temp_root.mkdir()
            record = Path(tmp) / "recorded.txt"
            fake_bin = Path(tmp) / "bin"
            fake_bin.mkdir()
            _write_fake_dotnet(fake_bin, record)
            proc = subprocess.run(
                ["sh", "-c", f'umask 022 && exec sh "{script}" dummy.csproj'],
                cwd=work,
                env={
                    **os.environ,
                    "PATH": f"{fake_bin}:{os.environ.get('PATH', '')}",
                    "TMPDIR": str(temp_root),
                },
                capture_output=True,
                text=True,
                timeout=10,
            )
            self.assertEqual(0, proc.returncode, proc.stderr)
            recorded = record.read_text(encoding="utf-8")
            cfg_line = next(line for line in recorded.splitlines() if line.startswith("cfg="))
            cfg_path = Path(cfg_line.split("=", 1)[1])
            self.assertNotEqual(Path("/tmp/honua-nuget.config"), cfg_path)
            self.assertTrue(str(cfg_path).startswith(str(temp_root)))
            self.assertFalse(cfg_path.exists())
            self.assertEqual([], list(temp_root.iterdir()))
            self.assertIn("dirmode=700", recorded)
            self.assertIn("mode=600", recorded)
            self.assertIn("umask=0022", recorded)


class FetchGridsScriptTests(unittest.TestCase):
    def setUp(self) -> None:
        self.script = ROOT / "docker/proj-grids/fetch-grids.sh"
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.out = self.root / "grids"
        self.fake_bin = self.root / "bin"
        self.fake_bin.mkdir()
        self.payload = b"proj-grid-bytes"
        self.digest = hashlib.sha256(self.payload).hexdigest()
        payload_file = self.root / "payload.tif"
        payload_file.write_bytes(self.payload)
        self.curl_args = self.root / "curl.args"
        _write_executable(
            self.fake_bin / "curl",
            f"""#!/bin/sh
printf '%s\\n' "$@" >> "{self.curl_args}"
out=""
prev=""
for arg in "$@"; do
  if [ "$prev" = "-o" ]; then out="$arg"; fi
  prev="$arg"
done
cp "{payload_file}" "$out"
""",
        )

    def _run(self, manifest_text: str, cdn_base: str = "https://cdn.example.test") -> subprocess.CompletedProcess[str]:
        manifest = self.root / "grids.txt"
        manifest.write_text(manifest_text, encoding="utf-8")
        return subprocess.run(
            ["bash", str(self.script), str(manifest), str(self.out)],
            env={
                **os.environ,
                "PATH": f"{self.fake_bin}:{os.environ.get('PATH', '')}",
                "PROJ_CDN_BASE": cdn_base,
            },
            capture_output=True,
            text=True,
            timeout=10,
        )

    def test_valid_manifest_downloads_and_verifies_sha256(self) -> None:
        proc = self._run(f"# comment\nvalid_grid.tif {self.digest}\n")
        self.assertEqual(0, proc.returncode, proc.stderr)
        dest = self.out / "valid_grid.tif"
        self.assertEqual(self.payload, dest.read_bytes())
        self.assertEqual(0o644, stat.S_IMODE(dest.stat().st_mode))
        curl_args = self.curl_args.read_text(encoding="utf-8")
        self.assertIn("=https", curl_args)

    def test_rejects_mismatched_sha256(self) -> None:
        bad = "0" * 64
        proc = self._run(f"valid_grid.tif {bad}\n")
        self.assertNotEqual(0, proc.returncode)
        self.assertFalse((self.out / "valid_grid.tif").exists())

    def test_rejects_missing_sha256(self) -> None:
        proc = self._run("valid_grid.tif\n")
        self.assertNotEqual(0, proc.returncode)
        self.assertFalse((self.out / "valid_grid.tif").exists())

    def test_rejects_non_https_cdn_base(self) -> None:
        proc = self._run(f"valid_grid.tif {self.digest}\n", cdn_base="http://cdn.example.test")
        self.assertNotEqual(0, proc.returncode)

    def test_rejects_traversal_and_invalid_filenames(self) -> None:
        for name in ("../evil.tif", "/etc/passwd", "sub/grid.tif", "-option.tif", "..", "."):
            with self.subTest(name=name):
                proc = self._run(f"{name} {self.digest}\n")
                self.assertNotEqual(0, proc.returncode)

    def test_repo_manifest_pins_sha256_for_every_entry(self) -> None:
        lines = (ROOT / "docker/proj-grids/grids.txt").read_text(encoding="utf-8").splitlines()
        entries = [line.split("#", 1)[0].strip() for line in lines]
        entries = [e for e in entries if e]
        self.assertGreaterEqual(len(entries), 1)
        for entry in entries:
            parts = entry.split()
            self.assertEqual(2, len(parts), entry)
            self.assertRegex(parts[0], r"^[A-Za-z0-9][A-Za-z0-9._-]*$")
            self.assertRegex(parts[1], r"^[a-f0-9]{64}$")


if __name__ == "__main__":
    unittest.main()
