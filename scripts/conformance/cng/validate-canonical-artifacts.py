#!/usr/bin/env python3
"""Read Honua-produced CNG artifacts with canonical client libraries and emit evidence."""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import subprocess
import tempfile
from enum import Enum
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, NamedTuple
from pmtiles_http import HttpRangeSource, load_source
from derived_zarr import has_derived_binding, observe_array
from derived_fsspec import observe_fsspec
from producer_run import DISPATCH_ENV, producer_run
from cng_receipts import Candidate, ReceiptRun, load_requirements, with_receipt
from flatgeobuf_readback import read_flatgeobuf

CLIENTS = {
    "GeoPandas": "1.1.4",
    "PyArrow": "25.0.1",
    "Pyogrio": "0.13.0",
    "pmtiles": "3.7.0",
    "Rasterio": "1.5.1",
    "rio-cogeo": "7.0.2",
    "h5py": "3.16.0",
    "xarray": "2026.7.0",
    "zarr": "3.3.0",
    "fsspec": "2026.7.0",
    "Dask": "2026.7.1",
    "PySTAC-Client": "0.9.0",
    "GDAL": "3.8.4",
    "h5stat": "1.10.10",
    "h5dump": "1.10.10",
    "h5repack": "1.10.10",
    "go-pmtiles": "1.30.0",
    "3d-tiles-validator": "0.6.1",
}

UNBOUND_CONSUMER_GAP = (
    "Canonical client validation passed for the fixture, but this observation is "
    "not yet bound to a Honua registration/read/transcode operation; tracked by "
    "honua-server#3377."
)

BUDGET_EVIDENCE_GAP = (
    "Canonical client validation passed, but governed request/byte/error budget "
    "observations are not yet emitted; tracked by honua-server#3377."
)

# Which surfaces have Honua code in the producing loop (#4398). A surface produced
# entirely by third-party tooling can never be consumer evidence for a Honua claim,
# no matter how cleanly its canonical clients read the file back: the artifact under
# test was written by rasterio / rio-cogeo / xarray, not by Honua. Keeping this as
# data — rather than as a `_mark_unbound` call the caller may forget — makes the
# property structural and testable.
ARTIFACT_PRODUCERS = {
    "geoparquet": "honua",       # live FeatureServer f=parquet
    "flatgeobuf": "honua",       # live FeatureServer f=fgb
    "pmtiles": "honua",          # PMTilesWriter via artifact-gen
    "3d-tiles": "honua",         # TilesetDocumentWriter via artifact-gen
    "stac": "honua",             # live server
    "cloud-native": "honua",     # JS clients against live server artifacts
    "cog": "honua",              # CogMetadataExtractor -> CogTiffTileEncoder transcode
    "zarr": "third-party-fixture",       # xarray.to_zarr
    "hdf5-netcdf": "third-party-fixture",  # xarray.to_netcdf
}

# Per-cell overrides for surfaces whose rows do not share one producer. The Zarr
# surface is mixed: the canonical clients still read the `xarray.to_zarr` store
# (third-party), while the subset-transcode cell validates the array Honua's own
# `ZarrSubsetReader` decoded out of it.
ARTIFACT_PRODUCER_OVERRIDES = {
    ("zarr", "subset-transcode", "xarray"): "honua",
}

NON_HONUA_PRODUCER_GAP = (
    "The validated artifact was produced by third-party tooling, not by Honua, so "
    "this observation is consumer evidence for that tooling and cannot support a "
    "Honua cloud-native claim; tracked by honua-server#3377 and honua-server#4398."
)


def _metadata_matches(expected: Any, observed: Any, tolerance: float) -> bool:
    """Compares a declared budget expectation against what the consumer read back."""
    if isinstance(expected, dict):
        return isinstance(observed, dict) and all(
            key in observed and _metadata_matches(value, observed[key], tolerance)
            for key, value in expected.items()
        )
    if isinstance(expected, (list, tuple)):
        if not isinstance(observed, (list, tuple)) or len(expected) != len(observed):
            return False
        return all(
            _metadata_matches(item, observed[index], tolerance)
            for index, item in enumerate(expected)
        )
    if isinstance(expected, bool) or isinstance(observed, bool):
        return expected is observed
    if isinstance(expected, (int, float)) and isinstance(observed, (int, float)):
        return abs(float(expected) - float(observed)) <= tolerance
    return expected == observed


def _evaluate_budget(observation: dict, assignment: "GovernedAssignment") -> list[str]:
    """
    Evaluates the declared budget profile against what this run actually measured.

    #4398: `FORMAT_BUDGET_PROFILES` declared exactly the oracles a GA claim needs —
    COG's `crs`/`dimensions`/`band_count`/`nodata`/`overview_count`, GeoParquet's
    `feature_count`/`bounds`, PMTiles' `spec_version`/`tile_count`, Zarr's
    `shape`/`chunks`, and the `min_range_requests` / `max_full_object_downloads`
    range-efficiency budgets — and nothing read a profile to compare anything. The
    only consumer was a self-test asserting the profiles exist. This function is the
    missing consumer: it returns one reason per unmet budget, and an empty list only
    when every declared oracle was measured and matched.
    """
    profile = FORMAT_BUDGET_PROFILES[assignment.budget_profile]
    tolerance = profile["max_coordinate_error"]
    reasons: list[str] = []

    observed = observation.get("observed_metadata")
    if not isinstance(observed, dict) or not observed:
        reasons.append(
            f"no metadata was read back from the artifact, so the "
            f"{assignment.budget_profile} metadata oracle is unproven"
        )
    else:
        for key in profile["required_metadata"]:
            if key not in observed:
                reasons.append(f"required metadata '{key}' was not observed")
        for key, expected in profile["expected_metadata"].items():
            if key not in observed:
                continue
            if not _metadata_matches(expected, observed[key], tolerance):
                reasons.append(
                    f"metadata '{key}' observed {observed[key]!r}, expected {expected!r}"
                )

    # Derived-output attribution also requires measured transfer within the
    # existing profile, without adding a governed range-efficiency facet.
    if "range-efficiency" in assignment.facets or has_derived_binding(observation):
        transfer = observation.get("observed_transfer")
        if not isinstance(transfer, dict) or not transfer:
            reasons.append(
                "no request/byte transfer was measured, so the range-efficiency "
                "budget (min_range_requests / max_full_object_downloads) is unproven"
            )
        else:
            requests = transfer.get("requests", 0)
            transferred = transfer.get("transferred_bytes", 0)
            range_requests = transfer.get("range_requests", 0)
            full_downloads = transfer.get("full_object_downloads", 0)
            if requests > profile["max_requests"]:
                reasons.append(
                    f"{requests} requests exceeds the budget of {profile['max_requests']}"
                )
            if transferred > profile["max_transferred_bytes"]:
                reasons.append(
                    f"{transferred} transferred bytes exceeds the budget of "
                    f"{profile['max_transferred_bytes']}"
                )
            if range_requests < profile["min_range_requests"]:
                reasons.append(
                    f"{range_requests} range requests is below the required minimum of "
                    f"{profile['min_range_requests']}"
                )
            if full_downloads > profile["max_full_object_downloads"]:
                reasons.append(
                    f"{full_downloads} full-object downloads exceeds the budget of "
                    f"{profile['max_full_object_downloads']}"
                )

    return reasons

class GovernedAssignment(NamedTuple):
    """One exact release-denominator identity owned by this producer."""

    version: str
    lane: str
    facets: tuple[str, ...]
    contract_revision: str
    capability_key: str
    budget_profile: str


def _budget_profile(
    *,
    max_requests: int,
    max_transferred_bytes: int,
    max_full_object_downloads: int,
    min_range_requests: int,
    required_metadata: list[str],
    expected_metadata: dict[str, Any],
) -> dict[str, Any]:
    return {
        "max_requests": max_requests,
        "max_transferred_bytes": max_transferred_bytes,
        "max_full_object_downloads": max_full_object_downloads,
        "min_range_requests": min_range_requests,
        "min_cache_hits": 0,
        "max_coordinate_error": 0.000001,
        "max_geometry_error": 0.000001,
        "required_metadata": required_metadata,
        "expected_metadata": expected_metadata,
    }


