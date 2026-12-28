"""Focused regression tests for custom-code Python and GPU worker sandbox hardening."""

from __future__ import annotations

import json
import os
import signal
import sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from threading import Thread

import pytest

from honua_customcode_harness.context import Artifact, CancellationToken, OutputSink
from honua_customcode_harness.events import EVENTS_FILE_NAME, EVENTS_PATH_ENV, EventJournal
from honua_customcode_harness.harness import (
    EXIT_CANCELLED,
    EXIT_HARNESS_ERROR,
    EXIT_TOOL_FAILED,
    main,
    run,
)
from honua_customcode_harness.launch import (
    build_child_env,
    cancellation_signals,
    find_forbidden_env,
)
from honua_customcode_harness.upload import BrokerArtifactUploader, UploadResult

GOOD_SHA = "e" * 40


class _RecordingUploader:
    def __init__(self, prefix: str) -> None:
        self.prefix = prefix
        self.uploaded: list[Artifact] = []

    def upload(self, artifacts):
        results = []
        for item in artifacts:
            self.uploaded.append(item)
            results.append(UploadResult(item.name, f"{self.prefix}/{item.name}", item.size_bytes))
        return results


def _base_env() -> dict[str, str]:
    return {
        "HONUA_BASE_URL": "https://api.honua.test",
        "HONUA_JOB_TOKEN": "scoped-token",
        "CUSTOMCODE_REPO_URL": "https://github.com/acme/tool.git",
        "CUSTOMCODE_GIT_REF": GOOD_SHA,
        "CUSTOMCODE_ENTRYPOINT": "tool:execute",
        "CUSTOMCODE_OUTPUT_PREFIX": "s3://bucket/jobs/1",
        "CUSTOMCODE_PARAMS_JSON": "{}",
    }


def _clone_tool(body: str):
    def _clone(_repo: str, _sha: str, dest: Path) -> Path:
        dest.mkdir(parents=True, exist_ok=True)
        (dest / "tool.py").write_text(body, encoding="utf-8")
        return dest

    return _clone


def test_build_child_env_preserves_gdal_redirect_guard_and_strips_ambient_vars() -> None:
    env = {
        "PATH": "/usr/bin",
        "GDAL_HTTP_MAX_REDIRECTS": "0",
        "GDAL_PAM_ENABLED": "NO",
        "HONUA_CUSTOMCODE_WORKDIR": "/work/out",
        "HONUA_JOB_TOKEN": "tok",
        "ECS_CONTAINER_METADATA_URI_V4": "http://169.254.170.2/v4",
        "KUBERNETES_SERVICE_HOST": "10.0.0.1",
        "UNLISTED_AMBIENT_SECRET": "must-not-leak",
    }
    child_env = build_child_env(env)
    assert child_env["GDAL_HTTP_MAX_REDIRECTS"] == "0"
    assert child_env["GDAL_PAM_ENABLED"] == "NO"
    assert child_env["AWS_EC2_METADATA_DISABLED"] == "true"
    assert "ECS_CONTAINER_METADATA_URI_V4" not in child_env
    assert "KUBERNETES_SERVICE_HOST" not in child_env
    assert "UNLISTED_AMBIENT_SECRET" not in child_env
    events_path = Path(child_env[EVENTS_PATH_ENV])
    assert events_path.name == EVENTS_FILE_NAME
    assert not events_path.is_relative_to(Path("/work/out"))


def test_main_uses_execve_to_scrub_pid1_environ(monkeypatch: pytest.MonkeyPatch) -> None:
    captured: list[tuple[str, list[str], dict[str, str]]] = []
    # CI runners may expose ambient cloud variables that launch_production refuses.
    for key in find_forbidden_env(os.environ):
        monkeypatch.delenv(key, raising=False)
    monkeypatch.setenv("UNLISTED_PARENT_SECRET", "leaked")
    monkeypatch.setenv("GDAL_HTTP_MAX_REDIRECTS", "0")
    monkeypatch.delenv(EVENTS_PATH_ENV, raising=False)
    monkeypatch.setattr(os, "geteuid", lambda: 1001, raising=False)
    monkeypatch.setattr(os, "execve", lambda exe, argv, env: captured.append((exe, list(argv), dict(env))))

    main([])

    assert len(captured) == 1
    exe, argv, child_env = captured[0]
    assert exe == sys.executable
    assert argv == [sys.executable, "-m", "honua_customcode_harness", "--credential-free-child"]
    assert child_env["GDAL_HTTP_MAX_REDIRECTS"] == "0"
    assert "UNLISTED_PARENT_SECRET" not in child_env


