---
{
  "name": "honua-exports",
  "description": "Use when exporting a Honua layer as cloud-native files (PMTiles and GeoParquet), handling approval and job status, and verifying signed-in or public CDN URLs."
}
---

# Export a Layer as cloud-native files

Use the Honua MCP endpoint you are connected to, with a human-provisioned agent credential supplied through the install's protected credential channel without printing the key. Do not read bootstrap administrator or database passwords, create your own key, or change Layer access policy unless the user explicitly asked to change it.

1. Identify the source Layer: `serviceId`, and `layerId`, which is the Layer's `serviceLayerIndex` in `honua_list_layers`, not its storage id. If the data is still a local file, import and publish it into managed storage first (see `honua-services`). Exports work for a Layer in Honua's managed feature table and for one published from a supported PostgreSQL/PostGIS source table or view. Layers in other stores are refused; import their data first.
2. Look for an earlier Export of the same Layer in `honua_admin_exports_list` (`admin.exports.list`, `GET /api/v1/admin/exports`) and note its `id` and `currentVersion`, or that there is none. You need this to tell a new Version from the old one.
3. Start the Export with MCP `honua_admin_exports_create` (on the serving endpoint with `?view=exports`; operation `admin.exports.create`, also `POST /api/v1/operations/admin.exports.create/submit`; administrators use `POST /api/v1/admin/exports`) with `source: { "kind": "layer", "serviceId": "<serviceId>", "layerId": <layerId> }`. Pass `exportId`, `identityField`, `minZoom`, `maxZoom`, or `maxTiles` only when overriding defaults. Do not call the retired tile-operations `paired-publish` action, and do not call mutating `/api/v1/admin/*` routes directly with an agent credential.
4. Respect the approval gate. Both `admin.exports.create` and `admin.exports.delete` require human approval when called by an agent. When the server returns `RequiresApproval` or `AwaitingApproval`, stop and give the human the exact proposal ID to review in Console Approvals. A conversational "yes" does not approve a proposal, and a pending proposal is not a completed Export.
5. After approval (or when polling an accepted job), read `honua_admin_exports_get` (`admin.exports.get`, `GET /api/v1/admin/exports/{exportId}`) while `status` is `running`. Stop polling on every other status: `ready`, `failed`, `cancelled` or `unpublished`. Never submit a second export job while one is active (`409 Conflict`). If a response is lost, inspect `honua_admin_exports_list` and the job status before retrying.
6. `ready` only says that a current Version exists. When a later job fails or is cancelled, `status` stays `ready` with the old Version, and `message` gives the reason. The Export succeeded only when `status` is `ready`, `message` is empty and `currentVersion` differs from the one you noted. Otherwise report `message` and that the old files are unchanged.
7. Verify the resulting URLs and assets using [verify export readback](references/verify.md).
8. To remove an Export, submit `honua_admin_exports_delete` (`admin.exports.delete`; or `POST /api/v1/operations/admin.exports.delete/submit`; administrators use `DELETE /api/v1/admin/exports/{exportId}`), wait for human approval, and confirm `status` is `unpublished` and any prior `publicUrl` is no longer served.

Common failures: HTTP 401 or 403 means missing credentials or export authority — stop and report it. A populated `notPublicReason` with no `publicUrl` means `FileStorage:PublicData` is off or the Layer failed the anonymous-safety gate (multi-tenancy, non-anonymous access, row filter, hidden field, or field mask) — report the exact `notPublicReason` instead of claiming public URLs exist or relaxing Layer access on your own.

Reference: [Export concept](https://honua.gitbook.io/honuaio/evaluate-honua/honua-server/concepts/domain/export) and [Share parcels as files](https://honua.gitbook.io/honuaio/work-with-your-data/publish-data/export-as-files).
