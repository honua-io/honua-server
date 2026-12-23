---
type: reference
title: "Nightly images follow certification"
description: "Which trunk sha the nightly container build images, and why it is the newest certified one rather than trunk HEAD."
---
# Nightly images follow certification

The nightly image follows certification, not the clock. honua-release's nightly
resolver (honua-release#376, R18) pins a server candidate only when the trunk sha
is both imaged (`nightly-<sha7>`, `nightly-aot-<sha7>` and
`nightly-lambda-aot-<sha7>-<arch>`) and certified: the newest completed
`schedule` or `workflow_dispatch` run of `ci.yml` on that exact sha concluded
`success` and every certification lane in it succeeded. `ci.yml` declares those
lanes once, as the job ids in its workflow-level `CERTIFICATION_LANE_JOBS`, and
`nightly-container-build.yml` reads that list through
`scripts/ci/select-certified-nightly-sha.py`. On trunk, the nightly images the
newest of the 100 latest trunk commits that is certified, never HEAD at cron
time. It builds and checks out that sha, stamps `HONUA_GIT_SHA` and the
`org.opencontainers.image.revision` label with it, and publishes the per-sha tags
above plus the dated and channel tags (`nightly`, `nightly-<yyyymmdd>`, `trunk`,
and the `-aot`, `-lambda-aot` and `-jit` variants), so those
channel tags now point at the newest certified image. The run log and step
summary name the chosen sha and its certifying run. When no commit in that
window qualifies, the run fails and lists the missing or unsuccessful lanes for
each of the newest candidates. Nothing is published. To image one specific sha, dispatch the
workflow on trunk with `candidate_sha=<full sha>`. That sha must itself be
certified.

## ECS-only candidate publication

To publish an official ECS candidate, dispatch Nightly Container Build on
`trunk` with `ecs_only=true`, the full certified `candidate_sha`, and the
intended `release_version`. The selected commit must include the ECS-only
workflow. If the workflow hands off to `nightly-candidate-<sha7>`, use that
run for the image digests and provenance.

This dispatch publishes the signed multi-architecture AOT serving image and
its Compose executor from the same commit. It mirrors only the AOT base
images and skips Lambda and JIT. The complete scheduled nightly remains the
source for consumers that require every image variant. Existing immutable
ECS tags must match the candidate and release version.

## Data-store variants

The default serving images contain the PostGIS store. Import and export formats remain
available, including GeoPackage, Shapefile, GeoTIFF and Parquet. SQLite supports file I/O;
it is not an additional server data store. The JIT runtime is chiseled-extra, with ICU,
rendering fonts and required native libraries, and no shell or package manager. The
native-AOT PostGIS image uses the plain chiseled runtime in invariant globalization mode,
with time-zone data and the same fonts and native libraries, and no ICU.

Use the JIT full variant for additional stores: `nightly-jit-full`,
`nightly-jit-<candidate-sha7>-full`, or a release's `-ecs-jit-full` tag. Pin the selected
image by digest. Full includes DuckDB, SQL Server, MySQL, Redshift, Snowflake,
Databricks and the REST read-through backend. Oracle (`Honua.Oracle` /
`Oracle.ManagedDataAccess.Core`) is excluded from all default builds and shipped images so
distributions carry no proprietary Oracle assemblies; build with
`--build-arg HONUA_STORE_PROFILE=full --build-arg HONUA_INCLUDE_ORACLE=true` (or
`-p:HonuaIncludeOracle=true`) to opt in. Oracle and Snowflake require the JIT
runtime; the full variant preserves that existing constraint. Both variants use the
same source revision and workflow. The full variant retains the JIT image's existing
support classification.

Configuring an additional primary store, secondary store section or warehouse feature
gate on the default image refuses startup and names the full variant. Explicitly disabled
store sections can remain in shared configuration. This does not change the default
PostGIS connection settings or enable experimental stores in the full variant.

The default image also omits the Kafka and NATS event-bus clients. Enabling
`FeatureChangeEvents:Sinks:Kafka` or `FeatureChangeEvents:Sinks:Nats` on it refuses startup; use the
full variant for those sinks.

Custom image builds use `HONUA_STORE_PROFILE=postgis` (default) or `full`. This axis
is independent of `HONUA_BUILD_PROFILE` and `HONUA_PROTOCOL_PROFILE`. Local `dotnet`
builds and existing provider tests retain the full store profile; an MSBuild publish can
select `-p:HonuaStoreProfile=postgis` explicitly.

The shell-free image provides `/app/honua-healthcheck`; use `--ready` for readiness
or omit it for liveness. `HONUA_HEALTH_PORT` selects the loopback port (default 8080).
The image's Docker health check probes readiness. Deployment probes must use direct execution. Pull-only Compose stacks inherit the
image health check, so pinned images retain their own probe. Older images lack the
new executable; retain their existing probe when pinning a pre-change image, and update the image
and probe together. The ECS module exposes `health_check_command` and
`health_check_port` for that transition.

Connection creation, updates, metadata validation and retained-revision activation reject stores absent from the image.
If an existing database contains such a Connection, startup refuses with the same full-image
instruction. Recover with the matching full image; remove an unused Connection through the
normal administration workflow before returning to the PostGIS-only image.

Connection clients should read the authenticated capability manifest's
`dataStores.installedProviders` before offering data-store providers. The list
comes from runtime registrations, so disabled or excluded providers are absent.
Do not infer availability from an image tag. A missing `dataStores` section means
the server has not advertised its inventory.

For a PostGIS-only deployment that needs additional stores, use the opt-in full
image for the same server revision, identified by `dataStores.fullImageTagSuffix`
(`-full`). Only use tags published for that revision. Variant publication is
separate from capability discovery; the hint does not guarantee a full tag exists
for an older revision. Enabling a provider may also require configuration and an
experimental opt-in. Restart after changing provider configuration, then read the
manifest again. File-format readers used by imports are independent of this list.

The Store Image Size workflow measures both JIT variants and the default AOT image.
Its artifacts contain before/after byte counts, publish file manifests, startup-refusal
logs, format smoke evidence and scan results. It verifies that default publish output
has no excluded store assemblies or native libraries, retains file I/O libraries, and
contains no satellite resource assemblies.

The Lambda AOT image also uses chiseled-extra, with the Lambda Web Adapter and
its existing full provider profile (including DuckDB). Fonts and native dependencies
are staged and verified during the build. Lambda uses the writable `/tmp/honua`
home, cache, temporary-file and local-storage paths; mount that directory when
running the image locally with a read-only root filesystem.

## One sha per image

Image contents, `HONUA_GIT_SHA`, the `org.opencontainers.image.revision`
label and annotation, and the build provenance all name one sha, and that sha
is the run's own commit. GitHub (`actions/attest-build-provenance`, read by
`gh attestation verify` as `sourceRepositoryDigest`) and BuildKit can only
attest the commit the run was started at. A trunk run that checked out an
older certified sha would publish an image whose labels and provenance
disagree, and no release gate can pin it (run 38072453832, honua-release#520).

So when the selected sha is not trunk head, the trunk run builds nothing. It
creates the lightweight tag `nightly-candidate-<sha7>` at the selected sha
(or accepts an existing tag only if it already names that sha), and it
dispatches `nightly-container-build.yml` again at that tag, unless a run on
that tag is already queued or running. The tag run checks that the tag names
its own commit and that the commit is still a certified trunk sha. It never
dispatches again, and it builds, attests and publishes the per-sha, dated and
channel tags the way a trunk build does. Its attestations carry
`sourceRepositoryRef refs/tags/nightly-candidate-<sha7>` instead of
`refs/heads/trunk`. When trunk head is itself the selected sha, the trunk run
builds in place as before. Every build and attest job also fails fast when the
candidate is not `github.sha`. To check an image:

```bash
gh attestation verify "oci://ghcr.io/honua-io/honua-server@<digest>" \
  --repo honua-io/honua-server --format json \
  | jq -r '.[].verificationResult.signature.certificate.sourceRepositoryDigest'
docker buildx imagetools inspect "ghcr.io/honua-io/honua-server:nightly-<sha7>" \
  --format '{{json .Image}}' | jq -r '.. | .Labels? // empty | ."org.opencontainers.image.revision"'
```

Both commands must print the same sha. A dispatched full matrix certifies like the scheduled one: when the
shard router resolves `run_all` (including an empty re-dispatch at an
already-verified head), `ci.yml` runs every lane, Build & Format Check,
.NET Foundation Tests and Python Integration Tests included. Pull requests still
skip by path.

## Release candidate full-ci receipts

Dispatch `ci.yml` on `trunk` with `full_ci=true`, `candidate_id=<sha256 of platform-lock.json>`, and
`candidate_server_digest=<sha256:...>` before trunk moves past the candidate source commit. GitHub
Actions dispatches `workflow_dispatch` runs only on a branch or tag ref, and `release-promise-receipt`
requires `github.ref == 'refs/heads/trunk'` so a non-trunk ref cannot mint a `full-ci` receipt. Lock
and dispatch the candidate before trunk moves; once trunk advances, a fresh candidate must be cut at
the new commit or a hold must pause merges until the candidate dispatch starts.

Each run dispatched with `candidate_id` runs in its own concurrency group keyed by both
`candidate_id` and `github.run_id`, so a scheduled full run, another candidate, or a repeated dispatch
for the same candidate never cancels or replaces it while it waits.

## Routed full runs

A merge range that changes only CI scripts (`scripts/ci/`) or Python tests (`tests/python/`)
after a green full run does not need the whole matrix again. A full run requested
through `full-ci-dispatch.yml` becomes a routed run instead, titled `CI routed <base>..<head>`: it runs the
lanes the range affects, chosen the same way as a trunk affected run, plus the
gates that always run, and inherits the previous full run's verdict for every
lane it skips. Its `routed-certification-receipt` artifact names the inherited
run, the routed range and the skipped jobs. The selector certifies a routed run
only with that receipt, and only when the range is still scripts and tests only,
the inherited sha is itself certified by the run the receipt names, and every
skipped certification lane is listed as inherited. A routed run without a
receipt never certifies. The twice-daily scheduled full runs never route.

## Dev images

`dev-image.yml` publishes `ghcr.io/honua-io/honua-server:dev-<sha7>` after each
green trunk affected run, so the dev stack follows trunk without waiting for
certification. It is the default AOT PostGIS-only image for amd64 and arm64,
boundary-verified and smoke-tested, versioned `<base>-dev.g<sha7>`, with no
release attestations. Dev images are never candidates: the immutable-tag guard
and the release manifest builder refuse `dev-*` tags. Dev images older than
seven days are pruned daily, and the newest one is always kept.
