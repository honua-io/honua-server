"""Independent populations and real HTTP outcomes for the capacity producer."""
from __future__ import annotations

import asyncio
import copy
from datetime import datetime, timedelta, timezone
import json
import os
import re
from pathlib import Path
import sys
import subprocess
import zipfile

import aiohttp
from aiohttp import web
import pytest
import httpx

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "scripts/soak"))
import capacity_evidence as emitter
import collect_capacity as collector_module
import drive_soak

LOCK_PATH = ROOT / "tests/python/fixtures/capacity/lock.json"
LOCK = json.loads(LOCK_PATH.read_bytes())
REVISION = "a" * 40
IMAGE = "sha256:" + "b" * 64
ARTIFACT = "https://github.com/honua-io/honua-server/actions/runs/123/artifacts/456"


# The soak must start after the lock's threshold freeze.
SOAK_START = datetime(2026, 11, 17, 2, tzinfo=timezone.utc)


def observations():
    start = SOAK_START
    window = dict(startedAt=collector_module.iso(start), endedAt=collector_module.iso(start+timedelta(hours=1)))
    ledger = []
    for minute in range(60):
        buckets = [dict(count=count, durationMs=latency, httpStatus=200, inBandError=False, protocol="FeatureServer")
                   for count, latency in ((68400, 200), (2880, 600), (720, 900))]
        if minute == 0:
            buckets[0]["count"] -= 2
            buckets.extend([dict(count=1, durationMs=200, httpStatus=status, inBandError=error, protocol="FeatureServer")
                            for status, error in ((500, False), (200, True))])
        ledger.append(dict(replica="honua", incarnation="container-1", startedAt=collector_module.iso(start+timedelta(minutes=minute)),
                           endedAt=collector_module.iso(start+timedelta(minutes=minute+1)), buckets=buckets))
    times = [collector_module.iso(start+timedelta(minutes=i)) for i in range(61)]
    return dict(schema="honua.capacity-observations/v1", candidateIdentity=dict(serverRevision=REVISION, imageDigest=IMAGE),
                observedRevision=REVISION, window=window, lockSha256=emitter.digest(LOCK_PATH.read_bytes()),
                topology=dict(replicas=[dict(id="honua", failureDomain="local-docker-host", imageDigest=IMAGE)],
                              database=dict(kind="postgres", failureDomain="local-docker-host"),
                              gpWorkers=1),
                producer=dict(repository="honua-io/honua-server", workflowPath=".github/workflows/capacity-soak-candidate.yml",
                              workflowRef="honua-io/honua-server/.github/workflows/capacity-soak-candidate.yml@refs/heads/candidate",
                              sourceRevision=REVISION, runId=123, runAttempt=1, predicateType="https://slsa.dev/provenance/v1"),
                samplingFailures=[], populationMode="complete-disjoint-intervals", samplePeriodSeconds=60,
                requestCount=4320000, requests=ledger,
                metrics=[dict(at=at, worker=.2, database=.4, queueAgeSeconds=7) for at in times],
                workloads=[dict(at=at, dimensions=copy.deepcopy(LOCK["supportedEnvelope"]), executionMode="candidate-topology", proxy=False) for at in times],
                recoveries=[dict(dependency=name, failure="stop-start", probe="dependency-and-serving-query",
                                 injectedAt=collector_module.iso(start+timedelta(minutes=30)), detectedAt=collector_module.iso(start+timedelta(minutes=30, seconds=1)),
                                 recoveredAt=collector_module.iso(start+timedelta(minutes=30, seconds=seconds)))
                            for name, seconds in (("worker", 2), ("database", 3))])


def intact_layers():
    """Data-integrity evidence in the producer's shape: full layers and an unchanged payload."""
    envelope = LOCK["supportedEnvelope"]
    payload = emitter.digest(b"maximum-payload")
    return dict(layerCounts=[envelope["featuresPerLayer"]] * envelope["layersPerService"],
                expectedFeaturesPerLayer=envelope["featuresPerLayer"], payloadSha256=payload,
                expectedPayloadSha256=payload, payloadIntact=True, passed=True)


