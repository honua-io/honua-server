# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Runs the geoprocessing scenarios over HTTP without an SDK, to check the server against the answer key."""

from __future__ import annotations

from collections.abc import Callable
import hashlib
import json
import time
from typing import Any
from urllib.parse import urlencode
from urllib.request import Request, urlopen
import uuid

TIMEOUT_SECONDS = 60
MATCH_COUNT_FIELD = "JOIN_COUNT"
WGS84 = 4326


def hash_of(values: list[Any]) -> str:
    return hashlib.sha256(",".join(map(str, values)).encode()).hexdigest()


def layer_name(layer: dict[str, Any]) -> str:
    return f"{layer['service']}/{layer['id']}"


def polygons_of(shape: dict[str, Any] | None) -> list[list[list[list[float]]]]:
    if shape is None or shape["type"] in ("Point", "MultiPoint"):
        return []
    return shape["coordinates"] if shape["type"] == "MultiPolygon" else [shape["coordinates"]]


def ring_area(ring: list[list[float]]) -> float:
    west, south = ring[0][:2]
    corners = [(x - west, y - south) for x, y, *_ in ring]
    return abs(sum(x * next_y - next_x * y for (x, y), (next_x, next_y) in zip(corners, corners[1:]))) / 2


def area_of(rows: list[dict[str, Any]]) -> float:
    return sum(ring_area(polygon[0]) - sum(map(ring_area, polygon[1:]))
               for row in rows for polygon in polygons_of(row["geometry"]))


def vertices_of(row: dict[str, Any]) -> list[list[float]]:
    if row["geometry"]["type"] == "Point":
        return [row["geometry"]["coordinates"][:2]]
    return [vertex[:2] for polygon in polygons_of(row["geometry"]) for ring in polygon for vertex in ring[:-1]]


class ProcessClient:
    """Starts the processes of one running environment."""

    def __init__(self, environment: dict[str, Any], name_layer: Callable[[dict[str, Any]], str] = layer_name) -> None:
        self.base = environment["proxyUrl"]
        self.api_key = environment["apiKey"]
        self.name_layer = name_layer

    def call(self, path: str, body: Any = None) -> Any:
        request = Request(self.base + path, None if body is None else json.dumps(body).encode(), {
            "X-API-Key": self.api_key, "Content-Type": "application/json", "Prefer": "respond-async"})
        with urlopen(request, timeout=TIMEOUT_SECONDS) as response:
            return json.load(response)

    def run(self, process: str, inputs: dict[str, Any]) -> Any:
        """The layer that a process gives, once its job has ended."""
        job = f"/ogc/processes/jobs/{self.call(f'/ogc/processes/processes/{process}/execution', {'inputs': inputs})['jobID']}"
        deadline = time.monotonic() + TIMEOUT_SECONDS
        while (state := self.call(job))["status"] in ("accepted", "running"):
            if time.monotonic() > deadline:
                raise AssertionError(f"the job of {process} is still {state['status']}")
            time.sleep(0.2)
        if state["status"] != "successful":
            raise AssertionError(f"the job of {process} is {state['status']}: {state.get('message')}")
        return self.call(f"{job}/results")["outputFeatureLayer"]["value"]

    def rows(self, process: str, inputs: dict[str, Any]) -> list[dict[str, Any]]:
        return sorted(self.run(process, inputs)["features"], key=lambda row: row["properties"].get("objectid", 0))

    def selection(self, given: dict[str, Any]) -> dict[str, Any]:
        """The layer of an answer key entry with its filters, as inputs of a process."""
        filters = {"where": given.get("where"), "objectIds": ",".join(map(str, given.get("selectedIds", [])))}
        return {"layerId": self.name_layer(given), **{name: value for name, value in filters.items() if value}}


def observed_ids(rows: list[dict[str, Any]]) -> dict[str, Any]:
    return {"rowCount": len(rows), "idsSha256": hash_of([row["properties"]["objectid"] for row in rows])}


