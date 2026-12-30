#!/usr/bin/env python3
"""Write the release promise receipts honua-server's own producers owe the release gate.

The release repository admits a candidate only from `honua.release-promise-receipt/v2` receipts that
name its candidate ID (the sha256 of its platform-lock.json), record executed checks with none failed,
and observe the image index digest the lock pins. Each producer uploads them in a
`release-promise-receipts` artifact, one `<row>.json` at the artifact root.

`serverDigest` is reported only when the registry shows the digest is an image index whose every
linux child carries the tested commit as its revision label, so a receipt never vouches for an image
the run did not test. A run that is not a full candidate run, or whose verdict failed, writes a
receipt with status `fail` and the counts it measured.
"""

from __future__ import annotations

import argparse
from collections.abc import Callable
import datetime as dt
import json
from pathlib import Path
import re
import subprocess
import sys
from typing import Any, NamedTuple

RECEIPT_SCHEMA = "honua.release-promise-receipt/v2"
ARTIFACT = "release-promise-receipts"
SERVER_REPOSITORY = "ghcr.io/honua-io/honua-server"
REVISION_LABEL = "org.opencontainers.image.revision"
INDEX_MEDIA_TYPES = frozenset({
    "application/vnd.oci.image.index.v1+json",
    "application/vnd.docker.distribution.manifest.list.v2+json",
})
DIGEST_RE = re.compile(r"sha256:[0-9a-f]{64}")
SHA_RE = re.compile(r"[0-9a-f]{40}")
SUCCESS = "success"
FULL_SCOPE = "full"
REQUIRED_CITE_CANDIDATE_ARCH = "arm64"
CITE_ARCHITECTURES = frozenset({"amd64", "arm64"})

Inspect = Callable[[list[str]], str]


class Checks(NamedTuple):
    total: int
    failed: int


class Measurement(NamedTuple):
    """What one producer run measured: its counted checks, the index it tested and whether it may pass."""

    checks: Checks
    server_digest: str | None
    verdict_passed: bool


def utc_now() -> str:
    return dt.datetime.now(dt.UTC).strftime("%Y-%m-%dT%H:%M:%SZ")


def require_digest(value: str, name: str) -> str:
    if not DIGEST_RE.fullmatch(value):
        raise ValueError(f"{name} must be sha256:<64 lowercase hex>")
    return value


def build_receipt(row: str, candidate_id: str, measurement: Measurement) -> dict[str, Any]:
    """The row's receipt. It passes only on executed checks, none failed, a passing verdict and a bound index."""
    checks, server_digest, verdict_passed = measurement
    if not 0 <= checks.failed <= checks.total:
        raise ValueError(f"failed checks ({checks.failed}) must be between 0 and the total ({checks.total})")
    passed = checks.total > 0 and checks.failed == 0 and verdict_passed and server_digest is not None
    return {
        "schema": RECEIPT_SCHEMA,
        "row": row,
        "candidateId": require_digest(candidate_id, "candidate ID"),
        "executed": True,
        "checks": {"total": checks.total, "failed": checks.failed},
        "status": "pass" if passed else "fail",
        "observedAt": utc_now(),
        "observed": {"serverDigest": server_digest} if server_digest else {},
    }


