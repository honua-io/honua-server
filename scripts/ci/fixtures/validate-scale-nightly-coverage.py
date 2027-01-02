#!/usr/bin/env python3
"""Verify that every [ScaleTest] class is matched by .github/workflows/scale-nightly.yml."""

from __future__ import annotations

import re
import sys
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
TESTS_DIR = ROOT / "tests" / "dotnet"
WORKFLOW = ROOT / ".github" / "workflows" / "scale-nightly.yml"

# Classes whose required external fixtures are not yet provisioned on GitHub-hosted runners.
# Shrink-only: entries must still exist and must not already be selected by scale-nightly.yml.
UNWIRED_EXTERNAL_FIXTURE_CLASSES = {
    "CogReprojectionScaleTests": (
        "Requires generated 100 km EPSG:32633 COG fixture and S3 emulator env vars."
    ),
}

SCALE_ATTR_RE = re.compile(r"^\s*\[ScaleTest(?:\([^\]]*\))?\]", re.MULTILINE)
CLASS_DECL_RE = re.compile(r"\bclass\s+([A-Za-z_][A-Za-z0-9_]*)\b")
DOTNET_TEST_RE = re.compile(
    r"dotnet\s+test\s+([^\s\\]+\.csproj).*?--filter\s+\"([^\"]+)\"",
    re.DOTALL,
)


def discover_scale_test_classes() -> dict[str, Path]:
    found: dict[str, Path] = {}
    for cs_path in sorted(TESTS_DIR.rglob("*.cs")):
        text = cs_path.read_text(encoding="utf-8")
        for attr_match in SCALE_ATTR_RE.finditer(text):
            class_matches = list(CLASS_DECL_RE.finditer(text, 0, attr_match.start()))
            if not class_matches:
                raise AssertionError(f"Found [ScaleTest] without class declaration in {cs_path}")
            class_name = class_matches[-1].group(1)
            rel_csproj = next(
                (parent for parent in cs_path.parents if any(parent.glob("*.csproj"))),
                None,
            )
            if rel_csproj is None:
                raise AssertionError(f"Could not find enclosing .csproj for {cs_path}")
            csproj = next(rel_csproj.glob("*.csproj")).relative_to(ROOT).as_posix()
            found[class_name] = Path(csproj)
    return found


def discover_nightly_filters() -> list[tuple[str, str]]:
    workflow = yaml.safe_load(WORKFLOW.read_text(encoding="utf-8"))
    filters: list[tuple[str, str]] = []
    for job in workflow["jobs"].values():
        for step in job.get("steps", []):
            run = str(step.get("run", ""))
            for match in DOTNET_TEST_RE.finditer(run):
                filters.append((match.group(1), match.group(2)))
    return filters


def is_class_selected(class_name: str, csproj: str, filters: list[tuple[str, str]]) -> bool:
    for filter_csproj, expr in filters:
        if filter_csproj != csproj:
            continue
        if "FullyQualifiedName~" not in expr:
            if "Category=Scale" in expr:
                return True
            continue
        fqn_terms = re.findall(r"FullyQualifiedName~([A-Za-z0-9_.]+)", expr)
        if any(term in class_name for term in fqn_terms):
            return True
    return False


def main() -> int:
    classes = discover_scale_test_classes()
    filters = discover_nightly_filters()

    unselected = sorted(
        name
        for name, csproj in classes.items()
        if not is_class_selected(name, csproj.as_posix(), filters)
        and name not in UNWIRED_EXTERNAL_FIXTURE_CLASSES
    )
    stale_exemptions = sorted(
        name
        for name in UNWIRED_EXTERNAL_FIXTURE_CLASSES
        if name not in classes or is_class_selected(name, classes[name].as_posix(), filters)
    )

    errors: list[str] = []
    if unselected:
        errors.append(
            "Unselected [ScaleTest] class(es) not matched by scale-nightly.yml: "
            + ", ".join(unselected)
        )
    if stale_exemptions:
        errors.append(
            "Stale UNWIRED_EXTERNAL_FIXTURE_CLASSES entry/entries: "
            + ", ".join(stale_exemptions)
        )

    if errors:
        for err in errors:
            print(err, file=sys.stderr)
        return 1

    covered = len(classes) - len(UNWIRED_EXTERNAL_FIXTURE_CLASSES)
    print(
        f"scale-nightly coverage ok: {covered}/{len(classes)} [ScaleTest] class(es) selected "
        f"({len(UNWIRED_EXTERNAL_FIXTURE_CLASSES)} documented external-fixture gap(s))."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
