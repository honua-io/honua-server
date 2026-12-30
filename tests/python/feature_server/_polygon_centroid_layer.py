# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Ephemeral polygon layer helper for FeatureServer returnCentroid tests."""
from __future__ import annotations

import json
import time
from typing import TYPE_CHECKING

import httpx

if TYPE_CHECKING:
    from shared.postgis import TestDataBuilder

CENTROID_POLYGON_WKT = (
    "POLYGON((-122.4194 37.7749, -122.4094 37.7749, "
    "-122.4094 37.7849, -122.4194 37.7849, -122.4194 37.7749))"
)
CENTROID_EXPECTED_X = -122.4144
CENTROID_EXPECTED_Y = 37.7799
METADATA_POLL_TIMEOUT_SECONDS = 10.0


class PolygonCentroidLayer:
    """Seeds and removes a temporary polygon layer visible through metadata v2."""

    def __init__(self, test_data: TestDataBuilder, service_id: str, layer_id: int) -> None:
        self._fixture = test_data.fixture
        self._schema = test_data.schema
        self._service_id = service_id
        self._layer_id = layer_id

    @property
    def layer_url(self) -> str:
        return f"/rest/services/{self._service_id}/FeatureServer/{self._layer_id}"

    def seed(self) -> None:
        with self._fixture.get_connection(self._schema) as conn:
            self._insert_catalog_rows(conn)
            self._insert_polygon_row(conn)
            conn.commit()
        self._fixture.seed_metadata_v2_snapshot(schema=self._schema)

    def cleanup(self) -> None:
        with self._fixture.get_connection(self._schema) as conn:
            conn.execute("DELETE FROM honua.features WHERE layer_id = %s;", (self._layer_id,))
            conn.execute(
                "DELETE FROM honua.service_layers WHERE service_name = %s AND layer_id = %s;",
                (self._service_id, self._layer_id),
            )
            conn.execute("DELETE FROM honua.layer_fields WHERE layer_id = %s;", (self._layer_id,))
            conn.execute("DELETE FROM honua.layers WHERE layer_id = %s;", (self._layer_id,))
            conn.commit()
        self._fixture.seed_metadata_v2_snapshot(schema=self._schema)

    def wait_until_present(self, http_client: httpx.Client) -> None:
        self._poll_layer_visibility(http_client, lambda present: present, "present")

    def wait_until_absent(self, http_client: httpx.Client) -> None:
        self._poll_layer_visibility(http_client, lambda present: not present, "absent")

    def _insert_catalog_rows(self, conn) -> None:
        conn.execute(
            """
            INSERT INTO honua.layers (
                layer_id, layer_name, description, table_schema, table_name,
                geometry_type, srid, extent, temporal_column, default_visibility
            )
            VALUES (
                %s, 'Polygon Centroid Test Layer', 'Polygon layer for returnCentroid test',
                'honua', 'features', 'Polygon', 4326,
                ST_MakeEnvelope(-180, -90, 180, 90, 4326), 'created_at', true
            )
            ON CONFLICT (layer_id) DO NOTHING;
            """,
            (self._layer_id,),
        )
        conn.execute(
            """
            INSERT INTO honua.layer_fields (
                layer_id, field_name, field_type, field_order, max_length, nullable, default_value, description
            )
            VALUES
                (%s, 'objectid', 'Integer', 0, NULL, false, NULL, 'Object ID'),
                (%s, 'name', 'String', 1, 255, true, NULL, 'Name'),
                (%s, 'geometry', 'Geometry', 2, NULL, true, NULL, 'Geometry')
            ON CONFLICT (layer_id, field_name) DO NOTHING;
            """,
            (self._layer_id, self._layer_id, self._layer_id),
        )
        conn.execute(
            """
            INSERT INTO honua.service_layers (service_name, layer_id, layer_order)
            VALUES (%s, %s, 1)
            ON CONFLICT (service_name, layer_id) DO NOTHING;
            """,
            (self._service_id, self._layer_id),
        )

    def _insert_polygon_row(self, conn) -> None:
        conn.execute(
            """
            INSERT INTO honua.features (layer_id, geometry, attributes)
            VALUES (%s, ST_SetSRID(ST_GeomFromText(%s), 4326), %s::jsonb);
            """,
            (self._layer_id, CENTROID_POLYGON_WKT, json.dumps({"name": "centroid_polygon"})),
        )

    def _poll_layer_visibility(self, http_client: httpx.Client, predicate, label: str) -> None:
        deadline = time.monotonic() + METADATA_POLL_TIMEOUT_SECONDS
        while True:
            resp = http_client.get(self.layer_url, params={"f": "json"})
            if predicate(resp.status_code == 200 and "error" not in resp.json()):
                return
            if time.monotonic() >= deadline:
                raise AssertionError(
                    f"Timed out waiting for layer {self._layer_id} to be {label}: {resp.text[:200]}"
                )
            time.sleep(0.2)