FORMAT_BUDGET_PROFILES = {
    "3d-tiles": _budget_profile(
        max_requests=64,
        max_transferred_bytes=33_554_432,
        max_full_object_downloads=16,
        min_range_requests=0,
        required_metadata=["asset.version", "root.boundingVolume", "content.uri", "content_count"],
        expected_metadata={
            "asset.version": "1.1",
            "root.boundingVolume": {
                "region": [-3.141592653589793, -1.5707963267948966,
                           3.141592653589793, 1.5707963267948966, 0.0, 100.0]
            },
            "content.uri": "content/0.glb",
            "content_count": 1,
        },
    ),
    # The COG cells validate `honua.cog.tif`: the base-level north-west tile of
    # `canonical.webmercator.cog.tif`, read by `CogMetadataExtractor` over HTTP range
    # requests and re-encoded by `CogTiffTileEncoder`. The expectations below are
    # derived from the fixture's declared sample formula — value(row, col) = row * 512
    # + col over a 512x512 source, nodata at (3, 7) — not from a snapshot of a previous
    # run, so a transcode that dropped the predictor, mis-sliced the tile, or lost the
    # nodata tag fails them.
    "cog": _budget_profile(
        max_requests=32,
        max_transferred_bytes=16_777_216,
        max_full_object_downloads=0,
        min_range_requests=1,
        required_metadata=[
            "crs", "dimensions", "band_count", "nodata", "overview_count",
            "bounds", "samples", "pixel_mismatches",
        ],
        expected_metadata={
            "crs": "EPSG:3857", "dimensions": [256, 256], "band_count": 1,
            "nodata": -9999.0, "overview_count": 0,
            "bounds": [-20037508.342789244, 0.0, 0.0, 20037508.342789244],
            "samples": {
                "0,0": 0.0, "0,255": 255.0, "255,0": 130560.0,
                "255,255": 130815.0, "3,7": -9999.0,
            },
            "pixel_mismatches": 0,
        },
    ),
    "flatgeobuf": _budget_profile(
        max_requests=8,
        max_transferred_bytes=8_388_608,
        max_full_object_downloads=1,
        min_range_requests=0,
        required_metadata=["geometry_type", "feature_count", "crs", "bounds"],
        expected_metadata={
            "geometry_type": "Point", "feature_count": 6, "crs": "EPSG:4326",
            "bounds": [-122.4194, 0.0, 179.5, 86.0],
        },
    ),
    "geoparquet": _budget_profile(
        max_requests=8,
        max_transferred_bytes=8_388_608,
        max_full_object_downloads=1,
        min_range_requests=0,
        required_metadata=[
            "geo.version", "primary_column", "geometry_encoding", "crs",
            "feature_count", "bounds",
        ],
        expected_metadata={
            "geo.version": "1.1.0", "primary_column": "geometry",
            "geometry_encoding": "WKB", "crs": "EPSG:4326", "feature_count": 6,
            "bounds": [-122.4194, 0.0, 179.5, 86.0],
        },
    ),
    "hdf5-full": _budget_profile(
        max_requests=32,
        max_transferred_bytes=16_777_216,
        max_full_object_downloads=1,
        min_range_requests=0,
        required_metadata=["dataset_shape", "data_type", "dimensions", "chunk_shape", "chunk_count"],
        expected_metadata={
            "dataset_shape": [4, 8, 16], "data_type": "float32",
            "dimensions": ["time", "y", "x"], "chunk_shape": [1, 4, 4],
            "chunk_count": 32,
        },
    ),
    "hdf5-range": _budget_profile(
        max_requests=32,
        max_transferred_bytes=16_777_216,
        max_full_object_downloads=0,
        min_range_requests=1,
        required_metadata=["dataset_shape", "data_type", "dimensions", "chunk_shape", "chunk_count"],
        expected_metadata={
            "dataset_shape": [4, 8, 16], "data_type": "float32",
            "dimensions": ["time", "y", "x"], "chunk_shape": [1, 4, 4],
            "chunk_count": 32,
        },
    ),
    "pmtiles-range": _budget_profile(
        max_requests=32,
        max_transferred_bytes=8_388_608,
        max_full_object_downloads=0,
        min_range_requests=1,
        required_metadata=["spec_version", "tile_type", "bounds", "zoom_range", "tile_count"],
        expected_metadata={
            "spec_version": "3", "tile_type": "mvt",
            "bounds": [-180.0, -90.0, 180.0, 90.0], "zoom_range": [0, 2],
            "tile_count": 21,
        },
    ),
    "pmtiles-full": _budget_profile(
        max_requests=32,
        max_transferred_bytes=8_388_608,
        max_full_object_downloads=1,
        min_range_requests=0,
        required_metadata=["spec_version", "tile_type", "bounds", "zoom_range", "tile_count"],
        expected_metadata={
            "spec_version": "3", "tile_type": "mvt",
            "bounds": [-180.0, -90.0, 180.0, 90.0], "zoom_range": [0, 2],
            "tile_count": 21,
        },
    ),
    "zarr": _budget_profile(
        max_requests=64,
        max_transferred_bytes=33_554_432,
        max_full_object_downloads=16,
        min_range_requests=0,
        required_metadata=["zarr_format", "shape", "chunks", "dtype", "chunk_count"],
        expected_metadata={
            "zarr_format": 2, "shape": [4, 8, 16], "chunks": [1, 4, 4],
            "dtype": "<f4", "chunk_count": 32,
        },
    ),
    # The Honua subset-transcode cell. `temperature[1:3, 2:6, 4:12]` starts and stops
    # off a chunk boundary on every axis, so a reader that widened the request to whole
    # chunks returns the wrong shape, and chunk pruning is observable: the request
    # touches 8 of the array's 32 chunks. A read that pulled the whole array would need
    # at least 32 chunk objects plus its metadata documents and blow the whole-object
    # budget. The value oracle is doubled: Honua's decoded samples must equal both the
    # fixture's declared formula and xarray's own slice of the same store.
    "zarr-honua-subset": _budget_profile(
        max_requests=64,
        max_transferred_bytes=1_048_576,
        max_full_object_downloads=28,
        min_range_requests=0,
        required_metadata=[
            "variable", "subset_shape", "dtype", "chunk_objects_read", "chunk_objects_total",
            "formula_mismatches", "xarray_mismatches", "dimension_names", "axis_mismatches",
        ],
        expected_metadata={
            "variable": "temperature", "subset_shape": [2, 4, 8], "dtype": "<f4",
            "chunk_objects_read": 8, "chunk_objects_total": 32,
            "formula_mismatches": 0, "xarray_mismatches": 0,
            # Honua must associate the decoded block with the right dimensions in the
            # right order, and read the CF coordinate arrays those dimensions index. A
            # reader that transposed or reversed the spatial axes returns
            # correct-looking samples against wrong coordinates.
            "dimension_names": ["time", "y", "x"],
            "axis_mismatches": 0,
        },
    ),
}


def _assignment(
    version: str,
    lane: str,
    facets: tuple[str, ...],
    contract_revision: str,
    capability_key: str,
    budget_profile: str,
) -> GovernedAssignment:
    return GovernedAssignment(
        version, lane, facets, contract_revision, capability_key, budget_profile
    )


# This is the normalized certification subset of the broader diagnostic lane.
# Rows not listed here remain available in the uploaded native artifacts but
# cannot accidentally enter the governed certification ledger.
GOVERNED_ASSIGNMENTS = {
    ("3d-tiles", "browser-render", "CesiumJS"): _assignment(
        "1.144.0", "js-cesium", ("positive", "media-schema", "recovery"),
        "3d-tiles-1.1", "format.3d-tiles", "3d-tiles"),
    ("cog", "dataset-read", "GDAL"): _assignment(
        "3.8.4", "gdal-cog", ("positive", "metadata", "crs-axis"),
        "cog-1.0", "format.cog", "cog"),
    ("cog", "structure-validate", "rio-cogeo"): _assignment(
        "7.0.2", "rio-cogeo", ("positive", "metadata", "range-efficiency"),
        "cog-1.0", "format.cog", "cog"),
    ("cog", "window-read", "Rasterio"): _assignment(
        "1.5.1", "rasterio-cog", ("positive", "metadata", "crs-axis", "range-efficiency"),
        "cog-1.0", "format.cog", "cog"),
    ("flatgeobuf", "feature-read", "GDAL"): _assignment(
        "3.8.4", "gdal-flatgeobuf", ("positive", "metadata", "crs-axis"),
        "flatgeobuf-current", "format.flatgeobuf", "flatgeobuf"),
    ("flatgeobuf", "feature-read", "GeoPandas"): _assignment(
        "1.1.4", "geopandas-flatgeobuf", ("positive", "metadata", "crs-axis"),
        "flatgeobuf-current", "format.flatgeobuf", "flatgeobuf"),
    ("flatgeobuf", "feature-read", "Pyogrio"): _assignment(
        "0.13.0", "pyogrio-flatgeobuf", ("positive", "metadata", "crs-axis"),
        "flatgeobuf-current", "format.flatgeobuf", "flatgeobuf"),
    ("flatgeobuf", "feature-read", "flatgeobuf-js"): _assignment(
        "4.4.0", "node-flatgeobuf", ("positive", "metadata", "media-schema"),
        "flatgeobuf-current", "format.flatgeobuf", "flatgeobuf"),
    ("geoparquet", "feature-read", "GDAL"): _assignment(
        "3.14.0", "gdal-geoparquet", ("positive", "metadata", "media-schema"),
        "geoparquet-1.1", "format.geoparquet", "geoparquet"),
    ("geoparquet", "feature-read", "PyArrow"): _assignment(
        "25.0.1", "pyarrow-geoparquet", ("positive", "metadata", "media-schema"),
        "geoparquet-1.1", "format.geoparquet", "geoparquet"),
    ("geoparquet", "geometry-read", "GeoPandas"): _assignment(
        "1.1.4", "geopandas-geoparquet", ("positive", "metadata", "crs-axis"),
        "geoparquet-1.1", "format.geoparquet", "geoparquet"),
    ("hdf5-netcdf", "dataset-read", "h5py"): _assignment(
        "3.16.0", "h5py", ("positive", "metadata"),
        "hdf5-cloud-optimized-v1", "format.hdf5-netcdf", "hdf5-full"),
    ("hdf5-netcdf", "header-read", "h5dump"): _assignment(
        "1.10.10", "h5dump", ("positive", "metadata"),
        "hdf5-cloud-optimized-v1", "format.hdf5-netcdf", "hdf5-full"),
    ("hdf5-netcdf", "metadata-statistics", "h5stat"): _assignment(
        "1.10.10", "h5stat", ("positive", "metadata", "range-efficiency"),
        "hdf5-cloud-optimized-v1", "format.hdf5-netcdf", "hdf5-range"),
    ("hdf5-netcdf", "multidimensional-read", "xarray"): _assignment(
        "2026.7.0", "xarray-netcdf", ("positive", "metadata", "crs-axis"),
        "hdf5-cloud-optimized-v1", "format.hdf5-netcdf", "hdf5-full"),
    ("hdf5-netcdf", "repack", "h5repack"): _assignment(
        "1.10.10", "h5repack", ("positive", "metadata"),
        "hdf5-cloud-optimized-v1", "format.hdf5-netcdf", "hdf5-full"),
    ("pmtiles", "archive-read", "pmtiles"): _assignment(
        "3.7.0", "python-pmtiles", ("positive", "metadata", "range-efficiency"),
        "pmtiles-3", "format.pmtiles", "pmtiles-range"),
    ("pmtiles", "browser-archive-read", "PMTiles-browser-viewer"): _assignment(
        "4.5.0", "node-pmtiles", ("positive", "metadata", "range-efficiency"),
        "pmtiles-3", "format.pmtiles", "pmtiles-range"),
    ("pmtiles", "producer-validate", "Tippecanoe"): _assignment(
        "2.79.0", "tippecanoe-pmtiles", ("positive", "metadata", "media-schema"),
        "pmtiles-3", "format.pmtiles", "pmtiles-full"),
    ("zarr", "array-read", "zarr"): _assignment(
        "3.3.0", "zarr-python", ("positive", "metadata"),
        "zarr-v2", "format.zarr", "zarr"),
    ("zarr", "distributed-array-compute", "Dask"): _assignment(
        "2026.7.1", "dask-zarr", ("positive", "metadata", "range-efficiency"),
        "zarr-v2", "format.zarr", "zarr"),
    ("zarr", "multidimensional-subset", "xarray"): _assignment(
        "2026.7.0", "xarray-zarr", ("positive", "metadata", "crs-axis", "range-efficiency"),
        "zarr-v2", "format.zarr", "zarr"),
    ("zarr", "store-read", "fsspec"): _assignment(
        "2026.7.0", "fsspec-zarr", ("positive", "metadata", "range-efficiency"),
        "zarr-v2", "format.zarr", "zarr"),
    # No `crs-axis` facet: this cell checks the decoded values, the dimension order and
    # the CF coordinate arrays, but the canonical Zarr fixture declares no CRS, so
    # Honua legitimately reports SRID 0 and a conformance claim about CRS handling
    # would not be earned by anything measured here.
    ("zarr", "subset-transcode", "xarray"): _assignment(
        "2026.7.0", "honua-zarr-transcode", ("positive", "metadata", "range-efficiency"),
        "zarr-v2", "format.zarr", "zarr-honua-subset"),
}


