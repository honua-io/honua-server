---
type: reference
title: "WMS, WFS, WCS, WMTS (classic OGC)"
description: "Honua serves the classic OGC KVP/XML web services for clients that have not moved to the OGC API family: desktop GIS, legacy integrations, and workflows verified against official OGC CITE test suites."
resource: "honua://capability/serve.wms"
resources:
  - "honua://capability/serve.wmts"
  - "honua://capability/serve.wcs"
---
# WMS, WFS, WCS, WMTS (classic OGC)

Honua serves the classic OGC KVP/XML web services for clients that have not moved to the OGC API family: desktop GIS, legacy integrations, and workflows verified against official OGC CITE test suites.

## Supported versions

| Service | Versions | Notes |
| --- | --- | --- |
| WMS | 1.3.0, 1.1.1 | Version negotiated per request; 1.3.0 is default. |
| WFS | 2.0.0, 1.1.0, 1.0.0 | Single dispatcher endpoint; version negotiated via `VERSION`/`ACCEPTVERSIONS`. Legacy versions serve GML rather than the 2.0 encodings: **1.1.0 → GML 3.1.1**, **1.0.0 → GML 2.1.2**. |
| WCS | 2.0.1, 1.0.0 | KVP only; 2.0.1 is the default. Request 1.0.0 for clients such as stock QGIS. |
| WMTS | 1.0.0 | KVP and RESTful tile paths. |

## Base endpoints

| Method | Path | Service |
| --- | --- | --- |
| GET, POST | `/wfs` | WFS 2.0/1.1/1.0 (POST accepts XML request bodies). |
| GET | `/ogc/services/{serviceId}/wms` | WMS, scoped to one service. |
| GET | `/rest/services/{serviceId}/MapServer/WMS` | WMS alias on the GeoServices route. |
| GET | `/ogc/services/{serviceId}/wmts` | WMTS KVP. |
| GET | `/rest/services/{serviceId}/MapServer/WMTS`, `.../WMTS/{**restPath}` | WMTS KVP + RESTful tile paths. |
| GET | `/ogc/services/{serviceId}/wcs` | WCS 2.0.1/1.0.0, scoped to one service. |
| GET | `/ogc/wcs/{serviceId}` | The same service-scoped WCS without a `services` segment. Use this form in desktop GIS clients. |
| GET | `/rest/services/{serviceId}/ImageServer/WCS` | WCS 2.0.1/1.0.0, scoped to the named service. |
| GET | `/rest/services/{id:int}/ImageServer/WCS` | WCS 2.0.1/1.0.0, scoped to one layer. An integer path selects this route rather than a service with the same name. |

### Why WFS has no `/ogc/services/{serviceId}/wfs`

The asymmetry above is deliberate, and it is the one thing about these routes
worth knowing before you construct a URL by pattern.

**A protocol is scoped by whatever its own specification makes the addressable
unit.** WMS, WMTS and WCS render a *composition* — which layers, in what order,
over what extent — and a service is the name for that composition, so the path
has to carry it. There is no useful `GetMap` without knowing which map.

WFS does not render anything. It returns features, and the request already
names what it wants in `typeName` (`GetFeature&TYPENAMES=...`), which resolves
globally. A service segment in front of that would be redundant, and it would
make the same feature addressable by more than one URL.

So WFS is served **only** at the root `/wfs`. There is no service-scoped form
and no GeoServices alias — `FeatureServer` has no `WFS` endpoint here for the
same reason a GeoServices REST server's own `FeatureServer` does not expose one.

Asking for `/ogc/services/{serviceId}/wfs` returns **404**. A client configured to
fail hard on HTTP errors and stay quiet reports that as a transport-style failure
with an empty body, which reads as though the server is broken rather than as a
route that does not exist. Rule the URL out first when a WFS request fails with
nothing in the response.

The same rule explains the rest of the surface: OData (`/odata`), STAC
(`/stac`) and SensorThings (`/sta/v1.1`) are all single-rooted because each
addresses its records through the request rather than the path, while vector
tiles (`/tiles/{layerId}`) and scenes (`/api/scenes/{sceneId}`) are scoped by
the unit their clients actually fetch.

## Layer names

WMS, WMTS and WFS name a layer `<service>:<layer>`: the service name, a colon
and the layer name, such as `roads:centerlines`. The layer title is the
`Title`. Requests (`LAYERS`, `QUERY_LAYERS`, `LAYER`, `TYPENAMES`, `typeName`)
take exactly the advertised name. Layer indexes and internal publication
identifiers are not layer names.

A character that an XML name cannot hold becomes `_`, so a layer called
`Street Centerlines` is `roads:Street_Centerlines`. A service whose name is
an XML prefix the server reserves (`gml`, `wfs`, `xsi`, `honua` and similar)
or starts with `xml` gets a leading `_`.

