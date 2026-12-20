"""Provenance, config, and timestamp validators for OGC API EDR 1.0 diagnostics."""

from __future__ import annotations

import hashlib
import json
import re
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
from pathlib import Path

from edr_ets_catalog import DEFAULT_MAX_AGE_SECONDS, ETS_COMMIT, SUITE_NAME

SHA = re.compile(r"^[0-9a-f]{40}$")
DIGEST = re.compile(r"^sha256:[0-9a-f]{64}$")
REFERENCE_DIGEST = re.compile(r"(?:^|@)(sha256:[0-9a-f]{64})$")
FUTURE_SKEW_TOLERANCE = timedelta(seconds=300)


@dataclass
class Counts:
    total: int = 0
    passed: int = 0
    failed: int = 0
    skipped: int = 0
    canttell: int = 0

    def add(self, result: str) -> None:
        self.total += 1
        if result == "pass":
            self.passed += 1
        elif result == "fail":
            self.failed += 1
        elif result == "skip":
            self.skipped += 1
        else:
            self.canttell += 1


@dataclass(frozen=True)
class RunMetadata:
    ets_provenance_path: Path | None
    ets_exit_code: int
    started_at: str
    completed_at: str
    run_url: str
    max_age_seconds: int = DEFAULT_MAX_AGE_SECONDS
    now: datetime | None = None


def sha256_file(path: Path) -> str:
    return f"sha256:{hashlib.sha256(path.read_bytes()).hexdigest()}"


def _parse_timestamp(value: str, label: str) -> datetime:
    if (
        not isinstance(value, str)
        or not value
        or value != value.strip()
        or any(ord(ch) < 32 or ord(ch) == 127 for ch in value)
    ):
        raise ValueError(f"{label} must be a trimmed single-line ISO-8601 timestamp")
    try:
        parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError as exc:
        raise ValueError(f"{label} is not a valid ISO-8601 timestamp: {value}") from exc
    if parsed.tzinfo is None:
        raise ValueError(f"{label} must include an explicit timezone: {value}")
    return parsed.astimezone(timezone.utc)


def validate_timestamps(meta: RunMetadata) -> list[str]:
    errors: list[str] = []
    started = completed = None
    try:
        started = _parse_timestamp(meta.started_at, "startedAt")
    except ValueError as exc:
        errors.append(str(exc))
    try:
        completed = _parse_timestamp(meta.completed_at, "completedAt")
    except ValueError as exc:
        errors.append(str(exc))
    if meta.max_age_seconds <= 0:
        return errors + ["max_age_seconds must be positive"]
    if started is not None and completed is not None and completed < started:
        errors.append("completedAt precedes startedAt")
    if completed is not None:
        now_utc = (meta.now or datetime.now(timezone.utc)).astimezone(timezone.utc)
        if completed > now_utc + FUTURE_SKEW_TOLERANCE:
            errors.append("completedAt is in the future beyond clock-skew tolerance")
        age = (now_utc - completed).total_seconds()
        if age > meta.max_age_seconds:
            errors.append(f"evidence is stale: age {int(age)}s exceeds max {meta.max_age_seconds}s")
    return errors


def validate_config(path: Path) -> tuple[str | None, list[str]]:
    if not path.is_file():
        return None, ["CITE configuration file is missing"]
    digest = sha256_file(path)
    try:
        root = ET.parse(path).getroot()
    except (OSError, ET.ParseError) as exc:
        return digest, [f"Could not parse CITE configuration XML: {exc}"]
    entries = {e.get("key", ""): (e.text or "").strip() for e in root.findall("./entry")}
    iut = entries.get("iut", "")
    if not iut or not iut.rstrip("/").endswith("/edr"):
        return digest, ["CITE configuration iut entry must target an /edr endpoint"]
    return digest, []


def validate_ets_provenance(path: Path | None) -> tuple[str | None, list[str]]:
    if path is None:
        return None, ["ETS provenance file is missing"]
    if not path.is_file():
        return None, ["ETS provenance file does not exist"]
    digest = sha256_file(path)
    lines = {line.strip() for line in path.read_text(encoding="utf-8").splitlines() if line.strip()}
    errors: list[str] = []
    if f"commit={ETS_COMMIT}" not in lines:
        errors.append(f"ETS provenance commit does not match pinned {ETS_COMMIT}")
    if f"suite={SUITE_NAME}" not in lines:
        errors.append(f"ETS provenance suite does not match {SUITE_NAME}")
    return digest, errors


def _validate_requested_digest(value: dict) -> list[str]:
    requested = value.get("requestedServerImage")
    if requested is not None and not isinstance(requested, str):
        return ["server provenance requested image must be a string or null"]
    match = REFERENCE_DIGEST.search(requested) if isinstance(requested, str) else None
    if not match:
        return []
    repo_digests = value.get("serverImageRepoDigests")
    if not isinstance(repo_digests, list) or not all(isinstance(r, str) for r in repo_digests):
        return ["server provenance image repository digests must be strings"]
    inspected = {m.group(1) for r in repo_digests if (m := REFERENCE_DIGEST.search(r)) is not None}
    if match.group(1) not in inspected:
        return ["requested server image digest does not match the inspected image"]
    return []


def load_provenance(path: Path) -> tuple[dict, list[str]]:
    try:
        value = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as exc:
        raise ValueError(f"Could not read server provenance: {exc}") from exc
    if not isinstance(value, dict):
        raise ValueError("Server provenance must be an object")
    errors: list[str] = []
    if not isinstance(value.get("testedHonuaGitSha"), str) or not SHA.fullmatch(value["testedHonuaGitSha"]):
        errors.append("server provenance lacks a full tested Honua git SHA")
    if not isinstance(value.get("checkedOutHonuaGitSha"), str) or not SHA.fullmatch(value["checkedOutHonuaGitSha"]):
        errors.append("server provenance lacks a full checked-out Honua producer git SHA")
    if not isinstance(value.get("serverImageId"), str) or not DIGEST.fullmatch(value["serverImageId"]):
        errors.append("server provenance lacks an immutable server image ID")
    errors.extend(_validate_requested_digest(value))
    return value, errors


def candidate_image_digest(provenance: dict) -> str | None:
    requested = provenance.get("requestedServerImage")
    if isinstance(requested, str) and (match := REFERENCE_DIGEST.search(requested)):
        return match.group(1)
    image_id = provenance.get("serverImageId")
    return image_id if isinstance(image_id, str) and DIGEST.fullmatch(image_id) else None
