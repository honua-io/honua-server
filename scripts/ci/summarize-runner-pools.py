#!/usr/bin/env python3
"""Report how long a workflow run took and which runner pool ran each of its jobs."""
import argparse
from collections import defaultdict
from datetime import datetime, timezone
import json
import os
from pathlib import Path
from statistics import median
import subprocess
import time

READ_ATTEMPTS = 3
RETRY_SECONDS = 5
# GitHub answers 502 for the jobs of a rerun of a full run at 100 a page.
JOBS_PER_PAGE = 50


def read_api(path, items="."):
    """Returns every object the jq filter selects, across all pages."""
    for attempts_left in reversed(range(READ_ATTEMPTS)):
        result = subprocess.run(["gh", "api", "--paginate", path, "--jq", items], capture_output=True, text=True)
        if result.returncode == 0:
            return [json.loads(line) for line in result.stdout.splitlines()]
        if attempts_left:
            time.sleep(RETRY_SECONDS)
    raise RuntimeError(f"GitHub did not return {path}: {result.stderr.strip()}")


def minutes_between(start, end):
    started, ended = (datetime.fromisoformat(moment.replace("Z", "+00:00")) for moment in (start, end))
    return round(max((ended - started).total_seconds(), 0) / 60, 1)


def job_record(job):
    return {
        "name": job["name"],
        "pool": ", ".join(job.get("labels") or []) or job.get("runner_group_name") or "unknown",
        "result": job["conclusion"],
        "queued_minutes": minutes_between(job["created_at"], job["started_at"]),
        "ran_minutes": minutes_between(job["started_at"], job["completed_at"]),
    }


def summarize(run, jobs, now):
    # The job that writes this report is still running, a skipped job used no runner, and a
    # rerun also lists the jobs it kept from the earlier attempt.
    finished = [job for job in jobs if job["status"] == "completed" and job["conclusion"] != "skipped"
                and job["started_at"] and job["started_at"] >= run["run_started_at"]]
    records = sorted(map(job_record, finished), key=lambda record: record["name"])
    by_pool = defaultdict(list)
    for record in records:
        by_pool[record["pool"]].append(record)
    return {
        "run_id": run["id"],
        "attempt": run["run_attempt"],
        "head_sha": run["head_sha"],
        "elapsed_minutes": minutes_between(run["run_started_at"], now),
        "pools": {pool: {
            "jobs": len(members),
            "ran_minutes": round(sum(member["ran_minutes"] for member in members), 1),
            "median_queued_minutes": median(member["queued_minutes"] for member in members),
            "longest_queued_minutes": max(member["queued_minutes"] for member in members),
        } for pool, members in sorted(by_pool.items())},
        "jobs": records,
    }


def cell(text):
    return str(text).replace("|", "\\|")


def markdown(summary):
    lines = ["## Elapsed time and runner pools", "",
             f"Elapsed: **{summary['elapsed_minutes']} minutes** (attempt {summary['attempt']})", "",
             "Queued time includes waiting for the matrix's own parallel limit, not only for a runner.", "",
             "| Runner pool | Jobs | Minutes run | Median queued | Longest queued |", "|---|---:|---:|---:|---:|"]
    lines += [f"| {cell(pool)} | {total['jobs']} | {total['ran_minutes']} | {total['median_queued_minutes']} |"
              f" {total['longest_queued_minutes']} |" for pool, total in summary["pools"].items()]
    lines += ["", "<details><summary>Every job</summary>", "",
              "| Job | Runner pool | Result | Queued | Ran |", "|---|---|---|---:|---:|"]
    lines += [f"| {cell(job['name'])} | {cell(job['pool'])} | {job['result']} | {job['queued_minutes']} |"
              f" {job['ran_minutes']} |" for job in summary["jobs"]]
    return "\n".join([*lines, "", "</details>"])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    output = parser.parse_args().output
    attempt = "repos/{GITHUB_REPOSITORY}/actions/runs/{GITHUB_RUN_ID}/attempts/{GITHUB_RUN_ATTEMPT}".format_map(os.environ)
    run, = read_api(attempt)
    jobs = read_api(f"{attempt}/jobs?per_page={JOBS_PER_PAGE}", ".jobs[]")
    summary = summarize(run, jobs, datetime.now(timezone.utc).isoformat())
    output.write_text(json.dumps(summary, indent=2) + "\n")
    print(markdown(summary))


if __name__ == "__main__":
    main()
