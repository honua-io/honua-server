# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

from types import SimpleNamespace

import pytest

from .cert_test_helpers import RecordingCollector, load_python_test_module


class _FakeSearchClient:
    def __init__(self, get_ids: list[str], post_ids: list[str]) -> None:
        self._by_method = {"GET": get_ids, "POST": post_ids}

    def conforms_to(self, _conformance_class: object) -> bool:
        return True

    def search(self, *, collections: list[str], limit: int, method: str) -> SimpleNamespace:
        ids = self._by_method[method]
        return SimpleNamespace(items=lambda: [SimpleNamespace(id=item_id) for item_id in ids])


def _landing_page(mod) -> dict[str, object]:
    return {
        "conformsTo": [f"https://api.stacspec.org/v1.0.0/{mod.cert_lane.CONFORMANCE_ITEM_SEARCH}"],
        "links": [
            {"rel": "search", "href": "https://example.test/stac/search", "method": "GET"},
            {"rel": "search", "href": "https://example.test/stac/search", "method": "POST"},
        ],
    }


@pytest.mark.parametrize(
    "get_ids,post_ids",
    [
        (["1"], ["1", "2"]),
        (["1", "2"], ["1", "3"]),
        (["1", "1", "2"], ["1", "2", "2"]),
    ],
)
def test_nb_conf_04_fails_on_get_post_mismatch(
    monkeypatch: pytest.MonkeyPatch,
    get_ids: list[str],
    post_ids: list[str],
) -> None:
    mod = load_python_test_module(monkeypatch, "stac_client.test_cert_common_core")
    monkeypatch.setattr(mod.cert_lane, "declares_stac_api_class", lambda landing, cls: True)
    collector = RecordingCollector()

    with pytest.raises(AssertionError, match="GET/POST search divergence"):
        mod.test_nb_conf_04_item_search(
            _FakeSearchClient(get_ids, post_ids),
            _landing_page(mod),
            collector,
        )

    assert collector.records == []


def test_nb_conf_04_passes_when_get_and_post_match_regardless_of_order(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    mod = load_python_test_module(monkeypatch, "stac_client.test_cert_common_core")
    monkeypatch.setattr(mod.cert_lane, "declares_stac_api_class", lambda landing, cls: True)
    collector = RecordingCollector()

    mod.test_nb_conf_04_item_search(
        _FakeSearchClient(["2", "1"], ["1", "2"]),
        _landing_page(mod),
        collector,
    )

    assert len(collector.records) == 1
    assert collector.records[0]["cert_id"] == "NB-STAC-CONF-04"
    assert collector.records[0]["status"] == "pass"
    assert collector.records[0]["measured_count"] == 2
