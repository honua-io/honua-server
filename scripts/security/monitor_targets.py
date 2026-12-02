#!/usr/bin/env python3
"""Target matrix, fixable-CVE checks, and release inventory registration for SBOM monitoring."""

from __future__ import annotations

import argparse
import datetime
import importlib.util
import json
from pathlib import Path
import re
import sys
from typing import Any

ROOT = Path(__file__).resolve().parents[2]
DEFAULT_PLATFORM = "linux/arm64"
DEFAULT_FALLBACK_IMAGE = "ghcr.io/honua-io/honua-server:latest"
ACTIONABLE_SEVERITIES = frozenset({"HIGH", "CRITICAL"})


def _load_sibling(name: str, filename: str) -> Any:
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(filename))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


_ri = _load_sibling("release_images_for_monitor", "release_images.py")
_rm = _load_sibling("retained_modules_for_monitor", "retained_modules.py")


def _manual_key(image: str, platform: str) -> str:
    arch = platform.split("/", 1)[1]
    if "@sha256:" in image:
        digest = image.split("@sha256:", 1)[1][:12]
        return f"manual-{arch}-{digest}"
    slug = re.sub(r"[^A-Za-z0-9._-]+", "-", image.rsplit("/", 1)[-1]).strip("-") or "image"
    return f"manual-{arch}-{slug[:24]}"


def build_monitor_matrix(inventory: dict[str, Any], override: dict[str, str]) -> tuple[dict[str, Any], int]:
    """Build GitHub Actions matrix for SBOM CVE monitoring."""
    platform = override.get("platform") or DEFAULT_PLATFORM
    if platform not in _ri.PLATFORMS:
        raise ValueError(f"Unsupported platform: {platform!r}")
    manual_image = (override.get("image") or "").strip()
    release_override = (override.get("release") or "").strip()
    if manual_image:
        item = {
            "release": release_override,
            "image": manual_image,
            "platform": platform,
            "key": _manual_key(manual_image, platform),
            "registered": "false",
        }
        return {"include": [item]}, 1
    images = _ri.validate_inventory(inventory)
    if not images:
        fallback = {
            "release": release_override,
            "image": DEFAULT_FALLBACK_IMAGE,
            "platform": platform,
            "key": f"latest-{platform.split('/', 1)[1]}",
            "registered": "false",
        }
        return {"include": [fallback]}, 1
    include = [{**entry, "key": _ri.scan_key(entry), "registered": "true"} for entry in images]
    return {"include": include}, len(include)


def _statement_purls(stmt: dict[str, Any]) -> list[str]:
    purls: list[str] = []
    for product in stmt.get("products") or []:
        subs = product.get("subcomponents") or []
        purls.extend(s.get("@id", "") for s in subs) if subs else purls.append(product.get("@id", ""))
    return purls


def _suppressed_keys(vex_doc: dict[str, Any] | None, retained: frozenset[str]) -> set[tuple[str, str]]:
    suppressed: set[tuple[str, str]] = set()
    for stmt in (vex_doc or {}).get("statements") or []:
        if (stmt.get("status") or "").strip().lower() not in ("not_affected", "not-affected"):
            continue
        cve = ((stmt.get("vulnerability") or {}).get("name") or "").strip().upper()
        if not cve:
            continue
        suppressed.update(
            (cve, purl.strip())
            for purl in _statement_purls(stmt)
            if purl.strip() and not _rm.find_retained_module(purl, retained)
        )
    return suppressed


def _iter_trivy_vulns(trivy_doc: dict[str, Any]) -> list[dict[str, Any]]:
    vulns: list[dict[str, Any]] = []
    for result in trivy_doc.get("Results") or []:
        vulns.extend(result.get("Vulnerabilities") or [])
    return vulns


def find_fixable_actionable(
    trivy_doc: dict[str, Any],
    vex_doc: dict[str, Any] | None,
    retained: frozenset[str],
) -> list[dict[str, str]]:
    """Return unexcluded fixable HIGH/CRITICAL findings, ignoring VEX on retained assemblies."""
    suppressed = _suppressed_keys(vex_doc, retained)
    findings: list[dict[str, str]] = []
    for vuln in _iter_trivy_vulns(trivy_doc):
        entry = _classify_fixable(vuln, suppressed, retained)
        if entry is not None:
            findings.append(entry)
    return findings


