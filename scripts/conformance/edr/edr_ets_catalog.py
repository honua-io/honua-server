"""Pinned OGC API EDR 1.0 ETS class, method, and scenario-facet catalog."""

from __future__ import annotations

import json
from pathlib import Path

PIN_FILE = Path(__file__).with_name("ets_pin.json")

SUITE_PRECONDITIONS_CLASS = "org.opengis.cite.ogcapiedr10.SuitePreconditions"
LANDING_PAGE_CLASS = "org.opengis.cite.ogcapiedr10.landingpage.LandingPage"
CONFORMANCE_CLASS = "org.opengis.cite.ogcapiedr10.conformance.Conformance"
API_DEFINITION_CLASS = "org.opengis.cite.ogcapiedr10.conformance.ApiDefinition"
COLLECTIONS_CLASS = "org.opengis.cite.ogcapiedr10.corecollections.Collections"
COLLECTIONS_RESPONSE_CLASS = (
    "org.opengis.cite.ogcapiedr10.corecollections.CollectionsResponse"
)
ABSTRACT_FEATURES_CLASS = (
    "org.opengis.cite.ogcapiedr10.collections.AbstractFeatures"
)
POSITION_CLASS = "org.opengis.cite.ogcapiedr10.collections.PositionCollections"
CUBE_CLASS = "org.opengis.cite.ogcapiedr10.collections.CubeCollections"
AREA_CLASS = "org.opengis.cite.ogcapiedr10.collections.AreaCollections"
TRAJECTORY_CLASS = "org.opengis.cite.ogcapiedr10.collections.TrajectoryCollections"
CORRIDOR_CLASS = "org.opengis.cite.ogcapiedr10.collections.CorridorCollections"
LOCATIONS_CLASS = "org.opengis.cite.ogcapiedr10.collections.LocationsCollections"
QUERY_COLLECTIONS_CLASS = "org.opengis.cite.ogcapiedr10.queries.QueryCollections"
JSON_ENCODING_CLASS = "org.opengis.cite.ogcapiedr10.encodings.json.JSONEncoding"
GEOJSON_ENCODING_CLASS = (
    "org.opengis.cite.ogcapiedr10.encodings.geojson.GeoJSONEncoding"
)
EDR_GEOJSON_ENCODING_CLASS = (
    "org.opengis.cite.ogcapiedr10.encodings.edrgeojson.EDRGeoJSONEncoding"
)

CLASS_MAPPINGS = {
    SUITE_PRECONDITIONS_CLASS: "suite-preconditions",
    LANDING_PAGE_CLASS: "landing-page",
    CONFORMANCE_CLASS: "conformance-declaration",
    API_DEFINITION_CLASS: "api-definition",
    COLLECTIONS_CLASS: "collections-metadata",
    COLLECTIONS_RESPONSE_CLASS: "collections-response",
    ABSTRACT_FEATURES_CLASS: "collections-fixture",
    POSITION_CLASS: "position-query",
    CUBE_CLASS: "cube-query",
    AREA_CLASS: "area-query",
    TRAJECTORY_CLASS: "trajectory-query",
    CORRIDOR_CLASS: "corridor-query",
    LOCATIONS_CLASS: "locations-query",
    QUERY_COLLECTIONS_CLASS: "query-execution",
    JSON_ENCODING_CLASS: "encoding-json",
    GEOJSON_ENCODING_CLASS: "encoding-geojson",
    EDR_GEOJSON_ENCODING_CLASS: "encoding-edr-geojson",
}

