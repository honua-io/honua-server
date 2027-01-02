#!/usr/bin/env python3
"""Fail closed when the shared SDK terminal-error fixture loses its 40-cell contract."""

from __future__ import annotations

import json
from pathlib import Path
import re


ROOT = Path(__file__).resolve().parents[2]
FIXTURE = ROOT / "docs" / "gis" / "data" / "terminal-error-receipts.v1.json"

HTTP_OK = 200
HTTP_UNAUTHORIZED = 401
HTTP_FORBIDDEN = 403
EXPECTED_SDK_PATH_COUNT = 8
EXPECTED_FAILURE_CLASS_COUNT = 5
EXPECTED_CELL_COUNT = EXPECTED_SDK_PATH_COUNT * EXPECTED_FAILURE_CLASS_COUNT

SERVER_SOURCES = {
    "problem_details": Path("src/Honua.Hosting/Features/Models/ProblemDetailsResponse.cs"),
    "error_formatter": Path("src/Honua.Hosting/Features/Models/StandardErrorResponseFormatter.cs"),
    "error_helpers": Path("src/Honua.Hosting/Features/Models/StandardErrorHelpers.cs"),
    "validation_error": Path("src/Honua.Core/Core/Features/Validation/Contracts/FieldValidationError.cs"),
    "geoservices_error": Path("src/Honua.Hosting/Features/Models/ApiErrorResponse.cs"),
    "backpressure_metadata": Path("src/Honua.Core/Core/Features/Infrastructure/Backpressure/BackpressureMetadata.cs"),
    "grpc_interceptor": Path("src/Honua.Server/Features/Protocols/Grpc/GrpcExceptionInterceptor.cs"),
    "grpc_feature_service": Path("src/Honua.Server/Features/Protocols/Grpc/HonuaFeatureService.cs"),
    "correlation_middleware": Path("src/Honua.Server/Features/Infrastructure/Middleware/CorrelationIdMiddleware.cs"),
    "tenant_denial": Path("src/Honua.Hosting/Features/MultiTenancy/TenantDenialResponseWriter.cs"),
}

EXPECTED_FAILURE_IDS = {"authz-denied", "not-found", "validation", "conflict", "backpressure"}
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
EXPECTED_SENSITIVE_METADATA_KEYS = {"authorization", "cookie", "set-cookie", "x-api-key"}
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
EXPECTED_HTTP_TENANT_DENIAL_CODES = {
    str(HTTP_FORBIDDEN): "permission_denied",
    str(HTTP_UNAUTHORIZED): "authentication_required",
}
EXPECTED_VALIDATION_ERROR_FIELDS = {"code", "severity", "path", "fieldId", "message"}
EXPECTED_GEOSERVICES_BODY_FIELDS = {"code", "message", "details", "retryable", "retryAfterSeconds"}
EXPECTED_GRPC_CORRELATION_KEYS = {"x-correlation-id", "honua-correlation-id", "correlation-id"}
EXPECTED_GRPC_CONFLICT_CODES = {"edit_conflict", "commit_outcome_unknown"}
_BACKPRESSURE_TRAILER_SPEC = {
    "required": {"honua-error-code", "honua-retryable", "honua-correlation-id"},
    "optional": {"retry-after"},
}
_EMPTY_TRAILER_SPEC: dict[str, set[str]] = {"required": set(), "optional": set()}
EXPECTED_GRPC_INTERCEPTOR_TRAILERS_BY_STATUS = {
    "PERMISSION_DENIED": _EMPTY_TRAILER_SPEC,
    "UNAUTHENTICATED": _EMPTY_TRAILER_SPEC,
    "NOT_FOUND": _EMPTY_TRAILER_SPEC,
    "INVALID_ARGUMENT": _EMPTY_TRAILER_SPEC,
    "ABORTED": {"required": {"honua-error-code"}, "optional": set()},
    "RESOURCE_EXHAUSTED": _BACKPRESSURE_TRAILER_SPEC,
    "UNAVAILABLE": _BACKPRESSURE_TRAILER_SPEC,
}
EXPECTED_GRPC_TENANT_DENIAL_HEADERS = {"x-correlation-id", "honua-error-code", "correlation-id"}
EXPECTED_GRPC_TENANT_DENIAL_CODES = {
    "PERMISSION_DENIED": "permission_denied",
    "UNAUTHENTICATED": "authentication_required",
}
DEFAULT_NULL_CODE_HELPERS = {
    "CreateBadRequest",
    "CreateUnauthorized",
    "CreateForbidden",
    "CreateNotFound",
    "CreateConflict",
}

