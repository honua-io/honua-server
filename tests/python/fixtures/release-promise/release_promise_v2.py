#!/usr/bin/env python3
"""Release promise v2: admit a candidate from row receipts and recorded rulings only.

The candidate ID is the sha256 of the platform-lock.json bytes. A row passes only on a receipt that
names that ID, records an executed check set with zero failures, and reports observed identities equal
to the lock. The newest trunk run that names the candidate decides each producer workflow; a run whose
receipt is missing, stubbed or bound to another candidate satisfies nothing. A waiver in the rulings
file can excuse one row for one candidate, never a row in NON_WAIVABLE.
"""
from __future__ import annotations

import datetime as dt
import hashlib
import json
import re
import sys
from dataclasses import dataclass, field
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "certification"))
from execution_order import AmbiguousOrder, instant, latest_execution  # noqa: E402
from sdk_baselines import SDK_COMPONENTS  # noqa: E402
import static_bundle  # noqa: E402

ROOT = Path(__file__).resolve().parents[1]
CONTRACT = ROOT / "certification" / "release-promise.v2.json"
RULINGS = ROOT / "certification" / "rulings.v1.json"
CONTRACT_SCHEMA = "honua.release-promise-contract/v2"
RECEIPT_SCHEMA = "honua.release-promise-receipt/v2"
REPORT_SCHEMA = "honua.release-promise-report/v2"
RULINGS_SCHEMA = "honua.release-rulings/v1"
ROW_IDS = (
    "install", "journey-installed", "clients-through-waf", "runs-itself", "live-regression", "exploratory",
    "full-ci", "cite", "aot-regression", "aot-soak", "security-regression", "agent-default-deny",
    "sdk-contract", "supply", "security-open-high",
)
NON_WAIVABLE = frozenset({
    "install", "journey-installed", "clients-through-waf", "live-regression", "exploratory", "security-open-high",
})
IDENTITIES = (
    "serverDigest", "installerSha", "templateSha256", "qualificationTemplateSha256",
    "consoleBundleSha256", "sdkVersions",
)
PRODUCER_STATES = ("built", "planned")
MANIFEST_INPUT = "manifest-input"
SECURITY_SUMMARY_ROW = "security-open-high"
SECURITY_SUMMARY_ACTORS = frozenset({"mikemcdougall"})
TRUSTED_EVENTS = frozenset({"workflow_dispatch", "schedule", "repository_dispatch", "workflow_run"})
DIGEST_RE = re.compile(r"sha256:[0-9a-f]{64}")
SHA_RE = re.compile(r"[0-9a-f]{40}")
UNBOUND_VALUES = (None, "", "pending")


def candidate_id(lock_bytes: bytes) -> str:
    return "sha256:" + hashlib.sha256(lock_bytes).hexdigest()


def _row_problems(row: dict) -> list[str]:
    name = row.get("id")
    producer = row.get("producer")
    problems = []
    if not isinstance(producer, dict) or producer.get("state") not in PRODUCER_STATES:
        return [f"row {name}: producer state must be one of {list(PRODUCER_STATES)}"]
    if name == SECURITY_SUMMARY_ROW:
        if producer.get("source") != MANIFEST_INPUT or "workflows" in producer:
            problems.append(f"row {name}: must be a manifest input, not a workflow")
    else:
        workflows = producer.get("workflows")
        if not re.fullmatch(r"honua-io/[a-z0-9-]+", str(producer.get("repo", ""))):
            problems.append(f"row {name}: producer repo must be honua-io/<name>")
        if (not isinstance(workflows, list) or not workflows
                or any(not re.fullmatch(r"[a-z0-9-]+\.yml", str(item)) for item in workflows)):
            problems.append(f"row {name}: producer workflows must be a non-empty list of workflow files")
    if row.get("receipt") != f"{name}.json":
        problems.append(f"row {name}: receipt must be {name}.json")
    observes = row.get("observes")
    if not isinstance(observes, list) or not observes or any(item not in IDENTITIES for item in observes):
        problems.append(f"row {name}: observes must list identities from {list(IDENTITIES)}")
    if row.get("required") != ["rc", "ga"]:
        problems.append(f"row {name}: every v2 row is required for rc and ga")
    if not str(row.get("criterion", "")).strip():
        problems.append(f"row {name}: criterion is required")
    return problems


