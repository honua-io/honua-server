# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Checks on a running conformance environment, over HTTP and without an SDK.

SDK_CONFORMANCE_ENVIRONMENT names the environment.json that environment.py wrote. The file name keeps these
checks out of the normal test discovery, so they fail and never skip when nothing is running.
"""

from __future__ import annotations

import http.client
import json
import os
from pathlib import Path
import subprocess
import sys
import time
import unittest
from urllib.error import HTTPError
from urllib.parse import urlencode
from urllib.request import Request, urlopen

import grpc

SUITE_DIR = Path(__file__).resolve().parent
sys.path[:0] = [str(SUITE_DIR), str(SUITE_DIR / "faults")]

from assertions import ScenarioRun, failures  # noqa: E402
from grpc_messages import texts_of  # noqa: E402
from process_runs import SCENARIO_RUNS, ProcessClient, hash_of  # noqa: E402

SERVICE = "/rest/services/sdk_conformance/FeatureServer"
READY_SECONDS_LIMIT = 180
TIMEOUT_SECONDS = 60
FEATURE_SERVICE = "/geospatial.v1.FeatureService"
EDITABLE_LAYER, REPLICA_LAYER, POINTS_LAYER, EDGE_LAYER, FILE_LAYER = 72006, 72007, 72001, 72003, 72008
FILTERED_LAYER, UNKNOWN_LAYER = 72005, 79999


def setUpModule() -> None:
    global ENVIRONMENT, EXPECTED, SCENARIOS
    ENVIRONMENT = json.loads(Path(os.environ["SDK_CONFORMANCE_ENVIRONMENT"]).read_text(encoding="utf-8"))
    EXPECTED = json.loads(Path(ENVIRONMENT["expectedPath"]).read_text(encoding="utf-8"))
    SCENARIOS = json.loads(Path(ENVIRONMENT["scenariosPath"]).read_text(encoding="utf-8"))


def fetch(url, body=None, method=None):
    request = Request(url, data=body, method=method,
                      headers={"X-API-Key": ENVIRONMENT["apiKey"]})
    with urlopen(request, timeout=TIMEOUT_SECONDS) as response:
        return response.read()


def query(layer, base="proxyUrl", **parameters):
    parameters = {"where": "1=1", "f": "json", **parameters}
    return fetch(f"{ENVIRONMENT[base]}{SERVICE}/{layer}/query?{urlencode(parameters)}")


def count(layer, base="proxyUrl", where="1=1"):
    return json.loads(query(layer, base, where=where, returnCountOnly="true"))["count"]


def operation(path, **form):
    document = json.loads(fetch(f"{ENVIRONMENT['proxyUrl']}{SERVICE}/{path}", urlencode({"f": "json", **form}).encode()))
    if "error" in document:
        raise AssertionError(f"{path}: {document['error']}")
    return document


def buffered_ids(**layer):
    """The object ids in the result of a buffer that does not dissolve, once its job has ended."""
    rows = ProcessClient(ENVIRONMENT).rows(
        "analytics.buffer-aggregate", {"distance": 10, "unit": "meters", "dissolve": False, **layer})
    return [int(row["properties"]["objectid"]) for row in rows]


def control(method, path, base="proxyControlUrl"):
    return json.loads(fetch(ENVIRONMENT[base] + path, method=method))


def arm(**fault):
    fetch(ENVIRONMENT["proxyControlUrl"] + "/faults", json.dumps(fault).encode())


def varint(number):
    low, rest = number & 0x7F, number >> 7
    return bytes([low | 0x80]) + varint(rest) if rest else bytes([low])


def message_of(fields):
    """A protobuf message from pairs of a field number and its text or whole number."""
    return b"".join(
        varint(number << 3 | 2) + varint(len(value.encode())) + value.encode() if isinstance(value, str)
        else varint(number << 3) + varint(value) for number, value in fields)


def call(method, *fields, prefix=""):
    """One gRPC call on the layer in the first fields, through the proxy and on a connection of its own."""
    options = [("grpc.use_local_subchannel_pool", 1), ("grpc.enable_retries", 0)]
    with grpc.insecure_channel(ENVIRONMENT["proxyUrl"].removeprefix("http://"), options=options) as channel:
        return channel.unary_unary(f"{prefix}{FEATURE_SERVICE}/{method}")(
            message_of([(1, EXPECTED["service"]["name"]), *fields]), timeout=TIMEOUT_SECONDS)


def change_data(command):
    subprocess.run([ENVIRONMENT["dataCommand"], command], check=True, capture_output=True, text=True)


def add_row(name):
    feature = {"attributes": {"name": name, "status": "new", "priority": 1, "amount": 1}, "geometry": {"x": -157.8, "y": 21.3}}
    result, = operation(f"{EDITABLE_LAYER}/applyEdits", adds=json.dumps([feature]))["addResults"]
    if not result["success"]:
        raise AssertionError(f"the row {name} was not added: {result}")


class LiveEnvironmentTests(unittest.TestCase):
    def setUp(self):
        for path in ("/faults", "/log"):
            control("DELETE", path)
        control("DELETE", "/log", base="secondOriginControlUrl")
        change_data("reset")

    def fired(self, outcome):
        return [entry for entry in control("GET", "/log")
                if entry["event"] == "response" and entry["outcome"] == outcome and entry["fault"]]

    def test_the_environment_was_ready_in_time(self):
        self.assertLessEqual(ENVIRONMENT["readySeconds"], READY_SECONDS_LIMIT)

    def test_every_layer_holds_the_expected_rows(self):
        layers = {layer["name"]: layer["id"] for layer in EXPECTED["service"]["layers"]}
        self.assertEqual(layers["points_50k"], POINTS_LAYER)
        for base in ("serverUrl", "proxyUrl", "prefixedUrl"):
            for name, layer in layers.items():
                with self.subTest(base=base, layer=name):
                    self.assertEqual(count(layer, base), EXPECTED["layers"][name]["count"])

    def test_a_replica_receives_the_server_edit_even_when_the_first_reply_is_lost(self):
        replica = operation("createReplica", replicaName="live-check", layers=REPLICA_LAYER, syncModel="perLayer")
        self.assertEqual(len(replica["layers"][0]["features"]), EXPECTED["layers"]["replica"]["count"])
        change_data("server-edit")
        arm(kind="drop-response", match={"path": "/synchronizeReplica$"})

        def synchronize():
            return operation("synchronizeReplica", replicaID=replica["replicaID"], syncDirection="download",
                             replicaServerGen=replica["layerServerGens"][0]["serverGen"])["edits"][0]

        with self.assertRaises((ConnectionError, http.client.HTTPException, OSError)):
            synchronize()
        edits = synchronize()
        after_edit = EXPECTED["layers"]["replica"]["afterServerEdit"]
        self.assertEqual(sorted(edits["deleteIds"]), after_edit["deletedIds"])
        for received, expected in (("addFeatures", "addedIds"), ("updateFeatures", "updatedIds")):
            self.assertEqual(sorted(row["attributes"]["objectid"] for row in edits[received]), after_edit[expected])
        self.assertEqual(len(self.fired("response-dropped")), 1)

    def test_an_edit_whose_reply_is_lost_leaves_exactly_one_row(self):
        arm(kind="drop-response", match={"path": "/applyEdits$"})
        with self.assertRaises((ConnectionError, http.client.HTTPException, OSError)):
            add_row("lost reply")
        self.assertEqual(count(EDITABLE_LAYER, where="name = 'lost reply'"), 1)
        self.assertEqual([entry["upstreamStatus"] for entry in self.fired("response-dropped")], [200])

    def test_a_grpc_edit_whose_reply_is_lost_is_applied_once_when_repeated(self):
        first_id = EXPECTED["layers"]["editable"]["firstRow"]["id"]
        key = f"live check {time.time()}"
        edit = [(2, EDITABLE_LAYER), (5, first_id), (8, key)]
        arm(kind="drop-response", match={"path": "/ApplyEdits$"})
        with self.assertRaises(grpc.RpcError) as raised:
            call("ApplyEdits", *edit)
        self.assertEqual(raised.exception.code(), grpc.StatusCode.UNAVAILABLE)
        self.assertEqual([entry["upstreamStatus"] for entry in self.fired("response-dropped")], [200])
        self.assertEqual(count(EDITABLE_LAYER), EXPECTED["layers"]["editable"]["count"] - 1)
        call("ApplyEdits", *edit)
        self.assertEqual(count(EDITABLE_LAYER), EXPECTED["layers"]["editable"]["count"] - 1)
        hashes = [entry["headerSha256"] for entry in control("GET", "/log")
                  if entry["event"] == "request" and entry["path"].endswith("/ApplyEdits")]
        self.assertEqual(hashes, [{"idempotency-key": hashlib.sha256(key.encode()).hexdigest()}] * 2)

    def test_grpc_reads_pass_through_the_proxy_and_its_prefix(self):
        query_of_one_group = [(2, POINTS_LAYER), (3, "category = 'group-3'")]
        rows = call("QueryFeatures", *query_of_one_group)
        self.assertGreater(len(rows), 1000)
        self.assertEqual(call("QueryFeatures", *query_of_one_group, prefix="/gis"), rows)
        arm(kind="respond", status=503)
        with self.assertRaises(grpc.RpcError) as raised:
            call("QueryFeatures", *query_of_one_group)
        self.assertEqual(raised.exception.code(), grpc.StatusCode.UNAVAILABLE)
        self.assertEqual([entry["path"] for entry in control("GET", "/log") if entry["event"] == "request"],
                         [f"{prefix}{FEATURE_SERVICE}/QueryFeatures" for prefix in ("", "/gis", "")])

    def test_a_replica_downloads_over_grpc_in_pages(self):
        rows, page_token, row_counts = 1, 3, []
        following = []
        while not row_counts or following:
            page = call("DownloadReplicaPage", (2, REPLICA_LAYER), *following, (5, 500))
            row_counts.append(len(list(texts_of(page, rows))))
            following = [(4, token.decode()) for token in texts_of(page, page_token)]
        self.assertEqual(sum(row_counts), EXPECTED["layers"]["replica"]["count"])
        self.assertGreater(len(row_counts), 1)

    def test_next_links_stay_under_the_prefix_and_can_lead_away(self):
        page = f"/ogc/features/collections/{POINTS_LAYER}/items?limit=5"

        def next_link(base):
            links = json.loads(fetch(ENVIRONMENT[base] + page))["links"]
            return next(link["href"] for link in links if link["rel"] == "next")

        following = next_link("prefixedUrl")
        self.assertTrue(following.startswith(ENVIRONMENT["prefixedUrl"] + "/"), following)
        self.assertEqual(len(json.loads(fetch(following))["features"]), 5)
        arm(kind="next-link")
        away = next_link("proxyUrl")
        self.assertTrue(away.startswith(ENVIRONMENT["secondOriginUrl"] + "/"), away)
        fetch(away)
        requests = [entry for entry in control("GET", "/log", base="secondOriginControlUrl") if entry["event"] == "request"]
        self.assertEqual([entry["credentialIn"] for entry in requests], [["header"]])

    def test_a_feature_stream_is_cut_after_the_set_number_of_changes(self):
        arm(kind="cut", afterEvents=2, eventText="event: feature-change", match={"path": "/streaming/features$"})
        url = f"{ENVIRONMENT['proxyUrl']}/api/v1/streaming/features?serviceId=sdk_conformance&layers={EDITABLE_LAYER}"
        request = Request(url, headers={"Accept": "text/event-stream", "X-API-Key": ENVIRONMENT["apiKey"]})
        with urlopen(request, timeout=TIMEOUT_SECONDS) as stream:
            while b'"subscribed"' not in (line := stream.readline()):
                self.assertTrue(line, "the stream ended before it was subscribed")
            for number in range(4):
                add_row(f"streamed {number}")
            deadline = time.monotonic() + TIMEOUT_SECONDS
            while not self.fired("stream-cut"):
                self.assertLess(time.monotonic(), deadline, "the stream was not cut")
                time.sleep(0.1)
            with self.assertRaises(http.client.IncompleteRead) as raised:
                stream.read()
        self.assertEqual(raised.exception.partial.count(b"event: feature-change"), 2)
        self.assertEqual(len(self.fired("stream-cut")), 1)

    def test_a_layer_exports_as_a_file_when_it_fits_in_one(self):
        for file_format, signature in (("parquet", b"PAR1"), ("fgb", b"fgb")):
            for layer in (EDGE_LAYER, FILE_LAYER):
                with self.subTest(file_format=file_format, layer=layer):
                    self.assertTrue(query(layer, f=file_format, outFields="*").startswith(signature))
            with self.subTest(file_format=file_format, layer=POINTS_LAYER):
                refusal = json.loads(query(POINTS_LAYER, f=file_format, outFields="*"))["error"]
                self.assertIn("Result exceeds one page", refusal["details"])

    def test_a_capped_read_looks_like_a_whole_layer_in_every_format(self):
        arm(kind="cap", rows=1000, times="until-cleared", match={"path": "/query$"})
        for file_format in ("json", "geojson"):
            document = json.loads(query(POINTS_LAYER, f=file_format))
            self.assertEqual(len(document["features"]), 1000)
            self.assertNotIn("exceededTransferLimit", document)
        for file_format in ("arrow", "parquet"):
            capped = query(POINTS_LAYER, f=file_format)
            self.assertEqual(capped, query(POINTS_LAYER, f=file_format, resultRecordCount=1000))
        self.assertEqual(control("GET", "/faults")[0]["fired"], 4)
        self.assertEqual(count(POINTS_LAYER), EXPECTED["layers"]["points_50k"]["count"])

    def test_a_process_honours_the_filters_of_a_layer(self):
        key = EXPECTED["queries"]["largeAmounts"]
        run = buffered_ids(layerId=FILTERED_LAYER, where=key["where"])
        self.assertEqual(hash_of(run), key["idsSha256"])
        selection = ",".join(map(str, key["selectedIds"]))
        self.assertEqual(buffered_ids(layerId=FILTERED_LAYER, where=key["where"], objectIds=selection), key["matchingIds"])

    def test_a_process_without_a_known_layer_is_refused(self):
        for naming in ({}, {"layerId": UNKNOWN_LAYER}):
            with self.subTest(naming), self.assertRaises(HTTPError) as raised:
                buffered_ids(**naming)
            self.assertIn(raised.exception.code, range(400, 500))

    def test_a_service_can_number_its_layers_unlike_their_stored_ids(self):
        for name in ("crossed_first", "crossed_second"):
            layer = EXPECTED["layers"][name]
            path = f"/rest/services/{layer['service']}/FeatureServer/{layer['id']}/query?where=1%3D1&returnCountOnly=true&f=json"
            with self.subTest(name):
                self.assertEqual(json.loads(fetch(ENVIRONMENT["proxyUrl"] + path))["count"], layer["count"])

    def test_a_process_reads_the_layer_that_a_service_and_an_id_name(self):
        named, other = (EXPECTED["layers"][name] for name in ("crossed_first", "crossed_second"))
        for layer, expected in ((named["id"], other), (f"{named['service']}/{named['id']}", named)):
            with self.subTest(layer):
                ids = buffered_ids(layerId=layer)
                self.assertEqual(hash_of(ids), expected["idsSha256"])

    def test_the_server_gives_the_answers_of_every_process_scenario(self):
        client = ProcessClient(ENVIRONMENT)
        by_id = {scenario["id"]: scenario for scenario in SCENARIOS["scenarios"]}
        for scenario_id, (process, run) in SCENARIO_RUNS.items():
            for name in by_id[scenario_id]["parameters"]["input"]:
                with self.subTest(scenario=scenario_id, input=name):
                    control("DELETE", "/log")
                    started = time.monotonic()
                    observed = run(client, EXPECTED["processes"][process][name])
                    observed["endedInTime"] = time.monotonic() - started <= TIMEOUT_SECONDS
                    observed["acceptedRunCount"] = self.accepted_run_count()
                    self.assertEqual(failures(by_id[scenario_id], ScenarioRun({"input": name}, observed, EXPECTED)), [])

    def accepted_run_count(self):
        log = control("GET", "/log")
        runs = {entry["sequence"] for entry in log if entry["event"] == "request" and entry["path"].endswith("/execution")}
        return len([entry for entry in log if entry["event"] == "response" and entry["sequence"] in runs
                    and entry["status"] in range(200, 300)])

    def test_the_scenario_list_names_every_process_that_takes_a_layer(self):
        processes = ENVIRONMENT["proxyUrl"] + "/ogc/processes/processes"
        described = [json.loads(fetch(f"{processes}/{process['id']}"))
                     for process in json.loads(fetch(f"{processes}?limit=1000"))["processes"]]
        with_layer = {process["id"] for process in described if any(name.lower().endswith("layerid") for name in process["inputs"])}
        self.assertEqual({process["id"] for process in SCENARIOS["processes"]}, with_layer)

    def test_only_these_transports_page_with_next_links(self):
        def first_page(path):
            return json.loads(fetch(ENVIRONMENT["proxyUrl"] + path))

        links = first_page(f"/ogc/features/collections/{POINTS_LAYER}/items?limit=5")["links"]
        self.assertIn("next", [link["rel"] for link in links])
        self.assertIn("@odata.nextLink", first_page(f"/odata/Features?$filter=LayerId%20eq%20{POINTS_LAYER}"))
        for file_format in ("json", "geojson"):
            page = json.loads(query(POINTS_LAYER, f=file_format, resultRecordCount=5))
            self.assertTrue(page["exceededTransferLimit"])
            self.assertEqual([name for name in page if "link" in name.lower()], [])

    def test_a_replica_upload_without_a_key_is_applied_once_when_repeated(self):
        replica = operation("createReplica", replicaName="keyless-check", layers=REPLICA_LAYER, syncModel="perLayer")
        attributes = {"globalid": "00000000-0000-4000-8000-000000000001", "name": "keyless", "status": "new", "amount": 1}
        edits = [{"id": REPLICA_LAYER, "adds": [{"attributes": attributes, "geometry": {"x": -157.8, "y": 21.3}}]}]

        def upload():
            return operation("synchronizeReplica", replicaID=replica["replicaID"], syncDirection="upload",
                             replicaServerGen=replica["layerServerGens"][0]["serverGen"], edits=json.dumps(edits))

        arm(kind="drop-response", match={"path": "/synchronizeReplica$"})
        with self.assertRaises((ConnectionError, http.client.HTTPException, OSError)):
            upload()
        self.assertEqual([entry["upstreamStatus"] for entry in self.fired("response-dropped")], [200])
        self.assertEqual(count(REPLICA_LAYER, where="name = 'keyless'"), 1)
        self.assertEqual(upload()["appliedAdds"], 1)
        self.assertEqual(count(REPLICA_LAYER, where="name = 'keyless'"), 1)

    def test_the_log_never_holds_the_api_key(self):
        query(POINTS_LAYER, returnCountOnly="true", token=ENVIRONMENT["apiKey"])
        entry = next(entry for entry in control("GET", "/log") if entry["event"] == "request")
        self.assertEqual(entry["credentialIn"], ["query", "header"])
        for path in ("proxyLogPath", "secondOriginLogPath"):
            self.assertNotIn(ENVIRONMENT["apiKey"], Path(ENVIRONMENT[path]).read_text(encoding="utf-8"))


if __name__ == "__main__":
    unittest.main()
