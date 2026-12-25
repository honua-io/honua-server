// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

// Two published layers can show different rows of one dataset. GetMap draws both, so GetFeatureInfo
// answers for both.
[Protocol(TestProtocols.Wms13)]
[Operation(Operations.Wms)]
public sealed class WmsSharedDatasetFeatureInfoTests
{
    internal const string OpenLayer = "test-service:parcels_open";
    internal const string ClosedLayer = "test-service:parcels_closed";

    [UnitTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetFeatureInfo_TwoLayersOfOneDataset_AnswersForEachWithItsOwnFilter()
    {
        await using var services = CreateServices();

        var (status, _, body) = await WmsCqlAndHtmlTests.ExecuteWmsAsync(
            services, FeatureInfoQuery($"{OpenLayer},{ClosedLayer}", $"{OpenLayer},{ClosedLayer},{OpenLayer}"));

        status.Should().Be(StatusCodes.Status200OK);
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("features").EnumerateArray()
            .Select(static feature => feature.GetProperty("attributes").GetProperty("name").GetString())
            .Should().Equal("status = 'open'", "status = 'closed'");
    }

    [UnitTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetFeatureInfo_QueryLayerSharingOnlyTheDatasetOfAMapLayer_IsRefused()
    {
        await using var services = CreateServices();

        var (_, _, body) = await WmsCqlAndHtmlTests.ExecuteWmsAsync(services, FeatureInfoQuery(OpenLayer, ClosedLayer));

        Encoding.UTF8.GetString(body).Should().Contain("QUERY_LAYERS must be a subset of LAYERS.");
    }

    private static string FeatureInfoQuery(string layers, string queryLayers)
        => $"?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetFeatureInfo&LAYERS={layers}&QUERY_LAYERS={queryLayers}" +
            "&STYLES=&CRS=CRS:84&BBOX=-1,-1,1,1&WIDTH=64&HEIGHT=64&I=32&J=32&INFO_FORMAT=application/json&FEATURE_COUNT=10";

    // The reader answers with the filter in effect for the layer being read.
    private static IFeatureReader CreateFilterEchoingReader()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var feature = new Feature
                {
                    Id = 1,
                    Geometry = null,
                    Attributes = ImmutableDictionary<string, object?>.Empty
                        .Add("name", LayerDefinitionFilterScope.Current?.PermanentFilter?.Expression)
                };
                return Task.FromResult(new QueryResult<Feature> { Items = [feature], TotalCount = 1 });
            });
        return reader;
    }

    private static readonly MetadataV2Status Active = new() { Lifecycle = MetadataV2LifecycleStatus.Active };

    private static ServiceProvider CreateServices()
        => WmsCqlAndHtmlTests.BuildWmsServices(
            CreateTwoLayerService(), CreateFilterEchoingReader(), Substitute.For<ISqlFilterTranslator>());

    internal static (MetadataV2Service Service, MetadataV2GraphSnapshot Snapshot) CreateTwoLayerService()
    {
        var resource = WmsCqlAndHtmlTests.CreateResource();
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "test-service", Title = "Test Service" },
            Protocols = ["Wms"],
            Status = Active,
            AccessPolicy = new AccessPolicy { AllowAnonymous = true },
            SpatialReference = new MetadataV2SpatialReference { Srid = 4326, Crs = "EPSG:4326", IsGeographic = true }
        };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "binding-1", Name = "binding-1" },
            Status = Active,
            ResourceId = resource.Metadata.Id,
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = "public.parcels",
            StorageLayerId = 41
        };
        var graph = new MetadataV2Graph
        {
            Services = [service],
            Resources = [resource],
            StorageBindings = [binding],
            Publications = [CreateLayer(binding, 1, "open"), CreateLayer(binding, 2, "closed")]
        };
        return (service, new MetadataV2GraphSnapshot(graph, "\"test\"", DateTimeOffset.UtcNow));
    }

    private static MetadataV2Layer CreateLayer(MetadataV2StorageBinding binding, int index, string name) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = $"pub-{index}", Name = name },
        ServiceId = "svc-1",
        ResourceId = binding.ResourceId,
        StorageBindingId = binding.Metadata.Id,
        LayerIndex = index,
        ServiceLocalId = name,
        Status = Active,
        PermanentFilter = new MetadataV2PermanentFilter
        {
            Expression = $"status = '{name}'",
            Language = MetadataV2PermanentFilterLanguages.GeoServicesSql
        }
    };
}
