// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Wmts10)]
[Operation(Operations.GetMetadata)]
public sealed class CapabilitiesOmissionsWmtsEndpointTests
{
    private const string AdminPassword = "capabilities-omissions-wmts-admin-key";
    private const string SecretErrorMessage = "SECRET_TRANSFORM_FAILURE_/var/lib/proj";
    private const string ServiceId = "svc-wmts-omissions";
    private const string ServiceName = "wmts_omissions";
    private static readonly XNamespace Wmts = "http://www.opengis.net/wmts/1.0";
    private static readonly XNamespace Ows = "http://www.opengis.net/ows/1.1";

    [IntegrationTest]
    [InterfaceOperation(TestProtocols.Wmts10, "GetCapabilities")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    [Endpoint("GET /api/v1/admin/capabilities/omissions")]
    public async Task GetCapabilities_LayerExtentCannotBeComputed_OmitsLayerAndAdminListsWmtsOmission()
    {
        var store = new InMemoryCapabilitiesOmissionStore();
        var graphProvider = CreateOmissionFixtureGraph();
        var etagBefore = (await graphProvider.GetCurrentAsync(CancellationToken.None)).Etag;
        await using var fixture = CreateCapabilitiesHost(graphProvider, store);
        await fixture.InitializeAsync();

        using var response = await fixture.Client.GetAsync(
            $"/rest/services/{ServiceName}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetCapabilities&VERSION=1.0.0");
        var xml = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, xml);
        xml.Should().NotContain(SecretErrorMessage);
        var document = XDocument.Parse(xml);
        ExtractContentsLayerTitles(document).Should().Equal("healthy_layer");
        document.Descendants(Wmts + "TileMatrixSet").Should().NotBeEmpty();
        (await graphProvider.GetCurrentAsync(CancellationToken.None)).Etag.Should().Be(etagBefore);

        using var adminClient = fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
        await AssertAdminListsWmtsOmissionAsync(adminClient);
    }

    [IntegrationTest]
    [InterfaceOperation(TestProtocols.Wmts10, "GetCapabilities")]
    [Endpoint("GET /ogc/wmts")]
    public async Task GetCatalogCapabilities_LayerExtentCannotBeComputed_OmitsLayerAndRecordsOmission()
    {
        var store = new InMemoryCapabilitiesOmissionStore();
        await using var fixture = CreateCapabilitiesHost(CreateOmissionFixtureGraph(), store);
        await fixture.InitializeAsync();

        using var response = await fixture.Client.GetAsync("/ogc/wmts?SERVICE=WMTS&REQUEST=GetCapabilities&VERSION=1.0.0");
        var xml = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, xml);
        xml.Should().NotContain(SecretErrorMessage);
        ExtractContentsLayerTitles(XDocument.Parse(xml)).Should().Equal("healthy_layer");
        var omissions = await store.ListAsync(new CapabilitiesOmissionQuery { Protocol = "wmts" });
        omissions.Select(static entry => (entry.ResourceId, entry.Scope)).Should().Equal(("res-projected_layer", ServiceId));
    }

    private static async Task AssertAdminListsWmtsOmissionAsync(HttpClient adminClient)
    {
        using var response = await adminClient.GetAsync("/api/v1/admin/capabilities/omissions?protocol=wmts");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().NotContain(SecretErrorMessage);
        using var json = JsonDocument.Parse(body);
        var omissions = json.RootElement.GetProperty("data").GetProperty("omissions").EnumerateArray()
            .Select(static item => (
                item.GetProperty("resourceId").GetString(),
                item.GetProperty("protocol").GetString(),
                item.GetProperty("scope").GetString(),
                item.GetProperty("errorClass").GetString()))
            .ToArray();
        omissions.Should().Equal(("res-projected_layer", "wmts", ServiceId, nameof(InvalidOperationException)));
    }

    private static string[] ExtractContentsLayerTitles(XDocument document)
        => document.Descendants(Wmts + "Contents").Elements(Wmts + "Layer")
            .Select(static layer => layer.Element(Ows + "Title")!.Value)
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static WebAppFixture CreateCapabilitiesHost(IMetadataV2GraphProvider graphProvider, ICapabilitiesOmissionStore store)
        => new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            })
            .ReplaceService<IMetadataV2GraphProvider>(graphProvider)
            .ReplaceService<ICoordinateTransformService>(CreateFailingTransform())
            .ConfigureServices(services =>
            {
                services.RemoveAll<ICapabilitiesOmissionStore>();
                services.AddSingleton(store);
            });

    private static TestMetadataV2GraphProvider CreateOmissionFixtureGraph()
    {
        var builder = new TestMetadataV2GraphBuilder().AddService(
            ServiceId,
            ServiceName,
            protocols: [MetadataV2ServiceProtocols.MapServer, MetadataV2ServiceProtocols.Wmts],
            accessPolicy: new AccessPolicy { AllowAnonymous = true });

        foreach (var (name, layerId, srid) in new[] { ("healthy_layer", 1, 4326), ("projected_layer", 2, 32618) })
        {
            var resourceId = "res-" + name;
            var bindingId = "binding-" + name;
            builder.AddResource(
                    resourceId,
                    name,
                    fields:
                    [
                        new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                        new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = false }
                    ],
                    accessPolicy: new AccessPolicy { AllowAnonymous = true },
                    spatial: CreateSpatial(srid))
                .AddStorageBinding(bindingId, resourceId, name, storageLayerId: layerId)
                .AddPublication("pub-wmts-" + name, ServiceId, resourceId,
                    layerIndex: layerId, storageBindingId: bindingId, publicationType: MetadataV2LayerType.WmtsLayer);
        }

        return new TestMetadataV2GraphProvider(builder.Build());
    }

    private static MetadataV2ObjectSpatial CreateSpatial(int srid) => new()
    {
        SpatialReference = new MetadataV2SpatialReference { Srid = srid, Crs = $"EPSG:{srid}", IsGeographic = srid == 4326 },
        GeometryType = MetadataV2GeometryType.Point,
        Bbox = srid == 4326
            ? new MetadataV2Bbox { West = -5, South = 40, East = -4, North = 41 }
            : new MetadataV2Bbox { West = 500_000, South = 4_100_000, East = 600_000, North = 4_200_000 }
    };

    private static ICoordinateTransformService CreateFailingTransform()
    {
        var transform = Substitute.For<ICoordinateTransformService>();
#pragma warning disable CA2012 // NSubstitute setup invokes ValueTask-returning interface members without awaiting.
        transform.TransformExtentAsync(
                Arg.Any<double>(), Arg.Any<double>(), Arg.Any<double>(), Arg.Any<double>(),
                Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<(double, double, double, double)?>(new InvalidOperationException(SecretErrorMessage)));
#pragma warning restore CA2012
        return transform;
    }
}