def _classify_fixable(
    vuln: dict[str, Any],
    suppressed: set[tuple[str, str]],
    retained: frozenset[str],
) -> dict[str, str] | None:
    severity = (vuln.get("Severity") or "").strip().upper()
    fixed = (vuln.get("FixedVersion") or "").strip()
    if severity not in ACTIONABLE_SEVERITIES or not fixed:
        return None
    cve = (vuln.get("VulnerabilityID") or "").strip().upper()
    purl = ((vuln.get("PkgIdentifier") or {}).get("PURL") or "").strip()
    pkg_name = (vuln.get("PkgName") or "").strip()
    is_retained = _rm.find_retained_module(purl or pkg_name, retained) is not None
    if not is_retained and (cve, purl) in suppressed:
        return None
    return {
        "VulnerabilityID": cve,
        "PkgName": pkg_name,
        "InstalledVersion": (vuln.get("InstalledVersion") or "").strip(),
        "FixedVersion": fixed,
        "Severity": severity,
    }


def register_release_manifest(inventory: dict[str, Any], manifest: dict[str, Any], request: dict[str, str]) -> dict[str, Any]:
    """Resolve an index or manifest to a platform digest and add it to the inventory."""
    platform = request.get("platform") or DEFAULT_PLATFORM
    resolved = _ri.resolve_scan_image(manifest, request["image"], platform)
    entry = {
        "release": request["release"],
        "image": resolved,
        "platform": platform,
        "sourceRevision": request["revision"],
        "registeredAt": request["registeredAt"],
    }
    changed = _ri.inventory_add(inventory, entry)
    return {"changed": changed, "entry": entry}


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    p = sub.add_parser("matrix")
    p.add_argument("--file", default=str(_ri.INVENTORY))
    p.add_argument("--image", default="")
    p.add_argument("--platform", choices=_ri.PLATFORMS, default=DEFAULT_PLATFORM)
    p.add_argument("--release", default="")
    p = sub.add_parser("check-fixable")
    p.add_argument("--trivy", required=True)
    p.add_argument("--vex", default=str(_ri.VEX_BASELINE))
    p.add_argument("--mode", choices=("fail", "report"), default="fail")
    p = sub.add_parser("register-release")
    p.add_argument("--file", default=str(_ri.INVENTORY))
    p.add_argument("--manifest-file", required=True)
    p.add_argument("--release", required=True)
    p.add_argument("--image", required=True)
    p.add_argument("--platform", choices=_ri.PLATFORMS, default=DEFAULT_PLATFORM)
    p.add_argument("--revision", required=True)
    p.add_argument("--registered-at", default=datetime.date.today().isoformat())
    return parser


def _run_matrix(args: argparse.Namespace) -> int:
    inventory = json.loads(Path(args.file).read_text(encoding="utf-8"))
    override = {"image": args.image, "platform": args.platform, "release": args.release}
    matrix, count = build_monitor_matrix(inventory, override)
    print(f"matrix={json.dumps(matrix, separators=(',', ':'))}")
    print(f"count={count}")
    return 0


def _run_check_fixable(args: argparse.Namespace) -> int:
    trivy_doc = json.loads(Path(args.trivy).read_text(encoding="utf-8"))
    vex_path = Path(args.vex)
    vex_doc = json.loads(vex_path.read_text(encoding="utf-8")) if vex_path.exists() else None
    retained = _rm.load_retained_modules()
    findings = find_fixable_actionable(trivy_doc, vex_doc, retained)
    print(json.dumps({"fixableActionableCount": len(findings), "findings": findings}))
    if findings and args.mode == "fail":
        for item in findings:
            print(
                f"::error::Unexcluded fixable {item['Severity']} CVE {item['VulnerabilityID']} "
                f"in {item['PkgName']}@{item['InstalledVersion']} (fix: {item['FixedVersion']})",
                file=sys.stderr,
            )
        return 1
    return 0


def _run_register_release(args: argparse.Namespace) -> int:
    inv_path = Path(args.file)
    inventory = json.loads(inv_path.read_text(encoding="utf-8"))
    manifest = json.loads(Path(args.manifest_file).read_text(encoding="utf-8"))
    request = {
        "release": args.release,
        "image": args.image,
        "platform": args.platform,
        "revision": args.revision,
        "registeredAt": args.registered_at,
    }
    outcome = register_release_manifest(inventory, manifest, request)
    if outcome["changed"]:
        inv_path.write_text(json.dumps(inventory, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(outcome))
    return 0


def main(argv: list[str] | None = None) -> int:
    args = _build_parser().parse_args(argv)
    handlers = {
        "matrix": _run_matrix,
        "check-fixable": _run_check_fixable,
        "register-release": _run_register_release,
    }
    return handlers[args.command](args)


if __name__ == "__main__":
    try:
        sys.exit(main())
    except ValueError as error:
        print(f"error: {error}", file=sys.stderr)
        sys.exit(1)
