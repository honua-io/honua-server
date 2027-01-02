"""End-to-end harness flow, fully offline (fake git/pip/SDK/uploader)."""

from __future__ import annotations

import json
import os

from honua_customcode_harness.harness import (
    EXIT_HARNESS_ERROR,
    EXIT_OK,
    EXIT_TOOL_FAILED,
    run,
)

GOOD_SHA = "d" * 40
NL = chr(10)


class FakeClient:
    def __init__(self) -> None:
        self.closed = False

    def close(self) -> None:
        self.closed = True


class FakeUploader:
    instances: list["FakeUploader"] = []

    def __init__(self, output_prefix: str) -> None:
        self.output_prefix = output_prefix
        self.uploaded: list = []
        FakeUploader.instances.append(self)

    def upload(self, artifacts):
        from honua_customcode_harness.upload import UploadResult

        results = []
        for a in artifacts:
            self.uploaded.append(a)
            results.append(UploadResult(a.name, f"{self.output_prefix}/{a.name}", a.size_bytes))
        return results


def _env(tmp_path, entrypoint="tool:execute", params=None):
    return {
        "HONUA_BASE_URL": "https://api.honua.test",
        "HONUA_JOB_TOKEN": "scoped-token",
        "AWS_CONTAINER_CREDENTIALS_RELATIVE_URI": "/v2/creds",
        "CUSTOMCODE_REPO_URL": "https://github.com/acme/tool.git",
        "CUSTOMCODE_GIT_REF": GOOD_SHA,
        "CUSTOMCODE_ENTRYPOINT": entrypoint,
        "CUSTOMCODE_OUTPUT_PREFIX": "s3://bucket/jobs/1",
        "CUSTOMCODE_PARAMS_JSON": json.dumps(params or {}),
    }


def _make_clone_fn(tool_body: str):
    def clone_fn(repo_url, git_ref, dest):
        dest.mkdir(parents=True, exist_ok=True)
        (dest / "tool.py").write_text(tool_body, encoding="utf-8")
        return dest

    return clone_fn


def test_e2e_success_uploads_artifact(tmp_path) -> None:
    FakeUploader.instances.clear()
    tool = (
        "from honua_customcode_harness import GpResult\n"
        "def execute(context):\n"
        "    p = context.workdir / 'r.txt'\n"
        "    p.write_text('result')\n"
        "    context.output.add_artifact('r.txt', p)\n"
        "    context.progress.report(100, 'done')\n"
        "    return GpResult.succeeded('ok')\n"
    )
    rc = run(
        env=_env(tmp_path),
        source_root=tmp_path / "src",
        workdir=tmp_path / "out",
        client_factory=lambda b, t: FakeClient(),
        uploader_factory=FakeUploader,
        clone_fn=_make_clone_fn(tool),
        restore_fn=lambda root, manifest: None,
    )
    assert rc == EXIT_OK
    assert len(FakeUploader.instances) == 1
    uploaded = FakeUploader.instances[0].uploaded
    assert [a.name for a in uploaded] == ["r.txt", "honua-events.v1.jsonl"]
    events = [json.loads(line) for line in uploaded[1].path.read_text(encoding="utf-8").splitlines()]
    assert any(e["kind"] == "progress" and e["percent"] == 100 and e["phase"] == "done" for e in events)
    assert any(e["kind"] == "artifact" and e["artifact"]["name"] == "r.txt" for e in events)
    assert events[-1]["kind"] == "terminal" and events[-1]["status"] == "succeeded" and events[-1]["exitCode"] == 0
    assert all(e["v"] == 1 and e["attempt"] == "1" for e in events)


