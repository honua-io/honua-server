"""The custom-code harness entrypoint.

Flow (each step is a separately-testable function above):

  1. Load + validate job inputs (:mod:`jobspec`): repo_url, git_ref (40-hex SHA),
     entrypoint, deps_manifest, params_json, output_prefix, HONUA_BASE_URL,
     HONUA_JOB_REDEMPTION_CODE, which is exchanged once for the job capability
     (:mod:`redeem`); local runs may pass HONUA_JOB_TOKEN directly.
  2. Clone the user code at the pinned SHA and assert HEAD == SHA
     (:mod:`sourcefetch`).
  3. Restore user-declared extra deps (:mod:`deps`) — the SDK + geo stack are
     already baked into the image.
  4. Build the SCOPED HonuaClient from the job capability, then STRIP IMDS/token env
     (:mod:`sandbox`) BEFORE any user code is imported.
  5. Import the entrypoint (:mod:`loader`), build a :class:`GpContext`, call it.
  6. Upload returned artifacts to output_prefix (:mod:`upload`); map the
     :class:`GpResult` to a terminal exit code.

Exit codes: 0 = succeeded, 1 = tool returned/raised failure, 2 = harness/setup
error (bad inputs, clone/verify failure), 3 = job cancelled.
"""

from __future__ import annotations

import dataclasses
import ctypes
import os
import signal
import sys
import traceback
from collections.abc import Mapping
from pathlib import Path
from typing import Any

from .context import (
    CancellationToken,
    GpContext,
    GpResult,
    GpStatus,
    JobCancelled,
    OutputSink,
    OutputSizeExceeded,
    _StdLogger,
)
from .context import Artifact
from .deps import DepsRestoreError, activate_dependencies, restore_requirements
from .events import (
    EVENTS_FILE_NAME,
    EVENTS_PATH_ENV,
    EventJournal,
    attempt_from_env,
    correlation_from_env,
    trace_from_env,
)
from .jobspec import JobSpec, JobSpecError, SOURCE_MODE_BAKED, load_job_spec
from .loader import EntrypointError, load_entrypoint
from . import redeem
from .sandbox import (
    assert_credentials_stripped,
    build_scoped_client,
    strip_credential_env,
)
from .sourcefetch import SourceFetchError, clone_pinned
from .upload import BrokerArtifactUploader
from .weights import DEFAULT_MODELS_DIR, WeightsFetchError, stage_model_weights

EXIT_OK = 0
EXIT_TOOL_FAILED = 1
EXIT_HARNESS_ERROR = 2
EXIT_CANCELLED = 3

DEFAULT_SOURCE_ROOT = Path("/work/src")
DEFAULT_WORKDIR = Path("/work/out")
DEFAULT_BAKED_PACK_ROOT = Path("/opt/honua-packs")


EXIT_STATUS = {EXIT_OK: "succeeded", EXIT_TOOL_FAILED: "failed",
               EXIT_HARNESS_ERROR: "setupFailed", EXIT_CANCELLED: "cancelled"}


