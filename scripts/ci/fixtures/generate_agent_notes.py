#!/usr/bin/env python3
"""Generate and drift-check catalog-derived Honua agent notes (v1)."""

from __future__ import annotations

import argparse
import copy
import hashlib
import json
import re
import sys
import unittest
from pathlib import Path
from typing import Any

ROOT = Path(__file__).resolve().parents[3]
DEFAULT_SCHEMA_PATH = ROOT / "docs/developer/api-specs/agent-note.v1.schema.json"
DEFAULT_MATRIX_PATH = ROOT / "docs/gis/data/capability-matrix.v1.json"
DEFAULT_PUBLISHED_JSON = ROOT / "docs/reference/agent-notes/operations.v1.json"
DEFAULT_PUBLISHED_MD = ROOT / "docs/reference/agent-notes/operations.md"

NOTE_SCHEMA_CONST = "honua.agent-note/v1"
NOTE_SCHEMA_ID = "https://honua.io/spec/agent-note/v1.schema.json"
SHA256_RE = re.compile(r"^sha256:[0-9a-f]{64}$")
ID_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._:/-]{0,199}$")
PATH_RE = re.compile(r"^/[^\s?#]*$")
MCP_URI_RE = re.compile(r"^honua://[A-Za-z0-9._/-]+$")
FORBIDDEN_KEYS = {"authorization", "cookie", "x-api-key", "api_key", "token", "access_token", "secret"}
REQUIRED_TOP_KEYS = {"schema", "kind", "id", "title", "source_catalog", "declared_capabilities", "stable_urls", "query_patterns", "caveats"}
OPTIONAL_TOP_KEYS = {"layer_details", "operation_details"}
OPERATION_TITLE_OVERRIDES = {
    "identity.portal-sharing": "Portal Sharing Read Surface",
    "identity.portal-token": "Portal Token Issuance",
}


def sha256_file(path: Path) -> str:
    return f"sha256:{hashlib.sha256(path.read_bytes()).hexdigest()}"


def _is_int(value: Any) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def _reject_forbidden_keys(value: Any, path: str = "$") -> None:
    if isinstance(value, dict):
        for key, item in value.items():
            if key.lower() in FORBIDDEN_KEYS:
                raise ValueError(f"forbidden secret field {key!r} at {path}")
            _reject_forbidden_keys(item, f"{path}.{key}")
    elif isinstance(value, list):
        for idx, item in enumerate(value):
            _reject_forbidden_keys(item, f"{path}[{idx}]")


def validate_schema_file(schema_path: Path = DEFAULT_SCHEMA_PATH) -> dict[str, Any]:
    schema = json.loads(schema_path.read_text(encoding="utf-8"))
    if schema.get("$schema") != "https://json-schema.org/draft/2020-12/schema":
        raise ValueError("schema must declare JSON Schema draft 2020-12")
    if schema.get("$id") != NOTE_SCHEMA_ID:
        raise ValueError(f"schema $id must equal {NOTE_SCHEMA_ID}")
    if schema.get("additionalProperties") is not False:
        raise ValueError("root schema must set additionalProperties=false")
    if set(schema.get("required", [])) != REQUIRED_TOP_KEYS:
        raise ValueError("schema required keys drift from validator contract")
    try:
        import jsonschema  # type: ignore

        jsonschema.Draft202012Validator.check_schema(schema)
    except ImportError:
        pass
    return schema


def load_capability_matrix(matrix_path: Path = DEFAULT_MATRIX_PATH) -> tuple[dict[str, Any], str]:
    raw = matrix_path.read_bytes()
    digest = f"sha256:{hashlib.sha256(raw).hexdigest()}"
    data = json.loads(raw.decode("utf-8"))
    if not isinstance(data, dict) or not isinstance(data.get("capabilities"), list):
        raise ValueError(f"{matrix_path} missing capabilities array")
    return data, digest


def _derive_declared_capabilities(entry: dict[str, Any]) -> list[str]:
    declared = [entry["key"]]
    for interop in entry.get("interop") or []:
        proto = interop.get("protocol")
        if isinstance(proto, str) and proto:
            declared.append(f"protocol:{proto}")
    for cite in entry.get("cite") or []:
        suite = cite.get("suite")
        if isinstance(suite, str) and suite:
            declared.append(f"cite:{suite}")
    return sorted(set(declared))


