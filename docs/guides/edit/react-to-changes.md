---
type: guide
title: "React to feature changes"
description: "Receive an event for every feature insert, update, and delete — pushed to your endpoint as a signed webhook or streamed live over WebSocket/SSE."
resource: "honua://capability/streaming.feature-subscriptions"
---
# React to feature changes

Receive an event for every feature insert, update, and delete — pushed to your endpoint as a signed webhook or streamed live over WebSocket/SSE.

**Prerequisites:** A writable layer (see [Edit features](edit-features.md)). Streaming is an Experimental surface and is disabled by default: every node delivers every committed change, including edits made directly in the database, because streams read the PostgreSQL change log. To use it, enable `Capabilities:Experimental:realtime.feature-streams:Enabled=true` in addition to the required license. Webhook configuration requires restart access to the server's environment; replay and session admin require an admin API key.

Every write — FeatureServer, OGC API Features, OData (including `$batch`), WFS 2.0 transactions, and gRPC `ApplyEdits` — publishes one normalized envelope: `eventId`, `timestamp`, `serviceId`, `layerId`, `objectId`, `operation` (`insert`|`update`|`delete`), `protocol`, `requestId`, plus geometry/attributes when available. Delivery is at-least-once on every channel; always dedupe on `eventId`.

## Steps

### 1. Configure a webhook destination

Webhooks are configured through server settings (environment variables), not the admin API:

```bash
FeatureChangeEvents__Webhook__Enabled=true
FeatureChangeEvents__Webhook__Url=https://hooks.example.com/honua
FeatureChangeEvents__Webhook__Secret=$WEBHOOK_HMAC_SECRET
FeatureChangeEvents__Webhook__MaxAttempts=5
```

The URL must be HTTPS, carry no embedded credentials, and resolve to a public address. Startup validation rejects malformed URLs, embedded credentials, localhost names and private or reserved IP literals. Delivery resolves hostnames and rejects private, loopback or unresolvable destinations. Retries use exponential backoff (`InitialBackoffMs`/`MaxBackoffMs`/`RequestTimeoutSeconds` tune it). Events go out in order. If an event still fails after the last attempt with a server error, `408`, `429`, `401`, `403`, `404`, `405`, `410`, a redirect (redirects are never followed) or a connection error, the server keeps it and tries again, waiting twice as long after each failed round, up to 5 minutes. Later events wait behind it, so a receiver that is rotating its secret or redeploying loses nothing. After six failed rounds on the same event the operator gets an ops notice. If your endpoint refuses the payload itself with any other `4xx` (such as `400`, `409`, `413` or `422`), the server logs the event id (warning `9109`), raises an ops notice and moves on to the next event. Re-read skipped events from `GET /api/v1/admin/feature-events/replay`.

### 2. Verify webhook signatures in your receiver

Each delivery carries `X-Honua-Event-Id`, `X-Honua-Event-Timestamp` (unix seconds), `Idempotency-Key` (= the event id), and `X-Honua-Signature: sha256=<hex>` — an HMAC-SHA256 of `<timestamp>.<raw-json-body>` using your configured secret:

```bash
printf '%s.%s' "$TIMESTAMP" "$RAW_BODY" | openssl dgst -sha256 -hmac "$WEBHOOK_HMAC_SECRET"
```

### 3. Stream over SSE

> Use `createHonuaServerRealtimeSubscription` from `@honua/sdk-js/realtime` and subscribe with `layerId: 0`; the SDK handles the SSE endpoint and event decoding.

SSE subscriptions are fixed by query parameters (`serviceId`, `layers`, `bbox`, `filter` CQL2, `datetime`) at connect time; each `feature-change` event's SSE `id:` is a cursor of the form `features:<generation>`, so `EventSource` reconnects resume automatically (or pass `cursor=` explicitly). A cursor without the `features:` prefix comes from an earlier server version: the stream sends a `reset` event with reason `cursor-epoch` and continues live, so resynchronize from a snapshot. Any other malformed cursor is rejected with `400`. A well-formed cursor older than the retained history gets a `reset` with reason `retention`, and one ahead of the current head gets reason `cursor-invalid`; both are followed by a replacement snapshot.