def post_window_drill(source, stuck_job_ids=()):
    """Return the fixture with recoveries after the window and post-window drill evidence."""
    drilled = copy.deepcopy(source)
    end = emitter.timestamp(drilled["window"]["endedAt"])
    drilled["recoveries"] = [dict(event, injectedAt=collector_module.iso(end+timedelta(seconds=10*i+1)),
                                  detectedAt=collector_module.iso(end+timedelta(seconds=10*i+2)),
                                  recoveredAt=collector_module.iso(end+timedelta(seconds=10*i+5)))
                             for i, event in enumerate(drilled["recoveries"])]
    passed = not stuck_job_ids
    drilled["faultDrill"] = dict(window=dict(startedAt=collector_module.iso(end+timedelta(seconds=1)),
                                             endedAt=collector_module.iso(end+timedelta(seconds=40))),
                                 excludedFromMeasuredWindow=True, recoveries=drilled["recoveries"], recovered=True,
                                 dataIntegrity=intact_layers(), gpJobs=dict(stuckJobIds=list(stuck_job_ids), passed=passed),
                                 failures=[], passed=passed)
    return drilled


def emit(source=None):
    source = observations() if source is None else source
    payload = json.dumps(source, allow_nan=False).encode()
    return emitter.receipt(LOCK, emitter.digest(LOCK_PATH.read_bytes()), source, payload, ARTIFACT), payload


def test_analytical_population_values_and_metadata():
    result, payload = emit()
    expected = dict(availability=4319998/4320000, errorRate=2/4320000, p95LatencyMs=200, p99LatencyMs=600,
                    throughputRps=1200, queueAgeSeconds=7, saturationRatio=.4, recoveryTimeSeconds=3)
    assert {name: value["value"] for name, value in result["signals"].items()} == expected
    assert result["status"] == "completed"
    assert result["steadyStateSeconds"] == 3600
    assert result["rawArtifacts"][0]["sha256"] == emitter.digest(payload)
    assert result["signals"]["saturationRatio"]["observationPopulation"] == {"kind": "gauge", "sampleCount": 122}
    assert result["signals"]["throughputRps"]["observationPopulation"] == {"kind": "ratio", "numerator": 4320000, "denominator": 3600, "sampleCount": 4320000}
    for signal in result["signals"].values():
        assert signal["window"] == result["window"]
        assert signal["candidateIdentity"] == result["candidateIdentity"]
        assert signal["thresholdVerdict"]["passed"] is True
    for workload in result["workloads"].values():
        assert workload["sampleCount"] == 61
        assert workload["status"] == "exercised"


def test_maximum_payload_preserves_geometry_and_attributes():
    feature = dict(attributes=dict(objectid=10000, name="Hawaiʻi", description="initial", missing=None),
                   geometry=dict(x=-157.8, y=21.3, z=4, m=7, spatialReference=dict(wkid=4326)))
    original = copy.deepcopy(feature)
    feature["attributes"]["description"] = collector_module.padded_description(feature, 1048576)
    assert len(collector_module.feature_bytes(feature)) == 1048576
    assert feature["geometry"] == original["geometry"]
    assert feature["attributes"]["objectid"] == 10000
    assert feature["attributes"]["name"] == "Hawaiʻi"
    assert feature["attributes"]["missing"] is None


def test_collector_populations_match_the_canonical_soak_profile():
    profile = (ROOT / "tests/dotnet/Honua.TestKit/Performance/LoadTestProfile.cs").read_text()
    declaration = profile.split("public static LoadTestProfile Soak", 1)[1].split("= new(", 1)[1].split(";", 1)[0]
    names = ("FeatureQueryUsers", "SpatialQueryUsers", "OgcFeaturesUsers", "CqlUsers", "ConnectionPoolUsers", "MemoryStressUsers", "ODataUsers", "TilesUsers")
    counts = [int(re.search(rf"{name}:\s*(\d+)", declaration)[1]) for name in names]
    assert counts == [count for _, count in collector_module.MIX]


def test_zip_contains_exact_receipt_and_cited_raw_bytes(tmp_path):
    result, payload = emit()
    output = tmp_path / "capacity-evidence.zip"
    emitter.write_bundle(output, result, payload)
    with zipfile.ZipFile(output) as archive:
        assert sorted(archive.namelist()) == ["capacity-observations.json", "capacity-soak-receipt.json"]
        assert archive.read("capacity-observations.json") == payload
        assert json.loads(archive.read("capacity-soak-receipt.json")) == result


