// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Rendering;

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
    public required string Format { get; init; }
    public required string TileMatrixSet { get; init; }
    public required int TileMatrix { get; init; }
    public required int TileCol { get; init; }
    public required int TileRow { get; init; }
    public required string RlsFingerprint { get; init; }
    public required string FieldMaskFingerprint { get; init; }
    public required string ScopeKey { get; init; }
    public TemporalFilter? TemporalFilter { get; init; }
    public VerticalSelection? VerticalSelection { get; init; }
}

internal static class WmtsTileCache
{
    private const int DrawingRevision = 1;
    private const string ProtocolTag = "wmts";

    internal static Task<CloudTileCacheHit?> TryReadAsync(
        ICloudFileStorage? storage,
        CloudStorageOptions? storageOptions,
        string objectKey,
        CancellationToken cancellationToken)
        => CloudTileCache.TryReadAsync(
            new CloudTileCacheReadRequest(storage, storageOptions, objectKey, ProtocolTag),
            cancellationToken);

    internal static Task TryWriteAsync(
        ICloudFileStorage? storage,
        WmtsTileCacheKeyRequest keyRequest,
        byte[] imageBytes,
        CancellationToken cancellationToken)
        => CloudTileCache.TryWriteAsync(new CloudTileCacheWriteRequest
        {
            Storage = storage,
            StorageOptions = keyRequest.StorageOptions,
            ObjectKey = BuildObjectKey(keyRequest),
            Data = imageBytes,
            ContentType = "image/png",
            FileName = $"{keyRequest.TileMatrix.ToString(CultureInfo.InvariantCulture)}-{keyRequest.TileCol.ToString(CultureInfo.InvariantCulture)}-{keyRequest.TileRow.ToString(CultureInfo.InvariantCulture)}.png",
            Metadata = BuildMetadata(keyRequest)
        }, cancellationToken);

    internal static string BuildObjectKey(WmtsTileCacheKeyRequest request)
    {
        var style = NormalizeToken(request.Style);
        var format = NormalizeToken(request.Format);
        var matrixSet = NormalizeToken(request.TileMatrixSet);
        var behaviorHash = CloudTileCache.Hash(string.Join(
            '|',
            LengthPrefix(request.SnapshotEtag),
            LengthPrefix(request.ServiceMetadataId),
            LengthPrefix(request.PublicationId),
            LengthPrefix(request.ResourceId),
            request.StorageLayerId.ToString(CultureInfo.InvariantCulture),
            request.ServiceSrid.ToString(CultureInfo.InvariantCulture),
            request.MaxFeatures.ToString(CultureInfo.InvariantCulture),
            LengthPrefix(style),
            LengthPrefix(format),
            LengthPrefix(matrixSet),
            EncodeTemporal(request.TemporalFilter),
            EncodeVertical(request.VerticalSelection),
            request.RlsFingerprint,
            request.FieldMaskFingerprint,
            request.Generation.ToString(CultureInfo.InvariantCulture),
            DrawingRevision.ToString(CultureInfo.InvariantCulture),
            request.ScopeKey));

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

    private static string EncodeTemporal(TemporalFilter? filter)
    {
        if (filter is not { } value)
        {
            return "t:none";
        }

        var start = value.Start?.UtcTicks.ToString(CultureInfo.InvariantCulture) ?? "null";
        var end = value.End?.UtcTicks.ToString(CultureInfo.InvariantCulture) ?? "null";
        var endProp = LengthPrefix(value.EndPropertyName ?? string.Empty);
        return $"t:{LengthPrefix(value.PropertyName)}:{value.PropertyType}:{endProp}:{start}:{end}";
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
