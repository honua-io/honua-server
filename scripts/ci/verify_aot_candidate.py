#!/usr/bin/env python3
"""Verify the index membership and source revision of a Native AOT candidate."""

import argparse
import json
import subprocess
import sys
from dataclasses import dataclass

REPOSITORY = "ghcr.io/honua-io/honua-server"


@dataclass(frozen=True)
class CandidateIdentity:
    architecture: str
    index_digest: str
    platform_digest: str
    server_sha: str


def verify_candidate(identity: CandidateIdentity) -> str:
    raw = subprocess.check_output([
        "docker", "buildx", "imagetools", "inspect",
        f"{REPOSITORY}@{identity.index_digest}", "--raw",
    ], text=True)
    manifests = json.loads(raw).get("manifests", [])
    matches = [
        manifest["digest"] for manifest in manifests
        if manifest.get("platform", {}).get("os") == "linux"
        and manifest.get("platform", {}).get("architecture") == identity.architecture
    ]
    if identity.platform_digest not in matches:
        raise ValueError(
            f"Candidate index {identity.index_digest} does not contain "
            f"{identity.architecture} digest {identity.platform_digest}; found {matches}"
        )
    image = f"{REPOSITORY}@{identity.platform_digest}"
    subprocess.run(["docker", "pull", image], check=True, stdout=sys.stderr)
    revision = subprocess.check_output([
        "docker", "image", "inspect", "--format",
        '{{index .Config.Labels "org.opencontainers.image.revision"}}', image,
    ]).rstrip(b"\n")
    if revision != identity.server_sha.encode():
        raise ValueError(f"Image {image} revision '{revision}' does not match server_sha '{identity.server_sha}'")
    return image


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--architecture", required=True, choices=("amd64", "arm64"))
    parser.add_argument("--index-digest", required=True)
    parser.add_argument("--platform-digest", required=True)
    parser.add_argument("--server-sha", required=True)
    args = parser.parse_args()
    identity = CandidateIdentity(args.architecture, args.index_digest, args.platform_digest, args.server_sha)
    try:
        print(verify_candidate(identity))
    except (ValueError, subprocess.CalledProcessError) as error:
        print(f"::error::{error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