@pytest.mark.parametrize("field", ["worker", "database", "queueAgeSeconds"])
def test_missing_metric_is_not_defaulted_to_zero(field):
    source = observations()
    source["metrics"][5][field] = None
    result, _ = emit(source)
    expected_status = "completed" if field == "queueAgeSeconds" else "incomplete"
    assert result["status"] == expected_status
    signal = result["signals"]["queueAgeSeconds" if field == "queueAgeSeconds" else "saturationRatio"]
    assert signal["value"] is None
    assert signal["status"] == "unobserved"
    assert signal["thresholdVerdict"]["passed"] is False


def test_unfilled_ga_dimension_and_sampling_failures_cannot_claim_completion():
    source = observations()
    source["workloads"][3]["dimensions"]["layersPerService"] = 3
    result, _ = emit(source)
    assert result["status"] == "incomplete"
    assert result["workloads"]["layersPerService"]["observed"] == 3
    assert result["workloads"]["layersPerService"]["status"] == "not-exercised"
    source = observations()
    source["samplingFailures"] = ["missed database sample"]
    assert emit(source)[0]["status"] == "incomplete"


def test_candidate_source_mismatch_refused_before_emitting():
    source = observations()
    source["producer"]["sourceRevision"] = "c" * 40
    with pytest.raises(ValueError, match="workflow source"):
        emit(source)
    with pytest.raises(ValueError, match="workflow source"):
        emitter.assert_candidate(REVISION, REVISION, "c"*40)


@pytest.mark.parametrize("field,value", [
    ("repository", "honua-io/another-repository"),
    ("workflowPath", ".github/workflows/load-soak-nightly.yml"),
    ("workflowRef", "honua-io/honua-server/.github/workflows/load-soak-nightly.yml@refs/heads/candidate"),
])
def test_only_the_approved_candidate_workflow_can_emit_evidence(field, value):
    source = observations()
    source["producer"][field] = value
    with pytest.raises(ValueError, match="approved capacity signer"):
        emit(source)


def test_reusable_invocation_records_the_called_workflow_not_the_caller():
    called = "honua-io/honua-server/.github/workflows/capacity-soak-candidate.yml@refs/heads/candidate"
    producer = collector_module.producer_identity(dict(
        GITHUB_REPOSITORY="honua-io/honua-server", GITHUB_SHA=REVISION, GITHUB_RUN_ID="123", GITHUB_RUN_ATTEMPT="1",
        GITHUB_WORKFLOW_REF="honua-io/honua-server/.github/workflows/release-caller.yml@refs/heads/candidate",
        CAPACITY_SIGNER_WORKFLOW_REF=called))
    assert producer["workflowRef"] == called
    source = observations()
    source["producer"] = {**source["producer"], **producer}
    assert emit(source)[0]["producer"]["workflowRef"] == called
    with pytest.raises(KeyError):
        collector_module.producer_identity(dict(GITHUB_REPOSITORY="honua-io/honua-server", GITHUB_SHA=REVISION,
                                                GITHUB_RUN_ID="123", GITHUB_RUN_ATTEMPT="1", GITHUB_WORKFLOW_REF=called))


def test_legacy_aggregate_cannot_be_expanded_into_raw_observations():
    with pytest.raises(ValueError, match="not legacy aggregates"):
        emit({"allRequestCount": 4320000, "p95Ms": 200})


def test_artifact_from_another_run_is_refused():
    source = observations()
    payload = json.dumps(source).encode()
    with pytest.raises(ValueError, match="producer Actions run"):
        emitter.receipt(LOCK, source["lockSha256"], source, payload, ARTIFACT.replace("/123/", "/124/"))


def test_disjoint_interval_boundaries_include_empty_intervals():
    start = datetime(2026, 9, 29, 2, tzinfo=timezone.utc)
    ledger = collector_module.RequestLedger("honua", "container-1")
    ledger.started = start
    ledger.record(start, 10, 200, False, "FeatureServer")
    ledger.record(start+timedelta(seconds=30), 20, 500, False, "FeatureServer")
    ledger.ended = start+timedelta(seconds=95)
    ledger.record(ledger.ended, 99, 200, False, "FeatureServer")
    rows = ledger.intervals()
    assert len(rows) == 4
    assert [sum(b["count"] for b in row["buckets"]) for row in rows] == [1, 1, 0, 0]
    assert ledger.observed_count == 2
    assert rows[0]["startedAt"] == collector_module.iso(start)
    assert rows[-1]["endedAt"] == collector_module.iso(ledger.ended)
    assert all(a["endedAt"] == b["startedAt"] for a, b in zip(rows, rows[1:]))


