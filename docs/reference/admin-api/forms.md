---
type: reference
title: "Forms"
description: "Reference for Forms: author Forms in XLSForm workbooks or JSON, create editable Drafts, validate them against the target Layer, go live with immutable Released Versions, export Released Versions back to XLSForm, and reopen a Released Version as a new Draft."
resource: "honua://capability/fieldops.forms"
resources:
  - "honua://capability/fieldops.offline-sync"
---
# Forms

Reference for Forms: author Forms in XLSForm workbooks or JSON. Import creates an editable Draft; validate it against the target Layer, go live with an immutable Released Version, export the Released Version back to XLSForm, and reopen a Released Version as a new Draft. Field clients fetch Released Form Versions and submit data against them.

Authoring and publishing require admin authentication. Runtime requests require an authenticated identity. Fetching a Released Version, its offline policy, or its compatibility manifest requires query access to the target Service/Layer. Submitting a form requires permission for the requested edit operation on the target Service/Layer. An API key with both `read:<service>/<layer>` and `write:<service>/<layer>` grants can fetch and submit forms for that Layer. See [Authentication](../../guides/secure/authentication.md).

Also available in Honua Console — UI guide coming soon.

## Authoring (Drafts, validation, go live)

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/v1/admin/forms` | List Forms |
| POST | `/api/v1/admin/forms` | Create Draft Version 1, or the next Draft for an existing `formId` |
| POST | `/api/v1/admin/forms/import?serviceId={serviceId}&layerId={layerId}` | Import an XLSForm workbook as a Draft |
| GET | `/api/v1/admin/forms/{formId}/export` | Export the current Released Version as XLSForm |
| GET | `/api/v1/admin/forms/{formId}` | Get the current Draft (falls back to the current Released Version) |
| GET | `/api/v1/admin/forms/{formId}/versions` | List all Versions, newest first |
| GET | `/api/v1/admin/forms/{formId}/versions/{formVersion}` | Get one Version with `ETag` |
| PUT | `/api/v1/admin/forms/{formId}/versions/{formVersion}` | Update a Draft; requires the exact `ETag` in `If-Match` |
| POST | `/api/v1/admin/forms/{formId}/versions/{formVersion}/validate` | Validate against the target Service/Layer; stores the result for Drafts |
| POST | `/api/v1/admin/forms/{formId}/versions/{formVersion}/publish` | Validate a Draft and go live with an immutable Released Version |
| POST | `/api/v1/admin/forms/{formId}/versions/{formVersion}/reopen` | Create a new Draft from a Released Version |

### Import and export XLSForm

Upload an `.xlsx` workbook as the `file` part of a `multipart/form-data` request to the import route. Supply the target service and layer in the query string. A successful import returns `201` with the Draft Version. Import does not go live: use the existing validate and publish routes after checking the resulting Draft.

The workbook uses `survey`, `choices`, and `settings` sheets and may be at most 8 MiB (`413` above that). Scalar questions bind to target attributes of the same name. Use a writable text attribute without a coded domain for `select_multiple`; the submission takes an array of choice codes and the feature stores that array as JSON text. Use a writable attribute matching the result type for a `calculate` question. `settings.form_id` becomes the Form `formId`, so importing again adds the next Draft Version.

A single-level repeat group binds to a writable text attribute named for the group. Submit its rows as an array of objects in `values`, keyed by group name. The feature stores the array as JSON text. Each form can bind one root-level `geopoint` to the geometry of a WGS 84 point layer. Send the point as `geometry` with WKID 4326. Root-level `image`, `audio`, and `video` questions use the existing multipart attachment flow and require a target with attachments enabled.

The server evaluates `relevant`, `constraint`, and `calculation` during submission. Expressions can use literals, field references, arithmetic, comparisons, logical operators, and the allowlisted functions `if`, `selected`, `contains`, `concat`, `string`, `string-length`, `number`, `floor`, `ceiling`, and `round`. Use `.` for the current answer in constraints. Field expressions can reference earlier answers in the same scope. Repeat question expressions can also reference top-level scalar answers. Omit calculated answers in the request so the server can compute them.

Unsupported question types, nested repeats, fixed repeat counts, rules or defaults on group and repeat rows, and invalid cells produce `400` with a `diagnostics` array naming each blocking cell by `sheet`, `row`, `column`, and `message`. Unsupported expression syntax and target bindings block publication. Empty or malformed archives also return `400`.

Export returns the current Released Version as an `.xlsx` download; it returns `404` when the Form has no Released Version, so publish Drafts first. For supported scalar questions, export preserves XLSForm relevance, constraint and calculation expressions. Forms with incompatible behavior (such as `boolean` fields, private or default values, native validation or visibility rules, a `targetField` that differs from the field ID, or repeatable sections) return `422` with the same `diagnostics` body and identify the affected survey rows. Submit, attachment, privacy and offline policies are server configuration and are not part of the workbook.

Contract notes:

- Routes and operation names use Form directly. Regenerate clients after the [Forms route migration](../control-plane-migration-guide.md#forms-routes-and-operation-names).
- The persisted document schema version is `honua.form-package.v1`; `formId` is server-generated when omitted on create.
- Draft saves do not run go-live validation, and Draft updates clear the stored validation result — run `validate` again before `publish`.
- Released Versions are immutable at the persistence layer; `reopen` creates a new Draft with `reopenedFromVersion` set.
- Failures: `400` invalid Form JSON, failed go-live validation, or XLSForm import diagnostics, `404` unknown Form/Version, `409` stale `ETag` or non-draft target, `413` workbook over 8 MiB, `422` XLSForm export diagnostics, `428` missing `If-Match` on `PUT`.

In the authorized [API explorer](../openapi-and-explorer.md), run `POST /api/v1/admin/forms/{formId}/versions/1/publish`, substituting `inspection-form`.

## Runtime (Released Versions and submissions)

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/v1/forms/{formId}` | Get the current Released Version |
| GET | `/api/v1/forms/{formId}/versions/{formVersion}` | Get a specific Released Version (`404` for Drafts) |
| GET | `/api/v1/forms/{formId}/offline-policy` | Discover the offline sync transports advertised for the Form |
| GET | `/api/v1/forms/{formId}/compatibility` | Get the offline compatibility and migration manifest for a Released Version (optional `?clientVersion=`) |
| POST | `/api/v1/forms/{formId}/submissions` | Submit field data against a Released Version |

