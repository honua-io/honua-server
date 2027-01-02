# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""Tests for the layer-aware geoprocessing conformance matrix and SQL answer key."""

from __future__ import annotations

import copy
import os
import re
import sys
import unittest
from pathlib import Path

SUITE_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(SUITE_DIR))

import gp_matrix
import seed
from json_schema import load_json

MATRIX = load_json(gp_matrix.MATRIX_PATH.read_text(encoding="utf-8"))
SCHEMA = load_json(gp_matrix.SCHEMA_PATH.read_text(encoding="utf-8"))
CATALOG = gp_matrix.extract_layer_aware_processes(gp_matrix.PROCESS_CATALOG_PATH, gp_matrix.CAPABILITY_CATALOG_PATH)
DSN = os.environ.get("SDK_CONFORMANCE_DSN")


class GpMatrixDefinitionTests(unittest.TestCase):
    def test_matrix_is_valid_against_schema_and_live_catalog(self):
        self.assertEqual([], gp_matrix.validate_matrix(MATRIX, SCHEMA, CATALOG))

    def test_extracts_spread_layer_parameters_and_excludes_non_layer_processes(self):
        spread_processes = {
            "conversion.polygonize",
            "conversion.raster-format",
            "conversion.raster-reproject",
            "imagery.classify",
            "raster.clip",
            "raster.histogram",
            "raster.reclassify",
            "raster.reproject",
            "raster.resample",
            "raster.statistics",
            "surface.aspect",
            "surface.contour",
            "surface.hillshade",
            "surface.roughness",
            "surface.rugosity-tpi",
            "surface.rugosity-tri",
            "surface.slope",
            "surface.viewshed",
        }
        self.assertTrue(spread_processes.issubset(CATALOG.keys()), sorted(spread_processes - CATALOG.keys()))
        self.assertNotIn("pcloud.translate", CATALOG)
        self.assertEqual(len(CATALOG), 32)

    def test_expands_non_vector_job_process_ids_spread(self):
        kinds = gp_matrix.extract_execution_kinds(gp_matrix.CAPABILITY_CATALOG_PATH)
        for pid in ("import.dataset", "pcloud.translate", "raster.zonal-statistics"):
            self.assertEqual(kinds.get(pid), "job", pid)
        self.assertEqual(CATALOG["import.dataset"], "job")
        self.assertEqual(CATALOG["raster.zonal-statistics"], "job")

    def test_missing_tool_row_fails_validation(self):
        broken = copy.deepcopy(MATRIX)
        removed = broken["tools"].pop()
        problems = gp_matrix.validate_matrix(broken, SCHEMA, CATALOG)
        self.assertIn(f"missing layer-aware process row: {removed['processId']}", problems)

    def test_duplicate_tool_row_fails_validation(self):
        broken = copy.deepcopy(MATRIX)
        broken["tools"].append(copy.deepcopy(broken["tools"][0]))
        self.assertTrue(gp_matrix.validate_matrix(broken, SCHEMA, CATALOG))

    def test_missing_empty_result_case_fails_validation(self):
        broken = copy.deepcopy(MATRIX)
        broken["tools"][0]["cases"] = [
            case for case in broken["tools"][0]["cases"] if not case["emptyResult"]
        ]
        problems = gp_matrix.validate_matrix(broken, SCHEMA, CATALOG)
        self.assertTrue(any("no empty-result case" in item for item in problems))

    def test_optional_sdk_without_reason_fails_validation(self):
        broken = copy.deepcopy(MATRIX)
        del broken["sdks"]["js"]["reason"]
        problems = gp_matrix.validate_matrix(broken, SCHEMA, CATALOG)
        self.assertIn("sdk js is optional without a reason", problems)

    def test_uncovered_defect_class_fails_validation(self):
        broken = copy.deepcopy(MATRIX)
        broken["requiredDefectClasses"].append("unseeded-defect-class")
        problems = gp_matrix.validate_matrix(broken, SCHEMA, CATALOG)
        self.assertIn("uncovered defect class: unseeded-defect-class", problems)

    def test_seed_layers_have_non_aligned_positions_and_projected_crs(self):
        sql = (SUITE_DIR / "seed/gp_matrix.sql").read_text(encoding="utf-8")
        orders = {int(layer_id): int(order) for layer_id, order in re.findall(r"\('sdk_conformance_gp',\s*(\d+),\s*(\d+)\)", sql)}
        self.assertEqual({layer["id"]: layer["order"] for layer in MATRIX["layers"]}, orders)
        self.assertTrue(all(layer_id != order for layer_id, order in orders.items()))
        self.assertNotEqual([orders[layer_id] for layer_id in sorted(orders)], sorted(orders.values()))
        srids = {layer["srid"] for layer in MATRIX["layers"]}
        self.assertTrue({26904, 3851, 4326}.issubset(srids))

    def test_answer_key_validator_rejects_empty_non_empty_case_and_accepts_valid(self):
        answer_key = {"tools": {}}
        for tool in MATRIX["tools"]:
            for case in tool["cases"]:
                _, group, leaf = case["expectedKey"].split(".")
                answer_key["tools"].setdefault(group, {})[leaf] = (
                    {"count": 0, "idsSha256": gp_matrix.EMPTY_TEXT_SHA256}
                    if case["emptyResult"]
                    else {"count": 1, "idsSha256": "abc"}
                )
        self.assertEqual([], gp_matrix.validate_answer_key(MATRIX, answer_key))
        answer_key["tools"]["bufferAggregate"]["filtered"]["count"] = 0
        self.assertTrue(gp_matrix.validate_answer_key(MATRIX, answer_key))


@unittest.skipUnless(DSN, "SDK_CONFORMANCE_DSN is not set")
class GpMatrixDatabaseTests(unittest.TestCase):
    def test_seed_produces_reproducible_valid_answer_key(self):
        import psycopg

        with psycopg.connect(DSN, autocommit=True) as connection:
            seed.require_test_database(connection)
            first = gp_matrix.seed_gp_matrix(connection)
            second = gp_matrix.seed_gp_matrix(connection)
        self.assertEqual(first, second)
        self.assertEqual([], gp_matrix.validate_answer_key(MATRIX, first))


if __name__ == "__main__":
    unittest.main()
