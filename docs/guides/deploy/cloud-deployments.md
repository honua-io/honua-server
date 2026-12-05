---
type: runbook
title: "Cloud deployments"
description: "You'll pick a 2026.1 deployment pattern for Honua — ECS Fargate (ARM64 / Graviton primary) is the certified 2026.1 production target, Compose is for local evaluation, Lambda and Kubernetes are Preview, Azure is not offered — and know which image, configuration, and rollout mechanism each one uses."
---
# Cloud deployments

You'll pick a 2026.1 deployment pattern for Honua — ECS Fargate (ARM64 / Graviton primary) is the certified 2026.1 production target, Compose is for local evaluation, Lambda and Kubernetes are Preview, Azure is not offered — and know which image, configuration, and rollout mechanism each one uses.

**Prerequisites:** A PostGIS database (for example Amazon RDS for PostgreSQL), the required env vars from [Configure Honua Server](configuration.md) (`ConnectionStrings__DefaultConnection`, `HONUA_ADMIN_PASSWORD`, `Security__ConnectionEncryption__MasterKey`, `Cors__AllowedOrigins__0`), and TLS terminated at the edge (ALB or API Gateway) — Honua does not terminate TLS.

**Customers install the certified target with the AWS Launch Stack** (see
[Launch Stack (AWS)](#launch-stack-aws) below). The Terraform modules in the public
[honua-iac](https://github.com/honua-io/honua-iac) repository are the self-managed option for
teams that run their own infrastructure-as-code; its
[operator deployment guide](https://github.com/honua-io/honua-iac/blob/trunk/docs/operator-deployment.md)
is how you stand up a pattern that way. This page explains *which* pattern to pick and what each
one implies.

Modules are consumed by Git source pinned to a SemVer tag rather than from the public
Terraform Registry, which the Fair Core License precludes
([the recorded decision](https://github.com/honua-io/honua-iac/blob/trunk/docs/module-publishing-decision.md)):

```hcl
module "honua" {
  source = "git::https://github.com/honua-io/honua-iac.git//infrastructure/terraform/modules/aws-ecs?ref=<tag>"
  # ...module inputs...
}
```

See [how modules are versioned and consumed](https://github.com/honua-io/honua-iac/blob/trunk/docs/module-versioning.md) for the
ref policy, and [deployment presets](https://github.com/honua-io/honua-iac/blob/trunk/docs/deployment-presets.md) for sizing.

## Launch Stack (AWS)

The AWS Launch Stack is a CloudFormation template that installs Honua into your own AWS
account. It is how customers install the certified 2026.1 target: ECS Fargate server tasks
behind an internal ALB and a CloudFront distribution, encrypted RDS PostgreSQL with PostGIS,
versioned S3 buckets for files and job outputs, generated secrets, and Console served
from S3 through CloudFront. Administrators sign in through the identity provider the stack
configures (Amazon Cognito by default, or your own OIDC provider); the break-glass
administrator credential is sealed by default. Open the Launch Stack link for your release in
the CloudFormation console, choose the parameters, and create the stack. Backups and restore
for a Launch Stack install are described in
[Back up and restore](backup-and-restore.md#launch-stack-aws).

The Terraform `aws-ecs` module below deploys the same pattern for teams that manage their
own infrastructure-as-code. It is the self-managed option, not the customer install path.

## Pick a pattern

> **2026.1 deployment scope:** ECS Fargate installed with the AWS Launch Stack is the only
> certified production target. Lambda and Kubernetes/Helm are not certified. The production
> deployment is AWS ECS Fargate (`ARM64` / Graviton primary, `x86_64` supported) with RDS
> PostGIS and Console in S3/CloudFront. Docker Compose remains the local evaluation path, not a
> certified production target.

| Pattern | 2026.1 tier | Best for | Image family | Rollout mechanism | honua-iac module (self-managed) |
|---|---|---|---|---|---|
| Docker Compose | Local evaluation | Dev/test on one host | generic web image | Recreate the container | — |
| AWS ECS/Fargate + ALB | Certified (install with the [Launch Stack](#launch-stack-aws)) | Steady production traffic | generic web image (multi-arch index; primary `ARM64` / Graviton, `x86_64` supported) | ALB weighted target groups (canary) | `aws-ecs` |
| AWS Lambda | Preview | Spiky/low traffic, scale-to-zero | `*-lambda-aot` (single-arch `x86_64`/amd64) | Alias weighted versions (canary) | `aws-serverless` |
| Kubernetes (EKS) with Helm | Preview | Existing cluster estate | generic web image (`arm64` / `x86_64`) | See [Deploy on Kubernetes](kubernetes.md) | `aws-eks` |

2026.1 targets `ARM64` (AWS Graviton) as the primary ECS/Fargate deploy architecture, with `x86_64` also built and published in the same multi-arch generic web image index. Preview patterns stay available for evaluation and are outside GA operational, SLA, and scale commitments. A tier label does not remove routes or change authorization.

The database and observability tiers are separate modules: `aws-data`
for the managed PostGIS, and `observability-stack`.

Generic web images are published to Docker Hub (`honuaio/honua-server`) and GHCR (`ghcr.io/honua-io/honua-server`). The 2026.1 default is the Oracle-free native-AOT image with PostGIS as its only database store; the 2026.1 release channel, tag-triggered `latest` and `vX.Y.Z` tags from `deploy.yml`, and unsuffixed nightly and trunk tags all select it, with `-aot` kept as an explicit alias. Every channel keeps an explicit `-jit` variant, and the matching JIT `-full` variant provides additional database stores. See [choose the serving image](choose-serving-image.md) for availability, store inventory, and upgrade checks.

Cloud-targeted tags select their runtime explicitly: `*-ecs-jit` and `*-ecs-jit-full` are JIT variants, while `*-ecs-aot` and `*-lambda-aot` select Native AOT. The shorter `*-ecs` and `*-lambda` compatibility aliases still resolve to the corresponding AOT images; they do not follow the generic default. A published tag does not change the platform support tier in the table above.

The Native-AOT serving-image boundary excludes GDAL/OGR CLI, native GDAL/PROJ/GEOS libraries, and .NET GDAL bindings from the AOT web images. PostGIS may use its own database-side GDAL support, and native raster/ETL jobs may use the independently built `honua-worker-etl` image; neither dependency is copied into the web container.

### Which tag to pull

These are the generic web image publication contracts (Docker Hub + GHCR). Confirm that the selected variant has actually been published for your revision, then pin its digest:

| Tag | Means | Moves when | Published by |
|---|---|---|---|
| `latest`, `latest-aot` | Most recently promoted Oracle-free PostGIS Native-AOT image | A stable release or manual default-branch deployment publishes | `deploy.yml` |
| `vX.Y.Z`, `vX.Y.Z-aot` | A specific Oracle-free PostGIS Native-AOT release | Never (immutable) | `deploy.yml` |
| `latest-jit`, `vX.Y.Z-jit` | Corresponding PostGIS JIT image | `latest-jit`: stable release or manual default-branch deployment; versioned tag: immutable | `deploy.yml` |
| `latest-full`, `vX.Y.Z-full` | Corresponding JIT image with additional stores | `latest-full`: stable release or manual default-branch deployment; versioned tag: immutable | `deploy.yml` |
| `trunk`, `trunk-aot` | Latest certified PostGIS native-AOT trunk image | A certified nightly candidate is published | `nightly-container-build.yml` |
| `nightly`, `nightly-YYYYMMDD`, `nightly-<sha7>` | PostGIS native-AOT moving, dated, and revision-specific nightly images; each is the same index as its `nightly-aot` tag | A certified nightly candidate is published | `nightly-container-build.yml` |
| `trunk-jit-full`, `nightly-jit-full`, `nightly-jit-<sha7>-full` | Corresponding JIT nightly with additional stores | A certified nightly candidate is published | `nightly-container-build.yml` |
| `trunk-jit`, `nightly-jit`, `nightly-jit-<sha7>` | Corresponding PostGIS JIT nightly | A certified nightly candidate is published | `nightly-container-build.yml` |

The getting-started pages use the 2026.1 release channel
`ghcr.io/honua-io/honua-server:2026.1-rc` (`ghcr.io/honua-io/honua-server:2026.1` at GA), which only release
promotion moves. The exact digest is in the release's `customer-install-manifest.json`
(`server.image`). Do not infer that a new variant exists from an older tag.

- **Production / demos**: use the release's install manifest and supported platform variant. The mutable `latest` tags can include manual default-branch deployments; select the release image and pin its digest for deployment and rollback.
- **Trunk-following consumers**: use `trunk` for the default native-AOT image, or the explicit JIT or full nightly variant required by your workload. Nightlies follow a [certified candidate](../operate/nightly-images.md), rather than every trunk commit.
- **Additional database stores**: select the matching JIT full image and check the installed store inventory before restoring traffic. File-format imports alone do not require the full image.

## Pattern by team size

- **Dev/test (1–5 people)**: single host with [Docker Compose](docker-compose.md); no HA, local volumes.
- **Production, single region (5–50)**: managed Postgres with backups for data and durable control-plane state, ECS/Fargate, edge TLS and rate limiting. Configure the shared operation key ring described below.
- **Enterprise (50+)**: multi-region or active/standby, database replication and failover, global load balancing/WAF, centralized logging and alerting. Honua replicas stay stateless in every tier — scale-out is adding replicas.

## Serve Honua on your own domain

Honua runs on any domain you own: any FQDN, any TLD, no `honua.io` name required. Three settings
make a deployment correct on that domain:

- **`Public__BaseUrl`** (or `PUBLIC_BASE_URL`): the public origin, for example
  `https://gis.example.com`. Honua builds its absolute links (OGC API and STAC self links, OGC
  capabilities operation URLs, admin OIDC redirect URIs) from it rather than from the request
  `Host` header. Without it, those links fall back to a loopback origin such as `http://localhost`, and
  admin OIDC refuses to start outside Development. The value must be an absolute `http`/`https` URL;
  a port and a path prefix are kept (`https://example.org:8443/gis`) and a trailing `/` is ignored.
  A bare host name such as `gis.example.com` is **ignored** (links fall back to loopback), so
  always include the scheme. Studio publication URLs (`activeUrl`, `publicationUrl`) are
  root-relative and resolve against whatever origin the client used.
- **Host validation**: outside Development the server answers only allowed hosts. With no
  `HostValidation__AllowedHosts__<n>` list, the host of `Public__BaseUrl` is allowed. With a list,
  include your domain in it.
- **`Cors__AllowedOrigins__<n>`**: the browser origins on your domain (Console, your web app), not
  the API host.

The honua-iac AWS modules set `Public__BaseUrl` for you when you give them a custom domain:
`aws-ecs` and `aws-serverless` render `https://<domain_name>` (the Lambda module also adds the
domain to host validation), and `aws-eks` puts it in `chart_config_env` for the Helm chart's
`config.env`. Each takes a `public_base_url` input that overrides it, for example when a CDN on your
domain fronts the service, and a `Public__BaseUrl` you already pass in `additional_env` is kept.
On Helm, Docker Compose, and other targets, set `Public__BaseUrl` yourself (the production
Compose file derives it from `HONUA_HOST`).

## AWS ECS/Fargate

The primary AWS runtime target for 2026.1 is `ARM64` (AWS Graviton) Fargate behind an ALB. The release
manifest (`platform-manifest.yaml` in honua-release) pins the generic multi-arch web image
index — not an `*-ecs-aot` tag — which carries both `linux/arm64` and `linux/amd64` native-AOT
manifests so `ARM64` (primary) and `X86_64` deployments run the same immutable digest.

- Use the generic web image at the release digest (mirrored to ECR if your account requires it), with the task definition's `runtimePlatform.cpuArchitecture` set to `ARM64` (or `X86_64` where x86_64 is required); container ports 8080 (HTTP) and 8081 (h2c gRPC).
- Keep the default .NET 11 container GC settings (Server GC with DATAS enabled, no `DOTNET_GC*` overrides required); see [container garbage collection](scaling-and-performance.md#container-garbage-collection-gc) for benchmark findings and optional override knobs.
- Health checks: ALB target group on `/healthz/ready`; container health on `/healthz/live`.
- Inject secrets via ECS task-definition `secrets` from Secrets Manager or SSM Parameter Store.
- Supply the operation key-ring certificate: any deployment with a database outside Development and Test refuses to start without `Operations__SecretChannel__KeyRingCertificatePath` (a mounted PKCS#12), or `Operations__SecretChannel__KeyRingCertificatePkcs12` set to a Secrets Manager reference when the task cannot mount the file. Where no certificate can be created, set `Operations__SecretChannel__KeyRingSecret` instead to a random secret of at least 43 characters (for example a Secrets Manager generated string injected through task-definition `secrets`). Keep that secret for the life of the database and restore it with every database restore: a ring wrapped with one secret cannot be read with another, so turn secret rotation off; the server refuses to use the ring and names both fingerprints when they differ. A build older than this setting cannot start on a secret-only install, so application rollback past it needs a certificate-based install. When a certificate is also configured it keeps wrapping new keys, and keys wrapped with either stay readable. Retain that certificate and its private key while certificate-wrapped keys remain: setting `KeyRingSecret` does not rewrap existing keys, and startup refuses a secret-only configuration for such a ring.
- Behind CloudFront to an ALB over HTTP, the ALB overwrites `X-Forwarded-Proto` with `http` for its own hop, so token issuance and other HTTPS-only surfaces refuse requests. Forward the `CloudFront-Forwarded-Proto` header in the origin request policy, set the ALB's `routing.http.xff_header_processing.mode` attribute to `preserve`, and trust forwarded headers only from the VPC. The ALB must be reachable only through CloudFront: use an internal ALB behind a CloudFront VPC origin, or protect a public ALB with both a security group admitting only the `com.amazonaws.global.cloudfront.origin-facing` prefix list and a secret origin header set by your distribution. For the public ALB, forward to the target group only when the listener matches that secret header; the default listener action must return `403`. Keep the header name and value secret, and use HTTPS from CloudFront to the public ALB to protect them in transit. The prefix list admits every CloudFront distribution, so it cannot authenticate your distribution on its own. Follow [AWS's origin access guidance](https://docs.aws.amazon.com/AmazonCloudFront/latest/DeveloperGuide/restrict-access-to-load-balancer.html) before trusting these headers:

  ```bash
  ForwardedHeaders__Enabled=true
  ForwardedHeaders__ForwardLimit=1
  ForwardedHeaders__ProtoHeaderName=CloudFront-Forwarded-Proto
  ForwardedHeaders__KnownNetworks__0=10.0.0.0/16   # the VPC CIDR; ALB node addresses change
  ```

  The limit is one hop. CloudFront appends the viewer address to `X-Forwarded-For`, and with `preserve` the ALB passes that header on unchanged, so the last entry is the viewer and the immediate peer is the ALB inside the VPC. The server takes that last entry and ignores any addresses the viewer sent itself. With the ALB's default `append` mode the ALB adds the address CloudFront connected from. For a public ALB that is a CloudFront origin-facing address outside the VPC range, so the server would report CloudFront as the client; `preserve` with one hop works for public and VPC-origin ALBs alike.

  Do not forward the viewer's `X-Forwarded-Host` in the origin request policy: neither CloudFront nor the ALB overwrites it, and the server applies it from a trusted hop. Set `Public__BaseUrl` (and `HostValidation__AllowedHosts__<n>` if you list hosts) to the distribution's host.

  Do not set `ASPNETCORE_FORWARDEDHEADERS_ENABLED`: it trusts forwarded headers from every peer and reads the ALB's `X-Forwarded-Proto`.
- Canary rollouts: provision a stable and a canary ECS service on two ALB target groups, then drive weighted traffic shifts through Honua's deploy API (backend `honua-aws-ecs-alb`) with an automatic telemetry gate — see [Upgrade and roll back](upgrade-and-rollback.md).

```bash
aws ecs describe-services --cluster honua-prod --services honua-server \
  --query 'services[0].deployments[].{status:status,running:runningCount,taskDef:taskDefinition}'
```

## AWS Lambda

Lambda production images are built from [`docker/Dockerfile.lambda.aot`](../../../docker/Dockerfile.lambda.aot); the explicitly suffixed JIT debug image uses [`docker/Dockerfile.lambda`](../../../docker/Dockerfile.lambda). The published JIT image removes `/usr/local/bin/aws-lambda-rie` (CVE-2026-111943). Local emulation keeps that binary: `docker build --target local-emulation -f docker/Dockerfile.lambda .`. The Lambda host shim lives in [`docker/cloud`](../../../docker/cloud).

- Use the single-architecture `x86_64` (amd64) `*-lambda-aot` image from same-region ECR behind API Gateway or a function URL, with the function's architecture set to `x86_64`. Lambda is Preview in 2026.1. The release manifest pins `awsLambdaArchitecture: x86_64`, and the 2026.1 bill rejects any other Lambda architecture.
- Set `HONUA_SKIP_MIGRATIONS=true` and run migrations out-of-band — concurrent cold starts must not race migrations.
- Publish numeric versions and route traffic through an alias; canary weight shifting and automatic promote/rollback use the deploy backend `honua-gitops-aws-lambda`.
- `v*` release tags publish the Lambda AOT image as `vX.Y.Z-lambda-aot-amd64` (the `x86_64` variant, which the unsuffixed `vX.Y.Z-lambda-aot` tag also resolves to). `vX.Y.Z-lambda-aot-arm64` is unsupported in 2026.1. Nightly amd64 tags keep the `nightly-lambda-aot-<sha7>-amd64` shape.

```bash
aws lambda update-function-code --function-name honua-prod \
  --image-uri 123456789012.dkr.ecr.us-east-1.amazonaws.com/honua-server:v1.2.3-lambda-aot
aws lambda publish-version --function-name honua-prod
```

### Keep settings out of the 4 KB Lambda environment

AWS Lambda caps a function's environment variables at 4 KB in total. A release cell already
uses most of it, so move settings into a **settings document**: one Secrets Manager secret whose
value is a JSON object of configuration keys. The function environment then carries a single
reference:

```bash
HONUA_SETTINGS_DOCUMENT=aws:secretsmanager:honua/prod/settings
```

`Settings__Document` is an accepted alternative spelling; setting both to different values refuses
startup. A secret name resolves in the function's own account and region (`AWS_REGION`, which
Lambda always sets); use the full ARN for a secret in another account or region.

Store the document as the secret's string value. Nested objects map to `Section:Key` exactly like
`appsettings.json`, arrays map to `Section:0`, `Section:1`, and flat `Section__Key` names work too.
This document moves CORS origins, the operation-policy rules, and the Bedrock and Amazon Location
settings out of the environment:

```json
{
  "Cors": {
    "AllowedOrigins": ["https://maps.example.com", "https://console.example.com"]
  },
  "Operations": {
    "Policy": {
      "Enabled": true,
      "DefaultDecision": "Allow",
      "Rules": [
        { "OperationId": "service.publish", "Decision": "RequireApproval", "ApprovalLane": "release" },
        { "OperationId": "*", "Role": "viewer", "Decision": "Deny" }
      ]
    }
  },
  "StudioAiProxy": {
    "Enabled": true,
    "DefaultProvider": "bedrock",
    "Providers": {
      "bedrock": {
        "Kind": "bedrock",
        "Region": "us-east-1",
        "Model": "us.anthropic.claude-sonnet-4-6"
      }
    }
  },
  "Geocoding": {
    "Providers": {
      "AmazonLocation": {
        "Enabled": true,
        "Region": "us-east-1",
        "PlaceIndexName": "honua-prod-places",
        "UseIamRole": true
      }
    }
  },
  "AuditLog__ChainVerification__Key": "aws:secretsmanager:honua/prod/audit-chain-key"
}
```

For the complete Studio assistant configuration, including Console editor enablement, customer authorization, disclosure approval and invocation admission activation, follow [Studio assistant on Bedrock](studio-assistant-bedrock.md).

How the document behaves:

- **Precedence:** `appsettings*.json` < settings document < environment variables < command line.
  Any variable still set on the function overrides the same key in the document, so a one-off
  override never needs a document edit.
- **References inside the document:** a value can itself be an `aws:secretsmanager:` reference.
  Startup resolves it exactly as if it had come from the environment (the admin password,
  connection-encryption master key, audit-chain key, database connection strings,
  license content, key-ring certificate). Keep key material in its own secret and reference it;
  do not paste plaintext keys into the document.
- **Fail-closed:** an unreadable secret, a value that is not JSON, a root that is not a JSON
  object, a document larger than 64 KB, a key set twice, or a document that names another document
  refuses startup. The error names the document reference, never its content.
- **Logging:** startup logs one Information line with the number of keys loaded and the document
  reference. Values are never logged.
- **Reload:** the document is read once at cold start. A new version takes effect on the next
  cold start (publish a new function version to force one).

The execution role needs read access to the document secret, and to every secret the document
references:

```json
{
  "Effect": "Allow",
  "Action": "secretsmanager:GetSecretValue",
  "Resource": [
    "arn:aws:secretsmanager:us-east-1:123456789012:secret:honua/prod/settings-*",
    "arn:aws:secretsmanager:us-east-1:123456789012:secret:honua/prod/audit-chain-key-*"
  ]
}
```

If the secret uses a customer-managed KMS key, also grant `kms:Decrypt` on that key.

### How the control-plane event functions dispatch

The three control-plane event functions run with `ControlPlane__TriggerMode=Event`, and `HONUA_CONTROL_PLANE_LAMBDA_HANDLER` picks the handler: `batch-event` (alias `reconcile`) reconciles the execution job named by an EventBridge "Batch Job State Change" event's `detail.jobId`, `backstop` runs one execution-job sweep and one workflow-operation sweep, and `scheduled-tick` runs the tick named by the schedule's `{"kind": "<ScheduledTickKind>"}` input. Schedule `{"kind": "JobStoreRetention"}` every 10 minutes: it deletes jobs, job logs, result packages and leases past their retention, which no Lambda function does on its own. By default they run the `*-lambda-aot` image. Its Lambda Web Adapter posts every non-HTTP invocation as raw JSON to `POST /events` on `127.0.0.1:8080` (the adapter's `AWS_LWA_PASS_THROUGH_PATH`, default `/events`), and the server maps that route only when `HONUA_CONTROL_PLANE_LAMBDA_HANDLER` is set. The route runs the handler in-process and answers only loopback callers, so it needs no token. On these functions host validation also accepts a loopback Host header on a connection that is loopback at both ends, because the adapter's requests never carry the public hosts in `HostValidation__AllowedHosts`. The API function sets no selector, so it keeps strict host validation and has no `/events` route. An unknown selector returns `400` with `control_plane_lambda_handler_unknown`. On a cell without the system database, `batch-event`, `backstop`, and the `WorkflowSchedule`, `JobReconciliation`, and `GeoprocessingOutputSweep` ticks answer `503` with a capability-unavailable problem that names `missingDependency: system-database` (logged once per cold start at Warning), the other ticks run as usual, and any unexpected failure answers a problem+json `500` that names the exception type.

### MCP sessions on Lambda

A Lambda API function runs as many execution environments, and an MCP client's requests land on different ones, so the server picks the MCP session mode from the topology. With a system database, sessions are shared: any environment honours a session another minted, and `DELETE /mcp` ends it everywhere. Without one, sessions are stateless: the `Mcp-Session-Id` is a signed token carrying the negotiated workflow view and principal binding, keyed from `Mcp__SessionSigningKey` or, when that is unset, from the database connection string every environment already has. Any environment can then answer `tools/list` with the negotiated view. A stateless session lasts `Mcp__StatelessSessionLifetime` (default 8 hours) and cannot be revoked, so `DELETE /mcp` answers `405`. The `initialize` result reports the mode in `_meta["honua.io/session-mode"]` (`shared` or `stateless` on Lambda). See [Sessions across replicas](../connect/ai-agents-mcp.md#harden-the-mcp-endpoint-production).

### Background file imports run on AWS Batch

A Lambda instance is frozen as soon as it returns a response, so the API function never runs a background file import itself. With the system database and the GP Batch workload configured (`ControlPlane__ExecutionWorkloads__0__*`, `Backend=honua-aws-batch` and `TargetKind=AwsBatch`; `TargetKind` defaults to `KubernetesJob` on every workload, and the server refuses to start when the two disagree), the API stages the upload in file storage and submits a `FileImport` execution job to that same Batch queue and job definition. The job definition runs the generic server image. The batch backend starts it with `HONUA_OPERATION_ID` and `HONUA_JOB_KIND=FileImport`, so it runs in the execution-worker profile: it downloads the staged file, imports it, and exits. `GET /api/v1/admin/import/jobs/{jobId}` reports `runner: batch` and the Batch job id as `instanceId`. A dedicated `Kind=FileImport` workload takes precedence over the GP workload when one is configured. Imports larger than about 6 GiB ask for a larger job-definition tier through `batch.ephemeral_gib`.

A batch worker cannot read the API instance's local disk, so this path needs shared file storage on both the API function and the Batch job definition:

- `FileStorage__Provider=AwsS3`, `FileStorage__AwsS3__BucketName` and `FileStorage__AwsS3__Region` (optionally `FileStorage__AwsS3__KeyPrefix`) on the API function and in the GP job definition's environment;
- `s3:PutObject`, `s3:GetObject` and `s3:DeleteObject` on that bucket for the API function's role, and the same for the Batch job role (`gp_batch_data_bucket_enabled` and `gp_batch_data_bucket_arn` in the `aws-serverless` module);
- The system database (`ConnectionStrings__DefaultConnection`) on both, as GP jobs already require.

Without a Batch workload, or with host-local file storage, the API function refuses background imports with `503 Background import service not available` before it stages anything. The `import.background` capability reports `runner: unavailable` with `reasonCode` `durable-runner-required` or `shared-file-storage-required`. Imports below the background threshold still run synchronously.

On ECS, background imports use the shared PostgreSQL job store and the servers' own job workers (`runner: in-process`). Configure the system database and shared operation key ring. With multiple tasks, staged files must also be accessible to the task that executes the import.

### Budget database connections on Lambda

Every Lambda instance has its own connection pool, and an instance that is frozen between invocations runs nothing, pool pruning included, so it keeps its idle connections open. The three control-plane event functions (`batch-event` reconcile, `backstop`, `scheduled-tick`) are invoked by EventBridge and EventBridge Scheduler every minute, often on new instances, and on a small RDS class they can use up every connection slot (`53300: remaining connection slots are reserved`, after which new instances abort at the PostGIS preflight). The event functions therefore close their pooled database connections at the end of every invocation. This is `ControlPlane:Lambda:ReleaseConnectionsAfterInvocation` (`ControlPlane__Lambda__ReleaseConnectionsAfterInvocation`). It defaults to `true` when `HONUA_CONTROL_PLANE_LAMBDA_HANDLER` is set and `false` everywhere else, including the API function, which keeps its pool warm between requests. Each function's pool is still capped by `Limits__Connections__MaxConnectionPoolSize`: the `aws-serverless` module sets 8 for the API (`lambda_db_max_pool_size`), 2 for each control-plane function (`control_plane_db_max_pool_size`), and 4 for each GP Batch job (`gp_batch_db_max_pool_size`). Reserved concurrency caps how many instances each function can run. The worst case is the sum over functions of reserved concurrency times pool size, plus the Batch workers; keep that below the instance's `max_connections`. For production, put RDS Proxy between the functions and the database so that instance churn never reaches the database's connection limit.

### Start degraded when the database is out of connections

If the database is unreachable when an instance cold-starts, the instance starts in degraded mode instead of exiting. This covers no free connection slots (SQLSTATE `53300` or any other class `53` code), `57P03`, class `08` connection errors, timeouts and socket failures. Exiting would make every route return a 5xx without CORS headers and spin up more instances. The startup PostGIS preflight retries such a failure twice within about 1.5 seconds. It then reports the database as unavailable, not incompatible. With degraded start off, a database that refuses connections or is still starting up is first retried with backoff for up to `Database:StartupResilience:DatabaseStartingWait` (default 60 seconds), then gets the same two short retries before startup stops. Degraded start is on by default when `AWS_LAMBDA_FUNCTION_NAME` is set. An explicit `Database:StartupResilience:DegradedStartEnabled` or `HONUA_DB_DEGRADED_START` overrides that default, and `false` restores fail-fast. A degraded instance answers `/healthz/live` with 200 and `/healthz/ready` with 503 and the `X-Honua-Readiness-Reason: database-startup-degraded` header. The body names the startup phase and the failure class, for example `PostGIS preflight: SQLSTATE 53300 (class 53: insufficient resources)`, and never includes the connection string or the provider message. A background loop retries with backoff. Once a check succeeds it runs the deferred migrations, or the journal/schema guard when `HONUA_SKIP_MIGRATIONS=true`, and readiness turns ready. A database that is reachable but incompatible still stops startup, for example when the PostGIS extension is missing or the schema guard finds a schema that contradicts its journal. The API function and the control-plane event functions run the same server startup, so both behave this way. Hosts outside Lambda, GP Batch jobs included, keep the fail-fast default unless you turn degraded start on.

The preflight names its cause class in the startup log line and in the readiness body:

| Cause class | Meaning | Startup |
| --- | --- | --- |
| `connection-borrow-timeout` | No connection could be borrowed in time: the Npgsql pool was exhausted, or the RDS Proxy borrow queue timed out | Degrades |
| `connection-refused` | The endpoint refused or could not be reached (socket refused, host unreachable, SQLSTATE `08001`/`08004`) | Degrades |
| `auth` | The database rejected the credentials (SQLSTATE class `28`) | Degrades |
| `connection-unavailable` | Any other availability failure (`53300`, `57P03`, class `08`, a connect timeout) | Degrades |
| `incompatible-database` | The database answered but this build cannot use it (PostGIS missing or mismatched, a permanent TLS or protocol failure) | Stops startup |

A degraded readiness body reads, for example, `PostGIS preflight: connection-borrow-timeout (timeout)`. A fatal one logs `PostGIS preflight check failed (incompatible-database): ...`. A borrow timeout is no longer reported as `Database compatibility check failed`.

### Start degraded before migrations are applied

When `HONUA_SKIP_MIGRATIONS=true` and an instance cold-starts before the migration task has applied this release's migrations, the journal/schema guard finds a required migration not applied. With degraded start on (the Lambda default), the instance starts instead of exiting with `DatabaseSchemaFloorException`. `/healthz/ready` answers 503 with `X-Honua-Readiness-Reason: schema-floor` and names the missing migration script. The control-plane event routes (`/events` on the event functions, `/internal/control-plane/events/batch-job-state-change`, `/internal/control-plane/backstop/sweep` and `/internal/control-plane/scheduled-tick`) answer 503 with the problem code `control_plane_not_ready` and the same readiness header, so EventBridge and Scheduler retry the event. The same 503 applies while the database itself is unreachable (`database-startup-degraded`). A background loop re-checks the schema and turns ready once the migrations land. A database whose schema is newer than this build still stops startup. So does a schema that contradicts its journal (`SchemaExistsWithoutJournal` or `JournalClaimsMissingSchema`), including a raster baseline that exists but does not match the creation contract: the process exits 1 and writes the refusal message, and does not abort the runtime. When `raster_data`, `raster_statistics`, and `raster_tiles` already match that contract, startup records the raster baseline as adopted instead of refusing; see [Upgrading a journal that stops at 091](upgrade-and-rollback.md#upgrading-a-journal-that-stops-at-091). A required migration that is simply not applied yet still degrades, as above. An August journal through 091 is not a pure expand upgrade: the pending set includes `ContractAnnotated` scripts that need the one-shot approval nonce under the default `ContractApplyPolicy=Gate`.

### Session settings behind RDS Proxy

By default Honua sets `lock_timeout`, `statement_timeout` and `idle_in_transaction_session_timeout` (and `search_path` when `Database__Schema` is set) with a `SET` on every new database connection. Behind RDS Proxy a session-level `SET` [pins](https://docs.aws.amazon.com/AmazonRDS/latest/UserGuide/rds-proxy-pinning.html) the client connection to one database connection until the client disconnects. The proxy still caps the total number of database connections, but it cannot multiplex: demand above its ceiling waits up to the borrow timeout.

To let the proxy multiplex, move the settings onto the database role and tell Honua to stop setting them:

1. As an administrator, on the direct (non-proxy) endpoint, set the defaults on the role Honua connects as. The values below are the `Limits__Connections__*` defaults; use your configured values.

   ```sql
   ALTER ROLE "honua" SET lock_timeout = '30s';
   ALTER ROLE "honua" SET statement_timeout = '30s';
   ALTER ROLE "honua" SET idle_in_transaction_session_timeout = '60s';
   -- only when Database__Schema is set, for example to "honua":
   ALTER ROLE "honua" SET search_path = "honua", public;
   ```

   Role defaults apply to new sessions only. RDS Proxy keeps its database connections open, so let them recycle (or reboot the proxy's target) before you rely on the new values.

2. Set `Database__SessionSettings__Mode=role-defaults` on every function and job that connects through the proxy. Honua then issues no session `SET` on its main data source. The default, `connection`, keeps today's behaviour; use it for direct connections.

3. Optionally set `Database__QueryCache__EnableAutomaticCaching=false`. Honua's prepared-statement cache prepares frequently run queries on the server, and a server-side prepared statement is session state the proxy can also pin on.

At startup, in `role-defaults` mode, Honua reads the effective values once and logs a warning (event 5870) for each setting that is unset or differs from `Limits__Connections__*`, with the exact `ALTER ROLE` statement to run. It never fails startup over this and never runs `ALTER ROLE` itself. `GET /api/v1/admin/deploy/preflight?includeDiagnostics=true` reports the mode, the verification result (`verified`, `mismatch`, `pending` or `unavailable`) and the same statements under `databaseSessionSettings`. The mode covers the `DefaultConnection` data source only: named secure connections (`Database__SecureConnection__Name`), source-bound data sources, migrations and the PostGIS preflight still set their own values. With schema-per-tenant routing (`MultiTenancy__SchemaRouting__Enabled=true`) Honua still sets `search_path` per request, which pins.

See [Connection poolers and proxies](../../reference/configuration/data-sources/postgis.md#connection-poolers-and-proxies-rds-proxy-pgbouncer).

## Ops control plane and batch-compute backends

**ECS uses PostgreSQL for durable control-plane state.** Configure `ConnectionStrings__DefaultConnection` for every serving task. Durable execution jobs, queued imports, leases, deploy workflows and operation proposals share the system database. Use the same `Database__Schema` when overriding the default system schema. Back up and restore this database together with the operation key-ring material described above. Database availability and its backup/failover policy determine the durability of this state.

**Share the operation key ring across tasks and workers.** Outside Development and Test, a configured system database requires `Operations__SecretChannel__KeyRingCertificatePath` (with the PKCS#12 file mounted), `Operations__SecretChannel__KeyRingCertificatePkcs12`, or `Operations__SecretChannel__KeyRingSecret`. Use the same configured material on the serving tasks and Batch workers, and retain it for the lifetime of the database. The scoped capability handed to a custom-code job is stored in the job record protected with this ring, so database readers and backups do not hold it; a task that cannot read the ring never sees a usable capability, so such a job fails closed until a task holding the ring handles it. The AWS Batch job itself receives only a single-use redemption code that the worker exchanges for the capability when it starts, so `batch:DescribeJobs` does not reveal a live capability; deploy the custom-code worker images from the same release as the server, because an older worker image expects the capability in its environment and refuses to start. See the production key-ring guidance above before changing or restoring it. Shared job state does not make host-local files accessible to another task: use shared file storage for staged uploads and job outputs.

**The local batch-compute backends are single-host only.** The in-process `local` backend and the child-process `honua-local-process` pool track launched jobs in an in-process registry that cannot survive a host restart or be observed from another node. They are the zero-dependency executors for single-host / air-gapped deployments; they **cannot** work on:

- a **serverless** substrate (Lambda, Cloud Run), whose process and filesystem are frozen or torn down between invocations, or
- a **multi-node** deployment without a shared work directory, where a job launched on one node is invisible to its siblings.

On those substrates, route geoprocessing/import workloads to a remote batch backend (`honua-aws-batch` or a Kubernetes Job) instead. Declare the substrate so the server can fail closed rather than churn: set `ControlPlane:Substrate:Profile` to `MultiNode` or `Serverless` (serverless runtimes are also auto-detected from `AWS_LAMBDA_FUNCTION_NAME` / `K_SERVICE`), and `ControlPlane:Substrate:SharedWorkDir=true` if a multi-node deployment provides shared storage. When a local backend is registered on an incompatible substrate, the server raises a persistent Critical ops finding (`local-backend-substrate-incompatible`, visible via `GET /monitoring/health/comprehensive` and the ops-findings feed) instead of silently re-queuing doomed jobs.

**The remote batch worker runs a worker-only profile.** Every remote backend (AWS Batch, a Kubernetes Job, the local process pool) launches the same server image for one job and passes `HONUA_OPERATION_ID`, `HONUA_JOB_KIND`, `HONUA_WORKLOAD_NAME`, `HONUA_EXECUTION_ATTEMPT` and `HONUA_CONTRACT_VERSION`. Workload `env.*` parameters cannot override these. When `HONUA_OPERATION_ID` is set, the process starts as a single-job execution worker. It claims only the launched attempt in the shared PostgreSQL job store, runs its executor, records the result or the typed failure there, and exits. It serves no HTTP and runs no migrations. It never submits jobs to a batch backend, runs the control-plane reconcilers or scheduled background services, or starts the proposal gateway. Give the worker the same system database (`ConnectionStrings__DefaultConnection` and, if configured, `Database__Schema`) and operation key-ring material as the server. It refuses to start without a composed durable job store; configure the system database so it can claim the job and report its outcome. It does not need `batch:SubmitJob`. On a Kubernetes Job, give the worker those credentials through Secret references; see [Geoprocessing on Kubernetes Jobs](kubernetes.md#geoprocessing-on-kubernetes-jobs).

## Verify

After `terraform apply`, open `https://honua.example.com/healthz/ready` and expect `Ready`, then
publish and query a layer through the public hostname as in the
[quickstart](../../get-started/quickstart.md#4-publish-a-table-and-query-it-back). The honua-iac
repository's [validation lanes](https://github.com/honua-io/honua-iac/blob/trunk/docs/devops/terraform-validation.md) run the same checks
against a deployed environment.

## Troubleshoot

- **Serverless cold starts time out** — use the `-aot` image variants and confirm `HONUA_SKIP_MIGRATIONS=true`; migrations during cold start are the usual culprit.
- **Job/import endpoints return `503`** — on ECS, check the system PostgreSQL connection, shared operation key-ring configuration and required shared file storage.
- **Admin calls return 401** — confirm the secret store value actually reaches the container env as `HONUA_ADMIN_PASSWORD` and requests send it in the `X-API-Key` header.

## Next steps

- [Upgrade and roll back](upgrade-and-rollback.md)
- [Monitor Honua Server](monitoring.md)
- [Scale and tune performance](scaling-and-performance.md)