def buffer(client: ProcessClient, given: dict[str, Any]) -> dict[str, Any]:
    rows = client.rows("analytics.buffer-aggregate", {
        **client.selection(given), "distance": given["distanceMetres"], "unit": "meters", "dissolve": False})
    return {**observed_ids(rows), "areaSum": area_of(rows)}


def dissolve(client: ProcessClient, given: dict[str, Any]) -> dict[str, Any]:
    total = {"statisticType": "sum", "onStatisticField": given["sumField"], "outStatisticFieldName": "total"}
    group_field = given.get("groupBy")
    rows = client.rows("generalization.dissolve", {
        **client.selection(given), "outStatistics": json.dumps([total]),
        **({"groupByFields": group_field} if group_field else {})})
    groups = [{"group": row["properties"].get(group_field), "count": row["properties"]["COUNT"], "sum": row["properties"]["total"]}
              for row in rows]
    return {"groups": sorted(groups, key=lambda entry: entry["group"] or ""), "areaSum": area_of(rows)}


def simplify(client: ProcessClient, given: dict[str, Any]) -> dict[str, Any]:
    rows = client.rows("generalization.simplify-layer", {**client.selection(given), "tolerance": given["tolerance"]})
    return {**observed_ids(rows), "vertexCount": sum(len(vertices_of(row)) for row in rows), "areaSum": area_of(rows)}


def project(client: ProcessClient, given: dict[str, Any]) -> dict[str, Any]:
    rows = client.rows("conversion.feature-project", {**client.selection(given), "targetSrid": given["targetSrid"]})
    return {**observed_ids(rows), "sampleVertices": vertices_of(rows[0]) if rows else []}


def observed_matches(rows: list[dict[str, Any]], field: str) -> dict[str, Any]:
    carried = [f"{row['properties']['objectid']} {value}" for row in rows for value in row["properties"].get(field) or []]
    return {**observed_ids(rows), "matchCount": sum(row["properties"][MATCH_COUNT_FIELD] for row in rows), "carried": sorted(carried)}


def spatial_join(client: ProcessClient, given: dict[str, Any]) -> dict[str, Any]:
    rows = client.rows("analytics.spatial-join", {
        **client.selection(given), "joinLayerId": client.name_layer(given["joinLayer"]), "predicate": "intersects",
        "carryFields": given["carriedField"], **({"joinWhere": given["joinWhere"]} if "joinWhere" in given else {})})
    return observed_matches(rows, given["carriedField"])


def enrich(client: ProcessClient, given: dict[str, Any]) -> dict[str, Any]:
    rows = client.rows("enrichment.enrich", {
        **client.selection(given), "datasetId": given["datasetId"], "method": "intersects", "outputFields": given["outputField"]})
    return observed_matches(rows, given["outputField"])


def copy(client: ProcessClient, given: dict[str, Any]) -> dict[str, Any]:
    selection = client.selection(given)
    name = f"copy {uuid.uuid4()}"
    client.run("data-management.copy-features", {
        "sourceLayerId": selection.pop("layerId"), "targetLayerName": name, **selection})
    service = f"/rest/services/{given['service']}/FeatureServer"
    layer, = (layer["id"] for layer in client.call(f"{service}?f=json")["layers"] if layer["name"] == name)
    page = client.call(f"{service}/{layer}/query?" + urlencode({
        "where": "1=1", "outFields": "name", "outSR": WGS84, "f": "geojson"}))
    rows = sorted(page["features"], key=lambda row: row["properties"]["name"])
    return {"rowCount": len(rows), "namesSha256": hash_of([row["properties"]["name"] for row in rows]),
            "sampleVertices": vertices_of(rows[0]) if rows else []}


SCENARIO_RUNS = {
    "R22": ("buffer", buffer), "R23": ("dissolve", dissolve), "R24": ("simplify", simplify), "R25": ("project", project),
    "R26": ("spatialJoin", spatial_join), "R27": ("enrich", enrich), "R28": ("copy", copy)}