def contract_problems(doc: object) -> list[str]:
    if not isinstance(doc, dict) or doc.get("schema") != CONTRACT_SCHEMA:
        return [f"release promise must declare schema {CONTRACT_SCHEMA}"]
    rows = doc.get("rows")
    if not isinstance(rows, list) or any(not isinstance(row, dict) for row in rows):
        return ["release promise rows must be a list of objects"]
    problems = []
    if tuple(row.get("id") for row in rows) != ROW_IDS:
        problems.append(f"release promise rows must be exactly {list(ROW_IDS)} in order")
    if doc.get("receiptSchema") != RECEIPT_SCHEMA or doc.get("artifact") != "release-promise-receipts":
        problems.append("release promise must name the v2 receipt schema and the release-promise-receipts artifact")
    if type(doc.get("windowDays")) is not int or doc["windowDays"] <= 0:
        problems.append("release promise windowDays must be a positive integer")
    for row in rows:
        problems.extend(_row_problems(row))
    return problems


def load_contract(path: Path = CONTRACT) -> dict:
    doc = json.loads(path.read_text(encoding="utf-8"))
    problems = contract_problems(doc)
    if problems:
        raise ValueError("; ".join(problems))
    return doc


def _artifact(component: object, kind: str) -> dict:
    artifacts = component.get("artifacts") if isinstance(component, dict) else None
    found = [item for item in artifacts or [] if isinstance(item, dict) and item.get("kind") == kind]
    return found[0] if len(found) == 1 else {}


def _bound(value: object) -> object:
    return None if value in UNBOUND_VALUES else value


def _sdk_versions(components: dict) -> dict | None:
    versions = {artifact.get("coordinate"): artifact.get("version")
                for name in SDK_COMPONENTS
                for artifact in (components.get(name) or {}).get("artifacts") or []
                if isinstance(artifact, dict)}
    return versions if versions and all(versions.values()) else None


def lock_identities(lock: dict) -> dict:
    """The identities a receipt must observe, read from the lock; None where the lock binds nothing."""
    components = lock.get("components") if isinstance(lock.get("components"), dict) else {}
    console = components.get("honua-console") or {}
    installer = lock.get("installer") if isinstance(lock.get("installer"), dict) else {}
    package = installer.get("package") if isinstance(installer.get("package"), dict) else {}
    qualification = (installer.get("qualificationPackage")
                     if isinstance(installer.get("qualificationPackage"), dict) else {})
    template_sha = _bound(package.get("templateSha256"))
    qualification_sha = _bound(qualification.get("templateSha256"))
    if template_sha is not None and qualification_sha == template_sha:
        qualification_sha = None
    return {
        "serverDigest": _bound(_artifact(components.get("honua-server"), "image").get("digest")),
        "installerSha": _bound(installer.get("revision")),
        "templateSha256": template_sha,
        "qualificationTemplateSha256": qualification_sha,
        "consoleBundleSha256": _bound(_artifact(console, static_bundle.KIND).get("sha256")),
        "sdkVersions": _sdk_versions(components),
    }


@dataclass(frozen=True)
class Candidate:
    """The candidate under admission: its ID and the identities its lock binds."""
    id: str
    identities: dict
    server_sha: str | None

    @classmethod
    def from_lock(cls, lock_bytes: bytes) -> "Candidate":
        lock = json.loads(lock_bytes)
        if not isinstance(lock, dict):
            raise ValueError("platform lock must be a JSON object")
        server = (lock.get("components") or {}).get("honua-server") or {}
        return cls(candidate_id(lock_bytes), lock_identities(lock), (server.get("source") or {}).get("revision"))


def _identity_problem(observed: object, row: dict, candidate: Candidate) -> str | None:
    if not isinstance(observed, dict):
        return "receipt records no observed identities"
    for name in row["observes"]:
        if candidate.identities.get(name) is None:
            return f"the lock binds no {name}"
        if name not in observed:
            return f"receipt does not observe {name}"
    for name in IDENTITIES:
        if name in observed and observed[name] != candidate.identities.get(name):
            return f"observed {name} differs from the lock"
    return None


def _checks_problem(checks: object) -> str | None:
    if not isinstance(checks, dict):
        return "receipt records no check counts"
    total, failed = checks.get("total"), checks.get("failed")
    if type(total) is not int or total <= 0:
        return "receipt records no executed checks"
    if type(failed) is not int or not 0 <= failed <= total:
        return "receipt failed-check count is invalid"
    if failed:
        return f"{failed} of {total} checks failed"
    return None


def receipt_problem(doc: object, row: dict, candidate: Candidate) -> str | None:
    """Why this receipt does not pass the row for this candidate, or None when it does."""
    if not isinstance(doc, dict):
        return "no receipt"
    if doc.get("schema") != RECEIPT_SCHEMA or doc.get("row") != row["id"]:
        return f"receipt is not a {RECEIPT_SCHEMA} receipt for {row['id']}"
    if doc.get("candidateId") != candidate.id:
        return "receipt names another candidate"
    if doc.get("executed") is not True:
        return "receipt does not record executed: true"
    problem = _checks_problem(doc.get("checks"))
    if problem:
        return problem
    if doc.get("status") != "pass":
        return f"receipt status is {doc.get('status')!r}"
    problem = _identity_problem(doc.get("observed"), row, candidate)
    if problem:
        return problem
    if row["id"] == SECURITY_SUMMARY_ROW and (type(doc.get("openHighFindings")) is not int
                                               or doc["openHighFindings"] != 0):
        return "open high findings are not zero"
    return None