def test_e2e_events_path_and_attempt_come_from_env(tmp_path) -> None:
    FakeUploader.instances.clear()
    tool = "from honua_customcode_harness import GpResult" + NL + "def execute(context):" + NL + "    return GpResult.succeeded()" + NL
    env = {**_env(tmp_path), "CUSTOMCODE_EVENTS_PATH": str(tmp_path / "evidence" / "ev.jsonl"), "AWS_BATCH_JOB_ATTEMPT": "3"}
    rc = run(env=env, source_root=tmp_path / "src", workdir=tmp_path / "out", client_factory=lambda b, t: FakeClient(),
             uploader_factory=FakeUploader, clone_fn=_make_clone_fn(tool), restore_fn=lambda root, manifest: None)
    assert rc == EXIT_OK
    events = [json.loads(line) for line in (tmp_path / "evidence" / "ev.jsonl").read_text(encoding="utf-8").splitlines()]
    assert events and all(e["attempt"] == "3" for e in events)
    assert [e["phase"] for e in events if e["kind"] == "phase"] == ["inputs", "source", "client", "dependencies", "execute", "upload"]


def test_e2e_tool_failure_uploads_failure_and_terminal_journal(tmp_path) -> None:
    FakeUploader.instances.clear()
    tool = "from honua_customcode_harness import GpResult" + NL + "def execute(context):" + NL + "    raise ValueError('broken')" + NL
    rc = run(env=_env(tmp_path), source_root=tmp_path / "src", workdir=tmp_path / "out", client_factory=lambda b, t: FakeClient(),
             uploader_factory=FakeUploader, clone_fn=_make_clone_fn(tool), restore_fn=lambda root, manifest: None)
    assert rc == EXIT_TOOL_FAILED
    assert len(FakeUploader.instances) == 1
    assert any(a.name == "honua-events.v1.jsonl" for a in FakeUploader.instances[0].uploaded)
    events = [json.loads(line) for line in (tmp_path / "out" / "honua-events.v1.jsonl").read_text(encoding="utf-8").splitlines()]
    assert events[-2]["kind"] == "failure" and events[-2]["error"]["type"] == "ValueError"
    assert events[-1]["kind"] == "terminal" and events[-1]["status"] == "failed" and events[-1]["phase"] == "execute"


def test_e2e_strips_credentials_before_deps_restore(tmp_path, monkeypatch) -> None:
    for key, value in _env(tmp_path).items():
        monkeypatch.setenv(key, value)
    seen_env: dict[str, bool] = {}

    def spy_restore(root, manifest):
        seen_env["token"] = "HONUA_JOB_TOKEN" in os.environ
        seen_env["imds"] = "AWS_CONTAINER_CREDENTIALS_RELATIVE_URI" in os.environ
        return None

    tool = "from honua_customcode_harness import GpResult" + NL + "def execute(context):" + NL + "    return GpResult.succeeded()" + NL
    rc = run(
        env=None,
        source_root=tmp_path / "src",
        workdir=tmp_path / "out",
        client_factory=lambda b, t: FakeClient(),
        uploader_factory=FakeUploader,
        clone_fn=_make_clone_fn(tool),
        restore_fn=spy_restore,
    )
    assert rc == EXIT_OK
    assert seen_env == {"token": False, "imds": False}


def test_e2e_strips_credentials_before_user_code(tmp_path, monkeypatch) -> None:
    # Real os.environ carries the full job spec + token + IMDS var; the tool
    # must not see the token or the IMDS var after the strip.
    for key, value in _env(tmp_path).items():
        monkeypatch.setenv(key, value)
    tool = (
        "import os\n"
        "from honua_customcode_harness import GpResult\n"
        "def execute(context):\n"
        "    if 'HONUA_JOB_TOKEN' in os.environ:\n"
        "        return GpResult.failed('token leaked')\n"
        "    if 'AWS_CONTAINER_CREDENTIALS_RELATIVE_URI' in os.environ:\n"
        "        return GpResult.failed('imds leaked')\n"
        "    return GpResult.succeeded('clean')\n"
    )
    rc = run(
        env=None,  # use real os.environ so the strip is observable
        source_root=tmp_path / "src",
        workdir=tmp_path / "out",
        client_factory=lambda b, t: FakeClient(),
        uploader_factory=FakeUploader,
        clone_fn=_make_clone_fn(tool),
        restore_fn=lambda root, manifest: None,
    )
    assert rc == EXIT_OK
    # And after the run the token + IMDS var are gone from the process env.
    assert "HONUA_JOB_TOKEN" not in os.environ
    assert "AWS_CONTAINER_CREDENTIALS_RELATIVE_URI" not in os.environ


