// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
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
public sealed class GeoServicesRestMaskedFieldsAndParityTests
{
    private const int LayerId = 1;
    private const string ServiceUrl = "https://example.com/org/geoservices/rest/services/parcels/FeatureServer";

    private static readonly ParcelsLayerFixture Parcels = new(DataProviderNames.GeoServicesRest, "remote.parcels")
    {
        ObjectIdField = "objectid",
        GeometryField = "shape",
        GeometryType = MetadataV2GeometryType.Point,
        ConnectionName = "remote-parcels",
        AttributeFields =
        [
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "secret", Type = MetadataV2FieldType.String }
        ]
    };

    [Fact]
    public void BuildUrls_EnforcedMaskedFields_ThrowsNotSupported()
    {
        var query = new FeatureQuery { EnforcedMaskedFields = ["secret"] };

        var ex = Assert.Throws<NotSupportedException>(
            () => GeoServicesRestQueryParameters.BuildFeatureQueryUrl(ServiceUrl, LayerId, query));
        Assert.Contains("EnforcedMaskedFields", ex.Message, StringComparison.Ordinal);

        Assert.Throws<NotSupportedException>(() => GeoServicesRestQueryParameters.BuildCountUrl(ServiceUrl, LayerId, query));
        Assert.Throws<NotSupportedException>(() => GeoServicesRestQueryParameters.BuildExtentUrl(ServiceUrl, LayerId, query));
        Assert.Throws<NotSupportedException>(() => GeoServicesRestQueryParameters.BuildObjectIdsUrl(ServiceUrl, LayerId, query));
    }

    [Fact]
    public async Task QueryObjectIdsAsync_LimitZeroWithEnforcedMaskedFields_FailsClosedBeforeUpstreamCall()
    {
        var client = new RecordingClient();
        var reader = CreateReader(client);
        var query = new FeatureQuery { Limit = 0, EnforcedMaskedFields = ["secret"] };

        await Assert.ThrowsAsync<NotSupportedException>(() => reader.QueryObjectIdsAsync(LayerId, query));
        Assert.Equal(0, client.TotalCalls);
    }

    [Fact]
    public void BuildUrls_EmptyEnforcedMaskedFields_IsAllowed()
    {
        var query = new FeatureQuery { EnforcedMaskedFields = ImmutableArray<string>.Empty };

        var url = GeoServicesRestQueryParameters.BuildFeatureQueryUrl(ServiceUrl, LayerId, query);

        Assert.Contains("/1/query?f=json", url, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_InactiveConnection_ThrowsInvalidOperationException()
    {
        var inactive = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.GeoServicesRest,
            Name = "remote-parcels",
            ConnectionString = ServiceUrl,
            IsActive = false
        };

        var ex = Assert.Throws<InvalidOperationException>(() => GeoServicesRestServiceLocator.Resolve(inactive));
        Assert.Contains("inactive", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BoundReader_InactiveConnection_FailsClosedBeforeUpstreamCall()
    {
        var client = new RecordingClient();
        var inactive = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.GeoServicesRest,
            Name = "remote-parcels",
            ConnectionString = ServiceUrl,
            IsActive = false
        };
        var reader = CreateReader(client, inactive);

        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.CountAsync(LayerId, new FeatureQuery()));
        Assert.Equal(0, client.TotalCalls);
    }

    [Fact]
    public void BuildUrls_TextSearch_ThrowsNotSupported()
    {
        var query = new FeatureQuery
        {
            TextSearch = new FeatureTextSearch(["name"], [[new FeatureSearchTerm("alpha", false)]])
        };

        Assert.Throws<NotSupportedException>(() => GeoServicesRestQueryParameters.BuildFeatureQueryUrl(ServiceUrl, LayerId, query));
        Assert.Throws<NotSupportedException>(() => GeoServicesRestQueryParameters.BuildCountUrl(ServiceUrl, LayerId, query));
        Assert.Throws<NotSupportedException>(() => GeoServicesRestQueryParameters.BuildExtentUrl(ServiceUrl, LayerId, query));
        Assert.Throws<NotSupportedException>(() => GeoServicesRestQueryParameters.BuildObjectIdsUrl(ServiceUrl, LayerId, query));
    }

    [Theory]
    [InlineData("""{"extent":{"xmin":"NaN","ymin":"NaN","xmax":"NaN","ymax":"NaN"}}""")]
    [InlineData("""{"extent":{"xmin":null,"ymin":null,"xmax":null,"ymax":null}}""")]
    [InlineData("""{"extent":{}}""")]
    [InlineData("""{"extent":{"xmin":"Infinity","ymin":0,"xmax":10,"ymax":10}}""")]
    public async Task GetExtentAsync_EmptyOrNonFiniteWireExtent_ReturnsNullWithoutThrowing(string json)
    {
        var wireResponse = JsonSerializer.Deserialize(json, GeoServicesRestJsonContext.Default.GeoServicesRestExtentResponse);
        Assert.NotNull(wireResponse);

        var client = new RecordingClient { ExtentResponse = wireResponse! };
        var reader = CreateReader(client);

        var extent = await reader.GetExtentAsync(LayerId);

        Assert.Null(extent);
    }

    [Fact]
    public void BuildUrls_ExcludeAttributesEmptyOutFieldsAndDistinctCount_EmitExpectedWireParameters()
    {
        var excludeUrl = GeoServicesRestQueryParameters.BuildFeatureQueryUrl(
            ServiceUrl, LayerId, new FeatureQuery { ExcludeAttributes = true, ExcludeGeometry = true });
        var emptyFieldsUrl = GeoServicesRestQueryParameters.BuildFeatureQueryUrl(
            ServiceUrl, LayerId, new FeatureQuery { OutFields = ImmutableArray<string>.Empty });
        var distinctCountUrl = GeoServicesRestQueryParameters.BuildCountUrl(
            ServiceUrl, LayerId, new FeatureQuery { Distinct = true, OutFields = ["name"] });

        Assert.Contains("&outFields=&", excludeUrl, StringComparison.Ordinal);
        Assert.DoesNotContain("outFields=%2A", excludeUrl, StringComparison.Ordinal);
        Assert.Contains("returnGeometry=false", excludeUrl, StringComparison.Ordinal);

        Assert.Contains("&outFields=&", emptyFieldsUrl, StringComparison.Ordinal);
        Assert.DoesNotContain("outFields=%2A", emptyFieldsUrl, StringComparison.Ordinal);

        Assert.Contains("returnCountOnly=true", distinctCountUrl, StringComparison.Ordinal);
        Assert.Contains("returnDistinctValues=true", distinctCountUrl, StringComparison.Ordinal);
        Assert.Contains("outFields=name", distinctCountUrl, StringComparison.Ordinal);
        Assert.Contains("returnGeometry=false", distinctCountUrl, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QueryAsync_OutFieldsOmittingObjectId_PreservesFeatureIdAndStripsUnrequestedObjectId()
    {
        var client = new RecordingClient
        {
            QueryResponse = new GeoServicesRestQueryResponse
            {
                ObjectIdFieldName = "objectid",
                Features =
                [
                    new GeoServicesRestFeature
                    {
                        Attributes = ParseAttributes("""{"objectid": 42, "name": "Parcel A"}"""),
                        Geometry = ParseElement("""{"x": 1, "y": 2}""")
                    }
                ]
            }
        };
        var reader = CreateReader(client);

        var result = await reader.QueryAsync(LayerId, new FeatureQuery { OutFields = ["name"] });

        var feature = Assert.Single(result.Items);
        Assert.Equal(42L, feature.Id);
        Assert.Equal("Parcel A", feature.Attributes["name"]);
        Assert.False(feature.Attributes.ContainsKey("objectid"));
        Assert.Contains("outFields=" + Uri.EscapeDataString("name,objectid"), client.LastQueryUrl!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QueryAsync_ExcludeAttributes_RequestsOnlyObjectIdPreservesIdAndReturnsEmptyAttributes()
    {
        var client = new RecordingClient
        {
            QueryResponse = new GeoServicesRestQueryResponse
            {
                ObjectIdFieldName = "objectid",
                Features =
                [
                    new GeoServicesRestFeature
                    {
                        Attributes = ParseAttributes("""{"objectid": 99}"""),
                        Geometry = ParseElement("""{"x": 1, "y": 2}""")
                    }
                ]
            }
        };
        var reader = CreateReader(client);

        var result = await reader.QueryAsync(LayerId, new FeatureQuery { ExcludeAttributes = true });

        var feature = Assert.Single(result.Items);
        Assert.Equal(99L, feature.Id);
        Assert.Empty(feature.Attributes);
        Assert.Contains("outFields=objectid", client.LastQueryUrl!, StringComparison.Ordinal);
        Assert.DoesNotContain("outFields=%2A", client.LastQueryUrl!, StringComparison.Ordinal);
    }

    private static IFeatureReader CreateReader(RecordingClient client, DataConnection? connection = null)
    {
        var activeConnection = connection ?? new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.GeoServicesRest,
            Name = "remote-parcels",
            ConnectionString = ServiceUrl,
            IsActive = true
        };
        var provider = new GeoServicesRestFeatureStore(
            client,
            NullLogger<GeoServicesRestFeatureStore>.Instance,
            new LayerReadSecurityResolver(null, null, null, null));
        return ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(
            Parcels.CreateBinding(provider, activeConnection));
    }

    private static Dictionary<string, JsonElement> ParseAttributes(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in doc.RootElement.EnumerateObject())
        {
            result[property.Name] = property.Value.Clone();
        }

        return result;
    }

    private static JsonElement ParseElement(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private sealed class RecordingClient : IGeoServicesRestFeatureClient
    {
        public int TotalCalls { get; private set; }
        public string? LastQueryUrl { get; private set; }
        public GeoServicesRestQueryResponse QueryResponse { get; init; } = new();
        public GeoServicesRestExtentResponse ExtentResponse { get; init; } = new();

        public Task<GeoServicesRestQueryResponse> QueryAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            TotalCalls++;
            LastQueryUrl = url;
            return Task.FromResult(QueryResponse);
        }

        public Task<GeoServicesRestCountResponse> QueryCountAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            TotalCalls++;
            return Task.FromResult(new GeoServicesRestCountResponse { Count = 0 });
        }

        public Task<GeoServicesRestExtentResponse> QueryExtentAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            TotalCalls++;
            return Task.FromResult(ExtentResponse);
        }

        public Task<GeoServicesRestObjectIdsResponse> QueryObjectIdsAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            TotalCalls++;
            return Task.FromResult(new GeoServicesRestObjectIdsResponse());
        }

        public Task<GeoServicesRestLayerResponse> GetLayerMetadataAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            TotalCalls++;
            return Task.FromResult(new GeoServicesRestLayerResponse());
        }
    }
}
