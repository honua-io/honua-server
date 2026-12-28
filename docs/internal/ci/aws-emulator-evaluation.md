---
type: reference
title: "AWS Emulator Evaluation vs LocalStack 3.6.0"
description: "Evidence-backed evaluation of aws/aws-emulator as a replacement for the pinned localstack/localstack:3.6.0 image in Honua tests and CI."
---
# AWS Emulator Evaluation vs LocalStack 3.6.0

Tracking issues: `#12009` (AWS Emulator spike) and `#7391` (broader local AWS
emulator evaluation). No migration is performed by this evaluation.

## Recommendation

**Stay on `localstack/localstack:3.6.0` for now** and do not migrate tests or
CI to `aws/aws-emulator` yet.

Primary reasons:

1. **Packaging and build cost:** `aws/aws-emulator` release `v1.0.1414`
   (`2026-12-27T23:12:11Z`, commit `4c9743d7c1b7efd19362b32de69df9a4a87cb06d`)
   attaches only `scores.json.gz` on GitHub Releases — no digest-pinned Linux
   binary or container image artifact. Prebuilt installs go through AWS CLI
   `>= 2.35.0` or Docker docs rather than an immutable GitHub release tarball,
   and building from source requires Rust, a C compiler, and at least 100 GB of
   free disk for `target/`.
2. **Fidelity gaps on operations Honua relies on:** In the official `v1.0.1414`
   fidelity report (`scores.json.gz`), `STS AssumeRole` passes `63/88`
   (`71.6%`), `S3 CompleteMultipartUpload` passes `186/199` (`93.5%`),
   `S3 GetObject` passes `497/527` (`94.3%`), `S3 HeadObject` passes `339/359`
   (`94.4%`), `KMS Sign` passes `32/41` (`78.0%`), `CloudFront CreateInvalidation`
   passes `17/29` (`58.6%`), and `Batch SubmitJob` passes `4/12` (`33.3%`).
3. **In-container `awslocal` coupling:** `TestAwsKmsContainer.cs`,
   `scripts/ci/start-test-kms.sh`, CNG compose scripts, and `honua-release`
   invoke `awslocal` and `/etc/localstack/init/ready.d/` directly inside the
   LocalStack container. Switching to any non-LocalStack emulator requires
   replacing those hooks with SDK or AWS CLI calls first.
4. **Operational friction:** `aws-emulator` binds HTTPS-only on
   `127.0.0.1:9297` with a generated self-signed CA and enables telemetry by
   default (requires `--telemetry off`, `EMULATOR_TELEMETRY=off`, or
   `config.toml` `[telemetry] enabled = false` for offline CI).

Continue tracking `floci/floci` under `#7391` as the lighter-weight HTTP/4566
replacement candidate, and re-evaluate `aws/aws-emulator` once AWS publishes
digest-pinned Linux release artifacts, closes the `STS AssumeRole` / `S3`
range-and-multipart / `CloudFront` gaps, and Honua removes its `awslocal`
container hooks. Live-stack runtime benchmarking and certification remain in
`honua-release`.

## Current LocalStack baseline

- **Pinned image:** `localstack/localstack:3.6.0`
  (`sha256:231148e6d60d040441ee0b418ab181eaedf30d18bca23ce5b44dfb863c40fb7c`,
  `1,705,553,244` bytes / ~1.71 GB locally).
- **`honua-server` footprint:** `47` files reference `localstack`, including
  `10` explicit `localstack/localstack:3.6.0` image pins across:
  - `scripts/ci/prepare-testcontainer-images.sh`
  - `scripts/ci/start-test-kms.sh`
  - `scripts/ci/fixtures/validate-testcontainer-images.py`
  - `docker/client-compat/compose.yml`
  - `docker/cng/compose.yml`
  - `tests/dotnet/Honua.TestKit/EmulatorFixture.cs`
  - `tests/dotnet/Honua.TestKit/Infrastructure/TestAwsKmsContainer.cs`
  - `tests/dotnet/Honua.CloudIntegration.Tests/LocalStackFixture.cs`
  - `tests/dotnet/Honua.CloudIntegration.Tests/ImportObjectStoreLocalStackTests.cs`
  - `tests/integration/test_compose_managed_custody_lifecycle.py`
- **Workflows referencing LocalStack / KMS:** `multidim-raster-fixture.yml`,
  `cloud-integration-harness.yml`, `load-soak-nightly.yml`,
  `nightly-slow-tier.yml`, `capacity-soak-candidate.yml`,
  `security-nightly.yml`, `compose-release-lifecycle.yml`, and
  `serving-image-boundary.yml`.
