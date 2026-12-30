// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Extensions;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

[Collection("Database")]
[Protocol(TestProtocols.MapServer)]
public sealed class MapServerGenerateKmlLimitTests : IAsyncLifetime
{
    private const int LayerFeatureLimit = 2;

    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        LimitTestServiceFeaturesPerLayer(LayerFeatureLimit);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/generateKml")]
    public async Task GenerateKml_LayerOverTheFeatureLimit_RefusesInsteadOfTruncating()
    {
        await InsertFeaturesAsync(LayerFeatureLimit + 1);

        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/generateKml?layers={WebAppFixture.TestLayerId}&f=kml");

        var content = await response.Content.ReadAsStringAsync();
        await response.AssertGeoServicesErrorAsync(400);
        content.Should().Contain($"more than {LayerFeatureLimit} features");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/generateKml")]
    public async Task GenerateKml_StaticLayersWithShowPrefix_IncludesAllRequestedLayers()
    {
        var serviceName = await SeedMultiLayerKmlServiceAsync();

        var bothNames = await FetchKmlPlacemarkNamesAsync(serviceName, "show:0,1");
        bothNames.Should().BeEquivalentTo("kml-layer-0", "kml-layer-1");

        var singleNames = await FetchKmlPlacemarkNamesAsync(serviceName, "show:0");
        singleNames.Should().BeEquivalentTo("kml-layer-0");

        var defaultVisibleNames = await FetchKmlPlacemarkNamesAsync(serviceName, "show:");
        defaultVisibleNames.Should().BeEquivalentTo("kml-layer-0", "kml-layer-1");

        var emptyNames = await FetchKmlPlacemarkNamesAsync(serviceName, "show:-1");
        emptyNames.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/generateKml")]
    public async Task GenerateKml_StaticLayersWithHideIncludeExcludePrefixes_AppliesVisibilitySemantics()
    {
        var serviceName = await SeedMultiLayerKmlServiceAsync();

        var hiddenNames = await FetchKmlPlacemarkNamesAsync(serviceName, "hide:0,1");
        hiddenNames.Should().BeEquivalentTo("kml-layer-2");

        var includedNames = await FetchKmlPlacemarkNamesAsync(serviceName, "include:2");
        includedNames.Should().BeEquivalentTo("kml-layer-0", "kml-layer-1", "kml-layer-2");

        var excludedNames = await FetchKmlPlacemarkNamesAsync(serviceName, "exclude:1");
        excludedNames.Should().BeEquivalentTo("kml-layer-0");
    }

    private async Task<string[]> FetchKmlPlacemarkNamesAsync(string serviceName, string layersParam)
    {
        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{serviceName}/MapServer/generateKml?layers={Uri.EscapeDataString(layersParam)}&f=kml");
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/vnd.google-earth.kml+xml", content);

        var document = XDocument.Parse(content);
        XNamespace kml = "http://www.opengis.net/kml/2.2";
        return document.Descendants(kml + "Placemark")
            .Select(placemark => placemark.Element(kml + "name")?.Value ?? string.Empty)
            .ToArray();
    }

    private async Task<string> SeedMultiLayerKmlServiceAsync()
    {
        var serviceName = $"kml-vis-{Guid.NewGuid():N}";
        var serviceId = $"svc-{serviceName}";
        var provider = _fixture.GetService<TestMetadataV2GraphProvider>();
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var resources = graph.Resources.ToList();
        var bindings = graph.StorageBindings.ToList();
        var publications = graph.Publications.ToList();

        (int PublicId, int StorageId, bool DefaultVisible, string FeatureName)[] specs =
        [
            (0, 210, true, "kml-layer-0"),
            (1, 211, true, "kml-layer-1"),
            (2, 212, false, "kml-layer-2"),
        ];

        var mapLayerType = graph.Publications
            .First(publication => publication.ServiceId == "svc-test-map" && publication.LayerIndex == WebAppFixture.TestLayerId)
            .PublicationType;

        foreach (var spec in specs)
        {
            AddKmlLayerMetadata((resources, bindings, publications), (serviceId, spec.PublicId, spec.StorageId, spec.DefaultVisible, mapLayerType));
            await InsertNamedFeatureAsync(spec.StorageId, spec.FeatureName);
        }

        provider.SetGraph(graph with
        {
            Revision = graph.Revision + 1,
            Resources = resources,
            StorageBindings = bindings,
            Services = [.. graph.Services, CreateKmlService(serviceId, serviceName)],
            Publications = publications,
        }, schema: _fixture.CurrentSchema);

        return serviceName;
    }

    private static MetadataV2Service CreateKmlService(string serviceId, string serviceName)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = serviceId, Name = serviceName },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            Protocols = [ServiceProtocols.MapServer],
            SpatialReference = MetadataV2SpatialReference.Wgs84,
            Settings = new MetadataV2ServiceSettings { MaxFeaturesPerLayer = 100 },
        };

