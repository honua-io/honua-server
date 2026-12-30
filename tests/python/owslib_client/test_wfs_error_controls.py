# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Negative controls for OWSLib WFS NB-OWS-WFS-ERR-02 error-surface assertions."""
from __future__ import annotations

from unittest.mock import patch

import pytest
from owslib.util import ServiceException

from . import test_wfs

pytestmark = pytest.mark.owslib_client

VALID_EXCEPTION_XML = (
    '<ows:ExceptionReport xmlns:ows="http://www.opengis.net/ows/1.1" version="2.0.0">'
    '<ows:Exception exceptionCode="InvalidParameterValue">'
    "<ows:ExceptionText>bad request</ows:ExceptionText>"
    "</ows:Exception></ows:ExceptionReport>"
)


@pytest.fixture(scope="session", autouse=True)
def _write_cert_evidence():
    """Keep controlled observations out of the live lane envelope writer."""
    yield


class _Observations:
    def __init__(self) -> None:
        self.records: list[tuple[tuple[object, ...], dict[str, object]]] = []

    def record(self, *args: object, **kwargs: object) -> None:
        self.records.append((args, kwargs))


class _FakeWfsClient:
    def getfeature(self, **_kwargs: object) -> None:
        raise ServiceException(VALID_EXCEPTION_XML)


def _run_ext_error_surface(output_format_body: str, observed: _Observations) -> None:
    def _fake_open_url(*_args: object, **_kwargs: object) -> None:
        raise ServiceException(output_format_body)

    with patch.object(test_wfs, "openURL", side_effect=_fake_open_url):
        test_wfs.test_ext_error_surface(
            _FakeWfsClient(),
            "honua:test_layer",
            "http://controlled.invalid",
            observed,
        )


@pytest.mark.parametrize(
    "bad_body",
    [
        "plain text error",
        '<ows:ExceptionReport version="2.0.0"><ows:Exception>missing code</ows:Exception></ows:ExceptionReport>',
    ],
)
def test_rejects_output_format_exception_missing_report_or_code(bad_body: str) -> None:
    observed = _Observations()
    with pytest.raises(AssertionError):
        _run_ext_error_surface(bad_body, observed)
    assert observed.records == []


def test_passes_with_coded_exception_report_for_all_cases() -> None:
    observed = _Observations()
    _run_ext_error_surface(VALID_EXCEPTION_XML, observed)
    assert len(observed.records) == 1
    assert observed.records[0][0][:2] == ("NB-OWS-WFS-ERR-02", "pass")
    assert "unsupported-output-format=InvalidParameterValue" in str(observed.records[0][1]["notes"])