### 4. Stream over WebSocket with dynamic subscriptions

Connect a WebSocket to `GET /api/v1/streaming/features`, then send JSON control frames:

```json
{"type":"subscribe","subscriptionId":"alpha","layerId":0,"bbox":[-158,21,-157,22],"filter":"status = 'active'","cursor":"features:1234"}
```

One socket carries many subscriptions; the server answers with `status`, `heartbeat`, `error`, and `feature-change` frames, and `cursor` triggers replay of missed events before live delivery. Change frames include a numeric `cursor` for ordering and a namespaced `resumeCursor` such as `features:1234`; send `resumeCursor` back in a query or control frame to resume. Bare numeric inputs trigger the legacy cursor-epoch reset. The `subscribed` status frame of a live subscription without a `cursor` carries the position it starts after, as `cursor` and `resumeCursor`, so a client that is cut off before its first change can resume without a gap.

A connection receives only the subscriptions it asks for. A WebSocket whose query names no service or layer starts with no subscription, whatever the key's role, and a `cursor` in that query has no effect. To receive every layer, send a `subscribe` frame without `serviceId`, `layerId` and `layers`; an `unsubscribe` frame with the same `subscriptionId` ends it. Every-layer streams require admin access, so everyone else subscribes to explicit service or layer scopes: such a frame from a non-admin is refused with `{"type":"error","code":"invalid-subscription","message":"Unfiltered all-layer feature streams require admin access."}` on the open socket rather than an HTTP status.

### 5. Start from a baseline (snapshot-then-delta)

Add `mode=snapshot` (streamed framing) or `mode=snapshot-then-delta` (batched framing) to the SSE/WebSocket query string, or the same value to a WebSocket `subscribe` frame, to receive a complete baseline before any live mutation. The subscription must carry an explicit layer scope (`layers=`, or `layerId`/`layers` on the control frame).

Both framings share every semantic that matters — boundary cursor, replacement-snapshot reasons, truncation reporting, and delta resumption. Pick on baseline size:

- **`mode=snapshot`** streams the baseline as `snapshot-begin`, one `snapshot-feature` per matching feature, then `snapshot-end`. Each frame consumes one `sequence`, so neither side buffers a large baseline whole.
- **`mode=snapshot-then-delta`** batches the whole baseline into a single `snapshot` frame carrying a `features` array, consuming exactly one `sequence` — the vocabulary the `@honua/sdk-js` realtime client reduces natively.

Streamed framing:

```json
{"type":"snapshot-begin","snapshotId":"9f2…","subscriptionId":"alpha","sequence":0,"cursor":4821,"reason":"initial","layerIds":[0]}
{"type":"snapshot-feature","snapshotId":"9f2…","sequence":1,"cursor":4821,"layerId":0,"objectId":17,"geometry":{…},"geometryCrs":"EPSG:4326","attributes":{…}}
{"type":"snapshot-end","snapshotId":"9f2…","sequence":2,"cursor":4821,"resumeCursor":"features:4821","featureCount":1,"complete":true}
```

- **`sequence` is the subscription-local position.** It starts at 0 and advances by exactly one for every snapshot or delta frame this subscription admits, so it stays contiguous even though `cursor` skips values belonging to events your filter rejected. Use `sequence` for gap detection and send `resumeCursor` back for replay/resume.
- **`cursor` on the snapshot frames is the delta boundary.** It is captured before the baseline read starts, so no mutation can slip between the two. A mutation that commits just before the boundary can appear in both the baseline and the delta stream — delta envelopes carry the full post-mutation attributes, so applying them in `sequence` order over the baseline is idempotent.
- **`reason`** is `initial` for a fresh subscription, or `cursor-expired` / `cursor-invalid` when you reconnected with a `cursor` the server can no longer replay from. In those cases the server sends a **replacement snapshot** instead of silently continuing with deltas.
- **`complete: false`** means the baseline hit `FeatureStreaming__MaxSnapshotFeatures` (default 5000), `FeatureStreaming__MaxSnapshotScanRows` (default 20000), or `FeatureStreaming__MaxSnapshotBytes` (default 4 MiB). Do not treat a truncated baseline as authoritative state — narrow the subscription scope or raise the bounds. All three are advertised on `/api/v1/streaming/features/capabilities`, and the stream sends a terminating `status: error` frame naming which bound it hit. The byte budget is the one a large-geometry layer reaches first, and it is what keeps a baseline deliverable through a response path that buffers before returning (API gateways and serverless invoke responses are commonly capped at 6 MB).