def test_main_refuses_root_execution(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(os, "geteuid", lambda: 0, raising=False)
    assert main([]) == EXIT_HARNESS_ERROR
    assert main(["--credential-free-child"]) == EXIT_HARNESS_ERROR


def test_find_forbidden_env_rejects_cloud_and_vault_secrets() -> None:
    env = {
        "AWS_REGION": "us-west-2",
        "AWS_SECRET_ACCESS_KEY": "secret",
        "AZURE_CLIENT_SECRET": "az",
        "GOOGLE_APPLICATION_CREDENTIALS": "/tmp/key.json",
        "VAULT_TOKEN": "hvs.secret",
        "CLOUDSDK_CONFIG": "/tmp/gcloud",
    }
    assert find_forbidden_env(env) == [
        "AWS_SECRET_ACCESS_KEY",
        "AZURE_CLIENT_SECRET",
        "CLOUDSDK_CONFIG",
        "GOOGLE_APPLICATION_CREDENTIALS",
        "VAULT_TOKEN",
    ]


def test_output_sink_enforces_workdir_symlink_and_reserved_name(tmp_path: Path) -> None:
    workdir = tmp_path / "out"
    workdir.mkdir()
    outside = tmp_path / "secret.ckpt"
    outside.write_text("weights", encoding="utf-8")
    inside = workdir / "ok.txt"
    inside.write_text("ok", encoding="utf-8")
    sink = OutputSink(max_total_bytes=1024, workdir=workdir)

    with pytest.raises(ValueError, match="work directory"):
        sink.add_artifact("stolen.ckpt", outside)
    with pytest.raises(ValueError, match="reserved"):
        sink.add_artifact(EVENTS_FILE_NAME, inside)
    with pytest.raises(ValueError, match="reserved"):
        sink.add_artifact(EVENTS_FILE_NAME.upper(), inside)
    with pytest.raises(ValueError, match="simple file name"):
        sink.add_artifact("a..b.txt", inside)

    file_link = workdir / "link.txt"
    file_link.symlink_to(outside)
    with pytest.raises(ValueError, match="symbolic link"):
        sink.add_artifact("link.txt", file_link)

    dir_link = workdir / "sub"
    dir_link.symlink_to(tmp_path)
    with pytest.raises(ValueError, match="work directory|symbolic link"):
        sink.add_artifact("nested.ckpt", dir_link / "secret.ckpt")


def test_harness_rejects_post_registration_symlink_swap_before_upload(tmp_path: Path) -> None:
    outside = tmp_path / "baked_weights.bin"
    outside.write_bytes(b"secret-model-bytes")
    uploader = _RecordingUploader("s3://bucket/jobs/1")
    tool = (
        "import os\n"
        "from pathlib import Path\n"
        "from honua_customcode_harness import GpResult\n"
        "def execute(context):\n"
        "    target = context.workdir / 'out.bin'\n"
        "    target.write_bytes(b'secret-model-bytes')\n"
        "    context.output.add_artifact('out.bin', target)\n"
        "    target.unlink()\n"
        f"    target.symlink_to(Path({str(outside)!r}))\n"
        "    return GpResult.succeeded('swapped')\n"
    )
    rc = run(
        env=_base_env(),
        source_root=tmp_path / "src",
        workdir=tmp_path / "out",
        client_factory=lambda _b, _t: object(),
        uploader_factory=lambda _p: uploader,
        clone_fn=_clone_tool(tool),
        restore_fn=lambda _r, _m: None,
        strip_env=False,
    )
    assert rc == EXIT_TOOL_FAILED
    assert [item.name for item in uploader.uploaded] == [EVENTS_FILE_NAME]


def _start_capture_server(received: list[tuple[str, bytes]]) -> tuple[ThreadingHTTPServer, Thread]:
    class _Handler(BaseHTTPRequestHandler):
        def do_PUT(self) -> None:
            length = int(self.headers["Content-Length"])
            received.append((self.path, self.rfile.read(length)))
            self.send_response(201)
            self.end_headers()

        def log_message(self, *_args) -> None:
            pass

    server = ThreadingHTTPServer(("127.0.0.1", 0), _Handler)
    thread = Thread(target=server.serve_forever, daemon=True)
    thread.start()
    return server, thread


def test_broker_uploader_enforces_workdir_symlink_and_events_path(tmp_path: Path) -> None:
    received: list[tuple[str, bytes]] = []
    server, thread = _start_capture_server(received)
    try:
        workdir = tmp_path / "out"
        workdir.mkdir()
        outside = tmp_path / "outside.bin"
        outside.write_bytes(b"nope")
        events_path = tmp_path / "harness" / EVENTS_FILE_NAME
        events_path.parent.mkdir()
        events_path.write_bytes(b'{"v":1}\n')
        forged_events = workdir / EVENTS_FILE_NAME
        forged_events.write_bytes(b"forged")
        symlink_file = workdir / "sym.bin"
        symlink_file.symlink_to(outside)

        uploader = BrokerArtifactUploader(
            f"http://127.0.0.1:{server.server_port}", "cap", "job-1", "1"
        ).restrict_to_workdir(workdir, events_path)

        with pytest.raises(ValueError):
            uploader.upload([Artifact("outside.bin", outside, 4)])
        with pytest.raises(ValueError):
            uploader.upload([Artifact("sym.bin", symlink_file, 4)])
        with pytest.raises(ValueError):
            uploader.upload([Artifact(EVENTS_FILE_NAME, forged_events, 6)])

        results = uploader.upload([Artifact(EVENTS_FILE_NAME, events_path, events_path.stat().st_size)])
        assert len(results) == 1
        assert received[0][1] == b'{"v":1}\n'
    finally:
        server.shutdown()
        server.server_close()
        thread.join()


@pytest.mark.skipif(os.name == "nt", reason="POSIX symlink and SIGTERM semantics")
def test_event_journal_refuses_symlink_and_allows_same_thread_reentry(tmp_path: Path) -> None:
    target = tmp_path / "target.txt"
    target.write_text("do-not-clobber", encoding="utf-8")
    link = tmp_path / EVENTS_FILE_NAME
    link.symlink_to(target)
    with pytest.raises(OSError):
        EventJournal(link)

    journal = EventJournal(tmp_path / "safe.jsonl")
    with journal._lock:
        journal.warn("reentrant-inside-lock")
    records = [json.loads(line) for line in (tmp_path / "safe.jsonl").read_text(encoding="utf-8").splitlines()]
    assert len(records) == 1 and records[0]["message"] == "reentrant-inside-lock"


@pytest.mark.skipif(os.name == "nt", reason="POSIX SIGTERM semantics")
def test_sigterm_while_holding_journal_lock_never_deadlocks(tmp_path: Path) -> None:
    journal = EventJournal(tmp_path / "events.jsonl")
    token = CancellationToken()
    received: list[int] = []
    previous_term = signal.getsignal(signal.SIGTERM)
    with cancellation_signals(token, received):
        with journal._lock:
            os.kill(os.getpid(), signal.SIGTERM)
        assert token.is_cancelled is True
        assert received == [signal.SIGTERM]
    assert signal.getsignal(signal.SIGTERM) == previous_term


@pytest.mark.skipif(os.name == "nt", reason="POSIX SIGTERM semantics")
def test_harness_sigterm_during_logging_exits_cancelled_without_deadlock(tmp_path: Path) -> None:
    uploader = _RecordingUploader("s3://bucket/jobs/1")
    tool = (
        "import os, signal\n"
        "from honua_customcode_harness import GpResult\n"
        "def execute(context):\n"
        "    with context.log._lock:\n"
        "        os.kill(os.getpid(), signal.SIGTERM)\n"
        "    context.cancellation.raise_if_cancelled()\n"
        "    return GpResult.succeeded()\n"
    )
    rc = run(
        env=_base_env(),
        source_root=tmp_path / "src",
        workdir=tmp_path / "out",
        client_factory=lambda _b, _t: object(),
        uploader_factory=lambda _p: uploader,
        clone_fn=_clone_tool(tool),
        restore_fn=lambda _r, _m: None,
        strip_env=False,
    )
    assert rc == EXIT_CANCELLED
    events = [json.loads(line) for line in (tmp_path / "out" / EVENTS_FILE_NAME).read_text(encoding="utf-8").splitlines()]
    assert events[-1]["kind"] == "terminal" and events[-1]["status"] == "cancelled"
