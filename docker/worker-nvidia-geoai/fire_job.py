"""Credential-free Batch runner for the Honua fire-weather pack (stdlib only)."""
from __future__ import annotations

import hashlib, io, json, os, re, stat, subprocess, sys, tarfile, tempfile, threading
from collections.abc import Callable, MutableMapping
from pathlib import Path
from typing import Any
from urllib.parse import urlparse
from urllib.request import HTTPRedirectHandler, Request, build_opener
MAX_REQUEST_BYTES, MAX_DOWNLOAD_BYTES, CHUNK_BYTES = 1024 * 1024, 8 * 1024**3, 1024 * 1024
ENTRYPOINT, WEIGHTS_INPUT = "honua_nvidia.fire_weather:execute", "model_weights"
ENV_VARS = ("FIRE_REQUEST_URL", "FIRE_RESULT_PUT_URL", "FIRE_WEIGHTS_URL", "FIRE_WEIGHTS_SHA256")
_SHA256_RE, _COMMITS_FILE = re.compile(r"[0-9a-f]{64}", re.ASCII), Path("/opt/honua/fire-pack-commits.json")
EXIT_REFUSED, EXIT_UPLOAD_FAILED = 2, 4


class JobRefused(ValueError): pass
class _NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req: Any, fp: Any, code: int, msg: str, headers: Any, newurl: str) -> Any:
        raise JobRefused("HTTP redirects are refused.")
def _check_https(url: str, label: str) -> None:
    try:
        p = urlparse(url)
        _ = p.port
    except Exception as exc:
        raise JobRefused(f"{label} URL invalid ({type(exc).__name__}).") from None
    if p.scheme != "https" or not p.netloc:
        raise JobRefused(f"{label} must be an https URL.")
def _check_status(resp: Any, label: str, allow: tuple[int, ...] = (200,)) -> None:
    st = getattr(resp, "status", None)
    st = resp.getcode() if st is None and hasattr(resp, "getcode") else (200 if st is None else st)
    if 300 <= st < 400:
        raise JobRefused(f"{label} refused HTTP redirect ({st}).")
    if st not in allow:
        raise JobRefused(f"{label} failed with HTTP status {st}.")


def _fetch(opener: Any, url: str, label: str, limit: int, dest: Path | None = None) -> tuple[bytes, str]:
    _check_https(url, label)
    h, total, buf = hashlib.sha256(), 0, bytearray()
    try:
        with opener.open(Request(url, method="GET"), timeout=300) as resp:
            _check_status(resp, label)
            cl = (resp.headers.get("Content-Length") or "").strip() if getattr(resp, "headers", None) else ""
            expected = int(cl) if cl.isdigit() else None
            if expected is not None and expected > limit:
                raise JobRefused(f"{label} exceeds size limit.")
            with (dest.open("wb") if dest else io.BytesIO()) as out:
                while chunk := resp.read(CHUNK_BYTES):
                    if (total := total + len(chunk)) > limit:
                        raise JobRefused(f"{label} exceeds size limit.")
                    h.update(chunk)
                    out.write(chunk) if dest else buf.extend(chunk)
            if expected is not None and total != expected:
                raise JobRefused(f"{label} download incomplete.")
    except Exception as exc:
        if dest:
            dest.unlink(missing_ok=True)
        raise exc if isinstance(exc, JobRefused) else JobRefused(f"{label} download failed ({type(exc).__name__}).") from None
    return bytes(buf), h.hexdigest()
def _put_tar(opener: Any, url: str, tar_path: Path) -> None:
    _check_https(url, "result upload")
    hdrs = {"Content-Type": "application/x-tar", "Content-Length": str(tar_path.stat().st_size)}
    try:
        with tar_path.open("rb") as body, opener.open(Request(url, data=body, headers=hdrs, method="PUT"), timeout=300) as resp:
            _check_status(resp, "result upload", (200, 201, 204))
    except Exception as exc:
        raise exc if isinstance(exc, JobRefused) else JobRefused(f"result upload failed ({type(exc).__name__}).") from None
def _cmd_out(cmd: list[str]) -> str:
    try:
        p = subprocess.run(cmd, capture_output=True, text=True, timeout=30, check=False)
        return p.stdout if p.returncode == 0 else f"exit={p.returncode}\n{p.stderr}"
    except (OSError, subprocess.SubprocessError) as exc:
        return f"unavailable: {type(exc).__name__}\n"


def _watch_memory(stop: threading.Event, peak: dict[str, Any], every: float = 2.0) -> None:
    """Highest used GPU memory, sampled from outside: the model's own allocator does not report it."""
    while True:
        used = [int(v) for v in re.findall(r"^\s*(\d+)\s*$", _cmd_out(["nvidia-smi", "--query-gpu=memory.used", "--format=csv,noheader,nounits"]), re.M)]
        peak["samples"] += 1
        peak["peakUsedMiB"] = max([peak["peakUsedMiB"] or 0, *used]) if used else peak["peakUsedMiB"]
        if stop.wait(every):
            return


def _is_mode(path: Path, check: Callable[[int], bool]) -> bool:
    try: return check(path.lstat().st_mode)
    except OSError: return False
def _add_regular(ar: tarfile.TarFile, path: Path, arcname: str) -> None:
    if not _is_mode(path, stat.S_ISREG): return
    try: fd = os.open(path, os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0))
    except OSError: return
    with os.fdopen(fd, "rb") as stream:
        if not stat.S_ISREG((st := os.fstat(stream.fileno())).st_mode): return
        (info := tarfile.TarInfo(name=arcname)).size, info.mtime = st.st_size, int(st.st_mtime)
        ar.addfile(info, stream)
