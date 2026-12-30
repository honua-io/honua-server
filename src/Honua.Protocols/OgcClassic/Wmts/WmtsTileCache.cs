// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.Ogc.Classic.Wmts;

internal sealed record WmtsTileCacheKeyRequest
{
    public CloudStorageOptions? StorageOptions { get; init; }
    public required long Generation { get; init; }
    public required string SnapshotEtag { get; init; }
    public required string ServiceId { get; init; }
    public required string ServiceMetadataId { get; init; }
    public required string PublicationId { get; init; }
    public required string ResourceId { get; init; }
    public required int StorageLayerId { get; init; }
    public required int ServiceSrid { get; init; }
    public required int MaxFeatures { get; init; }
    public required string Style { get; init; }
    public required RasterMapRenderingPipeline.RasterStylePlan StylePlan { get; init; }
    public required string Format { get; init; }
    public required string TileMatrixSet { get; init; }
    public required int TileMatrix { get; init; }
    public required int TileCol { get; init; }
    public required int TileRow { get; init; }
    public required string RlsFingerprint { get; init; }
    public required string FieldMaskFingerprint { get; init; }
    public string StyleFingerprint { get; init; } = "s:none";
    public required string ScopeKey { get; init; }
    public TemporalFilter? TemporalFilter { get; init; }
    public VerticalSelection? VerticalSelection { get; init; }
    public GridGeometry? CustomGridGeometry { get; init; }
    public string SqlQueryParamsFingerprint { get; init; } = string.Empty;
    public bool BypassCache { get; init; }
}

internal sealed record WmtsTileCacheReadRequest
{
    public required ICloudFileStorage? Storage { get; init; }
    public required CloudStorageOptions? StorageOptions { get; init; }
    public required string ObjectKey { get; init; }
}

internal sealed record WmtsTileCachePlanInput
{
    public required MetadataV2Service Service { get; init; }
    public required string ServiceId { get; init; }
    public required MetadataV2Layer Publication { get; init; }
    public required MetadataV2Object Resource { get; init; }
    public required int StorageLayerId { get; init; }
    public required MetadataV2GraphSnapshot? Snapshot { get; init; }
    public required int ServiceSrid { get; init; }
    public required int MaxFeatures { get; init; }
    public required string Style { get; init; }
    public required string Format { get; init; }
    public required string TileMatrixSet { get; init; }
    public required int TileMatrix { get; init; }
    public required int TileCol { get; init; }
    public required int TileRow { get; init; }
    public TemporalFilter? TemporalFilter { get; init; }
    public VerticalSelection? VerticalSelection { get; init; }
    public GridGeometry? CustomGridGeometry { get; init; }
    public string SqlQueryParamsFingerprint { get; init; } = string.Empty;
    public bool BypassCache { get; init; }
}

internal sealed record WmtsTileCachePlan
{
    public required ICloudFileStorage Storage { get; init; }
    public required WmtsTileCacheKeyRequest KeyRequest { get; init; }
    public required string ObjectKey { get; init; }
    public required ImmutableArray<string> EnforcedMaskedFields { get; init; }
}

internal static class WmtsTileCache
{
    private const int DrawingRevision = 1;
    private const string ProtocolTag = "wmts";

    internal static Task<CloudTileCacheHit?> TryReadAsync(
        WmtsTileCacheReadRequest request,
        CancellationToken cancellationToken)
        => CloudTileCache.TryReadAsync(
            new CloudTileCacheReadRequest
            {
                Storage = request.Storage,
                StorageOptions = request.StorageOptions,
                ObjectKey = request.ObjectKey,
                Protocol = ProtocolTag
            },
            cancellationToken);

    internal static Task TryWriteAsync(
        WmtsTileCachePlan plan,
        byte[] imageBytes,
        CancellationToken cancellationToken)
        => CloudTileCache.TryWriteAsync(new CloudTileCacheWriteRequest
        {
            Storage = plan.Storage,
            StorageOptions = plan.KeyRequest.StorageOptions,
            ObjectKey = plan.ObjectKey,
            Data = imageBytes,
            ContentType = "image/png",
            FileName = $"{plan.KeyRequest.TileMatrix.ToString(CultureInfo.InvariantCulture)}-{plan.KeyRequest.TileCol.ToString(CultureInfo.InvariantCulture)}-{plan.KeyRequest.TileRow.ToString(CultureInfo.InvariantCulture)}.png",
            Metadata = BuildMetadata(plan.KeyRequest)
        }, cancellationToken);

