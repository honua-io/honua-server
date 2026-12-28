# Client Certification Fixture Expansion v2

Defines the additive 2027.1 scenario-depth expansion contract for issue `#3435`
without modifying the frozen 2026.1 v1 contract (`docs/gis/data/client-certification-fixture.v1.json`).

## Relationship to Frozen v1

- `client-certification-fixture.v1.json` remains `status: "frozen"` and content-addressed.
- `client-certification-fixture-expansion.v2.json` pins the exact v1 `fixtureRevision`, `serverConfigRevision`, and `authPolicyRevision`.
- Case IDs use the `FIX2-*` prefix and are verified disjoint from every v1 case ID.
- Expansion cases cannot retroactively alter the 2026.1 required denominator.

## Scenario Families (49 Cases)

| Family | Facet ID | Cases | Scope |
|---|---|---:|---|
| `crs-axis` | `SF-CRS-AXIS-ORDER` | 5 | CRS84 lon-first, EPSG:4326 lat-first, EPSG:3857 round-trip tolerance, unsupported CRS rejection, antimeridian bbox stability |
| `limits` | `SF-LIMITS-BOUNDARY` | 5 | `maxRecordCount` cap, invalid limit rejection, past-EOF offset, EDR sample bounds, malformed bbox |
| `range-conditional-http` | `SF-HTTP-RANGE-CONDITIONAL` | 5 | `206` byte-range, `HEAD` parity, `304` `If-None-Match`, `416` unsatisfiable range, `412` stale `If-Match` |
| `auth-denial` | `SF-AUTH-DENIAL` | 6 | Anonymous, invalid, expired, insufficient-role, cross-tenant denial, secret/stack-trace non-leakage |
| `recovery` | `SF-RECOVERY-RESILIENCE` | 3 | Idempotent retry consistency, atomic rollback on invalid transaction, `412` refresh-and-retry convergence |
| `geometry-topology` | `SF-GEOMETRY-TOPOLOGY` | 6 | Multipart geometries, polygon holes/islands, invalid geometry rejection, Z/M preservation, GeometryCollection, numerical tolerances |
| `schema-edit-sync` | `SF-SCHEMA-EDIT-SYNC` | 6 | Attribute types/nullability, coded-value & range domains, relationships, binary attachments, multi-feature edits, offline sync deltas |
| `raster-dem-multidim` | `SF-RASTER-DEM-MULTIDIM` | 5 | COG range/tile serving, DEM elevation sampling, quantized-mesh terrain, Zarr/EDR multidimensional slices, WCS/ImageServer resampling & NoData |
| `scene-3d` | `SF-SCENE-3D-FACETS` | 8 | Generated & imported trees, public & protected Local/S3 delivery, servingFormat/contentKind (including `unclassified`), quantized mesh + root/nested tilesets/GLB/textures/PNTS, range/HEAD/conditional/cache/revision replacement, malformed/unsafe archives, access-session negatives, byte/object summaries |

Every case binds:
- a deterministic generator reference pointing at canonical seed/fixture inputs,
- structured `expectedResult` (status codes, invariant, optional finite non-negative tolerance),
- a real `owningCapabilityKey` whose maturity levels and status match `docs/gis/data/capability-matrix.v1.json`,
- explicit `applicableProtocols` and governed `notApplicableProtocols` reasons, and
- `promotesMaturity: false`.

## Explicit 3D Facet Matrix

`spec.scene3dFacetMatrix` enumerates every required 3D facet explicitly instead of implying coverage:
- **Tree origins:** `generated`, `imported`
- **Delivery modes:** `public`, `protected`
- **Storage backends:** `local`, `s3` (Azure fixtures are owned by Later/2027 `#3456` and explicitly excluded from the 2027.1 denominator)
- **Serving formats & content kinds:** `3d-tiles`, `i3s`, `quantized-mesh`, `root-tileset`, `nested-tileset`, `glb`, `textures`, `pnts`, and `unclassified`
- **HTTP & revision semantics:** `range`, `head`, `conditional`, `cache`, `revision-replacement`
- **Negative checks:** `malformed-archives`, `unsafe-archives`, `access-session-scope`, `access-session-refresh`, `access-session-redirect`, `access-session-leak`
- **Accounting summaries:** `source-bytes`, `output-bytes`, `object-count`

`profilePresencePromotesMaturity` is enforced `false`.

## Maturity Non-Promotion Guard

`status` stays `"draft"`. Deferred capabilities (`copc`, `kerchunk`, `warehouse`, `raster-expansion`, `scene-3d`) explicitly declare `promotionPermittedByFixture: false` so fixture presence never promotes maturity.

## Verification and Live Execution Harness

Offline contract and runner self-tests:

```bash
bash scripts/certification/run-fixture-expansion-v2.sh --self-test
```

Live candidate execution and fail-closed receipt verification (for exact candidate promotion runs):

```bash
python3 scripts/certification/run-fixture-expansion-v2.py run \
  --base-url http://127.0.0.1:5000 \
  --source-sha <40-char-sha> \
  --image-digest sha256:<64-char-hex> \
  --cut-at 2026-12-27T18:00:00Z \
  --api-key <writer-api-key> \
  --oidc-signing-key <hs256-signing-key> \
  --output artifacts/fixture-expansion-v2-receipt.json

python3 scripts/certification/run-fixture-expansion-v2.py verify \
  --receipt artifacts/fixture-expansion-v2-receipt.json \
  --expected-source-sha <40-char-sha> \
  --expected-image-digest sha256:<64-char-hex> \
  --require-all-tranche2
```

Alternatively pass `--reader-token`, `--cross-tenant-token`, and `--expired-token` directly instead of `--oidc-signing-key`, plus `--pmtiles-path`, `--editable-collection`, and `--edr-collection` if non-default.

## Remaining Live Promotion Gate

- Execute `run-fixture-expansion-v2.py run` against a booted immutable candidate image, verify the emitted content-addressed receipt with `--require-all-tranche2`, and promote `status` out of `"draft"` in a dedicated post-run promotion PR.
