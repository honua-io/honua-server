"""Body checks that separate served features from an error answered with a success status."""

from __future__ import annotations

import json
from collections.abc import Iterator
from functools import partial

Verdict = tuple[bool, str]

JSON_MEDIA_TYPE = "application/json"
GEOJSON_MEDIA_TYPE = "application/geo+json"
PBF_MEDIA_TYPE = "application/x-protobuf"
VECTOR_TILE_MEDIA_TYPE = "application/vnd.mapbox-vector-tile"

PBF_VERSION = b"1.0"
COLLECTION_VERSION, COLLECTION_QUERY_RESULT = 1, 2
QUERY_FEATURE_RESULT = 1
RESULT_OBJECT_ID_FIELD, RESULT_FIELDS, RESULT_FEATURES = 1, 13, 15
FIELD_NAME = 1
FEATURE_ATTRIBUTES, FEATURE_GEOMETRY = 1, 2
VALUE_IS_NULL = 10
GEOMETRY_COORDINATES = 3
TILE_LAYERS, LAYER_FEATURES = 3, 2
TILE_FEATURE_TAGS, TILE_FEATURE_GEOMETRY = 2, 4

# docker/cng/seed.sql: six points with every attribute set, one of them north of the Web Mercator extent.
SEEDED_FEATURE_COUNT = 6
SEEDED_TILE_FEATURE_COUNT = 5
SEEDED_ATTRIBUTES = {"name", "category", "population", "ratio", "active", "observed_at"}

VARINT, FIXED64, LENGTH_DELIMITED, FIXED32 = 0, 1, 2, 5
FIXED_WIDTHS = {FIXED64: 8, FIXED32: 4}
MAX_VARINT_BITS = 64


def check_feature_query_json(content_type: str, body: bytes) -> Verdict:
    """Accept only a GeoServices JSON feature set that holds every seeded feature intact."""
    try:
        document = parse_json_object(body)
        _require_media_type(content_type, JSON_MEDIA_TYPE)
        object_id_field = document.get("objectIdFieldName")
        _require(isinstance(object_id_field, str) and bool(object_id_field), "missing objectIdFieldName")
        _require(isinstance(document.get("fields"), list) and bool(document["fields"]), "missing fields")
        features = _require_count(document.get("features"), SEEDED_FEATURE_COUNT)
        for feature in features:
            attributes, geometry = _member_object(feature, "attributes"), _member_object(feature, "geometry")
            _require_seeded_attributes(attributes)
            _require(attributes.get(object_id_field) is not None, "a feature lacks its object id")
            _require_position([geometry.get("x"), geometry.get("y")])
    except ValueError as exc:
        return False, str(exc)
    return True, f"ok ({len(features)} features)"


def check_feature_collection(
    content_type: str, body: bytes, expected_count: int = SEEDED_FEATURE_COUNT
) -> Verdict:
    """Accept only a GeoJSON FeatureCollection that holds the expected number of seeded features intact."""
    try:
        document = parse_json_object(body)
        _require_media_type(content_type, GEOJSON_MEDIA_TYPE)
        _require(document.get("type") == "FeatureCollection", "not a FeatureCollection")
        features = _require_count(document.get("features"), expected_count)
        for feature in features:
            _require_seeded_attributes(_member_object(feature, "properties"))
            _require(feature.get("type") == "Feature", "a member is not a Feature")
            _require_position(_member_object(feature, "geometry").get("coordinates"))
    except ValueError as exc:
        return False, str(exc)
    return True, f"ok ({len(features)} features)"


check_single_feature_collection = partial(check_feature_collection, expected_count=1)


def check_entity(_content_type: str, body: bytes) -> Verdict:
    """Accept only an OData entity that holds one seeded feature intact."""
    try:
        entity = parse_json_object(body)
        _require_seeded_attributes(entity)
        _require(entity.get("ObjectId") is not None, "missing ObjectId")
        _require_position(_member_object(entity, "Geometry").get("coordinates"))
    except ValueError as exc:
        return False, str(exc)
    return True, "ok"


def check_feature_query_pbf(content_type: str, body: bytes) -> Verdict:
    """Accept only a FeatureCollectionPBuffer that holds every seeded feature intact."""
    try:
        _require_media_type(content_type, PBF_MEDIA_TYPE, body)
        collection = _decode_message(body)
        _require(collection.get(COLLECTION_VERSION) == [PBF_VERSION], "unexpected PBF version")
        query_result = _decode_message(_only_message(collection, COLLECTION_QUERY_RESULT))
        result = _decode_message(_only_message(query_result, QUERY_FEATURE_RESULT))
        _require(bool(_only_message(result, RESULT_OBJECT_ID_FIELD)), "missing objectIdFieldName")
        field_names = {
            _only_message(_decode_message(field), FIELD_NAME).decode() for field in _messages(result, RESULT_FIELDS)
        }
        _require(SEEDED_ATTRIBUTES < field_names, f"missing fields: {sorted(SEEDED_ATTRIBUTES - field_names)}")
        features = _require_count(_messages(result, RESULT_FEATURES), SEEDED_FEATURE_COUNT)
        for feature in map(_decode_message, features):
            values = [_decode_message(value) for value in _messages(feature, FEATURE_ATTRIBUTES)]
            _require(len(values) == len(field_names), "a feature does not carry one attribute per field")
            _require(all(value and VALUE_IS_NULL not in value for value in values), "a seeded attribute is null")
            geometry = _decode_message(_only_message(feature, FEATURE_GEOMETRY))
            _require(bool(_only_message(geometry, GEOMETRY_COORDINATES)), "a feature has no coordinates")
    except ValueError as exc:
        return False, str(exc)
    return True, f"ok ({len(features)} features, {len(body)} bytes)"


