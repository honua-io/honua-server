#!/usr/bin/env python3
"""Pull a platform manifest after checking its RC2 AOT candidate identity."""

import argparse
import json
import re
import subprocess

IMAGE_REPOSITORY = "ghcr.io/honua-io/honua-server"
DIGEST_PATTERN = r"sha256:[0-9a-f]{64}"


def run_docker(*args: str) -> str:
    return subprocess.run(["docker", *args], check=True, stdout=subprocess.PIPE, text=True).stdout.strip()


def verify_candidate(server_sha: str, index_digest: str, platform_manifest: tuple[str, str]) -> str:
    arch, child_digest = platform_manifest
    if not re.fullmatch(r"[0-9a-f]{40}", server_sha):
        raise ValueError("Expected a full server commit SHA")
    if not all(re.fullmatch(DIGEST_PATTERN, digest) for digest in (index_digest, child_digest)):
        raise ValueError("Expected SHA-256 digests for the AOT index and platform manifest")

    index_ref = f"{IMAGE_REPOSITORY}@{index_digest}"
    index = json.loads(run_docker("buildx", "imagetools", "inspect", "--raw", index_ref))
    platform = f"linux/{arch}"
    matching_digests = [
        manifest["digest"]
        for manifest in index.get("manifests", [])
        if manifest.get("platform", {}).get("os") == "linux"
        and manifest.get("platform", {}).get("architecture") == arch
    ]
    if matching_digests != [child_digest]:
        raise ValueError(f"The candidate index must contain exactly the supplied {platform} manifest")

    child_ref = f"{IMAGE_REPOSITORY}@{child_digest}"
    run_docker("pull", "--platform", platform, child_ref)
    revision = run_docker(
        "image", "inspect", "--format", '{{index .Config.Labels "org.opencontainers.image.revision"}}',
        child_ref,
    )
    if revision != server_sha:
        raise ValueError(f"The {platform} image revision must equal the candidate server SHA")
    return child_ref


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server-sha", required=True)
    parser.add_argument("--index-digest", required=True)
    parser.add_argument("--arch", choices=("amd64", "arm64"), required=True)
    parser.add_argument("--platform-digest", required=True)
    args = parser.parse_args()
    try:
        image_ref = verify_candidate(args.server_sha, args.index_digest, (args.arch, args.platform_digest))
    except (ValueError, subprocess.CalledProcessError) as exc:
        parser.exit(status=1, message=f"AOT candidate verification failed: {exc}\n")
    print(image_ref)


if __name__ == "__main__":
    main()