def test_real_http_outcomes_include_in_band_errors_and_timeouts():
    async def exercise():
        async def respond(request):
            kind = request.match_info["kind"]
            if kind == "timeout":
                await asyncio.sleep(.1)
            if kind == "malformed":
                return web.Response(text="{", content_type="application/json")
            if kind == "gpfailed":
                return web.json_response(dict(jobStatus="esriJobFailed"))
            if kind == "problem":
                return web.json_response(dict(type="https://tools.ietf.org/html/rfc9110#section-15.5.1", title="Invalid request", status=400), content_type="application/problem+json")
            return web.json_response({"error": {"code": 400}} if kind == "inband" else {"features": []}, status=500 if kind == "server" else 200)
        app = web.Application()
        app.router.add_get("/{kind}", respond)
        runner = web.AppRunner(app)
        await runner.setup()
        site = web.TCPSite(runner, "127.0.0.1", 0)
        await site.start()
        port = site._server.sockets[0].getsockname()[1]
        ledger = collector_module.RequestLedger("honua", "fixture")
        ledger.started = collector_module.now()
        try:
            async with aiohttp.ClientSession(timeout=aiohttp.ClientTimeout(total=.03)) as session:
                for kind in ("success", "server", "inband", "malformed", "problem", "timeout"):
                    await collector_module.observe_request(session, f"http://127.0.0.1:{port}/{kind}", ledger, "/rest/services/test/FeatureServer/0/query")
            ledger.ended = collector_module.now()
            buckets = ledger.intervals()[0]["buckets"]
            outcomes = {(status, error): sum(b["count"] for b in buckets if (b["httpStatus"], b["inBandError"]) == (status, error))
                        for status, error in ((200, False), (500, False), (200, True), (599, True))}
            assert outcomes == {(200, False): 1, (500, False): 1, (200, True): 3, (599, True): 1}
            assert ledger.observed_count == 6
            assert all(b["durationMs"] >= 0 and b["protocol"] == "FeatureServer" for b in buckets)
            assert next(b["durationMs"] for b in buckets if b["httpStatus"] == 599) >= 25
            # The GP/probe client must join the same population, including a
            # semantic job failure carried by HTTP 200.
            ledger.ended = None
            async with httpx.AsyncClient(transport=collector_module.RecordingTransport(ledger)) as client:
                response = await client.get(f"http://127.0.0.1:{port}/gpfailed")
                assert response.json() == dict(jobStatus="esriJobFailed")
            ledger.ended = collector_module.now()
            assert ledger.observed_count == 7
            assert sum(b["count"] for row in ledger.intervals() for b in row["buckets"] if b["inBandError"]) == 5
        finally:
            await runner.cleanup()
    asyncio.run(exercise())


