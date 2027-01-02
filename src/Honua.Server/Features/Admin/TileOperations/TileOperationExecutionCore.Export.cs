// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Exports;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Progress;
using Honua.Infrastructure.Services;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Features.Protocols.Tiles.PMTilesProxy;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin.TileOperations;

// Export: one capture becomes a PMTiles and a GeoParquet artifact under an immutable
// version, and the publication's pointer moves to that version only after both validate.
internal sealed partial class TileOperationExecutionCore
{
    private sealed record ExportPublishContext
    {
        public required ExportVersionRun Run { get; init; }

        public required ExportLayerSource Source { get; init; }

        public required ExportFields Fields { get; init; }

        public required ExportStore Store { get; init; }

        public required ExportLayerOwnership Ownership { get; init; }

        public JobSecurityContext? Requester { get; init; }

        public required ExportReadScope Scope { get; init; }

        public string? PointerETag { get; init; }

        public string? UnpublishedETag { get; init; }

        public PublicExportPromoter? PublicPromoter { get; init; }

        public PublicExportRevocationService? PublicRevocation { get; init; }
    }

    private sealed record ExportSourceCheck
    {
        public required ExportStore Store { get; init; }

        public required ExportLayerOwnership Ownership { get; init; }

        public string? PointerETag { get; init; }

        public string? UnpublishedETag { get; init; }
    }

    private sealed record ExportArtifactFiles(Stream Archive, string ArchiveSha256, Stream Parquet, string ParquetSha256);

    private async Task<TileOperationProgress> ExecuteExportAsync(
        TileOperationProgress progress,
        TileOperationStartRequest request,
        IReadOnlyDictionary<int, TileSource> tileSources,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        try
        {
            var requester = await ExportRequester.ResolveCurrentAsync(Audit, services, cancellationToken).ConfigureAwait(false);
            using var requesterRead = requester is null ? null : JobSecurityScope.Begin(requester);
            var inputs = new ExportRunInputs
            {
                Progress = progress,
                Request = request,
                TileSources = tileSources,
                GraphProvider = services.GetRequiredService<IMetadataV2GraphProvider>(),
                Services = services,
                Requester = requester
            };
            return await PublishExportAsync(inputs, cancellationToken).ConfigureAwait(false);
        }
        catch (ExportException ex)
        {
            return ExportFailure(progress, ex.Message);
        }
        catch (GeoParquetLimitExceededException)
        {
            return ExportFailure(progress, "The layer exceeds the configured GeoParquet encoding limits.");
        }
    }