    internal sealed record WmtsTileGetOrRenderRequest
    {
        public required HttpContext Context { get; init; }
        public required WmtsTileCachePlanInput Input { get; init; }
        public required Func<WmtsTileCachePlan?, Task<RasterMapRenderingPipeline.RasterTileRenderResult>> RenderAsync { get; init; }
    }

    internal static async Task<IResult> GetOrRenderAsync(
        WmtsTileGetOrRenderRequest request,
        CancellationToken cancellationToken)
    {
        var cachePlan = request.Input.BypassCache
            ? null
            : await BuildPlanAsync(request.Context, request.Input, cancellationToken).ConfigureAwait(false);
        if (cachePlan is { } activeCache && await TryReadCachedTileAsync(activeCache, cancellationToken).ConfigureAwait(false) is { } hit)
        {
            return Results.Bytes(hit.Data, hit.ContentType);
        }

        var renderResult = await request.RenderAsync(cachePlan).ConfigureAwait(false);
        if (!renderResult.IsSuccess)
        {
            return renderResult.Error!;
        }

        if (cachePlan is { } writePlan)
        {
            await TryWriteAsync(writePlan, renderResult.ImageBytes, cancellationToken).ConfigureAwait(false);
        }

        return Results.Bytes(renderResult.ImageBytes, "image/png");
    }

    private static Task<CloudTileCacheHit?> TryReadCachedTileAsync(WmtsTileCachePlan activeCache, CancellationToken cancellationToken)
        => TryReadAsync(new WmtsTileCacheReadRequest { Storage = activeCache.Storage, StorageOptions = activeCache.KeyRequest.StorageOptions, ObjectKey = activeCache.ObjectKey }, cancellationToken);

    internal static async Task<WmtsTileCachePlan?> BuildPlanAsync(
        HttpContext context,
        WmtsTileCachePlanInput input,
        CancellationToken cancellationToken)
    {
        var storage = context.RequestServices.GetService<ICloudFileStorage>();
        var storageOptions = context.RequestServices.GetService<IOptions<CloudStorageOptions>>()?.Value;
        if (storage is null || storageOptions?.Enabled == false ||
            input.Snapshot is not { } snapshot || !CloudTileCache.CanStoreTilesOf(snapshot, input.StorageLayerId))
        {
            return null;
        }

        var (keyContext, maskedFields) = await ResolveKeyContextAsync(
            new WmtsPolicyResolveTarget { Context = context, Input = input, SnapshotEtag = snapshot.Etag, Storage = storage, StorageOptions = storageOptions },
            cancellationToken).ConfigureAwait(false);
        if (keyContext is null)
        {
            return null;
        }

        var savedPlan = RasterMapRenderingPipeline.ResolveSavedStylePlan(
            input.Resource, input.StorageLayerId, context.RequestServices.GetService<IGeoServicesStyleConverter>());
        var keyRequest = CreateKeyRequest(input, keyContext, savedPlan);
        return new WmtsTileCachePlan
        {
            Storage = storage,
            KeyRequest = keyRequest,
            ObjectKey = BuildObjectKey(keyRequest),
            EnforcedMaskedFields = maskedFields
        };
    }

    private sealed record WmtsPolicyResolveTarget
    {
        public required HttpContext Context { get; init; }
        public required WmtsTileCachePlanInput Input { get; init; }
        public required string SnapshotEtag { get; init; }
        public required ICloudFileStorage Storage { get; init; }
        public CloudStorageOptions? StorageOptions { get; init; }
    }