Run `POST /api/v1/forms/{formId}/submissions` with this body:

```json
{
  "idempotencyKey": "device-42-0001",
  "operation": "create",
  "clientId": "device-42",
  "values": { "name": "Inspection A" },
  "geometry": {
    "x": -157.8583,
    "y": 21.3069,
    "spatialReference": { "wkid": 4326 }
  }
}
```

### Submissions

- Bodies may be JSON (`application/json` or any `*json` media type) or `multipart/form-data`. Attachment bytes require multipart: a `submission` JSON part plus one file part per attachment descriptor `partName`.
- `formVersion` is optional and defaults to the current Released Version. `clientId` falls back to the `X-Honua-Client-Id` header.
- Idempotency is scoped by Form ID, Form Version, actor/client hash, and `idempotencyKey`. Exact replays return the stored terminal response with `idempotentReplay: true`; a changed payload with the same key returns `409`.
- Responses: `200` accepted (or failed edit with retry guidance), `400` rejected validation failures, `403` policy denials, `404` missing Released Form or target Layer, `405` when the target Layer does not accept edits (for example a Layer served from its source table), with `retryable: false` when no edit was dispatched, `409` idempotency conflicts, `500` server failure with `retryable: true`.
- Submissions go through the same edit checks as every other protocol: the target Layer's field rules, attribute rules, contingent values, owner policy and plugin hooks. A refusal returns `400` with a `targetFieldRuleViolated` or `targetEditRejected` issue, or `403` with `ownerEditDenied` when the owner policy refuses the edit. An update or delete the checks refuse because its target feature does not exist or is not visible to the caller returns `400` with `targetFeatureNotFound`. Accepted edits stamp editor tracking fields, emit a feature change event whose request ID is the `submissionId`, and refresh the Layer's caches.
- An update that loses a race with another writer is checked and written again on the new row. If an update or delete still loses, the response is `failed` with `retryable: true`, nothing is saved, and the same `idempotencyKey` can be sent again.
- Attachments upload only after a successful create/update edit resolves the target feature id.
- Runtime validation enforces the current target field policy. Submitted values for read-only or hidden target fields are rejected; updates also reject changes or null removals of the bound GlobalID. Going live with a Form does not freeze target field permissions.
- A required field or attachment is demanded only while its `visibility` rule shows it. A field that depends on a hidden field is hidden too, and an attachment in a repeat row follows the answers of its own row. Rules read the submitted answers: on a create, an answer the submission leaves out counts as empty; an update is partial, so an answer it leaves out does not hide anything. To go live, a field with a visibility rule needs a nullable target attribute. XLSForm packages use `relevanceExpression` instead of `visibility`; going live refuses a visibility rule on their fields.
- A field's `validation` rules `regex` (parameter `pattern`), `minLength`, `maxLength`, `min` and `max` (parameter `value`; a date on date fields) apply to every submitted answer, except in repeat groups and multiple-choice questions of XLSForm packages. A violation returns `400` with a `fieldValidationRuleFailed` issue on the field, carrying the rule's `message` when it has one. Patterns run with a time limit; an answer whose pattern exceeds it or is not a valid expression is refused with `fieldValidationPatternUnevaluable`. When the form builder marks a field as warn only, its `validation` rules do not block, and an accepted response does not list them. Going live refuses an invalid pattern and warns about a rule the server cannot enforce (`validationRuleNotEnforced`).

### Offline policy

The offline-policy endpoint advertises existing sync surfaces rather than a form-specific protocol. When the Form enables offline use, `availableTransports` lists `feature-server-replica` and/or `fieldcollection`, and `links` carries absolute URLs for the corresponding replica or FieldCollection sync endpoints. Clients should send `X-Honua-Client-Id` on sync and submission requests for cursor correlation and idempotency scoping.

## Related guides

- [Edit features](../../guides/edit/edit-features.md)
- [Attachments and related records](../../guides/edit/attachments-and-related-records.md)
