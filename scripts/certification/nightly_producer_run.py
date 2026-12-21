"""Exact nightly producer-run identity for a protocol producer workflow.

honua-release's nightly orchestrator dispatches each protocol producer with a
`nightly_dispatch_id` input and later requires each executed evidence receipt to
name, in its hashed identity, the exact run it dispatched:

    {"repository", "workflow", "run_id", "run_attempt", "dispatch_id"}

This derives that object from the GitHub Actions environment and fails closed on
anything that is not the named workflow running under `workflow_dispatch` in
honua-io/honua-server. An empty dispatch id means the run was not dispatched by
the nightly and yields no identity at all.
"""
from __future__ import annotations

import os
import re
from collections.abc import Mapping

REPOSITORY = "honua-io/honua-server"
PRODUCER_RUN_FIELDS = ("repository", "workflow", "run_id", "run_attempt", "dispatch_id")

_DISPATCH_ID = re.compile(r"nightly-certification-[1-9][0-9]*-[1-9][0-9]*")
_POSITIVE = re.compile(r"[1-9][0-9]*")
_MAX_DISPATCH_ID_LENGTH = 128


def producer_run(dispatch_id: str | None, workflow: str, environ: Mapping[str, str] | None = None) -> dict | None:
    """Return the exact five-field producer run, or None when not nightly-dispatched."""
    env = os.environ if environ is None else environ
    if not dispatch_id:
        return None
    if len(dispatch_id) > _MAX_DISPATCH_ID_LENGTH or not _DISPATCH_ID.fullmatch(dispatch_id):
        raise ValueError(
            "nightly_dispatch_id must match nightly-certification-<run>-<attempt>")
    if env.get("GITHUB_EVENT_NAME") != "workflow_dispatch":
        raise ValueError("nightly_dispatch_id is only accepted on a workflow_dispatch run")
    if env.get("GITHUB_REPOSITORY") != REPOSITORY:
        raise ValueError(f"nightly_dispatch_id is only accepted in {REPOSITORY}")
    workflow_ref = re.escape(f"{REPOSITORY}/.github/workflows/{workflow}@") + r"refs/(heads|tags)/\S+"
    if not re.fullmatch(workflow_ref, env.get("GITHUB_WORKFLOW_REF", "")):
        raise ValueError(
            f"nightly_dispatch_id requires workflow ref {REPOSITORY}/.github/workflows/"
            f"{workflow}@refs/(heads|tags)/...")
    run_id, attempt = env.get("GITHUB_RUN_ID", ""), env.get("GITHUB_RUN_ATTEMPT", "")
    if not _POSITIVE.fullmatch(run_id) or not _POSITIVE.fullmatch(attempt):
        raise ValueError("nightly_dispatch_id requires a positive GitHub run id and attempt")
    return {
        "repository": REPOSITORY,
        "workflow": workflow,
        "run_id": int(run_id),
        "run_attempt": int(attempt),
        "dispatch_id": dispatch_id,
    }