    private static async Task<(WmtsTileKeyContext? KeyContext, ImmutableArray<string> MaskedFields)> ResolveKeyContextAsync(
        WmtsPolicyResolveTarget target,
        CancellationToken cancellationToken)
    {
        var targets = new TileCacheLayerPolicyTarget[] { new(target.Input.StorageLayerId, target.Input.Resource) };
        var rlsFingerprint = await CloudTileCache.BuildRlsFingerprintAsync(
            target.Context.RequestServices.GetService<IRowLevelSecurityFilterSource>(), targets, cancellationToken)
            .ConfigureAwait(false);
        if (rlsFingerprint is null)
        {
            return (null, []);
        }

        var maskSnapshot = await CloudTileCache.ResolveFieldMaskSnapshotAsync(
            target.Context.RequestServices.GetService<IFieldMaskSource>(), targets, cancellationToken)
            .ConfigureAwait(false);
        var styleCatalog = target.Context.RequestServices.GetService<ILayerStyleCatalog>();
        var activeStyle = styleCatalog is null
            ? null
            : await styleCatalog.GetLayerStyleAsync(target.Input.StorageLayerId, cancellationToken).ConfigureAwait(false);
        var (tenantId, activeSchema) = CloudTileGenerationCache.ResolveScope(target.Context);
        var scopeKey = CloudTileCache.FormatScopeKey(tenantId, activeSchema);
        var generation = await CloudTileGenerationCache.ResolveAsync(
            new TileGenerationRequest(target.Storage, target.StorageOptions, target.Context.RequestServices.GetService<IChangeTracker>())
            {
                ScopeKey = scopeKey
            },
            cancellationToken).ConfigureAwait(false);

        return (new WmtsTileKeyContext
        {
            SnapshotEtag = target.SnapshotEtag,
            StorageOptions = target.StorageOptions,
            Generation = generation,
            RlsFingerprint = rlsFingerprint,
            FieldMaskFingerprint = maskSnapshot.Fingerprint,
            ActiveStyle = activeStyle,
            ScopeKey = scopeKey
        }, maskSnapshot.MaskedFields[0]);
    }

    internal static string BuildObjectKey(WmtsTileCacheKeyRequest request)
    {
        var style = NormalizeToken(request.Style);
        var format = NormalizeToken(request.Format);
        var matrixSet = NormalizeToken(request.TileMatrixSet);
        var behaviorHash = CloudTileCache.Hash(BuildObjectKeyIdentity(request, (style, format, matrixSet)));

        return CloudTileCache.BuildObjectKey(
            request.StorageOptions,
            ProtocolTag,
            "tiles",
            request.ServiceId,
            behaviorHash,
            matrixSet,
            style,
            request.TileMatrix.ToString(CultureInfo.InvariantCulture),
            request.TileCol.ToString(CultureInfo.InvariantCulture),
            $"{request.TileRow.ToString(CultureInfo.InvariantCulture)}.png");
    }

    private static string BuildObjectKeyIdentity(
        WmtsTileCacheKeyRequest request,
        (string Style, string Format, string MatrixSet) normalized)
        => AppendSqlQueryParamsFingerprint(
            string.Join(
                '|',
                LengthPrefix(request.SnapshotEtag),
                LengthPrefix(request.ServiceMetadataId),
                LengthPrefix(request.PublicationId),
                LengthPrefix(request.ResourceId),
                request.StorageLayerId.ToString(CultureInfo.InvariantCulture),
                request.ServiceSrid.ToString(CultureInfo.InvariantCulture),
                request.MaxFeatures.ToString(CultureInfo.InvariantCulture),
                LengthPrefix(normalized.Style),
                LengthPrefix(normalized.Format),
                LengthPrefix(normalized.MatrixSet),
                EncodeCustomGrid(request.CustomGridGeometry),
                EncodeTemporal(request.TemporalFilter),
                EncodeVertical(request.VerticalSelection),
                request.RlsFingerprint,
                request.FieldMaskFingerprint,
                request.StyleFingerprint,
                request.Generation.ToString(CultureInfo.InvariantCulture),
                DrawingRevision.ToString(CultureInfo.InvariantCulture),
                request.ScopeKey),
            request.SqlQueryParamsFingerprint);

    private static string AppendSqlQueryParamsFingerprint(string rawIdentity, string fingerprint)
        => string.IsNullOrEmpty(fingerprint)
            ? rawIdentity
            : $"{rawIdentity}|sqlparams:{LengthPrefix(fingerprint)}";

    private sealed record WmtsTileKeyContext
    {
        public required string SnapshotEtag { get; init; }
        public CloudStorageOptions? StorageOptions { get; init; }
        public required long Generation { get; init; }
        public required string RlsFingerprint { get; init; }
        public required string FieldMaskFingerprint { get; init; }
        public required LayerStyleDefinition? ActiveStyle { get; init; }
        public required string ScopeKey { get; init; }
    }

