#!/usr/bin/env python3
"""Coalesce completion events without losing unpublished quarantine evidence."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta, timezone
import importlib.util
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import tempfile
import zipfile

SPEC = importlib.util.spec_from_file_location('quarantine_publisher', Path(__file__).with_name('quarantine-issues.py'))
PUBLISHER = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(PUBLISHER)
SCHEMA = 'honua.quarantine-cursor/v1'
CURSOR_PREFIX = 'flake-quarantine-cursor-'
WORKFLOW = '.github/workflows/flake-quarantine.yml'
SOURCES = {'.github/workflows/ci.yml', '.github/workflows/pr-gate.yml'}
ARTIFACT = re.compile(r'^(server-test-results-|pr-gate-affected-shard-)[a-zA-Z0-9_-]+$')
ATTEMPT = re.compile(r'^(.*?)(?:-attempt-([0-9]+))?$')
MAX_PAGES = 1000
INVENTORY_WORKERS = 8
# New CI and PR Gate runs change a history's total mid-scan; restart a bounded number of times.
INVENTORY_ATTEMPTS = 3
PAGE_SIZE = 100
MAX_PR_FILE_PAGES = 30
MAX_BATCH_RUNS = 25
MAX_ZIP_BYTES = 256 * 1024 * 1024
MAX_EXPANDED_BYTES = 1024 * 1024 * 1024
PROOF_SUFFIXES = ('.flake-candidates.json', '.first-attempt.xml', '.retry-attempt.xml')


def api(path):
    return PUBLISHER.api(f'repos/{os.environ["GITHUB_REPOSITORY"]}/{path}')


class InventoryChanged(ValueError):
    pass


class Inventory:
    def __init__(self, path, key):
        self.path = path
        self.key = key
        self.found = {}
        self.page = 1
        self.total = None

    def read(self, number):
        separator = '&' if '?' in self.path else '?'
        response = api(f'{self.path}{separator}per_page={PAGE_SIZE}&page={number}')
        if response['total_count'] > MAX_PAGES * PAGE_SIZE:
            raise ValueError('Actions inventory exceeds bounded sweep capacity; checkpoint unchanged')
        return response

    def accept(self, response):
        if self.total is None:
            self.total = response['total_count']
        elif self.total != response['total_count']:
            raise InventoryChanged('Actions inventory changed during discovery; checkpoint unchanged')
        batch = response[self.key]
        self.found.update((item['id'], item) for item in batch)
        return batch

    def collect(self, responses):
        for response in responses:
            batch = self.accept(response)
            if len(batch) < PAGE_SIZE:
                return self.finish()
            self.page += 1
        self.report(self.page - 1)
        return None

    def finish(self):
        if len(self.found) != self.total:
            raise ValueError('Actions inventory is incomplete; checkpoint unchanged')
        self.report(self.page)
        return list(self.found.values())

    def report(self, page):
        print(f'Inventoried {self.path}: {len(self.found)} unique entries through page {page}', flush=True)

    def pages(self):
        remaining = max(1, ((self.total or 0) + PAGE_SIZE - 1) // PAGE_SIZE - self.page + 1)
        stop = min(self.page + INVENTORY_WORKERS, self.page + remaining, MAX_PAGES + 1)
        return range(self.page, stop)


def discover_inventory(executor, discovery):
    while discovery.page <= MAX_PAGES:
        responses = list(executor.map(discovery.read, discovery.pages()))
        found = discovery.collect(responses)
        if found is not None:
            return found
    raise ValueError('Actions inventory exceeded bounded pagination; checkpoint unchanged')


def attempt_inventory(executor, path, key, attempt):
    try:
        return discover_inventory(executor, Inventory(path, key))
    except InventoryChanged:
        print(f'Inventory of {path} changed during discovery; restarting (attempt {attempt + 1} of '
              f'{INVENTORY_ATTEMPTS})', flush=True)
        return None


def inventory(path, key):
    with ThreadPoolExecutor(max_workers=INVENTORY_WORKERS) as executor:
        for attempt in range(1, INVENTORY_ATTEMPTS):
            found = attempt_inventory(executor, path, key, attempt)
            if found is not None:
                return found
        # The last attempt fails closed: a persistently changing history leaves the checkpoint unchanged.
        return discover_inventory(executor, Inventory(path, key))


def download(artifact, destination):
    if artifact['size_in_bytes'] > MAX_ZIP_BYTES:
        raise ValueError('Evidence archive exceeds download limit')
    endpoint = f'repos/{os.environ["GITHUB_REPOSITORY"]}/actions/artifacts/{artifact["id"]}/zip'
    archive = destination / 'evidence.zip'
    with archive.open('wb') as output:
        subprocess.run(['gh', 'api', endpoint], stdout=output, check=True, timeout=120)
    if archive.stat().st_size > MAX_ZIP_BYTES:
        raise ValueError('Evidence archive exceeds download limit')
    with zipfile.ZipFile(archive) as zipped:
        extract_proof(zipped, destination)
    archive.unlink()


def extract_proof(zipped, destination):
    members = zipped.infolist()
    if len(members) > 10000 or sum(member.file_size for member in members) > MAX_EXPANDED_BYTES:
        raise ValueError('Evidence archive exceeds extraction limit')
    for member in members:
        path = Path(member.filename)
        if path.is_absolute() or '..' in path.parts or stat.S_ISLNK(member.external_attr >> 16):
            raise ValueError('Unsafe evidence archive member')
        if member.filename.endswith((*PROOF_SUFFIXES, 'quarantine-cursor.json')):
            zipped.extract(member, destination)


def trusted(run, paths):
    return (run.get('path', '').split('@')[0] in paths
            and (run.get('head_repository') or {}).get('full_name') == os.environ['GITHUB_REPOSITORY'])


def cursor_from_run(run):
    if (not trusted(run, {WORKFLOW}) or run['event'] not in {'workflow_run', 'schedule', 'workflow_dispatch'}
            or run.get('head_branch') != os.environ['QUARANTINE_DEFAULT_BRANCH']):
        raise ValueError('Untrusted publication checkpoint run')
    artifacts = inventory(f'actions/runs/{run["id"]}/artifacts', 'artifacts')
    cursors = [item for item in artifacts if item['name'].startswith(CURSOR_PREFIX) and not item['expired']]
    if not cursors:
        jobs = inventory(f'actions/runs/{run["id"]}/jobs?filter=latest', 'jobs')
        if jobs and all(job['conclusion'] == 'skipped' for job in jobs):
            return None  # Filtered completions can succeed without publishing.
        if run.get('display_title') == 'Quarantine evidence sweep':
            raise ValueError('Publication checkpoint missing or expired; refusing to discard its backlog')
        # A successful FIFO event says nothing about other failed/overflowed
        # events. Reconcile every retained artifact during migration.
        return dict(schema=SCHEMA, since='1970-01-01T00:00:00Z', artifact_ids=[])
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        download(max(cursors, key=lambda item: item['id']), root)
        cursor = json.loads((root / 'quarantine-cursor.json').read_text())
    validate_cursor(cursor)
    return cursor


def load_cursor():
    for page in range(1, MAX_PAGES + 1):
        response = api(f'actions/workflows/flake-quarantine.yml/runs?status=success&per_page=100&page={page}')
        for run in response['workflow_runs']:
            if run.get('head_branch') != os.environ['QUARANTINE_DEFAULT_BRANCH']:
                continue  # A branch dispatch cannot supply the trusted cursor.
            cursor = cursor_from_run(run)
            if cursor is not None:
                return cursor
        if len(response['workflow_runs']) < 100:
            # First installation backfills the policy's 14-day evidence window.
            return dict(schema=SCHEMA, since=(datetime.now(timezone.utc) - timedelta(days=14)).isoformat(), artifact_ids=[])
    raise ValueError('Checkpoint discovery exceeded bounded pagination; checkpoint unchanged')


def timestamp(value):
    return datetime.fromisoformat(value.replace('Z', '+00:00'))


def validate_cursor(cursor):
    if cursor.get('schema') != SCHEMA:
        raise ValueError('Unknown quarantine checkpoint schema')
    since = timestamp(cursor['since'])
    ids = cursor['artifact_ids']
    if since.tzinfo is None or not isinstance(ids, list) or len(ids) > MAX_PAGES * 100:
        raise ValueError('Invalid quarantine checkpoint')
    if any(type(identity) is not int or identity < 1 for identity in ids):
        raise ValueError('Invalid checkpoint artifact identity')
    versions = cursor.get('run_versions', {})
    if not isinstance(versions, dict) or len(versions) > MAX_PAGES * 100:
        raise ValueError('Invalid checkpoint run versions')
    for identity, version in versions.items():
        if not identity.isdecimal() or int(identity) < 1 or not isinstance(version, str):
            raise ValueError('Invalid checkpoint run version')
        timestamp(version)


def candidates(artifacts, seen):
    grouped = {}
    for artifact in artifacts:
        source = artifact.get('workflow_run') or {}
        if (not ARTIFACT.fullmatch(artifact['name']) or artifact['expired']
                or source.get('head_repository_id') != source.get('repository_id') or not source.get('id')):
            continue
        grouped.setdefault(source['id'], []).append(artifact)
    # Keep seen artifacts in each group while selecting the newest attempt:
    # an unseen, superseded artifact must never replay after a newer attempt.
    return {identity: items for identity, items in grouped.items() if any(item['id'] not in seen for item in items)}


def newest_shards(artifacts):
    shards = {}
    for artifact in artifacts:
        shard, attempt = ATTEMPT.fullmatch(artifact['name']).groups()
        rank = (int(attempt or 0), artifact['created_at'], artifact['id'])
        if shard not in shards or rank > shards[shard][0]:
            shards[shard] = (rank, artifact)
    return [item[1] for item in shards.values()]


def pull_request_number(run):
    default = os.environ['QUARANTINE_DEFAULT_BRANCH']
    prs = [pr for pr in (run.get('pull_requests') or []) if isinstance(pr, dict)]
    if not prs and run.get('head_sha'):
        repo = os.environ['GITHUB_REPOSITORY']
        listed = api(f'commits/{run["head_sha"]}/pulls')
        prs = [pr for pr in listed if isinstance(pr, dict)
               and (pr.get('head') or {}).get('repo', {}).get('full_name') == repo]
    if len(prs) != 1:
        return None
    pr = prs[0]
    number = pr.get('number')
    base_ref = (pr.get('base') or {}).get('ref')
    if type(number) is not int or number < 1 or (base_ref and base_ref != default):
        return None
    return number


def _entry_paths(entry):
    if not isinstance(entry, dict):
        return ()
    return tuple(entry[key] for key in ('filename', 'previous_filename')
                 if isinstance(entry.get(key), str) and entry[key])


def pull_request_changed_files(pr_number):
    changed = set()
    for page in range(1, MAX_PR_FILE_PAGES + 1):
        batch = api(f'pulls/{pr_number}/files?per_page={PAGE_SIZE}&page={page}')
        if not isinstance(batch, list):
            return None
        for entry in batch:
            changed.update(_entry_paths(entry))
        if len(batch) < PAGE_SIZE:
            return frozenset(changed)
    return None


def resolve_changed_files(run):
    default = os.environ['QUARANTINE_DEFAULT_BRANCH']
    event = run.get('event')
    if event != 'pull_request':
        if run.get('head_branch') == default:
            return frozenset()
        print(f'Skipping run {run["id"]}: non-default-branch {event or "unknown"} run cannot relax gating', flush=True)
        return None
    pr_number = pull_request_number(run)
    if pr_number is None:
        print(f'Skipping run {run["id"]}: PR evidence cannot be tied to one default-branch pull request', flush=True)
        return None
    changed = pull_request_changed_files(pr_number)
    if changed is None:
        print(f'Skipping run {run["id"]}: PR #{pr_number} changed file inventory is incomplete', flush=True)
    return changed


def publish_run(run, artifacts, seen):
    selected = [item for item in newest_shards(artifacts) if item['id'] not in seen]
    if not selected:
        return
    changed_files = resolve_changed_files(run)
    if changed_files is None:
        return
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        for artifact in selected:
            destination = root / str(artifact['id'])
            destination.mkdir()
            download(artifact, destination)
            _, attempt = ATTEMPT.fullmatch(artifact['name']).groups()
            os.environ['QUARANTINE_EVIDENCE_URL'] = run['html_url'] + (f'/attempts/{attempt}' if attempt else '')
            os.environ['QUARANTINE_EVIDENCE_CREATED_AT'] = artifact['created_at']
            PUBLISHER.publish(destination, changed_files=changed_files)


def source_runs(since):
    """Scan creation-ordered histories fully: a recent rerun may have an old ID."""
    found = {}
    for path in sorted(SOURCES):
        workflow = Path(path).name
        for run in inventory(f'actions/workflows/{workflow}/runs', 'workflow_runs'):
            if (trusted(run, SOURCES) and run['status'] == 'completed'
                    and run['conclusion'] in {'success', 'failure'}
                    and timestamp(run['updated_at']) >= timestamp(since)):
                found[run['id']] = run
    return sorted(found.values(), key=lambda run: (timestamp(run['updated_at']), run['id']))


def same_completed_attempt(run):
    """Recheck after listing artifacts: a new attempt can start mid-sweep."""
    current = api(f'actions/runs/{run["id"]}')
    return (trusted(current, SOURCES) and current['status'] == 'completed'
            and current['conclusion'] in {'success', 'failure'}
            and current['run_attempt'] == run['run_attempt']
            and current['updated_at'] == run['updated_at'])


def publication_batch(runs, versions):
    pending = [run for run in runs if versions.get(str(run['id'])) != run['updated_at']]
    if len(pending) <= MAX_BATCH_RUNS:
        return {run['id'] for run in pending}
    # Keep historical reconciliation moving without delaying new evidence behind it.
    historical_budget = max(1, MAX_BATCH_RUNS // 5)
    recent_budget = MAX_BATCH_RUNS - historical_budget
    selected = pending[:historical_budget]
    if recent_budget:
        selected += pending[-recent_budget:]
    return {run['id'] for run in selected}


def sweep(checkpoint):
    started = datetime.now(timezone.utc) - timedelta(minutes=5)
    cursor = load_cursor()
    validate_cursor(cursor)
    runs = source_runs(cursor['since'])
    seen = set(cursor['artifact_ids'])
    retained = set()
    completed = 0
    versions = cursor.get('run_versions', {})
    batch = publication_batch(runs, versions)
    recorded = {}
    deferred = []
    for run in runs:
        identity = str(run['id'])
        if versions.get(identity) == run['updated_at']:
            recorded[identity] = run['updated_at']
            continue
        if run['id'] not in batch:
            deferred.append(timestamp(run['updated_at']))
            continue
        artifacts = inventory(f'actions/runs/{run["id"]}/artifacts', 'artifacts')
        if not same_completed_attempt(run):
            deferred.append(timestamp(run['updated_at']))
            continue
        recorded[identity] = run['updated_at']
        retained.update(item['id'] for item in artifacts)
        items = candidates(artifacts, seen).get(run['id'], [])
        if items:
            publish_run(run, items, seen)
            completed += 1
        seen.update(item['id'] for item in artifacts)
    # Keep an overlap for completions racing this sweep; deferred runs remain eligible.
    boundary = min([started, *deferred])
    cursor['since'] = max(timestamp(cursor['since']), boundary).isoformat()
    cursor['artifact_ids'] = sorted(seen & retained)
    cursor['run_versions'] = recorded
    checkpoint.write_text(json.dumps(cursor, sort_keys=True) + '\n')
    print(f'Published {completed} source run(s); checkpoint records {len(cursor["artifact_ids"])} retained artifacts')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--checkpoint', required=True, type=Path)
    options = parser.parse_args()
    sweep(options.checkpoint)


if __name__ == '__main__':
    main()
