#!/usr/bin/env python3
"""Fail closed when the shared SDK terminal-error fixture loses its 40-cell contract."""

from __future__ import annotations

import json
from pathlib import Path
import re


ROOT = Path(__file__).resolve().parents[2]
FIXTURE = ROOT / "docs" / "gis" / "data" / "terminal-error-receipts.v1.json"

SERVER_SOURCES = {
    "problem_details": Path("src/Honua.Hosting/Features/Models/ProblemDetailsResponse.cs"),
    "validation_error": Path("src/Honua.Core/Core/Features/Validation/Contracts/FieldValidationError.cs"),
    "geoservices_error": Path("src/Honua.Hosting/Features/Models/ApiErrorResponse.cs"),
    "backpressure_metadata": Path("src/Honua.Core/Core/Features/Infrastructure/Backpressure/BackpressureMetadata.cs"),
    "grpc_interceptor": Path("src/Honua.Server/Features/Protocols/Grpc/GrpcExceptionInterceptor.cs"),
    "correlation_middleware": Path("src/Honua.Server/Features/Infrastructure/Middleware/CorrelationIdMiddleware.cs"),
    "tenant_denial": Path("src/Honua.Hosting/Features/MultiTenancy/TenantDenialResponseWriter.cs"),
}

EXPECTED_FAILURE_IDS = {
    "authz-denied",
    "not-found",
    "validation",
    "conflict",
    "backpressure",
}
EXPECTED_RECEIPT_FIELDS = {
    "transportStatus",
    "protocolCode",
    "kind",
    "code",
    "retryable",
    "retryAfterSeconds",
    "correlationId",
    "fieldErrors",
    "protocolMetadata",
}
EXPECTED_SENSITIVE_METADATA_KEYS = {
    "authorization",
    "cookie",
    "set-cookie",
    "x-api-key",
}
EXPECTED_HTTP_BODY_FIELDS = {
    "type",
    "title",
    "status",
    "detail",
    "instance",
    "correlationId",
    "timestamp",
    "code",
    "retryable",
    "retryAfterSeconds",
    "errors",
}
EXPECTED_VALIDATION_ERROR_FIELDS = {
    "code",
    "severity",
    "path",
    "fieldId",
    "message",
}
EXPECTED_GEOSERVICES_BODY_FIELDS = {
    "code",
    "message",
    "details",
    "retryable",
    "retryAfterSeconds",
}
EXPECTED_GRPC_CORRELATION_KEYS = {
    "x-correlation-id",
    "honua-correlation-id",
    "correlation-id",
}
EXPECTED_GRPC_TRAILERS_BY_STATUS = {
    "PERMISSION_DENIED": set(),
    "UNAUTHENTICATED": set(),
    "NOT_FOUND": set(),
    "INVALID_ARGUMENT": set(),
    "ABORTED": {"honua-error-code"},
    "RESOURCE_EXHAUSTED": {
        "honua-error-code",
        "honua-retryable",
        "honua-correlation-id",
        "retry-after",
    },
    "UNAVAILABLE": {
        "honua-error-code",
        "honua-retryable",
        "honua-correlation-id",
        "retry-after",
    },
}
EXPECTED_GRPC_TENANT_DENIAL_HEADERS = {
    "x-correlation-id",
    "honua-error-code",
    "correlation-id",
}

_PROBLEM_DETAILS_RECORD_RE = re.compile(
    r"record ProblemDetailsResponse\s*\{(.*?)\n\}", re.DOTALL
)
_CSHARP_PROPERTY_RE = re.compile(r"public\s+(?:required\s+)?\S+\s+(\w+)\s*\{\s*get;\s*init;\s*\}")
_GEOSERVICES_ERROR_CLASS_RE = re.compile(
    r"class GeoServicesError\s*\{(.*?)\n\}", re.DOTALL
)
_JSON_PROPERTY_RE = re.compile(r'\[JsonPropertyName\("([^"]+)"\)\]')
_STRING_CONST_RE = re.compile(r'const\s+string\s+(\w+)\s*=\s*"([^"]+)"')


def _to_camel_case(name: str) -> str:
    return name[0].lower() + name[1:] if name else name


def _extract_problem_details_fields(source: str) -> set[str]:
    match = _PROBLEM_DETAILS_RECORD_RE.search(source)
    assert match is not None, "ProblemDetailsResponse record not found"
    return {_to_camel_case(prop) for prop in _CSHARP_PROPERTY_RE.findall(match.group(1))}


def _extract_geoservices_error_fields(source: str) -> set[str]:
    match = _GEOSERVICES_ERROR_CLASS_RE.search(source)
    assert match is not None, "GeoServicesError class not found"
    return set(_JSON_PROPERTY_RE.findall(match.group(1)))


def _extract_constants(source: str) -> dict[str, str]:
    return dict(_STRING_CONST_RE.findall(source))


def _validate_failure_classes(failures: list[dict]) -> dict[str, dict]:
    by_id = {failure["id"]: failure for failure in failures}
    assert set(by_id) == EXPECTED_FAILURE_IDS

    authz = by_id["authz-denied"]
    assert authz["httpStatus"] == 403
    assert authz["code"] == "permission_denied"
    assert authz["authenticationRequired"]["httpStatus"] == 401
    assert authz["authenticationRequired"]["code"] == "authentication_required"

    assert by_id["not-found"]["code"] is None
    assert by_id["validation"]["code"] is None
    validation_errors = by_id["validation"]["errors"]
    assert len(validation_errors) >= 1
    for entry in validation_errors:
        assert set(entry.keys()) == EXPECTED_VALIDATION_ERROR_FIELDS

    assert by_id["conflict"]["code"] is None
    assert by_id["conflict"]["grpcCode"] == "edit_conflict"
    assert by_id["backpressure"]["code"] == "rate_limit_exceeded"
    return by_id


