// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Caching;

internal sealed record MvtTileCacheKeyParts
{
    public required string ServiceKey { get; init; }
    public required string MatrixSetId { get; init; }
    public required string MetadataEtag { get; init; }
    public required long Generation { get; init; }
    public required string ScopeKey { get; init; }
    public required string LayerKey { get; init; }
    public required int StorageLayerId { get; init; }
    public required int Z { get; init; }
    public required int X { get; init; }
    public required int Y { get; init; }
    public string Style { get; init; } = string.Empty;
    public string RlsFingerprint { get; init; } = "none";
    public string FieldMaskFingerprint { get; init; } = string.Empty;
}

internal sealed record MvtTileCachePlanRequest
{
    public required int StorageLayerId { get; init; }
    public required int X { get; init; }
    public required int Y { get; init; }
    public required int Z { get; init; }
    public required FeatureQuery? Query { get; init; }
    public string? ServiceId { get; init; }
    public string? LayerId { get; init; }
    public string? TileMatrixSetId { get; init; }
    public string? Style { get; init; }
}

internal sealed record MvtTileCachePlan
{
    public required ICloudFileStorage Storage { get; init; }
    public CloudStorageOptions? StorageOptions { get; init; }
    public required string ObjectKey { get; init; }
    public required MvtTileCacheKeyParts KeyParts { get; init; }
}

internal static class MvtTileCache
{
    internal const string ContentType = "application/vnd.mapbox-vector-tile";
    internal const string Protocol = "mvt";
    internal const int DrawingRevision = 1;
    internal const string DefaultMatrixSetId = "WebMercatorQuad";

