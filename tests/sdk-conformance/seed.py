#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Seed the cross-SDK conformance dataset into a migrated Honua database.

Commands:
  seed         create the sdk_conformance service and its rows, and write the answer key
  server-edit  change the replica layer on the server, between a client's pull and push
  reset        restore the editable and replica layers and remove registered replicas

The server owns the schema, so it must have started against the database once before this runs.
The answer key is computed in SQL and never through the Honua API.
"""

from __future__ import annotations

import argparse
import hashlib
from itertools import chain
import json
from pathlib import Path
import re
import sys
import time
from typing import Any, Iterator

from assertions import checks_in, resolve_key
from json_schema import is_number, load_json

SUITE_DIR = Path(__file__).resolve().parent
REPOSITORY_ROOT = SUITE_DIR.parents[1]
SCENARIOS_PATH = SUITE_DIR / "scenarios.v1.json"
GP_MATRIX_PATH = SUITE_DIR / "gp_matrix.v1.json"
METADATA_FUNCTION_SOURCE = REPOSITORY_ROOT / "tests/seed/base-schema.sql"
DEFAULT_EXPECTED_PATH = REPOSITORY_ROOT / "artifacts/sdk-conformance/expected.json"

METADATA_FUNCTION = re.compile(
    r"CREATE OR REPLACE FUNCTION honua\.seed_metadata_v2_compat_snapshot\(\).*?\n\$\$;", re.DOTALL)


EMPTY_TEXT_SHA256 = hashlib.sha256(b"").hexdigest()
SERVER_EDITED_STATUS = "server-edited"
SEEDED_GRAPH_ID = "ci-compatibility-seed"
# A server starts an empty database with a graph that holds the geoprocessing service and nothing else.
CONTENT_BEYOND_SERVER_DEFAULTS = (
    '$.keyvalue() ? (@.value.type() == "array").value[*] ? (!(@.metadata.id == "svc-geoprocessing"))')
TEST_DATABASE_NAME = re.compile(r"(^|[_-])test([_-]|$)")


class SeedError(RuntimeError):
    """The database is not one to seed, or does not hold what the scenario list declares."""


def require_test_database(connection) -> None:
    """Refuse a database whose services, layers or metadata someone may want to keep."""
    name = connection.execute("SELECT current_database()").fetchone()[0]
    if not TEST_DATABASE_NAME.search(name):
        raise SeedError(f"the database name {name} does not contain the word test")
    foreign = connection.execute(
        "SELECT environment, revision FROM honua.metadata_v2_current JOIN honua.metadata_v2_snapshots "
        "USING (environment, revision) WHERE document #>> '{metadata,id}' IS DISTINCT FROM %s "
        f"AND jsonb_path_exists(document, '{CONTENT_BEYOND_SERVER_DEFAULTS}')",
        (SEEDED_GRAPH_ID,)).fetchone()
    if foreign is not None:
        raise SeedError(f"no test seed created the {foreign[0]} metadata, which is at revision {foreign[1]}")


def metadata_function_sql() -> str:
    match = METADATA_FUNCTION.search(METADATA_FUNCTION_SOURCE.read_text(encoding="utf-8"))
    if match is None:
        raise SeedError(f"{METADATA_FUNCTION_SOURCE.name} no longer defines the metadata snapshot function")
    return match.group(0)


def in_feature_schema(cursor, sql: str) -> str:
    """The script with the features table where the server put it: older images keep it in the public schema."""
    if cursor.execute("SELECT to_regclass('honua.features')").fetchone()[0] is not None:
        return sql
    return sql.replace("honua.features", "public.features").replace("'honua', 'features'", "'public', 'features'")


def run_script(cursor, relative_path: str) -> None:
    cursor.execute(in_feature_schema(cursor, (SUITE_DIR / relative_path).read_text(encoding="utf-8")))


def seed(connection, scenarios: dict[str, Any]) -> dict[str, Any]:
    """Seed in one transaction that a mismatch with the scenario list rolls back."""
    with connection.transaction(), connection.cursor() as cursor:
        for script in ("seed/catalog.sql", "seed/gp_matrix.sql", "seed/editable.sql", "seed/replica.sql", "seed/bulk.sql"):
            run_script(cursor, script)
        cursor.execute(metadata_function_sql())
        run_script(cursor, "seed/metadata.sql")
        # Loading features fills the change log too. Without statistics on it the first replica query plans for one row.
        cursor.execute(in_feature_schema(cursor, "ANALYZE honua.features, honua.feature_changes"))
        answer_key = compute_answer_key(connection, cursor)
        verify_against_scenarios(answer_key, scenarios)
        return answer_key


def compute_answer_key(connection, cursor) -> dict[str, Any]:
    """Read the answer key, including the geoprocessing matrix and the rows after a server edit, and undo that edit."""
    import psycopg

    with connection.transaction():
        run_script(cursor, "seed/expected.sql")
        cursor.execute("SELECT document FROM answer_key")
        answer_key = cursor.fetchone()[0]
        run_script(cursor, "seed/gp_expected.sql")
        cursor.execute("SELECT document FROM gp_answer_key")
        answer_key["gpMatrix"] = cursor.fetchone()[0]
        cursor.execute(in_feature_schema(
            cursor,
            "CREATE TEMPORARY TABLE seeded_replica_ids AS SELECT objectid FROM honua.features WHERE layer_id = 72007"))
        run_script(cursor, "faults/server_edit.sql")
        run_script(cursor, "seed/expected_after_server_edit.sql")
        answer_key["layers"]["replica"]["afterServerEdit"] = cursor.fetchone()[0]
        raise psycopg.Rollback
    return answer_key


def reset(connection) -> None:
    with connection.transaction(), connection.cursor() as cursor:
        run_script(cursor, "seed/editable.sql")
        run_script(cursor, "seed/replica.sql")
        run_script(cursor, "seed/gp_editable.sql")


def server_edit(connection) -> None:
    with connection.transaction(), connection.cursor() as cursor:
        run_script(cursor, "faults/server_edit.sql")


def expected_keys(scenarios: dict[str, Any]) -> Iterator[tuple[str, str]]:
    for scenario in scenarios["scenarios"]:
        for assertion in chain.from_iterable(part["assertions"] for part in (scenario, *scenario.get("variants", []))):
            for check in checks_in(assertion):
                if "key" in check.get("expected", {}):
                    yield scenario["id"], check["expected"]["key"]


def is_empty(value: Any) -> bool:
    """Whether an expected value would also be met by a run that read or changed nothing."""
    if isinstance(value, list):
        return all(is_empty(item) for item in value)
    return value in ("", {}, EMPTY_TEXT_SHA256) or is_number(value) and value <= 0


def _layer_problems(answer_key: dict[str, Any], scenarios: dict[str, Any]) -> list[str]:
    problems = []
    primary_service = scenarios["service"]
    primary_declared = {
        layer["name"]: layer for layer in scenarios["layers"]
        if layer.get("service", primary_service) == primary_service}
    created = {layer["name"]: layer["id"] for layer in answer_key["service"]["layers"]}
    if created != {name: layer["id"] for name, layer in primary_declared.items()}:
        problems.append(f"created layers {created} differ from the declared layers")
    for name, layer in primary_declared.items():
        actual = answer_key["layers"].get(name, {}).get("count")
        if actual != layer["rowCount"]:
            problems.append(f"{name} has {actual} rows, expected {layer['rowCount']}")

    gp_declared = {
        layer["name"]: layer for layer in scenarios["layers"]
        if layer.get("service", primary_service) != primary_service}
    if gp_declared:
        gp_key = answer_key.get("gpMatrix") or {}
        gp_created = {layer["name"]: layer["id"] for layer in gp_key.get("service", {}).get("layers", [])}
        if gp_created != {name: layer["id"] for name, layer in gp_declared.items()}:
            problems.append(f"created gp layers {gp_created} differ from the declared gp layers")
        gp_layers = gp_key.get("layers", {})
        for name, layer in gp_declared.items():
            actual = gp_layers.get(name, {}).get("count")
            if actual != layer["rowCount"]:
                problems.append(f"{name} has {actual} rows, expected {layer['rowCount']}")
    return problems


def _gp_matrix_problems(answer_key: dict[str, Any], scenarios: dict[str, Any]) -> list[str]:
    if not any("processId" in scenario for scenario in scenarios["scenarios"]):
        return []
    gp_key = answer_key.get("gpMatrix")
    if not isinstance(gp_key, dict):
        return ["the answer key does not hold gpMatrix"]
    import gp_matrix

    matrix = load_json(GP_MATRIX_PATH.read_text(encoding="utf-8"))
    return gp_matrix.validate_answer_key(matrix, gp_key)


def _key_problems(answer_key: dict[str, Any], scenarios: dict[str, Any]) -> list[str]:
    problems = []
    for scenario_id, key in expected_keys(scenarios):
        try:
            resolved = resolve_key(answer_key, key)
        except (KeyError, IndexError, ValueError, TypeError):
            resolved = None
        if resolved is None:
            problems.append(f"{scenario_id} refers to {key}, which the answer key does not hold")
        elif is_empty(resolved):
            problems.append(f"{scenario_id} refers to {key}, which is empty")
    return problems


def _server_edit_problems(answer_key: dict[str, Any]) -> list[str]:
    after_edit = answer_key["layers"].get("replica", {}).get("afterServerEdit", {})
    problems = [f"the server edit left {name} empty" for name in ("addedIds", "updatedIds", "deletedIds")
                if not after_edit.get(name)]
    if after_edit.get("updatedStatus") != SERVER_EDITED_STATUS:
        problems.append(f"the server edit left the status {after_edit.get('updatedStatus')}, expected {SERVER_EDITED_STATUS}")
    return problems


def verify_against_scenarios(answer_key: dict[str, Any], scenarios: dict[str, Any]) -> None:
    problems = (
        _layer_problems(answer_key, scenarios)
        + _key_problems(answer_key, scenarios)
        + _server_edit_problems(answer_key)
        + _gp_matrix_problems(answer_key, scenarios))
    if problems:
        raise SeedError("; ".join(problems))


def render(answer_key: dict[str, Any]) -> str:
    return json.dumps(answer_key, indent=2, sort_keys=True, ensure_ascii=False) + "\n"


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("command", choices=("seed", "server-edit", "reset"))
    parser.add_argument("--dsn", required=True, help="libpq connection string for the migrated database")
    parser.add_argument("--expected-out", type=Path, default=DEFAULT_EXPECTED_PATH, help="where seed writes the answer key")
    parser.add_argument("--allow-any-database", action="store_true",
                        help="skip the check that the database holds test data only")
    args = parser.parse_args()

    import psycopg

    started = time.monotonic()
    try:
        with psycopg.connect(args.dsn, autocommit=True) as connection:
            if not args.allow_any_database:
                require_test_database(connection)
            if args.command == "seed":
                answer_key = seed(connection, load_json(SCENARIOS_PATH.read_text(encoding="utf-8")))
                args.expected_out.parent.mkdir(parents=True, exist_ok=True)
                args.expected_out.write_text(render(answer_key), encoding="utf-8")
            elif args.command == "server-edit":
                server_edit(connection)
            else:
                reset(connection)
    except SeedError as error:
        print(f"{args.command} refused: {error}", file=sys.stderr)
        return 1
    print(f"{args.command} finished in {time.monotonic() - started:.1f} s")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