METHOD_SCENARIO_FACETS = {
    (LANDING_PAGE_CLASS, "edrLandingPageValidation"): ("positive", "media-schema"),
    (CONFORMANCE_CLASS, "http"): ("positive", "negative", "media-schema"),
    (CONFORMANCE_CLASS, "validateConformanceOperationAndResponse"): (
        "positive",
        "media-schema",
    ),
    (API_DEFINITION_CLASS, "openapiDocumentRetrieval"): ("positive",),
    (API_DEFINITION_CLASS, "apiDefinitionValidation"): ("positive", "media-schema"),
    (COLLECTIONS_CLASS, "validateCollectionsMetadataOperation"): ("positive",),
    (COLLECTIONS_CLASS, "validateCollectionMetadata_Links"): (
        "positive",
        "media-schema",
    ),
    (COLLECTIONS_CLASS, "validateCollectionsMetadata_Links"): (
        "positive",
        "media-schema",
    ),
    (COLLECTIONS_RESPONSE_CLASS, "validateRetrievalOfCollections"): ("positive",),
    (
        COLLECTIONS_RESPONSE_CLASS,
        "validateRetrievalOfEnvironmentalDataCollections",
    ): ("positive", "media-schema"),
    (COLLECTIONS_RESPONSE_CLASS, "collectionsCRS84"): ("positive", "crs-axis"),
    (COLLECTIONS_RESPONSE_CLASS, "collectionsParameters"): (
        "positive",
        "media-schema",
    ),
    (COLLECTIONS_RESPONSE_CLASS, "verifyCollectionsMetadata"): (
        "positive",
        "media-schema",
    ),
    (POSITION_CLASS, "positionCoordsParameterDefinition"): (
        "positive",
        "crs-axis",
        "media-schema",
    ),
    (POSITION_CLASS, "positionDateTimeParameterDefinition"): (
        "positive",
        "boundary",
        "media-schema",
    ),
    (POSITION_CLASS, "positionParameternameParameterDefinition"): (
        "positive",
        "media-schema",
    ),
    (POSITION_CLASS, "positionCrsParameterDefinition"): (
        "positive",
        "crs-axis",
        "media-schema",
    ),
    (POSITION_CLASS, "positionFParameterDefinition"): ("positive", "media-schema"),
    (POSITION_CLASS, "positionZParameterDefinition"): (
        "positive",
        "boundary",
        "media-schema",
    ),
    (CUBE_CLASS, "cubeBboxParameterDefinition"): (
        "positive",
        "crs-axis",
        "boundary",
        "media-schema",
    ),
    (CUBE_CLASS, "cubeDateTimeParameterDefinition"): (
        "positive",
        "boundary",
        "media-schema",
    ),
    (CUBE_CLASS, "cubeParameternameParameterDefinition"): (
        "positive",
        "media-schema",
    ),
    (CUBE_CLASS, "cubeCrsParameterDefinition"): (
        "positive",
        "crs-axis",
        "media-schema",
    ),
    (CUBE_CLASS, "cubeFParameterDefinition"): ("positive", "media-schema"),
    (CUBE_CLASS, "cubeZParameterDefinition"): (
        "positive",
        "boundary",
        "media-schema",
    ),
    (AREA_CLASS, "areaCoordsParameterDefinition"): ("positive", "crs-axis"),
    (AREA_CLASS, "areaDateTimeParameterDefinition"): ("positive", "boundary"),
    (AREA_CLASS, "areaParameternameParameterDefinition"): ("positive",),
    (AREA_CLASS, "areaCrsParameterDefinition"): ("positive", "crs-axis"),
    (AREA_CLASS, "areaFParameterDefinition"): ("positive", "media-schema"),
    (AREA_CLASS, "areaZParameterDefinition"): ("positive", "boundary"),
    (TRAJECTORY_CLASS, "trajectoryCoordsParameterDefinition"): ("positive", "crs-axis"),
    (TRAJECTORY_CLASS, "trajectoryDateTimeParameterDefinition"): (
        "positive",
        "boundary",
    ),
    (TRAJECTORY_CLASS, "trajectoryParameternameParameterDefinition"): ("positive",),
    (TRAJECTORY_CLASS, "trajectoryCrsParameterDefinition"): ("positive", "crs-axis"),
    (TRAJECTORY_CLASS, "trajectoryFParameterDefinition"): ("positive", "media-schema"),
    (TRAJECTORY_CLASS, "trajectoryZParameterDefinition"): ("positive", "boundary"),
    (CORRIDOR_CLASS, "corridorCoordsParameterDefinition"): ("positive", "crs-axis"),
    (CORRIDOR_CLASS, "corridorDateTimeParameterDefinition"): ("positive", "boundary"),
    (CORRIDOR_CLASS, "corridorParameternameParameterDefinition"): ("positive",),
    (CORRIDOR_CLASS, "corridorCrsParameterDefinition"): ("positive", "crs-axis"),
    (CORRIDOR_CLASS, "corridorFParameterDefinition"): ("positive", "media-schema"),
    (CORRIDOR_CLASS, "corridorZParameterDefinition"): ("positive", "boundary"),
    (CORRIDOR_CLASS, "corridorWithinParameterDefinition"): ("positive", "boundary"),
    (CORRIDOR_CLASS, "corridorWithinUnitsParameterDefinition"): ("positive",),
    (CORRIDOR_CLASS, "corridorCorridorHeightParameterDefinition"): (
        "positive",
        "boundary",
    ),
    (CORRIDOR_CLASS, "corridorCorridorWidthParameterDefinition"): (
        "positive",
        "boundary",
    ),
    (LOCATIONS_CLASS, "locationsDateTimeParameterDefinition"): ("positive", "boundary"),
    (LOCATIONS_CLASS, "locationsParameternameParameterDefinition"): ("positive",),
    (LOCATIONS_CLASS, "locationsCrsParameterDefinition"): ("positive", "crs-axis"),
    (LOCATIONS_CLASS, "locationsFParameterDefinition"): ("positive", "media-schema"),
    (QUERY_COLLECTIONS_CLASS, "validateNoQueryParameters"): ("positive", "negative"),
    (QUERY_COLLECTIONS_CLASS, "validateCoordsQueryParameters"): (
        "positive",
        "negative",
        "crs-axis",
    ),
    (QUERY_COLLECTIONS_CLASS, "validatePositionQueryUsingParameters"): (
        "positive",
        "boundary",
        "crs-axis",
    ),
    (QUERY_COLLECTIONS_CLASS, "validateAreaQueryUsingParameters"): (
        "positive",
        "boundary",
        "crs-axis",
    ),
    (QUERY_COLLECTIONS_CLASS, "validateTrajectoryQueryUsingParameters"): (
        "positive",
        "boundary",
        "crs-axis",
    ),
    (QUERY_COLLECTIONS_CLASS, "validateCorridorQueryUsingParameters"): (
        "positive",
        "boundary",
        "crs-axis",
    ),
    (JSON_ENCODING_CLASS, "validateResponseForJSON"): ("positive", "media-schema"),
    (GEOJSON_ENCODING_CLASS, "validateResponseForGeoJSON"): (
        "positive",
        "media-schema",
    ),
    (EDR_GEOJSON_ENCODING_CLASS, "validateResponseForEDRGeoJSON"): (
        "positive",
        "media-schema",
    ),
}

