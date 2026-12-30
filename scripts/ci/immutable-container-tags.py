#!/usr/bin/env python3
"""Preserve published per-SHA tags; registry state is authoritative, not run status."""
import argparse
import json
import re
import subprocess
import sys
import time
from xml.etree import ElementTree

VERSION_LABEL = 'org.opencontainers.image.version'
REVISION_LABEL = 'org.opencontainers.image.revision'
# dev-<sha7> images (dev-image.yml) follow every green trunk merge for the dev stack. They are never
# candidates: no nightly, candidate, prove or publish step may name, preserve or move such a tag.
DEV_TAG_PREFIX = 'dev-'
RETRY_DELAYS_SECONDS = (10, 20, 40)
TRANSIENT_REGISTRY_ERROR = re.compile(
    r'\b429 too many|status.*: (?:429|50[0-9])\b|toomanyrequests|too many requests|timeout|timed out|temporar(?:y failure|ily unavailable)'
    r'|connection reset|unexpected EOF', re.I)
MISSING_MANIFEST = re.compile(r'manifest unknown|manifest_unknown|: not found|404 not found', re.I)


class ReleaseVersionMismatch(ValueError):
    pass


def query_registry(reference, output_format):
    command = ['docker', 'buildx', 'imagetools', 'inspect', reference, '--format', output_format]
    result = subprocess.run(command, capture_output=True, text=True)
    for delay in RETRY_DELAYS_SECONDS:
        if not result.returncode or MISSING_MANIFEST.search(result.stderr) or not TRANSIENT_REGISTRY_ERROR.search(result.stderr):
            break
        print(f'::warning::Registry refused {reference}; retrying in {delay}s: {result.stderr.strip()}', file=sys.stderr)
        time.sleep(delay)
        result = subprocess.run(command, capture_output=True, text=True)
    return result


def inspect(reference):
    result = query_registry(reference, '{{.Manifest.Digest}}')
    if result.returncode:
        if MISSING_MANIFEST.search(result.stderr):
            return None
        raise RuntimeError(f'Cannot inspect {reference}: {result.stderr.strip()}')
    digest = result.stdout.strip()
    if not re.fullmatch(r'sha256:[0-9a-f]{64}', digest):
        raise RuntimeError(f'Invalid registry digest for {reference}')
    return digest


def _is_attestation_entry(entry):
    if not isinstance(entry, dict):
        return False
    annotations = entry.get('annotations') or {}
    if isinstance(annotations, dict) and annotations.get('vnd.docker.reference.type') == 'attestation-manifest':
        return True
    platform = entry.get('platform')
    return isinstance(platform, dict) and platform.get('os') == 'unknown' and platform.get('architecture') == 'unknown'


def _collect_image_labels(value, label):
    found = set()
    if isinstance(value, dict):
        if _is_attestation_entry(value):
            return found
        for key, child in value.items():
            if key.lower() == 'unknown/unknown' or _is_attestation_entry(child):
                continue
            if key.lower() == 'config' and isinstance(child, dict):
                labels = child.get('Labels') or child.get('labels') or {}
                found.add(labels.get(label))
            else:
                found.update(_collect_image_labels(child, label))
    elif isinstance(value, list):
        for child in value:
            found.update(_collect_image_labels(child, label))
    return found


def image_labels(reference, label):
    result = query_registry(reference, '{{json .Image}}')
    if result.returncode:
        raise RuntimeError(f'Cannot read image labels of {reference}: {result.stderr.strip()}')
    return _collect_image_labels(json.loads(result.stdout), label)


def existing(reference, release_version, *, revision=''):
    digest = inspect(reference)
    if digest:
        print(f'::notice::Preserving immutable tag {reference} at {digest}', file=sys.stderr)
        pinned = reference.rsplit(':', 1)[0] + '@' + digest
        if revision and image_labels(pinned, REVISION_LABEL) != {revision}:
            raise ValueError(f'{reference} already has a different or unknown source revision; use a new SHA')
        if release_version and image_labels(pinned, VERSION_LABEL) != {release_version}:
            raise ReleaseVersionMismatch(f'{reference} already has a different or unknown release version; use a new SHA')
    return digest


def is_dev_tag(reference):
    return reference.rsplit(':', 1)[-1].startswith(DEV_TAG_PREFIX)


def refuse_dev_tags(references):
    dev = [reference for reference in references if is_dev_tag(reference)]
    if dev:
        raise ValueError(f'dev images are never release candidates: {", ".join(dev)}')


def is_immutable(reference, sha):
    tag = reference.rsplit(':', 1)[-1]
    return bool(re.search(rf'(?:^|-)(?:{sha}|{sha[:7]})(?:$|-)', tag))


def filter_tags(tags, sha, release_version):
    # Finish every check before emitting any destination to a downstream publisher.
    requested = list(dict.fromkeys(tag.strip() for tag in tags if tag.strip()))
    refuse_dev_tags(requested)
    return [tag for tag in requested if not is_immutable(tag, sha) or not existing(tag, release_version)]


def supports_full_variant(sha):
    result = subprocess.run(['git', 'show', f'{sha}:eng/Honua.BuildProfiles.props'],
                            text=True, capture_output=True)
    if result.returncode:
        commit = subprocess.run(['git', 'cat-file', '-e', f'{sha}^{{commit}}'], capture_output=True)
        if commit.returncode:
            raise RuntimeError(f'Cannot read candidate build profiles at {sha}')
        return False
    project = ElementTree.fromstring(result.stdout)
    return any(element.tag.rsplit('}', 1)[-1] == 'HonuaStoreProfile' for element in project.iter())