def run(
    *,
    env: Mapping[str, str] | None = None,
    source_root: Path = DEFAULT_SOURCE_ROOT,
    workdir: Path = DEFAULT_WORKDIR,
    models_dir: Path = DEFAULT_MODELS_DIR,
    baked_pack_root: Path | None = None,
    client_factory: Any = None,
    uploader_factory: Any = None,
    weights_fn: Any = stage_model_weights,
    clone_fn=clone_pinned,
    restore_fn=restore_requirements,
    strip_env: bool = True,
) -> int:
    """Run one custom-code job end-to-end and return a process exit code.

    Most collaborators are injectable so the whole flow is testable offline.
    In production the defaults wire to git, pip, the real SDK, and boto3.

    Every run also writes the ``honua.gp.events/v1`` journal (``CUSTOMCODE_EVENTS_PATH``,
    default ``<workdir>/honua-events.v1.jsonl``). The stderr text is unchanged; the
    journal is the structured channel beside it, uploaded to ``output_prefix`` after
    the tool's own artifacts so the server can forward it as bounded job events.
    """
    resolved_env = os.environ if env is None else env
    if workdir == DEFAULT_WORKDIR and resolved_env.get("HONUA_CUSTOMCODE_WORKDIR"):
        workdir = Path(resolved_env["HONUA_CUSTOMCODE_WORKDIR"])
    if models_dir == DEFAULT_MODELS_DIR and resolved_env.get("HONUA_MODELS_DIR"):
        models_dir = Path(resolved_env["HONUA_MODELS_DIR"])
    journal = EventJournal(
        resolved_env.get(EVENTS_PATH_ENV) or (workdir / EVENTS_FILE_NAME),
        attempt=attempt_from_env(resolved_env),
        correlation=correlation_from_env(resolved_env),
        trace=trace_from_env(resolved_env),
        mirror=_StdLogger())
    state: dict[str, Any] = {"phase": "inputs", "uploader": None}
    code = EXIT_HARNESS_ERROR
    try:
        code = _run_steps(
            journal, state, env=env, source_root=source_root, workdir=workdir,
            models_dir=models_dir, baked_pack_root=baked_pack_root,
            client_factory=client_factory, uploader_factory=uploader_factory,
            weights_fn=weights_fn, clone_fn=clone_fn, restore_fn=restore_fn, strip_env=strip_env)
    except JobCancelled:
        code = EXIT_CANCELLED
    finally:
        journal.terminal(EXIT_STATUS.get(code, "failed"), code,
                         phase=None if code == EXIT_OK else state["phase"])
        if not _upload_events(journal, state["uploader"]) and code == EXIT_OK:
            code = EXIT_HARNESS_ERROR
    return code


def _upload_events(journal: EventJournal, uploader: Any) -> bool:
    """Publish required diagnostics, preserving any original process failure."""
    if uploader is None:
        return False
    try:
        size = journal.path.stat().st_size
        uploader.upload([Artifact(name=EVENTS_FILE_NAME, path=journal.path, size_bytes=size)])
        return True
    except Exception as exc:  # noqa: BLE001 - preserve the original failure
        print(f"[tool] ERROR event journal publication failed: {type(exc).__name__}", file=sys.stderr, flush=True)
        return False