def test_sampler_retains_served_dimensions_and_actual_dependency_measurements(monkeypatch):
    import argparse
    from types import SimpleNamespace

    feature = dict(attributes=dict(objectid=10000, description=""), geometry=dict(x=-157.8, y=21.3, spatialReference=dict(wkid=4326)))
    feature["attributes"]["description"] = collector_module.padded_description(feature, 1048576)

    async def docker(*args):
        if args[:2] == ("docker", "inspect"):
            return json.dumps([{"Config": {"Env": ["ExecutionAdmission__MaxConcurrentJobsGlobal=1"]}}])
        if args[:2] == ("docker", "stats"):
            return "40.00%"
        if args[:2] == ("docker", "info"):
            return "4"
        raise AssertionError(f"Unexpected dependency command: {args}")

    monkeypatch.setattr(collector_module, "command", docker)

    async def exercise():
        async def serve(request):
            if request.path == "/api/v1/capabilities/manifest":
                document = dict(server=dict(deploymentRevision=REVISION, deploymentEnvironment="Production"),
                                scope=dict(tenantSource="Default"), capabilities=[])
            elif request.path == "/rest/services":
                # The real root also lists built-ins, which are not published services.
                document = dict(services=[dict(name="test", type="FeatureServer"), dict(name="test", type="GPServer"),
                                          dict(name="Utilities/PrintingTools", type="GPServer"), dict(name="World", type="GeocodeServer")])
            elif request.path.endswith("/FeatureServer"):
                document = dict(layers=[dict(id=i) for i in range(4)])
            elif request.path.endswith("/query"):
                document = dict(count=10000) if request.query.get("returnCountOnly") == "true" else dict(features=[feature])
            else:
                assert request.path == "/monitoring/metrics/connection-pool"
                document = dict(utilization=.4, hasUtilizationData=True)
            return web.json_response(document)
        app = web.Application()
        app.router.add_get("/{tail:.*}", serve)
        runner = web.AppRunner(app)
        await runner.setup()
        site = web.TCPSite(runner, "127.0.0.1", 0)
        await site.start()
        port = site._server.sockets[0].getsockname()[1]
        try:
            collector = collector_module.Collector(argparse.Namespace(base_url=f"http://127.0.0.1:{port}", admin_key="fixture"), LOCK)
            collector.payload_id = 10000
            collector.users = [SimpleNamespace(done=lambda: False), SimpleNamespace(done=lambda: False), SimpleNamespace(done=lambda: True)]
            collector.driver.gp.add(queueDepth=3, executing=1, oldestQueueAgeSeconds=7)
            async with httpx.AsyncClient() as client:
                at = await collector.sample(client)
            assert collector.failures == []
            assert collector.metrics == [dict(at=collector_module.iso(at), worker=.1, database=.4, queueAgeSeconds=7)]
            # A configured target of 170 users / 100 queued jobs must not replace
            # two live users / three actually observed queued jobs.
            assert collector.workloads[0]["dimensions"] == dict(tenants=1, services=1, layersPerService=4, featuresPerLayer=10000,
                                                               maximumFeaturePayloadBytes=1048576, concurrentVirtualUsers=2, gpWorkers=1, gpQueueDepth=3)
            assert collector.workloads[0]["proofs"]["layerCounts"] == [dict(count=10000)]*4
        finally:
            await runner.cleanup()
    asyncio.run(exercise())


def test_gp_polling_retains_executing_jobs_until_terminal_state():
    import argparse

    async def exercise():
        driver = drive_soak.SoakDriver(argparse.Namespace(base_url="http://fixture", admin_key="fixture", unexercised=[], gp_interval=1), LOCK)
        states = iter(("esriJobSubmitted", "esriJobExecuting", "esriJobExecuting", "esriJobSucceeded"))
        submissions = 0
        polls = 0

        def serve(request):
            nonlocal submissions, polls
            if request.method == "POST":
                submissions += 1
                return httpx.Response(200, json={"jobId": "job-1"} if submissions == 1 else {"error": {"code": 503}})
            polls += 1
            return httpx.Response(200, json={"jobStatus": next(states)})

        async def next_poll(started, interval):
            if polls == 4:
                driver._stop.set()

        driver._sleep_until_next = next_poll
        async with httpx.AsyncClient(transport=httpx.MockTransport(serve)) as client:
            await driver.drive_gp_queue(client)
        rows = [row for row in driver.gp.samples if "queueDepth" in row]
        assert [row["queueDepth"] for row in rows] == [1, 0, 0, 0]
        assert [row["executing"] for row in rows] == [0, 1, 1, 0]
        assert [row["observedJobs"] for row in rows] == [0, 0, 0, 1]
        assert [row["admissionRejections"] for row in rows] == [0, 1, 2, 3]
        assert len([row for row in driver.gp.samples if "jobLeftQueue" in row]) == 1
    asyncio.run(exercise())


@pytest.mark.parametrize("admit_queue", [True, False])
def test_gp_driver_offers_the_queue_envelope_and_never_counts_rejections(admit_queue):
    import argparse

    async def exercise():
        driver = drive_soak.SoakDriver(argparse.Namespace(base_url="http://fixture", admin_key="fixture", unexercised=[],
                                               gp_interval=1, gp_queue_depth=100, gp_workers=1), LOCK)
        submissions, cycles = 0, 0

        def serve(request):
            nonlocal submissions
            if request.method == "POST":
                index = submissions
                submissions += 1
                return httpx.Response(200, json={"jobId": f"job-{index}"} if admit_queue or index == 0 else {"error": {"code": 503}})
            return httpx.Response(200, json={"jobStatus": "esriJobExecuting" if request.url.path.endswith("job-0") else "esriJobSubmitted"})

        async def next_poll(started, interval):
            nonlocal cycles
            cycles += 1
            if cycles == 2:
                driver._stop.set()

        driver._sleep_until_next = next_poll
        async with httpx.AsyncClient(transport=httpx.MockTransport(serve)) as client:
            await driver.drive_gp_queue(client)
        rows = [row for row in driver.gp.samples if "queueDepth" in row]
        assert submissions == (101 if admit_queue else 201)
        assert [row["queueDepth"] for row in rows] == ([100, 100] if admit_queue else [0, 0])
        assert [row["executing"] for row in rows] == [1, 1]
        assert [row["admissionRejections"] for row in rows] == ([0, 0] if admit_queue else [100, 200])
    asyncio.run(exercise())


