// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.GeoServices.MapServer;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

[Collection(MapServerTileGenerationCacheTestGroup.Name)]
[Protocol(TestProtocols.MapServer)]
public sealed class MapServerSqlQueryTileCacheKeyTests
{
    [UnitTest]
    [Operation(Operations.Tile)]
    public void BuildMapServerTileCacheKey_SqlQueryParamsFingerprint_SeparatesEntriesAndKeepsLegacyOverloadIdentical()
    {
        var requestBase = CreateBaseRequest();
        var legacyKey = BuildLegacyKey(requestBase);

        var emptyKey = MapServerEndpoints.BuildMapServerTileCacheKey(requestBase);
        var keyA = MapServerEndpoints.BuildMapServerTileCacheKey(requestBase with
        {
            SqlQueryParamsFingerprint = SqlQueryParameterValues.FromDictionary(
                new Dictionary<string, string> { ["min_pop"] = "100" }).ComputeFingerprint()
        });
        var keyB = MapServerEndpoints.BuildMapServerTileCacheKey(requestBase with
        {
            SqlQueryParamsFingerprint = SqlQueryParameterValues.FromDictionary(
                new Dictionary<string, string> { ["min_pop"] = "200" }).ComputeFingerprint()
        });
        var keyDelimiter = MapServerEndpoints.BuildMapServerTileCacheKey(requestBase with
        {
            SqlQueryParamsFingerprint = "7:min_pop=3:100|sqlparams:forged"
        });

        emptyKey.Should().Be(legacyKey);
        new[] { emptyKey, keyA, keyB, keyDelimiter }
            .Distinct(StringComparer.Ordinal)
            .Should()
            .HaveCount(4);
    }

    private static MapServerEndpoints.MapServerTileCacheKeyRequest CreateBaseRequest()
    {
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "svc" },
            Protocols = ["MapServer"],
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
        };
        var snapshot = new MetadataV2GraphSnapshot(
            new MetadataV2Graph { Services = [service] },
            "\"etag-1\"",
            DateTimeOffset.UtcNow);
        var renderLayers = new[]
        {
            new RasterMapRenderingPipeline.RenderLayerDescriptor(
                LayerId: 1,
                HasGeometry: true,
                GeometryType: MetadataV2GeometryType.Point)
        };
        return new MapServerEndpoints.MapServerTileCacheKeyRequest
        {
            Generation = 1,
            StorageOptions = new CloudStorageOptions { Enabled = true },
            Snapshot = snapshot,
            ServiceId = "svc",
            Service = service,
            RenderLayers = renderLayers,
            ServiceSrid = 3857,
            MaxFeatures = 1000,
            RlsFingerprint = "none",
            FieldMaskFingerprint = string.Empty,
            Z = 5,
            Y = 12,
            X = 10
        };
    }

    private static string BuildLegacyKey(MapServerEndpoints.MapServerTileCacheKeyRequest request)
        => MapServerEndpoints.BuildMapServerTileCacheKey(
            request.Generation,
            request.StorageOptions,
            request.Snapshot,
            request.ServiceId,
            request.Service,
            request.RenderLayers,
            request.ServiceSrid,
            request.MaxFeatures,
            request.RlsFingerprint,
            request.FieldMaskFingerprint,
            request.Z,
            request.Y,
            request.X);
}