def _run_steps(
    journal: EventJournal,
    state: dict[str, Any],
    *,
    env: Mapping[str, str] | None,
    source_root: Path,
    workdir: Path,
    models_dir: Path,
    baked_pack_root: Path | None,
    client_factory: Any,
    uploader_factory: Any,
    weights_fn: Any,
    clone_fn,
    restore_fn,
    strip_env: bool,
) -> int:
    log = journal
    cancellation = CancellationToken()
    _install_cancellation_handler(cancellation, log)

    # --- 1. Inputs ---------------------------------------------------------
    journal.phase("inputs")
    try:
        spec = load_job_spec(env)
    except JobSpecError as exc:
        log.warn(f"invalid job inputs: {exc}")
        return EXIT_HARNESS_ERROR
    try:
        spec = _redeem(spec, os.environ if env is None else env)
    except Exception as exc:  # noqa: BLE001 - no capability means the job must not run
        log.warn(f"job capability redemption failed: {exc}")
        return EXIT_HARNESS_ERROR

    # Establish evidence delivery before any source/dependency/user-code phase can fail.
    try:
        state["uploader"] = _build_uploader(spec, uploader_factory, env)
        deadline = (os.environ if env is None else env).get("HONUA_JOB_START_DEADLINE")
        if deadline is not None or uploader_factory is None:
            import time
            if deadline is None or not deadline.isdecimal() or time.time() > int(deadline):
                log.warn("Custom-code queue-wait deadline is missing, invalid or exceeded; source execution refused.")
                return EXIT_HARNESS_ERROR
    except Exception as exc:
        log.warn(f"artifact broker setup failed: {type(exc).__name__}")
        return EXIT_HARNESS_ERROR

    # --- 2. Pinned source (git clone or immutable baked pack root) ---------
    effective_root = source_root
    restored_packages: Path | None = None
    if spec.source_mode == SOURCE_MODE_BAKED:
        raw_baked = (os.environ if env is None else env).get("HONUA_BAKED_PACK_ROOT")
        effective_root = baked_pack_root or (Path(raw_baked) if raw_baked else DEFAULT_BAKED_PACK_ROOT)
        state["phase"] = "source"
        journal.phase("source")
        log.info(f"using baked pack root {effective_root} for {spec.entrypoint}")
    else:
        state["phase"] = "source"
        journal.phase("source")
        try:
            log.info(f"cloning {spec.repo_url} @ {spec.git_ref}")
            clone_fn(spec.repo_url, spec.git_ref, source_root)
        except SourceFetchError as exc:
            log.warn(f"source fetch failed: {exc}")
            return EXIT_HARNESS_ERROR

    # --- 3. Scoped client, THEN scrub credentials BEFORE pip/weights/user code
    state["phase"] = "client"
    journal.phase("client")
    try:
        client = build_scoped_client(
            spec.base_url, spec.job_token, client_factory=client_factory,
            job_id=(os.environ if env is None else env).get("HONUA_JOB_ID")
        )
    except Exception as exc:  # noqa: BLE001 - surface SDK construction errors
        log.warn(f"failed to construct scoped client: {exc}")
        return EXIT_HARNESS_ERROR

    if strip_env:
        removed = strip_credential_env()
        _disable_process_dumping(log)
        log.info(f"stripped credential env before deps/user code: {list(removed)}")
        # Invariant: nothing sensitive may remain visible to build scripts or user code.
        assert_credentials_stripped()

    # --- 4. Restore extra deps (SDK + geo already baked in) ----------------
    if spec.source_mode != SOURCE_MODE_BAKED:
        state["phase"] = "dependencies"
        journal.phase("dependencies")
        try:
            restored_packages = restore_fn(source_root, spec.deps_manifest)
            if restored_packages is not None:
                log.info(f"restored extra deps from {spec.deps_manifest} into {restored_packages}")
        except DepsRestoreError as exc:
            log.warn(f"dependency restore failed: {exc}")
            return EXIT_HARNESS_ERROR

    # --- 4.5. Model weights staging (capability-authenticated) -------------
    staged_inputs: dict[str, Path] = {}
    if spec.weights_artifact and spec.weights_sha256:
        state["phase"] = "models"
        journal.phase("models")
        try:
            env_map = os.environ if env is None else env
            staged_path = weights_fn(
                base_url=spec.base_url,
                job_token=spec.job_token,
                job_id=env_map.get("HONUA_JOB_ID", ""),
                attempt=env_map.get("HONUA_JOB_ATTEMPT", "1"),
                artifact_id=spec.weights_artifact,
                expected_sha256=spec.weights_sha256,
                models_dir=models_dir,
            )
            staged_inputs["model_weights"] = Path(staged_path)
            log.info(f"staged model weights {spec.weights_artifact} ({spec.weights_sha256[:19]}...)")
        except WeightsFetchError as exc:
            log.warn(f"model weights staging failed: {exc}")
            return EXIT_HARNESS_ERROR

    # --- 5. Load entrypoint + run -----------------------------------------
    state["phase"] = "execute"
    journal.phase("execute")
    workdir.mkdir(parents=True, exist_ok=True)
    output = OutputSink(max_total_bytes=spec.output_max_bytes)
    context = GpContext(
        params=spec.params,
        inputs=staged_inputs,
        client=client,
        output=output,
        progress=journal,
        log=log,
        cancellation=cancellation,
        workdir=workdir,
    )

    try:
        if restored_packages is not None:
            activate_dependencies(restored_packages)
        func = load_entrypoint(
            effective_root,
            spec.entrypoint,
            require_under_root=(spec.source_mode == SOURCE_MODE_BAKED),
        )
    except EntrypointError as exc:
        log.warn(f"entrypoint load failed: {exc}")
        return EXIT_HARNESS_ERROR

    try:
        result = func(context)
    except JobCancelled as exc:
        log.warn(f"job cancelled: {exc}")
        return EXIT_CANCELLED
    except SystemExit as exc:
        message = f"Tool ended the process with exit code {exc.code}."
        log.warn(message)
        journal.failure("SystemExit", message, phase="execute")
        return EXIT_TOOL_FAILED
    except Exception as exc:  # noqa: BLE001 - any tool error is a tool failure
        log.warn("tool raised an unhandled exception:")
        log.warn(traceback.format_exc())
        journal.failure(type(exc).__name__, str(exc), phase="execute")
        return EXIT_TOOL_FAILED
    finally:
        _emit_gpu_telemetry(log)
        _close_quietly(client)

    result = _coerce_result(result, log)
    if not result.ok:
        log.warn(f"tool reported failure: {result.message}")
        journal.failure("GpResult", result.message or "Tool reported failure.", phase="execute")
        return EXIT_TOOL_FAILED

    # --- 6. Upload artifacts ----------------------------------------------
    state["phase"] = "upload"
    journal.phase("upload")
    try:
        uploader = state["uploader"]
        uploaded = uploader.upload(output.artifacts)
        for u in uploaded:
            log.info(f"uploaded {u.name} -> {u.uri} ({u.size_bytes} bytes)")
            journal.artifact(u.name, u.size_bytes, uri=u.uri)
    except OutputSizeExceeded as exc:
        log.warn(f"output cap exceeded: {exc}")
        return EXIT_TOOL_FAILED
    except Exception as exc:  # noqa: BLE001 - upload failure is terminal
        log.warn(f"artifact upload failed: {exc}")
        return EXIT_HARNESS_ERROR

    log.info(f"job succeeded: {result.message or 'ok'}")
    return EXIT_OK