MANDATORY_ETS_CLASSES = frozenset(
    {
        SUITE_PRECONDITIONS_CLASS,
        LANDING_PAGE_CLASS,
        CONFORMANCE_CLASS,
        COLLECTIONS_CLASS,
        COLLECTIONS_RESPONSE_CLASS,
        POSITION_CLASS,
        CUBE_CLASS,
    }
)
MANDATORY_VERDICT_CLASSES = MANDATORY_ETS_CLASSES - {SUITE_PRECONDITIONS_CLASS}
MANDATORY_VERDICT_METHODS = frozenset(
    key for key in METHOD_SCENARIO_FACETS if key[0] in MANDATORY_VERDICT_CLASSES
)
# Honua offers position queries, so a skip here means the suite queried no collection.
EXECUTED_QUERY_METHODS = frozenset(
    {
        (QUERY_COLLECTIONS_CLASS, "validateNoQueryParameters"),
        (QUERY_COLLECTIONS_CLASS, "validateCoordsQueryParameters"),
        (QUERY_COLLECTIONS_CLASS, "validatePositionQueryUsingParameters"),
    }
)
REQUIRED_CONFIGURATION_METHODS = frozenset(
    {
        (SUITE_PRECONDITIONS_CLASS, "verifyTestSubject"),
        (CONFORMANCE_CLASS, "storeRequirementClassesInTestContext"),
    }
)


def load_pin(path: Path = PIN_FILE) -> dict:
    data = json.loads(path.read_text(encoding="utf-8"))
    if not isinstance(data, dict):
        raise ValueError(f"ETS pin must be a JSON object: {path}")
    return data


PIN = load_pin()
CAPABILITY_KEY = str(PIN["capabilityKey"])
SURFACE = str(PIN["surface"])
SUITE_NAME = str(PIN["suiteName"])
ETS_SOURCE = str(PIN["sourceRepository"])
ETS_COMMIT = str(PIN["sourceCommit"])
ETS_VERSION = str(PIN["pomVersion"])
FIXTURE_REVISION = str(PIN["fixtureRevision"])
AUTH_POLICY_REVISION = str(PIN["authPolicyRevision"])
DEFAULT_MAX_AGE_SECONDS = int(PIN["maxEvidenceAgeSeconds"])
