---
type: reference
title: "Local AWS Emulator Evaluation (CloudFront, S3, SQS)"
description: "Evaluation of Floci and aws-emulator as local AWS emulators for S3, SQS, and CloudFront CI and integration lanes."
---
# Local AWS Emulator Evaluation (CloudFront, S3, SQS)

Tracking issue: `#7391`. Snapshot verified directly against upstream repositories
and `honua-server` `origin/trunk` on `2026-12-20`.

## Recommendation

Adopt **Floci** (`floci/floci`, MIT) pinned by immutable container digest as the
primary local AWS emulator to replace `localstack/localstack:3.6.0` for CI and
local integration lanes covering **S3, SQS, KMS, Secrets Manager, SSM,
CloudWatch Logs/Metrics, and CloudFront control-plane + origin-delivery flows**.

Keep **real AWS** (`.github/workflows/real-aws-certification.yml` and the
release-candidate Launch Stack qualification) as the required gate for:

- Stateful CloudFront edge response caching (`Miss -> Hit -> Invalidate -> Miss`)
  and real CDN TTL/header/key semantics.
- IAM and resource-policy enforcement (including OAC, signed URLs, and key-group
  revocation).
- Multi-account, cross-Region, and production-only service limits/latency.

Track **AWS Emulator** (`aws/aws-emulator`) for follow-up re-evaluation once its
CloudFront data-plane edge delivery issues close and prebuilt CI container
packaging matures.

## Current `honua-server` baseline

`honua-server` currently pins `localstack/localstack:3.6.0`
(`sha256:231148e6d60d040441ee0b418ab181eaedf30d18bca23ce5b44dfb863c40fb7c`) in
`scripts/ci/prepare-testcontainer-images.sh`. Newer LocalStack releases require
an account/auth token (changed March 2026), leaving `3.6.0` as an unmaintained
pin without CloudFront delivery.

Existing emulator touchpoints on `trunk`:

- **Workflows (4):** `cloud-integration-harness.yml`, `load-soak-nightly.yml`,
  `multidim-raster-fixture.yml`, `nightly-slow-tier.yml`.
- **Compose stacks (3):** `docker/client-compat/compose.yml`,
  `docker/cng/compose.yml`, `docker/cng/derived-zarr.yml`.
- **Test fixtures & helpers:** `tests/dotnet/Honua.TestKit/EmulatorFixture.cs`,
  `tests/dotnet/Honua.TestKit/Helpers/LocalstackCli.cs`,
  `tests/dotnet/Honua.TestKit/Infrastructure/TestAwsKmsContainer.cs`,
  `tests/dotnet/Honua.CloudIntegration.Tests/LocalStackFixture.cs`,
  `tests/dotnet/Honua.CloudIntegration.Tests/ImportObjectStoreLocalStackTests.cs`,
  `scripts/ci/start-test-kms.sh`.
- **AWS SDK packages in `Directory.Packages.props`:** S3, SQS, SNS, KMS,
  Secrets Manager, SSM, CloudWatch (plus transitive CBOR), CloudFront,
  ElasticLoadBalancingV2, Lambda, RDS, IAM, STS, LocationService.

## Candidate comparison (`2026-12-20`)