def _redeem(spec: JobSpec, values: Mapping[str, str]) -> JobSpec:
    if spec.redemption_code is None:
        return spec
    target = redeem.RedemptionTarget(spec.base_url, values.get("HONUA_JOB_ID", ""), values.get("HONUA_JOB_ATTEMPT", ""))
    capability = redeem.redeem_capability(target, spec.redemption_code)
    return dataclasses.replace(spec, job_token=capability, redemption_code=None)


def _build_uploader(spec: JobSpec, uploader_factory: Any, env=None) -> Any:
    if uploader_factory is not None:
        return uploader_factory(spec.output_prefix)
    values = os.environ if env is None else env
    return BrokerArtifactUploader(spec.base_url, spec.job_token, values.get("HONUA_JOB_ID", ""), values.get("HONUA_JOB_ATTEMPT", ""))


def _coerce_result(result: Any, log: Any) -> GpResult:
    if isinstance(result, GpResult):
        return result
    if result is None:
        # A tool that returns nothing but didn't raise is treated as success.
        return GpResult.succeeded()
    # Accept structurally-compatible Apache-2.0 pack GpResult objects (duck-typed
    # status/message) so open-source packs never have to import the FCL harness.
    status = getattr(result, "status", None)
    if status == GpStatus.SUCCEEDED:
        return GpResult.succeeded(getattr(result, "message", None))
    if status == GpStatus.FAILED:
        return GpResult.failed(str(getattr(result, "message", None) or "Tool reported failure."))
    log.warn(
        f"tool returned {type(result)!r}, expected GpResult; treating as failure."
    )
    return GpResult.failed(f"entrypoint returned non-GpResult {type(result)!r}.")


def _emit_gpu_telemetry(log: Any) -> None:
    """Record CUDA device and peak VRAM in the structured event journal when CUDA is active."""
    try:
        import torch  # type: ignore[import-not-found]
    except ImportError:
        return
    try:
        if not torch.cuda.is_available():
            return
        device_name = torch.cuda.get_device_name(0)
        peak_mib = torch.cuda.max_memory_allocated(0) / (1024 * 1024)
        log.info(
            f"gpu telemetry: device=cuda:0 ({device_name}) cuda={torch.version.cuda} peakVramMiB={peak_mib:.2f}"
        )
    except Exception:  # noqa: BLE001 - telemetry is best-effort
        pass


