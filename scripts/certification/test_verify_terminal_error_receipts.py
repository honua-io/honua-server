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
        lambda data: data["wireShapes"]["grpc"]["interceptorTrailersByStatus"]["NOT_FOUND"][
            "required"
        ].append("honua-error-code"),
    ),
    (
        "retry-after marked required instead of optional",
        lambda data: data["wireShapes"]["grpc"]["interceptorTrailersByStatus"][
            "RESOURCE_EXHAUSTED"
        ]["required"].append("retry-after"),
    ),
    (
        "direct RpcException pass-through disabled",
        lambda data: data["wireShapes"]["grpc"].__setitem__(
            "directRpcExceptionsMayOmitOrVaryTrailers", False
        ),
    ),
    (
        "wrong conflict grpc code",
        lambda data: data["failureClasses"][3].__setitem__("grpcCodes", ["resource_conflict"]),
    ),
    (
        "missing ambiguous commit conflict grpc code",
        lambda data: data["failureClasses"][3].__setitem__("grpcCodes", ["edit_conflict"]),
    ),
    (
        "unemitted default authz-denied code",
        lambda data: data["failureClasses"][0].__setitem__("code", "permission_denied"),
    ),
    (
        "unemitted default authentication-required code",
        lambda data: data["failureClasses"][0]["authenticationRequired"].__setitem__(
            "code", "authentication_required"
        ),
    ),
    (
        "unemitted default not-found code",
        lambda data: data["failureClasses"][1].__setitem__("code", "resource_not_found"),
    ),
    (
        "wrong tenant denial code on grpc",
        lambda data: data["wireShapes"]["grpc"]["tenantDenialCodes"].__setitem__(
            "PERMISSION_DENIED", "forbidden"
        ),
    ),
)

EXPECTED_INTERCEPTOR_TRAILERS_BY_STATUS = {
    "PERMISSION_DENIED": {"required": [], "optional": []},
    "UNAUTHENTICATED": {"required": [], "optional": []},
    "NOT_FOUND": {"required": [], "optional": []},
    "INVALID_ARGUMENT": {"required": [], "optional": []},
    "ABORTED": {"required": ["honua-error-code"], "optional": []},
    "RESOURCE_EXHAUSTED": {
        "required": [
            "honua-error-code",
            "honua-retryable",
            "honua-correlation-id",
        ],
        "optional": ["retry-after"],
    },
    "UNAVAILABLE": {
        "required": [
            "honua-error-code",
            "honua-retryable",
            "honua-correlation-id",
        ],
        "optional": ["retry-after"],
    },
}

