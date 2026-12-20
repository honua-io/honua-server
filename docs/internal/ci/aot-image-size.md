---
type: reference
title: "PostGIS Native AOT image size breakdown"
description: "Measured layer, file, OS package, and ILC closure breakdown for the default PostGIS Native AOT serving image (#10315)."
---
# PostGIS Native AOT image size breakdown

This document records the measured size floor for the default PostGIS Native AOT
serving image (`docker/Dockerfile.aot`, `HonuaStoreProfile=postgis`,
`HonuaBuildProfile=full`, `HonuaProtocolProfile=all`, `InvariantGlobalization=true`)
and explains why `scripts/ci/measure-serving-image.py` sets `ga` to `350_000_000`
uncompressed bytes (`rc` remains `370_000_000`).

Measurements below come from the CI `store-image-postgis-aot` and
`store-image-postgis-aot-arm64` artifacts in run `50127007510`
(revision `60c1b5c15a0c201845a477f71110a3baea844086`), measured with
`size_method: verified-uncompressed-layer-bytes`.

## Summary (amd64 vs arm64)

| Metric | linux/amd64 | linux/arm64 (primary) | Delta (amd64 − arm64) |
| --- | ---: | ---: | ---: |
| Uncompressed OCI layer bytes | 332,416,512 (332.4 MB) | 285,292,032 (285.3 MB) | +47,124,480 (+47.1 MB) |
| Compressed OCI layer bytes (`tar+gzip`) | 140,768,725 (140.8 MB) | 116,074,571 (116.1 MB) | +24,694,154 (+24.7 MB) |
| `docker_storage_bytes` (`docker image inspect .Size`) | 475,453,465 (475.5 MB) | 284,266,739 (284.3 MB) | — |
| Baseline uncompressed bytes (prior JIT image) | 560,204,800 (560.2 MB) | 575,026,688 (575.0 MB) | — |
| Saved vs baseline | 227,788,288 (227.8 MB) | 289,734,656 (289.7 MB) | — |
| `app/` total (`app_bytes`) | 307,742,240 (307.7 MB, 92.6%) | 261,652,520 (261.7 MB, 91.7%) | +46,089,720 (+46.1 MB) |
| Non-`app/` (OS/runtime, fonts, tzdata, tar overhead) | 24,674,272 (24.7 MB, 7.4%) | 23,639,512 (23.6 MB, 8.3%) | +1,034,760 (+1.0 MB) |

`app/Honua.Server` accounts for **+45,940,312 bytes (+45.9 MB)** of the 47.1 MB
gap between `amd64` and `arm64`.

## `app/` file breakdown

| File | linux/amd64 | linux/arm64 | Purpose / keep rationale |
| --- | ---: | ---: | --- |
| `app/Honua.Server` | 292,991,032 (88.1%) | 247,050,720 (86.6%) | Native AOT server binary (already stripped) |
| `app/libSkiaSharp.so` | 11,163,064 (3.4%) | 10,840,880 (3.8%) | Self-contained `NoDependencies` renderer (required by `FORMAT_FILES` and `verify-native.sh`) |
| `app/admin-openapi.json` | 1,835,548 (0.6%) | 1,835,548 (0.6%) | Served at runtime by `AdminEndpoints` via `OgcOpenApiSpecUtilities` |
| `app/libe_sqlite3.so` | 1,470,824 (0.4%) | 1,534,416 (0.5%) | GeoPackage import/export (required by `FORMAT_FILES`) |
| Other `app/` files (19 files) | 281,772 (0.08%) | 390,956 (0.14%) | Config JSON, OGC OpenAPI specs, scene fixtures, `LICENSE`, `THIRD-PARTY-NOTICES.md`, `honua-entrypoint`, `honua-healthcheck` |

The 109 KB difference in other `app/` files comes from 64 KiB ELF page-alignment
padding on AArch64 for `honua-entrypoint` (71,448 B vs 16,888 B) and
`honua-healthcheck` (72,184 B vs 17,560 B).

## Non-`app/` OS and runtime layer (`runtime-dpkg-status`)

Total installed size reported by dpkg: **27,725 KiB** across 20 packages on
`amd64`, and **26,700 KiB** across 19 packages on `arm64`
(`openssl-provider-legacy` is present only on `amd64`).

| Package (amd64 `Installed-Size`) | KiB | Purpose |
| --- | ---: | --- |
| `libssl3t64` | 7,996 | TLS / OpenSSL runtime |
| `libc6` | 5,800 | glibc runtime (required by native libraries) |
| `libstdc++6` | 3,256 | C++ runtime required by native libraries |
| `openssl` | 2,523 | OpenSSL tooling/runtime slice |
| `fonts-dejavu-core` | 2,292 | Pinned font (`DejaVuSans.ttf`) for `NoDependencies` SkiaSharp |
| `tzdata` | 1,359 | IANA time zone IDs (absent from plain chiseled base) |
| `libkrb5-3` | 1,051 | GSSAPI/Kerberos closure |
| `libzstd1` | 799 | zstd compression |
| `libgssapi-krb5-2` | 442 | GSSAPI/Kerberos closure |
| `base-files` | 440 | Chiseled rootfs layout |
| `openssl-provider-legacy` | 425 | OpenSSL legacy provider (`amd64` only) |
| `ca-certificates` | 315 | TLS root CA bundle |
| `libk5crypto3` | 258 | GSSAPI/Kerberos closure |
| `libgcc-s1` | 201 | GCC support library |
| `zlib1g` | 169 | zlib compression |
| `libkrb5support0` | 137 | GSSAPI/Kerberos closure |
| `gcc-16-base` | 105 | GCC runtime base |
| `libcom-err2` | 66 | GSSAPI/Kerberos closure |
| `libatomic1` | 49 | Atomic operations runtime library |
| `libkeyutils1` | 42 | GSSAPI/Kerberos closure |