| Criterion | Floci (`floci-io/floci`) | AWS Emulator (`aws/aws-emulator`) | MiniStack (`ministackorg/ministack`) | fakecloud (`faiscadev/fakecloud`) | LocalStack (`3.6.0` current pin) |
| --- | --- | --- | --- | --- | --- |
| License | MIT | CC0-1.0 (`vendor/` Apache-2.0) | MIT | AGPL-3.0 | Frozen free tag; newer images require auth token |
| Latest release / push | `2.7.0` (`2026-12-15`), active (`2026-12-20`) | Active (`2026-12-19`) | `v1.6.3` (`2026-12-18`) | `v0.52.0` (`2026-11-13`) | Unmaintained pin (`3.6.0`) |
| Endpoint / auth | Port `4566`, HTTP, no account/token | Port `9297`, HTTPS self-signed, `EMULATOR*` creds, no account | Port `4566`, HTTP, no account/token | Port `4566`, HTTP, no account/token | Port `4566`, HTTP (`3.6.0`); token required on newer |
| Telemetry | None required | On by default (`--telemetry off` supported) | None | None | N/A on frozen pin |
| S3 | In-process (versioning, multipart, presigned, Object Lock, notifications) | Service crate `service-com-amazonaws-s3-amazons3` | Supported | Supported | Supported (current baseline) |
| SQS | In-process (standard, FIFO, DLQ, visibility, batch, tagging) | Service crate `service-com-amazonaws-sqs-amazonsqs` | Supported | Supported | Supported |
| Secrets Manager | In-process (versioning, resource policies, tagging) | Service crate `service-com-amazonaws-secretsmanager-secretsmanager` | Supported | Supported | Supported in OSS `v3.6.0` (creation, retrieval, versioning, resource policies) |
| SSM Parameter Store | In-process (versions, labels, SecureString, tagging) | Service crate `service-com-amazonaws-ssm-amazonssm` | Supported | Supported | Partial in Community |
| CloudWatch Metrics / Logs | In-process (custom metrics, stats, alarms, logs) | Service crates for CloudWatch & Logs | Supported | Supported | Partial in Community |
| KMS | In-process (encrypt, decrypt, sign, verify, data keys, aliases) | Service crate `service-com-amazonaws-kms-trentservice` | Supported | Supported | Used by `TestAwsKmsContainer.cs` |
| CloudFront control plane | Distributions, policies, OAC/OAI, key groups, Functions, KVS, invalidations, multi-tenant | Service crate `service-com-amazonaws-cloudfront-cloudfront2020-05-31` (open fidelity divergences tracked in `issues/`) | Control plane only (`ministack/services/cloudfront.py`) | Control plane + `policies.rs` / `tenants.rs` / `functions.rs` | Absent in free Community `3.6.0` |
| CloudFront data-plane delivery | Yes: S3 and custom origins, path behavior selection, policy forwarding, response headers, custom error pages (`CloudFrontServingController.java`) | No: open issue records deployed edge domain answering nothing | No | Yes: reverse proxy, path-pattern matching, OAC signing (`crates/fakecloud-cloudfront/src/dataplane.rs`) | No |
| Stateful edge cache (`Miss -> Hit -> Invalidate -> Miss`) | Not stateful: `CloudFrontServingController.java` emits `cdn-cache-miss,cdn-pop;desc="local"` and proxies to origin | No | No | Not verified as stateful TTL/invalidation cache | No |
| IAM / resource policies | Opt-in partial checks | Explicitly does not evaluate IAM like real AWS | Basic | Opt-in `--verify-sigv4` and `--iam soft|strict` | Limited in Community |
| CI footprint / drop-in fit | Quarkus native binary, single port `4566`, drop-in for LocalStack | Rust source build needs >100 GB `target/` disk on Linux; HTTPS `9297` needs client TLS trust setup | ~270 MB image, ~30 MB idle RAM, port `4566`, `/_localstack/health` compat | Standalone binary / Docker, port `4566` | ~1 GB image, ~500 MB idle RAM |

## Key findings

### 1. Floci is the strongest drop-in replacement today

- **License & supply chain:** MIT, no account, no auth token, no paid tier,
  actively released (`2.7.0`, `2026-12-15`).
- **Drop-in compatibility:** Listens on port `4566` with standard AWS endpoint
  overrides, matching every existing `honua-server` compose file, workflow, and
  Testcontainer fixture. Note: fixtures that execute `awslocal` inside the
  container (`TestAwsKmsContainer.cs` and `scripts/ci/start-test-kms.sh`) require
  either the Floci `-compat` image variant (which bundles AWS CLI tooling) or
  switching readiness/key-creation checks to AWS SDK calls before replacing the
  image.
- **Broadest free coverage across Honua's AWS dependencies:** S3, SQS, KMS,
  Secrets Manager, SSM, CloudWatch Logs/Metrics, and CloudFront control-plane +
  viewer delivery all ship in-process with no feature gates.
- **Known limitation:** `CloudFrontServingController.java` forwards viewer
  requests to the configured origin and sets
  `Server-Timing: cdn-cache-miss,cdn-pop;desc="local"`. Invalidations complete
  immediately (`Status: Completed`) at the control plane, so tests can verify
  distribution wiring, cache-policy forwarding, custom headers, and invalidation
  API calls locally, but **cannot** rely on Floci to prove stateful CloudFront
  edge caching or purge eviction semantics.

### 2. AWS Emulator is promising for fidelity, not ready as primary CI substrate

- Official AWS project (`CC0-1.0`, `vendor/` Apache-2.0) backed by Smithy API
  models and `aws/aws-emulator-evaluation-suite`.
- **Blocking gap for `#7391`:** AWS's own open issue
  (`issues/things-that-do-not-work/20261029T080904Z-cloudfront-lambda-a-deployed-distribution-s-edge-domain.md`)
  documents that deployed CloudFront distribution edge domains do not answer
  requests at all; control-plane calls echo config without serving viewer
  traffic or enforcing trusted key groups.