def test_captured_gp_errors_invalidate_observations_without_task_exception():
    import argparse
    collector = collector_module.Collector(argparse.Namespace(base_url="http://fixture", admin_key="fixture"), LOCK)
    collector.driver.gp.errors.extend(["submitJob: HTTP 500", "jobStatus job-1: timeout"])
    collector.capture_gp_errors()
    collector.capture_gp_errors()
    assert collector.failures == ["GP sampling: submitJob: HTTP 500", "GP sampling: jobStatus job-1: timeout"]
    source = observations()
    source["samplingFailures"] = collector.failures
    result, _ = emit(source)
    assert result["status"] == "completed"
    assert result["ruledEvaluation"]["previewSamplingFailures"] == 2
    source["samplingFailures"] = ["missed database sample"]
    assert emit(source)[0]["status"] == "incomplete"


def test_2026_10_28_ruling_fields_applied_in_receipt():
    source = observations()
    # Replace 200 ok requests in minute 0 with expected HTTP 413 OGC-API-Tiles problem+json refusals.
    source["requests"][0]["buckets"][0]["count"] -= 5000
    source["requests"][0]["buckets"].append(
        dict(count=5000, durationMs=150, httpStatus=413, inBandError=True, protocol="OGC-API-Tiles")
    )
    # Spiky database pool utilization peaking at 1.0 with a trapezoid time-mean below 0.85.
    for index, row in enumerate(source["metrics"]):
        row["database"] = 1.0 if index in (10, 20) else 0.65
        row["queueAgeSeconds"] = None
    source["samplingFailures"] = ["GP sampling: submitJob: HTTP 500"]

    result, _ = emit(source)
    assert result["status"] == "completed"

    # Raw signal values and thresholdVerdict stay raw for check_capacity_soak.py compatibility.
    assert result["signals"]["availability"]["value"] == (4320000 - 5002) / 4320000
    assert result["signals"]["availability"]["thresholdVerdict"]["passed"] is False
    assert result["signals"]["errorRate"]["value"] == 5002 / 4320000
    assert result["signals"]["saturationRatio"]["value"] == 1.0
    assert result["signals"]["saturationRatio"]["thresholdVerdict"]["passed"] is False
    assert result["signals"]["queueAgeSeconds"]["value"] is None
    assert result["signals"]["queueAgeSeconds"]["status"] == "unobserved"

    # Ruled evaluation applies the 2026-10-28 ruling fields (refusals, db time-mean, preview signals/failures).
    ruled = result["ruledEvaluation"]
    assert ruled["expectedRefusals"] == 5000
    assert ruled["availability"] == (4320000 - 2) / 4320000
    assert ruled["errorRate"] == 2 / 4320000
    assert ruled["previewSignals"] == ["queueAgeSeconds"]
    assert ruled["previewSamplingFailures"] == 1
    assert ruled["saturation"]["worker"] == 0.2
    expected_db_mean = (2 * 60 * (0.65 + 1.0) + 56 * 60 * 0.65) / 3600
    assert ruled["saturation"]["databaseMean"] == pytest.approx(expected_db_mean)
    assert ruled["saturation"]["databaseMean"] <= LOCK["thresholds"]["saturationRatio"]["value"]