def _validate_wire_shapes(wire_shapes: dict) -> None:
    http = wire_shapes["http"]
    assert http["machineCodeOptionalByDefault"] is True
    assert set(http["bodyFields"]) == EXPECTED_HTTP_BODY_FIELDS

    geoservices = wire_shapes["geoservices-http-200"]
    assert geoservices["transportStatus"] == 200
    assert set(geoservices["bodyFields"]) == EXPECTED_GEOSERVICES_BODY_FIELDS

    grpc = wire_shapes["grpc"]
    assert set(grpc["correlationKeys"]) == EXPECTED_GRPC_CORRELATION_KEYS
    assert grpc["machineCodeKey"] == "honua-error-code"
    assert "kindKey" not in grpc
    assert grpc["retryableKey"] == "honua-retryable"
    assert grpc["retryKey"] == "retry-after"
    assert "structuredErrorsKey" not in grpc
    assert grpc["retainInitialMetadata"] is True
    assert grpc["retainTrailingMetadata"] is True
    trailers = grpc["trailersByStatus"]
    assert set(trailers.keys()) == set(EXPECTED_GRPC_TRAILERS_BY_STATUS.keys())
    for status_name, expected_keys in EXPECTED_GRPC_TRAILERS_BY_STATUS.items():
        assert set(trailers[status_name]) == expected_keys
    assert set(grpc["tenantDenialHeaders"]) == EXPECTED_GRPC_TENANT_DENIAL_HEADERS


def _validate_http_and_geoservices_sources(
    payload: dict,
    sources: dict[str, str],
) -> None:
    by_id = {failure["id"]: failure for failure in payload["failureClasses"]}
    wire_shapes = payload["wireShapes"]

    problem_fields = _extract_problem_details_fields(sources["problem_details"])
    assert set(wire_shapes["http"]["bodyFields"]).issubset(problem_fields)

    validation_fields = set(_JSON_PROPERTY_RE.findall(sources["validation_error"]))
    for entry in by_id["validation"]["errors"]:
        assert set(entry.keys()) == validation_fields

    geoservices_fields = _extract_geoservices_error_fields(sources["geoservices_error"])
    assert set(wire_shapes["geoservices-http-200"]["bodyFields"]) == geoservices_fields


def _validate_grpc_and_auth_sources(
    payload: dict,
    sources: dict[str, str],
) -> None:
    by_id = {failure["id"]: failure for failure in payload["failureClasses"]}
    wire_shapes = payload["wireShapes"]
    grpc = wire_shapes["grpc"]

    backpressure_constants = _extract_constants(sources["backpressure_metadata"])
    assert grpc["machineCodeKey"] == backpressure_constants["ErrorCodeKey"]
    assert grpc["retryableKey"] == backpressure_constants["RetryableKey"]
    assert grpc["retryKey"] == backpressure_constants["RetryAfterKey"]
    assert backpressure_constants["CorrelationIdKey"] in grpc["correlationKeys"]
    assert by_id["backpressure"]["code"] == backpressure_constants["RateLimitExceededCode"]

    grpc_constants = _extract_constants(sources["grpc_interceptor"])
    assert by_id["conflict"]["grpcCode"] == grpc_constants["EditConflictErrorCode"]

    correlation_constants = _extract_constants(sources["correlation_middleware"])
    assert wire_shapes["http"]["correlationHeader"] == correlation_constants["CorrelationIdHeader"]
    assert correlation_constants["CorrelationIdHeader"].lower() in grpc["correlationKeys"]

    tenant_source = sources["tenant_denial"]
    assert f'"{by_id["authz-denied"]["code"]}"' in tenant_source
    assert f'"{by_id["authz-denied"]["authenticationRequired"]["code"]}"' in tenant_source
    for header in grpc["tenantDenialHeaders"]:
        assert f'"{header}"' in tenant_source.lower()


def validate_against_server_sources(payload: dict, root: Path = ROOT) -> None:
    """Verify every declared wire field, trailer key, and machine code exists in server source."""

    sources = {
        name: (root / relative_path).read_text(encoding="utf-8")
        for name, relative_path in SERVER_SOURCES.items()
    }
    _validate_http_and_geoservices_sources(payload, sources)
    _validate_grpc_and_auth_sources(payload, sources)


def validate(payload: dict, root: Path = ROOT) -> None:
    """Validate the complete contract shape, raising on any drift."""

    paths = payload["sdkPaths"]
    failures = payload["failureClasses"]
    cells = {(path["id"], failure["id"]) for path in paths for failure in failures}

    assert payload["manifestId"] == "honua.terminal-error-receipts/v1"
    assert len(paths) == 8
    assert len(failures) == 5
    assert len(cells) == payload["expectedCellCount"] == 40

    _validate_failure_classes(failures)
    _validate_wire_shapes(payload["wireShapes"])

    assert set(payload["receiptFields"]) == EXPECTED_RECEIPT_FIELDS
    assert set(payload["safety"]["sensitiveMetadataKeys"]) == EXPECTED_SENSITIVE_METADATA_KEYS
    assert payload["safety"]["rawBodyInDefaultSerialization"] is False

    validate_against_server_sources(payload, root)


def main() -> int:
    payload = json.loads(FIXTURE.read_text(encoding="utf-8"))
    validate(payload)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
