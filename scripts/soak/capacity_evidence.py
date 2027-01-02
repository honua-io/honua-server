#!/usr/bin/env python3
"""Build a v2 receipt and bounded ZIP from measured capacity-observations/v1.

The ZIP, not a self-asserted signature field, is the SLSA attestation subject.
No aggregate NBomber statistic is expanded into invented request observations.
The release checker remains the independent authority for qualification.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import math
import re
import zipfile
from datetime import datetime
from pathlib import Path

# Founder ruling 2026-10-27: GP is out of the 2026.1 GA capacity envelope and is reported as Preview
# evidence. GP control requests stay in the raw observations (protocol "GPServer") but are excluded
# from the GA SLO population, and the GP dimensions do not decide GA completion.
PREVIEW_PROTOCOLS = frozenset({"GPServer"})
PREVIEW_DIMENSIONS = frozenset({"gpWorkers", "gpQueueDepth"})


def digest(payload: bytes) -> str:
    return hashlib.sha256(payload).hexdigest()


def timestamp(value: str) -> datetime:
    if not value.endswith("Z"):
        raise ValueError("observation timestamps must be UTC (Z)")
    return datetime.fromisoformat(value.replace("Z", "+00:00"))


def assert_candidate(candidate: str, source: str, checkout: str) -> None:
    if not re.fullmatch(r"[0-9a-f]{40}", candidate) or not candidate == source == checkout:
        raise ValueError("workflow source and checkout must both equal the manifest candidate commit")


def _ruling_values(lock: dict, field: str) -> list:
    return [value for ruling in lock.get("rulings", []) if isinstance(ruling, dict)
            for value in ruling.get(field, [])]


def expected_refusals(lock: dict) -> set[tuple[str, int]]:
    return {(row["protocol"], row["httpStatus"]) for row in _ruling_values(lock, "expectedRefusals")}


def preview_signals(lock: dict) -> set[str]:
    return set(_ruling_values(lock, "previewSignals"))


def preview_sampling_failure_prefixes(lock: dict) -> tuple[str, ...]:
    return tuple(_ruling_values(lock, "previewSamplingFailurePrefixes"))


def database_mean_ruling(lock: dict) -> bool:
    return any(isinstance(ruling, dict) and ruling.get("databaseSaturation") == "time-mean"
               for ruling in lock.get("rulings", []))


def _finite_values(rows: list[dict], key: str) -> list[float] | None:
    values = [row.get(key) for row in rows]
    if not values or any(not isinstance(v, (float, int)) or isinstance(v, bool) or not math.isfinite(v) for v in values):
        return None
    return values


def time_mean(rows, key: str, duration: float):
    values = _finite_values(rows, key)
    if values is None:
        return None
    samples = [(timestamp(row["at"]), row[key]) for row in rows]
    if len(samples) == 1:
        return samples[0][1]
    return sum((b[0] - a[0]).total_seconds() * (a[1] + b[1]) / 2 for a, b in zip(samples, samples[1:])) / duration


def _is_preview_failure(failure: object, prefixes: tuple[str, ...]) -> bool:
    return bool(prefixes) and isinstance(failure, str) and failure.startswith(prefixes)


def split_sampling_failures(lock: dict, source: dict) -> tuple[list, list]:
    prefixes = preview_sampling_failure_prefixes(lock)
    failures = source["samplingFailures"]
    if not isinstance(failures, list):
        return [], [failures]
    preview, other = [], []
    for failure in failures:
        (preview if _is_preview_failure(failure, prefixes) else other).append(failure)
    return preview, other


def expected_refusal_count(lock: dict, buckets: list[dict]) -> int:
    refusals = expected_refusals(lock)
    return sum(
        bucket["count"]
        for bucket in buckets
        if (bucket["httpStatus"] >= 500 or bucket["inBandError"])
        and (bucket["protocol"], bucket["httpStatus"]) in refusals
    )


def _maximum(rows: list[dict], key: str):
    values = _finite_values(rows, key)
    return None if values is None else max(values)


def ruled_saturation(lock: dict, metrics: list[dict], duration: float) -> dict:
    worker_peak = _maximum(metrics, "worker")
    if database_mean_ruling(lock):
        return {"worker": worker_peak, "databaseMean": time_mean(metrics, "database", duration)}
    return {"worker": worker_peak, "database": _maximum(metrics, "database")}


def failed(buckets) -> int:
    return sum(bucket["count"] for bucket in buckets if bucket["httpStatus"] >= 500 or bucket["inBandError"])


def nearest_rank(buckets, fraction):
    rank = math.ceil(sum(bucket["count"] for bucket in buckets) * fraction)
    for bucket in sorted(buckets, key=lambda b: b["durationMs"]):
        rank -= bucket["count"]
        if rank <= 0:
            return bucket["durationMs"]
    raise ValueError("empty latency population")


def receipt(lock: dict, lock_hash: str, source: dict, payload: bytes, artifact_url: str) -> dict:
    """Compute values from joint histograms and sampled rows, retaining failing values."""
    if source.get("schema") != "honua.capacity-observations/v1":
        raise ValueError("expected measured honua.capacity-observations/v1, not legacy aggregates")
    if source["lockSha256"] != lock_hash:
        raise ValueError("observations do not bind the supplied lock bytes")
    candidate = source["candidateIdentity"]
    producer = source["producer"]
    approved_repository = "honua-io/honua-server"
    approved_workflow = ".github/workflows/capacity-soak-candidate.yml"
    if (producer.get("repository") != approved_repository
            or producer.get("workflowPath") != approved_workflow
            or not str(producer.get("workflowRef", "")).startswith(f"{approved_repository}/{approved_workflow}@")):
        raise ValueError("observations were not emitted by the approved capacity signer")
    assert_candidate(candidate["serverRevision"], producer["sourceRevision"], source["observedRevision"])
    run_id = producer["runId"]
    if not re.fullmatch(rf"https://github.com/honua-io/honua-server/actions/runs/{run_id}/artifacts/[1-9][0-9]*", artifact_url):
        raise ValueError("raw artifact must belong to the producer Actions run")
    duration = (timestamp(source["window"]["endedAt"]) - timestamp(source["window"]["startedAt"])).total_seconds()
    if duration <= 0:
        raise ValueError("empty observation window")
    every_bucket = [bucket for interval in source["requests"] for bucket in interval["buckets"]]
    if sum(bucket["count"] for bucket in every_bucket) != source["requestCount"]:
        raise ValueError("empty or inconsistent request population")
    buckets = [bucket for bucket in every_bucket if bucket["protocol"] not in PREVIEW_PROTOCOLS]
    preview_buckets = [bucket for bucket in every_bucket if bucket["protocol"] in PREVIEW_PROTOCOLS]
    count = sum(bucket["count"] for bucket in buckets)
    if count <= 0:
        raise ValueError("empty GA request population")
    errors = failed(buckets)

    def percentile(fraction):
        return nearest_rank(buckets, fraction)

    metrics, workloads, recoveries = (source[name] for name in ("metrics", "workloads", "recoveries"))
    components = {name: _maximum(metrics, name) for name in ("worker", "database")}
    recovery_seconds = [{"seconds": (timestamp(e["recoveredAt"]) - timestamp(e["injectedAt"])).total_seconds()} for e in recoveries]
    values = dict(availability=(count-errors)/count, errorRate=errors/count,
                  p95LatencyMs=percentile(.95), p99LatencyMs=percentile(.99), throughputRps=count/duration,
                  queueAgeSeconds=_maximum(metrics, "queueAgeSeconds"),
                  saturationRatio=max(components.values()) if all(v is not None for v in components.values()) else None,
                  recoveryTimeSeconds=_maximum(recovery_seconds, "seconds"))
    common = {key: source[key] for key in ("candidateIdentity", "window", "topology")}
    references = ["observations"]
    populations = {
        name: dict(kind="ratio", sampleCount=count, numerator=numerator, denominator=denominator)
        for name, numerator, denominator in (("availability", count-errors, count), ("errorRate", errors, count), ("throughputRps", count, duration))
    }
    for name in values.keys() - populations.keys():
        populations[name] = dict(kind="distribution" if "Latency" in name else "duration" if name == "recoveryTimeSeconds" else "gauge",
                                 sampleCount=count if "Latency" in name else len(recoveries) if name == "recoveryTimeSeconds" else len(metrics)*len(components) if name == "saturationRatio" else len(metrics))
    doc = f"https://github.com/honua-io/honua-server/blob/{candidate['serverRevision']}/docs/internal/operations/capacity-soak-runbook.md"
    signals = {}
    for name, value in values.items():
        threshold = lock["thresholds"][name]
        passed = value is not None and (value <= threshold["value"] if threshold["operator"] == "<=" else value >= threshold["value"])
        signals[name] = dict(common, status="observed" if value is not None else "unobserved", value=value,
                             query=lock["queries"][name], owner=lock["owner"], alert=doc+"#failed-qualification", runbook=doc,
                             observationPopulation=populations[name], rawArtifactIds=references,
                             workloadDimensions=list(lock["supportedEnvelope"]),
                             thresholdVerdict=dict(operator=threshold["operator"], limit=threshold["value"], passed=passed))
    signals["saturationRatio"]["saturationComponents"] = {
        name: dict(value=value, sampleCount=len(metrics), rawArtifactIds=references) for name, value in components.items()}
    signals["recoveryTimeSeconds"]["recoveryEvidence"] = dict(events=recoveries, rawArtifactIds=references)
    drill = source.get("faultDrill")
    if drill is not None:
        # The fault period is marked so the consumer can exclude it from steady state and judge
        # the drill on its own evidence.
        signals["recoveryTimeSeconds"]["recoveryEvidence"]["faultWindow"] = drill["window"]
    exercised = {}
    for name, target in lock["supportedEnvelope"].items():
        observed = [row["dimensions"].get(name) for row in workloads]
        met = bool(observed) and all(value == target for value in observed)
        exercised[name] = dict(tier="preview" if name in PREVIEW_DIMENSIONS else "ga", candidateIdentity=candidate, window=source["window"], query=lock["workloadQueries"][name],
                               status="exercised" if met else "not-exercised", target=target,
                               observed=target if met else next((v for v in observed if v != target), None),
                               executionMode="candidate-topology", proxy=False, sampleCount=len(workloads),
                               observationPopulation=dict(kind="ratio", numerator=sum(v == target for v in observed), denominator=len(observed), sampleCount=len(observed)),
                               rawArtifactIds=references)
    ga_dimensions_exercised = all(w["status"] == "exercised" for name, w in exercised.items() if name not in PREVIEW_DIMENSIONS)
    preview_sigs = preview_signals(lock)
    preview_failures, non_preview_failures = split_sampling_failures(lock, source)
    refused = expected_refusal_count(lock, buckets)
    ruled_evaluation = dict(
        availability=(count - errors + refused) / count,
        errorRate=(errors - refused) / count,
        expectedRefusals=refused,
        saturation=ruled_saturation(lock, metrics, duration),
        previewSignals=sorted(preview_sigs),
        previewSamplingFailures=len(preview_failures),
    )
    required_signals_observed = all(value is not None for name, value in values.items() if name not in preview_sigs)
    complete = (not non_preview_failures and required_signals_observed
                and ga_dimensions_exercised
                and {event["dependency"] for event in recoveries} == {"worker", "database"}
                and (drill is None or drill.get("passed") is True))
    preview_count = sum(bucket["count"] for bucket in preview_buckets)
    preview = dict(gp=dict(
        tier="preview", protocols=sorted(PREVIEW_PROTOCOLS), rawArtifactIds=references,
        requests=dict(count=preview_count, errors=failed(preview_buckets),
                      p95LatencyMs=nearest_rank(preview_buckets, .95) if preview_count else None,
                      p99LatencyMs=nearest_rank(preview_buckets, .99) if preview_count else None),
        workloads={name: exercised[name] for name in sorted(PREVIEW_DIMENSIONS) if name in exercised}))
    return dict(common, schemaVersion=2, status="completed" if complete else "incomplete", evidenceScope="single-tenant-ga", profile="soak",
                lockSha256=lock_hash, observedRevision=source["observedRevision"], steadyStateSeconds=duration,
                envelope=lock["supportedEnvelope"], producer=source["producer"], signals=signals, workloads=exercised,
                gaPopulation=dict(excludedProtocols=sorted(PREVIEW_PROTOCOLS), requestCount=count, totalRequestCount=source["requestCount"]),
                ruledEvaluation=ruled_evaluation,
                previewEvidence=preview, faultDrill=drill,
                signingIdentity="https://github.com/"+source["producer"]["workflowRef"],
                signature="external:slsa-v1:capacity-evidence.zip",
                rawArtifacts=[dict(id="observations", kind="capacity-observations", path="capacity-observations.json",
                                   uri=artifact_url, sha256=digest(payload), observationCount=count)])


def write_bundle(output: Path, result: dict, payload: bytes) -> None:
    files = {"capacity-soak-receipt.json": (json.dumps(result, indent=2, allow_nan=False)+"\n").encode(),
             "capacity-observations.json": payload}
    if any(len(value) > 64*1024*1024 for value in files.values()):
        raise ValueError("capacity evidence file exceeds 64 MiB")
    if sum(map(len, files.values())) > 256*1024*1024 or len(files) > 64:
        raise ValueError("capacity evidence exceeds ZIP limits")
    with zipfile.ZipFile(output, "w", compression=zipfile.ZIP_DEFLATED) as archive:
        for name, value in files.items():
            archive.writestr(name, value)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--lock", required=True, type=Path)
    parser.add_argument("--observations", required=True, type=Path)
    parser.add_argument("--artifact-url", required=True)
    parser.add_argument("--out", required=True, type=Path)
    args = parser.parse_args()
    payload = args.observations.read_bytes()
    result = receipt(json.loads(args.lock.read_bytes()), digest(args.lock.read_bytes()), json.loads(payload), payload, args.artifact_url)
    write_bundle(args.out, result, payload)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