Layer names are unique within a service. When two layers' names reduce to the
same string, such as `a b` and `a_b`, or `a:roads` and `b:roads`, each of them
adds `_` and its dataset id, such as `roads:a_b_res-17`. A dataset published
twice in one service under different layer identifiers is two layers: each adds
`_` and its identifier, such as `roads:centerlines_0` and
`roads:centerlines_7`. If such a name still matches another layer's, each of
them adds `_<dataset id>_<identifier>` instead of the dataset id alone. All
three protocols apply the same rule, so the layer part is the same in WMS,
WMTS and WFS. In WMS and WMTS the service part is always the service name; in
WFS it can differ, as described next.

In WFS the service part is the XML namespace prefix of the feature type, bound
to `http://honua.io/wfs/<service>`. WFS serves every service from one
endpoint, so two services whose names reduce to the same prefix each add `_`
and their service id. A layer that declares its own WFS namespace (see
[Declaring a WFS application schema](#declaring-a-wfs-application-schema))
uses the declared prefix instead, unless that prefix or namespace URI is a
service's, or the declared type name is already taken by another layer; then
it uses the service prefix.

A type name without a prefix, or with the `honua` prefix, resolves by layer
name. If more than one service publishes that layer name, the request fails
with `InvalidParameterValue` and the message lists the full names to use.

Any other prefix must be a published prefix. A client may use a prefix of its
own if it binds the prefix to a service namespace URI: with `xmlns` in an XML
request, or with `NAMESPACES` (`xmlns(p,http://honua.io/wfs/roads)`) in a
key-value request. In WFS-T, the namespace of an `Insert` or `Replace` feature
element, or of an `Update` or `Delete` type name, names its type and may also
be a declared namespace. A prefix or namespace that names no published
service, such as a deleted service's, is an unknown feature type; it never
falls back to another service's layer of the same name.

A feature id is `<service>.<layer>.<id>`, such as `roads.centerlines.42`, in
`gml:id`, GeoJSON `id` and WFS feature-identifier filters. For a layer with a
declared namespace, the first part is the declared prefix.

## WMS operations

| Operation | Key parameters |
| --- | --- |
| `GetCapabilities` | `SERVICE=WMS`, optional `VERSION`. |
| `GetMap` | `LAYERS`, `STYLES`, `BBOX`, `CRS` (1.3.0) / `SRS` (1.1.1), `WIDTH`, `HEIGHT`, `FORMAT` (`image/png`, `image/jpeg`), `TRANSPARENT`, `BGCOLOR`, `EXCEPTIONS`. |
| `GetFeatureInfo` | `GetMap` parameters plus `QUERY_LAYERS`, `I`/`J` (1.3.0) or `X`/`Y` (1.1.1), `INFO_FORMAT`, `FEATURE_COUNT`. |
| `GetLegendGraphic` | `LAYER`, optional `STYLE` (`default`), `FORMAT` (`image/png`), `WIDTH`/`HEIGHT` (swatch size hint, default 20x20), `SCALE`. |

WMS `GetMap` paints fill, line, and circle symbology. It does not paint feature
labels or MapLibre `symbol` layers; see [Feature labeling is not served](../../guides/style/style-maps.md#feature-labeling-is-not-served).

Axis-order quirk: WMS 1.3.0 `BBOX` follows the CRS-defined axis order (lat,lon for EPSG:4326); WMS 1.1.1 always uses lon,lat. Honua applies the correct order per negotiated version.

> Open `https://server.example.com/ogc/services/roads/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=roads:centerlines&STYLES=&CRS=EPSG:4326&BBOX=37.7,-122.5,37.9,-122.3&WIDTH=800&HEIGHT=600&FORMAT=image/png` in a browser.

WMS limits:

- `GetMap` accepts at most 4096 x 4096 pixels, and 50 layers unless the server is
  configured otherwise. WMS 1.3.0 capabilities state the values in `LayerLimit`, `MaxWidth`
  and `MaxHeight`.
- `FEATURE_COUNT` defaults to 1. In WMS 1.3.0 it applies to each queried layer, and
  a value that is not positive counts as 1. In WMS 1.1.1 it applies to the whole
  response.
- One `GetFeatureInfo` response holds at most 1,000 features. In WMS 1.3.0 the queried
  layers share that ceiling evenly, so no layer can use up the share of the next one.
- `GetFeatureInfo` looks within 3 pixels of the clicked pixel and returns the nearest
  features first.

The catalog endpoint `/ogc/wms` lists layers without a `Name`, because it does not draw
maps. The first keyword of each layer is its name on the WMS endpoint of its service.

### GetFeatureInfo JSON

`INFO_FORMAT=application/json` returns a GeoJSON `FeatureCollection`. Each result
has `type: "Feature"`, a `properties` object containing visible attributes, and
`geometry: null`: this identify response supplies attributes only. Null attribute
values remain JSON null, booleans remain JSON booleans, and internal attributes are excluded. An empty result
is a FeatureCollection with an empty features array.

The `layer` and `attributes` members remain available as foreign members for
existing consumers. The top-level type replaces the earlier `FeatureInfoResponse`
value so native GeoJSON identify readers, including QGIS, can read the response.
Consumers that explicitly match the old type must accept `FeatureCollection`.
JSON boolean attributes previously normalized to `0`/`1` now retain `false`/`true`;
text and GML feature-info retain their existing `0`/`1` representation.

### GetLegendGraphic

`GetLegendGraphic` is not part of the WMS 1.3.0 core specification, but it is universally
implemented and Honua serves it on both WMS routes. Legends are generated from the
canonical MapLibre GL style through the same style-resolution and SkiaSharp rendering path
`GetMap` draws with, so a swatch always shows the paint the map actually applies.

`WIDTH`/`HEIGHT` size the individual swatch (GeoServer's convention); the returned image
grows to fit the stacked entries and their labels. `SCALE` is a scale denominator and
filters entries by each style layer's `minzoom`/`maxzoom`. It is converted to a zoom level
through the same shared derivation every render path uses: a scale denominator is defined
against the OGC standardized 0.28 mm pixel, which fixes a ground resolution, and that
resolution derives the MapLibre zoom (whose world spans `512 * 2^zoom` pixels). A legend
therefore gates at exactly the zoom a `GetMap` of the same ground resolution gates at.
Omitting `SCALE` leaves the zoom underivable, so `minzoom`/`maxzoom` do not apply and every
style layer contributes — matching a `GetMap` with no zoom context.

Capabilities advertise `LegendURL` inside a layer's `<Style>` element **only** for layers
that can actually produce a legend — a layer whose style contains no painted
(`fill`/`line`/`circle`) layer is not advertised, because `GetMap` draws nothing for it.
`LegendURL` deliberately omits the optional `width`/`height` attributes: the composed image
size depends on label metrics that are not known until render time.

Data-driven expressions resolve to discrete entries where the expression permits it:

| Expression | Legend behavior |
| --- | --- |
| `match` on an attribute | One entry per label (grouped labels expand), plus an `Other` entry for the fallback arm. |
| `step` on an attribute | One entry per band, labelled `< first`, `lo - hi`, `>= last`. |
| `interpolate` over colors | One entry per ramp stop, labelled with the stop value. A stop is resolved exactly — the evaluator returns that stop's own output rather than blending toward a neighbour — so `linear`, `exponential` and `cubic-bezier` ramps all sample identically and each swatch is the color `GetMap` paints for that value. The ramp remains continuous between the labelled stops. |
| `case`, or any input that is not a plain attribute read | **Not representable.** Branches are arbitrary predicates with no finite attribute domain to enumerate; a single representative entry is returned and a `Warning` header explains why. |

Where a legend cannot faithfully represent the style, the response carries a `Warning`
header describing the limitation instead of silently showing a misleading swatch. Legends
are capped at 64 entries; truncation is reported the same way.

### Layers the caller cannot read

By default, WMS capabilities list only the layers the caller can read, and a
`GetMap`, `GetFeatureInfo` or `GetLegendGraphic` request that names any other
layer gets `LayerNotDefined`. A service where the caller can read no layer at all
answers `401` (unauthenticated) or `403`. Every access denial is an XML
service exception with that status, even when `EXCEPTIONS` asks for an image.

Set `options.wmsProtectedLayers` on the canonical metadata service to `"challenge"`
when desktop clients need to see that a protected layer exists before signing in.
Capabilities then also list each protected layer by name only (the name is the
title; no abstract, keywords, extent, dimension or legend), and a request that
names one answers `401` with a `WWW-Authenticate` challenge, or `403` for a
signed-in caller without access, whatever the `EXCEPTIONS` format. Desktop
clients that prompt only for Basic need Basic compatibility enabled over HTTPS
(see the authentication guide); the challenge then offers Basic too. Failed
Basic attempts count toward the per-source authentication lockout. Layers of
another tenant are never listed. The option applies to WMS only; WMTS, WFS and
WCS keep listing readable layers only.
`"hide"` (or no option) keeps the default. Values are case-insensitive strings;
other values fail metadata graph validation.

```json
{
  "options": {
    "wmsProtectedLayers": "challenge"
  }
}
```

## WFS operations

All WFS versions share `GET/POST /wfs`. WFS 2.0 operations:

| Operation | Notes |
| --- | --- |
| `GetCapabilities` | Version negotiation via `ACCEPTVERSIONS`. |
| `DescribeFeatureType` | GML 3.2 application schema. |
| `GetFeature` | `TYPENAMES`, `BBOX`, `FILTER` (FES 2.0 XML) or `CQL_FILTER` (not both), `VIEWPARAMS`, `COUNT`, `STARTINDEX`, `SORTBY`, `OUTPUTFORMAT`, `SRSNAME`, stored query `GetFeatureById`. A `gml:Surface` with several patches is merged into one area; a filter whose patches meet in more than about 25,000 places (a grid of a few hundred patches), or cross each other in more than 100, returns an error. |
| `GetPropertyValue` | Single property projection. Takes the same `FILTER`, `CQL_FILTER` and `VIEWPARAMS` as `GetFeature`. |
| `Transaction` | Insert/Update/Delete (CITE-validated transactional slice). Refuses `CQL_FILTER` and `VIEWPARAMS`; select features with the `Filter` of each action. |
| `ListStoredQueries`, `DescribeStoredQueries`, `CreateStoredQuery`, `DropStoredQuery` | Stored query management. `CreateStoredQuery` accepts one `StoredQueryDefinition` with one `QueryExpressionText` and one `Query` carrying type names and an optional `Filter`; definitions with `PropertyName`, `SortBy`, `srsName`, `aliases`, `featureVersion`, or multiple queries/definitions return `OperationNotSupported` (projection, sorting, and output CRS can be supplied when executing the query). |

> Open `https://server.example.com/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=roads:centerlines&COUNT=10` in a browser.

### Transaction property values

`Transaction` reads each property value by the lexical space of the XSD type
`DescribeFeatureType` advertises for it:

- `xsd:boolean` accepts `true`, `false`, `1` and `0`, and also `True` and `FALSE`
  in any letter case.
- `xsd:decimal` accepts a leading `+`, leading zeros, `.5` and `1.`; the value is
  stored in canonical form (`0.5`, `1`).
- `xsd:double` and `xsd:float` accept exponents, `INF`, `-INF` and `NaN`. Features
  are stored as JSON, which cannot hold `INF` or `NaN`, so those values are refused
  with an error naming the field.
- `xsd:dateTime` without a zone is read as UTC, on both date-time and
  offset-timestamp fields.
- `xsi:nil="true"` and `xsi:nil="1"` both store null.

The geometry can be given under its advertised property name or under a standard
GML geometry property name such as `gml:pointProperty` or `gml:surfaceProperty`.
Any other unknown `gml:` property is refused, and so is a `gml:pos` whose number of
ordinates does not match its declared dimension (two or three when none is declared).

`Update` validates only the properties it changes. Values already stored, for
example dates written through GeoServices `applyEdits`, are kept as they are. A
refused value returns `InvalidParameterValue` with a message that names the field.

## WCS versions

The same WCS routes serve 2.0.1 and 1.0.0. Set `VERSION=1.0.0` for the
legacy response format. Without an explicit version, `ACCEPTVERSIONS=1.0.0`
selects 1.0.0; offering both supported versions selects 2.0.1. With neither
parameter, the default is 2.0.1. WCS 1.1.x is not served.

Every WCS route needs the `Wcs` protocol enabled on the service and not disabled
on the layer. This includes `/rest/services/{id:int}/ImageServer/WCS`: with only
`ImageServer` enabled, that route answers 404. Set the protocols of a service
with `PUT /api/v1/admin/services/{serviceName}/protocols`.

### WCS 1.0.0 operations

| Operation | Key parameters |
| --- | --- |
| `GetCapabilities` | `SERVICE=WCS`, `VERSION=1.0.0`. Read coverage names from `CoverageOfferingBrief/name`. |
| `DescribeCoverage` | Optional `COVERAGE` with one or more advertised names (for example, `coverage_0`); omit it to describe all visible coverages in the route's scope. |
| `GetCoverage` | Required `COVERAGE` naming one coverage, optional `FORMAT` (`GeoTIFF` by default, also `PNG` and `JPEG`), `BBOX`, `CRS`, `RESPONSE_CRS`, `WIDTH`/`HEIGHT` or `RESX`/`RESY`, and `BANDS` (one-based indexes). |

Use the advertised coverage name and the 1.0.0 parameter `COVERAGE`, rather
than the 2.0.1 parameter `COVERAGEID`. WCS 1.0.0 bounding boxes use x,y order
(longitude,latitude for EPSG:4326). Omitted `BBOX` uses the native extent;
an explicit `BBOX` is required when `CRS` differs from the native CRS.
`RESX` and `RESY` are measured in the units of `RESPONSE_CRS`.
The 1.0.0 response describes nearest-neighbor interpolation and returns
legacy `ServiceExceptionReport` XML for errors.

### WCS 2.0.1 operations

| Operation | Key parameters |
| --- | --- |
| `GetCapabilities` | `ACCEPTVERSIONS` (must include `2.0.1` when supplied), `SECTIONS`. |
| `DescribeCoverage` | `COVERAGEID` — one or more bare integer layer ids (`COVERAGEID=0,1`). |
| `GetCoverage` | `COVERAGEID` (exactly one), `FORMAT` (default `image/tiff`; also GeoTIFF/PNG/JPEG aliases), `SUBSET=axis(low,high)` trims and `SUBSET=axis(value)` slices, `BBOX` (convenience alias, not combinable with `SUBSET`), `SUBSETTINGCRS`/`BBOXCRS`, `OUTPUTCRS`, `RANGESUBSET` (band selection), scaling (`SCALESIZE`/`SCALEFACTOR`/`SCALEAXES`/`SCALEEXTENT`), `INTERPOLATION` (nearest/linear/cubic resampling), and temporal subsetting (`SUBSET=phenomenonTime(...)`, plus `DATETIME`/`TIME` aliases). `SUBSET` also accepts any other named axis (e.g. a vertical/elevation axis), validated against the coverage's registered dimension axes. |

Temporal subsetting selects the coverage only when its acquisition instant falls inside the requested window; a non-intersecting window yields an `InvalidSubsetting` exception. Unsupported `GetCoverage` parameters (`SIZE`/`WIDTH`/`HEIGHT`/`RESOLUTION`, `MEDIATYPE`, XML POST) return a 501 OWS `ExceptionReport` rather than being silently ignored; an unsupported `INTERPOLATION` method returns an `InterpolationMethodNotSupported` exception. The additive read parameters are CITE-neutral (no new conformance class is advertised). Errors use OWS 2.0 `ExceptionReport` XML with stable exception codes.

`GetCapabilities` advertises the transformable output/subsetting CRS values in the `wcs:ServiceMetadata` `wcs:Extension` slot (`crs:crsSupported` per value), covering each visible coverage's native CRS plus the default WGS84 and WebMercator identifiers, filtered to what the CRS registry can resolve. Longitude/latitude is advertised as CRS84 (`http://www.opengis.net/def/crs/OGC/1.3/CRS84`), not `EPSG:4326`: spatial subsets and bounding boxes are always read in longitude/latitude order, which is the axis order CRS84 declares and the reverse of EPSG:4326's, and `DescribeCoverage` declares the envelopes and grid origins of EPSG:4326 coverages with the same CRS84 identifier. For every other native CRS, `DescribeCoverage` writes the envelope, grid origin and offset vectors in the axis order that EPSG defines, so EPSG:3035 and EPSG:4269 start with the northing or latitude, and the envelope's `axisLabels` say which axis comes first. `BBOX` follows the same order. `SUBSET` names its axis, so its order does not matter. WebMercator is advertised as `EPSG:3857`. Because `wcs:Extension` is an `xs:any` slot in `wcsAll.xsd`, this is purely additive and keeps the document valid for the WCS core ETS — the WCS CRS-extension conformance class (OGC 11-053r1) is deliberately **not** declared in `ows:Profile` or OperationsMetadata; only the advertisement values are emitted. `GetCoverage` validates a client-supplied `OUTPUTCRS`/`SUBSETTINGCRS`/`BBOXCRS` against that same bounded set of SRIDs — every spelling that resolves to a supported SRID is accepted, so `EPSG:4326` and its URN/URI forms still work even though CRS84 is the advertised identifier: a malformed identifier returns `InvalidParameterValue`, and a well-formed but non-transformable value returns `OutputCrs-NotSupported` or `SubsettingCrs-NotSupported` (both HTTP 400) instead of failing downstream in the reprojection path. The coverage native CRS is always accepted.

A spatial trim limit may be `*` (for example `SUBSET=Long(*,-122.4)`), which extends that side to the coverage edge; like a single-axis trim, it requires the subsetting CRS to be the coverage native CRS.

A spatial slice such as `SUBSET=E(500010)` returns the one row or column of cells at that position, because the output formats have no one-dimensional grid. It also requires the native CRS.

Without `OUTPUTCRS`, a request that gives `SUBSETTINGCRS` or `BBOXCRS` is answered in that CRS. A spatial trim that selects no cell of the coverage returns `InvalidSubsetting`.

A trim returns every cell it touches, with the value and the NoData state of the coverage. A trim that is also reprojected has empty corners. They hold the NoData value of the band, or 0 when the band has none.

`SUBSET` axis labels resolve in three tiers: the spatial axes (`x`/`E`/`Long`/`Lon` and `y`/`N`/`Lat`) trim the grid; `phenomenonTime` slices against the coverage acquisition time; and any further named axis is treated as an additional dimension subset. When the layer has a readable registered multidimensional (Zarr) store, a single coordinate selection on a declared additional axis is served through the shared bounded slice reader as a native-CRS, nearest-neighbor grayscale PNG. Undeclared and duplicate axes return `InvalidAxisLabel`. The temporal aliases `time`, `date`, and `ansi` refer to the same axis for duplicate detection. Malformed subset expressions and out-of-range additional-dimension coordinates can return `InvalidSubsetting` before duplicate detection. Multi-coordinate trims, TIFF/JPEG output, reprojection, and advanced interpolation are rejected explicitly rather than falling back to the dimension-collapsed primary raster.

Two intentional divergences apply to the Zarr slice path (they are covered by dedicated adapter tests):

- **Spatial trims are clamped, not required to be contained.** An over-extent spatial trim is clamped to the intersection with the coverage extent before the read — matching the plain `IRasterStore` GetCoverage path (and CITE) — so a client that echoes the DescribeCoverage-advertised extent round-trips even when float rounding places it a hair outside the Zarr metadata extent. Only an empty intersection yields `InvalidSubsetting`, mirroring temporal subsetting.
- **`RANGESUBSET` band selection is rejected, not applied.** The slice path renders a single-band grayscale PNG from one range field, so a `RANGESUBSET` selection returns `OperationNotSupported` (locator `RANGESUBSET`) rather than silently returning the primary-variable render. Full multi-band Zarr composition is a non-goal.

All WCS 2.0.1 coverage exports are limited to 4096 pixels per axis and 16,777,216 pixels overall, including native grids, spatial windows, and every scaling operator. Oversized requests return `InvalidParameterValue` before the raster or slice provider reads the output. The locator names the supplied scaling operator (`SCALESIZE`, `SCALEFACTOR`, `SCALEAXES`, or `SCALEEXTENT`), or `COVERAGEID` when no scaling operator was supplied. Select a smaller native-CRS spatial window or down-scale the coverage to stay within the limits.

Scaling operators name only the `x` and `y` grid axes (with their `E`/`Long`/`Lon` and `N`/`Lat` aliases); any other axis returns `ScaleAxisUndefined`, locator the scaling operator. `SCALESIZE` with one axis keeps the size of the other. `SCALEEXTENT` intervals use `x(low:high)`; `x(low,high)` is accepted as well.

> Open `https://server.example.com/rest/services/0/ImageServer/WCS?SERVICE=WCS&VERSION=2.0.1&REQUEST=GetCoverage&COVERAGEID=0&FORMAT=image/tiff&SUBSET=Long(-122.4,-122.3)&SUBSET=Lat(37.7,37.8)` in a browser.

### WCS authorization

WCS metadata and coverage reads honor scoped API key read grants against the
resolved service and resource names. For a service named `imagery`,
`read:imagery`, `read:imagery/*`, and `read:*` permit reads within that service.
A grant such as `read:imagery/elevation` exposes only the matching published
coverage in capabilities and authorizes only that coverage's description and
bytes. The direct layer route resolves the owning coverage service before
checking the same grant.

Wrong-target and write-only keys remain forbidden, including on otherwise
anonymous services. Tenant restrictions apply to services, resources, and
publications before scoped grants. Ordinary user role policies remain in force;
authorization failures retain WCS XML exception responses.

### Connecting desktop GIS clients

Add the WCS server connection with
`https://server.example.com/ogc/wcs/{serviceId}`, not the `/ogc/services/{serviceId}/wcs`
form. Over HTTPS, some desktop GIS clients that Honua works with read a URL containing `/services/{name}/` as a GeoServices REST
Server site. It probes discovery resources such as `{root}/rest/info` and
`{root}/rest/services/`, and when those are not GeoServices REST server resources it fails with
`ERROR 999999`. The `/ogc/wcs/{serviceId}` form serves the same service, access policy
and bytes, and its `GetCapabilities` advertises operation URLs in the same form, so the client
never re-enters the `/services/` shape.

## WMTS operations

WMTS is **Preview in 2026.1**, including its OGC, MapServer and ImageServer
routes (the 2026-10-24 ruling promoted the ImageServer REST surface to GA but
left WMTS Preview). Conformance results below describe tested behavior; non-security parity work is
deferred to release/2027.1.

| Operation | Notes |
| --- | --- |
| `GetCapabilities` | KVP and RESTful (`.../WMTS/1.0.0/WMTSCapabilities.xml` style paths via `{**restPath}`). Advertises the reserved built-in gridsets (`WebMercatorQuad`, `WorldCRS84Quad`) plus any operator-defined custom or opted-in catalogue gridsets from the `TileMatrixSets` configuration section ([Tile matrix sets](../configuration/tile-matrix-sets.md)), with per-layer links. `TopLeftCorner` follows the advertised CRS axis order (CRS84 is longitude/latitude; geographic EPSG identifiers are latitude/longitude) and preserves configured origin precision. |
| `GetTile` | `LAYER`, `STYLE`, `TILEMATRIXSET`, `TILEMATRIX`, `TILEROW`, `TILECOL`, `FORMAT`, optional `TIME` (temporal layers) and `ELEVATION` (elevation-aware layers); serves built-in and custom gridsets. RESTful tile paths also supported. |
| `GetFeatureInfo` | Tile-coordinate identify with `I`/`J` and `INFOFORMAT`; resolves the requested gridset through the same `ITileMatrixSetRegistry` as `GetTile`, so the built-in `WebMercatorQuad`/`WorldCRS84Quad` gridsets and operator-defined custom gridsets are supported. The clicked pixel is mapped to a world coordinate using the gridset's own origin, cell size and matrix dimensions (WebMercatorQuad stays byte-identical to before); unsupported gridsets are rejected with `InvalidParameterValue`. |

> Open `https://server.example.com/ogc/services/roads/wmts?SERVICE=WMTS&VERSION=1.0.0&REQUEST=GetTile&LAYER=roads:centerlines&STYLE=default&TILEMATRIXSET=WebMercatorQuad&TILEMATRIX=12&TILEROW=1586&TILECOL=655&FORMAT=image/png` in a browser.

WMTS GetTile and GetFeatureInfo ignore unknown KVP parameters, including
unadvertised `TIME` and `ELEVATION` dimensions. Known parameters and advertised
dimension values remain validated. This permits client extras such as QGIS's
`SLD_VERSION` and `TRANSPARENT` on a legend tile request without rejecting the
tile. See [WMTS 1.0 sections 7.2.2.2 and 7.3.2.2](https://docs.ogc.org/is/07-057r7/07-057r7.pdf).

### WMTS GetFeatureInfo JSON

`INFOFORMAT=application/json` and the advertised RESTful `.json` feature-info
template return the same GeoJSON representation described for WMS above:
`FeatureCollection`, `Feature`, `properties` and `geometry: null`. Visible
attribute values preserve JSON numbers, booleans, strings and nulls. Empty
results have an empty `features` array; internal attributes are excluded.
The `layer` and `attributes` foreign members remain available.

This corrects the earlier WMTS `FeatureInfoResponse` envelope and string-only
attribute values, which stock QGIS could not read in its Feature identify
format. Consumers of the earlier envelope must accept `FeatureCollection` and
typed values. The `text/plain` / `.txt` representation is unchanged, including
an empty value after `=` for NULL. This JSON compatibility behavior is separate
from the WMTS core conformance results and Preview release status.

## Declaring WMS and WMTS dimensions

A layer can advertise dimensions such as elevation, time or a named scenario.
You declare them on the layer's catalog resource, under `extensions.wms` and
`extensions.wmts`. The server advertises what you declare in GetCapabilities.
It does not check the declaration against the data.

```json
{
  "extensions": {
    "wms": {
      "dimensions": [
        {
          "name": "elevation",
          "units": "CRS:88",
          "unitSymbol": "m",
          "nearestValue": true,
          "default": "500",
          "extent": "500,490,480"
        }
      ]
    },
    "wmts": {
      "queryable": true,
      "dimensions": [
        {
          "identifier": "elevation",
          "values": ["100", "200", "300"],
          "default": "100",
          "supportsCurrent": true,
          "current": "300"
        }
      ]
    }
  }
}
```

| Key | Fields |
| --- | --- |
| `extensions.wms.dimensions[]` | `name` (required), `units`, `extent`, and optional `unitSymbol`, `multipleValues`, `nearestValue`, `default`, `current`. |
| `extensions.wmts.dimensions[]` | `identifier` (required), `values` (required, at least one), and optional `default`, `supportsCurrent`, `current`. |
| `extensions.wmts.queryable` | `false` turns off WMTS GetFeatureInfo for the layer and removes its feature-info formats from GetCapabilities. Default `true`. |

Rules to know:

- An entry without a `name` (WMS) or without an `identifier` and `values` (WMTS)
  is ignored. Malformed metadata never fails a request.
- A WMS layer that declares a `time` dimension owns it. The server does not add
  a time dimension computed from the data for that layer. Other layers in the
  same request are still filtered by `TIME`.
- A declared WMS dimension describes the one state that the layer shows, which is
  its `default`. A request that omits the dimension gets the default, and the
  response has a `Warning: 99 Default value used` header that names the value.
- With `"nearestValue": true`, a request for any other number or time also gets the
  default, with a `Warning: 99 Nearest value used` header. A list or a range needs
  `"multipleValues": true` as well. `current` needs a declared `"current": "1"`.
- Any other value is refused with `InvalidDimensionValue`.
- Give each WMS dimension a `default`. Without one, a request that omits the
  dimension is refused with `MissingDimensionValue`, and the only value accepted is
  the whole `extent`.
- WMS 1.1.1 advertises a dimension named `elevation` with the units
  `EPSG:5703`. WMS 1.3.0 advertises the `units` you declare.
- A WMTS layer with declared dimensions advertises those instead of a time
  dimension computed from the data. Requested values are checked against
  `values`. Give each dimension a `default`, because a request that omits a
  dimension without one is rejected with `MissingParameterValue`.
- The WMTS identifier `time` is reserved for the dimension computed from the
  data. A declared entry with that identifier is ignored.

A layer in the legacy layer catalog takes the same `wms` and `wmts` objects as
top-level keys of its layer `metadata` JSON.

## Declaring a WFS application schema

By default every WFS feature type is in its service namespace
(`<service>`, `http://honua.io/wfs/<service>`) and its schema is generated
from the layer's fields. A layer that must follow an application schema defined elsewhere
declares that under `extensions.wfs` on its catalog resource.

```json
{
  "extensions": {
    "wfs": {
      "namespace": { "prefix": "ex", "uri": "https://example.org/schemas/roads" },
      "legacyEncoding": {
        "omitNullProperties": true,
        "geometryAfterAttributes": true,
        "hiddenFields": ["objectid"],
        "gmlFields": ["pointProperty"],
        "wfs10Schema": "<?xml version=\"1.0\"?><xsd:schema ...>...</xsd:schema>",
        "wfs10BoundedBy": { "srsName": "EPSG:32615", "coordinates": "500000,500000 500100,500100" }
      }
    }
  }
}
```

| Key | Effect |
| --- | --- |
| `namespace.prefix`, `namespace.uri` | The XML namespace of the feature type in WFS 1.0, 1.1 and 2.0. Both are required. |
| `legacyEncoding.omitNullProperties` | WFS 1.0 and 1.1 leave out a nullable property that has no value. |
| `legacyEncoding.geometryAfterAttributes` | WFS 1.0 and 1.1 write the geometry after the attributes instead of before them. |
| `legacyEncoding.hiddenFields` | Fields that WFS 1.0 and 1.1 do not write. |
| `legacyEncoding.gmlFields` | Fields that WFS 1.0 and 1.1 write in the GML namespace, such as `gml:pointProperty`. |
| `legacyEncoding.wfs10Schema` | The schema document that WFS 1.0 DescribeFeatureType returns for the feature type. |
| `legacyEncoding.wfs10BoundedBy` | A fixed `gml:boundedBy` box that WFS 1.0 writes on every feature. |

Rules to know:

- The server does not check the declaration against the data or against the
  schema document. You are responsible for keeping them consistent.
- A prefix must be a valid XML name. The prefixes `honua`, `xml`, `xmlns`,
  `xsi`, `xsd`, `xs`, `xlink`, `wfs`, `gml`, `ogc`, `ows` and `fes` cannot be
  declared. A namespace with an unusable prefix or a URI without a scheme
  is ignored, and the feature type stays in its service namespace.
- A prefix names one namespace and a namespace has one prefix. When two layers
  visible to a caller disagree, the layer whose publication identifier sorts
  first keeps its declaration and the other stays in its service namespace. The
  server namespace `http://honua.io/wfs` cannot be declared.
- `hiddenFields` does not hide the geometry and does not change the schema the
  server generates for WFS 1.1 and 2.0.
- A WFS 1.0 DescribeFeatureType response is one schema document. When a request
  selects feature types with different declared documents, the server returns
  the one whose namespace URI sorts first.
- Malformed metadata never fails a request. A member with the wrong type is
  ignored.

A layer in the legacy layer catalog takes the same `wfs` object as a top-level
key of its layer `metadata` JSON.

## Conformance

The published classic-service profiles pass in full: WMS 1.1.1/1.3 (127/127 and 216/216), WFS 1.0/1.1/2.0 `basic` (162/162, 39/39 and 167/167), the separate WFS 2.0 Transactional profile (25/25), WCS 2.0 (82/82), and WMTS 1.0 (60/60). The passing counts cover the built-in gridsets and parameters; custom-gridset and elevation-dimension behaviour is additive and CITE-neutral (re-validation pending). Authoritative status and receipt: [API standards summary](../compatibility/ogc-conformance.md) and [cite-status.md](../../cite-status.md).

## Guides that use this

- [Connect from QGIS](../../guides/connect/qgis.md)
- [Migrate from GeoServer](../../guides/migrate/from-geoserver.md)
- [Publish rasters](../../guides/publish/publish-rasters.md)
- [GeoTIFF 1.1 CITE applicability](geotiff11-cite-applicability.md)

Esri, ArcGIS, and the Esri product names used here are trademarks, registered trademarks, or service
marks of Esri in the United States and other countries. They identify the products Honua is compatible
with; Honua is not affiliated with, sponsored by, or endorsed by Esri.
