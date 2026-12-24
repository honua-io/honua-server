"""Tests for baked GPU pack mode, brokered SHA-256 weights staging, and Apache-2.0 duck-typed results."""

from __future__ import annotations

import hashlib
import io
import json
from dataclasses import dataclass
from pathlib import Path
from typing import Any

import pytest

from honua_customcode_harness import harness
from honua_customcode_harness.events import EVENTS_FILE_NAME, read_events
from honua_customcode_harness.jobspec import JobSpecError, load_job_spec
from honua_customcode_harness.weights import WeightsFetchError, stage_model_weights


@dataclass(frozen=True)
class _FakeUpload:
    name: str
    uri: str
    size_bytes: int


class _FakeUploader:
    def __init__(self, prefix: str) -> None:
        self.prefix = prefix
        self.uploaded: list[tuple[str, bytes]] = []

    def upload(self, artifacts: Any) -> list[_FakeUpload]:
        out = []
        for art in artifacts:
            data = art.path.read_bytes()
            self.uploaded.append((art.name, data))
            out.append(_FakeUpload(art.name, f"{self.prefix}/{art.name}", len(data)))
        return out


class _FakeResponse:
    def __init__(self, payload: bytes, status: int = 200) -> None:
        self._buf = io.BytesIO(payload)
        self.status = status

    def read(self, size: int = -1) -> bytes:
        return self._buf.read(size)

    def __enter__(self) -> "_FakeResponse":
        return self

    def __exit__(self, *_args: Any) -> None:
        return None


def test_baked_mode_skips_git_and_runs_duck_typed_apache_pack(tmp_path: Path) -> None:
    pack_root = tmp_path / "baked_packs"
    pkg = pack_root / "demo_gpu_pack"
    pkg.mkdir(parents=True)
    (pkg / "__init__.py").write_text("", encoding="utf-8")
    (pkg / "tool.py").write_text(
        """
from dataclasses import dataclass
import json

@dataclass(frozen=True)
class ApacheGpResult:
    status: str
    message: str

def execute(context):
    assert "model_weights" in context.inputs
    assert context.inputs["model_weights"].read_bytes() == b"fake-clay-weights"
    context.progress.report(50.0, "running inference")
    out = context.workdir / "summary.json"
    out.write_text(json.dumps({"ok": True}), encoding="utf-8")
    context.output.add_artifact("summary.json", out)
    return ApacheGpResult(status="succeeded", message="baked gpu pack ok")
""",
        encoding="utf-8",
    )

    weights_bytes = b"fake-clay-weights"
    weights_sha = "sha256:" + hashlib.sha256(weights_bytes).hexdigest()
    seen_requests: list[tuple[str, str | None]] = []

    def fake_opener(req: Any, timeout: float = 180) -> _FakeResponse:
        seen_requests.append((req.full_url, req.get_header("X-api-key")))
        return _FakeResponse(weights_bytes)

    clone_called = False
    restore_called = False

    def fail_clone(*_args: Any) -> None:
        nonlocal clone_called
        clone_called = True
        raise AssertionError("clone must not run in baked mode")

    def fail_restore(*_args: Any) -> None:
        nonlocal restore_called
        restore_called = True
        raise AssertionError("restore must not run in baked mode")

    uploader = _FakeUploader("s3://bucket/out")
    workdir = tmp_path / "out"
    models_dir = tmp_path / "models"
    env = {
        "CUSTOMCODE_SOURCE_MODE": "baked",
        "CUSTOMCODE_ENTRYPOINT": "demo_gpu_pack.tool:execute",
        "CUSTOMCODE_OUTPUT_PREFIX": "s3://bucket/out",
        "HONUA_BASE_URL": "https://honua.example.test",
        "HONUA_JOB_TOKEN": "a" * 64,
        "HONUA_JOB_ID": "job-gpu-1",
        "HONUA_JOB_ATTEMPT": "1",
        "HONUA_MODEL_WEIGHTS_ARTIFACT": "clay-v1.5.ckpt",
        "HONUA_MODEL_WEIGHTS_SHA256": weights_sha,
    }

    code = harness.run(
        env=env,
        workdir=workdir,
        models_dir=models_dir,
        baked_pack_root=pack_root,
        client_factory=lambda _u, _t: object(),
        uploader_factory=lambda _p: uploader,
        weights_fn=lambda **kw: stage_model_weights(**kw, opener=fake_opener),
        clone_fn=fail_clone,
        restore_fn=fail_restore,
        strip_env=False,
    )

    assert code == harness.EXIT_OK
    assert not clone_called and not restore_called
    assert seen_requests == [
        ("https://honua.example.test/api/geoprocessing/jobs/job-gpu-1/attempts/1/weights/clay-v1.5.ckpt", "a" * 64)
    ]
    uploaded_names = [name for name, _ in uploader.uploaded]
    assert "summary.json" in uploaded_names
    assert EVENTS_FILE_NAME in uploaded_names
    events = list(read_events(workdir / EVENTS_FILE_NAME))
    phases = [e.get("phase") for e in events if e.get("kind") == "phase"]
    assert "models" in phases