    private static void AddKmlLayerMetadata(
        (List<MetadataV2Object> Resources, List<MetadataV2StorageBinding> Bindings, List<MetadataV2Layer> Publications) graphLists,
        (string ServiceId, int PublicId, int StorageId, bool DefaultVisible, MetadataV2LayerType PublicationType) spec)
    {
        var resourceId = $"res-{spec.ServiceId}-{spec.PublicId}";
        var bindingId = $"bind-{spec.ServiceId}-{spec.PublicId}";
        var name = $"KML Layer {spec.PublicId}";

        graphLists.Resources.Add(CreateKmlLayerResource(resourceId, bindingId, (name, spec.DefaultVisible)));
        graphLists.Bindings.Add(new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = bindingId, Name = bindingId },
            ResourceId = resourceId,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            Locator = "features",
            StorageLayerId = spec.StorageId,
        });
        graphLists.Publications.Add(new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"pub-{spec.ServiceId}-{spec.PublicId}", Name = name },
            ServiceId = spec.ServiceId,
            ResourceId = resourceId,
            StorageBindingId = bindingId,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            PublicationType = spec.PublicationType,
            Identifier = new MetadataV2LayerIdentifier { Value = spec.PublicId.ToString(CultureInfo.InvariantCulture), IsNumeric = true },
        });
    }

    private static MetadataV2Object CreateKmlLayerResource(
        string resourceId,
        string bindingId,
        (string Name, bool DefaultVisible) display)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = resourceId, Name = display.Name },
            Type = MetadataV2ObjectType.FeatureDataset,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            StorageBindingIds = [bindingId],
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true },
                new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = true, SemanticRoles = ["geometry"] },
            ],
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "shape",
            },
            Display = new MetadataV2ObjectDisplay { DefaultVisibility = display.DefaultVisible, DisplayField = "name" },
        };

    private async Task InsertNamedFeatureAsync(int storageLayerId, string featureName)
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            VALUES (@layerId, ST_SetSRID(ST_MakePoint(-157.80, 21.30), 4326), jsonb_build_object('name', @name));
            """;
        command.Parameters.AddWithValue("layerId", storageLayerId);
        command.Parameters.AddWithValue("name", featureName);
        await command.ExecuteNonQueryAsync();
    }

    private void LimitTestServiceFeaturesPerLayer(int maxFeaturesPerLayer)
    {
        var provider = _fixture.GetService<TestMetadataV2GraphProvider>();
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        provider.SetGraph(graph with
        {
            Revision = graph.Revision + 1,
            Services = [.. graph.Services.Select(service => IsTestService(service)
                ? service with { Settings = (service.Settings ?? new MetadataV2ServiceSettings()) with { MaxFeaturesPerLayer = maxFeaturesPerLayer } }
                : service)],
        }, schema: _fixture.CurrentSchema);
    }

    private static bool IsTestService(MetadataV2Service service)
        => string.Equals(service.Metadata.Id, WebAppFixture.TestServiceId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(service.Metadata.Name, WebAppFixture.TestServiceId, StringComparison.OrdinalIgnoreCase);

    private async Task InsertFeaturesAsync(int count)
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            SELECT @layerId, NULL, jsonb_build_object('name', 'kml-' || n)
            FROM generate_series(1, @count) AS n;
            """;
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("count", count);
        await command.ExecuteNonQueryAsync();
    }
}
