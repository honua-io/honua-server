#!/usr/bin/env python3
"""Strict fail-closed result parser for legacy CITE shell runners."""

from __future__ import annotations

import argparse
import re
import sys
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from pathlib import Path

INT_RE = re.compile(r"^[0-9]+$")
SIGNED_INT_RE = re.compile(r"^-?[0-9]+$")
ALLOWED_STATUSES = {"COMPLIANT", "PARTIAL", "NON_COMPLIANT", "UNKNOWN"}

EXIT_OK = 0
EXIT_FAILURE = 1
EXIT_INVALID = 2
EXIT_TIMEOUT = 124
EXIT_MAX = 255

SESSION_PASS = 1
SESSION_SKIP = 3
SESSION_CANTTELL = 4


@dataclass(frozen=True)
class ParsedResults:
    total: int = 0
    passed: int = 0
    failed: int = 0
    skipped: int = 0
    ignored: int = 0
    canttell: int = 0
    status: str = "UNKNOWN"
    results_found: bool = False
    parse_error: bool = False

    def has_outcome_failure(self, mode: str) -> bool:
        return (
            self.failed > 0
            or self.skipped > 0
            or self.ignored > 0
            or self.canttell > 0
            or self.passed != self.total
            or (mode == "wfs20" and self.status != "COMPLIANT")
        )


def _local_name(tag: str) -> str:
    return tag.split("}", 1)[1] if "}" in tag else tag


def _parse_non_negative_int(raw: str | None, field: str) -> int:
    if raw is None:
        raise ValueError(f"missing required field '{field}'")
    value = raw.strip()
    if not INT_RE.fullmatch(value):
        raise ValueError(f"invalid non-negative integer for '{field}': {raw!r}")
    return int(value)


def _parse_exit_code(raw: str) -> int:
    value = raw.strip()
    if not SIGNED_INT_RE.fullmatch(value):
        raise ValueError(f"invalid --ets-exit-code: {raw!r}")
    return int(value)


def _normalize_crash_exit_code(ets_exit_code: int) -> int:
    if ets_exit_code == EXIT_TIMEOUT:
        return EXIT_TIMEOUT
    if EXIT_FAILURE <= ets_exit_code <= EXIT_MAX:
        return ets_exit_code
    return EXIT_INVALID


def _parse_xml_root(path: Path) -> ET.Element:
    try:
        return ET.parse(path).getroot()
    except ET.ParseError as exc:
        raise ValueError(f"malformed XML in {path}: {exc}") from exc
    except OSError as exc:
        raise ValueError(f"unable to read XML file {path}: {exc}") from exc


def _matching_elements(root: ET.Element, name: str) -> list[ET.Element]:
    return [elem for elem in root.iter() if _local_name(elem.tag) == name]


def _required_element_text(root: ET.Element, name: str) -> str:
    matches = _matching_elements(root, name)
    if not matches:
        raise ValueError(f"missing required XML element <{name}>")
    if len(matches) > 1:
        raise ValueError(f"duplicate XML element <{name}> (found {len(matches)})")
    if matches[0].text is None:
        raise ValueError(f"empty XML element <{name}>")
    return matches[0].text.strip()


def _optional_element_text(root: ET.Element, name: str) -> str | None:
    matches = _matching_elements(root, name)
    if not matches:
        return None
    if len(matches) > 1:
        raise ValueError(f"duplicate XML element <{name}> (found {len(matches)})")
    if matches[0].text is None:
        raise ValueError(f"empty XML element <{name}>")
    return matches[0].text.strip()


def _build_results(counts: dict[str, int], status: str | None = None) -> ParsedResults:
    total = counts["total"]
    passed = counts["passed"]
    failed = counts["failed"]
    skipped = counts["skipped"]
    ignored = counts.get("ignored", 0)
    canttell = counts["canttell"]
    if passed + failed + skipped + ignored + canttell != total:
        raise ValueError(
            f"inconsistent counts: total={total} != "
            f"passed({passed}) + failed({failed}) + skipped({skipped}) + ignored({ignored}) + canttell({canttell})"
        )
    resolved = _derive_status(counts) if status is None else status
    return ParsedResults(
        total=total,
        passed=passed,
        failed=failed,
        skipped=skipped,
        ignored=ignored,
        canttell=canttell,
        status=resolved,
        results_found=True,
    )


def _derive_status(counts: dict[str, int]) -> str:
    if counts["total"] <= 0:
        return "UNKNOWN"
    if (
        counts["failed"] == 0
        and counts["skipped"] == 0
        and counts.get("ignored", 0) == 0
        and counts["canttell"] == 0
        and counts["passed"] == counts["total"]
    ):
        return "COMPLIANT"
    return "PARTIAL" if counts["passed"] > 0 else "NON_COMPLIANT"