_PROBLEM_DETAILS_RECORD_RE = re.compile(r"record ProblemDetailsResponse\s*\{(.*?)\n\}", re.DOTALL)
_CSHARP_PROPERTY_RE = re.compile(r"public\s+(?:required\s+)?\S+\s+(\w+)\s*\{\s*get;\s*init;\s*\}")
_GEOSERVICES_ERROR_CLASS_RE = re.compile(r"class GeoServicesError\s*\{(.*?)\n\}", re.DOTALL)
_JSON_PROPERTY_RE = re.compile(r'\[JsonPropertyName\("([^"]+)"\)\]')
_STRING_CONST_RE = re.compile(r'const\s+string\s+(\w+)\s*=\s*"([^"]+)"')
_BACKPRESSURE_BUILD_RE = re.compile(r"BuildBackpressureTrailers\([^)]*\)\s*\{(.*?)\n    \}", re.DOTALL)
_MAP_CORE_EXCEPTION_RE = re.compile(r"MapCoreException\([^)]*\)\s*\{(.*?)\n    \}", re.DOTALL)
_METADATA_INIT_RE = re.compile(r"new Metadata\s*\{(.*?)\};", re.DOTALL)
_RETRY_AFTER_IF_RE = re.compile(r"if\s*\(retryAfterSeconds\.HasValue\)\s*\{(.*?)\}", re.DOTALL)
_BACKPRESSURE_KEY_REF_RE = re.compile(r"BackpressureMetadata\.(\w+Key)")
_ABORTED_BRANCH_RE = re.compile(r"if\s*\(grpcStatusCode == StatusCode\.Aborted\)\s*\{(.*?)\n        \}", re.DOTALL)
_TENANT_MACHINE_CODE_RE = re.compile(r"GetMachineCode\(TenantDenialKind denial\)\s*=>\s*denial switch\s*\{(.*?)\};", re.DOTALL)
_TENANT_CODE_ARM_RE = re.compile(r'TenantDenialKind\.(\w+)\s*=>\s*"([^"]+)"')
_WRITE_GRPC_RE = re.compile(r"WriteGrpc\([^)]*\)\s*\{(.*?)\n    \}", re.DOTALL)
_RESPONSE_HEADER_RE = re.compile(r'context\.Response\.Headers\["([^"]+)"\]')
_FORMAT_PROBLEM_RE = re.compile(r"FormatProblem\([^)]*\)\s*\{(.*?)\n    \}", re.DOTALL)
_STANDARD_HELPER_RE = re.compile(
    r"internal static IResult (Create(?:BadRequest|Unauthorized|Forbidden|NotFound|Conflict))\([^)]*\)\s*\{(.*?)\n    \}",
    re.DOTALL,
)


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


def _extract_tenant_denial_codes(source: str) -> dict[str, str]:
    match = _TENANT_MACHINE_CODE_RE.search(source)
    assert match is not None, "TenantDenialResponseWriter.GetMachineCode not found"
    return dict(_TENANT_CODE_ARM_RE.findall(match.group(1)))