def _derive_operation_caveats(entry: dict[str, Any]) -> list[str]:
    caveats: list[str] = []
    maturity = entry.get("maturity") or {}
    experimental = int(maturity.get("experimental") or 0)
    if experimental > 0:
        caveats.append(f"{experimental} experimental catalog entry/entries; check runtime capability discovery.")
    status = entry.get("status")
    if isinstance(status, str) and status:
        caveats.append(f"Capability status: {status}.")
    no_surface = entry.get("noSurface")
    if no_surface:
        caveats.append("No direct external surface declared in capability matrix.")
    return caveats


def _build_operation_note(entry: dict[str, Any], catalog: dict[str, str]) -> dict[str, Any]:
    key = entry["key"]
    maturity = entry.get("maturity") or {}
    safe_id = key.replace(".", "/")
    return {
        "schema": NOTE_SCHEMA_CONST,
        "kind": "operation",
        "id": key,
        "title": OPERATION_TITLE_OVERRIDES.get(key) or entry.get("displayName") or key,
        "source_catalog": catalog,
        "declared_capabilities": _derive_declared_capabilities(entry),
        "stable_urls": {"metadata": f"/api/v1/capabilities/{safe_id}/agents", "mcp_resource": f"honua://operations/{safe_id}/agents"},
        "query_patterns": [{"protocol": "mcp", "description": "Inspect live availability before calling the operation.", "command": "honua_list_capabilities"}],
        "caveats": _derive_operation_caveats(entry),
        "operation_details": {
            "capability_key": key, "category": entry.get("category") or "General",
            "edition": entry.get("edition") or "Community", "status": entry.get("status"),
            "maturity_implemented": int(maturity.get("implemented") or 0),
            "maturity_experimental": int(maturity.get("experimental") or 0),
            "entry_count": int(entry.get("entryCount") or 0),
        },
    }


def generate_operation_notes(matrix_path: Path = DEFAULT_MATRIX_PATH) -> list[dict[str, Any]]:
    matrix, digest = load_capability_matrix(matrix_path)
    try:
        rel_catalog = matrix_path.resolve().relative_to(ROOT.resolve()).as_posix()
    except ValueError:
        rel_catalog = matrix_path.name
    catalog = {"path": rel_catalog, "sha256": digest}
    return [_build_operation_note(entry, catalog) for entry in sorted(matrix["capabilities"], key=lambda item: item["key"])]


def _check_str(value: Any, bounds: tuple[int, int], label: str) -> None:
    lo, hi = bounds
    if not isinstance(value, str) or len(value) < lo or len(value) > hi:
        raise ValueError(f"{label} must be a string with length in [{lo}, {hi}]")


def _validate_layer_details(details: Any) -> None:
    if not isinstance(details, dict):
        raise ValueError("kind='layer' requires layer_details")
    allowed = {"storage_srid", "reprojection_policy", "id_allocation", "fields", "license", "attribution"}
    required = {"storage_srid", "reprojection_policy", "id_allocation", "fields"}
    if set(details) - allowed or required - set(details):
        raise ValueError("layer_details has missing or unknown fields")
    if not _is_int(details["storage_srid"]) or details["storage_srid"] < 1:
        raise ValueError("layer_details.storage_srid must be a positive integer")
    _check_str(details["reprojection_policy"], (1, 256), "layer_details.reprojection_policy")
    _check_str(details["id_allocation"], (1, 128), "layer_details.id_allocation")
    for opt, hi in (("license", 256), ("attribution", 512)):
        if opt in details:
            _check_str(details[opt], (0, hi), f"layer_details.{opt}")
    if not isinstance(details["fields"], list):
        raise ValueError("layer_details.fields must be a list")
    for idx, field in enumerate(details["fields"]):
        if not isinstance(field, dict) or set(field) != {"name", "type", "nullable"} or not isinstance(field["nullable"], bool):
            raise ValueError(f"layer_details.fields[{idx}] is invalid")
        _check_str(field["name"], (1, 128), f"layer_details.fields[{idx}].name")
        _check_str(field["type"], (1, 64), f"layer_details.fields[{idx}].type")


