#!/usr/bin/env python3
"""Every workflow job that publishes must be authorized by ref and name an environment.

A job publishes when it pushes an image or index to a registry, publishes a package,
or creates a release or its assets. Such a job must
  * depend, directly or through `needs`, on the shared authorization job
    (.github/workflows/publish-authorization.yml); and
  * declare an `environment:`.
A trunk test in `if:` is not enough: GitHub compares strings without case, so
`github.ref == 'refs/heads/trunk'` also holds on a branch named TRUNK, while the shared job compares
the ref exactly. Any status function (success(), always(), cancelled(), failure()) replaces the
implicit success() check, so such a job inherits authorization only when a required conjunct of its
`if:` is success() or that need's `result == 'success'`.
The authorization job takes only tag globs that a repository tag ruleset protects
(PROTECTED_TAG_GLOBS); keep that list equal to the rulesets' patterns.
A job that cannot meet a rule yet is listed with its reason in
scripts/ci/publish-authorization-exceptions.json. An exception for a rule the job meets, or for
a job that does not publish, fails the check, so the list only shrinks.
"""
from __future__ import annotations

import argparse
import json
import re
import shlex
import sys
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[2]
AUTHORIZER = './.github/workflows/publish-authorization.yml'
STATUS_FUNCTION = re.compile(r'\b(?:success|always|cancelled|failure)\s*\(', re.IGNORECASE)
# Tag globs the 'Immutable server publication tags' ruleset covers. A wider glob such as v* would
# let a tag outside the ruleset pass the authorization job.
PROTECTED_TAG_GLOBS = frozenset({'v*.*.*', 'honua-core-v*'})
RULES = ('authorization', 'environment')
PUBLISHING_ACTIONS = ('softprops/action-gh-release@', 'actions/deploy-pages@', 'pypa/gh-action-pypi-publish@')
PUBLISHING_COMMANDS = re.compile(
    r'\bdocker\s+push\b|\bimagetools\s+create\b|promote-verified-image\.py|\bdotnet\s+nuget\s+push\b'
    r'|\bgh\s+release\s+(?:create|upload|edit)\b|\bcrane\s+(?:copy|push|tag)\b|\boras\s+push\b'
    r'|\baz\s+acr\s+import\b'
    r'|\bgh\s+workflow\s+run\s+(?!\S*hold-release\S*)\S*(?:publish|release|deploy|promote)\S*'
    r'|\bnpm\s+publish\b|\btwine\s+upload\b|worker_publication\.py\s+publish|gp_devkit_publication\.py\s+publish\b',
    re.IGNORECASE)
BUILDX_BUILD = re.compile(r'\bdocker\s+buildx\s+build\b', re.IGNORECASE)
SKOPEO_COPY = re.compile(r'\bskopeo\s+copy\b', re.IGNORECASE)
SKOPEO_TRANSPORT = re.compile(
    r'^(?:docker://|oci:|oci-archive:|dir:|docker-archive:|containers-storage:|docker-daemon:)',
    re.IGNORECASE)
OUTPUT_DEST = re.compile(r'(?:^|,)\s*(?:name|ref)\s*=\s*([^,]+)', re.IGNORECASE)
REGISTRY_OUTPUT = re.compile(r'\bpush\s*=\s*true\b|\btype\s*=\s*registry\b', re.IGNORECASE)
ATTEST_ACTIONS = ('actions/attest-build-provenance@', 'actions/attest-sbom@')
LOCAL_REGISTRY = re.compile(r'localhost:\d+|127\.0\.0\.1:\d+')
LOCAL_REF = re.compile(r'^(?:docker://)?(?:localhost|127\.0\.0\.1):\d+(?:/|$)', re.IGNORECASE)


def _shell_tokens(text: str) -> list[str]:
    try:
        return shlex.split(text, comments=True)
    except ValueError:
        return text.split()


def _is_local_ref(ref: str) -> bool:
    return bool(LOCAL_REF.match(ref.strip()))


