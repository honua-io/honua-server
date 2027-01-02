---
type: guide
title: "How to choose the default or full serving image"
description: "Choose the image that includes your database stores while retaining file-format imports."
---
# How to choose the default or full serving image

The default serving image is the **Oracle-free native-AOT image with PostGIS as its only database
store**, on the plain chiseled runtime without ICU, published as a multi-arch OCI index
(`linux/arm64` primary deploy target, `linux/amd64` supported): the 2026.1 release channel,
tag-triggered `latest` and `vX.Y.Z` tags, and unsuffixed nightly and trunk tags all select it.
The chiseled JIT image remains available as the explicit `-jit` variant. Choose the JIT **full** image
when you need additional database stores. File-format support is a separate concern: the default keeps
the import/export readers, including GeoPackage, Shapefile, GeoTIFF and Parquet.
Importing a GeoPackage does not require a SQLite database-store provider.

**Tag selection:** do not add `-full` to an older pre-rc.2 tag and assume that
tag exists. Select only an image listed in the release's published artifacts,
verify its revision, and pin its digest.

## Choose a variant

| Your data sources | Variant |
|---|---|
| PostGIS tables and supported file imports | Default serving image |
| DuckDB, SQL Server, MySQL, Oracle, Redshift, Snowflake, Databricks, or REST read-through | Matching JIT full image |
| A store absent from the installed inventory | Stop and select a compatible published image before configuring it |

The full image includes the additional stores; it does not promote experimental
providers to supported production status or enable their feature gates. Oracle
and Snowflake retain their JIT runtime requirement. Check each provider's
[data-source reference](../../reference/configuration/data-sources/README.md).

## Deploy and check

1. Inventory the primary store, optional store configuration, warehouse gates,
   and Connections already saved in this installation. Include stores you
   intend to keep after the upgrade.
2. Select the same release revision in the required variant. The nightly full
   tag is `nightly-jit-<candidate-sha7>-full`; release full tags
   use the `-full` suffix. Confirm actual publication before use and
   retain the immutable digest for deployment and rollback.
3. Back up the installation and follow your normal
   [Compose](docker-compose.md), [Kubernetes](kubernetes.md), or
   [upgrade procedure](upgrade-and-rollback.md). Changing image variant does
   not replace migration and rollback checks.
4. After startup, inspect the authenticated capabilities manifest's data-store
   inventory through your installed Honua client, where your release documents
   one. An absent inventory means unknown
   availability; it does not mean that every store is supported. A registration
   also does not prove connectivity or permission to use a particular database.
5. Check readiness and open the expected Connection as the intended operator.
   Test a representative read before restoring normal traffic.

The new chiseled serving runtime has no shell or package manager. For deployment
health probes, use direct execution of `/app/honua-healthcheck --ready` for
readiness; omit `--ready` for liveness. Update the probe and compatible image
together. Older images lack this executable and must retain their existing
probe until upgraded. Pull-only Compose installations inherit the pinned
image's health check.

## Writable paths with a read-only root

The chiseled serving images run as UID/GID `1001:1001`. Their default writable
root is `/tmp/honua`; mount it as a writable volume owned by that user, or as
`--tmpfs /tmp/honua:rw,noexec,nosuid,size=512m,uid=1001,gid=1001,mode=750`.
The image pre-creates its writable directories. A mounted empty root must permit
UID 1001 to create child directories. Capacity depends on concurrent import and
geoprocessing workloads; 512 MiB is the smoke-test allocation and what the
packaged Compose files give the server. It holds one maximum upload (100 MB by
default) plus several concurrent GeoParquet responses, which are spooled there
before sending. If the scratch volume fills anyway, GeoParquet queries answer
`503` with `Retry-After` instead of a query error; retry once readers finish.