def test_e2e_tool_failure_maps_to_exit_1(tmp_path) -> None:
    tool = (
        "from honua_customcode_harness import GpResult\n"
        "def execute(context):\n"
        "    return GpResult.failed('boom')\n"
    )
    rc = run(
        env=_env(tmp_path),
        source_root=tmp_path / "src",
        workdir=tmp_path / "out",
        client_factory=lambda b, t: FakeClient(),
        uploader_factory=FakeUploader,
        clone_fn=_make_clone_fn(tool),
        restore_fn=lambda root, manifest: None,
    )
    assert rc == EXIT_TOOL_FAILED


def test_e2e_tool_exception_maps_to_exit_1(tmp_path) -> None:
    tool = (
        "def execute(context):\n"
        "    raise RuntimeError('kaboom')\n"
    )
    rc = run(
        env=_env(tmp_path),
        source_root=tmp_path / "src",
        workdir=tmp_path / "out",
        client_factory=lambda b, t: FakeClient(),
        uploader_factory=FakeUploader,
        clone_fn=_make_clone_fn(tool),
        restore_fn=lambda root, manifest: None,
    )
    assert rc == EXIT_TOOL_FAILED


def test_e2e_bad_git_ref_is_harness_error(tmp_path) -> None:
    env = _env(tmp_path)
    env["CUSTOMCODE_GIT_REF"] = "main"
    rc = run(
        env=env,
        source_root=tmp_path / "src",
        workdir=tmp_path / "out",
        client_factory=lambda b, t: FakeClient(),
        uploader_factory=FakeUploader,
        clone_fn=_make_clone_fn("def execute(c): pass"),
        restore_fn=lambda root, manifest: None,
    )
    assert rc == EXIT_HARNESS_ERROR


def test_e2e_closes_client(tmp_path) -> None:
    client = FakeClient()
    tool = (
        "from honua_customcode_harness import GpResult\n"
        "def execute(context):\n"
        "    return GpResult.succeeded()\n"
    )
    run(
        env=_env(tmp_path),
        source_root=tmp_path / "src",
        workdir=tmp_path / "out",
        client_factory=lambda b, t: client,
        uploader_factory=FakeUploader,
        clone_fn=_make_clone_fn(tool),
        restore_fn=lambda root, manifest: None,
    )
    assert client.closed is True


def test_missing_final_journal_cannot_report_success(tmp_path):
    class RefusingJournal(FakeUploader):
        def upload(self, artifacts):
            if any(item.name == "honua-events.v1.jsonl" for item in artifacts):
                raise RuntimeError("broker unavailable")
            return super().upload(artifacts)
    tool = "from honua_customcode_harness import GpResult\ndef execute(context):\n    return GpResult.succeeded()\n"
    assert run(env=_env(tmp_path), source_root=tmp_path / "src", workdir=tmp_path / "out",
               client_factory=lambda b, t: FakeClient(), uploader_factory=RefusingJournal,
               clone_fn=_make_clone_fn(tool), restore_fn=lambda root, manifest: None) == EXIT_HARNESS_ERROR


def test_expired_queue_budget_refuses_source_before_user_code(tmp_path):
    def must_not_clone(*args):
        raise AssertionError("user source must not run after queue deadline")
    assert run(env={**_env(tmp_path), "HONUA_JOB_START_DEADLINE": "1"}, source_root=tmp_path / "src",
               workdir=tmp_path / "out", client_factory=lambda b, t: FakeClient(), uploader_factory=FakeUploader,
               clone_fn=must_not_clone, restore_fn=lambda root, manifest: None) == EXIT_HARNESS_ERROR


def _redemption_env(tmp_path):
    env = _env(tmp_path)
    del env["HONUA_JOB_TOKEN"]
    env.update({"HONUA_JOB_REDEMPTION_CODE": "c" * 64, "HONUA_JOB_ID": "job-1", "HONUA_JOB_ATTEMPT": "1"})
    return env


