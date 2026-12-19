// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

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
public sealed class GeoServicesRestWave7Tests
{
    private const int LayerId = 1;
    private const string ServiceUrl = "https://example.com/org/geoservices/rest/services/parcels/FeatureServer";

    private static readonly ParcelsLayerFixture Parcels = new(DataProviderNames.GeoServicesRest, "remote.parcels")
    {
        ObjectIdField = "objectid",
        GeometryField = "shape",
        GeometryType = MetadataV2GeometryType.Point,
        ConnectionName = "remote-parcels",
        AttributeFields = []
    };

    [Fact]
    public async Task QueryAsync_OffsetAtIntMaxValue_BreaksWithoutWrappingOrOverflowingTotalCount()
    {
        var client = SingleFeatureOffsetClient.ContinuingPage(totalCount: (long)int.MaxValue + 2);
        var reader = CreateReader(client);

        var result = await reader.QueryAsync(LayerId, new FeatureQuery { Offset = int.MaxValue, Limit = 2 });

        Assert.Single(result.Items);
        Assert.Equal(1, client.QueryCalls);
        Assert.True(result.HasMoreResults);
        Assert.Equal((long)int.MaxValue + 2, result.TotalCount);
    }

    [Fact]
    public async Task QueryAsync_OffsetAtIntMaxValueFinalPage_ComputesNonNegativeLongTotalCount()
    {
        var client = SingleFeatureOffsetClient.FinalPage(totalCount: (long)int.MaxValue + 1);
        var reader = CreateReader(client);

        var result = await reader.QueryAsync(LayerId, new FeatureQuery { Offset = int.MaxValue, Limit = 2 });

        Assert.Single(result.Items);
        Assert.False(result.HasMoreResults);
        Assert.Equal((long)int.MaxValue + 1, result.TotalCount);
    }

    [Fact]
    public async Task QueryObjectIdsAsync_OffsetAtIntMaxValue_BreaksWithoutWrappingToZero()
    {
        var client = SingleFeatureOffsetClient.ContinuingPage(totalCount: (long)int.MaxValue + 2);
        var reader = CreateReader(client);

        var ids = await reader.QueryObjectIdsAsync(LayerId, new FeatureQuery { Offset = int.MaxValue, Limit = 2 });

        Assert.Equal<long>([999], [.. ids]);
        Assert.Equal(1, client.ObjectIdsCalls);
    }

    [Theory]
    [InlineData("""{"paths":[[[1e400,0],[1,1]]]}""", MetadataV2GeometryType.LineString)]
    [InlineData("""{"paths":[[[0,-1e400],[1,1]]]}""", MetadataV2GeometryType.MultiLineString)]
    [InlineData("""{"points":[[1e400,0]]}""", MetadataV2GeometryType.MultiPoint)]
    [InlineData("""{"rings":[[[0,0],[1e400,0],[0,1],[0,0]]]}""", MetadataV2GeometryType.Polygon)]
    public void GeoServicesJsonWkbWriter_OverflowCoordinate_ThrowsInvalidOperation(
        string json,
        MetadataV2GeometryType geometryType)
    {
        using var doc = JsonDocument.Parse(json);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            GeoServicesJsonWkbWriter.Write(doc.RootElement, geometryType));

        Assert.Contains("finite", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(double.NaN, 0)]
    [InlineData(double.PositiveInfinity, 0)]
    [InlineData(double.NegativeInfinity, 0)]
    public void BuildFeatureQueryUrl_NonFiniteEnvelope_ThrowsArgumentException(double minX, double minY)
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: [],
                spatialRelationship: SpatialRelationship.EnvelopeIntersects,
                srid: 4326,
                isSimpleEnvelope: true,
                allowEnvelopeOnly: true,
                envelopeMinX: minX,
                envelopeMinY: minY,
                envelopeMaxX: 1,
                envelopeMaxY: 1)
        };

        Assert.Throws<ArgumentException>(() =>
            GeoServicesRestQueryParameters.BuildFeatureQueryUrl(ServiceUrl, LayerId, query));
    }

    [Fact]
    public void GeoServicesJsonWkbWriter_PointWithBooleanOrdinate_ThrowsCleanFiniteError()
    {
        using var doc = JsonDocument.Parse("""{"x":true,"y":1}""");

        var ex = Assert.Throws<InvalidOperationException>(() =>
            GeoServicesJsonWkbWriter.Write(doc.RootElement, MetadataV2GeometryType.Point));

        Assert.Contains("finite", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static IFeatureReader CreateReader(IGeoServicesRestFeatureClient client)
    {
        var connection = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Name = "remote-parcels",
            Provider = DataProviderNames.GeoServicesRest,
            ConnectionString = ServiceUrl,
            IsActive = true
        };
        var provider = new GeoServicesRestFeatureStore(
            client,
            NullLogger<GeoServicesRestFeatureStore>.Instance,
            new LayerReadSecurityResolver(null, null, null, null));
        return ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(
            Parcels.CreateBinding(provider, connection));
    }

    private sealed class SingleFeatureOffsetClient : IGeoServicesRestFeatureClient
    {
        private readonly long _totalCount;
        private bool ExceededTransferLimit { get; init; } = true;

        private SingleFeatureOffsetClient(long totalCount) => _totalCount = totalCount;

        public static SingleFeatureOffsetClient ContinuingPage(long totalCount)
            => new(totalCount) { ExceededTransferLimit = true };

        public static SingleFeatureOffsetClient FinalPage(long totalCount)
            => new(totalCount) { ExceededTransferLimit = false };

        public int QueryCalls { get; private set; }
        public int ObjectIdsCalls { get; private set; }

        public Task<GeoServicesRestQueryResponse> QueryAsync(
            string url,
            string? authorizationHeader,
            CancellationToken cancellationToken)
        {
            QueryCalls++;
            using var doc = JsonDocument.Parse("""{"objectid": 999}""");
            var attrs = new Dictionary<string, JsonElement> { ["objectid"] = doc.RootElement.GetProperty("objectid").Clone() };
            return Task.FromResult(new GeoServicesRestQueryResponse
            {
                ObjectIdFieldName = "objectid",
                Features = [new GeoServicesRestFeature { Attributes = attrs }],
                ExceededTransferLimit = ExceededTransferLimit
            });
        }

        public Task<GeoServicesRestCountResponse> QueryCountAsync(
            string url,
            string? authorizationHeader,
            CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestCountResponse { Count = _totalCount });

        public Task<GeoServicesRestExtentResponse> QueryExtentAsync(
            string url,
            string? authorizationHeader,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<GeoServicesRestObjectIdsResponse> QueryObjectIdsAsync(
            string url,
            string? authorizationHeader,
            CancellationToken cancellationToken)
        {
            ObjectIdsCalls++;
            return Task.FromResult(new GeoServicesRestObjectIdsResponse { ObjectIds = [999] });
        }

        public Task<GeoServicesRestLayerResponse> GetLayerMetadataAsync(
            string url,
            string? authorizationHeader,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