def _validate_operation_details(details: Any) -> None:
    if not isinstance(details, dict):
        raise ValueError("kind='operation' requires operation_details")
    allowed = {"capability_key", "category", "edition", "status", "maturity_implemented", "maturity_experimental", "entry_count"}
    if set(details) - allowed or (allowed - {"status"}) - set(details):
        raise ValueError("operation_details has missing or unknown fields")
    for field, hi in (("capability_key", 128), ("category", 128), ("edition", 64)):
        _check_str(details[field], (1, hi), f"operation_details.{field}")
    if details.get("status") is not None:
        _check_str(details["status"], (1, 64), "operation_details.status")
    for field in ("maturity_implemented", "maturity_experimental", "entry_count"):
        if not _is_int(details[field]) or details[field] < 0:
            raise ValueError(f"operation_details.{field} must be a non-negative integer")


def _validate_note_common(note: dict[str, Any]) -> None:
    catalog = note["source_catalog"]
    if not isinstance(catalog, dict) or set(catalog) != {"path", "sha256"}:
        raise ValueError("source_catalog must contain exactly path and sha256")
    _check_str(catalog["path"], (1, 256), "source_catalog.path")
    if not isinstance(catalog["sha256"], str) or not SHA256_RE.fullmatch(catalog["sha256"]):
        raise ValueError("source_catalog.sha256 must be a lowercase sha256 digest")
    caps = note["declared_capabilities"]
    if not isinstance(caps, list) or not caps or len(set(c for c in caps if isinstance(c, str))) != len(caps):
        raise ValueError("declared_capabilities must be a non-empty list of unique strings")
    for cap in caps:
        _check_str(cap, (1, 128), "declared_capabilities[]")
    urls = note["stable_urls"]
    if not isinstance(urls, dict) or set(urls) != {"metadata", "mcp_resource"}:
        raise ValueError("stable_urls must contain exactly metadata and mcp_resource")
    if not isinstance(urls["metadata"], str) or not PATH_RE.fullmatch(urls["metadata"]):
        raise ValueError("stable_urls.metadata must be a sanitized absolute path")
    if not isinstance(urls["mcp_resource"], str) or not MCP_URI_RE.fullmatch(urls["mcp_resource"]):
        raise ValueError("stable_urls.mcp_resource must match honua://...")
    if not isinstance(note["query_patterns"], list):
        raise ValueError("query_patterns must be a list")
    for idx, pat in enumerate(note["query_patterns"]):
        if not isinstance(pat, dict) or set(pat) != {"protocol", "description", "command"}:
            raise ValueError("query_patterns entries must contain protocol, description, and command")
        for f, hi in (("protocol", 64), ("description", 256), ("command", 512)):
            _check_str(pat[f], (1, hi), f"query_patterns[{idx}].{f}")
    if not isinstance(note["caveats"], list):
        raise ValueError("caveats must be a list of strings")
    for c in note["caveats"]:
        _check_str(c, (0, 512), "caveats[]")


def validate_note(note: dict[str, Any]) -> None:
    if not isinstance(note, dict):
        raise ValueError("agent note must be a JSON object")
    _reject_forbidden_keys(note)
    unknown, missing = set(note) - (REQUIRED_TOP_KEYS | OPTIONAL_TOP_KEYS), REQUIRED_TOP_KEYS - set(note)
    if unknown:
        raise ValueError(f"unknown note properties: {sorted(unknown)}")
    if missing:
        raise ValueError(f"missing required note properties: {sorted(missing)}")
    if note["schema"] != NOTE_SCHEMA_CONST or note["kind"] not in {"layer", "operation"}:
        raise ValueError(f"schema/kind invalid: {note['schema']!r} / {note['kind']!r}")
    if not isinstance(note["id"], str) or not ID_RE.fullmatch(note["id"]):
        raise ValueError("id is invalid")
    _check_str(note["title"], (1, 256), "title")
    _validate_note_common(note)
    (_validate_layer_details(note.get("layer_details")) if note["kind"] == "layer" else _validate_operation_details(note.get("operation_details")))


