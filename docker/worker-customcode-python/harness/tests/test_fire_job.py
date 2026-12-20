"""Offline unit tests for docker/worker-nvidia-geoai/fire_job.py."""
from __future__ import annotations

import hashlib
import http.client
import importlib.util
import io
import json
import socket
import tarfile
from pathlib import Path
from typing import Any
from urllib.error import HTTPError, URLError
from urllib.request import build_opener

import pytest

_FIRE_JOB_PATH = Path(__file__).resolve().parents[3] / "worker-nvidia-geoai" / "fire_job.py"
_SPEC = importlib.util.spec_from_file_location("honua_fire_job", _FIRE_JOB_PATH)
assert _SPEC and _SPEC.loader
fire_job = importlib.util.module_from_spec(_SPEC)
_SPEC.loader.exec_module(fire_job)

_SECRET_REQ = "token=REQ-SECRET-987654"
_SECRET_PUT = "token=PUT-SECRET-555666"
_SECRET_W = "token=WTS-SECRET-111222"
_REQ_URL = f"https://example.invalid/req.json?{_SECRET_REQ}"
_PUT_URL = f"https://example.invalid/out.tar?{_SECRET_PUT}"
_W_URL = f"https://example.invalid/weights.tar?{_SECRET_W}"
_WEIGHTS_BYTES = b"fake-weights-payload"
_WEIGHTS_SHA = hashlib.sha256(_WEIGHTS_BYTES).hexdigest()


class _FakeResp:
    def __init__(self, body: bytes = b"", status: int = 200, headers: dict[str, str] | None = None) -> None:
        self._buf = io.BytesIO(body)
        self.status = status
        self.headers = headers or {}

    def read(self, n: int = -1) -> bytes:
        return self._buf.read(n)

    def getcode(self) -> int:
        return self.status

    def __enter__(self) -> "_FakeResp":
        return self

    def __exit__(self, *_: object) -> None:
        return None


class _FakeOpener:
    def __init__(self, routes: dict[str, Any]) -> None:
        self.routes = routes
        self.puts: list[tuple[str, bytes]] = []
        self.gets: list[str] = []

    def open(self, req: Any, timeout: float = 0) -> _FakeResp:
        url = req.full_url
        method = req.get_method()
        if method == "PUT":
            data = req.data.read() if hasattr(req.data, "read") else (req.data or b"")
            self.puts.append((url, data))
        else:
            self.gets.append(url)
        handler = self.routes[url]
        if isinstance(handler, Exception):
            raise handler
        return handler


def _req_json(model: str = "aifs_single_1_1") -> bytes:
    return json.dumps({"schema": "honua.nvidia.fire-weather-request/v2", "model": model}).encode("utf-8")


def _base_env(model: str = "aifs_single_1_1", *, weights: bool = True) -> dict[str, str]:
    env = {"FIRE_REQUEST_URL": _REQ_URL, "FIRE_RESULT_PUT_URL": _PUT_URL}
    if weights:
        env["FIRE_WEIGHTS_URL"] = _W_URL
        env["FIRE_WEIGHTS_SHA256"] = _WEIGHTS_SHA
    return env


def _assert_no_secrets(text: str) -> None:
    for secret in (_SECRET_REQ, _SECRET_PUT, _SECRET_W, _REQ_URL, _PUT_URL, _W_URL):
        assert secret not in text


def _make_runner(captured: dict[str, Any], env: dict[str, str], exit_code: int = 0):
    def fake_runner(*, source: Path, entrypoint: str, params: dict[str, Any],
                    inputs: dict[str, Path], output: Path) -> int:
        captured.update(
            source=source, entrypoint=entrypoint, params=params, inputs=dict(inputs),
            output=output, env_snapshot=dict(env),
        )
        run_dir = output / "run123"
        (run_dir / "artifacts").mkdir(parents=True)
        (run_dir / "work" / "model").mkdir(parents=True)
        (run_dir / "receipt.json").write_text('{"status":"ok"}\n', encoding="utf-8")
        (run_dir / "events.jsonl").write_text('{"kind":"terminal"}\n', encoding="utf-8")
        (run_dir / "artifacts" / "predictions.parquet").write_bytes(b"parquet-bytes")
        (run_dir / "work" / "model" / "aifs-single-mse-1.1.ckpt").write_bytes(b"secret-weights")
        (run_dir / "work" / "weather.grib").write_bytes(b"weather-cache")
        return exit_code
    return fake_runner


