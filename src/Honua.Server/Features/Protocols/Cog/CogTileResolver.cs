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

internal sealed class CogTileResolver : ICogTileResolver, ICogStandaloneTileResolver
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

    private bool IsTileByteRangeInObject(TileReadSpec spec, long offset, int length)
    {
        if (offset <= 0 || length <= 0)
        {
            return false;
        }

        if (offset > spec.Pinned.ObjectSizeBytes || length > spec.Pinned.ObjectSizeBytes - offset)
        {
            CogLog.CogTileNotFound(_logger, spec.Request.Registration.Id, spec.Request.Tile.Z, spec.Request.Tile.Y, spec.Request.Tile.X);
            return false;
        }

        return true;
    }

    private RasterAdmissionDecision? AdmitTileWork(TileReadSpec spec, long tileByteLength)
    {
        if (_admissionPolicy is null)
        {
            return null;
        }

        var estimate = RasterWorkEstimators.ForCogTile(spec.Pinned.Metadata, tileByteLength) with
        {
            TenantId = spec.Request.TenantId,
            AsyncRequested = spec.Request.AsyncRequested,
            PromotionProcessId = CogSupportMatrix.DefaultPromotionProcessId
        };
        return _admissionPolicy.Admit(estimate);
    }

    private static RasterFormat ToFallbackRasterFormat(CogTileOutputFormat outputFormat) => outputFormat switch
    {
        CogTileOutputFormat.Jpeg => RasterFormat.JPEG,
        CogTileOutputFormat.Tiff => RasterFormat.TIFF,
        CogTileOutputFormat.Cog => RasterFormat.COG,
        CogTileOutputFormat.Raw => RasterFormat.Raw,
        _ => RasterFormat.PNG
    };

    private static bool ExtentIntersectsTile(CogMetadata metadata, TileBounds tileBounds)
    {
        if (metadata.Srid != 3857)
        {
            return false;
        }

        var extent = metadata.Extent;
        if (extent.XMax <= extent.XMin || extent.YMax <= extent.YMin)
        {
            return true;
        }

        return extent.XMax > tileBounds.XMin
            && extent.XMin < tileBounds.XMax
            && extent.YMax > tileBounds.YMin
            && extent.YMin < tileBounds.YMax;
    }

    private static CogOverviewLevel? FindBestOverviewLevel(CogMetadata metadata, int requestedLevel)
    {
        if (metadata.OverviewLevels.Length == 0)
        {
            return null;
        }

        var extentWidth = metadata.Extent.XMax - metadata.Extent.XMin;
        var extentHeight = metadata.Extent.YMax - metadata.Extent.YMin;
        if (extentWidth <= 0 || extentHeight <= 0 || metadata.TileWidth <= 0 || metadata.TileHeight <= 0)
        {
            return metadata.OverviewLevels[0];
        }

        var requestedBounds = TileMath.GetTileBounds(0, 0, requestedLevel);
        var tileSpanX = requestedBounds.XMax - requestedBounds.XMin;
        var tileSpanY = requestedBounds.YMax - requestedBounds.YMin;
        if (tileSpanX <= 0 || tileSpanY <= 0)
        {
            return metadata.OverviewLevels[0];
        }

        var candidateResolutions = new (double ResolutionX, double ResolutionY)[metadata.OverviewLevels.Length];
        for (var i = 0; i < metadata.OverviewLevels.Length; i++)
        {
            var overview = metadata.OverviewLevels[i];
            candidateResolutions[i] = overview.Width > 0 && overview.Height > 0
                ? (extentWidth / overview.Width, extentHeight / overview.Height)
                : (0d, 0d);
        }

        var bestIndex = OverviewLevelSelector.SelectBestIndex(
            tileSpanX, tileSpanY, metadata.TileWidth, metadata.TileHeight, candidateResolutions);

        return bestIndex >= 0 ? metadata.OverviewLevels[bestIndex] : metadata.OverviewLevels[0];
    }

    private static CogTileSource? ResolveTileSource(CogMetadata metadata, TileIndex tile)
    {
        var overview = FindBestOverviewLevel(metadata, tile.Z);
        if (overview is not null && ResolveStoredTile(metadata, overview, tile) is { } storedIndex)
        {
            return new CogTileSource(overview, storedIndex, null);
        }

        if (metadata.Compression == "JPEG" || metadata.OverviewLevels.Length == 0)
        {
            return null;
        }

        var fullResolution = metadata.OverviewLevels.MaxBy(candidate => candidate.Width)!;
        for (var shift = 1; shift <= tile.Z && CogTileOverzoom.CanUpsample(metadata, shift); shift++)
        {
            var ancestor = new TileIndex(tile.Z - shift, tile.X >> shift, tile.Y >> shift);
            if (ResolveStoredTile(metadata, fullResolution, ancestor) is { } ancestorIndex)
            {
                var quadrantMask = (1 << shift) - 1;
                var quadrant = new CogOverzoomQuadrant(shift, tile.X & quadrantMask, tile.Y & quadrantMask);
                return new CogTileSource(fullResolution, ancestorIndex, quadrant);
            }
        }

        return null;
    }

    private static int? ResolveStoredTile(CogMetadata metadata, CogOverviewLevel overview, TileIndex tile)
        => TryResolveAlignedTileIndex(metadata, overview, tile, out var tileIndex)
            && tileIndex >= 0
            && tileIndex < overview.TileOffsets.Length
            && tileIndex < overview.TileByteCounts.Length
                ? tileIndex
                : null;

    private static bool TryResolveAlignedTileIndex(
        CogMetadata metadata,
        CogOverviewLevel overviewLevel,
        TileIndex tile,
        out int tileIndex)
    {
        tileIndex = -1;
        if (metadata.Srid != 3857)
        {
            return false;
        }

        var extentWidth = metadata.Extent.XMax - metadata.Extent.XMin;
        var extentHeight = metadata.Extent.YMax - metadata.Extent.YMin;
        if (extentWidth <= 0 || extentHeight <= 0 || overviewLevel.Width <= 0 || overviewLevel.Height <= 0)
        {
            return false;
        }

        var tileBounds = TileMath.GetTileBounds(tile.X, tile.Y, tile.Z);
        var overviewPixelWidth = extentWidth / overviewLevel.Width;
        var overviewPixelHeight = extentHeight / overviewLevel.Height;

        if (!TryResolvePixelCoordinate((tileBounds.XMin - metadata.Extent.XMin) / overviewPixelWidth, out var minPixelX)
            || !TryResolvePixelCoordinate((tileBounds.XMax - metadata.Extent.XMin) / overviewPixelWidth, out var maxPixelX)
            || !TryResolvePixelCoordinate((metadata.Extent.YMax - tileBounds.YMax) / overviewPixelHeight, out var minPixelY)
            || !TryResolvePixelCoordinate((metadata.Extent.YMax - tileBounds.YMin) / overviewPixelHeight, out var maxPixelY))
        {
            return false;
        }

        if (maxPixelX - minPixelX != metadata.TileWidth
            || maxPixelY - minPixelY != metadata.TileHeight
            || minPixelX < 0 || minPixelY < 0
            || maxPixelX > overviewLevel.Width || maxPixelY > overviewLevel.Height
            || minPixelX % metadata.TileWidth != 0 || minPixelY % metadata.TileHeight != 0)
        {
            return false;
        }

        var tileX = minPixelX / metadata.TileWidth;
        var tileY = minPixelY / metadata.TileHeight;
        var tilesAcross = (overviewLevel.Width + metadata.TileWidth - 1) / metadata.TileWidth;
        var tilesDown = (overviewLevel.Height + metadata.TileHeight - 1) / metadata.TileHeight;
        if (tileX < 0 || tileX >= tilesAcross || tileY < 0 || tileY >= tilesDown)
        {
            return false;
        }

        tileIndex = (tileY * tilesAcross) + tileX;
        return true;
    }

    private static bool TryResolvePixelCoordinate(double value, out int pixelCoordinate)
    {
        pixelCoordinate = -1;
        if (!double.IsFinite(value))
        {
            return false;
        }

        var rounded = Math.Round(value);
        if (Math.Abs(value - rounded) > 1e-3 || rounded < int.MinValue || rounded > int.MaxValue)
        {
            return false;
        }

        pixelCoordinate = (int)rounded;
        return true;
    }

    private sealed record CachedCogMetadata(CogMetadata Metadata, string ETag, long ObjectSizeBytes);

    private sealed record TileRequest(
        CogRegistration Registration,
        TileIndex Tile,
        RasterFormat Format,
        CogTileOutputFormat OutputFormat,
        string? TenantId = null,
        bool AsyncRequested = false);

    private sealed record MetadataLoadRequest(string CacheKey, CogRegistration Registration);

    private sealed record PinnedServeRequest(TileRequest Request, CachedCogMetadata Pinned, string MetadataSource);

    private sealed record TileReadSpec(TileRequest Request, CachedCogMetadata Pinned, CogTileSource Source);

    private sealed record CogTileSource(CogOverviewLevel Overview, int TileIndex, CogOverzoomQuadrant? Quadrant);
}
