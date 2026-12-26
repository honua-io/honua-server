// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Security;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Core.Features.Tiles.PMTiles;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Progress;
using Honua.Server.Features.Protocols.Tiles.PMTilesProxy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin.TileOperations;

internal sealed partial class TileOperationExecutionCore
{
    private readonly IUniversalProgressStore _progressStore;
    private readonly OutputCacheInvalidationService _cacheInvalidationService;
    private readonly TileOptions _tileOptions;
    private readonly TileLimits _tileLimits;
    private readonly ILogger _logger;
    private readonly int _maxTilesCeiling;
    private readonly ITileCacheGenerationCheckpointStore? _checkpointStore;

    private static readonly TimeSpan ProgressRetention = TimeSpan.FromHours(24);

    public TileOperationExecutionCore(
        IUniversalProgressStore progressStore,
        OutputCacheInvalidationService cacheInvalidationService,
        IOptions<TileOptions> tileOptions,
        IOptions<LimitsOptions> limitsOptions,
        ILogger logger,
        int maxTilesCeiling,
        ITileCacheGenerationCheckpointStore? checkpointStore = null)
    {
        _progressStore = progressStore ?? throw new ArgumentNullException(nameof(progressStore));
        _cacheInvalidationService = cacheInvalidationService ?? throw new ArgumentNullException(nameof(cacheInvalidationService));
        _tileOptions = tileOptions?.Value ?? throw new ArgumentNullException(nameof(tileOptions));
        _tileLimits = limitsOptions?.Value?.Tiles ?? throw new ArgumentNullException(nameof(limitsOptions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _maxTilesCeiling = Math.Max(1, maxTilesCeiling);
        _checkpointStore = checkpointStore;
    }

    internal Func<TileOperationProgress, CancellationToken, Task>? ProgressWriter { private get; init; }

    internal DateTimeOffset? JobCreatedAt { private get; init; }

    private Task WriteProgressAsync(TileOperationProgress progress, CancellationToken cancellationToken)
        => ProgressWriter != null
            ? ProgressWriter(progress, cancellationToken)
            : _progressStore.SetProgressAsync(progress.JobId, progress, ProgressRetention, cancellationToken);

    public async Task<TileOperationProgress> ExecuteAsync(
        TileOperationProgress started,
        TileOperationStartRequest request,
        IServiceProvider serviceProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(started);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(serviceProvider);

        var graphProvider = serviceProvider.GetRequiredService<IMetadataV2GraphProvider>();
        try
        {
            var tileSources = request.Operation is "seed" or "warm" or "archive" or "publish" or TileCacheExecutionSpecBuilder.ExportOperation
                ? await ResolveTileSourcesAsync(request, graphProvider, serviceProvider, cancellationToken).ConfigureAwait(false)
                : new Dictionary<int, TileSource>();

            var opArgs = new TileSeedOperationArgs { Progress = started, Request = request, GraphProvider = graphProvider, TileSources = tileSources, ServiceProvider = serviceProvider };
            return request.Operation switch
            {
                "seed" => await ExecuteSeedOrWarmAsync(CreateSeedInput(opArgs), cancellationToken).ConfigureAwait(false),
                "warm" => await ExecuteSeedOrWarmAsync(CreateWarmInput(opArgs), cancellationToken).ConfigureAwait(false),
                "invalidate" => await ExecuteInvalidationAsync(started, request, graphProvider, cancellationToken).ConfigureAwait(false),
                "purge" => await ExecuteInvalidationAsync(started, request, graphProvider, cancellationToken).ConfigureAwait(false),
                "archive" => await ExecuteArchiveAsync(started, request, tileSources, serviceProvider, cancellationToken).ConfigureAwait(false),
                "publish" => await ExecutePublishAsync(started, request, tileSources, serviceProvider, cancellationToken).ConfigureAwait(false),
                TileCacheExecutionSpecBuilder.ExportOperation => await ExecuteExportAsync(started, request, tileSources, serviceProvider, cancellationToken).ConfigureAwait(false),
                _ => FailedProgress(started, $"Unsupported tile operation '{request.Operation}'.")
            };
        }
        catch (Exception ex) when (ex is TileOperationTargetException or PublishedLayerNotNamedException)
        {
            return FailedProgress(started, ex.Message);
        }
    }

    private static TileOperationProgress FailedProgress(TileOperationProgress progress, string message)
        => progress with
        {
            Status = OperationStatus.Failed,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = message,
            CurrentPhase = "Failed"
        };

    private sealed class TileOperationTargetException(string message) : Exception(message);

    private async Task<TileOperationProgress> ExecuteInvalidationAsync(
        TileOperationProgress progress,
        TileOperationStartRequest request,
        IMetadataV2GraphProvider graphProvider,
        CancellationToken cancellationToken)
    {
        if (request.LayerId.HasValue)
        {
            await _cacheInvalidationService.InvalidateLayerAsync(request.ServiceId, request.LayerId.Value, cancellationToken).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(request.ServiceId))
        {
            var layerIds = await ResolveServiceLayerIdsAsync(graphProvider, request.ServiceId, cancellationToken).ConfigureAwait(false);
            await _cacheInvalidationService.InvalidateServiceCatalogAsync(request.ServiceId, layerIds, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _cacheInvalidationService.InvalidateEverythingAsync(cancellationToken).ConfigureAwait(false);
        }

        return progress with
        {
            Status = OperationStatus.Completed,
            TotalTiles = 1,
            ProcessedTiles = 1,
            SuccessfulTiles = 1,
            FailedTiles = 0,
            CompletedAt = DateTimeOffset.UtcNow,
            CurrentPhase = $"{request.Operation} completed"
        };
    }

    private async Task<TileOperationProgress> ExecuteSeedOrWarmAsync(SeedOrWarmExecutionInput input, CancellationToken cancellationToken)
    {
        var (progress, request, warmMode, graphProvider, tileSources) =
            (input.Progress, input.Request, input.WarmMode, input.GraphProvider, input.TileSources);
        if (!string.Equals(request.TileMatrixSetId, "WebMercatorQuad", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException("Only TileMatrixSetId 'WebMercatorQuad' is currently supported.");
        }

        var layerIds = await TileCacheTargetResolver.ResolveLayerIdsAsync(request, graphProvider, cancellationToken).ConfigureAwait(false);
        if (layerIds.Count == 0)
        {
            throw new InvalidOperationException("Unable to resolve a target layer for tile operation.");
        }

        var tileCoordinates = BuildTileCoordinates(request).Coordinates;
        if (tileCoordinates.Count == 0)
        {
            throw new InvalidOperationException("Tile operation produced no target tiles.");
        }

        var total = (long)layerIds.Count * tileCoordinates.Count;
        var warningList = new List<string>();
        var phase = warmMode ? "Warming tiles" : "Seeding tiles";
        var seedCache = await ResolveSeedCacheContextAsync(new SeedCacheResolveInput { GraphProvider = graphProvider, ServiceProvider = input.ServiceProvider, TileOptions = _tileOptions }, cancellationToken).ConfigureAwait(false);
        AddInitialSeedWarnings(new SeedWarningInput { SeedCache = seedCache, LayerIds = layerIds, TileSources = tileSources }, warningList);

        // Metatiling: render tiles in aligned N×N metatile blocks per pass so neighbouring
        // tiles are produced together. With MetatileFactor=1 this degenerates to one tile per block
        // (the original per-tile order). The provider still renders one tile at a time, but the
        // block-coherent iteration amortizes setup and keeps adjacent tiles' caches warm together.
        var metatiles = MetatileGrouping.Group(
            tileCoordinates.Select(static c => new TileIndex(c.Z, c.X, c.Y)),
            _tileOptions.MetatileFactor);

        // Flatten (layer, metatile) into a single deterministic block ordering so a durable
        // generation cursor resumes exactly where a prior attempt stopped. The order
        // is stable across attempts: ascending layer id order, then the deterministic metatile
        // block order MetatileGrouping.Group produces.
        var orderedBlocks = new List<(int LayerId, Metatile Block)>(layerIds.Count * metatiles.Count);
        foreach (var layerId in layerIds)
        {
            foreach (var metatile in metatiles)
            {
                orderedBlocks.Add((layerId, metatile));
            }
        }

        // Resumable generation checkpoint. When a generation id is present and a checkpoint store
        // is wired, a retry loads the prior snapshot: leading completed blocks are skipped (only
        // their recorded failed units are regenerated) and already-successful units are never
        // re-rendered. When no generation id / store is present this degenerates to the original
        // full-grid seed with byte-for-byte behavior.
        var generationId = string.IsNullOrWhiteSpace(request.GenerationId) ? null : request.GenerationId;
        var checkpointEnabled = _checkpointStore is not null && generationId is not null;
        var checkpoint = checkpointEnabled
            ? await LoadCheckpointBestEffortAsync(generationId!, cancellationToken).ConfigureAwait(false)
            : null;

        var completedBlocks = checkpoint?.CompletedMetatileBlocks ?? 0;
        var (priorFailedUnits, remainingFailedUnits, untrackedPriorFailures) = CreateRetryState(checkpoint, warningList);
        var attempt = (checkpoint?.Attempt ?? 0) + 1;

        var successful = checkpoint?.CompletedUnitCount ?? 0L;
        var processed = successful;
        var failed = untrackedPriorFailures;

        var current = progress with
        {
            TotalTiles = total,
            ProcessedTiles = processed,
            SuccessfulTiles = successful,
            CurrentPhase = phase
        };
        await WriteProgressAsync(current, cancellationToken).ConfigureAwait(false);

        if (checkpoint is not null)
        {
            TileOperationLog.GenerationResumed(_logger, generationId!, completedBlocks, checkpoint.FailedUnits.Count, attempt);
        }

        var highestCompletedBlock = completedBlocks;
        for (var blockIndex = 0; blockIndex < orderedBlocks.Count; blockIndex++)
        {
            var (layerId, block) = orderedBlocks[blockIndex];
            var blockAlreadyCompleted = blockIndex < completedBlocks;

            foreach (var member in block.Tiles)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var unitKey = BuildUnitKey(layerId, member.Z, member.X, member.Y);

                // A block that a prior attempt already completed only needs its recorded failed
                // units regenerated; its already-successful units must not be re-rendered.
                if (blockAlreadyCompleted && (priorFailedUnits is null || !priorFailedUnits.Contains(unitKey)))
                {
                    continue;
                }

                try
                {
                    var source = tileSources[layerId];
                    var unit = new TileSeedUnit { Source = source, Z = member.Z, X = member.X, Y = member.Y, Cache = seedCache?.CanStoreTilesOf(source) == true ? seedCache : null };
                    await (warmMode ? ProcessWarmUnitAsync(unit, cancellationToken) : ProcessSeedUnitAsync(unit, cancellationToken)).ConfigureAwait(false);
                    successful++;
                    remainingFailedUnits.Remove(unitKey);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    TileOperationLog.TileGenerationFailed(_logger, layerId, member.Z, member.X, member.Y, ex);
                    failed++;
                    remainingFailedUnits.Add(unitKey);
                    if (warningList.Count < 20)
                    {
                        warningList.Add($"Layer {layerId} tile {member.Z}/{member.X}/{member.Y}: tile generation failed.");
                    }
                }

                processed++;
                if (processed % 25 == 0 || processed == total)
                {
                    current = current with
                    {
                        ProcessedTiles = processed,
                        SuccessfulTiles = successful,
                        FailedTiles = failed,
                        Warnings = warningList.ToArray(),
                        CurrentPhase = $"{phase} ({processed}/{total})"
                    };
                    await WriteProgressAsync(current, cancellationToken).ConfigureAwait(false);
                }
            }

            if (!blockAlreadyCompleted)
            {
                highestCompletedBlock = blockIndex + 1;
            }

            // Persist the advanced cursor + failed set after every completed metatile block so a
            // retry resumes from here without re-rendering completed units.
            if (checkpointEnabled)
            {
                await PersistCheckpointBestEffortAsync(
                    generationId!,
                    request.Operation,
                    highestCompletedBlock,
                    successful,
                    untrackedPriorFailures + remainingFailedUnits.Count,
                    remainingFailedUnits,
                    attempt,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        var remainingFailureCount = untrackedPriorFailures + remainingFailedUnits.Count;
        failed = Math.Max(failed, remainingFailureCount);

        if (processed > 0)
        {
            var tags = new TagList { { "operation", request.Operation } };
            TileOperationMetrics.TileThroughput.Add(processed, tags);
            if (successful > 0)
            {
                TileOperationMetrics.TilesGenerated.Add(successful, tags);
            }

            if (failed > 0)
            {
                TileOperationMetrics.TilesFailed.Add(failed, tags);
            }
        }

        current = current with
        {
            ProcessedTiles = processed,
            SuccessfulTiles = successful,
            FailedTiles = failed,
            Warnings = warningList.ToArray()
        };

        if (remainingFailureCount == 0 && failed == 0)
        {
            // A clean generation leaves no resume state behind.
            if (checkpointEnabled)
            {
                await DeleteCheckpointBestEffortAsync(generationId!, cancellationToken).ConfigureAwait(false);
            }

            return current with
            {
                Status = OperationStatus.Completed,
                CompletedAt = DateTimeOffset.UtcNow,
                ErrorMessage = null,
                CurrentPhase = $"{request.Operation} completed"
            };
        }

        // Failures leave the checkpoint in place (already persisted above) so a fix-forward retry
        // regenerates only the failed units under the same generation id.
        return current with
        {
            Status = OperationStatus.Failed,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = $"{failed} tiles failed to process.",
            CurrentPhase = $"{request.Operation} completed with failures"
        };
    }

    private readonly record struct SeedWarningInput
    {
        public TileSeedCacheContext? SeedCache { get; init; }
        public required IReadOnlyList<int> LayerIds { get; init; }
        public required IReadOnlyDictionary<int, TileSource> TileSources { get; init; }
    }

    private static void AddInitialSeedWarnings(SeedWarningInput input, List<string> warningList)
    {
        if (input.SeedCache is null)
        {
            warningList.Add("Tile cache storage is not configured or enabled; rendered tiles were not stored.");
            return;
        }

        if (input.LayerIds.Where(layerId => !input.SeedCache.CanStoreTilesOf(input.TileSources[layerId])).ToArray() is { Length: > 0 } unstoredLayerIds)
        {
            warningList.Add($"Tiles were not stored for layers read from a source table or published only with a filter, which are rendered on request: {string.Join(", ", unstoredLayerIds)}.");
        }
    }

    private static (HashSet<string>? PriorFailedUnits, HashSet<string> RemainingFailedUnits, long UntrackedPriorFailures) CreateRetryState(
        TileCacheGenerationCheckpoint? checkpoint,
        List<string> warningList)
    {
        var priorFailedUnits = checkpoint is { FailedUnits.Count: > 0 }
            ? new HashSet<string>(checkpoint.FailedUnits, StringComparer.Ordinal)
            : null;
        var remainingFailedUnits = priorFailedUnits is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(priorFailedUnits, StringComparer.Ordinal);
        var untrackedPriorFailures = Math.Max(0L, (checkpoint?.FailedUnitCount ?? 0L) - (checkpoint?.FailedUnits.Count ?? 0));
        if (untrackedPriorFailures > 0)
        {
            warningList.Add($"Checkpoint exceeded the {TileCacheGenerationCheckpointBounds.MaxFailedUnits} failed-tile retry limit; {untrackedPriorFailures} earlier failed tiles were not retried and may still be missing.");
        }

        return (priorFailedUnits, remainingFailedUnits, untrackedPriorFailures);
    }

    private static string BuildUnitKey(int layerId, int z, int x, int y) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{layerId}/{z}/{x}/{y}");

    private async Task<TileCacheGenerationCheckpoint?> LoadCheckpointBestEffortAsync(
        string generationId,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _checkpointStore!.LoadAsync(generationId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Resume is an optimization: a checkpoint-store outage must never fail the seed. Fall
            // back to a clean full-grid pass.
            TileOperationLog.CheckpointLoadFailed(_logger, generationId, ex);
            return null;
        }
    }

    private async Task PersistCheckpointBestEffortAsync(
        string generationId,
        string operation,
        int completedBlocks,
        long completedUnitCount,
        long failedUnitCount,
        IReadOnlyCollection<string> failedUnits,
        int attempt,
        CancellationToken cancellationToken)
    {
        try
        {
            await _checkpointStore!.SaveAsync(
                new TileCacheGenerationCheckpoint
                {
                    GenerationId = generationId,
                    Operation = operation,
                    CompletedMetatileBlocks = completedBlocks,
                    CompletedUnitCount = completedUnitCount,
                    FailedUnitCount = failedUnitCount,
                    FailedUnits = failedUnits.ToArray(),
                    CapturedAt = DateTimeOffset.UtcNow,
                    Attempt = attempt
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A failed checkpoint write only costs resumability, never correctness of this pass.
            TileOperationLog.CheckpointSaveFailed(_logger, generationId, ex);
        }
    }

    private async Task DeleteCheckpointBestEffortAsync(string generationId, CancellationToken cancellationToken)
    {
        try
        {
            await _checkpointStore!.DeleteAsync(generationId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A stale checkpoint self-expires; a failed delete is not fatal.
            TileOperationLog.CheckpointDeleteFailed(_logger, generationId, ex);
        }
    }

    private async Task<TileOperationProgress> ExecuteArchiveAsync(
        TileOperationProgress progress,
        TileOperationStartRequest request,
        IReadOnlyDictionary<int, TileSource> tileSources,
        IServiceProvider serviceProvider,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(request.TileMatrixSetId, "WebMercatorQuad", StringComparison.OrdinalIgnoreCase))
        {
            throw new TileOperationTargetException("Only TileMatrixSetId 'WebMercatorQuad' is currently supported.");
        }

        if (!request.LayerId.HasValue)
        {
            throw new TileOperationTargetException("Archive operations require a layerId.");
        }

        var layerId = request.LayerId.Value;

        var graphProvider = serviceProvider.GetRequiredService<IMetadataV2GraphProvider>();
        if (!tileSources.ContainsKey(layerId))
        {
            var currentSnapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            throw new TileOperationTargetException(DescribeMissingTileTarget(currentSnapshot, request, layerId));
        }
        var build = await BuildPMTilesArchiveAsync(
            "archive", progress, request, layerId, tileSources, graphProvider, inputs: null, cancellationToken).ConfigureAwait(false);
        if (!build.HasArchive)
        {
            return build.Progress;
        }

        await using var archiveStream = build.ArchiveStream!;

        var current = build.Progress with { CurrentPhase = "Uploading archive" };
        await WriteProgressAsync(current, cancellationToken).ConfigureAwait(false);

        var cloudStorage = serviceProvider.GetService<ICloudFileStorage>();
        if (cloudStorage == null)
        {
            return current with
            {
                ArchiveSizeBytes = build.ArchiveSize,
                Status = OperationStatus.Failed,
                CompletedAt = DateTimeOffset.UtcNow,
                ErrorMessage = "Cloud storage is not configured. Archive operations require cloud storage.",
                CurrentPhase = "Failed"
            };
        }

        var uploadResult = await cloudStorage.UploadAsync(new FileUploadRequest
        {
            Content = archiveStream,
            FileName = $"{current.JobId}.pmtiles",
            ContentType = "application/vnd.pmtiles",
            SizeBytes = build.ArchiveSize,
            TimeToLive = TimeSpan.FromHours(24),
            Folder = "pmtiles",
            Metadata = ImmutableDictionary<string, string>.Empty
                .Add("jobId", current.JobId)
                .Add("operation", "archive")
        }, cancellationToken).ConfigureAwait(false);

        if (!uploadResult.Success)
        {
            return current with
            {
                ArchiveSizeBytes = build.ArchiveSize,
                Status = OperationStatus.Failed,
                CompletedAt = DateTimeOffset.UtcNow,
                ErrorMessage = $"Archive upload failed: {uploadResult.ErrorMessage ?? "unknown error"}.",
                CurrentPhase = "Failed"
            };
        }

        var archiveFileId = uploadResult.File?.FileId;
        if (string.IsNullOrWhiteSpace(archiveFileId))
        {
            return current with
            {
                ArchiveSizeBytes = build.ArchiveSize,
                Status = OperationStatus.Failed,
                CompletedAt = DateTimeOffset.UtcNow,
                ErrorMessage = "Archive upload succeeded but returned no file ID.",
                CurrentPhase = "Failed"
            };
        }

        TileOperationMetrics.ArchivesGenerated.Add(1);
        TileOperationMetrics.ArchiveSizeBytes.Record(build.ArchiveSize);

        var completedStatus = build.Failed > 0 ? OperationStatus.Failed : OperationStatus.Completed;
        return current with
        {
            ArchiveSizeBytes = build.ArchiveSize,
            ArchiveFileId = archiveFileId,
            Status = completedStatus,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = build.Failed > 0 ? $"{build.Failed} tiles failed during generation." : null,
            CurrentPhase = build.Failed > 0 ? "Archive completed with failures" : "Archive generation completed"
        };
    }

    private async Task<TileOperationProgress> ExecutePublishAsync(
        TileOperationProgress progress,
        TileOperationStartRequest request,
        IReadOnlyDictionary<int, TileSource> tileSources,
        IServiceProvider serviceProvider,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(request.TileMatrixSetId, "WebMercatorQuad", StringComparison.OrdinalIgnoreCase))
        {
            throw new TileOperationTargetException("Only TileMatrixSetId 'WebMercatorQuad' is currently supported.");
        }

        if (!request.LayerId.HasValue)
        {
            throw new TileOperationTargetException("Publish operations require a layerId.");
        }

        var layerId = request.LayerId.Value;
        var graphProvider = serviceProvider.GetRequiredService<IMetadataV2GraphProvider>();
        var generationSnapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (!tileSources.ContainsKey(layerId))
        {
            throw new TileOperationTargetException(DescribeMissingTileTarget(generationSnapshot, request, layerId));
        }
        var generationSource = PMTilesProxySourceResolver.ResolveForPublish(
            generationSnapshot,
            request.ServiceId,
            layerId);
        using var layerScope = LayerDefinitionFilterScope.Push(tileSources[layerId].AddressedPublication);
        var buildScope = await ImmutableArchiveReadPolicy.CaptureBuildScopeAsync(
            serviceProvider, tileSources[layerId].Resource, cancellationToken).ConfigureAwait(false);

        var cloudOptions = serviceProvider.GetRequiredService<IOptions<CloudStorageOptions>>().Value;
        var publishOptions = cloudOptions.PMTilesPublish ?? new PMTilesPublishOptions();

        // Pre-flight: validate URL strategy configuration and server-bypass read-policy rules
        // before generating or uploading a permanent artifact.
        var preflightRefusal = publishOptions.UrlStrategy == PMTilesUrlStrategy.PublicUrl &&
            string.IsNullOrWhiteSpace(publishOptions.PublicBucketBaseUrl)
            ? "PMTilesPublish:PublicBucketBaseUrl must be configured when UrlStrategy is PublicUrl."
            : publishOptions.UrlStrategy == PMTilesUrlStrategy.RangeProxy
                ? null
                : await ServerBypassRefusalAsync(generationSource, serviceProvider, cancellationToken).ConfigureAwait(false);
        if (preflightRefusal is not null)
        {
            return progress with
            {
                Status = OperationStatus.Failed,
                CompletedAt = DateTimeOffset.UtcNow,
                ErrorMessage = preflightRefusal,
                CurrentPhase = "Failed"
            };
        }

        var build = await BuildPMTilesArchiveAsync(
            "publish", progress, request, layerId, tileSources, graphProvider, PinnedTo(buildScope), cancellationToken).ConfigureAwait(false);
        if (!build.HasArchive)
        {
            return build.Progress;
        }

        await using var archiveStream = build.ArchiveStream!;

        // Durable publish writes to a deterministic key that may already host a
        // previously good artifact. A partial generation (failed > 0) would
        // overwrite that artifact with bytes missing the failed tiles, which is
        // a silent data-loss for active clients. Refuse to upload in that case
        // and fail the job so operators retry once the upstream is healthy.
        if (build.Failed > 0)
        {
            return build.Progress with
            {
                ArchiveSizeBytes = build.ArchiveSize,
                Status = OperationStatus.Failed,
                CompletedAt = DateTimeOffset.UtcNow,
                ErrorMessage = $"Publish aborted before upload: {build.Failed} tiles failed during generation.",
                CurrentPhase = "Failed"
            };
        }

        var cloudStorage = serviceProvider.GetService<ICloudFileStorage>();
        if (cloudStorage == null)
        {
            return build.Progress with
            {
                ArchiveSizeBytes = build.ArchiveSize,
                Status = OperationStatus.Failed,
                CompletedAt = DateTimeOffset.UtcNow,
                ErrorMessage = "Cloud storage is not configured. Publish operations require cloud storage.",
                CurrentPhase = "Failed"
            };
        }

        var providerKeyPrefix = cloudOptions.ProviderKeyPrefix();

        var objectKey = BuildPublishObjectKey(
            providerKeyPrefix,
            publishOptions.KeyPrefix,
            request.ServiceId,
            layerId,
            request.TileMatrixSetId);

        var current = build.Progress with { CurrentPhase = "Uploading durable PMTiles artifact" };
        await WriteProgressAsync(current, cancellationToken).ConfigureAwait(false);
        TileOperationLog.PublishUploadStart(_logger, current.JobId, objectKey);

        var keyAlreadyExisted = await cloudStorage.ExistsAsync(objectKey, cancellationToken).ConfigureAwait(false);

        var publishSnapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var publishSource = PMTilesProxySourceResolver.ResolveForPublish(
            publishSnapshot,
            request.ServiceId,
            layerId);
        var sourceRefusal = !PMTilesProxySourceResolver.SameSource(generationSource, publishSource)
            ? "Publish could not bind the same routable source that generated the archive, so the object was not uploaded."
            : publishOptions.UrlStrategy == PMTilesUrlStrategy.RangeProxy
                ? null
                : await ServerBypassRefusalAsync(publishSource, serviceProvider, cancellationToken).ConfigureAwait(false);
        if (sourceRefusal is not null)
        {
            return current with
            {
                ArchiveSizeBytes = build.ArchiveSize,
                Status = OperationStatus.Failed,
                CompletedAt = DateTimeOffset.UtcNow,
                ErrorMessage = sourceRefusal,
                CurrentPhase = "Failed"
            };
        }

        var uploadResult = await cloudStorage.UploadAsync(new FileUploadRequest
        {
            Content = archiveStream,
            FileName = $"{Path.GetFileName(objectKey)}",
            ContentType = "application/vnd.pmtiles",
            CachePolicy = publishOptions.UrlStrategy is PMTilesUrlStrategy.PublicUrl
                ? StoredObjectCachePolicy.PublicReplacedInPlace
                : StoredObjectCachePolicy.NotShared,
            SizeBytes = build.ArchiveSize,
            TimeToLive = null,
            ObjectKeyOverride = objectKey,
            Metadata = PMTilesProxySourceResolver.StampPublishMetadata(
                ImmutableArchiveReadPolicy.StampReadScope(ImmutableDictionary<string, string>.Empty
                    .Add("jobId", current.JobId)
                    .Add("operation", "publish")
                    .Add("layerId", layerId.ToString(CultureInfo.InvariantCulture)), buildScope.ReadScope),
                publishSource)
        }, cancellationToken).ConfigureAwait(false);

        if (!uploadResult.Success || uploadResult.File is null)
        {
            return current with
            {
                ArchiveSizeBytes = build.ArchiveSize,
                Status = OperationStatus.Failed,
                CompletedAt = DateTimeOffset.UtcNow,
                ErrorMessage = $"Publish upload failed: {uploadResult.ErrorMessage ?? "unknown error"}.",
                CurrentPhase = "Failed"
            };
        }

        var bucket = ResolvePublishBucket(cloudOptions);
        var artifactId = uploadResult.File.FileId;

        string? accessUrl;
        DateTimeOffset? accessUrlExpiresAt;
        try
        {
            (accessUrl, accessUrlExpiresAt) = await ResolvePublishAccessUrlAsync(
                cloudStorage,
                publishOptions,
                artifactId,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TileOperationLog.PublishAccessUrlFailed(_logger, current.JobId, artifactId, publishOptions.UrlStrategy, ex);
            if (!keyAlreadyExisted)
            {
                await TryDeletePublishArtifactAsync(cloudStorage, artifactId, current.JobId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                TileOperationLog.PublishOverwriteRetained(_logger, current.JobId, artifactId, publishOptions.UrlStrategy);
            }

            return current with
            {
                ArchiveSizeBytes = build.ArchiveSize,
                Status = OperationStatus.Failed,
                CompletedAt = DateTimeOffset.UtcNow,
                ErrorMessage = "Publish access URL generation failed.",
                CurrentPhase = "Failed"
            };
        }

        var descriptor = new PMTilesArtifactDescriptor
        {
            ArtifactId = artifactId,
            StorageProvider = uploadResult.File.Provider,
            Bucket = bucket,
            // Local storage resolves stable logical keys to immutable physical generations.
            ObjectKey = uploadResult.File.Provider == CloudStorageProvider.Local
                ? uploadResult.File.FileId
                : uploadResult.File.StoragePath,
            ContentType = uploadResult.File.ContentType,
            SizeBytes = uploadResult.File.SizeBytes,
            UrlStrategy = publishOptions.UrlStrategy,
            AccessUrl = accessUrl,
            AccessUrlExpiresAt = accessUrlExpiresAt,
            PublishedAt = uploadResult.File.UploadedAt,
            MinZoom = build.MinZoom,
            MaxZoom = build.MaxZoom,
            Bounds = [build.MinLon, build.MinLat, build.MaxLon, build.MaxLat],
            LayerId = layerId,
            ServiceId = request.ServiceId,
            TileMatrixSetId = request.TileMatrixSetId
        };

        TileOperationMetrics.ArchivesGenerated.Add(1);
        TileOperationMetrics.ArchiveSizeBytes.Record(build.ArchiveSize);
        TileOperationLog.PublishUploadComplete(_logger, current.JobId, descriptor.ObjectKey, build.ArchiveSize, descriptor.UrlStrategy);

        return current with
        {
            ArchiveSizeBytes = build.ArchiveSize,
            PublishedArtifact = descriptor,
            Status = OperationStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = null,
            CurrentPhase = "Publish completed"
        };
    }

    private async Task<PMTilesBuildResult> BuildPMTilesArchiveAsync(
        string operationName,
        TileOperationProgress progress,
        TileOperationStartRequest request,
        int layerId,
        IReadOnlyDictionary<int, TileSource> tileSources,
        IMetadataV2GraphProvider graphProvider,
        PMTilesBuildInputs? inputs,
        CancellationToken cancellationToken)
    {
        using var layerScope = LayerDefinitionFilterScope.Push(tileSources[layerId].AddressedPublication);
        var selection = BuildTileCoordinates(request);
        var tileCoordinates = selection.Coordinates;
        if (tileCoordinates.Count == 0)
        {
            throw new InvalidOperationException($"{operationName} operation produced no target tiles.");
        }

        var total = (long)tileCoordinates.Count;
        long processed = 0;
        long successful = 0;
        long failed = 0;
        var warningList = new List<string>();
        var writtenCoordinates = new List<TileCoordinate>(tileCoordinates.Count);
        if (selection.WasTruncated)
        {
            warningList.Add(
                $"Tile pyramid exceeded maxTiles={selection.MaxTiles}; the archive contains {tileCoordinates.Count} selected tiles and its header describes that truncated coverage.");
        }

        var tileCompression = TileArchiveCompression.Parse(request.TileCompression);
        var current = progress with
        {
            TotalTiles = total,
            Warnings = warningList.ToArray(),
            TileCompression = TileArchiveCompression.ToWireValue(tileCompression),
            CurrentPhase = $"Generating tiles for {operationName}"
        };
        await WriteProgressAsync(current, cancellationToken).ConfigureAwait(false);

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var resource = ResolveArchiveResource(snapshot, request, layerId);
        var tileQuery = inputs is null
            ? HiddenFieldMask(tileSources[layerId].Resource ?? resource)
            : new FeatureQuery { EnforcedMaskedFields = inputs.MaskedFields, EnforcedSqlFilter = inputs.Filter };
        var deepestZoom = tileCoordinates.Max(coordinate => coordinate.Z);
        var deepestLimits = inputs?.CompleteAtDeepestZoom == true ? UnbudgetedTileLimits(deepestZoom) : _tileLimits;

        var writer = new PMTilesWriter(tileCompression: tileCompression);
        foreach (var coordinate in tileCoordinates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var tileData = await tileSources[layerId].Provider.GetMvtTileAsync(
                    tileSources[layerId].StorageLayerId,
                    coordinate.X,
                    coordinate.Y,
                    coordinate.Z,
                    tileQuery,
                    _tileOptions,
                    coordinate.Z < deepestZoom ? _tileLimits : deepestLimits,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                if (tileData is { Length: > 0 } && inputs?.TextProperty is { } textProperty)
                {
                    tileData = MvtTextProperty.Rewrite(tileData, textProperty);
                }

                if (tileData is { Length: > 0 })
                {
                    writer.AddTile(coordinate.Z, coordinate.X, coordinate.Y, tileData);
                    writtenCoordinates.Add(coordinate);
                    successful++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not PublishedLayerNotNamedException)
            {
                TileOperationLog.TileGenerationFailed(_logger, layerId, coordinate.Z, coordinate.X, coordinate.Y, ex);
                failed++;
                if (warningList.Count < 20)
                {
                    warningList.Add($"Layer {layerId} tile {coordinate.Z}/{coordinate.X}/{coordinate.Y}: tile archive generation failed.");
                }
            }

            processed++;
            if (processed % 25 == 0 || processed == total)
            {
                current = current with
                {
                    ProcessedTiles = processed,
                    SuccessfulTiles = successful,
                    FailedTiles = failed,
                    Warnings = warningList.ToArray(),
                    CurrentPhase = $"Generating tiles ({processed}/{total})"
                };
                await WriteProgressAsync(current, cancellationToken).ConfigureAwait(false);
            }
        }

        if (processed > 0)
        {
            var tags = new TagList { { "operation", operationName } };
            TileOperationMetrics.TileThroughput.Add(processed, tags);
            if (successful > 0)
            {
                TileOperationMetrics.TilesGenerated.Add(successful, tags);
            }

            if (failed > 0)
            {
                TileOperationMetrics.TilesFailed.Add(failed, tags);
            }
        }

        if (writer.TileCount == 0)
        {
            return PMTilesBuildResult.Empty(current with
            {
                Status = OperationStatus.Failed,
                CompletedAt = DateTimeOffset.UtcNow,
                ErrorMessage = $"No tiles were generated for the {operationName}.",
                CurrentPhase = "Failed"
            });
        }

        current = current with { CurrentPhase = "Writing PMTiles archive" };
        await WriteProgressAsync(current, cancellationToken).ConfigureAwait(false);

        var coverage = BuildTileCoverage(writtenCoordinates);
        var layerName = resource?.Metadata.Title ?? resource?.Metadata.Name ?? $"Layer {layerId}";
        var vectorFields = BuildVectorFields(resource, inputs?.MaskedFields ?? []);
        if (inputs?.TextProperty is { } textField && vectorFields.TryGetValue(textField, out var declaredType) && declaredType is "integer" or "number")
        {
            vectorFields[textField] = "string";
        }

        var metadata = new PMTilesArchiveMetadata
        {
            Name = layerName,
            Description = resource?.Metadata.Description,
            MinLon = coverage.MinLon,
            MinLat = coverage.MinLat,
            MaxLon = coverage.MaxLon,
            MaxLat = coverage.MaxLat,
            MinZoom = coverage.MinZoom,
            MaxZoom = coverage.MaxZoom,
            VectorLayers =
            [
                new PMTilesVectorLayerMetadata
                {
                    Id = "layer",
                    Description = string.IsNullOrWhiteSpace(resource?.Metadata.Description)
                        ? layerName
                        : resource!.Metadata.Description,
                    MinZoom = coverage.MinZoom,
                    MaxZoom = coverage.MaxZoom,
                    Fields = vectorFields
                }
            ],
            Extensions = inputs?.Extensions ?? new Dictionary<string, string>()
        };

        // Spill the archive to a self-deleting temp file rather than a MemoryStream: archive size
        // scales with bbox/zoom range and holding it on the managed heap for the upload duration is
        // an OOM/LOH pressure source. DeleteOnClose cleans up when the consumer disposes the stream.
#pragma warning disable CA2000 // Ownership moves to the returned build result; disposed in the catch block otherwise.
        var archiveStream = PrivateTempFile.CreateScratch("honua-pmtiles-", ".tmp", 81920);
#pragma warning restore CA2000
        try
        {
            var archiveSize = await writer.WriteAsync(archiveStream, metadata, cancellationToken).ConfigureAwait(false);
            archiveStream.Position = 0;

            return new PMTilesBuildResult
            {
                Progress = current with
                {
                    ProcessedTiles = processed,
                    SuccessfulTiles = successful,
                    FailedTiles = failed,
                    Warnings = warningList.ToArray()
                },
                ArchiveStream = archiveStream,
                ArchiveSize = archiveSize,
                Failed = failed,
                WasTruncated = selection.WasTruncated,
                MinZoom = coverage.MinZoom,
                MaxZoom = coverage.MaxZoom,
                MinLon = coverage.MinLon,
                MinLat = coverage.MinLat,
                MaxLon = coverage.MaxLon,
                MaxLat = coverage.MaxLat
            };
        }
        catch
        {
            await archiveStream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task TryDeletePublishArtifactAsync(
        ICloudFileStorage cloudStorage,
        string artifactId,
        string jobId,
        CancellationToken cancellationToken)
    {
        try
        {
            var deleted = await cloudStorage.DeleteAsync(artifactId, cancellationToken).ConfigureAwait(false);
            if (!deleted)
            {
                TileOperationLog.PublishOrphanCleanupReturnedFalse(_logger, jobId, artifactId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TileOperationLog.PublishOrphanCleanupFailed(_logger, jobId, artifactId, ex);
        }
    }

    internal static string BuildPublishObjectKey(
        string? providerKeyPrefix,
        string publishKeyPrefix,
        string? serviceId,
        int layerId,
        string? tileMatrixSetId)
    {
        var serviceSegment = string.IsNullOrWhiteSpace(serviceId)
            ? "_"
            : SanitizeKeySegment(serviceId);
        var matrixSegment = string.IsNullOrWhiteSpace(tileMatrixSetId)
            ? "WebMercatorQuad"
            : SanitizeKeySegment(tileMatrixSetId);

        var segments = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(providerKeyPrefix))
        {
            segments.Add(providerKeyPrefix.Trim('/'));
        }

        if (!string.IsNullOrWhiteSpace(publishKeyPrefix))
        {
            segments.Add(publishKeyPrefix.Trim('/'));
        }

        segments.Add(serviceSegment);
        segments.Add(layerId.ToString(CultureInfo.InvariantCulture));
        segments.Add($"{matrixSegment}.pmtiles");

        return string.Join('/', segments.Where(static segment => segment.Length > 0));
    }

    private static string SanitizeKeySegment(string value)
    {
        var trimmed = value.Trim().Trim('/');
        var builder = new System.Text.StringBuilder(trimmed.Length);
        foreach (var ch in trimmed)
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.')
            {
                builder.Append(ch);
            }
            else
            {
                builder.Append('_');
            }
        }

        return builder.ToString().Trim('.').Length == 0 ? "_" : builder.ToString();
    }

    private static string ResolvePublishBucket(CloudStorageOptions options)
    {
        return options.Provider switch
        {
            CloudStorageProvider.AwsS3 => options.AwsS3?.BucketName ?? string.Empty,
            CloudStorageProvider.AzureBlob => options.AzureBlob?.ContainerName ?? string.Empty,
            CloudStorageProvider.Local => options.LocalStorage?.BasePath ?? string.Empty,
            _ => string.Empty
        };
    }

    // Public and signed URLs bypass the server, so no caller's read policy can apply to them.
    private static async Task<string?> ServerBypassRefusalAsync(
        PMTilesPublishedSource? source,
        IServiceProvider serviceProvider,
        CancellationToken cancellationToken)
    {
        return source is not null && await ImmutableArchiveReadPolicy.AnyPolicyTargetsLayerAsync(
                serviceProvider, source.Resource.Metadata.Name, cancellationToken).ConfigureAwait(false)
            ? "This layer has a row filter or field mask policy, and PublicUrl and SignedUrl archives bypass the server, " +
              "so the policy cannot apply to them. Publish it with the RangeProxy strategy, which applies each caller's read policy."
            : null;
    }

    private static async Task<(string? AccessUrl, DateTimeOffset? ExpiresAt)> ResolvePublishAccessUrlAsync(
        ICloudFileStorage cloudStorage,
        PMTilesPublishOptions publishOptions,
        string artifactId,
        CancellationToken cancellationToken)
    {
        switch (publishOptions.UrlStrategy)
        {
            case PMTilesUrlStrategy.PublicUrl:
                if (string.IsNullOrWhiteSpace(publishOptions.PublicBucketBaseUrl))
                {
                    throw new InvalidOperationException(
                        "PMTilesPublish:PublicBucketBaseUrl must be configured when UrlStrategy is PublicUrl.");
                }

                var publicBase = publishOptions.PublicBucketBaseUrl.TrimEnd('/');
                return ($"{publicBase}/{artifactId}", null);

            case PMTilesUrlStrategy.RangeProxy:
                return ($"/api/v1/tiles/pmtiles/{artifactId}", null);

            case PMTilesUrlStrategy.SignedUrl:
            default:
                // Signing once proves the provider can sign this artifact; the link itself is signed again on every status read.
                var signedUrl = await cloudStorage.GetPresignedUrlAsync(artifactId, publishOptions.SignedUrlLifetime, cancellationToken)
                    .ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(signedUrl))
                {
                    throw new InvalidOperationException("Storage provider did not return a presigned URL for the published artifact.");
                }

                return (null, null);
        }
    }

    private static async Task<int[]> ResolveServiceLayerIdsAsync(
        IMetadataV2GraphProvider graphProvider,
        string serviceId,
        CancellationToken cancellationToken)
        => [.. await TileCacheTargetResolver.ResolveLayerIdsAsync(
            new TileOperationStartRequest { Operation = "resolve", ServiceId = serviceId },
            graphProvider,
            cancellationToken).ConfigureAwait(false)];

    private TileCoordinateSelection BuildTileCoordinates(TileOperationStartRequest request)
    {
        var maxTiles = EffectiveMaxTiles(request);
        var minZoom = Math.Clamp(request.MinZoom ?? _tileLimits.MinTileZoom, _tileLimits.MinTileZoom, _tileLimits.MaxTileZoom);
        var maxZoom = Math.Clamp(request.MaxZoom ?? minZoom, minZoom, _tileLimits.MaxTileZoom);

        var bbox = request.Bbox is { Length: 4 }
            ? request.Bbox
            : [-180d, -SpatialConstants.WebMercatorMaxLatitude, 180d, SpatialConstants.WebMercatorMaxLatitude];

        var result = new List<TileCoordinate>(Math.Min(maxTiles, 1024));
        for (var z = minZoom; z <= maxZoom; z++)
        {
            var span = TileSpanAt(bbox, z);
            for (var x = span.XMin; x <= span.XMax; x++)
            {
                for (var y = span.YMin; y <= span.YMax; y++)
                {
                    result.Add(new TileCoordinate(z, x, y));
                    if (result.Count >= maxTiles)
                    {
                        var hasRemaining = y < span.YMax || x < span.XMax || z < maxZoom;
                        return new TileCoordinateSelection(result, hasRemaining, maxTiles);
                    }
                }
            }
        }

        return new TileCoordinateSelection(result, WasTruncated: false, maxTiles);
    }

    private static MetadataV2Object? ResolveArchiveResource(
        MetadataV2GraphSnapshot snapshot,
        TileOperationStartRequest request,
        int layerId)
    {
        // A service-scoped archive names its layer by the publication's index within that
        // service; that number is not a storage-layer id, so it never falls back to one.
        if (!string.IsNullOrWhiteSpace(request.ServiceId))
        {
            var service = snapshot.FindService(request.ServiceId);
            var publication = service is null
                ? null
                : PMTilesProxySourceResolver.FindServiceLayer(snapshot, service.Metadata.Id, layerId);
            return publication is null ? null : snapshot.ResolveResource(publication);
        }

        if (snapshot.Index.ResourcesByStorageLayerId.TryGetValue(layerId, out var byStorageLayer))
        {
            return byStorageLayer;
        }

        return null;
    }

    // Every tile read uses the captured layer state, so a filter relaxed mid-build cannot widen the archive.
    private PMTilesBuildInputs? PinnedTo(ArchiveBuildScope scope)
        => scope.Query is { } query
            ? new PMTilesBuildInputs(new Dictionary<string, string>(), query.EnforcedMaskedFields ?? [])
            {
                Filter = query.EnforcedSqlFilter
            }
            : null;

    // Hidden fields are withheld from every archive, as from every other read surface.
    private static FeatureQuery? HiddenFieldMask(MetadataV2Object? resource)
    {
        var hidden = resource?.HiddenSchemaFieldNames();
        return hidden is { Count: > 0 } ? new FeatureQuery { EnforcedMaskedFields = [.. hidden] } : null;
    }

    internal static Dictionary<string, string> BuildVectorFields(MetadataV2Object? resource, ImmutableArray<string> maskedFields)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (resource is null)
        {
            return fields;
        }

        var geometryField = resource.FindPrimaryGeometryField();
        foreach (var field in resource.SchemaFields)
        {
            if (field.Hidden || maskedFields.Contains(field.Name, StringComparer.OrdinalIgnoreCase) || (geometryField is not null &&
                string.Equals(field.Name, geometryField.Name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            fields[field.Name] = string.IsNullOrWhiteSpace(field.Description)
                ? field.Type switch
                {
                    MetadataV2FieldType.String => "string",
                    MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger => "integer",
                    MetadataV2FieldType.Double or MetadataV2FieldType.Float => "number",
                    MetadataV2FieldType.Boolean => "boolean",
                    MetadataV2FieldType.DateTime or MetadataV2FieldType.Date or MetadataV2FieldType.Time => "string",
                    MetadataV2FieldType.Json => "object",
                    MetadataV2FieldType.Binary => "binary",
                    MetadataV2FieldType.Uuid => "string",
                    _ => "string"
                }
                : field.Description!;
        }

        return fields;
    }

    private static TileCoverage BuildTileCoverage(IReadOnlyList<TileCoordinate> coordinates)
    {
        var minZoom = coordinates.Min(static coordinate => coordinate.Z);
        var maxZoom = coordinates.Max(static coordinate => coordinate.Z);
        var minLon = double.MaxValue;
        var minLat = double.MaxValue;
        var maxLon = double.MinValue;
        var maxLat = double.MinValue;

        foreach (var coordinate in coordinates)
        {
            var n = 1 << coordinate.Z;
            var west = ((double)coordinate.X / n * 360.0) - 180.0;
            var east = ((double)(coordinate.X + 1) / n * 360.0) - 180.0;
            var north = TileYToLatitude(coordinate.Y, n);
            var south = TileYToLatitude(coordinate.Y + 1, n);
            minLon = Math.Min(minLon, west);
            maxLon = Math.Max(maxLon, east);
            minLat = Math.Min(minLat, south);
            maxLat = Math.Max(maxLat, north);
        }

        return new TileCoverage(minZoom, maxZoom, minLon, minLat, maxLon, maxLat);
    }

    private static double TileYToLatitude(int y, int matrixSize)
        => Math.Atan(Math.Sinh(Math.PI * (1.0 - (2.0 * y / matrixSize)))) * 180.0 / Math.PI;

    private int EffectiveMaxTiles(TileOperationStartRequest request)
        => Math.Clamp(request.MaxTiles ?? 500, 1, _maxTilesCeiling);

    internal static TileSpan TileSpanAt(double[] bbox, int z)
    {
        var n = 1 << z;
        return new TileSpan
        {
            XMin = LonToTileX(Math.Min(bbox[0], bbox[2]), z, n),
            XMax = LonToTileX(Math.Max(bbox[0], bbox[2]), z, n),
            YMin = LatToTileY(Math.Max(bbox[1], bbox[3]), z, n),
            YMax = LatToTileY(Math.Min(bbox[1], bbox[3]), z, n)
        };
    }

    private static int LonToTileX(double lon, int z, int n)
    {
        var clampedLon = Math.Clamp(lon, -180d, 180d);
        var x = (int)Math.Floor((clampedLon + 180d) / 360d * n);
        return Math.Clamp(x, 0, n - 1);
    }

    private static int LatToTileY(double lat, int z, int n)
    {
        var clampedLat = Math.Clamp(lat, -SpatialConstants.WebMercatorMaxLatitude, SpatialConstants.WebMercatorMaxLatitude);
        var latRad = clampedLat * Math.PI / 180d;
        var y = (int)Math.Floor(
            (1d - Math.Log(Math.Tan(latRad) + (1d / Math.Cos(latRad))) / Math.PI) / 2d * n);
        return Math.Clamp(y, 0, n - 1);
    }

    internal readonly record struct TileSpan
    {
        public required int XMin { get; init; }
        public required int XMax { get; init; }
        public required int YMin { get; init; }
        public required int YMax { get; init; }

        public long Count => (XMax - XMin + 1L) * (YMax - YMin + 1L);
    }

    private readonly record struct TileCoordinate(int Z, int X, int Y);

    private readonly record struct TileCoordinateSelection(
        IReadOnlyList<TileCoordinate> Coordinates,
        bool WasTruncated,
        int MaxTiles);

    private readonly record struct TileCoverage(
        int MinZoom,
        int MaxZoom,
        double MinLon,
        double MinLat,
        double MaxLon,
        double MaxLat);

    // Overrides for a build whose archive must match a captured feature set exactly.
    private sealed record PMTilesBuildInputs(
        IReadOnlyDictionary<string, string> Extensions,
        ImmutableArray<string> MaskedFields)
    {
        public SqlFragment? Filter { get; init; }

        public string? TextProperty { get; init; }

        public bool CompleteAtDeepestZoom { get; init; }
    }

    private sealed record PMTilesBuildResult
    {
        public required TileOperationProgress Progress { get; init; }
        public Stream? ArchiveStream { get; init; }
        public long ArchiveSize { get; init; }
        public long Failed { get; init; }
        public bool WasTruncated { get; init; }
        public int MinZoom { get; init; }
        public int MaxZoom { get; init; }
        public double MinLon { get; init; }
        public double MinLat { get; init; }
        public double MaxLon { get; init; }
        public double MaxLat { get; init; }

        [System.Diagnostics.CodeAnalysis.MemberNotNullWhen(true, nameof(ArchiveStream))]
        public bool HasArchive => ArchiveStream is not null;

        public static PMTilesBuildResult Empty(TileOperationProgress progress) => new() { Progress = progress };
    }
}
