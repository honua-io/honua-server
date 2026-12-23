from __future__ import annotations

import copy
import importlib.util
import json
from pathlib import Path
import unittest


SCRIPT = Path(__file__).with_name("verify-terminal-error-receipts.py")


def _load_module():
    spec = importlib.util.spec_from_file_location("verify_terminal_error_receipts", SCRIPT)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class TerminalErrorReceiptFixtureTests(unittest.TestCase):
    def test_terminal_error_fixture_has_exact_40_cell_denominator(self) -> None:
        module = _load_module()
        self.assertEqual(0, module.main())

    def test_terminal_error_fixture_rejects_contract_mutations(self) -> None:
        module = _load_module()
        payload = json.loads(module.FIXTURE.read_text(encoding="utf-8"))
        mutations = (
            ("missing receipt field", lambda data: data["receiptFields"].pop()),
            ("missing sensitive key", lambda data: data["safety"]["sensitiveMetadataKeys"].pop()),
            ("wrong grpc retryable key", lambda data: data["wireShapes"]["grpc"].__setitem__(
                "retryableKey", "honua-error-retryable"
            )),
        )
        for label, mutate in mutations:
            with self.subTest(label=label):
                mutated = copy.deepcopy(payload)
                mutate(mutated)
                with self.assertRaises(AssertionError):
                    module.validate(mutated)


if __name__ == "__main__":
    unittest.main()