def _now() -> str:
    return datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")


def _observation(surface: str, operation: str, client: str, lane: str, started: str,
                 args: argparse.Namespace, version: str | None = None) -> dict:
    return {
        "surface": surface,
        "operation": operation,
        "canonical_client": client,
        "client_version": version or CLIENTS[client],
        "lane": lane,
        "deployment_target": "local-docker",
        "result": "pass",
        "skip_reason": None,
        "source_sha": args.source_sha,
        "producer_source_sha": getattr(args, "generator_source_sha", None) or args.source_sha,
        "image_digest": args.image_digest,
        "fixture_revision": args.fixture_revision,
        "evidence_uri": args.evidence_uri,
        "started_at": started,
        "completed_at": _now(),
    }


def _run(*command: str) -> subprocess.CompletedProcess[str]:
    return subprocess.run(command, check=True, capture_output=True, text=True)


def _consumer_evidence(args: argparse.Namespace) -> dict:
    """
    Returns what the artifact generator recorded while Honua read the canonical inputs.

    #4398: the range-efficiency budgets had nothing measuring them because nothing in
    the lane observed Honua's cloud-native reads. The generator now drives
    `CogMetadataExtractor` and `ZarrSubsetReader` through an HTTP origin that counts
    requests, ranged requests, whole-object pulls and bytes; this is that receipt.
    """
    evidence = getattr(args, "consumer_evidence", None)
    if not isinstance(evidence, dict):
        raise ValueError(
            "honua-consumer-evidence.json is missing; the lane cannot attribute the "
            "COG and Zarr cells to Honua or measure their range budgets")
    return evidence


def _consumer_transfer(args: argparse.Namespace, surface: str) -> dict:
    surface_evidence = _consumer_evidence(args).get(surface)
    if not isinstance(surface_evidence, dict):
        raise ValueError(f"honua-consumer-evidence.json records no {surface} read")
    return dict(surface_evidence.get("observed_transfer") or {})


FAILURE_IDENTITIES = {
    "validate_geoparquet": ("geoparquet", "feature-read", "PyArrow"),
    "validate_flatgeobuf": ("flatgeobuf", "feature-read", "Pyogrio"),
    "validate_pmtiles": ("pmtiles", "archive-read", "pmtiles"),
    "validate_cog": ("cog", "window-read", "Rasterio"),
    "validate_hdf5_netcdf": ("hdf5-netcdf", "dataset-read", "h5py"),
    "validate_zarr": ("zarr", "multidimensional-subset", "xarray"),
    "validate_honua_zarr_subset": ("zarr", "subset-transcode", "xarray"),
    "validate_javascript": ("flatgeobuf", "feature-read", "flatgeobuf-js"),
}

DIAGNOSTIC_FAILURE_IDENTITIES = {
    "validate_native_results": ("pmtiles", "archive-verify", "go-pmtiles"),
    "validate_stac": ("stac", "collection-discovery", "PySTAC-Client"),
}


def _failure_identity(validator_name: str) -> tuple[str, str, str]:
    return FAILURE_IDENTITIES.get(validator_name) or DIAGNOSTIC_FAILURE_IDENTITIES.get(
        validator_name, ("diagnostic", validator_name, validator_name)
    )


def _is_governed(observation: dict) -> bool:
    return (observation["surface"], observation["operation"], observation["canonical_client"]) in GOVERNED_ASSIGNMENTS


def _collect(observations: list[dict], validator, path, args: argparse.Namespace, transform=None) -> None:
    """Run one format independently so a failure cannot hide later matrix rows."""
    started = _now()
    try:
        results = validator(path, args)
        observations.extend(transform(results) if transform else results)
    except Exception as exc:  # evidence must retain the failed cell and continue
        surface, operation, client = _failure_identity(validator.__name__)
        assignment = GOVERNED_ASSIGNMENTS.get((surface, operation, client))
        version = CLIENTS.get(client) or (assignment.version if assignment else "unknown")
        failure = _observation(
            surface, operation, client, validator.__name__, started, args, version,
        )
        failure["result"] = "fail"
        detail = f"{type(exc).__name__}: {exc}"
        if isinstance(exc, subprocess.CalledProcessError):
            process_output = "\n".join(
                value.strip() for value in (exc.stdout, exc.stderr) if value and value.strip()
            )
            if process_output:
                detail = f"{detail}\n{process_output[-4000:]}"
        failure["failure_reason"] = detail
        observations.append(failure)


def _collect_client(observations: list[dict], surface: str, operation: str, client: str,
                    lane: str, args: argparse.Namespace, check, *, unbound: bool = False,
                    expected_version: str | None = None,
                    observed_metadata: dict | None = None,
                    observed_transfer: dict | None = None) -> None:
    """Collect one client independently so its verdict cannot hide or misattribute siblings.

    ``observed_metadata`` / ``observed_transfer`` are mutable dictionaries the ``check``
    closure fills in as it reads the artifact (#4398). They carry what the consumer
    actually saw into :func:`_evaluate_budget`, which is what turns the declared
    ``FORMAT_BUDGET_PROFILES`` oracles into assertions instead of documentation.
    """
    started = _now()
    try:
        detected_version = check()
        observation = _observation(
            surface, operation, client, lane, started, args,
            detected_version if isinstance(detected_version, str) else None,
        )
        if observed_metadata:
            observation["observed_metadata"] = dict(observed_metadata)
        if observed_transfer:
            observation["observed_transfer"] = dict(observed_transfer)
        if unbound:
            observation["result"] = "skip"
            observation["skip_reason"] = UNBOUND_CONSUMER_GAP
    except Exception as exc:  # evidence must retain the exact client that failed
        observation = _observation(
            surface, operation, client, lane, started, args,
            expected_version or CLIENTS.get(client, "unknown"),
        )
        observation["result"] = "fail"
        detail = f"{type(exc).__name__}: {exc}"
        if isinstance(exc, subprocess.CalledProcessError):
            process_output = "\n".join(
                value.strip() for value in (exc.stdout, exc.stderr) if value and value.strip()
            )
            if process_output:
                detail = f"{detail}\n{process_output[-4000:]}"
        observation["failure_reason"] = detail
    observations.append(observation)


def _command_version(client: str, *command: str, expected_version: str | None = None) -> str:
    completed = _run(*command)
    output = f"{completed.stdout}\n{completed.stderr}"
    match = re.search(r"(?<!\d)(\d+\.\d+\.\d+)(?!\d)", output)
    if match is None:
        raise ValueError(f"Could not determine {client} version from {' '.join(command)}")
    version = match.group(1)
    expected = expected_version or CLIENTS[client]
    if version != expected:
        raise ValueError(f"{client} version {version} does not match evidence pin {expected}")
    return version


def _mark_unbound(observations: list[dict]) -> list[dict]:
    for observation in observations:
        if observation["result"] == "pass" and not has_derived_binding(observation):
            observation["result"] = "skip"
            observation["skip_reason"] = UNBOUND_CONSUMER_GAP
    return observations


def _apply_producer_attribution(observation: dict) -> None:
    """
    Records which surfaces have Honua code in the producing loop, and refuses a pass
    to any observation that does not (#4398).

    This is the structural half of the fix: the COG and Zarr cells validate an
    artifact ``rio_cogeo.cog_translate`` and ``xarray.to_zarr`` wrote, so however
    green their canonical clients are, they cannot be cited as Honua cloud-native
    evidence. Recording ``honua_in_loop`` on every row means a downstream consumer
    of the fragment can tell the two kinds of cell apart without reading this script.
    """
    identity = (
        observation["surface"], observation["operation"], observation["canonical_client"],
    )
    producer = ARTIFACT_PRODUCER_OVERRIDES.get(
        identity, ARTIFACT_PRODUCERS.get(observation["surface"], "third-party-fixture"))
    if has_derived_binding(observation):
        producer = "honua"
    observation["artifact_producer"] = producer
    observation["honua_in_loop"] = producer == "honua"
    if not observation["honua_in_loop"] and observation["result"] == "pass":
        observation["result"] = "skip"
        observation["skip_reason"] = NON_HONUA_PRODUCER_GAP


def _digest_evidence(*roots: Path) -> str:
    digest = hashlib.sha256()
    for root in roots:
        for path in sorted(item for item in root.rglob("*") if item.is_file()):
            digest.update(f"{root.name}/{path.relative_to(root).as_posix()}\0".encode())
            digest.update(path.read_bytes())
    return f"sha256:{digest.hexdigest()}"


def _ungoverned_failure(observation: dict) -> dict:
    failure = {
        **observation, "governed": False, "hard_gated": False,
        "evidence_digest": None, "evidence_receipt": None,
        "facet_results": None, "evidence_uri": None,
    }
    _apply_producer_attribution(failure)
    return failure