@dataclass(frozen=True)
class Admission:
    """What every row is judged against: the candidate, the window ending now, and the recorded rulings."""
    candidate: Candidate
    now: dt.datetime
    window: dt.timedelta
    rulings: dict = field(default_factory=lambda: {"schema": RULINGS_SCHEMA, "waivers": []})


@dataclass(frozen=True)
class WorkflowRuns:
    repo: str
    workflow: str
    runs: list


def _named_candidates(run: dict) -> set[str]:
    receipt = run.get("receipt")
    named = set(DIGEST_RE.findall(str(run.get("display_title") or "")))
    if isinstance(receipt, dict) and isinstance(receipt.get("candidateId"), str):
        named.add(receipt["candidateId"])
    return named


def _failed_retry(run: dict) -> bool:
    """A dispatched run that names no candidate and did not succeed: a retry that failed before writing its
    receipt. Routine scheduled runs and green runs without a receipt are not retries."""
    return (not _named_candidates(run) and run.get("event") == "workflow_dispatch"
            and run.get("conclusion") != "success")


def _candidate_runs(runs: list[dict], candidate: Candidate) -> list[dict]:
    """Runs that name the candidate, plus every later failed retry, so an older pass never outlives it."""
    naming = [run for run in runs if candidate.id in _named_candidates(run)]
    starts = [instant(run.get("run_started_at")) for run in naming]
    if not naming or None in starts:
        return naming
    first = min(starts)
    retries = [run for run in runs if _failed_retry(run) and (instant(run.get("run_started_at")) or first) > first]
    return naming + retries


def _run_problem(run: dict, produced: WorkflowRuns, admission: Admission) -> str | None:
    started, ended = instant(run.get("run_started_at")), instant(run.get("updated_at"))
    if (run.get("status") != "completed" or run.get("head_branch") != "trunk"
            or (run.get("head_repository") or {}).get("full_name") != produced.repo
            or run.get("event") not in TRUSTED_EVENTS or run.get("path") != f".github/workflows/{produced.workflow}"):
        return "run is not a completed trusted trunk run of the producer"
    if run.get("conclusion") != "success":
        return f"run conclusion {run.get('conclusion')}"
    if started is None or ended is None or ended < admission.now - admission.window:
        return "run is outside the admission window"
    observed = instant((run.get("receipt") or {}).get("observedAt"))
    if observed is None or not started <= observed <= ended:
        return "receipt observedAt is not inside its run"
    return None


def _workflow_verdict(row: dict, produced: WorkflowRuns, admission: Admission) -> tuple[str | None, dict]:
    workflow = produced.workflow
    related = _candidate_runs(produced.runs, admission.candidate)
    if not related:
        return f"{workflow}: no run names this candidate", {}
    try:
        run = latest_execution(related)
    except AmbiguousOrder as exc:
        return f"{workflow}: {exc}", {}
    problem = (_run_problem(run, produced, admission)
               or receipt_problem(run.get("receipt"), row, admission.candidate))
    return (f"{workflow}: {problem}" if problem else None), run


def _manifest_input_verdict(row: dict, supplied: dict | None, admission: Admission) -> str | None:
    if not supplied:
        return "no manifest input supplied"
    if supplied.get("actor") not in SECURITY_SUMMARY_ACTORS:
        return "manifest input actor is not trusted"
    receipt = supplied.get("receipt")
    observed = instant((receipt or {}).get("observedAt")) if isinstance(receipt, dict) else None
    if observed is None or not admission.now - admission.window <= observed <= admission.now:
        return "manifest input observedAt is outside the admission window"
    return receipt_problem(receipt, row, admission.candidate)


def evaluate_row(row: dict, record: dict, admission: Admission) -> dict:
    result = {"id": row["id"], "group": row["group"], "status": "FAIL"}
    producer = row["producer"]
    if producer["state"] != "built":
        return {**result, "reason": "producer is not built yet"}
    if producer.get("source") == MANIFEST_INPUT:
        supplied = record.get(MANIFEST_INPUT)
        problem = _manifest_input_verdict(row, supplied, admission)
        if problem:
            return {**result, "reason": problem}
        receipt = supplied["receipt"]
        canonical = json.dumps(receipt, sort_keys=True, separators=(",", ":")).encode("utf-8")
        return {**result, "status": "PASS", "reason": "pass", "observedAt": receipt["observedAt"],
                "actor": supplied["actor"], "summarySha256": hashlib.sha256(canonical).hexdigest()}
    runs = []
    for workflow in producer["workflows"]:
        produced = WorkflowRuns(producer["repo"], workflow, record.get(workflow) or [])
        problem, run = _workflow_verdict(row, produced, admission)
        if problem:
            return {**result, "reason": problem}
        runs.append(run.get("html_url"))
    return {**result, "status": "PASS", "reason": "pass", "runs": runs}