- **An unservable snapshot is a typed problem, not a dead stream.** If a layer in the subscription scope has left the catalog, or its backing store will not accept the baseline read, the request is refused with an RFC 7807 `503` problem document naming the condition — before the stream is opened, since a committed stream can no longer carry a status code.
- **A layer published from your own source has no baseline.** The change log records edits to features Honua stores, not changes made to a table, view, query or file you published, or to data reached through a data connection. A snapshot subscription to such a layer is refused with a `400` problem document (an `invalid-subscription` error on a WebSocket `subscribe` frame). Query the layer instead.
- **On SSE, only `snapshot-end` carries an `id:`.** On WebSocket, completed `snapshot-end` and batched `snapshot` frames carry `resumeCursor`; incomplete baselines omit it. A baseline becomes a resumable cursor only once it is whole, so a connection that drops mid-baseline reconnects (via `Last-Event-ID`) into another snapshot rather than a delta tail with a half-applied baseline.
- **A replay-window gap ends the stream before the first post-gap delta is emitted.** Reconnect with the last complete cursor; snapshot mode then returns a replacement snapshot instead of letting a retention race leave stale state marked current.

Each advertised layer also carries `canCompleteBaseline`, separately from `canSubscribe`.
`false` means the layer is published from your own source, or a bounded probe found more
of the caller's visible feature IDs than the feature cap allows when capabilities were
read. `null` means unknown: fewer IDs were
found, the store returned an error, its shared one-second lookup budget expired, or
streaming is disabled. The probe reads at most 5001 IDs per layer and does not count
the whole dataset. It cannot establish that the byte budget fits, so the server
currently never emits `true`. This guidance concerns an unfiltered, single-layer
baseline; it does not reserve a snapshot or predict later edits. Always check the
actual baseline's `complete` value.

Reconnecting with a still-replayable `cursor` continues with deltas and no snapshot, so steady-state reconnects stay cheap.

Batched framing (`mode=snapshot-then-delta`) delivers the same baseline as one frame:

```json
{"type":"snapshot","snapshotId":"9f2…","subscriptionId":"alpha","sequence":0,"cursor":4821,"reason":"initial",
 "replace":true,"layerIds":[0],"featureCount":1,"complete":true,
 "features":[{"id":"17","sourceId":"places","layerId":0,"geometryCrs":"EPSG:4326",
              "feature":{"type":"Feature","id":"17","geometry":{…},"properties":{…}}}]}
```

`replace` is always `true` — a Honua baseline replaces the client's live set rather than merging into it. Each entry's `id` and `sourceId` match the delta envelope's `featureId` and `serviceId` exactly, so the baseline record and its later deltas key identically, and `geometry`/`properties` are always present (written even when null). The first delta continues at `sequence: 1`.

### 6. Drive a controlled mutation (conformance only)

Deployments that provision a dedicated conformance source advertise it in the `conformance` block of `/api/v1/streaming/features/capabilities`. It is **off by default**, and when off no caller can reach the mutation surface however authorized. It exists so a scheduled conformance runner can produce a correlated mutation on a live deployment without ever touching demo or user records.

> Use the [API explorer](../../reference/openapi-and-explorer.md) for `POST /api/v1/streaming/conformance/runs`.

The workflow is three requests, and the third belongs in a `finally` block:

1. **Lease a run.** `POST /api/v1/streaming/conformance/runs` with an optional `clientLabel`, `expectedDeploymentRevision`, and `expectedServiceId`. A supplied expectation that does not match this deployment answers `409` rather than running against the wrong target. The response carries `runId`, a one-time `runToken`, the `runMarker` written to your records, the `serviceId`/`layerId`/`runIdField` in play, `expiresAt`, and `baselineDigest`.
2. **Mutate.** `POST /api/v1/streaming/conformance/runs/{runId}/mutations` with `{"operation":"insert","label":"nightly"}`, carrying the run token in `X-Honua-Conformance-Run-Token`. `touch` rewrites a record with its current values: the state does not change but the canonical edit pipeline still publishes an event, so two subscriptions opened at different times observe the same baseline and the same mutation.
3. **Release.** `DELETE /api/v1/streaming/conformance/runs/{runId}` with the same token. The response reports `deletedRecords`, the post-cleanup `baselineDigest`, and `baselineRestored`.

- Operations are `insert`, `update`, `touch`, and `delete`. All but `insert` take the `objectId` of a record **this run owns**; anything else answers `404`.
- Ownership is re-read from the record's stored `runIdField` marker before every mutation and every delete, so two concurrent runs cannot claim or destroy each other's records even holding the same credential.
- The `baselineDigest` covers every record no run owns. A cleanup digest equal to the lease digest proves the run left the source exactly as it found it.
- A run that never releases is swept once its lease TTL expires — the marker carries its own deadline, so the sweep works after the runner process dies.
- `POST /api/v1/admin/streaming/conformance/reset` (admin) drops every lease and deletes every controlled record.

### 7. Replay missed events (recovery)

> Use the [API explorer](../../reference/openapi-and-explorer.md) for `GET /api/v1/admin/feature-events/replay?limit=100`.

Page with `cursor` (and optional `from`/`to` ISO 8601 bounds, `limit` 1–1000): process each event idempotently, persist the returned `NextCursor`, repeat while `HasMore=true` (this admin payload uses PascalCase property names: `Events`, `NextCursor`, `HasMore`). Events are read from the PostgreSQL change log, which every edit writes in its own transaction. Admin replay reads the retained change rows after the supplied numeric cursor; it does not enforce the live stream resume window. Live SSE and WebSocket subscriptions apply `Realtime__Retention__features` (default 24 hours) and `Realtime__ResumeMaxEvents` (default 10000) when deciding whether to resume or require a new snapshot. Admin recovery cannot retrieve change rows that have been pruned.

A full administrator receives every recorded change. Any other admin key receives the changes of the layers its `read:` grants cover, with those layers' filters, row-level security and field masks applied, so pair `admin:read` with the grants the consumer needs. A change is delivered when the key can read every dataset it can belong to. The cursor follows the changes of those layers. A page can hold fewer events than `limit`, or none, while `HasMore` is still true: keep following `NextCursor`. An update that moves a row outside the layer's filter is left out, so refresh from a layer query when you need to detect rows that left. Changes to a layer whose row rule cannot be applied to events, such as a row-level security area, are left out, and a key with no other readable layer gets `403`.

### 8. Manage live sessions (admin)

> Use the [API explorer](../../reference/openapi-and-explorer.md) for `GET /api/v1/admin/streaming/features/sessions`.

`DELETE /api/v1/admin/streaming/features/sessions/{sessionId}` force-disconnects one.

### 9. Bound concurrent sessions

`FeatureStreaming__MaxConcurrentSessions` limits simultaneous SSE and WebSocket
connections per effective tenant on each server process. All principals in a tenant
share that tenant's limit. When tenancy is disabled or there is no effective tenant,
the limit applies per authenticated principal, using the same scheme- and
issuer-qualified identity as other security boundaries. Anonymous connections are
limited per client address by `FeatureStreaming__MaxAnonymousSessionsPerClient`
(default 64; an IPv6 /64 counts as one client), and all anonymous clients together
share one `MaxConcurrentSessions` allowance, separate from any tenant's. Client
addresses come from forwarded-header processing: behind a proxy, configure it so
the server sees the viewer, or many viewers share one address and its allowance.
`FeatureStreaming__MaxNodeSessions` (default 2048) caps every partition together on
one node. Changing `clientLabel`, transport, or subscription count does not
create additional capacity.

A full partition receives HTTP `503` and a problem document describing the session
limit before the SSE stream or WebSocket handshake opens. Disconnecting a session
returns capacity only to its own partition. The node cap is per server process;
none of these limits is a distributed cluster quota. The streaming health check retains
the total active-session count and reports saturation using the largest partition,
the anonymous total and the node total, without exposing tenant, principal or client
identifiers.