def _buildx_publishes(segment: str) -> bool:
    match = BUILDX_BUILD.search(segment)
    if not match:
        return False
    tokens = _shell_tokens(segment[match.end():])
    push_enabled = False
    tags: list[str] = []
    registry_outputs: list[str] = []
    index = 0
    while index < len(tokens):
        token = tokens[index]
        lower = token.lower()
        if lower in ('--push', '--push=true', '--push=1'):
            push_enabled = True
        elif lower in ('-t', '--tag') and index + 1 < len(tokens):
            index += 1
            tags.append(tokens[index])
        elif lower.startswith(('--tag=', '-t=')):
            tags.append(token.split('=', 1)[1])
        elif lower in ('-o', '--output') and index + 1 < len(tokens):
            index += 1
            if REGISTRY_OUTPUT.search(tokens[index]):
                registry_outputs.append(tokens[index])
        elif lower.startswith(('--output=', '-o=')):
            spec = token.split('=', 1)[1]
            if REGISTRY_OUTPUT.search(spec):
                registry_outputs.append(spec)
        index += 1
    for spec in registry_outputs:
        dests = [m.group(1) for m in OUTPUT_DEST.finditer(spec)]
        if dests:
            if any(not _is_local_ref(dest) for dest in dests):
                return True
        elif not tags or any(not _is_local_ref(tag) for tag in tags):
            return True
    return push_enabled and (not tags or any(not _is_local_ref(tag) for tag in tags))


def _skopeo_publishes(segment: str) -> bool:
    match = SKOPEO_COPY.search(segment)
    if not match:
        return False
    refs = [token for token in _shell_tokens(segment[match.end():]) if SKOPEO_TRANSPORT.match(token)]
    return len(refs) >= 2 and refs[-1].lower().startswith('docker://') and not _is_local_ref(refs[-1])


def _pushes_image(step: dict) -> bool:
    settings = step.get('with') or {}
    if not str(step.get('uses', '')).startswith('docker/build-push-action@'):
        return False
    outputs = str(settings.get('outputs', ''))
    pushed = str(settings.get('push', '')).strip().lower() not in ('', 'false') or bool(REGISTRY_OUTPUT.search(outputs))
    return pushed and not LOCAL_REGISTRY.search(str(settings.get('tags', '')) + outputs)


def _command_publishes(command: str) -> bool:
    joined = re.sub(r'\\\r?\n', ' ', command)
    for segment in re.split(r'(?:&&|\|\||[;\n])', joined):
        if _buildx_publishes(segment) or _skopeo_publishes(segment):
            return True
        if PUBLISHING_COMMANDS.search(segment) and not LOCAL_REGISTRY.search(segment):
            return True
    return False


def _publishes(step: dict) -> bool:
    uses, settings = str(step.get('uses', '')), step.get('with') or {}
    if uses.startswith(PUBLISHING_ACTIONS) or _pushes_image(step):
        return True
    if uses.startswith(ATTEST_ACTIONS) and str(settings.get('push-to-registry', '')).strip().lower() == 'true':
        return True
    return _command_publishes(str(step.get('run', '')))


def _top_level(expression: str, token: str) -> list[int]:
    """Offsets of `token` outside quotes and parentheses."""
    found, depth, quoted, index = [], 0, False, 0
    while index < len(expression):
        char = expression[index]
        if char == "'":
            quoted = not quoted
        elif not quoted and char in '()':
            depth += 1 if char == '(' else -1
        elif not quoted and depth == 0 and expression.startswith(token, index):
            found.append(index)
            index += len(token)
            continue
        index += 1
    return found


def _wrapped(expression: str) -> bool:
    """True when the first parenthesis closes at the last character."""
    depth, quoted = 0, False
    for index, char in enumerate(expression):
        if char == "'":
            quoted = not quoted
        elif not quoted and char in '()':
            depth += 1 if char == '(' else -1
            if depth == 0:
                return index == len(expression) - 1
    return False


def _unwrap(expression: str) -> str:
    expression = expression.strip()
    if expression.startswith('${{') and expression.endswith('}}'):
        expression = expression[3:-2].strip()
    while expression.startswith('(') and _wrapped(expression):
        expression = expression[1:-1].strip()
    return expression