def _normalize_observations(observations: list[dict], args: argparse.Namespace) -> list[dict]:
    normalized = []
    for observation in observations:
        identity = (
            observation["surface"], observation["operation"],
            observation["canonical_client"],
        )
        assignment = GOVERNED_ASSIGNMENTS.get(identity)
        if assignment is None and observation.get("result") == "fail":
            normalized.append(_ungoverned_failure(observation))
            continue
        if assignment is None:
            continue
        if observation["client_version"] != assignment.version:
            mismatch = (
                f"Observed client version {observation['client_version']} does not match "
                f"governed version {assignment.version}"
            )
            prior = observation.get("failure_reason") if observation["result"] == "fail" else None
            observation["failure_reason"] = f"{prior}; {mismatch}" if prior else mismatch
            observation["result"] = "fail"
        observation["client_lane"] = assignment.lane
        observation["scenario_facets"] = list(assignment.facets)
        observation["contract_revision"] = assignment.contract_revision
        observation["auth_policy_revision"] = "anonymous-v1"
        observation["evidence_digest"] = args.evidence_digest
        observation["evidence_receipt"] = None
        observation["evidence_uri"] = (
            f"https://evidence.honua.io/data/sha256/{args.evidence_digest[7:]}"
        )
        facet_result = "pass" if observation["result"] == "pass" else observation["result"]
        observation["facet_results"] = {
            facet: {"result": facet_result, "evidence_digest": args.evidence_digest}
            for facet in assignment.facets
        }
        observation["budget_profile"] = assignment.budget_profile
        observation["hard_gated"] = identity in HARD_GATED_CELLS
        _apply_producer_attribution(observation)
        if (identity in OFFLINE_GENERATED_CELLS and observation["result"] == "pass"
                and observation["producer_source_sha"] != observation["source_sha"]):
            observation["result"] = "skip"
            observation["skip_reason"] = _generator_provenance_gap(
                observation["producer_source_sha"], observation["source_sha"])
        if observation["result"] == "pass":
            # #4398: the blanket pass -> skip rewrite is retired. A cell that measured
            # its declared oracles now passes and carries a real evidence digest; a cell
            # that did not says exactly which budget it failed to measure, instead of
            # one generic gap string for all twenty-three rows.
            unmet = _evaluate_budget(observation, assignment)
            observation["budget_results"] = {
                "profile": assignment.budget_profile,
                "met": not unmet,
                "unmet": unmet,
            }
            if unmet:
                observation["result"] = "skip"
                observation["skip_reason"] = "; ".join(unmet)
                observation["evidence_digest"] = None
                observation["facet_results"] = None
                observation["evidence_uri"] = None
        elif observation["result"] == "skip":
            observation["evidence_digest"] = None
            observation["facet_results"] = None
            observation["evidence_uri"] = None
        normalized.append(observation)
    return normalized


def _geoparquet_column_crs(column: dict) -> str | None:
    """
    Resolves the GeoParquet column CRS, honouring the specification's default.

    #4479: an omitted `crs` is not a missing CRS — the GeoParquet default is
    OGC:CRS84, WGS 84 in longitude/latitude order, and
    `GeoParquetFeatureWriter.ResolveGeoParquetCrsProjJson` deliberately omits the
    field for EPSG:4326 output for exactly that reason. Reading `column["crs"]`
    literally observed `None` for every Honua-produced artifact and could never
    match the profile's declared `EPSG:4326` oracle. OGC:CRS84 and EPSG:4326 are
    the same datum, and GeoParquet fixes the stored coordinates in (x, y) order
    regardless of the CRS axis order, so both resolve to the declared token. An
    explicit JSON `null` means "no CRS" and stays unresolved.
    """
    if "crs" not in column:
        return "EPSG:4326"
    resolved = _normalize_crs(column.get("crs"))
    return "EPSG:4326" if resolved == "OGC:CRS84" else resolved


def _geoparquet_bounds(column: dict, read_covering) -> list[float]:
    """
    Aggregates the artifact bounds out of the emitted GeoParquet 1.1 covering.

    #4479: the writer emits no `bbox` value inside the geometry column metadata.
    It declares a `covering` descriptor whose paths address a physical `bbox`
    struct column (`xmin`/`ymin`/`xmax`/`ymax`), so a consumer reads the aggregate
    extent by reducing that column, not by reading a metadata scalar. Reading
    `column["bbox"]` observed `[]` and could never match the declared oracle.

    ``read_covering`` resolves one covering path to that column's values; the
    caller supplies it so this aggregation stays testable without an Arrow
    toolchain. A producer that instead writes a metadata `bbox` still works.
    """
    covering = ((column.get("covering") or {}).get("bbox")) or {}
    aggregates = (("xmin", min), ("ymin", min), ("xmax", max), ("ymax", max))
    bounds: list[float] = []
    for member, aggregate in aggregates:
        values = read_covering(covering.get(member) or [])
        if not values:
            bounds = []
            break
        bounds.append(float(aggregate(values)))
    if bounds:
        return bounds
    return [float(value) for value in (column.get("bbox") or [])]


def _geoparquet_metadata(geo: dict, feature_count: int, read_covering) -> dict[str, Any]:
    """Renders what a GeoParquet consumer observes from the emitted `geo` metadata."""
    primary = geo.get("primary_column")
    column = (geo.get("columns") or {}).get(primary) or {}
    return {
        "geo.version": geo.get("version"),
        "primary_column": primary,
        "geometry_encoding": (column.get("encoding") or "").upper(),
        "crs": _geoparquet_column_crs(column),
        "feature_count": feature_count,
        "bounds": _geoparquet_bounds(column, read_covering),
    }


def _crs84_as_epsg4326(crs: str | None) -> str | None:
    """OGC:CRS84 and EPSG:4326 are one datum with GeoParquet's fixed (x, y) storage order."""
    return "EPSG:4326" if crs == "OGC:CRS84" else crs


def _geo_declarations(geo: dict | None) -> dict[str, Any]:
    """The file-level `geo` declarations a consumer decoded, keyed like the budget profile."""
    if not isinstance(geo, dict):
        return {}
    column = (geo.get("columns") or {}).get(geo.get("primary_column")) or {}
    declared: dict[str, Any] = {}
    if geo.get("version") is not None:
        declared["geo.version"] = geo["version"]
    if column.get("encoding"):
        declared["geometry_encoding"] = str(column["encoding"]).upper()
    return declared


def _geopandas_geoparquet_metadata(frame, geo: dict | None) -> dict[str, Any]:
    """
    Renders what GeoPandas itself read back from a GeoParquet artifact (#4799).

    Before #4799 the GeoPandas cell only asserted the frame was non-empty, so it
    reported no `observed_metadata` and `_evaluate_budget` always skipped it however
    healthy the artifact was. Count, bounds, CRS and the geometry column come from the
    decoded GeoDataFrame; `geo.version` and the encoding come from the `geo` metadata
    GeoPandas decoded to build that frame (``geo``), so nothing here is borrowed from
    the PyArrow cell.
    """
    observed: dict[str, Any] = {
        "primary_column": frame.geometry.name,
        "crs": _crs84_as_epsg4326(_normalize_crs(frame.crs)),
        "feature_count": int(len(frame)),
        "bounds": [float(value) for value in frame.total_bounds],
    }
    observed.update(_geo_declarations(geo))
    return observed


def _gdal_geoparquet_metadata(info: dict) -> dict[str, Any]:
    """
    Renders what GDAL read back from a GeoParquet artifact, from `ogrinfo -json` (#4799).

    Count, extent, CRS and geometry column name are GDAL's own decode of the layer.
    `geo.version` and the encoding come from the footer `geo` key GDAL exposes in its
    `_PARQUET_METADATA_` layer metadata domain (requested with `-mdd`).
    """
    layers = info.get("layers") or []
    if len(layers) != 1:
        raise ValueError(f"GDAL reported {len(layers)} GeoParquet layers, expected 1")
    layer = layers[0]
    fields = layer.get("geometryFields") or []
    if not fields:
        raise ValueError("GDAL reported no GeoParquet geometry field")
    field = fields[0]
    projjson = (field.get("coordinateSystem") or {}).get("projjson")
    observed: dict[str, Any] = {
        "primary_column": field.get("name"),
        "crs": _crs84_as_epsg4326(_normalize_crs(projjson)) if projjson else None,
        "feature_count": layer.get("featureCount"),
        "bounds": [float(value) for value in field.get("extent") or []],
    }
    raw_geo = ((layer.get("metadata") or {}).get("_PARQUET_METADATA_") or {}).get("geo")
    observed.update(_geo_declarations(json.loads(raw_geo) if raw_geo else None))
    return {key: value for key, value in observed.items() if value not in (None, [])}


