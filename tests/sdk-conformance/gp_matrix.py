#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Validator and seed runner for the layer-aware geoprocessing conformance matrix.

Commands:
  validate  verify gp_matrix.v1.json against its schema, defect classes, and BuiltInProcessCatalog.cs
  seed      seed sdk_conformance_gp into a test database and write its reproducible SQL answer key
"""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
from pathlib import Path
from typing import Any

import seed
from assertions import resolve_key
from json_schema import load_json, schema_errors

SUITE_DIR = Path(__file__).resolve().parent
REPOSITORY_ROOT = SUITE_DIR.parents[1]
MATRIX_PATH = SUITE_DIR / "gp_matrix.v1.json"
SCHEMA_PATH = SUITE_DIR / "gp_matrix.schema.json"
DEFAULT_EXPECTED_PATH = REPOSITORY_ROOT / "artifacts/sdk-conformance/gp_expected.json"
PROCESS_CATALOG_PATH = REPOSITORY_ROOT / "src/Honua.Geoprocessing/Core/Features/Geoprocessing/BuiltInProcessCatalog.cs"
CAPABILITY_CATALOG_PATH = (
    REPOSITORY_ROOT / "src/Honua.Geoprocessing/Core/Features/Geoprocessing/ProcessExecutionCapabilityCatalog.cs"
)
EMPTY_TEXT_SHA256 = hashlib.sha256(b"").hexdigest()


class MatrixError(RuntimeError):
    """The geoprocessing conformance matrix or its answer key failed validation."""


def _extract_string_array(text: str, name: str) -> set[str]:
    match = re.search(rf"string\[\]\s+{re.escape(name)}\s*=\s*\[(.*?)\];", text, re.DOTALL)
    return set(re.findall(r'"([^"]+)"', match.group(1))) if match else set()


def _extract_id_set(text: str, name: str) -> set[str]:
    match = re.search(rf"{re.escape(name)}\s*=\s*IdSet\((.*?)\);", text, re.DOTALL)
    if not match:
        return set()
    body = match.group(1)
    ids = set(re.findall(r'"([^"]+)"', body))
    for spread in re.findall(r"\.\.\s*(\w+)", body):
        ids.update(_extract_string_array(text, spread))
    return ids


def extract_execution_kinds(capability_path: Path) -> dict[str, str]:
    """Map every categorized process ID in the capability catalog to its execution kind."""
    capability = capability_path.read_text(encoding="utf-8")
    kinds: dict[str, str] = {}
    for pid in _extract_id_set(capability, "WorkflowOnlyProcessIds"):
        kinds[pid] = "workflow"
    for pid in _extract_id_set(capability, "ProtocolOnlyProcessIds"):
        kinds[pid] = "protocol"
    for pid in _extract_id_set(capability, "JobProcessIds"):
        kinds[pid] = "job"
    return kinds


def _extract_process_catalog_sections(catalog: str) -> tuple[str, str]:
    start = re.search(r"ProcessDefinition\[\]\s+BuildDefinitions\(\)\s*=>\s*\[", catalog)
    if not start:
        return catalog, ""
    end = re.search(r"\n    \];\s*\n", catalog[start.end():])
    if not end:
        return catalog[start.end():], ""
    body_end = start.end() + end.start()
    return catalog[start.end():body_end], catalog[start.end() + end.end():]


def _extract_layer_id_parameter_arrays(helpers_text: str) -> set[str]:
    return {
        match.group(1)
        for match in re.finditer(r"ProcessParameterSpec\[\]\s+(\w+)\s*=\s*\[(.*?)\n    \];", helpers_text, re.DOTALL)
        if "ProcessParameterValueType.LayerId" in match.group(2)
    }


def extract_layer_aware_processes(catalog_path: Path, capability_path: Path) -> dict[str, str]:
    """Return every LayerId-typed ProcessDefinition mapped to its execution kind."""
    catalog = catalog_path.read_text(encoding="utf-8")
    body, helpers_text = _extract_process_catalog_sections(catalog)
    layer_helpers = _extract_layer_id_parameter_arrays(helpers_text)
    execution_kinds = extract_execution_kinds(capability_path)
    found: dict[str, str] = {}
    for block in re.split(r"(?=new\s+ProcessDefinition\b)", body)[1:]:
        match = re.search(r'ProcessId\s*=\s*"([^"]+)"', block)
        if not match:
            continue
        has_layer_param = "ProcessParameterValueType.LayerId" in block or any(
            re.search(rf"\.\.\s*{re.escape(helper)}\b", block) for helper in layer_helpers
        )
        if not has_layer_param:
            continue
        pid = match.group(1)
        found[pid] = execution_kinds.get(pid, "other")
    return found


def _layer_problems(matrix: dict[str, Any]) -> list[str]:
    problems = []
    for layer in matrix["layers"]:
        if layer["order"] == layer["id"]:
            problems.append(f"layer {layer['name']} order {layer['order']} must differ from stored id {layer['id']}")
    return problems


def _sdk_problems(matrix: dict[str, Any]) -> list[str]:
    problems = []
    for sdk_name, entry in matrix["sdks"].items():
        if not entry["required"] and not entry.get("reason"):
            problems.append(f"sdk {sdk_name} is optional without a reason")
    return problems


def _tool_coverage_problems(matrix: dict[str, Any], catalog_processes: dict[str, str]) -> list[str]:
    included = {tool["processId"]: tool for tool in matrix["tools"]}
    excluded = {item["processId"] for item in matrix["excluded"]}
    problems = [f"process {pid} is both included and excluded" for pid in sorted(included.keys() & excluded)]
    accounted = included.keys() | excluded
    problems += [f"missing layer-aware process row: {pid}" for pid in sorted(catalog_processes.keys() - accounted)]
    problems += [f"unknown process row not in catalog: {pid}" for pid in sorted(accounted - catalog_processes.keys())]
    for pid, tool in sorted(included.items()):
        expected_kind = catalog_processes.get(pid)
        if expected_kind is not None and tool["executionKind"] != expected_kind:
            problems.append(f"process {pid} declares executionKind {tool['executionKind']}, expected {expected_kind}")
    return problems


def _defect_problems(matrix: dict[str, Any]) -> list[str]:
    required = set(matrix["requiredDefectClasses"])
    covered: set[str] = set()
    layer_names = {layer["name"] for layer in matrix["layers"]}
    problems = []
    for tool in matrix["tools"]:
        covered.update(tool["defectClasses"])
        if not any(case["emptyResult"] for case in tool["cases"]):
            problems.append(f"tool {tool['processId']} has no empty-result case")
        if not any(not case["emptyResult"] for case in tool["cases"]):
            problems.append(f"tool {tool['processId']} has no non-empty case")
        for case in tool["cases"]:
            if case["layer"] not in layer_names:
                problems.append(f"{tool['processId']}/{case['name']} names undeclared layer {case['layer']}")
            if "joinLayer" in case and case["joinLayer"] not in layer_names:
                problems.append(f"{tool['processId']}/{case['name']} names undeclared joinLayer {case['joinLayer']}")
    problems += [f"uncovered defect class: {name}" for name in sorted(required - covered)]
    return problems


def validate_matrix(matrix: dict[str, Any], schema: dict[str, Any], catalog_processes: dict[str, str]) -> list[str]:
    """Return every validation problem found in the geoprocessing conformance matrix."""
    errors = list(schema_errors(matrix, schema))
    if errors:
        return errors
    return (
        _layer_problems(matrix)
        + _sdk_problems(matrix)
        + _tool_coverage_problems(matrix, catalog_processes)
        + _defect_problems(matrix)
    )


def validate_answer_key(matrix: dict[str, Any], answer_key: dict[str, Any]) -> list[str]:
    """Verify every tool case key resolves and matches empty vs non-empty expectations."""
    problems = []
    for tool in matrix["tools"]:
        for case in tool["cases"]:
            try:
                resolved = resolve_key(answer_key, case["expectedKey"])
            except (KeyError, IndexError, ValueError, TypeError):
                problems.append(f"{tool['processId']}/{case['name']} missing answer key {case['expectedKey']}")
                continue
            if case["emptyResult"]:
                if resolved.get("count") != 0 or resolved.get("idsSha256") != EMPTY_TEXT_SHA256:
                    problems.append(f"{tool['processId']}/{case['name']} empty case must have count=0 and empty hash")
            elif resolved.get("count", 0) <= 0:
                problems.append(f"{tool['processId']}/{case['name']} non-empty case has count={resolved.get('count')}")
    return problems


def seed_gp_matrix(connection) -> dict[str, Any]:
    """Seed sdk_conformance_gp in one transaction and return its SQL answer key."""
    with connection.transaction(), connection.cursor() as cursor:
        seed.run_script(cursor, "seed/gp_matrix.sql")
        cursor.execute(seed.metadata_function_sql())
        seed.run_script(cursor, "seed/gp_matrix_metadata.sql")
        seed.run_script(cursor, "seed/gp_expected.sql")
        cursor.execute("SELECT document FROM gp_answer_key")
        answer_key = cursor.fetchone()[0]
    matrix = load_json(MATRIX_PATH.read_text(encoding="utf-8"))
    problems = validate_answer_key(matrix, answer_key)
    if problems:
        raise MatrixError("; ".join(problems))
    return answer_key


def _run_validate() -> int:
    matrix = load_json(MATRIX_PATH.read_text(encoding="utf-8"))
    schema = load_json(SCHEMA_PATH.read_text(encoding="utf-8"))
    catalog = extract_layer_aware_processes(PROCESS_CATALOG_PATH, CAPABILITY_CATALOG_PATH)
    problems = validate_matrix(matrix, schema, catalog)
    if problems:
        for problem in problems:
            print(problem, file=sys.stderr)
        return 1
    print(f"gp_matrix valid: {len(matrix['tools'])} tools, {len(matrix['excluded'])} excluded, {len(matrix['layers'])} layers")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)
    sub.add_parser("validate")
    seed_parser = sub.add_parser("seed")
    seed_parser.add_argument("--dsn", required=True)
    seed_parser.add_argument("--expected-out", type=Path, default=DEFAULT_EXPECTED_PATH)
    seed_parser.add_argument("--allow-any-database", action="store_true")
    args = parser.parse_args()

    if args.command == "validate":
        return _run_validate()

    import psycopg

    with psycopg.connect(args.dsn, autocommit=True) as connection:
        if not args.allow_any_database:
            seed.require_test_database(connection)
        answer_key = seed_gp_matrix(connection)
    args.expected_out.parent.mkdir(parents=True, exist_ok=True)
    args.expected_out.write_text(json.dumps(answer_key, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
