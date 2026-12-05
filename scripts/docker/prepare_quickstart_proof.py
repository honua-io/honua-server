#!/usr/bin/env python3
"""Select an official candidate archive and prepare an isolated installation proof input."""
import argparse
import base64
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess

from validate_shipped_quickstart import unpack

REPOSITORY = "honua-io/honua-server"


def github(*arguments: str) -> str:
    result = subprocess.run(["gh", *arguments], stdin=subprocess.DEVNULL, capture_output=True,
                            text=True, timeout=180)
    if result.returncode:
        raise RuntimeError("Candidate artifact lookup failed; output withheld")
    return result.stdout


class CandidateArchiveUnavailable(ValueError):
    """An official archive has not been published for the requested revision."""


def select_candidate(expected_source: str | None = None) -> tuple[dict, str]:
    source_filter = f"&head_sha={expected_source}" if expected_source else ""
    runs = json.loads(github("api", f"repos/{REPOSITORY}/actions/workflows/nightly-container-build.yml/runs"
                            f"?status=success&per_page=30{source_filter}"))["workflow_runs"]
    for run in runs:
        if run.get("conclusion") != "success" or run.get("event") not in ("schedule", "workflow_dispatch") or (
                run.get("head_repository") or {}).get("full_name") != REPOSITORY:
            continue
        sha = run["head_sha"]
        if not re.fullmatch(r"[a-f0-9]{40}", sha) or (expected_source and sha != expected_source):
            continue
        if run["head_branch"] not in ("trunk", "nightly-candidate-" + sha[:7]):
            continue
        name = "honua-compose-quickstart-" + sha[:7]
        artifacts = json.loads(github("api", f"repos/{REPOSITORY}/actions/runs/{int(run['id'])}/artifacts"))["artifacts"]
        if any(artifact["name"] == name and not artifact["expired"] for artifact in artifacts):
            return run, name
    scope = f" for source {expected_source}" if expected_source else ""
    raise CandidateArchiveUnavailable(f"No successful official candidate run has an available quickstart archive{scope}")


def write_availability(output: Path, *, available: bool) -> None:
    with output.open("a") as stream:
        stream.write(f"available={str(available).lower()}\n")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--source-sha", help="Require an official archive for this exact source revision")
    parser.add_argument("--github-output", type=Path)
    args = parser.parse_args()
    if args.output.exists():
        raise ValueError("Proof output must be a new directory")
    if args.source_sha and not re.fullmatch(r"[a-f0-9]{40}", args.source_sha):
        raise ValueError("Source revision must be a full commit identifier")
    try:
        run, name = select_candidate(args.source_sha)
    except CandidateArchiveUnavailable as error:
        if not (args.source_sha and args.github_output):
            raise
        message = f"Archive installation not qualified. {error}."
        print(message, flush=True)
        if summary := os.environ.get("GITHUB_STEP_SUMMARY"):
            with Path(summary).open("a") as stream:
                stream.write(f"{message}\n")
        write_availability(args.github_output, available=False)
        return
    args.output.mkdir(parents=True)
    print(f"Selected official candidate run {run['id']} at {run['head_sha']}: {name}", flush=True)
    download = args.output / "published"
    github("run", "download", str(run["id"]), "--repo", REPOSITORY, "--name", name, "--dir", str(download))
    archive = download / "honua-compose-quickstart.tar.gz"
    unpack(archive, download / "contents")
    published_digest = hashlib.sha256(archive.read_bytes()).hexdigest()
    source = run["head_sha"]
    for path in (archive, archive.with_name(archive.name + ".sha256")):
        path.rename(args.output / path.name)
    payload = json.loads(github("api", f"repos/{REPOSITORY}/contents/docs/get-started/quickstart.md?ref={source}"))
    document = base64.b64decode(payload["content"], validate=False)
    (args.output / "quickstart.md").write_bytes(document)
    metadata = {"packageKind": "candidate", "packageSourceSha": source, "serverSourceSha": source,
                "publishedRunId": run["id"], "publishedArchiveSha256": published_digest, "archiveSha256": published_digest}
    (args.output / "input.json").write_text(json.dumps(metadata, indent=2) + "\n")
    if args.github_output:
        write_availability(args.github_output, available=True)



if __name__ == "__main__":
    main()
