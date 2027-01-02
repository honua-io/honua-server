"""Per-client metadata extractors for COG canonical artifact validation."""
from __future__ import annotations

from pathlib import Path
from typing import Any

AUTHORITY_CODE_PARTS = 2
DIMENSIONS_LEN = 2
GEOTRANSFORM_LEN = 6
SAMPLE_COORDS = ((0, 0), (0, 255), (255, 0), (255, 255), (3, 7))


def normalize_crs(raw: Any) -> str | None:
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


def _parse_wkt_authority(body: str) -> str | None:
    parts = [part.strip().strip('"') for part in body.split(",")]
    if len(parts) >= AUTHORITY_CODE_PARTS and parts[0].upper() == "EPSG" and parts[1].isdigit():
        return f"EPSG:{int(parts[1])}"
    return None


def _match_wkt_root_id(wkt: str, bracket_index: int) -> str | None:
    start = bracket_index
    while start > 0 and (wkt[start - 1].isalpha() or wkt[start - 1] == "_"):
        start -= 1
    if wkt[start:bracket_index].upper() not in ("ID", "AUTHORITY"):
        return None
    close = wkt.find("]", bracket_index + 1)
    if close <= bracket_index + 1:
        return None
    return _parse_wkt_authority(wkt[bracket_index + 1:close])


def wkt_root_crs(wkt: str) -> str | None:
    depth, in_quotes, found = 0, False, None
    for index, char in enumerate(wkt):
        if char == '"':
            in_quotes = not in_quotes
        elif not in_quotes and char == "[":
            found = (_match_wkt_root_id(wkt, index) if depth == 1 else None) or found
            depth += 1
        elif not in_quotes and char == "]":
            depth = max(0, depth - 1)
    return found


def _gdal_cog_crs(info: dict) -> str | None:
    coordinate_system = info.get("coordinateSystem")
    wkt = coordinate_system.get("wkt") if isinstance(coordinate_system, dict) else None
    if isinstance(coordinate_system, dict) and coordinate_system.get("projjson"):
        return normalize_crs(coordinate_system["projjson"])
    if isinstance(wkt, str) and wkt.strip():
        root_crs = wkt_root_crs(wkt)
        if root_crs:
            return root_crs
    stac = info.get("stac")
    epsg = stac.get("proj:epsg") if isinstance(stac, dict) else None
    if isinstance(epsg, int) and not isinstance(epsg, bool):
        return f"EPSG:{epsg}"
    return wkt.strip() if isinstance(wkt, str) and wkt.strip() else None


def _gdal_cog_bounds(info: dict, dimensions: list[int] | None) -> list[float] | None:
    """Uses the geotransform, because gdalinfo rounds cornerCoordinates to three decimals."""
    transform = info.get("geoTransform")
    if dimensions is None or not isinstance(transform, list) or len(transform) != GEOTRANSFORM_LEN:
        return None
    left, column_x, row_x, top, column_y, row_y = map(float, transform)
    width, height = dimensions
    corners = [(column, row) for column in (0, width) for row in (0, height)]
    xs = [left + column * column_x + row * row_x for column, row in corners]
    ys = [top + column * column_y + row * row_y for column, row in corners]
    return [min(xs), min(ys), max(xs), max(ys)]


def gdal_cog_metadata(info: Any) -> dict[str, Any]:
    if not isinstance(info, dict):
        raise ValueError("GDAL gdalinfo -json did not return a JSON object")
    if info.get("driverShortName") != "GTiff":
        raise ValueError(f"GDAL reported driver {info.get('driverShortName')!r}, expected 'GTiff'")
    bands = info.get("bands")
    if not isinstance(bands, list) or not bands or not isinstance(bands[0], dict):
        raise ValueError("GDAL reported no COG raster bands")
    size = info.get("size")
    dimensions = (
        [int(size[0]), int(size[1])]
        if isinstance(size, list) and len(size) == DIMENSIONS_LEN
        else None
    )
    nodata = bands[0].get("noDataValue")
    if isinstance(nodata, (int, float)) and not isinstance(nodata, bool):
        nodata = float(nodata)
    overviews = bands[0].get("overviews")
    observed: dict[str, Any] = {
        "crs": _gdal_cog_crs(info),
        "dimensions": dimensions,
        "band_count": len(bands),
        "nodata": nodata,
        "overview_count": len(overviews) if isinstance(overviews, list) else 0,
        "bounds": _gdal_cog_bounds(info, dimensions),
    }
    return {key: value for key, value in observed.items() if value is not None}


def field_value(obj: Any, name: str) -> Any:
    return obj.get(name) if isinstance(obj, dict) else getattr(obj, name, None)


def rio_cogeo_metadata(info: Any) -> dict[str, Any]:
    profile, geo, ifd = field_value(info, "Profile"), field_value(info, "GEO"), field_value(info, "IFD")
    width, height = field_value(profile, "Width"), field_value(profile, "Height")
    nodata = field_value(profile, "Nodata")
    if nodata is None:
        nodata = field_value(profile, "NoData")
    raw_crs = field_value(geo, "CRS")
    crs = (wkt_root_crs(raw_crs) or raw_crs) if isinstance(raw_crs, str) else normalize_crs(raw_crs)
    raw_bounds = field_value(geo, "BoundingBox")
    observed: dict[str, Any] = {
        "crs": crs,
        "dimensions": [int(width), int(height)] if width is not None and height is not None else None,
        "band_count": field_value(profile, "Bands"),
        "nodata": float(nodata) if isinstance(nodata, (int, float)) and not isinstance(nodata, bool) else nodata,
        "overview_count": max(len(ifd) - 1, 0) if isinstance(ifd, (list, tuple)) else None,
        "bounds": [float(v) for v in raw_bounds] if isinstance(raw_bounds, (list, tuple)) else None,
    }
    return {key: value for key, value in observed.items() if value is not None}


def rasterio_cog_metadata(path: Path, expected: Any) -> dict[str, Any]:
    import numpy
    import rasterio

    with rasterio.open(path) as dataset:
        if dataset.driver != "GTiff" or dataset.crs is None or dataset.count < 1:
            raise ValueError("Rasterio did not recover a georeferenced COG")
        pixels = dataset.read(1)
        bounds = dataset.bounds
        observed: dict[str, Any] = {
            "crs": normalize_crs(dataset.crs),
            "dimensions": [dataset.width, dataset.height],
            "band_count": dataset.count,
            "nodata": dataset.nodata,
            "overview_count": len(dataset.overviews(1)),
            "bounds": [bounds.left, bounds.bottom, bounds.right, bounds.top],
        }
    if pixels.shape != expected.shape:
        raise ValueError(f"Honua transcoded a {pixels.shape} tile, expected {expected.shape}")
    observed["pixel_mismatches"] = int(numpy.count_nonzero(pixels != expected))
    observed["samples"] = {
        f"{row},{col}": float(pixels[row, col])
        for row, col in SAMPLE_COORDS
    }
    return observed
