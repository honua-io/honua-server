#!/usr/bin/env python3
"""Verify .github/workflows/provider-http-smoke.yml enforces TRX execution counts."""

from __future__ import annotations

from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[3]
WORKFLOW = ROOT / ".github/workflows/provider-http-smoke.yml"
EXPECTED_TRXS = {
    "provider-smoke": "ProviderSmoke.trx",
    "oracle-real-db": "OracleRealDb.trx",
}


def main() -> int:
    wf = yaml.safe_load(WORKFLOW.read_text(encoding="utf-8"))
    for job_name, trx_name in EXPECTED_TRXS.items():
        steps = wf["jobs"][job_name]["steps"]
        runs = [str(step.get("run", "")) for step in steps]
        matching = [
            run
            for run in runs
            if "scripts/ci/assert-trx-executed.py" in run
            and trx_name in run
            and "--min-passed 1" in run
            and "--max-skipped 0" in run
        ]
        assert matching, (
            f"{job_name} must invoke scripts/ci/assert-trx-executed.py --min-passed 1 "
            f"--max-skipped 0 on {trx_name}"
        )
    print("provider-http-smoke TRX gate check ok.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
