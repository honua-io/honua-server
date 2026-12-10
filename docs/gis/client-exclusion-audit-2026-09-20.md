# Client exclusion audit — September 20, 2026

Historical stage: see the [deeper exclusion follow-up](client-exclusion-followup-2026-09-20.md) for current totals and additional native paths.

Follow-up: the [Python lane report](python-lane-status-2026-09-20.md) resolves three
of these audited exclusions with native SDK receipts. The counts and observations
below describe the initial audit; the generated checklist carries current totals.

The checklist previously closed QGIS and PyQGIS cells as exclusions on reasons
that establish only an incomplete probe or an unsuitable fixture, not the absence
of a client capability. The projection reopens those cells as `blocked` for
exclusion-evidence review. This does not assert that they are supported. It means
the recorded reason cannot yet justify removing them from open work. Every
reopened cell retains its original state and citation in `previous_exclusion`;
historical runs and receipts are unchanged.

Vendor desktop client lanes are no longer part of the checklist, which now
covers 94 operations in two lanes (188 cells).

| Reopened claim | Cells | Why the exclusion is insufficient |
|---|---:|---|
| Unnamed missing QGIS provider | 30 | The citation supplies neither the provider name nor a receipt. Shared GDAL/OGR drivers must be considered; the installed GDAL exposes OGCAPI. |
| QGIS WCS 2.0.1 excluded using the dedicated WCS provider | 6 | The stock GDAL provider successfully loads WCS 2.0.1 and reads a pixel; the dedicated provider does not define the entire client surface. |

## Evidence identifiers

The checks behind this audit are not restated here (ruling R30). They were
setup and SDK diagnostics, not native UI receipts and not new certification
passes.

- QGIS evidence: `honua-client-compat/evidence/exclusion-audit-qgis-20260920-a/observations.json`
  from `honua-client-compat/scripts/probe-qgis-excluded-raster-paths.py`.
  Server image `sha256:f2e3ee8d7c3975efec1fe84fc9778a119dad77e7af55af8ff9caf3bd0123b4cf`.
- Server licence status and client-seat configuration are not recorded here.

Validation at the time: 152 Python certification tests passed, including two
exclusion regressions, and checklist validation passed.
