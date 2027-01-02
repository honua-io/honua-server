---
type: guide
title: "Harden a production deployment"
description: "Work through this checklist before exposing Honua to the internet; where an item has a setting, it names it."
---
# Harden a production deployment

Work through this checklist before exposing Honua to the internet. Where an item has a setting, it names it. `.env.production.example` and the production Compose file set many of them (Compose derives `PUBLIC_BASE_URL` and the forwarded-header settings from `HONUA_HOST` and `HONUA_PROXY_IP`). Add any other setting you change to the same environment file, and keep unset the ones this checklist says to leave unset.

**Prerequisites:** A deployment you can restart with new environment variables, and an edge proxy/load balancer in front of the server (see [Deployment scenarios](../deploy/cloud-deployments.md)).

## Checklist

### Secrets and authentication

- [ ] Administrators sign in through your identity provider (`Oidc__Enabled=true` with a fully configured provider). With OIDC configured, `HONUA_ADMIN_PASSWORD` is optional; without it, the server refuses to start unless the password is set. If you keep the password as a break-glass credential, inject it from a secret manager and set `Authentication__AdminPassword__LoopbackOnly=true` so it is accepted only from a shell on the host or in the container (not available on AWS Lambda, where startup refuses it) ([Authenticate clients](authentication.md)). The AWS Launch Stack signs administrators in through its identity provider and keeps its break-glass credential sealed by default.
- [ ] CI and integrations use scoped, expiring API keys (`POST /api/v1/admin/api-keys`), not the admin password — rotate with `POST /api/v1/admin/api-keys/{id}/rotate` ([Authenticate clients](authentication.md)).
- [ ] OIDC client secrets and database credentials are injected from your secret manager, never committed; rotate on a schedule.
- [ ] The [managed wrapping provider](../deploy/configuration.md#managed-wrapping-keys) uses separate keys for the Data Protection ring and saved connections. The workload identity has scoped encrypt/decrypt access. Recovery retains historical key versions and uses a separately authorized restore identity.
- [ ] Metadata connection secrets name a provider reference (`provider` + `ref`, e.g. `env` or `azure-key-vault`) instead of inlining credentials; validate with `GET /api/v1/admin/configuration/secrets/validate`. A connection registered through the admin API stores an encrypted `password`, or names a `secretReference` that works only once the next item permits it: no reference is permitted by default, and the AWS Launch Stack does not configure any yet.
- [ ] `Security__RequestSecretReferences__*` lists only the secrets that imports, workflow source steps and registered connections are meant to name. Secret references that arrive in a request (`accessTokenSecretReference`, `passwordSecretReference`, `honuaApiKeySecretReference`, workflow `tokenSecretReference`/`passwordSecretReference`, and a connection's `secretReference`) are refused unless they match an entry, and nothing is permitted when the section is empty. Keep the entries narrow: a dedicated variable prefix such as `HONUA_IMPORT_` or a dedicated secret path such as `aws:secretsmanager:honua/imports/` — never the variables or secrets that hold the server's own credentials. Bind each secret sent to a remote service to that service's origin under `DestinationBindings` ([Secret references](../deploy/configuration.md#secret-references)).
- [ ] `HONUA_DEV_AUTH` is **unset** — in production it blocks startup, and the only valid use is the in-process `Test` environment.

- [ ] `AuditLog__ChainVerification__Key` is set from your secret manager and `GET /api/v1/admin/observability/audit/verify` reports `"verified": true` with `"anchorStatus": "Checked"` ([Verify the audit trail](compliance.md#verify-the-audit-trail)).

### Transport and edge

- [ ] TLS terminates at your reverse proxy or load balancer, and `SecurityHeaders__EnableHsts=true` with `SecurityHeaders__HstsMaxAge=31536000` — see [TLS and mTLS](tls-and-mtls.md).
- [ ] `ForwardedHeaders__Enabled=true` with `ForwardedHeaders__KnownProxies__0` listing each trusted hop, and `PUBLIC_BASE_URL=https://gis.example.com` so absolute links and `Location` headers carry the public hostname.
- [ ] PostgreSQL connection string uses `SSL Mode=VerifyFull` (or at minimum `Require`) with `Trust Server Certificate=false`.
- [ ] `Cors__AllowedOrigins__0..n` is an explicit allowlist of your apps' origins and `Cors__AllowCredentials=false` unless cookies are truly required.
- [ ] Rate limiting is enforced at the edge (WAF/ALB/Application Gateway); the application's general request limits (`RateLimiting__General__Enabled`) are off by default and only supplement it, while the sign-in, token, invalid-credential and CSP violation report throttles (`RateLimiting__Throttles__*`) stay on. Its counters, including those of rate policies set through the admin API, are kept per server task: with two tasks a limit of N admits up to 2N requests per window, so size edge limits for the whole service.
- [ ] Separate the public and administrative planes by deploying internet-facing replicas with `Server__SurfacePlane=Public` (which omits `/api/v1/admin/*`, `/api/v1/console/*`, `/api/v1/operations/*`, `/mcp`, `/scim/*`, `/saml/*`, `/monitoring/*`, and `/metrics` from the route table) and internal/VPN-only replicas with `Server__SurfacePlane=Admin` rather than relying on edge path rules alone. Keep edge network allowlists or VPN restrictions on the `Admin` plane as defense in depth.
- [ ] A CSP for any hosted UI is rolled out at the edge, report-only first — violations land on `POST /csp-violation-report`.

### Limits and upload/import posture

- [ ] Query and geometry limits are production-tuned (`Limits__Query__MaxRecordCount`, `Limits__Query__QueryTimeout`, `Limits__Geometry__MaxGeometrySize`, …).
- [ ] Attachment limits fit your use case (`Limits__Attachments__MaxAttachmentSize`, `MaxAttachmentsPerFeature`, `AllowedMimeTypes` — defaults 5 MB / 5 per feature / `image/*,application/pdf,text/plain,text/csv,application/json`).
- [ ] Import upload limits reviewed via `GET /api/v1/admin/import/limits`.
- [ ] SSRF posture for remote imports understood: URL-based import sources must be HTTPS, without embedded credentials, resolving to public addresses on recognized S3/Azure object-storage hosts — private and loopback targets are rejected server-side. Outbound webhook URLs get the same validation. Service migration imports (GeoServices REST, GeoServer and OGC API discover, start, batch and scan) also require HTTPS without embedded credentials and refuse private and loopback addresses, but by default they accept any public host: list the source hosts you migrate from in `Migration__AllowedServiceHostSuffixes__0..n` (an entry matches the host and its subdomains). Keep network egress policies as defense in depth.

### Demo and development surfaces

- [ ] `HONUA_SERVE_API_DOCS` is unset or `false` — the `/docs` interactive API explorer defaults to Development-only; do not enable it in production.
- [ ] `HONUA_ENABLE_OBSERVABILITY_TEST_SEED` is unset (setting it in production fails startup).

## Verify

Use a client generated from the checked-in [admin OpenAPI document](../../developer/api-specs/admin-api.json) to invoke `GET /api/v1/admin/configuration/secrets/validate` with an admin credential. On staging, the authorized [API explorer](../../reference/openapi-and-explorer.md) can run the same operation.

Also confirm from outside the network that `/docs` returns `404` and `/metrics` is unreachable. Inspect the root response in browser developer tools or your security scanner and confirm it carries `Strict-Transport-Security`.

## Troubleshoot

| Symptom | Fix |
|---|---|
| Server refuses to start after hardening | Startup configuration validation rejects contradictions (e.g. `HONUA_DEV_AUTH` in production, Basic compat without HTTPS); the log names the offending key. |
| Redirects/links point at an internal host | Set `PUBLIC_BASE_URL` and verify forwarded headers from the proxy. |
| Browser apps suddenly blocked | The origin is missing from `Cors__AllowedOrigins__*` — entries are exact origins (scheme + host + port). |
| Remote import rejected as disallowed address | Working as intended for private/loopback URLs; host the file on supported public object storage or upload it directly. |

More general failures: [Troubleshooting](../deploy/troubleshooting.md).

## Next steps

- [TLS and mTLS](tls-and-mtls.md)
- [Control access to services and layers](access-control.md)
- [Check compliance posture](compliance.md)