| Writes | Image default | Configuration |
| --- | --- | --- |
| Import staging, format extraction, spooling, materialized operation certificates, request buffering and other temporary files | `/tmp/honua` and `honua-*` children | `TMPDIR` (used by .NET `Path.GetTempPath()`) |
| Temporary-file service | `/tmp/honua/temp` | `TemporaryFiles__StorageDirectory` |
| Local file storage | `/var/lib/honua/storage` (mount a volume there) | `FileStorage__LocalStorage__BasePath` |
| Geoprocessing output | `/tmp/honua/honua-geoprocessing-outputs` | `Geoprocessing__Executors__OutputRootDirectory`; defaults under `TMPDIR` |
| Geoprocessing import staging | `/tmp/honua/honua-import-staging` | `Geoprocessing__Executors__ImportStagingDirectory`; defaults under `TMPDIR` |
| Native/user caches | `/tmp/honua/cache` | `XDG_CACHE_HOME` |
| User home and fallback data-protection keys | `/tmp/honua/.aspnet/DataProtection-Keys` | `HOME`; shared production keys are persisted in PostgreSQL |
| Logs | Standard output/error | An operator-added file sink must use a separately configured writable path |

The image sets every value above. Without `TemporaryFiles__StorageDirectory`, a server uses `honua-temp-<user>` under
`TMPDIR`, or under `/tmp` if `TMPDIR` is not set, so two accounts on one machine do not share a directory.

When moving the temporary root, set `HOME`, `TMPDIR`, `XDG_CACHE_HOME` and
`TemporaryFiles__StorageDirectory` together. Explicit geoprocessing overrides must
point at writable paths too. Local file storage holds uploads and attachments that
the database refers to, so it must survive restarts: mount a volume at
`/var/lib/honua/storage`, as the versioned Compose configuration does, or use
`FileStorage__Provider=AwsS3` or `AzureBlob`. Outside Development the server
refuses to start with Local storage under a temporary directory such as `/tmp`.
With a read-only root, that volume is the one writable path outside `/tmp/honua`. The server still starts when it
cannot write to `TMPDIR` or `TemporaryFiles__StorageDirectory`, or when the disk is full: it logs an error, the
`temporary-storage-unusable` finding opens, and the `temporary-storage` health check reports `Degraded` until uploads and exports that need the directory can work again. Diagnostics are disabled by default; enabling .NET diagnostic sockets
requires a writable `TMPDIR` or an explicit writable diagnostic socket path.

The image health check executes `/app/honua-healthcheck --ready` directly and
requires no shell. On ECS, point the load balancer's target group at `/healthz/live`; see the
[readiness probe contract](monitoring.md#readiness-probe-contract).
`scripts/ci/smoke-serving-formats.sh` starts the server with a read-only root,
mounts only `/tmp/honua`, and imports fixture files through the upload API.

The JIT images and the full native-AOT image use the `chiseled-extra` base, which
retains certificates, ICU and time-zone data. The default (PostGIS) native-AOT image
runs in invariant globalization mode on the plain `chiseled` base: it has no ICU, and
the build adds the time-zone data. Only SQL Server and Oracle need ICU, and neither
is in a PostGIS image. In invariant mode, workflow schedules accept IANA time-zone
IDs such as `America/New_York` but not Windows IDs such as `Pacific Standard Time`.
Every image adds DejaVu Sans, the GSSAPI dependency closure and libatomic.
The smoke exercises legend label glyphs, German ICU number formatting,
Honolulu's UTC offset and New York's winter/summer offsets in the built JIT runtime.

## Troubleshooting

- **Startup names an excluded store and the full variant:** use the matching
  full image. This can be caused by configured stores or retained Connections;
  deleting configuration alone does not remove a saved Connection.
- **You want to return to the default image:** first use the full image to remove
  unused additional-store Connections through normal administration. Review
  configuration and dependencies before switching back.
- **The image cannot be pulled:** check that the exact variant was published for
  that revision and platform. Do not silently substitute a moving channel tag.
- **A shell-based health probe fails:** pair the new image with its executable
  probe; do not disable readiness to make the deployment look healthy.

See [capability deployment profiles](capability-deployment-profiles.md) for
feature availability beyond the database-store inventory.