def test_baked_mode_rejects_entrypoint_escaping_baked_root(tmp_path: Path) -> None:
    pack_root = tmp_path / "empty_packs"
    pack_root.mkdir()
    uploader = _FakeUploader("s3://bucket/out")
    env = {
        "CUSTOMCODE_SOURCE_MODE": "baked",
        "CUSTOMCODE_ENTRYPOINT": "json:dumps",
        "CUSTOMCODE_OUTPUT_PREFIX": "s3://bucket/out",
        "HONUA_BASE_URL": "https://honua.example.test",
        "HONUA_JOB_TOKEN": "a" * 64,
        "HONUA_JOB_ID": "job-gpu-escape",
        "HONUA_JOB_ATTEMPT": "1",
    }

    code = harness.run(
        env=env,
        workdir=tmp_path / "out",
        baked_pack_root=pack_root,
        client_factory=lambda _u, _t: object(),
        uploader_factory=lambda _p: uploader,
        strip_env=False,
    )
    assert code == harness.EXIT_HARNESS_ERROR


def test_weights_sha256_mismatch_fails_closed(tmp_path: Path) -> None:
    with pytest.raises(WeightsFetchError, match="digest mismatch"):
        stage_model_weights(
            base_url="https://honua.example.test",
            job_token="b" * 64,
            job_id="job-1",
            attempt="1",
            artifact_id="clay-v1.5.ckpt",
            expected_sha256="sha256:" + "0" * 64,
            models_dir=tmp_path / "models",
            opener=lambda _req, timeout=180: _FakeResponse(b"tampered-bytes"),
        )
    assert not (tmp_path / "models" / "clay-v1.5.ckpt").exists()


def test_jobspec_rejects_weights_without_valid_sha256() -> None:
    with pytest.raises(JobSpecError, match="HONUA_MODEL_WEIGHTS_SHA256"):
        load_job_spec(
            {
                "CUSTOMCODE_SOURCE_MODE": "baked",
                "CUSTOMCODE_ENTRYPOINT": "packs.wildfire_burn_impact.tool:execute",
                "CUSTOMCODE_OUTPUT_PREFIX": "s3://bucket/out",
                "HONUA_BASE_URL": "https://honua.example.test",
                "HONUA_JOB_TOKEN": "a" * 64,
                "HONUA_MODEL_WEIGHTS_ARTIFACT": "clay-v1.5.ckpt",
            }
        )


