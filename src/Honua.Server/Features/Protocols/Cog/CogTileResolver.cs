// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Tiles;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Features.Protocols.Cog;

internal interface ICogStandaloneTileResolver
{
    Task<CogStandaloneTileOutcome> ResolveStandaloneTileAsync(
        CogStandaloneTileRequest request,
        CancellationToken cancellationToken = default);
}

internal sealed record CogStandaloneTileRequest
{
    public required CogRegistration Registration { get; init; }

    public required TileIndex Tile { get; init; }

    public required CogTileOutputFormat OutputFormat { get; init; }

    public string? TenantId { get; init; }

    public bool AsyncRequested { get; init; }
}

internal sealed record CogStandaloneTileOutcome
{
    public RasterResult? Tile { get; init; }

    public string? ObjectETag { get; init; }

    public CogSupportEvaluation? SupportFailure { get; init; }

    public RasterAdmissionDecision? AdmissionDenial { get; init; }

    public bool IsNotFound => Tile is null && SupportFailure is null && AdmissionDenial is null;
}

internal sealed partial class CogTileResolver : ICogTileResolver, ICogStandaloneTileResolver
{
    private static readonly TimeSpan MetadataCacheDuration = TimeSpan.FromMinutes(30);
    internal const int MaxCompressedTileBytes = 128 * 1024 * 1024;

    internal static string MetadataCacheKey(long registrationId) => $"cog:metadata:{registrationId}";

    private readonly IEnumerable<ICloudRangeReader> _rangeReaders;
    private readonly ICogMetadataReader _metadataReader;
    private readonly ICogStore _cogStore;
    private readonly ILicenseEntitlementService? _licenseEntitlementService;
    private readonly IRasterAdmissionPolicy? _admissionPolicy;
    private readonly IMemoryCache _cache;
    private readonly ILogger<CogTileResolver> _logger;

    public CogTileResolver(
        IEnumerable<ICloudRangeReader> rangeReaders,
        ICogMetadataReader metadataReader,
        ICogStore cogStore,
        IMemoryCache cache,
        ILogger<CogTileResolver> logger,
        ILicenseEntitlementService? licenseEntitlementService = null,
        IRasterAdmissionPolicy? admissionPolicy = null)
    {
        _rangeReaders = rangeReaders;
        _metadataReader = metadataReader;
        _cogStore = cogStore;
        _licenseEntitlementService = licenseEntitlementService;
        _admissionPolicy = admissionPolicy;
        _cache = cache;
        _logger = logger;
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
        var request = new TileRequest(registration, new TileIndex(level, col, row), format, CogTileDecoder.MapOutputFormat(format));
        var outcome = await ResolveWithWarmCacheAsync(reader, request, cancellationToken).ConfigureAwait(false);
        return outcome.Tile;
    }

