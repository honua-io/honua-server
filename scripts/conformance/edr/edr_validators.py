"""Provenance, config, and timestamp validators for OGC API EDR 1.0 diagnostics."""

from __future__ import annotations

import hashlib
import re
import sys
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
from pathlib import Path
from urllib.parse import urlsplit

from edr_ets_catalog import DEFAULT_MAX_AGE_SECONDS, ETS_COMMIT, SUITE_NAME

CITE_DIR = str(Path(__file__).resolve().parents[1] / "cite")
if CITE_DIR not in sys.path:
    sys.path.insert(0, CITE_DIR)
from parse_ogcapi_processes_results import (  # noqa: E402
    Counts,
    _candidate_image_digest as candidate_image_digest,
    _load_provenance as load_provenance,
    _sha256 as sha256_file,
)

FUTURE_SKEW_TOLERANCE = timedelta(seconds=300)
ASCII_SPACE_CODE = 32
ASCII_DEL_CODE = 127


@dataclass(frozen=True)
class RunMetadata:
    ets_provenance_path: Path | None
    ets_exit_code: int
    started_at: str
    completed_at: str
    run_url: str
    max_age_seconds: int = DEFAULT_MAX_AGE_SECONDS
    now: datetime | None = None


def _parse_timestamp(value: str, label: str) -> datetime:
    if (
        not isinstance(value, str)
        or not value
        or value != value.strip()
        or any(ord(ch) < ASCII_SPACE_CODE or ord(ch) == ASCII_DEL_CODE for ch in value)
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
    if not urlsplit(entries.get("apiDefinition", "")).netloc:
        return digest, ["CITE configuration apiDefinition entry must be an absolute URI"]
    if not re.fullmatch(r"[1-9][0-9]*", entries.get("noofcollections", "")):
        return digest, ["CITE configuration noofcollections entry must be positive or the suite skips every query test"]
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


__all__ = [
    "Counts",
    "RunMetadata",
    "candidate_image_digest",
    "hashlib",
    "load_provenance",
    "sha256_file",
    "validate_config",
    "validate_ets_provenance",
    "validate_timestamps",
]
