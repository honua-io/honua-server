#!/usr/bin/env python3
"""Check that the default test PostGIS image matches the CloudFormation installer's PostgreSQL major version."""
from __future__ import annotations

import argparse
import os
from pathlib import Path
import re
import sys

ROOT = Path(__file__).resolve().parents[2]
FIXTURE = ROOT / "tests/dotnet/Honua.TestKit.Postgres/PostgresFixture.cs"
CI_WORKFLOW = ROOT / ".github/workflows/ci.yml"
PREPARE_SCRIPT = ROOT / "scripts/ci/prepare-testcontainer-images.sh"


def parse_default_image(fixture_path: Path) -> tuple[str, str, str]:
    text = fixture_path.read_text(encoding="utf-8")
    image_match = re.search(
        r'public\s+const\s+string\s+DefaultImage\s*=\s*"(postgis/postgis:(\d+)(?:\.\d+)*-\d+(?:\.\d+)*)"\s*;',
        text,
    )
    if not image_match:
        raise ValueError(f"Could not parse PostgresFixture.DefaultImage from {fixture_path}")
    digest_match = re.search(
        r'public\s+const\s+string\s+DefaultImageDigest\s*=\s*"(sha256:[0-9a-f]{64})"\s*;',
        text,
    )
    if not digest_match:
        raise ValueError(f"Could not parse PostgresFixture.DefaultImageDigest from {fixture_path}")
    return image_match.group(1), image_match.group(2), digest_match.group(1)


def parse_ci_baseline(workflow_path: Path) -> tuple[str, str]:
    text = workflow_path.read_text(encoding="utf-8")
    match = re.search(
        r'POSTGRES_BASELINE=\'\[\{"pg_image":"(postgis/postgis:(\d+)(?:\.\d+)*-\d+(?:\.\d+)*)"',
        text,
    )
    if not match:
        raise ValueError(f"Could not parse POSTGRES_BASELINE from {workflow_path}")
    return match.group(1), match.group(2)


def parse_installer_major(template_path: Path) -> tuple[str, str]:
    text = template_path.read_text(encoding="utf-8")
    # Locate the RDS DBInstance block for Database (Engine: postgres) and extract EngineVersion.
    match = re.search(
        r"(?ms)^\s*Engine:\s*postgres\b.*?^\s*EngineVersion:\s*(.+?)\s*$",
        text,
    )
    if not match:
        raise ValueError(f"Could not find postgres EngineVersion in {template_path}")
    raw = match.group(1)
    # Handles both `EngineVersion: '16.13'` and
    # `EngineVersion: {Fn::If: [RestoreDatabase, {Ref: 'AWS::NoValue'}, '16.13']}`.
    version_match = re.search(r"['\"]?((\d+)(?:\.\d+)*)['\"]?(?:\s*[\]}])*\s*$", raw)
    if not version_match:
        raise ValueError(f"Could not parse PostgreSQL version from EngineVersion line: {raw!r}")
    return version_match.group(1), version_match.group(2)


def parse_prepare_digest(prepare_path: Path, image: str) -> str:
    text = prepare_path.read_text(encoding="utf-8")
    pattern = (
        r"prepare_image\s+'"
        + re.escape(image)
        + r"'\s+'mirror\.gcr\.io/"
        + re.escape(image)
        + r"'\s+'docker\.io/"
        + re.escape(image)
        + r"'\s+'(sha256:[0-9a-f]{64})'"
    )
    match = re.search(pattern, text)
    if not match:
        raise ValueError(f"Could not find prepare_image entry for {image} in {prepare_path}")
    return match.group(1)


def _parse_args(argv: list[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--fixture", type=Path, default=FIXTURE, help="Path to PostgresFixture.cs")
    parser.add_argument("--ci-workflow", type=Path, default=CI_WORKFLOW, help="Path to .github/workflows/ci.yml")
    parser.add_argument(
        "--prepare-script",
        type=Path,
        default=PREPARE_SCRIPT,
        help="Path to scripts/ci/prepare-testcontainer-images.sh",
    )
    parser.add_argument(
        "--installer-template",
        type=Path,
        default=Path(os.environ["HONUA_INSTALLER_TEMPLATE"])
        if os.environ.get("HONUA_INSTALLER_TEMPLATE")
        else None,
        help="Path to CloudFormation installer deploy.yaml (or set HONUA_INSTALLER_TEMPLATE)",
    )
    return parser.parse_args(argv)


def _check_versions(args: argparse.Namespace) -> tuple[list[str], str]:
    errors: list[str] = []
    image, major, digest = parse_default_image(args.fixture)
    baseline_image, baseline_major = parse_ci_baseline(args.ci_workflow)
    if image != baseline_image:
        errors.append(f"PostgresFixture.DefaultImage ({image}) != CI POSTGRES_BASELINE ({baseline_image})")
    if major != baseline_major:
        errors.append(f"PostgresFixture major ({major}) != CI POSTGRES_BASELINE major ({baseline_major})")
    prepare_digest = parse_prepare_digest(args.prepare_script, image)
    if digest != prepare_digest:
        errors.append(f"PostgresFixture.DefaultImageDigest ({digest}) != prepare-testcontainer-images.sh ({prepare_digest})")
    summary = f"PASS: default test image {image} (major {major}) matches CI baseline and digest"
    if args.installer_template is not None:
        installer_version, installer_major = parse_installer_major(args.installer_template)
        if major != installer_major:
            errors.append(
                f"PostgresFixture.DefaultImage ({image}, major {major}) != "
                f"installer EngineVersion ({installer_version}, major {installer_major}) in {args.installer_template}"
            )
        summary += f" and installer EngineVersion {installer_version}"
    return errors, summary


def main(argv: list[str] | None = None) -> int:
    errors, summary = _check_versions(_parse_args(argv))
    if errors:
        for error in errors:
            print(f"ERROR: {error}", file=sys.stderr)
        return 1
    print(summary)
    return 0


if __name__ == "__main__":
    sys.exit(main())
