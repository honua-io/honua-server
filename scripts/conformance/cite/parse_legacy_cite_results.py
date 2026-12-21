#!/usr/bin/env python3
"""Strict fail-closed result parser for legacy CITE shell runners."""

from __future__ import annotations

import argparse
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

INT_RE = re.compile(r"^[0-9]+$")
SIGNED_INT_RE = re.compile(r"^-?[0-9]+$")
ALLOWED_STATUSES = {"COMPLIANT", "PARTIAL", "NON_COMPLIANT", "UNKNOWN"}


def _local_name(tag: str) -> str:
    if "}" in tag:
        return tag.split("}", 1)[1]
    return tag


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
    if ets_exit_code == 124:
        return 124
    if 1 <= ets_exit_code <= 255:
        return ets_exit_code
    return 2


def _parse_xml_root(path: Path) -> ET.Element:
    try:
        tree = ET.parse(path)
    except ET.ParseError as exc:
        raise ValueError(f"malformed XML in {path}: {exc}") from exc
    except OSError as exc:
        raise ValueError(f"unable to read XML file {path}: {exc}") from exc
    return tree.getroot()


def _single_element_text(root: ET.Element, name: str, required: bool = True) -> str | None:
    matches = [elem for elem in root.iter() if _local_name(elem.tag) == name]
    if not matches:
        if required:
            raise ValueError(f"missing required XML element <{name}>")
        return None
    if len(matches) > 1:
        raise ValueError(f"duplicate XML element <{name}> (found {len(matches)})")
    if matches[0].text is None:
        raise ValueError(f"empty XML element <{name}>")
    return matches[0].text.strip()


def _derive_status(total: int, passed: int, failed: int, skipped: int, canttell: int) -> str:
    if total <= 0:
        return "UNKNOWN"
    if failed == 0 and skipped == 0 and canttell == 0 and passed == total:
        return "COMPLIANT"
    if passed > 0:
        return "PARTIAL"
    return "NON_COMPLIANT"


def _parse_testng_xml(path: Path) -> tuple[int, int, int, int, int, str]:
    root = _parse_xml_root(path)
    if _local_name(root.tag) != "testng-results":
        raise ValueError(
            f"unexpected root element <{_local_name(root.tag)}> in {path} (expected <testng-results>)"
        )
    total = _parse_non_negative_int(root.attrib.get("total"), "testng-results/@total")
    passed = _parse_non_negative_int(root.attrib.get("passed"), "testng-results/@passed")
    failed = _parse_non_negative_int(root.attrib.get("failed"), "testng-results/@failed")
    skipped = _parse_non_negative_int(root.attrib.get("skipped"), "testng-results/@skipped")
    canttell = 0
    if passed + failed + skipped != total:
        raise ValueError(
            f"inconsistent TestNG counts in {path}: "
            f"total={total} != passed({passed}) + failed({failed}) + skipped({skipped})"
        )
    status = _derive_status(total, passed, failed, skipped, canttell)
    return total, passed, failed, skipped, canttell, status


def _parse_compliance_report_xml(
    path: Path,
    *,
    require_status: bool,
    allow_missing_canttell: bool,
) -> tuple[int, int, int, int, int, str]:
    root = _parse_xml_root(path)
    total = _parse_non_negative_int(_single_element_text(root, "testsRun"), "testsRun")
    passed = _parse_non_negative_int(_single_element_text(root, "testsPassed"), "testsPassed")
    failed = _parse_non_negative_int(_single_element_text(root, "testsFailed"), "testsFailed")
    skipped = _parse_non_negative_int(_single_element_text(root, "testsSkipped"), "testsSkipped")
    canttell_raw = _single_element_text(
        root, "testsCantTell", required=not allow_missing_canttell
    )
    canttell = (
        _parse_non_negative_int(canttell_raw, "testsCantTell")
        if canttell_raw is not None
        else 0
    )
    if passed + failed + skipped + canttell != total:
        raise ValueError(
            f"inconsistent compliance report counts in {path}: "
            f"total={total} != passed({passed}) + failed({failed}) + "
            f"skipped({skipped}) + canttell({canttell})"
        )
    status_raw = _single_element_text(root, "status", required=require_status)
    if status_raw is not None:
        status = status_raw.strip().upper()
        if status not in ALLOWED_STATUSES:
            raise ValueError(f"unexpected <status> value in {path}: {status_raw!r}")
    else:
        status = _derive_status(total, passed, failed, skipped, canttell)
    return total, passed, failed, skipped, canttell, status