def _parse_testng_xml(path: Path) -> ParsedResults:
    root = _parse_xml_root(path)
    if _local_name(root.tag) != "testng-results":
        raise ValueError(
            f"unexpected root element <{_local_name(root.tag)}> in {path} (expected <testng-results>)"
        )
    ignored_raw = root.attrib.get("ignored")
    counts = {
        "total": _parse_non_negative_int(root.attrib.get("total"), "testng-results/@total"),
        "passed": _parse_non_negative_int(root.attrib.get("passed"), "testng-results/@passed"),
        "failed": _parse_non_negative_int(root.attrib.get("failed"), "testng-results/@failed"),
        "skipped": _parse_non_negative_int(root.attrib.get("skipped"), "testng-results/@skipped"),
        "ignored": _parse_non_negative_int(ignored_raw, "testng-results/@ignored") if ignored_raw is not None else 0,
        "canttell": 0,
    }
    return _build_results(counts)


def _read_report_counts(root: ET.Element, canttell_raw: str | None) -> dict[str, int]:
    ignored_raw = _optional_element_text(root, "testsIgnored")
    return {
        "total": _parse_non_negative_int(_required_element_text(root, "testsRun"), "testsRun"),
        "passed": _parse_non_negative_int(_required_element_text(root, "testsPassed"), "testsPassed"),
        "failed": _parse_non_negative_int(_required_element_text(root, "testsFailed"), "testsFailed"),
        "skipped": _parse_non_negative_int(_required_element_text(root, "testsSkipped"), "testsSkipped"),
        "ignored": _parse_non_negative_int(ignored_raw, "testsIgnored") if ignored_raw is not None else 0,
        "canttell": (
            _parse_non_negative_int(canttell_raw, "testsCantTell")
            if canttell_raw is not None
            else 0
        ),
    }


def _validate_status(raw: str, path: Path) -> str:
    status = raw.strip().upper()
    if status not in ALLOWED_STATUSES:
        raise ValueError(f"unexpected <status> value in {path}: {raw!r}")
    return status


def _parse_wfs20_report_xml(path: Path) -> ParsedResults:
    root = _parse_xml_root(path)
    counts = _read_report_counts(root, _optional_element_text(root, "testsCantTell"))
    status = _validate_status(_required_element_text(root, "status"), path)
    return _build_results(counts, status=status)


def _parse_wcs20_report_xml(path: Path) -> ParsedResults:
    root = _parse_xml_root(path)
    counts = _read_report_counts(root, _required_element_text(root, "testsCantTell"))
    status_raw = _optional_element_text(root, "status")
    status = _validate_status(status_raw, path) if status_raw is not None else None
    return _build_results(counts, status=status)


def _find_latest_testng_xml(results_dir: Path) -> Path | None:
    if not results_dir.is_dir():
        return None
    matches = sorted(p for p in results_dir.rglob("testng-results.xml") if p.is_file())
    return matches[-1] if matches else None


def _tally_session_file(xml_file: Path) -> dict[str, int]:
    root = _parse_xml_root(xml_file)
    counts = {"total": 0, "passed": 0, "failed": 0, "skipped": 0, "canttell": 0}
    for elem in _matching_elements(root, "endtest"):
        code = _parse_non_negative_int(elem.attrib.get("result"), f"{xml_file}:endtest/@result")
        counts["total"] += 1
        if code == SESSION_PASS:
            counts["passed"] += 1
        elif code == SESSION_SKIP:
            counts["skipped"] += 1
        elif code == SESSION_CANTTELL:
            counts["canttell"] += 1
        else:
            counts["failed"] += 1
    return counts


def _parse_session_logs(results_dir: Path, session_prefix: str) -> ParsedResults | None:
    if not results_dir.is_dir():
        return None
    sessions = sorted(
        p for p in results_dir.iterdir() if p.is_dir() and p.name.startswith(session_prefix)
    )
    if not sessions:
        return None
    xml_files = sorted(p for p in sessions[-1].rglob("*.xml") if p.is_file())
    if not xml_files:
        return None
    counts = {"total": 0, "passed": 0, "failed": 0, "skipped": 0, "canttell": 0}
    for xml_file in xml_files:
        for key, value in _tally_session_file(xml_file).items():
            counts[key] += value
    return _build_results(counts) if counts["total"] > 0 else None


def _parse_text_summaries(results_dir: Path) -> ParsedResults | None:
    names = {
        "passed": results_dir / "passed-tests.txt",
        "failed": results_dir / "failed-tests.txt",
        "skipped": results_dir / "skipped-tests.txt",
        "canttell": results_dir / "canttell-tests.txt",
    }
    present = [name for name, path in names.items() if path.is_file()]
    if not present:
        return None
    missing = [names[name].name for name, path in names.items() if not path.is_file()]
    if missing:
        raise ValueError(f"incomplete text summary files in {results_dir}; missing: {', '.join(missing)}")
    counts = _count_summary_lines(names)
    counts["total"] = sum(counts.values())
    return _build_results(counts)


def _count_summary_lines(names: dict[str, Path]) -> dict[str, int]:
    counts: dict[str, int] = {}
    for name, path in names.items():
        try:
            counts[name] = len(path.read_text(encoding="utf-8").splitlines())
        except OSError as exc:
            raise ValueError(f"unable to read summary file {path}: {exc}") from exc
    return counts