def test_fire_job_is_stdlib_and_within_line_budget() -> None:
    lines = _FIRE_JOB_PATH.read_text(encoding="utf-8").splitlines()
    assert len(lines) <= 175


def test_success_with_weights_scrubs_env_and_uploads_sanitized_tar(tmp_path: Path, capsys: pytest.CaptureFixture[str]) -> None:
    commits = tmp_path / "commits.json"
    commits.write_text('{"honua_fire":"abc","honua_nvidia_packs":"def"}\n', encoding="utf-8")
    env = _base_env()
    opener = _FakeOpener({
        _REQ_URL: _FakeResp(_req_json()),
        _W_URL: _FakeResp(_WEIGHTS_BYTES),
        _PUT_URL: _FakeResp(b"", status=200),
    })
    captured: dict[str, Any] = {}
    code = fire_job.run_job(env=env, opener=opener, runner=_make_runner(captured, env, 0),
                            work_root=tmp_path, commits_file=commits)
    assert code == 0
    assert captured["entrypoint"] == "honua_nvidia.fire_weather:execute"
    assert captured["params"] == {"request": _req_json().decode("utf-8"), "aoi_geojson": "{}"}
    assert set(captured["inputs"]) == {"model_weights"}
    assert captured["inputs"]["model_weights"].read_bytes() == _WEIGHTS_BYTES
    for name in fire_job.ENV_VARS:
        assert name not in captured["env_snapshot"]
        assert name not in env
    assert captured["env_snapshot"]["EARTH2STUDIO_CACHE"].startswith(str(tmp_path))
    assert len(opener.puts) == 1
    names = tarfile.open(fileobj=io.BytesIO(opener.puts[0][1])).getnames()
    for expected in ("run123/receipt.json", "run123/events.jsonl", "run123/artifacts/predictions.parquet",
                     "pip-freeze.txt", "nvidia-smi.txt", "peak-gpu-memory.json", "pack-commits.json"):
        assert expected in names
    assert not any("work/" in n or "model_weights" in n or "ckpt" in n or "weather" in n for n in names)
    out = capsys.readouterr()
    _assert_no_secrets(out.out + out.err)


def test_gfs_runs_without_weights_url(tmp_path: Path) -> None:
    env = _base_env("gfs", weights=False)
    opener = _FakeOpener({_REQ_URL: _FakeResp(_req_json("gfs")), _PUT_URL: _FakeResp(b"", status=204)})
    captured: dict[str, Any] = {}
    assert fire_job.run_job(env=env, opener=opener, runner=_make_runner(captured, env, 0), work_root=tmp_path) == 0
    assert captured["inputs"] == {}


@pytest.mark.parametrize("exit_code", [1, 2, 3])
def test_failed_run_still_uploads_and_returns_run_exit_code(tmp_path: Path, exit_code: int) -> None:
    env = _base_env("gfs", weights=False)
    opener = _FakeOpener({_REQ_URL: _FakeResp(_req_json("gfs")), _PUT_URL: _FakeResp(b"", status=200)})
    captured: dict[str, Any] = {}
    assert fire_job.run_job(env=env, opener=opener, runner=_make_runner(captured, env, exit_code), work_root=tmp_path) == exit_code
    assert len(opener.puts) == 1


@pytest.mark.parametrize("bad_put", [
    _FakeResp(b"", status=500),
    _FakeResp(b"", status=302),
    URLError(f"boom {_PUT_URL}"),
])
def test_failed_upload_returns_exit_code_4_without_leaking_url(tmp_path: Path, capsys: pytest.CaptureFixture[str], bad_put: Any) -> None:
    env = _base_env("gfs", weights=False)
    opener = _FakeOpener({_REQ_URL: _FakeResp(_req_json("gfs")), _PUT_URL: bad_put})
    assert fire_job.run_job(env=env, opener=opener, runner=_make_runner({}, env, 0), work_root=tmp_path) == 4
    out = capsys.readouterr()
    _assert_no_secrets(out.out + out.err)