    internal static string NormalizeStyle(string? style)
    {
        if (string.IsNullOrWhiteSpace(style) ||
            string.Equals(style, "default", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return style.Trim();
    }

    internal static bool IsCacheableQuery(FeatureQuery? query)
    {
        if (query is not { } value)
        {
            return true;
        }

        return string.IsNullOrWhiteSpace(value.Where)
            && value.SqlFilter is null
            && value.TemporalFilter is null
            && value.SpatialFilter is null
            && value.ObjectIds is not { Length: > 0 }
            && value.EnforcedMaskedFields is not { Length: > 0 };
    }

    internal static string BuildObjectKey(CloudStorageOptions? storageOptions, MvtTileCacheKeyParts parts)
    {
        var normalizedStyle = NormalizeStyle(parts.Style);
        var hasVariant = normalizedStyle.Length > 0
            || !string.Equals(parts.RlsFingerprint, "none", StringComparison.Ordinal)
            || !string.IsNullOrEmpty(parts.FieldMaskFingerprint);

        var baseIdentity = string.Join(
            '|',
            parts.MetadataEtag,
            parts.ServiceKey,
            parts.LayerKey,
            parts.StorageLayerId.ToString(CultureInfo.InvariantCulture),
            parts.MatrixSetId.ToLowerInvariant(),
            parts.Generation.ToString(CultureInfo.InvariantCulture),
            DrawingRevision.ToString(CultureInfo.InvariantCulture),
            parts.ScopeKey);

        var rawIdentity = hasVariant
            ? string.Join(
                '|',
                baseIdentity,
                $"style:{normalizedStyle.Length}:{normalizedStyle}",
                $"rls:{parts.RlsFingerprint}",
                $"mask:{parts.FieldMaskFingerprint}")
            : baseIdentity;

        var behaviorHash = CloudTileCache.Hash(rawIdentity);
        return CloudTileCache.BuildObjectKey(
            storageOptions,
            Protocol,
            "tiles",
            parts.ServiceKey,
            behaviorHash,
            parts.MatrixSetId,
            parts.Z.ToString(CultureInfo.InvariantCulture),
            parts.X.ToString(CultureInfo.InvariantCulture),
            $"{parts.Y.ToString(CultureInfo.InvariantCulture)}.mvt");
    }

    internal static async Task<MvtTileCachePlan?> TryPlanAsync(
        HttpContext context,
        MvtTileCachePlanRequest request,
        CancellationToken cancellationToken)
    {
        if (!IsCacheableQuery(request.Query) ||
            !string.IsNullOrWhiteSpace(LayerDefinitionFilterScope.Current?.PermanentFilter?.Expression))
        {
            return null;
        }

        var storage = context.RequestServices.GetService<ICloudFileStorage>();
        var storageOptions = context.RequestServices.GetService<IOptions<CloudStorageOptions>>()?.Value;
        if (storage is null || storageOptions?.Enabled == false)
        {
            return null;
        }

        var graphProvider = context.RequestServices.GetService<IMetadataV2GraphProvider>();
        if (graphProvider is null)
        {
            return null;
        }

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (!snapshot.Index.ResourcesByStorageLayerId.TryGetValue(request.StorageLayerId, out var resource) ||
            !string.IsNullOrWhiteSpace(resource.PermanentFilter?.Expression))
        {
            return null;
        }

        var (rlsFingerprint, maskFingerprint) = await ResolvePolicyFingerprintsAsync(
            context.RequestServices,
            new TileCacheLayerPolicyTarget(request.StorageLayerId, resource),
            cancellationToken).ConfigureAwait(false);

        return await BuildPlanAsync(
            new MvtTileCachePlanBuildInput
            {
                Services = context.RequestServices,
                Storage = storage,
                StorageOptions = storageOptions,
                MetadataEtag = snapshot.Etag,
                Request = request,
                RlsFingerprint = rlsFingerprint,
                FieldMaskFingerprint = maskFingerprint
            },
            cancellationToken).ConfigureAwait(false);
    }

    internal static Task<CloudTileCacheHit?> TryReadAsync(MvtTileCachePlan plan, CancellationToken cancellationToken)
        => CloudTileCache.TryReadAsync(
            new CloudTileCacheReadRequest
            {
                Storage = plan.Storage,
                StorageOptions = plan.StorageOptions,
                ObjectKey = plan.ObjectKey,
                Protocol = Protocol
            },
            cancellationToken);

    internal static Task TryWriteAsync(MvtTileCachePlan plan, byte[] tileBytes, CancellationToken cancellationToken)
        => CloudTileCache.TryWriteAsync(
            new CloudTileCacheWriteRequest
            {
                Storage = plan.Storage,
                StorageOptions = plan.StorageOptions,
                ObjectKey = plan.ObjectKey,
                Data = tileBytes,
                ContentType = ContentType,
                FileName = $"{plan.KeyParts.Z.ToString(CultureInfo.InvariantCulture)}-{plan.KeyParts.X.ToString(CultureInfo.InvariantCulture)}-{plan.KeyParts.Y.ToString(CultureInfo.InvariantCulture)}.mvt",
                Metadata = BuildMetadata(plan.KeyParts)
            },
            cancellationToken);

    private sealed record MvtTileCachePlanBuildInput
    {
        public required IServiceProvider Services { get; init; }
        public required ICloudFileStorage Storage { get; init; }
        public CloudStorageOptions? StorageOptions { get; init; }
        public required string MetadataEtag { get; init; }
        public required MvtTileCachePlanRequest Request { get; init; }
        public required string RlsFingerprint { get; init; }
        public required string FieldMaskFingerprint { get; init; }
    }

    private static async Task<MvtTileCachePlan> BuildPlanAsync(
        MvtTileCachePlanBuildInput input,
        CancellationToken cancellationToken)
    {
        var activeSchema = SchemaContext.AmbientCurrentSchema
            ?? input.Services.GetService<ISchemaContext>()?.CurrentSchema
            ?? string.Empty;
        var scopeKey = CloudTileCache.FormatScopeKey(tenantId: null, activeSchema);
        var generation = await CloudTileGenerationCache.ResolveAsync(
            new TileGenerationRequest(input.Storage, input.StorageOptions, input.Services.GetService<IChangeTracker>())
            {
                ScopeKey = scopeKey
            },
            cancellationToken).ConfigureAwait(false);

        var request = input.Request;
        var keyParts = new MvtTileCacheKeyParts
        {
            ServiceKey = string.IsNullOrWhiteSpace(request.ServiceId) ? "all" : request.ServiceId,
            MatrixSetId = string.IsNullOrWhiteSpace(request.TileMatrixSetId) ? DefaultMatrixSetId : request.TileMatrixSetId,
            MetadataEtag = input.MetadataEtag,
            Generation = generation,
            ScopeKey = scopeKey,
            LayerKey = string.IsNullOrWhiteSpace(request.LayerId)
                ? request.StorageLayerId.ToString(CultureInfo.InvariantCulture)
                : request.LayerId,
            StorageLayerId = request.StorageLayerId,
            Z = request.Z,
            X = request.X,
            Y = request.Y,
            Style = NormalizeStyle(request.Style),
            RlsFingerprint = input.RlsFingerprint,
            FieldMaskFingerprint = input.FieldMaskFingerprint
        };

        return new MvtTileCachePlan
        {
            Storage = input.Storage,
            StorageOptions = input.StorageOptions,
            ObjectKey = BuildObjectKey(input.StorageOptions, keyParts),
            KeyParts = keyParts
        };
    }

    private static async Task<(string RlsFingerprint, string FieldMaskFingerprint)> ResolvePolicyFingerprintsAsync(
        IServiceProvider services,
        TileCacheLayerPolicyTarget target,
        CancellationToken cancellationToken)
    {
        var rlsSource = services.GetService<IRowLevelSecurityFilterSource>();
        var rlsFingerprint = await CloudTileCache.BuildRlsFingerprintAsync(
            rlsSource, [target], cancellationToken).ConfigureAwait(false);

        var maskSource = services.GetService<IFieldMaskSource>();
        var maskSnapshot = await CloudTileCache.ResolveFieldMaskSnapshotAsync(
            maskSource, [target], cancellationToken).ConfigureAwait(false);
        var hasMask = maskSnapshot.MaskedFields.Length > 0 && maskSnapshot.MaskedFields[0].Length > 0;
        return (rlsFingerprint, hasMask ? maskSnapshot.Fingerprint : string.Empty);
    }

    private static ImmutableDictionary<string, string> BuildMetadata(MvtTileCacheKeyParts parts)
        => ImmutableDictionary<string, string>.Empty
            .Add("protocol", Protocol)
            .Add("serviceId", parts.ServiceKey)
            .Add("layerId", parts.LayerKey)
            .Add("tileMatrixSetId", parts.MatrixSetId)
            .Add("z", parts.Z.ToString(CultureInfo.InvariantCulture))
            .Add("x", parts.X.ToString(CultureInfo.InvariantCulture))
            .Add("y", parts.Y.ToString(CultureInfo.InvariantCulture))
            .Add("metadataEtag", parts.MetadataEtag);
}
