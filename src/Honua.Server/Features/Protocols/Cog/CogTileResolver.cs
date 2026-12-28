// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Middleware;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Features.Protocols.Cog;

internal sealed partial class CogTileResolver : ICogTileResolver, IRenderedCogTileResolver
{
    private static readonly TimeSpan MetadataCacheDuration = TimeSpan.FromMinutes(30);
    internal const int MaxCompressedTileBytes = 128 * 1024 * 1024;

    internal static string MetadataCacheKey(
        CogRegistration registration,
        string? tenantId = null,
        string? schemaName = null)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var normalizedBucket = registration.Bucket ?? string.Empty;
        var normalizedKey = registration.ObjectKey ?? string.Empty;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"cog:metadata:t={FormatOptionalSegment(tenantId)}|s={FormatOptionalSegment(schemaName)}|id={registration.Id}|p={registration.Provider}|b={normalizedBucket.Length}:{normalizedBucket}|k={normalizedKey.Length}:{normalizedKey}");
    }

    private static string FormatOptionalSegment(string? value)
        => string.IsNullOrWhiteSpace(value) ? "0" : $"1:{value.Length}:{value}";

    private readonly IEnumerable<ICloudRangeReader> _rangeReaders;
    private readonly ICogMetadataReader _metadataReader;
    private readonly ICogStore _cogStore;
    private readonly ILicenseEntitlementService? _licenseEntitlementService;
    private readonly IMemoryCache _cache;
    private readonly ILogger<CogTileResolver> _logger;
    private readonly IRasterAdmissionPolicy? _admissionPolicy;
    private readonly NativeGeoprocessingWorkers? _nativeWorkers;
    private readonly ICogWarpedReader? _warpedReader;
    private readonly ITileMatrixSetRegistry? _tileMatrixSets;
    private readonly ICogFootprintTransformer? _footprints;
    private readonly ITenantContext? _tenantContext;
    private readonly ISchemaContext? _schemaContext;

    public CogTileResolver(
        IEnumerable<ICloudRangeReader> rangeReaders,
        ICogMetadataReader metadataReader,
        ICogStore cogStore,
        IMemoryCache cache,
        ILogger<CogTileResolver> logger,
        ILicenseEntitlementService? licenseEntitlementService = null)
    {
        _rangeReaders = rangeReaders;
        _metadataReader = metadataReader;
        _cogStore = cogStore;
        _licenseEntitlementService = licenseEntitlementService;
        _cache = cache;
        _logger = logger;
    }

    public CogTileResolver(CogTileResolverDependencies dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        _rangeReaders = dependencies.RangeReaders;
        _metadataReader = dependencies.MetadataReader;
        _cogStore = dependencies.CogStore;
        _licenseEntitlementService = dependencies.LicenseEntitlementService;
        _admissionPolicy = dependencies.AdmissionPolicy;
        _nativeWorkers = dependencies.NativeWorkers;
        _warpedReader = dependencies.WarpedReader;
        _tileMatrixSets = dependencies.TileMatrixSets;
        _footprints = dependencies.Footprints;
        _tenantContext = dependencies.TenantContext;
        _schemaContext = dependencies.SchemaContext;
        _cache = dependencies.Cache;
        _logger = dependencies.Logger;
    }

    public async Task<RasterResult?> GetTileAsync(
        CogRegistration registration,
        int level,
        int row,
        int col,
        RasterFormat format,
        CancellationToken cancellationToken = default)
    {
        var reader = RequireRangeReader(registration);
        var request = new TileRequest
        {
            Registration = registration,
            Tile = new TileIndex(level, col, row),
            Format = format,
            OutputFormat = CogTileDecoder.MapOutputFormat(format),
            IsForComposition = true,
        };
        var outcome = await ResolveWithWarmCacheAsync(reader, request, cancellationToken).ConfigureAwait(false);
        return new CogTileLookup(outcome.Tile, false) { Failure = DescribeRefusal(outcome), AdmissionDenial = outcome.AdmissionDenial, ReadFailed = outcome.ReadFailed }
            .GetResultOrThrow();
    }

    public async Task<RasterResult?> GetRenderedTileAsync(
        RenderedCogTileRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reader = RequireRangeReader(request.Registration);
        var tileRequest = new TileRequest
        {
            Registration = request.Registration,
            Tile = new TileIndex(request.Level, request.Col, request.Row),
            Format = request.Format,
            OutputFormat = CogTileDecoder.MapOutputFormat(request.Format),
            IsForComposition = true,
            RenderSpec = request.RenderSpec,
        };
        var outcome = await ResolveWithWarmCacheAsync(reader, tileRequest, cancellationToken).ConfigureAwait(false);
        return new CogTileLookup(outcome.Tile, false) { Failure = DescribeRefusal(outcome), AdmissionDenial = outcome.AdmissionDenial, ReadFailed = outcome.ReadFailed }
            .GetResultOrThrow();
    }

    public async Task<CogStandaloneTileOutcome> ResolveStandaloneTileAsync(
        CogStandaloneTileRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reader = RequireRangeReader(request.Registration);
        var tileRequest = new TileRequest
        {
            Registration = request.Registration,
            TileMatrixSetId = request.TileMatrixSetId,
            Tile = request.Tile,
            Format = ToFallbackRasterFormat(request.OutputFormat),
            OutputFormat = request.OutputFormat,
            TenantId = request.TenantId,
            AsyncRequested = request.AsyncRequested,
            RenderSpec = request.RenderSpec
        };
        return await ResolveWithWarmCacheAsync(reader, tileRequest, cancellationToken).ConfigureAwait(false);
    }

    // The first registration that covers the tile wins. A registration that fails does not hide a later
    // one that can answer, so its failure is reported only when no registration returns a tile.
    public async Task<CogTileLookup> GetTileForLayerAsync(
        CogLayerTileRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var cogs = await _cogStore.ListByLayerAsync(request.LayerId, cancellationToken).ConfigureAwait(false);
        if (cogs.Length == 0)
        {
            return new CogTileLookup(null, false);
        }

        if (!IsCloudCogEntitled())
        {
            return new CogTileLookup(null, true);
        }

        CogStandaloneTileOutcome? refusal = null;
        var readFailed = false;
        foreach (var cog in cogs)
        {
            var tileRequest = ToTileRequest(cog, request);
            if (_cache.TryGetValue(BuildMetadataCacheKey(cog, requestTenantId: null), out CachedCogMetadata? cached)
                && cached is not null
                && IsPinnedRegistrationHintCurrent(cog, cached)
                && CannotIntersectTile(cached.Metadata, tileRequest))
            {
                continue;
            }

            var outcome = await ResolveTileSafeAsync(tileRequest, cancellationToken).ConfigureAwait(false);
            if (outcome.Tile is { } tile)
            {
                return new CogTileLookup(tile, false) { ReadFailed = readFailed };
            }

            readFailed |= outcome.ReadFailed;
            if (refusal is null && (DescribeRefusal(outcome) is not null || outcome.AdmissionDenial is not null))
            {
                refusal = outcome;
            }
        }

        return new CogTileLookup(null, false) { Failure = refusal is null ? null : DescribeRefusal(refusal), AdmissionDenial = refusal?.AdmissionDenial, ReadFailed = readFailed };
    }

    private static TileRequest ToTileRequest(CogRegistration registration, CogLayerTileRequest request) => new()
    {
        Registration = registration,
        TileMatrixSetId = request.TileMatrixSetId,
        Tile = new TileIndex(request.Level, request.Col, request.Row),
        Format = request.Format,
        OutputFormat = CogTileDecoder.MapOutputFormat(request.Format)
    };

    private ICloudRangeReader RequireRangeReader(CogRegistration registration)
        => _rangeReaders.FirstOrDefault(r => r.Provider == registration.Provider)
            ?? throw new InvalidOperationException($"No range reader configured for provider {registration.Provider}.");

    private async Task<CogStandaloneTileOutcome> ResolveWithWarmCacheAsync(
        ICloudRangeReader reader,
        TileRequest request,
        CancellationToken cancellationToken)
    {
        var cacheKey = BuildMetadataCacheKey(request.Registration, request.TenantId);
        if (_cache.TryGetValue(cacheKey, out CachedCogMetadata? cached) && cached is not null)
        {
            if (IsPinnedRegistrationHintCurrent(request.Registration, cached))
            {
                var memoryAttempt = await TryServePinnedAsync(reader, new PinnedServeRequest(request, cached, "memory"), cancellationToken)
                    .ConfigureAwait(false);
                if (memoryAttempt.Handled)
                {
                    return memoryAttempt.Outcome;
                }
            }

            _cache.Remove(cacheKey);
        }
        else if (TryBuildPersistedCacheEntry(request.Registration) is { } persisted)
        {
            var persistedAttempt = await TryServePinnedAsync(reader, new PinnedServeRequest(request, persisted, "persisted"), cancellationToken)
                .ConfigureAwait(false);
            if (persistedAttempt.Handled)
            {
                CacheMetadataEntry(cacheKey, persisted);
                return persistedAttempt.Outcome;
            }

            _cache.Remove(cacheKey);
        }

        var loaded = await LoadAndCacheMetadataAsync(reader, new MetadataLoadRequest(cacheKey, request.Registration), cancellationToken)
            .ConfigureAwait(false);
        return loaded is null
            ? new CogStandaloneTileOutcome { ReadFailed = true }
            : await ServeTileWithPinnedMetadataAsync(reader, new PinnedServeRequest(request, loaded, "cloud"), cancellationToken)
                .ConfigureAwait(false);
    }

    private async Task<(bool Handled, CogStandaloneTileOutcome Outcome)> TryServePinnedAsync(
        ICloudRangeReader reader,
        PinnedServeRequest serve,
        CancellationToken cancellationToken)
    {
        try
        {
            var outcome = await ServeTileWithPinnedMetadataAsync(reader, serve, cancellationToken).ConfigureAwait(false);
            if (serve.MetadataSource is "persisted" or "memory"
                && outcome.Tile is null
                && outcome.AdmissionDenial is null
                && !await IsPinnedRevisionCurrentAsync(reader, serve, cancellationToken).ConfigureAwait(false))
            {
                return (false, new CogStandaloneTileOutcome());
            }

            return (true, outcome);
        }
        catch (CloudFileRevisionChangedException)
        {
            return (false, new CogStandaloneTileOutcome());
        }
    }

    private string BuildMetadataCacheKey(CogRegistration registration, string? requestTenantId)
        => MetadataCacheKey(
            registration,
            string.IsNullOrWhiteSpace(requestTenantId) ? _tenantContext?.TenantId : requestTenantId,
            _schemaContext?.CurrentSchema ?? SchemaContext.AmbientCurrentSchema);

    private static bool IsPinnedRegistrationHintCurrent(CogRegistration registration, CachedCogMetadata cached)
    {
        if (!string.IsNullOrWhiteSpace(registration.ObjectETag)
            && !string.Equals(registration.ObjectETag, cached.ETag, StringComparison.Ordinal))
        {
            return false;
        }

        return !registration.ObjectSizeBytes.HasValue
            || registration.ObjectSizeBytes.Value == cached.ObjectSizeBytes;
    }

    private static async Task<bool> IsPinnedRevisionCurrentAsync(
        ICloudRangeReader reader,
        PinnedServeRequest serve,
        CancellationToken cancellationToken)
    {
        var current = await reader.GetObjectMetadataAsync(
                serve.Request.Registration.Bucket,
                serve.Request.Registration.ObjectKey,
                cancellationToken)
            .ConfigureAwait(false);
        return current.SizeBytes == serve.Pinned.ObjectSizeBytes
            && !string.IsNullOrWhiteSpace(current.ETag)
            && string.Equals(current.ETag, serve.Pinned.ETag, StringComparison.Ordinal);
    }

    private void CacheMetadataEntry(string cacheKey, CachedCogMetadata entry)
    {
        _cache.Set(cacheKey, entry, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = MetadataCacheDuration
        });
    }

    private static CachedCogMetadata? TryBuildPersistedCacheEntry(CogRegistration registration)
    {
        if (registration.Metadata is null
            || CogIfdCacheSerializer.DeserializeOrNull(registration.IfdCache) is not { } persisted)
        {
            return null;
        }

        var overviewLevels = CogIfdCacheSerializer.ToOverviewLevels(persisted);
        var hydratedMetadata = registration.Metadata with { OverviewLevels = overviewLevels };
        return new CachedCogMetadata(hydratedMetadata, persisted.ETag, persisted.ObjectSizeBytes);
    }

    private bool IsCloudCogEntitled()
        => _licenseEntitlementService?.CheckEntitlement("raster.cloud-cog-serving").IsActive ?? true;

    private async Task<CogStandaloneTileOutcome> ResolveTileSafeAsync(TileRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await ResolveWithWarmCacheAsync(RequireRangeReader(request.Registration), request, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // An absent object is a missing tile (404), not a storage outage (503).
        catch (FileNotFoundException ex)
        {
            CogLog.MetadataScanFailed(_logger, ex, request.Registration.Id);
            return new CogStandaloneTileOutcome();
        }
        // Intentional catch-all: scanning a mosaic for a tile must not abort remaining COGs when one fails.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CogLog.MetadataScanFailed(_logger, ex, request.Registration.Id);
            return new CogStandaloneTileOutcome { ReadFailed = true };
        }
    }

    private async Task<CachedCogMetadata?> LoadAndCacheMetadataAsync(
        ICloudRangeReader reader,
        MetadataLoadRequest load,
        CancellationToken cancellationToken)
    {
        var objectMetadata = await reader.GetObjectMetadataAsync(
            load.Registration.Bucket, load.Registration.ObjectKey, cancellationToken).ConfigureAwait(false);
        if (objectMetadata.SizeBytes <= 0 || string.IsNullOrWhiteSpace(objectMetadata.ETag))
        {
            CogLog.MetadataScanFailed(
                _logger,
                new InvalidDataException("COG object has no usable ETag or size for a pinned tile read."),
                load.Registration.Id);
            return null;
        }

        var metadata = await _metadataReader.ReadMetadataAsync(
            new CogPinnedRangeReader(reader, objectMetadata.ETag),
            load.Registration.Bucket,
            load.Registration.ObjectKey,
            cancellationToken).ConfigureAwait(false);

        var ifdCache = metadata.OverviewLevels.Length > 0
            ? CogIfdCacheSerializer.Serialize(objectMetadata.ETag, objectMetadata.SizeBytes, metadata.OverviewLevels)
            : null;
        await _cogStore.UpdateMetadataAsync(load.Registration.Id, metadata, ifdCache, cancellationToken).ConfigureAwait(false);

        var entry = new CachedCogMetadata(metadata, objectMetadata.ETag, objectMetadata.SizeBytes);
        CacheMetadataEntry(load.CacheKey, entry);
        return entry;
    }

    private async Task<CogStandaloneTileOutcome> ServeTileWithPinnedMetadataAsync(
        ICloudRangeReader reader,
        PinnedServeRequest serve,
        CancellationToken cancellationToken)
    {
        if (MustReproject(serve))
        {
            return await TryServeWarpedTileAsync(serve, cancellationToken).ConfigureAwait(false);
        }

        var metadata = serve.Pinned.Metadata;
        if (CannotIntersectTile(metadata, serve.Request))
        {
            return LogTileNotFound(serve);
        }

        if (FindRenderError(serve) is { } renderError)
        {
            return new CogStandaloneTileOutcome { RenderError = renderError, ObjectETag = serve.Pinned.ETag };
        }

        var support = serve.Request.HasRenderParameters
            ? CogSupportMatrix.EvaluateForRender(metadata)
            : CogSupportMatrix.Evaluate(metadata, serve.Request.OutputFormat);
        if (!support.IsSupported)
        {
            if (support.Disposition == CogSupportDisposition.UnsupportedCompression)
            {
                CogLog.UnsupportedCompression(_logger, metadata.Compression, serve.Request.Registration.Id);
            }

            return new CogStandaloneTileOutcome { SupportFailure = support, ObjectETag = serve.Pinned.ETag };
        }

        return ResolveTileSource(metadata, serve.Request.Tile) is { } source && !NeedsWarpedRender(serve, source)
            ? await ServeStoredTileAsync(reader, (serve, source), cancellationToken).ConfigureAwait(false)
            : await TryServeWarpedTileAsync(serve, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CogStandaloneTileOutcome> ServeStoredTileAsync(
        ICloudRangeReader reader,
        (PinnedServeRequest Serve, CogTileSource Source) stored,
        CancellationToken cancellationToken)
    {
        var (serve, source) = stored;
        var spec = new TileReadSpec(serve.Request, serve.Pinned, source);
        if (TryGetValidatedTileRange(spec) is not { } range)
        {
            return new CogStandaloneTileOutcome { ObjectETag = serve.Pinned.ETag, ReadFailed = source.Overview.TileByteCounts[source.TileIndex] != 0 };
        }

        using var admission = await AdmitTileWorkAsync(spec, range.Length, cancellationToken).ConfigureAwait(false);
        if (admission is not null && !admission.IsAdmitted)
        {
            return new CogStandaloneTileOutcome { AdmissionDenial = admission, ObjectETag = serve.Pinned.ETag };
        }

        var tileData = await ReadValidatedTileBytesAsync(reader, (spec, range.Offset, range.Length), cancellationToken)
            .ConfigureAwait(false);
        var decoded = tileData is null ? null : DecodeResolvedTile((serve, source), tileData, cancellationToken);
        return new CogStandaloneTileOutcome { Tile = decoded, ObjectETag = serve.Pinned.ETag, ReadFailed = decoded is null };
    }

    private RasterResult? DecodeResolvedTile(
        (PinnedServeRequest Serve, CogTileSource Source) target,
        byte[] tileData,
        CancellationToken cancellationToken)
    {
        var (serve, source) = target;
        return CogTileDecoder.DecodeAndFormat(
            new CogTileDecodeContext
            {
                RegistrationId = serve.Request.Registration.Id,
                Tile = serve.Request.Tile,
                Format = serve.Request.Format,
                OutputFormat = serve.Request.OutputFormat,
                Metadata = serve.Pinned.Metadata,
                Overview = source.Overview,
                Quadrant = source.Quadrant,
                MetadataSource = serve.MetadataSource,
                RenderSpec = serve.Request.RenderSpec,
                CancellationToken = cancellationToken,
            },
            tileData,
            _logger);
    }

    private async Task<byte[]?> ReadValidatedTileBytesAsync(
        ICloudRangeReader reader,
        (TileReadSpec Spec, long Offset, int Length) target,
        CancellationToken cancellationToken)
    {
        var maxCompressedBytes = _admissionPolicy is not null
            ? Math.Min(MaxCompressedTileBytes, _admissionPolicy.CurrentOptions.MaxObjectRangeBytes)
            : MaxCompressedTileBytes;
        if (target.Length > maxCompressedBytes)
        {
            CogLog.CogTileNotFound(_logger, target.Spec.Request.Registration.Id, target.Spec.Request.Tile.Z, target.Spec.Request.Tile.Y, target.Spec.Request.Tile.X);
            return null;
        }

        var tileData = await reader.ReadRangeAsync(
            target.Spec.Request.Registration.Bucket,
            target.Spec.Request.Registration.ObjectKey,
            target.Offset,
            target.Length,
            target.Spec.Pinned.ETag,
            cancellationToken).ConfigureAwait(false);
        return tileData.Length == target.Length ? tileData : null;
    }
}
