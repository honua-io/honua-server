"""Admit governed CNG context and bind receipts to measured observations."""
import base64
import hashlib
import json
import os
import runpy
import sys
from dataclasses import dataclass
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / 'certification'))
from producer_context import load_envelope, run_identity

KEYS = {'capability_key', 'surface', 'operation', 'canonical_client', 'client_version',
        'client_lane', 'deployment_target', 'fixture_revision', 'contract_revision',
        'auth_policy_revision', 'scenario_facets', 'maturity', 'required_tier'}
MATURITIES = {'supported', 'preview', 'experimental', 'roadmap', 'deprecated', 'internal'}
TIERS = {'pr', 'nightly', 'release'}
MAX_TEST_ID_LENGTH = 300
MAX_CONTEXT_BYTES = 60000


@dataclass(frozen=True)
class CertificationInputs:
    source_sha: str
    producer_sha: str
    image_digest: str
    cut_at: str
    dispatch_id: str = ''


def validate_row(row, assignments):
    if not isinstance(row, dict) or set(row) not in (KEYS, KEYS | {'test_ids'}):
        raise ValueError('CNG context row has unknown or missing fields')
    if any(not isinstance(row[key], str) for key in KEYS - {'scenario_facets'}):
        raise ValueError('CNG context identity fields must be strings')
    identity = (row['surface'], row['operation'], row['canonical_client'])
    assignment = assignments.get(identity)
    if assignment is None:
        raise ValueError('CNG context row is unknown')
    exact = {'capability_key': assignment.capability_key, 'client_version': assignment.version,
             'client_lane': assignment.lane, 'deployment_target': 'local-docker',
             'fixture_revision': 'docker/cng/seed.sql@{source_sha}',
             'contract_revision': assignment.contract_revision,
             'auth_policy_revision': 'anonymous-v1', 'scenario_facets': list(assignment.facets)}
    if any(row[key] != expected for key, expected in exact.items()):
        raise ValueError('CNG context differs from the source-owned client/fixture/facet contract')
    if row['maturity'] not in MATURITIES or row['required_tier'] not in TIERS:
        raise ValueError('CNG context has unknown maturity or required tier')
    if 'test_ids' in row and (not isinstance(row['test_ids'], list) or not row['test_ids']
            or any(not isinstance(item, str) or not item or len(item) > MAX_TEST_ID_LENGTH for item in row['test_ids'])
            or len(set(row['test_ids'])) != len(row['test_ids'])):
        raise ValueError('CNG context test ids must be bounded unique strings')
    return identity


def load_context(path, inputs, assignments):
    # The seed fixture and offline generator are source-bound. Diagnostic runs may
    # compare different refs; certification must not relabel their provenance.
    if inputs.source_sha != inputs.producer_sha:
        raise ValueError('CNG certification requires matching candidate and producer source')
    value = load_envelope(path, 'honua-server-cng', inputs.source_sha, inputs.producer_sha,
                          inputs.image_digest, inputs.cut_at)
    rows = value['requirements']
    if not isinstance(rows, list) or not rows:
        raise ValueError('CNG context requires nonempty governed rows')
    admitted = {}
    for row in rows:
        identity = validate_row(row, assignments)
        if identity in admitted:
            raise ValueError('CNG context row is duplicated')
        admitted[identity] = row
    return {'revision': value['requirements_revision'], 'requirements': admitted, 'inputs': inputs}


def make_receipt(observation, context, artifact_digest):
    identity = {field: observation[field] for field in (
        'capability_key', 'surface', 'operation', 'canonical_client', 'client_version',
        'deployment_target', 'source_sha', 'producer_source_sha', 'image_digest',
        'fixture_revision', 'contract_revision', 'auth_policy_revision', 'started_at',
        'completed_at', 'maturity', 'required_tier', 'requirements_revision', 'producer_run')}
    identity['candidate_cut_at'] = context['inputs'].cut_at
    payload = {field: value for field, value in observation.items()
               if field not in {'evidence_receipt', 'evidence_digest', 'evidence_uri', 'facet_results'}}
    payload['artifact_digest'] = artifact_digest
    key = tuple(observation[field] for field in ('surface', 'operation', 'canonical_client'))
    return {'schema': 'honua.certification-evidence-receipt/v2', 'identity': identity,
            'result': observation['result'],
            'facets': {facet: observation['result'] for facet in context['requirements'][key]['scenario_facets']},
            'payload_base64': base64.b64encode(json.dumps(payload, sort_keys=True,
                               separators=(',', ':'), ensure_ascii=False).encode()).decode()}