def _waiver_problems(index: int, waiver: object, row_ids: set) -> list[str]:
    where = f"rulings waivers[{index}]"
    if not isinstance(waiver, dict) or set(waiver) != {"row", "candidateId", "reason", "ruledOn"}:
        return [f"{where}: must have exactly row, candidateId, reason and ruledOn"]
    problems = []
    if waiver["row"] not in row_ids:
        problems.append(f"{where}: row {waiver['row']!r} is not a release promise row")
    elif waiver["row"] in NON_WAIVABLE:
        problems.append(f"{where}: row {waiver['row']} cannot be waived")
    if not isinstance(waiver["candidateId"], str) or not DIGEST_RE.fullmatch(waiver["candidateId"]):
        problems.append(f"{where}: candidateId must be sha256:<64 hex>")
    if not isinstance(waiver["reason"], str) or not waiver["reason"].strip():
        problems.append(f"{where}: reason is required")
    try:
        dt.date.fromisoformat(str(waiver["ruledOn"]))
    except ValueError:
        problems.append(f"{where}: ruledOn must be an ISO date")
    return problems


def rulings_problems(doc: object, row_ids: tuple = ROW_IDS) -> list[str]:
    if not isinstance(doc, dict) or doc.get("schema") != RULINGS_SCHEMA or not isinstance(doc.get("waivers"), list):
        return [f"rulings must declare schema {RULINGS_SCHEMA} and a waivers list"]
    problems = [problem for index, waiver in enumerate(doc["waivers"])
                for problem in _waiver_problems(index, waiver, set(row_ids))]
    keys = [(w.get("row"), w.get("candidateId")) for w in doc["waivers"] if isinstance(w, dict)]
    if len(keys) != len(set(keys)):
        problems.append("rulings: a row and candidate may be waived only once")
    return problems


def _apply_rulings(rows: list[dict], rulings: dict, candidate: Candidate) -> tuple[list[dict], list[dict]]:
    """Rows with valid waivers for this candidate marked WAIVED, and the waivers refused for it."""
    waivers = [w for w in rulings.get("waivers") or [] if isinstance(w, dict) and w.get("candidateId") == candidate.id]
    refused = []
    by_row = {}
    for index, waiver in enumerate(waivers):
        problems = _waiver_problems(index, waiver, set(ROW_IDS))
        if problems:
            refused.append({**waiver, "refused": "; ".join(problems)})
        else:
            by_row[waiver["row"]] = waiver
    marked = [{**row, "status": "WAIVED", "waiver": by_row[row["id"]]}
              if row["status"] != "PASS" and row["id"] in by_row else row for row in rows]
    return marked, refused


def evaluate(contract: dict, records: dict, admission: Admission) -> dict:
    """The admission report for one candidate. Admissible only when every row passes or is validly waived."""
    rows = [evaluate_row(row, records.get(row["id"]) or {}, admission) for row in contract["rows"]]
    rows, refused = _apply_rulings(rows, admission.rulings, admission.candidate)
    red = [row["id"] for row in rows if row["status"] not in ("PASS", "WAIVED")]
    return {
        "schema": REPORT_SCHEMA,
        "candidateId": admission.candidate.id,
        "evaluatedAt": admission.now.replace(microsecond=0).isoformat(),
        "admissible": not red and not refused,
        "red": red,
        "rows": rows,
        "waivers": [row["waiver"] for row in rows if row["status"] == "WAIVED"],
        "refusedWaivers": refused,
    }


def render_markdown(report: dict) -> str:
    lines = [f"Candidate `{report['candidateId']}`. Admissible: **{'yes' if report['admissible'] else 'no'}**", "",
             "| Row | Status | Reason |", "|---|---|---|"]
    lines += [f"| `{row['id']}` | {row['status']} | {row.get('reason', '')} |" for row in report["rows"]]
    for waiver in report["waivers"]:
        lines.append(f"\nWaived `{waiver['row']}` (ruled {waiver['ruledOn']}): {waiver['reason']}")
    for waiver in report["refusedWaivers"]:
        lines.append(f"\nRefused waiver for `{waiver.get('row')}`: {waiver['refused']}")
    return "\n".join(lines) + "\n"