SERVER_SOURCE_MUTATIONS = (
    (
        "missing ProblemDetailsResponse timestamp property",
        "problem_details",
        "public string? Timestamp { get; init; }",
        "",
    ),
    (
        "missing StandardErrorResponseFormatter null machine code guard",
        "error_formatter",
        "string.IsNullOrWhiteSpace(options.MachineCode)",
        "false",
    ),
    (
        "default StandardErrorHelpers CreateForbidden sets MachineCode",
        "error_helpers",
        "return StandardErrorResponseFormatter.FormatError(context, errorResponse);",
        'return StandardErrorResponseFormatter.FormatError(context, errorResponse, new ErrorResponseFormatterOptions { MachineCode = "permission_denied" });',
    ),
    (
        "missing FieldValidationError fieldId property",
        "validation_error",
        '[JsonPropertyName("fieldId")]',
        '[JsonPropertyName("renamedField")]',
    ),
    (
        "missing GeoServicesError retryable property",
        "geoservices_error",
        '[JsonPropertyName("retryable")]',
        '[JsonPropertyName("canRetry")]',
    ),
    (
        "changed BackpressureMetadata RetryableKey",
        "backpressure_metadata",
        'RetryableKey = "honua-retryable"',
        'RetryableKey = "honua-error-retryable"',
    ),
    (
        "changed GrpcExceptionInterceptor EditConflictErrorCode",
        "grpc_interceptor",
        'EditConflictErrorCode = "edit_conflict"',
        'EditConflictErrorCode = "resource_conflict"',
    ),
    (
        "removed GrpcExceptionInterceptor retry-after optional guard",
        "grpc_interceptor",
        "if (retryAfterSeconds.HasValue)",
        "if (true)",
    ),
    (
        "removed GrpcExceptionInterceptor RpcException pass-through",
        "grpc_interceptor",
        "catch (RpcException)\n        {\n            throw;\n        }",
        "catch (RpcException ex)\n        {\n            throw CreateMappedRpcException(ex, context);\n        }",
    ),
    (
        "changed HonuaFeatureService CommitOutcomeUnknownErrorCode",
        "grpc_feature_service",
        'CommitOutcomeUnknownErrorCode = "commit_outcome_unknown"',
        'CommitOutcomeUnknownErrorCode = "unknown_commit"',
    ),
    (
        "changed TenantDenialResponseWriter permission_denied code",
        "tenant_denial",
        'TenantDenialKind.PermissionDenied => "permission_denied"',
        'TenantDenialKind.PermissionDenied => "access_denied"',
    ),
    (
        "changed TenantDenialResponseWriter grpc header",
        "tenant_denial",
        'context.Response.Headers["honua-error-code"]',
        'context.Response.Headers["honua-denial-code"]',
    ),
)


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
        http = payload["wireShapes"]["http"]
        http_fields = set(http["bodyFields"])
        self.assertNotIn("version", http_fields)
        self.assertNotIn("kind", http_fields)
        self.assertIn("timestamp", http_fields)
        self.assertEqual(
            {"403": "permission_denied", "401": "authentication_required"},
            http.get("tenantDenialCodes"),
        )

        by_id = {entry["id"]: entry for entry in payload["failureClasses"]}
        self.assertIsNone(by_id["authz-denied"]["code"])
        self.assertIsNone(by_id["authz-denied"]["authenticationRequired"]["code"])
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
        self.assertNotIn("trailersByStatus", grpc)
        self.assertTrue(grpc.get("directRpcExceptionsMayOmitOrVaryTrailers"))
        self.assertEqual(
            EXPECTED_INTERCEPTOR_TRAILERS_BY_STATUS,
            grpc.get("interceptorTrailersByStatus"),
        )
        self.assertEqual(
            {
                "PERMISSION_DENIED": "permission_denied",
                "UNAUTHENTICATED": "authentication_required",
            },
            grpc.get("tenantDenialCodes"),
        )

        by_id = {entry["id"]: entry for entry in payload["failureClasses"]}
        self.assertIsNone(by_id["conflict"]["code"])
        self.assertEqual(
            ["edit_conflict", "commit_outcome_unknown"],
            by_id["conflict"].get("grpcCodes"),
        )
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

    def test_server_source_cross_check_rejects_drifted_server_sources(self) -> None:
        module = _load_module()
        payload = json.loads(module.FIXTURE.read_text(encoding="utf-8"))
        for label, source_key, old_text, new_text in SERVER_SOURCE_MUTATIONS:
            with self.subTest(label=label):
                with tempfile.TemporaryDirectory() as tmp:
                    temp_root = Path(tmp)
                    for rel_path in module.SERVER_SOURCES.values():
                        dest = temp_root / rel_path
                        dest.parent.mkdir(parents=True, exist_ok=True)
                        shutil.copy2(module.ROOT / rel_path, dest)

                    target_path = temp_root / module.SERVER_SOURCES[source_key]
                    original_text = target_path.read_text(encoding="utf-8")
                    self.assertIn(old_text, original_text)
                    target_path.write_text(
                        original_text.replace(old_text, new_text),
                        encoding="utf-8",
                    )
                    with self.assertRaises(AssertionError):
                        module.validate_against_server_sources(payload, temp_root)


if __name__ == "__main__":
    unittest.main()
