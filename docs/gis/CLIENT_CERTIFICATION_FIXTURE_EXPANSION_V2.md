# Client Certification Fixture Expansion v2 (Tranche 2)

Defines the additive 2027.1 scenario-depth expansion contract for issue `#3435` tranche 2, without modifying the frozen 2026.1 v1 contract (`docs/gis/data/client-certification-fixture.v1.json`).

## Relationship to Frozen v1

- `client-certification-fixture.v1.json` remains `status: "frozen"` and content-addressed.
- `client-certification-fixture-expansion.v2.json` pins the exact v1 `fixtureRevision`, `serverConfigRevision`, and `authPolicyRevision`.
- Case IDs use the `FIX2-*` prefix and are verified disjoint from every v1 case ID.
- Expansion cases cannot retroactively alter the 2026.1 required denominator.

## Tranche 2 Scenario Families (24 Cases)

| Family | Facet ID | Cases | Scope |
|---|---|---:|---|
| `crs-axis` | `SF-CRS-AXIS-ORDER` | 5 | CRS84 lon-first, EPSG:4326 lat-first, EPSG:3857 round-trip tolerance, unsupported CRS rejection, antimeridian bbox stability |
| `limits` | `SF-LIMITS-BOUNDARY` | 5 | `maxRecordCount` cap, invalid limit rejection, past-EOF offset, EDR sample bounds, malformed bbox |
| `range-conditional-http` | `SF-HTTP-RANGE-CONDITIONAL` | 5 | `206` byte-range, `HEAD` parity, `304` `If-None-Match`, `416` unsatisfiable range, `412` stale `If-Match` |
| `auth-denial` | `SF-AUTH-DENIAL` | 6 | Anonymous, invalid, expired, insufficient-role, cross-tenant denial, secret/stack-trace non-leakage |
| `recovery` | `SF-RECOVERY-RESILIENCE` | 3 | Idempotent retry consistency, atomic rollback on invalid transaction, `412` refresh-and-retry convergence |

Every case binds:
- a deterministic generator reference pointing at canonical seed/fixture inputs,
- structured `expectedResult` (status codes, invariant, optional finite non-negative tolerance),
- a real `owningCapabilityKey` whose maturity levels and status match `docs/gis/data/capability-matrix.v1.json`,
- explicit `applicableProtocols` and governed `notApplicableProtocols` reasons, and
- `promotesMaturity: false`.

## Maturity Non-Promotion Guard

`status` stays `"draft"`. Deferred capabilities (`copc`, `kerchunk`, `warehouse`, `raster-expansion`, `scene-3d`) explicitly declare `promotionPermittedByFixture: false` so fixture presence never promotes maturity.

## Verification

```bash
chmod +x scripts/certification/verify-fixture-expansion-v2.py
python3 scripts/certification/verify-fixture-expansion-v2.py
python3 -m unittest scripts/certification/test_verify_fixture_expansion_v2.py -v
```

## Remaining `#3435` Tranches

- Live protocol-harness integration tests executing each `FIX2-*` case against a candidate server.
- Geometry topology (multipart, holes, invalid geometry, Z/M), schema/type/domain/relationship permutations.
- Raster, DEM/topography, multidimensional/Zarr, and stabilized 3D scene/terrain fixture expansion.
