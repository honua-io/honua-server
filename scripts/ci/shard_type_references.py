"""Rank candidate shards whose runnable test classes name changed product types."""

from __future__ import annotations

import re
import sys
from pathlib import Path
from typing import Any, Callable, Sequence

_DECLARED_TYPE_RE = re.compile(r"\b(?:class|record|struct|interface|enum)\s+([A-Z][A-Za-z0-9_]{3,})\b")
_MAX_DECLARED_TYPES = 200
_GENERIC_TYPE_NAMES = frozenset({
    "Adapter", "Builder", "Catalog", "Client", "Command", "Config", "Configuration",
    "Constants", "Context", "Controller", "Data", "Detail", "Details", "Endpoint",
    "Endpoints", "Entry", "Error", "Event", "Extensions", "Factory", "Filter",
    "Handler", "Helper", "Helpers", "Info", "Item", "Manager", "Mapper", "Metadata",
    "Model", "Node", "Options", "Parser", "Program", "Provider", "Query", "Reader",
    "Record", "Registry", "Request", "Response", "Result", "Service", "Settings",
    "Startup", "State", "Status", "Store", "Summary", "Tests", "Validator", "Writer",
})


def declared_product_types(root: Path, changed_files: Sequence[str]) -> list[str]:
    """Distinct C# type names declared in changed product files under src/."""
    names: set[str] = set()
    for rel in changed_files:
        if not (rel.startswith("src/") and rel.endswith(".cs")):
            continue
        path = root / rel
        if not path.is_file():
            continue
        try:
            text = path.read_text(encoding="utf-8", errors="replace")
        except OSError:
            continue
        for match in _DECLARED_TYPE_RE.finditer(text):
            name = match.group(1)
            if name not in _GENERIC_TYPE_NAMES:
                names.add(name)
                if len(names) > _MAX_DECLARED_TYPES:
                    return []
    return sorted(names)


def _matching_classes(
    root: Path,
    classes: dict[str, dict[str, Any]],
    pattern: re.Pattern[str],
) -> list[tuple[str, dict[str, Any]]]:
    file_hits: dict[str, bool] = {}

    def file_matches(rel: str) -> bool:
        cached = file_hits.get(rel)
        if cached is not None:
            return cached
        try:
            matched = bool(pattern.search((root / rel).read_text(encoding="utf-8", errors="replace")))
        except OSError:
            matched = False
        file_hits[rel] = matched
        return matched

    return [
        (fqn, entry)
        for fqn, entry in classes.items()
        if any(file_matches(src) for src in entry["src"])
    ]


def _score_shards(
    shards: Sequence[dict[str, Any]],
    matching: Sequence[tuple[str, dict[str, Any]]],
    helpers: tuple[Any, Callable[[str, dict[str, Any]], list[str]], Callable[[dict[str, Any]], set[str]]],
) -> dict[str, int]:
    coverage, runnable_for, projects_of = helpers
    runnable = {fqn: runnable_for(fqn, entry) for fqn, entry in matching}
    hits: dict[str, int] = {}
    for shard in shards:
        projects = projects_of(shard)
        count = sum(
            1
            for fqn, entry in matching
            if entry["csproj"] in projects
            and any(
                coverage.shard_claims(shard["filter"], f"{entry.get('fqn', fqn)}.{method}")
                for method in runnable[fqn]
            )
        )
        if count:
            hits[shard["name"]] = count
    return hits


def count_type_reference_hits(
    context: tuple[Path, dict[str, Any], Sequence[str]],
    loaders: tuple[Callable[[Path], tuple[Any, dict[str, dict[str, Any]]]], Callable[[Path, str, dict[str, Any]], list[str]], Callable[[dict[str, Any]], set[str]]],
) -> dict[str, int] | None:
    """Runnable test classes per shard whose source names a type declared in a changed src/ file."""
    root, config, changed_files = context
    load_coverage, runnable_methods, shard_projects = loaders
    type_names = declared_product_types(root, changed_files)
    if not type_names:
        return {}
    pattern = re.compile(r"\b(?:" + "|".join(re.escape(name) for name in type_names) + r")\b")
    try:
        coverage, classes = load_coverage(root)
        matching = _matching_classes(root, classes, pattern)
        if not matching:
            return {}
        return _score_shards(
            config["shards"],
            matching,
            (coverage, lambda fqn, entry: runnable_methods(root, fqn, entry), shard_projects),
        )
    except Exception as error:  # noqa: BLE001 - fail-open by design
        print(f"::debug::type-reference ranking unavailable: {error}", file=sys.stderr)
        return None