def test_e2e_redeems_code_once_and_builds_client_from_capability(tmp_path, monkeypatch) -> None:
    from honua_customcode_harness import redeem
    calls = []
    seen_tokens = []

    def redeem_fn(target, code):
        calls.append((target, code))
        return "a" * 64

    monkeypatch.setattr(redeem, "redeem_capability", redeem_fn)

    def client_factory(base_url, token):
        seen_tokens.append(token)
        return FakeClient()

    rc = run(
        env=_redemption_env(tmp_path),
        source_root=tmp_path / "src",
        workdir=tmp_path / "out",
        client_factory=client_factory,
        uploader_factory=FakeUploader,
        clone_fn=_make_clone_fn("def execute(context):\n    return None\n"),
        restore_fn=lambda root, manifest: None,
        strip_env=False,
    )

    assert rc == EXIT_OK
    assert calls == [(redeem.RedemptionTarget("https://api.honua.test", "job-1", "1"), "c" * 64)]
    assert seen_tokens == ["a" * 64]


def test_e2e_refused_redemption_never_fetches_or_runs_source(tmp_path, monkeypatch) -> None:
    from honua_customcode_harness import redeem

    cloned = []

    def redeem_fn(*_args):
        raise redeem.RedemptionError("Job capability redemption refused (HTTP 401).")

    monkeypatch.setattr(redeem, "redeem_capability", redeem_fn)

    rc = run(
        env=_redemption_env(tmp_path),
        source_root=tmp_path / "src",
        workdir=tmp_path / "out",
        client_factory=lambda b, t: FakeClient(),
        uploader_factory=FakeUploader,
        clone_fn=lambda *args: cloned.append(args),
        restore_fn=lambda root, manifest: None,
        strip_env=False,
    )

    assert rc == EXIT_HARNESS_ERROR
    assert cloned == []


def test_e2e_sys_exit_zero_fails_job_and_skips_upload(tmp_path) -> None:
    FakeUploader.instances.clear()
    tool = (
        "import sys\n\n"
        "def execute(context):\n"
        "    p = context.workdir / 'r.txt'\n"
        "    p.write_text('partial')\n"
        "    context.output.add_artifact('r.txt', p)\n"
        "    sys.exit(0)\n"
    )

    rc = run(
        env=_env(tmp_path),
        source_root=tmp_path / "src",
        workdir=tmp_path / "out",
        client_factory=lambda b, t: FakeClient(),
        uploader_factory=FakeUploader,
        clone_fn=_make_clone_fn(tool),
        restore_fn=lambda root, manifest: None,
        strip_env=False,
    )

    assert rc == EXIT_TOOL_FAILED
    assert len(FakeUploader.instances) == 1
    assert [a.name for a in FakeUploader.instances[0].uploaded] == ["honua-events.v1.jsonl"]
    events = [json.loads(line) for line in (tmp_path / "out" / "honua-events.v1.jsonl").read_text(encoding="utf-8").splitlines()]
    assert events[-2]["kind"] == "failure" and events[-2]["error"]["type"] == "SystemExit"
    assert events[-1]["kind"] == "terminal" and events[-1]["status"] == "failed" and events[-1]["phase"] == "execute"


def test_e2e_cancellation_during_clone_skips_restore_and_execute(tmp_path) -> None:
    import signal

    from honua_customcode_harness.harness import EXIT_CANCELLED

    FakeUploader.instances.clear()
    called: list[str] = []

    def clone_fn(_repo_url, _git_ref, dest):
        dest.mkdir(parents=True, exist_ok=True)
        (dest / "tool.py").write_text(
            "def execute(context):\n"
            "    (context.workdir / 'ran').write_text('yes')\n",
            encoding="utf-8",
        )
        signal.raise_signal(signal.SIGTERM)
        return dest

    def restore_fn(_root, _manifest):
        called.append("restore")
        return None

    rc = run(
        env=_env(tmp_path),
        source_root=tmp_path / "src",
        workdir=tmp_path / "out",
        client_factory=lambda b, t: FakeClient(),
        uploader_factory=FakeUploader,
        clone_fn=clone_fn,
        restore_fn=restore_fn,
        strip_env=False,
    )

    assert rc == EXIT_CANCELLED
    assert called == []
    assert not (tmp_path / "out" / "ran").exists()
    events = [json.loads(line) for line in (tmp_path / "out" / "honua-events.v1.jsonl").read_text(encoding="utf-8").splitlines()]
    assert events[-1]["kind"] == "terminal" and events[-1]["status"] == "cancelled" and events[-1]["exitCode"] == EXIT_CANCELLED
    assert events[-1]["phase"] == "source"


