# Deeper client exclusion audit, September 20, 2026

Historical SDK-only stage: the later [QGIS ImageServer UI diagnostic](qgis-imageserver-ui-2026-09-20.md) adds two inspected GUI operations and carries current totals.

The follow-up overturns more unsupported exclusion claims and proves four more
native PyQGIS operations. This does not assert that all reopened paths work. It
restores unresolved work to the open count.

All disputed historical exclusions are preserved in `previous_exclusion`; cells
resolved by a native SDK receipt also keep a preserved `previous_review`. No GUI
was operated. Totals combine historical and fresh receipts, not one complete
image rerun. Vendor desktop client lanes are no longer part of the checklist.

## Fresh native operation passes

Client procedure stays in the evidence repos (ruling R30). These are passes
on Development/JIT source `25fa17d9cfa72340c9de4a33a743f19ff0911800`, image
`sha256:0ad6f6c9d81ead9772cf0f0a2e282321811bc5d059c53dc78570a4f6f07f7780`.
QGIS 3.44.14, GDAL 3.13.3. They are not a GUI pass.

| Lane / operation | State | Limit that remains open |
| --- | --- | --- |
| PyQGIS TileJSON descriptor | pass | Direct descriptor-as-XYZ still fails |
| PyQGIS ImageServer service-info | pass | None recorded beyond this operation |
| PyQGIS ImageServer exportImage | pass | Display colors are not elevations |
| PyQGIS elevation point-query | pass | Native ImageServer identify remains open |

Evidence: `honua-client-compat` commit `046a74c`,
`evidence/pyqgis-deep-exclusions-20260920-d`.

## Review of the remaining QGIS exclusions

| Prior category | Cells | Decision and reason |
| --- | ---: | --- |
| QGIS/PyQGIS TileJSON | 2 | Reopen; PyQGIS descriptor consumption resolves with the qualified style-source path |
| QGIS/PyQGIS elevation | 2 | Reopen; PyQGIS numeric point sampling resolves. Existing ImageServer metadata/export exclusions were already reopened and now resolve for PyQGIS |
| QGIS/PyQGIS GPServer | 12 | Reopen for citation review. No specialized path found, but processing registry absence does not justify the universal claim across six operations |
| QGIS/PyQGIS GeocodeServer | 8 | Reopen for citation review. Google/Nominatim geocoders are not Esri clients, and no Esri path was found; the old general absence claim still needs a complete scoped inventory |
| QGIS/PyQGIS GeometryServer | 8 | Reopen for citation review. Local GEOS/GDAL results do not certify remote operations or exhaust SDK paths |
| QGIS/PyQGIS VersionManagementServer | 4 | Reopen for citation review. No specialized class found; source/API review must bound the create/reconcile/post claims |
| QGIS/PyQGIS SOAP catalog | 2 | Reopen for citation review. Observed REST discovery does not exhaust native SOAP catalog paths; generic HTTP/XML is not a native protocol pass |
| QGIS/PyQGIS WFS GetPropertyValue/ListStoredQueries | 4 | Retain provisionally. Earlier URI controls/request-source audit plus selected pinned GDAL WFS source found no matching request builders |
| QGIS/PyQGIS FeatureServer attachments/relatedRecords/statistics/replica-sync | 8 | Retain provisionally. Specific prior wire observations and selected pinned native request-source evidence support these narrower provider gaps |

The last two rows account for the remaining QGIS exclusions. They remain visible
in the denominator and can be challenged with a concrete alternative native
path. A license, capability flag, generic HTTP call or a locally calculated
answer is not by itself proof of native support for a protocol operation.

The current point fixture advertises `hasAttachments=false`,
`supportsQueryAttachments=false` and an empty relationships list. Empty client
results on that fixture are **not** negative capability evidence. Attachment and
relationship investigations need a dedicated enabled fixture before execution.

## Server availability versus actual implementation gaps

The Esri detailed manifest generator contained a separate classification bug:
three VectorTileServer and two SceneServer operations were `not_implemented`
solely because a June fixture lacked per-service enablement or an Enterprise
grant. The correction retains all five as supported/partial with prerequisites.
Refreshing the source inventory adds four other supported cases. That separate
detailed manifest denominator rises from 278 to 287; it is not the client
checklist denominator and does not create nine client passes.

The development fixture already has an Enterprise grant and the relevant
experimental flags. PostGIS **and postgis_raster 3.4.3** are installed with
GTiff/PNG/JPEG support. Their absence is not the current raster blocker. The
previous raster affine-grid defects needed code repairs, now in
[PR 5038](https://github.com/honua-io/honua-server/pull/5038).

Honua serves these protocol families, but that does not establish every optional
Esri contract. The current source parity inventory explicitly records JSON-only
replica output and rejection of runtime-geodatabase format, asynchronous replica
creation and attachment inclusion; some advanced applyEdits payloads are also
rejected. QGIS ImageServer identify parses
the MapServer results shape and returns empty results for the ImageServer shape.
These conditions need their own fixes or scoped client-boundary evidence.

The authoritative [CITE snapshot](../cite-status.md) records **1138/1138 across
14 suites** on source b8ea218d, September 15, rather than the older 1137/1138
figure in repository instructions. That conformance profile is separate from
native-client coverage and does not prove every optional protocol parameter.

## Durable evidence and vendor sources

- QGIS: `honua-client-compat` commit **046a74c**, `docs/reports/pyqgis-deep-exclusion-audit-2026-09-20.md`, final run `evidence/pyqgis-deep-exclusions-20260920-d` and pinned source audit. All 240 tests, shared-snapshot verification and evidence/hash/secret checks passed.
Vendor procedure and source-inspection notes stay with those evidence commits.

The generated checklist carries the current operation-by-operation status. The
[first audit](client-exclusion-audit-2026-09-20.md) and [earlier Python report](python-lane-status-2026-09-20.md)
retain their original totals as historical stages of this investigation.

Server checklist validation: 158 tests and 43 subtests passed; generated JSON/Markdown checks and diff whitespace checks passed.
