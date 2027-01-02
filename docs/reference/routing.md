---
type: reference
title: "Routing and drive-time areas"
description: "The built-in routing service's description and drive-time (travel-time) areas: request and response shapes, limits, and how reachability is computed."
resource: "honua://capability/routing.solve"
---
# Routing and drive-time areas

The built-in routing service solves over the deployment's road network with pgRouting in the same
PostGIS database. Route, service-area, closest-facility, OD cost matrix and location-allocation
solves are served through the [GeoServices NAServer compatibility routes](protocols/geoservices-rest.md#naserver-network-analysis).
Drive-time areas have their own JSON routes under `/api/v1/routing`.

## Routes

| Method | Path | Purpose |
| --- | --- | --- |
| GET | `/api/v1/routing` | What the routing service computes for this caller, with its limits. |
| POST | `/api/v1/routing/travel-time-areas` | One polygon per time or distance limit: the area reachable from one origin. |

Both are anonymous. The solve needs the Pro `routing.solve` entitlement (`402` without it). The
capability manifest (`GET /api/v1/capabilities/manifest`) lists `routing.travel-time-areas` as
available only when the entitlement is active and the routing network can be solved; the
description reports the same in `travelTimeAreas.available` and lists `isochrone` in
`capabilities` only then.

## Description

| Field | Meaning |
| --- | --- |
| `provider` | Routing provider name, for example `pgrouting`. |
| `capabilities` | `["isochrone"]` when this caller can request drive-time areas, otherwise empty. |
| `travelTimeAreas.available` | The network is solvable and the entitlement is active. |
| `travelTimeAreas.entitlementKey` | `routing.solve`. |
| `travelTimeAreas.travelModes` | Travel modes the network dataset backs, for example `driving` and `walking`. |
| `travelTimeAreas.limitKinds` | `minutes` and `meters`. |
| `travelTimeAreas.maxLimits`, `maxMinutes`, `maxMeters` | Request bounds (below). |

## Drive-time area request

| Field | Meaning |
| --- | --- |
| `origin` | `{ "longitude": ..., "latitude": ... }` in WGS84. |
| `minutes` | Travel-time limits in minutes. Give `minutes` or `meters`, not both. |
| `meters` | Network-distance limits in meters. |
| `travelMode` | One of `travelModes`. Defaults to `driving` when the network backs it. |

The response lists `areas` in request order, each with its `minutes` or `meters` and a WGS84
GeoJSON `geometry`. `geometry` is `null` when fewer than three network vertices are reachable
within the limit, so no area can be drawn. `travelMode` echoes the mode solved.

## Limits

| Setting | Default | Bound |
| --- | --- | --- |
| `Routing:MaxTravelTimeAreaLimits` | 4 | Limits (polygons) per request. |
| `Routing:MaxTravelTimeAreaMinutes` | 60 | Largest minute limit. |
| `Routing:MaxTravelTimeAreaMeters` | 50000 | Largest meter limit. |

Limits must be distinct and above zero; a request outside the bounds returns `400`. Solves share
the routing service's concurrent-solve limiter, which answers `503` with `Retry-After` when it is
full, and under database pressure anonymous solves receive a retryable `503` like the other
analytics routes. A deployment without a solvable network (no pgRouting extension, no road
network tables, empty road network tables, or a network dataset not stored in WGS 84) returns `501`.

## Taking a road network out of service

Only a network dataset with status `active` is solved. Set the status to `disabled` or `building` with
`PUT /api/v1/admin/network-datasets/{id}`: drive-time areas then return `501`, and the NAServer routes answer
with error code `503`. This includes the dataset `default`. Without a registered `default` dataset the service solves over the
built-in tables `public.ways` and `public.ways_vertices_pgr`, so disable that dataset instead of deleting it.

A topology rebuild does not change the status: the network stays in service until the new topology is promoted.
While a network dataset, `default` included, is not active, topology edits
(`POST /api/v1/admin/network-datasets/{id}/generations/{generation}/edits`) return `404`, "Network dataset not found."

When the server cannot read the list of network datasets, it logs the failure and does not solve over another
network. Drive-time areas and routes then return a retryable `503` while the failure can pass, for example during a short
database outage, and the NAServer routes, layer descriptions and network analysis tools answer with an error. This includes the dataset `default`:
the built-in tables are used only when the list can be read and has no `default` dataset, or when the installation
has no such list. The NAServer routes, layer descriptions and tools answer with error code `503` when a registered
network dataset has no road network tables, for example on a database without pgRouting.

## Indexes on road network tables

Snapping and point barriers find the nearest vertex or edge with a GiST index on `the_geom::geography`.
The server adds that index to both tables when a network dataset is registered or changed, and to the
tables of a rebuilt topology. It skips partitioned tables and tables whose geometry column declares no SRID or
a projected one. It logs a warning when a table is over 64 MB or the index could not be built. Results are the
same without the index, but each search scans the whole table.

If the tables are created again, save the network dataset again. After such a warning, create the
index yourself; this form does not block writes:

```sql
CREATE INDEX CONCURRENTLY ON public.ways USING GIST ((the_geom::geography));
```

## How an area is computed

The origin snaps to the nearest network vertex. `pgr_drivingDistance` walks the network outward
from that vertex and returns every vertex whose cumulative cost is within the limit: the travel
profile's edge cost converted from minutes for `minutes`, or each edge's geodesic length in
meters for `meters`, keeping the profile's closed directions. The area is the concave hull of the
reachable vertices. An area is therefore an estimate of coverage: it follows the reachable
network, not parcel or building boundaries.