def write_receipt(directory: Path, receipt: dict[str, Any]) -> Path:
    """Write the receipt at the artifact root under the file name the release contract gives its row."""
    directory.mkdir(parents=True, exist_ok=True)
    path = directory / f"{receipt['row']}.json"
    path.write_text(json.dumps(receipt, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    return path


def _docker_inspect(arguments: list[str]) -> str:
    return subprocess.check_output(["docker", "buildx", "imagetools", "inspect", *arguments], text=True)


def _linux_children(index: dict[str, Any]) -> list[str]:
    return [entry["digest"] for entry in index.get("manifests") or []
            if (entry.get("platform") or {}).get("os") == "linux" and DIGEST_RE.fullmatch(str(entry.get("digest")))]


def _child_revision(child: str, inspect: Inspect) -> str | None:
    config = json.loads(inspect([f"{SERVER_REPOSITORY}@{child}", "--format", "{{json .Image}}"]))
    return ((config.get("config") or {}).get("Labels") or {}).get(REVISION_LABEL)


def verified_index_digest(digest: str, source_sha: str, inspect: Inspect | None = None) -> str | None:
    """The digest when the registry holds it as an index whose every linux child was built from source_sha."""
    if not DIGEST_RE.fullmatch(digest) or not SHA_RE.fullmatch(source_sha):
        return None
    inspect = inspect or _docker_inspect
    try:
        index = json.loads(inspect([f"{SERVER_REPOSITORY}@{digest}", "--raw"]))
        if index.get("mediaType") not in INDEX_MEDIA_TYPES:
            return None
        children = _linux_children(index)
        revisions = {_child_revision(child, inspect) for child in children}
    except (subprocess.CalledProcessError, OSError, ValueError, AttributeError) as error:
        print(f"::warning::cannot read image index {digest}: {error}", file=sys.stderr)
        return None
    return digest if children and revisions == {source_sha} else None


def lane_checks(lanes: list[str], needs: dict[str, Any], scope: str) -> Checks:
    """Every certification lane is a check; one that did not succeed, or ran outside a full run, failed."""
    if not lanes:
        raise ValueError("no certification lanes named")
    succeeded = [lane for lane in lanes if (needs.get(lane) or {}).get("result") == SUCCESS]
    failed = len(lanes) if scope != FULL_SCOPE else len(lanes) - len(succeeded)
    return Checks(len(lanes), failed)


def cite_checks(summary: dict[str, Any] | None) -> Checks:
    """Every CITE test executed is a check; one that did not pass (failed, skipped or undecided) failed."""
    suites = (summary or {}).get("suites") or []
    total = sum(int(suite.get("totalTests") or 0) for suite in suites)
    passed = sum(int(suite.get("passed") or 0) for suite in suites)
    return Checks(total, total - min(passed, total))


def _image_digest(reference: str) -> str:
    repository, separator, digest = reference.partition("@")
    if not separator or repository != SERVER_REPOSITORY:
        raise ValueError(f"the tested image must be {SERVER_REPOSITORY}@sha256:<digest>")
    return require_digest(digest, "the tested image digest")


def _read_json(path: Path) -> dict[str, Any] | None:
    try:
        document = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None
    return document if isinstance(document, dict) else None


def _full_ci(args: argparse.Namespace) -> dict[str, Any]:
    checks = lane_checks(args.lanes.split(), json.loads(args.needs), args.scope)
    digest = verified_index_digest(args.server_digest, args.source_sha) if args.server_digest else None
    return build_receipt("full-ci", args.candidate_id, Measurement(checks, digest, args.scope == FULL_SCOPE))


def _cite(args: argparse.Namespace) -> dict[str, Any]:
    checks = cite_checks(_read_json(args.summary))
    digest = verified_index_digest(_image_digest(args.server_image), args.source_sha) if args.server_image else None
    architecture = args.architecture.strip().lower()
    if architecture and architecture not in CITE_ARCHITECTURES:
        raise ValueError(f"--architecture must be amd64 or arm64 (got {args.architecture!r})")
    verdict_passed = args.verdict_outcome == SUCCESS and architecture == REQUIRED_CITE_CANDIDATE_ARCH
    receipt = build_receipt("cite", args.candidate_id, Measurement(checks, digest, verdict_passed))
    if architecture:
        receipt["architecture"] = architecture
    return receipt


def _parse_args(argv: list[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    rows = parser.add_subparsers(dest="row", required=True)
    full_ci = rows.add_parser("full-ci", help="ci.yml: one check per certification lane")
    full_ci.add_argument("--lanes", required=True, help="space-separated certification lane job ids")
    full_ci.add_argument("--needs", required=True, help="the receipt job's toJSON(needs)")
    full_ci.add_argument("--scope", required=True, help="'full' for a full-matrix candidate run")
    full_ci.add_argument("--server-digest", default="", help="candidate image index digest")
    full_ci.set_defaults(build=_full_ci)
    cite = rows.add_parser("cite", help="cite-evidence-report.yml: one check per CITE test")
    cite.add_argument("--summary", type=Path, required=True, help="conformance-summary.json")
    cite.add_argument("--verdict-outcome", required=True, help="outcome of the run's conformance verdict step")
    cite.add_argument("--server-image", default="", help=f"{SERVER_REPOSITORY}@<index digest> the suites ran")
    cite.add_argument("--architecture", default="", help="tested container architecture (arm64 required for candidates)")
    cite.set_defaults(build=_cite)
    for command in (full_ci, cite):
        command.add_argument("--candidate-id", required=True)
        command.add_argument("--source-sha", required=True, help="the commit the run tested")
        command.add_argument("--out-dir", type=Path, required=True)
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = _parse_args(argv)
    try:
        receipt = args.build(args)
    except ValueError as error:
        print(f"::error::{args.row} release promise receipt: {error}", file=sys.stderr)
        return 1
    path = write_receipt(args.out_dir, receipt)
    checks = receipt["checks"]
    print(f"{path.name}: {receipt['status']}, {checks['failed']} of {checks['total']} checks failed, "
          f"serverDigest {receipt['observed'].get('serverDigest', 'not observed')}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