    private static WmtsTileCacheKeyRequest CreateKeyRequest(
        WmtsTileCachePlanInput input,
        WmtsTileKeyContext keyContext,
        RasterMapRenderingPipeline.RasterStylePlan? savedPlan)
        => new()
        {
            StorageOptions = keyContext.StorageOptions,
            Generation = keyContext.Generation,
            SnapshotEtag = keyContext.SnapshotEtag,
            ServiceId = input.ServiceId,
            ServiceMetadataId = input.Service.Metadata.Id,
            PublicationId = input.Publication.Metadata.Id,
            ResourceId = input.Resource.Metadata.Id,
            StorageLayerId = input.StorageLayerId,
            ServiceSrid = input.ServiceSrid,
            MaxFeatures = input.MaxFeatures,
            Style = input.Style,
            StylePlan = savedPlan ?? RasterMapRenderingPipeline.GetRasterStylePlan(keyContext.ActiveStyle, input.StorageLayerId),
            Format = input.Format,
            TileMatrixSet = input.TileMatrixSet,
            TileMatrix = input.TileMatrix,
            TileCol = input.TileCol,
            TileRow = input.TileRow,
            RlsFingerprint = keyContext.RlsFingerprint,
            FieldMaskFingerprint = keyContext.FieldMaskFingerprint,
            StyleFingerprint = savedPlan is null ? EncodeStyle(keyContext.ActiveStyle) : EncodeSavedStyle(savedPlan),
            ScopeKey = keyContext.ScopeKey,
            TemporalFilter = input.TemporalFilter,
            VerticalSelection = input.VerticalSelection,
            CustomGridGeometry = input.CustomGridGeometry,
            SqlQueryParamsFingerprint = input.SqlQueryParamsFingerprint
        };

    private static ImmutableDictionary<string, string> BuildMetadata(WmtsTileCacheKeyRequest request)
        => ImmutableDictionary<string, string>.Empty
            .Add("operation", "GetTile")
            .Add("protocol", "WMTS")
            .Add("serviceId", request.ServiceId)
            .Add("publicationId", request.PublicationId)
            .Add("style", NormalizeToken(request.Style))
            .Add("tileMatrixSetId", request.TileMatrixSet)
            .Add("z", request.TileMatrix.ToString(CultureInfo.InvariantCulture))
            .Add("x", request.TileCol.ToString(CultureInfo.InvariantCulture))
            .Add("y", request.TileRow.ToString(CultureInfo.InvariantCulture))
            .Add("metadataEtag", request.SnapshotEtag);

    internal static string EncodeSavedStyle(RasterMapRenderingPipeline.RasterStylePlan plan)
        => $"s:saved:{CloudTileCache.Hash(plan.MapLibreStyleJson ?? string.Empty)}";

    private static string EncodeStyle(LayerStyleDefinition? style)
    {
        if (style is null)
        {
            return "s:none";
        }

        var raw = string.Join(
            '|',
            style.StyleVersion.ToString(CultureInfo.InvariantCulture),
            LengthPrefix(style.MapLibreStyleJson ?? string.Empty),
            LengthPrefix(style.DrawingInfoJson ?? string.Empty));
        return $"s:{CloudTileCache.Hash(raw)}";
    }

    private static string EncodeCustomGrid(GridGeometry? grid)
    {
        if (grid is null)
        {
            return "g:builtin";
        }

        var levels = string.Concat(grid.Levels
            .OrderBy(static level => level.Level)
            .Select(static level => string.Create(
                CultureInfo.InvariantCulture,
                $"{level.Level}:{level.ScaleDenominator:R}:{level.CellSize:R}:{level.MatrixWidth}:{level.MatrixHeight};")));
        var raw = string.Create(
            CultureInfo.InvariantCulture,
            $"{LengthPrefix(grid.Id)}|{grid.Srid}|{grid.IsGeographic}|{grid.TopLeftX:R}|{grid.TopLeftY:R}|{grid.TileWidth}|{grid.TileHeight}|{levels}");
        return $"g:{CloudTileCache.Hash(raw)}";
    }

    private static string EncodeTemporal(TemporalFilter? filter)
    {
        if (filter is not { } value)
        {
            return "t:none";
        }

        var start = value.Start?.UtcTicks.ToString(CultureInfo.InvariantCulture) ?? "null";
        var end = value.End?.UtcTicks.ToString(CultureInfo.InvariantCulture) ?? "null";
        return $"t:{LengthPrefix(value.PropertyName)}:{value.PropertyType}:{LengthPrefix(value.EndPropertyName ?? string.Empty)}:{start}:{end}";
    }

    private static string EncodeVertical(VerticalSelection? selection)
        => selection is not { } value
            ? "v:none"
            : $"v:{LengthPrefix(value.RawValue)}:{value.Min.ToString("R", CultureInfo.InvariantCulture)}:{value.Max.ToString("R", CultureInfo.InvariantCulture)}";

    private static string NormalizeToken(string value)
        => (value ?? string.Empty).Trim().ToLowerInvariant();

    private static string LengthPrefix(string value)
        => $"{value.Length.ToString(CultureInfo.InvariantCulture)}:{value}";
}