def _find_latest_testng_xml(results_dir: Path) -> Path | None:
    if not results_dir.is_dir():
        return None
    matches = sorted(p for p in results_dir.rglob("testng-results.xml") if p.is_file())
    return matches[-1] if matches else None


def _parse_session_logs(results_dir: Path, session_prefix: str) -> tuple[int, int, int, int, int, str] | None:
    if not results_dir.is_dir():
        return None
    sessions = sorted(
        p for p in results_dir.iterdir() if p.is_dir() and p.name.startswith(session_prefix)
    )
    if not sessions:
        return None
    session_dir = sessions[-1]
    xml_files = sorted(p for p in session_dir.rglob("*.xml") if p.is_file())
    if not xml_files:
        return None

    total = 0
    passed = 0
    skipped = 0
    canttell = 0
    failed = 0
    for xml_file in xml_files:
        root = _parse_xml_root(xml_file)
        for elem in root.iter():
            if _local_name(elem.tag) != "endtest":
                continue
            code = _parse_non_negative_int(elem.attrib.get("result"), f"{xml_file}:endtest/@result")
            total += 1
            if code == 1:
                passed += 1
            elif code == 3:
                skipped += 1
            elif code == 4:
                canttell += 1
            else:
                failed += 1

    if total == 0:
        return None
    status = _derive_status(total, passed, failed, skipped, canttell)
    return total, passed, failed, skipped, canttell, status


def _parse_text_summaries(results_dir: Path) -> tuple[int, int, int, int, int, str] | None:
    names = {
        "passed": results_dir / "passed-tests.txt",
        "failed": results_dir / "failed-tests.txt",
        "skipped": results_dir / "skipped-tests.txt",
        "canttell": results_dir / "canttell-tests.txt",
    }
    present = [name for name, path in names.items() if path.is_file()]
    if not present:
        return None
    missing = [name for name, path in names.items() if not path.is_file()]
    if missing:
        raise ValueError(
            "incomplete text summary files in "
            f"{results_dir}; missing: {', '.join(names[name].name for name in missing)}"
        )
    counts = {}
    for name, path in names.items():
        try:
            text = path.read_text(encoding="utf-8")
        except OSError as exc:
            raise ValueError(f"unable to read summary file {path}: {exc}") from exc
        counts[name] = len(text.splitlines())
    total = counts["passed"] + counts["failed"] + counts["skipped"] + counts["canttell"]
    status = _derive_status(
        total, counts["passed"], counts["failed"], counts["skipped"], counts["canttell"]
    )
    return total, counts["passed"], counts["failed"], counts["skipped"], counts["canttell"], status


def _write_env(
    output_env: Path,
    *,
    results_found: bool,
    total: int,
    passed: int,
    failed: int,
    skipped: int,
    canttell: int,
    status: str,
    parse_error: bool,
) -> None:
    output_env.parent.mkdir(parents=True, exist_ok=True)
    content = "\n".join(
        [
            f"RESULTS_FOUND={'true' if results_found else 'false'}",
            f"TOTAL_TESTS={total}",
            f"PASSED_TESTS={passed}",
            f"FAILED_TESTS={failed}",
            f"SKIPPED_TESTS={skipped}",
            f"CANTTELL_TESTS={canttell}",
            f"COMPLIANCE_STATUS={status if status in ALLOWED_STATUSES else 'UNKNOWN'}",
            f"PARSE_ERROR={'true' if parse_error else 'false'}",
            "",
        ]
    )
    output_env.write_text(content, encoding="utf-8")


