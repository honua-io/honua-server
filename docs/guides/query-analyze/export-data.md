---
type: guide
title: "Export data"
description: "Pull a layer's features out of Honua as GeoJSON, CSV, GeoParquet, GeoArrow, FlatGeobuf, GeoPackage, or Shapefile — straight from the query endpoints or as a bulk admin export."
---
# Export data

Pull a layer's features out of Honua as GeoJSON, CSV, GeoParquet, GeoArrow, FlatGeobuf, GeoPackage, or Shapefile — straight from the query endpoints or as a bulk admin export.

**Prerequisites:** a running server ([quickstart](../../get-started/quickstart.md)) and a published layer ([publish layers](../publish/publish-layers.md)). The bulk export in step 5 needs an admin API key ([authentication](../secure/authentication.md)).

Which formats are available depends on the surface: OGC API Features items serve `geojson`, `json`, `gml`, `csv`, and `html` via the `f` parameter; FeatureServer `query` serves `json`, `pjson`, `geojson`, and `pbf` everywhere, plus `fgb` (FlatGeobuf), `geobuf`, `parquet` (GeoParquet), and `arrow` (GeoArrow / Arrow IPC stream) on layers whose feature store supports encoded output (PostGIS-backed layers) — the layer metadata's `supportedQueryFormats` field is authoritative.

## Steps

1. Export GeoJSON or CSV from OGC API Features with the `f` parameter (an `Accept` header works too):

   Open `/ogc/features/collections/{collectionId}/items?limit=1000&f=geojson` or the same URL with `f=csv` at the deployment origin. Save the response as `features.geojson` or `features.csv`.

   OGC CSV includes the feature identifier first, then the requested properties, then the serialized geometry. Property names stay unchanged. If a property uses `id` or `geometry` (case-insensitive), the corresponding generated column uses the first available suffix, such as `id_1` or `geometry_2`, so these columns remain distinct. When more rows remain, the response has a `Link` header with `rel="next"`; request that URL for the next page.

2. Check which encoded formats your layer advertises, then export GeoParquet or GeoArrow from the FeatureServer query endpoint. Any `where`/`outFields`/geometry filter from [query features](query-features.md) applies:

   In these URLs `{layerIndex}` is the layer's `id` from `/rest/services/{service}/FeatureServer?f=json` ([layer index](../../reference/protocols/geoservices-rest.md#layer-index)); it is not always `0`.

   Open `/rest/services/{service}/FeatureServer/{layerIndex}?f=json` and inspect the response's `supportedQueryFormats`. To download encoded data, open `/rest/services/{service}/FeatureServer/{layerIndex}/query?where=1%3D1&outFields=*&f=parquet` or the same URL with `f=arrow`.

   A query returns one page: the layer's default record count (1,000 unless configured) or up to `maxRecordCount` with `resultRecordCount`. A file has no `exceededTransferLimit` flag, so a `fgb`, `geobuf`, `parquet` or `arrow` request (including `returnDistinctValues=true`) without `resultOffset` or `resultRecordCount` that matches more features than one page is refused with an error instead of returning a cut file. Page with `resultOffset` and `resultRecordCount` (a page shorter than `resultRecordCount` is the last one), or download the whole layer with the bulk export in step 5.

   GeoParquet output follows GeoParquet 1.1.0 (XY and XYZ geometries; `returnM=true` is rejected). The Arrow output is an IPC stream (`application/vnd.apache.arrow.stream`) with GeoArrow metadata.

3. Load a query result that fits in one page straight into the Python analyst stack:

   ```python
   import io, urllib.request, geopandas as gpd
   layer_index = 1  # the layer's id from /rest/services/my_service/FeatureServer?f=json
   url = f"http://localhost:8080/rest/services/my_service/FeatureServer/{layer_index}/query?where=1%3D1&outFields=*&f=parquet"
   gdf = gpd.read_parquet(io.BytesIO(urllib.request.urlopen(url).read()))
   ```

   For the Arrow stream, use `pyarrow.ipc.open_stream(...)` on the response bytes instead.

4. Export FlatGeobuf the same way (PostGIS-backed layers):

   Open `/rest/services/{service}/FeatureServer/{layerIndex}/query?where=1%3D1&f=fgb` at the deployment origin and save the response as `layer.fgb`.

