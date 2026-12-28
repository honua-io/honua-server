from __future__ import annotations

import copy
import gzip
import json
import struct
import tempfile
import unittest
from pathlib import Path

from scripts.conformance.cng import geozarr_conventions as cell


def _valid_spatial_and_multiscales() -> dict:
    return {
        "spatial": {
            "proj_code": cell.EXPECTED_PROJ_CODE,
            "resolved_srid": cell.EXPECTED_SRID,
            "spatial_dimensions": ["y", "x"],
            "affine_transform": list(cell.EXPECTED_TRANSFORM),
            "spatial_bbox": list(cell.EXPECTED_BBOX),
            "spatial_shape": [64, 64],
            "registration": "pixel",
        },
        "multiscales": {
            "resampling_method": "average",
            "layout": [
                {"asset": s["asset"], "shape": [s["rows"], s["cols"]], "resolution_x": s["res"], "resolution_y": s["res"]}
                for s in cell.LEVEL_SPECS
            ],
        },
    }


def _valid_tile_and_discovery() -> dict:
    return {
        "tile_matrix_set": {
            "id": "GeoZarr_EPSG_3857",
            "crs": "http://www.opengis.net/def/crs/EPSG/0/3857",
            "ordered_axes": ["x", "y"],
            "tile_matrices": [
                {"id": "0", "asset": "2", "cell_size": 4000.0, "scale_denominator": 4000.0 / cell.OGC_STANDARD_PIXEL_METERS},
                {"id": "1", "asset": "1", "cell_size": 2000.0, "scale_denominator": 2000.0 / cell.OGC_STANDARD_PIXEL_METERS},
                {"id": "2", "asset": "0", "cell_size": 1000.0, "scale_denominator": 1000.0 / cell.OGC_STANDARD_PIXEL_METERS},
            ],
        },
        "tile_selection": {
            "coarse": {"selected_asset": "2", "level0_chunks_delta": 0, "level2_chunks_delta": 1},
            "fine": {"selected_asset": "0", "level0_chunks_delta": 1, "level2_chunks_delta": 0},
        },
        "discovery": {
            "proj_code": cell.EXPECTED_PROJ_CODE,
            "proj_epsg": cell.EXPECTED_SRID,
            "proj_transform": list(cell.EXPECTED_TRANSFORM),
            "proj_bbox": list(cell.EXPECTED_BBOX),
            "asset_roles": ["data", "geozarr"],
            "stac_extensions": ["https://stac-extensions.github.io/projection/v2.0.0/schema.json"],
            "resolution_levels": [
                {"asset": s["asset"], "resolution_x": s["res"], "resolution_y": s["res"], "shape": [s["rows"], s["cols"]]}
                for s in cell.LEVEL_SPECS
            ],
        },
    }


def _valid_evidence() -> dict:
    positive = {
        "source_artifact": cell.POSITIVE_ROOT,
        "zarr_format": 3,
        "core_subset": {
            "variable": "0",
            "shape": [4, 4],
            "data_type": "<f4",
            "values": [cell.sample_formula(0, r, c) for r in range(2, 6) for c in range(3, 7)],
        },
        **_valid_spatial_and_multiscales(),
        **_valid_tile_and_discovery(),
    }
    return {
        "schema": "honua-geozarr-consumer-evidence/v1",
        "positive": positive,
        "negative_rejections": [
            {"name": name, "rejected": True, "reason_code": code}
            for name, code in cell.NEGATIVE_EXPECTATIONS.items()
        ],
    }


class GeoZarrConventionsCellTests(unittest.TestCase):
    def test_generate_geozarr_fixtures_writes_valid_multiscale_and_negative_stores(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            positive = cell.generate_geozarr_fixtures(root)
            zarr_doc = json.loads((positive / "zarr.json").read_text(encoding="utf-8"))
            self.assertEqual(3, zarr_doc["zarr_format"])
            self.assertEqual("group", zarr_doc["node_type"])
            self.assertEqual(3, len(zarr_doc["attributes"]["multiscales"]["layout"]))

            chunk_bytes = gzip.decompress((positive / "2" / "c" / "0" / "0").read_bytes())
            first_sample = struct.unpack("<f", chunk_bytes[:4])[0]
            self.assertEqual(cell.sample_formula(2, 0, 0), first_sample)

            for negative_name in (
                "geozarr-negative-unknown-convention.zarr",
                "geozarr-negative-crs-conflict.zarr",
                "geozarr-negative-path-traversal.zarr",
                "geozarr-negative-singular-transform.zarr",
            ):
                self.assertTrue((root / negative_name / "zarr.json").is_file())

    def test_evaluate_valid_evidence_passes_all_six_checks_without_claiming_qualification(self) -> None:
        report = cell.evaluate_geozarr_cell(_valid_evidence())
        self.assertEqual("pass", report["result"])
        self.assertFalse(report["claims_conformance"])
        self.assertFalse(report["included_in_frozen_cng_denominator"])
        self.assertRegex(report["evidence_digest"], r"^sha256:[0-9a-f]{64}$")
        self.assertEqual(
            ["GEOZARR-01", "GEOZARR-02", "GEOZARR-03", "GEOZARR-04", "GEOZARR-05", "GEOZARR-06"],
            [entry["id"] for entry in report["checks"]],
        )
        self.assertTrue(all(entry["result"] == "pass" for entry in report["checks"]))

    def test_evaluate_fails_closed_on_each_check_tampering(self) -> None:
        cases = (
            ("GEOZARR-01", lambda ev: ev["positive"]["core_subset"]["values"].__setitem__(0, -1.0)),
            ("GEOZARR-02", lambda ev: ev["positive"]["spatial"].__setitem__("resolved_srid", 4326)),
            ("GEOZARR-03", lambda ev: ev["positive"]["multiscales"]["layout"].pop()),
            ("GEOZARR-04", lambda ev: ev["positive"]["tile_selection"]["coarse"].__setitem__("level0_chunks_delta", 1)),
            ("GEOZARR-05", lambda ev: ev["positive"]["discovery"].__setitem__("asset_roles", ["data"])),
            ("GEOZARR-06", lambda ev: ev["negative_rejections"][0].__setitem__("rejected", False)),
        )
        for expected_id, mutate in cases:
            with self.subTest(check=expected_id):
                ev = copy.deepcopy(_valid_evidence())
                mutate(ev)
                report = cell.evaluate_geozarr_cell(ev)
                self.assertEqual("fail", report["result"])
                failed_ids = [c["id"] for c in report["checks"] if c["result"] == "fail"]
                self.assertIn(expected_id, failed_ids)


if __name__ == "__main__":
    unittest.main()