def _parse_by_mode(args: argparse.Namespace) -> ParsedResults | None:
    if args.mode == "wfs20":
        report_xml = args.results_dir / "cite-compliance-report.xml"
        return _parse_wfs20_report_xml(report_xml) if report_xml.is_file() else None
    if args.mode == "wcs20":
        testng_xml = args.results_dir / "testng-results.xml"
        if testng_xml.is_file():
            return _parse_testng_xml(testng_xml)
        report_xml = args.results_dir / "cite-compliance-report.xml"
        return _parse_wcs20_report_xml(report_xml) if report_xml.is_file() else None
    testng_xml = _find_latest_testng_xml(args.results_dir)
    if testng_xml is not None:
        return _parse_testng_xml(testng_xml)
    if args.mode == "testng-or-session":
        return _parse_session_logs(args.results_dir, args.session_prefix)
    parsed = _parse_text_summaries(args.results_dir)
    if parsed is not None:
        return parsed
    if args.error_log_fallback and (args.results_dir / "error_log" / "log.txt").is_file():
        return _build_results({"total": 1, "passed": 0, "failed": 1, "skipped": 0, "canttell": 0})
    return None


def _write_env(output_env: Path | None, result: ParsedResults) -> None:
    if output_env is None:
        return
    status = result.status if result.status in ALLOWED_STATUSES else "UNKNOWN"
    output_env.parent.mkdir(parents=True, exist_ok=True)
    lines = [
        f"RESULTS_FOUND={'true' if result.results_found else 'false'}",
        f"TOTAL_TESTS={result.total}",
        f"PASSED_TESTS={result.passed}",
        f"FAILED_TESTS={result.failed}",
        f"SKIPPED_TESTS={result.skipped}",
        f"IGNORED_TESTS={result.ignored}",
        f"CANTTELL_TESTS={result.canttell}",
        f"COMPLIANCE_STATUS={status}",
        f"PARSE_ERROR={'true' if result.parse_error else 'false'}",
        "",
    ]
    output_env.write_text("\n".join(lines), encoding="utf-8")


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--results-dir", required=True, type=Path)
    parser.add_argument(
        "--mode",
        required=True,
        choices=("wfs20", "wcs20", "testng-or-session", "features", "tiles"),
    )
    parser.add_argument("--ets-exit-code", required=True)
    parser.add_argument("--session-prefix", default="")
    parser.add_argument("--error-log-fallback", action="store_true")
    parser.add_argument("--output-env", type=Path)
    return parser


def _print_errors(ets_exit_code: int, errors: list[str]) -> None:
    if ets_exit_code == EXIT_TIMEOUT:
        print("ERROR: cite-runner timed out (exit code 124)", file=sys.stderr)
    elif ets_exit_code != EXIT_OK:
        print(f"ERROR: cite-runner exited with non-zero status {ets_exit_code}", file=sys.stderr)
    for msg in errors:
        print(f"ERROR: {msg}", file=sys.stderr)


def _decide_exit_code(ets_exit_code: int, result: ParsedResults, mode: str) -> int:
    errors: list[str] = []
    if result.parse_error or not result.results_found:
        errors.append("missing or invalid CITE result artifacts")
        _print_errors(ets_exit_code, errors)
        return _normalize_crash_exit_code(ets_exit_code) if ets_exit_code != EXIT_OK else EXIT_INVALID
    if result.total == 0:
        errors.append("CITE testing produced zero executed tests")
        _print_errors(ets_exit_code, errors)
        return _normalize_crash_exit_code(ets_exit_code) if ets_exit_code != EXIT_OK else EXIT_INVALID
    if result.has_outcome_failure(mode):
        if ets_exit_code != EXIT_OK:
            _print_errors(ets_exit_code, errors)
            return EXIT_TIMEOUT if ets_exit_code == EXIT_TIMEOUT else EXIT_FAILURE
        return EXIT_FAILURE
    if ets_exit_code != EXIT_OK:
        _print_errors(ets_exit_code, errors)
        return _normalize_crash_exit_code(ets_exit_code)
    return EXIT_OK


def _parse_args_and_results(args: argparse.Namespace) -> tuple[ParsedResults, str | None]:
    try:
        parsed = _parse_by_mode(args)
    except ValueError as exc:
        return ParsedResults(parse_error=True), str(exc)
    if parsed is None:
        return ParsedResults(), f"no authoritative CITE result artifact found in {args.results_dir}"
    return parsed, None


def main(argv: list[str] | None = None) -> int:
    args = _build_parser().parse_args(argv)
    try:
        ets_exit_code = _parse_exit_code(args.ets_exit_code)
    except ValueError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        _write_env(args.output_env, ParsedResults(parse_error=True))
        return EXIT_INVALID
    if args.mode == "testng-or-session" and not args.session_prefix:
        print("ERROR: --session-prefix is required for mode testng-or-session", file=sys.stderr)
        return EXIT_INVALID
    result, error = _parse_args_and_results(args)
    _write_env(args.output_env, result)
    if error is not None:
        print(f"ERROR: {error}", file=sys.stderr)
    return _decide_exit_code(ets_exit_code, result, args.mode)


if __name__ == "__main__":
    raise SystemExit(main())