def _extract_backpressure_trailers(
    interceptor_source: str,
    backpressure_constants: dict[str, str],
) -> dict[str, set[str]]:
    backpressure_match = _BACKPRESSURE_BUILD_RE.search(interceptor_source)
    assert backpressure_match is not None, "BuildBackpressureTrailers not found"
    body = backpressure_match.group(1)

    init_match = _METADATA_INIT_RE.search(body)
    assert init_match is not None, "Backpressure Metadata initializer not found"
    required = {
        backpressure_constants[symbol]
        for symbol in _BACKPRESSURE_KEY_REF_RE.findall(init_match.group(1))
    }

    retry_match = _RETRY_AFTER_IF_RE.search(body)
    assert retry_match is not None, "Conditional retryAfterSeconds trailer block not found"
    optional = {
        backpressure_constants[symbol]
        for symbol in _BACKPRESSURE_KEY_REF_RE.findall(retry_match.group(1))
    }
    return {"required": required, "optional": optional}


def _extract_interceptor_trailers(
    interceptor_source: str,
    backpressure_constants: dict[str, str],
) -> dict[str, dict[str, set[str]]]:
    assert re.search(
        r"catch\s*\(RpcException\)\s*\{\s*throw;\s*\}", interceptor_source
    ), "GrpcExceptionInterceptor must pass through direct RpcException"

    map_match = _MAP_CORE_EXCEPTION_RE.search(interceptor_source)
    assert map_match is not None, "MapCoreException not found"
    map_body = map_match.group(1)
    assert "StatusCode.ResourceExhausted or StatusCode.Unavailable" in map_body
    assert "BuildBackpressureTrailers(" in map_body
    assert "return new RpcException(new Status(grpcStatusCode, mapping.Detail));" in map_body

    aborted_match = _ABORTED_BRANCH_RE.search(map_body)
    assert aborted_match is not None, "StatusCode.Aborted trailer branch not found"
    aborted_required = {
        backpressure_constants[symbol]
        for symbol in _BACKPRESSURE_KEY_REF_RE.findall(aborted_match.group(1))
    }
    backpressure_spec = _extract_backpressure_trailers(interceptor_source, backpressure_constants)
    return {
        "PERMISSION_DENIED": _EMPTY_TRAILER_SPEC,
        "UNAUTHENTICATED": _EMPTY_TRAILER_SPEC,
        "NOT_FOUND": _EMPTY_TRAILER_SPEC,
        "INVALID_ARGUMENT": _EMPTY_TRAILER_SPEC,
        "ABORTED": {"required": aborted_required, "optional": set()},
        "RESOURCE_EXHAUSTED": backpressure_spec,
        "UNAVAILABLE": backpressure_spec,
    }


def _validate_failure_classes(failures: list[dict]) -> dict[str, dict]:
    by_id = {failure["id"]: failure for failure in failures}
    assert set(by_id) == EXPECTED_FAILURE_IDS

    authz = by_id["authz-denied"]
    assert authz["httpStatus"] == HTTP_FORBIDDEN
    assert authz["code"] is None
    assert authz["authenticationRequired"]["httpStatus"] == HTTP_UNAUTHORIZED
    assert authz["authenticationRequired"]["code"] is None

    assert by_id["not-found"]["code"] is None
    assert by_id["validation"]["code"] is None
    validation_errors = by_id["validation"]["errors"]
    assert len(validation_errors) >= 1
    for entry in validation_errors:
        assert set(entry.keys()) == EXPECTED_VALIDATION_ERROR_FIELDS

    assert by_id["conflict"]["code"] is None
    assert "grpcCode" not in by_id["conflict"]
    assert set(by_id["conflict"]["grpcCodes"]) == EXPECTED_GRPC_CONFLICT_CODES
    assert by_id["backpressure"]["code"] == "rate_limit_exceeded"
    return by_id


