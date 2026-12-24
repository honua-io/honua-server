# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""
CQL2-Text coverage for FeatureServer where parameter.
"""

import pytest
import httpx

from shared.cql2_cases import CQL2_TEXT_CASES
from shared.geoservices import assert_geoservices_feature_set

ALL_SEEDED_NAMES = {
    "alpha",
    "beta",
    "gamma",
    "delta",
    "epsilon",
    "zeta",
    "eta",
    "theta",
    "iota",
    "lambda",
}

EXPECTED_MATCHED_NAMES: dict[str, set[str]] = {
    "equals_string": {"alpha"},
    "not_equals_string": ALL_SEEDED_NAMES - {"alpha"},
    "like_casei": {"alpha"},
    "not_like": ALL_SEEDED_NAMES,
    "in_list": ALL_SEEDED_NAMES,
    "not_in_list": ALL_SEEDED_NAMES,
    "between": {"alpha", "beta", "gamma", "delta", "epsilon"},
    "not_between": {"zeta", "eta", "theta", "iota", "lambda"},
    "is_null": {"alpha", "delta", "eta", "lambda"},
    "is_not_null": {"beta", "gamma", "epsilon", "zeta", "theta", "iota"},
    "logical_and": {"gamma", "epsilon", "eta", "iota"},
    "logical_or": {"alpha", "gamma", "epsilon", "eta", "iota"},
    "arithmetic": ALL_SEEDED_NAMES,
    "function_upper": {"alpha"},
    "function_concat": {"alpha"},
    "function_mod": {"beta", "delta", "zeta", "theta", "lambda"},
}

FEATURESERVER_CQL2_TEXT_CASES = [
    (name, expression)
    for name, expression in CQL2_TEXT_CASES
    if not name.startswith(("spatial_", "temporal_", "array_"))
]

assert {name for name, _ in FEATURESERVER_CQL2_TEXT_CASES} == set(EXPECTED_MATCHED_NAMES)


class TestFeatureServerCql2Where:
    """CQL2-Text filter coverage for FeatureServer queries."""

    @pytest.mark.integration
    @pytest.mark.featureserver
    @pytest.mark.parametrize("name, expression", FEATURESERVER_CQL2_TEXT_CASES)
    def test_query_where_cql2_text(
        self,
        http_client: httpx.Client,
        test_service_id: str,
        test_layer_id: int,
        name: str,
        expression: str,
    ):
        response = http_client.get(
            f"/rest/services/{test_service_id}/FeatureServer/{test_layer_id}/query",
            params={"where": expression, "f": "json"},
        )
        data = assert_geoservices_feature_set(response)
        expected = EXPECTED_MATCHED_NAMES[name]
        features = data["features"]
        actual = [feature["attributes"]["name"] for feature in features]
        assert len(actual) == len(expected) and set(actual) == expected, (name, expression, actual)