5. Use the admin bulk export for Shapefile or GeoPackage. It accepts optional `where`, `bbox`, `outFields`, and `outSR` parameters:

   In the authorized [API explorer](../../reference/openapi-and-explorer.md), run `GET /api/v1/admin/services/{service}/layers/{layerId}/export?format=gpkg` and save the response as `layer.gpkg`.

   Shapefile downloads preserve records without geometry as null shapes with their attributes. When the DBF format cannot hold a value as stored, the ZIP includes `export-warnings.txt` listing each change: field names shortened to 10 characters, text cut to 254 bytes (on a character boundary, with the row count per field), and timestamps whose time of day was dropped because DBF date fields store only the date (row count per field). Use GeoPackage or GeoParquet to keep long text and full timestamps. This manifest is included in synchronous and background downloads; completed background job status also exposes `warnings` and the actual exported feature count.

   Shapefile records use one ordinate layout for the entire file. If a later feature introduces Z or M dimensions that this layout cannot preserve, export fails explicitly; use CSV or GeoPackage for mixed ordinate layouts.

   Valid formats are `csv`, `geojson`, `shapefile`, `gpkg`, `geoparquet` and `geoparquet-1.1`. `geojson` streams an RFC 7946 `FeatureCollection` (`application/geo+json`) with right-hand-rule ring orientation, optional Z ordinates, ISO dates/timestamps, and exact decimal numbers; when `outSR` is omitted it defaults to WGS 84 (`OGC:CRS84`), and the `Content-Crs` header names the CRS written; background GeoJSON exports support WGS 84 (`EPSG:4326`) only. `geoparquet` writes GeoParquet 2.0: WKB in a native Parquet `GEOMETRY` column carrying the CRS (omitted for EPSG:4326, which is the OGC:CRS84 default; PROJJSON otherwise), per-row-group geospatial statistics (bounding box with any Z range, and geometry types), matching `geo` metadata and a `bbox` covering column. A layer whose geometry field is `geography` exports a spherical `GEOGRAPHY` column and `edges: "spherical"` instead, with geometry types but no bounding box in its statistics. Choose `geoparquet-1.1` for readers that predate the Parquet geospatial types (for example PyArrow and Arrow C++ before 21). Small exports stream back directly; large exports return `202 Accepted` with an `operationId` and a `statusUrl` (`/api/v1/admin/operations/{id}`) to poll — the async path requires cloud storage to be configured.

   A background export is a job in the server's PostgreSQL database. It runs once, on whichever server claims it, and still runs if the server that accepted it stops. It retains the submitting identity and resolved tenant; the worker applies current row and field policies for that identity when it reads the layer. Exports queued before an upgrade to this release are not carried over; submit those exports again.

## Verify

Save `/rest/services/{service}/FeatureServer/{layerIndex}/query?where=1%3D1&resultRecordCount=5&f=parquet` as `sample.parquet`, then inspect it:

```bash
python -c "import geopandas; print(geopandas.read_parquet('sample.parquet').shape)"
```

Expected: a row/column tuple such as `(5, 12)` with a populated `geometry` column.

## Troubleshoot

- **400 `not supported by the configured feature store` on `f=fgb`/`f=geobuf`** — the layer's backing store cannot emit encoded output; check `supportedQueryFormats` on the layer metadata and fall back to `f=geojson`.
- **GeoServices `error.code=400` (HTTP `200` JSON envelope) on `f=parquet` with `returnM=true`** — GeoParquet 1.1.0 supports only XY and XYZ geometries; drop `returnM`.
- **400 `Shapefile format does not support mixed geometry types`** — bulk-export mixed-geometry layers as `gpkg` or `csv` instead.
- **503 `Large exports require cloud storage`** — the async export path needs a configured cloud storage provider; reduce the export scope with `where`/`bbox` or configure storage.
- **400 `Result exceeds one page` on `f=parquet`, `f=arrow`, `f=fgb` or `f=geobuf`** — the query matches more features than one page holds; page with `resultOffset` and `resultRecordCount`, or use the bulk export in step 5.
- **Background export failed naming a `Limits:GeoParquet:...` setting** — the file grew past that limit; narrow the export or raise the named setting ([environment variables](../../reference/configuration/environment-variables.md)).
- **503 `Export queue is full`** — five background exports are already queued or running across the deployment; retry after one finishes.
- **CSV is missing geometry detail** — CSV serializes geometry to a text column; use GeoJSON/GeoParquet for full-fidelity geometry. See [troubleshooting](../deploy/troubleshooting.md).

## Next steps

- [Query features](query-features.md)
- [Run geoprocessing](run-geoprocessing.md)
- [Connect Excel and Power BI](../connect/excel-power-bi.md)