def _validate_grpc_wire_shape(grpc: dict) -> None:
    assert set(grpc["correlationKeys"]) == EXPECTED_GRPC_CORRELATION_KEYS
    assert grpc["machineCodeKey"] == "honua-error-code"
    assert "kindKey" not in grpc
    assert grpc["retryableKey"] == "honua-retryable"
    assert grpc["retryKey"] == "retry-after"
    assert "structuredErrorsKey" not in grpc
    assert grpc["retainInitialMetadata"] is True
    assert grpc["retainTrailingMetadata"] is True
    assert grpc["directRpcExceptionsMayOmitOrVaryTrailers"] is True
    assert "trailersByStatus" not in grpc

    trailers = grpc["interceptorTrailersByStatus"]
    assert set(trailers.keys()) == set(EXPECTED_GRPC_INTERCEPTOR_TRAILERS_BY_STATUS.keys())
    for status_name, expected_spec in EXPECTED_GRPC_INTERCEPTOR_TRAILERS_BY_STATUS.items():
        actual_spec = trailers[status_name]
        assert set(actual_spec.keys()) == {"required", "optional"}
        assert set(actual_spec["required"]) == expected_spec["required"]
        assert set(actual_spec["optional"]) == expected_spec["optional"]

    assert set(grpc["tenantDenialHeaders"]) == EXPECTED_GRPC_TENANT_DENIAL_HEADERS
    assert grpc["tenantDenialCodes"] == EXPECTED_GRPC_TENANT_DENIAL_CODES


def _validate_wire_shapes(wire_shapes: dict) -> None:
    http = wire_shapes["http"]
    assert http["machineCodeOptionalByDefault"] is True
    assert http["tenantDenialCodes"] == EXPECTED_HTTP_TENANT_DENIAL_CODES
    assert set(http["bodyFields"]) == EXPECTED_HTTP_BODY_FIELDS

    geoservices = wire_shapes["geoservices-http-200"]
    assert geoservices["transportStatus"] == HTTP_OK
    assert set(geoservices["bodyFields"]) == EXPECTED_GEOSERVICES_BODY_FIELDS
    _validate_grpc_wire_shape(wire_shapes["grpc"])


def _validate_http_and_geoservices_sources(payload: dict, sources: dict[str, str]) -> None:
    by_id = {failure["id"]: failure for failure in payload["failureClasses"]}
    wire_shapes = payload["wireShapes"]

    problem_fields = _extract_problem_details_fields(sources["problem_details"])
    assert set(wire_shapes["http"]["bodyFields"]).issubset(problem_fields)

    format_match = _FORMAT_PROBLEM_RE.search(sources["error_formatter"])
    assert format_match is not None, "StandardErrorResponseFormatter.FormatProblem not found"
    assert "string.IsNullOrWhiteSpace(options.MachineCode)" in format_match.group(1)

    helper_bodies = dict(_STANDARD_HELPER_RE.findall(sources["error_helpers"]))
    assert set(helper_bodies) == DEFAULT_NULL_CODE_HELPERS
    for body in helper_bodies.values():
        assert "MachineCode" not in body

    validation_fields = set(_JSON_PROPERTY_RE.findall(sources["validation_error"]))
    for entry in by_id["validation"]["errors"]:
        assert set(entry.keys()) == validation_fields

    geoservices_fields = _extract_geoservices_error_fields(sources["geoservices_error"])
    assert set(wire_shapes["geoservices-http-200"]["bodyFields"]) == geoservices_fields