def _build_tar(tar_path: Path, runs_dir: Path, commits_file: Path, mem: dict[str, Any]) -> None:
    commits = commits_file.read_bytes() if commits_file.is_file() else b'{"honua_fire":null,"honua_nvidia_packs":null}\n'
    extras = (("pip-freeze.txt", _cmd_out([sys.executable, "-m", "pip", "freeze"]).encode()),
              ("nvidia-smi.txt", _cmd_out(["nvidia-smi"]).encode()),
              ("peak-gpu-memory.json", (json.dumps(mem, indent=2) + "\n").encode()), ("pack-commits.json", commits))
    with tarfile.open(tar_path, "w") as ar:
        for rd in sorted(p for p in runs_dir.iterdir() if _is_mode(p, stat.S_ISDIR)) if _is_mode(runs_dir, stat.S_ISDIR) else ():
            for item in ("receipt.json", "events.jsonl"):
                _add_regular(ar, rd / item, f"{rd.name}/{item}")
            if _is_mode(art_dir := rd / "artifacts", stat.S_ISDIR):
                for root, dirs, files in os.walk(art_dir, followlinks=False):
                    dirs.sort()
                    for fn in sorted(files):
                        _add_regular(ar, fp := Path(root) / fn, f"{rd.name}/artifacts/{fp.relative_to(art_dir).as_posix()}")
        for name, data in extras:
            (info := tarfile.TarInfo(name=name)).size = len(data)
            ar.addfile(info, io.BytesIO(data))


def _prepare(http: Any, vals: tuple[str | None, ...], work_root: Path) -> tuple[str, Path, Path, Path, dict[str, Path]]:
    req_url, put_url, w_url, w_sha = vals
    if not req_url or not put_url:
        raise JobRefused("FIRE_REQUEST_URL and FIRE_RESULT_PUT_URL are required.")
    _check_https(req_url, ENV_VARS[0])
    _check_https(put_url, ENV_VARS[1])
    if w_url and not w_sha:
        raise JobRefused("FIRE_WEIGHTS_SHA256 is required when FIRE_WEIGHTS_URL is set.")
    req_text = _fetch(http, req_url, ENV_VARS[0], MAX_REQUEST_BYTES)[0].decode("utf-8")
    if not isinstance(doc := json.loads(req_text), dict):
        raise JobRefused("request JSON must be an object.")
    base = Path(tempfile.mkdtemp(prefix="fire-job-", dir=work_root))
    runs_dir, src_dir, inputs = base / "runs", base / "src", {}
    for d in (runs_dir, src_dir): d.mkdir()
    if w_url:
        if _SHA256_RE.fullmatch(exp := (w_sha or "").strip().lower()) is None:
            raise JobRefused("FIRE_WEIGHTS_SHA256 must be 64 hex characters.")
        if _fetch(http, w_url, ENV_VARS[2], MAX_DOWNLOAD_BYTES, w_path := base / "model_weights")[1] != exp:
            w_path.unlink(missing_ok=True)
            raise JobRefused("weights SHA-256 mismatch.")
        inputs[WEIGHTS_INPUT] = w_path
    elif doc.get("model") != "gfs":
        raise JobRefused("FIRE_WEIGHTS_URL is required unless model is gfs.")
    return req_text, base, runs_dir, src_dir, inputs


def run_job(*, env: MutableMapping[str, str] | None = None, opener: Any = None, runner: Callable[..., int] | None = None,
            work_root: Path = Path("/work"), commits_file: Path = _COMMITS_FILE) -> int:
    target = os.environ if env is None else env
    vals, http = tuple(target.pop(n, None) for n in ENV_VARS), build_opener(_NoRedirect()) if opener is None else opener
    try:
        req_text, base, runs_dir, src_dir, inputs = _prepare(http, vals, work_root)
    except (JobRefused, UnicodeDecodeError, ValueError) as exc:
        print(f"fire_job refused: {exc if isinstance(exc, JobRefused) else 'invalid request JSON.'}", file=sys.stderr)
        return EXIT_REFUSED
    for k, p in (("EARTH2STUDIO_CACHE", "cache/earth2studio"), ("HOME", "home"), ("XDG_CACHE_HOME", "cache"),
                 ("HF_HOME", "cache/hf"), ("TORCH_HOME", "cache/torch"), ("TMPDIR", "tmp")):
        (d := work_root / p).mkdir(parents=True, exist_ok=True)
        target[k] = str(d)
    if runner is None:
        from honua_customcode_harness.local import run_local as runner
    exit_code, upload_failed, stop, mem = 1, False, threading.Event(), {"peakUsedMiB": None, "samples": 0}
    (watch := threading.Thread(target=_watch_memory, args=(stop, mem), daemon=True)).start()
    try:
        exit_code = int(runner(source=src_dir, entrypoint=ENTRYPOINT, params={"request": req_text, "aoi_geojson": "{}"}, inputs=inputs, output=runs_dir))
    finally:
        stop.set()
        watch.join(35)
        _build_tar(tar_path := base / "result.tar", runs_dir, commits_file, mem)
        try:
            _put_tar(http, str(vals[1]), tar_path)
        except JobRefused as exc:
            print(f"fire_job upload error: {exc}", file=sys.stderr)
            upload_failed = True
    return EXIT_UPLOAD_FAILED if upload_failed else exit_code


if __name__ == "__main__": sys.exit(run_job())