def test_queue_age_uses_the_time_of_the_observed_status_response(monkeypatch):
    import argparse
    from types import SimpleNamespace

    elapsed = 0
    monkeypatch.setattr(drive_soak, "time", SimpleNamespace(monotonic=lambda: elapsed))

    async def exercise():
        driver = drive_soak.SoakDriver(argparse.Namespace(base_url="http://fixture", admin_key="fixture", unexercised=[], gp_interval=1), LOCK)

        def serve(request):
            nonlocal elapsed
            if request.method == "POST":
                elapsed = 2
                return httpx.Response(200, json={"jobId": "job-1"})
            elapsed = 5
            return httpx.Response(200, json={"jobStatus": "esriJobSubmitted"})

        async def stop(started, interval):
            driver._stop.set()

        driver._sleep_until_next = stop
        async with httpx.AsyncClient(transport=httpx.MockTransport(serve)) as client:
            await driver.drive_gp_queue(client)
        assert driver.gp.samples[-1]["oldestQueueAgeSeconds"] == 5
    asyncio.run(exercise())


@pytest.mark.parametrize("outcome", ["success", "http-rejection", "inband-error", "feature-failure", "lost-ordinate"])
def test_maximum_payload_requires_an_accepted_http_write_and_exact_roundtrip(outcome):
    import argparse

    async def exercise():
        original = dict(attributes=dict(objectid=10000, name="fixture", description="initial", noData=None),
                        geometry=dict(x=-157.8, y=21.3, z=4, m=7, spatialReference=dict(wkid=4326)))
        stored = copy.deepcopy(original)
        submitted = []

        async def serve(request):
            nonlocal stored
            if request.method == "POST":
                assert request.path.endswith("/updateFeatures")
                assert request.headers["X-API-Key"] == "fixture"
                form = await request.post()
                rows = json.loads(form["features"])
                assert len(rows) == 1
                submitted.append(rows[0])
                assert len(collector_module.feature_bytes(rows[0])) == 1048576
                assert rows[0]["geometry"] == original["geometry"]
                assert rows[0]["attributes"]["name"] == "fixture"
                assert rows[0]["attributes"]["noData"] is None
                if outcome == "http-rejection":
                    return web.Response(status=413)
                if outcome == "inband-error":
                    return web.json_response(dict(error=dict(code=400)))
                if outcome == "feature-failure":
                    return web.json_response(dict(updateResults=[dict(objectId=10000, success=False)]))
                stored = rows[0]
                if outcome == "lost-ordinate":
                    stored["geometry"]["m"] = 8  # Same encoded length; size alone cannot catch this.
                return web.json_response(dict(updateResults=[dict(objectId=10000, success=True)]))
            return web.json_response(dict(features=[stored]))
        app = web.Application(client_max_size=2*1048576)
        app.router.add_route("*", "/{tail:.*}", serve)
        runner = web.AppRunner(app)
        await runner.setup()
        site = web.TCPSite(runner, "127.0.0.1", 0)
        await site.start()
        port = site._server.sockets[0].getsockname()[1]
        try:
            collector = collector_module.Collector(argparse.Namespace(base_url=f"http://127.0.0.1:{port}", admin_key="fixture"), LOCK)
            async with httpx.AsyncClient() as client:
                if outcome == "success":
                    await collector.establish_payload(client)
                    assert stored["geometry"] == original["geometry"]
                    assert len(collector_module.feature_bytes(stored)) == 1048576
                else:
                    with pytest.raises(ValueError, match="maximum-payload"):
                        await collector.establish_payload(client)
            assert len(submitted) == 1
        finally:
            await runner.cleanup()
    asyncio.run(exercise())


