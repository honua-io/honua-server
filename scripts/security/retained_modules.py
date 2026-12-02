#!/usr/bin/env python3
"""Parse retained assemblies from eng/Honua.ProtocolProfiles.props.

While Honua.Ai, Honua.Geoprocessing, or other assemblies are retained in the
shipped protocol profile, OpenVEX and advisory matching must not mark their
CVEs as not_affected.
"""

from __future__ import annotations

import json
from pathlib import Path
import re

ROOT = Path(__file__).resolve().parents[2]
PROPS_PATH = ROOT / "eng/Honua.ProtocolProfiles.props"
_RETAINED_RE = re.compile(r"<_HonuaProtocolRetainedJson>\s*(.*?)\s*</_HonuaProtocolRetainedJson>")


def load_retained_modules(props_path: Path = PROPS_PATH) -> frozenset[str]:
    """Return lowercased assembly names retained by eng/Honua.ProtocolProfiles.props."""
    text = Path(props_path).read_text(encoding="utf-8")
    match = _RETAINED_RE.search(text)
    if match is None:
        raise ValueError(f"_HonuaProtocolRetainedJson not found in {props_path}")
    items = json.loads(match.group(1))
    if not isinstance(items, list) or not all(isinstance(i, str) and i.strip() for i in items):
        raise ValueError(f"Invalid _HonuaProtocolRetainedJson list in {props_path}")
    return frozenset(item.strip().lower() for item in items)


def _extract_package_name(identifier: str) -> str:
    raw = identifier.strip()
    if raw.lower().startswith("pkg:"):
        without_query = raw.split("?", 1)[0].split("#", 1)[0]
        without_version = without_query.split("@", 1)[0]
        return without_version.rsplit("/", 1)[-1].strip().lower()
    return raw.lower()


def find_retained_module(identifier: str, retained: frozenset[str]) -> str | None:
    """Return the matched retained module name if identifier targets a retained assembly."""
    name = _extract_package_name(identifier)
    if not name:
        return None
    for module in sorted(retained):
        if name == module or name.startswith(f"{module}.") or name.startswith(f"{module}-"):
            return module
    return None
