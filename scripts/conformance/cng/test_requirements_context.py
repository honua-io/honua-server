"""Exercise governed CNG admission and canonical receipt identities without Docker."""
import base64
import copy
import hashlib
import importlib.util
import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

HERE = Path(__file__).parent
sys.path.insert(0, str(HERE))
from requirements_context import CertificationInputs, admit, bind_receipts, load_context

spec = importlib.util.spec_from_file_location('cng_receipt_validator', HERE / 'validate-canonical-artifacts.py')
validator = importlib.util.module_from_spec(spec)
spec.loader.exec_module(validator)
SHA = 'a' * 40
DIGEST = 'sha256:' + 'b' * 64
CUT = '2026-11-14T00:00:00Z'
DISPATCH = 'nightly-certification-123-1'
INPUTS = CertificationInputs(source_sha=SHA, producer_sha=SHA, image_digest=DIGEST,
                             cut_at=CUT, dispatch_id=DISPATCH)
KEY = ('flatgeobuf', 'feature-read', 'GeoPandas')
ASSIGNMENT = validator.GOVERNED_ASSIGNMENTS[KEY]
ROW = dict(zip(('surface', 'operation', 'canonical_client'), KEY),
           capability_key=ASSIGNMENT.capability_key, client_version=ASSIGNMENT.version,
           client_lane=ASSIGNMENT.lane, deployment_target='local-docker',
           fixture_revision='docker/cng/seed.sql@{source_sha}',
           contract_revision=ASSIGNMENT.contract_revision, auth_policy_revision='anonymous-v1',
           scenario_facets=list(ASSIGNMENT.facets), maturity='preview', required_tier='nightly')
ENV = {'GITHUB_REPOSITORY': 'honua-io/honua-server', 'GITHUB_SHA': SHA,
       'GITHUB_REF': 'refs/tags/nightly-candidate/' + SHA,
       'GITHUB_WORKFLOW_REF': 'honua-io/honua-server/.github/workflows/cng-conformance.yml@refs/tags/nightly-candidate/' + SHA,
       'GITHUB_EVENT_NAME': 'workflow_dispatch', 'GITHUB_RUN_ID': '321', 'GITHUB_RUN_ATTEMPT': '2'}
RUN = {'repository': 'honua-io/honua-server', 'workflow': 'cng-conformance.yml',
       'run_id': 321, 'run_attempt': 2, 'dispatch_id': DISPATCH}


def envelope():
    return {'schema': 'honua.protocol-producer-context/v1', 'requirements_revision': 'governed-v7',
            'producer': 'honua-server-cng', 'producer_source_sha': SHA,
            'candidate': {'source_sha': SHA, 'image_digest': DIGEST, 'cut_at': CUT},
            'requirements': [copy.deepcopy(ROW)]}


class ContextTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.path = Path(self.temp.name) / 'context.json'

    def load(self, value):
        self.path.write_text(json.dumps(value))
        context = load_context(self.path, INPUTS, validator.GOVERNED_ASSIGNMENTS)
        context['producer_run'] = RUN
        return context

    def test_exact_governed_values_are_preserved(self):
        context = self.load(envelope())
        self.assertEqual('preview', context['requirements'][KEY]['maturity'])
        self.assertEqual('governed-v7', context['revision'])

    def test_missing_unknown_and_stale_context_fail_closed(self):
        mutations = [lambda v: v.pop('requirements_revision'),
                     lambda v: v.update(extra=True),
                     lambda v: v.update(requirements=[]),
                     lambda v: v['candidate'].update(source_sha='c' * 40),
                     lambda v: v.update(producer_source_sha='c' * 40),
                     lambda v: v['requirements'].append(copy.deepcopy(v['requirements'][0]))]
        for mutate in mutations:
            value = envelope()
            mutate(value)
            with self.subTest(value=value), self.assertRaises(ValueError):
                self.load(value)

    def test_row_contract_cannot_be_relabelled(self):
        fields = {'capability_key': 'format.other', 'client_version': '999',
                  'scenario_facets': ['positive'], 'contract_revision': 'fake',
                  'auth_policy_revision': 'fake', 'fixture_revision': 'other',
                  'client_lane': 'wrong', 'maturity': 'unknown', 'required_tier': 'maybe',
                  'deployment_target': 'production', 'operation': 'invented'}
        for key, wrong in fields.items():
            value = envelope()
            value['requirements'][0][key] = wrong
            with self.subTest(field=key), self.assertRaises(ValueError):
                self.load(value)
        for key in ('maturity', 'required_tier'):
            value = envelope()
            del value['requirements'][0][key]
            with self.subTest(missing=key), self.assertRaises(ValueError):
                self.load(value)

    def test_duplicate_json_keys_and_oversize_data_are_rejected(self):
        self.path.write_text('{"schema":1,"schema":2}')
        with self.assertRaisesRegex(ValueError, 'duplicate'):
            load_context(self.path, INPUTS, validator.GOVERNED_ASSIGNMENTS)
        self.path.write_text(' ' * 60001)
        with self.assertRaisesRegex(ValueError, '60000'):
            load_context(self.path, INPUTS, validator.GOVERNED_ASSIGNMENTS)

    def test_run_requires_exact_pinned_source_workflow_and_dispatch(self):
        self.load(envelope())
        with patch.dict('os.environ', ENV, clear=True):
            _, run = admit(self.path, INPUTS, validator.GOVERNED_ASSIGNMENTS)
            self.assertEqual(RUN, run)
        for overrides in ({'GITHUB_SHA': 'c' * 40}, {'GITHUB_EVENT_NAME': 'schedule'},
                          {'GITHUB_REF': 'refs/heads/other'}, {'GITHUB_RUN_ATTEMPT': '0'}):
            with patch.dict('os.environ', {**ENV, **overrides}, clear=True), self.assertRaises(ValueError):
                admit(self.path, INPUTS, validator.GOVERNED_ASSIGNMENTS)
        with self.assertRaises(ValueError):
            admit(None, INPUTS, validator.GOVERNED_ASSIGNMENTS)

    def test_receipt_hash_binds_run_context_result_and_actual_payload(self):
        context = self.load(envelope())
        observation = {**ROW, 'source_sha': SHA, 'producer_source_sha': SHA,
                       'image_digest': DIGEST, 'fixture_revision': 'docker/cng/seed.sql@' + SHA,
                       'started_at': CUT, 'completed_at': '2026-11-14T00:01:00Z',
                       'executed': True, 'result': 'fail', 'failure_reason': 'measured wrong version',
                       'client_version': 'actually-observed-version', 'evidence_receipt': None}
        bind_receipts([observation], context, DIGEST)
        receipt = observation['evidence_receipt']
        self.assertEqual('fail', receipt['result'])
        self.assertEqual('preview', receipt['identity']['maturity'])
        self.assertEqual(RUN, receipt['identity']['producer_run'])
        self.assertEqual('actually-observed-version', receipt['identity']['client_version'])
        payload = json.loads(base64.b64decode(receipt['payload_base64']))
        self.assertEqual('measured wrong version', payload['failure_reason'])
        self.assertEqual(DIGEST, payload['artifact_digest'])
        encoded = json.dumps(receipt, sort_keys=True, separators=(',', ':'), ensure_ascii=False).encode()
        self.assertEqual('sha256:' + hashlib.sha256(encoded).hexdigest(), observation['evidence_digest'])
        self.assertTrue(all(v['evidence_digest'] == observation['evidence_digest'] for v in observation['facet_results'].values()))
        changed = copy.deepcopy(receipt)
        changed['identity']['producer_run']['run_attempt'] += 1
        self.assertNotEqual(hashlib.sha256(encoded).hexdigest(), hashlib.sha256(json.dumps(changed, sort_keys=True, separators=(',', ':')).encode()).hexdigest())

    def test_executed_cell_missing_from_context_cannot_issue_a_receipt(self):
        context = self.load(envelope())
        observation = {**ROW, 'operation': 'other', 'executed': True, 'result': 'pass'}
        with self.assertRaisesRegex(ValueError, 'missing.*governed context'):
            bind_receipts([observation], context, DIGEST)
        self.assertNotIn('evidence_receipt', observation)

    def test_skips_and_unexecuted_cells_do_not_gain_receipts(self):
        context = self.load(envelope())
        rows = [{**ROW, 'executed': executed, 'result': result, 'evidence_receipt': None,
                 'skip_reason': 'actual gap'} for executed, result in ((True, 'skip'), (False, 'pass'))]
        before = copy.deepcopy(rows)
        bind_receipts(rows, context, DIGEST)
        self.assertEqual(before, rows)