def bind_receipts(observations, context, artifact_digest):
    """Hash only executed pass/fail evidence; preserve skips and their reasons."""
    for observation in observations:
        key = tuple(observation[field] for field in ('surface', 'operation', 'canonical_client'))
        row = context['requirements'].get(key)
        if not observation.get('executed') or observation['result'] == 'skip':
            continue
        if row is None:
            raise ValueError('CNG executed cell is missing from governed context')
        if observation['result'] not in {'pass', 'fail'}:
            raise ValueError('CNG observation has unknown result')
        # Preserve the actual measured version and source, including failed version
        # checks. The receipt cannot repair a mismatch with a governed requirement.
        if observation['producer_source_sha'] != context['inputs'].producer_sha:
            raise ValueError('CNG observation producer differs from the admitted source')
        observation.update(capability_key=row['capability_key'], maturity=row['maturity'],
                           required_tier=row['required_tier'], requirements_revision=context['revision'],
                           producer_run=dict(context['producer_run']))
        receipt = make_receipt(observation, context, artifact_digest)
        encoded = json.dumps(receipt, sort_keys=True, separators=(',', ':'), ensure_ascii=False).encode()
        digest = 'sha256:' + hashlib.sha256(encoded).hexdigest()
        observation.update(evidence_receipt=receipt, evidence_digest=digest,
                           evidence_uri='https://evidence.honua.io/data/sha256/' + digest[7:],
                           facet_results={facet: {'result': observation['result'], 'evidence_digest': digest}
                                          for facet in row['scenario_facets']})


def admit(path, inputs, assignments):
    if not path or not inputs.dispatch_id:
        raise ValueError('CNG certification requires both requirements context and nightly dispatch identity')
    # Shared admission checks the exact pinned workflow ref, SHA and run attempt.
    previous = os.environ.get('NIGHTLY_DISPATCH_ID')
    os.environ['NIGHTLY_DISPATCH_ID'] = inputs.dispatch_id
    try:
        run = run_identity(inputs.producer_sha, 'cng-conformance.yml')
    finally:
        if previous is None:
            os.environ.pop('NIGHTLY_DISPATCH_ID', None)
        else:
            os.environ['NIGHTLY_DISPATCH_ID'] = previous
    context = load_context(path, inputs, assignments)
    context['producer_run'] = run
    return context, run


def main():
    raw = os.environ.get('REQUIREMENTS_CONTEXT', '')
    dispatch = os.environ.get('HONUA_NIGHTLY_DISPATCH_ID', '')
    if not raw and not dispatch:
        return 0  # Scheduled and engineering runs remain explicitly diagnostic.
    path = Path(os.environ['RUNNER_TEMP']) / 'cng-requirements-context.json'
    if len(raw.encode()) > MAX_CONTEXT_BYTES:
        raise ValueError('requirements context exceeds 60000 bytes')
    path.write_text(raw, encoding='utf-8')
    assignments = runpy.run_path(str(Path(__file__).with_name('validate-canonical-artifacts.py')),
                               run_name='context_admission')['GOVERNED_ASSIGNMENTS']
    inputs = CertificationInputs(
        source_sha=os.environ.get('SOURCE_SHA', ''), producer_sha=os.environ.get('GITHUB_SHA', ''),
        image_digest=os.environ.get('SERVER_IMAGE', '').split('@')[-1],
        cut_at=os.environ.get('CUT_AT', ''), dispatch_id=dispatch)
    admit(path, inputs, assignments)
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
