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
