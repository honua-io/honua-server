# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

from __future__ import annotations

import sys
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))
from _client_compat_assertion_stubs import (
    RecordingCollector,
    load_compat_module,
)

VALID_EXCEPTION_XML = (
    '<ows:ExceptionReport xmlns:ows="http://www.opengis.net/ows/1.1" version="2.0.0">'
    '<ows:Exception exceptionCode="InvalidParameterValue">'
    "<ows:ExceptionText>bad request</ows:ExceptionText>"
    "</ows:Exception></ows:ExceptionReport>"
)


class _FakeWfsClient:
    def __init__(self, exc_cls: type[Exception]) -> None:
        self._exc_cls = exc_cls

    def getfeature(self, **_kwargs: object) -> None:
        raise self._exc_cls(VALID_EXCEPTION_XML)


def _run_ext_error_surface(output_format_body: str) -> list[tuple[tuple[object, ...], dict[str, object]]]:
    with load_compat_module("owslib_client.test_wfs") as mod:
        collector = RecordingCollector()
        wfs = _FakeWfsClient(mod.ServiceException)

        def _fake_open_url(*_args: object, **_kwargs: object) -> None:
            raise mod.ServiceException(output_format_body)

        with mock.patch.object(mod, "openURL", side_effect=_fake_open_url):
            mod.test_ext_error_surface(
                wfs,
                "honua:test_layer",
                "http://honua.test",
                collector,
            )
        return collector.records


class OwsLibWfsErrorSurfaceAssertionTests(unittest.TestCase):
    def test_rejects_output_format_exception_without_exception_report(self) -> None:
        with self.assertRaises(AssertionError):
            _run_ext_error_surface("plain text error")

    def test_rejects_output_format_exception_without_exception_code(self) -> None:
        with self.assertRaises(AssertionError):
            _run_ext_error_surface(
                '<ows:ExceptionReport version="2.0.0"><ows:Exception>missing code</ows:Exception></ows:ExceptionReport>'
            )

    def test_passes_with_coded_exception_report_for_all_cases(self) -> None:
        records = _run_ext_error_surface(VALID_EXCEPTION_XML)
        self.assertEqual(len(records), 1)
        self.assertEqual(records[0][0][:2], ("NB-OWS-WFS-ERR-02", "pass"))
        self.assertIn("unsupported-output-format=InvalidParameterValue", str(records[0][1]["notes"]))


if __name__ == "__main__":
    unittest.main()