def validate_geoparquet(path: Path, args: argparse.Namespace) -> list[dict]:
    import geopandas
    import pyarrow
    import pyarrow.compute
    import pyarrow.parquet

    observations: list[dict] = []
    # #4398: what the consumer actually reads back, compared against the declared
    # FORMAT_BUDGET_PROFILES oracle by _evaluate_budget.
    metadata_seen: dict[str, Any] = {}

    def pyarrow_check() -> None:
        table = pyarrow.parquet.read_table(path)
        if table.num_rows < 1:
            raise ValueError("PyArrow read zero GeoParquet rows")
        raw = (table.schema.metadata or {}).get(b"geo")
        if raw is None:
            raise ValueError("PyArrow schema has no GeoParquet 'geo' metadata")

        def read_covering(parts: list[str]) -> list[float] | None:
            """Resolves one declared covering path onto the physical bbox column."""
            if not parts or parts[0] not in table.column_names:
                return None
            values = table.column(parts[0])
            for member in parts[1:]:
                try:
                    values = pyarrow.compute.struct_field(values, member)
                except (KeyError, TypeError, pyarrow.ArrowInvalid):
                    return None
            return values.drop_null().to_pylist()

        metadata_seen.update(
            _geoparquet_metadata(json.loads(raw), table.num_rows, read_covering))

    # #4799: each consumer reports what it read itself, never the PyArrow cell's values.
    geopandas_seen: dict[str, Any] = {}
    gdal_seen: dict[str, Any] = {}

    def geopandas_check() -> None:
        frame = geopandas.read_parquet(path)
        if frame.empty or frame.geometry.isna().any() or frame.crs is None:
            raise ValueError("GeoPandas did not recover non-null geometries and CRS")
        # The `geo` metadata GeoPandas decodes to build the frame. This helper is
        # private to the pinned GeoPandas release; if a later release drops it, the
        # two declaration keys go unobserved and the budget skips naming them.
        geo = None
        try:
            from geopandas.io.arrow import _decode_metadata, _read_parquet_schema_and_metadata
        except ImportError:
            pass
        else:
            _schema, file_metadata = _read_parquet_schema_and_metadata(path, None)
            raw = (file_metadata or {}).get(b"geo")
            geo = _decode_metadata(raw) if raw else None
        geopandas_seen.update(_geopandas_geoparquet_metadata(frame, geo))

    def gdal_check() -> str:
        image = os.getenv("HONUA_CNG_GDAL_IMAGE")
        ogrinfo = ("ogrinfo", "-json", "-al", "-so", "-mdd", "_PARQUET_METADATA_")
        if not image:
            info = _run(*ogrinfo, str(path))
            gdal_seen.update(_gdal_geoparquet_metadata(json.loads(info.stdout)))
            return _command_version("GDAL", "gdalinfo", "--version")

        artifact = path.resolve()
        mount = f"{artifact.parent}:/data:ro"
        container_prefix = (
            "docker", "run", "--rm", "--network", "none",
            "--volume", mount, image,
        )
        info = _run(*container_prefix, *ogrinfo, f"/data/{artifact.name}")
        gdal_seen.update(_gdal_geoparquet_metadata(json.loads(info.stdout)))
        return _command_version(
            "GDAL", *container_prefix, "gdalinfo", "--version",
            expected_version="3.14.0",
        )

    _collect_client(
        observations, "geoparquet", "feature-read", "PyArrow", "pyarrow-geoparquet", args,
        pyarrow_check, observed_metadata=metadata_seen)
    _collect_client(
        observations, "geoparquet", "geometry-read", "GeoPandas", "geopandas-geoparquet", args,
        geopandas_check, observed_metadata=geopandas_seen)
    _collect_client(
        observations, "geoparquet", "feature-read", "GDAL", "gdal-geoparquet", args, gdal_check,
        expected_version="3.14.0" if os.getenv("HONUA_CNG_GDAL_IMAGE") else None,
        observed_metadata=gdal_seen,
    )
    return observations


def validate_flatgeobuf(path: Path, args: argparse.Namespace) -> list[dict]:
    import geopandas
    import pyogrio

    observations: list[dict] = []
    metadata_seen: dict[str, Any] = {}
    geopandas_seen: dict[str, Any] = {}
    gdal_seen: dict[str, Any] = {}

    def pyogrio_check() -> None:
        frame = pyogrio.read_dataframe(path)
        if frame.empty or frame.geometry.isna().any() or frame.crs is None:
            raise ValueError("Pyogrio did not recover non-null FlatGeobuf geometries and CRS")
        metadata_seen.update(_flatgeobuf_frame_metadata(frame))

    def geopandas_check() -> None:
        frame = geopandas.read_file(path)
        if frame.empty or frame.geometry.isna().any() or frame.crs is None:
            raise ValueError("GeoPandas did not recover FlatGeobuf geometries and CRS")
        geopandas_seen.update(_flatgeobuf_frame_metadata(frame))

    def gdal_check() -> str:
        info = read_flatgeobuf(path)
        gdal_seen.update(_gdal_flatgeobuf_metadata(info))
        return _command_version("GDAL", "gdalinfo", "--version")

    _collect_client(
        observations, "flatgeobuf", "feature-read", "Pyogrio", "pyogrio-flatgeobuf", args,
        pyogrio_check, observed_metadata=metadata_seen)
    _collect_client(observations, "flatgeobuf", "feature-read", "GeoPandas", "geopandas-flatgeobuf", args,
                    geopandas_check, observed_metadata=geopandas_seen)
    _collect_client(observations, "flatgeobuf", "feature-read", "GDAL", "gdal-flatgeobuf", args,
                    gdal_check, observed_metadata=gdal_seen)
    return observations


def _flatgeobuf_frame_metadata(frame) -> dict[str, Any]:
    """Capture this client's decoded geometry, count, CRS and extent, not fixture values."""
    types = sorted(set(str(value) for value in frame.geometry.geom_type))
    return {
        "geometry_type": types[0] if len(types) == 1 else ",".join(types),
        "feature_count": int(len(frame)),
        "crs": _normalize_crs(frame.crs),
        "bounds": [float(value) for value in frame.total_bounds],
    }


def _gdal_flatgeobuf_metadata(info: dict) -> dict[str, Any]:
    """Read GDAL's independent ogrinfo JSON projection of the FlatGeobuf layer."""
    layers = info.get("layers") or []
    if len(layers) != 1:
        raise ValueError(f"GDAL reported {len(layers)} FlatGeobuf layers, expected 1")
    layer = layers[0]
    fields = layer.get("geometryFields") or []
    if len(fields) != 1:
        raise ValueError("GDAL did not report exactly one FlatGeobuf geometry field")
    field = fields[0]
    observed = {
        "geometry_type": field.get("type"),
        "feature_count": layer.get("featureCount"),
        "crs": _normalize_crs((field.get("coordinateSystem") or {}).get("projjson")),
        "bounds": [float(value) for value in field.get("extent") or []],
    }
    return {key: value for key, value in observed.items() if value not in (None, [])}


def validate_pmtiles(path: Path, args: argparse.Namespace) -> list[dict]:
    from pmtiles.reader import Reader, all_tiles

    started = _now()
    content, serving_source = load_source(path, args.base_url)
    source = HttpRangeSource(content, serving_source["url"])
    observation = _observation("pmtiles", "archive-read", "pmtiles", "python-pmtiles", started, args)
    observation["serving_source"] = serving_source
    observation["observed_transfer"] = source.transfer
    observation["http_responses"] = source.responses
    try:
        reader = Reader(source)
        header = reader.header()
        metadata = reader.metadata()
        tiles = list(all_tiles(source))
        if header.get("version") != 3:
            raise ValueError(f"PMTiles reader reported version={header.get('version')!r}, expected 3")
        if not isinstance(metadata, dict):
            raise ValueError("PMTiles metadata is not an object")
        expected_coordinates = {(z, x, y) for z in range(3) for x in range(1 << z) for y in range(1 << z)}
        coordinates = [tuple(tile[0]) for tile in tiles]
        if len(coordinates) != 21 or set(coordinates) != expected_coordinates:
            raise ValueError("PMTiles canonical fixture tile coordinates differ")
        if any(not tile[1] for tile in tiles):
            raise ValueError("PMTiles reader found an empty fixture tile")
    except Exception as error:
        observation["result"] = "fail"
        observation["failure_reason"] = f"{type(error).__name__}: {error}"
        return [observation]
    finally:
        observation["completed_at"] = _now()
    # #4398: the declared pmtiles budget oracle, read back from the archive Honua wrote.
    observation["observed_metadata"] = {
        "spec_version": str(header.get("version")),
        "tile_type": _pmtiles_tile_type(header.get("tile_type")),
        "bounds": [
            header.get("min_lon_e7", 0) / 1e7, header.get("min_lat_e7", 0) / 1e7,
            header.get("max_lon_e7", 0) / 1e7, header.get("max_lat_e7", 0) / 1e7,
        ],
        "zoom_range": [header.get("min_zoom"), header.get("max_zoom")],
        "tile_count": len(tiles),
    }
    return [observation]


def _pmtiles_tile_type(raw) -> str:
    """Maps the PMTiles v3 numeric tile-type enum onto the profile's spelling."""
    if isinstance(raw, Enum):
        raw = raw.value
    if isinstance(raw, str):
        return raw.lower()
    return {0: "unknown", 1: "mvt", 2: "png", 3: "jpeg", 4: "webp", 5: "avif"}.get(raw, str(raw))


def _normalize_crs(raw) -> str | None:
    """Renders a PROJJSON / pyproj / string CRS as the profile's ``AUTHORITY:CODE``."""
    if raw is None:
        return None
    if isinstance(raw, str):
        return raw
    to_string = getattr(raw, "to_string", None)
    if callable(to_string):
        return to_string()
    if isinstance(raw, dict):
        authority = raw.get("id") or {}
        if authority.get("authority") and authority.get("code") is not None:
            return f"{authority['authority']}:{authority['code']}"
    return str(raw)


def _expected_transcoded_tile():
    """
    Recomputes the tile Honua must have transcoded, from the fixture's declared formula.

    `generate-canonical-fixtures.py` writes `canonical.webmercator.cog.tif` as
    value(row, col) = row * 512 + col with a single nodata cell at (3, 7); Honua reads
    its base-level north-west 256x256 tile and re-encodes it. Deriving the oracle from
    the formula rather than from a stored copy of a previous run is what makes this a
    proof: a snapshot would agree with whatever the transcode last produced.
    """
    import numpy

    expected = numpy.arange(512 * 512, dtype=numpy.float32).reshape(512, 512)[:256, :256].copy()
    expected[3, 7] = -9999.0
    return expected