def main(argv: list[str] | None = None) -> int:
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
    args = parser.parse_args(argv)

    results_found = False
    parse_error = False
    total = 0
    passed = 0
    failed = 0
    skipped = 0
    canttell = 0
    status = "UNKNOWN"
    errors: list[str] = []

    try:
        ets_exit_code = _parse_exit_code(args.ets_exit_code)
    except ValueError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        if args.output_env is not None:
            _write_env(
                args.output_env,
                results_found=False,
                total=0,
                passed=0,
                failed=0,
                skipped=0,
                canttell=0,
                status="UNKNOWN",
                parse_error=True,
            )
        return 2

    if args.mode == "testng-or-session" and not args.session_prefix:
        print("ERROR: --session-prefix is required for mode testng-or-session", file=sys.stderr)
        return 2

    try:
        parsed: tuple[int, int, int, int, int, str] | None = None
        if args.mode == "wfs20":
            report_xml = args.results_dir / "cite-compliance-report.xml"
            if report_xml.is_file():
                parsed = _parse_compliance_report_xml(
                    report_xml, require_status=True, allow_missing_canttell=True
                )
        elif args.mode == "wcs20":
            testng_xml = args.results_dir / "testng-results.xml"
            report_xml = args.results_dir / "cite-compliance-report.xml"
            if testng_xml.is_file():
                parsed = _parse_testng_xml(testng_xml)
            elif report_xml.is_file():
                parsed = _parse_compliance_report_xml(
                    report_xml, require_status=False, allow_missing_canttell=False
                )
        elif args.mode == "testng-or-session":
            testng_xml = _find_latest_testng_xml(args.results_dir)
            if testng_xml is not None:
                parsed = _parse_testng_xml(testng_xml)
            else:
                parsed = _parse_session_logs(args.results_dir, args.session_prefix)
        else:  # features, tiles
            testng_xml = _find_latest_testng_xml(args.results_dir)
            if testng_xml is not None:
                parsed = _parse_testng_xml(testng_xml)
            else:
                parsed = _parse_text_summaries(args.results_dir)
                if (
                    parsed is None
                    and args.error_log_fallback
                    and (args.results_dir / "error_log" / "log.txt").is_file()
                ):
                    parsed = (1, 0, 1, 0, 0, "NON_COMPLIANT")

        if parsed is not None:
            results_found = True
            total, passed, failed, skipped, canttell, status = parsed
        else:
            errors.append(f"no authoritative CITE result artifact found in {args.results_dir}")
    except ValueError as exc:
        parse_error = True
        errors.append(str(exc))

    if args.output_env is not None:
        _write_env(
            args.output_env,
            results_found=results_found,
            total=total,
            passed=passed,
            failed=failed,
            skipped=skipped,
            canttell=canttell,
            status=status,
            parse_error=parse_error,
        )

    if ets_exit_code == 124:
        errors.insert(0, "cite-runner timed out (exit code 124)")
    elif ets_exit_code != 0:
        errors.insert(0, f"cite-runner exited with non-zero status {ets_exit_code}")

    if parse_error or not results_found:
        for msg in errors:
            print(f"ERROR: {msg}", file=sys.stderr)
        if ets_exit_code != 0:
            return _normalize_crash_exit_code(ets_exit_code)
        return 2

    if total == 0:
        errors.append("CITE testing produced zero executed tests")
        for msg in errors:
            print(f"ERROR: {msg}", file=sys.stderr)
        if ets_exit_code != 0:
            return _normalize_crash_exit_code(ets_exit_code)
        return 2

    has_outcome_failure = (
        failed > 0
        or skipped > 0
        or canttell > 0
        or passed != total
        or (args.mode == "wfs20" and status != "COMPLIANT")
    )
    if has_outcome_failure:
        if ets_exit_code != 0:
            for msg in errors:
                print(f"ERROR: {msg}", file=sys.stderr)
            if ets_exit_code == 124:
                return 124
        return 1

    if ets_exit_code != 0:
        for msg in errors:
            print(f"ERROR: {msg}", file=sys.stderr)
        return _normalize_crash_exit_code(ets_exit_code)

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
