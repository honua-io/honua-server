#!/usr/bin/env python3
"""Build the one client compatibility matrix from client-lane runs and render its public page.

  refresh          download the newest evidence from the workflows the config names, then build
  build            build the matrix from envelope directories already on disk
  render [--check] write (or verify) the public page from the committed matrix
  check-freshness  fail when the committed matrix is older than the freshness window

A cell is proven only when an envelope inside the freshness window passed at least one case and
failed none. A row is proven only when an independent implementation proves it; first-party probes
are shown but never prove a row.
"""

from __future__ import annotations

import argparse
import datetime as dt
import json
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
CONFIG = ROOT / "scripts/client-compat/compatibility-matrix.config.json"
MATRIX = ROOT / "docs/gis/data/compatibility-matrix.v1.json"
PAGE = ROOT / "docs/reference/compatibility/client-matrix.md"
REPOSITORY = "honua-io/honua-server"
SCHEMA = "honua.compatibility-matrix/v1"
# When envelopes disagree on one case, the stronger result stands: a failure, then a pass.
CASE_STATUS_RANK = {"fail": 0, "pass": 1, "skip": 2}
STATE_MARK = {"proven": "passed", "failing": "FAILING", "stale": "stale", "unproven": "unproven"}


def load_json(path: Path) -> dict:
    return json.loads(path.read_text(encoding="utf-8"))


def parse_instant(value: str) -> dt.datetime:
    parsed = dt.datetime.fromisoformat(value.replace("Z", "+00:00"))
    return (parsed if parsed.tzinfo else parsed.replace(tzinfo=dt.timezone.utc)).astimezone(dt.timezone.utc)


def iso(instant: dt.datetime) -> str:
    return instant.replace(microsecond=0).isoformat().replace("+00:00", "Z")


def gh(*args: str) -> str:
    return subprocess.run(["gh", *args], check=True, capture_output=True, text=True, stdin=subprocess.DEVNULL).stdout


def run_artifacts(run_id: int) -> list[dict]:
    pages = json.loads(gh("api", "--paginate", "--slurp",
                          f"repos/{REPOSITORY}/actions/runs/{run_id}/artifacts?per_page=100"))
    if not isinstance(pages, list):
        raise ValueError(f"artifact catalog for run {run_id} must be a list of pages")
    return [artifact for page in pages for artifact in page["artifacts"]]


def newest_run(source: dict) -> dict | None:
    runs = json.loads(gh("run", "list", "-R", REPOSITORY, "-w", source["workflow"], "-b", "trunk", "-L", "60",
                         "--json", "databaseId,displayTitle,status,headSha,createdAt,url"))
    for run in runs:
        if run["status"] == "completed" and run["displayTitle"].startswith(source["runTitlePrefix"]):
            names = [a["name"] for a in run_artifacts(run["databaseId"])
                     if source["artifactPattern"] in a["name"] and not a["expired"]]
            if names:
                return {**run, "artifacts": sorted(names)}
    return None


def download_sources(config: dict, target: Path) -> list[dict]:
    provenance = []
    for index, source in enumerate(config["sources"]):
        run = newest_run(source)
        if run is None:
            continue
        directory = target / str(index)
        pattern_args = [arg for name in run["artifacts"] for arg in ("-n", name)]
        gh("run", "download", str(run["databaseId"]), "-R", REPOSITORY, "-D", str(directory), *pattern_args)
        provenance.append({"workflow": source["workflow"], "runId": run["databaseId"], "url": run["url"],
                           "headSha": run["headSha"], "directory": str(directory)})
    return provenance


def resolve_implementation(implementations: list[dict], lane: str, protocol: str) -> dict | None:
    for implementation in implementations:
        if implementation["lane"] == lane and protocol in implementation.get("protocols", [protocol]):
            return implementation
    return None


def implementation_id(implementation: dict) -> str:
    return implementation.get("id", implementation["lane"])


def new_observation(lane: str, envelope: dict) -> dict:
    return {"clientLane": lane, "runDate": envelope["run_date"], "serverCommit": envelope.get("server_commit"),
            "clientVersions": [], "passed": 0, "failed": 0, "skipped": 0, "cases": {}}


def absorb(observation: dict, envelope: dict) -> dict:
    newer = parse_instant(envelope["run_date"]) > parse_instant(observation["runDate"])
    version = envelope.get("client_version")
    cases = dict(observation["cases"])
    for result in envelope.get("results", []):
        case, status = result["test_case_id"], result["status"]
        known = cases.get(case)
        if known is None or CASE_STATUS_RANK.get(status, 3) < CASE_STATUS_RANK.get(known, 3):
            cases[case] = status
    return {
        **observation,
        "runDate": envelope["run_date"] if newer else observation["runDate"],
        "serverCommit": envelope.get("server_commit") if newer else observation["serverCommit"],
        "clientVersions": sorted({*observation["clientVersions"], *([version] if version else [])}),
        **{counter: observation[counter] + int(envelope["summary"].get(counter, 0))
           for counter in ("passed", "failed", "skipped")},
        "cases": cases,
    }