    public async Task<CogStandaloneTileOutcome> ResolveStandaloneTileAsync(
        CogStandaloneTileRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reader = RequireRangeReader(request.Registration);
        var tileRequest = new TileRequest(
            request.Registration,
            request.Tile,
            ToFallbackRasterFormat(request.OutputFormat),
            request.OutputFormat,
            request.TenantId,
            request.AsyncRequested);
        return await ResolveWithWarmCacheAsync(reader, tileRequest, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CogTileLookup> GetTileForLayerAsync(
        int layerId,
        int level,
        int row,
        int col,
        RasterFormat format,
        CancellationToken cancellationToken = default)
    {
        var cogs = await _cogStore.ListByLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        if (cogs.Length == 0)
        {
            return new CogTileLookup(null, false);
        }

        if (!IsCloudCogEntitled())
        {
            return new CogTileLookup(null, true);
        }

        var tileBounds = TileMath.GetTileBounds(col, row, level);
        foreach (var cog in cogs)
        {
            if (_cache.TryGetValue(MetadataCacheKey(cog.Id), out CachedCogMetadata? cached)
                && cached is not null
                && !ExtentIntersectsTile(cached.Metadata, tileBounds))
            {
                continue;
            }

            var tile = await TryGetTileSafeAsync(
                    new TileRequest(cog, new TileIndex(level, col, row), format, CogTileDecoder.MapOutputFormat(format)),
                    cancellationToken)
                .ConfigureAwait(false);
            if (tile is not null)
            {
                return new CogTileLookup(tile, false);
            }
        }

        return new CogTileLookup(null, false);
    }

    private ICloudRangeReader RequireRangeReader(CogRegistration registration)
        => _rangeReaders.FirstOrDefault(r => r.Provider == registration.Provider)
            ?? throw new InvalidOperationException($"No range reader configured for provider {registration.Provider}.");

    private async Task<CogStandaloneTileOutcome> ResolveWithWarmCacheAsync(
        ICloudRangeReader reader,
        TileRequest request,
        CancellationToken cancellationToken)
    {
        var cacheKey = MetadataCacheKey(request.Registration.Id);
        if (_cache.TryGetValue(cacheKey, out CachedCogMetadata? cached) && cached is not null)
        {
            var memoryAttempt = await TryServePinnedAsync(reader, new PinnedServeRequest(request, cached, "memory"), cancellationToken)
                .ConfigureAwait(false);
            if (memoryAttempt.Handled)
            {
                return memoryAttempt.Outcome;
            }

            _cache.Remove(cacheKey);
        }
        else if (TryBuildPersistedCacheEntry(request.Registration) is { } persisted)
        {
            _cache.Set(cacheKey, persisted, new MemoryCacheEntryOptions { SlidingExpiration = MetadataCacheDuration });
            var persistedAttempt = await TryServePinnedAsync(reader, new PinnedServeRequest(request, persisted, "persisted"), cancellationToken)
                .ConfigureAwait(false);
            if (persistedAttempt.Handled)
            {
                return persistedAttempt.Outcome;
            }

            _cache.Remove(cacheKey);
        }

        var loaded = await LoadAndCacheMetadataAsync(reader, new MetadataLoadRequest(cacheKey, request.Registration), cancellationToken)
            .ConfigureAwait(false);
        return loaded is null
            ? new CogStandaloneTileOutcome()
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
            return (true, outcome);
        }
        catch (CloudFileRevisionChangedException)
        {
            return (false, new CogStandaloneTileOutcome());
        }
    }

    private static CachedCogMetadata? TryBuildPersistedCacheEntry(CogRegistration registration)
    {
        if (registration.Metadata is null
            || !CogIfdCacheSerializer.TryDeserialize(registration.IfdCache, out var persisted)
            || persisted is null)
        {
            return null;
        }

        var overviewLevels = CogIfdCacheSerializer.ToOverviewLevels(persisted);
        var hydratedMetadata = registration.Metadata with { OverviewLevels = overviewLevels };
        return new CachedCogMetadata(hydratedMetadata, persisted.ETag, persisted.ObjectSizeBytes);
    }

    private bool IsCloudCogEntitled()
        => _licenseEntitlementService?.CheckEntitlement("raster.cloud-cog-serving").IsActive ?? true;

    private async Task<RasterResult?> TryGetTileSafeAsync(TileRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await GetTileAsync(request.Registration, request.Tile.Z, request.Tile.Y, request.Tile.X, request.Format, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentional catch-all: scanning a mosaic for a tile must not abort remaining COGs when one fails.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CogLog.MetadataScanFailed(_logger, ex, request.Registration.Id);
            return null;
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
        _cache.Set(load.CacheKey, entry, new MemoryCacheEntryOptions { SlidingExpiration = MetadataCacheDuration });
        return entry;
    }

    private async Task<CogStandaloneTileOutcome> ServeTileWithPinnedMetadataAsync(
        ICloudRangeReader reader,
        PinnedServeRequest serve,
        CancellationToken cancellationToken)
    {
        var metadata = serve.Pinned.Metadata;
        var support = CogSupportMatrix.Evaluate(metadata, serve.Request.OutputFormat);
        if (!support.IsSupported)
        {
            if (support.Disposition == CogSupportDisposition.UnsupportedCompression)
            {
                CogLog.UnsupportedCompression(_logger, metadata.Compression, serve.Request.Registration.Id);
            }

            return new CogStandaloneTileOutcome { SupportFailure = support, ObjectETag = serve.Pinned.ETag };
        }

        if (ResolveTileSource(metadata, serve.Request.Tile) is not { } source)
        {
            CogLog.CogTileNotFound(_logger, serve.Request.Registration.Id, serve.Request.Tile.Z, serve.Request.Tile.Y, serve.Request.Tile.X);
            return new CogStandaloneTileOutcome { ObjectETag = serve.Pinned.ETag };
        }

        var (tileData, denial) = await ReadAdmittedTileBytesAsync(
                reader,
                new TileReadSpec(serve.Request, serve.Pinned, source),
                cancellationToken)
            .ConfigureAwait(false);
        if (denial is not null)
        {
            return new CogStandaloneTileOutcome { AdmissionDenial = denial, ObjectETag = serve.Pinned.ETag };
        }

        var decoded = tileData is null ? null : DecodeResolvedTile(serve, source, tileData);
        return new CogStandaloneTileOutcome { Tile = decoded, ObjectETag = serve.Pinned.ETag };
    }

    private RasterResult? DecodeResolvedTile(PinnedServeRequest serve, CogTileSource source, byte[] tileData)
    {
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
            },
            tileData,
            _logger);
    }

    private async Task<(byte[]? Data, RasterAdmissionDecision? Denial)> ReadAdmittedTileBytesAsync(
        ICloudRangeReader reader,
        TileReadSpec spec,
        CancellationToken cancellationToken)
    {
        var offset = spec.Source.Overview.TileOffsets[spec.Source.TileIndex];
        var length = spec.Source.Overview.TileByteCounts[spec.Source.TileIndex];
        if (!IsTileByteRangeInObject(spec, offset, length))
        {
            return (null, null);
        }

        using var admission = AdmitTileWork(spec, length);
        if (admission is not null && !admission.IsAdmitted)
        {
            return (null, admission);
        }

        var maxCompressedBytes = _admissionPolicy is not null
            ? Math.Min(MaxCompressedTileBytes, _admissionPolicy.CurrentOptions.MaxObjectRangeBytes)
            : MaxCompressedTileBytes;
        if (length > maxCompressedBytes)
        {
            CogLog.CogTileNotFound(_logger, spec.Request.Registration.Id, spec.Request.Tile.Z, spec.Request.Tile.Y, spec.Request.Tile.X);
            return (null, null);
        }

        var tileData = await reader.ReadRangeAsync(
            spec.Request.Registration.Bucket,
            spec.Request.Registration.ObjectKey,
            offset,
            length,
            spec.Pinned.ETag,
            cancellationToken).ConfigureAwait(false);
        return (tileData.Length == length ? tileData : null, null);
    }
}