def verify_release_contract(tools_path: Path, output: Path):
    """Run the real release verifier, including wrong-source ZIP attestation rejection.

    This is an explicit integration entrypoint, not a skipped dependency in the unit suite.
    The certificate-shaped input represents gh's already-verified output; it is
    never represented as cryptographic or hosted-run qualification.
    """
    sys.path.insert(0, str(tools_path))
    import check_capacity_soak as gate
    from extract_capacity_evidence import extract
    # The frozen lock requires a post-window fault drill.
    result, payload = emit(post_window_drill(observations()))
    bundle = output / "capacity-evidence.zip"
    emitter.write_bundle(bundle, result, payload)
    extract(bundle, output / "extracted")
    assert gate.evaluate(LOCK, result, emitter.digest(LOCK_PATH.read_bytes()), REVISION, output / "extracted", IMAGE) == []
    bundle_hash = emitter.digest(bundle.read_bytes())
    certificate = dict(buildSignerURI="https://github.com/"+result["producer"]["workflowRef"],
                       sourceRepositoryURI="https://github.com/honua-io/honua-server", sourceRepositoryDigest=REVISION,
                       runnerEnvironment="github-hosted", runInvocationURI="https://github.com/honua-io/honua-server/actions/runs/123/attempts/1")
    verified = [dict(verificationResult=dict(signature=dict(certificate=certificate), statement=dict(
        subject=[dict(name=bundle.name, digest=dict(sha256=bundle_hash))], predicateType="https://slsa.dev/provenance/v1",
        predicate=dict(buildDefinition=dict(resolvedDependencies=[dict(digest=dict(gitCommit=REVISION))])))))]
    assert gate.bind_attestation(verified, bundle_hash, result, REVISION) == []
    wrong = copy.deepcopy(verified)
    wrong[0]["verificationResult"]["signature"]["certificate"]["sourceRepositoryDigest"] = "c" * 40
    wrong[0]["verificationResult"]["statement"]["predicate"]["buildDefinition"]["resolvedDependencies"][0]["digest"]["gitCommit"] = "c" * 40
    failures = gate.bind_attestation(wrong, bundle_hash, result, REVISION)
    assert any("attested source commit" in failure for failure in failures), failures
    assert any("SLSA resolved source" in failure for failure in failures), failures
    verification_path = output / "verified.json"
    cli = [sys.executable, str(tools_path / "check_capacity_soak.py"), "--lock", str(LOCK_PATH),
           "--receipt", str(output / "extracted/capacity-soak-receipt.json"), "--artifact-root", str(output / "extracted"),
           "--expected-revision", REVISION, "--expected-image-digest", IMAGE, "--bundle", str(bundle), "--attestation", str(verification_path)]
    verification_path.write_text(json.dumps(verified))
    passed = subprocess.run(cli, capture_output=True, text=True)
    assert passed.returncode == 0, passed.stdout + passed.stderr
    verification_path.write_text(json.dumps(wrong))
    refused = subprocess.run(cli, capture_output=True, text=True)
    assert refused.returncode == 1 and "attested source commit" in refused.stdout, refused.stdout + refused.stderr
    # Producer preflight uses the real frozen evaluator/content binder but cannot
    # issue a completed-run verdict from inside the still-running producing job.
    verification_path.write_text(json.dumps(verified))
    preflight = [sys.executable, str(ROOT / "scripts/soak/producer_preflight.py"), *cli[2:],
                 "--expected-run-id", "123", "--expected-run-attempt", "1",
                 "--expected-workflow-ref", result["producer"]["workflowRef"]]
    env = dict(os.environ, PYTHONPATH=str(tools_path))
    passed = subprocess.run(preflight, env=env, capture_output=True, text=True)
    assert passed.returncode == 0 and "completed-run release admission pending" in passed.stdout, passed.stdout + passed.stderr
    certificate["runnerEnvironment"] = "self-hosted"
    verification_path.write_text(json.dumps(verified))
    passed = subprocess.run(preflight, env=env, capture_output=True, text=True)
    assert passed.returncode == 0, passed.stdout + passed.stderr
    # Exactly those bytes still cannot qualify through the independent consumer
    # without approved runner metadata/policy; preflight is not an alternate gate.
    refused = subprocess.run(cli, capture_output=True, text=True)
    assert refused.returncode == 1, refused.stdout + refused.stderr
    wrong[0]["verificationResult"]["signature"]["certificate"]["runnerEnvironment"] = "self-hosted"
    verification_path.write_text(json.dumps(wrong))
    refused = subprocess.run(preflight, env=env, capture_output=True, text=True)
    assert refused.returncode == 1 and "attested source commit" in refused.stdout, refused.stdout + refused.stderr
    print("release checker: positive ZIP accepted; wrong-source ZIP attestation rejected")



@pytest.mark.parametrize(("tenant_source", "multi_tenancy", "expected"), [
    ("Default", False, True),
    (None, False, True),  # tenant context off: the manifest omits the source
    ("Header", False, False),
    ("Default", True, False),
])
def test_single_tenant_rule_accepts_an_omitted_tenant_source(tenant_source, multi_tenancy, expected):
    capabilities = {"admin.multi-tenancy": {"available": multi_tenancy}}
    assert drive_soak.is_single_tenant({"tenantSource": tenant_source}, capabilities) is expected


if __name__ == "__main__":
    import tempfile
    with tempfile.TemporaryDirectory() as directory:
        verify_release_contract(Path(sys.argv[1]).resolve(), Path(directory))