- **`honua-release` footprint:** `6` files reference LocalStack, using
  `SERVICES=kms`, `/etc/localstack/init/ready.d/kms-init.sh`, and
  `awslocal kms describe-key` health checks.

## AWS services and operations called against the emulator today

| Service | Call sites | Operations used |
| --- | --- | --- |
| **S3** | `AwsS3FileStorage.cs`, `AwsS3RangeReader.cs`, `AwsS3StagedContentStore.cs`, `AwsImportObjectStoreReader.cs`, `AwsObjectStoreConnector.cs`, `Honua.CloudIntegration.Tests`, `LocalstackCli.cs`, `docker/cng/*`, `docker/client-compat/*` | `PutBucket`, `HeadBucket`/`DoesS3BucketExistV2`, `DeleteBucket`, `PutBucketVersioning`, `PutBucketPolicy`, `PutObject`, `GetObject` (including byte-range reads for COG/PMTiles), `HeadObject`/`GetObjectMetadata`, `DeleteObject`, `DeleteObjects`, `ListObjectsV2` (with continuation), `CreateMultipartUpload`, `UploadPart`, `CompleteMultipartUpload`, `AbortMultipartUpload`, `ListMultipartUploads`, `GetObjectTagging` |
| **KMS** | `TestAwsKmsContainer.cs`, `scripts/ci/start-test-kms.sh`, `test_compose_managed_custody_lifecycle.py`, `honua-release` | `ListKeys`, `CreateKey`, `DescribeKey`, `Encrypt`, `Decrypt` (via `awslocal` in-container hooks) |
| **STS** | `AwsObjectStoreClientFactory.cs`, `scripts/ci/start-test-kms.sh --web-identity` | `AssumeRole`, `AssumeRoleWithWebIdentity` |
| **Other AWS services** (not started in LocalStack compose/CI today) | Unit / real-AWS certification suites (`Honua.Aws.UnitTests`, `AwsLambdaAliasRealCertificationTests`, `AwsBatchComputeBackendTests`, `CloudWatchDeployTelemetryProviderEvaluatorTests`) | SQS, Secrets Manager, SSM, CloudWatch / Logs, CloudFront, Lambda, Batch |

## `aws/aws-emulator` `v1.0.1414` fidelity snapshot

Parsed directly from the official `scores.json.gz` release asset
(`scoredAt: 2026-12-27T22:06:35.849558+00:00`,
`commit: 4c9743d7c1b7efd19362b32de69df9a4a87cb06d`, `69,723` total units).
Per-operation numbers reflect step-level counts across all units covering the
service.