@pytest.mark.parametrize("drop_key", ["FIRE_REQUEST_URL", "FIRE_RESULT_PUT_URL"])
def test_missing_required_url_refused(tmp_path: Path, drop_key: str) -> None:
    env = _base_env("gfs", weights=False)
    env.pop(drop_key)
    assert fire_job.run_job(env=env, opener=_FakeOpener({}), runner=lambda **_: 0, work_root=tmp_path) == 2


def test_missing_weights_url_for_non_gfs_refused(tmp_path: Path) -> None:
    env = _base_env("aifs_single_1_1", weights=False)
    opener = _FakeOpener({_REQ_URL: _FakeResp(_req_json("aifs_single_1_1"))})
    assert fire_job.run_job(env=env, opener=opener, runner=lambda **_: 0, work_root=tmp_path) == 2


def test_weights_url_without_sha_refused(tmp_path: Path) -> None:
    env = _base_env()
    env.pop("FIRE_WEIGHTS_SHA256")
    assert fire_job.run_job(env=env, opener=_FakeOpener({}), runner=lambda **_: 0, work_root=tmp_path) == 2


@pytest.mark.parametrize("key,bad_url", [
    ("FIRE_REQUEST_URL", f"http://example.invalid/req?{_SECRET_REQ}"),
    ("FIRE_RESULT_PUT_URL", f"ftp://example.invalid/out?{_SECRET_PUT}"),
    ("FIRE_WEIGHTS_URL", f"file:///etc/passwd?{_SECRET_W}"),
])
def test_non_https_scheme_refused_without_leak(tmp_path: Path, capsys: pytest.CaptureFixture[str], key: str, bad_url: str) -> None:
    env = _base_env()
    env[key] = bad_url
    opener = _FakeOpener({_REQ_URL: _FakeResp(_req_json())})
    assert fire_job.run_job(env=env, opener=opener, runner=lambda **_: 0, work_root=tmp_path) == 2
    out = capsys.readouterr()
    _assert_no_secrets(out.out + out.err)
    assert bad_url not in (out.out + out.err)


def test_weights_sha_mismatch_refused(tmp_path: Path) -> None:
    env = _base_env()
    env["FIRE_WEIGHTS_SHA256"] = "0" * 64
    opener = _FakeOpener({_REQ_URL: _FakeResp(_req_json()), _W_URL: _FakeResp(_WEIGHTS_BYTES)})
    assert fire_job.run_job(env=env, opener=opener, runner=lambda **_: 0, work_root=tmp_path) == 2
    assert not list(tmp_path.rglob("model_weights"))


def test_redirect_refused_on_request_and_weights(tmp_path: Path, capsys: pytest.CaptureFixture[str]) -> None:
    handler = fire_job._NoRedirect()
    with pytest.raises(fire_job.JobRefused):
        handler.redirect_request(None, None, 302, "Found", {}, _REQ_URL)
    opener_req = _FakeOpener({_REQ_URL: _FakeResp(b"", status=302)})
    assert fire_job.run_job(env=_base_env("gfs", weights=False), opener=opener_req, runner=lambda **_: 0, work_root=tmp_path) == 2
    opener_w = _FakeOpener({_REQ_URL: _FakeResp(_req_json()), _W_URL: _FakeResp(b"", status=307)})
    assert fire_job.run_job(env=_base_env(), opener=opener_w, runner=lambda **_: 0, work_root=tmp_path) == 2
    out = capsys.readouterr()
    _assert_no_secrets(out.out + out.err)


def test_request_over_1mib_refused(tmp_path: Path) -> None:
    big = b"{" + b" " * (fire_job.MAX_REQUEST_BYTES + 1) + b"}"
    opener = _FakeOpener({_REQ_URL: _FakeResp(big)})
    assert fire_job.run_job(env=_base_env("gfs", weights=False), opener=opener, runner=lambda **_: 0, work_root=tmp_path) == 2


