---
type: reference
title: "Open311 GeoReport v2 mapping"
description: "Open311 GeoReport v2 specification and WorkTaskStatus parity mapping contract."
---
# Open311 GeoReport v2 API Mapping (Draft)

Tracking issue: `#7333` (parent: `#7300`; paired with `honua-io/honua-studio#225`).

Draft OpenAPI 3.1 contract:
[`docs/developer/api-specs/open311-georeport-v2.json`](../../developer/api-specs/open311-georeport-v2.json).

Contract validator and tests:
[`scripts/ci/fixtures/validate_open311_spec.py`](../../../scripts/ci/fixtures/validate_open311_spec.py).

## Domain mapping to `WorkTask`

Grounded in `src/Honua.Core/Core/Features/Assets/WorkTaskContracts.cs` and
`WorkTaskStateMachine.cs`:

- A GeoReport **service** maps to a request category (task type plus optional
  asset layer and dynamic form definition).
- A GeoReport **service request** maps to a `WorkTask` with
  `Type = WorkTaskType.Request` (`"request"`).
- Status mapping (`x-honua-worktask-status-map`):

| `WorkTaskStatus` | Terminal | Open311 status |
| --- | --- | --- |
| `unassigned` | No | `open` |
| `assigned` | No | `open` |
| `in_progress` | No | `open` |
| `completed` | Yes | `closed` |
| `cancelled` | Yes | `closed` |

Terminal `WorkTask` records never reopen; staff follow-up creates a linked task.

## Endpoints (JSON and XML)

| Path | Method | Purpose |
| --- | --- | --- |
| `/open311/v2/discovery` | `GET` | Discovery metadata and endpoints |
| `/open311/v2/services.{json,xml}` | `GET` | List request categories |
| `/open311/v2/services/{service_code}.{json,xml}` | `GET` | Dynamic attributes generated from category form |
| `/open311/v2/requests.{json,xml}` | `POST` | Policy-gated anonymous intake (returns `service_request_id` or `token`) |
| `/open311/v2/requests.{json,xml}` | `GET` | Filtered public list (`service_code`, `service_request_id`, `status`, date range) |
| `/open311/v2/requests/{service_request_id}.{json,xml}` | `GET` | Single public request status and `status_notes` |
| `/open311/v2/tokens/{token}.{json,xml}` | `GET` | Resolve intake token to `service_request_id` |

## Security and privacy invariants

- `POST /open311/v2/requests.{json,xml}` and `GET /open311/v2/tokens/{token}.{json,xml}`
  must return `Cache-Control: private, no-store` so responses are never cached
  at a CDN.
- Per-IP and per-key rate limits, optional `api_key` enforcement, spam controls,
  and media size limits apply to anonymous writes.
- Reporter contact fields (`first_name`, `last_name`, `email`, `phone`) are
  optional on intake, stored only when enabled by deployment policy, and
  **excluded** from `PublicServiceRequest` (`additionalProperties: false`).
- Submitted requests enter triage rather than becoming active crew work unless
  explicitly enabled by policy.

## Validation

```bash
python3 scripts/ci/fixtures/validate_open311_spec.py --test
python3 scripts/ci/fixtures/validate_open311_spec.py
```

## Remaining work for `#7333`

1. Finalize persisted request-category and city intake/triage/PII policy.
2. Implement Minimal API endpoints in JSON and XML with rate limits and WAF rules.
3. Add conformance tests, external Open311 client verification, and load/abuse
   tests for anonymous writes.
4. Publish operator setup docs for enabling Open311 and directory listing.