## Verify

> Open `/api/v1/streaming/features/capabilities` in a browser.

```json
{ "enabled": true, "transports": ["websocket", "sse"],
  "modes": ["delta", "snapshot", "snapshot-then-delta"], "subscriptionSequence": true,
  "serverVersion": "1.0.0", "deploymentRevision": "sha256:…", "serverRevision": "sha256:…",
  "deploymentRevisionSource": "image-digest",
  "conformance": { "enabled": false },
  "replaySupported": true, "layers": [ { "layerId": 0, "canSubscribe": true } ] }
```

Then insert a feature in another terminal ([Edit features](edit-features.md)) and watch the `feature-change` event arrive on your open SSE stream.

## Troubleshoot

| Symptom | Fix |
|---|---|
| `404` with `type: honua:capability-experimental-disabled` on `/api/v1/streaming/features/*` or, for admin callers, `/api/v1/admin/streaming/features/sessions` | The experimental capability is off (the default). Set `Capabilities:Experimental:realtime.feature-streams:Enabled=true` and restart. (`POST /api/v1/streaming/conformance/runs` is gated separately by conformance configuration and returns `401` anonymous / `403` admin when unconfigured; see below.) |
| `403` before the stream connects | Community edition fails closed; streaming needs Pro or Enterprise. Capabilities reports `enabled=false`. |
| `401` or `403` on an unfiltered SSE stream | All-layer streams require admin: anonymous callers get `401`, signed-in non-admins `403`. Subscribe with explicit `layers=` / `serviceId=` scopes instead. |
| `invalid-subscription` error frame on a WebSocket | A WebSocket opens without query scopes, but an unscoped `subscribe` frame is refused on the socket for a non-admin (no HTTP `401`/`403`). Add `serviceId`, `layerId` or `layers` to the frame. |
| A WebSocket opens but no changes arrive | It has no subscription. Name a service or layer in the query, or send a `subscribe` frame. |
| `503` on connect | The tenant or principal has exhausted `FeatureStreaming__MaxConcurrentSessions`; free sessions in that partition or raise the configured cap applied to every partition. Other tenants and principals retain their own admission capacity. |
| Webhook never fires | The URL must be HTTPS and publicly resolvable — private, loopback, or unresolvable addresses are rejected. Check startup validation and delivery logs, DNS resolution and your receiver's signature validation. |
| Duplicate events | Expected: delivery is at-least-once (and once per matching subscription). Dedupe on `eventId` (or `(subscriptionId, eventId)` for multi-subscription sockets). |
| `400` on `mode=snapshot` | Snapshot subscriptions need an explicit layer scope so the baseline read stays bounded. Add `layers=` (or `layerId` on the control frame). |
| `400` naming a masked field | A `filter` or `datetime` that reads a field hidden from you by a field mask is refused, as it is on a feature query. Remove that field from the filter. If the mask is added while the subscription is open, events stop arriving until you resubscribe without it. |
| `deploymentRevision` is `null` | The deployment carries no verifiable revision. Set `Deployment__ImageDigest` (preferred) or `Deployment__Revision`/`HONUA_GIT_SHA`. Malformed values are rejected rather than echoed. The same value is published as `serverRevision` for clients that read that name. |
| `403` from `/streaming/conformance/runs` | This deployment provisions no conformance source. Set `FeatureStreaming__Conformance__Enabled` and point `ServiceId`/`LayerId` at a dedicated source. |
| `503` from `/streaming/conformance/runs` | Either the configured conformance source does not resolve to a writable layer carrying the marker field, or the deployment reports no immutable revision (evidence could not be bound to it). |
| `409` from `/streaming/conformance/runs` | Every lease is held (raise `MaxConcurrentRuns`, or wait for the TTL), or the caller's expected revision/source does not match this deployment. |

More general failures: [Troubleshooting](../deploy/troubleshooting.md).

## Next steps

- [Edit features](edit-features.md)
- [Monitoring](../deploy/monitoring.md)
