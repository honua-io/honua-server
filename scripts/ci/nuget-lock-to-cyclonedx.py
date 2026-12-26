#!/usr/bin/env python3
"""Generate a CycloneDX 1.5 JSON bill of materials from a NuGet packages.lock.json file.

The ahead-of-time compiled server image contains a single native binary, so an image scan
reports operating system packages and files but no .NET packages. This script converts the
lock file that the image was restored from into CycloneDX components:

- Every entry in `dependencies` across all frameworks (for example `net11.0` and
  `net11.0/linux-x64`) whose `type` is not `Project` produces one component with purl
  `pkg:nuget/<name>@<resolved version>`.
- Packages that only participate at build time (analyzers, SourceLink, ILCompiler,
  ILLink tasks, and Grpc.Tools) are kept with `"scope": "excluded"` so a reader can
  compare the document directly against the lock file.
- Runtime packages that are also depended on by build-only packages (for example
  `System.IO.Hashing`) remain in scope.
"""
from __future__ import annotations

import argparse
import json
import sys
from dataclasses import dataclass
from pathlib import Path
from urllib.parse import quote


@dataclass(frozen=True)
class ImageBomMetadata:
    image_name: str
    image_digest: str
    lock_label: str

BUILD_ONLY_PACKAGES = frozenset({
    "grpc.tools",
    "microsoft.build.tasks.git",
    "microsoft.codeanalysis.bannedapianalyzers",
    "microsoft.dotnet.ilcompiler",
    "microsoft.net.illink.tasks",
    "microsoft.sourcelink.common",
    "microsoft.sourcelink.github",
    "roslynator.analyzers",
    "sonaranalyzer.csharp",
})


def is_build_only(name: str) -> bool:
    lower = name.lower()
    if lower in BUILD_ONLY_PACKAGES:
        return True
    return lower.startswith("runtime.") and lower.endswith(".microsoft.dotnet.ilcompiler")


def nuget_purl(name: str, version: str) -> str:
    return f"pkg:nuget/{quote(name, safe='.-_')}@{quote(version, safe='.-+_')}"


def _collect_packages(lock: dict) -> dict[tuple[str, str], dict]:
    dependencies = lock.get("dependencies")
    if not isinstance(dependencies, dict) or not dependencies:
        raise ValueError("NuGet lock file has no 'dependencies' map")

    entries: dict[tuple[str, str], dict] = {}
    for framework, packages in sorted(dependencies.items()):
        if not isinstance(packages, dict):
            raise ValueError(f"Framework '{framework}' dependencies must be an object")
        for name, entry in sorted(packages.items()):
            parsed = _parse_dependency(framework, name, entry)
            if parsed is None:
                continue
            pkg_name, version = parsed
            key = (pkg_name.lower(), version.lower())
            record = entries.setdefault(key, {"name": pkg_name, "version": version, "frameworks": set()})
            record["frameworks"].add(framework)

    if not entries:
        raise ValueError("NuGet lock file resolves no non-project packages")
    return entries


def _parse_dependency(framework: str, name: str, entry: object) -> tuple[str, str] | None:
    if not isinstance(entry, dict):
        raise ValueError(f"Dependency '{name}' in '{framework}' must be an object")
    if entry.get("type") == "Project":
        return None
    version = entry.get("resolved")
    if not isinstance(version, str) or not version:
        raise ValueError(f"Dependency '{name}' in '{framework}' has no resolved version")
    return name, version


def _to_component(record: dict) -> dict:
    name = record["name"]
    version = record["version"]
    purl = nuget_purl(name, version)
    component: dict = {
        "type": "library",
        "bom-ref": purl,
        "name": name,
        "version": version,
        "purl": purl,
        "properties": [
            {
                "name": "honua:target-frameworks",
                "value": ",".join(sorted(record["frameworks"])),
            },
        ],
    }
    if is_build_only(name):
        component["scope"] = "excluded"
    return component


def build_cyclonedx_bom(lock: dict, metadata: ImageBomMetadata) -> dict:
    """Build a CycloneDX 1.5 JSON object from a parsed NuGet lock file."""
    entries = _collect_packages(lock)
    components = [_to_component(record) for _, record in sorted(entries.items())]

    return {
        "bomFormat": "CycloneDX",
        "specVersion": "1.5",
        "version": 1,
        "metadata": {
            "component": {
                "type": "container",
                "name": metadata.image_name,
                "version": metadata.image_digest,
            },
            "properties": [
                {"name": "honua:lock-file", "value": metadata.lock_label},
            ],
        },
        "components": components,
    }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description=__doc__,
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    parser.add_argument("--lock-file", required=True, type=Path, help="Path to NuGet packages.lock.json")
    parser.add_argument("--image-name", required=True, help="Container repository name (without tag or digest)")
    parser.add_argument("--image-digest", required=True, help="Architecture child image digest (sha256:...)")
    parser.add_argument("--lock-label", help="Value for honua:lock-file metadata property (defaults to --lock-file)")
    parser.add_argument("--output", required=True, type=Path, help="Output CycloneDX JSON path")
    args = parser.parse_args(argv)

    lock = json.loads(args.lock_file.read_text(encoding="utf-8"))
    bom = build_cyclonedx_bom(
        lock,
        ImageBomMetadata(
            image_name=args.image_name,
            image_digest=args.image_digest,
            lock_label=args.lock_label or args.lock_file.as_posix(),
        ),
    )
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(bom, indent=2) + "\n", encoding="utf-8")
    return 0


if __name__ == "__main__":
    sys.exit(main())
