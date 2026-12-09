# CITE Docker Assets

This directory contains reproducible Docker inputs for OGC CITE and related conformance suites. Generated outputs stay in the repository-root result directories, such as `cite-results/`, `cite-wms-results/`, and `cite-wfs20-results/`.

## Layout

- `ogc-api-features/` - OGC API Features CITE compose, config, and seed data.
- `ogc-api-tiles/` - OGC API Tiles CITE compose, config, and seed data.
- `wfs20/` - WFS 2.0 CITE compose and WFS-specific metadata config. Runs both the `basic` and `transactional` profiles (the transactional leg exercises the Transaction + LockFeature conformance classes).
- `wps20/` - WPS 2.0.2 ETS 1.1 runner pinned to its upstream source commit. The lane records Basic plus the selected synchronous or asynchronous certification path.
- `wms11/` - WMS 1.1.1 CITE compose and config (`ogccite/ets-wms11`). Includes an
  `ogc-testdata-stub` nginx service aliased to `cite.opengeospatial.org` on the
  compose network: the ets-wms11 profiles tests (`wms:profiles-basic-1/2`,
  `wms:profiles-queryable-1/2/3`) fetch
  `http://cite.opengeospatial.org/OGCTestData/wms/1.1.1/null.xml` before asserting
  anything, and when OGC's host stops answering CI runners those five tests fail
  with ~135s `java.net.ConnectException` timeouts that look like a server outage
  (honua-server#3156) — most likely datacenter-IP-range blocking of CI traffic,
  since the host still answers residential networks. Caching the real data is not
  an option: OGC decommissioned the `OGCTestData` tree and the live host now 301s
  that path to the CITE GitHub wiki, so historical green runs were "validating"
  wiki HTML; the test only requires that the host answer. The stub keeps the
  suite hermetic; the runner script preflights the alias before starting the
  suite.
- `wms13/` - WMS 1.3 CITE compose and config.
- `wcs20/` - WCS 2.0 CITE compose, config, and deterministic local raster seed data.
- `wmts10/` - WMTS 1.0 CITE compose and config.
- `gml32/` - GML 3.2 CITE compose.
- `gpkg12/` - GeoPackage 1.2 CITE compose.
- `kml22/` - KML 2.2 CITE compose.
- `sta10/` - OGC SensorThings API 1.0 (`ogccite/ets-sta10:1.5-teamengine-6.0.0-RC2`) compose, config, and official Deep Insert precondition seed.
- `shared/` - Seed data, test data, and runner scripts reused by multiple suites.

Runner scripts in `scripts/conformance/cite/` are the supported entry points. They reference the suite compose files under this directory and keep result artifacts outside `docker/cite/`.

The WPS lane is pending its first all-pass evidence run and is not included in
the public aggregate. Run its current asynchronous certification path with:

```bash
./scripts/conformance/cite/run-cite-wps20-tests.sh --profile basic-async
```

## Classic WMS/WFS CI Entry Point

Use `.github/workflows/cite-classic-conformance.yml` for an on-demand run of WMS 1.3, WFS 2.0, or both suites without external secrets. The workflow builds `honua-server:latest` once per suite job, sets `HONUA_CITE_SKIP_BUILD=true`, and then runs the existing scripts against the Docker Compose assets in `wms13/` and `wfs20/`.

Local runs can reuse an already-built image the same way:

```bash
docker build -t honua-server:latest .
HONUA_CITE_SKIP_BUILD=true ./scripts/conformance/cite/run-cite-wms-tests.sh --profile minimal
HONUA_CITE_SKIP_BUILD=true ./scripts/conformance/cite/run-cite-wfs20-tests.sh --profile basic
```

If another local service already uses the WFS TeamEngine host port, set
`HONUA_CITE_WFS20_TEAMENGINE_PORT`, for example:

```bash
HONUA_CITE_WFS20_TEAMENGINE_PORT=18081 \
HONUA_CITE_SKIP_BUILD=true ./scripts/conformance/cite/run-cite-wfs20-tests.sh --profile basic
```

## Classic WCS CI Entry Point

Use `.github/workflows/cite-wcs20-conformance.yml` for manual or scheduled WCS
2.0.1 CITE runs. The local entry point builds or reuses `honua-server:latest`,
starts Honua Server, seeds two deterministic PostGIS raster coverages, and runs
the official `ogccite/ets-wcs20` TeamEngine suite:

```bash
./scripts/conformance/cite/run-cite-wcs20-tests.sh
```

Use `HONUA_CITE_SKIP_BUILD=true` after building `honua-server:latest` yourself.
Host port overrides are available through `HONUA_CITE_WCS20_SERVER_PORT`,
`HONUA_CITE_WCS20_TEAMENGINE_PORT`, and `HONUA_CITE_WCS20_POSTGRES_PORT`.
