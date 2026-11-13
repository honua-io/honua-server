# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

import importlib
from io import BytesIO
from pathlib import Path

import pytest


@pytest.mark.parametrize("namespace", ["http://www.opengis.net/wfs/2.0", ""])
@pytest.mark.parametrize("include_fixture", [True, False])
def test_discover_wfs_typename_selects_canonical_publication(monkeypatch, namespace, include_fixture):
    monkeypatch.syspath_prepend(str(Path(__file__).resolve().parents[1]))
    lane = importlib.import_module("pyqgis.conftest")
    target = "honua:pub-test-service-feature-0"
    names = ["honua:pub-cert-relations-feature-20"]
    if include_fixture:
        names.append(target)
    entries = "".join(f"<FeatureType><Name>{name}</Name></FeatureType>" for name in names)
    capabilities = f'<WFS_Capabilities xmlns="{namespace}"><FeatureTypeList>{entries}</FeatureTypeList></WFS_Capabilities>'
    monkeypatch.setattr(lane, "urlopen", lambda *args, **kwargs: BytesIO(capabilities.encode()))

    assert lane._discover_wfs_typename("http://localhost") == (target if include_fixture else None)