The OS layer is already chiseled without ICU, a shell, or a package manager.
No safe multi-megabyte cut remains in the OS layer or non-binary `app/` files
without removing TLS, fonts, time zones, Kerberos, GeoPackage, or map rendering.

## Why `amd64` is 45.9 MB larger than `arm64`

Diffing `build-evidence/Honua.Server.ilc.rsp` between `amd64` and `arm64` shows
an identical set of **490 referenced assemblies**. Excluding target architecture
and output paths, the only ILC flag differences are:

| Setting | linux/amd64 | linux/arm64 |
| --- | --- | --- |
| Optimization preference | `--Ot` (`OptimizationPreference=Speed`) | `--Os` (`OptimizationPreference=Size`) |
| Identical method body folding | `--methodbodyfolding:generic` | `--methodbodyfolding:all` (`IlcFoldIdenticalMethodBodies=true`) |

Both arches already use `--dehydrate`, `--stacktracedata:frames`,
`InvariantGlobalization=true`, `StripSymbols=true`, `DebugType=None`, and
`DebugSymbols=false`.

## ILC reference closure (490 assemblies, identical on both arches)

| Group | Assembly count |
| --- | ---: |
| `System.*` | 178 |
| `Microsoft.AspNetCore.*` | 90 |
| `Microsoft.*` (other) | 81 |
| Other third-party (`BouncyCastle.Cryptography`, `Corvus.Text.Json`, `NetTopologySuite.*`, `Npgsql`, `Parquet`, `SkiaSharp`, `Serilog.*`, `Polly.*`, `NodaTime`, etc.) | 59 |
| `Honua.*` (all protocols and shared libraries) | 32 |
| `AWSSDK.*` | 18 |
| `Grpc.*` | 11 |
| `OpenTelemetry.*` | 11 |
| `Azure.*` | 9 |
| `Google.*` (`Google.Protobuf`) | 1 |

Because `HonuaBuildProfile=full` and `HonuaProtocolProfile=all` compile all 32
`Honua.*` assemblies plus cloud SDKs (`AWSSDK.*`, `Azure.*`), `Honua.Server`
alone exceeds the original ~200 MB target even on `arm64` with size
optimization enabled (**247.1 MB** binary, **285.3 MB** image).

## Trims already landed

- **Invariant globalization / plain chiseled base** (`docker/Dockerfile.aot`):
  removes ICU (~41 MB) on the default PostGIS image without SQL Server;
  `tzdata` (1.4 MB) keeps IANA time zone IDs working.
- **Native Parquet removal** (PR `#10975`, closing `#10861`): migrated all
  Parquet I/O to managed Parquet.Net, removing `ParquetSharpNative.so` (~26 MB).
- **ARM64 size optimization** (PR `#9817`): enabled `OptimizationPreference=Size`
  and `IlcFoldIdenticalMethodBodies=true` on `linux/arm64`.
- **Debug/asset stripping** (`docker/Dockerfile.aot`): `StripSymbols=true`,
  `DebugType=None`, `DebugSymbols=false`, `rm -rf /app/wwwroot`, and deleting
  `*.pdb` / `*.dbg`.
- **Budget alignment** (PR `#11234`, paired with `honua-release#1788`): aligned
  `IMAGE_SIZE_BUDGETS['ga']` in `scripts/ci/measure-serving-image.py` from
  `220_000_000` to `350_000_000` uncompressed bytes; `rc` remains `370_000_000`.

## Remaining levers if pushing below 285 MB (2027.1+)

These changes require an AOT build and live format-smoke proof before adoption:

1. **Enable `IlcFoldIdenticalMethodBodies=true` on `linux/amd64`** — already in
   production on `arm64`; reduces binary size without switching away from
   `OptimizationPreference=Speed` (trade-off: folded twin method names in stack
   traces). Requires updating `AotNativeLibraryRuntimeTests` and verifying the
   amd64 build and smoke test.
2. **Evaluate `OptimizationPreference=Size` on `linux/amd64`** — trades amd64
   CPU throughput for closing most of the 45.9 MB gap to `arm64`. Needs
   benchmark evidence plus updates to `scripts/ci/aot-publish-smoke.sh` and
   `scripts/ci/fixtures/validate-affected-ci-lanes.py`.
3. **Profile per-assembly contribution with `-p:IlcGenerateMapFile=true`** —
   quantifies how much of the 247.1 MB (`arm64`) / 293.0 MB (`amd64`) binary
   comes from `Honua.*`, `AWSSDK.*`, `Azure.*`, `BouncyCastle.Cryptography`,
   `NetTopologySuite.*`, and `Corvus.Text.Json`.
4. **Evaluate `UseSystemResourceKeys=true`** — strips framework exception
   message strings (supportability trade-off).
5. **Narrow default profile scope** — reaching ~200–220 MB uncompressed with
   the current stack requires trimming cloud SDKs (`HonuaBuildProfile=no-cloud`)
   or shipping modular protocol profiles instead of `HonuaProtocolProfile=all`.
