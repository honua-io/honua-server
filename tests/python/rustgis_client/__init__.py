# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

"""RustGIS independent desktop client lane.

RustGIS is an independent GeoServices REST (GSR) and OGC desktop client. Its Python
package runs the same engine headless through ``rustgis.Session``, so this lane drives
the client's own service discovery, feature reading, filtering, identify and map
rendering against a live Honua and records one evidence envelope per protocol:
``{run_id}-desktop-rustgis-{protocol}.cert.json``.
"""
