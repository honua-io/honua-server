from __future__ import annotations

import copy
import importlib.util
import json
from pathlib import Path
import shutil
import tempfile
import unittest


SCRIPT = Path(__file__).with_name("verify-terminal-error-receipts.py")

CONTRACT_MUTATIONS = (
    ("missing receipt field", lambda data: data["receiptFields"].pop()),
    ("missing sensitive key", lambda data: data["safety"]["sensitiveMetadataKeys"].pop()),
    (
        "wrong grpc retryable key",
        lambda data: data["wireShapes"]["grpc"].__setitem__(
            "retryableKey", "honua-error-retryable"
        ),
    ),
    (
        "unemitted http version field",
        lambda data: data["wireShapes"]["http"]["bodyFields"].append("version"),
    ),
    (
        "unemitted http kind field",
        lambda data: data["wireShapes"]["http"]["bodyFields"].append("kind"),
    ),
    (
        "unemitted validation itemIndex field",
        lambda data: data["failureClasses"][2]["errors"][0].__setitem__("itemIndex", None),
    ),
    (
        "unemitted grpc kindKey",
        lambda data: data["wireShapes"]["grpc"].__setitem__("kindKey", "honua-error-kind"),
    ),
    (
        "unemitted grpc structuredErrorsKey",
        lambda data: data["wireShapes"]["grpc"].__setitem__(
            "structuredErrorsKey", "honua-error-details"
        ),
    ),
    (
        "unemitted grpc honua-request-id",
        lambda data: data["wireShapes"]["grpc"]["correlationKeys"].append("honua-request-id"),
    ),
    (
        "unemitted grpc trailer on NOT_FOUND",
        lambda data: data["wireShapes"]["grpc"]["trailersByStatus"]["NOT_FOUND"].append(
            "honua-error-code"
        ),
    ),
    (
        "wrong conflict grpc code",
        lambda data: data["failureClasses"][3].__setitem__("grpcCode", "resource_conflict"),
    ),
    (
        "unemitted default not-found code",
        lambda data: data["failureClasses"][1].__setitem__("code", "resource_not_found"),
    ),
)

EXPECTED_TRAILERS_BY_STATUS = {
    "PERMISSION_DENIED": [],
    "UNAUTHENTICATED": [],
    "NOT_FOUND": [],
    "INVALID_ARGUMENT": [],
    "ABORTED": ["honua-error-code"],
    "RESOURCE_EXHAUSTED": [
        "honua-error-code",
        "honua-retryable",
        "honua-correlation-id",
        "retry-after",
    ],
    "UNAVAILABLE": [
        "honua-error-code",
        "honua-retryable",
        "honua-correlation-id",
        "retry-after",
    ],
}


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

    def test_fixture_omits_unemitted_http_and_validation_fields(self) -> None:
        module = _load_module()
        payload = json.loads(module.FIXTURE.read_text(encoding="utf-8"))
        http_fields = set(payload["wireShapes"]["http"]["bodyFields"])
        self.assertNotIn("version", http_fields)
        self.assertNotIn("kind", http_fields)
        self.assertIn("timestamp", http_fields)

        by_id = {entry["id"]: entry for entry in payload["failureClasses"]}
        self.assertIsNone(by_id["not-found"]["code"])
        self.assertIsNone(by_id["validation"]["code"])
        self.assertNotIn("itemIndex", by_id["validation"]["errors"][0])

    def test_fixture_matches_grpc_trailers_and_machine_codes(self) -> None:
        module = _load_module()
        payload = json.loads(module.FIXTURE.read_text(encoding="utf-8"))
        grpc = payload["wireShapes"]["grpc"]
        self.assertNotIn("kindKey", grpc)
        self.assertNotIn("structuredErrorsKey", grpc)
        self.assertNotIn("honua-request-id", grpc["correlationKeys"])
        self.assertNotIn("x-request-id", grpc["correlationKeys"])
        self.assertEqual(EXPECTED_TRAILERS_BY_STATUS, grpc.get("trailersByStatus"))

        by_id = {entry["id"]: entry for entry in payload["failureClasses"]}
        self.assertIsNone(by_id["conflict"]["code"])
        self.assertEqual("edit_conflict", by_id["conflict"].get("grpcCode"))
        self.assertEqual("rate_limit_exceeded", by_id["backpressure"]["code"])

    def test_terminal_error_fixture_rejects_contract_mutations(self) -> None:
        module = _load_module()
        payload = json.loads(module.FIXTURE.read_text(encoding="utf-8"))
        for label, mutate in CONTRACT_MUTATIONS:
            with self.subTest(label=label):
                mutated = copy.deepcopy(payload)
                mutate(mutated)
                with self.assertRaises(AssertionError):
                    module.validate(mutated)

    def test_server_source_cross_check_rejects_missing_server_symbol(self) -> None:
        module = _load_module()
        payload = json.loads(module.FIXTURE.read_text(encoding="utf-8"))
        with tempfile.TemporaryDirectory() as tmp:
            temp_root = Path(tmp)
            for rel_path in module.SERVER_SOURCES.values():
                dest = temp_root / rel_path
                dest.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(module.ROOT / rel_path, dest)

            problem_path = temp_root / module.SERVER_SOURCES["problem_details"]
            problem_text = problem_path.read_text(encoding="utf-8")
            problem_path.write_text(
                problem_text.replace("public string? Timestamp { get; init; }", ""),
                encoding="utf-8",
            )
            with self.assertRaises(AssertionError):
                module.validate_against_server_sources(payload, temp_root)


if __name__ == "__main__":
    unittest.main()