def check_operation_drift(note: dict[str, Any], matrix_path: Path = DEFAULT_MATRIX_PATH) -> None:
    validate_note(note)
    if note["kind"] != "operation":
        raise ValueError("check_operation_drift expects kind='operation'")
    matrix, digest = load_capability_matrix(matrix_path)
    if note["source_catalog"]["sha256"] != digest:
        raise ValueError("source_catalog.sha256 drifted from current capability matrix")
    by_key = {entry["key"]: entry for entry in matrix["capabilities"]}
    key = note["operation_details"]["capability_key"]
    if key not in by_key:
        raise ValueError(f"unknown capability_key in capability matrix: {key}")
    expected = _build_operation_note(by_key[key], note["source_catalog"])
    for field in ("id", "title", "declared_capabilities", "stable_urls", "query_patterns", "caveats", "operation_details"):
        if note[field] != expected[field]:
            raise ValueError(f"{field} drifted for {key}")


def render_markdown(note: dict[str, Any]) -> str:
    validate_note(note)
    lines = [
        f"# {note['title']} (`{note['id']}`)",
        "",
        f"- Kind: `{note['kind']}`",
        f"- Source catalog: `{note['source_catalog']['path']}` (`{note['source_catalog']['sha256']}`)",
        f"- Metadata path: `{note['stable_urls']['metadata']}`",
        f"- MCP resource: `{note['stable_urls']['mcp_resource']}`",
        "",
        "## Declared capabilities",
        "",
    ]
    for cap in note["declared_capabilities"]:
        lines.append(f"- `{cap}`")
    if note["caveats"]:
        lines += ["", "## Caveats", ""]
        for caveat in note["caveats"]:
            lines.append(f"- {caveat}")
    return "\n".join(lines) + "\n"


def _render_operation_section(note: dict[str, Any]) -> list[str]:
    caps = ", ".join(f"`{cap}`" for cap in note["declared_capabilities"])
    lines = [
        f"## `{note['id']}`",
        "",
        f"- Title: {note['title']}",
        f"- Metadata path: `{note['stable_urls']['metadata']}`",
        f"- MCP resource: `{note['stable_urls']['mcp_resource']}`",
        f"- Declared capabilities: {caps}",
    ]
    if note["caveats"]:
        lines.append(f"- Caveats: {' '.join(note['caveats'])}")
    lines.append("")
    return lines


def render_operations_markdown(notes: list[dict[str, Any]]) -> str:
    catalog = notes[0]["source_catalog"] if notes else {"path": "", "sha256": ""}
    lines = [
        "---",
        "type: reference",
        'title: "Published operation agent notes"',
        'description: "Catalog-derived honua.agent-note/v1 operation notes generated from docs/gis/data/capability-matrix.v1.json."',
        "---",
        "# Published operation agent notes",
        "",
        "Derived mechanically from `docs/gis/data/capability-matrix.v1.json`. Do not hand-edit;",
        "regenerate with `python3 scripts/ci/fixtures/generate_agent_notes.py --write-published`.",
        "",
        f"- Schema: `{NOTE_SCHEMA_CONST}`",
        f"- Source catalog: `{catalog['path']}` (`{catalog['sha256']}`)",
        f"- Operation count: {len(notes)}",
        "- Machine-readable bundle: `docs/reference/agent-notes/operations.v1.json`",
        "- Live per-layer notes: `GET /ogc/features/collections/{collectionId}/agents` and `honua://layers/{layerId}/agents`",
        "- Live per-process notes: `GET /ogc/processes/processes/{processId}/agents` and `honua://operations/{operationId}/agents`",
        "",
    ]
    for note in notes:
        lines.extend(_render_operation_section(note))
    return "\n".join(lines).rstrip("\n") + "\n"