def test_e2e_cancellation_before_execute_never_calls_tool(tmp_path) -> None:
    import signal

    from honua_customcode_harness.harness import EXIT_CANCELLED

    FakeUploader.instances.clear()
    client = FakeClient()

    def restore_fn(_root, _manifest):
        signal.raise_signal(signal.SIGTERM)
        return None

    tool = (
        "def execute(context):\n"
        "    (context.workdir / 'ran').write_text('yes')\n"
    )
    rc = run(
        env=_env(tmp_path),
        source_root=tmp_path / "src",
        workdir=tmp_path / "out",
        client_factory=lambda b, t: client,
        uploader_factory=FakeUploader,
        clone_fn=_make_clone_fn(tool),
        restore_fn=restore_fn,
        strip_env=False,
    )

    assert rc == EXIT_CANCELLED
    assert not (tmp_path / "out" / "ran").exists()
    events = [json.loads(line) for line in (tmp_path / "out" / "honua-events.v1.jsonl").read_text(encoding="utf-8").splitlines()]
    assert events[-1]["kind"] == "terminal" and events[-1]["status"] == "cancelled" and events[-1]["exitCode"] == EXIT_CANCELLED


def test_e2e_cancellation_during_weights_never_calls_tool(tmp_path) -> None:
    import signal

    from honua_customcode_harness.harness import EXIT_CANCELLED

    FakeUploader.instances.clear()

    def weights_fn(**_kwargs):
        signal.raise_signal(signal.SIGTERM)
        return tmp_path / "weights.bin"

    env = {
        **_env(tmp_path),
        "HONUA_MODEL_WEIGHTS_ARTIFACT": "model.pt",
        "HONUA_MODEL_WEIGHTS_SHA256": "sha256:" + "0" * 64,
    }
    tool = (
        "def execute(context):\n"
        "    (context.workdir / 'ran').write_text('yes')\n"
    )
    rc = run(
        env=env,
        source_root=tmp_path / "src",
        workdir=tmp_path / "out",
        client_factory=lambda b, t: FakeClient(),
        uploader_factory=FakeUploader,
        weights_fn=weights_fn,
        clone_fn=_make_clone_fn(tool),
        restore_fn=lambda root, manifest: None,
        strip_env=False,
    )

    assert rc == EXIT_CANCELLED
    assert not (tmp_path / "out" / "ran").exists()
    events = [json.loads(line) for line in (tmp_path / "out" / "honua-events.v1.jsonl").read_text(encoding="utf-8").splitlines()]
    assert events[-1]["kind"] == "terminal" and events[-1]["status"] == "cancelled" and events[-1]["exitCode"] == EXIT_CANCELLED
    assert events[-1]["phase"] == "models"


def test_e2e_cancellation_during_load_never_calls_tool_and_closes_client(tmp_path) -> None:
    import signal

    from honua_customcode_harness.harness import EXIT_CANCELLED

    FakeUploader.instances.clear()
    client = FakeClient()
    tool = (
        "import os, signal\n"
        "signal.raise_signal(signal.SIGTERM)\n"
        "def execute(context):\n"
        "    (context.workdir / 'ran').write_text('yes')\n"
    )
    rc = run(
        env=_env(tmp_path),
        source_root=tmp_path / "src",
        workdir=tmp_path / "out",
        client_factory=lambda b, t: client,
        uploader_factory=FakeUploader,
        clone_fn=_make_clone_fn(tool),
        restore_fn=lambda root, manifest: None,
        strip_env=False,
    )

    assert rc == EXIT_CANCELLED
    assert client.closed is True
    assert not (tmp_path / "out" / "ran").exists()
    events = [json.loads(line) for line in (tmp_path / "out" / "honua-events.v1.jsonl").read_text(encoding="utf-8").splitlines()]
    assert events[-1]["kind"] == "terminal" and events[-1]["status"] == "cancelled" and events[-1]["exitCode"] == EXIT_CANCELLED
    assert events[-1]["phase"] == "execute"
