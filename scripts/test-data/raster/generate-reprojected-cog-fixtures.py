#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Generate the EPSG:32633 COGs, reference tiles and line positions for reprojected COG tiles.

Reference tiles come from rio-tiler and line positions from pyproj, so neither uses any Honua code.
Usage: python generate-reprojected-cog-fixtures.py <output-directory>
       python generate-reprojected-cog-fixtures.py --scale <output-file>   (100 km image for CogReprojectionScaleTests)
Requires rasterio, rio-tiler, morecantile, pyproj and numpy (versions are recorded in manifest.json).
"""

import gzip
import itertools
import json
import sys
from pathlib import Path

import morecantile
import numpy
import pyproj
import rasterio
import rio_tiler
from rasterio.control import GroundControlPoint
from rasterio.enums import Resampling
from rasterio.io import MemoryFile
from rasterio.shutil import copy as copy_raster
from rasterio.transform import from_origin
from rio_tiler.io import Reader

SOURCE_SRID = 32633
ORIGIN_EASTING, ORIGIN_NORTHING = 500_000.0, 5_560_480.0
PIXEL_SIZE = 10.0
SIZE = 2048
LINE_SPACING = 40
MATRIX_SETS = {"WebMercatorQuad": 3857, "WorldCRS84Quad": 4326}
OUTPUT_SIZE = 256
# GDAL interpolates pixel positions within 0.125 source pixels by default; this makes them practically exact.
EXACT_TRANSFORM = {"tolerance": 0.001}
REFERENCE_LEVELS = {"WebMercatorQuad": (10, 12, 14), "WorldCRS84Quad": (13,)}


def write_cog(path, bands, nodata=None, overviews=0, pixel_size=PIXEL_SIZE):
    """Write bands (count, height, width) as a tiled DEFLATE GeoTIFF with internal overviews."""
    count, height, width = bands.shape
    profile = {
        "driver": "GTiff", "count": count, "height": height, "width": width, "dtype": bands.dtype,
        "crs": f"EPSG:{SOURCE_SRID}", "nodata": nodata,
        "transform": from_origin(ORIGIN_EASTING, ORIGIN_NORTHING, pixel_size, pixel_size),
        "photometric": "RGB" if count == 3 else "MINISBLACK",
    }
    with MemoryFile() as memory:
        with memory.open(**profile) as dataset:
            dataset.write(bands)
        with memory.open() as dataset:
            copy_raster(
                dataset, path, driver="COG", COMPRESS="DEFLATE", PREDICTOR="STANDARD", LEVEL=9, BLOCKSIZE=256,
                OVERVIEWS="AUTO" if overviews else "NONE", OVERVIEW_COUNT=overviews or None,
                OVERVIEW_RESAMPLING="AVERAGE", INTERLEAVE="PIXEL")


def gradient():
    """Values that name their own position: red follows the column, green the row, blue their sum."""
    rows, columns = numpy.mgrid[0:SIZE, 0:SIZE]
    return numpy.stack([1000 + 8 * columns, 1000 + 8 * rows, 20000 + 4 * (columns + rows)]).astype("uint16")


def lines():
    image = numpy.zeros((1, SIZE, SIZE), dtype="uint8")
    image[0, LINE_SPACING::LINE_SPACING, :] = 255
    image[0, :, LINE_SPACING::LINE_SPACING] = 255
    return image


def checkerboard():
    rows, columns = numpy.mgrid[0:512, 0:512]
    return numpy.where((rows // 4 + columns // 4) % 2 == 0, 200, 0).astype("uint8")[numpy.newaxis]


def write_unusual_files(output):
    """Layouts real files have: smaller overview tiles with a validity mask, strips, and control points only."""
    columns = numpy.mgrid[0:1024, 0:1024][1]
    profile = {
        "driver": "GTiff", "count": 1, "height": 1024, "width": 1024, "dtype": "uint16", "compress": "DEFLATE",
        "tiled": True, "blockxsize": 256, "blockysize": 256, "crs": f"EPSG:{SOURCE_SRID}",
        "transform": from_origin(ORIGIN_EASTING, ORIGIN_NORTHING, PIXEL_SIZE, PIXEL_SIZE)}
    with rasterio.Env(GDAL_TIFF_INTERNAL_MASK=True, GDAL_TIFF_OVR_BLOCKSIZE=128):
        with rasterio.open(output / "utm33_masked_small_overview_tiles_uint16.tif", "w", **profile) as dataset:
            dataset.write((1000 + columns).astype("uint16"), 1)
            dataset.write_mask((columns >= 512).astype("uint8") * 255)
            dataset.build_overviews([2, 4], Resampling.average)

    flat = numpy.full((1, 512, 512), 128, dtype="uint8")
    small = profile | {"height": 512, "width": 512, "dtype": "uint8"}
    striped = {key: value for key, value in small.items() if key not in ("tiled", "blockxsize", "blockysize")}
    with rasterio.open(output / "utm33_striped_uint8.tif", "w", **striped) as dataset:
        dataset.write(flat)
    del small["transform"]
    corners = [(0, 0), (0, 512), (512, 0), (512, 512)]
    points = [GroundControlPoint(row, col, ORIGIN_EASTING + col * PIXEL_SIZE, ORIGIN_NORTHING - row * PIXEL_SIZE)
              for row, col in corners]
    with rasterio.open(output / "utm33_control_points_only_uint8.tif", "w", **small, gcps=points) as dataset:
        dataset.write(flat)


def central_tile(matrix_set, level):
    center = ORIGIN_EASTING + SIZE * PIXEL_SIZE / 2, ORIGIN_NORTHING - SIZE * PIXEL_SIZE / 2
    longitude, latitude = pyproj.Transformer.from_crs(SOURCE_SRID, 4326, always_xy=True).transform(*center)
    return morecantile.tms.get(matrix_set).tile(longitude, latitude, level)


def write_reference_tiles(source, output):
    references = []
    for matrix_set, levels in REFERENCE_LEVELS.items():
        with Reader(str(source), tms=morecantile.tms.get(matrix_set)) as image:
            for level, resampling in itertools.product(levels, ("nearest", "bilinear")):
                tile = central_tile(matrix_set, level)
                result = image.tile(
                    tile.x, tile.y, level, tilesize=OUTPUT_SIZE,
                    resampling_method=resampling, reproject_method=resampling,
                    vrt_options=EXACT_TRANSFORM)
                name = f"utm33_rgb_uint16.{matrix_set}.{level}.{resampling}.bin.gz"
                samples = numpy.moveaxis(result.array.data, 0, -1).astype("<u2").tobytes()
                write_gzip(output / name, samples + result.mask.astype("uint8").tobytes())
                references.append({
                    "file": name, "tileMatrixSet": matrix_set, "level": level,
                    "row": tile.y, "col": tile.x, "resampling": resampling})
    return references


def write_gzip(path, payload):
    with open(path, "wb") as target, gzip.GzipFile(filename="", mode="wb", fileobj=target, mtime=0) as archive:
        archive.write(payload)


def expected_line_positions():
    """Output pixel positions of points on the 1-pixel lines, away from the line crossings."""
    positions = []
    for matrix_set, srid in MATRIX_SETS.items():
        level = 14 if matrix_set == "WebMercatorQuad" else 13
        tile = central_tile(matrix_set, level)
        bounds = morecantile.tms.get(matrix_set).xy_bounds(tile)
        project = pyproj.Transformer.from_crs(SOURCE_SRID, srid, always_xy=True)
        points = []
        for index in range(LINE_SPACING, SIZE, LINE_SPACING):
            for along in range(LINE_SPACING // 4, SIZE, LINE_SPACING // 2):
                for orientation in ("vertical", "horizontal"):
                    column, row = (index, along) if orientation == "vertical" else (along, index)
                    x, y = project.transform(
                        ORIGIN_EASTING + (column + 0.5) * PIXEL_SIZE,
                        ORIGIN_NORTHING - (row + 0.5) * PIXEL_SIZE)
                    pixel_x = (x - bounds.left) / (bounds.right - bounds.left) * OUTPUT_SIZE
                    pixel_y = (bounds.top - y) / (bounds.top - bounds.bottom) * OUTPUT_SIZE
                    if all(8 < value < OUTPUT_SIZE - 8 for value in (pixel_x, pixel_y)):
                        points.append({"line": orientation, "x": round(pixel_x, 4), "y": round(pixel_y, 4)})
        positions.append({
            "tileMatrixSet": matrix_set, "level": level, "row": tile.y, "col": tile.x, "points": points})
    return positions


def write_scale_image(path):
    """A noisy 10240 x 10240 image, so its tiles compress about as well as real imagery."""
    size = 10_240
    rows, columns = numpy.mgrid[0:size, 0:size]
    noise = numpy.random.default_rng(6910)
    bands = [2000 + 1500 * numpy.sin(rows / (90 + 20 * band)) * numpy.cos(columns / 110)
             + noise.normal(0, 40, (size, size)) for band in range(3)]
    write_cog(path, numpy.stack(bands).clip(1, 65535).astype("uint16"), nodata=0, overviews=6)


def main():
    if sys.argv[1] == "--scale":
        write_scale_image(sys.argv[2])
        return
    output = Path(sys.argv[1])
    output.mkdir(parents=True, exist_ok=True)
    rgb = output / "utm33_rgb_uint16.tif"
    write_cog(rgb, gradient(), nodata=0, overviews=4)
    write_cog(output / "utm33_lines_uint8.tif", lines(), overviews=0)
    write_cog(output / "utm33_checkerboard_nodata_uint8.tif", checkerboard(), nodata=0)
    write_cog(output / "utm33_no_overviews_uint8.tif", numpy.full((1, SIZE, SIZE), 128, dtype="uint8"))
    write_unusual_files(output)
    manifest = {
        "generator": "scripts/test-data/raster/generate-reprojected-cog-fixtures.py",
        "versions": {
            "rio-tiler": rio_tiler.__version__, "rasterio": rasterio.__version__,
            "gdal": rasterio.__gdal_version__, "pyproj": pyproj.__version__, "proj": pyproj.proj_version_str},
        "sampleLayout": "gzip of height x width x 3 little-endian uint16, then height x width mask bytes",
        "referenceTiles": write_reference_tiles(rgb, output),
        "linePositions": expected_line_positions(),
    }
    (output / "manifest.json").write_text(json.dumps(manifest, indent=1) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
