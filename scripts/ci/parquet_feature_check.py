"""Parquet check that separates served features from a well-formed file that lacks them."""

from __future__ import annotations

from feature_response_checks import (
    SEEDED_ATTRIBUTES,
    SEEDED_FEATURE_COUNT,
    Verdict,
    read_varint,
    require,
    require_media_type,
)

PARQUET_MEDIA_TYPE = "application/vnd.apache.parquet"
PARQUET_MAGIC = b"PAR1"
FOOTER_LENGTH_BYTES = 4

# Thrift compact protocol, which encodes the footer.
BOOLEAN_TRUE, BOOLEAN_FALSE, BYTE, INT16, INT32, INT64, DOUBLE, BINARY, LIST, SET, _MAP, STRUCT = range(1, 13)
DOUBLE_BYTES = 8
LONG_LIST_SIZE = 15

FILE_ROW_COUNT, FILE_ROW_GROUPS = 3, 4
GROUP_COLUMNS, GROUP_ROW_COUNT = 1, 3
CHUNK_METADATA = 3
COLUMN_PATH, COLUMN_VALUE_COUNT, COLUMN_COMPRESSED_BYTES, COLUMN_DATA_OFFSET = 3, 5, 7, 9
COLUMN_DICTIONARY_OFFSET, COLUMN_STATISTICS = 11, 12
STATISTICS_NULL_COUNT = 3

SEEDED_COLUMNS = SEEDED_ATTRIBUTES | {"geometry"}

ThriftStruct = dict[int, object]


def check_feature_query_parquet(content_type: str, body: bytes) -> Verdict:
    """Accept only a Parquet file whose footer accounts for every seeded feature without a null."""
    try:
        require_media_type(content_type, PARQUET_MEDIA_TYPE, body)
        footer, data_end = _read_footer(body)
        row_count = footer.get(FILE_ROW_COUNT)
        require(row_count == SEEDED_FEATURE_COUNT, f"expected {SEEDED_FEATURE_COUNT} rows, got {row_count}")
        row_groups = footer.get(FILE_ROW_GROUPS, [])
        grouped = sum(group[GROUP_ROW_COUNT] for group in row_groups)
        require(grouped == row_count, f"the row groups hold {grouped} of {row_count} rows")
        for group in row_groups:
            _require_seeded_columns(group, data_end)
    except (ValueError, KeyError, TypeError, AttributeError) as exc:
        return False, f"invalid Parquet answer: {exc}"
    return True, f"ok ({row_count} rows, {len(body)} bytes)"


def _read_footer(body: bytes) -> tuple[ThriftStruct, int]:
    trailer = FOOTER_LENGTH_BYTES + len(PARQUET_MAGIC)
    framed = body.startswith(PARQUET_MAGIC) and body.endswith(PARQUET_MAGIC)
    require(framed and len(body) > len(PARQUET_MAGIC) + trailer, f"no Parquet magic ({len(body)} bytes)")
    footer_length = int.from_bytes(body[-trailer:-len(PARQUET_MAGIC)], "little")
    footer_start = len(body) - trailer - footer_length
    require(footer_start > len(PARQUET_MAGIC), f"no data before a {footer_length}-byte footer")
    footer, _ = _read_struct(body[footer_start:-trailer], 0)
    return footer, footer_start


def _require_seeded_columns(group: ThriftStruct, data_end: int) -> None:
    columns = {}
    for chunk in group[GROUP_COLUMNS]:
        metadata = chunk[CHUNK_METADATA]
        columns[metadata[COLUMN_PATH][0].decode()] = metadata
    missing = sorted(SEEDED_COLUMNS - columns.keys())
    require(not missing, f"missing columns: {missing}")
    for name in sorted(SEEDED_COLUMNS):
        column = columns[name]
        require(column[COLUMN_VALUE_COUNT] == group[GROUP_ROW_COUNT], f"column {name} does not hold one value per row")
        null_count = column[COLUMN_STATISTICS][STATISTICS_NULL_COUNT]
        require(null_count == 0, f"column {name} holds {null_count} null values")
        # The compressed size covers the dictionary page, which comes before the data pages. 0 means there is none.
        chunk_start = column.get(COLUMN_DICTIONARY_OFFSET) or column[COLUMN_DATA_OFFSET]
        chunk_end = chunk_start + column[COLUMN_COMPRESSED_BYTES]
        require(chunk_end <= data_end, f"column {name} ends after the data")


def _read_struct(data: bytes, offset: int) -> tuple[ThriftStruct, int]:
    fields: ThriftStruct = {}
    number = 0
    while True:
        header, offset = _read_byte(data, offset)
        if header == 0:
            return fields, offset
        delta, kind = header >> 4, header & 0x0F
        if delta:
            number += delta
        else:
            number, offset = _read_integer(data, offset)
        if kind in (BOOLEAN_TRUE, BOOLEAN_FALSE):
            fields[number] = kind == BOOLEAN_TRUE
        else:
            fields[number], offset = _read_value(data, offset, kind)


def _read_value(data: bytes, offset: int, kind: int) -> tuple[object, int]:
    if kind in (INT16, INT32, INT64):
        return _read_integer(data, offset)
    if kind == STRUCT:
        return _read_struct(data, offset)
    if kind in (LIST, SET):
        return _read_list(data, offset)
    if kind in (BYTE, BOOLEAN_TRUE, BOOLEAN_FALSE):
        return _read_byte(data, offset)
    require(kind in (BINARY, DOUBLE), f"unsupported footer type {kind}")
    width = DOUBLE_BYTES
    if kind == BINARY:
        width, offset = read_varint(data, offset)
    require(offset + width <= len(data), "truncated footer")
    return data[offset:offset + width], offset + width


def _read_list(data: bytes, offset: int) -> tuple[list[object], int]:
    header, offset = _read_byte(data, offset)
    size, kind = header >> 4, header & 0x0F
    if size == LONG_LIST_SIZE:
        size, offset = read_varint(data, offset)
    values = []
    for _ in range(size):
        value, offset = _read_value(data, offset, kind)
        values.append(value)
    return values, offset


def _read_integer(data: bytes, offset: int) -> tuple[int, int]:
    encoded, offset = read_varint(data, offset)
    return (encoded >> 1) ^ -(encoded & 1), offset


def _read_byte(data: bytes, offset: int) -> tuple[int, int]:
    require(offset < len(data), "truncated footer")
    return data[offset], offset + 1