def check_vector_tile(content_type: str, body: bytes) -> Verdict:
    """Accept only a vector tile that holds every seeded feature inside the Web Mercator extent."""
    try:
        _require_media_type(content_type, VECTOR_TILE_MEDIA_TYPE, body)
        layer = _decode_message(_only_message(_decode_message(body), TILE_LAYERS))
        features = _require_count(_messages(layer, LAYER_FEATURES), SEEDED_TILE_FEATURE_COUNT)
        for feature in map(_decode_message, features):
            _require(bool(_only_message(feature, TILE_FEATURE_TAGS)), "a tile feature has no attributes")
            _require(bool(_only_message(feature, TILE_FEATURE_GEOMETRY)), "a tile feature has no geometry")
    except ValueError as exc:
        return False, str(exc)
    return True, f"ok ({len(features)} features)"


def parse_json_object(body: bytes) -> dict[str, object]:
    """Return the JSON object in body, or raise ValueError when it is not one or is an error."""
    try:
        document = json.loads(body)
    except ValueError as exc:
        raise ValueError(f"invalid JSON: {exc}") from exc
    if not isinstance(document, dict):
        raise ValueError(f"expected JSON object, got {type(document).__name__}")
    if "error" in document:
        raise ValueError(f"error body: {json.dumps(document['error'])[:200]}")
    return document


def _require(condition: bool, failure: str) -> None:
    if not condition:
        raise ValueError(failure)


def _require_media_type(content_type: str, expected: str, body: bytes = b"") -> None:
    actual = content_type.partition(";")[0].strip().lower()
    preview = f": {body[:200].decode('utf-8', errors='replace')}" if body else ""
    _require(actual == expected, f"expected {expected}, got {actual or 'no content type'}{preview}")


def _require_count(features: object, expected: int) -> list:
    _require(isinstance(features, list), "missing features")
    _require(len(features) == expected, f"expected {expected} features, got {len(features)}")
    return features


def _require_seeded_attributes(attributes: dict[str, object]) -> None:
    missing = sorted(name for name in SEEDED_ATTRIBUTES if attributes.get(name) is None)
    _require(not missing, f"a feature lacks seeded attributes: {missing}")


def _require_position(ordinates: object) -> None:
    is_position = isinstance(ordinates, list) and len(ordinates) >= 2
    _require(is_position and all(type(value) in (int, float) for value in ordinates), "a feature has no position")


def _member_object(owner: object, member: str) -> dict[str, object]:
    value = owner.get(member) if isinstance(owner, dict) else None
    if not isinstance(value, dict):
        raise ValueError(f"missing {member}")
    return value


def _only_message(fields: dict[int, list[int | bytes]], number: int) -> bytes:
    messages = _messages(fields, number)
    _require(len(messages) == 1, f"expected one PBF field {number}, got {len(messages)}")
    return messages[0]


def _messages(fields: dict[int, list[int | bytes]], number: int) -> list[bytes]:
    values = fields.get(number, [])
    _require(all(isinstance(value, bytes) for value in values), f"PBF field {number} is not length-delimited")
    return [value for value in values if isinstance(value, bytes)]


def _decode_message(message: bytes) -> dict[int, list[int | bytes]]:
    fields: dict[int, list[int | bytes]] = {}
    for number, value in _wire_fields(message):
        fields.setdefault(number, []).append(value)
    return fields


def _wire_fields(message: bytes) -> Iterator[tuple[int, int | bytes]]:
    offset = 0
    while offset < len(message):
        tag, offset = _read_varint(message, offset)
        number, wire_type = tag >> 3, tag & 0b111
        _require(number > 0, "invalid PBF field number")
        value: int | bytes
        if wire_type == VARINT:
            value, offset = _read_varint(message, offset)
        else:
            width = FIXED_WIDTHS.get(wire_type)
            if width is None:
                _require(wire_type == LENGTH_DELIMITED, f"unsupported PBF wire type {wire_type}")
                width, offset = _read_varint(message, offset)
            _require(offset + width <= len(message), "truncated PBF message")
            value = message[offset:offset + width]
            offset += width
        yield number, value


def _read_varint(message: bytes, offset: int) -> tuple[int, int]:
    value = 0
    for shift in range(0, MAX_VARINT_BITS, 7):
        _require(offset < len(message), "truncated PBF varint")
        byte = message[offset]
        offset += 1
        value |= (byte & 0x7F) << shift
        if byte < 0x80:
            return value, offset
    raise ValueError("PBF varint is too long")