def _validate_grpc_sources(payload: dict, sources: dict[str, str]) -> None:
    by_id = {failure["id"]: failure for failure in payload["failureClasses"]}
    wire_shapes = payload["wireShapes"]
    grpc = wire_shapes["grpc"]

    backpressure_constants = _extract_constants(sources["backpressure_metadata"])
    assert grpc["machineCodeKey"] == backpressure_constants["ErrorCodeKey"]
    assert grpc["retryableKey"] == backpressure_constants["RetryableKey"]
    assert grpc["retryKey"] == backpressure_constants["RetryAfterKey"]
    assert backpressure_constants["CorrelationIdKey"] in grpc["correlationKeys"]
    assert by_id["backpressure"]["code"] == backpressure_constants["RateLimitExceededCode"]

    source_trailers = _extract_interceptor_trailers(
        sources["grpc_interceptor"], backpressure_constants
    )
    for status_name, expected_spec in source_trailers.items():
        actual_spec = grpc["interceptorTrailersByStatus"][status_name]
        assert set(actual_spec["required"]) == expected_spec["required"]
        assert set(actual_spec["optional"]) == expected_spec["optional"]

    grpc_constants = _extract_constants(sources["grpc_interceptor"])
    feature_source = sources["grpc_feature_service"]
    feature_constants = _extract_constants(feature_source)
    assert "StatusCode.Aborted" in feature_source
    assert "{ BackpressureMetadata.ErrorCodeKey, CommitOutcomeUnknownErrorCode }" in feature_source
    assert set(by_id["conflict"]["grpcCodes"]) == {
        grpc_constants["EditConflictErrorCode"],
        feature_constants["CommitOutcomeUnknownErrorCode"],
    }

    correlation_constants = _extract_constants(sources["correlation_middleware"])
    assert wire_shapes["http"]["correlationHeader"] == correlation_constants["CorrelationIdHeader"]
    assert correlation_constants["CorrelationIdHeader"].lower() in grpc["correlationKeys"]


def _validate_tenant_denial_sources(payload: dict, sources: dict[str, str]) -> None:
    wire_shapes = payload["wireShapes"]
    grpc = wire_shapes["grpc"]
    tenant_source = sources["tenant_denial"]

    tenant_codes = _extract_tenant_denial_codes(tenant_source)
    assert wire_shapes["http"]["tenantDenialCodes"] == {
        str(HTTP_FORBIDDEN): tenant_codes["PermissionDenied"],
        str(HTTP_UNAUTHORIZED): tenant_codes["AuthenticationRequired"],
    }
    assert grpc["tenantDenialCodes"] == {
        "PERMISSION_DENIED": tenant_codes["PermissionDenied"],
        "UNAUTHENTICATED": tenant_codes["AuthenticationRequired"],
    }

    tenant_constants = _extract_constants(tenant_source)
    write_grpc_match = _WRITE_GRPC_RE.search(tenant_source)
    assert write_grpc_match is not None, "TenantDenialResponseWriter.WriteGrpc not found"
    emitted_grpc_headers = {
        tenant_constants["CorrelationHeaderName"].lower(),
        *(
            header.lower()
            for header in _RESPONSE_HEADER_RE.findall(write_grpc_match.group(1))
            if not header.lower().startswith("grpc-")
        ),
    }
    assert set(grpc["tenantDenialHeaders"]) == emitted_grpc_headers


def validate_against_server_sources(payload: dict, root: Path = ROOT) -> None:
    """Verify declared fields, interceptor trailers, default-code rules, and codes in server source."""

    sources = {
        name: (root / relative_path).read_text(encoding="utf-8")
        for name, relative_path in SERVER_SOURCES.items()
    }
    _validate_http_and_geoservices_sources(payload, sources)
    _validate_grpc_sources(payload, sources)
    _validate_tenant_denial_sources(payload, sources)


def validate(payload: dict, root: Path = ROOT) -> None:
    """Validate the complete contract shape, raising on any drift."""

    paths = payload["sdkPaths"]
    failures = payload["failureClasses"]
    cells = {(path["id"], failure["id"]) for path in paths for failure in failures}

    assert payload["manifestId"] == "honua.terminal-error-receipts/v1"
    assert len(paths) == EXPECTED_SDK_PATH_COUNT
    assert len(failures) == EXPECTED_FAILURE_CLASS_COUNT
    assert len(cells) == payload["expectedCellCount"] == EXPECTED_CELL_COUNT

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