def uses_jit_default(sha):
    result = subprocess.run(['git', 'show', f'{sha}:.github/workflows/nightly-container-build.yml'], text=True, capture_output=True)
    if result.returncode:
        raise RuntimeError(f'Cannot read candidate publication workflow at {sha}')
    return 'type=raw,value=nightly-aot-${{ needs.select-candidate.outputs.sha7 }}' in result.stdout


def common_publication_tags(repository, key):
    suffixes = ['nightly', 'nightly-aot']
    if not repository.startswith('docker.io/'):
        suffixes.append('nightly-compose-executor')
    return [f'{repository}:{suffix}-{key}' for suffix in suffixes]


def architecture_tags(repository, key, suffixes):
    return [f'{repository}:{suffix}-{key}-{arch}'
            for suffix in suffixes for arch in ('amd64', 'arm64')]


def ecs_publication_tags(repository, sha, tag_key=''):
    """A candidate build's tag key carries its release version, so it never meets the nightly tags of its sha."""
    key = tag_key or sha[:7]
    return common_publication_tags(repository, key) + architecture_tags(repository, key, ['nightly-aot'])


def valid_tag_key(tag_key, sha):
    return not tag_key or bool(re.fullmatch(rf'{sha[:7]}(?:-[0-9A-Za-z.-]{{1,100}})?', tag_key))


def publication_tags(repository, sha):
    tags = common_publication_tags(repository, sha[:7])
    other_variants = ['nightly-lambda-aot', 'nightly-jit']
    tags += [f'{repository}:{suffix}-{sha[:7]}' for suffix in other_variants]
    architecture_default = 'nightly-aot' if uses_jit_default(sha) else 'nightly'
    tags += architecture_tags(repository, sha[:7], [architecture_default, *other_variants])
    if supports_full_variant(sha):
        tags += [f'{repository}:nightly-jit-{sha[:7]}-full{suffix}'
                 for suffix in ('', '-amd64', '-arm64')]
        if architecture_default == 'nightly-aot':
            tags.append(f'{repository}:nightly-{sha[:7]}-full')
    return tags


def publication_state(tags, release_version, *, revision=''):
    # Do not short circuit: an explicit version mismatch must fail even in a partial publication.
    states = [existing(tag, release_version, revision=revision) for tag in tags]
    return all(states), any(states)


def check_publication(tags_by_repository, release_version, expected_version, *, revision=''):
    states = [publication_state(tags, release_version, revision=revision) for tags in tags_by_repository]
    complete = all(state[0] for state in states)
    partial = any(state[1] for state in states) and not complete
    if partial and not release_version and expected_version:
        # A schedule must not complete half an RC with newly built nightly binaries.
        for tags in tags_by_repository:
            publication_state(tags, expected_version)
    return complete, partial


def report_publication(args):
    if args.ecs_only:
        tags_by_repository = [ecs_publication_tags(repository, args.sha, args.tag_key) for repository in args.already_imaged]
    else:
        tags_by_repository = [publication_tags(repository, args.sha) for repository in args.already_imaged]
    release_version = args.release_version
    if args.ecs_only and not release_version:
        release_version = args.expected_version
    try:
        complete, partial = check_publication(tags_by_repository, release_version, args.expected_version,
                                              revision=args.sha if args.ecs_only else '')
    except ReleaseVersionMismatch as error:
        if not args.scheduled or args.ecs_only or args.release_version:
            raise
        print(f'::notice::Skipping scheduled publication for {args.sha}: {error}', file=sys.stderr)
        print('skip_publish=1')
        return
    print(f'imaged={int(complete)}')
    print(f'partial={int(partial)}')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--sha', required=True)
    parser.add_argument('--release-version', default='')
    parser.add_argument('--expected-version', default='')
    parser.add_argument('--already-imaged', metavar='REPOSITORY', action='append')
    parser.add_argument('--ecs-only', action='store_true', help='Check only ECS AOT and Compose evidence tags')
    parser.add_argument('--scheduled', action='store_true', help='Skip a partial publication with another version')
    parser.add_argument('--tag', help='Return an existing immutable tag digest, or empty if absent')
    parser.add_argument('--tag-key', default='', help='ECS-only per-sha tag key: <sha7>, or <sha7>-<release version> for a candidate build')
    args = parser.parse_args()
    if not re.fullmatch(r'[0-9a-f]{40}', args.sha):
        parser.error('Expected a full lowercase commit SHA')
    if not valid_tag_key(args.tag_key, args.sha):
        parser.error('--tag-key must be <sha7> or <sha7>-<release version> for this sha')
    if args.tag_key and not args.ecs_only:
        parser.error('--tag-key applies to ECS-only candidate builds')
    if args.ecs_only and not (args.already_imaged or args.tag):
        parser.error('--ecs-only requires --already-imaged or --tag')
    try:
        if args.already_imaged:
            report_publication(args)
        elif args.tag:
            refuse_dev_tags([args.tag])
            if not is_immutable(args.tag, args.sha):
                raise ValueError('Expected a per-SHA tag')
            print(existing(args.tag, args.release_version,
                           revision=args.sha if args.ecs_only else '') or '')
        else:
            tags = filter_tags(sys.stdin, args.sha, args.release_version)
            if tags:
                print('\n'.join(tags))
    except (OSError, RuntimeError, ValueError, subprocess.CalledProcessError) as error:
        print(f'::error::{error}', file=sys.stderr)
        return 1
    return 0


if __name__ == '__main__':
    sys.exit(main())
