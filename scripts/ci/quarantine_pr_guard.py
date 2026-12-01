#!/usr/bin/env python3
"""Guard trunk flake quarantine against pull-request-local test edits."""

from __future__ import annotations

from pathlib import Path
import re

MAX_PR_FILE_PAGES = 30
PAGE_SIZE = 100


def _same_repo_pr(pr, repo):
    head_repo = ((pr.get('head') or {}).get('repo') or {}).get('full_name')
    return isinstance(pr, dict) and head_repo == repo


def resolve_pr_number(run, api_get, repo):
    prs = [pr for pr in (run.get('pull_requests') or []) if isinstance(pr, dict)]
    if not prs and run.get('head_sha'):
        listed = api_get(f'commits/{run["head_sha"]}/pulls')
        prs = [pr for pr in (listed if isinstance(listed, list) else []) if _same_repo_pr(pr, repo)]
    if len(prs) != 1:
        return None
    number = prs[0].get('number')
    return number if type(number) is int and number >= 1 else None


def _matches_evidence_head(pr, run, default_branch):
    if not isinstance(pr, dict):
        return False
    base_ref = (pr.get('base') or {}).get('ref')
    head_sha = (pr.get('head') or {}).get('sha')
    run_sha = run.get('head_sha')
    return base_ref == default_branch and bool(run_sha) and head_sha == run_sha


def _entry_file_patches(entry):
    if not isinstance(entry, dict):
        return ()
    patch_text = entry.get('patch') if isinstance(entry.get('patch'), str) else None
    return tuple((entry[key], patch_text) for key in ('filename', 'previous_filename')
                 if isinstance(entry.get(key), str) and entry[key])


def _extract_file_patches(batch):
    result = {}
    for entry in batch:
        result.update(_entry_file_patches(entry))
    return result


def fetch_pr_changed_files(pr_number, api_get):
    changed = {}
    for page in range(1, MAX_PR_FILE_PAGES + 1):
        batch = api_get(f'pulls/{pr_number}/files?per_page={PAGE_SIZE}&page={page}')
        if not isinstance(batch, list):
            return None
        changed.update(_extract_file_patches(batch))
        if len(batch) < PAGE_SIZE:
            return changed
    return None


def resolve_run_changed_files(run, api_get, config):
    """Return path->patch map for a verified PR run, {} for default-branch, or None to skip."""
    default_branch, repo = config['default_branch'], config['repo']
    if run.get('event') != 'pull_request':
        return {} if run.get('head_branch') == default_branch else None
    pr_number = resolve_pr_number(run, api_get, repo)
    if pr_number is None:
        return None
    pr_before = api_get(f'pulls/{pr_number}')
    if not _matches_evidence_head(pr_before, run, default_branch):
        return None
    changed = fetch_pr_changed_files(pr_number, api_get)
    if changed is None:
        return None
    pr_after = api_get(f'pulls/{pr_number}')
    return changed if _matches_evidence_head(pr_after, run, default_branch) else None


def _extract_class_name(test):
    if '.' not in test:
        return ''
    return test.rsplit('.', 1)[0].rsplit('.', 1)[-1].split('+', 1)[0]


def _filename_matches_class(path_str, class_name):
    name = Path(path_str).name.lower()
    lower_class = class_name.lower()
    return name == f'{lower_class}.cs' or (name.startswith(f'{lower_class}.') and name.endswith('.cs'))


def _declares_class(text, pattern):
    return bool(text and pattern.search(text))


def _in_project_dir(path_str, project_path):
    if not project_path:
        return False
    project_dir = Path(project_path).parent.as_posix().rstrip('/')
    normalized = Path(path_str).as_posix()
    return normalized == project_dir or normalized.startswith(project_dir + '/')


def _path_touches_class(path_str, patch_text, context):
    if not path_str.lower().endswith('.cs'):
        return False
    if _filename_matches_class(path_str, context['class_name']):
        return True
    if _declares_class(patch_text, context['pattern']):
        return True
    disk_path = context['root'] / path_str
    if disk_path.is_file():
        return _declares_class(disk_path.read_text(encoding='utf-8', errors='ignore'), context['pattern'])
    # Fail closed if a new/deleted .cs file inside the test project has no patch to inspect.
    return patch_text is None and _in_project_dir(path_str, context['project'])


def test_class_edited(entry, changed_files, root):
    """Return True if any changed file in changed_files edits the candidate test's class."""
    class_name = _extract_class_name(entry.get('test', ''))
    if not class_name:
        return True
    mapping = changed_files if isinstance(changed_files, dict) else {path: None for path in changed_files}
    pattern = re.compile(rf'\bclass\s+{re.escape(class_name)}\b')
    context = {'class_name': class_name, 'pattern': pattern, 'root': Path(root), 'project': entry.get('project', '')}
    return any(_path_touches_class(path_str, patch_text, context) for path_str, patch_text in mapping.items())
