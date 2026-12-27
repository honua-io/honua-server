#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Generate 4-band render fixture and TiTiler reference PNG goldens.

Generates a deterministic 4-band uint16 Web Mercator COG aligned to WebMercatorQuad tile
(z=12, x=2048, y=2048) and renders three reference PNGs directly through titiler.core's
TilerFactory HTTP endpoint:
  - render_ndvi_rdylgn.png : expression=(b4-b3)/(b4+b3)&rescale=-1,1&colormap_name=rdylgn
  - render_viridis.png     : bidx=1&rescale=0,10000&colormap_name=viridis
  - render_terrain.png     : bidx=2&rescale=0,10000&colormap_name=terrain

Usage:
  uv run --with titiler.core==2.5.0 --with rio-tiler==9.6.1 --with rasterio==1.5.2 \
         --with numpy==2.5.5 --with pillow==13.0.0 --with httpx \
         python3 scripts/raster/generate-titiler-goldens.py tests/fixtures/raster/titiler-golden
"""

import sys
from pathlib import Path

import numpy
import PIL
import rasterio
import rio_tiler
import titiler.core
from fastapi import FastAPI
from rasterio.io import MemoryFile
from rasterio.shutil import copy as copy_raster
from rasterio.transform import from_origin
from starlette.testclient import TestClient
from titiler.core.factory import TilerFactory

WORLD_EXTENT = 20_037_508.342789244
TILE_Z = 12
TILE_X = 2048
TILE_Y = 2048
TILE_SIZE = 256
NODATA = 65535
HTTP_OK = 200

GOLDENS = (
    (
        "render_ndvi_rdylgn.png",
        {
            "expression": "(b4-b3)/(b4+b3)",
            "rescale": "-1,1",
            "colormap_name": "rdylgn",
        },
    ),
    (
        "render_viridis.png",
        {
            "bidx": "1",
            "rescale": "0,10000",
            "colormap_name": "viridis",
        },
    ),
    (
        "render_terrain.png",
        {
            "bidx": "2",
            "rescale": "0,10000",
            "colormap_name": "terrain",
        },
    ),
)


def build_four_band_samples() -> numpy.ndarray:
    """Create deterministic 4-band uint16 samples covering gradients and source nodata."""
    rows, cols = numpy.mgrid[0:TILE_SIZE, 0:TILE_SIZE]
    b1 = (100 + (cols * 38) + (rows * 1)).astype("uint16")
    b2 = (100 + (rows * 38) + (cols * 1)).astype("uint16")
    b3 = (500 + (cols * 35)).astype("uint16")
    b4 = (500 + (rows * 35)).astype("uint16")

    # Region (rows 0..15, cols 0..15): source nodata across all 4 bands.
    b1[0:16, 0:16] = NODATA
    b2[0:16, 0:16] = NODATA
    b3[0:16, 0:16] = NODATA
    b4[0:16, 0:16] = NODATA

    return numpy.stack([b1, b2, b3, b4])


def write_webmercator_cog(path: Path, bands: numpy.ndarray) -> None:
    """Write a single-tile 4-band DEFLATE uint16 COG aligned to WebMercatorQuad 12/2048/2048."""
    tile_span = (2.0 * WORLD_EXTENT) / (1 << TILE_Z)
    origin_x = -WORLD_EXTENT + (TILE_X * tile_span)
    origin_y = WORLD_EXTENT - (TILE_Y * tile_span)
    pixel_size = tile_span / TILE_SIZE

    profile = {
        "driver": "GTiff",
        "count": bands.shape[0],
        "height": TILE_SIZE,
        "width": TILE_SIZE,
        "dtype": bands.dtype,
        "crs": "EPSG:3857",
        "nodata": NODATA,
        "transform": from_origin(origin_x, origin_y, pixel_size, pixel_size),
        "photometric": "MINISBLACK",
    }
    with MemoryFile() as memory:
        with memory.open(**profile) as dataset:
            dataset.write(bands)
        with memory.open() as dataset:
            copy_raster(
                dataset,
                str(path),
                driver="COG",
                COMPRESS="DEFLATE",
                PREDICTOR="STANDARD",
                LEVEL=9,
                BLOCKSIZE=TILE_SIZE,
                OVERVIEWS="NONE",
                INTERLEAVE="PIXEL",
            )


def render_goldens(output_dir: Path, cog_path: Path) -> None:
    app = FastAPI()
    cog = TilerFactory()
    app.include_router(cog.router)
    client = TestClient(app)

    route = f"/tiles/WebMercatorQuad/{TILE_Z}/{TILE_X}/{TILE_Y}.png"
    for filename, query in GOLDENS:
        params = {"url": str(cog_path), **query}
        response = client.get(route, params=params)
        if response.status_code != HTTP_OK:
            raise RuntimeError(f"TiTiler failed for {filename}: {response.status_code} {response.text}")
        (output_dir / filename).write_bytes(response.content)
        print(f"wrote {filename} ({len(response.content)} bytes)")


def write_versions(output_dir: Path) -> None:
    lines = [
        "# Generator: scripts/raster/generate-titiler-goldens.py",
        f"titiler.core=={titiler.core.__version__}",
        f"rio-tiler=={rio_tiler.__version__}",
        f"rasterio=={rasterio.__version__}",
        f"gdal=={rasterio.__gdal_version__}",
        f"numpy=={numpy.__version__}",
        f"pillow=={PIL.__version__}",
        "",
    ]
    (output_dir / "VERSIONS.txt").write_text("\n".join(lines), encoding="utf-8")


def main() -> None:
    output_dir = Path(sys.argv[1]) if len(sys.argv) > 1 else Path("tests/fixtures/raster/titiler-golden")
    output_dir.mkdir(parents=True, exist_ok=True)
    cog_path = output_dir / "render_4band_uint16.tif"
    write_webmercator_cog(cog_path, build_four_band_samples())
    render_goldens(output_dir, cog_path)
    write_versions(output_dir)
    print(f"generated COG ({cog_path.stat().st_size} bytes) + {len(GOLDENS)} goldens in {output_dir}")


if __name__ == "__main__":
    main()
