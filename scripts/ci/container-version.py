#!/usr/bin/env python3
"""Resolve the platform version once for every image in a nightly, candidate or dev run."""
import argparse
import re

# Platform release train, deliberately independent of the local-build VersionPrefix.
NIGHTLY_BASE = '2026.1.0'
NUMBER = r'(?:0|[1-9][0-9]*)'
IDENTIFIER = rf'(?:{NUMBER}|[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*)'
VERSION = re.compile(rf'{NUMBER}\.{NUMBER}\.{NUMBER}(?:-{IDENTIFIER}(?:\.{IDENTIFIER})*)?')


def derive(release_version: str, sha: str, channel: str = 'nightly') -> tuple[str, str]:
    """Return SemVer and informational version; reject unsafe build-argument input."""
    if not re.fullmatch(r'[0-9a-f]{40}', sha):
        raise ValueError('Expected a full lowercase commit SHA')
    if release_version and not VERSION.fullmatch(release_version):
        raise ValueError('release_version must be SemVer without a v prefix or build metadata')
    # A letter keeps all-numeric SHA prefixes (including leading zeros) valid SemVer.
    version = release_version or f'{NIGHTLY_BASE}-{channel}.g{sha[:7]}'
    return version, f'{version}+{sha[:7]}'


def dev_tag_key(sha: str) -> str:
    """dev-<sha7>: the dev stack image of one green trunk merge, never a release candidate."""
    return f'dev-{sha[:7]}'


def candidate_tag_key(version: str, sha: str) -> str:
    """A candidate build's per-sha tag suffix carries its release version, so it never
    collides with the nightly image already published for the same certified sha."""
    return f'{sha[:7]}-{version}'


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--release-version', default='')
    parser.add_argument('--sha', required=True)
    parser.add_argument('--candidate', action='store_true',
                        help='ECS-only candidate build: version the per-sha tags (needs --release-version)')
    parser.add_argument('--dev', action='store_true',
                        help='dev image of a green trunk merge: <base>-dev.g<sha7>, tag key dev-<sha7>')
    args = parser.parse_args()
    if args.candidate and not args.release_version:
        parser.error('--candidate needs --release-version')
    if args.dev and (args.candidate or args.release_version):
        parser.error('--dev images carry no release version')
    try:
        version, informational = derive(args.release_version, args.sha, 'dev' if args.dev else 'nightly')
    except ValueError as error:
        parser.error(str(error))
    print(f'version={version}')
    print(f'informational_version={informational}')
    if args.dev:
        tag_key = dev_tag_key(args.sha)
    elif args.candidate:
        tag_key = candidate_tag_key(version, args.sha)
    else:
        tag_key = args.sha[:7]
    print(f'tag_key={tag_key}')
