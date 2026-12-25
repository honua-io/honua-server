---
{
  "name": "honua-wildfire-burn-impact",
  "description": "Use when an agent must discover pre/post satellite imagery, estimate compute bounds, dispatch an async wildfire burn-impact GPU pack, interpret uncertainty flags, or prepare verified burn-impact artifacts for governed publication."
}
---

# Wildfire Burn Impact Analysis (EO GPU Pack)

Run Earth Observation wildfire burn-scar and parcel-impact analysis using release-pinned GPU packs with verified STAC inputs, bounded compute budgets, honest resolution caveats, and human-approved publication. Connect with `?view=analyze` for STAC search, dry-run, and process execution (and `?view=configure` when promoting a verified result via `honua_publish_result`).

Before anything else, check that this server can run the analysis. GPU packs are off by default: an administrator must turn on `Features:GpuPacks:Enabled`, allow the imagery hosts and set up GPU workers. When `honua_search_stac` answers that STAC catalog discovery is disabled, stop and tell the person that this server does not have the feature. Do not replace the analysis with another one.

1. Discover candidate pre-fire and post-fire scenes with `honua_search_stac` (bounded `limit <= 20`, allowlisted HTTPS STAC hosts only) and verify `id`, `datetime`, `cloudCover`, and `selfHref` before choosing inputs. Disclose any cloud cover above 12% over the area of interest.
2. Keep `aoi_geojson` scoped tightly to the incident footprint within the pack's `maxAoiAreaKm2` admission ceiling. Call `honua_dry_run_plan` to inspect `estimatedTiles`, `estimatedGpuMinutes`, and `requiresHeavyOperationConfirmation`, then request the run with `honua_start_process` with a deterministic `idempotencyKey` (for example `wildfire:<preId>:<postId>:<aoiHash>`). Never attempt to pass `resourceHints` or override GPU/timeout limits — compute sizing is pinned by the active release lock.
3. An agent's `honua_start_process` starts nothing yet: it files a proposal and returns `proposalId`, not a job id. Give the person that `proposalId` and ask them to approve it in Console Approvals; a conversational "yes" does not approve it. Read `honua://proposals/{proposalId}` until its status is `Succeeded`, then take `executionOperationId` from it: that is the `jobId`. Stop on `Failed`, `Rejected`, `Cancelled`, `Expired` or `Indeterminate`, and do not file the run again while the proposal is pending.
4. Wait for `honua://jobs/{jobId}` to reach a terminal state, then inspect `honua://jobs/{jobId}/results` for verified artifacts and server-stamped provenance (`sources[].sourceId`, `releaseLockDigest`, `runtimeImageDigest`, `weightsSha256`, `computeDevice`). Preserve `sliver_edge_flag` and cloud uncertainty flags verbatim, and never claim 10 m Sentinel-2 pixels grade individual roofs without sub-meter post-event confirmation.
5. To publish a completed result layer, call `honua_publish_result` with `sourceId` set to that `jobId`. The server files a human-approved `ServicePublish` proposal (`honua://proposals/{proposalId}`); never tell a user that an unapproved job artifact is already live as a published layer.