- **Operational friction for CI:** HTTPS-only on `127.0.0.1:9297` with
  self-signed certificates, telemetry enabled by default (must pass
  `--telemetry off`), single account, and no IAM evaluation parity. Building
  from source requires >100 GB free disk for `target/`.

### 3. MiniStack is lightweight but misses CloudFront delivery

- MIT, ~270 MB image / ~30 MB idle RAM, `/_localstack/health` compatibility.
- `ministack/services/cloudfront.py` implements control-plane and invalidation
  records only; no viewer delivery or origin-proxy data plane exists.

### 4. fakecloud has strong breadth but carries AGPL-3.0 review overhead

- Implements CloudFront data-plane routing and OAC signing
  (`crates/fakecloud-cloudfront/src/dataplane.rs`) plus opt-in `--verify-sigv4`
  and `--iam soft|strict`.
- Licensed under **AGPL-3.0**. Using it solely as an unmodified dev/test
  dependency does not trigger application distribution copyleft, but legal
  sign-off is normally avoided when an MIT alternative (`floci/floci`) covers
  the same local integration lane without AGPL risk.

## Suite migration plan

| Suite / area | Target | Rationale |
| --- | --- | --- |
| `ImportObjectStoreLocalStackTests`, `AwsS3RangeReaderEndpointTests`, CNG/client-compat/multidim S3 fixtures | **Floci** (digest-pinned) | Replaces unmaintained `localstack/localstack:3.6.0` cleanly on port `4566` with no account/token. |
| `TestAwsKmsContainer` / `compose-release-lifecycle.yml` KMS lane | **Floci** (digest-pinned `-compat` variant or SDK readiness) | Covers KMS encrypt/decrypt/sign/verify/data keys/aliases in-process; `TestAwsKmsContainer.cs:75` and `scripts/ci/start-test-kms.sh` invoke in-container `awslocal`, so use the `-compat` image variant or replace those calls with SDK checks. |
| SQS publisher round-trips (`AwsSqsPublisherRequestTests` follow-on integration test) | **Floci** (digest-pinned) | Standard/FIFO queues, DLQ, visibility timeout, batch ops without paid AWS queues. |
| Secrets Manager & SSM Parameter Store integration tests (`AwsSecretsManagerResolver*` non-live tests) | **Floci** (digest-pinned) | LocalStack `3.6.0` already covers core Secrets Manager operations (create/get/versioning/resource policies); migrating consolidates on an actively maintained, no-token emulator across Secrets Manager and SSM (`SecureString`/labels) alongside S3/SQS/KMS/CloudFront. |
| CloudWatch custom metrics / alarm wiring | **Floci** (digest-pinned) | Smoke-test metric emission and alarm state queries locally. |
| CloudFront control-plane + origin-forwarding prototype (create distribution, verify path routing/headers/invalidation API call) | **Floci** (digest-pinned) | Verifies distribution config, cache-policy forwarding, custom headers, and invalidation API wiring. |
| CloudFront stateful edge cache (`Miss -> Hit -> Invalidate -> Miss`), TTL, signed-URL revocation | **Real AWS** (`real-aws-certification.yml`) | No evaluated emulator implements stateful CloudFront edge eviction or real key-revocation parity. |
| IAM / resource-policy authorization boundaries | **Real AWS** | Official AWS Emulator and third-party emulators do not match AWS IAM evaluation faithfully enough for security gates. |
| Release-candidate Launch Stack qualification | **Real AWS** | Final production parity gate (cross-Region, real limits, TLS/DNS, billing/telemetry). |
| Pure request-shaping / retry / sanitization unit tests (`Honua.Aws.UnitTests`, `Honua.Hosting.UnitTests`) | **Keep as unit tests** | Faster and deterministic with existing stub HTTP handlers and test doubles. |

## Follow-up work remaining for `#7391`

1. Pin a verified `floci/floci` release tag and `sha256` digest in
   `scripts/ci/prepare-testcontainer-images.sh` (replacing or running alongside
   `localstack/localstack:3.6.0` during rollout).
2. Add the prototype CI integration test (publish layer -> CloudFront request
   path verification -> change layer -> `CreateInvalidation` accepted and
   subsequent origin read reflects updated payload), noting explicitly that
   `cdn-cache-miss` proves delivery/invalidation wiring rather than stateful
   edge cache eviction.
3. Migrate the compose stacks and workflows listed above incrementally and
   verify `validate-testcontainer-images.py` and nightly lanes stay green.