def collect_observations(config: dict, directories: list[Path]) -> dict[tuple[str, str], dict]:
    observations: dict[tuple[str, str], dict] = {}
    for path in sorted(p for directory in directories for p in directory.rglob("*.cert.json")):
        envelope = load_json(path)
        lane, protocol = envelope["client_lane"], envelope["protocol"]
        implementation = resolve_implementation(config["implementations"], lane, protocol)
        if implementation is None:
            raise SystemExit(f"error: {path.name}: client lane {lane!r} has no implementation in {CONFIG.name}")
        if parse_instant(envelope["run_date"]) > dt.datetime.now(dt.timezone.utc):
            raise SystemExit(f"error: {path.name}: run_date {envelope['run_date']} is in the future")
        key = (implementation_id(implementation), protocol)
        observations[key] = absorb(observations.get(key) or new_observation(lane, envelope), envelope)
    return observations


def cell_state(observation: dict, as_of: dt.datetime, window_days: int) -> str:
    if observation["failed"]:
        return "failing"
    if as_of - parse_instant(observation["runDate"]) > dt.timedelta(days=window_days):
        return "stale"
    return "proven" if observation["passed"] else "unproven"


def scoped_to_cases(observation: dict, cases: list[str] | None) -> dict:
    scoped = {k: v for k, v in observation.items() if k != "cases"}
    if cases:
        statuses = [observation["cases"].get(case) for case in cases]
        scoped.update(passed=statuses.count("pass"), failed=statuses.count("fail"), skipped=statuses.count("skip"),
                      cases=cases)
    return scoped


def merge_into(cell: dict | None, scoped: dict, protocol: str) -> dict:
    if cell is None:
        return {**scoped, "protocols": [protocol]}
    merged = {**cell, "protocols": sorted({*cell["protocols"], protocol}),
              "clientVersions": sorted({*cell["clientVersions"], *scoped["clientVersions"]})}
    for counter in ("passed", "failed", "skipped"):
        merged[counter] = cell[counter] + scoped[counter]
    if parse_instant(scoped["runDate"]) > parse_instant(cell["runDate"]):
        merged["runDate"], merged["serverCommit"] = scoped["runDate"], scoped["serverCommit"]
    return merged


def build_matrix(config: dict, directories: list[Path], sources: list[dict]) -> dict:
    observations = collect_observations(config, directories)
    if not observations:
        raise SystemExit("error: no .cert.json envelopes found")
    as_of = max(parse_instant(o["runDate"]) for o in observations.values())
    window = config["freshnessDays"]
    independent = {implementation_id(i): i["independent"] for i in config["implementations"]}
    names = {implementation_id(i): i["name"] for i in config["implementations"]}
    rows = []
    for row in config["rows"]:
        cells: dict[str, dict] = {}
        for (implementation, protocol), observation in sorted(observations.items()):
            if protocol in row["protocols"]:
                scoped = scoped_to_cases(observation, row.get("cases"))
                if row.get("cases") and not (scoped["passed"] or scoped["failed"]):
                    continue
                cells[implementation] = merge_into(cells.get(implementation), scoped, protocol)
        for cell in cells.values():
            cell["state"] = cell_state(cell, as_of, window)
        proven_by = sorted(names[i] for i, cell in cells.items() if cell["state"] == "proven" and independent[i])
        failing = any(cell["state"] == "failing" for cell in cells.values())
        rows.append({"family": row["family"], "resource": row["resource"],
                     "status": "failing" if failing else ("proven" if proven_by else "unproven"),
                     "provenBy": proven_by, "cells": cells})
    unclaimed = sorted({p for _, p in observations} - {p for row in config["rows"] for p in row["protocols"]})
    if unclaimed:
        raise SystemExit(f"error: envelopes for protocols with no matrix row: {', '.join(unclaimed)}")
    return {
        "schema": SCHEMA,
        "generator": "scripts/client-compat/compatibility_matrix.py",
        "asOf": iso(as_of),
        "freshnessDays": window,
        "sources": [{k: v for k, v in s.items() if k != "directory"} for s in sources],
        "implementations": [{"id": implementation_id(i), "name": i["name"], "kind": i["kind"], "independent": i["independent"]}
                            for i in config["implementations"]],
        "rows": rows,
    }


