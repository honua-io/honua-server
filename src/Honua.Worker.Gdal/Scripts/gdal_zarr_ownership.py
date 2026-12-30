#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Check or write the ownership marker for a derived Zarr store over GDAL VSI."""
import json
import sys

from osgeo import gdal

MARKER_NAME = ".honua-derived-zarr.json"
OWNER_ID = "honua-multidim-derived-zarr"
MARKER_VERSION = 1
MAX_MARKER_BYTES = 16384
MIN_ARGS = 4
MAX_ARGS = 5
ZARR_PROBE_FILES = (".zgroup", "zarr.json", ".zmetadata")


def error_reset():
    reset = getattr(gdal, "ErrorReset", None)
    if reset is not None:
        reset()


def has_gdal_failure():
    get_type = getattr(gdal, "GetLastErrorType", None)
    ce_failure = getattr(gdal, "CE_Failure", 3)
    return get_type is not None and get_type() >= ce_failure


def stat_vsi(path, flags):
    error_reset()
    info = gdal.VSIStatL(path, flags)
    if has_gdal_failure():
        sys.exit(1)
    return info


def read_vsi_bytes(path, max_bytes):
    error_reset()
    handle = gdal.VSIFOpenL(path, "rb")
    if handle is None or has_gdal_failure():
        sys.exit(1)
    try:
        raw = gdal.VSIFReadL(1, max_bytes, handle)
    finally:
        gdal.VSIFCloseL(handle)
    if raw is None or has_gdal_failure():
        sys.exit(1)
    return bytes(raw)


def marker_matches(raw_bytes, source_key, registration_id):
    try:
        doc = json.loads(raw_bytes.decode("utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError):
        return False
    if not isinstance(doc, dict):
        return False
    if doc.get("owner") != OWNER_ID or doc.get("version") != MARKER_VERSION:
        return False
    if doc.get("sourceObjectKey") != source_key:
        return False
    marker_reg = doc.get("registrationId")
    if registration_id:
        return marker_reg == registration_id
    return marker_reg is None or marker_reg == ""


def emit_status(status):
    print(json.dumps({"status": status}, separators=(",", ":")))


def check_ownership(root, source_key, registration_id):
    marker_path = f"{root}/{MARKER_NAME}"
    marker_stat = stat_vsi(marker_path, gdal.VSI_STAT_EXISTS_FLAG | gdal.VSI_STAT_SIZE_FLAG)
    if marker_stat is not None:
        if marker_stat.size < 0 or marker_stat.size > MAX_MARKER_BYTES:
            emit_status("unowned")
            return
        raw = read_vsi_bytes(marker_path, MAX_MARKER_BYTES + 1)
        status = "owned" if len(raw) <= MAX_MARKER_BYTES and marker_matches(raw, source_key, registration_id) else "unowned"
        emit_status(status)
        return

    if stat_vsi(root, gdal.VSI_STAT_EXISTS_FLAG) is not None:
        emit_status("unowned")
        return

    error_reset()
    entries = gdal.ReadDirEx(root, 1)
    if has_gdal_failure():
        sys.exit(1)
    if entries:
        if any(entry not in (".", "..") for entry in entries):
            emit_status("unowned")
            return

    for probe in ZARR_PROBE_FILES:
        if stat_vsi(f"{root}/{probe}", gdal.VSI_STAT_EXISTS_FLAG) is not None:
            emit_status("unowned")
            return

    emit_status("absent")


def write_marker(root, source_key, registration_id):
    marker_path = f"{root}/{MARKER_NAME}"
    payload = {
        "owner": OWNER_ID,
        "version": MARKER_VERSION,
        "registrationId": registration_id if registration_id else None,
        "sourceObjectKey": source_key,
    }
    data = json.dumps(payload, separators=(",", ":")).encode("utf-8")
    error_reset()
    handle = gdal.VSIFOpenL(marker_path, "wb")
    if handle is None or has_gdal_failure():
        sys.exit(1)
    try:
        written = gdal.VSIFWriteL(data, 1, len(data), handle)
    finally:
        close_rc = gdal.VSIFCloseL(handle)
    if written != len(data) or close_rc != 0 or has_gdal_failure():
        sys.exit(1)
    emit_status("written")


def main():
    gdal.UseExceptions()
    if len(sys.argv) not in (MIN_ARGS, MAX_ARGS):
        sys.exit(2)
    action = sys.argv[1]
    vsi_root = sys.argv[2]
    source_key = sys.argv[3]
    registration_id = sys.argv[4] if len(sys.argv) == MAX_ARGS else ""
    if action not in ("check", "write") or not vsi_root or vsi_root.startswith("-") or not source_key:
        sys.exit(2)
    root = vsi_root.rstrip("/")
    if not root:
        sys.exit(2)
    if action == "check":
        check_ownership(root, source_key, registration_id)
    else:
        write_marker(root, source_key, registration_id)


if __name__ == "__main__":
    main()
