// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Db.GeoServicesRest.Features.FeatureStore;
using Honua.Db.GeoServicesRest.Features.FeatureStore.Models;
using Honua.Db.GeoServicesRest.Features.FeatureStore.Services;
using Honua.Tests.ProviderUnitSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.GeoServicesRest.Tests;

[Trait("Tier", "Fast")]
public sealed class AuditFix_GeoServicesRest_Tests
{
    private const int LayerId = 1;
    private const string ServiceUrl = "https://services.arcgis.com/org/arcgis/rest/services/parcels/FeatureServer";

    private static readonly ParcelsLayerFixture Parcels = new(DataProviderNames.GeoServicesRest, "remote.parcels")
    {
        ObjectIdField = "objectid",
        GeometryField = "shape",
        GeometryType = MetadataV2GeometryType.Point,
        ConnectionName = "remote-parcels",
        AttributeFields = []
    };

    [Fact]
    public async Task QueryObjectIdsAsync_UntrustedHugeCount_DoesNotThrowOutOfMemory()
    {
        var client = new StubClient(reportedCount: int.MaxValue, objectIdsPage: [101, 102]);
        var reader = CreateReader(client);

        var ids = await reader.QueryObjectIdsAsync(LayerId, new FeatureQuery());

        Assert.Equal<long>([101, 102], [.. ids]);
        Assert.Equal(2, client.ObjectIdsCalls); // page 1 returned 2 IDs, page 2 returned empty
    }

    [Fact]
    public async Task QueryAsync_LimitZero_ReturnsEmptyWithoutFetchingFeaturePages()
    {
        var client = new StubClient(reportedCount: 5, objectIdsPage: [1, 2, 3, 4, 5]);
        var reader = CreateReader(client);

        var result = await reader.QueryAsync(LayerId, new FeatureQuery { Limit = 0 });

        Assert.Empty(result.Items);
        Assert.Equal(0, client.QueryCalls);
        Assert.Equal(5, result.TotalCount);
        Assert.True(result.HasMoreResults);
    }

    [Fact]
    public async Task QueryObjectIdsAsync_LimitZero_ReturnsEmptyWithoutUpstreamCalls()
    {
        var client = new StubClient(reportedCount: 5, objectIdsPage: [1, 2, 3, 4, 5]);
        var reader = CreateReader(client);

        var ids = await reader.QueryObjectIdsAsync(LayerId, new FeatureQuery { Limit = 0 });

        Assert.Empty(ids);
        Assert.Equal(0, client.CountCalls);
        Assert.Equal(0, client.ObjectIdsCalls);
    }

    [Fact]
    public void GeoServicesJsonWkbWriter_NestedIslandWithHole_AssignsInnerHoleToIslandShell()
    {
        // OuterShell (0..100 CW), LakeHole (10..90 CCW), IslandShell (20..80 CW), PondHole (30..70 CCW)
        const string json = """
            {
              "rings": [
                [[0,0],[0,100],[100,100],[100,0],[0,0]],
                [[10,10],[90,10],[90,90],[10,90],[10,10]],
                [[20,20],[20,80],[80,80],[80,20],[20,20]],
                [[30,30],[70,30],[70,70],[30,70],[30,30]]
              ]
            }
            """;

        using var doc = JsonDocument.Parse(json);
        var wkb = GeoServicesJsonWkbWriter.Write(doc.RootElement, MetadataV2GeometryType.Polygon);
        Assert.NotNull(wkb);

        // Parse WKB MultiPolygon ring counts: [byteOrder(1)][type=6(4)][numPolys=2(4)]...
        var span = wkb!.AsSpan();
        Assert.Equal(6u, BinaryPrimitives.ReadUInt32LittleEndian(span[1..5]));
        var numPolys = BinaryPrimitives.ReadUInt32LittleEndian(span[5..9]);
        Assert.Equal(2u, numPolys);

        var offset = 9;
        var ringCounts = new List<uint>();
        for (var p = 0; p < numPolys; p++)
        {
            offset += 5; // byteOrder + type (3)
            var numRings = BinaryPrimitives.ReadUInt32LittleEndian(span[offset..(offset + 4)]);
            offset += 4;
            ringCounts.Add(numRings);
            for (var r = 0; r < numRings; r++)
            {
                var numPts = BinaryPrimitives.ReadUInt32LittleEndian(span[offset..(offset + 4)]);
                offset += 4 + (int)(numPts * 16);
            }
        }

        Assert.Equal<uint>([2u, 2u], ringCounts);
    }

    private static IFeatureReader CreateReader(IGeoServicesRestFeatureClient client)
    {
        var connection = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.GeoServicesRest,
            Name = "remote-parcels",
            ConnectionString = ServiceUrl
        };
        var provider = new GeoServicesRestFeatureStore(
            client,
            NullLogger<GeoServicesRestFeatureStore>.Instance,
            new LayerReadSecurityResolver(null, null, null, null));
        return ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(Parcels.CreateBinding(provider, connection));
    }

    private sealed class StubClient(long reportedCount, long[] objectIdsPage) : IGeoServicesRestFeatureClient
    {
        public int QueryCalls { get; private set; }
        public int CountCalls { get; private set; }
        public int ObjectIdsCalls { get; private set; }

        public Task<GeoServicesRestQueryResponse> QueryAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            QueryCalls++;
            return Task.FromResult(new GeoServicesRestQueryResponse { Features = [] });
        }

        public Task<GeoServicesRestCountResponse> QueryCountAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            CountCalls++;
            return Task.FromResult(new GeoServicesRestCountResponse { Count = reportedCount });
        }

        public Task<GeoServicesRestObjectIdsResponse> QueryObjectIdsAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            ObjectIdsCalls++;
            return Task.FromResult(new GeoServicesRestObjectIdsResponse
            {
                ObjectIds = ObjectIdsCalls == 1 ? objectIdsPage : []
            });
        }

        public Task<GeoServicesRestExtentResponse> QueryExtentAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestExtentResponse());

        public Task<GeoServicesRestLayerResponse> GetLayerMetadataAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestLayerResponse());
    }
}
