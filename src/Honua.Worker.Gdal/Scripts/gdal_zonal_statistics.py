#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Exact statistics from a clipped zone, with bounded memory and no sampling."""
import json
import math
import sys

import numpy as np
from osgeo import gdal


def statistics(path):
    gdal.UseExceptions()
    dataset = gdal.OpenEx(path, gdal.OF_RASTER | gdal.OF_READONLY, allowed_drivers=["GTiff"])
    if dataset is None:
        raise RuntimeError(f"could not open clipped GeoTIFF '{path}'")
    last = dataset.GetRasterBand(dataset.RasterCount)
    alpha = last if last.GetColorInterpretation() == gdal.GCI_AlphaBand else None
    return {"bands": [band_statistics(dataset, 1, alpha)]}


def _finite_or_none(value):
    return value if math.isfinite(value) else None


def _safe_block_mean(values):
    block_mean = float(values.mean())
    if math.isfinite(block_mean):
        return block_mean
    max_abs = float(np.max(np.abs(values)))
    if max_abs == 0.0:
        return 0.0
    return float(np.mean(values / max_abs)) * max_abs


def _safe_block_m2(values, block_mean):
    max_abs = float(np.max(np.abs(values)))
    if max_abs == 0.0:
        return 0.0, 0.0
    scaled_values = values / max_abs
    scaled_mean = block_mean / max_abs
    deviations = scaled_values - scaled_mean
    dev_scale = float(np.max(np.abs(deviations)))
    if dev_scale == 0.0:
        return 0.0, 0.0
    normalized = deviations / dev_scale
    return max_abs * dev_scale, float(np.square(normalized).sum())


def _merge_variance(prev, block, counts):
    m2_scale, m2_scaled, mean = prev
    block_scale, block_scaled, block_mean = block
    count, n, next_count = counts
    if count == 0:
        return block_scale, block_scaled, block_mean
    delta_half = (block_mean / 2.0) - (mean / 2.0)
    abs_delta = abs(delta_half) * 2.0
    if not math.isfinite(abs_delta):
        abs_delta = max(abs(block_mean), abs(mean))
    new_scale = max(m2_scale, block_scale, abs_delta)
    if new_scale == 0.0:
        return 0.0, 0.0, mean
    term_a = m2_scaled * ((m2_scale / new_scale) ** 2) if m2_scale > 0.0 else 0.0
    term_b = block_scaled * ((block_scale / new_scale) ** 2) if block_scale > 0.0 else 0.0
    ratio = (abs(delta_half) / new_scale) * 2.0
    term_c = (ratio * ratio) * (count * n / next_count) if ratio > 0.0 else 0.0
    step = delta_half * (n / next_count)
    next_mean = (mean + step) + step
    return new_scale, term_a + term_b + term_c, next_mean


def _read_valid_block(layers, alpha_and_nodata, window):
    band, mask = layers
    x, y, width, height = window
    alpha, nodata = alpha_and_nodata
    data = band.ReadAsArray(x, y, width, height)
    valid = (mask.ReadAsArray(x, y, width, height) != 0) & np.isfinite(data)
    if nodata is not None and not math.isnan(nodata):
        valid &= data != nodata
    if alpha is not None:
        valid &= alpha.ReadAsArray(x, y, width, height) > 0
    return data[valid].astype(np.float64)


def band_statistics(dataset, index, alpha=None):
    """Merge exact block populations in one bounded scan of a GDAL band."""
    band = dataset.GetRasterBand(index)
    mask = band.GetMaskBand()
    nodata = band.GetNoDataValue()
    count = 0
    total = 0.0
    mean = 0.0
    m2_scale = 0.0
    m2_scaled = 0.0
    minimum = math.inf
    maximum = -math.inf
    # Fixed-size windows bound managed arrays even for full-width striped TIFFs.
    for y in range(0, dataset.RasterYSize, 256):
        for x in range(0, dataset.RasterXSize, 256):
            window = (x, y, min(256, dataset.RasterXSize - x), min(256, dataset.RasterYSize - y))
            values = _read_valid_block((band, mask), (alpha, nodata), window)
            n = values.size
            if n == 0:
                continue
            block_mean = _safe_block_mean(values)
            block_scale, block_scaled = _safe_block_m2(values, block_mean)
            next_count = count + n
            m2_scale, m2_scaled, mean = _merge_variance(
                (m2_scale, m2_scaled, mean),
                (block_scale, block_scaled, block_mean),
                (count, n, next_count),
            )
            count = next_count
            total += float(values.sum())
            minimum = min(minimum, float(values.min()))
            maximum = max(maximum, float(values.max()))
    std_dev = m2_scale * math.sqrt(m2_scaled / count) if count else None
    return {
        "band": index,
        "validCount": int(count),
        "sum": _finite_or_none(total),
        "minimum": _finite_or_none(minimum) if count else None,
        "maximum": _finite_or_none(maximum) if count else None,
        "mean": _finite_or_none(mean) if count else None,
        "stdDev": _finite_or_none(std_dev) if std_dev is not None else None,
    }


if __name__ == "__main__":
    print(json.dumps(statistics(sys.argv[1]), allow_nan=False))