def write_published_notes(
    matrix_path: Path = DEFAULT_MATRIX_PATH,
    json_path: Path = DEFAULT_PUBLISHED_JSON,
    md_path: Path = DEFAULT_PUBLISHED_MD,
) -> list[dict[str, Any]]:
    notes = generate_operation_notes(matrix_path)
    json_path.parent.mkdir(parents=True, exist_ok=True)
    md_path.parent.mkdir(parents=True, exist_ok=True)
    json_path.write_text(json.dumps(notes, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    md_path.write_text(render_operations_markdown(notes), encoding="utf-8")
    return notes


def _check_published_entry_parity(note: dict[str, Any], expected_by_id: dict[str, dict[str, Any]]) -> None:
    validate_note(note)
    if note["kind"] != "operation":
        raise ValueError("published note must have kind='operation'")
    key = note["operation_details"]["capability_key"]
    if key not in expected_by_id:
        raise ValueError(f"unknown capability_key in capability matrix: {key}")
    expected = expected_by_id[key]
    for field in ("id", "title", "declared_capabilities", "stable_urls", "query_patterns", "caveats", "operation_details"):
        if note[field] != expected[field]:
            raise ValueError(f"{field} drifted for {key}")


def check_published_notes(
    matrix_path: Path = DEFAULT_MATRIX_PATH,
    json_path: Path = DEFAULT_PUBLISHED_JSON,
    md_path: Path = DEFAULT_PUBLISHED_MD,
) -> int:
    if not json_path.is_file() or not md_path.is_file():
        raise ValueError(f"published agent note artifacts missing: {json_path} / {md_path}")
    committed = json.loads(json_path.read_text(encoding="utf-8"))
    if not isinstance(committed, list) or not committed:
        raise ValueError("published operations.v1.json must be a non-empty JSON array")
    expected = generate_operation_notes(matrix_path)
    expected_by_id = {n["id"]: n for n in expected}
    for note in committed:
        _check_published_entry_parity(note, expected_by_id)
    if [n["id"] for n in committed] != [n["id"] for n in expected]:
        raise ValueError("published operation agent notes set drifted from capability matrix")
    if md_path.read_text(encoding="utf-8") != render_operations_markdown(committed):
        raise ValueError("published operations.md drifted from published operations.v1.json")
    return len(committed)


def _sample_layer_note() -> dict[str, Any]:
    return {
        "schema": NOTE_SCHEMA_CONST, "kind": "layer", "id": "critical_facilities", "title": "Critical Facilities",
        "source_catalog": {"path": "docs/gis/data/client-certification-fixture.v1.json", "sha256": "sha256:" + ("a" * 64)},
        "declared_capabilities": ["Query", "Extract"],
        "stable_urls": {"metadata": "/ogc/features/collections/critical_facilities/agents", "mcp_resource": "honua://layers/critical_facilities/agents"},
        "query_patterns": [{"protocol": "mcp", "description": "List layer capabilities and schema before querying.", "command": "honua_list_capabilities"}],
        "caveats": ["Read-only public snapshot."],
        "layer_details": {
            "storage_srid": 4326, "reprojection_policy": "Server reprojects to CRS84 on OGC API requests when requested.",
            "id_allocation": "sequence", "license": "CC-BY-4.0", "attribution": "Sample county dataset",
            "fields": [{"name": "objectid", "type": "integer", "nullable": False}, {"name": "facility_name", "type": "string", "nullable": True}],
        },
    }


class AgentNoteContractTests(unittest.TestCase):
    def test_checked_in_schema_is_valid(self) -> None:
        schema = validate_schema_file()
        self.assertEqual(schema["properties"]["schema"]["const"], NOTE_SCHEMA_CONST)

    def test_generates_deterministic_notes_from_live_matrix(self) -> None:
        first = generate_operation_notes()
        second = generate_operation_notes()
        self.assertEqual(first, second)
        self.assertGreater(len(first), 100)
        for note in first:
            check_operation_drift(note)

    def test_render_markdown_includes_catalog_digest_and_capabilities(self) -> None:
        note = generate_operation_notes()[0]
        rendered = render_markdown(note)
        self.assertIn(note["source_catalog"]["sha256"], rendered)
        self.assertIn(note["declared_capabilities"][0], rendered)

    def test_valid_layer_note_passes(self) -> None:
        validate_note(_sample_layer_note())

    def test_drift_rejects_modified_declared_capabilities(self) -> None:
        note = copy.deepcopy(generate_operation_notes()[0])
        note["declared_capabilities"].append("Create")
        with self.assertRaisesRegex(ValueError, "declared_capabilities drifted"):
            check_operation_drift(note)

    def test_drift_rejects_stale_catalog_digest(self) -> None:
        note = copy.deepcopy(generate_operation_notes()[0])
        note["source_catalog"]["sha256"] = "sha256:" + ("0" * 64)
        with self.assertRaisesRegex(ValueError, "sha256 drifted"):
            check_operation_drift(note)

    def test_drift_rejects_modified_entry_count(self) -> None:
        note = copy.deepcopy(generate_operation_notes()[0])
        note["operation_details"]["entry_count"] += 1
        with self.assertRaisesRegex(ValueError, "operation_details drifted"):
            check_operation_drift(note)

    def test_rejects_layer_note_without_layer_details(self) -> None:
        note = _sample_layer_note()
        del note["layer_details"]
        with self.assertRaisesRegex(ValueError, "requires layer_details"):
            validate_note(note)

    def test_rejects_secret_field_and_unknown_key(self) -> None:
        note = _sample_layer_note()
        note["api_key"] = "leak"
        with self.assertRaisesRegex(ValueError, "forbidden secret"):
            validate_note(note)

    def test_rejects_value_type_violations_and_metadata_drift(self) -> None:
        bad = _sample_layer_note()
        bad["query_patterns"][0]["command"] = 42
        with self.assertRaisesRegex(ValueError, "command"):
            validate_note(bad)
        for field, val in (("id", "other.op"), ("caveats", []), ("stable_urls", {"metadata": "/x", "mcp_resource": "honua://x"})):
            drifted = copy.deepcopy(generate_operation_notes()[0])
            drifted[field] = val
            with self.assertRaisesRegex(ValueError, "drifted"):
                check_operation_drift(drifted)

        note = _sample_layer_note()
        note["extra"] = 1
        with self.assertRaisesRegex(ValueError, "unknown note properties"):
            validate_note(note)

    def test_published_notes_roundtrip_and_rejects_drift(self) -> None:
        import tempfile

        with tempfile.TemporaryDirectory() as tmp:
            json_out = Path(tmp) / "operations.v1.json"
            md_out = Path(tmp) / "operations.md"
            written = write_published_notes(DEFAULT_MATRIX_PATH, json_out, md_out)
            self.assertEqual(check_published_notes(DEFAULT_MATRIX_PATH, json_out, md_out), len(written))

            drifted = json.loads(json_out.read_text(encoding="utf-8"))
            drifted[0]["declared_capabilities"].append("Create")
            json_out.write_text(json.dumps(drifted, indent=2) + "\n", encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "declared_capabilities drifted"):
                check_published_notes(DEFAULT_MATRIX_PATH, json_out, md_out)


def _run_cli(args: argparse.Namespace) -> int:
    validate_schema_file(args.schema)
    if args.write_published:
        notes = write_published_notes(args.matrix, args.published_json, args.published_md)
        print(f"OK: wrote {len(notes)} published operation agent notes to {args.published_json} and {args.published_md}.")
        return 0
    if args.check_published:
        count = check_published_notes(args.matrix, args.published_json, args.published_md)
        print(f"OK: verified {count} published operation agent notes with zero drift.")
        return 0
    notes = generate_operation_notes(args.matrix)
    for note in notes:
        check_operation_drift(note, args.matrix)
    if args.output is not None:
        args.output.write_text(json.dumps(notes, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    print(f"OK: generated and verified {len(notes)} operation agent notes with zero drift.")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--schema", type=Path, default=DEFAULT_SCHEMA_PATH)
    parser.add_argument("--matrix", type=Path, default=DEFAULT_MATRIX_PATH)
    parser.add_argument("--output", type=Path, help="Optional JSON output path for generated operation notes.")
    parser.add_argument("--published-json", type=Path, default=DEFAULT_PUBLISHED_JSON)
    parser.add_argument("--published-md", type=Path, default=DEFAULT_PUBLISHED_MD)
    parser.add_argument("--write-published", action="store_true", help="Write committed published operation notes.")
    parser.add_argument("--check-published", action="store_true", help="Verify committed published operation notes have zero drift.")
    parser.add_argument("--test", action="store_true", help="Run built-in unittest suite.")
    args = parser.parse_args()

    if args.test:
        suite = unittest.defaultTestLoader.loadTestsFromTestCase(AgentNoteContractTests)
        result = unittest.TextTestRunner(verbosity=2).run(suite)
        return 0 if result.wasSuccessful() else 1

    try:
        return _run_cli(args)
    except (OSError, ValueError, json.JSONDecodeError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
