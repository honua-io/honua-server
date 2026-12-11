---
{
  "name": "honua-wildfire-burn-impact",
  "description": "Use when an agent must discover pre/post satellite imagery, estimate compute bounds, dispatch an async wildfire burn-impact GPU pack, interpret uncertainty flags, or prepare verified burn-impact artifacts for governed publication."
}
---

# Wildfire Burn Impact Analysis (EO GPU Pack)

Run Earth Observation wildfire burn-scar and parcel-impact analysis using release-pinned GPU packs with verified STAC inputs, bounded compute budgets, honest resolution caveats, and human-approved publication. Connect with `?view=analyze` for STAC search, dry-run, and process execution (and `?view=configure` when promoting a verified result via `honua_publish_result`).

1. Discover candidate pre-fire and post-fire scenes with `honua_search_stac` (bounded `limit <= 20`, allowlisted HTTPS STAC hosts only) and verify `id`, `datetime`, `cloudCover`, and `selfHref` before choosing inputs. Disclose any cloud cover above 12% over the area of interest.
2. Keep `aoi_geojson` scoped tightly to the incident footprint within the pack's `maxAoiAreaKm2` admission ceiling. Call `honua_dry_run_plan` to inspect `estimatedTiles`, `estimatedGpuMinutes`, and `requiresHeavyOperationConfirmation`, then submit via `honua_start_process` with a deterministic `idempotencyKey` (for example `wildfire:<preId>:<postId>:<aoiHash>`). Never attempt to pass `resourceHints` or override GPU/timeout limits — compute sizing is pinned by the active release lock.
3. Wait for `honua://jobs/{jobId}` to reach a terminal state, then inspect `honua://jobs/{jobId}/results` for verified artifacts and server-stamped provenance (`sources[].sourceId`, `releaseLockDigest`, `runtimeImageDigest`, `weightsSha256`, `computeDevice`). Preserve `sliver_edge_flag` and cloud uncertainty flags verbatim, and never claim 10 m Sentinel-2 pixels grade individual roofs without sub-meter post-event confirmation.
4. To publish a completed result layer, call `honua_publish_result` with the terminal job's `sourceId`. The server files a human-approved `ServicePublish` proposal (`honua://proposals/{proposalId}`); never tell a user that an unapproved job artifact is already live as a published layer.