def _disable_process_dumping(log: Any) -> None:
    """Clear Linux PR_SET_DUMPABLE so same-UID children cannot read /proc/<ppid>/environ or ptrace."""
    if sys.platform != "linux":
        return
    try:
        libc = ctypes.CDLL(None)
        prctl = getattr(libc, "prctl", None)
        if prctl is not None:
            prctl.argtypes = [ctypes.c_int, ctypes.c_ulong, ctypes.c_ulong, ctypes.c_ulong, ctypes.c_ulong]
            prctl.restype = ctypes.c_int
            if prctl(4, 0, 0, 0, 0) != 0:
                log.warn("prctl(PR_SET_DUMPABLE, 0) returned non-zero.")
    except OSError as exc:
        log.warn(f"prctl(PR_SET_DUMPABLE, 0) failed: {exc}")


def _install_cancellation_handler(token: CancellationToken, log: Any) -> None:
    def _handler(signum: int, _frame: Any) -> None:
        log.warn(f"received signal {signum}; requesting cancellation.")
        token.cancel()

    try:
        signal.signal(signal.SIGTERM, _handler)
        signal.signal(signal.SIGINT, _handler)
    except ValueError:  # pragma: no cover - not on main thread (tests)
        pass


def _close_quietly(client: Any) -> None:
    close = getattr(client, "close", None)
    if callable(close):
        try:
            close()
        except Exception:  # noqa: BLE001 - best-effort cleanup
            pass


def main(argv: list[str] | None = None) -> int:
    """Production launch: credential-free Fargate container plus a sanitized child process.

    The job-scoped Honua capability is intentionally available to user code. No cloud
    role or credential is made available; server dispatch verifies the actual Fargate
    definition before launch. Environment deletion is only defense in depth.
    """
    import subprocess
    args = sys.argv[1:] if argv is None else argv
    allowed_aws = {"AWS_REGION", "AWS_DEFAULT_REGION", "AWS_EC2_METADATA_DISABLED",
                   "AWS_BATCH_JOB_ID", "AWS_BATCH_JOB_ATTEMPT", "AWS_BATCH_CE_NAME",
                   "AWS_BATCH_JQ_NAME", "AWS_BATCH_JOB_MAIN_NODE_INDEX", "AWS_EXECUTION_ENV"}
    if os.environ.get("AWS_NO_SIGN_REQUEST", "").upper() in {"YES", "TRUE", "1"}:
        allowed_aws.add("AWS_NO_SIGN_REQUEST")
    forbidden = [name for name in os.environ if
                 (name.startswith("AWS_") and name not in allowed_aws) or
                 name.startswith(("AZURE_", "GOOGLE_")) or name == "CLOUDSDK_CONFIG"]
    if forbidden:
        print("Custom-code launch refused: infrastructure credential environment is forbidden.", file=sys.stderr)
        return EXIT_HARNESS_ERROR
    if args == ["--credential-free-child"]:
        return run()
    if args:
        print("Unknown custom-code launch arguments.", file=sys.stderr)
        return EXIT_HARNESS_ERROR
    safe_names = {"PATH", "LANG", "LC_ALL", "TZ", "GDAL_DATA", "PROJ_LIB", "LD_LIBRARY_PATH",
                  "PYTHONUNBUFFERED", "PYTHONDONTWRITEBYTECODE", "PYTHONPATH",
                  "CURL_CA_BUNDLE", "SSL_CERT_FILE",
                  "GDAL_NUM_THREADS", "GDAL_DISABLE_READDIR_ON_OPEN",
                  "CPL_VSIL_CURL_ALLOWED_EXTENSIONS",
                  "CUDA_VISIBLE_DEVICES", "NVIDIA_VISIBLE_DEVICES",
                  "NVIDIA_DRIVER_CAPABILITIES"}
    child_env = {name: value for name, value in os.environ.items()
                 if name in safe_names or name.startswith(("CUSTOMCODE_", "HONUA_"))}
    if os.environ.get("AWS_NO_SIGN_REQUEST", "").upper() in {"YES", "TRUE", "1"}:
        child_env["AWS_NO_SIGN_REQUEST"] = "YES"
    child_env["AWS_EC2_METADATA_DISABLED"] = "true"
    child = subprocess.Popen([sys.executable, "-m", "honua_customcode_harness", "--credential-free-child"], env=child_env)
    def forward(signum, _frame):
        if child.poll() is None:
            child.send_signal(signum)
    signal.signal(signal.SIGTERM, forward)
    signal.signal(signal.SIGINT, forward)
    return child.wait()