    private async Task<TileOperationProgress> PublishExportAsync(
        ExportRunInputs inputs,
        CancellationToken cancellationToken)
    {
        var context = await OpenExportAsync(inputs, cancellationToken).ConfigureAwait(false);
        using var layerScope = LayerDefinitionFilterScope.Push(context.Source.Published.Publication);
        var tileSource = inputs.TileSources[inputs.Request.LayerId!.Value];
        if (tileSource.StorageLayerId != context.Source.StorageLayerId || context.Scope.WholeLayer.Rules != (await ImmutableArchiveReadPolicy
                .CaptureBuildScopeAsync(inputs.Services, tileSource.Resource, cancellationToken).ConfigureAwait(false)).Rules)
        {
            throw new ExportException("The layer was rebound or changed while the publish started; retry the publish.");
        }

        var previous = await context.Store.BeginOperationAsync(inputs.Progress.JobId, context.Run, cancellationToken).ConfigureAwait(false);
        if (previous is not null)
        {
            return await RecoverActivatedAsync(context, previous, inputs.Progress, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            return await CaptureAndActivateExportAsync(context, inputs, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not ExportActivationUnknownException)
        {
            await ReleaseUnusedAttemptAsync(context, inputs.Services, inputs.Progress.JobId).ConfigureAwait(false);
            throw;
        }
    }

    private sealed record ExportRunInputs
    {
        public required TileOperationProgress Progress { get; init; }

        public required TileOperationStartRequest Request { get; init; }

        public required IReadOnlyDictionary<int, TileSource> TileSources { get; init; }

        public required IMetadataV2GraphProvider GraphProvider { get; init; }

        public required IServiceProvider Services { get; init; }

        public JobSecurityContext? Requester { get; init; }
    }

    [RequiresPublishedLayerScope]
    private async Task<TileOperationProgress> CaptureAndActivateExportAsync(
        ExportPublishContext context,
        ExportRunInputs runInputs,
        CancellationToken cancellationToken)
    {
        var reader = await context.Source.ResolveReaderAsync(runInputs.GraphProvider, runInputs.Services, cancellationToken).ConfigureAwait(false);
        var extensions = ExportMetadata(context.Run);
        await using var capture = await ExportFeatureCapture.ReadAsync(new ExportCaptureSource
        {
            Reader = reader,
            StorageLayerId = context.Source.StorageLayerId,
            Resource = context.Source.Resource,
            Fields = context.Fields,
            Limits = runInputs.Services.GetRequiredService<IOptions<LimitsOptions>>().Value,
            FileMetadata = extensions,
            IsPartOfLayer = context.Scope.IsPartOfLayer
        }, cancellationToken).ConfigureAwait(false);
        var inputs = new PMTilesBuildInputs(extensions, [.. context.Fields.Hidden, .. capture.UndeclaredAttributes])
        {
            CompleteAtDeepestZoom = true,
            TextProperty = context.Fields.IdentityIsObjectId ? context.Fields.IdentityField : null
        };
        var build = await BuildPMTilesArchiveAsync(
            TileCacheExecutionSpecBuilder.ExportOperation, runInputs.Progress, CapturedTileRequest(runInputs.Request, capture.Bounds),
            runInputs.Request.LayerId!.Value, runInputs.TileSources, runInputs.GraphProvider, inputs, cancellationToken).ConfigureAwait(false);
        if (!build.HasArchive)
        {
            await ReleaseUnusedAttemptAsync(context, runInputs.Services, runInputs.Progress.JobId).ConfigureAwait(false);
            return build.Progress;
        }

        await using var archive = build.ArchiveStream;
        RequireCompleteArchive(build);
        return await StoreValidateAndActivateAsync(context, (build, capture, runInputs.Services), cancellationToken).ConfigureAwait(false);
    }

    [RequiresPublishedLayerScope]
    private async Task<TileOperationProgress> StoreValidateAndActivateAsync(
        ExportPublishContext context,
        (PMTilesBuildResult Build, ExportFeatureCapture Capture, IServiceProvider Services) run,
        CancellationToken cancellationToken)
    {
        var current = run.Build.Progress with { CurrentPhase = "Uploading Export files" };
        await WriteProgressAsync(current, cancellationToken).ConfigureAwait(false);
        var artifacts = new ExportArtifactFiles(
            run.Build.ArchiveStream!, await Sha256Async(run.Build.ArchiveStream!, cancellationToken).ConfigureAwait(false),
            run.Capture.GeoParquet, run.Capture.GeoParquetSha256);
        // Describe before storing: S3 storage closes the archive stream once it has uploaded it.
        var described = Describe(context, artifacts, run.Build);
        var checks = await StoreAndCheckAsync(context, artifacts, current.JobId, run.Services, cancellationToken).ConfigureAwait(false);
        var descriptor = Validated(context, run.Capture, described, checks);
        var layer = await LayerFactsAsync(context, run.Services, cancellationToken).ConfigureAwait(false);
        var companions = new ExportCompanionInput(descriptor, layer);
        companions = companions with { Thumbnail = TryRenderThumbnail(context, run.Capture, companions) };
        return await ActivateAsync(current, context, companions, run.Build, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ExportPublishContext> OpenExportAsync(ExportRunInputs inputs, CancellationToken cancellationToken)
    {
        var (request, graphProvider, services) = (inputs.Request, inputs.GraphProvider, inputs.Services);
        RequireSupportedTileMatrixSet(request);

        var store = OpenExportStore(services, request.ExportId!);
        var pointerETag = await store.ReadPointerETagAsync(cancellationToken).ConfigureAwait(false);
        var unpublishedETag = await store.ReadUnpublishedETagAsync(cancellationToken).ConfigureAwait(false);
        await ExportUnpublishGuard.RequireNotUnpublishedAsync(
            store, new ExportUnpublishFence(unpublishedETag, JobCreatedAt), cancellationToken).ConfigureAwait(false);

        var source = await ExportLayerSource.OpenAsync(
            graphProvider, services, request.ServiceId!, request.LayerId!.Value, cancellationToken).ConfigureAwait(false);
        var ownership = new ExportLayerOwnership(
            source.Published, await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false));
        await RequireSameLayerAsync(
            new ExportSourceCheck { Store = store, Ownership = ownership, PointerETag = pointerETag, UnpublishedETag = unpublishedETag },
            cancellationToken).ConfigureAwait(false);

        using var layerScope = LayerDefinitionFilterScope.Push(source.Published.Publication);
        var scope = await RequireReadScopeAsync(inputs, source, cancellationToken).ConfigureAwait(false);
        await RequireWholeVersionIsNotReplacedAsync(store, (scope, pointerETag), cancellationToken).ConfigureAwait(false);
        return new ExportPublishContext
        {
            Run = NewExportRun(request.ExportId!),
            Source = source,
            Fields = ExportFields.Resolve(source.Resource, request.IdentityField!, scope.WithheldFields),
            Store = store,
            Ownership = ownership,
            Requester = inputs.Requester,
            Scope = scope,
            PointerETag = pointerETag,
            UnpublishedETag = unpublishedETag,
            PublicPromoter = services.GetService<PublicExportPromoter>(),
            PublicRevocation = services.GetService<PublicExportRevocationService>()
        };
    }

    [RequiresPublishedLayerScope]
    private static async Task<ExportReadScope> RequireReadScopeAsync(
        ExportRunInputs inputs, ExportLayerSource source, CancellationToken cancellationToken)
    {
        if (inputs.Requester is not null)
        {
            await ExportRequester.RequireLayerAccessAsync(
                (inputs.Requester, source.Published), inputs.Services, cancellationToken).ConfigureAwait(false);
        }

        return await ExportReadScope.CaptureAsync(
            inputs.Services, (source.Resource, inputs.Requester), cancellationToken).ConfigureAwait(false);
    }

    // Readers of a Version that holds the whole Layer would lose it to one that only its requester may read.
    private static async Task RequireWholeVersionIsNotReplacedAsync(
        ExportStore store, (ExportReadScope Scope, string? PointerETag) export, CancellationToken cancellationToken)
    {
        if (!export.Scope.IsPartOfLayer || export.PointerETag is null)
        {
            return;
        }

        var pointer = await store.ReadPointerAsync(cancellationToken).ConfigureAwait(false);
        var current = pointer is null ? null : await store.ReadCollectionAsync(pointer, cancellationToken).ConfigureAwait(false);
        if (current is { IsPartOfLayer: false })
        {
            throw new ExportException(
                "The current Version of this Export holds the whole Layer, and its requester may read only a part of it. Choose another export id.");
        }
    }

    private static void RequireSupportedTileMatrixSet(TileOperationStartRequest request)
    {
        if (!string.Equals(request.TileMatrixSetId, "WebMercatorQuad", StringComparison.OrdinalIgnoreCase))
        {
            throw new ExportException("Only TileMatrixSetId 'WebMercatorQuad' is currently supported.");
        }
    }

    private static ExportStore OpenExportStore(IServiceProvider services, string exportId)
    {
        var storage = services.GetService<ICloudFileStorage>()
            ?? throw new ExportException("Cloud storage is not configured. Export requires cloud storage.");
        var options = services.GetRequiredService<IOptions<CloudStorageOptions>>().Value;
        return ExportStore.Create(storage, options, exportId);
    }

    private static ExportVersionRun NewExportRun(string exportId)
    {
        var capturedAt = DateTimeOffset.UtcNow;
        var captureId = $"capture-{Guid.NewGuid():N}";
        return new ExportVersionRun(exportId, ExportVersionFactory.NewVersion(capturedAt, captureId), captureId, capturedAt);
    }

    // An Export id names one Layer; another Layer must not replace it, even after unpublish.
    private static async Task RequireSameLayerAsync(ExportSourceCheck check, CancellationToken cancellationToken)
    {
        if (await IsHeldByAnotherLayerAsync(check, cancellationToken).ConfigureAwait(false))
        {
            throw new ExportException(
                "This export id already exports a different layer; choose another export id.");
        }
    }

    private static async Task<bool> IsHeldByAnotherLayerAsync(ExportSourceCheck check, CancellationToken cancellationToken)
    {
        if (check.PointerETag is not null)
        {
            var pointer = await check.Store.ReadPointerAsync(cancellationToken).ConfigureAwait(false);
            var active = pointer is null ? null : await check.Store.ReadCollectionAsync(pointer, cancellationToken).ConfigureAwait(false);
            return active is null
                || await check.Ownership.IsFromAnotherLayerAsync(check.Store, active, cancellationToken).ConfigureAwait(false);
        }

        if (check.UnpublishedETag is not null)
        {
            var marker = await check.Store.ReadUnpublishedAsync(cancellationToken).ConfigureAwait(false);
            if (marker is not null && !string.IsNullOrEmpty(marker.ServiceId)
                && check.Ownership.IsFromAnotherDataset(marker.ServiceId, marker.LayerId))
            {
                return true;
            }
        }

        var existing = await check.Store.FindAnyStoredVersionAsync(cancellationToken).ConfigureAwait(false);
        return existing is not null
            && await check.Ownership.IsFromAnotherLayerAsync(check.Store, existing, cancellationToken).ConfigureAwait(false);
    }

    private TileOperationStartRequest CapturedTileRequest(TileOperationStartRequest request, double[] bounds)
    {
        var (minZoom, maxZoom) = ExportZoomDefaults.Complete(request.MinZoom, request.MaxZoom, new ExportZoomInputs
        {
            Bounds = bounds,
            MaxTiles = EffectiveMaxTiles(request),
            Zooms = new ExportZoomBounds(_tileLimits.MinTileZoom, _tileLimits.MaxTileZoom)
        });
        return request with { Bbox = bounds, MinZoom = minZoom, MaxZoom = maxZoom };
    }

    private static ImmutableDictionary<string, string> ExportMetadata(ExportVersionRun run)
        => ImmutableDictionary<string, string>.Empty
            .Add(ExportFeatureCapture.CaptureIdMetadataKey, run.CaptureId)
            .Add(ExportFeatureCapture.PublicationIdMetadataKey, run.ExportId)
            .Add(ExportFeatureCapture.VersionMetadataKey, run.Version);

    // The per-tile budget may drop attributes or features to fit a size; a paired archive must hold every
    // captured feature with its attributes at its deepest zoom, so only maxTiles bounds that level. The
    // overview zooms above it keep the standard budget, so one tile never encodes the whole layer. Tile
    // providers thin dense points below MaxZoomLevel, so it names the archive's deepest zoom, not the server's.
    private TileLimits UnbudgetedTileLimits(int deepestZoom) => new()
    {
        MaxTilesPerRequest = _tileLimits.MaxTilesPerRequest,
        MaxZoomLevel = deepestZoom,
        MinZoomLevel = _tileLimits.MinZoomLevel,
        TileGenerationTimeout = _tileLimits.TileGenerationTimeout,
        MaxTileSize = long.MaxValue,
        MaxFeaturesPerTile = int.MaxValue
    };

    private static void RequireCompleteArchive(PMTilesBuildResult build)
    {
        if (build.Failed > 0)
        {
            throw new ExportException($"{build.Failed} tiles failed during generation; nothing was published.");
        }

        if (build.WasTruncated)
        {
            throw new ExportException("The tile pyramid exceeds maxTiles; raise maxTiles or lower maxZoom so every captured feature is tiled.");
        }
    }

    [RequiresPublishedLayerScope]
    private static async Task<List<ExportValidationCheck>> StoreAndCheckAsync(
        ExportPublishContext context,
        ExportArtifactFiles artifacts,
        string jobId,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var run = context.Run;
        var pmtilesKey = context.Store.VersionKey(run.Version, ExportVersionFactory.PmtilesFileName(run));
        var parquetKey = context.Store.VersionKey(run.Version, ExportVersionFactory.GeoparquetFileName(run));
        var tags = context.Scope.Stamp(ImmutableDictionary<string, string>.Empty
            .Add("jobId", jobId)
            .Add("layerId", context.Source.StorageLayerId.ToString(CultureInfo.InvariantCulture)));

        // The paired operation tag keeps these archives out of the generic PMTiles range proxy, which
        // serves only "publish" objects and cannot apply the publication read policy.
        await context.Store.PutOnceAsync(pmtilesKey, artifacts.Archive, PmtilesExportArtifact.MediaTypeValue,
            PMTilesProxySourceResolver.StampPublishMetadata(
                tags.Add("operation", TileCacheExecutionSpecBuilder.ExportOperation), context.Source.Published),
            cancellationToken).ConfigureAwait(false);
        await context.Store.PutOnceAsync(parquetKey, artifacts.Parquet, GeoparquetExportArtifact.MediaTypeValue,
            tags.Add("operation", TileCacheExecutionSpecBuilder.ExportOperation), cancellationToken).ConfigureAwait(false);

        var unchanged = await context.Source.IsUnchangedAsync(
            services.GetRequiredService<IMetadataV2GraphProvider>(), cancellationToken).ConfigureAwait(false);
        var scopeNow = await ExportReadScope.CaptureAsync(
            services, (context.Source.Resource, context.Requester), cancellationToken).ConfigureAwait(false);
        return
        [
            await StoredCopyCheckAsync(context.Store, (pmtilesKey, artifacts.ArchiveSha256), "pmtiles-stored", cancellationToken).ConfigureAwait(false),
            await StoredCopyCheckAsync(context.Store, (parquetKey, artifacts.ParquetSha256), "geoparquet-stored", cancellationToken).ConfigureAwait(false),
            UnchangedCheck("source-unchanged", unchanged ? null : "The layer or its metadata changed during capture; retry the publish."),
            UnchangedCheck(
                "read-rules-unchanged",
                scopeNow.Requester.Rules == context.Scope.Requester.Rules
                    ? null
                    : "A row rule or a hidden field of the layer changed during capture; start the Export again.")
        ];
    }

    private static ExportValidationCheck UnchangedCheck(string name, string? change)
        => change is null
            ? new ExportValidationCheck(name, ExportValidation.Passed)
            : new ExportValidationCheck(name, ExportValidation.Failed) { Detail = change };

    private static StoredPair Describe(ExportPublishContext context, ExportArtifactFiles artifacts, PMTilesBuildResult build)
    {
        var run = context.Run;
        return new StoredPair(
            new PmtilesExportArtifact
            {
                Href = ExportVersionFactory.PmtilesFileName(run),
                Bytes = artifacts.Archive.Length,
                Sha256 = artifacts.ArchiveSha256,
                CaptureId = run.CaptureId,
                Fields = context.Fields.TileFields,
                VectorLayer = "layer",
                Minzoom = build.MinZoom,
                Maxzoom = build.MaxZoom
            },
            new GeoparquetExportArtifact
            {
                Href = ExportVersionFactory.GeoparquetFileName(run),
                Bytes = artifacts.Parquet.Length,
                Sha256 = artifacts.ParquetSha256,
                CaptureId = run.CaptureId,
                Fields = context.Fields.ParquetFields
            });
    }

    private static ExportVersion Validated(
        ExportPublishContext context,
        ExportFeatureCapture capture,
        StoredPair artifacts,
        List<ExportValidationCheck> checks)
    {
        var draft = ExportVersionFactory.Create(context.Run, context.Source, capture, context.Fields,
            (artifacts, context.Fields.IdentityField, new ExportValidation(ExportValidation.Passed, DateTimeOffset.UtcNow, checks)))
            with
        { IsPartOfLayer = context.Scope.IsPartOfLayer };
        var violations = ExportVersionRules.Violations(draft);
        checks.Add(violations.Count == 0
            ? new ExportValidationCheck("descriptor-rules", ExportValidation.Passed)
            : new ExportValidationCheck("descriptor-rules", ExportValidation.Failed) { Detail = string.Join(", ", violations) });

        var failed = checks.Where(check => check.Status != ExportValidation.Passed).ToList();
        if (failed.Count > 0)
        {
            throw new ExportException("Validation failed: " + string.Join("; ",
                failed.Select(check => check.Detail is null ? check.Name : $"{check.Name} ({check.Detail})")));
        }

        return draft with { Validation = draft.Validation with { Checks = checks } };
    }

    // The companion files describe the layer's public metadata and stored style as they are at publish time.
    private async Task<ExportLayerFacts> LayerFactsAsync(
        ExportPublishContext context, IServiceProvider services, CancellationToken cancellationToken)
    {
        var service = context.Source.Published.Service.Metadata;
        var style = await TryReadStoredStyleAsync(context, services, cancellationToken).ConfigureAwait(false);
        var host = new[] { service.Publisher, service.Title, service.Name }.FirstOrDefault(name => !string.IsNullOrWhiteSpace(name))?.Trim()
            ?? service.Id;
        return new ExportLayerFacts(
            context.Source.Resource.Metadata.WithServiceGovernanceFallbacks(service), host, style);
    }

    // The companion files are a convenience: a style catalog outage falls back to default paints
    // rather than failing a publish whose artifacts are already stored.
    private async Task<string?> TryReadStoredStyleAsync(
        ExportPublishContext context, IServiceProvider services, CancellationToken cancellationToken)
    {
        try
        {
            return services.GetService<ILayerStyleCatalog>() is { } catalog
                ? (await catalog.GetLayerStyleAsync(context.Source.StorageLayerId, cancellationToken).ConfigureAwait(false))?.MapLibreStyleJson
                : null;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            TileOperationLog.ExportStoredStyleSkipped(_logger, VersionLabel(context.Run), ex);
            return null;
        }
    }

    // A server image without the native renderer, or a style the renderer rejects, publishes without a thumbnail.
    private byte[]? TryRenderThumbnail(
        ExportPublishContext context, ExportFeatureCapture capture, ExportCompanionInput companions)
    {
        try
        {
            var style = ExportStyleAsset.PublicStoredStyle(
                companions.StoredMapLibreStyle, [.. companions.PublicFields.Select(field => field.Name)]);
            return ExportThumbnail.Render(
                new ExportThumbnailSource(capture.ThumbnailFeatures, capture.Bounds, context.Source.Resource.ReadGeometryType()), style);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            TileOperationLog.ExportThumbnailSkipped(_logger, VersionLabel(context.Run), ex);
            return null;
        }
    }

    private static string VersionLabel(ExportVersionRun run) => $"{run.ExportId}/{run.Version}";

    private async Task<TileOperationProgress> ActivateAsync(
        TileOperationProgress current,
        ExportPublishContext context,
        ExportCompanionInput validated,
        PMTilesBuildResult build,
        CancellationToken cancellationToken)
    {
        var run = context.Run;
        var companions = validated with { Descriptor = validated.Descriptor with { PublishedAt = DateTimeOffset.UtcNow } };
        var collectionKey = context.Store.VersionKey(run.Version, ExportCollectionDocument.FileName);
        await PutCompanionFilesAsync(context, companions, cancellationToken).ConfigureAwait(false);
        await context.Store.PutJsonOnceAsync(collectionKey, ExportVersionFactory.Collection(companions),
            ExportVersionJsonContext.Default.JsonObject, cancellationToken).ConfigureAwait(false);

        await ExportUnpublishGuard.RequireNotUnpublishedAsync(
            context.Store, new ExportUnpublishFence(context.UnpublishedETag, JobCreatedAt), cancellationToken).ConfigureAwait(false);

        await SwitchPointerAsync(context.Store, context.Run, context.PointerETag).ConfigureAwait(false);
        if (context.UnpublishedETag is not null)
        {
            await ExportUnpublishGuard.TryClearUnpublishedIfUnchangedAsync(context.Store, context.UnpublishedETag).ConfigureAwait(false);
        }

        var publicDelivery = await TryPromotePublicAsync(context, companions.Descriptor, cancellationToken).ConfigureAwait(false);
        TileOperationLog.ExportActivated(_logger, current.JobId, run.ExportId, run.Version);
        return current with
        {
            ArchiveSizeBytes = build.ArchiveSize,
            PublishedExportVersion = new PublishedExportVersion(run.ExportId, run.Version, run.CaptureId, collectionKey, context.Store.PointerKey)
            {
                Public = publicDelivery
            },
            Status = OperationStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = null,
            CurrentPhase = "Export completed"
        };
    }

    private async Task<PublicExportDeliveryStatus?> TryPromotePublicAsync(
        ExportPublishContext context,
        ExportVersion descriptor,
        CancellationToken cancellationToken)
    {
        if (context.PublicPromoter is null)
        {
            return null;
        }

        if (descriptor.IsPartOfLayer)
        {
            return StaysSignedIn("stays on signed-in routes: this Version holds only a part of the Layer");
        }

        var input = new PublicExportPromotionInput
        {
            Descriptor = descriptor,
            PrivateStore = context.Store,
            Resource = context.Source.Resource,
            Service = context.Source.Published.Service,
            Layer = context.Source.Published.Publication,
            StorageLayerId = context.Source.StorageLayerId,
            LayerIndex = context.Source.Published.Publication.LayerIndex ?? context.Source.StorageLayerId,
            MetadataRevision = context.Source.MetadataRevision
        };
        PublicExportDeliveryStatus result;
        try
        {
            result = await context.PublicPromoter.PromoteAsync(input, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            TileOperationLog.ExportPublicPromotionFailed(_logger, VersionLabel(context.Run), ex);
            return StaysSignedIn("Public promotion failed; Export remains on signed-in routes.");
        }

        return await FencePromotedAsync(context, result, cancellationToken).ConfigureAwait(false);
    }

    private static PublicExportDeliveryStatus StaysSignedIn(string reason)
        => new(PublicExportDeliveryStatus.StaysSignedIn) { Reason = reason };

    private async Task<PublicExportDeliveryStatus> FencePromotedAsync(
        ExportPublishContext context,
        PublicExportDeliveryStatus result,
        CancellationToken cancellationToken)
    {
        if (result.Status is not (PublicExportDeliveryStatus.Promoted or PublicExportDeliveryStatus.PromotedUnreadable))
        {
            return result;
        }

        string? currentETag;
        try
        {
            currentETag = await context.Store.ReadUnpublishedETagAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            TileOperationLog.ExportPublicPromotionFenceRevokeFailed(_logger, VersionLabel(context.Run), ex);
            return result;
        }

        if (currentETag is null || string.Equals(currentETag, context.UnpublishedETag, StringComparison.Ordinal))
        {
            return result;
        }

        return await RevokeUnpublishedAfterPromotionAsync(context).ConfigureAwait(false);
    }

    private async Task<PublicExportDeliveryStatus> RevokeUnpublishedAfterPromotionAsync(ExportPublishContext context)
    {
        if (context.PublicRevocation is not null)
        {
            try
            {
                await context.PublicRevocation.RevokeUnpublishedAsync(
                    context.Run.ExportId, changeId: null, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                TileOperationLog.ExportPublicPromotionFenceRevokeFailed(_logger, VersionLabel(context.Run), ex);
                return new PublicExportDeliveryStatus(PublicExportDeliveryStatus.StaysSignedIn)
                {
                    Reason = "Export was unpublished during public promotion; immediate public revocation failed and will be retried by the revocation sweep."
                };
            }
        }

        return new PublicExportDeliveryStatus(PublicExportDeliveryStatus.StaysSignedIn)
        {
            Reason = "Export was unpublished during public promotion; public copy revoked."
        };
    }

    private static async Task PutCompanionFilesAsync(
        ExportPublishContext context, ExportCompanionInput companions, CancellationToken cancellationToken)
    {
        foreach (var file in ExportCompanionFiles.Render(companions))
        {
            await PutTextOnceAsync(context, file, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task PutTextOnceAsync(ExportPublishContext context, ExportCompanionFile file, CancellationToken cancellationToken)
    {
        using var body = new MemoryStream(file.Content, writable: false);
        await context.Store.PutOnceAsync(context.Store.VersionKey(context.Run.Version, file.FileName), body, file.MediaType,
            ImmutableDictionary<string, string>.Empty, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ExportValidationCheck> StoredCopyCheckAsync(
        ExportStore store,
        (string Key, string Sha256) expected,
        string name,
        CancellationToken cancellationToken)
    {
        var stored = await store.ReadBackAsync(expected.Key, cancellationToken).ConfigureAwait(false);
        return stored is { } copy && copy.Sha256 == expected.Sha256
            ? new ExportValidationCheck(name, ExportValidation.Passed)
            : new ExportValidationCheck(name, ExportValidation.Failed) { Detail = "The stored copy does not match the generated bytes." };
    }

    private static async Task<string> Sha256Async(Stream stream, CancellationToken cancellationToken)
    {
        stream.Position = 0;
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        stream.Position = 0;
        return Convert.ToHexStringLower(hash);
    }

    private async Task ReleaseUnusedAttemptAsync(ExportPublishContext context, IServiceProvider services, string jobId)
    {
        await DeleteUnusedVersionAsync(context, services, jobId).ConfigureAwait(false);
        try
        {
            await context.Store.ReleaseOperationIfUnactivatedAsync(jobId, context.Run, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            TileOperationLog.PublishOrphanCleanupFailed(_logger, jobId, $"export-operation:{context.Run.ExportId}", ex);
        }
    }

    private async Task DeleteUnusedVersionAsync(ExportPublishContext context, IServiceProvider services, string jobId)
    {
        var run = context.Run;
        if (await context.Store.PointerStateAsync(run.Version).ConfigureAwait(false) != PointerState.NamesOther)
        {
            return;
        }

        var storage = services.GetRequiredService<ICloudFileStorage>();
        foreach (var file in new[]
                 {
                     ExportVersionFactory.PmtilesFileName(run),
                     ExportVersionFactory.GeoparquetFileName(run),
                     ExportCollectionDocument.FileName
                 }.Concat(ExportCompanionFiles.FileNames))
        {
            await TryDeletePublishArtifactAsync(storage, context.Store.VersionKey(run.Version, file), jobId, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static TileOperationProgress ExportFailure(TileOperationProgress progress, string message)
        => progress with
        {
            Status = OperationStatus.Failed,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = message,
            CurrentPhase = "Failed"
        };
}