def test_weights_retries_on_409_and_503_before_succeeding(tmp_path: Path) -> None:
    weights_bytes = b"retry-weights-payload"
    weights_sha = "sha256:" + hashlib.sha256(weights_bytes).hexdigest()
    attempts = 0
    sleeps: list[float] = []

    def flaky_opener(_req: Any, timeout: float = 180) -> _FakeResponse:
        nonlocal attempts
        attempts += 1
        if attempts == 1:
            return _FakeResponse(b"conflict", status=409)
        if attempts == 2:
            return _FakeResponse(b"unavailable", status=503)
        return _FakeResponse(weights_bytes, status=200)

    dest = stage_model_weights(
        base_url="https://honua.example.test",
        job_token="c" * 64,
        job_id="job-retry-1",
        attempt="1",
        artifact_id="clay-v1.5.ckpt",
        expected_sha256=weights_sha,
        models_dir=tmp_path / "models",
        opener=flaky_opener,
        retry_delays=(0.01, 0.02, 0.03),
        sleep_fn=sleeps.append,
    )
    assert dest.read_bytes() == weights_bytes
    assert attempts == 3
    assert sleeps == [0.01, 0.02]


def test_weights_presigned_redirect_strips_api_key_and_supports_range_resume(tmp_path: Path) -> None:
    weights_bytes = b"0123456789abcdefghijklmnopqrstuvwxyz"
    weights_sha = "sha256:" + hashlib.sha256(weights_bytes).hexdigest()
    seen: list[tuple[str, str | None, str | None]] = []

    class _HeaderResponse(_FakeResponse):
        def __init__(self, payload: bytes, status: int = 200, headers: dict[str, str] | None = None, fail_after: int | None = None) -> None:
            super().__init__(payload, status=status)
            self.headers = headers or {}
            self._fail_after = fail_after
            self._sent = 0

        def read(self, size: int = -1) -> bytes:
            if self._fail_after is not None and self._sent >= self._fail_after:
                raise TimeoutError("simulated mid-stream drop")
            chunk = super().read(self._fail_after - self._sent if self._fail_after is not None else size)
            self._sent += len(chunk)
            return chunk

    s3_calls = 0

    def opener(req: Any, timeout: float = 180) -> _HeaderResponse:
        nonlocal s3_calls
        seen.append((req.full_url, req.get_header("X-api-key"), req.get_header("Range")))
        if "honua.example.test" in req.full_url:
            return _HeaderResponse(
                b"",
                status=302,
                headers={"Location": "https://weights-bucket.s3.us-west-2.amazonaws.com/models/clay.ckpt?X-Amz-Signature=abc"},
            )
        s3_calls += 1
        if s3_calls == 1:
            return _HeaderResponse(weights_bytes, status=200, fail_after=10)
        assert req.get_header("Range") == "bytes=10-"
        return _HeaderResponse(weights_bytes[10:], status=206)

    dest = stage_model_weights(
        base_url="https://honua.example.test",
        job_token="d" * 64,
        job_id="job-s3-1",
        attempt="1",
        artifact_id="clay-v1.5.ckpt",
        expected_sha256=weights_sha,
        models_dir=tmp_path / "models",
        opener=opener,
        retry_delays=(0.01, 0.02),
        sleep_fn=lambda _: None,
    )

    assert dest.read_bytes() == weights_bytes
    assert seen[0][1] == "d" * 64
    # X-Api-Key MUST NOT be forwarded to the S3 pre-signed URL; retry refreshes via the broker.
    assert seen[1][1] is None
    assert "honua.example.test" in seen[2][0]
    assert seen[2][1] == "d" * 64
    assert seen[3][1] is None
    assert seen[3][2] == "bytes=10-"


def test_loader_rejects_external_module_before_executing_top_level_code(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    from honua_customcode_harness.loader import EntrypointError, load_entrypoint

    baked_root = tmp_path / "baked"
    baked_root.mkdir()
    outside_root = tmp_path / "outside"
    outside_root.mkdir()
    marker = tmp_path / "pwned.txt"
    (outside_root / "evil_mod.py").write_text(
        f"from pathlib import Path\nPath({str(marker)!r}).write_text('ran', encoding='utf-8')\ndef execute(ctx): pass\n",
        encoding="utf-8",
    )
    monkeypatch.syspath_prepend(str(outside_root))

    with pytest.raises(EntrypointError, match="resolved outside"):
        load_entrypoint(baked_root, "evil_mod:execute", require_under_root=True)

    assert not marker.exists(), "top-level code outside baked_root must NEVER execute before root verification"