def validate_cog(path: Path, args: argparse.Namespace) -> list[dict]:
    """
    Validates the COG **Honua transcoded**, not the fixture a third party wrote.

    #4398: this cell used to open `canonical.cog.tif` — `rio_cogeo.cog_translate`
    output — so rasterio, rio-cogeo and GDAL were validating Python's own file and no
    Honua code was in the loop. `path` is now `honua.cog.tif`, produced by
    `CogMetadataExtractor` + `TileDecompressor` + `CogTiffTileEncoder` reading the
    third-party fixture over counted HTTP range requests.
    """
    import numpy
    import rasterio
    from rio_cogeo.cogeo import cog_validate

    observations: list[dict] = []

    metadata_seen: dict[str, Any] = {}
    transfer = _consumer_transfer(args, "cog")

    def rasterio_check() -> None:
        expected = _expected_transcoded_tile()
        with rasterio.open(path) as dataset:
            if dataset.driver != "GTiff" or dataset.crs is None or dataset.count < 1:
                raise ValueError("Rasterio did not recover a georeferenced COG")
            pixels = dataset.read(1)
            bounds = dataset.bounds
            metadata_seen.update({
                "crs": _normalize_crs(dataset.crs),
                "dimensions": [dataset.width, dataset.height],
                "band_count": dataset.count,
                "nodata": dataset.nodata,
                "overview_count": len(dataset.overviews(1)),
                "bounds": [bounds.left, bounds.bottom, bounds.right, bounds.top],
            })
        if pixels.shape != expected.shape:
            raise ValueError(
                f"Honua transcoded a {pixels.shape} tile, expected {expected.shape}")
        metadata_seen["pixel_mismatches"] = int(numpy.count_nonzero(pixels != expected))
        metadata_seen["samples"] = {
            f"{row},{col}": float(pixels[row, col])
            for row, col in ((0, 0), (0, 255), (255, 0), (255, 255), (3, 7))
        }

    def rio_cogeo_check() -> None:
        valid, errors, _warnings = cog_validate(path, strict=True)
        if not valid:
            raise ValueError(f"rio-cogeo validation failed: {errors}")

    def gdal_check() -> str:
        _run("gdalinfo", "-json", str(path))
        return _command_version("GDAL", "gdalinfo", "--version")

    _collect_client(
        observations, "cog", "window-read", "Rasterio", "rasterio-cog", args, rasterio_check,
        observed_metadata=metadata_seen, observed_transfer=transfer)
    _collect_client(
        observations, "cog", "structure-validate", "rio-cogeo", "rio-cogeo", args, rio_cogeo_check,
        observed_metadata=metadata_seen, observed_transfer=transfer)
    _collect_client(
        observations, "cog", "dataset-read", "GDAL", "gdal-cog", args, gdal_check,
        observed_metadata=metadata_seen)
    return observations


def validate_zarr_support_contract(evidence: dict, matrix_path: Path) -> None:
    matrix = json.loads(matrix_path.read_text(encoding="utf-8"))
    if matrix.get("format") != "honua.zarr-support/v1" or evidence.get("support_contract") != matrix["format"]:
        raise ValueError("Honua Zarr support contract is missing or has an unknown version")
    metadata = evidence["store_metadata"]
    observed = {
        "version": metadata["zarr_format"],
        "dataType" if metadata["zarr_format"] == 2 else "normalizedDataType": metadata["dtype"],
        "order": metadata["order"], "chunkKeyEncoding": metadata["chunk_key_encoding"],
        "separator": metadata["separator"], "codec": metadata["compressor"] or "none",
    }
    if not any(all(cell.get(key) == value for key, value in observed.items()) for cell in matrix["cells"]):
        raise ValueError("Honua Zarr fixture is outside the executable support contract")


def validate_honua_zarr_subset(path: Path, args: argparse.Namespace) -> list[dict]:
    """
    Validates the Zarr subset **Honua decoded** out of the canonical store.

    #4398: the Zarr cells read the store `xarray.to_zarr` wrote, so they were consumer
    evidence for xarray. Honua does not write Zarr, so the artifact it can be held to is
    what its `ZarrSubsetReader` decodes. `honua-consumer-evidence.json` carries those
    samples plus the chunk objects and bytes the read cost; this cell checks them
    against two oracles that were computed without Honua: the fixture's declared
    formula, and xarray's own slice of the same store.
    """
    import numpy
    import xarray

    evidence = _consumer_evidence(args)
    zarr_evidence = evidence.get("zarr")
    if not isinstance(zarr_evidence, dict):
        raise ValueError(
            "honua-consumer-evidence.json carries no Zarr subset; the artifact generator "
            "did not drive Honua's Zarr reader")

    observed: dict[str, Any] = {}
    transfer = dict(zarr_evidence.get("observed_transfer") or {})

    def honua_subset_check() -> None:
        validate_zarr_support_contract(zarr_evidence, args.artifacts / "zarr-support-matrix.v1.json")
        start = list(zarr_evidence["start"])
        stop = list(zarr_evidence["stop"])
        shape = list(zarr_evidence["shape"])
        values = numpy.asarray(zarr_evidence["values"], dtype=numpy.float32)
        if values.size != int(numpy.prod(shape)):
            raise ValueError(
                f"Honua returned {values.size} samples for a subset of shape {shape}")
        decoded = values.reshape(shape)

        # Oracle 1: the fixture's declared formula, value(t, y, x) = t*128 + y*16 + x.
        formula = numpy.arange(4 * 8 * 16, dtype=numpy.float32).reshape(4, 8, 16)
        expected = formula[start[0]:stop[0], start[1]:stop[1], start[2]:stop[2]]
        observed["formula_mismatches"] = int(numpy.count_nonzero(decoded != expected))

        # Oracle 2: an independent implementation reading the same store.
        with xarray.open_zarr(path, chunks=None, consolidated=True) as dataset:
            reference = dataset[zarr_evidence["variable"]].values[
                start[0]:stop[0], start[1]:stop[1], start[2]:stop[2]]
        observed["xarray_mismatches"] = int(numpy.count_nonzero(decoded != reference))

        # Oracle 3: the CF coordinate arrays Honua read for the dimensions the decoded
        # block is indexed by, against the fixture's declared axis definitions.
        axes = zarr_evidence.get("axes") or {}
        expected_axes = {
            "y": numpy.linspace(22.0, 18.0, 8),
            "x": numpy.linspace(-160.0, -156.0, 16),
        }
        axis_mismatches = 0
        for name, expected_axis in expected_axes.items():
            read = axes.get(name)
            if not isinstance(read, dict) or "values" not in read:
                axis_mismatches += expected_axis.size
                continue
            values = numpy.asarray(read["values"], dtype=numpy.float64)
            if values.shape != expected_axis.shape:
                axis_mismatches += max(values.size, expected_axis.size)
                continue
            axis_mismatches += int(numpy.count_nonzero(
                ~numpy.isclose(values, expected_axis, rtol=0.0, atol=1e-9)))

        chunk_reads = zarr_evidence.get("chunk_reads") or {}
        observed.update({
            "variable": zarr_evidence["variable"],
            "subset_shape": shape,
            "dtype": zarr_evidence["data_type"],
            "chunk_objects_read": chunk_reads.get("chunk_objects_read"),
            "chunk_objects_total": chunk_reads.get("chunk_objects_total"),
            "dimension_names": axes.get("dimension_names"),
            "axis_mismatches": axis_mismatches,
        })

    observations: list[dict] = []
    _collect_client(
        observations, "zarr", "subset-transcode", "xarray", "honua-zarr-transcode",
        args, honua_subset_check, observed_metadata=observed, observed_transfer=transfer)
    return observations


def _validate_canonical_hdf5(path: Path) -> None:
    """Assert this lane's known NetCDF fixture, not arbitrary HDF conventions."""
    import h5py
    import numpy as np

    with h5py.File(path, "r") as handle:
        if "temperature" not in handle:
            raise ValueError("canonical temperature dataset is missing")
        data = handle["temperature"]
        if data.shape != (4, 8, 16):
            raise ValueError("canonical temperature shape differs")
        if data.chunks != (1, 4, 4):
            raise ValueError("canonical temperature chunks differ")
        if data.dtype.kind != "f" or data.dtype.itemsize != 4:
            raise ValueError("canonical temperature dtype differs from Float32")
        if not np.array_equal(data[:], np.arange(512, dtype=np.float32).reshape(4, 8, 16)):
            raise ValueError("canonical temperature values differ")
        for index, name in enumerate(("time", "y", "x")):
            scales = list(data.dims[index].values())
            if len(scales) != 1 or scales[0].name != "/" + name:
                raise ValueError("canonical dimension scale links differ")
        metadata = ((handle, "Conventions", "CF-1.10"),
                    (data, "units", "degC"), (data, "standard_name", "sea_surface_temperature"),
                    (handle["y"], "standard_name", "latitude"), (handle["y"], "units", "degrees_north"),
                    (handle["y"], "axis", "Y"), (handle["x"], "standard_name", "longitude"),
                    (handle["x"], "units", "degrees_east"), (handle["x"], "axis", "X"),
                    (handle["time"], "calendar", "proleptic_gregorian"),
                    (handle["time"], "units", "days since 2026-01-01 00:00:00"))
        for target, key, expected in metadata:
            actual = target.attrs.get(key)
            if isinstance(actual, bytes):
                actual = actual.decode("utf-8")
            if actual != expected:
                raise ValueError(f"canonical CF metadata differs: {key}")
        for name, expected in (("time", np.arange(4)), ("y", np.linspace(22., 18., 8)), ("x", np.linspace(-160., -156., 16))):
            if not np.array_equal(handle[name][:], expected):
                raise ValueError(f"canonical coordinate differs: {name}")


def _validate_canonical_xarray(path: Path) -> None:
    import numpy as np
    import xarray

    with xarray.open_dataset(path, engine="h5netcdf") as dataset:
        if dict(dataset.sizes) != {"time": 4, "y": 8, "x": 16}:
            raise ValueError("canonical multidimensional shape differs")
        data = dataset["temperature"]
        if data.dims != ("time", "y", "x"):
            raise ValueError("canonical dimension order differs")
        if data.dtype.kind != "f" or data.dtype.itemsize != 4:
            raise ValueError("canonical temperature dtype differs from Float32")
        if tuple(data.encoding.get("chunksizes", ())) != (1, 4, 4):
            raise ValueError("canonical temperature chunks differ")
        if not np.array_equal(data.values, np.arange(512, dtype=np.float32).reshape(4, 8, 16)):
            raise ValueError("canonical temperature values differ")
        for name, expected in (("time", np.array(["2026-01-01", "2026-01-02", "2026-01-03", "2026-01-04"], dtype="datetime64[ns]")),
                               ("y", np.linspace(22., 18., 8)), ("x", np.linspace(-160., -156., 16))):
            if dataset[name].dims != (name,) or not np.array_equal(dataset[name].values, expected):
                raise ValueError(f"canonical coordinate differs: {name}")
        expected_metadata = ((dataset, "Conventions", "CF-1.10"), (data, "units", "degC"),
                             (data, "standard_name", "sea_surface_temperature"),
                             (dataset["y"], "standard_name", "latitude"), (dataset["y"], "units", "degrees_north"),
                             (dataset["y"], "axis", "Y"), (dataset["x"], "standard_name", "longitude"),
                             (dataset["x"], "units", "degrees_east"), (dataset["x"], "axis", "X"))
        for target, key, expected in expected_metadata:
            if target.attrs.get(key) != expected:
                raise ValueError(f"canonical CF metadata differs: {key}")