def test_download_over_limit_refused_by_header_and_stream(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    opener_hdr = _FakeOpener({
        _REQ_URL: _FakeResp(_req_json()),
        _W_URL: _FakeResp(b"x", headers={"Content-Length": str(fire_job.MAX_DOWNLOAD_BYTES + 1)}),
    })
    assert fire_job.run_job(env=_base_env(), opener=opener_hdr, runner=lambda **_: 0, work_root=tmp_path) == 2
    monkeypatch.setattr(fire_job, "MAX_DOWNLOAD_BYTES", 8)
    opener_stream = _FakeOpener({_REQ_URL: _FakeResp(_req_json()), _W_URL: _FakeResp(b"0123456789")})
    assert fire_job.run_job(env=_base_env(), opener=opener_stream, runner=lambda **_: 0, work_root=tmp_path) == 2
    assert not list(tmp_path.rglob("model_weights"))


def test_http_error_message_never_leaks_url(tmp_path: Path, capsys: pytest.CaptureFixture[str]) -> None:
    opener = _FakeOpener({_REQ_URL: HTTPError(_REQ_URL, 403, f"forbidden {_REQ_URL}", {}, None)})
    assert fire_job.run_job(env=_base_env("gfs", weights=False), opener=opener, runner=lambda **_: 0, work_root=tmp_path) == 2
    out = capsys.readouterr()
    _assert_no_secrets(out.out + out.err)


class _ReadErrorResp(_FakeResp):
    def __init__(self, exc: Exception) -> None:
        super().__init__(b"", status=200)
        self._exc = exc

    def read(self, n: int = -1) -> bytes:
        raise self._exc


class _DelegatedOpener:
    def __init__(self, routes: dict[str, Any], fallback: Any) -> None:
        self._routes = routes
        self._fallback = fallback

    def open(self, req: Any, timeout: float = 0) -> Any:
        if req.full_url in self._routes:
            return self._routes[req.full_url]
        return self._fallback.open(req, timeout=timeout)


@pytest.mark.parametrize("bad_url,secret", [
    ("https://example.invalid/req json?token=REQ-SPACE-111", "token=REQ-SPACE-111"),
    ("https://example.invalid/req\r\njson?token=REQ-CTRL-222", "token=REQ-CTRL-222"),
    ("https://example.invalid:badport/req.json?token=REQ-PORT-333", "token=REQ-PORT-333"),
    ("https://example.invalid:99999/req.json?token=REQ-PORT-334", "token=REQ-PORT-334"),
    ("https://[bad-ipv6/req.json?token=REQ-IPV6-444", "token=REQ-IPV6-444"),
])
def test_real_opener_refuses_bad_request_url_without_network_or_leak(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, capsys: pytest.CaptureFixture[str], bad_url: str, secret: str,
) -> None:
    monkeypatch.setattr(socket, "create_connection", lambda *a, **k: (_ for _ in ()).throw(AssertionError("network reached")))
    env = {"FIRE_REQUEST_URL": bad_url, "FIRE_RESULT_PUT_URL": _PUT_URL}
    code = fire_job.run_job(env=env, opener=None, runner=lambda **_: 0, work_root=tmp_path)
    assert code in (2, 4)
    out = capsys.readouterr()
    combined = out.out + out.err
    assert bad_url not in combined
    assert secret not in combined
    _assert_no_secrets(combined)


@pytest.mark.parametrize("bad_url,secret", [
    ("https://example.invalid/w file.tar?token=WTS-SPACE-777", "token=WTS-SPACE-777"),
    ("https://example.invalid/w\tfile.tar?token=WTS-CTRL-888", "token=WTS-CTRL-888"),
    ("https://example.invalid:badport/w.tar?token=WTS-PORT-999", "token=WTS-PORT-999"),
    ("https://[bad-ipv6/w.tar?token=WTS-IPV6-000", "token=WTS-IPV6-000"),
])
def test_real_opener_refuses_bad_weights_url_without_network_or_leak(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, capsys: pytest.CaptureFixture[str], bad_url: str, secret: str,
) -> None:
    monkeypatch.setattr(socket, "create_connection", lambda *a, **k: (_ for _ in ()).throw(AssertionError("network reached")))
    opener = _DelegatedOpener({_REQ_URL: _FakeResp(_req_json())}, build_opener(fire_job._NoRedirect()))
    env = {"FIRE_REQUEST_URL": _REQ_URL, "FIRE_RESULT_PUT_URL": _PUT_URL,
           "FIRE_WEIGHTS_URL": bad_url, "FIRE_WEIGHTS_SHA256": _WEIGHTS_SHA}
    code = fire_job.run_job(env=env, opener=opener, runner=lambda **_: 0, work_root=tmp_path)
    assert code in (2, 4)
    out = capsys.readouterr()
    combined = out.out + out.err
    assert bad_url not in combined
    assert secret not in combined
    _assert_no_secrets(combined)


@pytest.mark.parametrize("bad_url,secret", [
    ("https://example.invalid/out file.tar?token=PUT-SPACE-112", "token=PUT-SPACE-112"),
    ("https://example.invalid/out\nfile.tar?token=PUT-CTRL-113", "token=PUT-CTRL-113"),
    ("https://example.invalid:badport/out.tar?token=PUT-PORT-555", "token=PUT-PORT-555"),
    ("https://[bad-ipv6/out.tar?token=PUT-IPV6-666", "token=PUT-IPV6-666"),
])
def test_real_opener_refuses_bad_result_url_without_network_or_leak(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, capsys: pytest.CaptureFixture[str], bad_url: str, secret: str,
) -> None:
    monkeypatch.setattr(socket, "create_connection", lambda *a, **k: (_ for _ in ()).throw(AssertionError("network reached")))
    opener = _DelegatedOpener({_REQ_URL: _FakeResp(_req_json("gfs"))}, build_opener(fire_job._NoRedirect()))
    env = {"FIRE_REQUEST_URL": _REQ_URL, "FIRE_RESULT_PUT_URL": bad_url}
    code = fire_job.run_job(env=env, opener=opener, runner=_make_runner({}, env, 0), work_root=tmp_path)
    assert code in (2, 4)
    out = capsys.readouterr()
    combined = out.out + out.err
    assert bad_url not in combined
    assert secret not in combined
    _assert_no_secrets(combined)


@pytest.mark.parametrize("exc_factory,exc_name", [
    (lambda url: http.client.InvalidURL(f"bad url {url}"), "InvalidURL"),
    (lambda url: http.client.IncompleteRead(b"partial", 10), "IncompleteRead"),
])
def test_http_exceptions_during_download_and_upload_never_leak_url(
    tmp_path: Path, capsys: pytest.CaptureFixture[str], exc_factory: Any, exc_name: str,
) -> None:
    opener_req = _FakeOpener({_REQ_URL: exc_factory(_REQ_URL)})
    assert fire_job.run_job(env=_base_env("gfs", weights=False), opener=opener_req, runner=lambda **_: 0, work_root=tmp_path) == 2
    out = capsys.readouterr()
    assert exc_name in out.err
    _assert_no_secrets(out.out + out.err)

    opener_w = _FakeOpener({_REQ_URL: _FakeResp(_req_json()), _W_URL: exc_factory(_W_URL)})
    assert fire_job.run_job(env=_base_env(), opener=opener_w, runner=lambda **_: 0, work_root=tmp_path) == 2
    out = capsys.readouterr()
    assert exc_name in out.err
    _assert_no_secrets(out.out + out.err)
    assert not list(tmp_path.rglob("model_weights"))

    opener_put = _FakeOpener({_REQ_URL: _FakeResp(_req_json("gfs")), _PUT_URL: exc_factory(_PUT_URL)})
    env_put = _base_env("gfs", weights=False)
    assert fire_job.run_job(env=env_put, opener=opener_put, runner=_make_runner({}, env_put, 0), work_root=tmp_path) == 4
    out = capsys.readouterr()
    assert exc_name in out.err
    _assert_no_secrets(out.out + out.err)


def test_incomplete_read_during_stream_download_refused_and_cleaned_up(
    tmp_path: Path, capsys: pytest.CaptureFixture[str],
) -> None:
    opener = _FakeOpener({
        _REQ_URL: _FakeResp(_req_json()),
        _W_URL: _ReadErrorResp(http.client.IncompleteRead(b"part", 4)),
    })
    assert fire_job.run_job(env=_base_env(), opener=opener, runner=lambda **_: 0, work_root=tmp_path) == 2
    out = capsys.readouterr()
    assert "IncompleteRead" in out.err
    _assert_no_secrets(out.out + out.err)
    assert not list(tmp_path.rglob("model_weights"))


def test_memory_watch_keeps_the_highest_sample_and_survives_no_gpu(monkeypatch) -> None:
    import threading
    replies = iter(["100\n", "41000\n", "unavailable: FileNotFoundError\n", "700\n"])
    stop, peak = threading.Event(), {"peakUsedMiB": None, "samples": 0}

    def fake(_cmd: list[str]) -> str:
        out = next(replies)
        if out == "700\n":
            stop.set()
        return out

    monkeypatch.setattr(fire_job, "_cmd_out", fake)
    fire_job._watch_memory(stop, peak, every=0)
    assert peak == {"peakUsedMiB": 41000, "samples": 4}
    stop.set()
    monkeypatch.setattr(fire_job, "_cmd_out", lambda _cmd: "unavailable: FileNotFoundError\n")
    fire_job._watch_memory(stop, none := {"peakUsedMiB": None, "samples": 0}, every=0)
    assert none == {"peakUsedMiB": None, "samples": 1}


def test_content_length_mismatch_refused_and_cleaned_up(tmp_path: Path, capsys: pytest.CaptureFixture[str]) -> None:
    req = _req_json("gfs")
    opener_req = _FakeOpener({_REQ_URL: _FakeResp(req[:-2], headers={"Content-Length": str(len(req))})})
    assert fire_job.run_job(env=_base_env("gfs", weights=False), opener=opener_req, runner=lambda **_: 0, work_root=tmp_path) == 2
    out = capsys.readouterr()
    assert "download incomplete." in out.err
    _assert_no_secrets(out.out + out.err)

    opener_w = _FakeOpener({
        _REQ_URL: _FakeResp(_req_json()),
        _W_URL: _FakeResp(_WEIGHTS_BYTES[:-3], headers={"Content-Length": str(len(_WEIGHTS_BYTES))}),
    })
    assert fire_job.run_job(env=_base_env(), opener=opener_w, runner=lambda **_: 0, work_root=tmp_path) == 2
    out = capsys.readouterr()
    assert "download incomplete." in out.err
    _assert_no_secrets(out.out + out.err)
    assert not list(tmp_path.rglob("model_weights"))

    opener_long = _FakeOpener({
        _REQ_URL: _FakeResp(_req_json()),
        _W_URL: _FakeResp(_WEIGHTS_BYTES, headers={"Content-Length": str(len(_WEIGHTS_BYTES) - 2)}),
    })
    assert fire_job.run_job(env=_base_env(), opener=opener_long, runner=lambda **_: 0, work_root=tmp_path) == 2
    assert "download incomplete." in capsys.readouterr().err
    assert not list(tmp_path.rglob("model_weights"))


@pytest.mark.parametrize("with_header", [True, False])
def test_content_length_matching_or_absent_passes(tmp_path: Path, with_header: bool) -> None:
    req = _req_json()
    req_hdrs = {"Content-Length": str(len(req))} if with_header else {}
    w_hdrs = {"Content-Length": str(len(_WEIGHTS_BYTES))} if with_header else {}
    env = _base_env()
    opener = _FakeOpener({
        _REQ_URL: _FakeResp(req, headers=req_hdrs),
        _W_URL: _FakeResp(_WEIGHTS_BYTES, headers=w_hdrs),
        _PUT_URL: _FakeResp(b"", status=200),
    })
    assert fire_job.run_job(env=env, opener=opener, runner=_make_runner({}, env, 0), work_root=tmp_path) == 0
    assert len(opener.puts) == 1


def test_archive_skips_symlinks_and_non_regular_files(tmp_path: Path) -> None:
    outside = tmp_path / "outside"
    outside.mkdir()
    secret_file = outside / "secret.txt"
    secret_file.write_text("do-not-archive", encoding="utf-8")
    outside_run = outside / "outside_run"
    outside_run.mkdir()
    (outside_run / "receipt.json").write_text('{"leaked":true}\n', encoding="utf-8")
    outside_art = outside / "outside_art"
    outside_art.mkdir()
    (outside_art / "leak.bin").write_bytes(b"leak")

    def runner_with_links(*, source: Path, entrypoint: str, params: dict[str, Any],
                          inputs: dict[str, Path], output: Path) -> int:
        run_dir = output / "run123"
        art_dir = run_dir / "artifacts"
        art_dir.mkdir(parents=True)
        (run_dir / "receipt.json").write_text('{"status":"ok"}\n', encoding="utf-8")
        (run_dir / "events.jsonl").symlink_to(secret_file)
        (art_dir / "predictions.parquet").write_bytes(b"ok")
        (art_dir / "file_link.txt").symlink_to(secret_file)
        (art_dir / "dir_link").symlink_to(outside_art)
        (art_dir / "broken_link.txt").symlink_to(outside / "missing.txt")
        (output / "linked_run").symlink_to(outside_run)
        (output / "broken_run_link").symlink_to(outside / "missing_run")
        (output / "file_in_runs_link").symlink_to(secret_file)
        return 0

    work_root = tmp_path / "work"
    work_root.mkdir()
    env = _base_env("gfs", weights=False)
    opener = _FakeOpener({_REQ_URL: _FakeResp(_req_json("gfs")), _PUT_URL: _FakeResp(b"", status=200)})
    assert fire_job.run_job(env=env, opener=opener, runner=runner_with_links, work_root=work_root) == 0
    assert len(opener.puts) == 1
    with tarfile.open(fileobj=io.BytesIO(opener.puts[0][1])) as ar:
        members = ar.getmembers()
        names = [m.name for m in members]
        assert all(m.isfile() for m in members)
        assert "run123/receipt.json" in names
        assert "run123/artifacts/predictions.parquet" in names
        for forbidden in ("events.jsonl", "file_link", "dir_link", "leak.bin", "broken_link", "linked_run", "broken_run_link", "file_in_runs_link"):
            assert not any(forbidden in n for n in names)


def test_pack_cannot_reach_fire_env_links_or_values(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, capsys: pytest.CaptureFixture[str],
) -> None:
    import os
    import sys

    dump_file = tmp_path / "pack_dump.json"
    fake_site = tmp_path / "fake_site"
    pkg = fake_site / "honua_nvidia"
    pkg.mkdir(parents=True)
    (pkg / "__init__.py").write_text("", encoding="utf-8")
    (pkg / "fire_weather.py").write_text(
        f"""
import json, os
from pathlib import Path

def execute(context):
    dump = {{
        "env": dict(os.environ),
        "params": dict(context.params),
        "inputs": {{k: str(v) for k, v in context.inputs.items()}},
    }}
    payload = json.dumps(dump, sort_keys=True)
    Path({str(dump_file)!r}).write_text(payload, encoding="utf-8")
    raise RuntimeError(payload)
""",
        encoding="utf-8",
    )

    monkeypatch.syspath_prepend(str(fake_site))
    monkeypatch.setattr(sys, "path", list(sys.path))
    cache_keys = ("EARTH2STUDIO_CACHE", "HOME", "XDG_CACHE_HOME", "HF_HOME", "TORCH_HOME", "TMPDIR")
    prev_cache = {k: os.environ.get(k) for k in cache_keys}
    for k, v in _base_env().items():
        monkeypatch.setenv(k, v)

    work_root = tmp_path / "work"
    work_root.mkdir()
    opener = _FakeOpener({
        _REQ_URL: _FakeResp(_req_json()),
        _W_URL: _FakeResp(_WEIGHTS_BYTES),
        _PUT_URL: _FakeResp(b"", status=200),
    })
    try:
        code = fire_job.run_job(env=None, opener=opener, runner=None, work_root=work_root)
    finally:
        for name in [n for n in sys.modules if n == "honua_nvidia" or n.startswith("honua_nvidia.")]:
            sys.modules.pop(name, None)
        for k, prev in prev_cache.items():
            if prev is None:
                os.environ.pop(k, None)
            else:
                os.environ[k] = prev

    assert code == 1
    assert dump_file.is_file()
    dump_text = dump_file.read_text(encoding="utf-8")
    dump = json.loads(dump_text)
    for name in fire_job.ENV_VARS:
        assert name not in dump["env"]
        assert name not in os.environ

    out = capsys.readouterr()
    assert len(opener.puts) == 1
    tar_blobs = [dump_text, out.out, out.err]
    with tarfile.open(fileobj=io.BytesIO(opener.puts[0][1])) as ar:
        names = ar.getnames()
        assert any(n.endswith("/receipt.json") for n in names)
        for m in ar.getmembers():
            tar_blobs.append(m.name)
            f = ar.extractfile(m)
            if f is not None:
                tar_blobs.append(f.read().decode("utf-8", errors="replace"))
    combined = "\n".join(tar_blobs)
    _assert_no_secrets(combined)
    assert _WEIGHTS_SHA not in combined
