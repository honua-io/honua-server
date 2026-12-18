# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Run the real GDAL proximity CLI and declare its output nodata sentinel.

gdal_proximity.py's -nodata option controls ComputeProximity's fill value but
does not set the output band's nodata metadata. Keep the calculation in GDAL
and persist the sentinel before the executor publishes the GeoTIFF.
"""
import subprocess
import sys


DEFAULT_ALLOWED_DRIVERS = ("GTiff", "PNG", "JPEG")
ALLOWED_DRIVERS_PREFIX = "--allowed-drivers="


def _extract_allowed_drivers(args: list[str]) -> tuple[list[str], list[str]]:
    allowed = list(DEFAULT_ALLOWED_DRIVERS)
    forwarded: list[str] = []
    index = 0
    while index < len(args):
        token = args[index]
        if token.startswith(ALLOWED_DRIVERS_PREFIX):
            raw = token[len(ALLOWED_DRIVERS_PREFIX):]
            allowed = _parse_driver_list(raw)
        elif token == "--allowed-drivers":
            if index + 1 >= len(args):
                raise ValueError("--allowed-drivers requires a value")
            allowed = _parse_driver_list(args[index + 1])
            index += 1
        else:
            forwarded.append(token)
        index += 1
    return allowed, forwarded


def _parse_driver_list(raw: str) -> list[str]:
    parsed = [item.strip() for item in raw.split(",") if item.strip()]
    if not parsed:
        raise ValueError("--allowed-drivers must specify at least one GDAL driver")
    return parsed


def _apply_config_options(gdal_mod, args: list[str]) -> None:
    index = 0
    while index + 2 < len(args):
        if args[index] == "--config":
            gdal_mod.SetConfigOption(args[index + 1], args[index + 2])
            index += 3
            continue
        index += 1


def _verify_input_driver(input_path: str, allowed_drivers: list[str], forwarded: list[str]) -> None:
    from osgeo import gdal

    gdal.UseExceptions()
    _apply_config_options(gdal, forwarded)
    source = gdal.OpenEx(
        input_path,
        gdal.OF_RASTER | gdal.OF_READONLY,
        allowed_drivers=allowed_drivers,
    )
    if source is None:
        raise RuntimeError(
            f"could not open source raster '{input_path}' with allowed drivers {allowed_drivers}"
        )
    source = None


MIN_POSITIONAL_ARGS = 2


def main(args: list[str]) -> int:
    allowed_drivers, forwarded = _extract_allowed_drivers(args)
    if len(forwarded) < MIN_POSITIONAL_ARGS:
        print("error: gdal_euclidean_distance requires input and output paths", file=sys.stderr)
        return MIN_POSITIONAL_ARGS

    _verify_input_driver(forwarded[-2], allowed_drivers, forwarded)

    result = subprocess.run(["gdal_proximity.py", *forwarded], check=False)
    if result.returncode != 0:
        return result.returncode

    from osgeo import gdal

    gdal.UseExceptions()
    dataset = gdal.OpenEx(forwarded[-1], gdal.OF_RASTER | gdal.OF_UPDATE, allowed_drivers=["GTiff"])
    if dataset is None:
        raise RuntimeError(f"could not open output GeoTIFF '{forwarded[-1]}'")
    dataset.GetRasterBand(1).SetNoDataValue(float(forwarded[forwarded.index("-nodata") + 1]))
    dataset.FlushCache()
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