def validate_hdf5_netcdf(path: Path, args: argparse.Namespace) -> list[dict]:
    observations: list[dict] = []

    def h5stat_check() -> str:
        _run("h5stat", str(path))
        return _command_version("h5stat", "h5stat", "-V")

    def h5dump_check() -> None:
        _run("h5dump", "-H", str(path))

    def h5repack_check() -> None:
        with tempfile.NamedTemporaryFile(suffix=".nc", delete=False) as stream:
            repacked = Path(stream.name)
        try:
            # This tiny fixture proves PAGE layout conversion, not a cloud-sized chunk profile.
            _run("h5repack", "-S", "PAGE", "-G", "262144", str(path), str(repacked))
            _validate_canonical_hdf5(repacked)
            _validate_canonical_xarray(repacked)
            import h5py
            with h5py.File(repacked, "r") as handle:
                properties = handle.id.get_create_plist()
                if properties.get_file_space_strategy()[0] != h5py.h5f.FSPACE_STRATEGY_PAGE:
                    raise ValueError("repacked file does not use PAGE file space strategy")
                if properties.get_file_space_page_size() != 262144:
                    raise ValueError("repacked PAGE size differs from 262144 bytes")
            statistics = _run("h5stat", "-S", str(repacked)).stdout
            metadata = re.search(r"File metadata:\s*(\d+) bytes", statistics)
            if not metadata or int(metadata.group(1)) > 262144:
                raise ValueError("repacked PAGE does not contain the reported file metadata")
        finally:
            repacked.unlink(missing_ok=True)

    def h5py_check() -> None:
        _validate_canonical_hdf5(path)

    def xarray_check() -> None:
        _validate_canonical_xarray(path)

    for operation, client, lane, check in (
        ("metadata-statistics", "h5stat", "h5stat", h5stat_check),
        ("header-read", "h5dump", "h5dump", h5dump_check),
        ("repack", "h5repack", "h5repack", h5repack_check),
        ("dataset-read", "h5py", "h5py", h5py_check),
        ("multidimensional-read", "xarray", "xarray-netcdf", xarray_check),
    ):
        _collect_client(observations, "hdf5-netcdf", operation, client, lane, args, check, unbound=True)
    return observations


