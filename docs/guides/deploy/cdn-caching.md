---
type: guide
title: "Cache behind a CDN"
description: "What Honua lets a CDN store, for how long, how to change it for one layer or in an emergency, and when the CDN is told that content changed."
---
# Cache behind a CDN

On the supported AWS deployment CloudFront sits in front of the service. Honua decides what the CDN may store: every response carries a `Cache-Control` header, and the CDN is configured to follow it.

**Prerequisites:** A running deployment behind CloudFront, and access to its environment variables.

## What is cached

A response is public only when the route is a read of public content, the request is anonymous, and the layer allows anonymous access. Everything else is not shared (`private, no-store`, or `private, must-revalidate` on ETag-enabled read routes such as spatial feature queries) and is never stored by the CDN.

| Response | Browser keeps it | CDN keeps it | Notes |
| --- | --- | --- | --- |
| Tile of a public layer | 60 s | 300 s | May be served stale for 60 s while it is refreshed, and for a day if the service is unreachable |
| Tile of a public layer requested at its current generation | 60 s | 1 day | See [Generation-addressed tiles](#generation-addressed-tiles) |
| Feature query on a public layer | 0 s (revalidates) | 30 s | May be served stale for 30 s while it is refreshed, and for a day if the service is unreachable |
| Capabilities and metadata documents, TileJSON, layer styles (`/api/styles/{layerId}.json`) and their glyphs (`/api/styles/glyphs/*`), VectorTileServer style, sprites, glyphs and tilemap | 30 s | 60 s | OGC API Styles (`/ogc/styles/*`) are not shared |
| Scene assets of a public scene | 60 s | 300 s | The scene's own cache setting replaces these values |
| Anything requested with a credential, a secured layer, admin routes, edits | never | never | `private, no-store`. VectorTileServer sprites, glyphs and tilemap hold no layer data, so an anonymous request for them is shared for every service |
| Errors | never | never | `private, no-store` |

WMS and WMTS key-value requests, OGC API Maps, OGC API Styles (`/ogc/styles/*`), static map images, exports, imported tile packages, and feature queries by an arbitrary extent or spatial predicate are not shared in this release (spatial feature queries return `private, must-revalidate`).

A request counts as credentialed when it carries any of: the `Authorization`, `X-API-Key`, `X-Esri-Authorization`, `X-Honua-Embed-Key`, `X-Honua-Token`, `X-Honua-Tenant` or `X-Honua-Job-Id` header, a forwarded client certificate, an admin session cookie, or a `token` or `key` query parameter.

## When the CDN is told that content changed

| Change | What is invalidated | When |
| --- | --- | --- |
| A new release starts, or a release is rolled back | Everything | When the first task of that release starts; if the CDN refuses, when the next task starts. On ECS, again after the [deployment settles](#purge-after-an-ecs-deployment-settles) |
| A layer or service is published, unpublished, enabled, disabled, secured or made public | Everything | Before the admin request returns |
| A scene is published, replaced, unpublished, secured or made public | With cache tags, that scene's assets, its SceneServer and the GeoServices directory; without them, everything | Before the admin request returns |
| A style or a read policy changes | Everything | Before the admin request returns |
| An operator invalidates the cache | Everything | Before the admin request returns |
| Data is edited through Honua | That layer's tiles, the OGC API surfaces, and the GeoServices responses of its service | At once for the first edit, then at most once every 30 seconds across all tasks (5 seconds while an emergency setting is on) |

If you edit a table outside Honua, with a desktop GIS or a load script, the server does not see the change. Tiles and queries refresh after the layer's cache lifetime, or immediately when you invalidate the layer's cache.

On several tasks, the tasks share one lease per invalidated tag or path in the database, so whichever task edits first sends the invalidation; an edit on another task during that window is sent shortly after the window ends instead of at once.

Edit purges also share one monthly counter in the database (`SharedCache__PurgeBudget__MonthlyEditSubmissions`, default 1000; set it to 0 to disable the cap). The counter is the number of edit purges sent, not the number of edits, so a burst inside the 30 second window still counts as one. When the count is reached, further edit purges pause until the next UTC month and cached edits expire with their lifetime. Access changes, an operator invalidation and a release still purge. The same response header is `budget` on a request whose edit purge was paused. Each admitted edit purge adds `SharedCache__PurgeBudget__EstimatedCostPerSubmission` (default 0, an operator-supplied unit cost) to that month's spend estimate. While the budget is spent, the operations view reports the finding `cdn-purge-budget`. If the counter cannot be read, the edit purge is sent anyway.

CloudFront limits how many invalidations may be in progress. When it is busy the service retries for up to 17 seconds; when many layers are edited in the same 30 seconds it invalidates everything once instead of naming each layer.

An admin request that told the CDN carries the response header `Honua-Cdn-Invalidation: submitted`, or `failed` when CloudFront refused. An edit request whose purge was paused by the monthly cap carries `budget`. A failure never undoes the change and never blocks a rollback; a release operation records it in the operation's warnings. Until the invalidation is repeated, cached responses expire with their lifetime; while cache tags are on, a failed edit purge is retried (see below).

Every invalidation is logged once as a purge record (event 10311): the reason (`admin`, `edit`, `release` or `operation`), the change it belongs to, the task that sent it, the CloudFront outcome and invalidation id, and the paths. For an admin change, the change is the `X-Correlation-ID` returned to the admin request, so you can find the purge a given change caused.

## Generation-addressed tiles

The tile addresses Honua advertises for a layer stored in Honua's managed feature table carry the layer's generation as a `g` query parameter: the VectorTileServer service document (`tiles`), its style (`resources/styles/root.json`), the layer's TileJSON (`/tiles/{layerId}/tile.json`) and the layer's style (`/api/styles/{layerId}.json`). The generation is the catalog revision and the layer's latest change, so an edit through Honua, or any catalog change, gives clients new tile addresses as soon as they reload the document; tiles stored under the old addresses are never served for the new ones, whether or not a purge has reached the CDN yet.

With cache tags on, a tile requested at the layer's current generation is a purge-backed response: under the conditions listed in [Longer lifetimes for layers written only through Honua](#longer-lifetimes-for-layers-written-only-through-honua), whether or not the layer is listed there, the CDN keeps it for a day (`SharedCache__GenerationTile__SharedMaxAgeSeconds`, default 86400; `SharedCache__GenerationTile__MaxAgeSeconds` keeps the browser lifetime at 60 s). A map that is already open keeps requesting the addresses it loaded, so the purge, not the new address, is what refreshes it. A tile requested at any other generation, or with none, or while purges do not reach the CDN, keeps the ordinary tile lifetime, and no in-process cache stores a tile sent with the long lifetime.

Layers published from a source table have no complete change history (other software can write the table), so their tile addresses carry no generation and keep the ordinary lifetimes. Per-layer, per-tileset and emergency lifetimes win over the generation lifetime.

## Longer lifetimes for layers written only through Honua

When every write to a layer goes through Honua, each edit reaches the CDN as a tag purge, so the CDN can keep that layer's public responses much longer. List those layers, and the CDN keeps their tiles for a day and their feature queries for 5 minutes; browser lifetimes do not change:

```bash
SharedCache__PurgeBacked__Layers__0=parcels/3
SharedCache__PurgeBacked__Layers__1=roads/1
# or, when no table behind any layer is written outside Honua:
SharedCache__PurgeBacked__AllLayers=true
```

`SharedCache__PurgeBacked__Tile__SharedMaxAgeSeconds` (default 86400) and `SharedCache__PurgeBacked__FeatureQuery__SharedMaxAgeSeconds` (default 300) change the lengths. Do not list a layer whose table is also written by a desktop GIS, a load script or another application, unless that writer records its changes through external edit tracking (`ExternalEdits__Enabled`); otherwise nothing purges its responses and they stay stale for the full lifetime. `AllLayers` also covers layers served from read-only or federated sources, whose data changes outside Honua by definition: if you publish any, list layers instead.

A response gets the longer lifetime only while an edit would reach the CDN:

- a CloudFront distribution and `SharedCache__CacheTagHeader` are configured;
- at least 10% of the monthly edit-purge budget is left (rounded up), so the rest can still purge what was stored with a long lifetime;
- no purge from any task failed or stayed busy in the last 15 minutes, and the task whose purges fail has delivered one since;
- the layer has no emergency, per-layer or per-tileset lifetime, which win;
- the response names one layer, and was rendered for this request rather than replayed from the task's memory.

Each task reads the shared budget and failure state at most once a minute; if it cannot, or its last reading is more than 3 minutes old, responses get the ordinary lifetime from the table above. A response with the longer lifetime is not stored in the task's output cache, because another task's edit cannot reach that copy and replaying it after the purge would put the old response back in the CDN for the whole lifetime. A feature query may still be kept in a task's query cache, but a reply from that cache leaves with the ordinary lifetime.

Purges carry more weight with these lifetimes, and generation-addressed tiles get them whenever cache tags are on, so while cache tags are on:

- a failed edit purge is sent again after 5, 10, 20 and 40 minutes, then hourly, until every copy it should have removed has expired (counted from the latest edit of that layer); each attempt counts against the monthly budget;
- every sent purge, including an operator invalidation, is repeated once a minute later, for a response rendered from the state before the change that reached the CDN after the first purge. Edit purge tags cover whole scopes, so this roughly doubles the edit purges counted against the monthly budget;
- a task that stops sends the purges it is still holding, within 10 seconds (event 10319 names any it could not send). A task that crashes cannot: after an unplanned task loss, invalidate the affected layers' caches.

An operator invalidation that answers `Honua-Cdn-Invalidation: failed` is not retried: repeat it.

When you remove a layer from the list, or turn off cache tags or the CDN configuration, copies already stored keep their long lifetime. Invalidate the cache once afterwards (the operator cache purge invalidates everything at the CDN).

## The server's own cache on several tasks

Pro editions also keep cached metadata, tiles and styles in each task's memory. Each entry is keyed by the configuration generation, a number every configuration change advances in PostgreSQL. Each task reads it once per poll interval (`ConfigurationGeneration__PollInterval`, default `00:00:01`), so after a change on any task every other task stops replaying its entries within one interval. Writes and admin requests read the generation before they run. An entry for a layer, service, collection or scene is stored only after its access check allowed an anonymous caller, and no entry lives longer than the CDN lifetime of its response, so a task never hands the CDN an older copy after a purge.

The task's cache also keeps a lifetime for each output-cache policy, set as a duration under `OutputCache` (for example `OutputCache__MvtTile=00:10:00`, `OutputCache__TileJson=00:05:00` or `OutputCache__SceneTileAsset=00:30:00`); the CDN lifetime above still caps it. Scene responses are the exception: their `OutputCache__SceneTilesetMetadata` and `OutputCache__SceneTileAsset` values are also the browser and CDN lifetime in their `Cache-Control`, unless the scene's own cache setting replaces them. Every value must be a positive duration on every edition: a zero or negative value stops the service at startup with an `OutputCache:<name> must be a positive duration` error. There is no switch to turn off one policy: a CDN lifetime of 0 (for example `SharedCache__Tile__SharedMaxAgeSeconds=0`) keeps that whole response class out of both the task's cache and the CDN, except where a scene, tileset, layer or emergency lifetime replaces it; to stop caching one scene, set its own cache setting to no-store.

The exported `Honua` meter includes these origin cache instruments:

| Instrument | Dimensions | Meaning |
| --- | --- | --- |
| `honua_shared_cache_output_requests_total` | `cache_class`, `outcome` | One hit, miss, or bypass per response on a declared cache route. |
| `honua_shared_cache_purge_requests_total` | `reason`, `scope`, `outcome` | One logical CDN submission per batch, after bounded retries. |
| `honua_shared_cache_purge_duration_seconds` | `reason`, `scope`, `outcome` | Submission duration, including retries. |

Purge outcomes include submitted, failed, busy, budget, and canceled; an unconfigured CDN emits no purge measurements. `budget` means the monthly edit-purge cap paused that submission. A submitted purge is accepted by the provider; its completion is asynchronous. Scope is `all`, `tags`, or `paths`. Dimensions never include resource names, paths, tenant identifiers, or change IDs. Use purge records to investigate a specific change. These counters describe the origin cache and submissions; CDN edge hit ratios come from distribution telemetry.

Responses on cached routes carry an RFC 9211 `Cache-Status` header for this cache:

| Value | Meaning |
| --- | --- |
| `Honua; hit; ttl=240; detail="revision=..."` | Replayed from the task's cache; the entry lives up to 240 s more (a shorter per-tileset lifetime is not known on a replay) |
| `Honua; fwd=miss; detail="revision=..."` | Rendered for this request |
| `Honua; fwd=bypass` | Not looked up: the request carries a credential, is signed in, is not a plain GET, or the cache is not available in this edition |

The revision is the catalog revision the response was keyed by; two tasks that answer with different revisions have not both seen the latest change yet.

## Steps

1. Tell the service which distribution to invalidate. Without this setting nothing is invalidated and lifetimes are the only control.

```bash
SharedCache__CloudFront__DistributionId=E2EXAMPLE123
```

The task role needs `cloudfront:CreateInvalidation` on that distribution only.

2. Change a product default if your data changes faster or slower than the defaults assume.

```bash
SharedCache__Tile__MaxAgeSeconds=60
SharedCache__Tile__SharedMaxAgeSeconds=300
SharedCache__FeatureQuery__SharedMaxAgeSeconds=30
SharedCache__MetadataDocument__SharedMaxAgeSeconds=60
```

3. Give one layer its own lifetime. Layers are named `{serviceId}/{layerId}`, as in `/rest/services/{serviceId}/FeatureServer/{layerId}`; the name applies to that layer on every surface, including `/tiles` and OGC API Tiles. A layer bound to a table that is edited outside Honua should have a lifetime no longer than the staleness you accept.

Merge this fragment into the service's appsettings configuration. Keep the slash in `parcels/3`; a key containing `/` cannot be used as a Bash assignment name. Environment variables configured by the deployment take precedence over appsettings values.

```json
{
  "SharedCache": {
    "Layers": {
      "parcels/3": {
        "MaxAgeSeconds": 0,
        "SharedMaxAgeSeconds": 15
      }
    }
  }
}
```

4. In an emergency, shorten every public layer to 15 seconds at the CDN and 0 in the browser in one step. Stored per-layer lifetimes are not changed, and unsetting the value restores them.

```bash
SharedCache__Emergency__AllPublicLayers=true
```

To shorten only some layers, name them instead:

```bash
SharedCache__Emergency__Layers__0=parcels/3
SharedCache__Emergency__Layers__1=roads/1
```

5. Invalidate edits by cache tag. The AWS installer turns this on: it sets the header below on the service and names the same header in the CloudFront distribution's cache-tag configuration. On another deployment, set both yourself; tags only work when the distribution reads the header the service sends. Public responses then carry tags such as `honua-service:parcels`, `honua-layer:parcels/3` and `honua-scope:rest/services/parcels`, and an edit invalidates the scope tags instead of wildcard paths: the same responses, whatever the spelling of the address, without CloudFront's limit on wildcard invalidations.

Responses the CDN stored before tags were turned on carry none, and edits no longer reach them by path. After every task runs with the setting, invalidate everything once (the operator cache purge does this).

```bash
SharedCache__CacheTagHeader=x-amz-meta-cache-tag
```

## Verify

- Request a public tile without credentials and check that `Cache-Control` starts with `public, max-age=60, s-maxage=300`.
- Request the same tile with an API key and check that `Cache-Control` is `private, no-store`.
- Secure a layer, then request it anonymously through the CDN: the request is refused.
- With cache tags on, check that a public tile carries the tag header and that a request with an API key does not.
- Edit a feature of a managed layer, reload its TileJSON, and check that the `g` value in `tiles` changed and that a tile at the new value has `s-maxage=86400`.
- Request a public tile twice from the same task and check that `Cache-Status` goes from `Honua; fwd=miss` to `Honua; hit`.

## Troubleshoot

- **Everything is `private, no-store`.** The request carries a credential or names a tenant, or a development bypass identity is active. None of these is shared.
- **A change is not visible through the CDN.** Check the admin response for `Honua-Cdn-Invalidation: failed`, and the task role's permission on the distribution.
- **Edits made outside Honua are not visible.** Shorten the layer's lifetime, or invalidate the layer's cache after loading data.

## Purge after an ECS deployment settles

When the ops event queue is enabled, the server consumes ECS
`SERVICE_DEPLOYMENT_COMPLETED` events and performs a second CDN purge after the
replacement deployment settles. This removes responses that old tasks could
have cached after the release-change purge.

The service the server itself runs in is eligible without configuration; the server
reads its cluster and service name from the ECS task metadata. Configured ECS deploy
targets are eligible too. Their `aws.ecs.cluster` (name
or ARN) and canary or stable service must match the event, and so must
`aws.region` when it is set. Parameters are read as the deploy backend reads
them: values are trimmed, a blank value counts as unset, and the canary service
defaults to the target name.
The supported backends are `honua-aws-ecs-alb` and `honua-gitops-aws-ecs`.
The queue must receive ECS Deployment State Change events for these services,
and the server's task role must allow describing them. Unrelated events do not
cause a purge, and without a CDN no event does.

Before purging, the consumer checks the live service: the event's deployment is
primary, its rollout is complete, running tasks match the desired count, no tasks
are pending, and every older deployment has zero running and pending tasks.
A completion event that arrives before this state is visible stays retryable.
Events for an explicitly superseded deployment do not trigger a purge, nor does
a late event for a deployment ECS no longer lists once the current primary's
own purge is recorded.

Only completed deployments trigger this purge. When the ECS deployment circuit
breaker rolls a failed deployment back, no second purge runs: responses cached
from the failed tasks stay until their cache lifetime ends, and late events for
older deployments of that service retry until the next completed deployment is
recorded or the queue dead-letters them.

PostgreSQL coordinates consumers across tasks and records a successful purge in
`cdn_deployment_purges`. A task that finds another task already handling the
same service returns the event to the queue instead of waiting for it. Repeated deliveries of that deployment do not purge
again. Failed purges remain unrecorded and use the queue's retry and dead-letter
policy. If a process stops after submitting a purge but before committing its
record, retry can submit the purge again; purging is safe to repeat. The CDN
purge log carries the release change ID `deployment:<event-id>`. CDN propagation
still depends on the configured provider.