| Service | Overall units passing | Key Honua operations (step-level pass rate) |
| --- | --- | --- |
| **S3** (`com.amazonaws.s3#AmazonS3`) | `4,158 / 4,583` (`90.7%`) | `CreateBucket` `1,124/1,134` (`99.1%`), `HeadBucket` `461/461` (`100%`), `DeleteBucket` `1,106/1,106` (`100%`), `PutBucketVersioning` `166/166` (`100%`), `PutBucketPolicy` `74/74` (`100%`), `PutObject` `1,039/1,058` (`98.2%`, 17 mismatch, 2 error), `GetObject` `497/527` (`94.3%`, 27 mismatch, 3 error), `HeadObject` `339/359` (`94.4%`, 20 mismatch), `DeleteObject` `1,418/1,421` (`99.8%`), `DeleteObjects` `99/99` (`100%`), `ListObjectsV2` `196/200` (`98.0%`), `CreateMultipartUpload` `332/335` (`99.1%`), `UploadPart` `218/219` (`99.5%`), `CompleteMultipartUpload` `186/199` (`93.5%`, 12 mismatch, 1 blocked), `AbortMultipartUpload` `213/213` (`100%`), `ListMultipartUploads` `86/90` (`95.6%`), `GetObjectTagging` `103/104` (`99.0%`), `PutObjectTagging` `115/117` (`98.3%`), `CopyObject` `381/388` (`98.2%`) |
| **KMS** (`com.amazonaws.kms#TrentService`) | `936 / 1,023` (`91.5%`) | `CreateKey` `180/189` (`95.2%`), `DescribeKey` `64/64` (`100%`), `ListKeys` `3/3` (`100%`), `Encrypt` `38/38` (`100%`), `Decrypt` `39/39` (`100%`), `GenerateDataKey` `18/18` (`100%`), `Sign` `32/41` (`78.0%`), `Verify` `25/31` (`80.6%`), `TagResource` `22/22` (`100%`) |
| **STS** (`com.amazonaws.sts#AWSSecurityTokenServiceV20110615`) | `439 / 511` (`85.9%`) | `AssumeRole` `63/88` (`71.6%`, 25 mismatch), `AssumeRoleWithWebIdentity` `20/20` (`100%`), `GetCallerIdentity` `14/15` (`93.3%`) |
| **SQS** (`com.amazonaws.sqs#AmazonSQS`) | `2,175 / 2,343` (`92.8%`) | `CreateQueue` `185/206` (`89.8%`), `DeleteQueue` `152/153` (`99.3%`), `SendMessage` `102/102` (`100%`), `ReceiveMessage` `117/118` (`99.2%`), `DeleteMessage` `30/30` (`100%`) |
| **Secrets Manager** (`com.amazonaws.secretsmanager#secretsmanager`) | `678 / 701` (`96.7%`) | `CreateSecret` `149/149`, `GetSecretValue` `55/55`, `PutSecretValue` `62/62`, `DeleteSecret` `178/178` (`100%`) |
| **SSM** (`com.amazonaws.ssm#AmazonSSM`) | `1,354 / 1,475` (`91.8%`) | `GetParameter` `5/5`, `PutParameter` `48/48` (`100%`) |
| **CloudWatch / Logs** | `1,557 / 1,679` (`92.7%`) / `1,834 / 1,971` (`93.0%`) | Open upstream issue for `FilterLogEvents` stub and alarm evaluation |
| **CloudFront** (`com.amazonaws.cloudfront#Cloudfront2020_05_31`) | `991 / 1,087` (`91.2%`) | `CreateDistribution` `85/87` (`97.7%`), `CreateInvalidation` `17/29` (`58.6%`), `GetDistribution` `102/104` (`98.1%`); `CloudFrontKeyValueStore` `0/75` (`0.0%`) |
| **Lambda** (`com.amazonaws.lambda#AWSGirApiService`) | `4,049 / 4,647` (`87.1%`) | Open upstream issues for `Invoke` execution (`NotImplemented` on deployment packages) |
| **Batch** (`com.amazonaws.batch#AWSBatchV20160810`) | `364 / 395` (`92.2%`) | `SubmitJob` `4/12` (`33.3%`), `DescribeJobs` `4/6` (`66.7%`), `TerminateJob` `1/1` (`100%`) |

## Product HTTPS, CA, and path-style readiness

No test-only code paths are required in product code to talk to `aws-emulator`:

- `AwsObjectStoreClientFactory.CreateConfig` already sets
  `ForcePathStyle = options.ForcePathStyle || !string.IsNullOrWhiteSpace(options.ServiceUrl)`
  and delegates region/endpoint pinning to `AwsClientEndpoint.Apply(config, region, serviceUrl)`.
- `AwsS3FileStorage` honors `options.ForcePathStyle`.
- `AwsObjectStoreClientFactory` refuses `Options.ServiceUrl` when running in
  `Production`.
- Self-signed HTTPS CA trust can be supplied through the standard OS trust store
  or `SSL_CERT_FILE` (already propagated by `AwsBatchJobClient`).

## Open items for live-host / `honua-release` verification

Because `aws/aws-emulator` does not publish a digest-pinned Linux binary or
container image on GitHub Releases (and building from source requires >100 GB
for `target/`), the following live comparisons were not executed on the
evaluation host and belong in `honua-release` once a pinned binary or image
digest is available:

1. Running `Honua.CloudIntegration.Tests` against a live `aws-emulator` instance
   with `--telemetry off` and no outbound network (covering byte-range reads for
   COG/PMTiles, multipart upload/abort, presigned URLs, conditional ETags,
   continuation-token listing, large objects, and object tagging).
2. Measuring cold startup time, idle/peak RSS memory, and parallel-shard
   isolation directly against the `localstack/localstack:3.6.0` baseline.
3. Exercising the KMS/STS path once `awslocal` and `/etc/localstack/init/ready.d/`
   hooks are decoupled from LocalStack.

## Re-evaluation triggers

1. Digest-pinned prebuilt Linux binary or container image published on
   `aws/aws-emulator` releases.
2. `STS AssumeRole`, `S3 GetObject` / `HeadObject` / `CompleteMultipartUpload`,
   and `CloudFront CreateInvalidation` / edge-delivery fidelity closing to
   near-100%.
3. `honua-server` and `honua-release` removing in-container `awslocal` and
   `/etc/localstack/init/ready.d/` dependencies.