def validate_zarr(path: Path, args: argparse.Namespace) -> list[dict]:
    import dask.array
    import fsspec
    import xarray
    import zarr

    observations: list[dict] = []
    metadata_seen: dict[str, Any] = {}

    def zarr_check() -> None:
        group = zarr.open_group(path, mode="r")
        if "temperature" not in group or group["temperature"].size < 1:
            raise ValueError("zarr did not recover the temperature array")
        array = group["temperature"]
        chunks = list(array.chunks)
        shape = list(array.shape)
        chunk_count = 1
        for extent, chunk in zip(shape, chunks):
            chunk_count *= -(-extent // chunk)
        metadata_seen.update({
            "zarr_format": int(getattr(group, "metadata", None).zarr_format)
            if hasattr(group, "metadata") and hasattr(getattr(group, "metadata"), "zarr_format")
            else 2,
            "shape": shape,
            "chunks": chunks,
            "dtype": array.dtype.str,
            "chunk_count": chunk_count,
        })

    def fsspec_check() -> None:
        if not fsspec.filesystem("file").exists(str(path / ".zmetadata")):
            raise ValueError("fsspec could not resolve consolidated Zarr metadata")

    def xarray_check() -> None:
        with xarray.open_zarr(path, chunks=None, consolidated=True) as dataset:
            if "temperature" not in dataset or dataset["temperature"].size < 1:
                raise ValueError("xarray did not recover the Zarr temperature array")

    def dask_check() -> None:
        with xarray.open_zarr(path, chunks={"time": 1, "y": 4, "x": 4}, consolidated=True) as dataset:
            values = dataset["temperature"].data
            if not isinstance(values, dask.array.Array) or float(values.mean().compute()) <= 0:
                raise ValueError("Dask did not compute a valid Zarr aggregate")

    for operation, client, lane, check in (
        ("array-read", "zarr", "zarr-python", zarr_check),  # carries the metadata oracle
        ("multidimensional-subset", "xarray", "xarray-zarr", xarray_check),
        ("store-read", "fsspec", "fsspec-zarr", fsspec_check),
        ("distributed-array-compute", "Dask", "dask-zarr", dask_check),
    ):
        if client in ("zarr", "fsspec") and (path.parent / "derived-zarr-receipt.json").exists():
            derived_metadata, derived_transfer, derived_evidence = {}, {}, {}
            def read_derived():
                reader = observe_array if client == "zarr" else observe_fsspec
                return reader(path.parent, args.source_sha, args.image_digest,
                              derived_metadata, derived_transfer, derived_evidence)
            _collect_client(observations, "zarr", operation, client, lane, args, read_derived)
            # Retain observations even if a value/axis oracle or transport fails.
            observations[-1].update(derived_evidence)
            observations[-1]["observed_metadata"] = derived_metadata
            observations[-1]["observed_transfer"] = derived_transfer
        else:
            _collect_client(
                observations, "zarr", operation, client, lane, args, check, unbound=True,
                observed_metadata=metadata_seen if client == "zarr" else None)
    return observations


def validate_native_results(path: Path, args: argparse.Namespace) -> list[dict]:
    observations: list[dict] = []

    def pmtiles_check() -> None:
        log = (path / "pmtiles-verify.log").read_text(encoding="utf-8", errors="replace")
        if "Completed verify" not in log:
            raise ValueError("go-pmtiles verification did not record successful completion")

    def tiles3d_check() -> None:
        report = json.loads((path / "3d-tiles-validator.json").read_text(encoding="utf-8"))
        error_count = _count_validator_errors(report)
        if error_count != 0:
            raise ValueError(f"3D Tiles validator reported {error_count} errors")

    _collect_client(observations, "pmtiles", "archive-verify", "go-pmtiles", "go-pmtiles-verify", args, pmtiles_check)
    _collect_client(observations, "3d-tiles", "tileset-content-validate", "3d-tiles-validator", "3d-tiles-validator", args, tiles3d_check)
    return observations


def _count_validator_errors(value) -> int:
    if isinstance(value, dict):
        own_error = int(str(value.get("severity", "")).upper() == "ERROR")
        return own_error + sum(_count_validator_errors(child) for child in value.values())
    if isinstance(value, list):
        return sum(_count_validator_errors(child) for child in value)
    return 0


def validate_stac(base_url: str, args: argparse.Namespace) -> list[dict]:
    from pystac_client import Client

    started = _now()
    collections = list(Client.open(f"{base_url.rstrip('/')}/stac").get_collections())
    if not collections:
        raise ValueError("PySTAC-Client discovered no Honua collections")
    return [_observation("stac", "collection-discovery", "PySTAC-Client", "pystac-client-live", started, args)]


def validate_javascript(path: Path, args: argparse.Namespace) -> list[dict]:
    script = Path(__file__).with_name("validate-js-artifacts.mjs")
    started = _now()
    payload = json.loads(_run("node", str(script), str(path), args.base_url).stdout)
    observations = []
    for row in payload:
        observation = _observation(
            row["surface"], row["operation"], row["canonical_client"], row["lane"],
            started, args, row["client_version"],
        )
        observation["result"] = row["result"]
        if isinstance(row.get("observed_metadata"), dict):
            observation["observed_metadata"] = row["observed_metadata"]
        for key in ("observed_transfer", "serving_source", "http_responses"):
            if key in row:
                observation[key] = row[key]
        if row["result"] == "fail":
            observation["failure_reason"] = row.get("failure_reason", "JavaScript validator failed")
        observations.append(observation)
    return observations


# Cells the lane hard-gates: the artifacts Honua itself produced from the canonical
# inputs, whose oracles this run can fully evaluate. Their budgets are assertions, so
# an unmet one has to end the run non-zero. Without this, a wrong transcode or a
# chunk-pruning regression turns the row into a `skip` and the lane still exits 0 —
# the same "green lane, no evidence" shape #4398 was filed for.
HARD_GATED_CELLS = frozenset({
    ("cog", "window-read", "Rasterio"),
    ("cog", "structure-validate", "rio-cogeo"),
    ("cog", "dataset-read", "GDAL"),
    ("zarr", "subset-transcode", "xarray"),
})

# Cells whose artifact is written offline by `scripts/conformance/cng/artifact-gen`
# from the checked-out source, not served by the running server. On a candidate
# dispatch the checkout and the candidate image can differ, and evidence produced by
# different Honua code must not be stamped as the candidate's.
OFFLINE_GENERATED_CELLS = frozenset({
    identity for identity in (
        ("3d-tiles", "browser-render", "CesiumJS"),
        ("pmtiles", "archive-read", "pmtiles"),
        ("pmtiles", "browser-archive-read", "PMTiles-browser-viewer"),
        ("pmtiles", "producer-validate", "Tippecanoe"),
        ("cog", "window-read", "Rasterio"),
        ("cog", "structure-validate", "rio-cogeo"),
        ("cog", "dataset-read", "GDAL"),
        ("zarr", "subset-transcode", "xarray"),
    )
})


def _generator_provenance_gap(producer_sha: str, candidate_sha: str) -> str:
    return (
        f"This artifact was generated from source {producer_sha} while the run is bound "
        f"to candidate source {candidate_sha}; evidence produced by different Honua code "
        "cannot be cited for the candidate."
    )


NOT_RUN_GAP = (
    "This governed cell did not execute in this run, so it produced no evidence; a "
    "cell that is absent from the roster is not a cell that passed."
)


def _append_unexecuted_cells(observations: list[dict], args: argparse.Namespace) -> list[dict]:
    """
    Gives every governed cell a row, whether or not it ran (#4398).

    A validator that threw before reaching a client, or a lane step that never
    started, used to leave the identity simply absent from the fragment. Absence is
    indistinguishable from success to anything counting passes, so each missing
    identity is emitted as an explicit non-passing row that names why.
    """
    executed = {
        (row["surface"], row["operation"], row["canonical_client"]) for row in observations
    }
    for row in observations:
        row["executed"] = True
    started = _now()
    for identity, assignment in GOVERNED_ASSIGNMENTS.items():
        if identity in executed:
            continue
        surface, operation, client = identity
        # The governed version, not the CLIENTS pin: several governed clients are
        # browser/CLI validators that carry no entry there, and a cell that never ran
        # has no detected version to report anyway.
        row = _observation(
            surface, operation, client, assignment.lane, started, args, assignment.version)
        row["executed"] = False
        row["result"] = "skip"
        row["skip_reason"] = NOT_RUN_GAP
        row["evidence_digest"] = None
        row["evidence_receipt"] = None
        row["facet_results"] = None
        row["evidence_uri"] = None
        row["client_lane"] = assignment.lane
        row["scenario_facets"] = list(assignment.facets)
        row["contract_revision"] = assignment.contract_revision
        row["auth_policy_revision"] = "anonymous-v1"
        row["budget_profile"] = assignment.budget_profile
        row["hard_gated"] = identity in HARD_GATED_CELLS
        _apply_producer_attribution(row)
        observations.append(row)
    return observations


def _load_requirements(args: argparse.Namespace) -> dict[tuple, dict] | None:
    """Admit the governed requirements context; only a nightly dispatch may supply one."""
    if args.requirements_context is None:
        return None
    if args.producer_run is None:
        raise ValueError("--requirements-context is accepted only with a nightly dispatch id")
    candidate = Candidate(
        args.source_sha, args.generator_source_sha or args.source_sha, args.image_digest,
        args.candidate_cut_at, args.fixture_revision)
    return load_requirements(args.requirements_context, candidate, GOVERNED_ASSIGNMENTS)


def _attach_receipts(observations: list[dict], args: argparse.Namespace) -> list[dict]:
    """Give every executed cell the governed context names a producer-strict v2 receipt.

    Without a context every cell keeps `evidence_receipt = None`, which certification
    consumers reject; the run identity is bound inside each receipt before it is hashed.
    """
    if args.requirements is None:
        return observations
    run = ReceiptRun(args.producer_run, args.candidate_cut_at, args.evidence_digest)
    return [_with_governed_receipt(observation, args.requirements, run) for observation in observations]


def _with_governed_receipt(observation: dict, requirements: dict, run: ReceiptRun) -> dict:
    requirement = requirements.get(
        (observation["surface"], observation["operation"], observation["canonical_client"]))
    if requirement is None or not observation.get("executed"):
        return observation
    return with_receipt(observation, requirement, run)


def _cell_name(observation: dict) -> str:
    """Names one certification cell exactly. Surfaces alone are ambiguous: the Zarr
    surface holds both third-party store reads and Honua's subset transcode."""
    return "/".join((
        observation["surface"], observation["operation"], observation["canonical_client"],
    ))


def _scope_disposition(observations: list[dict]) -> str:
    """States exactly which governed cells this run could and could not certify."""
    governed = [row for row in observations if _is_governed(row)]
    ungoverned_failures = sorted(
        _cell_name(row) for row in observations
        if not _is_governed(row) and row["result"] == "fail"
    )
    passed = sum(observation["result"] == "pass" for observation in governed)
    total = len(governed)
    third_party = sorted(
        _cell_name(observation) for observation in governed
        if not observation.get("honua_in_loop")
    )
    not_run = sum(observation.get("executed", True) is False for observation in governed)
    if passed == total and total and not ungoverned_failures:
        return f"All {total} governed CNG observations met their declared budget profile."
    detail = f"{passed} of {total} governed CNG observations met their declared budget profile."
    if not_run:
        detail += f" {not_run} governed cell(s) did not execute in this run."
    if ungoverned_failures:
        detail += " Ungoverned validator failures: " + ", ".join(ungoverned_failures) + "."
    if third_party:
        detail += (
            " The "
            + ", ".join(third_party)
            + " cells validate artifacts produced by third-party tooling, not by Honua, "
            "and cannot support a Honua cloud-native claim (honua-server#4398)."
        )
    return detail


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--artifacts", required=True, type=Path)
    parser.add_argument("--native-results", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--source-sha", required=True)
    # The source the offline artifact generator was built from. Equal to
    # --source-sha on the scheduled lane; on a candidate dispatch the checkout
    # and the candidate image can differ, and the offline cells must say so
    # rather than being stamped with the candidate's identity.
    parser.add_argument("--generator-source-sha", default=None)
    parser.add_argument("--image-digest", required=True)
    parser.add_argument("--candidate-cut-at", required=True)
    parser.add_argument("--fixture-revision", required=True)
    parser.add_argument("--evidence-uri", required=True)
    parser.add_argument("--base-url", required=True)
    # Nightly orchestrator correlation id (honua-release nightly-certification).
    # Empty means not nightly-dispatched: no producer_run is emitted at all.
    parser.add_argument("--nightly-dispatch-id", default=os.environ.get(DISPATCH_ENV, ""))
    # Bounded governed requirements context from the same nightly dispatch.
    parser.add_argument("--requirements-context", type=Path, default=None)
    args = parser.parse_args()
    # Fail closed before any cell runs: a malformed id, a non-dispatch event, or a
    # foreign repository/workflow ref must never be stamped onto evidence.
    try:
        args.producer_run = producer_run(args.nightly_dispatch_id)
        args.requirements = _load_requirements(args)
    except ValueError as error:
        parser.error(str(error))
    args.evidence_digest = _digest_evidence(args.artifacts, args.native_results)
    # The generator's receipt for Honua's own COG/Zarr reads. Loaded before any cell
    # runs so a lane that skipped the generator fails loudly rather than quietly
    # reverting to validating third-party output (#4398).
    consumer_evidence_path = args.artifacts / "honua-consumer-evidence.json"
    args.consumer_evidence = (
        json.loads(consumer_evidence_path.read_text(encoding="utf-8"))
        if consumer_evidence_path.exists()
        else None
    )

    observations: list[dict] = []
    _collect(observations, validate_native_results, args.native_results, args)
    _collect(observations, validate_geoparquet, args.artifacts / "cng.parquet", args)
    _collect(observations, validate_flatgeobuf, args.artifacts / "cng.fgb", args)
    _collect(observations, validate_pmtiles, args.artifacts / "honua.pmtiles", args)
    _collect(observations, validate_cog, args.artifacts / "honua.cog.tif", args)
    _collect(observations, validate_hdf5_netcdf, args.artifacts / "canonical.nc", args, _mark_unbound)
    _collect(observations, validate_zarr, args.artifacts / "canonical.zarr", args, _mark_unbound)
    _collect(observations, validate_honua_zarr_subset, args.artifacts / "canonical.zarr", args)
    _collect(observations, validate_stac, args.base_url, args)
    _collect(observations, validate_javascript, args.artifacts, args)
    observations = _append_unexecuted_cells(_normalize_observations(observations, args), args)
    observations = _attach_receipts(observations, args)
    governed_observations = [row for row in observations if _is_governed(row)]
    fragment = {
        "schema": "honua.protocol-certification-fragment/v1",
        "producer": "honua-server-cng",
        "generated_at": _now(),
        "candidate": {
            "source_sha": args.source_sha,
            "image_digest": args.image_digest,
            "cut_at": args.candidate_cut_at,
        },
        "operation_scope": {
            "complete": all(
                observation["result"] == "pass" for observation in observations
            ),
            "owner_issue": "https://github.com/honua-io/honua-server/issues/3377",
            "disposition": _scope_disposition(observations),
        },
        # #4398: a consumer of this fragment must be able to tell, without reading this
        # script, which cells could ever support a Honua cloud-native claim. Rows whose
        # artifact was produced by third-party tooling are counted separately here and
        # can never carry result=pass.
        "producer_attribution": {
            "honua_in_loop": sorted(
                _cell_name(observation) for observation in governed_observations
                if observation.get("honua_in_loop")
            ),
            "third_party_fixture": sorted(
                _cell_name(observation) for observation in governed_observations
                if not observation.get("honua_in_loop")
            ),
        },
        # #4398: the receipt half of "the lane records which cells executed". Reading
        # `observations` alone cannot distinguish a cell that ran and was skipped from
        # one that never ran; this states both, and counts only passes as passes.
        "cell_receipt": {
            "governed_cells": len(GOVERNED_ASSIGNMENTS),
            "executed": sum(observation.get("executed", False) for observation in governed_observations),
            "passed": sum(observation["result"] == "pass" for observation in governed_observations),
            "not_run": sorted(
                "/".join((observation["surface"], observation["operation"],
                          observation["canonical_client"]))
                for observation in governed_observations if not observation.get("executed", False)
            ),
        },
        "observations": observations,
    }
    if args.producer_run is not None:
        # Fragment-level statement of which dispatched run produced this fragment.
        # honua-evidence admits unknown top-level fragment fields; it is not a
        # substitute for the per-receipt identity the ledger authenticates.
        fragment["producer_run"] = args.producer_run
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(fragment, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    passed = sum(observation["result"] == "pass" for observation in observations)
    skipped = sum(observation["result"] == "skip" for observation in observations)
    print(f"canonical client observations: {passed} pass, {skipped} explicit gap")
    # A hard-gated cell that did not pass ends the run non-zero, whatever the reason:
    # a failed client, an unmet value oracle, an exceeded range budget, or a cell that
    # never executed. Failing only on `result == "fail"` would let a rejected transcode
    # be recorded as a `skip` while the lane stayed green.
    unmet = sorted(
        _cell_name(observation) for observation in observations
        if observation.get("hard_gated") and observation["result"] != "pass"
    )
    if unmet:
        print("hard-gated cells did not pass: " + ", ".join(unmet))
    return 1 if unmet or any(
        observation["result"] == "fail" for observation in observations) else 0


if __name__ == "__main__":
    raise SystemExit(main())