def render_page(matrix: dict) -> str:
    implementations = {i["id"]: i for i in matrix["implementations"]}
    lines = [
        "---",
        "type: reference",
        'title: "Client compatibility matrix"',
        'description: "Which independent clients and libraries prove each protocol surface, generated from the latest client-lane runs."',
        "---",
        "<!-- Generated by scripts/client-compat/compatibility_matrix.py from docs/gis/data/compatibility-matrix.v1.json. Do not edit. -->",
        "# Client compatibility matrix",
        "",
        f"Generated from client-lane runs; newest evidence {matrix['asOf']}. A surface is **proven** only when an",
        "independent implementation passed it with no failures in a run at most "
        f"{matrix['freshnessDays']} days older than the newest evidence.",
        "Surfaces with no such run read **unproven**: Honua serves them, but makes no compatibility claim for them.",
        "Honua is GeoServices REST (GSR) compatible on the proven GSR rows. These are protocol tests, not certifications.",
        "",
        "| Family | Surface | Status | Proven by | Other evidence |",
        "|---|---|---|---|---|",
    ]
    for row in matrix["rows"]:
        other = sorted(
            f"{implementations[i]['name']} ({STATE_MARK[cell['state']]})"
            for i, cell in row["cells"].items()
            if not (cell["state"] == "proven" and implementations[i]["independent"])
        )
        lines.append(f"| {row['family']} | {row['resource']} | {row['status']} | "
                     f"{', '.join(row['provenBy']) or '—'} | {', '.join(other) or '—'} |")
    lines += ["", "## Implementations", "", "| Implementation | Kind | Independent | Versions run |", "|---|---|---|---|"]
    versions: dict[str, set[str]] = {}
    for row in matrix["rows"]:
        for implementation, cell in row["cells"].items():
            versions.setdefault(implementation, set()).update(cell["clientVersions"])
    for implementation in matrix["implementations"]:
        run = ", ".join(sorted(versions.get(implementation["id"], ()))) or "no run"
        lines.append(f"| {implementation['name']} | {implementation['kind']} | "
                     f"{'yes' if implementation['independent'] else 'no'} | {run} |")
    lines += ["", "## Sources", ""]
    lines += [f"- `{s['workflow']}` run {s['runId']} at `{s['headSha'][:10]}`" for s in matrix["sources"]] or ["- none"]
    return "\n".join(lines) + "\n"


def command_build(args: argparse.Namespace, sources: list[dict] | None = None) -> int:
    config = load_json(CONFIG)
    directories = [Path(d) for d in args.envelopes] if args.envelopes else [Path(s["directory"]) for s in sources or []]
    matrix = build_matrix(config, directories, sources or [])
    Path(args.out).write_text(json.dumps(matrix, indent=2) + "\n", encoding="utf-8")
    print(f"wrote {args.out}: {sum(r['status'] == 'proven' for r in matrix['rows'])}/{len(matrix['rows'])} rows proven")
    return 0


def command_refresh(args: argparse.Namespace) -> int:
    with tempfile.TemporaryDirectory() as scratch:
        sources = download_sources(load_json(CONFIG), Path(scratch))
        args.envelopes = []
        return command_build(args, sources)


def command_render(args: argparse.Namespace) -> int:
    page = render_page(load_json(MATRIX))
    if args.check:
        if not PAGE.exists() or PAGE.read_text(encoding="utf-8") != page:
            print(f"error: {PAGE.relative_to(ROOT)} is stale; run {Path(__file__).name} render", file=sys.stderr)
            return 1
        return 0
    PAGE.write_text(page, encoding="utf-8")
    return 0


def command_check_freshness(args: argparse.Namespace) -> int:
    matrix = load_json(MATRIX)
    age = dt.datetime.now(dt.timezone.utc) - parse_instant(matrix["asOf"])
    if age > dt.timedelta(days=matrix["freshnessDays"]):
        print(f"error: compatibility matrix evidence is {age.days} days old (limit {matrix['freshnessDays']})", file=sys.stderr)
        return 1
    return 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    for name in ("refresh", "build"):
        sub = commands.add_parser(name)
        sub.add_argument("--out", default=str(MATRIX))
        if name == "build":
            sub.add_argument("--envelopes", nargs="+", required=True)
    commands.add_parser("render").add_argument("--check", action="store_true")
    commands.add_parser("check-freshness")
    args = parser.parse_args(argv)
    handlers = {"refresh": command_refresh, "build": command_build, "render": command_render,
                "check-freshness": command_check_freshness}
    return handlers[args.command](args)


if __name__ == "__main__":
    sys.exit(main())