def conjuncts(condition: object) -> list[str]:
    """The terms a job condition requires, lower-cased; a disjunction or an embedded `${{` contributes none."""
    expression = _unwrap(str(condition or ''))
    if not expression or '${{' in expression or _top_level(expression, '||'):
        return []
    cuts = _top_level(expression, '&&')
    if not cuts:
        return [' '.join(expression.lower().split())]
    terms, start = [], 0
    for cut in cuts + [len(expression)]:
        terms.extend(conjuncts(expression[start:cut]))
        start = cut + 2
    return terms


def _inherits(condition: object, parent: str) -> bool:
    """Whether a job with this `if:` runs only after `parent` succeeded."""
    if not STATUS_FUNCTION.search(str(condition or '')):
        return True
    required = set(conjuncts(condition))
    return 'success()' in required or f"needs.{parent.lower()}.result == 'success'" in required


def _authorized(jobs: dict, job_id: str, seen: frozenset = frozenset()) -> bool:
    job = jobs.get(job_id) or {}
    if job.get('uses') == AUTHORIZER:
        return True
    needs = job.get('needs') or []
    needs = [needs] if isinstance(needs, str) else needs
    return any(_authorized(jobs, parent, seen | {job_id}) for parent in needs
               if parent not in seen and _inherits(job.get('if', ''), parent))


def _tag_pattern_problems(name: str, jobs: dict) -> list[str]:
    problems = []
    for job_id, job in jobs.items():
        if (job or {}).get('uses') != AUTHORIZER:
            continue
        patterns = str(((job or {}).get('with') or {}).get('tag-patterns', ''))
        if not set(patterns.split()) <= PROTECTED_TAG_GLOBS:
            allowed = ' '.join(sorted(PROTECTED_TAG_GLOBS))
            problems.append(f'{name}:{job_id}: tag-patterns {patterns!r} may name only ruleset-protected tag globs ({allowed})')
    return problems


def _rule_problems(key: str, met: dict[str, bool], excused: dict) -> list[str]:
    problems = []
    for rule in RULES:
        if met[rule] and rule in excused:
            problems.append(f'{key}: the {rule} exception no longer applies; remove it')
        elif not met[rule] and rule not in excused:
            problems.append(f'{key}: publishing job without {rule}')
    return problems


def _exception_problems(exceptions: dict[str, dict], used: set) -> list[str]:
    problems = []
    for key, rules in sorted(exceptions.items()):
        for rule, reason in sorted((rules or {}).items()):
            if rule not in RULES or not isinstance(reason, str) or not reason.strip():
                problems.append(f'{key}: exception {rule!r} needs a rule in {RULES} and a reason')
            elif (key, rule) not in used:
                problems.append(f'{key}: the {rule} exception names no publishing job; remove it')
    return problems


def findings(workflows: dict[str, dict], exceptions: dict[str, dict]) -> list[str]:
    """`workflows` maps a file name to its parsed YAML; `exceptions` maps `file:job` to rule reasons."""
    problems, used = [], set()
    for name, document in sorted(workflows.items()):
        jobs = (document or {}).get('jobs') or {}
        problems.extend(_tag_pattern_problems(name, jobs))
        for job_id, job in jobs.items():
            if not any(_publishes(step) for step in (job or {}).get('steps') or []):
                continue
            key = f'{name}:{job_id}'
            excused = exceptions.get(key) or {}
            used.update((key, rule) for rule in RULES if rule in excused)
            met = {'authorization': _authorized(jobs, job_id), 'environment': bool(job.get('environment'))}
            problems.extend(_rule_problems(key, met, excused))
    return problems + _exception_problems(exceptions, used)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument('--root', type=Path, default=ROOT)
    args = parser.parse_args(argv)
    workflows = {path.name: yaml.safe_load(path.read_text(encoding='utf-8'))
                 for path in sorted((args.root / '.github/workflows').glob('*.y*ml'))}
    exceptions = json.loads((args.root / 'scripts/ci/publish-authorization-exceptions.json').read_text(encoding='utf-8'))
    problems = findings(workflows, exceptions)
    for problem in problems:
        print(f'::error::{problem}')
    if not problems:
        print(f'Publish authorization: {len(workflows)} workflows checked, {len(exceptions)} jobs with listed exceptions.')
    return 1 if problems else 0


if __name__ == '__main__':
    sys.exit(main())
