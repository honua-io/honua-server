# OGC API EDR 1.0 CITE Diagnostic Lane

Tracks the external canonical conformance lane for `serve.ogc-api-edr` (issue `#3397`, parent `#3386`).

## Pinned ETS

- Repository: `https://github.com/opengeospatial/ets-ogcapi-edr10`
- Commit SHA: `88656db8e3f89a0a9e8da07953644a4831d15012` (`1.4-SNAPSHOT`, default branch `master`)
- Latest tagged release: `1.3` (`5f29ac331c6b1f731bedcdfe9e304dc1391326a5`)
- Single source of truth: [`ets_pin.json`](ets_pin.json)

## Scope & Runtime Flag

`serve.ogc-api-edr` is preview-gated and returns `404` unless explicitly enabled. The isolated compose profile in `docker/cite/ogc-api-edr/compose.yml` sets:

- `Capabilities__Experimental__serve.ogc-api-edr__Enabled: "true"`
- `ASPNETCORE_ENVIRONMENT: Test`
- `HONUA_REGISTER_TEST_INFRASTRUCTURE: "true"`

The diagnostic parser (`parse_edr_results.py`) requires complete execution of:

- `SuitePreconditions#verifyTestSubject`
- `LandingPage` (`/edr`)
- `Conformance` (`/edr/conformance`, HTTP checks)
- `Collections` and `CollectionsResponse` (`/edr/collections`)
- `PositionCollections` (`/edr/collections/{collectionId}/position`)
- `CubeCollections` (`/edr/collections/{collectionId}/cube`)
- `QueryCollections` no-parameter, `coords` and position checks, which must return a pass or fail verdict rather than a skip

Optional ETS classes (`ApiDefinition`, `AreaCollections`, `TrajectoryCollections`, `CorridorCollections`, `LocationsCollections`, the other `QueryCollections` checks, JSON/GeoJSON/EDRGeoJSON encodings) are mapped when emitted and fail closed if an unknown class or method appears.

The suite reads the API definition from the `apiDefinition` entry of `docker/cite/ogc-api-edr/config/test-run-props.xml` (`/edr/openapi.json`) and aborts without it.

### Conformance Classes

The server declares `ogcapi-edr-1/1.0/conf/core`, which the pinned `ets-ogcapi-edr10` requires, beside its `ogcapi-edr-1/1.1/conf/*` classes. It does not declare the 1.0 `geojson` and `edr-geojson` classes, so the suite skips those encodings. The lane runs in **nightly diagnostic mode** (never PR CI) and preserves any finding verbatim until promotion.

## Evidence & Fail-Closed Contract

- Preserves raw TeamEngine output under `<results-dir>/raw/`.
- Emits normalized `honua.cite-diagnostic/v1` JSON (`cite-edr-diagnostic.json`) and markdown summary (`cite-edr-summary.md`) bound with SHA-256 digests (`resultDigest`, `configDigest`, `etsProvenanceDigest`, `payloadDigest`).
- Binds every observation to `serve.ogc-api-edr`, exact `testId`, `sourceSha`, `producerSourceSha`, `imageDigest`, `authPolicyRevision`, `fixtureRevision`, `etsSourceSha`, and UTC timestamps.
- Fails closed (exit code `2`, `status: "incomplete"`) on missing/corrupt/multiple TestNG XML, zero verdicts, all-skip/CantTell runs, nonzero ETS exit code, missing mandatory classes or methods, unmapped classes/methods, config method failure or omission, TestNG total mismatches, missing/mismatched server or ETS provenance, missing/invalid config XML, future-skewed/inverted timestamps, or evidence older than `maxEvidenceAgeSeconds` (24 h default).

## Usage

```bash
# Unit tests (no Docker required)
python3 -m unittest scripts/conformance/edr/tests/test_edr_diagnostic.py

# Local diagnostic run against clean source checkout
./scripts/conformance/edr/run-cite-edr-tests.sh --profile diagnostic
```

Workflow: `.github/workflows/edr10-cite-nightly.yml` (`schedule`, `workflow_dispatch`, `workflow_call`; never `pull_request`).
